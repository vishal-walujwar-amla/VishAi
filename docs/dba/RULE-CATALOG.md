# DBA rule catalog

Generated from the code (`DbaRuleCatalog`); do not edit by hand. Rules are deterministic: no model or network call decides whether something is wrong. Rule ids are stable; the version changes whenever a rule's logic does (current version: 1).

## Availability

### AVAIL-001 - Server not reachable

- **Default severity:** Critical
- **Applies to:** All platforms.
- **What it checks:** The connection could not be opened for the configured number of consecutive checks.
- **Impact:** Nothing on this server can be monitored, and applications may be unable to connect.
- **Suggested action:** Check that the server is running, that the network path and firewall allow the connection, and that the login is valid. On Azure SQL, check the server firewall and that the database is not paused.
- **Alternatives:** If the server is intentionally down, create a maintenance window so this does not alert.
- **Expected benefit:** Monitoring resumes automatically once the server answers.
- **Risks:** None: this is a read-only check.
- **Prerequisites:** Network access from the monitoring host to the server.
- **Permissions:** CONNECT on the server/database.
- **How to confirm the fix:** The next availability check succeeds and the finding clears after the configured number of clear checks.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/database-engine/configure-windows/troubleshoot-connecting-to-the-sql-server-database-engine

## Monitoring health

### COLL-001 - Collector failing or stale

- **Default severity:** Warning
- **Applies to:** All platforms.
- **What it checks:** A collector has failed repeatedly or has not completed successfully within its expected interval. The data it feeds is no longer current, so related checks are Unknown or Stale rather than Healthy.
- **Impact:** Problems the collector would detect (missed backups, full disks) may go unnoticed while it is not running.
- **Suggested action:** Read the error on the collector run, fix its cause (permission, timeout, network), and confirm the next run succeeds.
- **Alternatives:** Disable monitoring for this connection if it is being retired.
- **Expected benefit:** Current data and a clear status again.
- **Risks:** None: this is a read-only check.
- **Prerequisites:** Access to the monitored server.
- **Permissions:** As listed on the capability matrix.
- **How to confirm the fix:** A successful collector run is recorded.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/system-dynamic-management-views/system-dynamic-management-views

### COLL-002 - No collector is serving this connection

- **Default severity:** Warning
- **Applies to:** All platforms.
- **What it checks:** Monitoring is on for the connection, but no collector worker that serves its pool has reported for the configured time. Nothing is being collected for it, so its other checks will go stale.
- **Impact:** Problems on this server (missed backups, full disks, blocking) will not be noticed until a worker serves the pool again.
- **Suggested action:** Start a collector worker for the pool (the same app with Dba:Pools set, or the VishAi.Collector process), or move the connection to a pool that has one.
- **Alternatives:** Switch monitoring off for this connection if it is being retired.
- **Expected benefit:** Collection resumes and the other checks become current.
- **Risks:** None: this is a read-only check.
- **Prerequisites:** A host that can reach the server.
- **Permissions:** None for the check.
- **How to confirm the fix:** A worker for the pool reports again (see Collectors).
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/system-dynamic-management-views/system-dynamic-management-views

### PERM-001 - Monitoring permission missing

- **Default severity:** Warning
- **Applies to:** All platforms.
- **What it checks:** The monitoring login lacks a permission a collector needs, so that check cannot run. The affected area is shown as PermissionMissing, never Healthy.
- **Impact:** The areas that depend on the permission (for example backup history or disk space) are not being checked.
- **Suggested action:** Grant the minimum permission shown in the remediation script, then run discovery again. Scripts are provided for review; this product does not run them.
- **Alternatives:** Leave the check unavailable and accept the gap, recorded as a suppression with a reason.
- **Expected benefit:** The check can run and its findings become meaningful.
- **Risks:** Granting more access than needed widens what the monitoring login can see; use the least-privilege scripts supplied.
- **Prerequisites:** A DBA who can grant permissions on the target.
- **Permissions:** The permission named on the capability matrix.
- **How to confirm the fix:** The capability matrix shows Supported after the next discovery run.
- **Rollback:** REVOKE the grant that was added (see the script's rollback section).
- **Microsoft documentation:** https://learn.microsoft.com/sql/t-sql/statements/grant-server-permissions-transact-sql

## Backup

### BKP-FULL-001 - Full backup missed

- **Default severity:** Critical
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance.
- **What it checks:** The scheduled full backup has no completed backup after its alert deadline (scheduled start, plus the maximum duration, plus the grace period).
- **Impact:** The recovery baseline is older than the policy allows. Differential and log backups depend on a recent full backup.
- **Suggested action:** Find out why the backup job did not complete (job history, disk space, permissions, a blocking operation) and take a full backup once the cause is fixed.
- **Alternatives:** If the schedule changed on purpose, update the backup policy so the expectation matches reality.
- **Expected benefit:** A current recovery baseline.
- **Risks:** A full backup uses I/O and CPU; run it in a quiet period if the scheduled one was missed.
- **Prerequisites:** Access to SQL Server Agent job history.
- **Permissions:** Read access to msdb backup history.
- **How to confirm the fix:** A completed full backup appears in msdb and the next evaluation shows the occurrence as Completed.
- **Rollback:** Not applicable: a backup does not change the database.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/backup-restore/back-up-and-restore-of-sql-server-databases

### BKP-DIFF-001 - Differential backup missed

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance.
- **What it checks:** A scheduled differential backup has no completed backup after its alert deadline.
- **Impact:** Restores need more log backups to reach the same point, so recovery takes longer. Recovery is still possible from the full backup and log chain.
- **Suggested action:** Check the differential job and its last error. Confirm a valid full backup exists to act as the base.
- **Alternatives:** If differentials are no longer wanted, disable the differential rule for this scope in the policy.
- **Expected benefit:** Shorter restore time.
- **Risks:** None for the check; a differential backup is a normal read operation.
- **Prerequisites:** A valid full backup base.
- **Permissions:** Read access to msdb backup history.
- **How to confirm the fix:** A completed differential appears and the occurrence shows as Completed.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/backup-restore/differential-backups-sql-server

### BKP-LOG-001 - Log backup missed

- **Default severity:** Critical
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance. Databases in SIMPLE recovery are never checked for log backups.
- **What it checks:** A scheduled transaction log backup has no completed backup after its alert deadline.
- **Impact:** The recovery point objective is exceeded, and the transaction log cannot be truncated, so it can grow and fill the disk.
- **Suggested action:** Check the log backup job and fix the cause. Check log growth and disk space while backups are not running.
- **Alternatives:** If the database should not need point-in-time recovery, switch it to SIMPLE recovery deliberately and record that in the policy.
- **Expected benefit:** Point-in-time recovery restored, and the log can be reused.
- **Risks:** A long gap can mean a large first log backup.
- **Prerequisites:** FULL or BULK_LOGGED recovery model.
- **Permissions:** Read access to msdb backup history.
- **How to confirm the fix:** The next log backup completes and the occurrence shows as Completed.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/backup-restore/transaction-log-backups-sql-server

### BKP-FRESH-001 - Latest backup older than policy

- **Default severity:** Critical
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance. Azure SQL Database: the newest automated backup Azure lists (log older than 1 h, full older than 8 days).
- **What it checks:** Independent of the schedule's anchor times: the most recent usable backup of this type is older than the interval plus the grace period.
- **Impact:** The recovery point is older than the policy promises. This check also catches a schedule that does not match the policy's anchors.
- **Suggested action:** Check whether the backup job runs at all, and whether the policy's schedule matches the real one.
- **Alternatives:** Adjust the policy to the real schedule.
- **Expected benefit:** A recovery point within policy.
- **Risks:** None: this is a read-only check.
- **Prerequisites:** Backup history readable.
- **Permissions:** Read access to msdb backup history.
- **How to confirm the fix:** A newer backup appears.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/system-tables/backupset-transact-sql

### BKP-NEVER-001 - No full backup on record

- **Default severity:** Critical
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance.
- **What it checks:** No usable full backup of the database exists in the collected history and the onboarding grace has passed.
- **Impact:** The database cannot be restored from backup.
- **Suggested action:** Take a full backup now and put the database under the backup schedule.
- **Alternatives:** Exclude the database if it is disposable, recording why.
- **Expected benefit:** A restorable database.
- **Risks:** A full backup uses I/O; run it at a quiet time if the database is large.
- **Prerequisites:** Free space on the backup target.
- **Permissions:** Read access to msdb backup history.
- **How to confirm the fix:** A completed full backup appears in the history.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/backup-restore/back-up-and-restore-of-sql-server-databases

### BKP-RECOV-001 - FULL recovery expected but database is SIMPLE

- **Default severity:** Critical
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance.
- **What it checks:** The database is in SIMPLE recovery although the policy requires FULL, or it had log backups recently and now has none possible.
- **Impact:** Point-in-time recovery is not available, and data since the last full or differential backup would be lost in a failure. No log-backup alert is raised for this database because this is the cause.
- **Suggested action:** Decide whether the change was intended. If not, switch back to FULL recovery and take a full backup to start the log chain again.
- **Alternatives:** If SIMPLE is intended, record it in the policy (expected recovery model Any) for this database.
- **Expected benefit:** Point-in-time recovery again.
- **Risks:** The log grows until log backups run; make sure log backups are scheduled before switching.
- **Prerequisites:** A log backup schedule.
- **Permissions:** ALTER DATABASE (a change; reviewed script only).
- **How to confirm the fix:** The database shows FULL and the next log backup completes.
- **Rollback:** Switch back with ALTER DATABASE ... SET RECOVERY SIMPLE.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/backup-restore/recovery-models-sql-server

### BKP-BASE-001 - Full backup outside the schedule

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance.
- **What it checks:** A full backup that is not copy-only ran outside the scheduled window.
- **Impact:** A full backup that is not copy-only becomes the new differential base. If it was stored somewhere the restore process does not know about, later differentials cannot be restored without it.
- **Suggested action:** Find out who or what took the backup. For one-off backups use COPY_ONLY so the differential base is not changed.
- **Alternatives:** Accept it if the backup is part of the restore plan.
- **Expected benefit:** A differential chain that can always be restored.
- **Risks:** None for the check.
- **Prerequisites:** Know the owner of the ad-hoc backup.
- **Permissions:** Read access to msdb backup history.
- **How to confirm the fix:** Future ad-hoc backups use COPY_ONLY or are not seen.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/backup-restore/copy-only-backups-sql-server

### BKP-DIFFBASE-001 - Differential backup has no valid full base

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance.
- **What it checks:** The latest differential backup is based on a full backup that is not in the recorded history, or was copy-only.
- **Impact:** Restoring from that differential needs a full backup that may no longer exist.
- **Suggested action:** Take a new full backup (not copy-only) so the next differentials have a base on record.
- **Alternatives:** Check whether msdb history was cleaned up and the full backup still exists on the backup target.
- **Expected benefit:** A restorable differential chain.
- **Risks:** None: this is a read-only check.
- **Prerequisites:** Backup history readable.
- **Permissions:** Read access to msdb backup history.
- **How to confirm the fix:** A differential after the new full backup shows a valid base.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/backup-restore/differential-backups-sql-server

### BKP-CHAIN-001 - Log backup chain broken or forked

- **Default severity:** Critical
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance.
- **What it checks:** There is a gap in the log sequence numbers between consecutive log backups, or the recovery fork changed.
- **Impact:** Point-in-time restore across the break is not possible until a new full or differential backup restarts the chain.
- **Suggested action:** Take a full or differential backup to restart the chain, and find out what removed or skipped a log backup.
- **Alternatives:** If a restore or point-in-time recovery caused the fork, this is expected: take a new full backup.
- **Expected benefit:** An unbroken restore path.
- **Risks:** None for the check.
- **Prerequisites:** Backup history readable.
- **Permissions:** Read access to msdb backup history.
- **How to confirm the fix:** A full or differential backup completes after the break and the next log backup follows it.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/backup-restore/restore-and-recovery-overview-sql-server

### BKP-HIST-001 - Backup status cannot be determined

- **Default severity:** Info
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance. Azure SQL Database: no automated backup is listed for the database.
- **What it checks:** Backup history does not reach back far enough (msdb may have been cleaned up), could not be read completely, or the database is in an availability group and this replica is not the preferred backup replica.
- **Impact:** No conclusion is drawn: this is Unknown, not a failure and not healthy.
- **Suggested action:** For availability groups, check the preferred backup replica and monitor the replica where backups run. For purged history, keep msdb history for at least as long as the look-back window.
- **Alternatives:** Monitor the primary or preferred replica as well.
- **Expected benefit:** A definite answer.
- **Risks:** None: this is a read-only check.
- **Prerequisites:** Monitor the replica that takes the backups.
- **Permissions:** Read access to msdb.
- **How to confirm the fix:** The status becomes definite on the next evaluation.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/database-engine/availability-groups/windows/active-secondaries-backup-on-secondary-replicas-always-on-availability-groups

### BKP-RUN-001 - Backup running longer than expected

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance.
- **What it checks:** A backup is still running after the policy's maximum duration. A running backup is not counted as completed.
- **Impact:** If it never finishes, the occurrence will be missed; a slow backup can also affect workload I/O.
- **Suggested action:** Check progress, I/O on the source and target, and blocking.
- **Alternatives:** Raise the maximum duration in the policy if the backup is legitimately slower now.
- **Expected benefit:** A backup that finishes within its window.
- **Risks:** None: this is a read-only check.
- **Prerequisites:** Access to the instance to inspect the running request.
- **Permissions:** VIEW SERVER STATE to see running requests.
- **How to confirm the fix:** The backup completes.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/t-sql/statements/backup-transact-sql

### BKP-GAP-001 - Missed backups in the last 24 hours

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance.
- **What it checks:** Earlier expected backups were missed, even though later ones may have succeeded. The gap stays on record.
- **Impact:** The recovery points inside the gap are not available.
- **Suggested action:** Find out why the backups were missed and confirm the schedule is healthy now.
- **Alternatives:** Acknowledge the incident once the cause is known.
- **Expected benefit:** A complete history of recovery points.
- **Risks:** None: this is a read-only check.
- **Prerequisites:** Backup history readable.
- **Permissions:** Read access to msdb backup history.
- **How to confirm the fix:** The gap leaves the last-24-hour window.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/backup-restore/back-up-and-restore-of-sql-server-databases

## Disk

### DISK-001 - Volume usage high

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance. Azure SQL Database: data space against the database's maximum size (percentages only).
- **What it checks:** The used percentage of a volume that holds database files is above a threshold (Warning above 70%, Critical above 85%, Emergency above 95% by default).
- **Impact:** A full volume stops database growth and can stop log backups, taking databases offline for writes.
- **Suggested action:** Find what is using the space (data, log, tempdb, backups) and free or add space. Do not shrink data files as a routine fix.
- **Alternatives:** Move files to another volume. Archive or purge data.
- **Expected benefit:** Headroom before the volume fills.
- **Risks:** Moving files needs downtime for the affected databases.
- **Prerequisites:** A plan for the extra capacity.
- **Permissions:** VIEW SERVER STATE (disk volume statistics).
- **How to confirm the fix:** The used percentage falls below the clear margin under the threshold.
- **Rollback:** Not applicable for the check.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/system-dynamic-management-views/sys-dm-os-volume-stats-transact-sql

### DISK-002 - Volume free space low

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance.
- **What it checks:** The absolute free space on a volume is below a threshold. A percentage can hide how little is left on a large volume.
- **Impact:** Same as for high usage: writes fail when the volume is full.
- **Suggested action:** Free or add space.
- **Alternatives:** Move files. Archive data.
- **Expected benefit:** Headroom.
- **Risks:** As for high usage.
- **Prerequisites:** Capacity plan.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** Free space rises above the threshold.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/system-dynamic-management-views/sys-dm-os-volume-stats-transact-sql

### DISK-003 - Volume forecast to fill soon

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance. Azure SQL Database: growth of data space towards the maximum size.
- **What it checks:** A linear trend over the collected history predicts the volume will fill within the configured number of days. This is a trend estimate, not a guarantee.
- **Impact:** If growth continues, the volume fills and database writes fail.
- **Suggested action:** Plan capacity or reduce growth before the predicted date.
- **Alternatives:** Check whether recent growth was one-off (a load, index rebuild) and not a trend.
- **Expected benefit:** Time to act before space runs out.
- **Risks:** None: this is a read-only check.
- **Prerequisites:** At least the configured hours of history.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** The trend flattens or space is added.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/databases/add-data-or-log-files-to-a-database

### DISK-004 - Disk coverage incomplete

- **Default severity:** Info
- **Applies to:** SQL Server on-premises and SQL Server on an Azure VM. Not evaluated on Azure SQL Database, Hyperscale, elastic pools or Managed Instance.
- **What it checks:** Disk volumes could not be fully observed (for example a volume that holds backups is not visible to SQL Server's volume statistics).
- **Impact:** A volume that is not observed cannot raise a disk alert.
- **Suggested action:** Monitor those volumes with an OS-level agent, or confirm they are not needed.
- **Alternatives:** Accept the gap.
- **Expected benefit:** Full coverage.
- **Risks:** None: this is a read-only check.
- **Prerequisites:** 
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** Volumes appear in the volume list.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/system-dynamic-management-views/sys-dm-os-volume-stats-transact-sql

## Performance

### PERF-CPU-001 - SQL Server CPU high

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server).
- **What it checks:** The CPU used by the SQL Server process stayed at or above the threshold (Warning 85%, Critical 95%) for the configured number of samples.
- **Impact:** Queries slow down and queue; at the top end the server cannot accept more work.
- **Suggested action:** Find out what is using CPU: the Queries tab shows the heaviest statements of the last hour. Check for a new release, a missing index, or a runaway query.
- **Alternatives:** If the load is legitimate and growing, add CPU capacity.
- **Expected benefit:** Headroom for peaks.
- **Risks:** Killing a session to free CPU rolls its work back.
- **Prerequisites:** Access to the Queries tab or the server.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** CPU falls below the Warning level and stays there.
- **Rollback:** Not applicable for the check.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/performance/monitor-and-tune-for-performance

### PERF-MEM-001 - Queries waiting for memory

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server).
- **What it checks:** Memory Grants Pending was above zero in each of the last samples: queries are queued because workspace memory for sorts and hashes is exhausted.
- **Impact:** Those queries do not start until memory frees up, so they appear to hang.
- **Suggested action:** Find the queries asking for very large grants (often missing indexes, bad estimates or a huge sort) and fix them. Check max server memory.
- **Alternatives:** Resource Governor can cap the grant a single query may take.
- **Expected benefit:** Queries start promptly again.
- **Risks:** Raising memory limits starves other consumers.
- **Prerequisites:** Query statistics or a live view of requests.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** Memory Grants Pending returns to 0.
- **Rollback:** Not applicable for the check.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/memory-management-architecture-guide

### PERF-PLE-001 - Page life expectancy low

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server).
- **What it checks:** Page life expectancy stayed below a guideline derived from the buffer pool size (300 seconds per 4 GB, at least 300). This is a weak signal on its own.
- **Impact:** Data pages are leaving memory quickly, so more reads go to disk.
- **Suggested action:** Look at what is reading so much data: scans from missing indexes, large reports, or a recent change in workload. Compare with I/O latency before concluding memory is too small.
- **Alternatives:** Add memory if the working set really does not fit.
- **Expected benefit:** Fewer physical reads.
- **Risks:** None for the check.
- **Prerequisites:** Performance counters available.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** Page life expectancy recovers above the guideline.
- **Rollback:** Not applicable for the check.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/performance-monitor/sql-server-buffer-manager-object

### PERF-IO-001 - Disk latency high

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server).
- **What it checks:** Average data-read or log-write latency stayed above the threshold (data read 20/50 ms, log write 10/30 ms) in intervals with enough I/O to mean something.
- **Impact:** Every query that touches disk waits; slow log writes slow down every commit.
- **Suggested action:** Check the storage path (SAN queue, throttling, noisy neighbour), then what is generating the I/O (the Queries tab).
- **Alternatives:** Move hot files to faster storage.
- **Expected benefit:** Faster commits and reads.
- **Risks:** Storage changes need planning and downtime.
- **Prerequisites:** Storage team input.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** Latency returns below the Warning level.
- **Rollback:** Not applicable for the check.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/system-dynamic-management-views/sys-dm-io-virtual-file-stats-transact-sql

### PERF-LOG-001 - Transaction log nearly full

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server).
- **What it checks:** The transaction log of a database is above 80% (Critical 90%) used. The finding names what the log is waiting for (log_reuse_wait_desc).
- **Impact:** A full log stops all writes to the database.
- **Suggested action:** Fix what holds the log: a missing log backup (LOG_BACKUP), an open transaction (ACTIVE_TRANSACTION), replication or availability group lag. Only then consider growing the log.
- **Alternatives:** Add log space as a stop-gap while the cause is fixed.
- **Expected benefit:** Writes continue and the log can be reused.
- **Risks:** Shrinking the log as a fix just lets it grow again.
- **Prerequisites:** Know why the log is not clearing.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** Log used falls and log_reuse_wait_desc is NOTHING.
- **Rollback:** Not applicable for the check.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/logs/the-transaction-log-sql-server

### PERF-TEMPDB-001 - tempdb nearly full

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server). Only judged when every tempdb data file has a size limit.
- **What it checks:** tempdb data files are above 80% (Critical 90%) of their allowed size.
- **Impact:** Queries that need tempdb space fail when it is exhausted.
- **Suggested action:** Find the sessions using tempdb (sorts, hash spills, temporary tables, version store) and fix them, or raise the limit.
- **Alternatives:** Let the files grow without limit and watch the disk instead.
- **Expected benefit:** Queries that need tempdb keep working.
- **Risks:** A long open transaction keeps the version store from cleaning up.
- **Prerequisites:** Know which sessions use tempdb.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** Used space falls below the Warning level.
- **Rollback:** Not applicable for the check.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/databases/tempdb-database

### PERF-THREAD-001 - Out of worker threads

- **Default severity:** Critical
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server).
- **What it checks:** THREADPOOL waits occurred in each of the last samples: the server ran out of worker threads.
- **Impact:** New requests, including logins, wait for a thread. The server can look frozen.
- **Suggested action:** Usually blocking or a flood of concurrent requests. Find the head blocker first (Blocking tab). Raising max worker threads rarely fixes the cause.
- **Alternatives:** Connect through the dedicated admin connection to investigate.
- **Expected benefit:** Requests are served again.
- **Risks:** Killing the head blocker rolls back its work.
- **Prerequisites:** The dedicated administrator connection enabled.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** THREADPOOL waits stop.
- **Rollback:** Not applicable for the check.
- **Microsoft documentation:** https://learn.microsoft.com/sql/database-engine/configure-windows/configure-the-max-worker-threads-server-configuration-option

## Blocking

### BLK-001 - Sustained blocking

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server).
- **What it checks:** A head blocker has held others waiting for at least the threshold (Warning 30 s, Critical 120 s) at two snapshots in a row. The chain, wait types and the blocker's normalized statement are on the Blocking tab.
- **Impact:** Everything behind the head blocker waits, and worker threads and connections pile up.
- **Suggested action:** Look at the head blocker: an idle session with an open transaction usually means an application that did not commit. Fix the application; as a last resort kill the session (rolls its work back).
- **Alternatives:** Use a row-versioning isolation level (READ_COMMITTED_SNAPSHOT) if readers block writers.
- **Expected benefit:** Waiting sessions proceed.
- **Risks:** Killing a session rolls back its transaction, which can itself take a long time.
- **Prerequisites:** Permission to end a session, if you choose to.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** The chain disappears from the next snapshot.
- **Rollback:** Not applicable for the check.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/sql-server-transaction-locking-and-row-versioning-guide

### BLK-002 - Long-open transaction

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server).
- **What it checks:** A session has had a transaction open for over 30 minutes (Critical 2 hours), even if it is idle.
- **Impact:** It holds locks and stops the transaction log from being reused.
- **Suggested action:** Ask the owner why it is open. A transaction that is never committed is an application bug.
- **Alternatives:** Kill the session if it is abandoned (rolls back).
- **Expected benefit:** Locks released and the log can clear.
- **Risks:** Rollback of a large transaction can take as long as it ran.
- **Prerequisites:** Know the owner.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** The transaction ends.
- **Rollback:** Not applicable for the check.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/system-dynamic-management-views/sys-dm-tran-active-transactions-transact-sql

### DLK-001 - Deadlocks

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server).
- **What it checks:** Deadlocks were recorded by the system_health Extended Events session at or above the threshold (Warning 3 per hour, Critical 10 per hour). Each is stored once with its sessions, objects and normalized statements.
- **Impact:** One of the competing sessions is killed and its work fails.
- **Suggested action:** Open the Deadlocks tab: the objects and statements involved usually point to inconsistent access order or a missing index. Fix the code or add the index; retry logic in the application hides the symptom.
- **Alternatives:** Use row versioning so readers do not take part in deadlocks.
- **Expected benefit:** Fewer failed transactions.
- **Risks:** Changing access order needs a code change and testing.
- **Prerequisites:** The system_health session running.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** The count in the window falls below the threshold.
- **Rollback:** Not applicable for the check.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/sql-server-transaction-locking-and-row-versioning-guide#deadlocks

## Queries

### QRY-001 - One query dominates CPU

- **Default severity:** Info
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server).
- **What it checks:** One query (grouped by query hash) used a large share of all CPU measured in the last hour (default at least 30% and at least 60 s). Measured from deltas of query statistics, with counter resets handled.
- **Impact:** Tuning this one query would free a large part of the CPU.
- **Suggested action:** Open it on the Queries tab. Check its plan for scans, missing indexes and estimate errors. Statement text is normalized: literals are masked.
- **Alternatives:** If it is a legitimate batch job, move it to a quiet time.
- **Expected benefit:** A large share of CPU freed.
- **Risks:** A new index helps this query and costs every write.
- **Prerequisites:** Query statistics in the plan cache.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** The query's share falls below the threshold.
- **Rollback:** Not applicable for the check.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/system-dynamic-management-views/sys-dm-exec-query-stats-transact-sql

### QRY-002 - Query reads many pages per execution

- **Default severity:** Info
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server). An advisory: it does not alert.
- **What it checks:** A query that runs often averages a very high number of logical reads per execution (default at least 100,000).
- **Impact:** Large reads usually mean scans that cost CPU and push other data out of memory.
- **Suggested action:** Look at the plan for scans and consider an index or a more selective predicate.
- **Alternatives:** Cache or batch the work in the application.
- **Expected benefit:** Fewer reads and less memory pressure.
- **Risks:** An index adds write cost.
- **Prerequisites:** Access to the plan.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** The average reads per execution drop.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/system-dynamic-management-views/sys-dm-exec-query-stats-transact-sql

### QRY-003 - Query is slow per execution

- **Default severity:** Info
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server). An advisory: it does not alert.
- **What it checks:** A query that runs often averages several seconds per execution. The finding says whether the time is spent computing or waiting.
- **Impact:** Users wait for it, or it holds locks longer than needed.
- **Suggested action:** If elapsed time far exceeds CPU time, look for blocking, I/O or memory-grant waits; otherwise tune the plan.
- **Alternatives:** Run it off-peak.
- **Expected benefit:** Faster responses.
- **Risks:** None for the check.
- **Prerequisites:** Access to the plan.
- **Permissions:** VIEW SERVER STATE.
- **How to confirm the fix:** The average elapsed time drops.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/system-dynamic-management-views/sys-dm-exec-query-stats-transact-sql

## Indexes

### IDX-MISS-001 - Missing index

- **Default severity:** Info
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server). An advisory: it does not alert.
- **What it checks:** The optimizer repeatedly wanted an index that does not exist. Ranked by estimated cost times estimated improvement times uses. Source: the missing-index DMVs (cleared at restart, at most 500 groups).
- **Impact:** Queries scan instead of seeking, using more CPU and I/O.
- **Suggested action:** Review the suggested index against the existing ones on the table; extend an existing index if it already starts with the same columns, then test.
- **Alternatives:** Rewrite the query or its predicate.
- **Expected benefit:** Less CPU and I/O for the queries that wanted it.
- **Risks:** Every index costs writes and space. The estimate is a guess, not a measurement.
- **Prerequisites:** Know the table's existing indexes.
- **Permissions:** VIEW DATABASE STATE in the database.
- **How to confirm the fix:** The suggestion disappears once a suitable index exists.
- **Rollback:** DROP the index that was created.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/indexes/tune-nonclustered-missing-index-suggestions

### IDX-UNUSED-001 - Index not read

- **Default severity:** Info
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server). An advisory: it does not alert. Only offered after the configured observation time (14 days by default).
- **What it checks:** A non-key index has had no seeks, scans or lookups since the server started, yet takes writes. Counters reset at restart, so rare reports may use it.
- **Impact:** It costs every insert, update and delete, and storage.
- **Suggested action:** Disable it first (bring it back with a rebuild), watch for a full business cycle, then drop it.
- **Alternatives:** Keep it if a month-end or year-end process needs it.
- **Expected benefit:** Less write cost and space.
- **Risks:** A rarely run report may get slow.
- **Prerequisites:** A full business cycle of observation.
- **Permissions:** VIEW DATABASE STATE in the database.
- **How to confirm the fix:** No report or user complains after the observation period.
- **Rollback:** ALTER INDEX ... REBUILD brings a disabled index back.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/system-dynamic-management-views/sys-dm-db-index-usage-stats-transact-sql

### IDX-DUP-001 - Duplicate or covered index

- **Default severity:** Info
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server). An advisory: it does not alert.
- **What it checks:** Two indexes have the same keys, includes and filter (duplicate), or one is the leading part of another (covered).
- **Impact:** The extra index adds write cost and space for no read benefit.
- **Suggested action:** Check for index hints that name the redundant index, then disable it.
- **Alternatives:** Keep both if the narrower one is used for tiny, hot lookups.
- **Expected benefit:** Less write cost and space.
- **Risks:** Queries hinting the index by name fail if it is dropped.
- **Prerequisites:** Search code for index hints.
- **Permissions:** VIEW DEFINITION in the database.
- **How to confirm the fix:** The pair no longer appears.
- **Rollback:** ALTER INDEX ... REBUILD brings a disabled index back.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/indexes/reorganize-and-rebuild-indexes

### IDX-FRAG-001 - Index fragmented

- **Default severity:** Info
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server). An advisory: it does not alert. Off by default because measuring it reads index pages.
- **What it checks:** A large index has high logical fragmentation. Guidance: reorganize at 10% to 30%, rebuild above 30%. On flash storage it often matters little.
- **Impact:** Range scans read more pages.
- **Suggested action:** Reorganize or rebuild in a quiet period, or accept it on fast storage.
- **Alternatives:** Do nothing.
- **Expected benefit:** Fewer page reads for range scans.
- **Risks:** Rebuilds use log and tempdb space and can block.
- **Prerequisites:** A maintenance window.
- **Permissions:** VIEW DATABASE STATE in the database.
- **How to confirm the fix:** Fragmentation falls after the operation.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/indexes/reorganize-and-rebuild-indexes

### STAT-001 - Statistics out of date

- **Default severity:** Info
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server). An advisory: it does not alert.
- **What it checks:** Many rows changed since statistics were last updated and they are old. Automatic update normally handles this when a query needs them.
- **Impact:** The optimizer may choose a poor plan.
- **Suggested action:** Update the statistics (default sampling is usually enough), or enable automatic update.
- **Alternatives:** Use a maintenance solution that updates only modified statistics.
- **Expected benefit:** Better row estimates and plans.
- **Risks:** Plans using the statistics recompile and may change.
- **Prerequisites:** A quiet period for large tables.
- **Permissions:** VIEW DATABASE STATE in the database.
- **How to confirm the fix:** Modification counter resets and last-updated is recent.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/statistics/statistics

## Configuration

### CFG-MEM-001 - Max server memory not set

- **Default severity:** Warning
- **Applies to:** SQL Server on-premises and on an Azure VM (not Managed Instance). An advisory: it does not alert.
- **What it checks:** Max server memory is at its default (unlimited) so SQL Server can take all memory and starve the operating system. A common starting point is shown.
- **Impact:** The operating system pages and the server becomes slow or unstable under memory pressure.
- **Suggested action:** Set max server memory leaving room for the OS and other services. The suggested value is a guideline.
- **Alternatives:** Leave it unlimited only on a dedicated server with nothing else running.
- **Expected benefit:** A stable operating system and predictable memory.
- **Risks:** Too low a value limits the buffer pool.
- **Prerequisites:** Know what else runs on the machine.
- **Permissions:** ALTER SETTINGS (a change; script for review only).
- **How to confirm the fix:** The configuration shows the new value.
- **Rollback:** Set it back to 2147483647.
- **Microsoft documentation:** https://learn.microsoft.com/sql/database-engine/configure-windows/server-memory-server-configuration-options

### CFG-MAXDOP-001 - Max degree of parallelism is 0

- **Default severity:** Info
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server). An advisory: it does not alert.
- **What it checks:** MAXDOP is 0 on a machine with more than 8 logical processors. Microsoft recommends no more than 8 and no more than one NUMA node's processors.
- **Impact:** One query can occupy every processor.
- **Suggested action:** Set MAXDOP to the suggested value, or set it per database.
- **Alternatives:** Use a database-scoped MAXDOP.
- **Expected benefit:** More even sharing of processors.
- **Risks:** Very large scans may take longer.
- **Prerequisites:** Know the workload.
- **Permissions:** ALTER SETTINGS (script for review only).
- **How to confirm the fix:** The configuration shows the new value.
- **Rollback:** Set it back to 0.
- **Microsoft documentation:** https://learn.microsoft.com/sql/database-engine/configure-windows/configure-the-max-degree-of-parallelism-server-configuration-option

### CFG-CTFP-001 - Cost threshold at default

- **Default severity:** Info
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server). An advisory: it does not alert.
- **What it checks:** Cost threshold for parallelism is still 5, so even small queries get parallel plans. Many administrators start at 25-50 and measure.
- **Impact:** Needless parallelism wastes CPU on small queries.
- **Suggested action:** Test a higher value and compare CPU and response time.
- **Alternatives:** Leave it if CPU is low and queries are fast.
- **Expected benefit:** Less wasted parallelism.
- **Risks:** Queries that benefited at a low cost may slow.
- **Prerequisites:** A way to measure before and after.
- **Permissions:** ALTER SETTINGS (script for review only).
- **How to confirm the fix:** The configuration shows the new value.
- **Rollback:** Set it back to 5.
- **Microsoft documentation:** https://learn.microsoft.com/sql/database-engine/configure-windows/configure-the-cost-threshold-for-parallelism-server-configuration-option

### CFG-DB-001 - Risky database option

- **Default severity:** Info
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server). An advisory: it does not alert.
- **What it checks:** A database has an option that is rarely wanted (AUTO_SHRINK, AUTO_CLOSE), a weaker page-verify setting than CHECKSUM, automatic statistics switched off, or an old compatibility level.
- **Impact:** Depending on the option: wasted I/O, undetected corruption, or poor plans.
- **Suggested action:** Apply the suggested ALTER DATABASE after review. Raising the compatibility level changes plans, so test first.
- **Alternatives:** Leave it if the setting is deliberate and documented.
- **Expected benefit:** Safer and faster defaults.
- **Risks:** Compatibility changes can change query plans.
- **Prerequisites:** A test of the application.
- **Permissions:** ALTER ANY DATABASE (script for review only).
- **How to confirm the fix:** The option shows the new value.
- **Rollback:** The roll-back statement in the script.
- **Microsoft documentation:** https://learn.microsoft.com/sql/t-sql/statements/alter-database-transact-sql-set-options

## Azure

### AZ-CPU-001 - Azure CPU at its limit

- **Default severity:** Warning
- **Applies to:** Azure SQL Database (single, pooled, Hyperscale) and Azure SQL Managed Instance.
- **What it checks:** A database, elastic pool or managed instance used at least 80% (Critical 95%) of its CPU limit for 15 minutes (three five-minute readings). Source: Azure's own resource statistics.
- **Impact:** At the limit the service throttles queries: they slow down or time out.
- **Suggested action:** Find the heaviest queries (Query Performance Insight or Query Store) and tune them, or scale up the service objective for the busy period.
- **Alternatives:** Scale up or move the database to an elastic pool with headroom. Spread the workload over time.
- **Expected benefit:** Headroom so queries run unthrottled.
- **Risks:** Scaling changes cost and can briefly drop connections.
- **Prerequisites:** Permission to read sys.resource_stats in master (server admin or dbmanager).
- **Permissions:** Read access to the resource statistics views.
- **How to confirm the fix:** Readings fall below the Warning level.
- **Rollback:** Scale back to the previous service objective.
- **Microsoft documentation:** https://learn.microsoft.com/sql/azure-sql/database/resource-limits-logical-server

### AZ-IO-001 - Azure data I/O at its limit

- **Default severity:** Warning
- **Applies to:** Azure SQL Database (single, pooled, Hyperscale) and Azure SQL Managed Instance.
- **What it checks:** Data I/O used at least 80% (Critical 95%) of the service tier's limit for 15 minutes.
- **Impact:** At the limit reads and writes are throttled.
- **Suggested action:** Look for scans and large writes in the heaviest queries; add indexes or batch writes; scale to a tier with more I/O.
- **Alternatives:** Scale up the service objective.
- **Expected benefit:** Reads and writes stop being throttled.
- **Risks:** Scaling changes cost.
- **Prerequisites:** Access to the resource statistics.
- **Permissions:** Read access to the resource statistics views.
- **How to confirm the fix:** Readings fall below the Warning level.
- **Rollback:** Scale back.
- **Microsoft documentation:** https://learn.microsoft.com/sql/azure-sql/database/resource-limits-logical-server

### AZ-LOG-001 - Azure log write at its limit

- **Default severity:** Warning
- **Applies to:** Azure SQL Database (single, pooled, Hyperscale) and Azure SQL Managed Instance.
- **What it checks:** Log write throughput used at least 80% (Critical 95%) of the limit for 15 minutes.
- **Impact:** At the limit commits are throttled (waits such as LOG_RATE_GOVERNOR).
- **Suggested action:** Reduce log volume: batch large modifications, avoid index rebuilds in peak time, or scale to a tier with a higher log rate.
- **Alternatives:** Scale up.
- **Expected benefit:** Faster commits.
- **Risks:** Scaling changes cost.
- **Prerequisites:** Access to the resource statistics.
- **Permissions:** Read access to the resource statistics views.
- **How to confirm the fix:** Readings fall below the Warning level.
- **Rollback:** Scale back.
- **Microsoft documentation:** https://learn.microsoft.com/sql/azure-sql/database/resource-limits-logical-server

### AZ-WORKERS-001 - Azure worker threads near the limit

- **Default severity:** Warning
- **Applies to:** Azure SQL Database (single, pooled, Hyperscale) and Azure SQL Managed Instance.
- **What it checks:** Worker thread use reached at least 60% (Critical 80%) of the limit for 15 minutes.
- **Impact:** At 100% new requests fail with resource errors.
- **Suggested action:** Find blocking and long-running requests first: workers pile up behind a blocker. Then consider a higher tier.
- **Alternatives:** Scale up.
- **Expected benefit:** Requests are accepted again.
- **Risks:** None for the check.
- **Prerequisites:** Access to blocking information (see the blocking views in the database).
- **Permissions:** Read access to the resource statistics views.
- **How to confirm the fix:** Readings fall below the Warning level.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/azure-sql/database/resource-limits-logical-server

### AZ-SESSIONS-001 - Azure sessions near the limit

- **Default severity:** Warning
- **Applies to:** Azure SQL Database (single, pooled, Hyperscale) and Azure SQL Managed Instance.
- **What it checks:** Concurrent sessions reached at least 60% (Critical 80%) of the limit for 15 minutes.
- **Impact:** At 100% new connections are refused.
- **Suggested action:** Check for connection leaks and missing connection pooling in applications; then consider a higher tier.
- **Alternatives:** Scale up.
- **Expected benefit:** New connections are accepted.
- **Risks:** None for the check.
- **Prerequisites:** Know which applications connect.
- **Permissions:** Read access to the resource statistics views.
- **How to confirm the fix:** Readings fall below the Warning level.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/azure-sql/database/resource-limits-logical-server

### AZ-STORAGE-001 - Azure storage near its maximum size

- **Default severity:** Warning
- **Applies to:** Azure SQL Database (single, pooled, Hyperscale) and Azure SQL Managed Instance.
- **What it checks:** Data uses at least 85% (Critical 95%) of the maximum size of the database, or of the pool's or instance's storage.
- **Impact:** At the maximum, writes fail until the limit is raised or data is removed.
- **Suggested action:** Raise the maximum size, remove data, or move to a tier with more storage. Plan before it fills: storage can be raised online in most tiers.
- **Alternatives:** Archive or purge data. Move the database to a bigger pool.
- **Expected benefit:** Writes keep working.
- **Risks:** A larger size can change cost.
- **Prerequisites:** A capacity decision.
- **Permissions:** Read access to the resource statistics views.
- **How to confirm the fix:** Used percent falls below the Warning level.
- **Rollback:** Lower the maximum size again (only possible if data fits).
- **Microsoft documentation:** https://learn.microsoft.com/sql/azure-sql/database/resource-limits-logical-server

## Baselines

### BASE-001 - Unusual for this time

- **Default severity:** Info
- **Applies to:** SQL Server on-premises, on an Azure VM, Azure SQL Managed Instance and Azure SQL Database (database-scoped views, per database on a logical server). Also Azure SQL once its resource statistics have history. Info by default: it never pages anyone unless the policy raises it.
- **What it checks:** A metric (CPU, batch requests, connections) is well above, or for batch requests far below, what it was at the same time of day or week in the past. Needs at least three days of history.
- **Impact:** Often the first sign that something changed: a runaway query, a release, a stuck application.
- **Suggested action:** Compare with what changed: a deployment, a new report, a job that moved. Unusual is not the same as wrong, so check before acting.
- **Alternatives:** Raise the baseline factor in the policy if this slot is naturally variable.
- **Expected benefit:** An early warning that is specific to this server.
- **Risks:** None for the check.
- **Prerequisites:** Several days of history.
- **Permissions:** None beyond the monitoring access.
- **How to confirm the fix:** The metric returns to its usual range.
- **Rollback:** Not applicable.
- **Microsoft documentation:** https://learn.microsoft.com/sql/relational-databases/performance/monitor-and-tune-for-performance
