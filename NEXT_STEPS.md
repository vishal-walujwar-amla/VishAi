# NEXT_STEPS

Session handoff file 3 of 3. Work top to bottom. Before changing anything: read the files named in a task and check they still match this description (do not rebuild what exists, do not overwrite unrelated changes). No secrets here.

## Session start checklist
1. Read `PROJECT_CONTEXT.md`, `IMPLEMENTATION_STATUS.md`, this file and `CLAUDE.md`.
2. `git status` and `git log -5` if a repository exists (none at the time of writing: compare file timestamps instead, `Get-ChildItem -Recurse src,tests -File | Sort LastWriteTime -Desc | Select -First 30`).
3. Stop the running dev app before building (it locks `bin`): `Get-NetTCPConnection -LocalPort 7180 -State Listen | % { Stop-Process -Id $_.OwningProcess -Force }`.
4. `dotnet build src/ReportScheduler` and `dotnet test tests/ReportScheduler.Tests --filter "FullyQualifiedName~Etl|FullyQualifiedName~Migration"`.

## Before anything else (after the 2026-10-29 shell / auth change)
- Deployments that used `Admin__Password`: start the new version once with it still set (it is moved into `rpt.AppUsers`), run `sql/admin/Admin_Verify.sql`, then remove the setting. New installs: `dotnet ReportScheduler.dll admin provision --user admin`.
- Browser QA for the shell: `tests/qa/qa_shell.py` (needs `QA_BASE`, `QA_USER`, `QA_PASSWORD`, optional `QA_VIEWER`, `QA_VIEWER_PASSWORD`).
- Not yet done: a git repository (the user plans to commit after review).

## ZnodeUpgrade follow-ups (simple flow rebuilt 2026-10-31)
- 2026-11-04: Resume of a stopped run, queued-run recovery and the audit-length fix are in code and QA'd (full suite 1441/1441, qa_znode_flow 51/51) but NOT deployed: the user asked to fix and test first. Deploy only when they ask (`docker build -t vishai:<date>-resume .`, then the usual swap keeping `vishai-fixed-prev`). Acceptance on Docker: stop a run during a script, press ▶ Resume, see the same run # continue at the same step number.
- `qa_progress.py` "the investigation card names the check it is running" fails on the LocalDB QA app (the investigation finishes before a card is shown). Check whether it is only timing (give it a slower target) or a real regression.
- Each script now runs as one transaction (2026-11-02, zup-006). First real use: on a copy, make a script fail on purpose, then check that the database shows none of its changes and that Retry After Fix reruns it from batch 1. Watch the log for "runs batch by batch" to see which real Znode scripts cannot be protected (ALTER DATABASE, full-text and similar).
- Flaky test: `DbaPipelineScenarios.Several_workers_claiming_at_once_never_get_the_same_collector_run` failed in the full suite on 2026-11-02 and 2026-11-03 and passes alone (concurrency under load). Investigate the collector claim under parallel LocalDB load.
- Run `tests/qa/qa_znode_flow.py` after any ZnodeUpgrade change (app on a LocalDB application database, see its docstring; the start recipe is the one in `tests/qa/README.md` with `ConnectionStrings__SchedulerDb` pointed at a scratch LocalDB database).
- Git: history cleanup, instant stop, one-notice progress, step tracker, Toolkit database checkboxes, UI polish, version fix, after-upgrade scripts, Save project, project picker and the per-script transaction are not committed yet. Commit only when the user asks.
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
