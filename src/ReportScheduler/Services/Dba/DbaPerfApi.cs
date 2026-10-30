using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Services.Dba;

public sealed record DismissBody(string? Reason, DateTime? UntilUtc);

/// <summary>Phase 2 endpoints: performance series, blocking, deadlocks, queries, recommendations, configuration history.</summary>
internal static class DbaPerfApi
{
    private static IResult Err(string message, int status = 400) => Results.Json(new { error = message }, statusCode: status);
    private static string Iso(DateTime? d) => d is null ? "" : DateTime.SpecifyKind(d.Value, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);
    private static string User(HttpContext c) => c.User.Identity?.Name ?? "unknown";
    private static bool IsOperator(HttpContext c) => c.User.IsInRole(Roles.Admin) || c.User.IsInRole(Roles.Operator);

    private static List<object> Series(IEnumerable<DbaMetricSample> rows, int max = 240)
    {
        var list = rows.OrderBy(r => r.CollectedUtc).ToList();
        var step = Math.Max(1, (int)Math.Ceiling(list.Count / (double)max));
        return list.Where((_, i) => i % step == 0 || i == list.Count - 1).Select(r => (object)new { t = Iso(r.CollectedUtc), v = Math.Round(r.Value, 2), v2 = r.Value2 }).ToList();
    }

    public static void Map(RouteGroupBuilder api)
    {
        // ------------------------------------------------------------------ performance
        api.MapGet("/targets/{id:int}/performance", async (int id, int? hours, AppDbContext db, DbaPolicyService policies, CancellationToken ct) =>
        {
            var h = Math.Clamp(hours ?? 6, 1, 48); var now = DateTime.UtcNow; var since = now.AddHours(-h);
            var prof = await db.DbaTargetProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.TargetId == id, ct);
            if (prof is null) return Err("Connection not found.", 404);
            var pol = (await policies.ResolverAsync<PerformancePolicy>(PolicyKeys.Performance, id, prof.Environment, ct))(null);
            var caps = await db.DbaCapabilities.AsNoTracking().Where(c => c.TargetId == id && (c.Key == Cap.PerfCounters || c.Key == Cap.ServerState)).ToDictionaryAsync(c => c.Key, c => new { c.Status, c.Detail }, ct);
            var rows = await db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == id && m.CollectedUtc >= since && (m.Metric.StartsWith("cpu.") || m.Metric.StartsWith("mem.") || m.Metric.StartsWith("perf.") || m.Metric.StartsWith("conn.") || m.Metric.StartsWith("io.") || m.Metric.StartsWith("log.") || m.Metric.StartsWith("tempdb.") || m.Metric == "wait.delta_ms")).ToListAsync(ct);
            IEnumerable<DbaMetricSample> M(string metric, string scope = "") => rows.Where(r => r.Metric == metric && r.Scope == scope);
            var io = rows.Where(r => r.Metric is "io.read_ms" or "io.write_ms").GroupBy(r => (r.Metric, r.Scope)).Select(g =>
            {
                var o = g.OrderBy(x => x.CollectedUtc).ToList();
                return new { scope = g.Key.Scope.Replace("|ROWS", " (data reads)").Replace("|LOG", " (log writes)"), kind = g.Key.Metric == "io.write_ms" ? "log" : "data", latestMs = Math.Round(o[^1].Value, 1), latestOps = o[^1].Value2, avgMs = Math.Round(o.Average(x => x.Value), 1), maxMs = Math.Round(o.Max(x => x.Value), 1), points = Series(o, 60) };
            }).OrderByDescending(x => x.maxMs).Take(30).ToList();
            var seconds = Math.Max(1, (now - (rows.Select(r => (DateTime?)r.CollectedUtc).Min() ?? now)).TotalSeconds);
            var waits = rows.Where(r => r.Metric == "wait.delta_ms").GroupBy(r => r.Scope).Select(g => new { type = g.Key, totalMs = Math.Round(g.Sum(x => x.Value)), perSecond = Math.Round(g.Sum(x => x.Value) / seconds, 2) }).OrderByDescending(x => x.totalMs).ToList();
            var logs = rows.Where(r => r.Metric == "log.used_pct" && r.CollectedUtc >= now.AddMinutes(-10)).GroupBy(r => r.Scope).Select(g => { var l = g.OrderBy(x => x.CollectedUtc).Last(); return new { database = g.Key, usedPct = Math.Round(l.Value, 1), reuseWait = l.Extra, t = Iso(l.CollectedUtc) }; }).OrderByDescending(x => x.usedPct).ToList();
            var bl = await db.DbaBaselines.AsNoTracking().Where(b => b.TargetId == id && (b.Metric == "cpu.sql_pct" || b.Metric == "perf.batch_requests_per_sec") && b.Scope == "").ToListAsync(ct);
            var infoRow = await db.DbaTargetInfos.AsNoTracking().FirstOrDefaultAsync(i => i.TargetId == id, ct);
            var zone = DbaTime.FindZone(prof.ServerTimeZoneId) ?? DbaTime.FindZone(prof.ScheduleTimeZoneId);
            object? Overlay(string metric)
            {
                var b = bl.Where(x => x.Metric == metric).ToList(); if (b.Count == 0) return null;
                var kind = b[0].Kind; var byBucket = b.ToDictionary(x => x.Bucket);
                return M(metric == "cpu.sql_pct" ? "cpu.sql_pct" : "perf.batch_requests_per_sec").OrderBy(r => r.CollectedUtc).Where((_, i) => i % Math.Max(1, M(metric == "cpu.sql_pct" ? "cpu.sql_pct" : "perf.batch_requests_per_sec").Count() / 120) == 0)
                    .Select(r => byBucket.TryGetValue(BaselineEngine.BucketOf(DbaTime.UtcToLocal(r.CollectedUtc, zone, infoRow?.ServerUtcOffsetMinutes ?? 0), kind), out var x) ? (object)new { t = Iso(r.CollectedUtc), p50 = Math.Round(x.P50, 1), p95 = Math.Round(x.P95, 1) } : null).Where(x => x is not null).ToList();
            }
            var unusual = await db.DbaFindings.AsNoTracking().Where(f => f.TargetId == id && f.Active && f.RuleId == RuleIds.BaselineDeviation).Select(f => new { f.Title, f.Summary, f.Confidence, since = f.FirstSeenUtc }).ToListAsync(ct);
            var temp = M("tempdb.used_pct").OrderBy(r => r.CollectedUtc).LastOrDefault(); var tempMb = M("tempdb.used_mb").OrderBy(r => r.CollectedUtc).LastOrDefault();
            return Results.Ok(new
            {
                hours = h, thresholds = new { cpuWarn = pol.CpuWarnPct, cpuCrit = pol.CpuCritPct, dataReadWarnMs = pol.DataReadWarnMs, dataReadCritMs = pol.DataReadCritMs, logWriteWarnMs = pol.LogWriteWarnMs, logWriteCritMs = pol.LogWriteCritMs, logWarn = pol.LogUsedWarnPct, logCrit = pol.LogUsedCritPct }, counters = caps.GetValueOrDefault(Cap.PerfCounters), serverState = caps.GetValueOrDefault(Cap.ServerState),
                series = new { cpu = Series(M("cpu.sql_pct")), batch = Series(M("perf.batch_requests_per_sec")), compiles = Series(M("perf.compilations_per_sec")), ple = Series(M("mem.ple")), grants = Series(M("mem.grants_pending")), connections = Series(M("conn.user")), logMax = Series(M("log.max_used_pct")), memTotalGb = Series(M("mem.total_gb")), memTargetGb = Series(M("mem.target_gb")) },
                latest = new { cpu = M("cpu.sql_pct").OrderBy(r => r.CollectedUtc).LastOrDefault()?.Value, ple = M("mem.ple").OrderBy(r => r.CollectedUtc).LastOrDefault()?.Value, grants = M("mem.grants_pending").OrderBy(r => r.CollectedUtc).LastOrDefault()?.Value, batch = M("perf.batch_requests_per_sec").OrderBy(r => r.CollectedUtc).LastOrDefault()?.Value, at = Iso(M("cpu.sql_pct").OrderBy(r => r.CollectedUtc).LastOrDefault()?.CollectedUtc) },
                baseline = new { kind = bl.Select(b => b.Kind).FirstOrDefault(), cpu = Overlay("cpu.sql_pct"), batch = Overlay("perf.batch_requests_per_sec"), unusual = unusual.Select(u => new { u.Title, u.Summary, u.Confidence, since = Iso(u.since) }), computedUtc = Iso(bl.Select(b => (DateTime?)b.ComputedUtc).Max()) },
                io, waits, logs, tempdb = temp is null && tempMb is null ? null : new { usedPct = temp?.Value, usedMb = tempMb?.Value, allocatedMb = tempMb?.Value2, capMb = temp?.Value2 },
                counterResets = rows.Where(r => r.Metric == "perf.counter_reset").Select(r => new { t = Iso(r.CollectedUtc), reason = r.Extra }).ToList()
            });
        });

        // ------------------------------------------------------------------ blocking + deadlocks
        api.MapGet("/targets/{id:int}/blocking", async (int id, int? hours, AppDbContext db, CancellationToken ct) =>
        {
            var h = Math.Clamp(hours ?? 6, 1, 72); var since = DateTime.UtcNow.AddHours(-h);
            if (!await db.DbaTargetProfiles.AnyAsync(p => p.TargetId == id, ct)) return Err("Connection not found.", 404);
            var snaps = await db.DbaBlockingSnapshots.AsNoTracking().Where(s => s.TargetId == id && s.CollectedUtc >= since).OrderByDescending(s => s.CollectedUtc).ThenByDescending(s => s.MaxWaitSeconds).Take(300).ToListAsync(ct);
            var wait = await db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == id && m.Metric == "blocking.max_wait_s" && m.CollectedUtc >= since).ToListAsync(ct);
            var tran = await db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == id && m.Metric == "tran.oldest_seconds").OrderByDescending(m => m.CollectedUtc).FirstOrDefaultAsync(ct);
            return Results.Ok(new
            {
                hours = h, series = Series(wait), lastCollectedUtc = Iso(wait.Select(w => (DateTime?)w.CollectedUtc).Max()),
                episodes = snaps.GroupBy(s => s.CollectedUtc).Take(60).Select(g => new
                {
                    t = Iso(g.Key), heads = g.Select(s => new
                    {
                        s.Id, session = s.HeadSessionId, login = s.HeadLogin, host = s.HeadHost, program = s.HeadProgram, database = s.HeadDatabase, status = s.HeadStatus, openTranSeconds = s.HeadOpenTranSeconds, statement = s.HeadStatement,
                        blocked = s.BlockedCount, maxWaitSeconds = s.MaxWaitSeconds, totalWaitSeconds = s.TotalWaitSeconds, s.WaitTypes, s.WaitResources, chain = s.ChainJson == null ? null : JsonNode.Parse(s.ChainJson)
                    })
                }),
                openTransactions = tran?.Extra is null ? null : JsonNode.Parse(tran.Extra), openTransactionsAt = Iso(tran?.CollectedUtc)
            });
        });

        api.MapGet("/targets/{id:int}/deadlocks", async (int id, int? hours, int? page, int? pageSize, AppDbContext db, CancellationToken ct) =>
        {
            var h = Math.Clamp(hours ?? 168, 1, 24 * 90); var since = DateTime.UtcNow.AddHours(-h);
            var size = Math.Clamp(pageSize ?? 25, 1, 100); var pg = Math.Max(1, page ?? 1);
            var q = db.DbaDeadlockEvents.AsNoTracking().Where(d => d.TargetId == id && d.OccurredUtc >= since);
            var total = await q.CountAsync(ct);
            var rows = await q.OrderByDescending(d => d.OccurredUtc).Skip((pg - 1) * size).Take(size).ToListAsync(ct);
            var perDay = await q.Select(d => d.OccurredUtc).ToListAsync(ct);
            return Results.Ok(new
            {
                items = rows.Select(d => new { d.Id, occurredUtc = Iso(d.OccurredUtc), d.VictimCount, d.ProcessCount, d.Databases, d.Objects, d.Summary }), total, page = pg, pageSize = size, hours = h,
                byDay = perDay.GroupBy(t => t.Date).OrderBy(g => g.Key).Select(g => new { day = g.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), count = g.Count() })
            });
        });

        api.MapGet("/deadlocks/{id:long}", async (long id, AppDbContext db, CancellationToken ct) =>
        {
            var d = await db.DbaDeadlockEvents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            return d is null ? Err("Deadlock not found.", 404) : Results.Ok(new { d.Id, d.TargetId, occurredUtc = Iso(d.OccurredUtc), d.VictimCount, d.ProcessCount, d.Databases, d.Objects, d.Summary, graph = d.GraphJson == null ? null : JsonNode.Parse(d.GraphJson) });
        });

        // ------------------------------------------------------------------ queries
        api.MapGet("/targets/{id:int}/queries", async (int id, int? minutes, string? sort, AppDbContext db, DbaPolicyService policies, CancellationToken ct) =>
        {
            var m = Math.Clamp(minutes ?? 60, 10, 1440);
            var profile = await db.DbaTargetProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.TargetId == id, ct);
            if (profile is null) return Err("Connection not found.", 404);
            var since = DateTime.UtcNow.AddMinutes(-m - 10);
            var rows = await db.DbaQuerySamples.AsNoTracking().Where(s => s.TargetId == id && s.CollectedUtc >= since).ToListAsync(ct);
            var intervals = rows.Select(r => r.CollectedUtc).Distinct().Count();
            var deltas = QueryAnalyzer.Deltas(rows.Select(r => new QuerySnap(r.QueryHash, r.DatabaseName, r.ExecutionCount, r.TotalCpuMs, r.TotalElapsedMs, r.TotalLogicalReads, r.TotalLogicalWrites, r.TotalRows, r.PlanCreatedUtc, r.SqlStartUtc, r.CollectedUtc, r.StatementText)));
            var totalCpu = Math.Max(1, deltas.Sum(d => d.CpuMs));
            IEnumerable<QueryDelta> ordered = sort switch { "reads" => deltas.OrderByDescending(d => d.Reads), "elapsed" => deltas.OrderByDescending(d => d.ElapsedMs), "executions" => deltas.OrderByDescending(d => d.Exec), _ => deltas.OrderByDescending(d => d.CpuMs) };
            return Results.Ok(new
            {
                minutes = m, samples = intervals, enough = intervals >= 2, totalCpuSeconds = Math.Round(totalCpu / 1000.0, 1),
                items = ordered.Take(25).Select(d => new { hash = d.Hash, database = d.Database, executions = d.Exec, cpuMs = d.CpuMs, sharePct = Math.Round((double)d.CpuMs / totalCpu * 100, 1), avgCpuMs = Math.Round(d.AvgCpuMs, 1), avgElapsedMs = Math.Round(d.AvgElapsedMs, 1), avgReads = Math.Round(d.AvgReads), reads = d.Reads, text = d.Text, skippedIntervals = d.SkippedIntervals }),
                note = "Measured from differences between samples of the plan cache statistics. A restart, a cleared plan cache or an evicted plan skips that interval rather than inventing a number. Statement text is normalized: literals are masked."
            });
        });

        // ------------------------------------------------------------------ recommendations
        api.MapGet("/recommendations", async (int? targetId, string? status, string? rule, string? database, string? q, int? page, int? pageSize, AppDbContext db, CancellationToken ct) =>
        {
            var size = Math.Clamp(pageSize ?? 50, 1, 200); var pg = Math.Max(1, page ?? 1);
            var query = db.DbaRecommendations.AsNoTracking().AsQueryable();
            query = string.IsNullOrWhiteSpace(status) || status == "Open" ? query.Where(r => r.Status == "Open") : status == "all" ? query : query.Where(r => r.Status == status);
            if (targetId is { } t) query = query.Where(r => r.TargetId == t);
            if (!string.IsNullOrWhiteSpace(rule)) query = query.Where(r => r.RuleId.StartsWith(rule));
            if (!string.IsNullOrWhiteSpace(database)) query = query.Where(r => r.DatabaseName == database);
            if (!string.IsNullOrWhiteSpace(q)) query = query.Where(r => r.Title.Contains(q) || (r.ObjectName != null && r.ObjectName.Contains(q)));
            var total = await query.CountAsync(ct);
            var rows = await query.OrderByDescending(r => r.Severity == "Critical" ? 3 : r.Severity == "Warning" ? 2 : 1).ThenByDescending(r => r.Score).Skip((pg - 1) * size).Take(size).ToListAsync(ct);
            var ids = rows.Select(r => r.TargetId).Distinct().ToList();
            var names = await db.TargetDatabases.AsNoTracking().Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
            var byRule = await query.GroupBy(r => r.RuleId.Substring(0, r.RuleId.IndexOf("-"))).Select(g => new { family = g.Key, n = g.Count() }).ToListAsync(ct);
            return Results.Ok(new
            {
                items = rows.Select(r => new { r.Id, r.TargetId, target = names.GetValueOrDefault(r.TargetId, "?"), r.DatabaseName, r.ObjectName, r.RuleId, r.Severity, r.Confidence, r.Title, r.Summary, r.Status, score = Math.Round(r.Score), firstSeenUtc = Iso(r.FirstSeenUtc), lastSeenUtc = Iso(r.LastSeenUtc), dismissedBy = r.DismissedBy, dismissReason = r.DismissReason, dismissedUntilUtc = Iso(r.DismissedUntilUtc) }),
                total, page = pg, pageSize = size, families = byRule
            });
        });

        api.MapGet("/recommendations/{id:long}", async (long id, AppDbContext db, CancellationToken ct) =>
        {
            var r = await db.DbaRecommendations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Err("Recommendation not found.", 404);
            var name = await db.TargetDatabases.AsNoTracking().Where(t => t.Id == r.TargetId).Select(t => t.Name).FirstOrDefaultAsync(ct);
            return Results.Ok(new { r.Id, r.TargetId, target = name, r.DatabaseName, r.ObjectName, r.RuleId, r.Severity, r.Confidence, r.Title, r.Summary, r.Status, firstSeenUtc = Iso(r.FirstSeenUtc), lastSeenUtc = Iso(r.LastSeenUtc), resolvedUtc = Iso(r.ResolvedUtc), r.DismissedBy, r.DismissReason, dismissedUntilUtc = Iso(r.DismissedUntilUtc), detail = RecommendationDetail.FromJson(r.DetailJson) });
        });

        api.MapPost("/recommendations/{id:long}/dismiss", async (long id, DismissBody b, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Err("This action needs the Operator role.", 403);
            var err = await DbaRecommendationStore.DismissAsync(db, id, User(http), b.Reason ?? "", b.UntilUtc is null ? null : DateTime.SpecifyKind(b.UntilUtc.Value, DateTimeKind.Utc), ct);
            return err is null ? Results.Ok(new { ok = true }) : Err(err);
        });
        api.MapPost("/recommendations/{id:long}/reopen", async (long id, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Err("This action needs the Operator role.", 403);
            var err = await DbaRecommendationStore.ReopenAsync(db, id, User(http), ct);
            return err is null ? Results.Ok(new { ok = true }) : Err(err);
        });

        // ------------------------------------------------------------------ configuration history
        api.MapGet("/targets/{id:int}/config", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            if (!await db.DbaTargetProfiles.AnyAsync(p => p.TargetId == id, ct)) return Err("Connection not found.", 404);
            var all = await db.DbaConfigSnapshots.AsNoTracking().Where(s => s.TargetId == id).OrderBy(s => s.CollectedUtc).ThenBy(s => s.Id).ToListAsync(ct);
            var latest = all.GroupBy(s => (s.Kind, s.ScopeName)).Select(g => g.Last()).ToList();
            var changes = new List<object>();
            foreach (var g in all.GroupBy(s => (s.Kind, s.ScopeName)))
            {
                DbaConfigSnapshot? prev = null;
                foreach (var s in g)
                {
                    if (prev is not null)
                    {
                        var diffs = Diff(prev.Json, s.Json);
                        if (diffs.Count > 0) changes.Add(new { atUtc = Iso(s.CollectedUtc), kind = s.Kind, scope = s.ScopeName, changes = diffs });
                    }
                    prev = s;
                }
            }
            return Results.Ok(new
            {
                server = latest.Where(s => s.Kind == "Server").Select(s => new { atUtc = Iso(s.CollectedUtc), settings = JsonNode.Parse(s.Json) }).FirstOrDefault(),
                databases = latest.Where(s => s.Kind == "Database").OrderBy(s => s.ScopeName).Select(s => new { name = s.ScopeName, atUtc = Iso(s.CollectedUtc), options = JsonNode.Parse(s.Json) }),
                history = changes.OrderByDescending(c => ((dynamic)c).atUtc).Take(100)
            });
        });
    }

    private static List<object> Diff(string a, string b)
    {
        var list = new List<object>();
        try
        {
            var x = JsonNode.Parse(a)!.AsObject(); var y = JsonNode.Parse(b)!.AsObject();
            foreach (var key in x.Select(p => p.Key).Union(y.Select(p => p.Key)).Distinct())
                if (!JsonNode.DeepEquals(x[key], y[key])) list.Add(new { setting = key, from = x[key]?.ToString(), to = y[key]?.ToString() });
        }
        catch (JsonException) { /* an unreadable snapshot has no diff */ }
        return list;
    }
}
