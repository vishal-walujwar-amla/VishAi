/* ============================================================================================================================
   VishAI DBA Intelligence: least-privilege monitoring login for Azure SQL Managed Instance

   Review before you run it. Read-only. Replace [vishai_dba_monitor] and the password. Run it as the instance admin.
   On Managed Instance, backups are automated and managed by the service, so the on-premises backup schedule check does NOT apply and is not run.
   What is monitored: availability, inventory, SQL Agent job history, performance (Phase 2).
   ============================================================================================================================ */

USE master;
CREATE LOGIN [vishai_dba_monitor] WITH PASSWORD = N'<strong password here>';
GRANT VIEW SERVER STATE TO [vishai_dba_monitor];            -- or: ALTER SERVER ROLE ##MS_ServerPerformanceStateReader## ADD MEMBER [vishai_dba_monitor];
GRANT VIEW ANY DEFINITION TO [vishai_dba_monitor];

USE msdb;
CREATE USER [vishai_dba_monitor] FOR LOGIN [vishai_dba_monitor];
GRANT SELECT ON dbo.sysjobs TO [vishai_dba_monitor];
GRANT SELECT ON dbo.sysjobhistory TO [vishai_dba_monitor];
