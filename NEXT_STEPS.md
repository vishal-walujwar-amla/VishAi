# NEXT_STEPS

Session handoff file 3 of 3. Work top to bottom. Before changing anything: read the files named in a task and check they still match this description (do not rebuild what exists, do not overwrite unrelated changes). No secrets here.


## Investigation leaves out VishAi's own queries (2026-12-30) — deploy, verify, commit
- Deploy; after a few minutes `SELECT COUNT(*) FROM rpt.OwnStatements` grows. Run the investigation on wbst_klrt_pr: SQLI-8CC7F569 (the deep scan) is gone and the note says "N queries sent by VishAi itself skipped".
- Decide whether background investigations should accept server #0 (they refuse it today).

## System database backups (2026-12-30) — deployed (cf76dbb)
- Deploy (fresh Docker build), then on the live Databases page: master/msdb show no backup warning unless their last backup is older than 30 days; Command center tiles no longer count them. Commit + push to feature/znode-upgrade and main.
- Re-run `dotnet test tests/ReportScheduler.Tests --filter "FullyQualifiedName~DbaPerfLocalDbTests"` on a quiet machine (it hung 10+ min on 2026-12-30).

## Command center / Back (2026-12-30) — deployed (a8df046)
- Deploy a fresh image (see memory docker-deployment), then on the live app: Command center views Cards/Compact/List, a warning chip opens the drawer for that server, a database warning opens its fix, Back after opening a server returns to the same spot, Back closes a dialog.
- Run `python tests/qa/qa_command_center.py` against a scratch application database (QA_SQL_SERVER / QA_SQL_DB / QA_PASSWORD) after any change to `va-nav.js`, `command.js`, `databases.js` or `alert-center.js`.
- Open question for the owner: CHECKDB on many databases without Allow changes (add `checkdb` to `DbaActions.NoDataChangeKeys`)?

## Claude Desktop connector (2026-12-29) — connect the real Claude Desktop
- VishAi › Settings › Claude Desktop connector: create a token, download `vishai-claude-bridge.cjs` to `%USERPROFILE%\.vishai\`, set the path on the page, copy the settings into Claude Desktop (Settings › Developer › Edit Config), restart Claude Desktop, ask "Which servers need attention?". The audit log shows `ClaudeDesktopTool` rows.
- If Claude Desktop reports the server failed: run the bridge by hand (`node --use-system-ca <file>` with the two variables) and read its stderr; `--use-system-ca` needs Node 22.15+.
- Rerun: `QA_SQL_SERVER='(localdb)\MSSQLLocalDB' QA_SQL_DB=VishAiTrafficQa QA_PASSWORD=<qa password> py tests/qa/qa_claude_desktop.py` with the app on the scratch database.

## AI services Gemini / ChatGPT (2026-12-29) — deploy, verify with a real key, commit
- Deploy a fresh image. Monitor & AI settings: tick Gemini, paste a key from aistudio.google.com (billing on for its Cloud project), Save, Test connection = "Connected to Gemini (Google)". Same for ChatGPT with a platform.openai.com key. Ask VishAI something: the answer footer names the service.
- Rerun: `QA_SQL_SERVER='(localdb)\MSSQLLocalDB' QA_SQL_DB=VishAiTrafficQa QA_PASSWORD=<qa password> py tests/qa/qa_ai_providers.py` with the app on the scratch database and `Ai__GeminiBaseUrl`/`Ai__OpenAiBaseUrl` = http://127.0.0.1:5198.
- Optional: CHECKDB on many databases without Allow changes (add `checkdb` to `DbaActions.NoDataChangeKeys`), awaiting the owner's yes.

## Network zones: follow-ups (2026-12-28)
- Check on the live app that EST/CST servers got their zone (Servers › edit shows "last reported"); set any never-reached server's Network by hand.
- Optional: make the write modules (`EndpointResolver` m: refs, `ZupService`, `PmService`, `SjService`, `CaptureService`, `ToolkitApi`) refuse a down zone with the same message; optional zone e-mail ("EST VPN not connected" once).

## Session start checklist
1. Read `PROJECT_CONTEXT.md`, `IMPLEMENTATION_STATUS.md`, this file and `CLAUDE.md`.
2. `git status` and `git log -5` if a repository exists (none at the time of writing: compare file timestamps instead, `Get-ChildItem -Recurse src,tests -File | Sort LastWriteTime -Desc | Select -First 30`).
3. Stop the running dev app before building (it locks `bin`): `Get-NetTCPConnection -LocalPort 7180 -State Listen | % { Stop-Process -Id $_.OwningProcess -Force }`.
4. `dotnet build src/ReportScheduler` and `dotnet test tests/ReportScheduler.Tests --filter "FullyQualifiedName~Etl|FullyQualifiedName~Migration"`.

## Before anything else (after the 2026-10-29 shell / auth change)
- Deployments that used `Admin__Password`: start the new version once with it still set (it is moved into `rpt.AppUsers`), run `sql/admin/Admin_Verify.sql`, then remove the setting. New installs: `dotnet ReportScheduler.dll admin provision --user admin`.
- Browser QA for the shell: `tests/qa/qa_shell.py` (needs `QA_BASE`, `QA_USER`, `QA_PASSWORD`, optional `QA_VIEWER`, `QA_VIEWER_PASSWORD`).
- Not yet done: a git repository (the user plans to commit after review).

## Many databases at once (2026-12-28) — deploy, verify, commit
- Command center › Maintenance › Scan all servers; then Backups / Fragmentation / Statistics: tick databases, run. Databases page: tick, Run on selected. Investigate: add several databases, e-mail me.
- E-mail needs SMTP configured (Configure page) and an e-mail address on the account (or typed in the form).
- LocalDB clean-up (optional, owner's choice): 21 leftover test databases on `(localdb)\MSSQLLocalDB` cannot be opened (files gone); they slow `DbaPerfLocalDbTests` and make its index-advice test fail.
- Acceptance: `py tests/qa/qa_bulk_maintenance.py` on a scratch database (QA_SQL_SERVER, QA_SQL_DB, QA_PASSWORD) passes.

## Places, open connections, audit reports (2026-12-25) — verify on Docker, then commit
- Database traffic: an administrator clicks **Fix places** (banner) once; servers then sit at their IP-table country or beside their application servers. Check **Open connections now** lists the connections per database, and **📄 Audit report** downloads.
- Website traffic: within a few minutes of start-up webstores appear where their domain is hosted (Webstores tab › Hosted at). Countries tab › Webstore × country. **📄 Audit report** downloads.
- Acceptance: no server or webstore drawn in India unless its address or setting is there; `py tests/qa/qa_traffic.py` and `qa_web_traffic.py` pass on a scratch database (`QA_SQL_SERVER`, `QA_SQL_DB`, `QA_PASSWORD`).

## Website traffic (built 2026-12-24) — verify on Docker, then commit
- Open Monitoring › Website traffic. Within a minute of start-up the webstore list is read from every `wbst_*_pr` database (⚙ Sources & webstores › Refresh shows servers/databases read and any errors; a login needs `CONNECT` + `SELECT` on `dbo.ZnodeDomain`).
- Connect at least one source: Cloudflare token (Zone Analytics Read, Zone Read, Firewall Services Read), a Blob container of IIS/Front Door logs (SAS with Read + List), GA4 property ids + service-account JSON, or switch on the tracking script. The script needs VishAi reachable over https from the internet (`WebTraffic:PublicBaseUrl`) and the store's CSP to allow it.
- Acceptance: visitors on the globe within one poll (5 min; GA every 30 min), findings for a planted `?id=1' OR '1'='1` request, Test/Read now work, no secret in any API answer.
- IIS deployments: raise `maxAllowedContentLength` in web.config for log uploads over 30 MB.

## Guardrails (built 2026-12-23) — do first after deploying
- **Every server is locked after the upgrade** (migration `guard-001`). An administrator opens Admin › Guardrails and ticks Allow changes (typing the server name) on each server that upgrades, migrations, script jobs, DBA actions or the console may change; mark dev/test servers as not production so they do not ask for the database name.
- Set `Guard:AuditKey` (32 random bytes, base64) as an environment variable / secret **outside** the database, before many audit rows are sealed (changing it later makes earlier rows fail verification). Docker: add it to the env-file.
- Acceptance: Admin › Guardrails › Check the audit trail says Intact; a console change on a production server asks for the database name; Lock all changes refuses every module.
- QA scripts to adapt: `tests/qa/qa_znode_upgrade.py`, `qa_znode_flow.py`, `qa_post_migration.py` select `m:0`. Register the LocalDB server via `/Databases/Edit` with Allow changes (as `qa_script_jobs.py` does) and use its `m:` reference.
- Port the guardrails into `modules/ZnodeUpgradeKit` (its own copies of ZnodeUpgrade/PostMigration/ScriptJobs have no write gate).
- Possible next: a "changes locked" banner on every page, per-module gate statistics on the Dashboard, `Guard:AuditKey` rotation (re-seal under a new key with a recorded hand-over row).

## Traffic speed + Azure SQL DBA (2026-12-22, later)
- Acceptance (traffic): open Monitoring › Database traffic, All servers, 24 h: loads in a few seconds after the roll-up caught up (Docker log: no "Slow request ... /api/monitor/traffic" over 5 s; `SELECT FromUtc, ToUtc FROM rpt.TrafficRollup` covers the kept history). If the application database is still overloaded, look at what else runs on ACL-417 (THREADPOOL and PAGEIOLATCH waits were high before this change).
- Acceptance (Azure): register an Azure SQL Database (or its server's master) in DBA Intelligence with monitoring on; the instance page shows Backups (Azure automated), Database space, Performance, Blocking, Deadlocks, Queries, Indexes, Config as Supported/OK. Check the `sys.dm_database_backups` columns and the deadlock telemetry read on a real server; grant `##MS_ServerStateReader##` in master for deadlocks, or run `AzureSqlAdvice.DeadlockSetup` per database.

## Database traffic globe (deployed 2026-12-22 in `vishai:2026-12-22-globe`)
- Acceptance: open Monitoring › Database traffic: the NASA globe shows each server, routes and moving packets; click a flow in Live flows → requests/responses per database; zoom into a source → OpenStreetMap streets. If the globe shows only the coarse built-in imagery, the browser cannot reach `gibs.earthdata.nasa.gov` / `tile.openstreetmap.org` (allow them on the proxy, or point `Traffic:Map*Tiles` at an internal tile server).
- Optional: Places & networks › Download city table (85 MB, about 150 MB memory) so internet addresses land on their city; private ranges still need named networks with coordinates.
- Commit the traffic module (globe included) with the rest of the uncommitted work on `feature/znode-upgrade` when the user asks.
- Possible next: heavy OSM use needs an own/paid tile server (OSM tile usage policy); clustering when hundreds of sources share a city.

## Security investigation deep scan (built 2026-12-17)
- Acceptance on a real server: Monitoring › Security investigation, last 24 h, Investigate twice; the same findings both times, and "N of this investigation's own queries skipped" in the statement finding's note on the second run. Check the run time in Monitoring › Audit (`SecurityScan`, duration) on the largest server; if the plan-cache read is slow, lower `SecurityInvestigator.MaxStatements`.
- Incidents: on the production server grant the monitoring login VIEW SERVER STATE (the plan-cache finding shows the exact GRANT) and keep Database traffic collecting, so each incident can name the clients connected at the time. Acceptance: an incident shows where it starts, its tables, and Copy report pastes a complete ticket.
- Possible next: optional Extended Events capture of `error_reported` (102/105) during an incident (would write a session: needs Allow changes), Azure SQL Database `sys.event_log` failed connections, a per-check timeout shown in Coverage.

## Database traffic security + auto placement (deployed 2026-12-21 in `vishai:2026-12-21-traffic-security`)
- Acceptance: open Monitoring › Database traffic as an Admin, click ⚡ Auto-configure, keep the 190.190.0.0/16 item ticked and Apply: 10x-Local and the Znode pods (190.190.0.x) move from Argentina to your place. Check the verdict bar and the Security panel; Collection status shows "Failed sign-ins: read from the error log" (or ring buffer) per server.
- For login names on every server, the monitoring login needs securityadmin (error log); with VIEW SERVER STATE only, addresses and reasons still arrive from the ring buffer.
- Commit the traffic module, the investigation incidents and this work (all still uncommitted on `feature/znode-upgrade`).
- Possible next: e-mail/alert on a critical traffic finding; automatic monthly IP table refresh; Azure SQL Database failed connections from `sys.event_log`.

## Database traffic (built 2026-12-10, deployed 2026-12-17 in `vishai:2026-12-17-secdeep`)
- Deploy (build image, swap `vishai-fixed` keeping a rollback; check `rpt.AzsRuns` for running Execute runs first). On first start migration `traf-001` creates `rpt.TrafficBuckets/TrafficNetworks/TrafficSites/TrafficGeoDb`.
- Acceptance: Monitoring › Database traffic › Places & networks › Download latest DB-IP Lite (about 5 MB; if the container has no internet, upload `dbip-country-lite-YYYY-MM.csv.gz`). Place each server (Azure region or lat/lon), name the app-server subnets (the panel suggests busy private addresses). After 1-2 minutes the map shows routes; Collection status is green for every server (a red row names the missing VIEW SERVER STATE / VIEW DATABASE STATE).
- Possible next: monthly automatic refresh of the IP table; alert on traffic from a new country; hourly roll-up table if 30-day queries get slow; per-database drill-down page.

## Znode UpgradeKit zero-config (built 2026-12-02)
- Acceptance on a clean machine: install ASP.NET Core Runtime 10, unzip the setup folder, `start.ps1`, finish Setup, sign in, Check Version on a copy of a Znode database. On IIS: give the app pool write access to `App_Data`, confirm Configuration changes restart it on the next request.
- The scripts bundle is not in git (proprietary Znode scripts; repository public). A fresh clone loads scripts by uploading the setup zip on Setup/Configuration or copying from a VishAi database.

## Znode UpgradeKit (built 2026-12-02)
- Integrate into the target application following `modules/ZnodeUpgradeKit/INTEGRATION.md` (project reference or `dotnet pack`; `AddZnodeUpgradeKit` + `MapRazorPages` + `MapZnodeUpgradeKit`; `Hangfire: Host` if that app already runs Hangfire; set `Layout`, `AdminRole`, permission claims). Acceptance: `/ZnodeUpgrade` opens inside the host layout, Connections can test an instance, a Check Version on a copy of a Znode database works.
- Two copies of the module code exist (VishAi `src/ReportScheduler/Services/{ZnodeUpgrade,PostMigration,ScriptJobs}` and the kit). Possible next: make VishAi consume the kit (`IZukConnectionSource` over registered servers + Server Vault, `ZukAuditor` writing `MonitorAudit`, schema `rpt`), then delete the VishAi copy. Until then, port every fix to both.
- Not yet done: the kit container run against a real database, a CI job for the kit, a NuGet feed.

## Blob insights (built 2026-12-02)
- Acceptance on a real account: Storage accounts › edit › fill Subscription (GUID) and Resource group; Blob insights › Scan all accounts now; when done, Leased & protected lists leased backups; "Open in Azure portal" opens the file's page (Break lease / Delete there). If the portal opens the wrong page, change `AzsLogic.PortalBlobUrl` / `PortalContainerUrl` and their test.
- Possible next: e-mail a weekly "leased backups" digest; flag leases older than N days.

## Dry run scope + protected files (built 2026-12-02)
- Acceptance on a real account: Bulk cleanup › tick containers › Folder scope › Choose folders… › tick the backup folders › dry run: "Scanned" counts only those folders. A container with leased or held files shows 🔒 with the release steps; give the CSV to whoever owns the lease/hold.
- Not verified on real Azure: version-level immutability and container legal hold flags (Azurite does not emulate them); the SDK calls are the documented ones.
- Possible next: remember folder choices per container for the next bulk cleanup; Blob Inventory (Azure's own daily CSV) for containers with millions of files.

## Maintenance features (built 2026-12-02)
- Acceptance: Admin › Background jobs lists default / storage / storage_delete with counts and the servers; Storage jobs and Bulk cleanup show 🛠 Maintenance for administrators. Try history cleanup with 30 days first.
- Possible next: schedule an automatic history cleanup (e.g. weekly, keep 90 days); a "requeue failed jobs" button.

## Storage queues (fixed 2026-12-01)
- Acceptance: open /Storage/Cleanup, start a dry run while bulk deletes are running: it starts within seconds. Hangfire dashboard shows servers `-storage` and `-storage-delete`. Interrupted delete runs (#367-371 and those stopped by redeploys) show Failed "Interrupted"; press Delete on the batch again to continue them.
- Possible next: Azure Blob batch delete (256 per request) if 16 parallel deletes are still too slow.

## HTTPS-only hardening (built 2026-12-01, deployed to local Docker, not committed)
- Local Docker is HTTPS-only on both https://127.0.0.1:8080 and https://localhost:8443 (plain http no longer answers). If Tailscale serve is used again, point it at `https+insecure://localhost:8443`.
- Production: put a real certificate on the host/proxy; behind a proxy set `Hosting:BehindProxy=true` and ideally `Hosting:KnownProxies`.
- Check e-mail still sends (Configure > Send test): a mail server without TLS now fails instead of sending in clear text.
- Next hardening candidates: re-save targets that still have Encrypt off (list them on /Admin/Database), move inline scripts out to drop 'unsafe-inline' from the CSP, warn on TrustServerCertificate for production targets.

## ZnodeUpgrade replaced files on retry (fixed 2026-12-01, not deployed)
- Acceptance: start an upgrade that fails, fix the file, upload it again with Replace, open Retry After Fix: "Latest saved revision" is selected; after the retry the run log says which steps took the new revision, and the database shows the new text ran.
- A step with excluded batches keeps its old text (logged); start a new run to use the new file there.

## Users & roles (built 2026-11-27)
- Give DBA roles the permission "Database users and roles" (Admin › Roles). The instance needs Allow changes.
- Not verified live: Managed Instance and Azure SQL Database. Entra logins and users, and Azure SQL logins in master, are built from the documented syntax and unit-tested only.
- Possible next steps: copy a user's permissions to another user; compare users between two databases; a report of who has db_owner or sysadmin across the fleet.

## Bulk cleanup (built 2026-11-30)
- Azure Storage › Bulk cleanup: select containers (or all), dry run, type the file count, delete. Not verified against a real Azure account (Azurite and fakes only); try it first with a dry run on a non-production account.
- Possible next: schedule a bulk cleanup (a storage job over many containers); size per container in the picker from the last inventory scan.

## Backup center three steps + azstorage.delete (built 2026-11-27)
- To let a DBA delete backups and files, give their role "Azure Storage: delete backups and files" (Admin › Roles). In Containers & files they get 🗑 on each row and "Delete selected" after ticking files. To let them also change retention, add "Azure Storage: manage".

## Alert drawer + session return (built 2026-11-26)
- Acceptance on Docker:
  1. On any page (e.g. Azure Storage › Containers & files), click the bell: the drawer opens and the page stays.
  2. Open an alert's details, press Fix: the fix dialog, then the T-SQL preview, open on the same page.
  3. Sign out in another tab, then use this tab: you land on sign-in. After signing in you are back on the same page.
- `qa_ui_sweep.py` adds vault rows: run it only on a scratch application database (it now removes them at the end).

## Azure Storage Command Center (built 2026-11-25, phases 1-4, not deployed, not committed)
- Deploy when the user asks. Migration `azs-001` runs at startup; the Docker image needs no new settings.
- Acceptance on Docker:
  1. Azure Storage › Storage accounts › Connect, using a TEST storage account (never production first).
  2. Test, then Save.
  3. Explorer: upload, download and rename a file.
  4. Backup center: add the standard policies, run a cleanup dry run, check the list.
  5. As administrator: delete these files by typing the container name.
  6. Create a nightly inventory job; check the overview after it runs.
- Next phases (order from the request), each needing agreement on scope first:
  - **Phase 5:** Azure Resource Manager (`Azure.ResourceManager.Storage`) for account discovery, subscriptions, regions and native lifecycle policies. Never overwrite foreign policies: read, diff, write only VishAi-named rules. Plus cost estimates labelled as estimates.
  - **Phase 6:** restore tests on a configured verification SQL Server (`RESTORE HEADERONLY/VERIFYONLY` from URL), RPO/RTO targets per set.
  - **Phase 7:** storage alerts in `AlertEngine` (failed jobs, missing backups, growth anomalies, mass deletes), and the AI copilot on top of the inventory APIs (read-only tools, plans only, no execution).
- Browser QA: run Azurite (`npx azurite-blob --loose --skipApiVersionCheck`), app on a LocalDB application database, then `python tests/qa/qa_azure_storage.py`.
- Database project `database/VishAiDb`: add the eight `rpt.Azs*` tables.

## ZnodeUpgrade master menu + security fixes (built 2026-11-19, deployed as vishai:2026-11-19-upgrade-menu, rollback vishai-fixed-prev = linked image, not committed)
- After deploy: any script job **with a schedule or e-mail recipients** that was approved before must be approved once more (the approval now also covers schedule and recipients); the job page says so. On-demand jobs without recipients keep their approval.
- Acceptance: the left menu shows ZnodeUpgrade › Upgrade Center / ZnodeUpgrade from 9x to 10x / Post Migration Scripts (+ menus) / Scheduled script jobs; the Migration menu no longer lists script jobs; an upgrade run shows the flow diagram; a custom role with only `view.scriptjobs` sees jobs read-only and the hub.
- Possible follow-ups: clickable nodes in the journey diagram; Upgrade Center per project/stage view; add `rpt.Sj*` tables to `database/VishAiDb`.

## Scheduled script jobs (built 2026-11-18, deployed as vishai:2026-11-18-linked, not committed)
- Deployed 2026-11-18 as vishai:2026-11-18-linked (rollback `vishai-fixed-prev` = scriptjobs image; `sj-001` and `sj-002-step-transaction` applied). User's real job: step on NW-SQL-PR-20 db wbst_gswr_pr using linked server AzureSQLGSWBatch3 (`EXEC (...) AT`) failed with Msg 7391 before the fix; re-run it and confirm the log says "batch by batch without a wrapping transaction (it uses linked server AzureSQLGSWBatch3)". Acceptance on Docker (user checking): Migration > Scheduled script jobs > New job with one step on a COPY database of an on-prem server and one on an Azure SQL Database (both with Allow changes), Save, approve by typing the name, Run now > Succeeded with both platforms shown in the flow; set a schedule a few minutes ahead and see the run appear on the timeline.
- First real Azure SQL Database target: check platform detection ("Azure SQL Database" in Test), that a step that runs an EXEC on Azure commits, and the failure e-mail (NotifyOn = failure with a real address).
- Browser QA: `python tests/qa/qa_script_jobs.py` with the app on a LocalDB application database (see the recipe in `tests/qa/README.md`; creates/drops SjQaA and SjQaB).
- Possible follow-ups: pause a job between steps until a person confirms; run one step on many targets at once (fan-out); add the five `rpt.Sj*` tables to `database/VishAiDb`.

## DB Migration retry from the failed point (built 2026-11-11, deployed as vishai:2026-11-11-mig-retry, not committed)
- Deploy when the user asks (migration `mig-001-retry-from-failed-point` runs at startup). Acceptance on Docker: on COPY databases, make one table fail (for example a CHECK constraint on the destination), open Migration runs, see "Migration paused at <table>, batch <n>", fix it, Retry Failed Step, completed with no duplicates; Attempts & recovery tab lists both attempts.
- Stale browser check: `tests/qa/qa_migration_wizard.py` line 16 looks for the old top navbar link "DB Migration"; change it to the sidebar group (`#va-side` text "Migration") when next touching that file.
- Possible follow-up: batch-level detail and fencing for hybrid runs (`ScriptExecutor`).

## Post 10x Migration (built 2026-11-11, deployed as vishai:2026-11-11-postmig, not committed)
- Deploy when the user asks: `docker build -t vishai:<date>-postmig .`, then the usual swap keeping `vishai-fixed-prev`. Migration `pm-001-post-migration` runs at startup. Acceptance on Docker: Post 10x Migration → All menus → add "User migration", upload a script, choose a COPY database as target, Check, type the name, Run → Completed; the menu appears in the left menu.
- Next phase (user said): data migration activity (copy rows source → target across servers), likely reusing the DB Migration engine (`Services/Migration`) from inside a menu. Agree the design with the user first.
- Browser QA: `tests/qa/qa_post_migration.py` (app on a LocalDB application database, creates/drops PmQaTgt and PmQaSrc).
- `qa_shell.py` "first click sorts ascending" / "second click sorts descending" fail on the QA app database (only one user, so `/Admin/Users` has one row). Re-run with a second user before treating it as a regression.
- Database project `database/VishAiDb`: add the five `rpt.Pm*` tables.

## ZnodeUpgrade follow-ups (simple flow rebuilt 2026-10-31)
- 2026-11-04: Resume of a stopped run, queued-run recovery and the audit-length fix: deployed as vishai:2026-11-04-resume and committed (150bbc4, branch feature/znode-upgrade, not merged into main). Acceptance on Docker: stop a run during a script, press ▶ Resume, see the same run # continue at the same step number.
- `qa_progress.py` "the investigation card names the check it is running" fails on the LocalDB QA app (the investigation finishes before a card is shown). Check whether it is only timing (give it a slower target) or a real regression.
- Each script now runs as one transaction (2026-11-02, zup-006). First real use: on a copy, make a script fail on purpose, then check that the database shows none of its changes and that Retry After Fix reruns it from batch 1. Watch the log for "runs batch by batch" to see which real Znode scripts cannot be protected (ALTER DATABASE, full-text and similar).
- Flaky test: `DbaPipelineScenarios.Several_workers_claiming_at_once_never_get_the_same_collector_run` failed in the full suite on 2026-11-02 and 2026-11-03 and passes alone (concurrency under load). Investigate the collector claim under parallel LocalDB load.
- Run `tests/qa/qa_znode_flow.py` after any ZnodeUpgrade change (app on a LocalDB application database, see its docstring; the start recipe is the one in `tests/qa/README.md` with `ConnectionStrings__SchedulerDb` pointed at a scratch LocalDB database).
- Deploy: migration `zup-002-script-library-revisions` runs at startup (new `rpt.ZupLib*`/`rpt.ZupUpgrade*` tables; zup-001 library files are copied in as revision 1; zup-001 tables stay unused). Then the Docker swap (keep a rollback container; `--add-host "ACL-417:host-gateway"`).
- First real use: on a COPY of a 9.x database, open `/ZnodeUpgrade`, Manage Upgrade Scripts → upload the real scripts once, set the Step order, check each detected From/To (set by hand where "?"), then Check Version and run to an intermediate step first. Record findings in `docs/znode-upgrade/README.md` ("Not verified").
- Browser QA: `tests/qa/qa_znode_upgrade.py` (rewritten for the new page; needs the app on a LocalDB application database, creates `ZupQaTgt`). Not run yet after the rebuild.
- Database project `database/VishAiDb`: add the six new `rpt.Zup*` tables (see `database/README.md`).

## SQL Profiler follow-ups (module complete 2026-10-29)
- Before using it on a real server: run `sql/profiler/sqlserver-setup.sql` (or `azure-sql-database-setup.sql` in the user database) with separate profiler and deploy logins; register a non-production copy labelled Test for fix testing.
- First real Azure SQL Database / Hyperscale / Managed Instance run: Test connection and permissions, a 5-minute standard capture of one procedure, then `sql/profiler/cleanup.sql` (preview) must list nothing. Record the result in `docs/profiler/README.md` ("What was verified").
- Browser QA: `tests/qa/qa_profiler.py` (needs the sample databases from `sql/profiler/samples/sample-database.sql` on the application database's server and a second administrator; see the script header).

## Prioritised tasks (ETL Studio)
| # | Task | Files | Acceptance criteria |
|---|---|---|---|
| 1 | ~~Unit tests for the pure parts~~ DONE 2026-10-29 (`EtlTests.cs`, 13 tests) | | |
| 2 | LocalDB scenario tests: four root entity types | new `tests/ReportScheduler.Tests/EtlEntityLocalDbTests.cs` | Znode-like 9x source + 10x destination (renamed column, new required column, extra tables). For user-like, product-like, order-like and a custom root: discover keys and relationships, select 10 records, resolver returns exact rows (owned + referenced, no unrelated rows), scripts generated, direct run into the destination with existing rows handled by business key, reconcile OK, FK orphans 0, unrelated rows absent |
| 3 | ~~CSV security tests~~ DONE 2026-10-29 (`EtlCsvSecurityLocalDbTests`; viewer/operator 403 covered by `Only_administrators_reach_the_etl_studio`) | | |
| 4 | Navigation | `Pages/Shared/NavCatalog.cs` | Add an "ETL Studio" `Tile` in group `NavCatalog.Migrate` (AdminOnly) **only when** `Pages/Etl/Index.cshtml` exists; then `VISHAI_WRITE_DOCS=1 dotnet test --filter NavigationMapDocTests`; `NavigationTests`, `ShellNavigationTests` pass |
| 5 | UI: `Pages/Etl/Index.cshtml` + `wwwroot/js/etl-studio.js` | reuse `wwwroot/js/migration-run.js` (`MG.api`, `MG.runView`) | 13 tabs (Overview, Connections, Smart Entity Migration, Schema & Relationship Discovery, Dependency Diagram, Table & Column Mapping, SQL Script Generator, Direct SQL / Azure Migration, Incremental Migration, CSV Import Studio, Row Count & Data Verification, Migration Jobs & History, Scheduler & Settings); guided flow Connect → Discover → Select → Map → Resolve → Strategy → Preflight → Preview → Execute → Validate → Report; SVG dependency graph with search/zoom/collapse/export; no horizontal page scroll |
| 6 | Browser QA | new `tests/qa/qa_etl_studio.py` (use `qa_migration_env.py up` first) | every tab loads; entity flow end to end on LocalDB; CSV upload with injection-like and malformed files; 0 page errors |
| 7 | Docs | `docs/migration/README.md`, `CLAUDE.md`, the knowledge-base doc | ETL Studio described; limits stated honestly |

## Exact commands
```powershell
# build and focused tests
dotnet build src/ReportScheduler
dotnet test tests/ReportScheduler.Tests --filter "FullyQualifiedName~Etl"
# full suite (about 5 minutes, needs LocalDB)
dotnet test tests/ReportScheduler.Tests
# full-size migration acceptance (more than one million rows)
$env:VISHAI_ACCEPTANCE='full'; dotnet test tests/ReportScheduler.Tests --filter "FullyQualifiedName~MigrationAcceptance"; Remove-Item Env:\VISHAI_ACCEPTANCE
# browser QA against scratch LocalDB databases (app must NOT be running on MigQaApp while `up` runs)
python tests/qa/qa_migration_env.py up
# then start the app with ConnectionStrings__SchedulerDb pointing at (localdb)\MSSQLLocalDB / MigQaApp (see CLAUDE.md, Testing notes), run the qa_*.py file, and finally:
python tests/qa/qa_migration_env.py down
# restart the normal app
powershell -NoProfile -File scripts\Start-VishAi.ps1
# refresh the handoff verification block after a milestone
powershell -NoProfile -File scripts\Update-Handoff.ps1
```
