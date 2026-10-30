/*
  VishAi SQL Profiler: least-privilege setup for SQL Server (2016 SP1 or later) and Azure SQL Managed Instance.
  Run as a sysadmin (or securityadmin + db_owner of each database). Re-runnable.

  Two separate logins on purpose: monitoring access never implies deployment rights.
    VishAiProfiler      capture + diagnostics (server-scoped Extended Events, read-only metadata)
    VishAiProfDeploy    apply / roll back reviewed fixes (ALTER on the chosen schema only)

  sqlcmd variables (all required; sqlcmd stops if one is missing):  -v ProfilerLogin="VishAiProfiler" DeployLogin="VishAiProfDeploy" TargetDatabase="Shop" FixSchema="dbo"
  Create the logins first (SQL authentication shown; use CREATE LOGIN ... FROM WINDOWS for Windows/AD accounts):
    CREATE LOGIN [VishAiProfiler]   WITH PASSWORD = '<strong password>', CHECK_POLICY = ON;
    CREATE LOGIN [VishAiProfDeploy] WITH PASSWORD = '<strong password>', CHECK_POLICY = ON;
  Passwords are never part of this script.
*/
SET NOCOUNT ON;
USE [master];
IF SUSER_ID(N'$(ProfilerLogin)') IS NULL THROW 50001, 'Create the profiler login first (see the header).', 1;

-- Create, start, stop and drop the application's own event sessions (VishAi_Prof_*). The application never alters other sessions.
-- SQL Server 2022+ also offers the narrower ALTER ANY EVENT SESSION ADD EVENT / DROP EVENT ... permissions; this one covers all versions.
GRANT ALTER ANY EVENT SESSION TO [$(ProfilerLogin)];
-- Read the ring buffer (sys.dm_xe_sessions / _targets), plan cache and missing-index DMVs.
-- On SQL Server 2022+ VIEW SERVER PERFORMANCE STATE is enough instead of VIEW SERVER STATE.
GRANT VIEW SERVER STATE TO [$(ProfilerLogin)];
GO

USE [$(TargetDatabase)];
IF DATABASE_PRINCIPAL_ID(N'$(ProfilerLogin)') IS NULL CREATE USER [$(ProfilerLogin)] FOR LOGIN [$(ProfilerLogin)];
GRANT VIEW DEFINITION TO [$(ProfilerLogin)];         -- procedure definitions, parameters, dependencies, indexes, statistics
GRANT VIEW DATABASE STATE TO [$(ProfilerLogin)];     -- Query Store and database DMVs
-- No SELECT, INSERT, UPDATE, DELETE or EXECUTE on data: capture and diagnostics never read table rows.
GO

/* Deployment login: only where reviewed fixes are applied. Leave it out on servers where nobody may deploy from the console. */
USE [master];
IF SUSER_ID(N'$(DeployLogin)') IS NOT NULL
BEGIN
    USE [$(TargetDatabase)];
    IF DATABASE_PRINCIPAL_ID(N'$(DeployLogin)') IS NULL CREATE USER [$(DeployLogin)] FOR LOGIN [$(DeployLogin)];
    GRANT ALTER ON SCHEMA::[$(FixSchema)] TO [$(DeployLogin)];   -- ALTER PROCEDURE in that schema (permissions on the procedure are kept)
    GRANT CREATE PROCEDURE TO [$(DeployLogin)];                  -- the backup copy (name__bak_<time>) created before every apply
    GRANT VIEW DEFINITION TO [$(DeployLogin)];                   -- live hash check before apply / rollback
    GRANT VIEW DATABASE STATE TO [$(DeployLogin)];
END
GO

/* Verification: what the profiler login can do (run as that login or with EXECUTE AS LOGIN). */
USE [$(TargetDatabase)];
EXECUTE AS LOGIN = N'$(ProfilerLogin)';
SELECT N'ALTER ANY EVENT SESSION' AS permission, HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY EVENT SESSION') AS granted
UNION ALL SELECT N'VIEW SERVER STATE', HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE')
UNION ALL SELECT N'VIEW DEFINITION', HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION')
UNION ALL SELECT N'VIEW DATABASE STATE', HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DATABASE STATE');
REVERT;
GO
