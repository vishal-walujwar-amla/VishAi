/* ============================================================================================================================
   VishAI DBA Intelligence: least-privilege monitoring login for SQL Server (on-premises and SQL Server on an Azure VM)

   READ THIS FIRST
   - Review before you run it. This product never runs this script for you.
   - Everything below only READS: DMVs, msdb backup history, job history, volume statistics. Nothing here allows a change.
   - Replace [vishai_dba_monitor] and the password. Run it as a sysadmin, once per instance.
   - Use a different login (with "Allow changes" ticked on its own connection) if you also want the DBA tools to change things.
   - Undo with 99-rollback-monitor-permissions.sql.

   What each grant is for
     VIEW SERVER STATE            performance DMVs, running requests (a backup in progress), disk volume statistics.
                                  SQL Server 2022 and later: VIEW SERVER PERFORMANCE STATE is enough.
     VIEW ANY DEFINITION          see database files (disk usage per volume) and availability group metadata.
     msdb SELECT                  backup history (backupset, backupmediafamily), restore history, SQL Agent job history.
   ============================================================================================================================ */

USE master;
CREATE LOGIN [vishai_dba_monitor] WITH PASSWORD = N'<strong password here>', CHECK_POLICY = ON;
GRANT VIEW SERVER STATE TO [vishai_dba_monitor];
GRANT VIEW ANY DEFINITION TO [vishai_dba_monitor];

USE msdb;
CREATE USER [vishai_dba_monitor] FOR LOGIN [vishai_dba_monitor];
GRANT SELECT ON dbo.backupset TO [vishai_dba_monitor];
GRANT SELECT ON dbo.backupmediafamily TO [vishai_dba_monitor];
GRANT SELECT ON dbo.restorehistory TO [vishai_dba_monitor];
GRANT SELECT ON dbo.sysjobs TO [vishai_dba_monitor];
GRANT SELECT ON dbo.sysjobhistory TO [vishai_dba_monitor];

/* ---------------------------------------------------------------------------------------------------------------------------
   Index, statistics and configuration advice (Phase 2) reads metadata and DMVs inside each user database. That needs a user in
   the database with VIEW DATABASE STATE (SQL Server 2022: VIEW DATABASE PERFORMANCE STATE). This block only PRINTS the statements
   so you can review them; it does not run them. Copy the output, review it, run it.
   --------------------------------------------------------------------------------------------------------------------------- */
DECLARE @sql nvarchar(max) = N'';
SELECT @sql += N'USE ' + QUOTENAME(name) + N'; IF USER_ID(N''vishai_dba_monitor'') IS NULL CREATE USER [vishai_dba_monitor] FOR LOGIN [vishai_dba_monitor]; GRANT VIEW DATABASE STATE TO [vishai_dba_monitor];' + NCHAR(10)
FROM sys.databases WHERE database_id > 4 AND state_desc = N'ONLINE';
PRINT @sql;
