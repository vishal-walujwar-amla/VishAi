# VishAi application database

`VishAiDb/` is an SDK-style SQL project (Microsoft.Build.Sql) with the schema of the application's own database: schema `[rpt]`,
one file per table (`VishAiDb/rpt/Tables/*.sql`, indexes and constraints included). Schema only: no data, no logins, no secrets.

The application creates and upgrades this schema by itself on every start (`src/ReportScheduler/Data/DbBootstrapper.cs` and the versioned
migrations in `Data/DbaMigrations.cs`, recorded in `rpt.SchemaMigrations`), so a normal installation needs nothing from this folder.
Use the project for code review, schema compare, CI validation, or when a DBA must create the database before the application runs.
Hangfire creates its own `[HangFire]` schema at startup and is not part of the project.

| Task | Command |
|---|---|
| Build the dacpac | `dotnet build database/VishAiDb` → `database/VishAiDb/bin/Debug/VishAiDb.dacpac` |
| Create or upgrade a database | `sqlpackage /Action:Publish /SourceFile:database/VishAiDb/bin/Debug/VishAiDb.dacpac /TargetConnectionString:"Server=...;Database=VishAiDb;..."` |
| Preview the changes only | `sqlpackage /Action:Script /SourceFile:... /TargetConnectionString:"..." /OutputPath:upgrade.sql` |
| Refresh the files after a schema change | start the app (or `dotnet ReportScheduler.dll admin verify`) against an empty database, then `sqlpackage /Action:Extract /p:ExtractTarget=SchemaObjectType /SourceConnectionString:"..." /TargetFile:database/VishAiDb` (keep `VishAiDb.sqlproj`) |

Target platform: SQL Server 2016 (`Sql130`), so the dacpac deploys to SQL Server 2016 and later, Azure SQL Managed Instance and Azure SQL Database.
Verified: the dacpac was published to an empty SQL Server 2019 (LocalDB) database and created the 95 `rpt` tables and their 172 indexes.

`sqlpackage`: `dotnet tool install -g microsoft.sqlpackage`. Never put a connection string with a password in a script that is committed.
