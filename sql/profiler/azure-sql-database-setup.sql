/*
  VishAi SQL Profiler: least-privilege setup for Azure SQL Database (single, elastic pool, Hyperscale).
  Run IN THE USER DATABASE (not master) as its admin or an Entra admin. Azure SQL Database has no server-scoped event sessions:
  the profiler creates a DATABASE-scoped session with a ring_buffer target in the selected database and connects to that database directly.
  Re-runnable.

  Contained users (no login in master needed). Choose ONE form per user:
    Microsoft Entra:  CREATE USER [vishai-profiler@contoso.com] FROM EXTERNAL PROVIDER;
    SQL contained:    CREATE USER [VishAiProfiler] WITH PASSWORD = '<strong password>';
  Passwords are never part of this script.

  sqlcmd variables (all required; sqlcmd stops if one is missing):  -v ProfilerUser="VishAiProfiler" DeployUser="VishAiProfDeploy" FixSchema="dbo"
*/
SET NOCOUNT ON;
IF DB_NAME() = N'master' THROW 50001, 'Run this in the user database, not master.', 1;
IF DATABASE_PRINCIPAL_ID(N'$(ProfilerUser)') IS NULL THROW 50002, 'Create the profiler user first (see the header).', 1;

GRANT ALTER ANY DATABASE EVENT SESSION TO [$(ProfilerUser)];   -- create/start/stop/drop VishAi_Prof_* sessions in this database
GRANT VIEW DATABASE STATE TO [$(ProfilerUser)];                -- read the ring buffer, plan cache, Query Store
GRANT VIEW DEFINITION TO [$(ProfilerUser)];                    -- procedure definitions and metadata
-- No data permissions: capture and diagnostics never read table rows.

IF DATABASE_PRINCIPAL_ID(N'$(DeployUser)') IS NOT NULL
BEGIN
    GRANT ALTER ON SCHEMA::[$(FixSchema)] TO [$(DeployUser)];
    GRANT CREATE PROCEDURE TO [$(DeployUser)];   -- the backup copy (name__bak_<time>) created before every apply
    GRANT VIEW DEFINITION TO [$(DeployUser)];
    GRANT VIEW DATABASE STATE TO [$(DeployUser)];
END

SELECT N'ALTER ANY DATABASE EVENT SESSION' AS permission, HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER ANY DATABASE EVENT SESSION') AS granted_to_current_user
UNION ALL SELECT N'VIEW DATABASE STATE', HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DATABASE STATE')
UNION ALL SELECT N'VIEW DEFINITION', HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION');
