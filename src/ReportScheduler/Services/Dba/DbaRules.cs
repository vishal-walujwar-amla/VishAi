using System.Text.Json;

namespace ReportScheduler.Services.Dba;

/// <summary>
/// The recommendation contract: everything a DBA needs to judge a finding without re-deriving it. Observed values are facts the collector measured;
/// <see cref="Inference"/> is reasoning on top of them and is kept separate on purpose. Scripts are for review only: this product never runs them.
/// </summary>
public sealed class RecommendationDetail
{
    public string RuleId { get; set; } = "";
    public int RuleVersion { get; set; } = RuleIds.Version;
    public string Title { get; set; } = "";
    public string AffectedObject { get; set; } = "";
    public string Severity { get; set; } = "";
    /// <summary>High | Medium | Low</summary>
    public string Confidence { get; set; } = "High";
    public Dictionary<string, string> Observed { get; set; } = new();
    public string ObservationWindow { get; set; } = "";
    public string Source { get; set; } = "";
    /// <summary>Full | Partial: whether the evidence covers everything it should.</summary>
    public string Completeness { get; set; } = "Full";
    public string? PolicyDeviation { get; set; }
    public string Impact { get; set; } = "";
    public List<string> Evidence { get; set; } = new();
    public List<string> Inference { get; set; } = new();
    public string Action { get; set; } = "";
    public List<string> Alternatives { get; set; } = new();
    /// <summary>Qualitative on purpose: no promised percentages.</summary>
    public string ExpectedBenefit { get; set; } = "";
    public List<string> Risks { get; set; } = new();
    public List<string> Prerequisites { get; set; } = new();
    public string RequiredPermissions { get; set; } = "";
    public string Applicability { get; set; } = "";
    public string Validation { get; set; } = "";
    public string Rollback { get; set; } = "";
    public string? ReviewScript { get; set; }
    public string ReferenceUrl { get; set; } = "";

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = false });
    public static RecommendationDetail? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<RecommendationDetail>(json); } catch (JsonException) { return null; }
    }
}

public sealed record RuleInfo(
    string Id, string Name, string Category, string DefaultSeverity, string Applicability, string Description, string Impact, string Action, string[] Alternatives,
    string ExpectedBenefit, string[] Risks, string[] Prerequisites, string Permissions, string Validation, string Rollback, string DocUrl);

/// <summary>The rule catalog: one entry per rule id. Docs and the finding detail are generated from it, so they cannot drift apart.</summary>
public static class DbaRuleCatalog
{
    private const string Ms = "https://learn.microsoft.com/sql/";
    private const string HostedOrMi = "SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server).";
    private const string AzureScope = "Azure SQL Database (single, pooled, Hyperscale) and Azure SQL Managed Instance.";
    private const string OnPremOnly = "SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance.";
    private static readonly string[] NoRisk = { "None: this is a read-only check." };

    public static readonly IReadOnlyList<RuleInfo> All = new List<RuleInfo>
    {
        new(RuleIds.Availability, "Server not reachable", "Availability", "Critical", "All platforms.",
            "The connection could not be opened for the configured number of consecutive checks.",
            "Nothing on this server can be monitored, and applications may be unable to connect.",
            "Check that the server is running, that the network path and firewall allow the connection, and that the login is valid. On Azure SQL, check the server firewall and that the database is not paused.",
            new[] { "If the server is intentionally down, create a maintenance window so this does not alert." },
            "Monitoring resumes automatically once the server answers.", NoRisk, new[] { "Network access from the monitoring host to the server." }, "CONNECT on the server/database.",
            "The next availability check succeeds and the finding clears after the configured number of clear checks.", "Not applicable.", Ms + "database-engine/configure-windows/troubleshoot-connecting-to-the-sql-server-database-engine"),
        new(RuleIds.CollectorFailed, "Collector failing or stale", "Monitoring health", "Warning", "All platforms.",
            "A collector has failed repeatedly or has not completed successfully within its expected interval. The data it feeds is no longer current, so related checks are Unknown or Stale rather than Healthy.",
            "Problems the collector would detect (missed backups, full disks) may go unnoticed while it is not running.",
            "Read the error on the collector run, fix its cause (permission, timeout, network), and confirm the next run succeeds.",
            new[] { "Disable monitoring for this connection if it is being retired." }, "Current data and a clear status again.", NoRisk, new[] { "Access to the monitored server." }, "As listed on the capability matrix.",
            "A successful collector run is recorded.", "Not applicable.", Ms + "relational-databases/system-dynamic-management-views/system-dynamic-management-views"),
        new(RuleIds.NoWorker, "No collector is serving this connection", "Monitoring health", "Warning", "All platforms.",
            "Monitoring is on for the connection, but no collector worker that serves its pool has reported for the configured time. Nothing is being collected for it, so its other checks will go stale.",
            "Problems on this server (missed backups, full disks, blocking) will not be noticed until a worker serves the pool again.",
            "Start a collector worker for the pool (the same app with Dba:Pools set, or the VishAi.Collector process), or move the connection to a pool that has one.",
            new[] { "Switch monitoring off for this connection if it is being retired." }, "Collection resumes and the other checks become current.", NoRisk, new[] { "A host that can reach the server." }, "None for the check.",
            "A worker for the pool reports again (see Collectors).", "Not applicable.", Ms + "relational-databases/system-dynamic-management-views/system-dynamic-management-views"),
        new(RuleIds.PermissionMissing, "Monitoring permission missing", "Monitoring health", "Warning", "All platforms.",
            "The monitoring login lacks a permission a collector needs, so that check cannot run. The affected area is shown as PermissionMissing, never Healthy.",
            "The areas that depend on the permission (for example backup history or disk space) are not being checked.",
            "Grant the minimum permission shown in the remediation script, then run discovery again. Scripts are provided for review; this product does not run them.",
            new[] { "Leave the check unavailable and accept the gap, recorded as a suppression with a reason." }, "The check can run and its findings become meaningful.",
            new[] { "Granting more access than needed widens what the monitoring login can see; use the least-privilege scripts supplied." }, new[] { "A DBA who can grant permissions on the target." },
            "The permission named on the capability matrix.", "The capability matrix shows Supported after the next discovery run.", "REVOKE the grant that was added (see the script's rollback section).", Ms + "t-sql/statements/grant-server-permissions-transact-sql"),

        new(RuleIds.BackupFull, "Full backup missed", "Backup", "Critical", OnPremOnly,
            "The scheduled full backup has no completed backup after its alert deadline (scheduled start, plus the maximum duration, plus the grace period).",
            "The recovery baseline is older than the policy allows. Differential and log backups depend on a recent full backup.",
            "Find out why the backup job did not complete (job history, disk space, permissions, a blocking operation) and take a full backup once the cause is fixed.",
            new[] { "If the schedule changed on purpose, update the backup policy so the expectation matches reality." }, "A current recovery baseline.",
            new[] { "A full backup uses I/O and CPU; run it in a quiet period if the scheduled one was missed." }, new[] { "Access to SQL Server Agent job history." },
            "Read access to msdb backup history.", "A completed full backup appears in msdb and the next evaluation shows the occurrence as Completed.", "Not applicable: a backup does not change the database.", Ms + "relational-databases/backup-restore/back-up-and-restore-of-sql-server-databases"),
        new(RuleIds.BackupDiff, "Differential backup missed", "Backup", "Warning", OnPremOnly,
            "A scheduled differential backup has no completed backup after its alert deadline.",
            "Restores need more log backups to reach the same point, so recovery takes longer. Recovery is still possible from the full backup and log chain.",
            "Check the differential job and its last error. Confirm a valid full backup exists to act as the base.",
            new[] { "If differentials are no longer wanted, disable the differential rule for this scope in the policy." }, "Shorter restore time.",
            new[] { "None for the check; a differential backup is a normal read operation." }, new[] { "A valid full backup base." }, "Read access to msdb backup history.",
            "A completed differential appears and the occurrence shows as Completed.", "Not applicable.", Ms + "relational-databases/backup-restore/differential-backups-sql-server"),
        new(RuleIds.BackupLog, "Log backup missed", "Backup", "Critical", OnPremOnly + " Databases in SIMPLE recovery are never checked for log backups.",
            "A scheduled transaction log backup has no completed backup after its alert deadline.",
            "The recovery point objective is exceeded, and the transaction log cannot be truncated, so it can grow and fill the disk.",
            "Check the log backup job and fix the cause. Check log growth and disk space while backups are not running.",
            new[] { "If the database should not need point-in-time recovery, switch it to SIMPLE recovery deliberately and record that in the policy." }, "Point-in-time recovery restored, and the log can be reused.",
            new[] { "A long gap can mean a large first log backup." }, new[] { "FULL or BULK_LOGGED recovery model." }, "Read access to msdb backup history.",
            "The next log backup completes and the occurrence shows as Completed.", "Not applicable.", Ms + "relational-databases/backup-restore/transaction-log-backups-sql-server"),
        new(RuleIds.BackupFreshness, "Latest backup older than policy", "Backup", "Critical", OnPremOnly + " Azure SQL Database: the newest automated backup Azure lists (log older than 1 h, full older than 8 days).",
            "Independent of the schedule's anchor times: the most recent usable backup of this type is older than the interval plus the grace period.",
            "The recovery point is older than the policy promises. This check also catches a schedule that does not match the policy's anchors.",
            "Check whether the backup job runs at all, and whether the policy's schedule matches the real one.", new[] { "Adjust the policy to the real schedule." }, "A recovery point within policy.", NoRisk,
            new[] { "Backup history readable." }, "Read access to msdb backup history.", "A newer backup appears.", "Not applicable.", Ms + "relational-databases/system-tables/backupset-transact-sql"),
        new(RuleIds.BackupNever, "No full backup on record", "Backup", "Critical", OnPremOnly,
            "No usable full backup of the database exists in the collected history and the onboarding grace has passed.",
            "The database cannot be restored from backup.", "Take a full backup now and put the database under the backup schedule.", new[] { "Exclude the database if it is disposable, recording why." },
            "A restorable database.", new[] { "A full backup uses I/O; run it at a quiet time if the database is large." }, new[] { "Free space on the backup target." }, "Read access to msdb backup history.",
            "A completed full backup appears in the history.", "Not applicable.", Ms + "relational-databases/backup-restore/back-up-and-restore-of-sql-server-databases"),
        new(RuleIds.BackupRecoveryModel, "FULL recovery expected but database is SIMPLE", "Backup", "Critical", OnPremOnly,
            "The database is in SIMPLE recovery although the policy requires FULL, or it had log backups recently and now has none possible.",
            "Point-in-time recovery is not available, and data since the last full or differential backup would be lost in a failure. No log-backup alert is raised for this database because this is the cause.",
            "Decide whether the change was intended. If not, switch back to FULL recovery and take a full backup to start the log chain again.",
            new[] { "If SIMPLE is intended, record it in the policy (expected recovery model Any) for this database." }, "Point-in-time recovery again.",
            new[] { "The log grows until log backups run; make sure log backups are scheduled before switching." }, new[] { "A log backup schedule." }, "ALTER DATABASE (a change; reviewed script only).",
            "The database shows FULL and the next log backup completes.", "Switch back with ALTER DATABASE ... SET RECOVERY SIMPLE.", Ms + "relational-databases/backup-restore/recovery-models-sql-server"),
        new(RuleIds.BackupUnexpectedFull, "Full backup outside the schedule", "Backup", "Warning", OnPremOnly,
            "A full backup that is not copy-only ran outside the scheduled window.",
            "A full backup that is not copy-only becomes the new differential base. If it was stored somewhere the restore process does not know about, later differentials cannot be restored without it.",
            "Find out who or what took the backup. For one-off backups use COPY_ONLY so the differential base is not changed.",
            new[] { "Accept it if the backup is part of the restore plan." }, "A differential chain that can always be restored.", new[] { "None for the check." }, new[] { "Know the owner of the ad-hoc backup." },
            "Read access to msdb backup history.", "Future ad-hoc backups use COPY_ONLY or are not seen.", "Not applicable.", Ms + "relational-databases/backup-restore/copy-only-backups-sql-server"),
        new(RuleIds.BackupDiffBase, "Differential backup has no valid full base", "Backup", "Warning", OnPremOnly,
            "The latest differential backup is based on a full backup that is not in the recorded history, or was copy-only.",
            "Restoring from that differential needs a full backup that may no longer exist.", "Take a new full backup (not copy-only) so the next differentials have a base on record.",
            new[] { "Check whether msdb history was cleaned up and the full backup still exists on the backup target." }, "A restorable differential chain.", NoRisk, new[] { "Backup history readable." },
            "Read access to msdb backup history.", "A differential after the new full backup shows a valid base.", "Not applicable.", Ms + "relational-databases/backup-restore/differential-backups-sql-server"),
        new(RuleIds.BackupLogChain, "Log backup chain broken or forked", "Backup", "Critical", OnPremOnly,
            "There is a gap in the log sequence numbers between consecutive log backups, or the recovery fork changed.",
            "Point-in-time restore across the break is not possible until a new full or differential backup restarts the chain.", "Take a full or differential backup to restart the chain, and find out what removed or skipped a log backup.",
            new[] { "If a restore or point-in-time recovery caused the fork, this is expected: take a new full backup." }, "An unbroken restore path.", new[] { "None for the check." }, new[] { "Backup history readable." },
            "Read access to msdb backup history.", "A full or differential backup completes after the break and the next log backup follows it.", "Not applicable.", Ms + "relational-databases/backup-restore/restore-and-recovery-overview-sql-server"),
        new(RuleIds.BackupHistoryIncomplete, "Backup status cannot be determined", "Backup", "Info", OnPremOnly + " Azure SQL Database: no automated backup is listed for the database.",
            "Backup history does not reach back far enough (msdb may have been cleaned up), could not be read completely, or the database is in an availability group and this replica is not the preferred backup replica.",
            "No conclusion is drawn: this is Unknown, not a failure and not healthy.", "For availability groups, check the preferred backup replica and monitor the replica where backups run. For purged history, keep msdb history for at least as long as the look-back window.",
            new[] { "Monitor the primary or preferred replica as well." }, "A definite answer.", NoRisk, new[] { "Monitor the replica that takes the backups." }, "Read access to msdb.", "The status becomes definite on the next evaluation.", "Not applicable.",
            Ms + "database-engine/availability-groups/windows/active-secondaries-backup-on-secondary-replicas-always-on-availability-groups"),
        new(RuleIds.BackupRunningOverrun, "Backup running longer than expected", "Backup", "Warning", OnPremOnly,
            "A backup is still running after the policy's maximum duration. A running backup is not counted as completed.",
            "If it never finishes, the occurrence will be missed; a slow backup can also affect workload I/O.", "Check progress, I/O on the source and target, and blocking.", new[] { "Raise the maximum duration in the policy if the backup is legitimately slower now." },
            "A backup that finishes within its window.", NoRisk, new[] { "Access to the instance to inspect the running request." }, "VIEW SERVER STATE to see running requests.", "The backup completes.", "Not applicable.", Ms + "t-sql/statements/backup-transact-sql"),
        new(RuleIds.BackupGap, "Missed backups in the last 24 hours", "Backup", "Warning", OnPremOnly,
            "Earlier expected backups were missed, even though later ones may have succeeded. The gap stays on record.",
            "The recovery points inside the gap are not available.", "Find out why the backups were missed and confirm the schedule is healthy now.", new[] { "Acknowledge the incident once the cause is known." }, "A complete history of recovery points.", NoRisk,
            new[] { "Backup history readable." }, "Read access to msdb backup history.", "The gap leaves the last-24-hour window.", "Not applicable.", Ms + "relational-databases/backup-restore/back-up-and-restore-of-sql-server-databases"),

        new(RuleIds.DiskUtilization, "Volume usage high", "Disk", "Warning", OnPremOnly + " Azure SQL Database: data space against the database's maximum size (percentages only).",
            "The used percentage of a volume that holds database files is above a threshold (Warning above 70%, Critical above 85%, Emergency above 95% by default).",
            "A full volume stops database growth and can stop log backups, taking databases offline for writes.",
            "Find what is using the space (data, log, tempdb, backups) and free or add space. Do not shrink data files as a routine fix.", new[] { "Move files to another volume.", "Archive or purge data." },
            "Headroom before the volume fills.", new[] { "Moving files needs downtime for the affected databases." }, new[] { "A plan for the extra capacity." }, "VIEW SERVER STATE (disk volume statistics).",
            "The used percentage falls below the clear margin under the threshold.", "Not applicable for the check.", Ms + "relational-databases/system-dynamic-management-views/sys-dm-os-volume-stats-transact-sql"),
        new(RuleIds.DiskFreeSpace, "Volume free space low", "Disk", "Warning", OnPremOnly,
            "The absolute free space on a volume is below a threshold. A percentage can hide how little is left on a large volume.",
            "Same as for high usage: writes fail when the volume is full.", "Free or add space.", new[] { "Move files.", "Archive data." }, "Headroom.", new[] { "As for high usage." }, new[] { "Capacity plan." },
            "VIEW SERVER STATE.", "Free space rises above the threshold.", "Not applicable.", Ms + "relational-databases/system-dynamic-management-views/sys-dm-os-volume-stats-transact-sql"),
        new(RuleIds.DiskForecast, "Volume forecast to fill soon", "Disk", "Warning", OnPremOnly + " Azure SQL Database: growth of data space towards the maximum size.",
            "A linear trend over the collected history predicts the volume will fill within the configured number of days. This is a trend estimate, not a guarantee.",
            "If growth continues, the volume fills and database writes fail.", "Plan capacity or reduce growth before the predicted date.", new[] { "Check whether recent growth was one-off (a load, index rebuild) and not a trend." },
            "Time to act before space runs out.", NoRisk, new[] { "At least the configured hours of history." }, "VIEW SERVER STATE.", "The trend flattens or space is added.", "Not applicable.", Ms + "relational-databases/databases/add-data-or-log-files-to-a-database"),
        new(RuleIds.DiskCoverage, "Disk coverage incomplete", "Disk", "Info", OnPremOnly,
            "Disk volumes could not be fully observed (for example a volume that holds backups is not visible to SQL Server's volume statistics).",
            "A volume that is not observed cannot raise a disk alert.", "Monitor those volumes with an OS-level agent, or confirm they are not needed.", new[] { "Accept the gap." }, "Full coverage.", NoRisk, Array.Empty<string>(), "VIEW SERVER STATE.",
            "Volumes appear in the volume list.", "Not applicable.", Ms + "relational-databases/system-dynamic-management-views/sys-dm-os-volume-stats-transact-sql"),

        // ---------------------------------------------------------------- Phase 2: performance alerts
        new(RuleIds.PerfCpu, "SQL Server CPU high", "Performance", "Warning", HostedOrMi,
            "The CPU used by the SQL Server process stayed at or above the threshold (Warning 85%, Critical 95%) for the configured number of samples.",
            "Queries slow down and queue; at the top end the server cannot accept more work.", "Find out what is using CPU: the Queries tab shows the heaviest statements of the last hour. Check for a new release, a missing index, or a runaway query.",
            new[] { "If the load is legitimate and growing, add CPU capacity." }, "Headroom for peaks.", new[] { "Killing a session to free CPU rolls its work back." }, new[] { "Access to the Queries tab or the server." }, "VIEW SERVER STATE.", "CPU falls below the Warning level and stays there.", "Not applicable for the check.", Ms + "relational-databases/performance/monitor-and-tune-for-performance"),
        new(RuleIds.PerfMemoryGrants, "Queries waiting for memory", "Performance", "Warning", HostedOrMi,
            "Memory Grants Pending was above zero in each of the last samples: queries are queued because workspace memory for sorts and hashes is exhausted.",
            "Those queries do not start until memory frees up, so they appear to hang.", "Find the queries asking for very large grants (often missing indexes, bad estimates or a huge sort) and fix them. Check max server memory.",
            new[] { "Resource Governor can cap the grant a single query may take." }, "Queries start promptly again.", new[] { "Raising memory limits starves other consumers." }, new[] { "Query statistics or a live view of requests." }, "VIEW SERVER STATE.", "Memory Grants Pending returns to 0.", "Not applicable for the check.", Ms + "relational-databases/memory-management-architecture-guide"),
        new(RuleIds.PerfPle, "Page life expectancy low", "Performance", "Warning", HostedOrMi,
            "Page life expectancy stayed below a guideline derived from the buffer pool size (300 seconds per 4 GB, at least 300). This is a weak signal on its own.",
            "Data pages are leaving memory quickly, so more reads go to disk.", "Look at what is reading so much data: scans from missing indexes, large reports, or a recent change in workload. Compare with I/O latency before concluding memory is too small.",
            new[] { "Add memory if the working set really does not fit." }, "Fewer physical reads.", new[] { "None for the check." }, new[] { "Performance counters available." }, "VIEW SERVER STATE.", "Page life expectancy recovers above the guideline.", "Not applicable for the check.", Ms + "relational-databases/performance-monitor/sql-server-buffer-manager-object"),
        new(RuleIds.PerfIo, "Disk latency high", "Performance", "Warning", HostedOrMi,
            "Average data-read or log-write latency stayed above the threshold (data read 20/50 ms, log write 10/30 ms) in intervals with enough I/O to mean something.",
            "Every query that touches disk waits; slow log writes slow down every commit.", "Check the storage path (SAN queue, throttling, noisy neighbour), then what is generating the I/O (the Queries tab).",
            new[] { "Move hot files to faster storage." }, "Faster commits and reads.", new[] { "Storage changes need planning and downtime." }, new[] { "Storage team input." }, "VIEW SERVER STATE.", "Latency returns below the Warning level.", "Not applicable for the check.", Ms + "relational-databases/system-dynamic-management-views/sys-dm-io-virtual-file-stats-transact-sql"),
        new(RuleIds.PerfLogFull, "Transaction log nearly full", "Performance", "Warning", HostedOrMi,
            "The transaction log of a database is above 80% (Critical 90%) used. The finding names what the log is waiting for (log_reuse_wait_desc).",
            "A full log stops all writes to the database.", "Fix what holds the log: a missing log backup (LOG_BACKUP), an open transaction (ACTIVE_TRANSACTION), replication or availability group lag. Only then consider growing the log.",
            new[] { "Add log space as a stop-gap while the cause is fixed." }, "Writes continue and the log can be reused.", new[] { "Shrinking the log as a fix just lets it grow again." }, new[] { "Know why the log is not clearing." }, "VIEW SERVER STATE.", "Log used falls and log_reuse_wait_desc is NOTHING.", "Not applicable for the check.", Ms + "relational-databases/logs/the-transaction-log-sql-server"),
        new(RuleIds.PerfTempDb, "tempdb nearly full", "Performance", "Warning", HostedOrMi + " Only judged when every tempdb data file has a size limit.",
            "tempdb data files are above 80% (Critical 90%) of their allowed size.", "Queries that need tempdb space fail when it is exhausted.", "Find the sessions using tempdb (sorts, hash spills, temporary tables, version store) and fix them, or raise the limit.",
            new[] { "Let the files grow without limit and watch the disk instead." }, "Queries that need tempdb keep working.", new[] { "A long open transaction keeps the version store from cleaning up." }, new[] { "Know which sessions use tempdb." }, "VIEW SERVER STATE.", "Used space falls below the Warning level.", "Not applicable for the check.", Ms + "relational-databases/databases/tempdb-database"),
        new(RuleIds.PerfThreadPool, "Out of worker threads", "Performance", "Critical", HostedOrMi,
            "THREADPOOL waits occurred in each of the last samples: the server ran out of worker threads.", "New requests, including logins, wait for a thread. The server can look frozen.", "Usually blocking or a flood of concurrent requests. Find the head blocker first (Blocking tab). Raising max worker threads rarely fixes the cause.",
            new[] { "Connect through the dedicated admin connection to investigate." }, "Requests are served again.", new[] { "Killing the head blocker rolls back its work." }, new[] { "The dedicated administrator connection enabled." }, "VIEW SERVER STATE.", "THREADPOOL waits stop.", "Not applicable for the check.", Ms + "database-engine/configure-windows/configure-the-max-worker-threads-server-configuration-option"),
        new(RuleIds.Blocking, "Sustained blocking", "Blocking", "Warning", HostedOrMi,
            "A head blocker has held others waiting for at least the threshold (Warning 30 s, Critical 120 s) at two snapshots in a row. The chain, wait types and the blocker's normalized statement are on the Blocking tab.",
            "Everything behind the head blocker waits, and worker threads and connections pile up.", "Look at the head blocker: an idle session with an open transaction usually means an application that did not commit. Fix the application; as a last resort kill the session (rolls its work back).",
            new[] { "Use a row-versioning isolation level (READ_COMMITTED_SNAPSHOT) if readers block writers." }, "Waiting sessions proceed.", new[] { "Killing a session rolls back its transaction, which can itself take a long time." }, new[] { "Permission to end a session, if you choose to." }, "VIEW SERVER STATE.", "The chain disappears from the next snapshot.", "Not applicable for the check.", Ms + "relational-databases/sql-server-transaction-locking-and-row-versioning-guide"),
        new(RuleIds.LongTransaction, "Long-open transaction", "Blocking", "Warning", HostedOrMi,
            "A session has had a transaction open for over 30 minutes (Critical 2 hours), even if it is idle.", "It holds locks and stops the transaction log from being reused.", "Ask the owner why it is open. A transaction that is never committed is an application bug.",
            new[] { "Kill the session if it is abandoned (rolls back)." }, "Locks released and the log can clear.", new[] { "Rollback of a large transaction can take as long as it ran." }, new[] { "Know the owner." }, "VIEW SERVER STATE.", "The transaction ends.", "Not applicable for the check.", Ms + "relational-databases/system-dynamic-management-views/sys-dm-tran-active-transactions-transact-sql"),
        new(RuleIds.Deadlocks, "Deadlocks", "Blocking", "Warning", HostedOrMi,
            "Deadlocks were recorded by the system_health Extended Events session at or above the threshold (Warning 3 per hour, Critical 10 per hour). Each is stored once with its sessions, objects and normalized statements.",
            "One of the competing sessions is killed and its work fails.", "Open the Deadlocks tab: the objects and statements involved usually point to inconsistent access order or a missing index. Fix the code or add the index; retry logic in the application hides the symptom.",
            new[] { "Use row versioning so readers do not take part in deadlocks." }, "Fewer failed transactions.", new[] { "Changing access order needs a code change and testing." }, new[] { "The system_health session running." }, "VIEW SERVER STATE.", "The count in the window falls below the threshold.", "Not applicable for the check.", Ms + "relational-databases/sql-server-transaction-locking-and-row-versioning-guide#deadlocks"),
        new(RuleIds.QueryDominant, "One query dominates CPU", "Queries", "Info", HostedOrMi,
            "One query (grouped by query hash) used a large share of all CPU measured in the last hour (default at least 30% and at least 60 s). Measured from deltas of query statistics, with counter resets handled.",
            "Tuning this one query would free a large part of the CPU.", "Open it on the Queries tab. Check its plan for scans, missing indexes and estimate errors. Statement text is normalized: literals are masked.",
            new[] { "If it is a legitimate batch job, move it to a quiet time." }, "A large share of CPU freed.", new[] { "A new index helps this query and costs every write." }, new[] { "Query statistics in the plan cache." }, "VIEW SERVER STATE.", "The query's share falls below the threshold.", "Not applicable for the check.", Ms + "relational-databases/system-dynamic-management-views/sys-dm-exec-query-stats-transact-sql"),

        // ---------------------------------------------------------------- Phase 2: advisories (recommendations, never alerts)
        new(RuleIds.QueryReads, "Query reads many pages per execution", "Queries", "Info", HostedOrMi + " An advisory: it does not alert.",
            "A query that runs often averages a very high number of logical reads per execution (default at least 100,000).", "Large reads usually mean scans that cost CPU and push other data out of memory.", "Look at the plan for scans and consider an index or a more selective predicate.",
            new[] { "Cache or batch the work in the application." }, "Fewer reads and less memory pressure.", new[] { "An index adds write cost." }, new[] { "Access to the plan." }, "VIEW SERVER STATE.", "The average reads per execution drop.", "Not applicable.", Ms + "relational-databases/system-dynamic-management-views/sys-dm-exec-query-stats-transact-sql"),
        new(RuleIds.QuerySlow, "Query is slow per execution", "Queries", "Info", HostedOrMi + " An advisory: it does not alert.",
            "A query that runs often averages several seconds per execution. The finding says whether the time is spent computing or waiting.", "Users wait for it, or it holds locks longer than needed.", "If elapsed time far exceeds CPU time, look for blocking, I/O or memory-grant waits; otherwise tune the plan.",
            new[] { "Run it off-peak." }, "Faster responses.", new[] { "None for the check." }, new[] { "Access to the plan." }, "VIEW SERVER STATE.", "The average elapsed time drops.", "Not applicable.", Ms + "relational-databases/system-dynamic-management-views/sys-dm-exec-query-stats-transact-sql"),
        new(RuleIds.IndexMissing, "Missing index", "Indexes", "Info", HostedOrMi + " An advisory: it does not alert.",
            "The optimizer repeatedly wanted an index that does not exist. Ranked by estimated cost times estimated improvement times uses. Source: the missing-index DMVs (cleared at restart, at most 500 groups).",
            "Queries scan instead of seeking, using more CPU and I/O.", "Review the suggested index against the existing ones on the table; extend an existing index if it already starts with the same columns, then test.",
            new[] { "Rewrite the query or its predicate." }, "Less CPU and I/O for the queries that wanted it.", new[] { "Every index costs writes and space.", "The estimate is a guess, not a measurement." }, new[] { "Know the table's existing indexes." }, "VIEW DATABASE STATE in the database.", "The suggestion disappears once a suitable index exists.", "DROP the index that was created.", Ms + "relational-databases/indexes/tune-nonclustered-missing-index-suggestions"),
        new(RuleIds.IndexUnused, "Index not read", "Indexes", "Info", HostedOrMi + " An advisory: it does not alert. Only offered after the configured observation time (14 days by default).",
            "A non-key index has had no seeks, scans or lookups since the server started, yet takes writes. Counters reset at restart, so rare reports may use it.", "It costs every insert, update and delete, and storage.", "Disable it first (bring it back with a rebuild), watch for a full business cycle, then drop it.",
            new[] { "Keep it if a month-end or year-end process needs it." }, "Less write cost and space.", new[] { "A rarely run report may get slow." }, new[] { "A full business cycle of observation." }, "VIEW DATABASE STATE in the database.", "No report or user complains after the observation period.", "ALTER INDEX ... REBUILD brings a disabled index back.", Ms + "relational-databases/system-dynamic-management-views/sys-dm-db-index-usage-stats-transact-sql"),
        new(RuleIds.IndexDuplicate, "Duplicate or covered index", "Indexes", "Info", HostedOrMi + " An advisory: it does not alert.",
            "Two indexes have the same keys, includes and filter (duplicate), or one is the leading part of another (covered).", "The extra index adds write cost and space for no read benefit.", "Check for index hints that name the redundant index, then disable it.",
            new[] { "Keep both if the narrower one is used for tiny, hot lookups." }, "Less write cost and space.", new[] { "Queries hinting the index by name fail if it is dropped." }, new[] { "Search code for index hints." }, "VIEW DEFINITION in the database.", "The pair no longer appears.", "ALTER INDEX ... REBUILD brings a disabled index back.", Ms + "relational-databases/indexes/reorganize-and-rebuild-indexes"),
        new(RuleIds.IndexFragmentation, "Index fragmented", "Indexes", "Info", HostedOrMi + " An advisory: it does not alert. Off by default because measuring it reads index pages.",
            "A large index has high logical fragmentation. Guidance: reorganize at 10% to 30%, rebuild above 30%. On flash storage it often matters little.", "Range scans read more pages.", "Reorganize or rebuild in a quiet period, or accept it on fast storage.",
            new[] { "Do nothing." }, "Fewer page reads for range scans.", new[] { "Rebuilds use log and tempdb space and can block." }, new[] { "A maintenance window." }, "VIEW DATABASE STATE in the database.", "Fragmentation falls after the operation.", "Not applicable.", Ms + "relational-databases/indexes/reorganize-and-rebuild-indexes"),
        new(RuleIds.StatsStale, "Statistics out of date", "Indexes", "Info", HostedOrMi + " An advisory: it does not alert.",
            "Many rows changed since statistics were last updated and they are old. Automatic update normally handles this when a query needs them.", "The optimizer may choose a poor plan.", "Update the statistics (default sampling is usually enough), or enable automatic update.",
            new[] { "Use a maintenance solution that updates only modified statistics." }, "Better row estimates and plans.", new[] { "Plans using the statistics recompile and may change." }, new[] { "A quiet period for large tables." }, "VIEW DATABASE STATE in the database.", "Modification counter resets and last-updated is recent.", "Not applicable.", Ms + "relational-databases/statistics/statistics"),
        new(RuleIds.ConfigMemory, "Max server memory not set", "Configuration", "Warning", "SQL Server on-premises and on an Azure VM (not Managed Instance). An advisory: it does not alert.",
            "Max server memory is at its default (unlimited) so SQL Server can take all memory and starve the operating system. A common starting point is shown.", "The operating system pages and the server becomes slow or unstable under memory pressure.", "Set max server memory leaving room for the OS and other services. The suggested value is a guideline.",
            new[] { "Leave it unlimited only on a dedicated server with nothing else running." }, "A stable operating system and predictable memory.", new[] { "Too low a value limits the buffer pool." }, new[] { "Know what else runs on the machine." }, "ALTER SETTINGS (a change; script for review only).", "The configuration shows the new value.", "Set it back to 2147483647.", Ms + "database-engine/configure-windows/server-memory-server-configuration-options"),
        new(RuleIds.ConfigMaxDop, "Max degree of parallelism is 0", "Configuration", "Info", HostedOrMi + " An advisory: it does not alert.",
            "MAXDOP is 0 on a machine with more than 8 logical processors. Microsoft recommends no more than 8 and no more than one NUMA node's processors.", "One query can occupy every processor.", "Set MAXDOP to the suggested value, or set it per database.",
            new[] { "Use a database-scoped MAXDOP." }, "More even sharing of processors.", new[] { "Very large scans may take longer." }, new[] { "Know the workload." }, "ALTER SETTINGS (script for review only).", "The configuration shows the new value.", "Set it back to 0.", Ms + "database-engine/configure-windows/configure-the-max-degree-of-parallelism-server-configuration-option"),
        new(RuleIds.ConfigCostThreshold, "Cost threshold at default", "Configuration", "Info", HostedOrMi + " An advisory: it does not alert.",
            "Cost threshold for parallelism is still 5, so even small queries get parallel plans. Many administrators start at 25-50 and measure.", "Needless parallelism wastes CPU on small queries.", "Test a higher value and compare CPU and response time.",
            new[] { "Leave it if CPU is low and queries are fast." }, "Less wasted parallelism.", new[] { "Queries that benefited at a low cost may slow." }, new[] { "A way to measure before and after." }, "ALTER SETTINGS (script for review only).", "The configuration shows the new value.", "Set it back to 5.", Ms + "database-engine/configure-windows/configure-the-cost-threshold-for-parallelism-server-configuration-option"),
        new(RuleIds.ConfigDatabase, "Risky database option", "Configuration", "Info", HostedOrMi + " An advisory: it does not alert.",
            "A database has an option that is rarely wanted (AUTO_SHRINK, AUTO_CLOSE), a weaker page-verify setting than CHECKSUM, automatic statistics switched off, or an old compatibility level.", "Depending on the option: wasted I/O, undetected corruption, or poor plans.", "Apply the suggested ALTER DATABASE after review. Raising the compatibility level changes plans, so test first.",
            new[] { "Leave it if the setting is deliberate and documented." }, "Safer and faster defaults.", new[] { "Compatibility changes can change query plans." }, new[] { "A test of the application." }, "ALTER ANY DATABASE (script for review only).", "The option shows the new value.", "The roll-back statement in the script.", Ms + "t-sql/statements/alter-database-transact-sql-set-options"),

        // ---------------------------------------------------------------- Phase 3: Azure resource limits and baselines
        new(RuleIds.AzureCpu, "Azure CPU at its limit", "Azure", "Warning", AzureScope,
            "A database, elastic pool or managed instance used at least 80% (Critical 95%) of its CPU limit for 15 minutes (three five-minute readings). Source: Azure's own resource statistics.",
            "At the limit the service throttles queries: they slow down or time out.", "Find the heaviest queries (Query Performance Insight or Query Store) and tune them, or scale up the service objective for the busy period.",
            new[] { "Scale up or move the database to an elastic pool with headroom.", "Spread the workload over time." }, "Headroom so queries run unthrottled.", new[] { "Scaling changes cost and can briefly drop connections." }, new[] { "Permission to read sys.resource_stats in master (server admin or dbmanager)." }, "Read access to the resource statistics views.", "Readings fall below the Warning level.", "Scale back to the previous service objective.", Ms + "azure-sql/database/resource-limits-logical-server"),
        new(RuleIds.AzureIo, "Azure data I/O at its limit", "Azure", "Warning", AzureScope, "Data I/O used at least 80% (Critical 95%) of the service tier's limit for 15 minutes.", "At the limit reads and writes are throttled.", "Look for scans and large writes in the heaviest queries; add indexes or batch writes; scale to a tier with more I/O.",
            new[] { "Scale up the service objective." }, "Reads and writes stop being throttled.", new[] { "Scaling changes cost." }, new[] { "Access to the resource statistics." }, "Read access to the resource statistics views.", "Readings fall below the Warning level.", "Scale back.", Ms + "azure-sql/database/resource-limits-logical-server"),
        new(RuleIds.AzureLog, "Azure log write at its limit", "Azure", "Warning", AzureScope, "Log write throughput used at least 80% (Critical 95%) of the limit for 15 minutes.", "At the limit commits are throttled (waits such as LOG_RATE_GOVERNOR).", "Reduce log volume: batch large modifications, avoid index rebuilds in peak time, or scale to a tier with a higher log rate.",
            new[] { "Scale up." }, "Faster commits.", new[] { "Scaling changes cost." }, new[] { "Access to the resource statistics." }, "Read access to the resource statistics views.", "Readings fall below the Warning level.", "Scale back.", Ms + "azure-sql/database/resource-limits-logical-server"),
        new(RuleIds.AzureWorkers, "Azure worker threads near the limit", "Azure", "Warning", AzureScope, "Worker thread use reached at least 60% (Critical 80%) of the limit for 15 minutes.", "At 100% new requests fail with resource errors.", "Find blocking and long-running requests first: workers pile up behind a blocker. Then consider a higher tier.",
            new[] { "Scale up." }, "Requests are accepted again.", new[] { "None for the check." }, new[] { "Access to blocking information (see the blocking views in the database)." }, "Read access to the resource statistics views.", "Readings fall below the Warning level.", "Not applicable.", Ms + "azure-sql/database/resource-limits-logical-server"),
        new(RuleIds.AzureSessions, "Azure sessions near the limit", "Azure", "Warning", AzureScope, "Concurrent sessions reached at least 60% (Critical 80%) of the limit for 15 minutes.", "At 100% new connections are refused.", "Check for connection leaks and missing connection pooling in applications; then consider a higher tier.",
            new[] { "Scale up." }, "New connections are accepted.", new[] { "None for the check." }, new[] { "Know which applications connect." }, "Read access to the resource statistics views.", "Readings fall below the Warning level.", "Not applicable.", Ms + "azure-sql/database/resource-limits-logical-server"),
        new(RuleIds.AzureStorage, "Azure storage near its maximum size", "Azure", "Warning", AzureScope, "Data uses at least 85% (Critical 95%) of the maximum size of the database, or of the pool's or instance's storage.", "At the maximum, writes fail until the limit is raised or data is removed.", "Raise the maximum size, remove data, or move to a tier with more storage. Plan before it fills: storage can be raised online in most tiers.",
            new[] { "Archive or purge data.", "Move the database to a bigger pool." }, "Writes keep working.", new[] { "A larger size can change cost." }, new[] { "A capacity decision." }, "Read access to the resource statistics views.", "Used percent falls below the Warning level.", "Lower the maximum size again (only possible if data fits).", Ms + "azure-sql/database/resource-limits-logical-server"),
        new(RuleIds.BaselineDeviation, "Unusual for this time", "Baselines", "Info", HostedOrMi + " Also Azure SQL once its resource statistics have history. Info by default: it never pages anyone unless the policy raises it.",
            "A metric (CPU, batch requests, connections) is well above, or for batch requests far below, what it was at the same time of day or week in the past. Needs at least three days of history.", "Often the first sign that something changed: a runaway query, a release, a stuck application.",
            "Compare with what changed: a deployment, a new report, a job that moved. Unusual is not the same as wrong, so check before acting.", new[] { "Raise the baseline factor in the policy if this slot is naturally variable." }, "An early warning that is specific to this server.", new[] { "None for the check." }, new[] { "Several days of history." }, "None beyond the monitoring access.", "The metric returns to its usual range.", "Not applicable.", Ms + "relational-databases/performance/monitor-and-tune-for-performance"),
    };

    /// <summary>The rule catalog as a document (docs/dba/RULE-CATALOG.md). A test keeps the file in step with the code.</summary>
    public static string ToMarkdown()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("# DBA rule catalog\n\nGenerated from the code (`DbaRuleCatalog`); do not edit by hand. Rules are deterministic: no model or network call decides whether something is wrong. Rule ids are stable; the version changes whenever a rule's logic does (current version: ").Append(RuleIds.Version).Append(").\n");
        foreach (var g in All.GroupBy(r => r.Category))
        {
            sb.Append("\n## ").Append(g.Key).Append('\n');
            foreach (var r in g)
            {
                sb.Append("\n### ").Append(r.Id).Append(" - ").Append(r.Name).Append("\n\n");
                sb.Append("- **Default severity:** ").Append(r.DefaultSeverity).Append("\n- **Applies to:** ").Append(r.Applicability).Append("\n- **What it checks:** ").Append(r.Description).Append("\n- **Impact:** ").Append(r.Impact).Append('\n');
                sb.Append("- **Suggested action:** ").Append(r.Action).Append('\n');
                if (r.Alternatives.Length > 0) sb.Append("- **Alternatives:** ").Append(string.Join(" ", r.Alternatives)).Append('\n');
                sb.Append("- **Expected benefit:** ").Append(r.ExpectedBenefit).Append("\n- **Risks:** ").Append(string.Join(" ", r.Risks)).Append("\n- **Prerequisites:** ").Append(string.Join(" ", r.Prerequisites)).Append('\n');
                sb.Append("- **Permissions:** ").Append(r.Permissions).Append("\n- **How to confirm the fix:** ").Append(r.Validation).Append("\n- **Rollback:** ").Append(r.Rollback).Append("\n- **Microsoft documentation:** ").Append(r.DocUrl).Append('\n');
            }
        }
        return sb.ToString();
    }

    private static readonly Dictionary<string, RuleInfo> ById = All.ToDictionary(r => r.Id);
    public static RuleInfo? Find(string id) => ById.GetValueOrDefault(id);

    /// <summary>Which evaluation family a rule belongs to (a family is re-evaluated as a whole, so a missing finding means it cleared).</summary>
    public static string Family(string ruleId) => ruleId switch
    {
        RuleIds.Availability => "availability",
        RuleIds.CollectorFailed or RuleIds.PermissionMissing => "collectors",
        RuleIds.NoWorker => "workers",
        _ when ruleId.StartsWith("BKP-", StringComparison.Ordinal) => "backup",
        _ when ruleId.StartsWith("DISK-", StringComparison.Ordinal) => "disk",
        _ when ruleId.StartsWith("AZ-", StringComparison.Ordinal) => "azure",
        RuleIds.BaselineDeviation => "baseline",
        _ when ruleId.StartsWith("PERF-", StringComparison.Ordinal) => "perf",
        _ when ruleId.StartsWith("BLK-", StringComparison.Ordinal) => "blocking",
        _ when ruleId.StartsWith("DLK-", StringComparison.Ordinal) => "deadlock",
        RuleIds.QueryDominant => "query",
        _ when ruleId.StartsWith("QRY-", StringComparison.Ordinal) || ruleId.StartsWith("IDX-", StringComparison.Ordinal) || ruleId.StartsWith("STAT-", StringComparison.Ordinal) || ruleId.StartsWith("CFG-", StringComparison.Ordinal) => "advice",
        _ => "other"
    };

    /// <summary>Builds the full contract for a finding: the catalog's reasoning plus the observed values.</summary>
    public static RecommendationDetail Build(string ruleId, string affected, string severity, string confidence, Dictionary<string, string> observed, string window, string source,
        string completeness, string? deviation, IEnumerable<string>? evidence, IEnumerable<string>? inference, string? reviewScript = null)
    {
        var r = Find(ruleId);
        return new RecommendationDetail
        {
            RuleId = ruleId, RuleVersion = RuleIds.Version, Title = r?.Name ?? ruleId, AffectedObject = affected, Severity = severity, Confidence = confidence, Observed = observed,
            ObservationWindow = window, Source = source, Completeness = completeness, PolicyDeviation = deviation, Impact = r?.Impact ?? "", Evidence = evidence?.ToList() ?? new(), Inference = inference?.ToList() ?? new(),
            Action = r?.Action ?? "", Alternatives = r?.Alternatives.ToList() ?? new(), ExpectedBenefit = r?.ExpectedBenefit ?? "", Risks = r?.Risks.ToList() ?? new(), Prerequisites = r?.Prerequisites.ToList() ?? new(),
            RequiredPermissions = r?.Permissions ?? "", Applicability = r?.Applicability ?? "", Validation = r?.Validation ?? "", Rollback = r?.Rollback ?? "", ReviewScript = reviewScript, ReferenceUrl = r?.DocUrl ?? ""
        };
    }
}
