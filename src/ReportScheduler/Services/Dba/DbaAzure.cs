using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Dba;

/// <summary>Thresholds for Azure SQL resource use. Percentages are of the limit the service tier gives the database, pool or instance. Defaults are operational starting points.</summary>
public sealed class AzurePolicy
{
    public bool Enabled { get; set; } = true;
    public double CpuWarnPct { get; set; } = 80;
    public double CpuCritPct { get; set; } = 95;
    public double IoWarnPct { get; set; } = 80;
    public double IoCritPct { get; set; } = 95;
    public double WorkersWarnPct { get; set; } = 60;
    public double WorkersCritPct { get; set; } = 80;
    public double SessionsWarnPct { get; set; } = 60;
    public double SessionsCritPct { get; set; } = 80;
    public double StorageWarnPct { get; set; } = 85;
    public double StorageCritPct { get; set; } = 95;
    /// <summary>Consecutive five-minute readings above a threshold before it is reported (3 = 15 minutes).</summary>
    public int SustainedSamples { get; set; } = 3;
}

/// <summary>One reading of a database, an elastic pool or a managed instance, from Azure's own resource statistics.</summary>
public sealed record AzPoint(string Scope, DateTime EndUtc, double? Cpu, double? DataIo, double? LogWrite, double? Workers, double? Sessions, double? StorageUsedMb, double? StorageLimitMb, double? StoragePct, string? Sku);

public static class AzureEvaluator
{
    public static (double? Pct, bool Known) StoragePercent(AzPoint p)
    {
        if (p.StoragePct is { } direct) return (direct, true);
        if (p.StorageUsedMb is { } used && p.StorageLimitMb is { } lim && lim > 0) return (used / lim * 100, true);
        return (null, false);
    }

    /// <param name="series">Readings of ONE database, pool or instance, in any order.</param>
    /// <param name="kind">Database | Pool | Instance (wording only).</param>
    public static List<PerfIssue> Evaluate(IReadOnlyList<AzPoint> series, string kind, AzurePolicy p)
    {
        var issues = new List<PerfIssue>();
        if (series.Count == 0 || !p.Enabled) return issues;
        var ordered = series.OrderBy(s => s.EndUtc).ToList(); var scope = ordered[^1].Scope;
        double[] V(Func<AzPoint, double?> f) => ordered.Where(x => f(x).HasValue).Select(x => f(x)!.Value).ToArray();
        PerfIssue? Check(string rule, string what, double[] values, double warn, double crit, string unitNote)
        {
            var lvl = PerformanceEvaluator.SustainedLevel(values, p.SustainedSamples, warn, crit);
            if (lvl == DbaSeverity.Info) return null;
            var th = lvl == DbaSeverity.Critical ? crit : warn;
            return new PerfIssue(rule, scope, lvl, $"{kind} {scope}: {what} at {values[^1]:0}% of its limit",
                $"{what} stayed at or above {th:0}% of the limit for {p.SustainedSamples} consecutive five-minute readings (latest {values[^1]:0}%). {unitNote}",
                new() { ["Scope"] = scope, ["Latest"] = $"{values[^1]:0.#}%", ["Warning at"] = $"{warn:0}%", ["Critical at"] = $"{crit:0}%", ["Readings"] = p.SustainedSamples.ToString(CultureInfo.InvariantCulture), ["Service objective"] = ordered[^1].Sku ?? "" });
        }
        void Add(PerfIssue? i) { if (i is not null) issues.Add(i); }
        Add(Check(RuleIds.AzureCpu, "CPU", V(x => x.Cpu), p.CpuWarnPct, p.CpuCritPct, "Sustained high CPU throttles queries; scale up, or tune the heaviest queries."));
        Add(Check(RuleIds.AzureIo, "Data I/O", V(x => x.DataIo), p.IoWarnPct, p.IoCritPct, "At the limit the service throttles reads and writes."));
        Add(Check(RuleIds.AzureLog, "Log write", V(x => x.LogWrite), p.IoWarnPct, p.IoCritPct, "At the limit commits are throttled (waits such as LOG_RATE_GOVERNOR)."));
        Add(Check(RuleIds.AzureWorkers, "Worker threads", V(x => x.Workers), p.WorkersWarnPct, p.WorkersCritPct, "Running out of workers makes new requests fail; look for blocking or too many concurrent requests."));
        Add(Check(RuleIds.AzureSessions, "Sessions", V(x => x.Sessions), p.SessionsWarnPct, p.SessionsCritPct, "At the limit new connections are refused."));
        var (pct, known) = StoragePercent(ordered[^1]);
        if (known && pct is { } sp)
        {
            var lvl = sp >= p.StorageCritPct ? DbaSeverity.Critical : sp >= p.StorageWarnPct ? DbaSeverity.Warning : DbaSeverity.Info;
            if (lvl != DbaSeverity.Info)
                issues.Add(new PerfIssue(RuleIds.AzureStorage, scope, lvl, $"{kind} {scope}: storage {sp:0}% of its maximum size",
                    $"Data uses {sp:0.#}% of the maximum size" + (ordered[^1].StorageUsedMb is { } u && ordered[^1].StorageLimitMb is { } l ? $" ({u / 1024:0.#} of {l / 1024:0.#} GB)" : "") + ". When it reaches the maximum, writes fail until the limit is raised or data is removed.",
                    new() { ["Scope"] = scope, ["Used"] = $"{sp:0.#}%", ["Warning at"] = $"{p.StorageWarnPct:0}%", ["Critical at"] = $"{p.StorageCritPct:0}%" }));
        }
        return issues;
    }

    public static AzPoint? FromJson(string scope, DateTime endUtc, string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var r = JsonDocument.Parse(json).RootElement;
            double? D(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
            return new AzPoint(scope, endUtc, D("cpu"), D("dataIo"), D("logWrite"), D("workers"), D("sessions"), D("storageUsedMb"), D("storageLimitMb"), D("storagePct"), r.TryGetProperty("sku", out var s) ? s.GetString() : null);
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>The read-only statements the Azure collector runs. Kept as constants so tests can check their syntax with a real parser.</summary>
internal static class AzureSql
{
    /// <summary>Managed Instance: five-minute readings of the whole instance (needs VIEW SERVER STATE / performance state).</summary>
    public const string ManagedInstance = "SELECT TOP (24) end_time, sku, virtual_core_count, avg_cpu_percent, reserved_storage_mb, storage_space_used_mb FROM master.sys.server_resource_stats WHERE end_time > @since ORDER BY end_time DESC";
    /// <summary>Logical server, run in master: every database with its state, tier and size limit.</summary>
    public const string Objectives = "SELECT d.name, CAST(DATABASEPROPERTYEX(d.name, 'MaxSizeInBytes') AS bigint), d.state_desc, o.edition, o.service_objective, o.elastic_pool_name FROM sys.databases d LEFT JOIN sys.database_service_objectives o ON o.database_id = d.database_id WHERE d.name <> N'master'";
    /// <summary>Logical server, run in master: five-minute readings per database, a few minutes behind.</summary>
    public const string ResourceStats = "SELECT database_name, end_time, sku, storage_in_megabytes, avg_cpu_percent, avg_data_io_percent, avg_log_write_percent, max_worker_percent, max_session_percent FROM sys.resource_stats WHERE end_time > @since AND database_name <> N'master'";
    public const string PoolStats = "SELECT elastic_pool_name, end_time, avg_cpu_percent, avg_data_io_percent, avg_log_write_percent, avg_storage_percent, max_worker_percent, max_session_percent, elastic_pool_storage_limit_mb FROM sys.elastic_pool_resource_stats WHERE end_time > @since";
    /// <summary>One database: 15-second readings of its own resource use (the last hour is kept).</summary>
    public const string DbResourceStats = "SELECT end_time, avg_cpu_percent, avg_data_io_percent, avg_log_write_percent, max_worker_percent, max_session_percent FROM sys.dm_db_resource_stats WHERE end_time > @since";
    public const string DbStorage = "SELECT DB_NAME(), SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) * 8 / 1024.0, CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint) / 1048576.0 FROM sys.database_files WHERE type = 0";

    // ---- Azure SQL Database, run inside each database (the DBA checks: backups, space, performance, blocking, deadlocks, configuration)

    /// <summary>Azure's automated backups of this database (full weekly, differential every 12-24 h, log every 5-10 min).</summary>
    public const string Backups = "SELECT ISNULL(logical_database_name, DB_NAME()), backup_type, backup_start_date, backup_finish_date FROM sys.dm_database_backups WHERE backup_finish_date >= @since AND ISNULL(logical_database_name, DB_NAME()) = DB_NAME()";
    public const string BackupsProbe = "SELECT COUNT_BIG(*) FROM (SELECT TOP (1) backup_type FROM sys.dm_database_backups) x";
    /// <summary>Data allocated and used, log allocated, maximum size (MB). Hyperscale reports no fixed maximum.</summary>
    public const string DbSpace = @"SELECT DB_NAME(), SUM(CASE WHEN type = 0 THEN CAST(size AS bigint) ELSE 0 END) * 8 / 1024.0, SUM(CASE WHEN type = 0 THEN CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint) ELSE 0 END) * 8 / 1024.0,
        SUM(CASE WHEN type = 1 THEN CAST(size AS bigint) ELSE 0 END) * 8 / 1024.0, CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint) / 1048576.0 FROM sys.database_files";
    /// <summary>The latest 15-second reading of the database's own resource use.</summary>
    public const string DbCpuNow = "SELECT TOP (1) avg_cpu_percent, avg_data_io_percent, avg_log_write_percent, avg_memory_usage_percent, max_worker_percent FROM sys.dm_db_resource_stats ORDER BY end_time DESC";
    public const string DbFileIo = @"SELECT DB_NAME(), df.type_desc, SUM(CAST(vfs.num_of_reads AS bigint)), SUM(CAST(vfs.io_stall_read_ms AS bigint)), SUM(CAST(vfs.num_of_writes AS bigint)), SUM(CAST(vfs.io_stall_write_ms AS bigint))
        FROM sys.dm_io_virtual_file_stats(DB_ID(), NULL) vfs JOIN sys.database_files df ON df.file_id = vfs.file_id GROUP BY df.type_desc";
    public const string DbLogSpace = "SELECT DB_NAME(), used_log_space_in_percent, (SELECT log_reuse_wait_desc FROM sys.databases WHERE database_id = DB_ID()) FROM sys.dm_db_log_space_usage";
    public const string DbScopedConfig = "SELECT name, CONVERT(nvarchar(200), value) FROM sys.database_scoped_configurations WHERE name IN (N'MAXDOP', N'LEGACY_CARDINALITY_ESTIMATION', N'PARAMETER_SNIFFING', N'QUERY_OPTIMIZER_HOTFIXES', N'OPTIMIZE_FOR_AD_HOC_WORKLOADS', N'LAST_QUERY_PLAN_STATS')";
    /// <summary>Azure's built-in deadlock capture for the whole logical server; readable in master by a server-level login.</summary>
    public const string DeadlockTelemetry = "SELECT CAST(event_data AS nvarchar(max)) FROM sys.fn_xe_telemetry_blob_target_read_file('dl', NULL, NULL, NULL) WHERE object_name = N'database_xml_deadlock_report'";
    /// <summary>Ring buffers of the database-scoped Extended Events sessions that are running.</summary>
    public const string DbXeRingBuffers = "SELECT s.name, CAST(t.target_data AS nvarchar(max)) FROM sys.dm_xe_database_session_targets t JOIN sys.dm_xe_database_sessions s ON s.address = t.event_session_address WHERE t.target_name = N'ring_buffer'";
    /// <summary>For the DBA, never run by this tool: a database-scoped session that keeps deadlock graphs in memory.</summary>
}

public sealed partial class DbaCollectionService
{
    private static double? Dn(object? v) => v is null or DBNull ? null : Convert.ToDouble(v, CultureInfo.InvariantCulture);
    private static string? Sn(object? v) => v is null or DBNull ? null : Convert.ToString(v, CultureInfo.InvariantCulture);
    private static DateTime Utc(object v) => DateTime.SpecifyKind(Convert.ToDateTime(v, CultureInfo.InvariantCulture), DateTimeKind.Utc);   // Azure reports UTC

    private async Task<CollectorOutcome> AzureAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var tid = ctx.Target.Id; var now = DateTime.UtcNow; var info = ctx.Info!;
        var since = now.AddHours(-3);
        // Only readings newer than what is already stored.
        var latest = (await _db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == tid && m.CollectedUtc >= now.AddDays(-1) && (m.Metric == "az.db" || m.Metric == "az.pool" || m.Metric == "az.mi")).GroupBy(m => new { m.Metric, m.Scope })
            .Select(g => new { g.Key.Metric, g.Key.Scope, Last = g.Max(x => x.CollectedUtc) }).ToListAsync(ct)).ToDictionary(x => (x.Metric, x.Scope), x => x.Last);
        var rows = new List<DbaMetricSample>();
        void Add(string metric, string scope, DateTime end, double? cpu, object extra)
        {
            if (latest.TryGetValue((metric, scope), out var l) && end <= l) return;
            rows.Add(new DbaMetricSample { TargetId = tid, Metric = metric, Scope = scope, Value = Math.Round(cpu ?? 0, 2), CollectedUtc = end, Extra = JsonSerializer.Serialize(extra) });
        }
        await using var conn = await OpenAsync(ctx, null, ct);
        var objectives = new List<(string Name, string State, string? Edition, string? Objective, string? Pool)>();

        if (info.PlatformClass == PlatformClass.ManagedInstance)
        {
            await using var cmd = new SqlCommand(AzureSql.ManagedInstance, conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
            cmd.Parameters.Add(new SqlParameter("@since", System.Data.SqlDbType.DateTime) { Value = since });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var used = Dn(r.GetValue(5)); var reserved = Dn(r.GetValue(4));
                Add("az.mi", info.ServerName ?? "instance", Utc(r.GetValue(0)), Dn(r.GetValue(3)), new { sku = Sn(r.GetValue(1)), vcores = Dn(r.GetValue(2)), cpu = Dn(r.GetValue(3)), storageUsedMb = used, storageLimitMb = reserved });
            }
        }
        else if (string.Equals(info.ConnectedDatabase, "master", StringComparison.OrdinalIgnoreCase))
        {
            // The logical server: every database and pool, from the resource statistics in master (five-minute readings, a few minutes behind).
            var max = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
            await using (var cmd = new SqlCommand(AzureSql.Objectives, conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) { max[r.GetString(0)] = Dn(r.GetValue(1)) is { } b ? b / 1048576.0 : null; objectives.Add((r.GetString(0), Sn(r.GetValue(2)) ?? "", Sn(r.GetValue(3)), Sn(r.GetValue(4)), Sn(r.GetValue(5)))); }
            await using (var cmd = new SqlCommand(AzureSql.ResourceStats, conn) { CommandTimeout = _opt.CollectorTimeoutSeconds * 2 })
            {
                cmd.Parameters.Add(new SqlParameter("@since", System.Data.SqlDbType.DateTime) { Value = since });
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var name = r.GetString(0);
                    if (!IsIncluded(ctx.Profile, name)) continue;
                    Add("az.db", name, Utc(r.GetValue(1)), Dn(r.GetValue(4)), new { sku = Sn(r.GetValue(2)), cpu = Dn(r.GetValue(4)), dataIo = Dn(r.GetValue(5)), logWrite = Dn(r.GetValue(6)), workers = Dn(r.GetValue(7)), sessions = Dn(r.GetValue(8)), storageUsedMb = Dn(r.GetValue(3)), storageLimitMb = max.GetValueOrDefault(name) });
                }
            }
            try
            {
                await using var cmd = new SqlCommand(AzureSql.PoolStats, conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
                cmd.Parameters.Add(new SqlParameter("@since", System.Data.SqlDbType.DateTime) { Value = since });
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                    Add("az.pool", r.GetString(0), Utc(r.GetValue(1)), Dn(r.GetValue(2)), new { cpu = Dn(r.GetValue(2)), dataIo = Dn(r.GetValue(3)), logWrite = Dn(r.GetValue(4)), storagePct = Dn(r.GetValue(5)), workers = Dn(r.GetValue(6)), sessions = Dn(r.GetValue(7)), storageLimitMb = Dn(r.GetValue(8)) });
            }
            catch (SqlException ex) when (!MonitorService.IsPermissionError(ex)) { /* a server without pools simply has none */ }
        }
        else
        {
            // One database: the 15-second resource statistics, rolled into five-minute readings.
            var buckets = new SortedDictionary<DateTime, List<double?[]>>();
            await using (var cmd = new SqlCommand(AzureSql.DbResourceStats, conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
            {
                cmd.Parameters.Add(new SqlParameter("@since", System.Data.SqlDbType.DateTime) { Value = since });
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var t = Utc(r.GetValue(0)); var bucket = new DateTime(t.Ticks - t.Ticks % TimeSpan.FromMinutes(5).Ticks, DateTimeKind.Utc).AddMinutes(5);
                    if (!buckets.TryGetValue(bucket, out var l)) buckets[bucket] = l = new();
                    l.Add(new[] { Dn(r.GetValue(1)), Dn(r.GetValue(2)), Dn(r.GetValue(3)), Dn(r.GetValue(4)), Dn(r.GetValue(5)) });
                }
            }
            double? usedMb = null, maxMb = null; string dbName = info.ConnectedDatabase ?? "database";
            await using (var cmd = new SqlCommand(AzureSql.DbStorage, conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                if (await r.ReadAsync(ct)) { dbName = Sn(r.GetValue(0)) ?? dbName; usedMb = Dn(r.GetValue(1)); maxMb = Dn(r.GetValue(2)); }
            var complete = buckets.Keys.Where(k => k <= now.AddMinutes(-0)).ToList();
            foreach (var k in complete)
            {
                var l = buckets[k];
                double? Avg(int i) { var v = l.Select(x => x[i]).Where(x => x.HasValue).Select(x => x!.Value).ToList(); return v.Count == 0 ? null : v.Average(); }
                double? Mx(int i) { var v = l.Select(x => x[i]).Where(x => x.HasValue).Select(x => x!.Value).ToList(); return v.Count == 0 ? null : v.Max(); }
                Add("az.db", dbName, k, Avg(0), new { sku = info.ServiceObjective, cpu = Avg(0), dataIo = Avg(1), logWrite = Avg(2), workers = Mx(3), sessions = Mx(4), storageUsedMb = usedMb, storageLimitMb = maxMb });
            }
        }

        // Scale operations and state changes show up as a change in the service objective history.
        foreach (var o in objectives)
        {
            var json = JsonSerializer.Serialize(new { o.State, o.Edition, o.Objective, o.Pool }); var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json)));
            var last = await _db.DbaConfigSnapshots.AsNoTracking().Where(x => x.TargetId == tid && x.Kind == "AzureDb" && x.ScopeName == o.Name).OrderByDescending(x => x.CollectedUtc).Select(x => x.Hash).FirstOrDefaultAsync(ct);
            if (last != hash) _db.DbaConfigSnapshots.Add(new DbaConfigSnapshot { TargetId = tid, CollectedUtc = now, Kind = "AzureDb", ScopeName = o.Name, Hash = hash, Json = json });
        }
        _db.DbaMetricSamples.AddRange(rows);
        await _db.SaveChangesAsync(ct);
        return CollectorOutcome.Ok(rows.Count, now);
    }
}

public sealed partial class DbaEvaluationService
{
    private async Task<List<FindingCandidate>?> AzureEvalAsync(int targetId, DbaTargetProfile profile, DbaTargetInfo? info, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        if (info is null || !(PlatformClass.IsAzureSqlDatabaseFamily(info.PlatformClass) || info.PlatformClass == PlatformClass.ManagedInstance)) return new List<FindingCandidate>();
        if (await _db.DbaFindings.AsNoTracking().AnyAsync(f => f.TargetId == targetId && f.RuleId == RuleIds.Availability && f.Active, ct)) return null;
        var lastOk = await LastRun(targetId, Collectors.AzureResources, true, ct);
        if (IsStale(lastOk, Collectors.AzureResources, a, now)) return null;
        var p = (await _policies.ResolverAsync<AzurePolicy>(PolicyKeys.Azure, targetId, profile.Environment, ct))(null);
        if (!p.Enabled) return new List<FindingCandidate>();
        var rows = await _db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == targetId && m.CollectedUtc >= now.AddHours(-2) && (m.Metric == "az.db" || m.Metric == "az.pool" || m.Metric == "az.mi")).ToListAsync(ct);
        var list = new List<FindingCandidate>();
        foreach (var g in rows.GroupBy(r => (r.Metric, r.Scope)))
        {
            var series = g.Select(r => AzureEvaluator.FromJson(r.Scope, r.CollectedUtc, r.Extra)).Where(x => x is not null).Select(x => x!).ToList();
            if (series.Count == 0 || (now - series.Max(s => s.EndUtc)).TotalMinutes > 45) continue;       // a database that stopped reporting is not judged on old numbers
            var kind = g.Key.Metric == "az.pool" ? "Pool" : g.Key.Metric == "az.mi" ? "Instance" : "Database";
            // A database's storage is judged by the space check (with a forecast), so it is not reported twice here.
            foreach (var issue in AzureEvaluator.Evaluate(series, kind, p).Where(i => !(kind == "Database" && i.RuleId == RuleIds.AzureStorage)))
                list.Add(ToCandidate(issue, issue.Scope, 1, profile, a, $"Azure resource statistics (collected {lastOk!.StartedUtc:yyyy-MM-dd HH:mm}Z; readings are about five minutes behind)", "last two hours", "Full"));
        }
        return list;
    }
}

/// <summary>Scripts shown to the DBA as remediation, never run by a collector (so <see cref="AzureSql"/> stays read-only).</summary>
public static class AzureSqlAdvice
{
    public const string DeadlockSetup = "-- Azure SQL Database: keep deadlock graphs in a database-scoped session (run once in each database, by a DBA)\nCREATE EVENT SESSION [VishAi_deadlocks] ON DATABASE ADD EVENT sqlserver.database_xml_deadlock_report ADD TARGET package0.ring_buffer;\nALTER EVENT SESSION [VishAi_deadlocks] ON DATABASE STATE = START;\n-- or read Azure's built-in capture: connect the monitor to master with a login in ##MS_ServerStateReader##";
}
