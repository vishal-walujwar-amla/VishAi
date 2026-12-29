using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Users;

public static class Roles
{
    public const string Admin = "Admin";
    /// <summary>DBA Operator: read-only like a Viewer, plus working incidents (acknowledge, comment, suppress), maintenance windows, retrying notifications and running collectors.</summary>
    public const string Operator = "Operator";
    public const string Viewer = "Viewer";
    public static readonly string[] All = { Admin, Operator, Viewer };
}

public sealed record SignInResult(bool Ok, string? Error, ClaimsPrincipal? Principal, string? UserName);

/// <summary>Result of provisioning an administrator account (startup migration, <c>admin provision</c> command).</summary>
public enum ProvisionOutcome { Created, AlreadyAdministrator, ExistsWithOtherRole, Invalid }

/// <summary>
/// Console accounts. Every account, the <c>admin</c> account included, lives in <c>rpt.AppUsers</c>; passwords are salted PBKDF2 hashes
/// (ASP.NET Core's PasswordHasher). There is no configuration or hard-coded sign-in path: <see cref="AdminProvisioner"/> moves a legacy
/// <c>Admin:Password</c> setting into the table once, and the <c>admin</c> command line provisions or resets accounts.
/// </summary>
public sealed class UserService
{
    public const int MinPasswordLength = 10;
    public const int MaxFailedLogins = 5;
    public static readonly TimeSpan LockoutTime = TimeSpan.FromMinutes(10);
    private static readonly Regex UserNameRule = new(@"^[A-Za-z0-9][A-Za-z0-9._@-]{2,49}$", RegexOptions.Compiled);
    private static readonly Regex EmailRule = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);
    private static readonly PasswordHasher<AppUser> Hasher = new();

    private readonly AppDbContext _db;
    private readonly IMemoryCache _cache;

    public UserService(AppDbContext db, IMemoryCache cache) { _db = db; _cache = cache; }

    // ---------------------------------------------------------------- sign in

    public async Task<SignInResult> SignInAsync(string? userName, string? password, CancellationToken ct = default)
    {
        userName = (userName ?? "").Trim();
        password ??= "";
        var lower = userName.ToLowerInvariant();
        var user = userName.Length == 0 ? null : await _db.AppUsers.FirstOrDefaultAsync(u => u.UserName.ToLower() == lower, ct);

        if (user is not null)
        {
            if (user.LockedUntilUtc is { } until && until > DateTime.UtcNow)
                return new(false, $"This account is locked for {Math.Max(1, (int)Math.Ceiling((until - DateTime.UtcNow).TotalMinutes))} more minute(s) after too many wrong passwords.", null, null);
            var ok = user.IsActive && Verify(user, password);
            if (!ok)
            {
                if (user.IsActive)
                {
                    user.FailedLogins++;
                    if (user.FailedLogins >= MaxFailedLogins) { user.LockedUntilUtc = DateTime.UtcNow + LockoutTime; user.FailedLogins = 0; }
                    await _db.SaveChangesAsync(ct);
                }
                return new(false, user.IsActive ? "Invalid username or password." : "This account is disabled. Ask an administrator.", null, null);
            }
            if (Hasher.VerifyHashedPassword(user, user.PasswordHash, password) == PasswordVerificationResult.SuccessRehashNeeded) user.PasswordHash = Hash(user, password);
            user.FailedLogins = 0; user.LockedUntilUtc = null; user.LastLoginUtc = DateTime.UtcNow;
            if (string.IsNullOrEmpty(user.SecurityStamp)) user.SecurityStamp = NewStamp();
            await _db.SaveChangesAsync(ct);
            Forget(user.Id);
            return new(true, null, await PrincipalForAsync(user, ct), user.UserName);
        }

        Hasher.VerifyHashedPassword(Dummy, DummyHash, password);   // same work for an unknown name, so timing does not reveal which names exist
        return new(false, "Invalid username or password.", null, null);
    }

    private static readonly AppUser Dummy = new();
    private static readonly string DummyHash = Hasher.HashPassword(Dummy, Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)));

    public static string NewStamp() => Guid.NewGuid().ToString("N");

    public static ClaimsPrincipal PrincipalFor(AppUser u) => Principal(u.Id, u.UserName, u.DisplayName, u.Role, u.SecurityStamp);

    /// <summary>Like <see cref="PrincipalFor"/>, but a custom role also carries its permissions (checked on every request by <see cref="RoleAccess"/>).</summary>
    public async Task<ClaimsPrincipal> PrincipalForAsync(AppUser u, CancellationToken ct = default) =>
        Roles.All.Contains(u.Role) ? PrincipalFor(u) : CustomPrincipal(u.Id, u.UserName, u.DisplayName, u.Role, await PermissionsOfAsync(u.Role, ct), u.SecurityStamp);

    public static ClaimsPrincipal CustomPrincipal(int id, string userName, string displayName, string role, IReadOnlyCollection<string> perms, string? stamp = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, userName), new(ClaimTypes.Role, role), new("uid", id.ToString()), new("display", displayName),
            new("kind", "custom"), new("perm", Permissions.Join(perms)), new("stamp", stamp ?? "")
        };
        if (perms.Contains("dba.operate")) claims.Add(new Claim(ClaimTypes.Role, Roles.Operator));   // the DBA endpoints check this role inside the handler
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Cookies"));
    }

    /// <summary>The permissions a custom role grants right now (cached for 30 s so a change applies almost at once). Empty for an unknown role.</summary>
    public async Task<string[]> PermissionsOfAsync(string role, CancellationToken ct = default)
    {
        var csv = await _cache.GetOrCreateAsync("va-role-" + role.ToLowerInvariant(), async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
            return await _db.AppRoles.AsNoTracking().Where(r => r.Name == role).Select(r => r.Permissions).FirstOrDefaultAsync(ct) ?? "";
        });
        return Permissions.Split(csv);
    }

    public void ForgetRole(string role) => _cache.Remove("va-role-" + role.ToLowerInvariant());

    public async Task<bool> RoleExistsAsync(string? role, CancellationToken ct = default) =>
        !string.IsNullOrWhiteSpace(role) && (Roles.All.Contains(role) || await _db.AppRoles.AnyAsync(r => r.Name == role, ct));

    public static ClaimsPrincipal Principal(int id, string userName, string displayName, string role, string? stamp = null) =>
        new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.Name, userName), new Claim(ClaimTypes.Role, role),
            new Claim("uid", id.ToString()), new Claim("display", displayName), new Claim("stamp", stamp ?? "")
        }, "Cookies"));

    /// <summary>
    /// Cookie validation: a disabled, deleted or re-roled user, or one whose password was changed elsewhere (new security stamp), is signed out
    /// within about half a minute, at once on this server because every change clears the cached entry. Every account is a row, so id 0 is never valid.
    /// </summary>
    public async Task<bool> IsStillValidAsync(int uid, string role, string? stamp = null, CancellationToken ct = default)
    {
        if (uid <= 0) return false;
        var current = await _cache.GetOrCreateAsync("va-user-" + uid, async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
            var u = await _db.AppUsers.AsNoTracking().Where(x => x.Id == uid).Select(x => new { x.IsActive, x.Role, x.SecurityStamp }).FirstOrDefaultAsync(ct);
            return u is null ? null : $"{(u.IsActive ? 1 : 0)}|{u.Role}|{u.SecurityStamp}";
        });
        return current == $"1|{role}|{stamp}";
    }

    private void Forget(int uid) => _cache.Remove("va-user-" + uid);

    // ---------------------------------------------------------------- password rules + hashing

    public static string? CheckPassword(string? password, string? userName = null)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength) return $"The password must be at least {MinPasswordLength} characters.";
        if (password.Length > 200) return "The password is too long.";
        if (!password.Any(char.IsLetter) || !password.Any(char.IsDigit)) return "The password must contain at least one letter and one digit.";
        if (!string.IsNullOrEmpty(userName) && password.Contains(userName, StringComparison.OrdinalIgnoreCase)) return "The password must not contain the user name.";
        return null;
    }

    public static string Hash(AppUser u, string password) => Hasher.HashPassword(u, password);

    /// <summary>Sets a new password: hash, unlock, and a new security stamp so every existing session of the account ends.</summary>
    public static void SetPassword(AppUser u, string password)
    {
        u.PasswordHash = Hash(u, password); u.FailedLogins = 0; u.LockedUntilUtc = null; u.SecurityStamp = NewStamp();
    }

    private static bool Verify(AppUser u, string password) =>
        Hasher.VerifyHashedPassword(u, u.PasswordHash, password) is PasswordVerificationResult.Success or PasswordVerificationResult.SuccessRehashNeeded;


    // ---------------------------------------------------------------- administration

    public Task<List<AppUser>> ListAsync(CancellationToken ct = default) => _db.AppUsers.AsNoTracking().OrderBy(u => u.UserName).ToListAsync(ct);

    public async Task<(AppUser? User, string? Error)> CreateAsync(string? createdBy, string? userName, string? displayName, string? email, string? role, string? password, CancellationToken ct = default)
    {
        userName = (userName ?? "").Trim();
        if (!UserNameRule.IsMatch(userName)) return (null, "The user name must be 3-50 characters: letters, digits and . _ @ - (starting with a letter or digit).");
        if (!await RoleExistsAsync(role, ct)) return (null, "Choose a role.");
        email = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        if (email is not null && (email.Length > 200 || !EmailRule.IsMatch(email))) return (null, "That e-mail address does not look right.");
        // No password given = an invitation: the person sets their own through the e-mailed link, so an e-mail address is required.
        var invite = string.IsNullOrEmpty(password);
        if (invite && email is null) return (null, "Enter an e-mail address so the invitation link can be sent, or type an initial password instead.");
        if (!invite && CheckPassword(password, userName) is { } bad) return (null, bad);
        var lowerName = userName.ToLowerInvariant();   // "Bob" and "bob" are the same person, whatever the database collation says
        if (await _db.AppUsers.AnyAsync(u => u.UserName.ToLower() == lowerName, ct)) return (null, "That user name is already taken.");

        var u = new AppUser
        {
            UserName = userName, DisplayName = string.IsNullOrWhiteSpace(displayName) ? userName : displayName.Trim()[..Math.Min(150, displayName.Trim().Length)],
            Email = email, Role = role!, IsActive = true, CreatedBy = createdBy, CreatedUtc = DateTime.UtcNow, SecurityStamp = NewStamp()
        };
        u.PasswordHash = Hash(u, invite ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(36)) + "aA1" : password!);   // an invitation starts with a password nobody knows
        _db.AppUsers.Add(u);
        await _db.SaveChangesAsync(ct);
        return (u, null);
    }

    private async Task<int> ActiveAdminsAsync(CancellationToken ct) => await _db.AppUsers.CountAsync(u => u.IsActive && u.Role == Roles.Admin, ct);

    public async Task<string?> UpdateAsync(int id, string? displayName, string? email, string? role, bool isActive, CancellationToken ct = default)
    {
        var u = await _db.AppUsers.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (u is null) return "User not found.";
        if (!await RoleExistsAsync(role, ct)) return "Choose a role.";
        email = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        if (email is not null && (email.Length > 200 || !EmailRule.IsMatch(email))) return "That e-mail address does not look right.";
        var losesAdmin = u.IsActive && u.Role == Roles.Admin && (!isActive || role != Roles.Admin);
        if (losesAdmin && await ActiveAdminsAsync(ct) <= 1) return "This is the last active administrator. Create or keep another administrator first.";
        u.DisplayName = string.IsNullOrWhiteSpace(displayName) ? u.UserName : displayName.Trim()[..Math.Min(150, displayName.Trim().Length)];
        if (u.Role != role || u.IsActive != isActive) u.SecurityStamp = NewStamp();
        u.Email = email; u.Role = role!; u.IsActive = isActive;
        if (isActive) { u.LockedUntilUtc = null; u.FailedLogins = 0; }
        await _db.SaveChangesAsync(ct);
        Forget(id);
        return null;
    }

    public async Task<string?> ResetPasswordAsync(int id, string? newPassword, CancellationToken ct = default)
    {
        var u = await _db.AppUsers.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (u is null) return "User not found.";
        if (CheckPassword(newPassword, u.UserName) is { } bad) return bad;
        SetPassword(u, newPassword!);
        await RevokeLinksAsync(u.Id, ct);
        await _db.SaveChangesAsync(ct);
        Forget(id);
        return null;
    }

    public async Task<string?> ChangeOwnPasswordAsync(string userName, string? current, string? newPassword, CancellationToken ct = default)
    {
        var lower = (userName ?? "").ToLowerInvariant();
        var u = await _db.AppUsers.FirstOrDefaultAsync(x => x.UserName.ToLower() == lower, ct);
        if (u is null || !u.IsActive) return "Your account could not be found. Sign in again.";
        if (!Verify(u, current ?? "")) return "The current password is not right.";
        if (CheckPassword(newPassword, u.UserName) is { } bad) return bad;
        SetPassword(u, newPassword!);
        await RevokeLinksAsync(u.Id, ct);
        await _db.SaveChangesAsync(ct);
        Forget(u.Id);
        return null;
    }

    /// <summary>A new password also ends any invitation or reset link still waiting in someone's mailbox.</summary>
    private async Task RevokeLinksAsync(int userId, CancellationToken ct)
    {
        foreach (var t in await _db.AppUserTokens.Where(t => t.UserId == userId && t.UsedUtc == null).ToListAsync(ct)) t.UsedUtc = DateTime.UtcNow;
    }

    /// <summary>The account as stored, for re-issuing the sign-in cookie after the person changed their own password.</summary>
    public Task<AppUser?> FindAsync(string userName, CancellationToken ct = default)
    {
        var lower = (userName ?? "").ToLowerInvariant();
        return _db.AppUsers.AsNoTracking().FirstOrDefaultAsync(x => x.UserName.ToLower() == lower, ct);
    }

    /// <summary>
    /// Creates an administrator account in the same table as every other account. Never overwrites an existing password and never
    /// promotes an existing account with another role: that is reported, and an administrator decides on the Users page.
    /// </summary>
    public async Task<(ProvisionOutcome Outcome, string Message)> ProvisionAdminAsync(string? userName, string? password, string? displayName, string? email, string createdBy, bool enforcePolicy = true, CancellationToken ct = default)
    {
        userName = (userName ?? "").Trim();
        if (!UserNameRule.IsMatch(userName)) return (ProvisionOutcome.Invalid, "The user name must be 3-50 characters: letters, digits and . _ @ -.");
        var lower = userName.ToLowerInvariant();
        var existing = await _db.AppUsers.AsNoTracking().FirstOrDefaultAsync(u => u.UserName.ToLower() == lower, ct);
        if (existing is not null)
            return existing.Role == Roles.Admin
                ? (ProvisionOutcome.AlreadyAdministrator, $"'{existing.UserName}' already exists as an administrator{(existing.IsActive ? "" : " (disabled)")}. Its password was not changed.")
                : (ProvisionOutcome.ExistsWithOtherRole, $"'{existing.UserName}' already exists with the role '{existing.Role}'. It was not changed; promote it on the Users page if that is intended.");
        if (string.IsNullOrEmpty(password)) return (ProvisionOutcome.Invalid, "A password is required.");
        if (enforcePolicy && CheckPassword(password, userName) is { } bad) return (ProvisionOutcome.Invalid, bad);
        email = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        if (email is not null && (email.Length > 200 || !EmailRule.IsMatch(email))) return (ProvisionOutcome.Invalid, "That e-mail address does not look right.");
        var u = new AppUser
        {
            UserName = userName, DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Administrator" : displayName.Trim()[..Math.Min(150, displayName.Trim().Length)],
            Email = email, Role = Roles.Admin, IsActive = true, CreatedBy = createdBy, CreatedUtc = DateTime.UtcNow
        };
        SetPassword(u, password);
        _db.AppUsers.Add(u);
        await _db.SaveChangesAsync(ct);
        return (ProvisionOutcome.Created, $"Administrator '{userName}' created.");
    }

    /// <summary>Sets a new password by user name (the <c>admin reset-password</c> command): unlocks the account and ends its sessions.</summary>
    public async Task<string?> ResetPasswordByNameAsync(string userName, string? newPassword, CancellationToken ct = default)
    {
        var lower = (userName ?? "").Trim().ToLowerInvariant();
        var u = await _db.AppUsers.FirstOrDefaultAsync(x => x.UserName.ToLower() == lower, ct);
        if (u is null) return $"There is no account named '{userName}'.";
        return await ResetPasswordAsync(u.Id, newPassword, ct);
    }

    public Task<int> ActiveAdministratorCountAsync(CancellationToken ct = default) => ActiveAdminsAsync(ct);

    public async Task<string?> DeleteAsync(int id, string? actingUser, CancellationToken ct = default)
    {
        var u = await _db.AppUsers.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (u is null) return "User not found.";
        if (string.Equals(u.UserName, actingUser, StringComparison.OrdinalIgnoreCase)) return "You cannot delete the account you are signed in with.";
        if (u.IsActive && u.Role == Roles.Admin && await ActiveAdminsAsync(ct) <= 1) return "This is the last active administrator.";
        _db.AppUsers.Remove(u);
        await _db.SaveChangesAsync(ct);
        Forget(id);
        return null;
    }
}

/// <summary>
/// What a read-only Viewer may touch. Pure and unit-tested: viewers can look at dashboards, health, alerts, scores and reports,
/// but cannot change anything, run queries against servers, open the query console, the audit log, the job dashboard or administration.
/// </summary>
public static class ViewerAccess
{
    private static readonly string[] DeniedPrefixes =
    {
        "/Admin", "/Account/Admin", "/hangfire", "/api/admin", "/Monitor/Users", "/api/monitor/security", "/Monitor/Console", "/Monitor/Changes", "/Monitor/Investigate", "/Monitor/Audit", "/Monitor/Settings", "/Monitor/Tuning", "/Monitor/ClaudeDesktop", "/api/mcp",
        "/Insights/Assistant", "/Migration", "/api/migration", "/Profiler", "/api/profiler", "/ZnodeUpgrade", "/api/znode-upgrade", "/PostMigration", "/api/post-migration", "/ScriptJobs", "/api/script-jobs", "/UpgradeCenter", "/Storage", "/api/azure-storage", "/Etl", "/api/etl", "/Databases/Edit", "/Configure", "/Backups/Edit", "/Backups/Settings", "/Backups/RunNow", "/Reports/Edit",
        "/api/monitor/audit", "/api/monitor/traffic/analysis", "/api/monitor/changes", "/api/monitor/tuning", "/api/monitor/console", "/api/monitor/actions", "/api/monitor/ai", "/api/monitor/fix", "/api/monitor/connections", "/api/monitor/site24x7/settings", "/api/monitor/site24x7/connect", "/api/monitor/site24x7/disconnect", "/api/monitor/site24x7/test", "/api/monitor/site24x7/collect", "/api/monitor/site24x7/email",
        "/api/insights/assistant", "/api/insights/schema", "/api/insights/rules",
        "/api/vishai/knowledge", "/api/vishai/memory", "/api/vishai/settings"
    };

    /// <summary>DBA module pages and endpoints that read-only Viewers may not see (delivery details, routing, audit). Operators may.</summary>
    private static readonly string[] DbaStaffOnly = { "/Dba/Notifications", "/Dba/Audit", "/api/dba/channels", "/api/dba/routing", "/api/dba/outbox", "/api/dba/audit", "/api/dba/digests" };

    /// <summary>Writes a DBA Operator may make (never policies, channels, routing, connection profiles or users).</summary>
    private static readonly string[] OperatorWrites = { "/api/dba/incidents", "/api/dba/outbox", "/api/dba/maintenance", "/api/dba/targets", "/api/dba/recommendations", "/api/dba/digests" };

    /// <summary>POST (or other writes) a viewer may still make.</summary>
    private static readonly string[] WriteAllowed = { "/Logout", "/Login", "/Account", "/api/prefs", "/api/insights/runs/start", "/api/monitor/fleet/refresh", "/api/vishai/chat", "/api/vishai/feedback", "/api/vishai/conversations", "/api/sage/ask", "/api/toolkit" };

    private static bool Matches(string path, IEnumerable<string> prefixes) =>
        prefixes.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase) || path.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase));

    public static bool IsAllowed(string method, string path)
    {
        path = path.Length > 1 ? path.TrimEnd('/') : path;
        if (Matches(path, DeniedPrefixes) || Matches(path, DbaStaffOnly)) return false;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method)) return true;
        return Matches(path, WriteAllowed);
    }

    /// <summary>A DBA Operator: everything a Viewer may do, plus the DBA staff pages and the operator writes.</summary>
    public static bool IsAllowedForOperator(string method, string path)
    {
        path = path.Length > 1 ? path.TrimEnd('/') : path;
        if (Matches(path, DeniedPrefixes)) return false;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method)) return true;
        return Matches(path, WriteAllowed) || Matches(path, OperatorWrites);
    }
}
