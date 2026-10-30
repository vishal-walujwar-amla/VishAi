using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;

namespace ReportScheduler.Pages.Backups;

/// <summary>A one-time backup: start it now (or at a chosen time) without creating a recurring schedule.</summary>
public class RunNowModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly ScheduleManager _schedules;
    private readonly ReportingOptions _opt;

    public RunNowModel(AppDbContext db, ScheduleManager schedules, IOptions<ReportingOptions> opt)
    {
        _db = db; _schedules = schedules; _opt = opt.Value;
    }

    public class InputModel
    {
        [Required(ErrorMessage = "Choose a connection.")] public int? TargetDatabaseId { get; set; }
        [StringLength(128)] public string? DatabaseName { get; set; }
        public int? StorageAccountId { get; set; }
        [Required] public string Mode { get; set; } = BackupModes.BacpacDirect;
        [StringLength(200)] public string? BlobFolder { get; set; }
        [Required(ErrorMessage = "Enter at least one email address to receive the download link.")] public string Recipients { get; set; } = "";
        public string? Cc { get; set; }
        [Required, StringLength(300)] public string Subject { get; set; } = "Backup completed: {Database} - {Date}";
        [Range(5, 1440, ErrorMessage = "Timeout must be between 5 and 1440 minutes.")] public int TimeoutMinutes { get; set; } = 240;
        /// <summary>now | later</summary>
        public string When { get; set; } = "now";
        public DateTime? RunAt { get; set; }
        public string TimeZoneId { get; set; } = "";
    }

    [BindProperty] public InputModel Input { get; set; } = new();
    public List<SelectListItem> DatabaseOptions { get; private set; } = new();
    public List<SelectListItem> StorageOptions { get; private set; } = new();
    public List<SelectListItem> TimeZoneOptions { get; private set; } = new();

    public async Task OnGetAsync()
    {
        try { Input.TimeZoneId = TimeZoneHelper.Find(_opt.DefaultTimeZone).Id; }
        catch { Input.TimeZoneId = TimeZoneInfo.Utc.Id; }
        await LoadListsAsync();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var runAtUtc = await ValidateAsync();
        if (!ModelState.IsValid) { await LoadListsAsync(); return Page(); }

        var target = await _db.TargetDatabases.AsNoTracking().FirstAsync(d => d.Id == Input.TargetDatabaseId!.Value);
        var dbName = string.IsNullOrWhiteSpace(Input.DatabaseName) ? null : Input.DatabaseName.Trim();
        var job = new BackupJobDefinition
        {
            Name = $"One-time: {dbName ?? target.Name} · {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC",
            TargetDatabaseId = target.Id,
            DatabaseName = dbName,
            StorageAccountId = Input.StorageAccountId,
            Mode = Input.Mode,
            BlobFolder = string.IsNullOrWhiteSpace(Input.BlobFolder) ? null : Input.BlobFolder.Trim().Trim('/'),
            CronExpression = "0 0 1 1 *",            // never registered; one-time jobs are not recurring
            TimeZoneId = string.IsNullOrWhiteSpace(Input.TimeZoneId) ? TimeZoneInfo.Utc.Id : Input.TimeZoneId,
            Recipients = string.Join("; ", EmailListHelper.Split(Input.Recipients)),
            Cc = EmailListHelper.Split(Input.Cc) is { Count: > 0 } cc ? string.Join("; ", cc) : null,
            Subject = Input.Subject.Trim(),
            TimeoutMinutes = Input.TimeoutMinutes,
            IsEnabled = false,
            IsOneTime = true
        };
        _db.BackupJobs.Add(job);
        await _db.SaveChangesAsync();

        var by = $"manual:{User.Identity?.Name}";
        if (runAtUtc is DateTimeOffset at)
        {
            _schedules.ScheduleBackupAt(job.Id, by, at);
            var tz = TimeZoneHelper.Find(job.TimeZoneId);
            TempData["Ok"] = $"One-time backup scheduled for {TimeZoneInfo.ConvertTime(at, tz):dd MMM yyyy HH:mm} ({tz.StandardName}). The download link will be emailed when it finishes.";
        }
        else
        {
            _schedules.RunBackupNow(job.Id, by);
            TempData["Ok"] = "Backup started. Progress and the estimated time show under Recent backup runs; the download link is emailed when it finishes.";
        }
        return RedirectToPage("Index");
    }

    private async Task<DateTimeOffset?> ValidateAsync()
    {
        DateTimeOffset? runAtUtc = null;
        if (Input.Mode is not (BackupModes.CopyOnlyBak or BackupModes.Bacpac or BackupModes.BacpacDirect or BackupModes.BakViaStaging))
            ModelState.AddModelError("Input.Mode", "Unknown backup type.");
        else if (Input.Mode == BackupModes.BakViaStaging &&
                 string.IsNullOrWhiteSpace((await _db.BackupSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1))?.StagingConnectionProtected))
            ModelState.AddModelError("Input.Mode", "This type needs a staging SQL Server. Add one under Storage & access first.");
        if (Input.TargetDatabaseId is int dbId && !await _db.TargetDatabases.AnyAsync(d => d.Id == dbId))
            ModelState.AddModelError("Input.TargetDatabaseId", "Connection not found.");
        if (Input.StorageAccountId is int sid && !await _db.BackupStorageAccounts.AnyAsync(a => a.Id == sid))
            ModelState.AddModelError("Input.StorageAccountId", "Storage account not found.");
        if (!await _db.BackupStorageAccounts.AnyAsync())
            ModelState.AddModelError("", "There is no backup storage account yet. Add one under Storage & access first.");
        if (!string.IsNullOrWhiteSpace(Input.DatabaseName) && Input.DatabaseName.Any(char.IsControl))
            ModelState.AddModelError("Input.DatabaseName", "Database name contains invalid characters.");

        var bad = EmailListHelper.Invalid(Input.Recipients);
        if (bad.Count > 0) ModelState.AddModelError("Input.Recipients", "Invalid address(es): " + string.Join(", ", bad));
        else if (!string.IsNullOrWhiteSpace(Input.Recipients) && EmailListHelper.Split(Input.Recipients).Count == 0)
            ModelState.AddModelError("Input.Recipients", "Enter at least one email address to receive the download link.");
        var badCc = EmailListHelper.Invalid(Input.Cc);
        if (badCc.Count > 0) ModelState.AddModelError("Input.Cc", "Invalid address(es): " + string.Join(", ", badCc));

        if (Input.When == "later")
        {
            if (!TimeZoneHelper.IsValid(Input.TimeZoneId)) ModelState.AddModelError("Input.TimeZoneId", "Unknown time zone.");
            else if (Input.RunAt is not DateTime local) ModelState.AddModelError("Input.RunAt", "Pick the date and time to run.");
            else
            {
                var tz = TimeZoneHelper.Find(Input.TimeZoneId);
                var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
                runAtUtc = tz.IsInvalidTime(unspecified) ? null : new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(unspecified, tz), TimeSpan.Zero);
                if (runAtUtc is null) ModelState.AddModelError("Input.RunAt", "That local time doesn't exist (daylight-saving gap). Pick another.");
                else if (runAtUtc < DateTimeOffset.UtcNow.AddSeconds(30)) ModelState.AddModelError("Input.RunAt", "Pick a time in the future.");
            }
        }
        else if (Input.When != "now") ModelState.AddModelError("Input.When", "Choose when to run.");
        return runAtUtc;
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



