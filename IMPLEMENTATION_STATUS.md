# IMPLEMENTATION_STATUS

Session handoff file 2 of 3. Update it at the end of every session or milestone (`scripts/Update-Handoff.ps1` refreshes the verification block automatically).
No secrets in this file.



## 2026-12-30 Security investigation: VishAi's own deep scans no longer reported as SQL injection (not deployed, not committed)
- Then made general: `OwnStatementLog` fingerprints every statement VishAi sends (SqlClient diagnostic events; `rpt.OwnStatements`, migration `own-001`) and the investigation skips any statement VishAi sent (monitoring, scans, console, toolkit, DBA actions), whichever source shows it. Tests `OwnStatementsTests` (+ LocalDB: real statements read back from Query Store, an application statement sent by sqlcmd still reported, survives a restart), browser `qa_investigate.py` 39/39 (now unticks "E-mail me"), unit suite 2020/2021 (the DbaPipelineScenarios concurrency test passed twice alone).
- Known (not changed): a background investigation (E-mail me / list) refuses server #0, the VishAi scheduler database, although the page offers it ("Server #0 was not found").
- Query Store stores a statement without the comment in front of it (checked on LocalDB), so the `/* VishAi payload scan */` marker was gone and the scan of wbst_klrt_pr showed as critical incident SQLI-8CC7F569. `SuspicionRules.IsPayloadScan` now also accepts the marker-less text when it fits the exact grammar. The summary note says "N queries sent by VishAi itself skipped", and time-based sender notes say VishAi's connections and queries are never listed.
- Tests: SecurityInvestigation unit + LocalDB 35/35.

## 2026-12-30 System databases left out of backup alerts (deployed, commit cf76dbb)
- master/model/msdb/tempdb never raise a backup alert or count as "without a recent full" on tiles (fleet queries `database_id > 4`).
- Database list and maintenance scan: `BackupCadence.JudgeSystem` = warning only when the last backup is older than `SystemBackupDays` (30, Monitor & AI settings); never backed up is not reported. DBA Intelligence `IncludeSystemDatabases` default false.
- Tests: 196/197 of backup/alert/health/compliance/monitoring filters passed; `DbaPerfLocalDbTests.Index_advice_finds_duplicate_and_missing_indexes...` ran 10+ min on LocalDB and failed/hung (index advice, unrelated to backups; check on a quiet machine).

## 2026-12-30 Command center for DBAs, fixes from the panels, Back keeps your place (deployed, commit a8df046)
- Command center (`command.js`, `Pages/Monitor/Index.cshtml`): every warning chip and the 🔔 badge on a server tile opens the alert drawer filtered to that server (`VAAlertCenter.open(null, { targetId, name, kind })`, the matching alert unfolded with ⚡ Fix / Acknowledge / Clear); views Cards / Compact (thin bars, about a third of the height) / List (one row per server); Group by Monitor group, Network, Platform, Health or none (Arrange only for group/network); the health legend filters by state; Fleet overview and Monitoring tools fold away (remembered); view/by/state in the address. Backups line on a tile opens `/Monitor/Databases?targetId=X&dbh=problems`.
- Database health (`databases.js`): each warning is a one-click fix through the action dialog (full/differential/log backup with a file in the last folder used, CHECKDB, AUTO_SHRINK/AUTO_CLOSE off, PAGE_VERIFY CHECKSUM, bring online, Azure size limit); load warnings open the CPU drill-down. "Needs attention" filter; filter, search, view and server in the address (`dbh`, `dbq`, `dbm`, `targetId`). `data-can-act` on the Databases and server pages = `NavCatalog.CanCall(POST /api/monitor/actions/run)`; `dba.js` is loaded on /Monitor/Databases for it.
- Maintenance panel folds to one line of counts (`va-mt-fold`). Chart legends hide/show lines (`charts.js`, kept across refreshes).
- Back (`va-nav.js`): the scroll position is held while panels load above it (was 900 -> 2352 px); Back closes an open Bootstrap modal/offcanvas instead of leaving the page (one history entry per open overlay, removed when closed another way; `data-va-no-history` opts out); tabs inside dialogs no longer add history.
- Tests: `tests/qa/qa_command_center.py` 37/37; qa_alert_drawer 32/32, qa_arrange 19/19, qa_backup_action 9/9, qa_alerts 26/26, qa_dock 20/20, qa_cpu_vpn 24/24 (on a clean run: a rerun right after its own cleanup reuses stale fleet ids), qa_themes 10/10 on the changed pages and views, qa_responsive 5/5 on them; navigation unit tests 88/88.

## 2026-12-29 Claude Desktop connector (MCP) (deployed, commit 286de5d)
- VishAi is a connector for Claude Desktop: `/mcp` (MCP over HTTPS), personal access tokens (`rpt.McpTokens`, migration mcp-001), 13 read-only tools that reuse VishAi's endpoints with the token owner's rights, audit `ClaudeDesktopTool`, page `/Monitor/ClaudeDesktop` (create/revoke tokens, download the bridge, copy the Claude Desktop settings), bridge `vishai-claude-bridge.cjs` (Node, `--use-system-ca`).
- Tests: `McpConnectorTests` + navigation/permission tests 158/158 (NAVIGATION-MAP.md regenerated). Browser `qa_claude_desktop` 38/38 (real bridge over stdio), `qa_themes` 10/10, `qa_responsive` 5/5.
- Not verified inside the real Claude Desktop app (the protocol was exercised through the bridge exactly as Claude Desktop starts it).

## 2026-12-29 AI services: Gemini and ChatGPT next to Claude; drop-downs; idle webstores (deployed, commit a09ab95)
- Monitor & AI settings: choose Claude (Anthropic), Gemini (Google) or ChatGPT (OpenAI); one encrypted key + model per service, Test connection per service, Load models (Gemini/OpenAI). Every AI feature (VishAI chat, Query Assistant, AI tuning, Webstore brief) uses the chosen service through `AiRouter`. Settings changes audited `AiSettingsChanged`. Schema: five nullable columns on `rpt.AiSettings` (bootstrapper ALTERs). VishAI answers say which service and model answered.
- Drop-down panels on Database/Website traffic close on a press outside (also over the globe), Escape, focus leaving, or opening another (`site.js`).
- Website traffic: idle webstores (no request, no finding) are no longer drawn on the globe or listed in the side list ("Show them").
- Tests: `AiProvidersTests` + AI-related suites 189/189. Browser: `qa_ai_providers` 35/35 (fake Gemini/OpenAI on 5198), `qa_themes` on Settings/Traffic/WebTraffic 10/10.
- Not verified against the real Gemini or OpenAI APIs (no keys here); request formats follow their documentation as of 2026-12-29.

## 2026-12-29 Traffic pain points, trusted addresses, Create index (deployed, commit d9bb840)
- Done: pain points card on Database traffic and Website traffic (`TrafficRca`, `/api/monitor/traffic/rca`, `traffic-rca.js`); collector records idle time and open transactions; trusted addresses (`rpt.TrafficTrusted`, migration `traf-004`, audited) drop findings on both pages; Ã¢Å“â€œ Trust on findings; stacked "Search this table" boxes fixed in `va-nav.js`; Create index on the server page's Missing indexes rows; dark outline success/danger buttons readable.
- Tests: `TrafficRcaTests` + traffic/web/webstore suites 237/237 (LocalDB included). Browser: `qa_traffic_rca` 32/32, `qa_traffic` 88/88, `qa_web_traffic` 40/40, `qa_webstore_health` 21/21, themes on Traffic/WebTraffic/Instance 10/10.
- Not verified against live production traffic; pool and pile-up thresholds are judgement calls (`TrafficRca` constants).

## 2026-12-28 Website traffic: Webstore health + VishAI brief (deployed, commit d9bb840)
- New card at the top of `/Monitor/WebTraffic` (`webstore-health.js`, `Services/Monitoring/Web/WebstoreHealth.cs`): every production webstore (WebSites grouped per server + database) with its database load from the Database traffic collector (`rpt.TrafficHourly` inside the roll-up span, `rpt.TrafficBuckets` outside, `wbst[_]%` only, 8 days): last hour vs its usual (median of the same hour on earlier days), 24 h sparkline with the usual line, CPU per 1000 requests vs usual, peak sessions, client machines (new ones marked). Works without any Cloudflare/log/GA source.
- `WebstoreJudge.Assess` (pure, 13 tests): down (usually Ã¢â€°Â¥ 50 req/h, under 5% now), drop (3 h under 40%), spike (Ã¢â€°Â¥ 500 and 3Ãƒâ€” usual), CPU per request 2.5Ãƒâ€” usual (Ã¢â€°Â¥ 1 CPU minute in 3 h), new client machine (Ã¢â€°Â¥ 100 req, Ã¢â€°Â¥ 2 days history), server offline/VPN, no data.
- `GET /api/monitor/web/health` (60 s shared cache, Heavy rate limit); `POST /api/monitor/web/health/ai` (Admin / `monitor.settings`, AI rate limit, 10 min cache, audited `WebstoreBrief`): Claude gets only aggregates and finding titles (no machine names, no SQL, `AiScrub.Secrets`); no API key or a failed call = rule-based summary.
- Globe: webstores without traffic are a small dot without a label (`quiet`), so the map is no longer a wall of "no traffic".
- Browser `tests/qa/qa_webstore_health.py` 21/21 (plants server id 990001), `qa_web_traffic` 40/40, `qa_themes` on the page 10/10.

## 2026-12-28 Command center: arrange servers and regroup them (deployed, commit d9bb840)
- "Ã¢â€¡â€ž Arrange servers" on the Command center (administrators and custom roles with `monitor.settings`; `data-can-move` from `NavCatalog.CanCall(POST /api/monitor/servers/move)`): drag a tile onto another group (moves it), within its group (reorders, saved by `VATiles`), or onto "Ã¯Â¼â€¹ New group"; tick several and use "Move to"; Ã¢â€“Â²Ã¢â€“Â¼ reorder groups (saved per user in prefs `command-group-order` + localStorage `va-cc-gorder`); Ã¢Å“Å½ renames a group for all its servers. Grouped by Network (VPN), Move to sets the server's network by hand (`NetworkZoneAuto = 0`).
- `ServerGroupsApi.cs`: `POST /api/monitor/servers/move` (Ã¢â€°Â¤ 500 ids, group or zone, audited `ServerGroupChanged`, FleetState updated at once) and `POST /api/monitor/groups/rename` (audited `ServerGroupRenamed`). Rights `TrafficRights.CanEdit`; prefixes added to `monitor.settings` in `Permissions.cs`; Viewer/Operator refused by the existing non-GET rule.
- Tests: `ServerGroupsTests` + navigation/permission set 97/97; browser `tests/qa/qa_arrange.py` 19/19 (fires HTML5 drag events itself: Playwright's mouse drag did not always start one); `qa_themes` on /Monitor 10/10.

## 2026-12-28 Database CPU drill-down; EST/CST network zones (VPN)
- CPU & activity dialog on every database tile (`/api/monitor/dbcpu`, `db-cpu.js`): running requests, CPU history, top CPU queries, waits, verdict with steps; Kill for those allowed. Azure SQL (per database, master fallback) and SQL Server (server CPU + database share).
- Network zones: detected from each server's time zone (EST/CST/...), or set on the server form; a zone whose servers all stop answering is "not connected (VPN)": state `vpn`, no offline alerts, one line on the Command center (servers hidden, Show them, Group by: Network), Dashboard figure, and every monitoring connection to it fails at once with the reason.
- Tests: `DatabaseCpuTests` 8, `NetworkZonesTests` 14 pass; wider monitoring set 477/478 (the known `DbaPerfLocalDbTests.Index_advice...` failure, same on the previous commit); browser `qa_cpu_vpn.py` 24/24, `qa_themes.py` on /Monitor, /Monitor/Databases, /Dashboard, /Databases/Edit 10/10.
- Not covered: the write modules (ZnodeUpgrade, Post Migration, script jobs, DB Migration, Profiler, Toolkit) do not use zones yet; no zone alert e-mail. Not verified against the real EST/CST VPNs.

## 2026-12-28 Guardrails: Allow changes for administrators
- Fixed: Allow changes could not be confirmed for servers whose names hold `|` and uneven spaces (exact text compare). `ConfirmText.Matches` (spaces/case ignored) is now used by `GuardrailsApi`, `WriteGate.Decide` and `DbaActionService` (disruptive actions).
- Admin Ã¢â‚¬Âº Guardrails: a Yes/No dialog replaces typing the name; new buttons "Allow changes on every server" / "Turn off on every server" (`POST /api/admin/guardrails/targets/all`, audited). Forbidden commands, the application-database rule and audit still apply.
- Tests: guardrails + DBA action tests 156 passed (new `ConfirmTextTests`); browser `qa_guardrails.py` 28/28 (scratch LocalDB `VishAiTrafficQa`, server name with pipes). The every-server buttons were not clicked in the browser test.

## Completed 2026-12-28: many databases at once (not deployed, not committed)
- **Bulk DBA actions**: any database-scoped, non-disruptive action (backup, index maintenance, statistics, CHECKDB, Ã¢â‚¬Â¦) on up to 200 server+database pairs; each one previewed, gated, run and audited on its own; confirm by typing the number of databases. From the Command center Maintenance panel and the Databases page (tick boxes + Run on selected).
- **Maintenance scan** on the Command center: backups (same cadence rule as the alerts), fragmented indexes, missing indexes, stale statistics per database; fixes in one click for the ticked databases; new action **Create an index** for missing-index suggestions. Databases the monitoring login cannot open are skipped with a note.
- **Security investigation**: many databases (any servers) in one background run; the report is e-mailed (summary in the body, full HTML attached, no statement text), kept encrypted, listed under Investigations, downloadable; `?run=<id>` opens it.
- Migration `ops-001-maintenance-investigations` (`rpt.MaintenanceScans`, `rpt.InvestigationRuns`).
- Tests: `BulkMaintenanceTests` 9/9 (incl. LocalDB scan queries); full suite 2086/2089: `DbaCollectorProcessTests` (known flaky) and `DbaPerfLocalDbTests.Index_adviceÃ¢â‚¬Â¦` fail; the latter fails identically on commit 45a6c51 (environment: 21 broken leftover test databases on LocalDB with HAS_DBACCESS = 0). Browser `qa_bulk_maintenance.py` 25/25, `qa_themes.py` on /Monitor, /Monitor/Investigate, /Monitor/Databases 10/10.

## Completed 2026-12-25: real places and open connections (Database traffic + Website traffic; not committed)
- Nothing is drawn at the viewer's location any more. Database servers: set place, named network, public address, default place (private servers only), else beside their busiest application servers of the last 24 h, else not placed. **Fix places** banner moves earlier "Your network" guesses (40.13.0.0/16 drawn in India) to their IP-table place.
- Webstores: placed where their domain is hosted (DNS + offline IP table, every 6 h), else at an evidence-placed database server, else listed as unplaced.
- Database traffic: **Open connections now** card (per server, database, client machine, program, login, place; running count; search) from `GET /api/monitor/traffic/live`.
- Website traffic: webstore Ãƒâ€” country table, Hosted at / Top countries columns.
- Ã°Å¸â€œâ€ž **Audit report** (one HTML file) on both pages.
- Tests: Traffic/WebTraffic/Backup/navigation 393 passed (new `TrafficServerPlaceTests`); browser `qa_traffic.py` 88/88, `qa_web_traffic.py` 40/40, `qa_themes.py` on both pages 10/10 (scratch LocalDB `VishAiTrafficQa`).
- Known: the IP table places a CDN-fronted webstore at the CDN edge; documentation addresses in QA have no country ("Unknown").

## Completed 2026-12-24: Website traffic (Monitoring ÃƒÂ¢Ã¢â€šÂ¬Ã‚Âº Website traffic, `/Monitor/WebTraffic`; deployed for verification, not committed)
- Webstores come from `dbo.ZnodeDomain` (`ApplicationType = 'WebStore'`, active, no localhost) in every `wbst_<client>_pr` database of the monitored servers, read every 6 h or on demand (`WebTrafficService.DiscoverAsync`) and kept in `rpt.WebSites`; page loads never touch client databases.
- Hit sources (`rpt.WebSources`, secrets Data-Protection encrypted, write-only): Cloudflare GraphQL (requests + firewall events), Azure Blob web server logs (W3C / Front Door / App Gateway JSON / combined, read position per file in `rpt.WebLogCursors`), the tracking script (`/collect/vishai.js` + anonymous `POST /collect/hit`, key per site, 4 KB cap, 120/min per IP, bounded buffer, copied-site = phishing event), Google Analytics 4 (service-account JWT, no IPs), plus log upload on the page.
- Stored as 5-minute hits (`rpt.WebHits`), hourly pages per visitor (`rpt.WebVisits`, 50 per visitor and hour), suspicious requests (`rpt.WebEvents`); 30 / 90 days kept. Migration `web-001-web-traffic`.
- Findings (`WebThreats.Detect`, pure): SQL injection, XSS, traversal, command injection, probing, attack tools, open redirect, lookalike referrer/host, copied store, password guessing, credential stuffing, card testing, floods, error storms, scrapers. Query values shown to administrators only.
- Page: globe (same NASA/OSM globe), webstore checklist, sources, measure, bots, KPIs, timeline, Security / Visitors (visitor window with pages per hour) / Pages / Countries & browsers / Suspicious requests / Webstores tabs, CSV downloads, Sources & webstores window (Admin or `monitor.settings`; audited `WebSiteSaved`, `WebSourceSaved`, `WebSourceDeleted`, `WebSitesRefreshed`, `WebLogsUploaded`).
- Tests: `WebTrafficTests` (57 pure + 1 LocalDB), browser `tests/qa/qa_web_traffic.py` 36/36, `qa_themes.py` on the page 10/10. Not verified against real Cloudflare, Google Analytics or Azure log containers.

## Completed 2026-12-24: traffic threat analysis ("which data has been moved over the internet")
- ÃƒÂ°Ã…Â¸Ã¢â‚¬ÂÃ…Â½ Analyse on every Database traffic finding with an address (administrators): verdict with reasons, what moved (totals, timeline, busiest 5 minutes, hours of day, databases/logins/programs/hosts, share of the server, first seen), which statements most likely returned the data (Query Store + plan cache; "exact" when a live session from the address ran it), the tables they read with row counts and sensitive column names (never values), who is connected now, the login's roles, next steps, an Extended Events capture script, Copy report / Download .txt. Audited.
- Fixed: "-1079 s ago" on findings (last seen = end of an hourly step in the future); floating helper buttons covered dialog footers.
- Limits: the database never records the sender of a statement, so statements are "likely" unless the session is still connected; bytes are packets ÃƒÆ’Ã¢â‚¬â€ packet size (upper bound); not verified against a live production server.
- Tests: `TrafficAnalysisTests` (+ LocalDB), `qa_traffic_analysis.py` 22/22, `qa_traffic.py` 78/78, `qa_dock.py` 20/20.

## Fixed 2026-12-23: no "last full backup" warning for a weekly full + differential + log strategy
- The Health check warned once a full backup was 2 days old, and the database list flagged a full older than 7 days as critical (every Sunday before the new full) and ignored differentials there. The owner's strategy (full Sunday, differential every 3 h, log every 5 min) restores to any minute, so that was noise.
- One rule now (`Services/Monitoring/BackupCadence.cs`): a full is on time until the full backup interval (new setting "A full backup is taken every (days)", default 7, Monitor & AI settings) plus a day; a missed full is a warning while differentials/logs continue, critical when they stopped. Used by the database list, the Health check query and (through differential/log ages) the ZnodeUpgrade advice, which now says point-in-time restore is possible instead of "take a new full backup" (kit copy updated too). The backup alert already counted differentials; only its wording said "full backup".
- Tests: `BackupCadenceTests` (pure + Health check SQL), `BackupCadenceLocalDbTests` (real full/diff/log backups on LocalDB with aged history), updated `UsersAndMonitoringTests`, `AlertEvidenceTests`, `ZnodeUpgradeTests` (app and kit).

## Fixed 2026-12-23: DBA backups from the server page

- Guardrails (guard-001 locked every server) refused **Back up a database** with "Changes are switched off". Backups and backup verification change no data, so they now run on any server (`WriteRequest.NoDataChange`, `ActionDef.ChangesData`); still previewed, confirmed, checked for forbidden/destructive SQL and audited. Everything else still needs Allow changes.
- Also fixed: the backup failed on SQL Server Express (COMPRESSION not supported): compression is now skipped on Express by the generated script; `RESTORE VERIFYONLY` is no longer classed as destructive.
- Tests: Guardrails + DbaAction* 143/143 (incl. a real backup on LocalDB with changes off), `qa_backup_action.py` 9/9.

## Completed 2026-12-23: Traffic filter fix, measures tick list, colour themes

- Database traffic: the filter card clipped the Servers & databases drop-down (the reported "filter not working"); fixed (`traffic.css` `.trf-filters`). Databases can be picked by hand after Untick all, half-ticked servers, search + Only matching. Measure is now a tick list with All measures and Size by; ticked measures show on the globe, flows and tooltips.
- Six colour themes (`wwwroot/css/themes.css`, header menu). Dark-mode fixes: Security investigation panels (verdict, What to do next, tables), Bootstrap light helpers, outline buttons, status colours, Nexus button, traffic severity badges.
- Tests: `qa_themes.py` 10/10 (66 pages x 6 themes, contrast >= 3:1), `qa_traffic.py` 78/78, `qa_smoke.py` 92/93 (`/Dba/Instance?id=0` 404 resource, existing).

## Fixed 2026-12-23: DBA deadlocks missed on busy SQL Servers

- `system_health`'s ring buffer XML is capped (about 4 MB, `truncated="1"`) and then leaves out the newest deadlocks; the collector read only that. `DeadlocksAsync` now also reads the event files (`DbaCollectionService.ReadDeadlockFilesAsync`), merged by key.
- The time filter must be `CAST(timestamp_utc AS datetime2) >= @since`: a bare `timestamp_utc` predicate returned 0 of 14 rows on SQL Server 2019 (pushed into the file reader).
- `A_real_deadlock_is_read_stored_once_and_alerted` waits up to 150 s (file dispatch latency 120 s). Tests: DbaPerf* + Guardrails 85/85.

## Completed 2026-12-23: Guardrails (write gate, tamper-evident audit, abuse limits, AI scrubbing)
- Asked: "implement guard rail, I don't want any vulnerable activity from this tool or in this tool". The owner chose all four layers and "Lock everything" for existing servers.
- **Write gate** (`Services/Guardrails/WriteGate.cs`, `SqlRisk.cs`).
  - Wired into console, Toolkit, kill, DBA actions, AI apply, ZnodeUpgrade (start with typed database + every job start + restore), Post Migration (start + every script), script jobs (approval check + every step), DB Migration (approve + every attempt), CSV import, Profiler apply/rollback/copy/drop.
  - Order: lock switch, unknown target, application database (`m:0`, same server+database, or VishAi fingerprint), vault grant, Allow changes, forbidden SQL (also hidden in dynamic SQL / brackets / joined strings), typed name for production or destructive.
  - Audit row is written before the change; the change is refused if it cannot be written.
- **Admin ÃƒÂ¢Ã¢â€šÂ¬Ã‚Âº Guardrails** (`/Admin/Guardrails`, `/api/admin/guardrails`, `admin-guardrails.js`): Lock all changes (typed LOCK/UNLOCK), Allow changes + production per registered server / vault entry / saved connection (typed name to loosen), audit chain check, recent decisions.
- **Tamper-evident audit** (`AuditChain.cs`): RowHash HMAC chain on MonitorAudit, AzsAudit, ProfilerFixEvents (`AuditSealer`, 15 s, stops at rows younger than 5 s); triggers refuse UPDATE/DELETE; foreign keys block TRUNCATE; heads in `rpt.GuardAuditHeads`. Key `Guard:AuditKey`, else a stored protected key.
- **Abuse limits** (`AbuseLimits.cs`): rate limits (sign-in 10/min per IP, AI 20, console 30, heavy reports 30, mail 5, any API 600 per user per minute, 429 JSON). One middleware requires `X-VishAi-Request` on every changing API call; `site.js` adds it. Hangfire dashboard read-only.
- **AI** (`AiScrub.cs`): literals always redacted (setting can't turn it off); secrets scrubbed from chat question/history; literals + secrets scrubbed from selected text, fleet errors, assistant SQL/errors; web search only switchable by an administrator.
- Migration `guard-001-guardrails`: GuardSettings/GuardTargets/GuardAuditHeads/GuardAuditPins, `MigrationConnections.AllowChanges`, **Allow changes off on every registered server and vault entry**, RowHash + triggers.
- `m:0` no longer listed as a ZnodeUpgrade / Post Migration / script-job target.
- Docs: `docs/guardrails/README.md`, README Safety, CLAUDE.md section.
- Found by the full suite: EF Core inserts with `OUTPUT`, which SQL Server refuses on a table with triggers, so every audit write would have failed (MonitorAuditor hid it). The three audit tables are now mapped with `HasTrigger(...)`; `GuardrailsLocalDbTests` writes all three through EF. `MaintenanceLocalDbTests` backdated an audit row: it now switches the trigger off around that, as only a database owner could.
- Tests: guardrails 80/80. Browser `qa_guardrails.py` 26/26, `qa_sanity.py` 19/19, `qa_smoke.py` 92/93 (`/Dba/Instance?id=0` answers 404 for a server without a DBA profile; that is existing behaviour, not a guardrail).
- Not done: the Znode UpgradeKit copy has no guardrails; `qa_znode_upgrade.py`, `qa_znode_flow.py` and `qa_post_migration.py` still pick `m:0` and need a registered LocalDB server with Allow changes.

## Completed 2026-12-22 (evening): traffic page never stalls; security fixes; DBA metric index
- Asked: the traffic page still said "too busy" and was not usable; check the code for vulnerabilities; fresh build to Docker and git.
- Live log: most loads took 1-6 s after the roll-up, one 30-day view timed out (older days not yet summed: 6 h per poll). Fixes: backfill repeats within an 8 s budget per poll; long views read at most 24 h of 5-minute rows beyond the hourly sums and say so (`PartialFromUtc`); at most 3 reports at once; refresh reuses a result younger than 5 s; a busy database keeps the last figures and retries once by itself; the closed checklist no longer draws a bar under its button.
- DBA Intelligence: "latest blocking / open transaction / backup horizon" queries scanned every sample (30 s timeouts in the log): new index `IX_DbaMetricSample_Latest` (migration `dba-006-metric-latest`).
- Security review of eb2f70e..HEAD (no critical/high; no vulnerable packages): fixed GeoIP gzip-bomb memory exhaustion (1.5 GB unpack cap, 4096-char lines, 20 M ranges), unbounded concurrent report calculations (gate of 3, database name ÃƒÂ¢Ã¢â‚¬Â°Ã‚Â¤ 128, refresh limit), CSV formula guard for tab/CR, regex-timeout fallback in injection forensics keeps the tables found.
- Tests: traffic/security/DBA subset 285/286 (the 1 LocalDB perf test passed alone); browser `qa_traffic.py` 67/67.

## Completed 2026-12-22 (last): Database traffic servers & databases checklist (deployed `vishai:2026-12-22-traffic-filter`)
- Asked: checkboxes per server to filter traffic out, and database-level requests shown when an instance has many databases, in a simpler way.
- One "Servers & databases" checklist replaced the Server and Database drop-downs: a box per server and per database with requests ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬Ëœ / responses ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬Å“, Only / Show all / Untick all; the API takes `hide=<id>` / `hide=<id>:<db>` (`TrafficHide`, `TrafficReport.Without`) and returns `allDatabases` for the checklist. The Databases tab shows requests and responses per database.
- Tests: `TrafficSpeedTests` +3 (hide parsing, key, per-database totals); all 116 traffic tests pass; browser `qa_traffic.py` 59/59 on scratch LocalDB `VishAiTrafficQa`.
- Git: the earlier work of the day is commit 87ac2da (pushed to `feature/znode-upgrade` and `main`); this checklist is committed after it.

## Completed 2026-12-22 (later): DBA Intelligence on Azure SQL Database; Database traffic speed and clarity (commit 87ac2da)
- Asked: DBA assistance showed "Unsupported" for Azure SQL Database; the traffic page was slow for all databases and then failed with "Could not load the traffic: HTTP 500"; country-level points could be zoomed to street level; flows showed "<1/h" or "No traffic with a place" with the measure "Connections opened"; make it simpler.
- Azure SQL Database: every DBA collector applies (backups from `sys.dm_database_backups` judged on recency, database space against its maximum size, perf/waits/file IO/log, blocking, deadlocks from master telemetry or database XE, queries, indexes, configuration); a logical server (master) reads each database. Details: `docs/dba/IMPLEMENTATION-STATUS.md`.
- Traffic HTTP 500 = SQL timeout (Error -2) of the report query on the overloaded application database (THREADPOOL waits; a 24 h view took 16-64 s). Fix: hourly roll-up `rpt.TrafficHourly` (migration `traf-003-hourly-rollup`, `TrafficRollup`), single-threaded queries, one shared calculation per view per minute (`SharedResultCache`), 503 with a plain message instead of 500, parallel DNS in `/config` (was 23 s).
- Page: routes never disappear because of the measure, flows show totals for the period (rate as a hint), country-only places fade out past country zoom and fly to country zoom, a one-line plain summary above the map.
- Tests: see the verification block; new `TrafficSpeedTests` (plan, shared cache) and `TrafficRollupLocalDbTests` (hourly path = 5-minute path, late bucket, known-before, prune), `DbaAzureDbTests`.
- Not verified: a live Azure SQL Database; the roll-up catching up on the real VishAiDB history (it backfills 6 hours per poll after the upgrade, so 30 days takes about two hours of polls).

## Completed 2026-12-22: Database traffic NASA globe with street zoom and city-level places (deployed `vishai:2026-12-22-globe`, not committed)
- Monitoring ÃƒÂ¢Ã¢â€šÂ¬Ã‚Âº Database traffic now draws a 3D globe (MapLibre GL 6.23.1 in `wwwroot/lib`, `wwwroot/js/traffic-globe.js`): NASA GIBS Blue Marble (day) / Black Marble (night) imagery, OpenStreetMap streets from zoom 5 down to street level, routes with moving packets (requests to the server, responses back), a Live flows panel with requests/responses per database per route and "Only" buttons, Satellite/Night/Streets, Globe/Flat, Packets. Huge labels from the old zoomed SVG are gone (HTML markers, decluttered).
- Fallbacks: built-in NASA tiles z0ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Å“3 (`wwwroot/data/globe/`, `scripts/build-globe-tiles.mjs`) when the tile hosts are unreachable; the old SVG map without WebGL or with `?map=flat`.
- City-level IP table: Places & networks ÃƒÂ¢Ã¢â€šÂ¬Ã‚Âº Download city table (DB-IP city Lite, about 85 MB, 7.5 M ranges, about 160 MB server memory, stored as 30 MB gzip binary, loads in about 0.4 s). Country table unchanged and still the default.
- `TrafficMap` widens the CSP (img/connect) and sets `Referrer-Policy: strict-origin-when-cross-origin` only on `/Monitor/Traffic`; tile templates `Traffic:MapDayTiles/MapNightTiles/MapStreetTiles` validated.
- Tests: full suite 1876/1876; browser `qa_traffic.py` 48/48 (globe, flows, base maps, zoom, CSP, city button, flat fallback, 390 px); street-level zoom on London checked by screenshot.
- Not verified: the container's / users' browsers reaching gibs.earthdata.nasa.gov and tile.openstreetmap.org from the office network; the city download inside the container (85 MB, needs internet and `Traffic:MaxGeoIpMb` 160, the default).

## Completed 2026-12-21: Database traffic security, automatic map placement, own payload scan not reported (not committed)
- Asked: a proper, simpler map that configures itself and shows traffic by database; suspicious addresses, vulnerabilities and hacking techniques on the Database traffic module; the app's own payload scan must not be reported as SQL injection.
- Map: servers placed automatically (set ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬â„¢ named network ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬â„¢ public/cloud address country ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬â„¢ default ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬â„¢ browser time zone) and **Auto-configure** (preview, then saves the default place and `/16` networks for LANs on public ranges, audited). Auto-fit zoom, co-located servers spread, sources beside their server, taller map on phones, Threats-only mode, Databases/Sources/Threats side tabs (click a database to filter the page), warning when a server is drawn in another country by its address (10x-Local 190.190.0.93 ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬â„¢ Argentina).
- Security: failed sign-ins (`TrafficLoginWatch`: error log with names, else connectivity ring buffer; `rpt.TrafficLoginFailures`, migration `traf-002-login-failures`) and `TrafficThreats` (MITRE ATT&CK: attack tools, scanners, guessing/spraying, guessing then a working connection as a guessed login, blocked networks, privileged/app logins from the internet, new countries/addresses, floods, large transfers, masquerading). Verdict bar, severity tiles, findings table (cards on phones) with What to do and ÃƒÂ°Ã…Â¸Ã…Â¡Ã‚Â« Block, red routes on the map, findings CSV. The app's own EF sessions are now named `VishAi` and left out.
- Fixed: guessing followed by "success" from `<named pipe>` (every local program shares that address) was reported as critical; success now has to use a guessed login, and without login names only an address that is one client counts.
- Fixed (Security investigation): `/* VishAi payload scan */` was reported as an SQL injection incident when a statement source cut it at 8,000 characters (tables with more than about 6 text columns): the strict grammar failed on the cut text. Scans are now split per column group (ÃƒÂ¢Ã¢â‚¬Â°Ã‚Â¤ 7,000 characters) and a cut text is recognised when everything visible fits the grammar; marker-borrowing attacks stay visible (tests).
- Verified: traffic, investigation and forensics tests 180/180 (new `TrafficSecurityTests.cs`, LocalDB test with real failed sign-ins); full suite 1855/1857 with the 2 known LocalDB-load flakes (`DbaCollectorProcessTests` passed when rerun alone, `Several_workers_ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦` passed alone); `qa_traffic.py` 36/36 on a scratch LocalDB application database (it now opens its own sqlcmd client); real failed sign-ins stored by the running app (error log, login names); headless screenshots at 1440/900/390 px light and dark with synthetic data (no JS errors, no sideways scroll).
- Deployed 2026-12-21: Docker image `vishai:2026-12-21-traffic-security` in `vishai-fixed` (rollback `vishai-fixed-prev` = `vishai:2026-12-17-incidents`); migration `traf-002` applied on start; /healthz 200; live failed sign-ins read from the error log on a monitored server.
- Not verified: the page on the production data by eye (sign-in needed); Azure SQL Database (no failed sign-ins there).

## Completed 2026-12-17: SQL injection incidents (where it starts, who sent it, report for the team; not committed)
- Asked: more detail per injection so a DBA can identify it and report it. New `Services/Monitoring/Audit/InjectionForensics.cs` (pure) + `SecurityInvestigator.EnrichAsync`/`TrafficSourcesAsync`: incident id, CWE-89/OWASP/ATT&CK classification, techniques, where the injection starts (app part vs injected text, code search hint), origin (procedure/prepared/ad hoc), run statistics, tables reached (ScriptDom) with rows and sensitive column names, exact sender (open session) or time-matched clients from Database traffic with places, steps and a plain-text report. `investigate.js`: incident register, per-incident panel, Copy report, Download .txt, Incidents CSV; severity badges show names (they showed 2/3/4).
- Fixed false positives found in QA: Hangfire's schema install script (quote at line end, comment / DECLARE on the next line) and `AND object_id = OBJECT_ID(` were reported as Critical/High injections. Rules `sqli-stacked`/`sqli-comment` now need the same line, `sqli-tautology` excludes a following `(`.
- Verified: investigation/rules/forensics/change-audit tests 104/104 (new `InjectionForensicsTests`, false-positive and one-line attack theories, LocalDB incident test with exact + time-matched senders); `qa_investigate.py` 39/39 on a scratch LocalDB application database (incident panel, clipboard report, .txt, CSV, badge names); screenshot checked. Full suite 1818/1819: the one failure, `DbaCollectorProcessTests` (untouched, starts a process), passed 2/2 alone.
- Deployed 2026-12-17: Docker image `vishai:2026-12-17-incidents` in `vishai-fixed` (rollback `vishai-fixed-prev` = `vishai:2026-12-17-secdeep`); /healthz, /Login and the new investigate.js answer on 8080 and 8443.
- Not verified: a production server; the time match needs Database traffic collecting on that server.

## Completed 2026-12-17: Security investigation deep scan + re-run fix (deployed with Database traffic, not committed)
- Bug "SQL injection findings disappear when the investigation is run again": rows past 150 were dropped as they arrived (before sorting), the plan cache was read as only the newest 4000 rows (`ORDER BY last_execution_time DESC`) and Query Store as an arbitrary 4000, and a re-run also met the first run's own catalog queries (password hashes etc.) and flagged them. Fixed in `SecurityInvestigator`: rows ranked worst first then cut (`Add`/`Order`/`Score`, `KeepRows` 2000), every statement in the window streamed (`MaxStatements` 50,000 per source, plan cache one row per batch and per shape), own queries skipped (`RememberOwn`/`IsOwn`, payload scan by exact grammar).
- Deeper: plan stubs/shells; last batch of every open session with login/host/address (`session-sql`); errors from `RING_BUFFER_EXCEPTION` (`errors`); injection entry-point routines (`injectable`); dangerous permissions (`grants`); attack text stored in table data (`data`, option "Deep scan", counts only).
- Faster: checks run 4 at a time on their own connections; big reads stream instead of materialising.
- Verified: `SecurityInvestigationDeepTests` (pure + `SecurityInvestigatorLocalDbTests`, which runs the investigation twice on a planted LocalDB database) 3/3 consecutive passes; `qa_investigate.py` 30/30 on a scratch LocalDB application database (incl. a second run from the page and the deep option off); a full run takes 0.3-0.9 s on LocalDB.
- Learned: the exception ring buffer does NOT keep syntax errors (102/105/108/205/207) of a batch sent by a client (only inside dynamic SQL under TRY/CATCH); runtime errors such as 245 are kept. The finding says so.
- Full suite 1799/1800: the one failure, `DbaCollectorProcessTests` (untouched, starts a process), passed 2/2 when rerun alone.
- Deployed 2026-12-17: Docker image `vishai:2026-12-17-secdeep` in `vishai-fixed` (rollback `vishai-fixed-prev` = `vishai:2026-12-03-perf`); migration `traf-001` applied on start.
- Not verified: a production-size plan cache (timing of the 50,000-row read), Azure SQL Database (ring buffer not available there; reported "not checked").

## Completed 2026-12-10: Database traffic dashboard (Monitoring ÃƒÂ¢Ã¢â€šÂ¬Ã‚Âº Database traffic, deployed 2026-12-17, not committed)
- `/Monitor/Traffic`: world map (Equal Earth, countries shaded, source ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬â„¢ server routes, halo for same-machine/private traffic, zoom/pan, tooltips), six headline figures, top sources, timeline by country (chart or table), regions (continent / sub-region), source ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬â„¢ server ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬â„¢ database Sankey, bars by country/server/application/database/login, top clients (CSV), collection status per server. Settings panel: IP-to-country table (download DB-IP Lite or upload), server places (Azure region or lat/lon, default row), named networks (CIDR).
- Backend: `Services/Monitoring/Traffic/*` (collector every 30 s on the applock holder, pure accumulator, offline GeoIP + named networks, report builder, API `/api/monitor/traffic`), migration `traf-001-database-traffic` (4 tables), tile in `NavCatalog`, prefix added to `monitor.settings`. Docs: `docs/traffic/README.md`, README section, CLAUDE.md section. Map data built by `scripts/build-world-map.mjs` (Natural Earth).
- Verified: full unit suite 1769/1769 (52 new in `TrafficTests.cs`, incl. LocalDB collector test with a real client connection); `NAVIGATION-MAP.md` regenerated; `qa_traffic.py` 30/30 on a scratch LocalDB application database (DB-IP 2026-12 table uploaded, 711k ranges); light and dark screenshots checked by eye with synthetic rows in that scratch database only. A second full run (from Update-Handoff) had one LocalDB failure in the untouched `Several_workers_claiming_at_once_never_get_the_same_collector_run` while a scratch database was being dropped; it passed 3/3 alone (known LocalDB flakiness), so the block below was refreshed with -SkipTests.
- Not verified: live Azure SQL Database / Managed Instance (the master-per-database loop), multi-instance leader hand-over, the DB-IP download from inside the Docker container (outbound https to download.db-ip.com).

## Completed 2026-12-02: UpgradeKit runs without any setup (Setup page + Configuration tab)
- First start without configuration opens **Setup**: finds the local SQL Server, creates the database (if missing), tables, first administrator, loads the scripts (bundle next to the app, uploaded zip, or a VishAi database) in the background and restarts itself in-process. **Configuration** tab (admins): database move, e-mail (+test), name/address/workers, load scripts, restart; settings in `App_Data/zuk-settings.json` (secrets encrypted, gitignored).
- Verified: `qa_zero_config.py` 25/25 (published app, no configuration, LocalDB database created, 19 scripts loaded, SMTP password only encrypted on disk, restart after Configuration changes keeps the session); `qa_kit.py` 63/63 on the new host; kit tests 150/150 (`HostSetupTests` new); a repository run (`dotnet run`, launch profile) shows Setup when no connection string is set. Setup folder `E:\poc\ZnodeUpgradeKit-setup(.zip)` refreshed: `start.ps1` only, no prompts.
- Not verified: IIS (restart = process stop) and the container's setup mode with a token from another machine.

## Completed 2026-12-02: UpgradeKit setup folder (scripts bundle)
- `ZukSetup` (export/import of a bundle: manifest.json + ordered .sql files of the library, projects with plans and post scripts, Post Migration menus; script jobs as reference JSON), host CLI `setup export|import`, `modules/ZnodeUpgradeKit/setup/` (`make-setup.ps1`, `setup.ps1`, `start.ps1`, README incl. IIS).
- Built `E:\poc\ZnodeUpgradeKit-setup` (+ `.zip`, 41 MB) from the VishAi application database (read only; nothing created there): 19 library scripts (9.6.0 to 10x), 8 projects (10 post scripts, 4 plans), 1 menu, 1 script job for reference. Not in git (proprietary scripts; the repo is public).
- Verified: import into a fresh LocalDB database twice (order, SHA-256, versions identical, one revision each), `setup.ps1` end to end, the published app in Production over https (sign-in, 19 scripts, 8 projects). Kit tests 144/144 (new `SetupBundleTests`).
- Incident: an older build ran the full app against the VishAi database once and created an empty `rpt.HostUsers`; it was confirmed empty and dropped.

## Completed 2026-12-02: Znode UpgradeKit (ZnodeUpgrade as a separate application / embeddable kit)
- New folder `modules/ZnodeUpgradeKit` with its own solution: `src/Znode.UpgradeKit` (Razor Class Library, net8.0 + net10.0: ZnodeUpgrade 9x to 10x, Post Migration Scripts, Scheduled script jobs, Upgrade Center, plus new Connections and Audit pages), `src/Znode.UpgradeKit.Host` (standalone app: sign-in, users and permissions, Hangfire dashboard, CLI), `samples/EmbedInMyApp` (net8.0 host with its own sign-in and layout), tests, docs (`README.md`, `INTEGRATION.md`, module guides), `Dockerfile`.
- Integration points replace VishAi services: connection source, audit, mailer, user directory, progress, rights (`ZukAccess`). Schema configurable (`zup` default, `rpt` shares a VishAi database; same migration ids and same target-database upgrade lock name).
- Tests: kit `dotnet test` 142/142 (unit + LocalDB); browser `qa_kit.py` 63/63 on a scratch LocalDB database (sign-in, menu, connections, upgrade with error + ignore, post-migration run, script job approve + run, audit, phone width, view-only user refused); the net8 sample was run and showed the kit inside its own layout with no errors; `dotnet pack` produces one package with net8.0 + net10.0 and the static assets. Release build 0 warnings.
- VishAi itself is unchanged (it keeps its own copy of the modules).
- Docker: `modules/ZnodeUpgradeKit/Dockerfile` builds (image 579 MB) and the app starts in the container (stopped at the database connection, no SQL Server reachable from it here).
- Not verified: the container against a real database, a host already using Hangfire (`Hangfire: Host`), a real Znode database.

## Completed 2026-12-02: Blob insights
- New page Azure Storage ÃƒÂ¢Ã¢â€šÂ¬Ã‚Âº **Blob insights** (`/Storage/Insights`): leased, legal-hold and immutable files, the 200 largest and 200 oldest files of every storage account, from the latest inventory scan; "Scan all accounts now"; KPIs (protected, leased, leased backups, legal hold, immutable, containers held as a whole); leased backups grouped by backup set with the usual cause (failed BACKUP TO URL); filters, order, pages and CSV; each file has "Open in Azure portal", "Container", "Browse here", "Copy path" and How to release (portal steps + az CLI). Nothing is released or deleted by the app.
- Inventory scans now also read container legal hold / retention policy and store the insight rows (older inventories' rows are removed).
- Tests: `AzureStorageInsightsTests.cs` (pure + LocalDB) pass; browser `qa_blob_insights.py` 27/27 on Azurite.
- Not verified: the portal deep-link format against the live Azure portal (blade URLs are the portal's own format, not a documented API); the account link `/containersList` is the stable fallback.

## Completed 2026-12-02: Dry run scope, protected files, results paging
- **Dry run scanned every blob**: a bulk dry run could only be narrowed by one common prefix, so each container was listed whole. Step 1 now has **Choose foldersÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦** per container (browse and tick folders); the dry run lists only those prefixes on the Azure side. Dry run workers 3 ÃƒÂ¢Ã¢â‚¬Â Ã¢â‚¬â„¢ 6.
- **Held / immutable files looked deletable** (bug): listings never asked Azure for legal hold and immutability. Fixed (ListTraits), plus container-level legal hold and retention policy are read before deciding.
- **Protected files**: the bulk results show ÃƒÂ°Ã…Â¸Ã¢â‚¬ÂÃ¢â‚¬â„¢ N protected files with the reason (leased / legal hold / container legal hold / immutable until), the Azure portal steps and the Azure CLI command to release each one, a portal link for the account and a CSV. The app never releases anything.
- **Results paging bug**: the table refreshed every 2 s and jumped back to page 1. It now has its own pages (25/50/100/200), order (activity: deleting first, then scanning, then ready by size, done, failed), filter and keeps them across refreshes; the open/closed state of the scope list and the protected list is kept too. Run detail lists newest files first while a run is active.
- Tests: `AzureStorageScopeTests.cs` (pure + LocalDB: folder scope, container legal hold, release text, portal link), `AzureStorageSdkTests` on Azurite (new traits, container protection) 2/2; browser `qa_bulk_scope.py` 22/22, `qa_azure_storage.py` 122/122, `qa_maintenance.py` 32/32.

## Completed 2026-12-02: Counter reset, queue reset and log cleanup
- **Azure Storage ÃƒÂ¢Ã¢â€šÂ¬Ã‚Âº Storage jobs / Bulk cleanup ÃƒÂ¢Ã¢â€šÂ¬Ã‚Âº Maintenance** (administrators): scan and delete queue counts, queue reset (typed RESET; running runs only when ticked), overview counters reset (counts from the reset, audited), run history cleanup (typed DELETE, older than N days, kind filter; audit trail kept; young runs and dry runs in use kept).
- **Admin ÃƒÂ¢Ã¢â€šÂ¬Ã‚Âº Background jobs** (new tile): every Hangfire queue with waiting/running counts and job types, servers, queue reset, counters reset (succeeded/deleted totals and graphs), job history cleanup (failed/deleted/succeeded older than N days). All audited.
- Bug found by the tests and fixed before release: a deleted Hangfire job keeps its queue row until a worker fetches it, so a naive reset loop deleted the same jobs again and again; the reset now deletes each waiting job once and removes the stale queue rows.
- Tests: `MaintenanceTests.cs` (rights; storage maintenance on LocalDB; background maintenance on Hangfire's real SQL storage: queue reset, storage-queue reset stops runs, counters, history with a real worker); browser `tests/qa/qa_maintenance.py` 32/32 on a scratch LocalDB application database.

## Completed 2026-12-01: Bug fixes from the production logs
- **Bulk cleanup stuck on "Queued"** (`/Storage/Cleanup`): 70 bulk delete runs (~30,000 files each, about 4 deletes/s) held all 5 shared Hangfire workers for hours, so dry runs, reports and backups waited. Storage runs now have their own queues/workers (`storage` for scans, `storage_delete` for deletes), deletes go to Azure 16 at a time, queued runs whose Hangfire job failed or vanished (a stopping container failed 56 of them) get a new job on the next sweep, and an interrupted execute can be executed again (continues with the files left).
- **Alert engine crash**: a server listing the same volume twice (C:\ twice) made `AlertEngine.ProcessAsync` throw for the whole poll. Volumes are judged once per mount (worst row) and duplicate candidates keep the most severe.
- **Noise**: a second delete click on a busy container is answered before the insert (no failed-insert error in the log). The DBA incident unique-index race is expected and handled; left as is.
- Not code: monitoring timeouts / "Name or service not known" / "Success [SocketException]" for some 9x/10x servers are network or name resolution from the container (they also occur in the previous image).
- Tests: `An_interrupted_delete_can_be_executed_again_and_continues_with_the_files_left`, `A_volume_listed_twice_gives_one_alert_judged_by_its_worst_row`.

## Completed 2026-12-01: HTTPS-only and encrypted outbound traffic (production exposure)
- Inbound: outside Development plain HTTP is refused (page GET/HEAD 308 to https, others 400; `/healthz` and direct loopback calls exempt; `Hosting:RequireHttps`), HSTS 365 days, antiforgery cookie Secure + SameSite Strict, optional `Hosting:KnownProxies`, `/_local/unlock-login` also refuses requests that carried forwarded headers (`X-Original-For`).
- Outbound: `SecureUrl` (https, http only to loopback) for `Ai:BaseUrl` (both Claude clients), `App:PublicBaseUrl`, `Dba:PublicBaseUrl`; allowed-host reset links always https; Toolkit links https only (manual and import); VishAI web learning https only, ports 443/8443.
- SMTP: Automatic never falls back to clear text (465 SSL, else required STARTTLS); None only to a loopback relay.
- SQL: saving a network target (Databases, Migration connections) with Encrypt off is refused; local servers ((localdb), ".", loopback) exempt. Existing saved connections are not changed at runtime.
- Docker (local): container now serves HTTPS itself on https://127.0.0.1:8080 and https://localhost:8443 with the trusted .NET dev certificate (`%USERPROFILE%\.vishai\certs`, mounted read-only); plain http is gone.
- Tests: `TransportSecurityTests` (new) + updated Claude/UrlGuard tests; full suite 1679/1679.
- Known gaps (not changed): CSP still allows 'unsafe-inline' scripts; `TrustServerCertificate` is still allowed (encrypted but not server-authenticated); connections saved earlier without Encrypt keep working until edited.

## Completed 2026-12-01: ZnodeUpgrade uses replaced script files on Retry / Resume
- Reported: after replacing a script in the library (upload with Replace, or View/Edit), Retry/Resume of a waiting run still ran the old text.
- Cause: run steps keep the revision they were created with; the retry dialog defaulted to that revision and later pending steps were never refreshed.
- Fix (`ZupService`): `RetryPlanAsync` defaults to the script's current revision (unless Blocked); `RefreshPendingStepsAsync` (called by Retry, Ignore, Resume) moves never-started steps without excluded batches to the current revision and logs it per step.
- Test: `Files_replaced_while_a_run_waits_are_what_the_retry_runs` (LocalDB); ZnodeUpgrade tests 69/69.

## Completed 2026-11-30: Azure Storage bulk cleanup (`/Storage/Cleanup`)
- Tick containers across every storage account (filter, per account, Select all; max 200), one set of rules, one dry run per container grouped by `AzsRuns.BatchId` (migration `azs-002-bulk-cleanup`), then one typed confirmation (the total number of files) deletes what they listed through the normal per-container delete runs.
- API: `POST /preview/bulk`, `GET /batches`, `GET /batches/{id}`, `POST /batches/{id}/execute` (Delete right), `POST /batches/{id}/stop`.
- Fixed while testing: choosing Retention policies on the page kept the default 30-day age, so new files were all kept; the age now empties.
- Tests: `Bulk_cleanup_previews_many_containers_and_one_typed_count_deletes_exactly_what_they_listed` (LocalDB) + rights; `qa_azure_storage.py` 122/122 (3 containers on Azurite, wrong count refused, 4 deleted, newest kept, runs once, audit, phone width).

## Completed 2026-11-27: Delete files in Containers & files
- `/files/delete` needs `AzsRights.DeleteFiles` (manage or `azstorage.delete`), so DBAs with "Azure Storage: delete backups and files" can delete chosen files, not only dry-run results.
- Explorer: ÃƒÂ°Ã…Â¸Ã¢â‚¬â€Ã¢â‚¬Ëœ per row, a selection bar ("N selected Ãƒâ€šÃ‚Â· ÃƒÂ°Ã…Â¸Ã¢â‚¬â€Ã¢â‚¬Ëœ Delete selected Ãƒâ€šÃ‚Â· Clear"), Delete visible to both rights; each delete is ETag-checked and audited; several files need the container name typed.
- Fixed: a `visually-hidden` header escaped `table-responsive` and widened the page at 390 px (now `aria-label`).
- Tests: 1647/1647; `qa_azure_storage.py` 97/97 (DBA deletes by row and by selection, typed name required, developer refused 403).

## Completed (built, tested)
| Area | Notes |
|---|---|
| Reports, Backups, Monitoring, Alerts with evidence, DBA actions, Agent jobs, Database health, Site24x7, Insights, DBA Intelligence, Query Toolkit + Vault, Security investigation, users/roles, VishAI/Nexus, mobile | See `CLAUDE.md`; covered by unit tests and the Playwright suites in `tests/qa` |
| DB Migration menu (separate from Monitoring) | Hub, wizard (11 steps), runs, connections, compare databases |
| Migration engine | Modes script / direct / hybrid; idempotent batches; checkpoints and resume; transient retry and Azure throttling; adaptive batches; resource awareness; incremental by Change Tracking (with authorised deletes), rowversion, modified date, key range, filter; dry run (single rolled-back transaction); reconciliation; script packages with manifest and SHA-256 |
| Migration acceptance test | 10 related tables, > 1,000,000 rows at full size (`VISHAI_ACCEPTANCE=full`), crash after commit + resume without duplicates, incremental, scripts run twice, hybrid, dry run: passing |
| Knowledge-base document | Claude Doc with DB Migration chapter |

## Completed 2026-11-27: Users & roles per instance (`/Monitor/Users`)
- Logins, database users, roles and explicit permissions of any registered instance.
- 11 new DBA actions (category "Users & roles"): create, reset the password of, or drop a login; server roles; create or drop a user; role members; create or drop a role; grant, deny or revoke; one login with access to several databases.
- New permission `dba.security`.
- Passwords are parameters only, kept encrypted with the run until the job uses them, and never in the T-SQL, the audit or Hangfire.
- The action dialog has a password field with show and ÃƒÂ°Ã…Â¸Ã…Â½Ã‚Â² generate.
- Guards for sa and built-in principals, self-drop, open sessions, schema owners and roles with members.
- Tests: `DbUsersTests` (plans, rights; LocalDB end to end with a real SQL login); `qa_db_users.py` 32/32 on a scratch application database.

## Completed 2026-11-27: Backup center in three steps, DBA delete permission, sorting
- `/Storage/Backups` top card has three steps for the chosen container:
  1. Retention policy: a quick form saved as `Retention: <container>`.
  2. Dry run: on the page, polled, with the file list and CSV.
  3. Delete: typed container name, progress and result on the page.
- New grantable permission `azstorage.delete` (`AzsRights.Delete`). `/execute` needs it, and `/preview` and run stop need manage or delete; administrators still have everything. The Jobs page uses the same rights.
- Explorer columns Name / Size / Modified / Tier / Type sort the loaded files, with folders on top and a "Load all" button. `table-sort.js` now sorts relative times and treats "ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Å“" / never / none as blank (all grids).
- Tests:
  - Rights unit tests updated (166 related pass).
  - `qa_azure_storage.py`: 84/84 on Azurite + a scratch LocalDB app database. Covers sorting, the three steps, and a DBA role that can dry-run and delete but cannot change retention (server 403).

## Completed 2026-11-26: alert drawer, return-to-page after a session ends, QA repairs (not committed)
- **Alert drawer** (`wwwroot/js/alert-center.js`, `.va-ac` styles in `site.css`):
  - The bell and a pop-up click open a side panel on the current page (no navigation, no backdrop), e.g. on `/Storage/Explorer`.
  - Tabs Needs attention / Acknowledged / All open; inline evidence; Fix, Acknowledge, Clear, Ask VishAI.
  - Buttons follow `data-can-*`, set by `NavCatalog.CanCall` (same rules as the middleware).
  - Ctrl/middle-click opens `/Monitor/Alerts`.
  - Fix lazy-loads the monitor scripts. `dba.js` `openAction(key, values, targetId)` runs the DBA action dialog for any server; `alert-fix.js` no longer navigates to the server page.
  - Alerts page now loads `dba.js`.
- **Bug fixes found on the way:**
  - The server page's Health check "FixÃƒÂ¢Ã¢â€šÂ¬Ã‚Â¦" buttons were swallowed by `alert-fix.js` (it now handles numeric ids only).
  - The "session ended" notice never showed (`expired=1` did not bind to a bool).
  - The Toolkit helper button stopped half-way when dragged (native drag cancelled the pointer; `dock.js` now prevents it).
  - Long server names widened the Agents/Databases pages on phones (`.va-sel-fit`), and command-center tile links overflowed their cards.
- **Session:** `session.js` sends `ReturnUrl` on a 401. `LoginReturn.Pick` accepts only a plain local path the account may open, else `/Dashboard`. The mobile app's `/Login?ReturnUrl=/m` now works.
- **Tests:**
  - Unit: `SessionAndAlertDrawerTests` (21), full suite 1636/1636.
  - Browser: new `qa_alert_drawer.py` (35/35). Also passing: sanity, security, smoke, shell, users, connections, alerts, alert_evidence, site24x7, toolkit, toolkit_library, investigate, progress, quality_dupes, mobile, modules, responsive.
  - QA scripts brought up to date: `qa_shell` (no networkidle), `qa_mobile`, `qa_dock`/`qa_sage` (helpers beside the side menu), `qa_vishai`, `qa_ui_sweep` (removes its vault rows).
- **Scans:** `dotnet list package --vulnerable --include-transitive`: none. Docker Scout: 0 CVEs.

## Completed 2026-11-25: Azure Storage Command Center, phases 1-4 (menu "Azure Storage", `/Storage`, not deployed, not committed)
- **Phase 1:** schema (migration `azs-001-storage-command-center`, `rpt.Azs*`), permissions, menu, and connection manager.
  - Five sign-in methods; secrets encrypted with Data Protection, never returned.
  - Guided wizard with a test before save; rotate, switch off, remove; import of the Backups destinations.
  - Per-account role restriction.
- **Phase 2:** explorer: paged listing, search, upload (streamed, progress), download, zip, preview, copy, rename/move (ETag-checked), delete, tier, metadata, tags, temporary links (key or user delegation SAS), containers.
- **Phase 3:** backup classification (rules + built-ins), backup sets with a recovery view (marked unverified), and grandfather-father-son retention policies. Restore chains are kept; files without a policy are never deleted.
- **Phase 4:** jobs on Hangfire (inventory scans, cleanups) and dry runs. Deleting a dry run's files is admin-only with the typed container name, done once, within 24 h, by ETag. Deleting jobs:
  - run only while equal to what an admin approved; the approval also covers the policies and rules;
  - have a delete limit and a grace period;
  - run one at a time per container;
  - are marked failed after a crash, never re-run.
- **Overview:** figures from inventory scans (actual listings), growth line, largest/oldest/newest. **Audit:** page with filters and CSV.
- **Developer/DBA switch:** hides advanced columns and actions.
- **Security review** (independent): 8 findings, all fixed with tests:
  - approval did not cover policies/rules (high);
  - job takeover across restricted accounts;
  - a secret kept after an endpoint change;
  - a backtracking wildcard;
  - preview validity not rechecked at execution;
  - the sweep vs a live run;
  - the zip header;
  - audit rows without an account.
  - Also fixed: zip path traversal, container delete over 100k files, ETag quoting (listing vs properties).
- **Tests:**
  - 98 storage tests (pure, rights, LocalDB pipeline with `FakeStore`, real SDK against Azurite with `VISHAI_AZURITE=1`).
  - Browser `tests/qa/qa_azure_storage.py` against Azurite: 68/68 before the review fixes.
  - `dotnet list package --vulnerable`: none. Azure.Identity 1.17.1 added.

## Completed 2026-11-19: ZnodeUpgrade master menu, Upgrade Center, run diagrams everywhere, permissions, security fixes
- One **ZnodeUpgrade** menu: Upgrade Center (new live hub, `/UpgradeCenter`), ZnodeUpgrade from 9x to 10x, Post Migration Scripts (with its menus nested), Scheduled script jobs (moved from Migration to `/ScriptJobs`; old links redirect).
- Shared diagrams `va-flow.js`/`va-flow.css`: ZnodeUpgrade runs and Post 10x Migration runs now show the flow diagram (status per script, versions for ZnodeUpgrade) and a script timeline, like script jobs.
- Script jobs grantable to custom roles: `view.scriptjobs`, `scriptjobs.edit`, `scriptjobs.run`; approval administrators only.
- Security review (independent reviewer) found 4 issues, all fixed with tests:
  1. ReDoS in the linked-server regex (fixed with atomic groups and a timeout).
  2. Approving a job that changed after the page was opened (now refused; approval is bound to the reviewed hash).
  3. Vault grants bypassed on `/databases`, `/test` and save (refs now checked against the person's instance list).
  4. Schedule and e-mail recipients were outside the approval (now part of it).
- `dotnet list package --vulnerable`: none (app, collector, tests).
- Full suite 1517/1517 (one profiler test updated: ZnodeUpgrade is no longer a top-level entry). Deployed as vishai:2026-11-19-upgrade-menu.
- Browser QA: `qa_security` 59/59, `qa_script_jobs` 50/50 (incl. Upgrade Center, redirect, phone width), `qa_post_migration` 36/36 (one check made to wait for the async database lists), `qa_znode_flow` 53/53 (incl. the new diagram).

## Completed 2026-11-18: Scheduled script jobs (Migration menu, `/Migration/Jobs`)
- Jobs of sequential T-SQL steps, each on one database of any added instance (registered server, vault, saved connection; SQL Server, Managed Instance, Azure SQL Database mixed in one job). Schedule builder (every N minutes .. monthly, custom cron, time zone) on Hangfire recurring jobs `script-job-{id}`, or on demand.
- Approval by typing the job name, tied to a hash of the steps; edits withdraw it and pause the schedule. Registered targets need Allow changes; the application database is refused; SHUTDOWN / xp_cmdshell / DROP DATABASE and USE of another database are refused (also re-checked before each step).
- Executor: one connection and one transaction per step (batch by batch when `ZupAtomic.Blockers`), retries, stop/continue on failure, Stop, crash = interrupted (never re-run), Retry from the failed step, at most one active run per job (unique index), schedule firings that cannot run are recorded as Skipped runs, optional e-mail, audit rows.
- UI: overview (counters, running now, 48 h schedule timeline SVG, jobs with step chains and schedule switch, run history), editor with live flow diagram and validation, run viewer (flow coloured by status, step Gantt, steps, live log, script download).
- Code: `Services/ScriptJobs/*`, `Data/SjEntities.cs`, migration `sj-001-script-jobs`, `Pages/Migration/Jobs/*`, `wwwroot/js/script-jobs.js`, `wwwroot/css/script-jobs.css`; guide `docs/script-jobs/README.md`.
- Tests: `ScriptJobsTests` 23 unit + 4 LocalDB passing; full suite 2026-11-18: 1490 passed, 0 failed (5 min 36 s; Last verification below was refreshed with -SkipTests right after); browser `tests/qa/qa_script_jobs.py` 41/41 on a LocalDB application database (SjQaApp).
- 2026-11-18 fix after the user's first real run (Msg 7391 through linked server AzureSQLGSWBatch3 from NW-SQL-PR-20): steps that use a linked server run without the wrapping transaction (detected, per-step "One transaction" option, automatic fallback on DTC errors); migration `sj-002-step-transaction`; tests 39/39 incl. a real loopback linked server with EXEC ... AT; full suite 1502 passed, 0 failed.
- Not verified: live Azure SQL Database / Managed Instance targets; the failure e-mail.

## Completed 2026-11-11: DB Migration "Retry from the failed point"
- Lease + fencing: every attempt claims a new `MigrationRun.LeaseId`; checkpoints (`EfRunStore(lease)`) and destination commits (`MigrationContext.Fence`, after `sp_getapplock` on the destination) are refused for an older lease, so an old and a new worker never write at once. Heartbeat (worker alive, every 5 s, also makes Stop cancel the running command) and progress (last committed checkpoint) are separate: stuck = alive without progress for 10 min (Stop only), interrupted = no heartbeat for 3 min (Resume / automatic take-over by the re-queued job). A clean host stop clears the heartbeat so the re-queued job takes over at once.
- Batch-level checkpoint: in-flight batch and key range saved before each batch and reconciled on resume (the log says how many rows were already there); failed batch, error kind (timeout/connection/permission/data/schema/plan-changed) and advice; per-table job hash blocks resuming a changed table (Restart table). Attempt history table `rpt.MigrationRunAttempts`. Migration `mig-001-retry-from-failed-point` (a reserved-word column `[Checkpoint]` was caught by the tests before any deploy).
- `Recovery.cs`: `MigrationRecovery.Assess` (pure) + `MigrationRecoveryService` (info, revalidate, Retry Failed Step / Resume Remaining Migration / Force take-over, Restart table); API `/api/migration/runs/{id}/recovery|revalidate|retry|restart-table`; run viewer recovery panel (message "Migration paused at [table], batch [n]. Completed data is saved...", checkpoint, last progress, worker last seen, what to fix, View Error, Check again) and an "Attempts & recovery" tab.
- Tests: `MigrationRecoveryPureTests` 4, `MigrationRecoveryAcceptanceTests` 5 (failed batch with A/B kept and D finished, real lock timeout, network loss before/after commit, crash after commit before checkpoint, frozen worker taken over and fenced off while the new attempt waits for the lock), `MigrationRecoveryServiceLocalDbTests` 3 (invalid data fixed + Retry Failed Step with attempt history, vanished worker taken over automatically and the old lease fenced, structure change caught + Restart table without duplicates). Full suite 1463/1463. Browser: `qa_migration_recovery.py` 20/20; `qa_migration_wizard.py` 33/34 (the failing check looks for the old top navbar "DB Migration" link that the 2026-10-29 sidebar shell replaced; stale check, not related). Deployed to Docker as vishai:2026-11-11-mig-retry (mig-001 applied, healthz 200); not committed.
- Limits: batch-level detail and fencing apply to direct runs; script/hybrid runs keep their earlier behaviour (idempotent package re-run). Not verified on live Azure SQL.

## Completed 2026-11-11: Post 10x Migration (separate menu after ZnodeUpgrade)
- New sidebar group "Post 10x Migration" (`NavCatalog.PostMigration`): "All menus" (`/PostMigration`: add, rename, re-order, remove menus), "Post-migration run history", and one entry per menu the administrator adds (User migration, Order migration, ...), listed by `_Layout` from `PmMenuCache`.
- Each menu: upload `.sql` scripts (replace = new revision), order (drag or ÃƒÆ’Ã‚Â¢ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Å“Ãƒâ€šÃ‚Â²ÃƒÆ’Ã‚Â¢ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Å“Ãƒâ€šÃ‚Â¼), Runs on Target/Source, enable/disable, view/download; choose a target database and optionally a source database (same instance list as ZnodeUpgrade), Test connections, Check before running, typed target name, Run. `$(TargetDb)`/`$(SourceDb)` substitution for cross-database scripts on one server (refused across servers and on Azure SQL Database, with the reason).
- `PmJob`: one script at a time, one transaction per script (batch by batch for statements SQL Server refuses in a transaction), first error stops the run; Stop cancels the running batch; Continue / Skip (with reason) / Close keep the same run; one queued/running run per database; interrupted runs detected by heartbeat. Audit rows for menu, script and run actions. Migration `pm-001-post-migration` (`rpt.PmMenus/PmScripts/PmRuns/PmRunSteps/PmRunLogs`). Rights: administrators manage; custom roles `view.postmig` / `postmig.run`; Viewer/Operator denied. `ZupApi.InstancesAsync` is now the shared instance list.
- Tests: `PostMigrationTests` 6 pure + `PostMigrationLocalDbTests` 4 (target+source run with cross-database read, failure rolled back then continue/skip, stop mid-batch, menus/revisions); full suite 1451/1451; browser `qa_post_migration.py` 36/36, `qa_znode_upgrade` 28/28, `qa_shell` 43/45 (the 2 `/Admin/Users` sort checks fail on the QA database with a single user; sorting code untouched; not investigated). Deployed to Docker as vishai:2026-11-11-postmig (pm-001 applied, healthz 200); not committed.
- Not in scope yet (next phase): data migration between servers (copy source ÃƒÆ’Ã‚Â¢ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â ÃƒÂ¢Ã¢â€šÂ¬Ã¢â€žÂ¢ target).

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
- One page: Database (instance, database, Check Version with exactly `SELECT TOP 1 VersionName, Descriptions FROM ZnodeMultifront ORDER BY 1 DESC;`, one record shown) ÃƒÆ’Ã‚Â¢ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â ÃƒÂ¢Ã¢â€šÂ¬Ã¢â€žÂ¢ Upgrade (Order | Select | Script Name | Status, gap checks, skip with reason, run-only batch exclusions, summary above Start Upgrade, "Running Step n of m ÃƒÆ’Ã‚Â¢ÃƒÂ¢Ã¢â‚¬Å¡Ã‚Â¬ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â file", stop on first error with failed script/error/line/SQL around it, View/Edit Script, Retry After Fix with a validated scope, Ignore This Change & Continue with confirmation + reason, Stop Upgrade) ÃƒÆ’Ã‚Â¢ÃƒÂ¢Ã¢â€šÂ¬Ã‚Â ÃƒÂ¢Ã¢â€šÂ¬Ã¢â€žÂ¢ Result (previous/current version re-read, completed/failed/skipped/pending, Changes Not Applied with CSV/HTML/zip downloads). Collapsible shared script library (upload many, Step order ÃƒÆ’Ã‚Â¢ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Å“Ãƒâ€šÃ‚Â²ÃƒÆ’Ã‚Â¢ÃƒÂ¢Ã¢â€šÂ¬Ã¢â‚¬Å“Ãƒâ€šÃ‚Â¼, enable/disable, From/To detected or set by hand, View/Edit = new immutable revision with SHA-256).
- Code: `ZupText.cs` (query, reader), `ZupLogic.cs` (pure rules), `ZupExecutor.cs`, `ZupService.cs` (library, runs, retry/ignore/stop, reports, job), `ZupApi.cs`; `ZupPlanner.cs` and `ZupVersion.cs` removed, guard detector removed from `ZupScriptAnalysis.cs`. Migration `zup-002-script-library-revisions` (replaces an undeployed zup-002 draft).
- Tests: `ZnodeUpgradeTests` (25 pure), `ZnodeUpgradeLocalDbTests` (10 on disposable LocalDB databases): exact query and single record, shared library reused by two projects, configured order + GO/session state, immediate stop, retry with a new revision without re-running committed batches, ignore with confirmation/reason, transaction rollback blocks a batch-only ignore, run-only exclusion, concurrent runs (index + app lock), final version unavailable, version checkpoint. Full suite 1407/1407 (2026-10-31).
- Same day: role-based access (administrators set up the library; custom roles with `znode.run` choose scripts and run, `view.znode` look) and uploads of any number of files (one request per file, 50 MB each). Tests +2 (rights/middleware, 25 files incl. a 12 MB one). Then: same-name upload asks to replace (one text kept, run history preserved) and drag-and-drop ordering (test +1, ZnodeUpgrade 38/38). Then: lists load metadata only (the library held 103 MB of SQL plus 124 MB of copied text in AnalysisJson; migration zup-003 empties it), uploads placed by version + Arrange by version + drag in the Upgrade list, executor handles the real scripts' SET NOEXEC ON guard (tests: ZnodeUpgrade 40/40, full suite 1412/1412). Then: time estimate (per script, total, live time left), database facts + advice before Start, generic table search removed from the module (ZnodeUpgrade 42/42, full suite 1414/1414). Then: optional backup (folder or Blob URL) and restore from URL/path with read-first, ETA and live progress (zup-004; ZnodeUpgrade 46/46; LocalDB backup+restore new+replace tested; Blob URL path only pinned by SQL text tests, no Azure storage here; full suite 1418/1418). Then (2026-11-01): client projects (stages, saved plan, post-migration scripts, migration cycle) and the Azure SQL readiness check with cleanup script (zup-005; ZnodeUpgrade 50/50, full suite 1422/1422). Then: Query Toolkit database checkboxes per server, runs per server+database, CSV and Excel download (full suite 1424/1424). Then (2026-11-02): version = last inserted ZnodeMultifront record (identity order), scripts chosen by version numbers, after-upgrade scripts with drag order in the Upgrade area, Save project (ZnodeUpgrade 52/52, full suite 1426/1426). Then: project picker inside the Database section with the stage line. Then: each upgrade script runs as one transaction, so a failure rolls the whole script back and Retry After Fix reruns it with no restore; scripts with ALTER DATABASE, full-text and similar statements run batch by batch; the retry dialog has a per-step opt-out (zup-006; ZnodeUpgrade 57/57). Then: leaving the page no longer loses the upgrade: "Upgrades in progress" panel (`/runs/open`), remembered instance/database/project/run (localStorage + address bar), upgrades in the VishAI progress card on every page (full suite 1431/1431 with the DBA claim test re-run alone; the page change was checked only by build, JS syntax and the served file, not in a browser). Deployed to Docker as vishai:2026-11-02-persist-run. Then (2026-11-03, morning, by another tool, not logged in the handoff): instant Stop of a running batch, paused/stopped states for the progress card, history cleanup (`ClearHistoryAsync`, `/history/clear`); deployed as vishai:2026-11-03-instant-stop. Then: one notice per upgrade (`data-va-own-progress`), step tracker, folded optional sections, history age/status filters; fixed two real bugs found by browser QA: a retried/ignored/resumed run could stay Queued forever (enqueued before its status was saved) and history cleanup always failed with HTTP 500 (manual transaction under the retrying execution strategy). Tests: ZnodeUpgrade 60/60, browser `qa_znode_flow` 39/39, `qa_znode_upgrade` 28/28, `qa_progress` 21/21 (LocalDB application database). Deployed to Docker as vishai:2026-11-03-one-notice. Then: total execution time (every attempt; total elapsed and waiting for a decision) on the run card, Result, History, report, e-mail and progress card (zup-007; ZnodeUpgrade 62/62, `qa_znode_flow` 41/41). Deployed to Docker as vishai:2026-11-03-exec-time. Then: Azure SQL readiness no longer reports XML/spatial method calls (`Tbl.Col.value(...)`, `x.nodes(...)`, recorded by SQL Server as ambiguous three-part names) as cross-database references (`AzureRules.ReferenceKind`/`IsTypeMethod`); XML, JSON, OPENXML, THROW pinned as supported; new on-premises-only rules (custom messages, SQL Trace, BACKUP/RESTORE, FILE =, external scripts, sp_MSforeach*, error log, event notifications, legacy login/linked-server procs, cache clearing) and catalog checks (compatibility level, TRUSTWORTHY, db chaining, memory-optimized tables, audit specifications, SQL users with logins); line numbers count block-comment lines (ZnodeUpgrade 63/63). Older stored scans keep their old rows until the check is run again. Deployed to Docker as vishai:2026-11-03-azure-xml. Then (2026-11-04; deployed as vishai:2026-11-04-resume and committed as 150bbc4 on feature/znode-upgrade): Stop no longer forces starting over: a stopped run resumes as the same run from the stopped step (same step numbers, attempts, execution time; completed steps not rerun), with guards (newer run, other open run, different database, changed version) and the decision restored for runs stopped on a real failure; the review, run card and open-runs panel offer Resume; Start on a database with a resumable run asks first; a queued run shows how long it waited and is re-enqueued when its Hangfire job can never run. Also fixed: the audit entry of a run ending CompletedWithExclusions was lost (action name longer than the 30-char column) and the failed row broke the job's later saves. Tests: full suite 1441/1441, browser qa_znode_flow 51/51, qa_znode_upgrade 28/28, qa_progress 20/21 (the Investigate card check fails: the investigation on the tiny LocalDB finishes before a card is shown; progress code was not changed today, not investigated further). Deployed to Docker as vishai:2026-10-31-znode-roles.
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
- 2026-12-30 13:05 build: Build succeeded. | 0 Error(s)
- 2026-12-30 13:05 tests (FullyQualifiedName~OwnStatementsTests): Passed!  - Failed:     0, Passed:     5, Skipped:     0, Total:     5, Duration: 790 ms - ReportScheduler.Tests.dll (net10.0)
- Most recently changed files:
  - tests\qa\qa-investigate-incident.png (2026-12-30 12:57)
  - tests\qa\qa_investigate.py (2026-12-30 12:56)
  - tests\ReportScheduler.Tests\OwnStatementsTests.cs (2026-12-30 12:40)
  - src\ReportScheduler\Services\Monitoring\Audit\SecurityInvestigator.cs (2026-12-30 12:36)
  - src\ReportScheduler\Program.cs (2026-12-30 12:36)
  - src\ReportScheduler\Data\DbaMigrations.cs (2026-12-30 12:36)
  - src\ReportScheduler\Services\Monitoring\Audit\OwnStatements.cs (2026-12-30 12:36)
  - tests\ReportScheduler.Tests\SecurityInvestigationDeepTests.cs (2026-12-30 12:12)
  - src\ReportScheduler\Services\Monitoring\Audit\SuspicionRules.cs (2026-12-30 12:10)
  - tests\ReportScheduler.Tests\BackupCadenceTests.cs (2026-12-30 11:23)
  - tests\ReportScheduler.Tests\BackupComplianceTests.cs (2026-12-30 11:22)
  - src\ReportScheduler\Services\Dba\DbaPolicies.cs (2026-12-30 11:22)
<!-- HANDOFF:VERIFY:END -->
