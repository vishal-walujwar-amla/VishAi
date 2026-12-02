using System.Security.Claims;
using Hangfire;
using Hangfire.Storage;
using Microsoft.Data.SqlClient;
using ReportScheduler.Services.AzureStorage;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Operations;

public sealed record JobQueueResetBody(string? Queue, string? Confirm);
/// <summary>Background job history cleanup: finished jobs (the states ticked) older than this many days (1..3650), typed confirmation "DELETE".</summary>
public sealed record JobHistoryClearBody(int OlderThanDays, bool Succeeded, bool Deleted, bool Failed, string? Confirm);

/// <summary>
/// Administrator maintenance of the background job system (Hangfire): what waits in each queue and which servers serve it, emptying one queue,
/// restarting the statistics counters, and deleting old finished job history. Every action is written to the monitoring audit.
/// </summary>
public sealed class JobMaintenance
{
    public const string QueueResetConfirm = "RESET";
    public const string HistoryClearConfirm = "DELETE";
    /// <summary>The queue names this app uses; a reset only accepts these, so a typing mistake never empties something unexpected.</summary>
    public static readonly string[] KnownQueues = { "default", AzsJobService.ScanQueue, AzsJobService.DeleteQueue };

    private readonly JobStorage _storage;
    private readonly IBackgroundJobClient _jobs;
    private readonly AzsMaintenance _azs;
    private readonly MonitorAuditor _audit;
    private readonly string _cs;
    private const string Schema = "[HangFire]";

    public JobMaintenance(JobStorage storage, IBackgroundJobClient jobs, AzsMaintenance azs, MonitorAuditor audit, IConfiguration config)
    {
        _storage = storage; _jobs = jobs; _azs = azs; _audit = audit;
        _cs = config.GetConnectionString("SchedulerDb") ?? throw new InvalidOperationException("ConnectionStrings:SchedulerDb is not set.");
    }

    /// <summary>A job's method as "Type.Method" (no arguments: they can carry ids only, but nothing more is needed to recognise the work).</summary>
    private static string Name(Hangfire.Common.Job? j) => j is null ? "(unknown)" : $"{j.Type.Name}.{j.Method.Name}";

    public object Status()
    {
        var m = _storage.GetMonitoringApi();
        var s = m.GetStatistics();
        var queues = KnownQueues.Union(m.Queues().Select(q => q.Name)).Distinct().Select(name =>
        {
            var waiting = m.EnqueuedCount(name);
            var fetched = m.FetchedCount(name);
            var sample = waiting == 0 ? new List<object>() : m.EnqueuedJobs(name, 0, 500).GroupBy(j => Name(j.Value?.Job)).Select(g => (object)new { job = g.Key, count = g.Count() }).ToList();
            return new { name, waiting, fetched, oldestUtc = waiting == 0 ? null : m.EnqueuedJobs(name, 0, 1).Select(j => j.Value?.EnqueuedAt).FirstOrDefault(), jobs = sample };
        }).ToList();
        var servers = m.Servers().Select(x => new { x.Name, x.WorkersCount, x.Queues, x.StartedAt, x.Heartbeat }).OrderBy(x => x.Name).ToList();
        return new
        {
            counters = new { s.Enqueued, s.Processing, s.Scheduled, s.Succeeded, s.Failed, s.Deleted, s.Recurring, s.Servers },
            queues, servers
        };
    }

    /// <summary>
    /// Empties one queue: every waiting job is deleted (Hangfire's own Deleted state, so the dashboard shows what happened). Storage runs are stopped
    /// through their own maintenance first, so they are marked "removed from the queue" instead of being queued again by their sweep.
    /// Jobs that are already running are not touched.
    /// </summary>
    public async Task<(int Deleted, int StorageRunsStopped)> ResetQueueAsync(JobQueueResetBody b, ClaimsPrincipal user, CancellationToken ct)
    {
        if (!string.Equals(b.Confirm?.Trim(), QueueResetConfirm, StringComparison.Ordinal)) throw new JobMaintenanceException($"Type {QueueResetConfirm} to confirm.");
        var queue = (b.Queue ?? "").Trim();
        if (!KnownQueues.Contains(queue, StringComparer.Ordinal)) throw new JobMaintenanceException("Choose one of the queues listed on the page.");
        var stopped = 0;
        if (queue == AzsJobService.ScanQueue || queue == AzsJobService.DeleteQueue)
            stopped = (await _azs.ResetQueueAsync(new AzsQueueResetBody(queue == AzsJobService.DeleteQueue ? "delete" : "scan", false, AzsMaintenance.QueueResetConfirm), user, ct)).Stopped;
        var m = _storage.GetMonitoringApi();
        var deleted = 0; var seen = new HashSet<string>();
        // The queue table keeps a row for a job deleted earlier until a worker fetches it, so walk every page and delete only jobs still waiting.
        for (var from = 0; from < 100_000; from += 500)
        {
            var page = m.EnqueuedJobs(queue, from, 500);
            if (page.Count == 0) break;
            foreach (var j in page)
                if (j.Value?.InEnqueuedState == true && seen.Add(j.Key) && _jobs.ChangeState(j.Key, new Hangfire.States.DeletedState(), Hangfire.States.EnqueuedState.StateName)) deleted++;
        }
        // then drop the queue rows of jobs that no longer wait (never a row a worker has fetched), so the queue really is empty
        await using (var c = new SqlConnection(_cs))
        {
            await c.OpenAsync(ct);
            await using var cmd = new SqlCommand($"DELETE q FROM {Schema}.[JobQueue] q JOIN {Schema}.[Job] j ON j.Id = q.JobId WHERE q.[Queue] = @q AND q.FetchedAt IS NULL AND j.StateName <> N'Enqueued';", c) { CommandTimeout = 120 };
            cmd.Parameters.AddWithValue("@q", queue);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await _audit.WriteAsync(user.Identity?.Name, null, null, "JobQueueReset", null, true, 0, $"Background queue '{queue}' emptied: {deleted} waiting job(s) deleted" + (stopped > 0 ? $", {stopped} storage run(s) removed from the queue" : ""));
        return (deleted, stopped);
    }

    /// <summary>Restarts the Succeeded and Deleted totals and the history graphs of the job dashboard. Jobs themselves are not changed.</summary>
    public async Task ResetCountersAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        await using var c = new SqlConnection(_cs); await c.OpenAsync(ct);
        await using var cmd = new SqlCommand($"DELETE FROM {Schema}.[Counter] WHERE [Key] LIKE N'stats:%'; DELETE FROM {Schema}.[AggregatedCounter] WHERE [Key] LIKE N'stats:%';", c) { CommandTimeout = 120 };
        var n = await cmd.ExecuteNonQueryAsync(ct);
        await _audit.WriteAsync(user.Identity?.Name, null, null, "JobCountersReset", null, true, 0, "Background job statistics (succeeded / deleted totals and graphs) restarted from zero");
    }

    /// <summary>
    /// Deletes finished background jobs (only the ticked states, never Enqueued / Processing / Scheduled / Awaiting) created before the cutoff,
    /// with their state history and parameters (the schema cascades them). Runs in batches so the job tables are never locked for long.
    /// </summary>
    public async Task<int> ClearHistoryAsync(JobHistoryClearBody b, ClaimsPrincipal user, CancellationToken ct)
    {
        if (!string.Equals(b.Confirm?.Trim(), HistoryClearConfirm, StringComparison.Ordinal)) throw new JobMaintenanceException($"Type {HistoryClearConfirm} to confirm.");
        if (b.OlderThanDays is < 1 or > 3650) throw new JobMaintenanceException("Keep at least the last day: choose 1 to 3650 days.");
        var states = new List<string>();
        if (b.Succeeded) states.Add("Succeeded");
        if (b.Deleted) states.Add("Deleted");
        if (b.Failed) states.Add("Failed");
        if (states.Count == 0) throw new JobMaintenanceException("Tick at least one kind of finished job.");
        var cutoff = DateTime.UtcNow.AddDays(-b.OlderThanDays);
        var total = 0;
        await using var c = new SqlConnection(_cs); await c.OpenAsync(ct);
        while (true)
        {
            // the state names are fixed strings chosen above, passed as parameters all the same
            var names = string.Join(", ", states.Select((_, i) => "@s" + i));
            await using var cmd = new SqlCommand($"DELETE TOP (2000) FROM {Schema}.[Job] WHERE [StateName] IN ({names}) AND [CreatedAt] < @cutoff;", c) { CommandTimeout = 120 };
            for (var i = 0; i < states.Count; i++) cmd.Parameters.AddWithValue("@s" + i, states[i]);
            cmd.Parameters.AddWithValue("@cutoff", cutoff);
            var n = await cmd.ExecuteNonQueryAsync(ct);
            total += n;
            if (n < 2000) break;
        }
        await _audit.WriteAsync(user.Identity?.Name, null, null, "JobHistoryCleared", null, true, 0, $"Deleted {total} finished background job(s) ({string.Join(", ", states)}) older than {b.OlderThanDays} day(s)");
        return total;
    }
}

public sealed class JobMaintenanceException(string message) : Exception(message);
