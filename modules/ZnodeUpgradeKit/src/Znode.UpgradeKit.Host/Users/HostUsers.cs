using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Znode.UpgradeKit.Data;
using Znode.UpgradeKit.Integration;

namespace Znode.UpgradeKit.Host.Users;

/// <summary>An account of the standalone host (a host application that embeds the kit uses its own accounts instead).</summary>
public class HostUser
{
    public int Id { get; set; }
    public string UserName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    /// <summary><c>Admin</c> (everything) or <c>User</c> (only <see cref="Permissions"/>).</summary>
    public string Role { get; set; } = "User";
    /// <summary>Comma-separated kit permissions (view.znode, znode.run, view.postmig, postmig.run, view.scriptjobs, scriptjobs.edit, scriptjobs.run).</summary>
    public string? Permissions { get; set; }
    public string? Email { get; set; }
    public bool Enabled { get; set; } = true;
    public int FailedCount { get; set; }
    public DateTime? LockedUntilUtc { get; set; }
    /// <summary>Changes with every password, role, permission or status change: a signed-in cookie with an older stamp stops working.</summary>
    public string SecurityStamp { get; set; } = NewStamp();
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastLoginUtc { get; set; }

    public static string NewStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
}

public sealed class HostDbContext : DbContext
{
    public string Schema { get; }
    public HostDbContext(DbContextOptions<HostDbContext> o, IOptions<ZukOptions> kit) : base(o) => Schema = ZukMigrations.CheckSchema(kit.Value.Schema);
    public DbSet<HostUser> Users => Set<HostUser>();
    protected override void OnModelCreating(ModelBuilder b) { b.HasDefaultSchema(Schema); b.Entity<HostUser>(e => e.ToTable("HostUsers")); }
}

/// <summary>Accounts: PBKDF2 hashes (ASP.NET Core Identity's hasher), 10+ characters with a letter and a digit, lockout after 5 wrong passwords for 10 minutes.</summary>
public sealed class HostUserService
{
    public static readonly (string Key, string Label)[] Grantable =
    {
        ("view.znode", "ZnodeUpgrade: view"), ("znode.run", "ZnodeUpgrade: run upgrades"),
        ("view.postmig", "Post Migration Scripts: view"), ("postmig.run", "Post Migration Scripts: run"),
        ("view.scriptjobs", "Scheduled script jobs: view"), ("scriptjobs.edit", "Scheduled script jobs: create and edit"), ("scriptjobs.run", "Scheduled script jobs: run"),
    };
    public const int MaxFailures = 5;
    public static readonly TimeSpan LockFor = TimeSpan.FromMinutes(10);

    private readonly HostDbContext _db; private readonly PasswordHasher<HostUser> _hasher = new();
    public HostUserService(HostDbContext db) => _db = db;

    public static async Task EnsureTableAsync(string connectionString, string schema, CancellationToken ct = default)
    {
        schema = ZukMigrations.CheckSchema(schema);
        await using var c = new SqlConnection(connectionString); await c.OpenAsync(ct);
        await using var cmd = new SqlCommand($"""
            IF SCHEMA_ID(N'{schema}') IS NULL EXEC(N'CREATE SCHEMA [{schema}]');
            IF OBJECT_ID(N'[{schema}].[HostUsers]') IS NULL
            CREATE TABLE [{schema}].[HostUsers] (
                Id INT IDENTITY(1,1) CONSTRAINT PK_{schema}_HostUsers PRIMARY KEY, UserName NVARCHAR(100) NOT NULL, PasswordHash NVARCHAR(400) NOT NULL, Role NVARCHAR(20) NOT NULL,
                Permissions NVARCHAR(400) NULL, Email NVARCHAR(256) NULL, Enabled BIT NOT NULL, FailedCount INT NOT NULL, LockedUntilUtc DATETIME2 NULL, SecurityStamp NVARCHAR(64) NOT NULL,
                CreatedUtc DATETIME2 NOT NULL, LastLoginUtc DATETIME2 NULL,
                CONSTRAINT UX_{schema}_HostUsers_Name UNIQUE (UserName));
            """, c);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static string? CheckPassword(string? pw) =>
        pw is null || pw.Length < 10 || !pw.Any(char.IsLetter) || !pw.Any(char.IsDigit) ? "The password needs at least 10 characters with a letter and a digit." : null;

    public static string? CheckName(string? name) =>
        string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100 || name.Any(char.IsControl) || name.Contains(',') ? "Enter a user name (100 characters at most)." : null;

    public static string CleanPermissions(IEnumerable<string>? perms) =>
        string.Join(",", (perms ?? Array.Empty<string>()).Select(p => p.Trim()).Where(p => Grantable.Any(g => g.Key.Equals(p, StringComparison.OrdinalIgnoreCase))).Distinct(StringComparer.OrdinalIgnoreCase));

    public Task<List<HostUser>> ListAsync(CancellationToken ct) => _db.Users.AsNoTracking().OrderBy(u => u.UserName).ToListAsync(ct);

    private Task<HostUser?> FindAsync(string name, CancellationToken ct) { var n = name.Trim().ToLower(); return _db.Users.FirstOrDefaultAsync(u => u.UserName.ToLower() == n, ct); }

    /// <summary>Checks a sign-in. Returns the user, or null with the reason shown to the person (never which of name/password was wrong).</summary>
    public async Task<(HostUser? User, string? Error)> SignInAsync(string? name, string? password, CancellationToken ct)
    {
        const string bad = "Wrong user name or password.";
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(password)) return (null, bad);
        var u = await FindAsync(name, ct);
        if (u is null) { _hasher.HashPassword(new HostUser(), password); return (null, bad); }   // same work either way
        if (u.LockedUntilUtc is { } until && until > DateTime.UtcNow) return (null, $"Too many wrong passwords. Try again after {until:HH:mm} UTC.");
        var r = _hasher.VerifyHashedPassword(u, u.PasswordHash, password);
        if (r == PasswordVerificationResult.Failed || !u.Enabled)
        {
            if (r == PasswordVerificationResult.Failed)
            {
                u.FailedCount++;
                if (u.FailedCount >= MaxFailures) { u.LockedUntilUtc = DateTime.UtcNow.Add(LockFor); u.FailedCount = 0; }
                await _db.SaveChangesAsync(ct);
            }
            return (null, u.Enabled ? bad : "This account is disabled.");
        }
        if (r == PasswordVerificationResult.SuccessRehashNeeded) u.PasswordHash = _hasher.HashPassword(u, password);
        u.FailedCount = 0; u.LockedUntilUtc = null; u.LastLoginUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return (u, null);
    }

    public async Task<string?> CreateAsync(string? name, string? password, string? role, IEnumerable<string>? perms, string? email, CancellationToken ct)
    {
        if (CheckName(name) is { } e1) return e1;
        if (CheckPassword(password) is { } e2) return e2;
        if (await FindAsync(name!, ct) is not null) return "That user name is taken.";
        var u = new HostUser { UserName = name!.Trim(), Role = role == "Admin" ? "Admin" : "User", Permissions = CleanPermissions(perms), Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim() };
        u.PasswordHash = _hasher.HashPassword(u, password!);
        _db.Users.Add(u); await _db.SaveChangesAsync(ct);
        return null;
    }

    public async Task<string?> UpdateAsync(int id, string? role, IEnumerable<string>? perms, string? email, bool enabled, CancellationToken ct)
    {
        var u = await _db.Users.FirstOrDefaultAsync(x => x.Id == id, ct); if (u is null) return "User not found.";
        var newRole = role == "Admin" ? "Admin" : "User";
        if (u.Role == "Admin" && u.Enabled && (newRole != "Admin" || !enabled) && await LastAdminAsync(u.Id, ct)) return "The last active administrator cannot be demoted or disabled.";
        u.Role = newRole; u.Permissions = CleanPermissions(perms); u.Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim(); u.Enabled = enabled; u.SecurityStamp = HostUser.NewStamp();
        await _db.SaveChangesAsync(ct); return null;
    }

    public async Task<string?> SetPasswordAsync(string name, string? password, CancellationToken ct)
    {
        if (CheckPassword(password) is { } e) return e;
        var u = await FindAsync(name, ct); if (u is null) return "User not found.";
        u.PasswordHash = _hasher.HashPassword(u, password!); u.SecurityStamp = HostUser.NewStamp(); u.FailedCount = 0; u.LockedUntilUtc = null;
        await _db.SaveChangesAsync(ct); return null;
    }

    public async Task<string?> DeleteAsync(int id, CancellationToken ct)
    {
        var u = await _db.Users.FirstOrDefaultAsync(x => x.Id == id, ct); if (u is null) return "User not found.";
        if (u.Role == "Admin" && u.Enabled && await LastAdminAsync(u.Id, ct)) return "The last active administrator cannot be deleted.";
        _db.Users.Remove(u); await _db.SaveChangesAsync(ct); return null;
    }

    private async Task<bool> LastAdminAsync(int exceptId, CancellationToken ct) => !await _db.Users.AnyAsync(x => x.Id != exceptId && x.Role == "Admin" && x.Enabled, ct);

    public static ClaimsPrincipal Principal(HostUser u, string scheme)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, u.UserName), new(ClaimTypes.Role, u.Role), new("uid", u.Id.ToString()), new("stamp", u.SecurityStamp) };
        if (u.Email is not null) claims.Add(new(ClaimTypes.Email, u.Email));
        foreach (var p in (u.Permissions ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)) claims.Add(new("perm", p));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, scheme));
    }

    /// <summary>True while the cookie's user still exists, is enabled and has the same stamp.</summary>
    public async Task<bool> StillValidAsync(ClaimsPrincipal p, CancellationToken ct)
    {
        if (!int.TryParse(p.FindFirst("uid")?.Value, out var id) || id <= 0) return false;
        var stamp = p.FindFirst("stamp")?.Value;
        return await _db.Users.AsNoTracking().AnyAsync(u => u.Id == id && u.Enabled && u.SecurityStamp == stamp, ct);
    }
}

/// <summary>E-mail of a user for notifications: the account's e-mail address.</summary>
public sealed class HostUserDirectory : IZukUserDirectory
{
    private readonly IServiceScopeFactory _scopes;
    public HostUserDirectory(IServiceScopeFactory scopes) => _scopes = scopes;
    public async Task<string?> EmailOfAsync(string? userName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userName)) return null;
        using var s = _scopes.CreateScope();
        var n = userName.Trim().ToLower();
        return await s.ServiceProvider.GetRequiredService<HostDbContext>().Users.AsNoTracking().Where(u => u.UserName.ToLower() == n && u.Email != null).Select(u => u.Email).FirstOrDefaultAsync(ct);
    }
}
