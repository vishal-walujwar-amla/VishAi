using System.Security.Claims;
using Azure;
using Azure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.AzureStorage;

public sealed record AzsAccountBody(string? Name, string? AuthKind, string? Secret, string? AccountName, string? Endpoint, string? TenantId, string? ClientId,
    string? Subscription, string? ResourceGroup, string? Region, string? Environment, string? AllowedRoles, bool? Enabled);

/// <summary>Accounts, explorer operations, policies, classification rules and the storage audit. Every change and every refusal is audited.</summary>
public sealed class AzsService
{
    private readonly AppDbContext _db;
    private readonly IAzsStoreFactory _stores;
    private readonly ConnectionProtector _protector;
    private readonly AzureStorageOptions _opt;
    private readonly ILogger<AzsService> _log;

    public AzsService(AppDbContext db, IAzsStoreFactory stores, ConnectionProtector protector, IOptions<AzureStorageOptions> opt, ILogger<AzsService> log)
    { _db = db; _stores = stores; _protector = protector; _opt = opt.Value; _log = log; }

    public AzureStorageOptions Options => _opt;

    // ---------------------------------------------------------------- audit

    public async Task AuditAsync(ClaimsPrincipal? user, AzsAccount? a, string? container, string? blob, string op, bool ok, string? detail = null, string? error = null, int? jobId = null, long? runId = null)
    {
        var e = new AzsAuditEntry
        {
            UserName = Clip(user?.Identity?.Name ?? "system", 256), Role = Clip(user?.FindFirst(ClaimTypes.Role)?.Value, 100), AccountId = a?.Id, AccountName = Clip(a?.Name, 100),
            Container = Clip(container, 100), BlobName = Clip(blob, 1024), Operation = Clip(op, 40)!, Success = ok, Detail = Clip(detail, 2000), Error = Clip(error, 1000), JobId = jobId, RunId = runId
        };
        _db.AzsAudit.Add(e);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (Exception ex) { _db.Entry(e).State = EntityState.Detached; _log.LogError(ex, "Storage audit row could not be written ({Op}).", op); }
    }

    public static string? Clip(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n];

    /// <summary>A safe message for an Azure failure: status and error code, never request headers or secrets.</summary>
    public static string Friendly(Exception ex) => ex switch
    {
        RequestFailedException r => r.Status switch
        {
            0 => "Azure Storage could not be reached (network, DNS or firewall).",
            401 or 403 => $"Azure refused the request ({r.Status} {r.ErrorCode}): the credential lacks the permission, has expired, or the storage firewall blocks this server.",
            404 => $"Not found ({r.ErrorCode}).",
            409 => $"Azure refused it: {r.ErrorCode}.",
            412 => $"The file changed or is leased ({r.ErrorCode}).",
            _ => $"Azure Storage error {r.Status} {r.ErrorCode}."
        },
        CredentialUnavailableException => "No managed identity is available on this host.",
        AuthenticationFailedException a => "Microsoft Entra sign-in failed: " + FirstLine(a.Message),
        AzsException z => z.Message,
        HttpRequestException => "Azure Storage could not be reached (network, DNS or firewall).",
        TaskCanceledException or OperationCanceledException => "The request to Azure Storage timed out.",
        FormatException or ArgumentException => "The connection settings are not valid: " + FirstLine(ex.Message),
        _ => "Unexpected error: " + FirstLine(ex.Message)
    };
    private static string FirstLine(string m) { var l = m.Split('\n')[0].Trim(); return l.Length > 300 ? l[..300] : l; }

    // ---------------------------------------------------------------- accounts

    public static object Dto(AzsAccount a)
    {
        var (tier, red) = AzsLogic.Sku(a.SkuName);
        return new
        {
            a.Id, a.Name, a.AuthKind, a.AccountName, a.Endpoint, a.TenantId, a.ClientId, a.SecretHint, a.SecretUpdatedUtc, a.Enabled, a.Subscription, a.ResourceGroup, a.Region,
            a.Environment, a.AllowedRoles, a.SkuName, performanceTier = tier, redundancy = red, a.AccountKind, a.HierarchicalNamespace, a.SoftDeleteEnabled, a.SoftDeleteDays,
            a.LastCheckUtc, a.LastOkUtc, a.LastError, a.CreatedBy, a.CreatedUtc, a.ModifiedBy, a.ModifiedUtc,
            health = !a.Enabled ? "disabled" : a.LastCheckUtc is null ? "unchecked" : a.LastError is null ? "ok" : "error"
        };
    }

    public async Task<List<AzsAccount>> AccountsAsync(ClaimsPrincipal user, CancellationToken ct) =>
        (await _db.AzsAccounts.AsNoTracking().OrderBy(a => a.Name).ToListAsync(ct)).Where(a => AzsRights.CanUse(user, a)).ToList();

    /// <summary>The account if it exists, is enabled and this person may use it; otherwise an error people can read.</summary>
    public async Task<AzsAccount> AccountAsync(int id, ClaimsPrincipal user, CancellationToken ct, bool allowDisabled = false)
    {
        var a = await _db.AzsAccounts.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (a is null || !AzsRights.CanUse(user, a)) throw new AzsException("That storage account does not exist or is not available to your role.");
        if (!a.Enabled && !allowDisabled) throw new AzsException($"The storage account \"{a.Name}\" is switched off.");
        return a;
    }

    public IAzsStore Store(AzsAccount a) => _stores.Create(a);

    private static string? T(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Checks the body and copies it onto <paramref name="a"/>. A blank secret keeps the stored one (rotation = paste a new one).</summary>
    private List<string> Apply(AzsAccount a, AzsAccountBody b, bool isNew)
    {
        var e = new List<string>();
        var kind = T(b.AuthKind) ?? a.AuthKind;
        if (!AzsLogic.AuthKinds.Contains(kind)) e.Add("Choose how to connect.");
        if (string.IsNullOrWhiteSpace(b.Name) || b.Name.Trim().Length > 100) e.Add("Give the account a name (up to 100 characters).");
        var secret = T(b.Secret);
        var kindChanged = !isNew && kind != a.AuthKind;
        if (kind != "ManagedIdentity" && secret is null && (isNew || kindChanged)) e.Add(kind switch
        {
            "ConnectionString" => "Paste the connection string.", "AccountKey" => "Paste the account key.", "Sas" => "Paste the SAS token.", _ => "Paste the client secret."
        });
        string? accountName = T(b.AccountName);
        if (kind == "ConnectionString" && secret is not null)
        {
            var (n, err) = AzsLogic.ParseConnectionString(secret);
            if (err is not null) e.Add(err); else accountName = n;
        }
        if (kind != "ConnectionString")
        {
            var (_, err) = AzsLogic.Endpoint(accountName, T(b.Endpoint), _opt.AllowHttpEndpoints);
            if (err is not null) e.Add(err);
        }
        if (kind == "ServicePrincipal" && (T(b.TenantId) is null || T(b.ClientId) is null)) e.Add("A service principal needs the tenant id and the client id.");
        // A kept secret (SAS token, client secret) must never follow a changed endpoint, account or tenant: it would be sent to the new place.
        if (!isNew && !kindChanged && secret is null && kind is "Sas" or "ServicePrincipal" or "AccountKey" &&
            (!string.Equals(T(b.Endpoint), a.Endpoint, StringComparison.OrdinalIgnoreCase) || !string.Equals(accountName, a.AccountName, StringComparison.OrdinalIgnoreCase) ||
             (kind == "ServicePrincipal" && (!string.Equals(T(b.TenantId), a.TenantId, StringComparison.OrdinalIgnoreCase) || !string.Equals(T(b.ClientId), a.ClientId, StringComparison.OrdinalIgnoreCase)))))
            e.Add("You changed where the secret is sent (endpoint, account, tenant or client). Paste the secret again.");
        if (kind == "Sas" && secret is not null && !secret.Contains("sig=", StringComparison.OrdinalIgnoreCase)) e.Add("That does not look like a SAS token (no sig=).");
        if (e.Count > 0) return e;

        a.Name = b.Name!.Trim(); a.AuthKind = kind; a.AccountName = accountName; a.Endpoint = kind == "ConnectionString" ? null : T(b.Endpoint);
        a.TenantId = kind == "ServicePrincipal" ? T(b.TenantId) : null; a.ClientId = kind is "ServicePrincipal" or "ManagedIdentity" ? T(b.ClientId) : null;
        a.Subscription = Clip(T(b.Subscription), 200); a.ResourceGroup = Clip(T(b.ResourceGroup), 200); a.Region = Clip(T(b.Region), 100); a.Environment = Clip(T(b.Environment), 50);
        a.AllowedRoles = Clip(T(b.AllowedRoles), 500); a.Enabled = b.Enabled ?? a.Enabled;
        if (kind == "ManagedIdentity") { a.SecretProtected = null; a.SecretHint = null; }
        else if (secret is not null)
        {
            a.SecretProtected = _protector.Protect(secret); a.SecretHint = kind == "ConnectionString" ? AzsLogic.Hint(KeyOf(secret)) : AzsLogic.Hint(secret);
            a.SecretUpdatedUtc = DateTime.UtcNow;
        }
        return e;
    }
    private static string KeyOf(string cs) => cs.Split(';').Select(p => p.Split('=', 2)).Where(p => p.Length == 2 && p[0].Trim() is "AccountKey" or "SharedAccessSignature").Select(p => p[1]).FirstOrDefault() ?? cs;

    public async Task<(AzsAccount? Account, List<string> Errors)> SaveAccountAsync(int? id, AzsAccountBody b, ClaimsPrincipal user, CancellationToken ct)
    {
        var a = id is null ? new AzsAccount { CreatedBy = user.Identity?.Name } : await _db.AzsAccounts.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (a is null) return (null, new() { "That storage account does not exist." });
        var rotated = id is not null && T(b.Secret) is not null;
        var errors = Apply(a, b, id is null);
        if (errors.Count == 0 && await _db.AzsAccounts.AnyAsync(x => x.Name == a.Name && x.Id != a.Id, ct)) errors.Add("Another account already has that name.");
        if (errors.Count > 0) { if (id is not null) _db.Entry(a).State = EntityState.Unchanged; return (null, errors); }
        if (id is null) _db.AzsAccounts.Add(a); else { a.ModifiedBy = user.Identity?.Name; a.ModifiedUtc = DateTime.UtcNow; }
        a.LastError = null; a.LastCheckUtc = null;
        await _db.SaveChangesAsync(ct);
        await AuditAsync(user, a, null, null, id is null ? "AccountAdd" : rotated ? "AccountRotateSecret" : "AccountEdit", true, $"auth {a.AuthKind}");
        return (a, errors);
    }

    /// <summary>Tests a saved account (and records the result) or an unsaved body (the wizard).</summary>
    public async Task<object> TestAsync(int? id, AzsAccountBody? b, ClaimsPrincipal user, CancellationToken ct)
    {
        AzsAccount a; IAzsStore store;
        if (id is { } i) { a = await AccountAsync(i, user, ct, allowDisabled: true); store = _stores.Create(a); }
        else
        {
            a = new AzsAccount(); var errors = Apply(a, b ?? new(null, null, null, null, null, null, null, null, null, null, null, null, null), true);
            if (errors.Count > 0) return new { ok = false, error = string.Join(" ", errors) };
            store = _stores.Create(a, T(b!.Secret));
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var info = await store.InfoAsync(cts.Token);
            if (id is not null)
            {
                a.SkuName = info.SkuName ?? a.SkuName; a.AccountKind = info.AccountKind ?? a.AccountKind; a.HierarchicalNamespace = info.Hns ?? a.HierarchicalNamespace;
                a.SoftDeleteEnabled = info.SoftDelete ?? a.SoftDeleteEnabled; a.SoftDeleteDays = info.SoftDeleteDays ?? a.SoftDeleteDays;
                a.LastCheckUtc = a.LastOkUtc = DateTime.UtcNow; a.LastError = null; a.AccountName ??= store.AccountName;
                await _db.SaveChangesAsync(CancellationToken.None);
                await AuditAsync(user, a, null, null, "AccountTest", true, $"{info.Containers} container(s)");
            }
            var (tier, red) = AzsLogic.Sku(info.SkuName);
            return new { ok = true, account = store.AccountName, info.SkuName, performanceTier = tier, redundancy = red, info.AccountKind, hns = info.Hns, softDelete = info.SoftDelete,
                softDeleteDays = info.SoftDeleteDays, containers = info.Containers, notes = info.Notes, canCreateLinks = store.CanMintSas };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var msg = Friendly(ex);
            if (id is not null)
            {
                a.LastCheckUtc = DateTime.UtcNow; a.LastError = Clip(msg, 1000);
                await _db.SaveChangesAsync(CancellationToken.None);
                await AuditAsync(user, a, null, null, "AccountTest", false, error: msg);
            }
            return new { ok = false, error = msg };
        }
    }

    public async Task SetEnabledAsync(int id, bool enabled, ClaimsPrincipal user, CancellationToken ct)
    {
        var a = await AccountAsync(id, user, ct, allowDisabled: true);
        a.Enabled = enabled; a.ModifiedBy = user.Identity?.Name; a.ModifiedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        await AuditAsync(user, a, null, null, enabled ? "AccountEnable" : "AccountDisable", true);
    }

    /// <summary>Removes the connection only (nothing in Azure changes). Refused while jobs use it.</summary>
    public async Task RemoveAccountAsync(int id, string? confirm, ClaimsPrincipal user, CancellationToken ct)
    {
        var a = await AccountAsync(id, user, ct, allowDisabled: true);
        if (!string.Equals(confirm?.Trim(), a.Name, StringComparison.Ordinal)) throw new AzsException("Type the account's name to remove it.");
        if (await _db.AzsJobs.AnyAsync(j => j.AccountId == id && !j.IsArchived, ct)) throw new AzsException("Storage jobs still use this account. Remove those jobs first.");
        if (await _db.AzsRuns.AnyAsync(r => r.AccountId == id && r.Active, ct)) throw new AzsException("A run on this account is still active.");
        _db.AzsAccounts.Remove(a);
        await _db.SaveChangesAsync(ct);
        await AuditAsync(user, a, null, null, "AccountRemove", true, "connection removed; nothing in Azure was changed");
    }

    /// <summary>Copies the backup destinations (Backups › Settings) in as accounts, skipping names already present. Secrets are re-encrypted, never shown.</summary>
    public async Task<int> ImportBackupDestinationsAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var names = (await _db.AzsAccounts.Select(a => a.Name).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var n = 0;
        foreach (var d in await _db.BackupStorageAccounts.AsNoTracking().ToListAsync(ct))
        {
            if (names.Contains(d.Name)) continue;
            string cs; try { cs = _protector.Unprotect(d.ConnectionProtected); } catch { continue; }
            var (acct, err) = AzsLogic.ParseConnectionString(cs);
            if (err is not null) continue;
            var a = new AzsAccount
            {
                Name = Clip(d.Name, 100)!, AuthKind = "ConnectionString", AccountName = acct, SecretProtected = _protector.Protect(cs), SecretHint = AzsLogic.Hint(KeyOf(cs)),
                SecretUpdatedUtc = DateTime.UtcNow, CreatedBy = user.Identity?.Name, Environment = "Backups"
            };
            _db.AzsAccounts.Add(a); await _db.SaveChangesAsync(ct); names.Add(a.Name); n++;
            await AuditAsync(user, a, null, null, "AccountImport", true, "imported from Backups › Settings");
        }
        return n;
    }

    // ---------------------------------------------------------------- explorer

    public async Task<object> ContainersAsync(int id, string? prefix, string? next, ClaimsPrincipal user, CancellationToken ct)
    {
        var a = await AccountAsync(id, user, ct);
        var page = await Store(a).ContainersAsync(prefix, next, 200, ct);
        return new { items = page.Items, next = page.Next };
    }

    public async Task<object> ListAsync(int id, string container, string? prefix, bool flat, string? next, int size, ClaimsPrincipal user, CancellationToken ct)
    {
        var a = await AccountAsync(id, user, ct); Container(container);
        var l = await Store(a).ListAsync(container, string.IsNullOrEmpty(prefix) ? null : prefix, flat, next, Math.Clamp(size, 10, 1000), ct);
        var now = DateTime.UtcNow;
        var rules = await _db.AzsClassRules.AsNoTracking().ToListAsync(ct);
        return new
        {
            folders = l.Folders, next = l.Next,
            items = l.Items.Select(i =>
            {
                var c = AzsLogic.Classify(i.Container, i.Name, rules, a.Id);
                return new { i.Name, file = AzsLogic.FileName(i.Name), i.Size, i.ContentType, i.BlobType, i.LastModifiedUtc, i.CreatedUtc, i.ETag, i.Tier, i.LeaseState, i.LegalHold,
                    i.ImmutableUntilUtc, protection = i.Protection(now), backup = c.Category, i.TagCount, metadataCount = i.Metadata?.Count ?? 0 };
            })
        };
    }

    public async Task<object?> PropertiesAsync(int id, string container, string name, ClaimsPrincipal user, CancellationToken ct)
    {
        var a = await AccountAsync(id, user, ct); Container(container);
        var p = await Store(a).PropertiesAsync(container, name, ct);
        if (p is null) return null;
        var rules = await _db.AzsClassRules.AsNoTracking().ToListAsync(ct);
        var c = AzsLogic.Classify(container, name, rules, a.Id);
        return new { item = p, protection = p.Protection(DateTime.UtcNow), backup = c.Category, backupSet = c.SetKey, backupReason = c.Reason, canCreateLinks = Store(a).CanMintSas };
    }

    public static void Container(string? c) { if (!AzsLogic.IsContainerName(c)) throw new AzsException("That is not a valid container name."); }

    /// <summary>Scans up to the search limit and returns at most 500 matches, saying how far it got.</summary>
    public async Task<object> SearchAsync(int id, string? container, string? q, string? ext, long? minSize, long? maxSize, DateTime? after, DateTime? before, ClaimsPrincipal user, CancellationToken ct)
    {
        var a = await AccountAsync(id, user, ct); var store = Store(a);
        var containers = new List<string>();
        if (!string.IsNullOrWhiteSpace(container)) { Container(container); containers.Add(container); }
        else { string? next = null; do { var p = await store.ContainersAsync(null, next, 500, ct); containers.AddRange(p.Items.Select(x => x.Name)); next = p.Next; } while (next is not null && containers.Count < 5000); }
        var exts = AzsLogic.ExtList(ext); var needle = (q ?? "").Trim();
        var pattern = needle.Contains('*') || needle.Contains('?') ? needle : null;
        var found = new List<object>(); long scanned = 0; var limited = false;
        foreach (var c in containers)
        {
            await foreach (var i in store.ScanAsync(c, null, ct))
            {
                if (++scanned > _opt.SearchScanLimit) { limited = true; break; }
                if (pattern is not null ? !AzsLogic.Like(pattern, AzsLogic.FileName(i.Name)) : needle.Length > 0 && !i.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
                if (exts.Count > 0 && !exts.Contains(AzsLogic.Extension(i.Name))) continue;
                if (minSize is { } mn && i.Size < mn || maxSize is { } mx && i.Size > mx) continue;
                if (after is { } af && i.LastModifiedUtc < af.ToUniversalTime() || before is { } bf && i.LastModifiedUtc > bf.ToUniversalTime()) continue;
                found.Add(new { container = c, i.Name, file = AzsLogic.FileName(i.Name), i.Size, i.LastModifiedUtc, i.Tier, i.ETag, i.ContentType });
                if (found.Count >= 500) { limited = true; break; }
            }
            if (limited) break;
        }
        return new { items = found, scanned, limited, containers = containers.Count, note = limited ? $"Stopped after {scanned:N0} files or 500 matches; narrow the search (container, name, extension)." : null };
    }

    // ---------------------------------------------------------------- policies and rules

    public async Task<HashSet<int>> UsableAccountIdsAsync(ClaimsPrincipal user, CancellationToken ct) => (await AccountsAsync(user, ct)).Select(a => a.Id).ToHashSet();

    private async Task CheckScopeAsync(int? accountId, ClaimsPrincipal user, CancellationToken ct)
    {
        if (accountId is { } id && !(await UsableAccountIdsAsync(user, ct)).Contains(id)) throw new AzsException("That storage account does not exist or is not available to your role.");
    }

    public Task<List<AzsPolicy>> PoliciesAsync(CancellationToken ct) => _db.AzsPolicies.AsNoTracking().OrderBy(p => p.Priority).ThenBy(p => p.Id).ToListAsync(ct);
    public Task<List<AzsClassRule>> RulesAsync(CancellationToken ct) => _db.AzsClassRules.AsNoTracking().OrderBy(r => r.Seq).ThenBy(r => r.Id).ToListAsync(ct);

    public async Task<List<string>> SavePolicyAsync(AzsPolicy b, ClaimsPrincipal user, CancellationToken ct)
    {
        b.Name = (b.Name ?? "").Trim(); b.ContainerPattern = T(b.ContainerPattern); b.PathPattern = T(b.PathPattern); b.Extensions = T(b.Extensions); b.Categories = T(b.Categories);
        var e = AzsLogic.ValidatePolicy(b);
        if (b.AccountId is { } aid && !await _db.AzsAccounts.AnyAsync(a => a.Id == aid, ct)) e.Add("That account does not exist.");
        if (e.Count > 0) return e;
        await CheckScopeAsync(b.AccountId, user, ct);
        AzsPolicy p;
        if (b.Id == 0) { p = new AzsPolicy(); _db.AzsPolicies.Add(p); }
        else { p = await _db.AzsPolicies.FirstOrDefaultAsync(x => x.Id == b.Id, ct) ?? throw new AzsException("That policy does not exist."); await CheckScopeAsync(p.AccountId, user, ct); }
        p.Name = Clip(b.Name, 100)!; p.Enabled = b.Enabled; p.Priority = b.Priority; p.AccountId = b.AccountId; p.ContainerPattern = Clip(b.ContainerPattern, 200); p.PathPattern = Clip(b.PathPattern, 400);
        p.Extensions = Clip(b.Extensions, 200); p.Categories = Clip(b.Categories, 200); p.Protect = b.Protect; p.KeepDays = b.KeepDays; p.KeepWeeks = b.KeepWeeks; p.KeepMonths = b.KeepMonths;
        p.KeepYears = b.KeepYears; p.KeepLatest = b.KeepLatest; p.ModifiedBy = user.Identity?.Name; p.ModifiedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        await AuditAsync(user, null, p.ContainerPattern, null, b.Id == 0 ? "PolicyAdd" : "PolicyEdit", true, $"{p.Name}: {(p.Protect ? "protect" : $"days {p.KeepDays}, weeks {p.KeepWeeks}, months {p.KeepMonths}, years {p.KeepYears}, latest {p.KeepLatest}")}");
        return e;
    }

    public async Task DeletePolicyAsync(int id, ClaimsPrincipal user, CancellationToken ct)
    {
        var p = await _db.AzsPolicies.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new AzsException("That policy does not exist.");
        await CheckScopeAsync(p.AccountId, user, ct);
        _db.AzsPolicies.Remove(p); await _db.SaveChangesAsync(ct);
        await AuditAsync(user, null, null, null, "PolicyRemove", true, p.Name);
    }

    public async Task<List<string>> SaveRuleAsync(AzsClassRule b, ClaimsPrincipal user, CancellationToken ct)
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(b.Name)) e.Add("Give the rule a name.");
        if (b.Category != AzsCategories.NotBackup && !AzsCategories.All.Contains(b.Category)) e.Add("Choose a category.");
        if (T(b.ContainerPattern) is null && T(b.PathPattern) is null && T(b.Extensions) is null) e.Add("Give at least a container, path or extension to match.");
        if (e.Count > 0) return e;
        await CheckScopeAsync(b.AccountId, user, ct);
        AzsClassRule r;
        if (b.Id == 0) { r = new AzsClassRule(); _db.AzsClassRules.Add(r); }
        else { r = await _db.AzsClassRules.FirstOrDefaultAsync(x => x.Id == b.Id, ct) ?? throw new AzsException("That rule does not exist."); await CheckScopeAsync(r.AccountId, user, ct); }
        r.Name = Clip(b.Name.Trim(), 100)!; r.Seq = b.Seq; r.Enabled = b.Enabled; r.AccountId = b.AccountId; r.ContainerPattern = Clip(T(b.ContainerPattern), 200);
        r.PathPattern = Clip(T(b.PathPattern), 400); r.Extensions = Clip(T(b.Extensions), 200); r.Category = b.Category; r.ModifiedBy = user.Identity?.Name; r.ModifiedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        await AuditAsync(user, null, null, null, b.Id == 0 ? "ClassRuleAdd" : "ClassRuleEdit", true, $"{r.Name} → {r.Category}");
        return e;
    }

    public async Task DeleteRuleAsync(int id, ClaimsPrincipal user, CancellationToken ct)
    {
        var r = await _db.AzsClassRules.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new AzsException("That rule does not exist.");
        await CheckScopeAsync(r.AccountId, user, ct);
        _db.AzsClassRules.Remove(r); await _db.SaveChangesAsync(ct);
        await AuditAsync(user, null, null, null, "ClassRuleRemove", true, r.Name);
    }

    /// <summary>
    /// The live backup inventory of one container (up to <paramref name="limit"/> files) with the retention decision of each backup.
    /// Larger containers are scanned by a background preview run.
    /// </summary>
    public async Task<object> BackupInventoryAsync(int id, string container, string? prefix, ClaimsPrincipal user, CancellationToken ct, int limit = 20_000)
    {
        var a = await AccountAsync(id, user, ct); Container(container);
        var files = new List<AzsFile>(); var now = DateTime.UtcNow; var truncated = false;
        await foreach (var i in Store(a).ScanAsync(container, prefix, ct)) { if (files.Count >= limit) { truncated = true; break; } files.Add(i.ToFile(now)); }
        var plan = AzsLogic.Plan(files, await PoliciesAsync(ct), a.Id, now, await RulesAsync(ct));
        var backups = plan.Items.Where(d => d.Class.Category is not null).ToList();
        var policies = await PoliciesAsync(ct);
        var uncovered = backups.Where(d => d.Reason == "no retention policy covers it").Select(d => d.Class.SetKey).Distinct().Count();
        return new
        {
            scanned = files.Count, truncated, limit, backups = backups.Count, bytes = backups.Sum(d => d.File.Size),
            eligible = backups.Count(d => d.Decision == "Delete"), eligibleBytes = backups.Where(d => d.Decision == "Delete").Sum(d => d.File.Size),
            protectedCount = backups.Count(d => d.Decision == "Protected"), kept = backups.Count(d => d.Decision == "Keep"), uncoveredSets = uncovered, conflicts = plan.Conflicts, policies = policies.Count,
            categories = backups.GroupBy(d => d.Class.Category).Select(g => new { category = g.Key, count = g.Count(), bytes = g.Sum(d => d.File.Size), newest = g.Max(d => d.File.When), oldest = g.Min(d => d.File.When) }),
            sets = backups.GroupBy(d => d.Class.SetKey).Select(g => new
            {
                set = g.Key, database = g.First().Class.Database, count = g.Count(), bytes = g.Sum(d => d.File.Size),
                lastFull = g.Where(d => d.Class.Category == AzsCategories.Full).Select(d => (DateTime?)d.File.When).Max(),
                lastDiff = g.Where(d => d.Class.Category == AzsCategories.Differential).Select(d => (DateTime?)d.File.When).Max(),
                lastLog = g.Where(d => d.Class.Category == AzsCategories.Log).Select(d => (DateTime?)d.File.When).Max(),
                lastAny = g.Max(d => d.File.When), eligible = g.Count(d => d.Decision == "Delete")
            }).OrderBy(s => s.set).Take(1000),
            items = backups.OrderByDescending(d => d.File.When).Take(2000).Select(d => new
            {
                d.File.Name, d.File.Size, when = d.File.When, d.File.LastModifiedUtc, d.File.ETag, category = d.Class.Category, set = d.Class.SetKey, database = d.Class.Database,
                ageDays = Math.Round((now - d.File.When).TotalDays, 1), d.Decision, d.Reason
            })
        };
    }
}
