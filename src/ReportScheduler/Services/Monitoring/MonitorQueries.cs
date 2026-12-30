using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services.Monitoring;

/// <summary>Which flavour of SQL Server the target is: the DMVs and limits differ.</summary>
public enum SqlPlatform
{
    /// <summary>SQL Server on a VM / box / container (EngineEdition 1-4).</summary>
    OnPrem,
    /// <summary>Azure SQL Managed Instance (EngineEdition 8).</summary>
    ManagedInstance,
    /// <summary>Azure SQL Database single / pooled / Hyperscale (EngineEdition 5).</summary>
    AzureDb
}

public static class SqlPlatformInfo
{
    public static SqlPlatform FromEngineEdition(int engineEdition) => engineEdition switch
    {
        5 => SqlPlatform.AzureDb,
        8 => SqlPlatform.ManagedInstance,
        _ => SqlPlatform.OnPrem
    };

    public static string Label(this SqlPlatform p) => p switch
    {
        SqlPlatform.AzureDb => "Azure SQL Database",
        SqlPlatform.ManagedInstance => "Azure SQL Managed Instance",
        _ => "SQL Server"
    };

    /// <summary>Azure SQL Database DMVs are per database, so a panel runs inside the chosen database.</summary>
    public static bool IsPerDatabase(this SqlPlatform p) => p == SqlPlatform.AzureDb;
}

/// <summary>A panel shown on the instance page. <see cref="DatabaseScoped"/> panels read the chosen database; the others read the server.</summary>
/// <param name="MasterScoped">Azure SQL Database only: the panel reads server-level views that exist in the logical server's master database.</param>
public sealed record PanelDef(string Key, string Label, string Group, bool DatabaseScoped = false, bool MasterScoped = false);

/// <summary>
/// The DBA query library. Every entry is a read-only DMV / catalog query. A <c>null</c> text means "not available on that platform".
/// Written for SQL Server 2016 SP2 and newer.
/// </summary>
public static class MonitorQueries
{
    public static readonly PanelDef[] Panels =
    {
        new("serverInfo", "Server info", "Overview"),
        new("cpuHistory", "CPU history", "Overview"),
        new("databases", "Databases", "Overview"),
        new("databaseFiles", "Files & space", "Overview", DatabaseScoped: true),
        new("disk", "Disk / storage", "Overview"),

        new("activity", "Sessions & requests", "Activity"),
        new("blocking", "Blocking", "Activity"),
        new("openTransactions", "Open transactions", "Activity"),
        new("locks", "Locks", "Activity"),
        new("deadlocks", "Deadlocks", "Activity"),

        new("waits", "Top waits", "Performance"),
        new("topQueries", "Top queries", "Performance"),
        new("ioLatency", "File IO latency", "Performance"),
        new("missingIndexes", "Missing indexes", "Performance", DatabaseScoped: true),
        new("queryStoreStatus", "Query Store status", "Performance", DatabaseScoped: true),
        new("queryStoreTop", "Query Store: top queries", "Performance", DatabaseScoped: true),
        new("queryStoreRegressed", "Query Store: regressed", "Performance", DatabaseScoped: true),
        new("tempdb", "TempDB", "Performance"),
        new("dbLoad", "CPU & memory by database", "Performance"),
        new("dbRequests", "Requests by database", "Performance"),

        new("serverConfig", "Server settings", "Configuration"),
        new("databaseOptions", "Database options", "Configuration"),
        new("scopedConfig", "Scoped settings", "Configuration", DatabaseScoped: true),
        new("vlfs", "Log VLFs", "Configuration", DatabaseScoped: true),
        new("memoryClerks", "Memory clerks", "Configuration"),
        new("logins", "Logins", "Security"),
        new("dbUsers", "Database users", "Security", DatabaseScoped: true),

        new("agentStatus", "Agent service", "Agent"),
        new("agentJobsFull", "Jobs & schedules", "Agent"),

        new("azureObjective", "Service tier & limits", "Azure", DatabaseScoped: true),
        new("azureResources", "Resource use (last hour)", "Azure", DatabaseScoped: true),
        new("azureServerResources", "All databases: 24 h usage", "Azure", MasterScoped: true),
        new("azureElasticPools", "Elastic pools", "Azure", MasterScoped: true),
        new("azureConnections", "Connections & failures", "Azure", MasterScoped: true),
        new("azureFirewall", "Firewall rules", "Azure", MasterScoped: true),
        new("azureAutoTuning", "Automatic tuning", "Azure", DatabaseScoped: true),
        new("azureGeo", "Geo-replication", "Azure", DatabaseScoped: true),

        new("backups", "Backups", "Maintenance"),
        new("backupHistory", "Backup history", "Maintenance"),
        new("restoreHistory", "Restore history", "Maintenance"),
        new("jobHistory", "Agent job history", "Maintenance"),
        new("availabilityGroups", "Availability / replicas", "Maintenance"),
        new("checkdb", "CHECKDB status", "Maintenance"),
        new("indexFragmentation", "Index fragmentation", "Maintenance", DatabaseScoped: true),
        new("indexUsage", "Index usage", "Maintenance", DatabaseScoped: true),
        new("statistics", "Statistics", "Maintenance", DatabaseScoped: true),
        new("tableSizes", "Table sizes", "Maintenance", DatabaseScoped: true),
        new("agentJobs", "Agent jobs", "Maintenance"),
        new("errorLog", "Error log", "Maintenance"),
    };

    private static readonly Dictionary<string, PanelDef> PanelIndex = Panels.ToDictionary(p => p.Key, StringComparer.OrdinalIgnoreCase);

    public static PanelDef? Find(string key) => PanelIndex.TryGetValue(key ?? "", out var p) ? p : null;

    /// <summary>The T-SQL for a panel on a platform, or null when it does not apply there.</summary>
    public static string? Get(string key, SqlPlatform platform, string? ignoredDatabases = null)
    {
        if (!Library.TryGetValue(key, out var e)) return null;
        var sql = platform switch
        {
            SqlPlatform.AzureDb => e.AzureDb ?? e.Default,
            SqlPlatform.ManagedInstance => e.Mi ?? e.OnPrem ?? e.Default,
            _ => e.OnPrem ?? e.Default
        };
        return sql?.Replace("__IGNORE__", IgnoreTable(ignoredDatabases));
    }

    private static readonly System.Text.RegularExpressions.Regex PatternChars = new(@"[^A-Za-z0-9_%$#@. -]", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Turns "ReportServer*, Test_*" into LIKE patterns. Only letters, digits and _ % $ # @ . - are kept, so the text can never break out of the
    /// N'...' literal it is placed in. Used to leave databases such as the Reporting Services catalogs out of alert counts.
    /// </summary>
    public static List<string> IgnorePatterns(string? list) =>
        (list ?? "").Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => PatternChars.Replace(x.Replace('*', '%'), "")).Where(x => x.Length > 0 && x.Length <= 128).Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToList();

    /// <summary>A derived table "ig(p)" holding the patterns (an empty one when nothing is ignored), usable as <c>NOT EXISTS (SELECT 1 FROM __IGNORE__ WHERE d.name LIKE ig.p)</c>.</summary>
    public static string IgnoreTable(string? list) =>
        "(SELECT CAST(N'' AS nvarchar(260)) AS p WHERE 1 = 0" + string.Concat(IgnorePatterns(list).Select(x => $" UNION ALL SELECT N'{x}'")) + ") ig";

    /// <summary>True when a database name matches one of the ignore patterns (same rules as the SQL side: % any text, _ one character).</summary>
    public static bool IsIgnored(string? name, string? list) =>
        !string.IsNullOrEmpty(name) && IgnorePatterns(list).Any(p =>
            System.Text.RegularExpressions.Regex.IsMatch(name, "^" + System.Text.RegularExpressions.Regex.Escape(p).Replace("%", ".*").Replace("_", ".") + "$", System.Text.RegularExpressions.RegexOptions.IgnoreCase));

    // ----- parameters -----

    private static readonly string[] Sorts = { "cpu", "avgcpu", "duration", "reads", "writes", "executions", "memory" };

    /// <summary>Validated query-string values become SQL parameters; nothing is ever concatenated into the statement.</summary>
    public static List<SqlParameter> BuildParameters(IReadOnlyDictionary<string, string?> input)
    {
        string? Get(string k) => input.TryGetValue(k, out var v) ? v : null;
        int Int(string k, int def, int min, int max) => int.TryParse(Get(k), out var n) ? Math.Clamp(n, min, max) : def;

        var sort = (Get("sort") ?? "cpu").ToLowerInvariant();
        if (!Sorts.Contains(sort)) sort = "cpu";
        var search = Get("search");
        if (string.IsNullOrWhiteSpace(search)) search = null;
        else if (search.Length > 100) search = search[..100];

        return new List<SqlParameter>
        {
            new("@top", Int("top", 25, 1, 200)),
            new("@sort", sort),
            new("@hours", Int("hours", 24, 1, 720)),
            new("@minPages", Int("minPages", 1000, 0, 100_000_000)),
            new("@includeSleeping", Int("includeSleeping", 0, 0, 1)),
            new("@fullHours", Int("fullHours", 26, 1, 24 * 365)),
            new("@graceHours", Int("graceHours", 26, 0, 24 * 365)),
            new("@logMinutes", Int("logMinutes", 60, 1, 24 * 60)),
            new("@search", (object?)search ?? DBNull.Value) { SqlDbType = System.Data.SqlDbType.NVarChar, Size = 100 },
        };
    }

    // ----- shared fragments -----

    private const string Benign = """
        N'BROKER_EVENTHANDLER',N'BROKER_RECEIVE_WAITFOR',N'BROKER_TASK_STOP',N'BROKER_TO_FLUSH',N'BROKER_TRANSMITTER',
        N'CHECKPOINT_QUEUE',N'CHKPT',N'CLR_AUTO_EVENT',N'CLR_MANUAL_EVENT',N'CLR_SEMAPHORE',N'CXCONSUMER',
        N'DBMIRROR_DBM_EVENT',N'DBMIRROR_EVENTS_QUEUE',N'DBMIRROR_WORKER_QUEUE',N'DBMIRRORING_CMD',N'DIRTY_PAGE_POLL',
        N'DISPATCHER_QUEUE_SEMAPHORE',N'EXECSYNC',N'FSAGENT',N'FT_IFTS_SCHEDULER_IDLE_WAIT',N'FT_IFTSHC_MUTEX',
        N'HADR_CLUSAPI_CALL',N'HADR_FILESTREAM_IOMGR_IOCOMPLETION',N'HADR_LOGCAPTURE_WAIT',N'HADR_NOTIFICATION_DEQUEUE',
        N'HADR_TIMER_TASK',N'HADR_WORK_QUEUE',N'KSOURCE_WAKEUP',N'LAZYWRITER_SLEEP',N'LOGMGR_QUEUE',N'MEMORY_ALLOCATION_EXT',
        N'ONDEMAND_TASK_QUEUE',N'PARALLEL_REDO_DRAIN_WORKER',N'PARALLEL_REDO_LOG_CACHE',N'PARALLEL_REDO_TRAN_LIST',
        N'PARALLEL_REDO_WORKER_SYNC',N'PARALLEL_REDO_WORKER_WAIT_WORK',N'PREEMPTIVE_OS_FLUSHFILEBUFFERS',
        N'PREEMPTIVE_XE_GETTARGETSTATE',N'PVS_PREALLOCATE',N'PWAIT_ALL_COMPONENTS_INITIALIZED',N'PWAIT_DIRECTLOGCONSUMER_GETNEXT',
        N'PWAIT_EXTENSIBILITY_CLEANUP_TASK',N'QDS_PERSIST_TASK_MAIN_LOOP_SLEEP',N'QDS_ASYNC_QUEUE',
        N'QDS_CLEANUP_STALE_QUERIES_TASK_MAIN_LOOP_SLEEP',N'QDS_SHUTDOWN_QUEUE',N'REDO_THREAD_PENDING_WORK',N'REQUEST_FOR_DEADLOCK_SEARCH',
        N'RESOURCE_QUEUE',N'SERVER_IDLE_CHECK',N'SLEEP_BPOOL_FLUSH',N'SLEEP_DBSTARTUP',N'SLEEP_DCOMSTARTUP',N'SLEEP_MASTERDBREADY',
        N'SLEEP_MASTERMDREADY',N'SLEEP_MASTERUPGRADED',N'SLEEP_MSDBSTARTUP',N'SLEEP_SYSTEMTASK',N'SLEEP_TASK',N'SLEEP_TEMPDBSTARTUP',
        N'SNI_HTTP_ACCEPT',N'SOS_WORK_DISPATCHER',N'SP_SERVER_DIAGNOSTICS_SLEEP',N'SQLTRACE_BUFFER_FLUSH',
        N'SQLTRACE_INCREMENTAL_FLUSH_SLEEP',N'SQLTRACE_WAIT_ENTRIES',N'UCS_SESSION_REGISTRATION',N'VDI_CLIENT_OTHER',N'WAIT_FOR_RESULTS',
        N'WAITFOR',N'WAITFOR_TASKSHUTDOWN',N'WAIT_XTP_RECOVERY',N'WAIT_XTP_HOST_WAIT',N'WAIT_XTP_OFFLINE_CKPT_NEW_LOG',
        N'WAIT_XTP_CKPT_CLOSE',N'XE_DISPATCHER_JOIN',N'XE_DISPATCHER_WAIT',N'XE_TIMER_EVENT',N'XE_LIVE_TARGET_TVF',
        N'SOS_SCHEDULER_YIELD_IDLE',N'BACKUPTHREAD',N'BACKUPIO',N'DBMIRROR_SEND'
        """;

    private const string IdleWaits = "N'WAITFOR',N'BROKER_RECEIVE_WAITFOR',N'SP_SERVER_DIAGNOSTICS_SLEEP',N'XE_LIVE_TARGET_TVF',N'TRACEWRITE'";

    private const string SessionCounts = """
          (SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE is_user_process = 1) AS user_sessions,
          (SELECT COUNT(*) FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
             WHERE s.is_user_process = 1 AND r.session_id <> @@SPID AND ISNULL(r.wait_type, N'') NOT IN (__IDLE__)) AS active_requests,
          (SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id > 0) AS blocked_requests,
          (SELECT ISNULL(MAX(DATEDIFF(SECOND, r.start_time, GETDATE())), 0)
             FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
             WHERE s.is_user_process = 1 AND r.session_id <> @@SPID
               AND ISNULL(r.wait_type, N'') NOT IN (__IDLE__)
               AND r.command NOT IN (N'TASK MANAGER', N'BRKR TASK', N'XTP_OFFLINE_CKPT')) AS longest_request_sec
        """;

    private const string CpuSample = """
        DECLARE @cpu int, @cpu_total int;
        SELECT TOP (1)
          @cpu = rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]', 'int'),
          @cpu_total = 100 - rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/SystemIdle)[1]', 'int')
        FROM (SELECT [timestamp], CONVERT(xml, record) AS rec FROM sys.dm_os_ring_buffers
              WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%') x
        ORDER BY [timestamp] DESC;
        """;

    private const string StatementOfRequest =
        "SUBSTRING(t.text, (r.statement_start_offset / 2) + 1, ((CASE r.statement_end_offset WHEN -1 THEN DATALENGTH(t.text) ELSE r.statement_end_offset END - r.statement_start_offset) / 2) + 1)";
    private const string StatementOfStats =
        "SUBSTRING(st.text, (qs.statement_start_offset / 2) + 1, ((CASE qs.statement_end_offset WHEN -1 THEN DATALENGTH(st.text) ELSE qs.statement_end_offset END - qs.statement_start_offset) / 2) + 1)";

    private sealed record Entry(string? Default = null, string? OnPrem = null, string? Mi = null, string? AzureDb = null);

    // Order matters: __SESSIONS__ itself contains __IDLE__.
    /// <summary>The latest sys.resource_stats row of every database that reported in the last two hours and is not on the ignore list.</summary>
    internal const string AzureLatest = """
        SELECT x.* FROM sys.resource_stats x
        WHERE x.end_time = (SELECT MAX(y.end_time) FROM sys.resource_stats y WHERE y.database_name = x.database_name)
          AND x.end_time > DATEADD(HOUR, -2, GETUTCDATE())
          AND NOT EXISTS (SELECT 1 FROM __IGNORE__ WHERE x.database_name LIKE ig.p)
        """;

    /// <summary>The size limit of a database in bytes, read from the logical server's master database.</summary>
    internal const string AzureMaxBytes = "CAST(DATABASEPROPERTYEX(r.database_name, 'MaxSizeInBytes') AS bigint)";

    /// <summary>
    /// The fleet-poll key to use. An Azure SQL Database connection made to <c>master</c> cannot read the per-database views, so the
    /// "...Master" variants summarise every database of the logical server from sys.resource_stats instead.
    /// </summary>
    public static string FleetKey(string key, SqlPlatform platform, string? initialCatalog) =>
        platform == SqlPlatform.AzureDb && string.Equals(initialCatalog, "master", StringComparison.OrdinalIgnoreCase) && Library.ContainsKey(key + "Master") ? key + "Master" : key;

    private static string Fill(string sql) => sql.Replace("__AZLATEST__", AzureLatest).Replace("__AZMAXBYTES__", AzureMaxBytes).Replace("__SESSIONS__", SessionCounts).Replace("__CPU__", CpuSample)
        .Replace("__IDLE__", IdleWaits).Replace("__BENIGN__", Benign)
        .Replace("__STMT_REQ__", StatementOfRequest).Replace("__STMT_STATS__", StatementOfStats);

    private static readonly Dictionary<string, Entry> Library = Build();

    private static Dictionary<string, Entry> Build()
    {
        var d = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        void Add(string key, string? @default = null, string? onprem = null, string? mi = null, string? azure = null)
            => d[key] = new Entry(@default is null ? null : Fill(@default), onprem is null ? null : Fill(onprem), mi is null ? null : Fill(mi), azure is null ? null : Fill(azure));

        // ---------- identity + fleet poll ----------
        Add("identity", @default: """
            SELECT CAST(SERVERPROPERTY('ServerName') AS nvarchar(256)) AS server_name,
              CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64)) AS product_version,
              CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) AS edition,
              CAST(SERVERPROPERTY('EngineEdition') AS int) AS engine_edition,
              DB_NAME() AS current_db, SUSER_SNAME() AS login_name;
            """);

        const string fleetOnPrem = """
            __CPU__
            SELECT @cpu AS cpu_pct, @cpu_total AS host_cpu_pct,
              (SELECT MAX(cntr_value) FROM sys.dm_os_performance_counters WHERE counter_name = N'Page life expectancy' AND object_name LIKE N'%Buffer Manager%') AS ple_sec,
              (SELECT MAX(cntr_value) FROM sys.dm_os_performance_counters WHERE counter_name = N'Memory Grants Pending') AS memory_grants_pending,
              (SELECT CAST(100.0 * MAX(CASE WHEN counter_name = N'Total Server Memory (KB)' THEN cntr_value END)
                        / NULLIF(MAX(CASE WHEN counter_name = N'Target Server Memory (KB)' THEN cntr_value END), 0) AS decimal(5,1))
                 FROM sys.dm_os_performance_counters WHERE object_name LIKE N'%Memory Manager%') AS memory_pct,
              (SELECT COUNT(*) FROM sys.databases) AS db_count,
              (SELECT COUNT(*) FROM sys.databases d WHERE d.state_desc <> N'ONLINE' AND NOT EXISTS (SELECT 1 FROM __IGNORE__ WHERE d.name LIKE ig.p)) AS db_not_online,
              (SELECT DATEDIFF(MINUTE, sqlserver_start_time, GETDATE()) FROM sys.dm_os_sys_info) AS uptime_min;
            """;
        // Sessions, requests, blocking: works with the least permission, so it is polled on its own.
        Add("fleetSessions", @default: "SELECT __SESSIONS__;");

        // The transaction DMVs need more permission than the session DMVs, so the oldest open transaction is its own optional step.
        Add("fleetTran", @default: """
            SELECT (SELECT ISNULL(MAX(DATEDIFF(SECOND, t.transaction_begin_time, GETDATE())), 0)
                      FROM sys.dm_tran_active_transactions t JOIN sys.dm_tran_session_transactions st ON st.transaction_id = t.transaction_id
                      JOIN sys.dm_exec_sessions s ON s.session_id = st.session_id WHERE s.is_user_process = 1) AS oldest_open_tran_sec;
            """);

        // CPU / memory / IO: needs VIEW SERVER STATE (SQL Server, Managed Instance) or VIEW DATABASE PERFORMANCE STATE (Azure SQL Database).
        Add("fleetCore", onprem: fleetOnPrem, azure: """
            SELECT rs.avg_cpu_percent AS cpu_pct, NULL AS host_cpu_pct,
              rs.avg_data_io_percent AS data_io_pct, rs.avg_log_write_percent AS log_write_pct,
              rs.max_worker_percent AS worker_pct, rs.max_session_percent AS session_pct,
              rs.avg_memory_usage_percent AS memory_pct,
              CAST(NULL AS int) AS ple_sec, CAST(NULL AS int) AS memory_grants_pending,
              1 AS db_count, 0 AS db_not_online, CAST(NULL AS int) AS uptime_min,
              CAST(DATABASEPROPERTYEX(DB_NAME(), 'ServiceObjective') AS nvarchar(64)) AS service_objective,
              CAST(DATABASEPROPERTYEX(DB_NAME(), 'Edition') AS nvarchar(64)) AS service_tier
            FROM (SELECT TOP (1) * FROM sys.dm_db_resource_stats ORDER BY end_time DESC) rs;
            """);

        // Needs msdb / volume stats; polled separately so a missing permission never hides the core numbers.
        Add("fleetExtras", onprem: """
            SELECT
              (SELECT COUNT(*) FROM sys.databases d
                 WHERE d.database_id > 4 AND d.state_desc = N'ONLINE' AND d.source_database_id IS NULL AND d.is_read_only = 0
                   AND NOT EXISTS (SELECT 1 FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type IN ('D','I')
                                   AND b.backup_finish_date > DATEADD(HOUR, -@fullHours, GETDATE()))
                   AND NOT EXISTS (SELECT 1 FROM __IGNORE__ WHERE d.name LIKE ig.p)) AS dbs_missing_backup,
              (SELECT MIN(CAST(100.0 * vs.available_bytes / NULLIF(vs.total_bytes, 0) AS decimal(5,1)))
                 FROM sys.master_files mf CROSS APPLY sys.dm_os_volume_stats(mf.database_id, mf.file_id) vs) AS min_disk_free_pct,
              (SELECT COUNT(DISTINCT h.job_id) FROM msdb.dbo.sysjobhistory h
                 WHERE h.step_id = 0 AND h.run_status = 0 AND msdb.dbo.agent_datetime(h.run_date, h.run_time) > DATEADD(HOUR, -24, GETDATE())) AS failed_jobs_24h;
            """, mi: """
            SELECT 0 AS dbs_missing_backup,
              (SELECT TOP (1) CAST(100.0 * (reserved_storage_mb - storage_space_used_mb) / NULLIF(reserved_storage_mb, 0) AS decimal(5,1))
                 FROM master.sys.server_resource_stats ORDER BY end_time DESC) AS min_disk_free_pct,
              (SELECT COUNT(DISTINCT h.job_id) FROM msdb.dbo.sysjobhistory h
                 WHERE h.step_id = 0 AND h.run_status = 0 AND msdb.dbo.agent_datetime(h.run_date, h.run_time) > DATEADD(HOUR, -24, GETDATE())) AS failed_jobs_24h;
            """, azure: """
            SELECT 0 AS dbs_missing_backup,
              (SELECT CAST(100.0 - 100.0 * SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) * 8192
                        / NULLIF(CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint), 0) AS decimal(5,1))
                 FROM sys.database_files WHERE type_desc = N'ROWS') AS min_disk_free_pct,
              CAST(NULL AS int) AS failed_jobs_24h;
            """);

        // Evidence for the alerts: read only when the cheap numbers above say something may be wrong, so a healthy server costs nothing extra.
        // Which databases have no recent full backup, with the dates a DBA needs. Databases that are new, read-only, snapshots, tempdb, ignored, or backed up on another
        // availability-group replica are left out, so the list is what actually needs attention.
        Add("fleetBackupGaps", onprem: """
            -- One pass over the backup history (a server with years of history made four lookups per database time out). 400 days of history is looked at.
            ;WITH b AS (
              SELECT database_name,
                     MAX(CASE WHEN type = 'D' THEN backup_finish_date END) AS last_full,
                     MAX(CASE WHEN type = 'I' THEN backup_finish_date END) AS last_diff,
                     MAX(CASE WHEN type = 'L' THEN backup_finish_date END) AS last_log,
                     MAX(CASE WHEN type IN ('D', 'I') THEN backup_finish_date END) AS last_any
              FROM msdb.dbo.backupset WHERE backup_finish_date > DATEADD(DAY, -400, GETDATE()) GROUP BY database_name)
            SELECT TOP (50) d.name AS db, d.recovery_model_desc AS recovery, d.create_date, b.last_full, b.last_diff, b.last_log, b.last_any,
                   CAST((SELECT SUM(CAST(f.size AS bigint)) FROM sys.master_files f WHERE f.database_id = d.database_id AND f.type = 0) * 8 / 1048576.0 AS decimal(18,2)) AS data_gb
            FROM sys.databases d
            LEFT JOIN b ON b.database_name COLLATE DATABASE_DEFAULT = d.name COLLATE DATABASE_DEFAULT
            -- master, model, msdb and tempdb never raise a backup alert (owner's rule, 2026-12-30); the database list warns about them after a month
            WHERE d.database_id > 4 AND d.state_desc = N'ONLINE' AND d.source_database_id IS NULL AND d.is_read_only = 0
              AND d.create_date < DATEADD(HOUR, -@graceHours, GETDATE())
              AND ISNULL(sys.fn_hadr_backup_is_preferred_replica(d.name), 1) = 1
              AND (b.last_any IS NULL OR b.last_any <= DATEADD(HOUR, -@fullHours, GETDATE()))
              AND NOT EXISTS (SELECT 1 FROM __IGNORE__ WHERE d.name LIKE ig.p)
            ORDER BY CASE WHEN b.last_any IS NULL THEN 0 ELSE 1 END, b.last_any;
            """);

        // Every database whose log is at least half used, with what is holding it and how much room it still has (free space plus what the file may grow into on its disk).
        Add("fleetLogs", onprem: """
            -- DBCC SQLPERF(LOGSPACE) reports every database's log size and fullness on any edition (the performance counters are missing on LocalDB and some hosts)
            CREATE TABLE #l (db sysname, size_mb float, used_pct float, status int);
            INSERT #l EXEC (N'DBCC SQLPERF(LOGSPACE) WITH NO_INFOMSGS');
            ;WITH f AS (
              SELECT mf.database_id,
                     SUM(CASE WHEN mf.growth = 0 THEN 0.0 ELSE
                          CASE WHEN CASE WHEN mf.max_size = -1 THEN 2097152.0 ELSE CASE WHEN mf.max_size > mf.size THEN (mf.max_size - mf.size) * 8 / 1024.0 ELSE 0.0 END END < vs.available_bytes / 1048576.0
                               THEN CASE WHEN mf.max_size = -1 THEN 2097152.0 ELSE CASE WHEN mf.max_size > mf.size THEN (mf.max_size - mf.size) * 8 / 1024.0 ELSE 0.0 END END
                               ELSE vs.available_bytes / 1048576.0 END END) AS grow_room_mb
              FROM sys.master_files mf CROSS APPLY sys.dm_os_volume_stats(mf.database_id, mf.file_id) vs
              WHERE mf.type = 1 GROUP BY mf.database_id)
            SELECT TOP (30) d.name AS db, d.recovery_model_desc AS recovery, d.log_reuse_wait_desc AS reuse_wait,
                   CAST(l.size_mb AS decimal(18,1)) AS size_mb, CAST(l.size_mb * l.used_pct / 100.0 AS decimal(18,1)) AS used_mb, CAST(l.used_pct AS decimal(5,1)) AS used_pct, f.grow_room_mb
            FROM sys.databases d
            JOIN f ON f.database_id = d.database_id
            JOIN #l l ON l.db = d.name
            WHERE d.state_desc = N'ONLINE' AND l.used_pct >= 50
              AND NOT EXISTS (SELECT 1 FROM __IGNORE__ WHERE d.name LIKE ig.p)
            ORDER BY l.used_pct DESC;
            """);

        // The sessions with the oldest open transactions and everything needed to judge them: who, from where, idle or busy, what they hold and what they last ran.
        Add("fleetTranDetail", @default: """
            SELECT TOP (8) s.session_id, s.login_name, s.host_name, s.program_name, s.status, s.last_request_end_time,
                   DB_NAME(MAX(dt.database_id)) AS db, DATEDIFF(SECOND, MIN(t.transaction_begin_time), GETDATE()) AS tran_sec,
                   CAST(ISNULL(SUM(dt.database_transaction_log_bytes_used), 0) / 1048576.0 AS decimal(18,2)) AS log_mb,
                   (SELECT COUNT(*) FROM sys.dm_tran_locks l WHERE l.request_session_id = s.session_id) AS locks,
                   (SELECT COUNT(*) FROM sys.dm_exec_requests r2 WHERE r2.blocking_session_id = s.session_id) AS blocking,
                   MAX(r.command) AS command, MAX(r.wait_type) AS wait_type,
                   LEFT(MAX(txt.text), 600) AS last_sql
            FROM sys.dm_tran_active_transactions t
            JOIN sys.dm_tran_session_transactions st ON st.transaction_id = t.transaction_id
            JOIN sys.dm_exec_sessions s ON s.session_id = st.session_id
            LEFT JOIN sys.dm_tran_database_transactions dt ON dt.transaction_id = t.transaction_id AND dt.database_id <> 32767
            LEFT JOIN sys.dm_exec_requests r ON r.session_id = s.session_id
            LEFT JOIN sys.dm_exec_connections c ON c.session_id = s.session_id AND c.parent_connection_id IS NULL
            OUTER APPLY sys.dm_exec_sql_text(ISNULL(r.sql_handle, c.most_recent_sql_handle)) txt
            WHERE s.is_user_process = 1 AND s.session_id <> @@SPID
            GROUP BY s.session_id, s.login_name, s.host_name, s.program_name, s.status, s.last_request_end_time
            ORDER BY MIN(t.transaction_begin_time);
            """);

        // Optional performance counters for charts and alerts: cumulative counters (the poller turns them into rates), OS memory, connections, log fullness.
        Add("fleetPerf", onprem: """
            SELECT
              (SELECT MAX(cntr_value) FROM sys.dm_os_performance_counters WHERE counter_name = N'Batch Requests/sec') AS batch_requests,
              (SELECT SUM(cntr_value) FROM sys.dm_os_performance_counters WHERE counter_name = N'Number of Deadlocks/sec' AND instance_name = N'_Total') AS deadlocks_total,
              (SELECT CAST(100.0 - 100.0 * available_physical_memory_kb / NULLIF(total_physical_memory_kb, 0) AS decimal(5,1)) FROM sys.dm_os_sys_memory) AS os_mem_used_pct,
              (SELECT COUNT(*) FROM sys.dm_exec_connections) AS connections,
              (SELECT TOP (1) RTRIM(instance_name) FROM sys.dm_os_performance_counters
                 WHERE counter_name = N'Percent Log Used' AND instance_name NOT IN (N'_Total', N'mssqlsystemresource')
                   AND NOT EXISTS (SELECT 1 FROM __IGNORE__ WHERE RTRIM(instance_name) LIKE ig.p) ORDER BY cntr_value DESC) AS log_used_db,
              (SELECT MAX(cntr_value) FROM sys.dm_os_performance_counters
                 WHERE counter_name = N'Percent Log Used' AND instance_name NOT IN (N'_Total', N'mssqlsystemresource')
                   AND NOT EXISTS (SELECT 1 FROM __IGNORE__ WHERE RTRIM(instance_name) LIKE ig.p)) AS log_used_pct;
            """, azure: """
            SELECT (SELECT COUNT(*) FROM sys.dm_exec_connections) AS connections,
              (SELECT MAX(cntr_value) FROM sys.dm_os_performance_counters WHERE counter_name = N'Batch Requests/sec') AS batch_requests;
            """);

        // Azure SQL connected to master cannot read performance counters there, so the poller reads the request counter from one busy database instead.
        Add("fleetRpm", azure: """
            SELECT MAX(cntr_value) AS batch_requests FROM sys.dm_os_performance_counters WHERE counter_name = N'Batch Requests/sec';
            """);

        // Sizes and version for the tiles. Separate from the core numbers so a missing permission never hides them.
        Add("fleetDbs", onprem: """
            SELECT CAST((SELECT SUM(CAST(size AS bigint)) FROM sys.master_files) * 8 / 1048576.0 AS decimal(18,3)) AS total_db_gb,
              (SELECT TOP (1) DB_NAME(database_id) FROM sys.master_files GROUP BY database_id ORDER BY SUM(CAST(size AS bigint)) DESC) AS largest_db,
              (SELECT TOP (1) CAST(SUM(CAST(size AS bigint)) * 8 / 1048576.0 AS decimal(18,3)) FROM sys.master_files GROUP BY database_id ORDER BY SUM(CAST(size AS bigint)) DESC) AS largest_db_gb,
              CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64)) AS product_version,
              CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) AS edition;
            """, azure: """
            SELECT CAST((SELECT SUM(CAST(size AS bigint)) FROM sys.database_files) * 8 / 1048576.0 AS decimal(18,3)) AS total_db_gb,
              DB_NAME() AS largest_db,
              CAST((SELECT SUM(CAST(size AS bigint)) FROM sys.database_files) * 8 / 1048576.0 AS decimal(18,3)) AS largest_db_gb,
              CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64)) AS product_version,
              CAST(DATABASEPROPERTYEX(DB_NAME(), 'Edition') AS nvarchar(128)) AS edition;
            """);

        // SQL Server Agent: service state (SQL Server only; Managed Instance always runs it) and job counts.
        Add("fleetAgent", onprem: """
            SELECT (SELECT TOP (1) status_desc FROM sys.dm_server_services WHERE servicename LIKE N'SQL Server Agent%') AS agent_status,
              (SELECT COUNT(*) FROM msdb.dbo.sysjobs) AS agent_jobs_total,
              (SELECT COUNT(*) FROM msdb.dbo.sysjobs WHERE enabled = 1) AS agent_jobs_enabled,
              (SELECT COUNT(DISTINCT a.job_id) FROM msdb.dbo.sysjobactivity a
                 WHERE a.session_id = (SELECT MAX(session_id) FROM msdb.dbo.syssessions) AND a.start_execution_date IS NOT NULL AND a.stop_execution_date IS NULL) AS agent_jobs_running;
            """, mi: """
            SELECT N'Running' AS agent_status,
              (SELECT COUNT(*) FROM msdb.dbo.sysjobs) AS agent_jobs_total,
              (SELECT COUNT(*) FROM msdb.dbo.sysjobs WHERE enabled = 1) AS agent_jobs_enabled,
              (SELECT COUNT(DISTINCT a.job_id) FROM msdb.dbo.sysjobactivity a
                 WHERE a.session_id = (SELECT MAX(session_id) FROM msdb.dbo.syssessions) AND a.start_execution_date IS NOT NULL AND a.stop_execution_date IS NULL) AS agent_jobs_running;
            """);

        Add("agentStatus", onprem: """
            SELECT servicename AS service, status_desc AS status, startup_type_desc AS startup, service_account, last_startup_time, process_id
            FROM sys.dm_server_services ORDER BY servicename;
            """);

        // Every job with its schedule, last result and next run: what an admin needs before pressing "Run now".
        Add("agentJobsFull", onprem: """
            SELECT j.name AS job_name, j.enabled, c.name AS category, SUSER_SNAME(j.owner_sid) AS owner,
              (SELECT COUNT(*) FROM msdb.dbo.sysjobsteps s WHERE s.job_id = j.job_id) AS steps,
              CASE WHEN ja.job_id IS NOT NULL THEN N'Running' ELSE ISNULL(CASE lh.run_status WHEN 0 THEN N'Failed' WHEN 1 THEN N'Succeeded' WHEN 2 THEN N'Retry' WHEN 3 THEN N'Canceled' WHEN 4 THEN N'In progress' END, N'Never run') END AS status,
              CASE WHEN lh.run_date IS NOT NULL AND lh.run_date > 0 THEN msdb.dbo.agent_datetime(lh.run_date, lh.run_time) END AS last_run,
              (lh.run_duration / 10000) * 3600 + (lh.run_duration / 100 % 100) * 60 + (lh.run_duration % 100) AS last_duration_sec,
              nr.next_run, sc.schedules, ja.start_execution_date AS running_since, j.date_modified AS modified, LEFT(j.description, 200) AS description, LEFT(lh.message, 300) AS last_message
            FROM msdb.dbo.sysjobs j
            LEFT JOIN msdb.dbo.syscategories c ON c.category_id = j.category_id
            OUTER APPLY (SELECT TOP (1) h.run_status, h.run_date, h.run_time, h.run_duration, h.message FROM msdb.dbo.sysjobhistory h WHERE h.job_id = j.job_id AND h.step_id = 0 ORDER BY h.instance_id DESC) lh
            OUTER APPLY (SELECT TOP (1) a.job_id, a.start_execution_date FROM msdb.dbo.sysjobactivity a
                         WHERE a.job_id = j.job_id AND a.session_id = (SELECT MAX(session_id) FROM msdb.dbo.syssessions) AND a.start_execution_date IS NOT NULL AND a.stop_execution_date IS NULL) ja
            OUTER APPLY (SELECT MIN(msdb.dbo.agent_datetime(js.next_run_date, js.next_run_time)) AS next_run FROM msdb.dbo.sysjobschedules js WHERE js.job_id = j.job_id AND js.next_run_date > 0) nr
            OUTER APPLY (SELECT STUFF((SELECT N'; ' + s.name FROM msdb.dbo.sysjobschedules js JOIN msdb.dbo.sysschedules s ON s.schedule_id = js.schedule_id WHERE js.job_id = j.job_id AND s.enabled = 1 ORDER BY s.name FOR XML PATH(N'')), 1, 2, N'') AS schedules) sc
            ORDER BY CASE WHEN ja.job_id IS NOT NULL THEN 0 WHEN lh.run_status = 0 THEN 1 ELSE 2 END, j.name;
            """);

        // ---------- Azure SQL: resource, limits, pools, connections, firewall, tuning, geo ----------
        Add("azureObjective", azure: """
            SELECT DB_NAME() AS database_name, CAST(DATABASEPROPERTYEX(DB_NAME(), 'Edition') AS nvarchar(64)) AS tier,
              CAST(DATABASEPROPERTYEX(DB_NAME(), 'ServiceObjective') AS nvarchar(64)) AS service_objective,
              CAST(CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint) / 1073741824.0 AS decimal(18,1)) AS max_size_gb,
              CAST((SELECT SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) FROM sys.database_files WHERE type_desc = N'ROWS') * 8192 / 1073741824.0 AS decimal(18,2)) AS used_gb,
              g.slo_name, g.cpu_limit AS vcores_or_cpu_limit, g.max_db_memory / 1024 AS max_memory_mb, g.max_dop, g.max_sessions, g.primary_group_max_workers AS max_workers,
              CAST(g.primary_max_log_rate / 1048576.0 AS decimal(18,1)) AS max_log_rate_mb_s, g.primary_group_max_io AS max_iops,
              g.max_db_max_size_in_mb / 1024 AS size_limit_gb, g.instance_max_worker_threads AS host_max_workers
            FROM sys.dm_user_db_resource_governance g WHERE g.database_id = DB_ID();
            """);

        Add("azureResources", azure: """
            SELECT COUNT(*) AS samples, MIN(end_time) AS from_time, MAX(end_time) AS to_time,
              CAST(AVG(avg_cpu_percent) AS decimal(5,1)) AS cpu_avg, CAST(MAX(avg_cpu_percent) AS decimal(5,1)) AS cpu_max,
              CAST(AVG(avg_data_io_percent) AS decimal(5,1)) AS data_io_avg, CAST(MAX(avg_data_io_percent) AS decimal(5,1)) AS data_io_max,
              CAST(AVG(avg_log_write_percent) AS decimal(5,1)) AS log_write_avg, CAST(MAX(avg_log_write_percent) AS decimal(5,1)) AS log_write_max,
              CAST(AVG(avg_memory_usage_percent) AS decimal(5,1)) AS memory_avg, CAST(MAX(max_worker_percent) AS decimal(5,1)) AS workers_max,
              CAST(MAX(max_session_percent) AS decimal(5,1)) AS sessions_max
            FROM sys.dm_db_resource_stats WHERE end_time > DATEADD(HOUR, -1, GETUTCDATE());
            """);

        Add("azureServerResources", azure: """
            SELECT database_name, MAX(sku) AS tier, MAX(dtu_limit) AS dtu_limit,
              CAST(MAX(storage_in_megabytes) / 1024.0 AS decimal(18,2)) AS storage_gb,
              CAST(AVG(avg_cpu_percent) AS decimal(5,1)) AS cpu_avg, CAST(MAX(avg_cpu_percent) AS decimal(5,1)) AS cpu_max,
              CAST(AVG(avg_data_io_percent) AS decimal(5,1)) AS data_io_avg, CAST(AVG(avg_log_write_percent) AS decimal(5,1)) AS log_write_avg,
              CAST(MAX(max_worker_percent) AS decimal(5,1)) AS workers_max, CAST(MAX(max_session_percent) AS decimal(5,1)) AS sessions_max
            FROM sys.resource_stats WHERE end_time > DATEADD(HOUR, -24, GETUTCDATE())
            GROUP BY database_name ORDER BY MAX(avg_cpu_percent) DESC;
            """);

        Add("azureElasticPools", azure: """
            SELECT p.elastic_pool_name AS pool, p.end_time AS sampled, p.elastic_pool_dtu_limit AS dtu_limit, p.elastic_pool_cpu_limit AS vcore_limit,
              CAST(p.avg_cpu_percent AS decimal(5,1)) AS cpu_pct, CAST(p.avg_data_io_percent AS decimal(5,1)) AS data_io_pct,
              CAST(p.avg_log_write_percent AS decimal(5,1)) AS log_write_pct, CAST(p.avg_storage_percent AS decimal(5,1)) AS storage_pct,
              CAST(p.max_worker_percent AS decimal(5,1)) AS workers_pct, CAST(p.max_session_percent AS decimal(5,1)) AS sessions_pct,
              CAST(p.elastic_pool_storage_limit_mb / 1024.0 AS decimal(18,1)) AS storage_limit_gb
            FROM sys.elastic_pool_resource_stats p
            WHERE p.end_time = (SELECT MAX(x.end_time) FROM sys.elastic_pool_resource_stats x WHERE x.elastic_pool_name = p.elastic_pool_name)
            ORDER BY p.elastic_pool_name;
            """);

        Add("azureConnections", azure: """
            SELECT database_name, SUM(success_count) AS successful, SUM(total_failure_count) AS failed, SUM(connection_failure_count) AS connection_failures,
              SUM(terminated_connection_count) AS terminated, SUM(throttled_connection_count) AS throttled
            FROM sys.database_connection_stats WHERE end_time > DATEADD(HOUR, -24, GETUTCDATE())
            GROUP BY database_name ORDER BY SUM(total_failure_count) DESC, database_name;
            """);

        Add("azureFirewall", azure: """
            SELECT N'Server' AS scope, name, start_ip_address, end_ip_address, create_date, modify_date FROM sys.firewall_rules
            ORDER BY name;
            """);

        Add("azureAutoTuning", azure: """
            SELECT o.name AS option_name, o.desired_state_desc AS desired, o.actual_state_desc AS actual, o.reason_desc AS reason
            FROM sys.database_automatic_tuning_options o ORDER BY o.name;
            """);

        Add("azureGeo", azure: """
            SELECT partner_server, partner_database, role_desc AS role, replication_state_desc AS state, replication_lag_sec AS lag_sec, last_replication
            FROM sys.dm_geo_replication_link_status;
            """);

        // ---------- Azure SQL, connection made to the logical server's master database ----------
        // Per-database views (sys.dm_db_resource_stats, sys.database_files) do not exist in master, so a master connection summarises every database
        // from sys.resource_stats instead: the worst CPU / IO / workers across databases, the fullest storage, and the totals.
        Add("fleetCoreMaster", azure: """
            WITH r AS (__AZLATEST__)
            SELECT CAST(MAX(avg_cpu_percent) AS decimal(5,1)) AS cpu_pct, CAST(NULL AS decimal(5,1)) AS host_cpu_pct,
              CAST(MAX(avg_data_io_percent) AS decimal(5,1)) AS data_io_pct, CAST(MAX(avg_log_write_percent) AS decimal(5,1)) AS log_write_pct,
              CAST(MAX(max_worker_percent) AS decimal(5,1)) AS worker_pct, CAST(MAX(max_session_percent) AS decimal(5,1)) AS session_pct,
              CAST(NULL AS decimal(5,1)) AS memory_pct, CAST(NULL AS int) AS ple_sec, CAST(NULL AS int) AS memory_grants_pending,
              (SELECT COUNT(*) FROM sys.databases WHERE name <> N'master') AS db_count,
              (SELECT COUNT(*) FROM sys.databases d WHERE d.name <> N'master' AND d.state_desc <> N'ONLINE' AND NOT EXISTS (SELECT 1 FROM __IGNORE__ WHERE d.name LIKE ig.p)) AS db_not_online,
              CAST(NULL AS int) AS uptime_min, CAST(NULL AS nvarchar(64)) AS service_objective, N'Logical server' AS service_tier,
              (SELECT TOP (1) database_name FROM r ORDER BY avg_cpu_percent DESC, storage_in_megabytes DESC) AS busiest_db
            FROM r;
            """);

        Add("fleetExtrasMaster", azure: """
            WITH r AS (__AZLATEST__)
            SELECT 0 AS dbs_missing_backup,
              (SELECT MIN(CAST(100.0 - 100.0 * r.storage_in_megabytes / NULLIF(__AZMAXBYTES__ / 1048576.0, 0) AS decimal(5,1))) FROM r) AS min_disk_free_pct,
              CAST(NULL AS int) AS failed_jobs_24h;
            """);

        Add("fleetVolumesMaster", azure: """
            WITH r AS (__AZLATEST__)
            SELECT TOP (64) r.database_name AS mount,
              CAST(__AZMAXBYTES__ / 1073741824.0 AS decimal(18,1)) AS total_gb,
              CAST((__AZMAXBYTES__ - r.storage_in_megabytes * 1048576.0) / 1073741824.0 AS decimal(18,1)) AS free_gb,
              CAST(100.0 - 100.0 * r.storage_in_megabytes / NULLIF(__AZMAXBYTES__ / 1048576.0, 0) AS decimal(5,1)) AS free_pct
            FROM r ORDER BY 4;
            """);

        Add("fleetDbsMaster", azure: """
            WITH r AS (__AZLATEST__)
            SELECT CAST(SUM(r.storage_in_megabytes) / 1024.0 AS decimal(18,3)) AS total_db_gb,
              (SELECT TOP (1) database_name FROM r ORDER BY storage_in_megabytes DESC) AS largest_db,
              CAST((SELECT TOP (1) storage_in_megabytes FROM r ORDER BY storage_in_megabytes DESC) / 1024.0 AS decimal(18,3)) AS largest_db_gb,
              CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64)) AS product_version, N'Azure SQL Database (server)' AS edition
            FROM r;
            """);

        // One row per disk volume (SQL Server), the instance storage (Managed Instance) or the database size against its limit (Azure SQL Database).
        Add("fleetVolumes", onprem: """
            SELECT DISTINCT vs.volume_mount_point AS mount,
              CAST(vs.total_bytes / 1073741824.0 AS decimal(18,1)) AS total_gb,
              CAST(vs.available_bytes / 1073741824.0 AS decimal(18,1)) AS free_gb,
              CAST(100.0 * vs.available_bytes / NULLIF(vs.total_bytes, 0) AS decimal(5,1)) AS free_pct
            FROM sys.master_files mf CROSS APPLY sys.dm_os_volume_stats(mf.database_id, mf.file_id) vs
            ORDER BY vs.volume_mount_point;
            """, mi: """
            SELECT TOP (1) N'Instance storage' AS mount, CAST(reserved_storage_mb / 1024.0 AS decimal(18,1)) AS total_gb,
              CAST((reserved_storage_mb - storage_space_used_mb) / 1024.0 AS decimal(18,1)) AS free_gb,
              CAST(100.0 * (reserved_storage_mb - storage_space_used_mb) / NULLIF(reserved_storage_mb, 0) AS decimal(5,1)) AS free_pct
            FROM master.sys.server_resource_stats ORDER BY end_time DESC;
            """, azure: """
            SELECT DB_NAME() AS mount,
              CAST(CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint) / 1073741824.0 AS decimal(18,1)) AS total_gb,
              CAST((CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint)
                    - (SELECT SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) * 8192 FROM sys.database_files WHERE type_desc = N'ROWS')) / 1073741824.0 AS decimal(18,1)) AS free_gb,
              CAST(100.0 - 100.0 * (SELECT SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) * 8192 FROM sys.database_files WHERE type_desc = N'ROWS')
                    / NULLIF(CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint), 0) AS decimal(5,1)) AS free_pct;
            """);

        // ---------- overview ----------
        Add("serverInfo", onprem: """
            SELECT si.cpu_count, si.hyperthread_ratio, si.scheduler_count, si.physical_memory_kb / 1024 AS physical_memory_mb,
              si.committed_kb / 1024 AS committed_mb, si.committed_target_kb / 1024 AS target_mb,
              si.sqlserver_start_time, DATEDIFF(MINUTE, si.sqlserver_start_time, GETDATE()) AS uptime_min,
              si.virtual_machine_type_desc, si.max_workers_count,
              (SELECT COUNT(*) FROM sys.dm_os_workers) AS workers_in_use,
              (SELECT MAX(cntr_value) FROM sys.dm_os_performance_counters WHERE counter_name = N'Page life expectancy' AND object_name LIKE N'%Buffer Manager%') AS ple_sec,
              (SELECT CAST(value_in_use AS bigint) FROM sys.configurations WHERE name = N'max server memory (MB)') AS max_server_memory_mb,
              (SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'max degree of parallelism') AS maxdop,
              (SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'cost threshold for parallelism') AS cost_threshold,
              (SELECT COUNT(*) FROM sys.dm_exec_connections) AS connections,
              CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64)) AS product_version,
              CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) AS edition
            FROM sys.dm_os_sys_info si;
            """, azure: """
            SELECT CAST(DATABASEPROPERTYEX(DB_NAME(), 'Edition') AS nvarchar(64)) AS service_tier,
              CAST(DATABASEPROPERTYEX(DB_NAME(), 'ServiceObjective') AS nvarchar(64)) AS service_objective,
              (SELECT TOP (1) elastic_pool_name FROM sys.database_service_objectives WHERE database_id = DB_ID()) AS elastic_pool,
              CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint) / 1048576 AS max_size_mb,
              (SELECT SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) * 8 / 1024 FROM sys.database_files WHERE type_desc = N'ROWS') AS data_used_mb,
              (SELECT TOP (1) cpu_limit FROM sys.dm_db_resource_stats ORDER BY end_time DESC) AS vcore_limit,
              (SELECT TOP (1) dtu_limit FROM sys.dm_db_resource_stats ORDER BY end_time DESC) AS dtu_limit,
              (SELECT COUNT(*) FROM sys.dm_exec_connections) AS connections,
              (SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE is_user_process = 1) AS user_sessions,
              (SELECT CAST(value AS int) FROM sys.database_scoped_configurations WHERE name = N'MAXDOP') AS maxdop,
              (SELECT compatibility_level FROM sys.databases WHERE database_id = DB_ID()) AS compatibility_level;
            """);

        Add("cpuHistory", onprem: """
            DECLARE @ts_now bigint = (SELECT ms_ticks FROM sys.dm_os_sys_info);
            SELECT TOP (60) DATEADD(ms, -1 * (@ts_now - [timestamp]), GETDATE()) AS sample_time,
              rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]', 'int') AS sql_cpu_pct,
              100 - rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/SystemIdle)[1]', 'int')
                  - rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]', 'int') AS other_cpu_pct
            FROM (SELECT [timestamp], CONVERT(xml, record) AS rec FROM sys.dm_os_ring_buffers
                  WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%') x
            ORDER BY [timestamp] DESC;
            """, azure: """
            SELECT TOP (120) end_time AS sample_time, avg_cpu_percent AS sql_cpu_pct, avg_data_io_percent AS data_io_pct,
              avg_log_write_percent AS log_write_pct, avg_memory_usage_percent AS memory_pct, max_worker_percent AS worker_pct,
              max_session_percent AS session_pct
            FROM sys.dm_db_resource_stats ORDER BY end_time DESC;
            """);

        Add("databases", onprem: """
            SELECT d.database_id, d.name, d.state_desc, d.recovery_model_desc, d.compatibility_level, d.is_read_only,
              d.log_reuse_wait_desc, d.is_query_store_on, d.is_encrypted, d.page_verify_option_desc,
              d.is_auto_shrink_on, d.is_auto_close_on, d.is_read_committed_snapshot_on, d.create_date,
              CAST(f.data_mb AS decimal(18,1)) AS data_mb, CAST(f.log_mb AS decimal(18,1)) AS log_mb,
              b.last_full, b.last_diff, b.last_log
            FROM sys.databases d
            OUTER APPLY (SELECT SUM(CASE WHEN mf.type = 0 THEN CAST(mf.size AS bigint) END) * 8.0 / 1024 AS data_mb,
                                SUM(CASE WHEN mf.type = 1 THEN CAST(mf.size AS bigint) END) * 8.0 / 1024 AS log_mb
                         FROM sys.master_files mf WHERE mf.database_id = d.database_id) f
            OUTER APPLY (SELECT MAX(CASE WHEN bs.type = 'D' THEN bs.backup_finish_date END) AS last_full,
                                MAX(CASE WHEN bs.type = 'I' THEN bs.backup_finish_date END) AS last_diff,
                                MAX(CASE WHEN bs.type = 'L' THEN bs.backup_finish_date END) AS last_log
                         FROM msdb.dbo.backupset bs WHERE bs.database_name = d.name) b
            ORDER BY d.name;
            """, azure: """
            SELECT d.database_id, d.name, d.state_desc, d.compatibility_level, d.is_read_only, d.is_query_store_on,
              d.is_encrypted, d.is_read_committed_snapshot_on, d.create_date,
              so.edition AS service_tier, so.service_objective, so.elastic_pool_name
            FROM sys.databases d LEFT JOIN sys.database_service_objectives so ON so.database_id = d.database_id
            ORDER BY d.name;
            """);

        Add("databaseFiles", @default: """
            SELECT df.file_id, df.name AS logical_name, df.type_desc, df.state_desc,
              CAST(df.size AS bigint) * 8 / 1024 AS size_mb,
              CAST(FILEPROPERTY(df.name, 'SpaceUsed') AS bigint) * 8 / 1024 AS used_mb,
              CASE df.max_size WHEN -1 THEN NULL ELSE CAST(df.max_size AS bigint) * 8 / 1024 END AS max_size_mb,
              CASE WHEN df.is_percent_growth = 1 THEN CAST(df.growth AS varchar(10)) + '%' ELSE CAST(CAST(df.growth AS bigint) * 8 / 1024 AS varchar(20)) + ' MB' END AS growth
            FROM sys.database_files df ORDER BY df.type, df.file_id;
            """);

        Add("disk", onprem: """
            SELECT DISTINCT vs.volume_mount_point, vs.logical_volume_name, vs.file_system_type,
              CAST(vs.total_bytes / 1073741824.0 AS decimal(18,1)) AS total_gb,
              CAST(vs.available_bytes / 1073741824.0 AS decimal(18,1)) AS free_gb,
              CAST(100.0 * vs.available_bytes / NULLIF(vs.total_bytes, 0) AS decimal(5,1)) AS free_pct
            FROM sys.master_files mf CROSS APPLY sys.dm_os_volume_stats(mf.database_id, mf.file_id) vs
            ORDER BY free_pct;
            """, mi: """
            SELECT TOP (1) 'Instance storage' AS volume_mount_point, sku, hardware_generation, virtual_core_count,
              CAST(reserved_storage_mb / 1024.0 AS decimal(18,1)) AS total_gb,
              CAST((reserved_storage_mb - storage_space_used_mb) / 1024.0 AS decimal(18,1)) AS free_gb,
              CAST(100.0 * (reserved_storage_mb - storage_space_used_mb) / NULLIF(reserved_storage_mb, 0) AS decimal(5,1)) AS free_pct,
              avg_cpu_percent, end_time
            FROM master.sys.server_resource_stats ORDER BY end_time DESC;
            """, azure: """
            SELECT DB_NAME() AS volume_mount_point,
              CAST(CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint) / 1073741824.0 AS decimal(18,1)) AS total_gb,
              CAST((CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint)
                    - (SELECT SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) * 8192 FROM sys.database_files WHERE type_desc = N'ROWS')) / 1073741824.0 AS decimal(18,1)) AS free_gb,
              CAST(100.0 - 100.0 * (SELECT SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) * 8192 FROM sys.database_files WHERE type_desc = N'ROWS')
                    / NULLIF(CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint), 0) AS decimal(5,1)) AS free_pct;
            """);

        // ---------- activity ----------
        Add("activity", @default: """
            SELECT s.session_id, ISNULL(r.blocking_session_id, 0) AS blocking_session_id,
              s.login_name, s.host_name, s.program_name,
              DB_NAME(COALESCE(r.database_id, s.database_id)) AS database_name,
              s.status AS session_status, r.status AS request_status, r.command,
              r.wait_type, r.wait_time AS wait_ms, r.wait_resource,
              COALESCE(r.cpu_time, s.cpu_time) AS cpu_ms, r.total_elapsed_time AS elapsed_ms,
              COALESCE(r.logical_reads, s.logical_reads) AS logical_reads,
              r.granted_query_memory * 8 AS granted_kb, r.percent_complete, s.open_transaction_count AS open_tran,
              s.last_request_start_time,
              CASE WHEN r.sql_handle IS NULL THEN NULL ELSE __STMT_REQ__ END AS statement_text,
              COALESCE(t.text, lt.text) AS batch_text
            FROM sys.dm_exec_sessions s
            LEFT JOIN sys.dm_exec_requests r ON r.session_id = s.session_id
            OUTER APPLY (SELECT TOP (1) c.most_recent_sql_handle FROM sys.dm_exec_connections c WHERE c.session_id = s.session_id) c
            OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
            OUTER APPLY sys.dm_exec_sql_text(c.most_recent_sql_handle) lt
            WHERE s.is_user_process = 1 AND s.session_id <> @@SPID
              AND (@includeSleeping = 1 OR r.session_id IS NOT NULL OR s.open_transaction_count > 0
                   OR s.session_id IN (SELECT blocking_session_id FROM sys.dm_exec_requests WHERE blocking_session_id > 0))
            ORDER BY CASE WHEN r.blocking_session_id > 0 THEN 0 ELSE 1 END, r.total_elapsed_time DESC, s.session_id;
            """);

        Add("blocking", @default: """
            SELECT r.session_id AS blocked_session, r.blocking_session_id AS blocker_session,
              DB_NAME(r.database_id) AS database_name, r.wait_type, r.wait_time / 1000 AS waiting_sec, r.wait_resource,
              s.login_name AS blocked_login, bs.login_name AS blocker_login, bs.host_name AS blocker_host, bs.program_name AS blocker_program,
              bs.status AS blocker_status, bs.open_transaction_count AS blocker_open_tran,
              CASE WHEN r.sql_handle IS NULL THEN NULL ELSE __STMT_REQ__ END AS blocked_statement,
              bt.text AS blocker_last_batch
            FROM sys.dm_exec_requests r
            JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
            LEFT JOIN sys.dm_exec_sessions bs ON bs.session_id = r.blocking_session_id
            OUTER APPLY (SELECT TOP (1) c.most_recent_sql_handle FROM sys.dm_exec_connections c WHERE c.session_id = r.blocking_session_id) bc
            OUTER APPLY sys.dm_exec_sql_text(bc.most_recent_sql_handle) bt
            OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
            WHERE r.blocking_session_id > 0
            ORDER BY r.wait_time DESC;
            """);

        Add("openTransactions", @default: """
            SELECT st.session_id, s.login_name, s.host_name, s.program_name, at.name AS transaction_name,
              at.transaction_begin_time, DATEDIFF(SECOND, at.transaction_begin_time, GETDATE()) AS age_sec,
              CASE at.transaction_state WHEN 2 THEN 'Active' WHEN 3 THEN 'Ended' WHEN 4 THEN 'Commit started' WHEN 7 THEN 'Rolling back' ELSE CAST(at.transaction_state AS varchar(10)) END AS tran_state,
              (SELECT SUM(dt.database_transaction_log_bytes_used) / 1024 FROM sys.dm_tran_database_transactions dt WHERE dt.transaction_id = at.transaction_id) AS log_used_kb
            FROM sys.dm_tran_active_transactions at
            JOIN sys.dm_tran_session_transactions st ON st.transaction_id = at.transaction_id
            JOIN sys.dm_exec_sessions s ON s.session_id = st.session_id
            WHERE s.is_user_process = 1
            ORDER BY at.transaction_begin_time;
            """);

        Add("locks", @default: """
            SELECT TOP (300) l.request_session_id AS session_id, DB_NAME(l.resource_database_id) AS database_name,
              l.resource_type, l.request_mode, l.request_status, COUNT(*) AS lock_count,
              MAX(CASE WHEN l.resource_type = 'OBJECT' THEN OBJECT_NAME(l.resource_associated_entity_id, l.resource_database_id) END) AS object_name
            FROM sys.dm_tran_locks l
            WHERE l.request_session_id > 0 AND l.request_session_id <> @@SPID AND l.resource_type <> 'DATABASE'
            GROUP BY l.request_session_id, l.resource_database_id, l.resource_type, l.request_mode, l.request_status
            ORDER BY CASE WHEN l.request_status = 'WAIT' THEN 0 ELSE 1 END, lock_count DESC;
            """);

        Add("deadlocks", onprem: """
            SELECT TOP (20) xed.value('@timestamp', 'datetime2') AS event_time_utc, CAST(xed.query('.') AS nvarchar(max)) AS deadlock_xml
            FROM (SELECT CAST(st.target_data AS xml) AS td
                  FROM sys.dm_xe_session_targets st JOIN sys.dm_xe_sessions s ON s.address = st.event_session_address
                  WHERE s.name = N'system_health' AND st.target_name = N'ring_buffer') x
            CROSS APPLY td.nodes('//RingBufferTarget/event[@name="xml_deadlock_report"]') AS q(xed)
            ORDER BY event_time_utc DESC;
            """);

        // ---------- performance ----------
        const string waitsBody = """
            SELECT TOP (25) wait_type,
              CAST(wait_time_ms / 1000.0 AS decimal(18,1)) AS wait_sec,
              CAST((wait_time_ms - signal_wait_time_ms) / 1000.0 AS decimal(18,1)) AS resource_sec,
              CAST(signal_wait_time_ms / 1000.0 AS decimal(18,1)) AS signal_sec,
              waiting_tasks_count,
              CAST(wait_time_ms * 1.0 / waiting_tasks_count AS decimal(18,2)) AS avg_wait_ms,
              CAST(100.0 * wait_time_ms / SUM(wait_time_ms) OVER () AS decimal(5,2)) AS pct
            FROM __SRC__
            WHERE wait_type NOT IN (__BENIGN__) AND wait_type NOT LIKE N'SLEEP_%' AND waiting_tasks_count > 0
            ORDER BY wait_time_ms DESC;
            """;
        Add("waits", onprem: waitsBody.Replace("__SRC__", "sys.dm_os_wait_stats"), azure: waitsBody.Replace("__SRC__", "sys.dm_db_wait_stats"));

        Add("topQueries", @default: """
            SELECT TOP (@top) DB_NAME(COALESCE(st.dbid, pd.dbid)) AS database_name, OBJECT_NAME(st.objectid, st.dbid) AS object_name,
              qs.execution_count,
              qs.total_worker_time / 1000 AS total_cpu_ms, qs.total_worker_time / qs.execution_count / 1000 AS avg_cpu_ms,
              qs.total_elapsed_time / 1000 AS total_duration_ms, qs.total_elapsed_time / qs.execution_count / 1000 AS avg_duration_ms,
              qs.total_logical_reads, qs.total_logical_reads / qs.execution_count AS avg_logical_reads,
              qs.total_logical_writes, qs.max_grant_kb, qs.creation_time AS plan_created, qs.last_execution_time,
              __STMT_STATS__ AS query_text,
              CONVERT(varchar(130), qs.query_hash, 1) AS query_hash
            FROM sys.dm_exec_query_stats qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
            OUTER APPLY (SELECT TOP (1) CONVERT(int, pa.value) AS dbid FROM sys.dm_exec_plan_attributes(qs.plan_handle) pa WHERE pa.attribute = N'dbid') pd   -- ad-hoc batches have no dbid in the sql text; the plan knows
            ORDER BY CASE @sort
                WHEN 'cpu' THEN qs.total_worker_time WHEN 'avgcpu' THEN qs.total_worker_time / qs.execution_count
                WHEN 'duration' THEN qs.total_elapsed_time WHEN 'reads' THEN qs.total_logical_reads
                WHEN 'writes' THEN qs.total_logical_writes WHEN 'executions' THEN qs.execution_count
                WHEN 'memory' THEN qs.max_grant_kb ELSE qs.total_worker_time END DESC;
            """);

        Add("ioLatency", onprem: """
            SELECT DB_NAME(vfs.database_id) AS database_name, mf.name AS logical_name, mf.type_desc, mf.physical_name,
              vfs.num_of_reads, vfs.num_of_writes,
              CAST(vfs.num_of_bytes_read / 1048576.0 AS decimal(18,1)) AS read_mb, CAST(vfs.num_of_bytes_written / 1048576.0 AS decimal(18,1)) AS written_mb,
              CAST(vfs.io_stall_read_ms * 1.0 / NULLIF(vfs.num_of_reads, 0) AS decimal(18,2)) AS avg_read_ms,
              CAST(vfs.io_stall_write_ms * 1.0 / NULLIF(vfs.num_of_writes, 0) AS decimal(18,2)) AS avg_write_ms,
              CAST(vfs.size_on_disk_bytes / 1048576.0 AS decimal(18,1)) AS size_mb
            FROM sys.dm_io_virtual_file_stats(NULL, NULL) vfs
            JOIN sys.master_files mf ON mf.database_id = vfs.database_id AND mf.file_id = vfs.file_id
            ORDER BY (vfs.io_stall_read_ms + vfs.io_stall_write_ms) DESC;
            """, azure: """
            SELECT DB_NAME(vfs.database_id) AS database_name, df.name AS logical_name, df.type_desc,
              vfs.num_of_reads, vfs.num_of_writes,
              CAST(vfs.num_of_bytes_read / 1048576.0 AS decimal(18,1)) AS read_mb, CAST(vfs.num_of_bytes_written / 1048576.0 AS decimal(18,1)) AS written_mb,
              CAST(vfs.io_stall_read_ms * 1.0 / NULLIF(vfs.num_of_reads, 0) AS decimal(18,2)) AS avg_read_ms,
              CAST(vfs.io_stall_write_ms * 1.0 / NULLIF(vfs.num_of_writes, 0) AS decimal(18,2)) AS avg_write_ms,
              CAST(vfs.size_on_disk_bytes / 1048576.0 AS decimal(18,1)) AS size_mb
            FROM sys.dm_io_virtual_file_stats(DB_ID(), NULL) vfs JOIN sys.database_files df ON df.file_id = vfs.file_id
            ORDER BY (vfs.io_stall_read_ms + vfs.io_stall_write_ms) DESC;
            """);

        Add("missingIndexes", @default: """
            SELECT TOP (50) DB_NAME(mid.database_id) AS database_name, mid.statement AS table_name,
              CAST(migs.avg_total_user_cost * migs.avg_user_impact * (migs.user_seeks + migs.user_scans) AS decimal(18,0)) AS improvement_measure,
              migs.user_seeks, migs.user_scans, migs.avg_user_impact, migs.last_user_seek,
              mid.equality_columns, mid.inequality_columns, mid.included_columns
            FROM sys.dm_db_missing_index_groups mig
            JOIN sys.dm_db_missing_index_group_stats migs ON migs.group_handle = mig.index_group_handle
            JOIN sys.dm_db_missing_index_details mid ON mid.index_handle = mig.index_handle
            ORDER BY improvement_measure DESC;
            """);

        Add("queryStoreStatus", @default: """
            SELECT DB_NAME() AS database_name, actual_state_desc, desired_state_desc, readonly_reason,
              current_storage_size_mb, max_storage_size_mb, query_capture_mode_desc, stale_query_threshold_days
            FROM sys.database_query_store_options;
            """);

        Add("queryStoreTop", @default: """
            WITH rs AS (
              SELECT p.query_id, SUM(r.count_executions) AS executions,
                SUM(r.avg_cpu_time * r.count_executions) / 1000 AS total_cpu_ms,
                SUM(r.avg_duration * r.count_executions) / 1000 AS total_duration_ms,
                SUM(r.avg_logical_io_reads * r.count_executions) AS total_reads,
                COUNT(DISTINCT p.plan_id) AS plan_count, MAX(r.last_execution_time) AS last_execution_time
              FROM sys.query_store_runtime_stats r
              JOIN sys.query_store_plan p ON p.plan_id = r.plan_id
              JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id = r.runtime_stats_interval_id
              WHERE i.start_time >= DATEADD(HOUR, -@hours, SYSUTCDATETIME())
              GROUP BY p.query_id)
            SELECT TOP (@top) rs.query_id, OBJECT_NAME(q.object_id) AS object_name, rs.executions,
              CAST(rs.total_cpu_ms AS bigint) AS total_cpu_ms, CAST(rs.total_cpu_ms / NULLIF(rs.executions, 0) AS decimal(18,2)) AS avg_cpu_ms,
              CAST(rs.total_duration_ms AS bigint) AS total_duration_ms, CAST(rs.total_reads AS bigint) AS total_reads,
              rs.plan_count, rs.last_execution_time, qt.query_sql_text AS query_text
            FROM rs JOIN sys.query_store_query q ON q.query_id = rs.query_id
            JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
            ORDER BY CASE @sort WHEN 'duration' THEN rs.total_duration_ms WHEN 'reads' THEN rs.total_reads
                                WHEN 'executions' THEN rs.executions ELSE rs.total_cpu_ms END DESC;
            """);

        Add("queryStoreRegressed", @default: """
            WITH ps AS (
              SELECT p.query_id, p.plan_id, p.is_forced_plan,
                SUM(r.avg_duration * r.count_executions) / NULLIF(SUM(r.count_executions), 0) / 1000.0 AS avg_duration_ms,
                SUM(r.count_executions) AS executions, MAX(r.last_execution_time) AS last_exec
              FROM sys.query_store_runtime_stats r
              JOIN sys.query_store_plan p ON p.plan_id = r.plan_id
              JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id = r.runtime_stats_interval_id
              WHERE i.start_time >= DATEADD(HOUR, -@hours, SYSUTCDATETIME())
              GROUP BY p.query_id, p.plan_id, p.is_forced_plan
            ), ranked AS (
              SELECT *, ROW_NUMBER() OVER (PARTITION BY query_id ORDER BY last_exec DESC) AS rn_recent,
                     MIN(avg_duration_ms) OVER (PARTITION BY query_id) AS best_ms, COUNT(*) OVER (PARTITION BY query_id) AS plans
              FROM ps)
            SELECT TOP (25) r.query_id, r.plan_id AS current_plan_id,
              (SELECT TOP (1) b.plan_id FROM ranked b WHERE b.query_id = r.query_id ORDER BY b.avg_duration_ms) AS best_plan_id,
              CAST(r.avg_duration_ms AS decimal(18,2)) AS current_avg_ms, CAST(r.best_ms AS decimal(18,2)) AS best_avg_ms,
              CAST(r.avg_duration_ms / NULLIF(r.best_ms, 0) AS decimal(9,1)) AS regression_x, r.plans, r.executions,
              qt.query_sql_text AS query_text
            FROM ranked r
            JOIN sys.query_store_query q ON q.query_id = r.query_id
            JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
            WHERE r.rn_recent = 1 AND r.plans > 1 AND r.avg_duration_ms >= 2 * r.best_ms AND r.best_ms > 0
            ORDER BY (r.avg_duration_ms - r.best_ms) * r.executions DESC;
            """);

        Add("tempdb", onprem: """
            SELECT SUM(CAST(unallocated_extent_page_count AS bigint)) * 8 / 1024 AS free_mb,
              SUM(CAST(user_object_reserved_page_count AS bigint)) * 8 / 1024 AS user_objects_mb,
              SUM(CAST(internal_object_reserved_page_count AS bigint)) * 8 / 1024 AS internal_objects_mb,
              SUM(CAST(version_store_reserved_page_count AS bigint)) * 8 / 1024 AS version_store_mb,
              (SELECT COUNT(*) FROM tempdb.sys.database_files WHERE type = 0) AS data_files
            FROM tempdb.sys.dm_db_file_space_usage;
            """);

        // CPU and memory split by database: CPU from the plan cache (work done by cached plans, so it covers the time the plans have lived), memory from the buffer pool.
        Add("dbLoad", onprem: """
            ;WITH cpu AS (
              SELECT CAST(pa.value AS int) AS database_id, SUM(CAST(qs.total_worker_time AS bigint)) AS cpu_us, SUM(CAST(qs.execution_count AS bigint)) AS executions
              FROM sys.dm_exec_query_stats qs CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) pa
              WHERE pa.attribute = N'dbid' GROUP BY CAST(pa.value AS int)),
            mem AS (
              SELECT database_id, COUNT_BIG(*) * 8 / 1024 AS buffer_mb, SUM(CASE WHEN is_modified = 1 THEN 1 ELSE 0 END) * 8 / 1024 AS dirty_mb
              FROM sys.dm_os_buffer_descriptors WHERE database_id <> 32767 GROUP BY database_id),
            ses AS (SELECT database_id, COUNT(*) AS sessions FROM sys.dm_exec_sessions WHERE is_user_process = 1 GROUP BY database_id)
            SELECT COALESCE(d.name, N'(id ' + CAST(x.database_id AS nvarchar(12)) + N')') AS [database],
              CAST(100.0 * ISNULL(c.cpu_us, 0) / NULLIF(SUM(ISNULL(c.cpu_us, 0)) OVER (), 0) AS decimal(5,1)) AS cpu_pct,
              CAST(ISNULL(c.cpu_us, 0) / 1000000.0 AS decimal(18,1)) AS cpu_seconds, ISNULL(c.executions, 0) AS executions,
              ISNULL(m.buffer_mb, 0) AS memory_mb,
              CAST(100.0 * ISNULL(m.buffer_mb, 0) / NULLIF(SUM(ISNULL(m.buffer_mb, 0)) OVER (), 0) AS decimal(5,1)) AS memory_pct,
              ISNULL(m.dirty_mb, 0) AS dirty_mb, ISNULL(s.sessions, 0) AS sessions
            FROM (SELECT database_id FROM cpu UNION SELECT database_id FROM mem) x
            LEFT JOIN sys.databases d ON d.database_id = x.database_id
            LEFT JOIN cpu c ON c.database_id = x.database_id LEFT JOIN mem m ON m.database_id = x.database_id LEFT JOIN ses s ON s.database_id = x.database_id
            WHERE x.database_id <> 32767
            ORDER BY ISNULL(c.cpu_us, 0) DESC;
            """);

        // Requests by database. "Transactions/sec" is a cumulative counter, so the browser reads this twice a few seconds apart and turns the difference into a per-minute rate.
        Add("dbRequests", onprem: """
            SELECT d.name AS [database], ISNULL(c.cntr_value, 0) AS txn_total,
              ISNULL(r.active_requests, 0) AS active_requests, ISNULL(r.blocked, 0) AS blocked_requests, ISNULL(s.sessions, 0) AS sessions,
              r.longest_sec, r.sample_text
            FROM sys.databases d
            LEFT JOIN (SELECT RTRIM(instance_name) AS db, cntr_value FROM sys.dm_os_performance_counters WHERE counter_name = N'Transactions/sec' AND object_name LIKE N'%:Databases%') c ON c.db = d.name
            LEFT JOIN (SELECT er.database_id, COUNT(*) AS active_requests, SUM(CASE WHEN er.blocking_session_id <> 0 THEN 1 ELSE 0 END) AS blocked,
                         MAX(er.total_elapsed_time) / 1000 AS longest_sec,
                         MAX(LEFT(REPLACE(REPLACE(t.text, CHAR(13), N' '), CHAR(10), N' '), 160)) AS sample_text
                       FROM sys.dm_exec_requests er OUTER APPLY sys.dm_exec_sql_text(er.sql_handle) t WHERE er.session_id > 50 AND er.session_id <> @@SPID GROUP BY er.database_id) r ON r.database_id = d.database_id
            LEFT JOIN (SELECT database_id, COUNT(*) AS sessions FROM sys.dm_exec_sessions WHERE is_user_process = 1 GROUP BY database_id) s ON s.database_id = d.database_id
            WHERE d.state = 0
            ORDER BY ISNULL(c.cntr_value, 0) DESC;
            """);

        // ---------- maintenance ----------
        Add("backups", onprem: """
            SELECT d.name AS database_name, d.recovery_model_desc, d.state_desc, b.last_full, b.last_diff, b.last_log,
              DATEDIFF(HOUR, COALESCE(CASE WHEN b.last_diff > b.last_full THEN b.last_diff ELSE b.last_full END, d.create_date), GETDATE()) AS hours_since_full_or_diff,
              DATEDIFF(MINUTE, b.last_log, GETDATE()) AS minutes_since_log
            FROM sys.databases d
            OUTER APPLY (SELECT MAX(CASE WHEN bs.type = 'D' THEN bs.backup_finish_date END) AS last_full,
                                MAX(CASE WHEN bs.type = 'I' THEN bs.backup_finish_date END) AS last_diff,
                                MAX(CASE WHEN bs.type = 'L' THEN bs.backup_finish_date END) AS last_log
                         FROM msdb.dbo.backupset bs WHERE bs.database_name = d.name) b
            WHERE d.database_id <> 2 ORDER BY d.name;
            """, azure: """
            SELECT TOP (200) logical_database_name AS database_name,
              CASE backup_type WHEN 'D' THEN 'Full' WHEN 'I' THEN 'Differential' WHEN 'L' THEN 'Log' ELSE backup_type END AS backup_type,
              backup_start_date, backup_finish_date, in_retention
            FROM sys.dm_database_backups ORDER BY backup_finish_date DESC;
            """);

        Add("checkdb", onprem: """
            SELECT name AS database_name, state_desc,
              CAST(DATABASEPROPERTYEX(name, 'LastGoodCheckDbTime') AS datetime) AS last_good_checkdb,
              DATEDIFF(DAY, CAST(DATABASEPROPERTYEX(name, 'LastGoodCheckDbTime') AS datetime), GETDATE()) AS days_since, page_verify_option_desc
            FROM sys.databases WHERE database_id <> 2 AND state_desc = N'ONLINE' ORDER BY days_since DESC;
            """);

        Add("indexFragmentation", @default: """
            SELECT TOP (200) OBJECT_SCHEMA_NAME(ips.object_id) AS schema_name, OBJECT_NAME(ips.object_id) AS table_name,
              i.name AS index_name, i.type_desc AS index_type, ips.partition_number,
              CAST(ips.avg_fragmentation_in_percent AS decimal(5,1)) AS fragmentation_pct, ips.page_count,
              CAST(ips.page_count * 8 / 1024.0 AS decimal(18,1)) AS size_mb,
              CASE WHEN ips.avg_fragmentation_in_percent >= 30 THEN 'REBUILD' WHEN ips.avg_fragmentation_in_percent >= 5 THEN 'REORGANIZE' ELSE 'OK' END AS recommendation
            FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'LIMITED') ips
            JOIN sys.indexes i ON i.object_id = ips.object_id AND i.index_id = ips.index_id
            WHERE ips.index_id > 0 AND ips.page_count >= @minPages AND ips.alloc_unit_type_desc = N'IN_ROW_DATA'
              AND OBJECTPROPERTY(ips.object_id, 'IsMsShipped') = 0
            ORDER BY ips.avg_fragmentation_in_percent * ips.page_count DESC;
            """);

        Add("indexUsage", @default: """
            SELECT TOP (200) OBJECT_SCHEMA_NAME(i.object_id) AS schema_name, OBJECT_NAME(i.object_id) AS table_name,
              i.name AS index_name, i.type_desc, i.is_unique, i.is_primary_key,
              ISNULL(us.user_seeks, 0) AS user_seeks, ISNULL(us.user_scans, 0) AS user_scans, ISNULL(us.user_lookups, 0) AS user_lookups,
              ISNULL(us.user_updates, 0) AS user_updates,
              (SELECT SUM(ps.used_page_count) * 8 / 1024 FROM sys.dm_db_partition_stats ps WHERE ps.object_id = i.object_id AND ps.index_id = i.index_id) AS size_mb,
              CASE WHEN ISNULL(us.user_seeks, 0) + ISNULL(us.user_scans, 0) + ISNULL(us.user_lookups, 0) = 0 AND i.is_primary_key = 0 AND i.is_unique = 0
                   THEN 'Unused: review' ELSE '' END AS note
            FROM sys.indexes i
            LEFT JOIN sys.dm_db_index_usage_stats us ON us.object_id = i.object_id AND us.index_id = i.index_id AND us.database_id = DB_ID()
            WHERE OBJECTPROPERTY(i.object_id, 'IsUserTable') = 1 AND i.index_id > 1
            ORDER BY ISNULL(us.user_updates, 0) - (ISNULL(us.user_seeks, 0) + ISNULL(us.user_scans, 0) + ISNULL(us.user_lookups, 0)) DESC;
            """);

        Add("statistics", @default: """
            SELECT TOP (200) OBJECT_SCHEMA_NAME(s.object_id) AS schema_name, OBJECT_NAME(s.object_id) AS table_name, s.name AS stats_name,
              sp.last_updated, DATEDIFF(DAY, sp.last_updated, GETDATE()) AS days_old, sp.rows, sp.rows_sampled,
              CAST(100.0 * sp.rows_sampled / NULLIF(sp.rows, 0) AS decimal(5,1)) AS sample_pct,
              sp.modification_counter, CAST(100.0 * sp.modification_counter / NULLIF(sp.rows, 0) AS decimal(9,1)) AS modified_pct
            FROM sys.stats s CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) sp
            WHERE OBJECTPROPERTY(s.object_id, 'IsUserTable') = 1 AND sp.modification_counter > 0
            ORDER BY sp.modification_counter DESC;
            """);

        Add("tableSizes", @default: """
            SELECT TOP (100) OBJECT_SCHEMA_NAME(ps.object_id) AS schema_name, OBJECT_NAME(ps.object_id) AS table_name,
              SUM(CASE WHEN ps.index_id IN (0,1) THEN ps.row_count ELSE 0 END) AS row_count,
              CAST(SUM(ps.reserved_page_count) * 8 / 1024.0 AS decimal(18,1)) AS reserved_mb,
              CAST(SUM(CASE WHEN ps.index_id IN (0,1) THEN ps.used_page_count ELSE 0 END) * 8 / 1024.0 AS decimal(18,1)) AS data_mb,
              CAST(SUM(CASE WHEN ps.index_id > 1 THEN ps.used_page_count ELSE 0 END) * 8 / 1024.0 AS decimal(18,1)) AS index_mb
            FROM sys.dm_db_partition_stats ps
            WHERE OBJECTPROPERTY(ps.object_id, 'IsMsShipped') = 0
            GROUP BY ps.object_id ORDER BY SUM(ps.reserved_page_count) DESC;
            """);

        Add("agentJobs", onprem: """
            SELECT j.name AS job_name, j.enabled, SUSER_SNAME(j.owner_sid) AS owner,
              CASE lh.run_status WHEN 0 THEN 'Failed' WHEN 1 THEN 'Succeeded' WHEN 2 THEN 'Retry' WHEN 3 THEN 'Canceled' WHEN 4 THEN 'In progress' END AS last_outcome,
              CASE WHEN lh.run_date IS NOT NULL THEN msdb.dbo.agent_datetime(lh.run_date, lh.run_time) END AS last_run,
              (lh.run_duration / 10000) * 3600 + (lh.run_duration / 100 % 100) * 60 + (lh.run_duration % 100) AS last_duration_sec,
              ja.start_execution_date AS running_since, LEFT(lh.message, 300) AS last_message
            FROM msdb.dbo.sysjobs j
            OUTER APPLY (SELECT TOP (1) h.run_status, h.run_date, h.run_time, h.run_duration, h.message
                         FROM msdb.dbo.sysjobhistory h WHERE h.job_id = j.job_id AND h.step_id = 0 ORDER BY h.instance_id DESC) lh
            OUTER APPLY (SELECT TOP (1) a.start_execution_date FROM msdb.dbo.sysjobactivity a
                         WHERE a.job_id = j.job_id AND a.session_id = (SELECT MAX(session_id) FROM msdb.dbo.syssessions)
                           AND a.start_execution_date IS NOT NULL AND a.stop_execution_date IS NULL) ja
            ORDER BY CASE WHEN lh.run_status = 0 THEN 0 ELSE 1 END, j.name;
            """);

        // ---------- configuration ----------
        Add("serverConfig", onprem: """
            SELECT name, CAST(value AS bigint) AS configured, CAST(value_in_use AS bigint) AS running, CAST(minimum AS bigint) AS minimum, CAST(maximum AS bigint) AS maximum,
              is_dynamic, is_advanced, description
            FROM sys.configurations ORDER BY name;
            """);

        Add("databaseOptions", @default: """
            SELECT d.name, d.state_desc, d.recovery_model_desc, d.compatibility_level, d.collation_name, d.page_verify_option_desc,
              d.is_auto_close_on, d.is_auto_shrink_on, d.is_auto_create_stats_on, d.is_auto_update_stats_on, d.is_auto_update_stats_async_on,
              d.is_read_committed_snapshot_on, d.snapshot_isolation_state_desc, d.is_query_store_on, d.is_encrypted, d.log_reuse_wait_desc,
              SUSER_SNAME(d.owner_sid) AS owner_name, d.create_date
            FROM sys.databases d ORDER BY d.name;
            """);

        Add("scopedConfig", @default: "SELECT name, CAST(value AS nvarchar(100)) AS value, CAST(value_for_secondary AS nvarchar(100)) AS value_for_secondary FROM sys.database_scoped_configurations ORDER BY name;");

        Add("vlfs", @default: """
            SELECT COUNT(*) AS vlf_count, SUM(CASE WHEN vlf_active = 1 THEN 1 ELSE 0 END) AS active_vlfs, CAST(SUM(vlf_size_mb) AS decimal(18,1)) AS log_size_mb,
              CASE WHEN COUNT(*) > 1000 THEN N'Too many VLFs: shrink the log once and regrow it in a few large steps' WHEN COUNT(*) > 300 THEN N'A lot of VLFs: watch recovery and backup times' ELSE N'OK' END AS assessment
            FROM sys.dm_db_log_info(DB_ID());
            """);

        Add("memoryClerks", onprem: "SELECT TOP (15) type, CAST(SUM(pages_kb) / 1024.0 AS decimal(18,1)) AS size_mb FROM sys.dm_os_memory_clerks GROUP BY type ORDER BY SUM(pages_kb) DESC;");

        // ---------- security ----------
        Add("logins", onprem: """
            SELECT p.name, p.type_desc, p.is_disabled, p.default_database_name, p.create_date, p.modify_date,
              CASE WHEN EXISTS (SELECT 1 FROM sys.server_role_members rm JOIN sys.server_principals r ON r.principal_id = rm.role_principal_id
                                WHERE rm.member_principal_id = p.principal_id AND r.name = N'sysadmin') THEN 1 ELSE 0 END AS is_sysadmin,
              CAST(LOGINPROPERTY(p.name, 'IsLocked') AS int) AS is_locked, CAST(LOGINPROPERTY(p.name, 'BadPasswordCount') AS int) AS bad_password_count,
              CAST(LOGINPROPERTY(p.name, 'PasswordLastSetTime') AS datetime) AS password_last_set
            FROM sys.server_principals p
            WHERE p.type IN ('S', 'U', 'G', 'E', 'X') AND p.name NOT LIKE N'##%' AND p.name NOT LIKE N'NT SERVICE\%' AND p.name <> N'NT AUTHORITY\SYSTEM'
            ORDER BY is_sysadmin DESC, p.name;
            """);

        Add("dbUsers", onprem: """
            SELECT dp.name, dp.type_desc, dp.authentication_type_desc, dp.default_schema_name, dp.create_date,
              CASE WHEN dp.authentication_type = 1 AND NOT EXISTS (SELECT 1 FROM sys.server_principals sp WHERE sp.sid = dp.sid) THEN 1 ELSE 0 END AS orphaned,
              STUFF((SELECT N', ' + r.name FROM sys.database_role_members rm JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id
                     WHERE rm.member_principal_id = dp.principal_id FOR XML PATH(N'')), 1, 2, N'') AS roles
            FROM sys.database_principals dp
            WHERE dp.type IN ('S', 'U', 'G', 'E', 'X') AND dp.name NOT IN (N'dbo', N'guest', N'INFORMATION_SCHEMA', N'sys')
            ORDER BY orphaned DESC, dp.name;
            """, azure: """
            SELECT dp.name, dp.type_desc, dp.authentication_type_desc, dp.default_schema_name, dp.create_date,
              STUFF((SELECT N', ' + r.name FROM sys.database_role_members rm JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id
                     WHERE rm.member_principal_id = dp.principal_id FOR XML PATH(N'')), 1, 2, N'') AS roles
            FROM sys.database_principals dp
            WHERE dp.type IN ('S', 'U', 'G', 'E', 'X') AND dp.name NOT IN (N'dbo', N'guest', N'INFORMATION_SCHEMA', N'sys')
            ORDER BY dp.name;
            """);

        // ---------- history ----------
        Add("backupHistory", onprem: """
            SELECT TOP (150) bs.database_name,
              CASE bs.type WHEN 'D' THEN 'Full' WHEN 'I' THEN 'Differential' WHEN 'L' THEN 'Log' ELSE bs.type END AS backup_type,
              bs.backup_start_date, bs.backup_finish_date, DATEDIFF(SECOND, bs.backup_start_date, bs.backup_finish_date) AS duration_sec,
              CAST(bs.backup_size / 1048576.0 AS decimal(18,1)) AS size_mb, CAST(bs.compressed_backup_size / 1048576.0 AS decimal(18,1)) AS compressed_mb,
              bs.is_copy_only, bs.has_backup_checksums, bs.user_name, mf.physical_device_name
            FROM msdb.dbo.backupset bs LEFT JOIN msdb.dbo.backupmediafamily mf ON mf.media_set_id = bs.media_set_id
            ORDER BY bs.backup_finish_date DESC;
            """);

        Add("restoreHistory", onprem: """
            SELECT TOP (100) rh.destination_database_name, rh.restore_date, rh.user_name,
              CASE rh.restore_type WHEN 'D' THEN 'Database' WHEN 'I' THEN 'Differential' WHEN 'L' THEN 'Log' ELSE rh.restore_type END AS restore_type,
              bs.database_name AS source_database, bs.server_name AS source_server, bs.backup_finish_date AS source_backup_date
            FROM msdb.dbo.restorehistory rh LEFT JOIN msdb.dbo.backupset bs ON bs.backup_set_id = rh.backup_set_id
            ORDER BY rh.restore_date DESC;
            """);

        Add("jobHistory", onprem: """
            SELECT TOP (150) j.name AS job_name,
              CASE h.run_status WHEN 0 THEN 'Failed' WHEN 1 THEN 'Succeeded' WHEN 2 THEN 'Retry' WHEN 3 THEN 'Canceled' WHEN 4 THEN 'In progress' END AS outcome,
              msdb.dbo.agent_datetime(h.run_date, h.run_time) AS run_time,
              (h.run_duration / 10000) * 3600 + (h.run_duration / 100 % 100) * 60 + (h.run_duration % 100) AS duration_sec, LEFT(h.message, 600) AS message
            FROM msdb.dbo.sysjobhistory h JOIN msdb.dbo.sysjobs j ON j.job_id = h.job_id
            WHERE h.step_id = 0 AND (@search IS NULL OR j.name = @search OR j.name LIKE N'%' + @search + N'%')
            ORDER BY h.instance_id DESC;
            """);

        Add("availabilityGroups", onprem: """
            SELECT ag.name AS ag_name, ar.replica_server_name, ars.role_desc, ar.availability_mode_desc, ar.failover_mode_desc,
              ars.connected_state_desc, ars.synchronization_health_desc, DB_NAME(drs.database_id) AS database_name, drs.synchronization_state_desc,
              drs.log_send_queue_size AS log_send_queue_kb, drs.redo_queue_size AS redo_queue_kb, drs.last_commit_time
            FROM sys.availability_groups ag JOIN sys.availability_replicas ar ON ar.group_id = ag.group_id
            LEFT JOIN sys.dm_hadr_availability_replica_states ars ON ars.replica_id = ar.replica_id
            LEFT JOIN sys.dm_hadr_database_replica_states drs ON drs.replica_id = ar.replica_id
            ORDER BY ag.name, ar.replica_server_name;
            """, azure: """
            SELECT link_guid, partner_server, partner_database, role_desc, replication_state_desc, replication_lag_sec, last_replication
            FROM sys.dm_geo_replication_link_status;
            """);

        Add("errorLog", onprem: """
            IF OBJECT_ID('tempdb..#el') IS NOT NULL DROP TABLE #el;
            CREATE TABLE #el (log_date datetime, process_info nvarchar(64), text nvarchar(max));
            INSERT #el EXEC sys.xp_readerrorlog 0, 1;
            SELECT TOP (300) log_date, process_info, text FROM #el
            WHERE (@search IS NULL OR text LIKE N'%' + @search + N'%')
              AND text NOT LIKE N'%Log was backed up%' AND text NOT LIKE N'%BACKUP DATABASE successfully%' AND text NOT LIKE N'%Database backed up%'
            ORDER BY log_date DESC;
            DROP TABLE #el;
            """);

        return d;
    }
}
