using Hangfire;
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services;

/// <summary>Keeps Hangfire recurring jobs in sync with the report definitions in the database.</summary>
public sealed class ScheduleManager
{
    private const string Prefix = "report-";
    private readonly IRecurringJobManager _recurring;
    private readonly IBackgroundJobClient _jobs;
    private readonly JobStorage _storage;
    private readonly AppDbContext _db;
    private readonly ILogger<ScheduleManager> _log;

    public ScheduleManager(IRecurringJobManager recurring, IBackgroundJobClient jobs, JobStorage storage,
        AppDbContext db, ILogger<ScheduleManager> log)
    {
        _recurring = recurring; _jobs = jobs; _storage = storage; _db = db; _log = log;
    }

    public static string JobId(int reportId) => $"{Prefix}{reportId}";

    /// <summary>Create/update or remove the recurring job for one report.</summary>
    public void Apply(ReportDefinition report)
    {
        var id = report.Id;
        if (report.IsEnabled)
        {
            _recurring.AddOrUpdate<ReportJob>(
                JobId(id),
                job => job.RunAsync(id, "schedule", CancellationToken.None),
                report.CronExpression,
                new RecurringJobOptions { TimeZone = TimeZoneHelper.Find(report.TimeZoneId) });
        }
        else
        {
            _recurring.RemoveIfExists(JobId(id));
        }
    }

    public void Remove(int reportId) => _recurring.RemoveIfExists(JobId(reportId));

    // ---- Database backup jobs ----

    private const string BackupPrefix = "backup-";

    public static string BackupJobId(int id) => $"{BackupPrefix}{id}";

    public void ApplyBackup(BackupJobDefinition job)
    {
        var id = job.Id;
        if (job.IsEnabled)
        {
            _recurring.AddOrUpdate<BackupJob>(
                BackupJobId(id),
                j => j.RunAsync(id, "schedule", null, CancellationToken.None),
                job.CronExpression,
                new RecurringJobOptions { TimeZone = TimeZoneHelper.Find(job.TimeZoneId) });
        }
        else
        {
            _recurring.RemoveIfExists(BackupJobId(id));
        }
    }

    public void RemoveBackup(int id) => _recurring.RemoveIfExists(BackupJobId(id));

    public string RunBackupNow(int id, string triggeredBy) =>
        _jobs.Enqueue<BackupJob>(j => j.RunAsync(id, triggeredBy, null, CancellationToken.None));

    /// <summary>Runs a one-off backup at a specific time (UTC) instead of immediately.</summary>
    public string ScheduleBackupAt(int id, string triggeredBy, DateTimeOffset whenUtc) =>
        _jobs.Schedule<BackupJob>(j => j.RunAsync(id, triggeredBy, null, CancellationToken.None), whenUtc);

    public Dictionary<int, RecurringJobDto> GetBackupRecurringInfo()
    {
        using var conn = _storage.GetConnection();
        var result = new Dictionary<int, RecurringJobDto>();
        foreach (var j in conn.GetRecurringJobs())
            if (j.Id.StartsWith(BackupPrefix) && int.TryParse(j.Id[BackupPrefix.Length..], out var bid))
                result[bid] = j;
        return result;
    }

    public string RunNow(int reportId, string triggeredBy) =>
        _jobs.Enqueue<ReportJob>(job => job.RunAsync(reportId, triggeredBy, CancellationToken.None));

    /// <summary>Called on startup: every enabled report gets a recurring job; stale jobs are removed.</summary>
    public async Task SyncAllAsync()
    {
        var reports = await _db.Reports.AsNoTracking().ToListAsync();
        var wanted = new HashSet<string>();
        foreach (var r in reports)
        {
            try
            {
                Apply(r);
                if (r.IsEnabled) wanted.Add(JobId(r.Id));
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Could not schedule report {Id} ({Name}).", r.Id, r.Name);
            }
        }

        var wantedBackups = new HashSet<string>();
        foreach (var b in await _db.BackupJobs.AsNoTracking().ToListAsync())
        {
            try
            {
                ApplyBackup(b);
                if (b.IsEnabled) wantedBackups.Add(BackupJobId(b.Id));
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Could not schedule backup job {Id} ({Name}).", b.Id, b.Name);
            }
        }

        using var conn = _storage.GetConnection();
        foreach (var job in conn.GetRecurringJobs().Where(j =>
                     (j.Id.StartsWith(Prefix) && !wanted.Contains(j.Id)) ||
                     (j.Id.StartsWith(BackupPrefix) && !wantedBackups.Contains(j.Id))))
            _recurring.RemoveIfExists(job.Id);

        _log.LogInformation("Synced {Count} enabled report schedule(s) with Hangfire.", wanted.Count);
    }

    /// <summary>Next/last execution info from Hangfire, keyed by report id.</summary>
    public Dictionary<int, RecurringJobDto> GetRecurringInfo()
    {
        using var conn = _storage.GetConnection();
        var result = new Dictionary<int, RecurringJobDto>();
        foreach (var j in conn.GetRecurringJobs())
            if (j.Id.StartsWith(Prefix) && int.TryParse(j.Id[Prefix.Length..], out var rid))
                result[rid] = j;
        return result;
    }
}


