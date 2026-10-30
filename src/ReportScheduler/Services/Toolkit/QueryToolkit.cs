namespace ReportScheduler.Services.Toolkit;

/// <summary>One ready-made query. <c>Scope</c> is "any" (SQL Server, Managed Instance and Azure SQL), "server" (not Azure SQL Database) or "database" (runs in the chosen database).</summary>
public sealed record BuiltInQuery(string Id, string Category, string Title, string Description, string Sql, string Scope = "any");

/// <summary>
/// The shared library of everyday DBA queries behind the Query Toolkit. Every entry is a single read-only SELECT: the toolkit runs them through the
/// guarded console (read-only transaction, audited), and a unit test fails if one would be refused by <see cref="Monitoring.ConsoleGuard"/>.
/// </summary>
public static class QueryToolkitCatalog
{
    public static readonly IReadOnlyList<BuiltInQuery> All = new BuiltInQuery[]
    {
        // ---- live activity
        new("sessions-active", "Live activity", "Running requests", "Everything executing right now, longest first, with the statement text.",
            @"SELECT r.session_id, r.status, r.command, DB_NAME(r.database_id) AS database_name, r.wait_type, r.total_elapsed_time / 1000 AS seconds, r.cpu_time, r.logical_reads, r.blocking_session_id,
       s.login_name, s.host_name, s.program_name, SUBSTRING(t.text, (r.statement_start_offset / 2) + 1, 400) AS statement
FROM sys.dm_exec_requests r
JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
WHERE r.session_id <> @@SPID AND s.is_user_process = 1
ORDER BY r.total_elapsed_time DESC"),
        new("blocking-chains", "Live activity", "Blocking chains", "Who is blocked, by whom, and for how long.",
            @"SELECT r.session_id AS blocked_session, r.blocking_session_id AS blocker, r.wait_type, r.wait_time / 1000 AS wait_seconds, DB_NAME(r.database_id) AS database_name,
       SUBSTRING(t.text, (r.statement_start_offset / 2) + 1, 300) AS blocked_statement
FROM sys.dm_exec_requests r
OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
WHERE r.blocking_session_id <> 0
ORDER BY r.wait_time DESC"),
        new("open-transactions", "Live activity", "Open transactions", "Sessions holding a transaction open, oldest first (the usual cause of log growth and blocking).",
            @"SELECT st.session_id, s.login_name, s.host_name, s.program_name, DB_NAME(dt.database_id) AS database_name, at.transaction_begin_time, DATEDIFF(MINUTE, at.transaction_begin_time, GETDATE()) AS open_minutes
FROM sys.dm_tran_session_transactions st
JOIN sys.dm_tran_active_transactions at ON at.transaction_id = st.transaction_id
JOIN sys.dm_exec_sessions s ON s.session_id = st.session_id
LEFT JOIN sys.dm_tran_database_transactions dt ON dt.transaction_id = st.transaction_id AND dt.database_id <> 32767
WHERE s.is_user_process = 1
ORDER BY at.transaction_begin_time"),
        new("connections-by-app", "Live activity", "Connections by login and application", "How many sessions each login and program has, to spot a leaking pool.",
            @"SELECT login_name, ISNULL(program_name, '') AS program_name, host_name, COUNT(*) AS sessions, SUM(CASE WHEN status = 'running' THEN 1 ELSE 0 END) AS running
FROM sys.dm_exec_sessions
WHERE is_user_process = 1
GROUP BY login_name, program_name, host_name
ORDER BY sessions DESC"),

        // ---- performance
        new("top-cpu-queries", "Performance", "Top queries by CPU", "The 25 cached statements that used the most CPU since they were cached.",
            @"SELECT TOP (25) qs.total_worker_time / 1000 AS total_cpu_ms, qs.execution_count, (qs.total_worker_time / qs.execution_count) / 1000 AS avg_cpu_ms,
       qs.total_logical_reads / qs.execution_count AS avg_reads, qs.last_execution_time,
       SUBSTRING(t.text, (qs.statement_start_offset / 2) + 1, 400) AS statement
FROM sys.dm_exec_query_stats qs
CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) t
ORDER BY qs.total_worker_time DESC"),
        new("top-read-queries", "Performance", "Top queries by logical reads", "The 25 cached statements that read the most pages.",
            @"SELECT TOP (25) qs.total_logical_reads, qs.execution_count, qs.total_logical_reads / qs.execution_count AS avg_reads, qs.total_elapsed_time / 1000 AS total_ms,
       SUBSTRING(t.text, (qs.statement_start_offset / 2) + 1, 400) AS statement
FROM sys.dm_exec_query_stats qs
CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) t
ORDER BY qs.total_logical_reads DESC"),
        new("top-slow-queries", "Performance", "Slowest queries (average time)", "Statements with the longest average run time that ran more than once.",
            @"SELECT TOP (25) (qs.total_elapsed_time / qs.execution_count) / 1000 AS avg_ms, qs.execution_count, qs.max_elapsed_time / 1000 AS max_ms, qs.last_execution_time,
       SUBSTRING(t.text, (qs.statement_start_offset / 2) + 1, 400) AS statement
FROM sys.dm_exec_query_stats qs
CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) t
WHERE qs.execution_count > 1
ORDER BY avg_ms DESC"),
        new("wait-stats", "Performance", "Top wait types", "What the server has been waiting on since start, with harmless background waits removed.",
            @"SELECT TOP (15) wait_type, waiting_tasks_count, wait_time_ms / 1000 AS wait_seconds, (wait_time_ms - signal_wait_time_ms) / 1000 AS resource_seconds, signal_wait_time_ms / 1000 AS signal_seconds
FROM sys.dm_os_wait_stats
WHERE wait_time_ms > 0
  AND wait_type NOT LIKE 'SLEEP%' AND wait_type NOT LIKE 'XE%' AND wait_type NOT LIKE 'HADR%' AND wait_type NOT LIKE 'SQLTRACE%' AND wait_type NOT LIKE 'BROKER%' AND wait_type NOT LIKE 'DIRTY_PAGE%'
  AND wait_type NOT IN ('LAZYWRITER_SLEEP','CHECKPOINT_QUEUE','REQUEST_FOR_DEADLOCK_SEARCH','WAITFOR','LOGMGR_QUEUE','FT_IFTS_SCHEDULER_IDLE_WAIT','CLR_AUTO_EVENT','CLR_MANUAL_EVENT','ONDEMAND_TASK_QUEUE','DISPATCHER_QUEUE_SEMAPHORE','QDS_PERSIST_TASK_MAIN_LOOP_SLEEP','QDS_ASYNC_QUEUE','SP_SERVER_DIAGNOSTICS_SLEEP','PWAIT_ALL_COMPONENTS_INITIALIZED','REDO_THREAD_PENDING_WORK')
ORDER BY wait_time_ms DESC"),
        new("cpu-history", "Performance", "CPU history (last 30 minutes)", "SQL Server's own CPU against other processes, one row per minute.",
            @"SELECT TOP (30) DATEADD(ms, -1 * (si.cpu_ticks / (si.cpu_ticks / si.ms_ticks) - rb.timestamp), GETDATE()) AS sample_time,
       rb.rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]', 'int') AS sql_cpu_percent,
       rb.rec.value('(./Record/SchedulerMonitorEvent/SystemHealth/SystemIdle)[1]', 'int') AS idle_percent
FROM (SELECT timestamp, CONVERT(xml, record) AS rec FROM sys.dm_os_ring_buffers WHERE ring_buffer_type = 'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE '%<SystemHealth>%') rb
CROSS JOIN sys.dm_os_sys_info si
ORDER BY rb.timestamp DESC", "server"),
        new("memory-clerks", "Performance", "Memory by clerk", "Where SQL Server memory is going.",
            @"SELECT TOP (15) type, SUM(pages_kb) / 1024 AS memory_mb FROM sys.dm_os_memory_clerks GROUP BY type ORDER BY SUM(pages_kb) DESC"),
        new("plan-cache-adhoc", "Performance", "Plan cache bloat (single-use plans)", "How much plan cache is taken by plans that ran only once.",
            @"SELECT objtype, COUNT(*) AS plans, SUM(CAST(size_in_bytes AS bigint)) / 1048576 AS size_mb, SUM(CASE WHEN usecounts = 1 THEN 1 ELSE 0 END) AS single_use_plans
FROM sys.dm_exec_cached_plans GROUP BY objtype ORDER BY size_mb DESC"),

        // ---- indexes
        new("missing-indexes", "Indexes", "Missing index suggestions", "The engine's own suggestions, ranked by estimated benefit. Treat as hints, not orders.",
            @"SELECT TOP (25) DB_NAME(mid.database_id) AS database_name, mid.statement AS table_name, mid.equality_columns, mid.inequality_columns, mid.included_columns,
       migs.user_seeks, migs.avg_user_impact, CAST(migs.user_seeks * migs.avg_total_user_cost * migs.avg_user_impact AS bigint) AS benefit
FROM sys.dm_db_missing_index_group_stats migs
JOIN sys.dm_db_missing_index_groups mig ON mig.index_group_handle = migs.group_handle
JOIN sys.dm_db_missing_index_details mid ON mid.index_handle = mig.index_handle
ORDER BY benefit DESC"),
        new("unused-indexes", "Indexes", "Unused indexes (this database)", "Non-clustered indexes that are written to but never read since the last restart.",
            @"SELECT TOP (50) OBJECT_SCHEMA_NAME(i.object_id) AS schema_name, OBJECT_NAME(i.object_id) AS table_name, i.name AS index_name, ISNULL(us.user_updates, 0) AS writes,
       ISNULL(us.user_seeks + us.user_scans + us.user_lookups, 0) AS reads
FROM sys.indexes i
LEFT JOIN sys.dm_db_index_usage_stats us ON us.object_id = i.object_id AND us.index_id = i.index_id AND us.database_id = DB_ID()
WHERE i.type_desc = 'NONCLUSTERED' AND i.is_primary_key = 0 AND i.is_unique = 0 AND OBJECTPROPERTY(i.object_id, 'IsUserTable') = 1
  AND ISNULL(us.user_seeks + us.user_scans + us.user_lookups, 0) = 0
ORDER BY writes DESC", "database"),
        new("fragmented-indexes", "Indexes", "Fragmented indexes (this database)", "Indexes over 30% fragmented with at least 1000 pages.",
            @"SELECT TOP (50) OBJECT_SCHEMA_NAME(ps.object_id) AS schema_name, OBJECT_NAME(ps.object_id) AS table_name, i.name AS index_name, ps.avg_fragmentation_in_percent, ps.page_count
FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'LIMITED') ps
JOIN sys.indexes i ON i.object_id = ps.object_id AND i.index_id = ps.index_id
WHERE ps.avg_fragmentation_in_percent > 30 AND ps.page_count >= 1000 AND i.index_id > 0
ORDER BY ps.avg_fragmentation_in_percent DESC", "database"),
        new("stale-statistics", "Indexes", "Stale statistics (this database)", "Statistics with many changes since they were last updated.",
            @"SELECT TOP (50) OBJECT_SCHEMA_NAME(s.object_id) AS schema_name, OBJECT_NAME(s.object_id) AS table_name, s.name AS stats_name, sp.last_updated, sp.rows, sp.modification_counter
FROM sys.stats s
CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) sp
WHERE OBJECTPROPERTY(s.object_id, 'IsUserTable') = 1 AND sp.modification_counter > 1000
ORDER BY sp.modification_counter DESC", "database"),

        // ---- storage
        new("database-sizes", "Storage", "Database sizes", "Data and log size of every database on the server.",
            @"SELECT DB_NAME(database_id) AS database_name, SUM(CASE WHEN type_desc = 'ROWS' THEN size END) * 8 / 1024 AS data_mb, SUM(CASE WHEN type_desc = 'LOG' THEN size END) * 8 / 1024 AS log_mb
FROM sys.master_files GROUP BY database_id ORDER BY data_mb DESC", "server"),
        new("table-sizes", "Storage", "Largest tables (this database)", "Rows, reserved and used space per table.",
            @"SELECT TOP (50) s.name AS schema_name, t.name AS table_name, SUM(CASE WHEN p.index_id IN (0, 1) THEN p.rows ELSE 0 END) AS row_count,
       SUM(a.total_pages) * 8 / 1024 AS reserved_mb, SUM(a.used_pages) * 8 / 1024 AS used_mb
FROM sys.tables t
JOIN sys.schemas s ON s.schema_id = t.schema_id
JOIN sys.indexes i ON i.object_id = t.object_id
JOIN sys.partitions p ON p.object_id = i.object_id AND p.index_id = i.index_id
JOIN sys.allocation_units a ON a.container_id = p.partition_id
GROUP BY s.name, t.name ORDER BY reserved_mb DESC", "database"),
        new("log-usage", "Storage", "Log space used (this database)", "Transaction log size and how full it is, plus what is stopping it from clearing.",
            @"SELECT DB_NAME() AS database_name, total_log_size_in_bytes / 1048576 AS log_mb, used_log_space_in_bytes / 1048576 AS used_mb, used_log_space_in_percent,
       (SELECT log_reuse_wait_desc FROM sys.databases WHERE database_id = DB_ID()) AS log_reuse_wait
FROM sys.dm_db_log_space_usage", "database"),
        new("disk-space", "Storage", "Disk free space", "Free space on every drive that holds a database file.",
            @"SELECT DISTINCT vs.volume_mount_point, vs.logical_volume_name, vs.total_bytes / 1073741824 AS total_gb, vs.available_bytes / 1073741824 AS free_gb,
       CAST(vs.available_bytes * 100.0 / vs.total_bytes AS decimal(5, 1)) AS free_percent
FROM sys.master_files mf CROSS APPLY sys.dm_os_volume_stats(mf.database_id, mf.file_id) vs
ORDER BY free_percent", "server"),
        new("tempdb-usage", "Storage", "tempdb usage by session", "Which sessions are using tempdb space right now.",
            @"SELECT TOP (20) su.session_id, s.login_name, s.program_name, (su.user_objects_alloc_page_count - su.user_objects_dealloc_page_count) * 8 / 1024 AS user_objects_mb,
       (su.internal_objects_alloc_page_count - su.internal_objects_dealloc_page_count) * 8 / 1024 AS internal_objects_mb
FROM sys.dm_db_session_space_usage su JOIN sys.dm_exec_sessions s ON s.session_id = su.session_id
ORDER BY (su.user_objects_alloc_page_count - su.user_objects_dealloc_page_count) + (su.internal_objects_alloc_page_count - su.internal_objects_dealloc_page_count) DESC", "server"),

        // ---- backups and jobs
        new("last-backups", "Backups and jobs", "Last backup of every database", "Newest full, differential and log backup per database, with age in hours.",
            @"SELECT d.name AS database_name, d.recovery_model_desc,
       MAX(CASE WHEN b.type = 'D' THEN b.backup_finish_date END) AS last_full,
       MAX(CASE WHEN b.type = 'I' THEN b.backup_finish_date END) AS last_diff,
       MAX(CASE WHEN b.type = 'L' THEN b.backup_finish_date END) AS last_log,
       DATEDIFF(HOUR, MAX(CASE WHEN b.type = 'D' THEN b.backup_finish_date END), GETDATE()) AS full_age_hours
FROM sys.databases d LEFT JOIN msdb.dbo.backupset b ON b.database_name = d.name
WHERE d.database_id <> 2
GROUP BY d.name, d.recovery_model_desc ORDER BY full_age_hours DESC", "server"),
        new("failed-jobs", "Backups and jobs", "Failed SQL Agent jobs (last 7 days)", "Job steps that failed, newest first.",
            @"SELECT TOP (50) j.name AS job_name, h.step_id, h.step_name, msdb.dbo.agent_datetime(h.run_date, h.run_time) AS run_time, LEFT(h.message, 400) AS message
FROM msdb.dbo.sysjobhistory h JOIN msdb.dbo.sysjobs j ON j.job_id = h.job_id
WHERE h.run_status = 0 AND msdb.dbo.agent_datetime(h.run_date, h.run_time) > DATEADD(DAY, -7, GETDATE())
ORDER BY run_time DESC", "server"),
        new("agent-jobs", "Backups and jobs", "SQL Agent jobs overview", "Every job: enabled, last outcome and next run.",
            @"SELECT j.name AS job_name, j.enabled, ja.start_execution_date AS running_since, ja.next_scheduled_run_date,
       (SELECT TOP (1) CASE h.run_status WHEN 1 THEN 'Succeeded' WHEN 0 THEN 'Failed' WHEN 2 THEN 'Retry' WHEN 3 THEN 'Cancelled' END FROM msdb.dbo.sysjobhistory h WHERE h.job_id = j.job_id AND h.step_id = 0 ORDER BY h.instance_id DESC) AS last_outcome
FROM msdb.dbo.sysjobs j
LEFT JOIN msdb.dbo.sysjobactivity ja ON ja.job_id = j.job_id AND ja.session_id = (SELECT MAX(session_id) FROM msdb.dbo.sysjobactivity)
ORDER BY j.name", "server"),
        new("restore-history", "Backups and jobs", "Recent restores", "Which databases were restored, from what, and by whom.",
            @"SELECT TOP (50) rh.destination_database_name, rh.restore_date, rh.user_name, bs.database_name AS source_database, bs.backup_finish_date
FROM msdb.dbo.restorehistory rh JOIN msdb.dbo.backupset bs ON bs.backup_set_id = rh.backup_set_id
ORDER BY rh.restore_date DESC", "server"),

        // ---- health and configuration
        new("server-info", "Health and configuration", "Server version and uptime", "Edition, version, start time, CPUs and memory.",
            @"SELECT SERVERPROPERTY('ServerName') AS server_name, SERVERPROPERTY('Edition') AS edition, SERVERPROPERTY('ProductVersion') AS version, SERVERPROPERTY('ProductLevel') AS level,
       si.sqlserver_start_time, DATEDIFF(DAY, si.sqlserver_start_time, GETDATE()) AS uptime_days, si.cpu_count, si.physical_memory_kb / 1048576 AS memory_gb
FROM sys.dm_os_sys_info si"),
        new("database-health", "Health and configuration", "Database states and options", "State, recovery model, compatibility level, auto-close, auto-shrink and page verify.",
            @"SELECT name, state_desc, recovery_model_desc, compatibility_level, page_verify_option_desc, is_auto_close_on, is_auto_shrink_on, is_read_committed_snapshot_on, log_reuse_wait_desc
FROM sys.databases ORDER BY name"),
        new("config-values", "Health and configuration", "Key server settings", "Max memory, MAXDOP, cost threshold and other settings that are worth reviewing.",
            @"SELECT name, value, value_in_use, description FROM sys.configurations
WHERE name IN ('max server memory (MB)', 'min server memory (MB)', 'max degree of parallelism', 'cost threshold for parallelism', 'optimize for ad hoc workloads', 'backup compression default', 'remote admin connections')
ORDER BY name", "server"),
        new("last-checkdb", "Health and configuration", "Last good CHECKDB", "When each database last finished an integrity check cleanly.",
            @"SELECT d.name AS database_name, DATABASEPROPERTYEX(d.name, 'LastGoodCheckDbTime') AS last_good_checkdb FROM sys.databases d WHERE d.state = 0 AND d.database_id <> 2 ORDER BY last_good_checkdb", "server"),
        new("db-files", "Health and configuration", "Database files and growth settings", "Every file of the current database with size and auto-growth, to spot percent growth or tiny increments.",
            @"SELECT name AS file_name, type_desc, physical_name, size * 8 / 1024 AS size_mb, CASE WHEN is_percent_growth = 1 THEN CAST(growth AS varchar(10)) + ' %' ELSE CAST(growth * 8 / 1024 AS varchar(10)) + ' MB' END AS growth, max_size
FROM sys.database_files", "database"),

        // ---- security
        new("sysadmins", "Security", "Who is sysadmin", "Every login that holds the sysadmin or securityadmin role.",
            @"SELECT m.name AS login_name, m.type_desc, m.is_disabled, r.name AS server_role
FROM sys.server_role_members rm JOIN sys.server_principals r ON r.principal_id = rm.role_principal_id JOIN sys.server_principals m ON m.principal_id = rm.member_principal_id
WHERE r.name IN ('sysadmin', 'securityadmin') ORDER BY r.name, m.name", "server"),
        new("db-owners", "Security", "Database role members (this database)", "Members of db_owner and the other fixed roles in the current database.",
            @"SELECT r.name AS role_name, m.name AS member_name, m.type_desc
FROM sys.database_role_members rm JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id JOIN sys.database_principals m ON m.principal_id = rm.member_principal_id
WHERE r.name IN ('db_owner', 'db_securityadmin', 'db_ddladmin') ORDER BY r.name, m.name", "database"),
        new("sql-logins-policy", "Security", "SQL logins without password policy", "SQL logins where password expiry or complexity is switched off.",
            @"SELECT name, is_disabled, is_policy_checked, is_expiration_checked, create_date, modify_date FROM sys.sql_logins WHERE is_policy_checked = 0 OR is_expiration_checked = 0 ORDER BY name", "server"),

        // ---- schema
        new("find-column", "Schema", "Find a column by name (edit the pattern)", "Every table with a column whose name matches. Change the text between the percent signs.",
            @"SELECT TOP (200) s.name AS schema_name, t.name AS table_name, c.name AS column_name, ty.name AS data_type, c.max_length, c.is_nullable
FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE c.name LIKE '%id%' ORDER BY s.name, t.name, c.column_id", "database"),
        new("recent-objects", "Schema", "Recently changed objects (this database)", "Procedures, views, functions and tables created or altered in the last 30 days.",
            @"SELECT TOP (100) SCHEMA_NAME(schema_id) AS schema_name, name, type_desc, create_date, modify_date FROM sys.objects
WHERE is_ms_shipped = 0 AND modify_date > DATEADD(DAY, -30, GETDATE()) ORDER BY modify_date DESC", "database"),
        new("foreign-keys-untrusted", "Schema", "Untrusted or disabled constraints (this database)", "Foreign keys and checks the optimizer cannot rely on.",
            @"SELECT OBJECT_SCHEMA_NAME(parent_object_id) AS schema_name, OBJECT_NAME(parent_object_id) AS table_name, name AS constraint_name, type_desc, is_disabled, is_not_trusted
FROM sys.check_constraints WHERE is_disabled = 1 OR is_not_trusted = 1
UNION ALL
SELECT OBJECT_SCHEMA_NAME(parent_object_id), OBJECT_NAME(parent_object_id), name, 'FOREIGN_KEY', is_disabled, is_not_trusted
FROM sys.foreign_keys WHERE is_disabled = 1 OR is_not_trusted = 1", "database"),
    };

    public static BuiltInQuery? Find(string id) => All.FirstOrDefault(q => q.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}
