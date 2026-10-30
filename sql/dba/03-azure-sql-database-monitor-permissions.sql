/* ============================================================================================================================
   VishAI DBA Intelligence: least-privilege monitoring access for Azure SQL Database (single, pooled, Hyperscale)

   Review before you run it. Read-only. Replace [vishai_dba_monitor] and the password.
   Azure SQL Database has no msdb backup history, no SQL Agent and no host disk: the backup-schedule and disk checks are NOT run.
   What is monitored: availability, inventory (database list), and in Phase 2/3 resource statistics and Query Store.

   Step 1: in the MASTER database of the logical server (lets the module list every database on the server and read sys.resource_stats):
   ============================================================================================================================ */

-- Run in master:
CREATE LOGIN [vishai_dba_monitor] WITH PASSWORD = N'<strong password here>';
CREATE USER [vishai_dba_monitor] FROM LOGIN [vishai_dba_monitor];
ALTER SERVER ROLE ##MS_ServerPerformanceStateReader## ADD MEMBER [vishai_dba_monitor];     -- or ##MS_ServerStateReader## on older servers
-- sys.resource_stats in master needs a server admin or a member of dbmanager. Add it only if you want the server-level resource history:
-- ALTER ROLE dbmanager ADD MEMBER [vishai_dba_monitor];     -- note: dbmanager can also CREATE databases: review before granting

/* Step 2: in EACH user database you want performance data for (run in that database):

   CREATE USER [vishai_dba_monitor] FROM LOGIN [vishai_dba_monitor];
   GRANT VIEW DATABASE PERFORMANCE STATE TO [vishai_dba_monitor];     -- sys.dm_db_resource_stats, waits, query stats
   GRANT VIEW DEFINITION TO [vishai_dba_monitor];

   Microsoft Entra instead of a SQL login:
   CREATE USER [dba-team@yourcompany.com] FROM EXTERNAL PROVIDER;
   GRANT VIEW DATABASE PERFORMANCE STATE TO [dba-team@yourcompany.com];
*/
