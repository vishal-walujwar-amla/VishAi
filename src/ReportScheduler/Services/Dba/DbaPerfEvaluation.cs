using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Dba;

public sealed partial class DbaEvaluationService
{
    private static bool PerfPlatform(DbaTargetInfo? info) => info is not null && (PlatformClass.IsInstanceHosted(info.PlatformClass) || info.PlatformClass == PlatformClass.ManagedInstance || PlatformClass.IsAzureSqlDatabaseFamily(info.PlatformClass));

    private FindingCandidate ToCandidate(PerfIssue i, string? obj, int sustained, DbaTargetProfile profile, AlertingPolicy a, string source, string window, string completeness, params string[] evidence)
    {
        var sev = Downgrade(i.Severity, profile, a);
        var ev = new List<string> { i.Summary }; ev.AddRange(evidence);
        var d = DbaRuleCatalog.Build(i.RuleId, obj ?? "server", sev, i.Confidence, i.Observed, window, source, completeness, null, ev, null);
        return new FindingCandidate(i.RuleId, null, obj, sev, DbaSeverity.ToStatus(sev), i.Confidence, i.Title, i.Summary, d, sustained);
    }

    /// <summary>Common gate: the family only runs for platforms it applies to, and holds (returns null) when the cause is an outage or the evidence is stale.</summary>
    private async Task<(bool Run, DbaCollectorRun? LastOk, List<FindingCandidate>? Early)> Gate(int targetId, DbaTargetInfo? info, string collector, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        if (!PerfPlatform(info)) return (false, null, new List<FindingCandidate>());
        if (await _db.DbaFindings.AsNoTracking().AnyAsync(f => f.TargetId == targetId && f.RuleId == RuleIds.Availability && f.Active, ct)) return (false, null, null);
        var cap = Collectors.Phase2.Contains(collector) ? await _db.DbaCapabilities.AsNoTracking().Where(c => c.TargetId == targetId && c.Key == (collector == Collectors.Deadlocks ? Cap.ExtendedEvents : Cap.ServerState)).Select(c => c.Status).FirstOrDefaultAsync(ct) : null;
        if (cap is CapStatus.PermissionMissing or CapStatus.Unsupported) return (false, null, new List<FindingCandidate>());   // said by the capability matrix, not an alert
        var lastOk = await LastRun(targetId, collector, true, ct);
        if (IsStale(lastOk, collector, a, now)) return (false, lastOk, null);
        return (true, lastOk, null);
    }

    // ------------------------------------------------------------------ performance counters

    private async Task<List<FindingCandidate>?> PerfAsync(int targetId, DbaTargetProfile profile, DbaTargetInfo? info, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        var (run, lastOk, early) = await Gate(targetId, info, Collectors.Perf, a, now, ct);
        if (!run) return early;
        var p = (await _policies.ResolverAsync<PerformancePolicy>(PolicyKeys.Performance, targetId, profile.Environment, ct))(null);
        if (!p.Enabled) return new List<FindingCandidate>();
        var since = now.AddMinutes(-Math.Max(30, (Math.Max(p.CpuSustainedSamples, p.IoSustainedSamples) + 3) * _opt.PerfIntervalSeconds / 60.0 + 5));
        var rows = await _db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == targetId && m.CollectedUtc >= since && (m.Metric.StartsWith("cpu.") || m.Metric.StartsWith("mem.") || m.Metric.StartsWith("io.") || m.Metric.StartsWith("log.") || m.Metric.StartsWith("tempdb.") || m.Metric == "wait.delta_ms")).OrderBy(m => m.CollectedUtc).ToListAsync(ct);
        double[] Series(string metric, string scope = "") => rows.Where(m => m.Metric == metric && m.Scope == scope).Select(m => m.Value).ToArray();
        var source = $"performance counters, ring buffer and file statistics (collected {lastOk!.StartedUtc:yyyy-MM-dd HH:mm}Z)";
        var window = $"last {(now - since).TotalMinutes:0} minutes";
        var completeness = lastOk.Status == "Ok" ? "Full" : "Partial";
        var list = new List<FindingCandidate>();
        void Add(PerfIssue? i, string? obj, int sustained, params string[] evidence) { if (i is not null) list.Add(ToCandidate(i, obj, sustained, profile, a, source, window, completeness, evidence)); }

        Add(PerformanceEvaluator.Cpu(Series("cpu.sql_pct"), p), null, 1);
        Add(PerformanceEvaluator.GrantsPending(Series("mem.grants_pending"), p), null, 1);
        var pool = Series("mem.buffer_pool_gb"); Add(PerformanceEvaluator.PageLife(Series("mem.ple"), pool.Length > 0 ? pool[^1] : 0, p), null, 1);

        // THREADPOOL: one value per collection cycle, 0 when the wait did not move
        var cycles = rows.Where(m => m.Metric == "cpu.sql_pct" || m.Metric == "mem.grants_pending").Select(m => m.CollectedUtc).Distinct().OrderBy(t => t).TakeLast(p.ThreadPoolSamples).ToList();
        if (cycles.Count >= p.ThreadPoolSamples)
        {
            var tp = cycles.Select(t => rows.Where(m => m.Metric == "wait.delta_ms" && m.Scope == "THREADPOOL" && Math.Abs((m.CollectedUtc - t).TotalSeconds) < 2).Sum(m => m.Value)).ToArray();
            Add(PerformanceEvaluator.ThreadPool(tp, p), null, 1);
        }

        foreach (var scope in rows.Where(m => m.Metric is "io.read_ms" or "io.write_ms").Select(m => (m.Metric, m.Scope)).Distinct())
        {
            var pts = rows.Where(m => m.Metric == scope.Metric && m.Scope == scope.Scope && m.CollectedUtc >= now.AddMinutes(-15)).ToList();
            if (pts.Count == 0) continue;
            var isLog = scope.Metric == "io.write_ms";
            var label = scope.Scope.Replace("|ROWS", " data").Replace("|LOG", " log");
            Add(PerformanceEvaluator.IoLatency(label, isLog, pts.Select(m => m.Value).ToArray(), pts[^1].Value2 ?? 0, p), label, 1);
        }
        foreach (var l in rows.Where(m => m.Metric == "log.used_pct" && m.CollectedUtc >= now.AddMinutes(-5)).GroupBy(m => m.Scope))
        {
            var last = l.OrderBy(m => m.CollectedUtc).Last();
            Add(PerformanceEvaluator.LogUsed(l.Key, last.Value, last.Extra, p), l.Key, 2);
        }
        var temp = rows.Where(m => m.Metric == "tempdb.used_pct" && m.CollectedUtc >= now.AddMinutes(-5)).OrderBy(m => m.CollectedUtc).LastOrDefault();
        if (temp is not null) Add(PerformanceEvaluator.TempDb(temp.Value, p), "tempdb", 2);
        return list;
    }

    // ------------------------------------------------------------------ blocking + long transactions

    private async Task<List<FindingCandidate>?> BlockingAsync(int targetId, DbaTargetProfile profile, DbaTargetInfo? info, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        var (run, lastOk, early) = await Gate(targetId, info, Collectors.Blocking, a, now, ct);
        if (!run) return early;
        var p = (await _policies.ResolverAsync<PerformancePolicy>(PolicyKeys.Performance, targetId, profile.Environment, ct))(null);
        if (!p.Enabled) return new List<FindingCandidate>();
        var list = new List<FindingCandidate>();
        var source = $"sys.dm_exec_requests, dm_exec_sessions, dm_tran_active_transactions (collected {lastOk!.StartedUtc:yyyy-MM-dd HH:mm}Z)";
        var latest = await _db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == targetId && m.Metric == "blocking.max_wait_s").OrderByDescending(m => m.CollectedUtc).FirstOrDefaultAsync(ct);
        if (latest is not null)
        {
            var snaps = await _db.DbaBlockingSnapshots.AsNoTracking().Where(s => s.TargetId == targetId && s.CollectedUtc == latest.CollectedUtc).ToListAsync(ct);
            var chains = snaps.Select(s =>
            {
                List<BlockedSession> blocked;
                try { blocked = JsonSerializer.Deserialize<List<BlockedSession>>(s.ChainJson ?? "[]") ?? new(); } catch (JsonException) { blocked = new(); }
                return new BlockingChain(new BlockRow(s.HeadSessionId, 0, 0, null, null, s.HeadDatabase, s.HeadLogin, s.HeadHost, s.HeadProgram, s.HeadStatus, s.HeadOpenTranSeconds, s.HeadStatement), false, s.HeadSessionId < 0, blocked);
            }).ToList();
            if (PerformanceEvaluator.Blocking(chains, p) is { } issue)
                list.Add(ToCandidate(issue, null, 2, profile, a, source, "latest snapshot", "Full", $"{chains.Count} blocking chain(s) at the latest snapshot. Open the Blocking tab for the full chain."));
        }
        var tran = await _db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == targetId && m.Metric == "tran.oldest_seconds").OrderByDescending(m => m.CollectedUtc).FirstOrDefaultAsync(ct);
        if (tran?.Extra is { } json)
        {
            try
            {
                foreach (var e in JsonDocument.Parse(json).RootElement.EnumerateArray())
                {
                    var sid = e.GetProperty("session").GetInt32(); var secs = e.GetProperty("seconds").GetInt32();
                    var login = e.TryGetProperty("login", out var l) ? l.GetString() : null; var dbn = e.TryGetProperty("database", out var dd) ? dd.GetString() : null;
                    if (PerformanceEvaluator.LongTransaction(sid, login, dbn, secs, p) is { } i) list.Add(ToCandidate(i, sid.ToString(CultureInfo.InvariantCulture), 2, profile, a, source, "latest snapshot", "Full"));
                }
            }
            catch (JsonException) { /* an unreadable snapshot is skipped */ }
        }
        return list;
    }

    // ------------------------------------------------------------------ deadlocks

    private async Task<List<FindingCandidate>?> DeadlockAsync(int targetId, DbaTargetProfile profile, DbaTargetInfo? info, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        var (run, lastOk, early) = await Gate(targetId, info, Collectors.Deadlocks, a, now, ct);
        if (!run) return early;
        var p = (await _policies.ResolverAsync<PerformancePolicy>(PolicyKeys.Performance, targetId, profile.Environment, ct))(null);
        if (!p.Enabled) return new List<FindingCandidate>();
        var from = now.AddMinutes(-p.DeadlockWindowMinutes);
        var events = await _db.DbaDeadlockEvents.AsNoTracking().Where(d => d.TargetId == targetId && d.OccurredUtc >= from).OrderByDescending(d => d.OccurredUtc).Take(200).ToListAsync(ct);
        var issue = PerformanceEvaluator.Deadlocks(events.Count, p.DeadlockWindowMinutes, p);
        if (issue is null) return new List<FindingCandidate>();
        var objects = events.Select(e => e.Objects).Where(o => !string.IsNullOrEmpty(o)).GroupBy(o => o).OrderByDescending(g => g.Count()).Take(3).Select(g => g.Key);
        issue.Observed["Most involved objects"] = string.Join("; ", objects);
        return new List<FindingCandidate> { ToCandidate(issue, null, 1, profile, a, (PlatformClass.IsAzureSqlDatabaseFamily(info!.PlatformClass) ? "Azure deadlock capture / database Extended Events session" : "system_health Extended Events ring buffer") + $" (collected {lastOk!.StartedUtc:yyyy-MM-dd HH:mm}Z)", $"last {p.DeadlockWindowMinutes} minutes", "Full",
            events.Count > 0 ? "Latest: " + (events[0].Summary ?? "") : "") };
    }

    // ------------------------------------------------------------------ query analysis

    private async Task<List<FindingCandidate>?> QueryAsync(int targetId, DbaTargetProfile profile, DbaTargetInfo? info, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        var (run, lastOk, early) = await Gate(targetId, info, Collectors.Queries, a, now, ct);
        if (!run) return early;
        var p = (await _policies.ResolverAsync<PerformancePolicy>(PolicyKeys.Performance, targetId, profile.Environment, ct))(null);
        if (!p.Enabled) return new List<FindingCandidate>();
        var from = now.AddMinutes(-(p.QueryWindowMinutes + 2 * Math.Max(1, _opt.QueryIntervalSeconds / 60)));
        var rows = await _db.DbaQuerySamples.AsNoTracking().Where(s => s.TargetId == targetId && s.CollectedUtc >= from).ToListAsync(ct);
        if (rows.Select(r => r.CollectedUtc).Distinct().Count() < 2) return new List<FindingCandidate>();
        var snaps = rows.Select(r => new QuerySnap(r.QueryHash, r.DatabaseName, r.ExecutionCount, r.TotalCpuMs, r.TotalElapsedMs, r.TotalLogicalReads, r.TotalLogicalWrites, r.TotalRows, r.PlanCreatedUtc, r.SqlStartUtc, r.CollectedUtc, r.StatementText));
        var deltas = QueryAnalyzer.Deltas(snaps);
        var (dominant, advice) = QueryAnalyzer.Analyze(deltas, p);
        await DbaRecommendationStore.SyncAsync(_db, targetId, _ => true, new[] { RuleIds.QueryReads, RuleIds.QuerySlow }, p.AdviceEnabled ? advice : new List<Advice>(), $"sys.dm_exec_query_stats deltas (collected {lastOk!.StartedUtc:yyyy-MM-dd HH:mm}Z)", $"last {p.QueryWindowMinutes} minutes", "Full", now, ct);
        var list = new List<FindingCandidate>();
        if (dominant is not null) list.Add(ToCandidate(dominant, dominant.Scope, 2, profile, a, "sys.dm_exec_query_stats deltas", $"last {p.QueryWindowMinutes} minutes", "Full"));
        return list;
    }

    // ------------------------------------------------------------------ is anybody collecting for this connection's pool?

    private async Task<List<FindingCandidate>?> WorkersAsync(int targetId, DbaTargetProfile profile, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        var pool = string.IsNullOrWhiteSpace(profile.CollectorPool) ? "default" : profile.CollectorPool;
        var alive = now.AddSeconds(-Math.Max(30, _opt.WorkerDeadAfterSeconds));
        var workers = await _db.DbaWorkers.AsNoTracking().ToListAsync(ct);
        var serving = workers.Where(w => DbaScheduler.PoolsOf(w.Pools).Contains(pool, StringComparer.OrdinalIgnoreCase)).ToList();
        var list = new List<FindingCandidate>();
        if (serving.Any(w => w.LastSeenUtc >= alive)) return list;
        var lastSeen = serving.Select(w => (DateTime?)w.LastSeenUtc).Max();
        var observed = new Dictionary<string, string> { ["Pool"] = pool, ["Last worker report (UTC)"] = lastSeen is { } l ? l.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "Z" : "never", ["Considered gone after (s)"] = _opt.WorkerDeadAfterSeconds.ToString(CultureInfo.InvariantCulture) };
        var sev = Downgrade(DbaSeverity.Warning, profile, a);
        var summary = $"No collector worker serving pool '{pool}' has reported" + (lastSeen is { } ls ? $" since {ls:yyyy-MM-dd HH:mm}Z." : " yet.");
        var d = DbaRuleCatalog.Build(RuleIds.NoWorker, pool, sev, "High", observed, "worker heartbeats", "rpt.DbaWorker", "Full", null, new[] { summary }, null);
        list.Add(new FindingCandidate(RuleIds.NoWorker, null, pool, sev, DbaSeverity.ToStatus(sev) == DbaStatus.Critical ? DbaStatus.Stale : DbaStatus.Stale, "High", $"No collector is serving pool '{pool}'", summary, d, 1));
        return list;
    }
}
