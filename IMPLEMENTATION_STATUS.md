# IMPLEMENTATION_STATUS

Session handoff file 2 of 3. Update it at the end of every session or milestone (`scripts/Update-Handoff.ps1` refreshes the verification block automatically).
No secrets in this file.

## Completed (built, tested)
| Area | Notes |
|---|---|
| Reports, Backups, Monitoring, Alerts with evidence, DBA actions, Agent jobs, Database health, Site24x7, Insights, DBA Intelligence, Query Toolkit + Vault, Security investigation, users/roles, VishAI/Nexus, mobile | See `CLAUDE.md`; covered by unit tests and the Playwright suites in `tests/qa` |
| DB Migration menu (separate from Monitoring) | Hub, wizard (11 steps), runs, connections, compare databases |
| Migration engine | Modes script / direct / hybrid; idempotent batches; checkpoints and resume; transient retry and Azure throttling; adaptive batches; resource awareness; incremental by Change Tracking (with authorised deletes), rowversion, modified date, key range, filter; dry run (single rolled-back transaction); reconciliation; script packages with manifest and SHA-256 |
| Migration acceptance test | 10 related tables, > 1,000,000 rows at full size (`VISHAI_ACCEPTANCE=full`), crash after commit + resume without duplicates, incremental, scripts run twice, hybrid, dry run: passing |
| Knowledge-base document | Claude Doc with DB Migration chapter |

## Completed 2026-10-29: database-only sign-in, application shell, dashboard
| Area | Notes |
|---|---|
| Admin moved into the database | No configuration/hard-coded login path. `AdminProvisioner` copies a legacy `Admin:Username/Password` into `rpt.AppUsers` once at startup (never overwrites, never promotes). `AdminCli`: `dotnet ReportScheduler.dll admin provision / reset-password / verify / hash-password`. Last active administrator always protected. `AppUsers.SecurityStamp` (new column) ends other sessions on password/role/status change; resets void pending links. |
| SQL scripts | `sql/admin/Admin_Create_Or_Migrate.sql`, `Admin_Verify.sql`, `Admin_Password_Reset.sql`, `sql/admin/README.md` (execution order). Verified on LocalDB: create, re-run unchanged, Viewer not promoted, plain password refused, verify all PASS, reset + sign-in with the new password. Hash is passed through an environment variable because `sqlcmd -v` cuts values at `=`. |
| Login first | `/` redirects (Login / Dashboard), sign-in always opens `/Dashboard`, API without a session = 401 (`session.js` -> `/Login?expired=1`), logout notice, field validation, generic errors. |
| Shell and navigation | New `_Layout.cshtml` + `shell.css` + `sidebar.js`: logo, Dashboard first, groups Reports / Backups / Monitoring / DBA Intelligence / Query & audit / AI & Insights / Migration / Administration / Settings, collapsible groups and rail (remembered), phone drawer, active entry + parent open, header with title, breadcrumbs, user name and role, profile / change password / sign out. Visibility = `NavCatalog.CanSee` (same rules as the middleware). `docs/NAVIGATION-MAP.md` generated from code. |
| Dashboard | `/api/dashboard` (`DashboardApi`) with per-section states and permission filtering; `dashboard.js` (KPIs, servers needing attention, open alerts, DBA incidents, recent/upcoming report runs, recent backups, quick actions, refresh + last updated, auto-refresh). |
| List tables | `table-sort.js`: column sorting on every list table (type-aware, keyboard, aria-sort, remembered across redraws) and paging over 50 rows; `site.js`: `data-confirm`, double-submit guard. |
| ETL Studio tests | `EtlTests.cs` 13 pure tests + `EtlCsvSecurityLocalDbTests` (injection-like CSV stored as text, canary table intact, malformed blocked). CSV header detection fixed for a header with a missing name. |

## Completed 2026-10-29: SQL Profiler, SP Diagnostics, Fix Review, Fix History (no AI)
| Area | Notes |
|---|---|
| Menus | Four top-level sidebar entries right after Dashboard (`NavCatalog.Profiling`, `TopLevelFor`), Fix Review badge (`/api/profiler/badge`). Viewer/Operator: no access; custom roles: `view.profiler`, `profiler.capture/analyze/edit/review/deploy/rollback`, each checked in its endpoint (`ProfilerRights`). |
| Schema | Versioned migration `prof-001-profiler` in `Data/DbaMigrations.cs` (13 tables `rpt.Profiler*`), EF mapping in `AppDbContext`, entities in `Data/ProfilerEntities.cs`. |
| Capture | `Services/Profiler/XeSession.cs` (DDL builder, ring-buffer parser), `CaptureService.cs` (discovery, start/poll/stop, cleanup, retention, `ProfilerCollector` hosted service with lease and recovery), `CallGrouper.cs` (activity + module stack grouping, statuses, entity matching). Server-scoped sessions on SQL Server/MI, database-scoped on Azure SQL Database. |
| Diagnostics | `SpRules.cs` (25 rules, `docs/profiler/RULE-CATALOG.md` generated), `Diagnostics.cs` (evidence loader: definition, metadata, plan cache, Query Store, system_health deadlocks, captured calls). |
| Fixes | `SpFixes.cs` (AST transformations SPD001 NOCOUNT, SPD002 YEAR() range; candidate validation), `SpModule.cs` (normalised hashes, ALTER scripts, diff), `FixWorkflow.cs` (state machine), `FixService.cs` (candidates, checks, review, apply with live-hash check, verification, accept, rollback), `FixTestRunner.cs` (comparison on non-production copies, Hangfire `ProfilerTestJob`). |
| Instrumentation | `EntityTagging.cs`: `EntityTag.Begin(...)` + `EntityTagCommandInterceptor` (comment tag for text commands, CONTEXT_INFO for procedures). |
| UI | `Pages/Profiler/{Index,Diagnostics,Review,History}.cshtml`, `wwwroot/js/profiler*.js`, `wwwroot/css/profiler.css`. |
| Scripts and docs | `sql/profiler/sqlserver-setup.sql`, `azure-sql-database-setup.sql`, `cleanup.sql`, `samples/sample-database.sql`, `samples/sample-workload.ps1`; `docs/profiler/README.md`. Setup script run on LocalDB: profiler login can create/read/drop sessions, cannot ALTER or read data; deploy login can ALTER only. |
| Simplified (same day) | Scope optional (default: every procedure of the database), ad-hoc SQL option, execution path per call, Profiler link on every database tab that starts tracing, call-specific Analyze and fixes (call parameters as test case, automatic test), Approve and apply with a backup procedure, migration `prof-002-paths-calls-backups`. |
| Tests | `ProfilerTests.cs` (pure), `ProfilerLocalDbTests.cs` (7 on LocalDB with real Extended Events), `ProfilerDocsTests`; browser `tests/qa/qa_profiler.py` 81/81, `qa_shell` 45/45, `qa_smoke` 79/80 (the known `/Dba/Instance?id=0` 404 on a database without servers), `qa_responsive` 5/5. |

## Completed 2026-10-31: ZnodeUpgrade simple flow (`Services/ZnodeUpgrade`, `/ZnodeUpgrade`), replaces the 2026-10-30 planner
- One page: Database (instance, database, Check Version with exactly `SELECT TOP 1 VersionName, Descriptions FROM ZnodeMultifront ORDER BY 1 DESC;`, one record shown) → Upgrade (Order | Select | Script Name | Status, gap checks, skip with reason, run-only batch exclusions, summary above Start Upgrade, "Running Step n of m — file", stop on first error with failed script/error/line/SQL around it, View/Edit Script, Retry After Fix with a validated scope, Ignore This Change & Continue with confirmation + reason, Stop Upgrade) → Result (previous/current version re-read, completed/failed/skipped/pending, Changes Not Applied with CSV/HTML/zip downloads). Collapsible shared script library (upload many, Step order ▲▼, enable/disable, From/To detected or set by hand, View/Edit = new immutable revision with SHA-256).
- Code: `ZupText.cs` (query, reader), `ZupLogic.cs` (pure rules), `ZupExecutor.cs`, `ZupService.cs` (library, runs, retry/ignore/stop, reports, job), `ZupApi.cs`; `ZupPlanner.cs` and `ZupVersion.cs` removed, guard detector removed from `ZupScriptAnalysis.cs`. Migration `zup-002-script-library-revisions` (replaces an undeployed zup-002 draft).
- Tests: `ZnodeUpgradeTests` (25 pure), `ZnodeUpgradeLocalDbTests` (10 on disposable LocalDB databases): exact query and single record, shared library reused by two projects, configured order + GO/session state, immediate stop, retry with a new revision without re-running committed batches, ignore with confirmation/reason, transaction rollback blocks a batch-only ignore, run-only exclusion, concurrent runs (index + app lock), final version unavailable, version checkpoint. Full suite 1407/1407 (2026-10-31).
- Same day: role-based access (administrators set up the library; custom roles with `znode.run` choose scripts and run, `view.znode` look) and uploads of any number of files (one request per file, 50 MB each). Tests +2 (rights/middleware, 25 files incl. a 12 MB one). Then: same-name upload asks to replace (one text kept, run history preserved) and drag-and-drop ordering (test +1, ZnodeUpgrade 38/38). Then: lists load metadata only (the library held 103 MB of SQL plus 124 MB of copied text in AnalysisJson; migration zup-003 empties it), uploads placed by version + Arrange by version + drag in the Upgrade list, executor handles the real scripts' SET NOEXEC ON guard (tests: ZnodeUpgrade 40/40, full suite 1412/1412). Then: time estimate (per script, total, live time left), database facts + advice before Start, generic table search removed from the module (ZnodeUpgrade 42/42, full suite 1414/1414). Then: optional backup (folder or Blob URL) and restore from URL/path with read-first, ETA and live progress (zup-004; ZnodeUpgrade 46/46; LocalDB backup+restore new+replace tested; Blob URL path only pinned by SQL text tests, no Azure storage here; full suite 1418/1418). Deployed to Docker as vishai:2026-10-31-znode-roles.
- Not verified: real Znode 9.x/10.x scripts and databases; browser QA after the rebuild.

## In progress: ETL Studio (`Services/Etl`, `/api/etl`)
Backend written and compiling; pure parts and CSV security covered by tests (2026-10-29); no UI yet.
| Component | File | State |
|---|---|---|
| Persistence (`rpt.EtlRelationships`, `EtlKeyProfiles`, `EtlMappingProfiles`, `EtlVerificationRuns`, `EtlCsvImports`, `EtlSchedules`, `EtlSettings`) | `Data/Entities.cs`, `AppDbContext.cs`, `DbBootstrapper.cs` | done, untested |
| Catalog reader (defaults, checks, unique keys, cascades, compatibility level) | `Services/Etl/Catalog.cs` | done, untested |
| Business-key discovery + validation, saved approvals | `Catalog.cs` (`KeyDiscovery`, `EtlStore`) | done, untested |
| Relationship discovery (verified FK / configured / inferred / rejected; ownership / reference / audit) | `Catalog.cs` (`RelationshipDiscovery`) | done, untested |
| Engine `keys` selection mode (exact rows; direct, scripts, reconcile, preflight) | `Services/Migration/*` | done, untested |
| Row-level entity resolver (root selection TOP N / keys / range / date / filter / all; ownership down, references up, missing parents, cycles, limits) | `Services/Etl/EntityResolver.cs` | done, untested |
| Entity plan builder, 9x->10x schema mapper and mapping profiles | `Services/Etl/Mapping.cs` | done, untested |
| Row count and data verification (+ history, CSV/Excel export, FK orphans, row-level) | `Services/Etl/Verification.cs` | done, untested |
| CSV Import Studio (streaming parser, mandatory validation and security scan, type inference, CREATE TABLE, import job) | `Services/Etl/CsvImport.cs` | done, untested |
| Schedules (Hangfire recurring, approval tied to plan hash) and settings | `Services/Etl/EtlServices.cs` | done, untested |
| API `/api/etl/*` | `Services/Etl/EtlApi.cs` | done, untested |
| UI (13 tabs, guided flow, dependency graph, diagram designer) | `Pages/Etl/Index.cshtml`, `wwwroot/js/etl-studio.js` | **not started** |
| Navigation tile / menu entry for ETL Studio | `Pages/Shared/NavCatalog.cs` | **not started** |

## Known issues and limits
- SQL Profiler: Azure SQL Database (incl. Hyperscale) and Managed Instance were not available; the database-scoped DDL and reader are covered by unit tests of the generated text only. Automated fixes exist for two rules (SPD001, SPD002); everything else is a reviewed manual candidate by design.
- No live Azure SQL / Managed Instance / Entra / private endpoint testing has been possible.
- CDC is detected and recommended but not executable.
- CSV append into an existing table without the `_ImportRowNumber` column is not idempotent if the process dies between a batch commit and its progress record.
- `DbaPerfLocalDbTests` deadlock test was fragile when the LocalDB instance held deadlocks from earlier runs (fixed by filtering on the test's own database).

## Last verification
<!-- HANDOFF:VERIFY:BEGIN -->
- 2026-10-31 07:58 build: Build succeeded. | 0 Error(s)
- 2026-10-31 07:58 tests: Passed!  - Failed:     0, Passed:  1407, Skipped:     0, Total:  1407, Duration: 9 m 48 s - ReportScheduler.Tests.dll (net10.0)
- Most recently changed files:
  - docs\znode-upgrade\README.md (2026-10-31 07:46)
  - tests\qa\qa_znode_upgrade.py (2026-10-31 07:46)
  - tests\ReportScheduler.Tests\ZnodeUpgradeTests.cs (2026-10-31 07:44)
  - tests\ReportScheduler.Tests\ZnodeUpgradeLocalDbTests.cs (2026-10-31 07:44)
  - src\ReportScheduler\Pages\Shared\NavCatalog.cs (2026-10-31 07:37)
  - src\ReportScheduler\wwwroot\css\znode-upgrade.css (2026-10-31 07:37)
  - src\ReportScheduler\Pages\ZnodeUpgrade\History.cshtml (2026-10-31 07:37)
  - src\ReportScheduler\wwwroot\js\znode-upgrade.js (2026-10-31 07:37)
  - src\ReportScheduler\Pages\ZnodeUpgrade\Index.cshtml (2026-10-31 07:34)
  - src\ReportScheduler\Services\ZnodeUpgrade\ZupApi.cs (2026-10-31 07:33)
  - src\ReportScheduler\Services\ZnodeUpgrade\ZupService.cs (2026-10-31 07:28)
  - src\ReportScheduler\Services\ZnodeUpgrade\ZupExecutor.cs (2026-10-31 07:25)
<!-- HANDOFF:VERIFY:END -->
