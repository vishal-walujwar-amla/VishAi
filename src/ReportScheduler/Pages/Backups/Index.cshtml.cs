using Hangfire;
using Hangfire.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services;

namespace ReportScheduler.Pages.Backups;

public class IndexModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly ScheduleManager _schedules;
    private readonly JobStorage _storage;
    private readonly HashSet<long> _dead = new();

    public IndexModel(AppDbContext db, ScheduleManager schedules, JobStorage storage) { _db = db; _schedules = schedules; _storage = storage; }

    public List<BackupJobDefinition> Jobs { get; private set; } = new();
    public Dictionary<int, RecurringJobDto> Recurring { get; private set; } = new();
    public Dictionary<int, string> Estimates { get; private set; } = new();
    public List<BackupRun> Runs { get; private set; } = new();
    public int StorageAccountCount { get; private set; }
    public int RunningCount { get; private set; }
    public int Succeeded24h { get; private set; }
    public int Failed24h { get; private set; }
    public BackupRun? LastSuccess { get; private set; }
    public bool AnyRunning => Runs.Any(r => IsRunning(r));

    /// <summary>True when Hangfire says the job that owned this run is no longer executing (its process died or restarted).</summary>
    private bool OwnerIsGone(BackupRun r)
    {
        if (r.HangfireJobId is null) return false;
        try
        {
            var state = _storage.GetMonitoringApi().JobDetails(r.HangfireJobId)?.History?.FirstOrDefault()?.StateName;
            return !string.Equals(state, "Processing", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }          // when unsure, trust the run row
    }

    public async Task OnGetAsync()
    {
        StorageAccountCount = await _db.BackupStorageAccounts.CountAsync();

        var since = DateTime.UtcNow.AddHours(-24);
        var timeoutGrace = DateTime.UtcNow.AddHours(-26);     // a "Running" row older than the longest timeout + grace is treated as interrupted
        var candidates = await _db.BackupRuns.AsNoTracking().Include(r => r.Job)
            .Where(r => r.Status == "Running" && r.StartedUtc > timeoutGrace).ToListAsync();
        foreach (var c in candidates.Where(OwnerIsGone)) _dead.Add(c.Id);
        RunningCount = candidates.Count(IsRunning);
        Succeeded24h = await _db.BackupRuns.CountAsync(r => r.Status == "Success" && r.StartedUtc >= since);
        Failed24h = await _db.BackupRuns.CountAsync(r => r.Status == "Failed" && r.StartedUtc >= since);
        LastSuccess = await _db.BackupRuns.AsNoTracking().Include(r => r.Job).Where(r => r.Status == "Success")
            .OrderByDescending(r => r.StartedUtc).FirstOrDefaultAsync();

        Jobs = await _db.BackupJobs.AsNoTracking().Include(j => j.TargetDatabase).Include(j => j.StorageAccount)
            .Where(j => !j.IsOneTime).OrderBy(j => j.Name).ToListAsync();
        Recurring = _schedules.GetBackupRecurringInfo();
        Runs = await _db.BackupRuns.AsNoTracking().Include(r => r.Job)
            .OrderByDescending(r => r.StartedUtc).Take(25).ToListAsync();
        foreach (var r in Runs.Where(r => r.Status == "Running" && !_dead.Contains(r.Id) && OwnerIsGone(r))) _dead.Add(r.Id);

        // Per-job estimate from the last time we saw the database size.
        var history = await _db.BackupRuns.AsNoTracking()
            .Where(r => r.Status == "Success" && r.DatabaseSizeBytes != null)
            .OrderByDescending(r => r.StartedUtc).Take(10)
            .Select(r => new BackupSample(r.Job!.Mode, r.DatabaseSizeBytes!.Value, r.DurationMs)).ToListAsync();
        foreach (var j in Jobs)
        {
            var size = await _db.BackupRuns.AsNoTracking().Where(r => r.JobId == j.Id && r.DatabaseSizeBytes != null)
                .OrderByDescending(r => r.StartedUtc).Select(r => r.DatabaseSizeBytes).FirstOrDefaultAsync();
            if (size is long s) Estimates[j.Id] = "~" + BackupEstimator.Humanize(BackupEstimator.Estimate(j.Mode, s, history).Typical);
        }
    }

    /// <summary>A run is "running" until it finishes, unless it has been silent far past its timeout (then it was interrupted).</summary>
    public bool IsRunning(BackupRun r) => r.Status == "Running" && !IsStale(r);

    public bool IsStale(BackupRun r) =>
        r.Status == "Running" &&
        (_dead.Contains(r.Id) || DateTime.UtcNow > r.StartedUtc.AddMinutes((r.Job?.TimeoutMinutes ?? 240) + 15));

    public async Task<IActionResult> OnPostRunAsync(int id)
    {
        var j = await _db.BackupJobs.FindAsync(id);
        if (j is null) return NotFound();
        var jobId = _schedules.RunBackupNow(id, $"manual:{User.Identity?.Name}");
        TempData["Ok"] = $"Backup '{j.Name}' queued (job #{jobId}). It shows below as Running with an estimate; the download link is emailed when it finishes.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostToggleAsync(int id)
    {
        var j = await _db.BackupJobs.FindAsync(id);
        if (j is null) return NotFound();
        j.IsEnabled = !j.IsEnabled;
        j.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        _schedules.ApplyBackup(j);
        TempData["Ok"] = $"'{j.Name}' {(j.IsEnabled ? "enabled" : "paused")}.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id)
    {
        var j = await _db.BackupJobs.FindAsync(id);
        if (j is null) return NotFound();
        _schedules.RemoveBackup(id);
        _db.BackupJobs.Remove(j);
        await _db.SaveChangesAsync();
        TempData["Ok"] = $"Backup job '{j.Name}' deleted. Existing backup files in storage were not touched.";
        return RedirectToPage();
    }
}


