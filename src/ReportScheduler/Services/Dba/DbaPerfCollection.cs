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
        await using var conn = await OpenAsync(ctx, null, ct);
        var start = await SqlStartAsync(ctx, conn, ct);
        var raw = new Dictionary<string, double>();
        var m = new List<DbaMetricSample>();
        var problems = new List<string>();
        void Add(string metric, string scope, double v, double? v2 = null, string? extra = null) => m.Add(new DbaMetricSample { TargetId = tid, Metric = metric, Scope = scope, Value = Math.Round(v, 3), Value2 = v2, Extra = extra, CollectedUtc = now });

        // --- performance counters
        var logUsed = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var gotCounters = false;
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
        foreach (var w in WatchedWaits)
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
        return !ok ? CollectorOutcome.Failed(string.Join(" ", problems)) : problems.Count > 0 ? new CollectorOutcome("Partial", m.Count, "Partial", string.Join(" ", problems), now) : CollectorOutcome.Ok(m.Count, now);
    }

    // ================================================================================================================ blocking

    private async Task<CollectorOutcome> BlockingAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var tid = ctx.Target.Id; var now = DateTime.UtcNow;
        await using var conn = await OpenAsync(ctx, null, ct);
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
        var maxWait = chains.Count == 0 ? 0 : chains.Max(c => c.MaxWaitMs) / 1000.0;
        _db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "blocking.max_wait_s", Scope = "", Value = Math.Round(maxWait, 1), Value2 = chains.Count, CollectedUtc = now });
        foreach (var c in chains.Take(20))
            _db.DbaBlockingSnapshots.Add(new DbaBlockingSnapshot
            {
                TargetId = tid, CollectedUtc = now, HeadSessionId = c.Head.SessionId, HeadLogin = c.Head.Login, HeadHost = c.Head.Host, HeadProgram = c.Head.Program, HeadDatabase = c.Head.Database, HeadStatus = c.Head.Status, HeadOpenTranSeconds = c.Head.OpenTranSeconds,
                HeadStatement = c.Head.Statement, BlockedCount = c.BlockedCount, MaxWaitSeconds = (int)(c.MaxWaitMs / 1000), TotalWaitSeconds = c.TotalWaitMs / 1000, WaitTypes = Trunc(string.Join(", ", c.Blocked.Select(b => b.WaitType).Where(x => !string.IsNullOrEmpty(x)).Distinct().Take(8)), 300),
                WaitResources = Trunc(string.Join("; ", c.Blocked.Select(b => b.WaitResource).Where(x => !string.IsNullOrEmpty(x)).Distinct().Take(5)), 600), ChainJson = JsonSerializer.Serialize(c.Blocked.Take(50))
            });

        // long-running open transactions: they hold locks and stop log reuse even when idle
        var trans = new List<object>(); double oldest = 0;
        try
        {
            await using var cmd = new SqlCommand(@"SELECT TOP (10) s.session_id, s.login_name, DB_NAME(s.database_id), s.status, DATEDIFF(SECOND, MIN(at.transaction_begin_time), SYSDATETIME())
                FROM sys.dm_tran_session_transactions st JOIN sys.dm_tran_active_transactions at ON at.transaction_id = st.transaction_id JOIN sys.dm_exec_sessions s ON s.session_id = st.session_id
                WHERE s.is_user_process = 1 AND s.session_id <> @@SPID AND ISNULL(s.program_name, N'') <> N'VishAi Monitor' GROUP BY s.session_id, s.login_name, s.database_id, s.status ORDER BY 5 DESC", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) { var secs = (int)D(r.GetValue(4)); oldest = Math.Max(oldest, secs); trans.Add(new { session = I(r, 0), login = S(r, 1), database = S(r, 2), status = S(r, 3), seconds = secs }); }
        }
        catch (SqlException) { /* the blocking part still stands */ }
        _db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "tran.oldest_seconds", Scope = "", Value = oldest, Value2 = trans.Count, Extra = trans.Count == 0 ? null : JsonSerializer.Serialize(trans), CollectedUtc = now });
        await _db.SaveChangesAsync(ct);
        return CollectorOutcome.Ok(chains.Count, now);
    }

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n];

    // ================================================================================================================ deadlocks

    private async Task<CollectorOutcome> DeadlocksAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var tid = ctx.Target.Id; var now = DateTime.UtcNow;
        await using var conn = await OpenAsync(ctx, null, ct);
        string? xml;
        await using (var cmd = new SqlCommand("SELECT CAST(st.target_data AS nvarchar(max)) FROM sys.dm_xe_session_targets st JOIN sys.dm_xe_sessions s ON s.address = st.event_session_address WHERE s.name = N'system_health' AND st.target_name = N'ring_buffer'", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
            xml = await cmd.ExecuteScalarAsync(ct) as string;
        if (xml is null) return CollectorOutcome.Unsupported("The system_health Extended Events session is not running on this instance.");
        var parsed = ParseRingBufferDeadlocks(xml);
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
        return CollectorOutcome.Ok(added, now);
    }

    public static List<ParsedDeadlock> ParseRingBufferDeadlocks(string targetData)
    {
        var list = new List<ParsedDeadlock>();
        XDocument doc;
        try { doc = XDocument.Parse(targetData); } catch (System.Xml.XmlException) { return list; }
        foreach (var ev in doc.Descendants("event").Where(e => (string?)e.Attribute("name") == "xml_deadlock_report"))
            if (DeadlockParser.Parse(ev.ToString()) is { } d) list.Add(d);
        return list;
    }

    // ================================================================================================================ queries

    private async Task<CollectorOutcome> QueriesAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var tid = ctx.Target.Id; var now = DateTime.UtcNow;
        await using var conn = await OpenAsync(ctx, null, ct);
        var start = await SqlStartAsync(ctx, conn, ct);
        var list = new List<DbaQuerySample>();
        // The monitor's own statements (they read sys.dm_) are left out of the picture.
        await using (var cmd = new SqlCommand(@"SELECT TOP (50) CONVERT(varchar(40), qs.query_hash, 1), MAX(DB_NAME(TRY_CONVERT(int, pa.value))), SUM(qs.execution_count), SUM(qs.total_worker_time) / 1000, SUM(qs.total_elapsed_time) / 1000,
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
        _db.DbaQuerySamples.AddRange(list);
        await _db.SaveChangesAsync(ct);
        return CollectorOutcome.Ok(list.Count, now);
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

    private async Task<CollectorOutcome> ConfigAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var tid = ctx.Target.Id; var now = DateTime.UtcNow;
        var info = ctx.Info!;
        var policy = (await _policies.ResolverAsync<PerformancePolicy>(PolicyKeys.Performance, tid, ctx.Profile.Environment, ct))(null);
        await using var conn = await OpenAsync(ctx, null, ct);
        var cfg = new SortedDictionary<string, long>(StringComparer.Ordinal);
        await using (var cmd = new SqlCommand("SELECT name, CAST(value_in_use AS bigint) FROM sys.configurations WHERE name IN (N'max server memory (MB)', N'min server memory (MB)', N'max degree of parallelism', N'cost threshold for parallelism', N'optimize for ad hoc workloads', N'backup compression default', N'remote admin connections', N'max worker threads')", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) cfg[r.GetString(0)] = (long)D(r.GetValue(1));
        var dbOptions = new List<DatabaseOptions>();
        await using (var cmd = new SqlCommand("SELECT name, database_id, is_auto_close_on, is_auto_shrink_on, page_verify_option_desc, is_auto_create_stats_on, is_auto_update_stats_on, compatibility_level, is_read_committed_snapshot_on, is_query_store_on, state_desc, is_read_only FROM sys.databases", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                dbOptions.Add(new DatabaseOptions(r.GetString(0), r.GetInt32(1) <= 4, S(r, 10) ?? "", r.GetBoolean(2), r.GetBoolean(3), S(r, 4) ?? "", r.GetBoolean(5), r.GetBoolean(6), Convert.ToInt32(r.GetValue(7), CultureInfo.InvariantCulture), r.GetBoolean(8), r.GetBoolean(9), r.GetBoolean(11)));

        // change history: a snapshot is stored only when something differs from the last one
        async Task Snapshot(string kind, string scope, object value)
        {
            var json = JsonSerializer.Serialize(value); var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            var last = await _db.DbaConfigSnapshots.AsNoTracking().Where(x => x.TargetId == tid && x.Kind == kind && x.ScopeName == scope).OrderByDescending(x => x.CollectedUtc).Select(x => x.Hash).FirstOrDefaultAsync(ct);
            if (last != hash) _db.DbaConfigSnapshots.Add(new DbaConfigSnapshot { TargetId = tid, CollectedUtc = now, Kind = kind, ScopeName = scope, Hash = hash, Json = json });
        }
        await Snapshot("Server", "server", cfg);
        foreach (var d in dbOptions.Where(d => !d.IsSystem)) await Snapshot("Database", d.Name, new { d.AutoClose, d.AutoShrink, d.PageVerify, d.AutoCreateStats, d.AutoUpdateStats, d.CompatLevel, d.Rcsi, d.QueryStoreOn, d.State, d.IsReadOnly });

        var advice = new List<Advice>();
        if (policy.ConfigAdviceEnabled)
        {
            var sc = new ServerConfig(cfg.GetValueOrDefault("max server memory (MB)", 2147483647), cfg.GetValueOrDefault("min server memory (MB)"), (int)cfg.GetValueOrDefault("max degree of parallelism"), (int)cfg.GetValueOrDefault("cost threshold for parallelism", 5),
                cfg.GetValueOrDefault("optimize for ad hoc workloads") == 1, info.CpuCount ?? 0, info.SchedulerCount ?? 0, info.NumaNodes ?? 1, info.MemoryMb ?? 0);
            advice.AddRange(ConfigAdvisor.Server(sc, info.PlatformClass == PlatformClass.ManagedInstance));
            var included = (await _db.DbaDatabases.AsNoTracking().Where(d => d.TargetId == tid && d.Included).Select(d => d.Name).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            advice.AddRange(ConfigAdvisor.Databases(dbOptions.Where(d => included.Contains(d.Name)), (info.ProductMajor ?? 0) * 10));
        }
        var ruleIds = new[] { RuleIds.ConfigMemory, RuleIds.ConfigMaxDop, RuleIds.ConfigCostThreshold, RuleIds.ConfigDatabase };
        await DbaRecommendationStore.SyncAsync(_db, tid, _ => true, ruleIds, advice, "sys.configurations, sys.databases", "current settings", "Full", now, ct);
        return CollectorOutcome.Ok(advice.Count, now);
    }
}
