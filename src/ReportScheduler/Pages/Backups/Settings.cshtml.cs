using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services;

namespace ReportScheduler.Pages.Backups;

/// <summary>Storage accounts (where backups are written) and the Azure management credentials used for .bacpac exports.</summary>
public class SettingsModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector;

    public SettingsModel(AppDbContext db, ConnectionProtector protector) { _db = db; _protector = protector; }

    public class AccountInput
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        /// <summary>Blank keeps the saved value when editing.</summary>
        public string? Connection { get; set; }
        public string Container { get; set; } = "db-backups";
        public int LinkExpiryHours { get; set; } = 72;
    }

    public class AccessInput
    {
        public string? TenantId { get; set; }
        public string? ClientId { get; set; }
        /// <summary>Blank keeps the saved value.</summary>
        public string? ClientSecret { get; set; }
        public string? SubscriptionId { get; set; }
        public string? ResourceGroup { get; set; }
    }

    public record AccountRow(BackupStorageAccount Account, string AccountName, int JobCount);

    [BindProperty] public AccountInput Account { get; set; } = new();
    public class StagingInput { public string? Connection { get; set; } }

    [BindProperty] public AccessInput Access { get; set; } = new();
    [BindProperty] public StagingInput Staging { get; set; } = new();
    public bool HasStaging { get; private set; }
    public List<AccountRow> Accounts { get; private set; } = new();
    public bool HasClientSecret { get; private set; }
    public bool EditingAccount { get; private set; }
    public bool HasSavedConnection { get; private set; }

    public async Task OnGetAsync(int? edit, bool? add)
    {
        await LoadAsync();
        if (edit is int id && await _db.BackupStorageAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id) is { } a)
        {
            Account = new AccountInput { Id = a.Id, Name = a.Name, Container = a.Container, LinkExpiryHours = a.LinkExpiryHours };
            EditingAccount = true; HasSavedConnection = true;
        }
        else if (add == true || !Accounts.Any())
        {
            EditingAccount = true;   // show the form straight away when there is nothing yet
        }
    }

    // ---------- storage accounts ----------

    public async Task<IActionResult> OnPostSaveAccountAsync()
    {
        var existing = Account.Id > 0 ? await _db.BackupStorageAccounts.FirstOrDefaultAsync(a => a.Id == Account.Id) : null;
        await ValidateAccountAsync(existing);
        if (!ModelState.IsValid) return await ReshowAccountFormAsync(existing is not null);

        var row = existing ?? new BackupStorageAccount();
        row.Name = Account.Name!.Trim();
        row.Container = Account.Container.Trim().ToLowerInvariant();
        row.LinkExpiryHours = Account.LinkExpiryHours;
        if (!string.IsNullOrWhiteSpace(Account.Connection)) row.ConnectionProtected = _protector.Protect(Account.Connection.Trim());
        row.UpdatedUtc = DateTime.UtcNow;
        if (existing is null) _db.BackupStorageAccounts.Add(row);
        try { await _db.SaveChangesAsync(); }
        catch (Exception ex)
        {
            ModelState.AddModelError("", "Could not save to the scheduler database: " + ex.GetBaseException().Message);
            return await ReshowAccountFormAsync(existing is not null);
        }

        TempData["Ok"] = $"Storage account '{row.Name}' saved (container '{row.Container}').";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostTestAccountAsync(CancellationToken ct)
    {
        var existing = Account.Id > 0 ? await _db.BackupStorageAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == Account.Id, ct) : null;
        var conn = !string.IsNullOrWhiteSpace(Account.Connection) ? Account.Connection.Trim()
            : existing is not null ? _protector.Unprotect(existing.ConnectionProtected) : null;
        if (conn is null) ModelState.AddModelError("Account.Connection", "Enter a connection string to test.");
        else if (StorageConnectionError(conn) is { } err) ModelState.AddModelError("Account.Connection", err);
        ValidateContainer();
        if (!ModelState.IsValid) return await ReshowAccountFormAsync(existing is not null);

        try { TempData["Ok"] = await BackupJob.TestStorageAsync(conn!, Account.Container.Trim().ToLowerInvariant(), ct); }
        catch (Exception ex) { TempData["Err"] = "Storage test failed: " + ex.GetBaseException().Message; }
        return await ReshowAccountFormAsync(existing is not null);
    }

    public async Task<IActionResult> OnPostTestSavedAsync(int id, CancellationToken ct)
    {
        var a = await _db.BackupStorageAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (a is null) return NotFound();
        try { TempData["Ok"] = $"{a.Name}: " + await BackupJob.TestStorageAsync(_protector.Unprotect(a.ConnectionProtected), a.Container, ct); }
        catch (Exception ex) { TempData["Err"] = $"{a.Name}: storage test failed: " + ex.GetBaseException().Message; }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAccountAsync(int id)
    {
        var a = await _db.BackupStorageAccounts.FirstOrDefaultAsync(x => x.Id == id);
        if (a is null) return NotFound();
        if (await _db.BackupJobs.AnyAsync(j => j.StorageAccountId == id))
        {
            TempData["Err"] = $"'{a.Name}' is used by backup jobs. Point those jobs at another storage account first.";
            return RedirectToPage();
        }
        _db.BackupStorageAccounts.Remove(a);
        await _db.SaveChangesAsync();
        TempData["Ok"] = $"Storage account '{a.Name}' removed. Files already in it were not touched.";
        return RedirectToPage();
    }

    // ---------- Azure management access (.bacpac only) ----------

    public async Task<IActionResult> OnPostSaveAccessAsync()
    {
        var row = await _db.BackupSettings.FirstOrDefaultAsync(s => s.Id == 1);
        var isNew = row is null;
        row ??= new BackupSettings { Id = 1 };
        row.TenantId = Clean(Access.TenantId);
        row.ClientId = Clean(Access.ClientId);
        row.SubscriptionId = Clean(Access.SubscriptionId);
        row.ResourceGroup = Clean(Access.ResourceGroup);
        if (!string.IsNullOrWhiteSpace(Access.ClientSecret)) row.ClientSecretProtected = _protector.Protect(Access.ClientSecret.Trim());
        row.UpdatedUtc = DateTime.UtcNow;
        if (isNew) _db.BackupSettings.Add(row);
        try { await _db.SaveChangesAsync(); }
        catch (Exception ex)
        {
            TempData["Err"] = "Could not save to the scheduler database: " + ex.GetBaseException().Message;
            return RedirectToPage();
        }
        TempData["Ok"] = "Azure management access saved.";
        return RedirectToPage();
    }

    // ---------- staging SQL Server (.bak from Azure SQL Database) ----------

    public async Task<IActionResult> OnPostSaveStagingAsync()
    {
        var row = await _db.BackupSettings.FirstOrDefaultAsync(s => s.Id == 1);
        if (string.IsNullOrWhiteSpace(Staging.Connection))
        {
            TempData["Err"] = row?.StagingConnectionProtected is { Length: > 0 }
                ? "Nothing changed: the staging connection string was left blank, so the saved one is kept."
                : "Paste the staging SQL Server connection string.";
            return RedirectToPage();
        }
        if (StagingConnectionError(Staging.Connection) is { } err) { TempData["Err"] = err; return RedirectToPage(); }

        var isNew = row is null;
        row ??= new BackupSettings { Id = 1 };
        row.StagingConnectionProtected = _protector.Protect(Staging.Connection.Trim());
        row.UpdatedUtc = DateTime.UtcNow;
        if (isNew) _db.BackupSettings.Add(row);
        try { await _db.SaveChangesAsync(); }
        catch (Exception ex) { TempData["Err"] = "Could not save to the scheduler database: " + ex.GetBaseException().Message; return RedirectToPage(); }
        TempData["Ok"] = "Staging SQL Server saved. Use Test to confirm the login can create databases and credentials.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostTestStagingAsync(CancellationToken ct)
    {
        var row = await _db.BackupSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1, ct);
        var conn = !string.IsNullOrWhiteSpace(Staging.Connection) ? Staging.Connection.Trim()
            : row?.StagingConnectionProtected is { Length: > 0 } enc ? _protector.Unprotect(enc) : null;
        if (conn is null) { TempData["Err"] = "Paste a staging connection string to test."; return RedirectToPage(); }
        if (StagingConnectionError(conn) is { } err) { TempData["Err"] = err; return RedirectToPage(); }
        try { TempData["Ok"] = await SqlBackupRunner.CheckStagingAsync(conn, ct); }
        catch (Exception ex) { TempData["Err"] = "Staging server check failed: " + ex.GetBaseException().Message; }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostClearStagingAsync()
    {
        var row = await _db.BackupSettings.FirstOrDefaultAsync(s => s.Id == 1);
        if (row is not null) { row.StagingConnectionProtected = null; row.UpdatedUtc = DateTime.UtcNow; await _db.SaveChangesAsync(); }
        TempData["Ok"] = "Staging SQL Server removed.";
        return RedirectToPage();
    }

    public static string? StagingConnectionError(string conn)
    {
        try
        {
            var b = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(conn);
            if (string.IsNullOrWhiteSpace(b.DataSource)) return "The connection string has no Server / Data Source.";
            return null;
        }
        catch (Exception) { return "That does not look like a SQL Server connection string (e.g. Server=myhost,1433;User ID=...;Password=...;TrustServerCertificate=True)."; }
    }

    // ---------- helpers ----------

    private async Task ValidateAccountAsync(BackupStorageAccount? existing)
    {
        if (string.IsNullOrWhiteSpace(Account.Name)) ModelState.AddModelError("Account.Name", "Give the storage account a name.");
        else if (Account.Name.Trim().Length > 100) ModelState.AddModelError("Account.Name", "Name is too long (100 characters max).");
        else if (await _db.BackupStorageAccounts.AnyAsync(a => a.Name == Account.Name!.Trim() && a.Id != Account.Id))
            ModelState.AddModelError("Account.Name", "A storage account with this name already exists.");

        if (string.IsNullOrWhiteSpace(Account.Connection))
        {
            if (existing is null) ModelState.AddModelError("Account.Connection", "Paste the storage account connection string.");
        }
        else if (StorageConnectionError(Account.Connection) is { } err) ModelState.AddModelError("Account.Connection", err);

        ValidateContainer();
        if (Account.LinkExpiryHours is < 1 or > 720) ModelState.AddModelError("Account.LinkExpiryHours", "Link lifetime must be 1-720 hours.");
    }

    private void ValidateContainer()
    {
        var c = Account.Container?.Trim().ToLowerInvariant() ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(c, "^[a-z0-9](?:[a-z0-9]|-(?=[a-z0-9])){2,62}$"))
            ModelState.AddModelError("Account.Container", "3-63 characters: lowercase letters, numbers and single hyphens.");
    }

    private async Task<IActionResult> ReshowAccountFormAsync(bool editing)
    {
        await LoadAsync();
        EditingAccount = true;
        HasSavedConnection = editing;
        return Page();
    }

    /// <summary>Returns a user-friendly problem with the connection string, or null when it looks usable.</summary>
    public static string? StorageConnectionError(string conn)
    {
        const string generic = "That does not look like an Azure Storage connection string. Copy it from the portal: Storage account → Access keys → Connection string.";
        if (BackupJob.StorageKey(conn) is null)
            return conn.Contains("AccountName=", StringComparison.OrdinalIgnoreCase)
                ? "The connection string has no AccountKey. Use the full connection string from Access keys."
                : generic;
        try { _ = new Azure.Storage.Blobs.BlobServiceClient(conn.Trim()); }
        catch (Exception) { return generic; }
        return null;
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private async Task LoadAsync()
    {
        var accounts = await _db.BackupStorageAccounts.AsNoTracking().OrderBy(a => a.Name).ToListAsync();
        var counts = await _db.BackupJobs.GroupBy(j => j.StorageAccountId).Select(g => new { g.Key, C = g.Count() }).ToListAsync();
        Accounts = accounts.Select(a =>
        {
            string name;
            try
            {
                name = _protector.Unprotect(a.ConnectionProtected).Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0].Trim().Equals("AccountName", StringComparison.OrdinalIgnoreCase))?[1] ?? "?";
            }
            catch { name = "(unreadable)"; }
            return new AccountRow(a, name, counts.FirstOrDefault(c => c.Key == a.Id)?.C ?? 0);
        }).ToList();

        var row = await _db.BackupSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1);
        HasClientSecret = !string.IsNullOrWhiteSpace(row?.ClientSecretProtected);
        HasStaging = !string.IsNullOrWhiteSpace(row?.StagingConnectionProtected);
        if (row is not null && Access.TenantId is null && Access.ClientId is null && Access.SubscriptionId is null && Access.ResourceGroup is null)
            Access = new AccessInput { TenantId = row.TenantId, ClientId = row.ClientId, SubscriptionId = row.SubscriptionId, ResourceGroup = row.ResourceGroup };
    }
}


