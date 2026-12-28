using System.Globalization;
using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Monitoring.Ai;

namespace ReportScheduler.Services.Monitoring;

/// <summary>One part of the CPU drill-down: its rows, or why it could not be read. A part that fails never hides the others.</summary>
public sealed class DbCpuPart
{
    public ResultSetDto? Data { get; set; }
    public string? Error { get; set; }
    public string? Source { get; set; }
}

/// <summary>What is using the CPU of one database: running requests, CPU history, top queries, waits, and a plain verdict.</summary>
public sealed class DbCpuReport
{
    public int TargetId { get; set; }
    public string Server { get; set; } = "";
    public string Database { get; set; } = "";
    public string Platform { get; set; } = "";
    public DateTime GeneratedUtc { get; set; } = DateTime.UtcNow;
    public DbCpuPart Running { get; set; } = new();
    public DbCpuPart History { get; set; } = new();
    public DbCpuPart TopQueries { get; set; } = new();
    public DbCpuPart Waits { get; set; } = new();
    public DbCpuPart Share { get; set; } = new();
    public DbCpuVerdict Verdict { get; set; } = new("", "ok", new List<string>(), new List<string>());
    public bool CanKill { get; set; }
    public bool Redacted { get; set; }
}

public sealed record DbCpuVerdict(string Headline, string Level, List<string> Facts, List<string> Steps);

/// <summary>
/// Reads, for one database, what is using its CPU. Everything is read-only and bounded (TOP n, one hour of history, short timeouts).
/// Azure SQL Database: every view is per database, so it connects to that database (and falls back to sys.resource_stats in master for history).
/// SQL Server / Managed Instance: requests are filtered by database id; CPU history is the server's (SQL Server has no per-database CPU counter),
/// shown with this database's share of the CPU recorded in the plan cache.
/// </summary>
public sealed class DatabaseCpuService
{
    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;
    private const int Timeout = 20;

    public DatabaseCpuService(MonitorTargets targets, MonitorService monitor) { _targets = targets; _monitor = monitor; }

    internal const string RunningSql = """
        SELECT TOP (50) r.session_id, r.blocking_session_id, s.login_name, s.host_name, s.program_name,
          r.status, r.command, r.cpu_time AS cpu_ms, r.total_elapsed_time AS elapsed_ms,
          r.logical_reads, r.writes, r.wait_type, r.wait_time AS wait_ms, r.last_wait_type,
          r.granted_query_memory * 8 AS granted_kb, r.percent_complete, s.open_transaction_count AS open_tran,
          OBJECT_NAME(t.objectid, t.dbid) AS object_name,
          SUBSTRING(t.text, (r.statement_start_offset / 2) + 1, ((CASE r.statement_end_offset WHEN -1 THEN DATALENGTH(t.text) ELSE r.statement_end_offset END - r.statement_start_offset) / 2) + 1) AS statement_text,
          CONVERT(varchar(130), r.query_hash, 1) AS query_hash, r.start_time
        FROM sys.dm_exec_requests r
        JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
        OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
        WHERE s.is_user_process = 1 AND r.session_id <> @@SPID AND r.database_id = DB_ID(@db)
          AND ISNULL(s.program_name, N'') NOT LIKE N'VishAi%'
          AND ISNULL(r.wait_type, N'') NOT IN (N'WAITFOR', N'BROKER_RECEIVE_WAITFOR', N'SP_SERVER_DIAGNOSTICS_SLEEP', N'XE_LIVE_TARGET_TVF', N'TRACEWRITE')
        ORDER BY r.cpu_time DESC;
        """;

    internal const string AzureHistorySql = """
        SELECT end_time, avg_cpu_percent AS cpu_percent, avg_data_io_percent AS data_io_percent, avg_log_write_percent AS log_io_percent,
          avg_memory_usage_percent AS memory_percent, max_worker_percent AS workers_percent, max_session_percent AS sessions_percent
        FROM sys.dm_db_resource_stats ORDER BY end_time;
        """;

    internal const string AzureMasterHistorySql = """
        SELECT end_time, avg_cpu_percent AS cpu_percent, avg_data_io_percent AS data_io_percent, avg_log_write_percent AS log_io_percent,
          CAST(NULL AS decimal(5,2)) AS memory_percent, max_worker_percent AS workers_percent, max_session_percent AS sessions_percent
        FROM sys.resource_stats WHERE database_name = @db AND end_time > DATEADD(HOUR, -24, GETUTCDATE()) ORDER BY end_time;
        """;

    internal const string ServerHistorySql = """
        SELECT TOP (60) DATEADD(MILLISECOND, -1 * (i.ms_ticks - x.[timestamp]), SYSUTCDATETIME()) AS end_time,
          x.rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]', 'int') AS cpu_percent,
          100 - x.rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/SystemIdle)[1]', 'int')
              - x.rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]', 'int') AS other_cpu_percent
        FROM (SELECT [timestamp], CONVERT(xml, record) AS rec FROM sys.dm_os_ring_buffers
              WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%') x
        CROSS JOIN sys.dm_os_sys_info i
        ORDER BY x.[timestamp] DESC;
        """;

    /// <summary>CPU recorded in the plan cache during the last hour, per database, so a server's CPU can be split by database.</summary>
    internal const string ShareSql = """
        SELECT TOP (10) DB_NAME(pd.dbid) AS database_name, SUM(qs.total_worker_time) / 1000 AS cpu_ms,
          CAST(100.0 * SUM(qs.total_worker_time) / NULLIF(SUM(SUM(qs.total_worker_time)) OVER (), 0) AS decimal(5,1)) AS cpu_share_percent
        FROM sys.dm_exec_query_stats qs
        CROSS APPLY (SELECT TOP (1) CONVERT(int, pa.value) AS dbid FROM sys.dm_exec_plan_attributes(qs.plan_handle) pa WHERE pa.attribute = N'dbid') pd
        WHERE qs.last_execution_time > DATEADD(HOUR, -1, GETDATE())
        GROUP BY pd.dbid
        ORDER BY cpu_ms DESC;
        """;

    internal const string QueryStoreTopSql = """
        WITH rs AS (
          SELECT p.query_id, SUM(r.count_executions) AS executions,
            SUM(r.avg_cpu_time * r.count_executions) / 1000 AS total_cpu_ms,
            SUM(r.avg_duration * r.count_executions) / 1000 AS total_duration_ms,
            SUM(r.avg_logical_io_reads * r.count_executions) AS total_reads,
            COUNT(DISTINCT p.plan_id) AS plan_count, MAX(r.last_execution_time) AS last_execution_time
          FROM sys.query_store_runtime_stats r
          JOIN sys.query_store_plan p ON p.plan_id = r.plan_id
          JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id = r.runtime_stats_interval_id
          WHERE i.end_time >= DATEADD(HOUR, -1, SYSUTCDATETIME())
          GROUP BY p.query_id)
        SELECT TOP (15) rs.query_id, OBJECT_NAME(q.object_id) AS object_name, rs.executions,
          CAST(rs.total_cpu_ms AS bigint) AS total_cpu_ms, CAST(rs.total_cpu_ms / NULLIF(rs.executions, 0) AS decimal(18,2)) AS avg_cpu_ms,
          CAST(100.0 * rs.total_cpu_ms / NULLIF(SUM(rs.total_cpu_ms) OVER (), 0) AS decimal(5,1)) AS cpu_share_percent,
          CAST(rs.total_duration_ms / NULLIF(rs.executions, 0) AS decimal(18,2)) AS avg_duration_ms, CAST(rs.total_reads / NULLIF(rs.executions, 0) AS bigint) AS avg_reads,
          rs.plan_count, rs.last_execution_time, qt.query_sql_text AS query_text
        FROM rs JOIN sys.query_store_query q ON q.query_id = rs.query_id
        JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
        ORDER BY rs.total_cpu_ms DESC;
        """;

    internal const string PlanCacheTopSql = """
        SELECT TOP (15) CAST(NULL AS bigint) AS query_id, OBJECT_NAME(st.objectid, st.dbid) AS object_name, qs.execution_count AS executions,
          qs.total_worker_time / 1000 AS total_cpu_ms, CAST(qs.total_worker_time / 1000.0 / qs.execution_count AS decimal(18,2)) AS avg_cpu_ms,
          CAST(100.0 * qs.total_worker_time / NULLIF(SUM(qs.total_worker_time) OVER (), 0) AS decimal(5,1)) AS cpu_share_percent,
          CAST(qs.total_elapsed_time / 1000.0 / qs.execution_count AS decimal(18,2)) AS avg_duration_ms, qs.total_logical_reads / qs.execution_count AS avg_reads,
          CAST(1 AS int) AS plan_count, qs.last_execution_time,
          SUBSTRING(st.text, (qs.statement_start_offset / 2) + 1, ((CASE qs.statement_end_offset WHEN -1 THEN DATALENGTH(st.text) ELSE qs.statement_end_offset END - qs.statement_start_offset) / 2) + 1) AS query_text
        FROM sys.dm_exec_query_stats qs
        CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
        OUTER APPLY (SELECT TOP (1) CONVERT(int, pa.value) AS dbid FROM sys.dm_exec_plan_attributes(qs.plan_handle) pa WHERE pa.attribute = N'dbid') pd
        WHERE COALESCE(st.dbid, pd.dbid) = DB_ID(@db) AND qs.last_execution_time > DATEADD(HOUR, -1, GETDATE())
        ORDER BY qs.total_worker_time DESC;
        """;

    internal const string AzureWaitsSql = """
        SELECT TOP (10) wait_type, waiting_tasks_count, wait_time_ms, signal_wait_time_ms,
          CAST(100.0 * wait_time_ms / NULLIF(SUM(wait_time_ms) OVER (), 0) AS decimal(5,1)) AS percent_of_waits
        FROM sys.dm_db_wait_stats
        WHERE wait_time_ms > 0 AND wait_type NOT IN (N'WAITFOR', N'BROKER_RECEIVE_WAITFOR', N'SP_SERVER_DIAGNOSTICS_SLEEP', N'XE_LIVE_TARGET_TVF', N'TRACEWRITE',
          N'SLEEP_TASK', N'LAZYWRITER_SLEEP', N'SQLTRACE_BUFFER_FLUSH', N'REQUEST_FOR_DEADLOCK_SEARCH', N'XE_TIMER_EVENT', N'XE_DISPATCHER_WAIT', N'CHECKPOINT_QUEUE',
          N'LOGMGR_QUEUE', N'DIRTY_PAGE_POLL', N'HADR_FILESTREAM_IOMGR_IOCOMPLETION', N'BROKER_TO_FLUSH', N'BROKER_TASK_STOP', N'SOS_WORK_DISPATCHER', N'QDS_PERSIST_TASK_MAIN_LOOP_SLEEP',
          N'QDS_ASYNC_QUEUE', N'PWAIT_EXTENSIBILITY_CLEANUP_TASK', N'WAIT_XTP_OFFLINE_CKPT_NEW_LOG', N'SP_SERVER_DIAGNOSTICS_SLEEP', N'HADR_WORK_QUEUE', N'HADR_CLUSAPI_CALL',
          N'HADR_TIMER_TASK', N'HADR_LOGCAPTURE_WAIT', N'HADR_NOTIFICATION_DEQUEUE', N'PREEMPTIVE_XE_GETTARGETSTATE', N'XE_LIVE_TARGET_TVF')
        ORDER BY wait_time_ms DESC;
        """;

    public async Task<DbCpuReport> AnalyzeAsync(MonitorTarget t, string database, bool redact, CancellationToken ct)
    {
        var rep = new DbCpuReport { TargetId = t.Id, Server = t.Name, Database = database, Redacted = redact };
        var platform = await _monitor.DetectPlatformAsync(t, ct);
        rep.Platform = platform.Label();
        var azure = platform.IsPerDatabase();
        SqlParameter[] P() => new[] { new SqlParameter("@db", System.Data.SqlDbType.NVarChar, 128) { Value = database } };   // a parameter belongs to one command only

        SqlConnection? dbConn = null;
        string? dbError = null;
        try { dbConn = await _targets.OpenAsync(t, database, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { dbError = MonitorService.FriendlyError(ex); }

        try
        {
            async Task<DbCpuPart> Run(SqlConnection? conn, string sql, string source, string? whyNot = null)
            {
                var part = new DbCpuPart { Source = source };
                if (conn is null) { part.Error = whyNot ?? dbError ?? "Could not connect."; return part; }
                try { part.Data = (await SqlRunner.RunAsync(conn, sql, P(), Timeout, maxRows: 500, ct)).FirstOrDefault() ?? new ResultSetDto(); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { part.Error = MonitorService.FriendlyError(ex); }
                return part;
            }

            rep.Running = await Run(dbConn, RunningSql, azure ? "sys.dm_exec_requests of this database" : "sys.dm_exec_requests filtered to this database");

            if (azure)
            {
                rep.History = await Run(dbConn, AzureHistorySql, "sys.dm_db_resource_stats (last hour, every 15 s)");
                if (rep.History.Error is not null)
                {
                    await using var master = await TryOpen(t, "master", ct);
                    var fb = await Run(master, AzureMasterHistorySql, "sys.resource_stats in master (last 24 h, every 5 min)", "Could not open master either.");
                    if (fb.Error is null) rep.History = fb;
                }
                rep.Waits = await Run(dbConn, AzureWaitsSql, "sys.dm_db_wait_stats (since the database last started or was moved)");
                rep.Share = new DbCpuPart { Source = "Azure SQL Database: the CPU figures above are this database's own." };
            }
            else
            {
                rep.History = await Run(dbConn, ServerHistorySql, "Server CPU (SQL Server has no per-database CPU counter): last 60 minutes, one point a minute");
                rep.Share = await Run(dbConn, ShareSql, "CPU recorded in the plan cache in the last hour, by database");
                rep.Waits = WaitsOfRunning(rep.Running);
            }

            var qs = await Run(dbConn, QueryStoreTopSql, "Query Store (last hour)");
            if (qs.Error is not null || qs.Data is { Rows.Count: 0 })
            {
                var pc = await Run(dbConn, PlanCacheTopSql, "Plan cache (statements run in the last hour)");
                if (pc.Error is null || qs.Error is not null) { if (qs.Error is not null && pc.Error is null) pc.Source += " - Query Store: " + qs.Error; qs = pc; }
            }
            rep.TopQueries = qs;
        }
        finally { if (dbConn is not null) await dbConn.DisposeAsync(); }

        if (redact)
        {
            RedactColumn(rep.Running.Data, "statement_text");
            RedactColumn(rep.TopQueries.Data, "query_text");
        }
        Clip(rep.Running.Data, "statement_text"); Clip(rep.TopQueries.Data, "query_text");
        rep.Verdict = DbCpuAdvice.Explain(Facts.From(rep, database, azure));
        return rep;
    }

    private async Task<SqlConnection?> TryOpen(MonitorTarget t, string db, CancellationToken ct)
    {
        try { return await _targets.OpenAsync(t, db, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    /// <summary>On SQL Server the cumulative waits are server-wide, so this database's waits are those of its running requests, grouped.</summary>
    internal static DbCpuPart WaitsOfRunning(DbCpuPart running)
    {
        var part = new DbCpuPart { Source = "Waits of the requests running in this database now" };
        if (running.Data is null) { part.Error = running.Error; return part; }
        var cols = running.Data.Columns;
        int wt = cols.IndexOf("wait_type"), wm = cols.IndexOf("wait_ms");
        var groups = running.Data.Rows
            .GroupBy(r => r[wt] is string s && s.Length > 0 ? s : "(running on CPU)")
            .Select(g => new object?[] { g.Key, g.Count(), g.Sum(r => Convert.ToInt64(r[wm] ?? 0L, CultureInfo.InvariantCulture)) })
            .OrderByDescending(r => (int)r[1]!).ToList();
        part.Data = new ResultSetDto { Columns = new() { "wait_type", "requests", "wait_ms" }, Rows = groups };
        return part;
    }

    private static void RedactColumn(ResultSetDto? d, string col)
    {
        if (d is null) return;
        var i = d.Columns.IndexOf(col); if (i < 0) return;
        foreach (var r in d.Rows) if (r[i] is string s) r[i] = LiteralRedactor.Redact(s, 4000);
    }

    private static void Clip(ResultSetDto? d, string col)
    {
        if (d is null) return;
        var i = d.Columns.IndexOf(col); if (i < 0) return;
        foreach (var r in d.Rows) if (r[i] is string s && s.Length > 4000) r[i] = s[..4000] + " …";
    }

    /// <summary>The numbers the verdict needs, taken out of the report (kept separate so the rules are unit-tested without SQL).</summary>
    internal sealed record Facts(string Database, bool Azure, double? CpuNow, double? CpuPeak, double? CpuAvg, int Running, long RunningCpuMs,
        string? BusiestSession, string? BusiestWhat, long? BusiestCpuMs, int Blocked, double? TopShare, string? TopWhat, int TopPlans,
        string? TopWait, double? TopWaitPct, double? DbShare, bool HistoryKnown)
    {
        public static Facts From(DbCpuReport r, string db, bool azure)
        {
            double? now = null, peak = null, avg = null;
            if (r.History.Data is { } h && h.Rows.Count > 0 && h.Columns.IndexOf("cpu_percent") is var ci and >= 0)
            {
                var vals = h.Rows.Select(x => D(x[ci])).Where(v => v is not null).Select(v => v!.Value).ToList();
                if (vals.Count > 0)
                {
                    var newestFirst = !azure;   // the server ring buffer is read newest first; resource stats oldest first
                    now = newestFirst ? vals[0] : vals[^1]; peak = vals.Max(); avg = Math.Round(vals.Average(), 1);
                }
            }
            int running = 0, blocked = 0; long runCpu = 0; string? bs = null, bw = null; long? bc = null;
            if (r.Running.Data is { } rd)
            {
                var c = rd.Columns; int cpu = c.IndexOf("cpu_ms"), sid = c.IndexOf("session_id"), blk = c.IndexOf("blocking_session_id"), obj = c.IndexOf("object_name"), st = c.IndexOf("statement_text"), cmd = c.IndexOf("command");
                running = rd.Rows.Count;
                foreach (var x in rd.Rows) { runCpu += (long)(D(x[cpu]) ?? 0); if ((D(x[blk]) ?? 0) > 0) blocked++; }
                if (rd.Rows.Count > 0)
                {
                    var top = rd.Rows[0];
                    bs = Convert.ToString(top[sid], CultureInfo.InvariantCulture); bc = (long)(D(top[cpu]) ?? 0);
                    bw = What(top[obj] as string, top[st] as string ?? top[cmd] as string);
                }
            }
            double? share = null; string? tw = null; int plans = 0;
            if (r.TopQueries.Data is { Rows.Count: > 0 } tq)
            {
                var c = tq.Columns; var top = tq.Rows[0];
                share = D(top[c.IndexOf("cpu_share_percent")]); plans = (int)(D(top[c.IndexOf("plan_count")]) ?? 0);
                tw = What(top[c.IndexOf("object_name")] as string, top[c.IndexOf("query_text")] as string);
            }
            string? wait = null; double? wp = null;
            if (r.Waits.Data is { Rows.Count: > 0 } wd)
            {
                var c = wd.Columns; var top = wd.Rows[0];
                wait = top[c.IndexOf("wait_type")] as string;
                var pi = c.IndexOf("percent_of_waits");
                wp = pi >= 0 ? D(top[pi]) : running > 0 ? Math.Round(100.0 * (D(top[c.IndexOf("requests")]) ?? 0) / running, 1) : null;
            }
            double? dbShare = null;
            if (r.Share.Data is { } sd && sd.Columns.IndexOf("database_name") is var dn and >= 0)
            {
                var row = sd.Rows.FirstOrDefault(x => string.Equals(x[dn] as string, db, StringComparison.OrdinalIgnoreCase));
                dbShare = row is null ? 0 : D(row[sd.Columns.IndexOf("cpu_share_percent")]);
            }
            return new Facts(db, azure, now, peak, avg, running, runCpu, bs, bw, bc, blocked, share, tw, plans, wait, wp, dbShare, r.History.Error is null && now is not null);
        }

        private static string What(string? obj, string? text)
        {
            if (!string.IsNullOrWhiteSpace(obj)) return obj!;
            var s = System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\s+", " ").Trim();
            return s.Length > 90 ? s[..90] + "…" : s;
        }
    }

    internal static double? D(object? v) => v switch
    {
        null or DBNull => null,
        IConvertible c when double.TryParse(Convert.ToString(c, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) => d,
        _ => null
    };
}

/// <summary>Turns the CPU facts of one database into a headline, the facts behind it, and what to do. Pure; unit-tested.</summary>
internal static class DbCpuAdvice
{
    public static DbCpuVerdict Explain(DatabaseCpuService.Facts f)
    {
        var facts = new List<string>(); var steps = new List<string>();
        var scope = f.Azure ? "this database" : "the server";
        if (f.CpuNow is { } now) facts.Add($"CPU of {scope} now: {now:0}% (last hour: average {f.CpuAvg:0}%, peak {f.CpuPeak:0}%).");
        if (!f.Azure && f.DbShare is { } ds) facts.Add($"{f.Database} used {ds:0.#}% of the CPU recorded in the plan cache in the last hour.");
        facts.Add(f.Running == 0 ? "Nothing is running in this database right now." :
            $"{f.Running} request(s) running now, {Secs(f.RunningCpuMs)} of CPU between them; the busiest is session {f.BusiestSession} ({Secs(f.BusiestCpuMs ?? 0)}): {f.BusiestWhat}.");
        if (f.Blocked > 0) facts.Add($"{f.Blocked} request(s) are blocked by another session.");
        if (f.TopShare is { } ts) facts.Add($"The top query of the last hour used {ts:0.#}% of this database's query CPU: {f.TopWhat}" + (f.TopPlans > 1 ? $" ({f.TopPlans} different plans)." : "."));
        if (f.TopWait is { } w) facts.Add($"Main wait: {w}" + (f.TopWaitPct is { } wp ? $" ({wp:0.#}%)." : "."));

        var high = (f.CpuNow ?? 0) >= 80 || (f.CpuPeak ?? 0) >= 90;
        var busyNow = f.Running > 0 && f.RunningCpuMs >= 5000;
        string level = high ? "crit" : (f.CpuNow ?? 0) >= 60 || busyNow ? "warn" : "ok";
        string headline;
        if (high && busyNow) headline = $"CPU is high and {f.Running} request(s) are using it now: start with session {f.BusiestSession}.";
        else if (high && f.TopShare >= 40) headline = $"CPU is high; one query takes {f.TopShare:0}% of it.";
        else if (high && f.Running == 0) headline = "CPU was high, but nothing is running now: the load has passed. The top queries show what caused it.";
        else if (high) headline = "CPU is high, spread over many queries.";
        else if (busyNow) headline = $"{f.Running} request(s) are running; CPU is not under pressure.";
        else headline = f.HistoryKnown ? "CPU is fine." : "CPU history could not be read; see the running requests and top queries.";

        if (busyNow && f.BusiestSession is not null)
            steps.Add($"Look at session {f.BusiestSession} under Running now (statement, wait, reads). Kill it only if it is a runaway query: its work is rolled back.");
        if (f.TopShare >= 25)
        {
            steps.Add("Tune the top query: check its plan for scans and missing indexes (Missing indexes / Advisor), and update statistics on the tables it reads.");
            if (f.TopPlans > 1) steps.Add("It has more than one plan: a plan change (parameter sniffing) may be the cause. Compare the plans in Query Store and force the good one.");
        }
        if (f.TopWait is "SOS_SCHEDULER_YIELD" or "(running on CPU)") steps.Add("The time is spent on the CPU itself (not waiting): fewer reads per query (indexes, filters) is the cure, or more CPU.");
        if (f.TopWait is "CXPACKET" or "CXCONSUMER" or "CXSYNC_PORT" or "CXSYNC_CONSUMER") steps.Add("Parallel queries dominate: review MAXDOP and 'cost threshold for parallelism' (default 5 is low), and index the queries that go parallel.");
        if (f.Blocked > 0) steps.Add("Blocking: open the Blocking panel of the server to see the head blocker.");
        if (high && f.Azure) steps.Add("If the load is legitimate and lasting, scale the database (or its elastic pool) to a larger service objective.");
        if (high && !f.Azure && f.DbShare is < 30) steps.Add($"{f.Database} is not the main CPU user of the server: check the other databases on the same server.");
        if (steps.Count == 0) steps.Add("No action needed now. Open this view again when the CPU is high to see what runs at that moment.");
        return new DbCpuVerdict(headline, level, facts, steps);
    }

    private static string Secs(long ms) => ms >= 60000 ? $"{ms / 60000.0:0.#} min" : $"{ms / 1000.0:0.#} s";
}
