using System.Globalization;

namespace ReportScheduler.Services.Monitoring.Actions;

/// <summary>One best-practice finding. <see cref="FixKey"/> + <see cref="FixParams"/> pre-fill a toolbox action that fixes it.</summary>
public sealed class HealthFinding
{
    /// <summary>1 info, 2 warning, 3 critical</summary>
    public int Severity { get; set; }
    public string Area { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Detail { get; set; }
    public string? FixKey { get; set; }
    public Dictionary<string, string?> FixParams { get; set; } = new();
}

public sealed class HealthReport
{
    public string Platform { get; set; } = "";
    public List<HealthFinding> Findings { get; set; } = new();
    /// <summary>Checks that could not run (usually a permission) and why.</summary>
    public List<string> Skipped { get; set; } = new();
    public int ChecksRun { get; set; }
}

/// <summary>The best-practice checks a senior DBA runs by hand, as read-only queries. Each check is independent: one that fails (permissions) is reported, not fatal.</summary>
public sealed class HealthCheckService
{
    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;

    private readonly Alerts.MonitorSettingsService? _alerts;

    public HealthCheckService(MonitorTargets targets, MonitorService monitor, Alerts.MonitorSettingsService? alerts = null) { _targets = targets; _monitor = monitor; _alerts = alerts; }

    // Every check returns: severity, area, title, detail, fix_key, p_database, k1, v1, k2, v2
    private const string Cols = "severity, area, title, detail, fix_key, p_database, k1, v1, k2, v2";

    internal static readonly (string Name, string Sql)[] ServerChecks =
    {
        ("Server settings", """
            DECLARE @phys bigint = (SELECT physical_memory_kb / 1024 FROM sys.dm_os_sys_info), @cpu int = (SELECT cpu_count FROM sys.dm_os_sys_info);
            SELECT * FROM (
              SELECT 3 AS severity, N'Memory' AS area, N'Max server memory is unlimited' AS title,
                     N'SQL Server may take all ' + CAST(@phys AS nvarchar(20)) + N' MB of RAM and starve the operating system.' AS detail, N'server_config' AS fix_key, CAST(NULL AS nvarchar(128)) AS p_database,
                     N'name' AS k1, N'max server memory (MB)' AS v1, N'value' AS k2, CAST(CAST(@phys * 0.8 AS int) AS nvarchar(20)) AS v2
              WHERE (SELECT CAST(value_in_use AS bigint) FROM sys.configurations WHERE name = N'max server memory (MB)') >= 2147483647
              UNION ALL
              SELECT 2, N'Parallelism', N'MAXDOP is 0, so one query can use all ' + CAST(@cpu AS nvarchar(10)) + N' cores', N'Large parallel queries can hog the server. 8 or fewer is the common recommendation.', N'server_config', NULL,
                     N'name', N'max degree of parallelism', N'value', CAST(CASE WHEN @cpu > 8 THEN 8 ELSE @cpu / 2 END AS nvarchar(10))
              WHERE (SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'max degree of parallelism') = 0 AND @cpu > 8
              UNION ALL
              SELECT 2, N'Parallelism', N'Cost threshold for parallelism is still the default (5)', N'5 is far too low for modern hardware, so trivial queries go parallel. 50 is a common starting point.', N'server_config', NULL,
                     N'name', N'cost threshold for parallelism', N'value', N'50'
              WHERE (SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'cost threshold for parallelism') = 5
              UNION ALL
              SELECT 1, N'Plan cache', N'Optimize for ad hoc workloads is off', N'Saves plan-cache memory on servers that run many one-off queries (typical for web applications such as Znode).', N'server_config', NULL,
                     N'name', N'optimize for ad hoc workloads', N'value', N'1'
              WHERE (SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'optimize for ad hoc workloads') = 0
              UNION ALL
              SELECT 1, N'Backups', N'Backup compression is not the default', N'Compressed backups are smaller and usually faster.', N'server_config', NULL,
                     N'name', N'backup compression default', N'value', N'1'
              WHERE (SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'backup compression default') = 0
            ) x;
            """),

        ("Database settings", """
            SELECT * FROM (
              SELECT 2 AS severity, N'Settings' AS area, N'Auto-shrink is ON in ' + d.name AS title, N'Auto-shrink fragments indexes and wastes IO continuously.' AS detail, N'set_option' AS fix_key, d.name AS p_database,
                     N'option' AS k1, N'AUTO_SHRINK' AS v1, N'value' AS k2, N'OFF' AS v2
              FROM sys.databases d WHERE d.is_auto_shrink_on = 1 AND d.database_id > 4 AND d.state = 0
              UNION ALL
              SELECT 2, N'Settings', N'Auto-close is ON in ' + d.name, N'Auto-close shuts the database after the last connection and makes the next one slow.', N'set_option', d.name, N'option', N'AUTO_CLOSE', N'value', N'OFF'
              FROM sys.databases d WHERE d.is_auto_close_on = 1 AND d.database_id > 4
              UNION ALL
              SELECT 3, N'Integrity', N'Page verify is ' + d.page_verify_option_desc + N' in ' + d.name, N'Without CHECKSUM page verification, storage corruption can go unnoticed.', N'set_option', d.name, N'option', N'PAGE_VERIFY', N'value', N'CHECKSUM'
              FROM sys.databases d WHERE d.page_verify_option_desc <> N'CHECKSUM' AND d.database_id > 4 AND d.state = 0
              UNION ALL
              SELECT 2, N'Statistics', N'Auto-update statistics is OFF in ' + d.name, N'The optimizer works from stale numbers and picks poor plans.', N'set_option', d.name, N'option', N'AUTO_UPDATE_STATISTICS', N'value', N'ON'
              FROM sys.databases d WHERE d.is_auto_update_stats_on = 0 AND d.database_id > 4 AND d.state = 0
              UNION ALL
              SELECT 2, N'Statistics', N'Auto-create statistics is OFF in ' + d.name, N'The optimizer cannot build the statistics it needs for new predicates.', N'set_option', d.name, N'option', N'AUTO_CREATE_STATISTICS', N'value', N'ON'
              FROM sys.databases d WHERE d.is_auto_create_stats_on = 0 AND d.database_id > 4 AND d.state = 0
              UNION ALL
              SELECT 3, N'Availability', d.name + N' is ' + d.state_desc, N'The database is not online.', NULL, d.name, NULL, NULL, NULL, NULL
              FROM sys.databases d WHERE d.state NOT IN (0, 1) AND d.database_id > 4
              UNION ALL
              SELECT 1, N'Query Store', N'Query Store is off in ' + d.name, N'Without it you cannot see plan regressions or what changed. Capture mode ALL also feeds the change and delete audit.', N'query_store', d.name, N'mode', N'ON (capture ALL)', NULL, NULL
              FROM sys.databases d WHERE d.is_query_store_on = 0 AND d.database_id > 4 AND d.state = 0 AND d.compatibility_level >= 130
              UNION ALL
              SELECT 1, N'Compatibility', d.name + N' is at compatibility level ' + CAST(d.compatibility_level AS nvarchar(10)), N'This server supports a newer level. Older levels miss optimizer improvements; test with Query Store on before raising it.', NULL, d.name, NULL, NULL, NULL, NULL
              FROM sys.databases d WHERE d.database_id > 4 AND d.state = 0 AND d.compatibility_level < CAST(SERVERPROPERTY('ProductMajorVersion') AS int) * 10 - 20
            ) x;
            """),

        ("Backups", """
            SELECT * FROM (
              SELECT 3 AS severity, N'Backups' AS area, N'No full backup of ' + d.name AS title, N'There is no full backup in the history. A failure now could lose everything.' AS detail, N'backup' AS fix_key, d.name AS p_database,
                     N'type' AS k1, N'Full' AS v1, CAST(NULL AS nvarchar(10)) AS k2, CAST(NULL AS nvarchar(10)) AS v2
              FROM sys.databases d OUTER APPLY (SELECT MAX(b.backup_finish_date) AS last_full FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type = 'D') f
              WHERE d.database_id > 4 AND d.state = 0 AND d.source_database_id IS NULL AND f.last_full IS NULL
              UNION ALL
              -- A full backup is judged against the full backup interval (Monitor & AI settings, weekly by default) plus a day, never against a day:
              -- a weekly full with differentials and log backups in between restores to any minute. Missed with current differentials/logs = warning.
              SELECT CASE WHEN f.last_chain >= DATEADD(HOUR, -__MAXHOURS__, GETDATE()) THEN 2 ELSE 3 END, N'Backups',
                     N'Last full backup of ' + d.name + N' is ' + CAST(DATEDIFF(DAY, f.last_full, GETDATE()) AS nvarchar(10)) + N' days old (a full backup is expected every __FULLDAYS__ days)',
                     CASE WHEN f.last_chain >= DATEADD(HOUR, -__MAXHOURS__, GETDATE()) THEN N'Differential and log backups are current, so the database can still be restored, but each restore needs a longer chain. Check why the scheduled full backup did not run.'
                          ELSE N'Take a fresh full backup, and check the backup job.' END, N'backup', d.name, N'type', N'Full', NULL, NULL
              FROM sys.databases d OUTER APPLY (SELECT MAX(CASE WHEN b.type = 'D' THEN b.backup_finish_date END) AS last_full, MAX(CASE WHEN b.type IN ('I', 'L') THEN b.backup_finish_date END) AS last_chain
                                                FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type IN ('D', 'I', 'L')) f
              WHERE d.database_id > 4 AND d.state = 0 AND d.source_database_id IS NULL AND f.last_full < DATEADD(HOUR, -__FULLHOURS__, GETDATE())
              UNION ALL
              -- the full is on time, but nothing (full or differential) for longer than allowed
              SELECT 2, N'Backups', N'No full or differential backup of ' + d.name + N' for ' + CAST(DATEDIFF(HOUR, f.last_base, GETDATE()) AS nvarchar(10)) + N' hours',
                     N'Differential backups keep the restore chain short. Check the differential backup job.', N'backup', d.name, N'type', N'Differential', NULL, NULL
              FROM sys.databases d OUTER APPLY (SELECT MAX(CASE WHEN b.type = 'D' THEN b.backup_finish_date END) AS last_full, MAX(b.backup_finish_date) AS last_base
                                                FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type IN ('D', 'I')) f
              WHERE d.database_id > 4 AND d.state = 0 AND d.source_database_id IS NULL AND f.last_full >= DATEADD(HOUR, -__FULLHOURS__, GETDATE()) AND f.last_base < DATEADD(HOUR, -__MAXHOURS__, GETDATE())
              UNION ALL
              SELECT CASE WHEN l.last_log IS NULL THEN 3 ELSE 2 END, N'Backups', CASE WHEN l.last_log IS NULL THEN N'No log backup of ' + d.name + N' (recovery model ' + d.recovery_model_desc + N')'
                     ELSE N'Last log backup of ' + d.name + N' is ' + CAST(DATEDIFF(HOUR, l.last_log, GETDATE()) AS nvarchar(10)) + N' hours old' END,
                     N'Under the ' + d.recovery_model_desc + N' recovery model the log only shrinks after a log backup, and you cannot restore to a point in time without them.', N'backup', d.name, N'type', N'Log', NULL, NULL
              FROM sys.databases d OUTER APPLY (SELECT MAX(b.backup_finish_date) AS last_log FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type = 'L') l
              WHERE d.database_id > 4 AND d.state = 0 AND d.source_database_id IS NULL AND d.recovery_model_desc <> N'SIMPLE' AND (l.last_log IS NULL OR DATEDIFF(HOUR, l.last_log, GETDATE()) >= 24)
            ) x;
            """),

        ("Integrity (CHECKDB)", """
            SELECT * FROM (
              SELECT CASE WHEN x.lg <= '19010101' THEN 2 WHEN DATEDIFF(DAY, x.lg, GETDATE()) > 30 THEN 3 ELSE 2 END AS severity, N'Integrity' AS area,
                     CASE WHEN x.lg <= '19010101' THEN N'CHECKDB has never succeeded for ' + d.name ELSE N'Last good CHECKDB of ' + d.name + N' was ' + CAST(DATEDIFF(DAY, x.lg, GETDATE()) AS nvarchar(10)) + N' days ago' END AS title,
                     N'Corruption is only found by checking. Run it regularly (weekly), PHYSICAL_ONLY if time is short.' AS detail, N'checkdb' AS fix_key, d.name AS p_database, N'mode' AS k1, N'PHYSICAL_ONLY' AS v1, CAST(NULL AS nvarchar(10)) AS k2, CAST(NULL AS nvarchar(10)) AS v2
              FROM sys.databases d CROSS APPLY (SELECT CAST(DATABASEPROPERTYEX(d.name, 'LastGoodCheckDbTime') AS datetime) AS lg) x
              WHERE d.database_id > 4 AND d.state = 0 AND d.source_database_id IS NULL AND (x.lg <= '19010101' OR DATEDIFF(DAY, x.lg, GETDATE()) > 7)
            ) y;
            """),

        ("Files and transaction log", """
            SELECT * FROM (
              SELECT 1 AS severity, N'Files' AS area,
                     N'File ' + mf.name + N' of ' + DB_NAME(mf.database_id) + CASE WHEN mf.is_percent_growth = 1 THEN N' grows by ' + CAST(mf.growth AS nvarchar(10)) + N' percent' ELSE N' grows by only ' + CAST(mf.growth * 8 / 1024 AS nvarchar(20)) + N' MB' END AS title,
                     N'Percentage or tiny growth steps cause many small autogrowths. A fixed step of a few hundred MB is better.' AS detail, N'autogrowth' AS fix_key, DB_NAME(mf.database_id) AS p_database,
                     N'file' AS k1, mf.name AS v1, N'growth_mb' AS k2, N'512' AS v2
              FROM sys.master_files mf WHERE mf.database_id > 4 AND mf.type IN (0, 1) AND mf.state = 0 AND (mf.is_percent_growth = 1 OR (mf.growth > 0 AND mf.growth * 8 / 1024 < 64))
              UNION ALL
              SELECT 2, N'Transaction log', N'The log of ' + d.name + N' cannot be reused: waiting for ' + d.log_reuse_wait_desc,
                     CASE d.log_reuse_wait_desc WHEN N'LOG_BACKUP' THEN N'Take a log backup (or switch to SIMPLE if point-in-time recovery is not needed).' WHEN N'ACTIVE_TRANSACTION' THEN N'A long open transaction is holding the log. Find it in the Open transactions panel.'
                       WHEN N'AVAILABILITY_REPLICA' THEN N'A secondary replica is behind.' WHEN N'REPLICATION' THEN N'Replication has not read the log yet.' ELSE N'See the SQL Server documentation for log_reuse_wait_desc.' END,
                     CASE d.log_reuse_wait_desc WHEN N'LOG_BACKUP' THEN N'backup' END, d.name, CASE d.log_reuse_wait_desc WHEN N'LOG_BACKUP' THEN N'type' END, CASE d.log_reuse_wait_desc WHEN N'LOG_BACKUP' THEN N'Log' END, NULL, NULL
              FROM sys.databases d WHERE d.database_id > 4 AND d.state = 0 AND d.log_reuse_wait_desc IN (N'LOG_BACKUP', N'ACTIVE_TRANSACTION', N'AVAILABILITY_REPLICA', N'REPLICATION')
              UNION ALL
              SELECT 2, N'TempDB', N'TempDB has a single data file on a ' + CAST(si.cpu_count AS nvarchar(10)) + N'-core server', N'One file means allocation contention under load. Use several equally sized files (up to 8).', NULL, N'tempdb', NULL, NULL, NULL, NULL
              FROM (SELECT COUNT(*) AS n FROM tempdb.sys.database_files WHERE type = 0) f CROSS JOIN sys.dm_os_sys_info si WHERE f.n = 1 AND si.cpu_count >= 4
            ) x;
            """),

        ("Security", """
            SELECT * FROM (
              SELECT 1 AS severity, N'Security' AS area, N'The sa login is enabled' AS title, N'Attackers always try sa. Disable it (and use named admin accounts) unless an application needs it.' AS detail, N'login_state' AS fix_key, CAST(NULL AS nvarchar(128)) AS p_database,
                     N'login' AS k1, N'sa' AS v1, N'state' AS k2, N'DISABLE' AS v2
              FROM sys.server_principals WHERE name = N'sa' AND is_disabled = 0
              UNION ALL
              SELECT 1, N'Security', CAST(COUNT(*) AS nvarchar(10)) + N' logins are members of sysadmin', N'Keep sysadmin to the smallest group possible. See the Security panels for the list.', NULL, NULL, NULL, NULL, NULL, NULL
              FROM sys.server_role_members rm JOIN sys.server_principals r ON r.principal_id = rm.role_principal_id AND r.name = N'sysadmin' HAVING COUNT(*) > 5
            ) x;
            """),
    };

    internal static readonly (string Name, string Sql)[] AzureChecks =
    {
        ("Database settings", """
            SELECT * FROM (
              SELECT 1 AS severity, N'Query Store' AS area, N'Query Store is off' AS title, N'Without it you cannot see plan regressions or what changed. Capture mode ALL also feeds the change and delete audit.' AS detail, N'query_store' AS fix_key, DB_NAME() AS p_database,
                     N'mode' AS k1, N'ON (capture ALL)' AS v1, CAST(NULL AS nvarchar(10)) AS k2, CAST(NULL AS nvarchar(10)) AS v2
              FROM sys.databases WHERE name = DB_NAME() AND is_query_store_on = 0
              UNION ALL
              SELECT 1, N'Compatibility', N'Compatibility level is ' + CAST(compatibility_level AS nvarchar(10)), N'Newer levels bring optimizer improvements. Test with Query Store on before raising it.', NULL, DB_NAME(), NULL, NULL, NULL, NULL
              FROM sys.databases WHERE name = DB_NAME() AND compatibility_level < 150
              UNION ALL
              SELECT 2, N'Statistics', N'Auto-update statistics is OFF', N'The optimizer works from stale numbers and picks poor plans.', N'set_option', DB_NAME(), N'option', N'AUTO_UPDATE_STATISTICS', N'value', N'ON'
              FROM sys.databases WHERE name = DB_NAME() AND is_auto_update_stats_on = 0
              UNION ALL
              SELECT 2, N'Statistics', N'Auto-create statistics is OFF', N'The optimizer cannot build the statistics it needs for new predicates.', N'set_option', DB_NAME(), N'option', N'AUTO_CREATE_STATISTICS', N'value', N'ON'
              FROM sys.databases WHERE name = DB_NAME() AND is_auto_create_stats_on = 0
              UNION ALL
              SELECT 2, N'Security', N'Transparent Data Encryption is off', N'Azure SQL turns TDE on by default; someone turned it off.', NULL, DB_NAME(), NULL, NULL, NULL, NULL
              FROM sys.databases WHERE name = DB_NAME() AND is_encrypted = 0
            ) x;
            """),

        ("Resource usage (last hour)", """
            ;WITH r AS (SELECT AVG(avg_cpu_percent) AS cpu_avg, MAX(avg_cpu_percent) AS cpu_max, AVG(avg_data_io_percent) AS io_avg, AVG(avg_log_write_percent) AS log_avg, AVG(max_worker_percent) AS w_avg
                        FROM sys.dm_db_resource_stats WHERE end_time > DATEADD(HOUR, -1, GETUTCDATE()))
            SELECT * FROM (
              SELECT 2 AS severity, N'Capacity' AS area, N'CPU averaged ' + CAST(CAST(cpu_avg AS int) AS nvarchar(10)) + N'% over the last hour' AS title, N'Tune the top queries (AI tuning) or move to a higher service objective.' AS detail, CAST(NULL AS nvarchar(50)) AS fix_key,
                     CAST(NULL AS nvarchar(128)) AS p_database, CAST(NULL AS nvarchar(10)) AS k1, CAST(NULL AS nvarchar(10)) AS v1, CAST(NULL AS nvarchar(10)) AS k2, CAST(NULL AS nvarchar(10)) AS v2 FROM r WHERE cpu_avg > 80
              UNION ALL SELECT 2, N'Capacity', N'Data IO averaged ' + CAST(CAST(io_avg AS int) AS nvarchar(10)) + N'% over the last hour', N'Look for scans (missing indexes) in the AI tuning analysis.', NULL, NULL, NULL, NULL, NULL, NULL FROM r WHERE io_avg > 80
              UNION ALL SELECT 2, N'Capacity', N'Log IO averaged ' + CAST(CAST(log_avg AS int) AS nvarchar(10)) + N'% over the last hour', N'Batch writes into smaller transactions or raise the service objective.', NULL, NULL, NULL, NULL, NULL, NULL FROM r WHERE log_avg > 80
              UNION ALL SELECT 2, N'Capacity', N'Workers averaged ' + CAST(CAST(w_avg AS int) AS nvarchar(10)) + N'% of the limit', N'Look for blocking and long-running requests.', NULL, NULL, NULL, NULL, NULL, NULL FROM r WHERE w_avg > 80
            ) x;
            """),

        ("Storage", """
            SELECT * FROM (
              SELECT CASE WHEN u.used_pct >= 95 THEN 3 ELSE 2 END AS severity, N'Capacity' AS area, N'Database storage is ' + CAST(CAST(u.used_pct AS int) AS nvarchar(10)) + N'% full' AS title,
                     N'Raise the maximum size or the service objective, or archive old data, before writes start to fail.' AS detail, CAST(NULL AS nvarchar(50)) AS fix_key, CAST(NULL AS nvarchar(128)) AS p_database,
                     CAST(NULL AS nvarchar(10)) AS k1, CAST(NULL AS nvarchar(10)) AS v1, CAST(NULL AS nvarchar(10)) AS k2, CAST(NULL AS nvarchar(10)) AS v2
              FROM (SELECT 100.0 * (SELECT SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) * 8192 FROM sys.database_files WHERE type_desc = N'ROWS') / NULLIF(CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint), 0) AS used_pct) u
              WHERE u.used_pct >= 85
            ) x;
            """),

        ("Indexes", """
            SELECT 1 AS severity, N'Indexes' AS area, CAST(COUNT(*) AS nvarchar(10)) + N' high-impact missing-index suggestions' AS title, N'Run the AI tuning analysis: it merges overlapping suggestions and writes the CREATE INDEX statements.' AS detail, CAST(NULL AS nvarchar(50)) AS fix_key,
                   CAST(NULL AS nvarchar(128)) AS p_database, CAST(NULL AS nvarchar(10)) AS k1, CAST(NULL AS nvarchar(10)) AS v1, CAST(NULL AS nvarchar(10)) AS k2, CAST(NULL AS nvarchar(10)) AS v2
            FROM sys.dm_db_missing_index_group_stats s WHERE s.avg_total_user_cost * s.avg_user_impact * (s.user_seeks + s.user_scans) > 100000 HAVING COUNT(*) > 0;
            """),
    };


    /// <summary>
    /// What a DBA checks on an Azure SQL logical server itself (run in master): firewall exposure, elastic pool pressure, databases close to their
    /// size limit, databases that run hot, failed connections and databases that are not online. Same 10 columns as every other check.
    /// </summary>
    internal static readonly (string Name, string Sql)[] AzureServerChecks =
    {
        ("Server firewall", """
            SELECT * FROM (
              SELECT 3 AS severity, N'Network' AS area, N'Firewall rule "' + name + N'" lets every IP address in' AS title,
                     N'Anyone on the internet can try to sign in. Replace it with the specific addresses that need access.' AS detail, CAST(N'az_firewall_remove' AS nvarchar(50)) AS fix_key, CAST(NULL AS nvarchar(128)) AS p_database,
                     CAST(N'name' AS nvarchar(20)) AS k1, CAST(name AS nvarchar(128)) AS v1, CAST(NULL AS nvarchar(20)) AS k2, CAST(NULL AS nvarchar(128)) AS v2
              FROM sys.firewall_rules WHERE start_ip_address = N'0.0.0.0' AND end_ip_address = N'255.255.255.255'
              UNION ALL
              SELECT 1, N'Network', N'"Allow Azure services" is on (rule "' + name + N'")', N'Any Azure customer''s service, not just yours, can reach this server and try to sign in. Turn it off if nothing needs it, or rely on private endpoints.', N'az_firewall_remove', NULL,
                     N'name', CAST(name AS nvarchar(128)), NULL, NULL
              FROM sys.firewall_rules WHERE start_ip_address = N'0.0.0.0' AND end_ip_address = N'0.0.0.0'
            ) x;
            """),

        ("Elastic pools", """
            SELECT * FROM (
              SELECT CASE WHEN m.pct >= 95 THEN 3 ELSE 2 END AS severity, N'Elastic pool' AS area, N'Pool ' + p.elastic_pool_name + N': ' + m.what + N' at ' + CAST(CAST(m.pct AS int) AS nvarchar(10)) + N'%' AS title,
                     N'Every database in the pool shares this limit. Tune the busiest databases, or scale the pool.' AS detail, CAST(NULL AS nvarchar(50)) AS fix_key, CAST(NULL AS nvarchar(128)) AS p_database,
                     CAST(NULL AS nvarchar(20)) AS k1, CAST(NULL AS nvarchar(128)) AS v1, CAST(NULL AS nvarchar(20)) AS k2, CAST(NULL AS nvarchar(128)) AS v2
              FROM sys.elastic_pool_resource_stats p
              CROSS APPLY (VALUES (N'CPU', p.avg_cpu_percent), (N'data IO', p.avg_data_io_percent), (N'log IO', p.avg_log_write_percent), (N'storage', p.avg_storage_percent),
                                  (N'workers', p.max_worker_percent), (N'sessions', p.max_session_percent)) m(what, pct)
              WHERE p.end_time = (SELECT MAX(x.end_time) FROM sys.elastic_pool_resource_stats x WHERE x.elastic_pool_name = p.elastic_pool_name)
                AND p.end_time > DATEADD(HOUR, -2, GETUTCDATE()) AND m.pct >= 85
            ) x;
            """),

        ("Database size limits", """
            WITH r AS (__AZLATEST__)
            SELECT CASE WHEN u.used_pct >= 95 THEN 3 ELSE 2 END AS severity, N'Capacity' AS area, r.database_name + N' is ' + CAST(CAST(u.used_pct AS int) AS nvarchar(10)) + N'% of its size limit' AS title,
                   N'Raise the maximum size, scale the database, or archive old data before writes start to fail.' AS detail, CAST(N'az_max_size' AS nvarchar(50)) AS fix_key, CAST(r.database_name AS nvarchar(128)) AS p_database,
                   CAST(N'size_gb' AS nvarchar(20)) AS k1, CAST(CEILING(r.storage_in_megabytes * 1.5 / 1024.0) AS nvarchar(128)) AS v1, CAST(NULL AS nvarchar(20)) AS k2, CAST(NULL AS nvarchar(128)) AS v2
            FROM r CROSS APPLY (SELECT CAST(DATABASEPROPERTYEX(r.database_name, 'MaxSizeInBytes') AS bigint) AS mx) m
            CROSS APPLY (SELECT 100.0 * r.storage_in_megabytes * 1048576.0 / NULLIF(m.mx, 0) AS used_pct) u
            WHERE m.mx > 0 AND u.used_pct >= 85;
            """),

        ("Hot databases (24 h)", """
            SELECT CASE WHEN a.cpu_avg >= 90 THEN 3 ELSE 2 END AS severity, N'Capacity' AS area, a.database_name + N' averaged ' + CAST(CAST(a.cpu_avg AS int) AS nvarchar(10)) + N'% CPU over 24 hours' AS title,
                   N'Tune its top queries (AI tuning, Performance Advisor) or move it to a larger objective or pool.' AS detail, CAST(NULL AS nvarchar(50)) AS fix_key, CAST(a.database_name AS nvarchar(128)) AS p_database,
                   CAST(NULL AS nvarchar(20)) AS k1, CAST(NULL AS nvarchar(128)) AS v1, CAST(NULL AS nvarchar(20)) AS k2, CAST(NULL AS nvarchar(128)) AS v2
            FROM (SELECT database_name, AVG(avg_cpu_percent) AS cpu_avg FROM sys.resource_stats WHERE end_time > DATEADD(HOUR, -24, GETUTCDATE()) GROUP BY database_name) a
            WHERE a.cpu_avg >= 70;
            """),

        ("Failed connections (24 h)", """
            SELECT CASE WHEN c.failed >= 0.2 * NULLIF(c.ok + c.failed, 0) THEN 3 ELSE 2 END AS severity, N'Connections' AS area,
                   c.database_name + N': ' + CAST(c.failed AS nvarchar(20)) + N' failed connections in 24 hours' AS title,
                   N'Check the firewall, the application''s credentials, and whether the database is throttling (see the Azure tab, Connections and failures).' AS detail, CAST(NULL AS nvarchar(50)) AS fix_key, CAST(c.database_name AS nvarchar(128)) AS p_database,
                   CAST(NULL AS nvarchar(20)) AS k1, CAST(NULL AS nvarchar(128)) AS v1, CAST(NULL AS nvarchar(20)) AS k2, CAST(NULL AS nvarchar(128)) AS v2
            FROM (SELECT database_name, SUM(success_count) AS ok, SUM(total_failure_count) AS failed FROM sys.database_connection_stats WHERE end_time > DATEADD(HOUR, -24, GETUTCDATE()) GROUP BY database_name) c
            WHERE c.failed >= 50 AND c.failed >= 0.05 * NULLIF(c.ok + c.failed, 0);
            """),

        ("Database states", """
            SELECT 3 AS severity, N'Availability' AS area, d.name COLLATE DATABASE_DEFAULT + N' is ' + d.state_desc COLLATE DATABASE_DEFAULT AS title, N'A database that is not ONLINE cannot serve queries.' AS detail, CAST(NULL AS nvarchar(50)) AS fix_key,
                   CAST(NULL AS nvarchar(128)) AS p_database, CAST(NULL AS nvarchar(20)) AS k1, CAST(NULL AS nvarchar(128)) AS v1, CAST(NULL AS nvarchar(20)) AS k2, CAST(NULL AS nvarchar(128)) AS v2
            FROM sys.databases d WHERE d.name <> N'master' AND d.state_desc <> N'ONLINE';
            """),
    };

    /// <summary>
    /// Catalog <c>name</c> columns and <c>*_desc</c> columns come in different collations (and neither has to match the database's), so concatenating them or
    /// UNIONing them fails with "Cannot resolve collation conflict". Pinning every such column to the current database's collation removes the problem on any server.
    /// </summary>
    /// <summary>The text that actually runs: shared fragments filled in and collations pinned.</summary>
    internal static string Prepare(string sql, Alerts.AlertThresholds? t = null)
    {
        // the backup cadence from Monitor & AI settings (numbers only, so they cannot change the SQL)
        var full = t?.FullBackupDays ?? 7; var max = t?.BackupMaxHours ?? 26;
        sql = sql.Replace("__FULLDAYS__", full.ToString(CultureInfo.InvariantCulture)).Replace("__FULLHOURS__", ((int)BackupCadence.FullLimit(full).TotalHours).ToString(CultureInfo.InvariantCulture))
                 .Replace("__MAXHOURS__", max.ToString(CultureInfo.InvariantCulture));
        return PrepareCore(sql);
    }

    private static string PrepareCore(string sql) =>
        PinCollation(sql.Replace("__AZLATEST__", MonitorQueries.AzureLatest.Replace("__IGNORE__", MonitorQueries.IgnoreTable(null))));

    internal static string PinCollation(string sql) =>
        System.Text.RegularExpressions.Regex.Replace(sql, @"\b(d|mf)\.(name|page_verify_option_desc|state_desc|recovery_model_desc|log_reuse_wait_desc)\b(?! COLLATE)", "$0 COLLATE DATABASE_DEFAULT");

    public async Task<HealthReport> RunAsync(MonitorTarget t, string? database, CancellationToken ct)
    {
        var platform = await _monitor.DetectPlatformAsync(t, ct);
        var report = new HealthReport { Platform = platform.Label() };
        var azure = platform == SqlPlatform.AzureDb;
        var onMaster = string.IsNullOrWhiteSpace(database) || database.Equals("master", StringComparison.OrdinalIgnoreCase);

        // Azure SQL: the per-database checks need a real database; the server checks (firewall, pools, limits, connections) run in master.
        if (azure)
        {
            await RunChecksAsync(report, AzureServerChecks, () => _targets.OpenAsync(t, "master", ct), ct, "Server");
            if (onMaster) { report.Skipped.Add("Per-database checks: pick a database to run them (this connection points at master)."); return Finish(report); }
        }
        var checks = azure ? AzureChecks : ServerChecks;
        Alerts.AlertThresholds? thresholds = null;
        if (_alerts is not null) { try { thresholds = await _alerts.GetAsync(ct); } catch (Exception ex) when (ex is not OperationCanceledException) { thresholds = null; } }
        await RunChecksAsync(report, checks, () => _targets.OpenAsync(t, azure ? database : null, ct), ct, null, thresholds);
        return Finish(report);
    }

    private static HealthReport Finish(HealthReport report)
    {
        report.Findings = report.Findings.OrderByDescending(f => f.Severity).ThenBy(f => f.Area).ThenBy(f => f.Title).ToList();
        return report;
    }

    private static async Task RunChecksAsync(HealthReport report, (string Name, string Sql)[] checks, Func<Task<Microsoft.Data.SqlClient.SqlConnection>> open, CancellationToken ct, string? scope, Alerts.AlertThresholds? thresholds = null)
    {
        Microsoft.Data.SqlClient.SqlConnection conn;
        try { conn = await open(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { report.Skipped.Add($"{scope ?? "Database"} checks: {MonitorService.FriendlyError(ex)}"); return; }
        await using var _ = conn;
        foreach (var (name, sql0) in checks)
        {
            var sql = Prepare(sql0, thresholds);
            try
            {
                var sets = await SqlRunner.RunAsync(conn, sql, null, 60, 500, ct);
                report.ChecksRun++;
                foreach (var row in sets.FirstOrDefault()?.Rows ?? new()) report.Findings.Add(ToFinding(row));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                report.Skipped.Add($"{name}: {MonitorService.FriendlyError(ex)}");
            }
        }
    }

    public static HealthFinding ToFinding(object?[] r)
    {
        static string? S(object? v) => v is null ? null : Convert.ToString(v, CultureInfo.InvariantCulture);
        var f = new HealthFinding { Severity = Convert.ToInt32(r[0], CultureInfo.InvariantCulture), Area = S(r[1]) ?? "", Title = S(r[2]) ?? "", Detail = S(r[3]), FixKey = S(r[4]) };
        if (S(r[5]) is { } db) f.FixParams["database"] = db;
        if (S(r[6]) is { } k1) f.FixParams[k1] = S(r[7]);
        if (S(r[8]) is { } k2) f.FixParams[k2] = S(r[9]);
        if (f.FixKey is null) f.FixParams.Clear();
        return f;
    }
}
