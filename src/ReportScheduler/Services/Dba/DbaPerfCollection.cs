using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Dba;

/// <summary>Phase 2 collectors: performance counters, blocking, deadlocks, query statistics, index/statistics advice, configuration. All read-only.</summary>
public sealed partial class DbaCollectionService
{
    private static readonly string[] WatchedWaits =
    {
        "THREADPOOL", "RESOURCE_SEMAPHORE", "PAGEIOLATCH_SH", "PAGEIOLATCH_EX", "WRITELOG", "LCK_M_X", "LCK_M_U", "LCK_M_S", "LCK_M_IX", "CXPACKET", "CXCONSUMER", "ASYNC_NETWORK_IO",
        "SOS_SCHEDULER_YIELD", "IO_COMPLETION", "HADR_SYNC_COMMIT", "LOGBUFFER"
    };
    /// <summary>Azure SQL Database: the service's own governors show up as waits when a database hits its tier's limits.</summary>
    private static readonly string[] AzureWaits = { "LOG_RATE_GOVERNOR", "POOL_LOG_RATE_GOVERNOR", "INSTANCE_LOG_RATE_GOVERNOR", "RESMGR_THROTTLED", "SE_REPL_SLOW_SECONDARY_THROTTLE" };

    private static double D(object? v) => v is null or DBNull ? 0 : Convert.ToDouble(v, CultureInfo.InvariantCulture);
    private static int I(SqlDataReader r, int i) => Convert.ToInt32(r.GetValue(i), CultureInfo.InvariantCulture);
    private static string? S(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);

    private async Task<DateTime?> SqlStartAsync(DbaCollectContext ctx, SqlConnection conn, CancellationToken ct)
    {
        try { var l = await ScalarAsync<DateTime?>(conn, "SELECT sqlserver_start_time FROM sys.dm_os_sys_info", ct); return l is { } x ? ctx.ServerToUtc(x) : null; }
        catch (SqlException) { return null; }
    }

    // ================================================================================================================ perf

    private async Task<CollectorOutcome> PerfAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var tid = ctx.Target.Id; var now = DateTime.UtcNow;
        var raw = new Dictionary<string, double>();
        var m = new List<DbaMetricSample>();
        var problems = new List<string>();
        void Add(string metric, string scope, double v, double? v2 = null, string? extra = null) => m.Add(new DbaMetricSample { TargetId = tid, Metric = metric, Scope = scope, Value = Math.Round(v, 3), Value2 = v2, Extra = extra, CollectedUtc = now });
        DateTime? start = null;
        var gotCounters = false;
        var azureDenied = false;
        if (IsAzureDb(ctx)) (gotCounters, azureDenied) = await AzurePerfAsync(ctx, raw, Add, problems, ct);
        else
        {
        await using var conn = await OpenAsync(ctx, null, ct);
        start = await SqlStartAsync(ctx, conn, ct);

        // --- performance counters
        var logUsed = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await using var cmd = new SqlCommand(@"SELECT RTRIM(counter_name), RTRIM(instance_name), cntr_value FROM sys.dm_os_performance_counters
                WHERE counter_name IN (N'Batch Requests/sec', N'Page life expectancy', N'Memory Grants Pending', N'Total Server Memory (KB)', N'Target Server Memory (KB)', N'User Connections', N'Percent Log Used', N'SQL Compilations/sec', N'SQL Re-Compilations/sec')", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                gotCounters = true;
                var name = r.GetString(0); var inst = r.IsDBNull(1) ? "" : r.GetString(1); var v = D(r.GetValue(2));
                switch (name)
                {
                    case "Batch Requests/sec": raw["ctr:batch"] = v; break;
                    case "SQL Compilations/sec": raw["ctr:compiles"] = v; break;
                    case "SQL Re-Compilations/sec": raw["ctr:recompiles"] = v; break;
                    case "Page life expectancy": Add("mem.ple", "", v); break;
                    case "Memory Grants Pending": Add("mem.grants_pending", "", v); break;
                    case "Total Server Memory (KB)": Add("mem.total_gb", "", v / 1048576.0); break;
                    case "Target Server Memory (KB)": Add("mem.target_gb", "", v / 1048576.0); break;
                    case "User Connections": Add("conn.user", "", v); break;
                    case "Percent Log Used" when !string.IsNullOrEmpty(inst) && inst != "_Total" && inst != "mssqlsystemresource": logUsed[inst] = v; break;
                }
            }
        }
        catch (SqlException ex) { problems.Add("counters: " + MonitorService.FriendlyError(ex)); }
        if (!gotCounters && problems.Count == 0) problems.Add("This instance exposes no SQL Server performance counters (batch requests, page life expectancy and memory grants are not measured).");

        // buffer pool size for the page life expectancy guideline: data pages in the buffer pool, from the same counters family
        try
        {
            var pages = await ScalarAsync<long?>(conn, "SELECT cntr_value FROM sys.dm_os_performance_counters WHERE counter_name LIKE N'Database pages%' AND object_name LIKE N'%Buffer Manager%'", ct);
            if (pages is { } p) Add("mem.buffer_pool_gb", "", p * 8.0 / 1048576.0);
        }
        catch (SqlException) { /* optional */ }

        // --- CPU from the scheduler monitor ring buffer
        try
        {
            await using var cmd = new SqlCommand(@"SELECT TOP (1) record.value('(./Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]', 'int'), record.value('(./Record/SchedulerMonitorEvent/SystemHealth/SystemIdle)[1]', 'int')
                FROM (SELECT [timestamp], CONVERT(xml, record) AS record FROM sys.dm_os_ring_buffers WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%') x ORDER BY [timestamp] DESC", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct) && !r.IsDBNull(0)) { Add("cpu.sql_pct", "", D(r.GetValue(0))); if (!r.IsDBNull(1)) Add("cpu.idle_pct", "", D(r.GetValue(1))); }
            else problems.Add("cpu: the scheduler monitor ring buffer returned no record.");
        }
        catch (SqlException ex) { problems.Add("cpu: " + MonitorService.FriendlyError(ex)); }

        // --- cumulative waits (a handful that matter)
        try
        {
            await using var cmd = new SqlCommand($"SELECT wait_type, wait_time_ms FROM sys.dm_os_wait_stats WHERE wait_type IN ({string.Join(",", WatchedWaits.Select(w => "N'" + w + "'"))})", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) raw["wait:" + r.GetString(0)] = D(r.GetValue(1));
        }
        catch (SqlException ex) { problems.Add("waits: " + MonitorService.FriendlyError(ex)); }

        // --- file I/O per database and file type
        try
        {
            await using var cmd = new SqlCommand(@"SELECT DB_NAME(vfs.database_id), mf.type_desc, SUM(CAST(vfs.num_of_reads AS bigint)), SUM(CAST(vfs.io_stall_read_ms AS bigint)), SUM(CAST(vfs.num_of_writes AS bigint)), SUM(CAST(vfs.io_stall_write_ms AS bigint))
                FROM sys.dm_io_virtual_file_stats(NULL, NULL) vfs JOIN sys.master_files mf ON mf.database_id = vfs.database_id AND mf.file_id = vfs.file_id GROUP BY vfs.database_id, mf.type_desc", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (r.IsDBNull(0)) continue;
                var key = r.GetString(0) + "|" + r.GetString(1);
                raw["io:" + key + "|r"] = D(r.GetValue(2)); raw["io:" + key + "|rs"] = D(r.GetValue(3)); raw["io:" + key + "|w"] = D(r.GetValue(4)); raw["io:" + key + "|ws"] = D(r.GetValue(5));
            }
        }
        catch (SqlException ex) { problems.Add("file I/O: " + MonitorService.FriendlyError(ex)); }

        // --- log usage with what the log is waiting for
        if (logUsed.Count > 0)
        {
            var reuse = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                await using var cmd = new SqlCommand("SELECT name, log_reuse_wait_desc FROM sys.databases", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) reuse[r.GetString(0)] = r.IsDBNull(1) ? "" : r.GetString(1);
            }
            catch (SqlException) { /* optional */ }
            Add("log.max_used_pct", "", logUsed.Values.Max(), logUsed.Count);
            foreach (var (db, pct) in logUsed.Where(kv => kv.Value >= 50)) Add("log.used_pct", db, pct, null, reuse.GetValueOrDefault(db));
        }

        // --- tempdb (only judged against a cap when every data file has one)
        try
        {
            await using var tconn = await OpenAsync(ctx, "tempdb", ct);
            await using var cmd = new SqlCommand(@"SELECT SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) * 8 / 1024.0, SUM(CAST(size AS bigint)) * 8 / 1024.0,
                    SUM(CASE WHEN max_size IN (-1, 268435456) THEN 1 ELSE 0 END), SUM(CASE WHEN max_size IN (-1, 268435456) THEN 0 ELSE CAST(max_size AS bigint) END) * 8 / 1024.0
                FROM sys.database_files WHERE type = 0", tconn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct) && !r.IsDBNull(0))
            {
                var used = D(r.GetValue(0)); var unlimited = D(r.GetValue(2)); var cap = D(r.GetValue(3));
                Add("tempdb.used_mb", "", used, D(r.GetValue(1)));
                if (unlimited == 0 && cap > 0) Add("tempdb.used_pct", "", used / cap * 100, cap);
            }
        }
        catch (SqlException ex) { problems.Add("tempdb: " + MonitorService.FriendlyError(ex)); }
        }

        // --- turn cumulative counters into rates against the previous reading
        var state = await _db.DbaCounterStates.FirstOrDefaultAsync(s => s.TargetId == tid, ct);
        Dictionary<string, double>? prev = null;
        try { prev = state is null ? null : JsonSerializer.Deserialize<Dictionary<string, double>>(state.Json); } catch (JsonException) { /* a corrupt state is just a first reading */ }
        var resetNote = "";
        CounterReading? P(string k) => prev is not null && state is not null && prev.TryGetValue(k, out var v) ? new CounterReading(v, state.CollectedUtc, state.SqlStartUtc) : null;
        CounterReading C(string k) => new(raw[k], now, start);
        RateResult? RateOf(string k) { if (!raw.ContainsKey(k)) return null; var r = CounterMath.Rate(P(k), C(k)); if (r.Status is RateStatus.Reset or RateStatus.Restart) resetNote = r.Status.ToString(); return r; }

        if (RateOf("ctr:batch") is { Status: RateStatus.Ok } b) Add("perf.batch_requests_per_sec", "", b.PerSecond!.Value);
        if (RateOf("ctr:compiles") is { Status: RateStatus.Ok } cp) Add("perf.compilations_per_sec", "", cp.PerSecond!.Value);
        if (RateOf("ctr:recompiles") is { Status: RateStatus.Ok } rc) Add("perf.recompilations_per_sec", "", rc.PerSecond!.Value);
        foreach (var w in WatchedWaits.Concat(AzureWaits))
            if (RateOf("wait:" + w) is { Status: RateStatus.Ok } wr && wr.Delta > 0) Add("wait.delta_ms", w, wr.Delta!.Value, (now - state!.CollectedUtc).TotalSeconds);
        foreach (var key in raw.Keys.Where(k => k.StartsWith("io:") && k.EndsWith("|r")).Select(k => k[3..^2]).ToList())
        {
            var isLog = key.EndsWith("|LOG", StringComparison.OrdinalIgnoreCase);
            var opsKey = "io:" + key + (isLog ? "|w" : "|r"); var stallKey = "io:" + key + (isLog ? "|ws" : "|rs");
            if (!isLog && !key.EndsWith("|ROWS", StringComparison.OrdinalIgnoreCase)) continue;
            var ops = RateOf(opsKey); var stall = RateOf(stallKey);
            if (ops is { Status: RateStatus.Ok, Delta: >= 20 } && stall is { Status: RateStatus.Ok })   // a latency from a handful of operations is noise
                Add(isLog ? "io.write_ms" : "io.read_ms", key, stall.Delta!.Value / ops.Delta!.Value, ops.Delta!.Value);
        }
        if (resetNote.Length > 0) Add("perf.counter_reset", "", 1, null, resetNote);

        if (state is null) _db.DbaCounterStates.Add(state = new DbaCounterState { TargetId = tid });
        state.CollectedUtc = now; state.SqlStartUtc = start; state.Json = JsonSerializer.Serialize(raw);
        _db.DbaMetricSamples.AddRange(m);
        await _db.SaveChangesAsync(ct);
        var ok = m.Any(x => x.Metric == "cpu.sql_pct") || gotCounters;
        if (!ok && azureDenied) return CollectorOutcome.Permission(AzureStateGrant + " " + problems.FirstOrDefault());
        return !ok ? CollectorOutcome.Failed(string.Join(" ", problems)) : problems.Count > 0 ? new CollectorOutcome("Partial", m.Count, "Partial", string.Join(" ", problems), now) : CollectorOutcome.Ok(m.Count, now);
    }

    /// <summary>
    /// Azure SQL Database: CPU from the database's own resource statistics, waits from sys.dm_db_wait_stats, file latency from the database's files, log use from
    /// sys.dm_db_log_space_usage. On a logical server every database is read and the readings are combined: counters and waits are summed (rates still work, a
    /// database that restarted shows as a reset), CPU is the busiest database's.
    /// </summary>
    private async Task<(bool Counters, bool PermissionDenied)> AzurePerfAsync(DbaCollectContext ctx, Dictionary<string, double> raw, Action<string, string, double, double?, string?> add, List<string> problems, CancellationToken ct)
    {
        var gotCounters = false; var denied = false; double? cpu = null; double grants = 0, conns = 0; bool anyGrants = false, anyConns = false;
        var logs = new List<(string Db, double Pct, string? Reuse)>();
        void Sum(string k, double v) => raw[k] = raw.GetValueOrDefault(k) + v;
        async Task Try(string label, string what, Func<Task> read)
        {
            try { await read(); }
            catch (SqlException ex) { if (MonitorService.IsPermissionError(ex)) denied = true; problems.Add($"{label} {what}: {MonitorService.FriendlyError(ex)}"); }
        }
        var (done, failed, perm) = await ForEachAzureDbAsync(ctx, async (c, label) =>
        {
            await Try(label, "counters", async () =>
            {
                await using var cmd = new SqlCommand(@"SELECT RTRIM(counter_name), cntr_value FROM sys.dm_os_performance_counters
                    WHERE counter_name IN (N'Batch Requests/sec', N'Memory Grants Pending', N'User Connections', N'SQL Compilations/sec', N'SQL Re-Compilations/sec')", c) { CommandTimeout = _opt.CollectorTimeoutSeconds };
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    gotCounters = true; var v = D(r.GetValue(1));
                    switch (r.GetString(0))
                    {
                        case "Batch Requests/sec": Sum("ctr:batch", v); break;
                        case "SQL Compilations/sec": Sum("ctr:compiles", v); break;
                        case "SQL Re-Compilations/sec": Sum("ctr:recompiles", v); break;
                        case "Memory Grants Pending": grants += v; anyGrants = true; break;
                        case "User Connections": conns += v; anyConns = true; break;
                    }
                }
            });
            await Try(label, "cpu", async () =>
            {
                await using var cmd = new SqlCommand(AzureSql.DbCpuNow, c) { CommandTimeout = _opt.CollectorTimeoutSeconds };
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct) && !r.IsDBNull(0)) cpu = Math.Max(cpu ?? 0, D(r.GetValue(0)));
            });
            await Try(label, "waits", async () =>
            {
                await using var cmd = new SqlCommand($"SELECT wait_type, wait_time_ms FROM sys.dm_db_wait_stats WHERE wait_type IN ({string.Join(",", WatchedWaits.Concat(AzureWaits).Select(w => "N'" + w + "'"))})", c) { CommandTimeout = _opt.CollectorTimeoutSeconds };
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) Sum("wait:" + r.GetString(0), D(r.GetValue(1)));
            });
            await Try(label, "file I/O", async () =>
            {
                await using var cmd = new SqlCommand(AzureSql.DbFileIo, c) { CommandTimeout = _opt.CollectorTimeoutSeconds };
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    if (r.IsDBNull(0)) continue;
                    var key = r.GetString(0) + "|" + r.GetString(1);
                    Sum("io:" + key + "|r", D(r.GetValue(2))); Sum("io:" + key + "|rs", D(r.GetValue(3))); Sum("io:" + key + "|w", D(r.GetValue(4))); Sum("io:" + key + "|ws", D(r.GetValue(5)));
                }
            });
            await Try(label, "log", async () =>
            {
                await using var cmd = new SqlCommand(AzureSql.DbLogSpace, c) { CommandTimeout = _opt.CollectorTimeoutSeconds };
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct) && !r.IsDBNull(1)) logs.Add((S(r, 0) ?? label, D(r.GetValue(1)), S(r, 2)));
            });
        }, ct);
        problems.AddRange(failed);
        if (perm) denied = true;
        if (cpu is { } x) add("cpu.sql_pct", "", x, null, null);
        if (anyGrants) add("mem.grants_pending", "", grants, null, null);
        if (anyConns) add("conn.user", "", conns, null, null);
        if (logs.Count > 0)
        {
            add("log.max_used_pct", "", logs.Max(l => l.Pct), logs.Count, null);
            foreach (var l in logs.Where(l => l.Pct >= 50)) add("log.used_pct", l.Db, l.Pct, null, l.Reuse);
        }
        return (gotCounters, denied);
    }

    // ================================================================================================================ blocking

    private async Task<CollectorOutcome> BlockingAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var tid = ctx.Target.Id; var now = DateTime.UtcNow;
        var chains = new List<BlockingChain>(); var trans = new List<(int Secs, object Row)>(); double oldest = 0;
        async Task Read(SqlConnection conn)
        {
            var (c, t, o) = await ReadBlockingAsync(conn, ct);
            chains.AddRange(c); trans.AddRange(t); oldest = Math.Max(oldest, o);
        }
        (int Done, List<string> Failed, bool Perm) azure = (1, new List<string>(), false);
        if (IsAzureDb(ctx)) azure = await ForEachAzureDbAsync(ctx, (c, _) => Read(c), ct);       // sessions and locks are per database on Azure SQL Database
        else { await using var conn = await OpenAsync(ctx, null, ct); await Read(conn); }
        if (azure.Done == 0 && azure.Failed.Count > 0) return AzureOutcome(0, azure.Failed, azure.Perm, 0, now, AzureStateGrant);

        var maxWait = chains.Count == 0 ? 0 : chains.Max(c => c.MaxWaitMs) / 1000.0;
        _db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "blocking.max_wait_s", Scope = "", Value = Math.Round(maxWait, 1), Value2 = chains.Count, CollectedUtc = now });
        foreach (var c in chains.Take(20))
            _db.DbaBlockingSnapshots.Add(new DbaBlockingSnapshot
            {
                TargetId = tid, CollectedUtc = now, HeadSessionId = c.Head.SessionId, HeadLogin = c.Head.Login, HeadHost = c.Head.Host, HeadProgram = c.Head.Program, HeadDatabase = c.Head.Database, HeadStatus = c.Head.Status, HeadOpenTranSeconds = c.Head.OpenTranSeconds,
                HeadStatement = c.Head.Statement, BlockedCount = c.BlockedCount, MaxWaitSeconds = (int)(c.MaxWaitMs / 1000), TotalWaitSeconds = c.TotalWaitMs / 1000, WaitTypes = Trunc(string.Join(", ", c.Blocked.Select(b => b.WaitType).Where(x => !string.IsNullOrEmpty(x)).Distinct().Take(8)), 300),
                WaitResources = Trunc(string.Join("; ", c.Blocked.Select(b => b.WaitResource).Where(x => !string.IsNullOrEmpty(x)).Distinct().Take(5)), 600), ChainJson = JsonSerializer.Serialize(c.Blocked.Take(50))
            });

        _db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "tran.oldest_seconds", Scope = "", Value = oldest, Value2 = trans.Count, Extra = trans.Count == 0 ? null : JsonSerializer.Serialize(trans.OrderByDescending(t => t.Secs).Take(10).Select(t => t.Row)), CollectedUtc = now });
        await _db.SaveChangesAsync(ct);
        return AzureOutcome(azure.Done, azure.Failed, azure.Perm, chains.Count, now, AzureStateGrant);
    }

    /// <summary>Blocking chains and long open transactions seen on one connection (the instance, or one Azure SQL database).</summary>
    private async Task<(List<BlockingChain> Chains, List<(int Secs, object Row)> Trans, double Oldest)> ReadBlockingAsync(SqlConnection conn, CancellationToken ct)
    {
        var rows = new List<BlockRow>();
        await using (var cmd = new SqlCommand(@"SELECT r.session_id, r.blocking_session_id, r.wait_time, r.wait_type, r.wait_resource, DB_NAME(r.database_id), s.login_name, s.host_name, s.program_name, s.status, LEFT(t.text, 3000)
            FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t WHERE r.blocking_session_id <> 0 AND r.session_id <> @@SPID", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                rows.Add(new BlockRow(I(r, 0), I(r, 1), (long)D(r.GetValue(2)), S(r, 3), S(r, 4), S(r, 5), S(r, 6), S(r, 7), S(r, 8), S(r, 9), null, SqlSanitizer.Normalize(S(r, 10), 400)));

        var chains = new List<BlockingChain>();
        if (rows.Count > 0)
        {
            var headIds = rows.Select(r => r.BlockerId).Where(i => i > 0).Distinct().ToList();
            var details = new Dictionary<int, BlockRow>();
            if (headIds.Count > 0)
            {
                var ids = string.Join(",", headIds);   // integers only: nothing user-controlled reaches the statement
                await using var cmd = new SqlCommand($@"SELECT s.session_id, s.login_name, s.host_name, s.program_name, s.status, DB_NAME(s.database_id),
                        (SELECT MIN(DATEDIFF(SECOND, at.transaction_begin_time, SYSDATETIME())) FROM sys.dm_tran_session_transactions st JOIN sys.dm_tran_active_transactions at ON at.transaction_id = st.transaction_id WHERE st.session_id = s.session_id),
                        (SELECT LEFT(t.text, 3000) FROM sys.dm_exec_connections c CROSS APPLY sys.dm_exec_sql_text(c.most_recent_sql_handle) t WHERE c.session_id = s.session_id)
                    FROM sys.dm_exec_sessions s WHERE s.session_id IN ({ids})", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                    details[I(r, 0)] = new BlockRow(I(r, 0), 0, 0, null, null, S(r, 5), S(r, 1), S(r, 2), S(r, 3), S(r, 4), r.IsDBNull(6) ? null : (int)D(r.GetValue(6)), SqlSanitizer.Normalize(S(r, 7), 400));
            }
            var all = new List<BlockRow>(rows);
            foreach (var (id, d) in details)
            {
                var i = all.FindIndex(x => x.SessionId == id);
                if (i >= 0) all[i] = all[i] with { Login = d.Login, Host = d.Host, Program = d.Program, Status = d.Status, OpenTranSeconds = d.OpenTranSeconds, Database = d.Database ?? all[i].Database, Statement = string.IsNullOrEmpty(all[i].Statement) ? d.Statement : all[i].Statement };
                else all.Add(d);
            }
            chains = BlockingAnalyzer.Analyze(all);
        }
        // long-running open transactions: they hold locks and stop log reuse even when idle
        var trans = new List<(int Secs, object Row)>(); double oldest = 0;
        try
        {
            await using var cmd = new SqlCommand(@"SELECT TOP (10) s.session_id, s.login_name, DB_NAME(s.database_id), s.status, DATEDIFF(SECOND, MIN(at.transaction_begin_time), SYSDATETIME())
                FROM sys.dm_tran_session_transactions st JOIN sys.dm_tran_active_transactions at ON at.transaction_id = st.transaction_id JOIN sys.dm_exec_sessions s ON s.session_id = st.session_id
                WHERE s.is_user_process = 1 AND s.session_id <> @@SPID AND ISNULL(s.program_name, N'') <> N'VishAi Monitor' GROUP BY s.session_id, s.login_name, s.database_id, s.status ORDER BY 5 DESC", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) { var secs = (int)D(r.GetValue(4)); oldest = Math.Max(oldest, secs); trans.Add((secs, new { session = I(r, 0), login = S(r, 1), database = S(r, 2), status = S(r, 3), seconds = secs })); }
        }
        catch (SqlException) { /* the blocking part still stands */ }
        return (chains, trans, oldest);
    }

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n];

    // ================================================================================================================ deadlocks

    private async Task<CollectorOutcome> DeadlocksAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        if (IsAzureDb(ctx)) return await AzureDeadlocksAsync(ctx, ct);
        var tid = ctx.Target.Id; var now = DateTime.UtcNow;
        await using var conn = await OpenAsync(ctx, null, ct);
        string? xml;
        await using (var cmd = new SqlCommand("SELECT CAST(st.target_data AS nvarchar(max)) FROM sys.dm_xe_session_targets st JOIN sys.dm_xe_sessions s ON s.address = st.event_session_address WHERE s.name = N'system_health' AND st.target_name = N'ring_buffer'", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
            xml = await cmd.ExecuteScalarAsync(ct) as string;
        if (xml is null) return CollectorOutcome.Unsupported("The system_health Extended Events session is not running on this instance.");
        var parsed = ParseRingBufferDeadlocks(xml);
        // The ring buffer's XML view is capped (about 4 MB, marked truncated="1"): on a busy server the newest deadlocks are not in it.
        // system_health also writes event files on SQL Server, which keep them, so those are read too (each deadlock is stored once by key).
        var since = await _db.DbaDeadlockEvents.Where(d => d.TargetId == tid).MaxAsync(d => (DateTime?)d.OccurredUtc, ct) is { } last ? last.AddHours(-1) : now.AddDays(-14);
        parsed.AddRange(await ReadDeadlockFilesAsync(conn, since, _opt.CollectorTimeoutSeconds, ct));
        var added = await StoreDeadlocksAsync(tid, parsed.GroupBy(d => d.Key).Select(g => g.First()).ToList(), now, ct);
        return CollectorOutcome.Ok(added, now);
    }

    /// <summary>
    /// Deadlocks from system_health's event files (SQL Server). Returns nothing where there are none or they cannot be read
    /// (Managed Instance keeps system_health in memory only; a login without VIEW SERVER STATE): the ring buffer still counts then.
    /// </summary>
    internal static async Task<List<ParsedDeadlock>> ReadDeadlockFilesAsync(SqlConnection conn, DateTime sinceUtc, int timeoutSeconds, CancellationToken ct)
    {
        const string Base = "SELECT CAST(event_data AS nvarchar(max)) FROM sys.fn_xe_file_target_read_file(N'system_health*.xel', NULL, NULL, NULL) WHERE object_name = N'xml_deadlock_report'";
        var list = new List<ParsedDeadlock>();
        // timestamp_utc exists from SQL Server 2017; older versions read every deadlock in the files (few) and rely on the dedupe.
        // The CAST matters: a bare timestamp_utc predicate is pushed into the file reader, which then returns no rows at all (seen on SQL Server 2019).
        foreach (var sql in new[] { Base + " AND CAST(timestamp_utc AS datetime2) >= @since", Base })
        {
            try
            {
                await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = timeoutSeconds };
                cmd.Parameters.Add(new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = sinceUtc });
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                    if (!r.IsDBNull(0) && DeadlockParser.Parse(r.GetString(0)) is { } d) list.Add(d);
                return list;
            }
            catch (SqlException ex) when (ex.Number == 207 && list.Count == 0) { /* no timestamp_utc column: try without it */ }
            catch (SqlException) { return list; }
        }
        return list;
    }

    /// <summary>Stores deadlocks not seen before (sources keep old events) and records how many were read.</summary>
    private async Task<int> StoreDeadlocksAsync(int tid, List<ParsedDeadlock> parsed, DateTime now, CancellationToken ct)
    {
        var known = (await _db.DbaDeadlockEvents.Where(d => d.TargetId == tid && d.OccurredUtc >= now.AddDays(-14)).Select(d => d.DeadlockKey).ToListAsync(ct)).ToHashSet();
        var added = 0;
        foreach (var d in parsed)
        {
            if (!known.Add(d.Key)) continue;     // the ring buffer keeps old events: each is stored once
            _db.DbaDeadlockEvents.Add(new DbaDeadlockEvent { TargetId = tid, DeadlockKey = d.Key, OccurredUtc = d.OccurredUtc ?? now, CollectedUtc = now, VictimCount = d.VictimCount, ProcessCount = d.Processes.Count, Databases = Trunc(d.Databases, 300), Objects = Trunc(d.Objects, 600), Summary = Trunc(d.Summary, 1000), GraphJson = d.ToJson() });
            added++;
        }
        _db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "deadlock.read", Scope = "", Value = parsed.Count, Value2 = added, CollectedUtc = now });
        await _db.SaveChangesAsync(ct);
        return added;
    }

    /// <summary>
    /// Azure SQL Database has no system_health session. Deadlocks come from Azure's built-in capture (master, whole logical server; needs a server-level login)
    /// and from any running database-scoped session with a ring buffer. Nothing is created: when neither is readable the DBA gets the script to start a session.
    /// </summary>
    private async Task<CollectorOutcome> AzureDeadlocksAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var tid = ctx.Target.Id; var now = DateTime.UtcNow;
        var parsed = new List<ParsedDeadlock>(); var sources = new List<string>(); var notes = new List<string>();
        var logicalServer = string.Equals(ctx.Info?.ConnectedDatabase, "master", StringComparison.OrdinalIgnoreCase);
        try
        {
            await using var m = await OpenAsync(ctx, "master", ct);
            var events = new List<string>();
            await using (var cmd = new SqlCommand(AzureSql.DeadlockTelemetry, m) { CommandTimeout = _opt.CollectorTimeoutSeconds * 2 })
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) if (!r.IsDBNull(0)) events.Add(r.GetString(0));
            var all = ParseRingBufferDeadlocks("<events>" + string.Concat(events) + "</events>");
            // Connected to one database: only the deadlocks that involve it (the capture covers the whole logical server).
            var mine = ctx.Info?.ConnectedDatabase;
            parsed.AddRange(logicalServer || string.IsNullOrEmpty(mine) ? all : all.Where(d => string.IsNullOrEmpty(d.Databases) || d.Databases.Contains(mine, StringComparison.OrdinalIgnoreCase)));
            sources.Add("Azure's built-in deadlock capture (master)");
        }
        catch (SqlException ex) { notes.Add("built-in capture in master: " + MonitorService.FriendlyError(ex)); }

        var (done, failed, perm) = await ForEachAzureDbAsync(ctx, async (c, label) =>
        {
            await using var cmd = new SqlCommand(AzureSql.DbXeRingBuffers, c) { CommandTimeout = _opt.CollectorTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (r.IsDBNull(1)) continue;
                var data = r.GetString(1);
                if (!data.Contains("deadlock_report", StringComparison.OrdinalIgnoreCase)) continue;     // a session that does not capture deadlocks
                parsed.AddRange(ParseRingBufferDeadlocks(data));
                sources.Add($"session {r.GetString(0)} in {label}");
            }
        }, ct);
        notes.AddRange(failed.Select(f => "database sessions: " + f));

        if (sources.Count == 0 && done == 0 && failed.Count > 0 && !perm) return CollectorOutcome.Failed(failed[0]);     // unreachable: not a permission question
        if (sources.Count == 0)
            return CollectorOutcome.Permission("No deadlock source is readable on this Azure SQL Database. Azure's built-in capture is read in master and needs a server-level login (server admin or ##MS_ServerStateReader##); " +
                "otherwise a DBA can start a database-scoped Extended Events session (script on the capability matrix). " + string.Join(" ", notes.Take(2)));
        var unique = parsed.GroupBy(d => d.Key).Select(g => g.First()).ToList();
        var added = await StoreDeadlocksAsync(tid, unique, now, ct);
        _db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "deadlock.source", Scope = "", Value = sources.Count, Extra = Trunc(string.Join("; ", sources.Distinct()), 1000), CollectedUtc = now });
        await _db.SaveChangesAsync(ct);
        // master being unreadable is normal for a contained user with a database session; a database that could not be read is not.
        return failed.Count > 0 ? new CollectorOutcome("Partial", added, "Partial", "Some databases could not be read: " + string.Join("; ", failed.Take(3)), now) : CollectorOutcome.Ok(added, now);
    }

    public static List<ParsedDeadlock> ParseRingBufferDeadlocks(string targetData)
    {
        var list = new List<ParsedDeadlock>();
        XDocument doc;
        try { doc = XDocument.Parse(targetData); } catch (System.Xml.XmlException) { return list; }
        foreach (var ev in doc.Descendants("event").Where(e => (string?)e.Attribute("name") is "xml_deadlock_report" or "database_xml_deadlock_report"))
            if (DeadlockParser.Parse(ev.ToString()) is { } d) list.Add(d);
        return list;
    }

    // ================================================================================================================ queries

    private async Task<CollectorOutcome> QueriesAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var tid = ctx.Target.Id; var now = DateTime.UtcNow;
        var list = new List<DbaQuerySample>();
        if (IsAzureDb(ctx))
        {
            // Azure SQL Database: the plan cache is per database, so each database is read on its own connection.
            var (done, failed, perm) = await ForEachAzureDbAsync(ctx, (c, _) => ReadQueriesAsync(ctx, c, list, now, ct), ct);
            _db.DbaQuerySamples.AddRange(list);
            await _db.SaveChangesAsync(ct);
            return AzureOutcome(done, failed, perm, list.Count, now, AzureStateGrant);
        }
        await using (var conn = await OpenAsync(ctx, null, ct)) await ReadQueriesAsync(ctx, conn, list, now, ct);
        _db.DbaQuerySamples.AddRange(list);
        await _db.SaveChangesAsync(ct);
        return CollectorOutcome.Ok(list.Count, now);
    }

    private async Task ReadQueriesAsync(DbaCollectContext ctx, SqlConnection conn, List<DbaQuerySample> list, DateTime now, CancellationToken ct)
    {
        var tid = ctx.Target.Id;
        var start = await SqlStartAsync(ctx, conn, ct);
        // Azure SQL Database: everything in this plan cache belongs to the connection's database.
        var dbExpr = IsAzureDb(ctx) ? "DB_NAME()" : "MAX(DB_NAME(TRY_CONVERT(int, pa.value)))";
        // The monitor's own statements (they read sys.dm_) are left out of the picture.
        await using (var cmd = new SqlCommand($@"SELECT TOP (50) CONVERT(varchar(40), qs.query_hash, 1), {dbExpr}, SUM(qs.execution_count), SUM(qs.total_worker_time) / 1000, SUM(qs.total_elapsed_time) / 1000,
                SUM(qs.total_logical_reads), SUM(qs.total_logical_writes), SUM(qs.total_rows), MIN(qs.creation_time),
                MAX(LEFT(SUBSTRING(st.text, qs.statement_start_offset / 2 + 1, ((CASE qs.statement_end_offset WHEN -1 THEN DATALENGTH(st.text) ELSE qs.statement_end_offset END) - qs.statement_start_offset) / 2 + 1), 3000))
            FROM sys.dm_exec_query_stats qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st OUTER APPLY (SELECT value FROM sys.dm_exec_plan_attributes(qs.plan_handle) WHERE attribute = N'dbid') pa
            WHERE qs.query_hash <> 0x0 AND st.text NOT LIKE N'%sys.dm[_]%' GROUP BY qs.query_hash ORDER BY SUM(qs.total_worker_time) DESC", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                list.Add(new DbaQuerySample
                {
                    TargetId = tid, CollectedUtc = now, QueryHash = r.GetString(0), DatabaseName = S(r, 1), ExecutionCount = (long)D(r.GetValue(2)), TotalCpuMs = (long)D(r.GetValue(3)), TotalElapsedMs = (long)D(r.GetValue(4)),
                    TotalLogicalReads = (long)D(r.GetValue(5)), TotalLogicalWrites = (long)D(r.GetValue(6)), TotalRows = (long)D(r.GetValue(7)), PlanCreatedUtc = r.IsDBNull(8) ? null : ctx.ServerToUtc(r.GetDateTime(8)), SqlStartUtc = start,
                    StatementText = SqlSanitizer.Normalize(S(r, 9), 500)
                });
    }

    // ================================================================================================================ indexes + statistics

    private async Task<CollectorOutcome> IndexesAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var tid = ctx.Target.Id; var now = DateTime.UtcNow;
        var resolve = await _policies.ResolverAsync<PerformancePolicy>(PolicyKeys.Performance, tid, ctx.Profile.Environment, ct);
        var dbs = await _db.DbaDatabases.AsNoTracking().Where(d => d.TargetId == tid && d.Included && d.State == "ONLINE" && !d.IsSystem).OrderBy(d => d.Name).Take(_opt.MaxAdvisorDatabases).ToListAsync(ct);
        double uptimeDays = 0;
        await using (var master = await OpenAsync(ctx, null, ct)) { var st = await SqlStartAsync(ctx, master, ct); uptimeDays = st is { } s ? Math.Max(0, (now - s).TotalDays) : 0; }
        var total = 0; var failed = new List<string>();
        foreach (var d in dbs)
        {
            var p = resolve(d.Name);
            var ruleIds = new[] { RuleIds.IndexMissing, RuleIds.IndexUnused, RuleIds.IndexDuplicate, RuleIds.IndexFragmentation, RuleIds.StatsStale };
            if (!p.AdviceEnabled) { await DbaRecommendationStore.SyncAsync(_db, tid, r => r.DatabaseName == d.Name, ruleIds, new List<Advice>(), "", "", "Full", now, ct); continue; }
            try
            {
                await using var conn = await OpenAsync(ctx, d.Name, ct);
                var missing = await ReadMissingIndexesAsync(conn, d.Name, ct);
                var defs = await ReadIndexDefsAsync(conn, d.Name, ct);
                var usage = await ReadIndexUsageAsync(conn, d.Name, ct);
                var stats = p.StatsEnabled ? await ReadStatsAsync(conn, d.Name, ct) : new List<StatRow>();
                var frag = p.FragmentationEnabled ? await ReadFragAsync(conn, d.Name, p, ct) : new List<IndexFragRow>();
                var advice = new List<Advice>();
                advice.AddRange(IndexAdvisor.Missing(missing, defs, uptimeDays, p).OrderByDescending(a => a.Score).Take(25));
                advice.AddRange(IndexAdvisor.Unused(defs, usage, uptimeDays, p).OrderByDescending(a => a.Score).Take(25));
                advice.AddRange(IndexAdvisor.Duplicates(defs).OrderByDescending(a => a.Score).Take(25));
                advice.AddRange(IndexAdvisor.Fragmentation(frag, p).OrderByDescending(a => a.Score).Take(25));
                advice.AddRange(IndexAdvisor.Statistics(stats, now, p).OrderByDescending(a => a.Score).Take(25));
                total += advice.Count;
                await DbaRecommendationStore.SyncAsync(_db, tid, r => r.DatabaseName == d.Name, ruleIds, advice, "Index and statistics DMVs, " + d.Name, $"statistics cover {uptimeDays:0.#} days since restart", "Full", now, ct);
            }
            catch (SqlException ex) { failed.Add($"{d.Name}: {MonitorService.FriendlyError(ex)}"); }
        }
        if (failed.Count > 0 && failed.Count == dbs.Count && dbs.Count > 0)
            return failed.Any(f => f.Contains("ermission", StringComparison.OrdinalIgnoreCase) || f.Contains("denied", StringComparison.OrdinalIgnoreCase))
                ? CollectorOutcome.Permission("Index and statistics advice needs VIEW DATABASE STATE in each database (GRANT VIEW DATABASE STATE TO [monitor_user];). " + failed[0])
                : CollectorOutcome.Failed(failed[0]);
        return failed.Count > 0 ? new CollectorOutcome("Partial", total, "Partial", "Some databases could not be read: " + string.Join("; ", failed.Take(3)), now) : CollectorOutcome.Ok(total, now);
    }

    private async Task<List<MissingIndexRow>> ReadMissingIndexesAsync(SqlConnection conn, string db, CancellationToken ct)
    {
        var list = new List<MissingIndexRow>();
        await using var cmd = new SqlCommand(@"SELECT TOP (200) SCHEMA_NAME(o.schema_id), o.name, mid.equality_columns, mid.inequality_columns, mid.included_columns, migs.user_seeks, migs.user_scans, migs.avg_total_user_cost, migs.avg_user_impact, migs.last_user_seek
            FROM sys.dm_db_missing_index_group_stats migs JOIN sys.dm_db_missing_index_groups mig ON mig.index_group_handle = migs.group_handle JOIN sys.dm_db_missing_index_details mid ON mid.index_handle = mig.index_handle
            JOIN sys.objects o ON o.object_id = mid.object_id WHERE mid.database_id = DB_ID() ORDER BY migs.avg_total_user_cost * migs.avg_user_impact * (migs.user_seeks + migs.user_scans) DESC", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(new MissingIndexRow(db, r.GetString(0), r.GetString(1), S(r, 2), S(r, 3), S(r, 4), (long)D(r.GetValue(5)), (long)D(r.GetValue(6)), D(r.GetValue(7)), D(r.GetValue(8)), null));
        return list;
    }

    private async Task<List<IndexDef>> ReadIndexDefsAsync(SqlConnection conn, string db, CancellationToken ct)
    {
        var list = new List<IndexDef>();
        await using var cmd = new SqlCommand(@"SELECT s.name, t.name, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_unique_constraint, i.is_disabled, i.has_filter, i.filter_definition,
                STUFF((SELECT N',' + c.name + CASE WHEN ic.is_descending_key = 1 THEN N' DESC' ELSE N'' END FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                    WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 AND ic.key_ordinal > 0 ORDER BY ic.key_ordinal FOR XML PATH(N''), TYPE).value('.', 'nvarchar(max)'), 1, 1, N''),
                STUFF((SELECT N',' + c.name FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                    WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1 ORDER BY c.name FOR XML PATH(N''), TYPE).value('.', 'nvarchar(max)'), 1, 1, N''),
                ISNULL(SUM(ps.used_page_count), 0) * 8 / 1024.0, ISNULL(SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.row_count ELSE 0 END), 0), i.type
            FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id LEFT JOIN sys.dm_db_partition_stats ps ON ps.object_id = i.object_id AND ps.index_id = i.index_id
            WHERE i.index_id > 0 AND t.is_ms_shipped = 0 GROUP BY s.name, t.name, i.name, i.type_desc, i.type, i.is_unique, i.is_primary_key, i.is_unique_constraint, i.is_disabled, i.has_filter, i.filter_definition, i.object_id, i.index_id", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds * 2 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var keys = (S(r, 10) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
            var inc = (S(r, 11) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
            if (r.IsDBNull(2)) continue;
            list.Add(new IndexDef(db, r.GetString(0), r.GetString(1), r.GetString(2), keys, inc, r.GetBoolean(4), r.GetBoolean(5), r.GetBoolean(6), r.GetBoolean(7), Convert.ToInt32(r.GetValue(14), CultureInfo.InvariantCulture) == 1, r.GetBoolean(8) ? (S(r, 9) ?? "filtered") : null, r.GetString(3), D(r.GetValue(12)), (long)D(r.GetValue(13))));
        }
        return list;
    }

    private async Task<List<IndexUsageRow>> ReadIndexUsageAsync(SqlConnection conn, string db, CancellationToken ct)
    {
        var list = new List<IndexUsageRow>();
        await using var cmd = new SqlCommand(@"SELECT s.name, t.name, i.name, us.user_seeks, us.user_scans, us.user_lookups, us.user_updates FROM sys.dm_db_index_usage_stats us
            JOIN sys.indexes i ON i.object_id = us.object_id AND i.index_id = us.index_id JOIN sys.tables t ON t.object_id = i.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE us.database_id = DB_ID() AND i.index_id > 0 AND i.name IS NOT NULL", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(new IndexUsageRow(db, r.GetString(0), r.GetString(1), r.GetString(2), (long)D(r.GetValue(3)), (long)D(r.GetValue(4)), (long)D(r.GetValue(5)), (long)D(r.GetValue(6))));
        return list;
    }

    private async Task<List<StatRow>> ReadStatsAsync(SqlConnection conn, string db, CancellationToken ct)
    {
        var list = new List<StatRow>();
        await using var cmd = new SqlCommand(@"SELECT TOP (500) s.name, t.name, st.name, sp.rows, sp.modification_counter, sp.last_updated, CAST(DATABASEPROPERTYEX(DB_NAME(), 'IsAutoUpdateStatistics') AS int)
            FROM sys.stats st JOIN sys.tables t ON t.object_id = st.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id CROSS APPLY sys.dm_db_stats_properties(st.object_id, st.stats_id) sp
            WHERE t.is_ms_shipped = 0 AND sp.modification_counter > 0 AND sp.rows >= 1000 ORDER BY sp.modification_counter DESC", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds * 2 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(new StatRow(db, r.GetString(0), r.GetString(1), r.GetString(2), (long)D(r.GetValue(3)), (long)D(r.GetValue(4)), r.IsDBNull(5) ? null : DbaTime.LocalToUtc(r.GetDateTime(5), null, 0), r.IsDBNull(6) || Convert.ToInt32(r.GetValue(6), CultureInfo.InvariantCulture) == 1));
        return list;
    }

    private async Task<List<IndexFragRow>> ReadFragAsync(SqlConnection conn, string db, PerformancePolicy p, CancellationToken ct)
    {
        var list = new List<IndexFragRow>();
        await using var cmd = new SqlCommand(@"SELECT TOP (200) s.name, t.name, i.name, ps.page_count, ps.avg_fragmentation_in_percent FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'LIMITED') ps
            JOIN sys.indexes i ON i.object_id = ps.object_id AND i.index_id = ps.index_id JOIN sys.tables t ON t.object_id = i.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE ps.index_id > 0 AND ps.page_count >= @min AND i.name IS NOT NULL ORDER BY ps.page_count DESC", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds * 3 };
        cmd.Parameters.Add(new SqlParameter("@min", System.Data.SqlDbType.Int) { Value = p.FragmentationMinPages });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(new IndexFragRow(db, r.GetString(0), r.GetString(1), r.GetString(2), (long)D(r.GetValue(3)), D(r.GetValue(4))));
        return list;
    }

    // ================================================================================================================ configuration

    /// <summary>The newest compatibility level Azure SQL Database offers to every database (170 is still rolling out).</summary>
    internal const int AzureNewestCompatLevel = 160;

    private async Task<CollectorOutcome> ConfigAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var tid = ctx.Target.Id; var now = DateTime.UtcNow;
        var info = ctx.Info!;
        var policy = (await _policies.ResolverAsync<PerformancePolicy>(PolicyKeys.Performance, tid, ctx.Profile.Environment, ct))(null);
        var azure = IsAzureDb(ctx);     // Azure SQL Database: no server settings to judge (memory, MAXDOP are the service's or database-scoped)
        await using var conn = await OpenAsync(ctx, null, ct);
        var cfg = new SortedDictionary<string, long>(StringComparer.Ordinal);
        if (!azure)
        await using (var cmd = new SqlCommand("SELECT name, CAST(value_in_use AS bigint) FROM sys.configurations WHERE name IN (N'max server memory (MB)', N'min server memory (MB)', N'max degree of parallelism', N'cost threshold for parallelism', N'optimize for ad hoc workloads', N'backup compression default', N'remote admin connections', N'max worker threads')", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) cfg[r.GetString(0)] = (long)D(r.GetValue(1));
        var dbOptions = new List<DatabaseOptions>();
        await using (var cmd = new SqlCommand("SELECT name, database_id, is_auto_close_on, is_auto_shrink_on, page_verify_option_desc, is_auto_create_stats_on, is_auto_update_stats_on, compatibility_level, is_read_committed_snapshot_on, is_query_store_on, state_desc, is_read_only FROM sys.databases", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                dbOptions.Add(new DatabaseOptions(r.GetString(0), azure ? string.Equals(r.GetString(0), "master", StringComparison.OrdinalIgnoreCase) : r.GetInt32(1) <= 4, S(r, 10) ?? "", r.GetBoolean(2), r.GetBoolean(3), S(r, 4) ?? "", r.GetBoolean(5), r.GetBoolean(6), Convert.ToInt32(r.GetValue(7), CultureInfo.InvariantCulture), r.GetBoolean(8), r.GetBoolean(9), r.GetBoolean(11)));

        // change history: a snapshot is stored only when something differs from the last one
        async Task Snapshot(string kind, string scope, object value)
        {
            var json = JsonSerializer.Serialize(value); var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            var last = await _db.DbaConfigSnapshots.AsNoTracking().Where(x => x.TargetId == tid && x.Kind == kind && x.ScopeName == scope).OrderByDescending(x => x.CollectedUtc).Select(x => x.Hash).FirstOrDefaultAsync(ct);
            if (last != hash) _db.DbaConfigSnapshots.Add(new DbaConfigSnapshot { TargetId = tid, CollectedUtc = now, Kind = kind, ScopeName = scope, Hash = hash, Json = json });
        }
        var failed = new List<string>();
        if (!azure) await Snapshot("Server", "server", cfg);
        else
        {
            // Each database's scoped configuration (MAXDOP, cardinality estimation, parameter sniffing ...): changes are kept as history.
            var scoped = new List<(string Db, SortedDictionary<string, string> Values)>();
            var res = await ForEachAzureDbAsync(ctx, async (c, label) =>
            {
                var v = new SortedDictionary<string, string>(StringComparer.Ordinal); var name = label;
                await using (var cmd = new SqlCommand(AzureSql.DbScopedConfig + "; SELECT DB_NAME()", c) { CommandTimeout = _opt.CollectorTimeoutSeconds })
                await using (var r = await cmd.ExecuteReaderAsync(ct))
                {
                    while (await r.ReadAsync(ct)) v[r.GetString(0)] = S(r, 1) ?? "";
                    if (await r.NextResultAsync(ct) && await r.ReadAsync(ct)) name = S(r, 0) ?? label;
                }
                scoped.Add((name, v));
            }, ct);
            failed = res.Failed;
            foreach (var (db, v) in scoped) await Snapshot("DatabaseScoped", db, v);
        }
        foreach (var d in dbOptions.Where(d => !d.IsSystem)) await Snapshot("Database", d.Name, new { d.AutoClose, d.AutoShrink, d.PageVerify, d.AutoCreateStats, d.AutoUpdateStats, d.CompatLevel, d.Rcsi, d.QueryStoreOn, d.State, d.IsReadOnly });

        var advice = new List<Advice>();
        if (policy.ConfigAdviceEnabled)
        {
            var sc = new ServerConfig(cfg.GetValueOrDefault("max server memory (MB)", 2147483647), cfg.GetValueOrDefault("min server memory (MB)"), (int)cfg.GetValueOrDefault("max degree of parallelism"), (int)cfg.GetValueOrDefault("cost threshold for parallelism", 5),
                cfg.GetValueOrDefault("optimize for ad hoc workloads") == 1, info.CpuCount ?? 0, info.SchedulerCount ?? 0, info.NumaNodes ?? 1, info.MemoryMb ?? 0);
            if (!azure) advice.AddRange(ConfigAdvisor.Server(sc, info.PlatformClass == PlatformClass.ManagedInstance));
            var included = (await _db.DbaDatabases.AsNoTracking().Where(d => d.TargetId == tid && d.Included).Select(d => d.Name).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Azure SQL Database reports engine version 12 but runs the newest engine: compare with the newest level it offers.
            advice.AddRange(ConfigAdvisor.Databases(dbOptions.Where(d => included.Contains(d.Name)), azure ? AzureNewestCompatLevel : (info.ProductMajor ?? 0) * 10));
        }
        var ruleIds = new[] { RuleIds.ConfigMemory, RuleIds.ConfigMaxDop, RuleIds.ConfigCostThreshold, RuleIds.ConfigDatabase };
        await DbaRecommendationStore.SyncAsync(_db, tid, _ => true, ruleIds, advice, azure ? "sys.databases, sys.database_scoped_configurations" : "sys.configurations, sys.databases", "current settings", failed.Count > 0 ? "Partial" : "Full", now, ct);
        return failed.Count > 0 ? new CollectorOutcome("Partial", advice.Count, "Partial", "Some databases could not be read: " + string.Join("; ", failed.Take(3)), now) : CollectorOutcome.Ok(advice.Count, now);
    }
}
