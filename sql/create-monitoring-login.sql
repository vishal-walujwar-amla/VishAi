/* ============================================================================
   VishAi Monitoring: least-privilege monitoring login (read-only DMV access).
   Run the section that matches the platform. Replace the names and passwords.
   Monitoring only reads DMVs. The "Allow changes" gate in VishAi (Databases page)
   is what lets the DBA tools change anything, and only if the login can.
   ============================================================================ */

/* ---------- A. SQL Server (VM / on-premises) and Azure SQL Managed Instance ---------- */
USE master;
CREATE LOGIN [vishai_monitor] WITH PASSWORD = N'<strong password here>', CHECK_POLICY = ON;
GRANT VIEW SERVER STATE TO [vishai_monitor];       -- DMVs. On SQL Server 2022+, VIEW SERVER PERFORMANCE STATE is enough for most panels.
GRANT VIEW ANY DEFINITION TO [vishai_monitor];
GRANT VIEW ANY DATABASE TO [vishai_monitor];
-- Error log search (xp_readerrorlog) needs securityadmin or sysadmin: skip it if you do not need the Error log panel.

USE msdb;
CREATE USER [vishai_monitor] FOR LOGIN [vishai_monitor];
ALTER ROLE [SQLAgentReaderRole] ADD MEMBER [vishai_monitor];          -- Agent jobs
GRANT SELECT ON dbo.backupset TO [vishai_monitor];
GRANT SELECT ON dbo.backupmediafamily TO [vishai_monitor];
GRANT SELECT ON dbo.sysjobhistory TO [vishai_monitor];
GRANT SELECT ON dbo.sysjobactivity TO [vishai_monitor];
GRANT SELECT ON dbo.syssessions TO [vishai_monitor];
GRANT EXECUTE ON dbo.agent_datetime TO [vishai_monitor];

-- In every user database you want index / statistics / Query Store panels for:
-- USE [YourDb];
-- CREATE USER [vishai_monitor] FOR LOGIN [vishai_monitor];
-- GRANT VIEW DATABASE STATE TO [vishai_monitor];      -- 2022+: VIEW DATABASE PERFORMANCE STATE

/* ---------- B. Azure SQL Database ---------- */
-- In master (the logical server). Optional: lets VishAi list the other databases on the server:
--   CREATE LOGIN [vishai_monitor] WITH PASSWORD = N'<strong password here>';
--   CREATE USER  [vishai_monitor] FROM LOGIN [vishai_monitor];
--   ALTER SERVER ROLE ##MS_ServerPerformanceStateReader## ADD MEMBER [vishai_monitor];   -- or ##MS_ServerStateReader##
-- In EACH user database you monitor (this is the one that matters for the panels):
--   CREATE USER [vishai_monitor] FROM LOGIN [vishai_monitor];      -- or a contained user WITH PASSWORD
--   GRANT VIEW DATABASE PERFORMANCE STATE TO [vishai_monitor];     -- needed for sys.dm_db_resource_stats, waits, query stats, missing indexes
--   GRANT VIEW DEFINITION TO [vishai_monitor];
-- Microsoft Entra users / groups instead of SQL logins:
--   CREATE USER [dba-team@yourcompany.com] FROM EXTERNAL PROVIDER;
--   GRANT VIEW DATABASE PERFORMANCE STATE TO [dba-team@yourcompany.com];

/* ---------- C. Only if you want the DBA tools / AI "Apply" to change this server ---------- */
-- Keep monitoring and changing separate: create a second connection in VishAi with a login that can do the work and tick "Allow changes" on it.
-- For the AI fixes VishAi can apply (create index, update statistics, rebuild/reorganize, force a Query Store plan) that login needs, per database:
--   GRANT ALTER ON SCHEMA::dbo TO [vishai_tuner];       -- CREATE INDEX / ALTER INDEX on tables in dbo (repeat per schema)
--   GRANT VIEW DATABASE PERFORMANCE STATE TO [vishai_tuner];
--   (db_ddladmin is a simpler but broader alternative:  ALTER ROLE db_ddladmin ADD MEMBER [vishai_tuner];)
