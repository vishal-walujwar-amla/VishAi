using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Toolkit;

/// <summary>What one person may do in the Server Vault and the Query window. Administrators may do everything; anyone else only what a grant says.</summary>
public sealed record VaultRights(bool Admin, bool CanOpen, bool CanRun, bool CanReveal, string[] Sheets)
{
    public static readonly VaultRights None = new(false, false, false, false, Array.Empty<string>());

    /// <summary>Pure rule, unit-tested. A grant with no sheets listed covers every sheet.</summary>
    public static VaultRights Resolve(bool isAdmin, VaultGrant? grant)
    {
        if (isAdmin) return new VaultRights(true, true, true, true, Array.Empty<string>());
        if (grant is null) return None;
        var sheets = ServerVault.SplitSheets(grant.Sheets);
        return new VaultRights(false, true, grant.CanRun, grant.CanReveal, sheets);
    }

    public bool SeesSheet(string sheet) => CanOpen && (Admin || Sheets.Length == 0 || Sheets.Contains(sheet, StringComparer.OrdinalIgnoreCase));
}

public sealed record VaultServerDto(int Id, string Sheet, string Name, string Host, string? Database, string? UserName, bool HasPassword, string? Environment, string? Notes, bool AllowChanges, bool TrustCert, DateTime UpdatedUtc, string? UpdatedBy);
public sealed record VaultSaveBody(int? Id, string? Sheet, string? Name, string? Host, string? Database, string? UserName, string? Password, string? Environment, string? Notes, bool AllowChanges, bool TrustCert);
public sealed record VaultGrantBody(string? UserName, bool CanRun, bool CanReveal, string? Sheets);

/// <summary>Stores server details and credentials (encrypted) for the administrators and the people they choose, and turns an entry into a guarded connection.</summary>
public sealed class ServerVault
{
    public const int MaxServers = 500;
    private static readonly Regex SheetRule = new(@"^[A-Za-z0-9][A-Za-z0-9 ._-]{0,29}$", RegexOptions.Compiled);
    private static readonly Regex HostRule = new(@"^[A-Za-z0-9_.\-\\,:\[\]]{1,200}$", RegexOptions.Compiled);
    public static readonly string[] DefaultSheets = { "9x", "10x" };

    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector;
    public ServerVault(AppDbContext db, ConnectionProtector protector) { _db = db; _protector = protector; }

    public static string[] SplitSheets(string? csv) =>
        (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(s => SheetRule.IsMatch(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public async Task<VaultRights> RightsAsync(string? user, bool isAdmin, CancellationToken ct)
    {
        if (isAdmin) return VaultRights.Resolve(true, null);
        var name = user ?? "";
        var grant = await _db.VaultGrants.AsNoTracking().FirstOrDefaultAsync(g => g.UserName == name, ct);
        return VaultRights.Resolve(false, grant);
    }

    public async Task<List<VaultServerDto>> ListAsync(VaultRights rights, CancellationToken ct)
    {
        if (!rights.CanOpen) return new();
        var all = await _db.VaultServers.AsNoTracking().OrderBy(s => s.Sheet).ThenBy(s => s.Name).ToListAsync(ct);
        return all.Where(s => rights.SeesSheet(s.Sheet)).Select(ToDto).ToList();
    }

    public static VaultServerDto ToDto(VaultServer s) =>
        new(s.Id, s.Sheet, s.Name, s.Host, s.DatabaseName, s.UserName, !string.IsNullOrEmpty(s.PasswordProtected), s.Environment, s.Notes, s.AllowChanges, s.TrustCert, s.UpdatedUtc, s.UpdatedBy);

    public Task<VaultServer?> GetAsync(int id, CancellationToken ct) => _db.VaultServers.FirstOrDefaultAsync(s => s.Id == id, ct);

    /// <summary>Creates or updates an entry. A blank password on an existing entry keeps the saved one. Returns an error text or null.</summary>
    public async Task<(string? Error, int Id)> SaveAsync(VaultSaveBody b, string? user, CancellationToken ct)
    {
        var sheet = (b.Sheet ?? "").Trim();
        var name = (b.Name ?? "").Trim();
        var host = (b.Host ?? "").Trim();
        if (!SheetRule.IsMatch(sheet)) return ("Pick a sheet such as 9x or 10x (letters, digits, space . _ - only, 30 characters at most).", 0);
        if (name.Length is 0 or > 100) return ("Give the server a name (100 characters at most).", 0);
        if (!HostRule.IsMatch(host)) return ("The host may contain letters, digits and . _ - \\ , : [ ] only (for example sql01\\INST or 10.0.0.5,1433).", 0);
        if (string.IsNullOrWhiteSpace(b.UserName)) return ("Enter the SQL login name (Windows sign-in is not offered here).", 0);
        if ((b.UserName ?? "").Length > 128 || (b.Database ?? "").Length > 128 || (b.Notes ?? "").Length > 2000 || (b.Environment ?? "").Length > 40) return ("A field is too long.", 0);
        if (!string.IsNullOrWhiteSpace(b.Database) && !MonitorTargets.IsValidDatabaseName(b.Database)) return ("That database name is not valid.", 0);

        VaultServer e;
        if (b.Id is int id)
        {
            e = await _db.VaultServers.FirstOrDefaultAsync(s => s.Id == id, ct) ?? new VaultServer();
            if (e.Id == 0) return ("That server no longer exists.", 0);
        }
        else
        {
            if (await _db.VaultServers.CountAsync(ct) >= MaxServers) return ($"The vault holds {MaxServers} servers at most.", 0);
            _db.VaultServers.Add(e = new VaultServer());
        }
        e.Sheet = sheet; e.Name = name; e.Host = host;
        e.DatabaseName = string.IsNullOrWhiteSpace(b.Database) ? null : b.Database.Trim();
        e.UserName = string.IsNullOrWhiteSpace(b.UserName) ? null : b.UserName.Trim();
        if (!string.IsNullOrEmpty(b.Password)) e.PasswordProtected = _protector.Protect(b.Password);
        e.Environment = string.IsNullOrWhiteSpace(b.Environment) ? null : b.Environment.Trim();
        e.Notes = string.IsNullOrWhiteSpace(b.Notes) ? null : b.Notes.Trim();
        e.AllowChanges = b.AllowChanges; e.TrustCert = b.TrustCert;
        e.UpdatedUtc = DateTime.UtcNow; e.UpdatedBy = user;
        await _db.SaveChangesAsync(ct);
        return (null, e.Id);
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken ct)
    {
        var e = await _db.VaultServers.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (e is null) return false;
        _db.VaultServers.Remove(e);
        await _db.SaveChangesAsync(ct);
        return true;
    }

    public string? RevealPassword(VaultServer s)
    {
        if (string.IsNullOrEmpty(s.PasswordProtected)) return null;
        try { return _protector.Unprotect(s.PasswordProtected); }
        catch { return null; }
    }

    /// <summary>
    /// Builds the guarded target for an entry. Built from separate fields through <see cref="SqlConnectionStringBuilder"/>, never from free text,
    /// so a value can not add its own connection-string options. Negative ids keep vault entries apart from registered servers in the audit.
    /// </summary>
    public MonitorTarget ToTarget(VaultServer s)
    {
        var b = new SqlConnectionStringBuilder
        {
            DataSource = s.Host, ApplicationName = "VishAi Toolkit", ConnectTimeout = 15, Encrypt = SqlConnectionEncryptOption.Mandatory, TrustServerCertificate = s.TrustCert
        };
        if (!string.IsNullOrWhiteSpace(s.DatabaseName)) b.InitialCatalog = s.DatabaseName;
        if (!string.IsNullOrWhiteSpace(s.UserName)) { b.UserID = s.UserName; b.Password = RevealPassword(s) ?? ""; }
        else b.IntegratedSecurity = true;
        return new MonitorTarget(-s.Id, s.Name, "Vault · " + s.Sheet, b, s.AllowChanges, false);
    }

    // ---------------------------------------------------------------- access grants
    public async Task<List<VaultGrant>> GrantsAsync(CancellationToken ct) => await _db.VaultGrants.AsNoTracking().OrderBy(g => g.UserName).ToListAsync(ct);

    public async Task<string?> SaveGrantAsync(VaultGrantBody b, string? admin, CancellationToken ct)
    {
        var name = (b.UserName ?? "").Trim();
        if (name.Length is 0 or > 100) return "Choose a user.";
        var sheets = ServerVault.SplitSheets(b.Sheets);
        var g = await _db.VaultGrants.FirstOrDefaultAsync(x => x.UserName == name, ct);
        if (g is null) _db.VaultGrants.Add(g = new VaultGrant { UserName = name });
        g.CanRun = b.CanRun; g.CanReveal = b.CanReveal; g.Sheets = sheets.Length == 0 ? null : string.Join(",", sheets);
        g.GrantedBy = admin; g.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return null;
    }

    public async Task<bool> RemoveGrantAsync(string userName, CancellationToken ct)
    {
        var g = await _db.VaultGrants.FirstOrDefaultAsync(x => x.UserName == userName, ct);
        if (g is null) return false;
        _db.VaultGrants.Remove(g);
        await _db.SaveChangesAsync(ct);
        return true;
    }
}
