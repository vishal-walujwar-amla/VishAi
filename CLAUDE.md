# CLAUDE.md

## Session handoff (read first)
Every session starts by reading `PROJECT_CONTEXT.md`, `IMPLEMENTATION_STATUS.md` and `NEXT_STEPS.md` at the repository root, checking `git status` / recent commits (no repository exists yet: compare file timestamps instead), and verifying the existing code before changing it. Continue the first unfinished task in `NEXT_STEPS.md`; do not rebuild completed features or overwrite unrelated changes.
At the end of every session or milestone, update those three files (what was completed, what is partial, test results, known issues, next tasks with paths, commands and acceptance criteria) and run `powershell -NoProfile -File scripts/Update-Handoff.ps1` (refreshes the verification block; fails if a handoff file looks like it contains a secret). Never put API keys, passwords, tokens or connection strings in these files. GitHub Copilot follows the same rules through `.github/copilot-instructions.md`.

VishAi / Report Scheduler: an ASP.NET Core 10 Razor Pages app (Hangfire + EF Core + SQL Server) that fills the "no SQL Agent on Azure SQL" gap. It has three feature areas:

1. **Reports**: scheduled read-only SQL queries emailed as HTML/Excel/CSV.
2. **Backups**: scheduled database backups to Azure Blob Storage (`.bacpac` export for Azure SQL DB, COPY_ONLY `.bak` for SQL Server / MI), with an emailed time-limited download link.
3. **Monitoring**: fleet health polling, DBA panels, guarded query console, alerts, AI (Claude) tuning advice, and change/delete audit.

`README.md` is the user-facing doc (setup, settings, safety model, troubleshooting). Read it before changing behaviour. It is not repeated here.

## Layout

```
src/ReportScheduler/            the only app project (net10.0, namespace ReportScheduler)
  Program.cs                    all DI wiring, Hangfire, cookie auth, security headers, endpoint mapping
  Data/                         AppDbContext, Entities.cs, DbBootstrapper (idempotent schema), schema [rpt]
  Services/                     report + backup pipeline, email, scheduling, SQL safety, encryption
    Monitoring/                 MonitorService/Queries, FleetCollector (hosted poller), QueryConsole + ConsoleGuard,
                                Alerts/, Actions/ (DBA actions), Ai/ (ClaudeClient, TuningAdvisor, validators), Audit/ (change audit)
    Insights/                   AI Query Assistant, Data Quality Monitor, Performance Advisor (see "Insights" below)
    Users/                      UserService (accounts, roles, lockout), ViewerAccess (read-only rules), PrefsApi (per-user tile layout)
    Monitoring/DatabaseHealth.cs  database list with size and health verdict for SQL Server, Managed Instance and Azure SQL
  Pages/                        Razor Pages (Reports, Databases, Backups, Monitor, Insights, Configure, Dashboard, Login)
    Shared/NavCatalog.cs        the single list of launch tiles; drives the home page, the "All tools" menu and the hub pages
    Admin/                      Users & roles, Application database (administrators only)
  wwwroot/js/tile-layout.js     drag to reorder and S/M/L/XL sizing for any grid with data-layout-key; databases.js, agent.js are the database and Agent job views
  wwwroot/js, css               plain JS/CSS, no bundler
tests/ReportScheduler.Tests/    xUnit; Fakes.cs holds shared test doubles
sql/                            least-privilege login scripts (readonly reporting user, monitoring login)
deploy/                         deploy-azure.ps1 (App Service), iis-setup.ps1 + IIS.md, README.md
Dockerfile                      Linux container build
publish/                        generated publish output (publish/iis is the IIS build). Do not edit.
```

There is no `.sln` file and no git repo at the moment. `bin/`, `obj/` and `publish/` are build output. Ignore them when searching.

## Commands

```bash
# run (needs a scheduler DB connection string and admin password)
cd src/ReportScheduler
dotnet user-secrets set "ConnectionStrings:SchedulerDb" "Server=...;Database=ReportScheduler;..."
dotnet run -- admin provision --user admin   # once: creates the administrator in rpt.AppUsers (no config login exists)
dotnet run                      # https://localhost:7180, http://localhost:5180 (Development)

# tests
dotnet test tests/ReportScheduler.Tests
dotnet test tests/ReportScheduler.Tests --filter "FullyQualifiedName~AlertTests"   # single class

# publish
dotnet publish src/ReportScheduler -c Release -o ./publish
docker build -t vishai .
```

Note: the test project's `bin/` contains both net8.0 and net10.0 outputs, but the current target is net10.0.

Tests whose names end in `LocalDbTests` (`FleetCollector`, `DbaActions`, `ChangeAudit`) run against a real SQL Server LocalDB instance. They need LocalDB installed, so expect failures on machines without it. The rest use EF Core InMemory and fakes.

## Architecture notes

- **Scheduler DB is the single store.** Report definitions, history, backup config, monitor samples/alerts/audit, AI settings, Data Protection keys live in schema `[rpt]`. Hangfire storage lives in `[HangFire]`. Both are created on startup. `DbBootstrapper.EnsureSchemaAsync` is hand-written idempotent SQL, **not EF migrations**. A new entity or column needs both the `Entities.cs`/`AppDbContext` change and a matching idempotent statement in `DbBootstrapper`.
- **Hangfire jobs** are resolved from DI (scoped): `ReportJob`, `BackupJob`, `TuningJob`, `ChangeAuditJob`, `DbaActionJob`. `ScheduleManager` syncs recurring jobs with the DB (`SyncAllAsync` runs at startup). Jobs must be idempotent and survive host shutdown (a backup records "Interrupted" and Hangfire re-queues it).
- **Report pipeline**: `ReportJob` → `ReportExecutor` (multi result set, row cap, always-rolled-back transaction) → `ReportRenderer` (HTML/ClosedXML/CSV) → `EmailSender` (MailKit SMTP or SendGrid API). SMTP settings are stored in the DB and configured on the Configure page.
- **Secrets**: target connection strings and SMTP/API keys are encrypted with ASP.NET Core Data Protection (`ConnectionProtector`). Keys persist in `[rpt].[DataProtectionKeys]`, application name `ReportScheduler`. Changing the app name or losing the table makes stored secrets unreadable.
- **Monitoring**: `FleetCollector` (a `BackgroundService`) polls every `Monitor:PollSeconds`, and `FleetState`/`MetricsStore` hold in-memory state and history. `AlertEngine` evaluates `AlertRules`. UI pages call JSON endpoints from `MonitorApi`/`AlertsApi`/`DbaApi`/`BackupApi` (minimal APIs mapped in `Program.cs`) using `wwwroot/js/*.js`. Queries are platform-aware (SQL Server vs Managed Instance vs Azure SQL DB) in `MonitorQueries.cs`.
- **Auth**: cookie login against `rpt.AppUsers` only (`UserService`, `LoginThrottle` for lockout). **There is no configuration/hard-coded admin login**: `AdminProvisioner` copies a legacy `Admin:Username/Password` into the table once at startup (never overwrites, never promotes), and `AdminCli` (`dotnet ReportScheduler.dll admin provision|reset-password|verify|hash-password`) maintains accounts; SQL equivalents in `sql/admin/`. Cookies carry `uid` and `stamp` (`AppUser.SecurityStamp`, rotated on password/role/status change) and are re-validated every 30 s; uid 0 is never valid. `/` (`Index`) only redirects (Login when signed out, Dashboard when signed in); sign-in always opens `/Dashboard` (ReturnUrl ignored). Anonymous pages: `/Index`, `/Login`, `/Error`, `/AccessDenied`, `/Account/SetPassword`, `/Account/Forgot`. API calls without a session get `401` (not a redirect) and `session.js` sends the browser to `/Login?expired=1`. `/hangfire` uses `HangfireDashboardAuthFilter`. `/healthz` is anonymous.
- **Shell** (`_Layout.cshtml`, `shell.css`, `sidebar.js`): signed out = plain frame, no menus. Signed in = left menu (logo, Dashboard first, groups from `NavCatalog.SidebarFor`, collapsible groups and desktop rail remembered in localStorage, phone drawer) and a header (title, breadcrumbs from `NavCatalog.Locate`, bell, theme, account menu). Menu visibility is `NavCatalog.CanSee`, which uses the same `ViewerAccess`/`RoleAccess` rules as the middleware; `ShellNavigationTests` fails if a visible entry would be refused. `docs/NAVIGATION-MAP.md` is generated (`VISHAI_WRITE_DOCS=1 dotnet test --filter NavigationMapDocTests`).
- **Dashboard**: `/api/dashboard` (`DashboardApi`) returns only the sections the person may open, each `ok` / `unavailable` / `error`; `dashboard.js` renders text only (no HTML from data) and refreshes every minute while visible.
- **List tables**: `table-sort.js` makes every `main table.table` sortable (click/Enter on a header; numbers, units, dates, text; `data-sort` on a cell, `data-no-sort` to opt out) and pages tables over 50 rows, cooperating with the table search in `va-nav.js`. `site.js` adds `data-confirm` and a double-submit guard for POST forms (`no-once` opts out).
- **Forwarded headers** are opt-in (`Hosting:BehindProxy=true` or `ASPNETCORE_FORWARDEDHEADERS_ENABLED`). Enabling them on a directly exposed host lets clients forge IPs and dodge the lockout.

## Accounts, roles and the application database

- **Application database.** The console stores everything in its own SQL Server database (schema `[rpt]`, Hangfire in `[HangFire]`). Locally that is `VishAiDB` on `ACL-417`, set through user-secrets (`ConnectionStrings:SchedulerDb`, with the old Azure string kept as `ConnectionStrings:SchedulerDb_AzureBackup`). Never commit these. `/Admin/Database` shows each table, what it stores and which page manages it.
- **Accounts** (`AppUsers`, `UserService`): PBKDF2 hashes, 10+ character passwords with a letter and a digit, lockout after 5 wrong passwords for 10 minutes, names compared case-insensitively. `admin` is an ordinary row (see Auth above). The last active administrator can never be disabled, demoted or deleted. A password reset also voids pending invitation/reset links. A cookie is re-checked against the database every 30 seconds, so disabling or demoting someone takes effect almost at once.
- **Roles.** `Admin` can do everything. `Viewer` is read-only, enforced for every request by the middleware in `Program.cs` using `ViewerAccess.IsAllowed` (deny prefixes plus a short list of allowed writes: logout, own password, own layout, starting a scan, refresh). Anything new that changes data or exposes data rows must be added to `ViewerAccess` and marked `AdminOnly` in `NavCatalog` (a unit test fails if a denied page still has a visible tile). Hangfire's dashboard is administrators only.
- **Per-user preferences** (`UserPreferences`, `/api/prefs/{key}`): small JSON documents such as tile layouts, keyed per user.

## Tile layout customization

Any grid with `data-layout-key="<key>"` whose children carry `data-tile-id` becomes customizable: **Customize layout** (drag, or the ◀ ▶ buttons, plus S/M/L/XL). Layouts are saved in the browser immediately and for the signed-in user in the database, and restored on any browser. Mark secondary content in a tile with `va-hide-s` to hide it at size S. Pages that rebuild their tiles (the Command center) must call `VATiles.init()` afterwards and skip rebuilding while `VATiles.isEditing(key)` is true. Sizes: S compact, M normal, L two columns, XL three.

## Monitoring depth

- **Ignored databases** (`AlertThresholds.IgnoredDatabases`, default `ReportServer*, rsvr_*`: the Reporting Services catalogs on these servers are named `rsvr_*`; edited on Monitor & AI settings, and a value saved earlier overrides the default, so change it there): left out of the backup, database-state and log alerts through a sanitized `__IGNORE__` derived table in the fleet queries (`MonitorQueries.Get(key, platform, ignoreList)`), and shown as "ignored" on the database lists. The pattern text is reduced to `[A-Za-z0-9_%$#@. -]` so it can never break out of its SQL literal.
- **Database health** (`DatabaseHealthService`, `/api/monitor/dbhealth`, `/Monitor/Databases` and a tab on every server): SQL Server and Managed Instance read `sys.databases` plus `msdb` backup history; Azure SQL connects to `master` so the whole logical server is listed with tier, limits and recent usage (`sys.resource_stats`), and falls back to the single connected database, saying why, when the login cannot open master. `Assess` is the pure health verdict (backup age, log backups, log fullness, CHECKDB, risky options, Azure limits).
- **Azure SQL connected to `master`** watches the whole logical server: `MonitorQueries.FleetKey` swaps the per-database fleet queries for the `...Master` variants, which summarise every database from `sys.resource_stats` (worst CPU/IO/workers, fullest storage per database, totals, ignore list applied). `sys.dm_db_resource_stats` and `sys.database_files` do not exist in master, so the normal Azure queries return nothing there. The tile carries `azure_scope = server`. A test runs these queries against a stand-in table because only Azure has the real view.
- **RPM (requests per minute)** is `RateTracker` (batch requests counter, exact rate x 60, restart-safe) applied to every poll; it is a tile KPI, a dashboard chart, and the "busiest by RPM" fleet card. SQL Server and Managed Instance read `Batch Requests/sec`. Azure SQL Database exposes the same counter for the host or elastic pool the database lives on (per-database it only has `Transactions/sec`). Connected to `master`, the login cannot read counters there, so the poller reads it from the busiest database (`busiest_db` from `fleetCoreMaster`, source shown as `rpm_source`). LocalDB has no performance counters at all, so RPM is unit-tested through `RateTracker` with exact numbers.
- **Azure DBA** (category "Azure SQL" in the Actions tab): `az_firewall_add/remove` (sp_set_firewall_rule, refuses an allow-everything rule, IPv4 validated), `az_auto_tuning`, `az_scale` (service objective or elastic pool; disruptive), `az_max_size`, `az_copy_db`, `az_entra_user` (no password stored), `az_role_member`. All run through the same preview, confirm, audit path; server-level ones run in `master`. The Health check tab also runs six server-level checks in master (`AzureServerChecks`: open firewall and "Allow Azure services", elastic pool pressure, databases near their size limit, hot databases over 24 h, failed connections, database states) whose findings carry a pre-filled fix action. Killing a session now connects to the session's database (Azure needs that). Azure-only DDL cannot be parsed on a box SQL Server, so those statements are pinned by exact-text tests and were previewed (never executed) against real Azure servers.
- **SQL Agent** (`agent.js`, panels `agentJobsFull` / `agentStatus`, `fleetAgent` metrics): jobs with schedule, last and next run; Run, Stop, Enable, Disable go through the existing DBA action dialog (preview the T-SQL, server must allow changes, audited). A stopped Agent raises a warning. Not available on Azure SQL Database.
- **Azure SQL panels** (group `Azure`: tier and limits, resource use, 24 h usage of every database, elastic pools, connections and failures, firewall, automatic tuning, geo-replication) are only listed on Azure platforms. They could not be run against a live Azure server here; every query is syntax-checked by a test and failures show as a panel error.
- The instance page hides panels that do not exist on the server's platform.

## Site24x7 detail (Services/Site24x7/Site24x7Details.cs, site24x7.js)

- `/api/monitor/site24x7/monitor/{id}` and `/overview` read the Site24x7 reports live (`MonitorReports`, `AccountReports`), each on its own (`Site24x7Section` with ok/error); `data` is passed through unmapped and rendered generically by `site24x7.js` (`render`: tables for record lists, key/value for objects, a trend chart only for point series of at most 3 fields). Monitor ids must be digits (`IsMonitorId`). Read-only GETs. `fake_zoho.py` serves these for `qa_site24x7.py`.

## Database project (database/VishAiDb)

- SDK-style SQL project (Microsoft.Build.Sql 2.3.0, target Sql130) with one file per `rpt` table, extracted with sqlpackage from a database the app created. The app's bootstrapper stays the source of truth; refresh the files after schema changes (see `database/README.md`).

## Insights (Services/Insights, Pages/Insights, wwwroot/js/insights.js)

- **Navigation is tiles.** Add a tool by adding one `Tile` to `NavCatalog.All`; the landing page (`lp-tile`), the navbar "All tools" mega menu, the Dashboard and the Command center all render from it through `_ToolTiles.cshtml`. `NavigationTests` fails if a tile points at a page that does not exist.
- **AI Query Assistant** (`QueryAssistant`): plain English to one read-only SELECT. The model gets table/column names from `SchemaCatalog` (never data). The app, not the model, decides `Safe` (`CheckReadOnly` via `ConsoleGuard`) and `Valid` (compiled with `sp_describe_first_result_set`); unsafe SQL is shown but cannot be run. Modes: generate, refine, explain, fix. Runs go through the guarded console, so they are read-only and audited.
- **Data Quality Monitor** (`DataQualityService`): rule-based, no AI. Whole-schema metadata checks, orphan checks (only untrusted keys plus implied keys, because trusted keys cannot have orphans), bounded column profiling (`Monitor:QualitySampleRows`), freshness, and user rules (`DataQualityRules`, one read-only SELECT, streamed and rolled back by `CountRuleAsync`). Findings carry counts and column names, never values.
- **Performance Advisor** (`PerformanceAdvisor`): rule-based review from the monitoring panels plus three catalog queries (duplicate indexes, unindexed foreign keys, heaps). Proposes scripts but never runs them. Queries touching `sys.*` are ignored, and query text is stored with literals redacted.
- Quality and advisor runs are `InsightRun` rows executed by `InsightJob` on Hangfire and polled by the browser. Both modules share one score model (100 minus weighted findings, capped at 40 per category).
- `InternalsVisibleTo ReportScheduler.Tests` is set in the csproj so tests can reach internal helpers.

## DBA Intelligence (Services/Dba, Pages/Dba, wwwroot/js/dba-intel*.js, sql/dba, docs/dba)
- Pipeline: collector -> `Dba*` tables -> pure engines (`BackupComplianceEngine`, `DiskEvaluator`) + `PolicyResolver` -> findings (`DbaEvaluationService`) -> incidents (`DbaIncidentManager`) -> outbox (`DbaOutboxDispatcher`) -> providers. No LLM in the core path.
- Schema: versioned migrations in `Data/DbaMigrations.cs` (never edit an applied migration; add `dba-00N-...`). Tables are created by SQL, not EF; EF maps them in `AppDbContext`.
- Monitoring is OFF per connection (`DbaTargetProfile.MonitoringEnabled`). Collectors are read-only. Never enable a real production connection while testing.
- Status is computed in one place (`DbaStatusService`). Healthy must be earned; stale/partial/permission/unreachable are their own states. Stale evidence HOLDS findings (never clears them).
- Roles: Admin, Operator (incident desk), Viewer. Add new paths to `ViewerAccess` (`DbaStaffOnly`, `OperatorWrites`) AND check the role inside the endpoint. API class is `DbaIntelApi` (`DbaApi` is the older DBA-actions API).
- Phases 2-3: perf/blocking/deadlock/query/index/config collectors (`DbaPerfCollection`), advisories are `DbaRecommendation` rows (never alerts), Azure (`DbaAzure`), baselines (`DbaBaseline`), phone providers (`DbaMessaging`: one outbox row per number, `SendResult.Permanent`), digests (`DbaDigest`), pools/workers (`DbaScheduler`, `Dba:Pools/RunCollectors/RunDispatcher`, `src/VishAi.Collector`). Status and resume steps: `docs/dba/IMPLEMENTATION-STATUS.md`.
- Rule ids/versions live in `RuleIds` + `DbaRuleCatalog`; `docs/dba/RULE-CATALOG.md` is generated (`VISHAI_WRITE_DOCS=1 dotnet test --filter DbaDocsTests`).
- Tests: pure engines are unit-tested; pipeline tests use a scratch LocalDB database (`DbaKit` in `DbaPipelineTests.cs`) with a controllable clock; `[Collection("LocalDb")]` on LocalDB classes. Status/resume notes: `docs/dba/IMPLEMENTATION-STATUS.md`.

## Testing notes

- `InsightsTests.cs` has pure unit tests plus `InsightsLocalDbTests`, which seed a scratch database with planted problems on LocalDB and check the scans find them. Use one in-memory store per test (`UseInMemoryDatabase` inside the lambda creates a new database for every context) and one `ConnectionProtector` for both writing and reading targets.
- Browser QA was done with Playwright (Python) against the app running on LocalDB with `Ai__BaseUrl` pointed at a fake Anthropic server. To run the app locally on LocalDB: set `ASPNETCORE_ENVIRONMENT=Development` (user-secrets only load in Development) and override `ConnectionStrings__SchedulerDb`.
- All LocalDB test classes carry `[Collection("LocalDb")]` so they run one at a time: in parallel they starve each other and the poll tests fail at random. Keep that attribute on any new LocalDB test class.
- `MonitoringDepthLocalDbTests` syntax-checks every query in the library for every platform with `SET PARSEONLY` (parameters declared first), which is how the Azure-only views are guarded without an Azure server.
- A test about "quiet" versus "loud" monitoring must set its own thresholds: the machine running the tests may already have a full disk or busy memory.
- A rare, unexplained one-off failure in a LocalDB poll test (a different one each time) was seen a few times; five consecutive full runs passed afterwards.

## Safety invariants (preserve these)

- Report queries pass `SqlSafety` (blocked keyword list in `Reporting:BlockedKeywords`; comments, string literals and `[names]` are ignored) and run in a rolled-back transaction. Do not weaken either.
- Query console (`ConsoleGuard`, `QueryConsole`) is read-only by default. Writes need both the server's **Allow changes** flag and a per-run checkbox. `SHUTDOWN`, `xp_cmdshell` and `DROP DATABASE` are always refused. Every run, including refused ones, is written to `MonitorAudit`, and the app offers no way to delete audit rows.
- AI tuning: model output is untrusted. `TuningScriptValidator` whitelists single statements (CREATE INDEX, UPDATE STATISTICS, ALTER INDEX REBUILD/REORGANIZE, Query Store force/unforce, `sp_recompile`, with bracketed `[schema].[object]` names) and re-validates at apply time. `LiteralRedactor` replaces string/number literals with `?` before text is sent to the API. Never send table data.
- Change-audit reports contain customer data and are stored encrypted.
- Never commit secrets to `appsettings*.json`. Use user-secrets or `Section__Key` environment variables.

## Configuration

Key settings: `ConnectionStrings:SchedulerDb`, `Admin:*`, `Reporting:*`, `Backup:*` (`Backup:TempPath` is where BACPAC/staging files land), `Monitor:*`, `Ai:ApiKey`/`Ai:BaseUrl`, `Hosting:BehindProxy`. The options classes are in `Services/Options.cs` and the monitor options are in the Monitoring folder. The README has the full table.

## Conventions

- C# with `Nullable` and `ImplicitUsings` enabled, file-scoped namespaces, `sealed` classes, XML `<summary>` on non-obvious types. Comments explain *why*, not what.
- Razor Pages use code-behind (`*.cshtml.cs`). Some Monitor pages are view-only and are driven by JS plus the JSON API.
- Pin patched versions of transitive packages in the csproj when a security advisory applies (see the existing Newtonsoft.Json and Pkcs pins).
- Add tests in `tests/ReportScheduler.Tests` next to the related area, using `Fakes.cs` doubles (for example the Claude client fake) rather than live services.

## Deployment

- **Azure App Service**: `deploy/deploy-azure.ps1` (supports `-DryRun`). **Always On must be enabled** or scheduled jobs won't fire.
- **IIS**: `deploy/IIS.md` and `deploy/iis-setup.ps1`. It needs the .NET 10 Hosting Bundle and IIS Application Initialization. The app uses in-process hosting via `web.config`.
- **Container**: the `Dockerfile` installs ICU and tzdata, sets `Hosting__BehindProxy=true`, and needs a volume at `/data/tmp` for backup staging. Set min replicas to 1 on Container Apps.
- Multiple instances are safe (Hangfire SQL locks) if they share the scheduler DB and the Data Protection keys.

## Query Toolkit, Server Vault, Security investigation (Services/Toolkit, Pages/Tools, Services/Monitoring/Audit)

- **Query Toolkit** (`/Tools/Toolkit`, `toolkit.js`, `toolkit-fab.js`): built-in read-only library (`QueryToolkitCatalog`, a test fails if an entry would be refused by `ConsoleGuard`) plus admin-managed tabs (`ToolkitTabs`, `ToolkitQueries`, `ToolkitStore`). Tabs can be added, renamed (the built-in library tab too, never removed) and removed. Entries are scripts or http(s) links; links are never fetched or run.
- **Import** (`ToolkitImporter`): `.xlsx`/`.csv` posted as the raw request body (no form binding, so no antiforgery metadata), `preview` then `commit`; also `POST /api/toolkit/import/rows` for rows read by another tool. Every cell goes through `Scrub` first (passwords, `-P x`, SAS `sig=`, SendGrid keys, storage keys, password hashes, secrets left in `--` comments); rows that are only a login are dropped; rows cut short by the caller (`truncated`) are refused. Same title in the same tab is updated, never duplicated. Scripts that contain write keywords are flagged `changes` and still only run through the guarded console (Allow changes + the server's gate); multi-server runs are always read-only.
- **Server Vault** (`ServerVault`, `VaultServers`, `VaultGrants`): administrators only to add or change; others see only the sheets (9x, 10x, any name) they were granted, and may run and/or reveal passwords only if granted. Passwords are encrypted with Data Protection, never in a list response, and every reveal is audited. SQL logins only (a Windows login would run as the app's identity). `ViewerAccess` lets `/api/toolkit` writes through for granted non-admins; every handler checks the rights itself.
- **Query window**: one statement on one server (Allow changes available) or on up to 25 servers at once (read-only, each in its own DI scope because the audit writer is not thread-safe).
- **Security investigation** (`SecurityInvestigator`, `SuspicionRules`, tab on `/Monitor/Changes` and `/Monitor/Investigate`, `investigate.js`): read-only, one click, report not stored (downloaded as HTML/CSV). Signatures live in `SuspicionRules` and are unit-tested; a check that cannot run reports "not checked", never "clean".
- **Helper buttons** (`dock.js`, `dock.css`): Nexus, Toolkit and VishAI are draggable, remember their position (localStorage + `/api/prefs/helper-positions`), and right-click resets them.
- QA suites: `qa_toolkit`, `qa_toolkit_library`, `qa_investigate`, `qa_dock`, `qa_responsive` (no page may scroll sideways at 1366/1024/768/390 px; the cause once was `main` not shrinking beside the side menu).

## DB Migration (Services/Migration, Pages/Migration, wwwroot/js/migration*.js, docs/migration)

A **separate menu** (group `Migration` in `NavCatalog`, top-nav "DB Migration"), not part of Monitoring. Administrators only: `/Migration` and `/api/migration` are denied to every other role in `ViewerAccess`, and the API filter checks the Admin role. User guide and deployment notes: `docs/migration/`.

- **Pages**: `/Migration` (hub), `/Migration/Wizard` (11 steps: source, destination, tables, dependencies, mapping, strategy, mode, SQL preview, dry run, execute, reconcile), `/Migration/Runs`, `/Migration/Connections`, `/Migration/Compare` (the older comparison tool: records matched by business key, schema and procedures, row counts and leftover tables, module diagrams; `MigrationApi.cs`, `EntityModel.cs`, `SchemaModel.cs`, `RowCounts.cs`, `Diagram.cs`, `migration.js`).
- **Engine** (no linked servers; two independent connections, `Microsoft.Data.SqlClient` only):
  - `PlanModel` (plan, tables, options, validation, hash), `Connections` (`ConnectionSpec` builds a connection string and refuses injected settings, `MigrationConnectionStore` encrypts it, `EndpointResolver` resolves `m:`/`v:`/`c:` refs, `ConnectivityTester` with `Advise` for firewall/TLS/Entra/throttling), `Discovery` (`TrackingInfo`, `IncrementalAdvisor`, `DependencyOrder`, `TypeCompatibility`, `PlanDiscovery`), `Preflight` (`PreflightRunner`, `FilterGuard`).
  - `MoveSql` (`JobBuilder` -> `TableJob`; `SourceSql` key-range boundary/batch queries, `DestSql` staging DDL and the apply statement; `KeyCodec`), `Engine` (`TableMover`, `IRunStore`, `DryRunSession`), `Resilience` (`TransientErrors`, `RetryPolicy`, `AdaptiveBatch`, `ResourceGuard`), `ScriptGenerator` (Mode A package: files, manifest, SQLCMD, verify, streamed to disk), `Executor` (`ScriptExecutor` for Mode C and manual packages, `MigrationExecutor` orchestrator), `Reconcile` (streaming ordered merge), `MigrationService`/`MigrationJob`/`EfRunStore` (Hangfire job, approval rules, durable checkpoints), `MigrationRunApi` (wizard backend).
- **Invariants (keep them)**: the source is only read; a destination is written only for a run whose `ApprovedHash` equals the plan hash and which was approved by typing the destination database name (a dry run needs a passed preflight only and is rolled back); constraints and triggers are never disabled; tables are never created or altered; no `MERGE`; every batch is idempotent (stage in `#stg`, `UPDATE` where different, `INSERT ... WHERE NOT EXISTS`, then checkpoint) so retry, resume and a crash between commit and checkpoint cannot duplicate; the upper bound of an incremental table is fixed when the table starts; watermarks are per pair of databases and table and saved only after the table finished; deletes on the destination need `ApplyDeletes` in the plan **and** `AllowDeletes` on the run; credentials are encrypted and never logged, scripted or returned; a dry run holds one transaction for the whole run so children see the parents.
- **Identity**: `preserve` (IDENTITY_INSERT) or `remap` (new ids, rows matched by `NaturalKey`, child FK columns re-pointed by joining the source parent for its natural key and looking the new id up on the destination; no mapping table).
- **Tests**: `MigrationTests.cs` (compare tool), `MigrationEngineTests.cs` (pure engine tests, connectivity, dry run, datetime selection), `MigrationAcceptanceTests.cs` (10 related tables on LocalDB, fault injection, crash and resume, incremental by rowversion / modified date / key range / Change Tracking with deletes, script package run twice, hybrid, reconciliation; `VISHAI_ACCEPTANCE=full` makes the source hold more than one million rows). Browser QA: `tests/qa/qa_migration_env.py up|down` creates scratch databases (and `MigQaApp` for the app), then `qa_migration.py` (compare) and `qa_migration_wizard.py` (the wizard end to end). Never run `up` while the app runs against `MigQaApp`.
- **Not verified**: no live Azure SQL Database / Managed Instance / Elastic Pool / Hyperscale, Microsoft Entra sign-in or private endpoint was available; CDC is detected and recommended but not executable.
- `Migration:ScriptPath` and `Migration:KeepScriptDays` (see `MigrationOptions`). Tables: `rpt.MigrationConnections/Plans/Runs/RunTables/RunLogs/Watermarks/Modules`.
- `DbBootstrapper.EnsureSchemaAsync` now runs its statement list twice, because upgrade `ALTER`s for a column sit before some `CREATE TABLE` statements: on a brand-new database the first pass made the old shape and the second adds the newer columns (before this a fresh install needed one restart).

## VishAI progress (Services/Operations, progress.js) and smart duplicate checks (Services/Insights/DuplicateAnalyzer.cs)

- **Progress cards.** `progress.js` (every signed-in page) wraps `fetch`: any `/api/` call that runs longer than 1.2 s gets a card with what it is doing, elapsed time and time left. Labels come from a table in the script; callers can pass `vaLabel`/`vaKey` in the fetch init. Non-GET calls send `X-VishAi-Op: <id>`; an endpoint that calls `OperationTracker.BeginFor(http, name, label)` reports steps/percent (`OpScope.Report`), and the card shows them. Queued/running jobs (data quality, advisor, change audit, AI tuning, DBA action, backups) are read from their run tables by `GET /api/ops/active` (`OperationsApi`), so they appear on any page, even after a refresh, and the Hangfire job classes only add fine-grained progress through the tracker (`insight:{id}`, `audit:{id}`, `tuning:{id}`, `dba:{id}`).
- **Time left** is `Eta.Compute` (C#) and `eta()` in `progress.js` (same rule, pinned by tests on both sides): real percentage if the server has one, else the typical duration (median of the last runs, kept in this browser and in the server's memory, and from the run tables for jobs), and "taking longer than usual" once past it. No history means "no estimate yet", never a made-up number.
- To add progress to a new slow endpoint: take `OperationTracker` in the handler, `using var op = tracker.BeginFor(http, "<stable name>", "<label>")`, call `op.Report(step:, total:, message:)`, `op.Fail(msg)` on error. Add a `LABELS` entry in `progress.js` for the path. Never put user data in labels or messages: they are shown to administrators.
- **Duplicates.** A repeated value is only a duplicate when nothing else in the table tells the rows apart. `DuplicatePlanner.DecideAsync` (pure, tested with a fake table) checks, in order: unique? covered by an enforced unique key that includes other columns? a unique key on the column that is disabled? unique once one related column (declared foreign key, column named like another table's key, store/catalog/price list/locale/version names, effective dates) is added? once two are added? once all are added? only repeated among deleted/inactive rows? else a real duplicate (with the columns that disagree). Business keys are recognised by name (SKU, email, number, own-table Code; a country/status code is a classification and is skipped; a bare Name only in lookup tables, as information). Also checks link tables for the same pair linked twice, and exact copies of rows (every column except the identity key). DBA decisions live in `DataQualityKeyHints` (`/api/insights/rules/hints`): ignore a column or table, or declare the real key. `Count` on these findings is the number of extra rows.
- QA: `qa_progress`, `qa_quality_dupes`; unit/LocalDB: `OperationsAndDuplicatesTests`, `DuplicateScanLocalDbTests`.

## SQL Profiler, SP Diagnostics, Fix Review, Fix History (Services/Profiler, Pages/Profiler, wwwroot/js/profiler*.js, docs/profiler)

- **No AI**: rules, ScriptDom (`Microsoft.SqlServer.TransactSql.ScriptDom`, via DacFx), metadata and captured evidence; humans review. Never add an LLM call here.
- **Menus**: one module, one menu entry: `NavCatalog.TopLevelFor` shows only the SQL Profiler tile (the other three are `Sidebar: false`) right after Dashboard; `Pages/Profiler/_ProfilerTabs.cshtml` renders the four tabs (`TabsFor`). Awaiting-review badge from `/api/profiler/badge` on the menu entry and the Fix Review tab (`sidebar.js`).
- **Copy procedures** (`FixCopies.cs`): `CreateCopyAsync` creates the candidate as `<name>__fix_v<N>` (`CopyName`, `SpModule.RenamedCopy`) next to the original; `CompareAsync` reads both live; `CompareHtml` / `ScriptsSql` are the shareable files (`/api/profiler/fixes/{id}/compare.html`, `/scripts.sql`); `DropCopyAsync` only drops recorded `__fix_vN` copies. Production copies need deploy.
- **Readiness**: `XeCapabilities.GrantScript()` builds the missing GRANTs per engine for the connected login (`SUSER_SNAME`/`USER_NAME`); `profiler.js` runs the check when a database is chosen.
- **Engines without module_start** (Azure SQL Database builds): `RequiredEvents` are only rpc_completed + module_end; `CaptureScope.DerivedStarts` makes `CallGrouper.WithDerivedStarts` derive starts from module_end − duration. Never require module_start/error_reported/attention again.
- **Access**: `/Profiler` and `/api/profiler` are denied to Viewer/Operator in `ViewerAccess`; custom roles open the area with `view.profiler` or any `profiler.*` (`RoleAccess` returns true for area `profiler`), and every endpoint checks `ProfilerRights.Has(user, <exact permission>)`. Monitoring permissions never imply deploy.
- **Default scope** is every stored procedure of the selected database (`CaptureScope.AllProcedures`, set when no procedure is selected; module events filtered with `object_type = 'P ' OR 'PC'`, an ANSI-string field; `XeSessionBuilder.SystemRpcs` excluded); `IncludeSql` adds sp_executesql and batches (`Source = "sql"`, `StoredTag.AdHoc`). The collector names new object ids from `sys.objects`. Calls carry `Path`. `CaptureService.Merge` keeps call ids stable across regrouping (key = first event id); never delete and re-insert calls.
- **Database tabs**: `databases.js` `profilerLink` → `/Profiler?ref=m:<id>&db=<name>&start=1`; `/api/profiler/quick` registers the database (environment from `DbaTargetProfile`, else Production) and the page starts tracing.
- **Call-specific fixes**: `POST /api/profiler/fixes` with `callId` stores `ProfilerFix.CallId/SessionId`, turns the call's RPC parameters (`SpModule.ExecParameters`, raw values only for `profiler.capture`) into a test case and starts the test when `AutoTestTargetAsync` finds a non-production database. Apply creates `<name>__bak_<utc>` (`SpModule.RenamedCopy`) in the same transaction (`ProfilerDeployment.BackupName`); `approve-apply` does review + apply.
- **Capture** (`XeSessionBuilder`, `CaptureService`, `ProfilerCollector`): XE sessions named `VishAi_Prof_<id>_<guid>`; only those are ever stopped/dropped (`IsOwnSessionName`). Every event is filtered on the server to the database id and the selected object ids/names, and excludes `client_app_name LIKE 'VishAi%'` (all of this app's monitoring connections use a `VishAi ...` application name; keep it that way). Server scope on SQL Server/MI, `ON DATABASE` on Azure SQL Database, `ring_buffer` target, `TRACK_CAUSALITY`. No `sql_statement_completed`, no showplan event. Lost events = gaps in `package0.event_sequence`.
- **Grouping** (`CallGrouper`, pure): activity id + module stack; nested selected procedures are part of their parent; statuses from evidence only (`error_reported.is_intercepted`: RAISERROR leaves the RPC result OK, so the error decides); no completion = Incomplete, never success. Entity SQL is matched by the collector against mappings/tags with the raw text and stored as `StoredTag` in `ProfilerEvent.Tag`; unmatched SQL is never stored.
- **Raw text** (parameter values) is stored only encrypted (`StatementProtected`) and shown only to `profiler.capture`; stored/exported text is `LiteralRedactor`-redacted.
- **Hashes** (`SpModule.Hash`) normalise the header to `CREATE PROCEDURE`: SQL Server stores the text of an `ALTER` as `CREATE`, so never compare raw definitions.
- **Fix workflow**: states only via `FixWorkflow.Next`; approve needs a passed test of the current candidate (and another reviewer in Production); apply needs typed database + environment, live hash = candidate original (else stale -> Investigating), checks; ALTER runs in a transaction verified by hash; Done only from Verifying after reviewer acceptance; rollback refuses if the live text is no longer the applied candidate. Tests never run on a target labelled Production.
- **Schema**: migration `prof-001-profiler` (never edit it once deployed; add `prof-002-...`).
- **Tests**: `ProfilerTests` (pure), `ProfilerLocalDbTests` (`[Collection("LocalDb")]`, real XE on LocalDB; the kit creates app + Src + Tst databases), `ProfilerDocsTests` (`VISHAI_WRITE_DOCS=1` regenerates `docs/profiler/RULE-CATALOG.md`); browser `tests/qa/qa_profiler.py`. The page drawer is moved under `<body>` by script: a fixed element inside the shell's `main` widens the page on phones.

## Alert clarity (Services/Monitoring/Alerts/AlertEvidence.cs)

- Three alerts used to be one vague line (a count of databases without a backup, "a log is N% full", "an open transaction for N min"). They now carry **evidence**: `AlertEvidence` (what is wrong, why it matters, a table of the objects with a per-row target `db:X` / `session:N`, numbered steps with T-SQL, a note about what was left out) stored as JSON in `MonitorAlert.EvidenceJson`, shown on the Alerts page (affected objects in the list, a Details row), on the server page (`#inst-attention`, where a tile click lands), and in the alert e-mail.
- The poller (`FleetCollector`) reads the per-database facts **only when the cheap counter says something may be wrong** (`fleetBackupGaps`, `fleetLogs` via `DBCC SQLPERF(LOGSPACE)` because LocalDB and some hosts have no counters, `fleetTranDetail`), builds an `AlertContext` and passes it to `AlertRules.Evaluate`. A null list in the context means "could not read it": the old summary rule applies and says why the list is missing. An empty list means "nothing to report".
- **Noise rules** (`AlertEvidenceRules`, unit-tested): a log is only an alert when its room (free log plus what the file may still grow, limited by the disk) is nearly gone, or when it is at least `LogMinSizeMb` and cannot be reused (LOG_BACKUP, ACTIVE_TRANSACTION, replication, AG); a 2 MB msdb log at 95% that can grow is not shown. Backup gaps skip databases newer than the limit, read-only ones, snapshots, tempdb, ignored ones and those backed up on another AG replica; master/model/msdb alone are never critical. Open transactions skip running BACKUP/RESTORE/DBCC/index maintenance (unless over 6 h) and this tool's own sessions. Thresholds: `BackupMaxHours`, `BackupCritDays`, `LogMinSizeMb`, `LogMinHeadroomMb`.
- **Fix buttons** act only on what the alert named: `GET /api/monitor/fix/{id}?db=X` or `?session=N` is checked against the alert's `RowTargets`. A session is re-checked on the server before a KILL is offered. Statement text in evidence goes through `LiteralRedactor` (no values are stored or e-mailed).
