/* VishAI DBA Intelligence: remove the monitoring login created by scripts 01, 02 or 03. Review before you run it. */

-- SQL Server / Managed Instance
USE msdb;
IF USER_ID(N'vishai_dba_monitor') IS NOT NULL DROP USER [vishai_dba_monitor];
USE master;
IF SUSER_ID(N'vishai_dba_monitor') IS NOT NULL DROP LOGIN [vishai_dba_monitor];

-- Azure SQL Database: run DROP USER [vishai_dba_monitor] in every database you added it to, then in master:
--   DROP USER [vishai_dba_monitor];  DROP LOGIN [vishai_dba_monitor];
