# PROJECT_CONTEXT

Session handoff file 1 of 3. Read it first in every new Claude Code or GitHub Copilot session, then `IMPLEMENTATION_STATUS.md` and `NEXT_STEPS.md`.
**Never put API keys, passwords, tokens or connection strings in these files.** Secrets live in user-secrets or `Section__Key` environment variables only.

## What the product is
VishAi Console (code name Report Scheduler): one ASP.NET Core web application for SQL Server / Azure SQL operations.
Feature areas: Reports, Backups, Monitoring (fleet polling, alerts with evidence, DBA actions, Agent jobs, database health, Site24x7, **Database traffic**: world map of where database connections come from, failed sign-ins and attack findings with MITRE ATT&CK techniques, `docs/traffic/`), Insights (AI Query Assistant, Data Quality, Performance Advisor),
DBA Intelligence, Query Toolkit + Server Vault, Security investigation (deep scan: whole plan cache, session statements, injection errors, injection-prone routines, stored attack text, dangerous grants) and change audit, VishAI / Nexus assistants, mobile (PWA), **DB Migration** (with **Scheduled script jobs**: sequential T-SQL steps on any added instance, `docs/script-jobs/`), **SQL Profiler / SP Diagnostics / Fix Review / Fix History** (deterministic, no AI; `docs/profiler/`) and **ETL Studio** (in progress).
`CLAUDE.md` holds the detailed developer notes per area; `README.md` is the user guide; `docs/migration/` documents the migration engine.

Alerts open in a drawer from the bell on every page (`alert-center.js`); an ended session returns to the same page after sign-in (`LoginReturn`).

Azure Storage Command Center (`/Storage`, `Services/AzureStorage`):
- multi-account Blob Storage management, backup intelligence and retention;
- dry-run-first cleanups through Hangfire with administrator approval;
- audit. Guide: `docs/azure-storage/README.md`.

## Technology stack (do not add frameworks without a reason)
| Layer | Choice |
|---|---|
| Runtime | .NET 10, ASP.NET Core, Razor Pages (code-behind), minimal JSON APIs mapped in `Program.cs` |
| Front end | Plain JavaScript and CSS in `wwwroot` (no React, no bundler). Bootstrap 5. Diagrams are hand-written SVG. |
| Data | SQL Server via Microsoft.Data.SqlClient; EF Core for the application's own tables. No Dapper. |
| Jobs | Hangfire (SQL storage, schema `[HangFire]`), resolved from DI |
| Other packages | ClosedXML (Excel), MailKit, Cronos, DacFx, Azure.Storage.Blobs |
| Tests | xUnit (`tests/ReportScheduler.Tests`), LocalDB integration tests, Playwright (Python) browser QA in `tests/qa` |
| Hosting | IIS (in-process), Azure App Service, Docker |
| AI | Only the optional Anthropic key for VishAI/tuning features. **ETL Studio and the migration engine use no AI at runtime** (rules and metadata only). |

## Layout
```
src/ReportScheduler/          the only application project
  Program.cs                  DI, auth, Hangfire, endpoint mapping
  Data/                       AppDbContext, Entities.cs, DbBootstrapper (idempotent SQL, NOT EF migrations; runs its list twice), DbaMigrations
  Services/Migration/         migration engine: plan, connections, discovery, preflight, mover, scripts, executor, reconcile, runs API, compare tool
  Services/Etl/               ETL Studio: catalog, business keys, relationships, entity resolver, 9x->10x mapping, verification, CSV import, schedules, API (/api/etl)
  Pages/Migration/            DB Migration hub, wizard, runs, connections, compare
  wwwroot/js/migration*.js    migration UI; etl-studio.js (to be written)
tests/ReportScheduler.Tests/  unit + LocalDB tests (Migration*Tests.cs, MigrationAcceptanceTests.cs)
tests/qa/                     Playwright suites + qa_migration_env.py (scratch LocalDB databases)
docs/migration/               migration user guide, deployment, config examples
scripts/                      Start-VishAi.ps1, Reset-Login.ps1, Security-Scan.ps1, Update-Handoff.ps1
```

## Important decisions (keep them)
- **Application database is the single store** (schema `[rpt]`); schema changes need both the entity/`AppDbContext` change and an idempotent statement in `DbBootstrapper`.
- **Safety invariants** of reports, console, AI tuning and audit are listed in `CLAUDE.md` ("Safety invariants") and must not be weakened.
- **Migration engine**: two independent connections, no linked servers / OPENROWSET; every batch is staged in `#stg` and applied idempotently (UPDATE where different, INSERT WHERE NOT EXISTS; no MERGE); durable checkpoints; destination writes only after an approval tied to the plan hash; constraints never disabled; tables never created by the migration engine; dry run = one transaction rolled back at the end.
- **ETL Studio** builds on the migration engine: the entity resolver produces per-table key sets that run through the engine's `keys` selection mode, so preflight, approval, checkpoints, scripts and reconciliation are shared.
- Relationships followed by the resolver: declared foreign keys and approved ones only; inferred candidates need approval. Kinds: ownership (followed down), reference (only the referenced parent row), audit (CreatedBy-style, not followed unless a FK forces it).
- Access: administrators only for `/Migration`, `/api/migration`, `/Etl`, `/api/etl` (`ViewerAccess` deny prefixes plus a role check in every API filter).
- No git repository exists at the time of writing; handoff relies on these files and `CLAUDE.md`.

## Dependencies outside the code
- SQL Server LocalDB for integration tests; Python + Playwright for browser QA.
- Local application database on SQL Server `ACL-417` (`VishAiDB`), configured through user-secrets id `report-scheduler-6c1f2e7a` (values are never written here).
- No live Azure SQL Database / Managed Instance has been available for testing.
