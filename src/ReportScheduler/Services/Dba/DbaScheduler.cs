using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Dba;

/// <summary>
/// Runs the collectors on schedule. Work is claimed through a database lease (<c>DbaCollectorSchedule.LeaseOwner/LeaseUntilUtc</c>) with one atomic
/// UPDATE, so several workers (several app instances, or a separate collector process) can run against the same database without repeating work.
/// A worker that dies simply stops renewing: its lease expires and another worker takes over.
/// </summary>
public sealed class DbaScheduler : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly DbaOptions _opt;
    private readonly ILogger<DbaScheduler> _log;
    public string WorkerId { get; }
    private DateTime _lastSweep = DateTime.MinValue, _lastCleanup = DateTime.MinValue;
    private string? _lastError;

    public DbaScheduler(IServiceScopeFactory scopes, IOptions<DbaOptions> opt, ILogger<DbaScheduler> log)
    {
        _scopes = scopes; _opt = opt.Value; _log = log;
        WorkerId = string.IsNullOrWhiteSpace(_opt.WorkerId) ? $"{Environment.MachineName}:{Environment.ProcessId}" : _opt.WorkerId;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!_opt.Enabled) { _log.LogInformation("DBA Intelligence is switched off (Dba:Enabled = false)."); return; }
        await Task.Delay(TimeSpan.FromSeconds(8), stop).ContinueWith(_ => { });   // let start-up and migrations finish
        _log.LogInformation("DBA scheduler started as worker {Worker} (collectors: {Collectors}, pools: {Pools}).", WorkerId, _opt.RunCollectors, string.Join(",", PoolsOf(_opt.Pools)));
        while (!stop.IsCancellationRequested)
        {
            try { await TickAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) { _lastError = ex.Message.Length > 400 ? ex.Message[..400] : ex.Message; _log.LogError(ex, "DBA scheduler tick failed."); }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(2, _opt.PollSeconds)), stop); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// One scheduling pass: claim due work for this worker's pools and run it (when this process runs collectors), then the periodic housekeeping
    /// (reminders, escalation, "no worker serves this pool", retention) under a lock so only one process does it at a time.
    /// Exposed for tests and for the "run now" action.
    /// </summary>
    public async Task<int> TickAsync(CancellationToken ct, DateTime? nowOverride = null)
    {
        var now = nowOverride ?? DateTime.UtcNow;
        var claimed = new List<(int TargetId, string Collector)>();
        if (_opt.RunCollectors)
        {
            using (var scope = _scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await EnsureScheduleRowsAsync(db, now, ct);
                claimed = await ClaimDueAsync(db, WorkerId, now, Math.Max(1, _opt.MaxParallelCollectors) * 2, _opt.LeaseSeconds, ct, PoolsOf(_opt.Pools));
                await HeartbeatAsync(db, WorkerId, _opt, now, _lastError, claimed.Count, ct);
            }
            if (claimed.Count > 0)
            {
                using var gate = new SemaphoreSlim(Math.Max(1, _opt.MaxParallelCollectors));
                await Task.WhenAll(claimed.Select(async c =>
                {
                    await gate.WaitAsync(ct);
                    try { await RunClaimedAsync(c.TargetId, c.Collector, ct); } finally { gate.Release(); }
                }));
            }
        }
        if ((now - _lastSweep).TotalSeconds >= 60)
        {
            _lastSweep = now;
            try { await SweepOnceAsync(now, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogError(ex, "DBA housekeeping failed."); }
        }
        return claimed.Count;
    }

    /// <summary>Housekeeping that must happen exactly once per minute across all processes: it holds an application lock while it runs.</summary>
    public async Task<bool> SweepOnceAsync(DateTime now, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cs = db.Database.GetConnectionString();
        if (string.IsNullOrEmpty(cs)) return false;
        await using var lockConn = new SqlConnection(cs);
        await lockConn.OpenAsync(ct);
        await using (var cmd = new SqlCommand("DECLARE @r int; EXEC @r = sp_getapplock @Resource = N'vishai-dba-sweep', @LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = 0; SELECT @r;", lockConn))
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) < 0) return false;      // another process is doing it
        try
        {
            await scope.ServiceProvider.GetRequiredService<DbaIncidentManager>().SweepAsync(now, ct);
            var eval = scope.ServiceProvider.GetRequiredService<DbaEvaluationService>();
            foreach (var id in await db.DbaTargetProfiles.AsNoTracking().Where(p => p.MonitoringEnabled).Select(p => p.TargetId).ToListAsync(ct))
                await eval.EvaluateAsync(id, "workers", now, ct);
            await scope.ServiceProvider.GetRequiredService<DbaDigestService>().SendDueAsync(now, ct);
            if ((now - _lastCleanup).TotalHours >= 6) { _lastCleanup = now; await CleanupAsync(db, now, ct); }
            return true;
        }
        finally
        {
            await using var rel = new SqlCommand("EXEC sp_releaseapplock @Resource = N'vishai-dba-sweep', @LockOwner = N'Session';", lockConn);
            try { await rel.ExecuteNonQueryAsync(CancellationToken.None); } catch (SqlException) { /* the lock goes with the session */ }
        }
    }

    public static async Task EnsureScheduleRowsAsync(AppDbContext db, DateTime now, CancellationToken ct)
    {
        // Spread first runs over a minute so enabling many connections does not make them all connect at the same instant.
        await db.Database.ExecuteSqlRawAsync(@"
            INSERT INTO rpt.DbaCollectorSchedule (TargetId, Collector, NextDueUtc, ConsecutiveFailures)
            SELECT p.TargetId, c.Collector, DATEADD(second, ABS(CHECKSUM(NEWID())) % 60, {0}), 0
            FROM rpt.DbaTargetProfile p
            CROSS JOIN (VALUES (N'inventory'), (N'availability'), (N'backup_history'), (N'disk'), (N'perf'), (N'blocking'), (N'deadlocks'), (N'queries'), (N'indexes'), (N'config'), (N'azure_resources'), (N'baseline')) c(Collector)
            WHERE p.MonitoringEnabled = 1 AND NOT EXISTS (SELECT 1 FROM rpt.DbaCollectorSchedule s WHERE s.TargetId = p.TargetId AND s.Collector = c.Collector)", new object[] { now }, ct);
    }

    /// <summary>Takes the lease for one collector of one connection, so a manual run cannot overlap the scheduler's own run of it.</summary>
    public static async Task<bool> TryClaimAsync(AppDbContext db, string worker, int targetId, string collector, DateTime now, int leaseSeconds, CancellationToken ct) =>
        await db.Database.ExecuteSqlRawAsync("UPDATE rpt.DbaCollectorSchedule SET LeaseOwner = {0}, LeaseUntilUtc = DATEADD(second, {1}, {2}), LastStartedUtc = {2} WHERE TargetId = {3} AND Collector = {4} AND (LeaseUntilUtc IS NULL OR LeaseUntilUtc < {2})",
            new object[] { worker, Math.Max(60, leaseSeconds), now, targetId, collector }, ct) == 1;

    public static string[] PoolsOf(string? pools)
    {
        var list = (pools ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return list.Length == 0 ? new[] { "default" } : list;
    }

    /// <summary>Records that this worker is alive and which pools it serves. A pool with connections and no live worker is reported as a finding.</summary>
    public static async Task HeartbeatAsync(AppDbContext db, string workerId, DbaOptions opt, DateTime now, string? error, int runsClaimed, CancellationToken ct)
    {
        var w = await db.DbaWorkers.FirstOrDefaultAsync(x => x.WorkerId == workerId, ct);
        if (w is null) db.DbaWorkers.Add(w = new DbaWorker { WorkerId = workerId, StartedUtc = now });
        w.Role = opt.RunDispatcher ? "All" : "Collector"; w.Pools = string.Join(",", PoolsOf(opt.Pools)); w.HostName = Environment.MachineName; w.ProcessId = Environment.ProcessId;
        w.Version = typeof(DbaScheduler).Assembly.GetName().Version?.ToString(); w.LastSeenUtc = now; w.RunsCompleted += runsClaimed; w.LastError = error;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); }      // two heartbeats of the same worker id raced: the next one wins
    }

    /// <summary>Claims due work for the pools this worker serves. One atomic UPDATE: several workers never get the same run.</summary>
    public static async Task<List<(int, string)>> ClaimDueAsync(AppDbContext db, string worker, DateTime now, int max, int leaseSeconds, CancellationToken ct, IReadOnlyCollection<string>? pools = null)
    {
        var poolList = (pools is { Count: > 0 } ? pools : new[] { "default" }).ToArray();
        var list = new List<(int, string)>();
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        var poolNames = string.Join(", ", poolList.Select((_, i) => "@pool" + i));
        // Discovery first (it decides what else can run), then the rest by how overdue they are.
        cmd.CommandText = $@"WITH c AS (SELECT TOP (@n) s.* FROM rpt.DbaCollectorSchedule s WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE s.NextDueUtc <= @now AND (s.LeaseUntilUtc IS NULL OR s.LeaseUntilUtc < @now)
                  AND EXISTS (SELECT 1 FROM rpt.DbaTargetProfile p WHERE p.TargetId = s.TargetId AND p.MonitoringEnabled = 1 AND p.CollectorPool IN ({poolNames}))
                ORDER BY CASE WHEN s.Collector = 'inventory' THEN 0 ELSE 1 END, s.NextDueUtc)
            UPDATE c SET LeaseOwner = @w, LeaseUntilUtc = DATEADD(second, @lease, @now), LastStartedUtc = @now OUTPUT inserted.TargetId, inserted.Collector;";
        cmd.Parameters.Add(new SqlParameter("@n", max)); cmd.Parameters.Add(new SqlParameter("@now", SqlDbType.DateTime2) { Value = now });
        cmd.Parameters.Add(new SqlParameter("@w", worker)); cmd.Parameters.Add(new SqlParameter("@lease", Math.Max(60, leaseSeconds)));
        for (var i = 0; i < poolList.Length; i++) cmd.Parameters.Add(new SqlParameter("@pool" + i, SqlDbType.NVarChar, 60) { Value = poolList[i] });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add((r.GetInt32(0), r.GetString(1)));
        return list;
    }

    private async Task RunClaimedAsync(int targetId, string collector, CancellationToken stop)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, _opt.CollectorTimeoutSeconds * 3)));    // a hung server cannot hold a lease forever
        DbaCollectorRun run;
        try
        {
            run = await scope.ServiceProvider.GetRequiredService<DbaCollectionService>().RunAsync(targetId, collector, cts.Token);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            run = new DbaCollectorRun { TargetId = targetId, Collector = collector, Status = "Failed", Completeness = "None", Error = "The collector timed out." };
            db.DbaCollectorRuns.Add(run); await db.SaveChangesAsync(CancellationToken.None);
        }

        // Evaluate what this run produced, then schedule the next run.
        try
        {
            var evaluator = scope.ServiceProvider.GetRequiredService<DbaEvaluationService>();
            var now = DateTime.UtcNow;
            // Record the run in the schedule first: the availability rule counts consecutive failures from it.
            await FinishScheduleAsync(db, targetId, collector, run, now, _opt, CancellationToken.None);
            foreach (var family in DbaEvaluationService.FamiliesAfter(collector)) await evaluator.EvaluateAsync(targetId, family, now, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogError(ex, "Evaluation after {Collector} on target {Target} failed.", collector, targetId); }
    }

    public static async Task FinishScheduleAsync(AppDbContext db, int targetId, string collector, DbaCollectorRun run, DateTime now, DbaOptions opt, CancellationToken ct)
    {
        var s = await db.DbaCollectorSchedules.FirstOrDefaultAsync(x => x.TargetId == targetId && x.Collector == collector, ct);
        if (s is null) return;
        var interval = Math.Max(10, opt.IntervalFor(collector));
        var failed = run.Status is "Failed" or "PermissionMissing";
        s.ConsecutiveFailures = failed ? s.ConsecutiveFailures + 1 : 0;
        s.LastFinishedUtc = now; s.LastStatus = run.Status; s.LeaseOwner = null; s.LeaseUntilUtc = null;
        var delay = run.Status == "Unsupported" ? Math.Max(interval, 6 * 3600)
            : failed && collector != Collectors.Availability ? Math.Min(15 * 60, interval * (1 + s.ConsecutiveFailures))
            : interval;
        s.NextDueUtc = now.AddSeconds(delay * (1 + Random.Shared.NextDouble() * 0.1));
        await db.SaveChangesAsync(ct);
    }

    public static async Task CleanupAsync(AppDbContext db, DateTime now, CancellationToken ct)
    {
        var o = new DbaOptions();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM rpt.DbaMetricSample WHERE CollectedUtc < {0} AND Metric <> 'backup.history_horizon'", new object[] { now.AddDays(-o.MetricRetentionDays) }, ct);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM rpt.DbaQuerySample WHERE CollectedUtc < {0}", new object[] { now.AddDays(-14) }, ct);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM rpt.DbaBlockingSnapshot WHERE CollectedUtc < {0}", new object[] { now.AddDays(-30) }, ct);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM rpt.DbaDeadlockEvent WHERE OccurredUtc < {0}", new object[] { now.AddDays(-90) }, ct);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM rpt.DbaConfigSnapshot WHERE CollectedUtc < {0} AND Id NOT IN (SELECT MAX(Id) FROM rpt.DbaConfigSnapshot GROUP BY TargetId, Kind, ScopeName)", new object[] { now.AddDays(-365) }, ct);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM rpt.DbaRecommendation WHERE Status = 'Resolved' AND ResolvedUtc < {0}", new object[] { now.AddDays(-90) }, ct);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM rpt.DbaBackupObservation WHERE FinishUtc < {0}", new object[] { now.AddDays(-o.BackupObservationRetentionDays) }, ct);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM rpt.DbaCollectorRun WHERE StartedUtc < {0}", new object[] { now.AddDays(-o.CollectorRunRetentionDays) }, ct);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM rpt.DbaBackupGap WHERE ScheduledUtc < {0}", new object[] { now.AddDays(-90) }, ct);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM rpt.DbaDeliveryAttempt WHERE AttemptedUtc < {0}", new object[] { now.AddDays(-90) }, ct);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM rpt.DbaOutbox WHERE Status IN ('Sent','Digested') AND CreatedUtc < {0}", new object[] { now.AddDays(-90) }, ct);
    }
}

/// <summary>Sends queued notifications.</summary>
public sealed class DbaDispatcherService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly DbaOptions _opt;
    private readonly ILogger<DbaDispatcherService> _log;
    public DbaDispatcherService(IServiceScopeFactory scopes, IOptions<DbaOptions> opt, ILogger<DbaDispatcherService> log) { _scopes = scopes; _opt = opt.Value; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!_opt.Enabled || !_opt.RunDispatcher) return;
        await Task.Delay(TimeSpan.FromSeconds(10), stop).ContinueWith(_ => { });
        var worker = string.IsNullOrWhiteSpace(_opt.WorkerId) ? $"{Environment.MachineName}:{Environment.ProcessId}:d" : _opt.WorkerId + ":d";
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<DbaOutboxDispatcher>().RunOnceAsync(worker, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogError(ex, "Notification dispatch failed."); }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(2, _opt.OutboxPollSeconds)), stop); } catch (OperationCanceledException) { break; }
        }
    }
}
