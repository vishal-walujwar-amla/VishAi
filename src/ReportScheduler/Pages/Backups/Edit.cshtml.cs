using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;

namespace ReportScheduler.Pages.Backups;

/// <summary>Create / edit a scheduled (recurring) backup job.</summary>
public class EditModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly ScheduleManager _schedules;
    private readonly ReportingOptions _opt;

    public EditModel(AppDbContext db, ScheduleManager schedules, IOptions<ReportingOptions> opt)
    {
        _db = db; _schedules = schedules; _opt = opt.Value;
    }

    public class InputModel
    {
        public int Id { get; set; }
        [Required, StringLength(150)] public string Name { get; set; } = "";
        [Required(ErrorMessage = "Choose a connection.")] public int? TargetDatabaseId { get; set; }
        [StringLength(128)] public string? DatabaseName { get; set; }
        public int? StorageAccountId { get; set; }
        [Required] public string Mode { get; set; } = BackupModes.BacpacDirect;
        [StringLength(200)] public string? BlobFolder { get; set; }
        [Required] public string CronExpression { get; set; } = "0 2 * * *";
        [Required] public string TimeZoneId { get; set; } = "";
        [Required(ErrorMessage = "Enter at least one email address to receive the download link.")] public string Recipients { get; set; } = "";
        public string? Cc { get; set; }
        [Required, StringLength(300)] public string Subject { get; set; } = "Backup completed: {Database} - {Date}";
        [Range(5, 1440, ErrorMessage = "Timeout must be between 5 and 1440 minutes.")] public int TimeoutMinutes { get; set; } = 240;
        public bool IsEnabled { get; set; } = true;
        public bool RunAfterSave { get; set; }
    }

    [BindProperty] public InputModel Input { get; set; } = new();
    public List<SelectListItem> DatabaseOptions { get; private set; } = new();
    public List<SelectListItem> StorageOptions { get; private set; } = new();
    public List<SelectListItem> TimeZoneOptions { get; private set; } = new();

    public async Task<IActionResult> OnGetAsync(int? id)
    {
        if (id is not null)
        {
            var j = await _db.BackupJobs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && !x.IsOneTime);
            if (j is null) return NotFound();
            Input = new InputModel
            {
                Id = j.Id, Name = j.Name, TargetDatabaseId = j.TargetDatabaseId, DatabaseName = j.DatabaseName,
                StorageAccountId = j.StorageAccountId, Mode = j.Mode, BlobFolder = j.BlobFolder,
                CronExpression = j.CronExpression, TimeZoneId = j.TimeZoneId, Recipients = j.Recipients, Cc = j.Cc,
                Subject = j.Subject, TimeoutMinutes = j.TimeoutMinutes, IsEnabled = j.IsEnabled
            };
        }
        else
        {
            try { Input.TimeZoneId = TimeZoneHelper.Find(_opt.DefaultTimeZone).Id; }
            catch { Input.TimeZoneId = TimeZoneInfo.Utc.Id; }
        }
        await LoadListsAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await ValidateAsync();
        if (!ModelState.IsValid)
        {
            await LoadListsAsync();
            return Page();
        }

        var e = Input.Id > 0 ? await _db.BackupJobs.FirstOrDefaultAsync(x => x.Id == Input.Id && !x.IsOneTime) : new BackupJobDefinition();
        if (e is null) return NotFound();

        e.Name = Input.Name.Trim();
        e.TargetDatabaseId = Input.TargetDatabaseId!.Value;
        e.DatabaseName = string.IsNullOrWhiteSpace(Input.DatabaseName) ? null : Input.DatabaseName.Trim();
        e.StorageAccountId = Input.StorageAccountId;
        e.Mode = Input.Mode;
        e.BlobFolder = string.IsNullOrWhiteSpace(Input.BlobFolder) ? null : Input.BlobFolder.Trim().Trim('/');
        e.CronExpression = string.Join(' ', Input.CronExpression.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        e.TimeZoneId = Input.TimeZoneId;
        e.Recipients = string.Join("; ", EmailListHelper.Split(Input.Recipients));
        e.Cc = EmailListHelper.Split(Input.Cc) is { Count: > 0 } cc ? string.Join("; ", cc) : null;
        e.Subject = Input.Subject.Trim();
        e.TimeoutMinutes = Input.TimeoutMinutes;
        e.IsEnabled = Input.IsEnabled;
        e.UpdatedUtc = DateTime.UtcNow;
        if (e.Id == 0) _db.BackupJobs.Add(e);

        await _db.SaveChangesAsync();
        _schedules.ApplyBackup(e);

        var msg = $"Backup job '{e.Name}' saved" + (e.IsEnabled ? " and scheduled." : " (paused).");
        if (Input.RunAfterSave)
        {
            _schedules.RunBackupNow(e.Id, $"manual:{User.Identity?.Name}");
            msg += " A backup has been queued now.";
        }
        TempData["Ok"] = msg;
        return RedirectToPage("Index");
    }

    private async Task ValidateAsync()
    {
        if (Input.Mode is not (BackupModes.CopyOnlyBak or BackupModes.Bacpac or BackupModes.BacpacDirect or BackupModes.BakViaStaging))
            ModelState.AddModelError("Input.Mode", "Unknown backup type.");
        else if (Input.Mode == BackupModes.BakViaStaging &&
                 string.IsNullOrWhiteSpace((await _db.BackupSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1))?.StagingConnectionProtected))
            ModelState.AddModelError("Input.Mode", "This type needs a staging SQL Server. Add one under Storage & access first.");
        if (!CronHelper.TryValidate(Input.CronExpression, out var cronErr))
            ModelState.AddModelError("Input.CronExpression", cronErr!);
        if (!TimeZoneHelper.IsValid(Input.TimeZoneId))
            ModelState.AddModelError("Input.TimeZoneId", "Unknown time zone.");
        if (Input.TargetDatabaseId is int dbId && !await _db.TargetDatabases.AnyAsync(d => d.Id == dbId))
            ModelState.AddModelError("Input.TargetDatabaseId", "Connection not found.");
        if (Input.StorageAccountId is int sid && !await _db.BackupStorageAccounts.AnyAsync(a => a.Id == sid))
            ModelState.AddModelError("Input.StorageAccountId", "Storage account not found.");
        if (!string.IsNullOrWhiteSpace(Input.DatabaseName) && Input.DatabaseName.Any(char.IsControl))
            ModelState.AddModelError("Input.DatabaseName", "Database name contains invalid characters.");

        var bad = EmailListHelper.Invalid(Input.Recipients);
        if (bad.Count > 0) ModelState.AddModelError("Input.Recipients", "Invalid address(es): " + string.Join(", ", bad));
        else if (!string.IsNullOrWhiteSpace(Input.Recipients) && EmailListHelper.Split(Input.Recipients).Count == 0)
            ModelState.AddModelError("Input.Recipients", "Enter at least one email address to receive the download link.");
        var badCc = EmailListHelper.Invalid(Input.Cc);
        if (badCc.Count > 0) ModelState.AddModelError("Input.Cc", "Invalid address(es): " + string.Join(", ", badCc));
    }

    private async Task LoadListsAsync()
    {
        DatabaseOptions = await _db.TargetDatabases.AsNoTracking().OrderBy(d => d.Name)
            .Select(d => new SelectListItem(d.IsActive ? d.Name : d.Name + " (inactive)", d.Id.ToString())).ToListAsync();
        StorageOptions = await _db.BackupStorageAccounts.AsNoTracking().OrderBy(a => a.Name)
            .Select(a => new SelectListItem(a.Name + " (" + a.Container + ")", a.Id.ToString())).ToListAsync();
        TimeZoneOptions = TimeZoneInfo.GetSystemTimeZones().Select(z => new SelectListItem(z.DisplayName, z.Id)).ToList();
        if (!string.IsNullOrEmpty(Input.TimeZoneId) && TimeZoneOptions.All(o => o.Value != Input.TimeZoneId))
            TimeZoneOptions.Insert(0, new SelectListItem(Input.TimeZoneId, Input.TimeZoneId));
    }
}



