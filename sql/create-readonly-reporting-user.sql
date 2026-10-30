/* =====================================================================
   Report Scheduler – database permissions for Azure SQL
   ===================================================================== */

/* ---------------------------------------------------------------------
   A) TARGET databases (the ones you report on) – READ-ONLY access.
      Run this IN EACH target database (Azure SQL contained users,
      no login in master needed).
   --------------------------------------------------------------------- */

-- Option 1: SQL authentication (contained user)
CREATE USER [report_reader] WITH PASSWORD = 'Use-A-Strong-Passw0rd!';
ALTER ROLE db_datareader ADD MEMBER [report_reader];
-- Only if reports call stored procedures:
-- GRANT EXECUTE ON SCHEMA::dbo TO [report_reader];
-- Allow viewing DMVs for operational reports (optional):
-- GRANT VIEW DATABASE STATE TO [report_reader];

-- Option 2 (recommended on Azure): App Service / Container App Managed Identity.
-- Requires the server to have a Microsoft Entra admin; run while signed in as an Entra user.
-- CREATE USER [your-app-service-name] FROM EXTERNAL PROVIDER;
-- ALTER ROLE db_datareader ADD MEMBER [your-app-service-name];
-- Connection string then: Server=tcp:<server>.database.windows.net;Database=<db>;Authentication=Active Directory Managed Identity;Encrypt=True;


/* ---------------------------------------------------------------------
   B) SCHEDULER database (stores reports, history, Hangfire tables).
      Create an empty database, e.g. "ReportScheduler" (Basic/S0 or
      serverless General Purpose is plenty), then run IN THAT database:
   --------------------------------------------------------------------- */

-- CREATE USER [report_scheduler_app] WITH PASSWORD = 'Another-Strong-Passw0rd!';
-- ALTER ROLE db_owner ADD MEMBER [report_scheduler_app];   -- needs to create [rpt] and [HangFire] schemas on first start
