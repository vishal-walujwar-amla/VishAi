# Report Scheduler for Azure SQL (Hangfire + ASP.NET Core 10)

Azure SQL Database has no SQL Server Agent, so you can't schedule SQL jobs there. This small app fills that gap. It gives you a web **scheduler panel** where you:

1. **Register databases**: add any number of Azure SQL databases. Connection strings are stored encrypted.
2. **Create reports**: pick a database, write a query (or `EXEC` a stored procedure), and set a schedule (cron + time zone) and email recipients.
3. **Get emails**: Hangfire runs each report on time and emails the results as an HTML table and/or an Excel/CSV attachment.

You also get **Preview** (runs the query without emailing), **Run now**, **Pause/Enable**, **run history**, optional **failure alert emails**, and the full **Hangfire dashboard** at `/hangfire`.

```
 ┌──────────────── Azure App Service / Container (this app) ─────────────────┐
 │  Razor Pages panel  ──►  ScheduleManager  ──►  Hangfire recurring jobs    │
 │                                                     │                     │
 │                         ReportJob: query ─► render (HTML/XLSX/CSV) ─► SMTP │
 └────────────┬───────────────────────────────┬────────────────────────────────┘
              │                               │
   Scheduler DB (Azure SQL)          Target DBs (Azure SQL, read-only user)
   [rpt].*  report definitions,      SalesDb, InventoryDb, CrmDb, ...
            history, keys
   [HangFire].* job storage
```

## Project layout

```
src/ReportScheduler/
  Program.cs                 wiring: EF Core, Hangfire (SQL storage), auth, dashboard
  Data/                      entities, DbContext, idempotent schema bootstrap ([rpt] schema)
  Services/
    ReportJob.cs             the Hangfire job: execute → render → email → log
    ReportExecutor.cs        runs the query (multi result sets, row cap, rollback-only tx)
    ReportRenderer.cs        HTML email table, Excel (ClosedXML), CSV
    EmailSender.cs           SMTP via MailKit
    ScheduleManager.cs       keeps Hangfire recurring jobs in sync with the DB
    SqlSafety.cs             blocks write/DDL keywords in report queries
    ConnectionProtector.cs   encrypts target connection strings (Data Protection, keys in DB)
  Pages/                     Dashboard, Databases, Reports (edit/preview), Run history, Login
  Services/Monitoring/       monitoring: query library, fleet poller, console guard, AI tuning (Ai/), JSON API
sql/create-readonly-reporting-user.sql
sql/create-monitoring-login.sql
Dockerfile
```

## 1. Prepare Azure SQL

1. Create an empty **scheduler database**, e.g. `ReportScheduler`. Basic, S0 or serverless all work. The app creates its own tables on first start: schema `[rpt]` for its data, and `[HangFire]` for Hangfire's job storage.
   The scheduler login must be able to create/use this schema and read/write its tables, including `[rpt].[DataProtectionKeys]`. Target-database permissions do not grant scheduler-database permissions. A database administrator can grant DML access to the scheduler app's schema:
   ```sql
   GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::rpt TO [scheduler_app_user];
   ```
2. In **each target database**, create a **read-only** user. See `sql/create-readonly-reporting-user.sql`. SQL auth and Managed Identity are both covered.
3. Under the server's **Networking**, allow the app to connect. Either turn on "Allow Azure services and resources to access this server", or add the App Service outbound IPs or a private endpoint/VNet.

## 2. Configure

Set deployment secrets as **App Service → Configuration → Application settings** (or `dotnet user-secrets` locally). Don't commit secrets to `appsettings.json`. Email delivery (SMTP or SendGrid API key) is configured after sign-in on the **Configure** page and stored in the scheduler database.

| Setting | Example |
|---|---|
| `ConnectionStrings__SchedulerDb` | `Server=tcp:myserver.database.windows.net,1433;Database=ReportScheduler;User ID=...;Password=...;Encrypt=True;` |
| `Admin__Username` / `Admin__Password` | **upgrade only**: copied once into the database as the `admin` account on startup, then never used to sign in. Remove after upgrading (`sql/admin/README.md`) |
| `Reporting__DefaultTimeZone` | `India Standard Time` (Windows id) or `Asia/Kolkata` (IANA id). Both work. |
| `Reporting__FailureNotificationEmail` | `dba@yourcompany.com` (optional) |
| `Reporting__MaxRowsPerResult` / `Reporting__MaxHtmlRows` | `100000` / `500` |

**Email options** (Configure page, *Delivery method*)

- **SendGrid API key (recommended for SendGrid):** choose *SendGrid API key*, paste a key with *Mail Send* permission. The From address must be a verified sender/domain in SendGrid. No SMTP host is needed.
- **Office 365:** `smtp.office365.com:587` with StartTls. SMTP AUTH must be enabled for the sending mailbox.
- **SendGrid via SMTP:** `smtp.sendgrid.net:587`. The username is literally `apikey`, and the password is your API key.
- **Azure Communication Services Email:** `smtp.azurecomm.net:587`, using an Entra app's SMTP credentials.

The **Configure** page saves a single scheduler-wide SMTP profile. Its password/API key is protected with ASP.NET Core Data Protection before it is written to `[rpt].[SmtpConfigurations]`; a blank password when editing retains the current secret. Use **Send test email** to verify authentication and delivery.

## 3. Run locally

```bash
cd src/ReportScheduler
dotnet user-secrets set "ConnectionStrings:SchedulerDb" "Server=tcp:...;Database=ReportScheduler;..."
dotnet run                                    # first start creates the schema
dotnet run -- admin provision --user admin    # creates the administrator (password typed without echo)
dotnet run
```

Open https://localhost:7180: it shows the sign-in page, and signing in opens the Dashboard. Configure SMTP and send a test email, then: **Databases → Add database**, **Test connection**, **Reports → New report**, **Preview**, then **Save** (tick "Also run & email once now" to test the report).

## 4. Deploy to Azure

**Azure App Service (simplest)**

```bash
cd src/ReportScheduler
dotnet publish -c Release -o ./publish
# then: az webapp deploy, or right-click Publish in Visual Studio
```

> ⚠️ Turn **Always On** ON (App Service → Configuration → General settings). Without it the app is unloaded when idle and **scheduled jobs won't fire**. Use the Basic (B1) tier or higher. Free/Shared tiers don't support Always On.

**Container (Azure Container Apps / AKS):** use the included `Dockerfile`. On Container Apps, set **min replicas = 1** so the scheduler is always running.

Running more than one instance is safe. Hangfire uses distributed locks in SQL, so each job runs only once.

For scale-out, every instance must use the same scheduler database and the same ASP.NET Core Data Protection key ring/application name. This application persists its key ring in `[rpt].[DataProtectionKeys]`. Restrict database access and configure an external key-encryption mechanism (for example, Azure Key Vault) for production deployments that require protection of the key ring at rest.

## Using it

**Cron examples.** Each schedule is evaluated in the report's time zone:

| Cron | Meaning |
|---|---|
| `0 9 * * *` | every day 09:00 |
| `30 8 * * 1-5` | weekdays 08:30 |
| `0 9 * * 1` | Mondays 09:00 |
| `0 7 1 * *` | 1st of every month 07:00 |
| `0 */4 * * *` | every 4 hours |
| `0 9,18 * * *` | 09:00 and 18:00 |

**Queries.** Each result set becomes one table in the email and one sheet in the Excel file, so one report can hold several sections:

```sql
SELECT COUNT(*) AS Orders, SUM(Total) AS Revenue
FROM dbo.Orders WHERE OrderDate >= CAST(GETDATE()-1 AS date) AND OrderDate < CAST(GETDATE() AS date);

SELECT TOP (20) c.Name, SUM(o.Total) AS Revenue
FROM dbo.Orders o JOIN dbo.Customers c ON c.Id = o.CustomerId
WHERE o.OrderDate >= DATEADD(day, -7, GETDATE())
GROUP BY c.Name ORDER BY Revenue DESC;
```

Stored procedures work too: `EXEC dbo.usp_DailySales @Days = 1;`

**Subject tokens:** `{ReportName}`, `{Database}`, `{Date}`, `{DateTime}`, `{RowCount}`.

## Server monitoring, DBA tools and AI tuning (the **Monitoring** tab)

Open **Databases → Edit**, tick **Monitor this server** and give it a **Group** (use `Production` for production servers). It then appears on the **Monitoring** tiles:
**Production servers**, **Azure SQL databases**, **SQL Server databases** and the **DBA monitoring tool** (console, AI tuning, audit log). The scheduler's own database is monitored as a built-in tile.

- **Health tiles.** A background poller reads light DMV queries every `Monitor:PollSeconds` (30 s): CPU, sessions, blocked requests, longest request, page life expectancy, memory, storage, failed Agent jobs, missing backups, and (Azure SQL Database) DTU/vCore, data/log IO and worker limits. Thresholds are in `Monitor:*`. A server that answers but cannot be fully read shows **Limited visibility** (a warning), never "offline".
- **Per-server pages.** Live sessions and requests (with Kill), blocking, open transactions, locks, deadlocks, top waits, top queries, file IO latency, missing indexes, Query Store (status, top, regressed), TempDB, backups, CHECKDB age, index fragmentation, index usage, statistics, table sizes, Agent jobs and the error log. Platform-aware: SQL Server, Managed Instance and Azure SQL Database each use their own DMVs.
- **Query console.** Run T-SQL on production to investigate and tune. **Read-only by default** (write keywords are refused, and the run is wrapped in a transaction that is always rolled back), row limit and timeout, `GO` batches, "Copy for SSMS". `SHUTDOWN`, `xp_cmdshell` and `DROP DATABASE` are never allowed. Changes need **both** the server's **Allow changes** setting (Databases page) and the "Allow changes" box for that run.
- **AI performance tuning.** Claude reviews evidence collected from the database (waits, top queries by CPU and reads, missing/unused indexes, stale statistics, fragmentation, Query Store regressions) and returns prioritised recommendations with evidence, expected benefit, risk and a rollback. Run it for one database or for **all databases on all monitored servers**. Add the API key under **Monitoring → AI settings** (or set `Ai__ApiKey`).
  - *What leaves your network:* DMV statistics, object/index names and query text with string and number literals replaced by `?` (switch in AI settings). Never table data.
  - *One-click Apply* exists only for a single, whitelisted statement: `CREATE INDEX`, `UPDATE STATISTICS`, `ALTER INDEX REBUILD/REORGANIZE`, Query Store force/unforce plan, `sp_recompile`, with bracketed `[schema].[object]` names, and only on servers with **Allow changes**. The model's output is treated as untrusted: the app, not the model, decides what is applicable, and re-validates at apply time. Dropping indexes, query rewrites and configuration changes are advice only.
- **Change & delete audit** (Monitoring → *Change & delete audit*). Pick a server, a database and a **date range**; it reports **who deleted or changed what**, with the **values of the deleted rows**, a consolidated user / table / operation summary, every transaction, schema changes, and a downloadable **Excel report**. Filter by table (`Znode%`) and by user. The report is a background job and is stored **encrypted** (it contains customer data).

  | Source | Tells you | Works on |
  |---|---|---|
  | **Transaction log** (`sys.fn_dblog`) | who, when, which table, committed or rolled back, the deleted row values, DDL transactions | **SQL Server** (VM / on-premises). Needs `sysadmin`. **Not Azure SQL Database or Managed Instance: Microsoft does not expose the log there.** |
  | **Audit file** (`sys.fn_get_audit_file`) | who, host, application, the statement, rows affected | SQL Server Audit files, and **Azure SQL Auditing** blob files (enter the location). The way to learn *who* on Azure SQL, but only from the moment auditing was turned on |
  | **Query Store** | which statements ran, how often, average rows affected (no user) | all platforms (set `QUERY_CAPTURE_MODE = ALL`; the default AUTO skips one-off statements) |
  | **Schema history** | created / altered / dropped objects; on SQL Server also who (default trace + log) | all platforms (object dates only on Azure) |
  | **Znode row activity** | rows created / modified in the range by `CreatedBy` / `ModifiedBy` (names from `ZnodeUser` when present) | all platforms; opt-in; large tables without a date index are skipped |

  Limits to know: the log only goes back as far as it has been kept (a **FULL** recovery database keeps it until a log backup; **SIMPLE** discards it at each checkpoint, and the report says how far back it reaches); updates are counted but their before/after values are not decoded; deleted values are decoded with the table's *current* column layout; a shared application login shows as that login, not the person behind it. Reading a big log adds disk load, so run it off-peak. Row values of compressed tables are not decoded (the delete is still counted).
- **Security investigation** (a tab on *Change & delete audit*, and Monitoring → *Security investigation*). One click for a server, database and time window; read-only, the report is downloaded, not stored. It checks objects created, changed or dropped (with who and from where from the default trace), risky code in every routine, **SQL injection in executed statements** (all of Query Store and the plan cache in the window, plan stubs of one-off batches, and the last batch of every open session with its login and address), the errors failed injections leave (conversion errors used for error-based extraction, blocked xp_cmdshell, permission denials), **routines an injection can get in through** (a text parameter glued into dynamic SQL), **attack text stored in tables** (option *Deep scan*, on by default: the first 2,000 rows of each table's text columns, largest tables first, 90-second budget; counts only, never values), dangerous permissions (guest, grants to public, IMPERSONATE, CONTROL, xp_* in master), new accounts, risky settings, Agent jobs, failed sign-ins and current connections. Running it again gives the same findings: rows are ranked worst first before the list is cut, and its own catalog queries are left out. Every injection becomes an **incident** (id `SQLI-…`) with where it starts (the application's part and the injected part, and the text to search the application code for), where it comes from (stored procedure, prepared statement or ad hoc SQL), who sent it (the exact session when it is still connected; otherwise the clients connected to the database at that time from *Database traffic*, with their place), how it ran (first/last, runs, failures, rows returned), the tables it reached with sensitive column names, what to do, and a ready-to-send report (Copy report, Download .txt, all incidents as CSV). A check that cannot run says why ("not checked") and gives the GRANT it needs, never "clean". The login needs VIEW SERVER STATE and VIEW ANY DEFINITION; reading the error log needs sysadmin or securityadmin.
- **Audit log.** Every console run (including refused ones), session kill, AI analysis and Apply is recorded with user, server, database, statement, result and duration (Monitoring → Audit log). It cannot be deleted from the app.
- **Permissions.** Monitoring only reads DMVs. Create a least-privilege login with `sql/create-monitoring-login.sql` (`VIEW SERVER STATE`, or `VIEW DATABASE PERFORMANCE STATE` on Azure SQL Database, plus the msdb reader roles). Keep a separate connection with change rights, marked **Allow changes**, for the tools that modify things.

| Setting | Meaning |
|---|---|
| `Monitor:Enabled` | master switch (default true) |
| `Monitor:PollSeconds`, `MaxConcurrentPolls`, `HistoryPoints` | polling cadence, parallelism, sparkline length |
| `Monitor:IncludeSchedulerDatabase` | show the scheduler DB as a built-in tile (default true) |
| `Monitor:ConsoleMaxRows`, `ConsoleTimeoutSeconds`, `PanelTimeoutSeconds` | limits for the console and panels |
| `Monitor:CpuWarn/CpuCrit/BlockedWarn/BlockedCrit/LongRunningWarnSec/...` | health thresholds |
| `Monitor:AuditTimeoutMinutes`, `AuditMaxDeletedRows`, `AuditMaxTransactions` | change-audit limits: longest log read (20), deleted rows decoded per report (5,000), transactions listed in detail (2,000) |
| `Monitor:AuditMaxActivityTables`, `AuditActivityScanRowLimit` | Znode row-activity limits: tables checked (400) and the largest un-indexed table that is scanned (200,000 rows) |
| `Ai:ApiKey` | Anthropic API key (overrides the key saved in the database) |
| `Ai:BaseUrl` | API endpoint, only to point at a proxy or a test double |

## Monitoring: databases, SQL Agent, Azure SQL, ignored databases

- **Server tiles** show version and edition, database count and total size, the largest database, the fullest disk, SQL Agent state, backup gaps and uptime. The Command center also ranks the fleet: busiest servers, fullest disks, largest databases, data size per server, most sessions, memory pressure, backup gaps, Agent attention and recent restarts.
- **Database health** (Monitoring → Database health, and the Databases tab of a server): every database as a tile or a list with size, data and log, recovery model, last full and log backup, last CHECKDB, log fullness and a health verdict, sortable and filterable, for one server or all of them. For **Azure SQL** the whole logical server is listed (the connection reads `master`) with tier, storage against the limit and recent CPU / IO. With a database-level login only that database is visible, and the page says so.
- **Azure SQL connected to `master`**: the tile, dashboard and alerts cover **every database** of the logical server (the worst CPU, IO and worker use of any database, the fullest database storage, totals and the ignore list). Use the server admin login, or a login in master with the `dbmanager` role, so `sys.resource_stats` can be read. Pick a database in the server page to see its own panels.
- **SQL Agent jobs** (administrators): every job with status, schedule, last and next run, and **Run now / Stop / Enable / Disable**. You see the exact T-SQL, the server must have *Allow changes* switched on, and every action is audited. A stopped Agent service is shown clearly (Windows services cannot be started from here). Azure SQL Database has no Agent.
- **Azure SQL insights**: on an Azure SQL server page the **Azure** tab shows service tier and limits, resource use, 24-hour usage of every database, elastic pools, connection failures, firewall rules, automatic tuning and geo-replication.
- **Requests per minute (RPM)** for every instance: on the tile, as a dashboard chart and as a fleet card ranking the busiest servers. For Azure SQL it is the request rate of the host or elastic pool the databases run on.
- **Azure DBA tools** (Actions tab, category *Azure SQL*): add or remove a server firewall rule, automatic tuning options, change the service objective or move to an elastic pool, change the maximum size, copy a database, add a Microsoft Entra user or group, add or remove role members. Every action shows the exact T-SQL first, needs the server's *Allow changes* switch, is audited, and the disruptive ones need the server name typed. The **Health check** tab for an Azure server also checks the server itself: firewall exposure, elastic pool pressure, databases near their size limit, hot databases, failed connections and database states, each with a one-click fix where one exists.
- **Ignored databases**: databases matching the list (default `ReportServer*, rsvr_*`) are left out of the backup, database-state and log alerts and shown as ignored. Edit it on **Monitor & AI settings**.

## Monitoring: Database traffic (where the connections come from)

**Monitoring › Database traffic** (`/Monitor/Traffic`) draws a 3D globe (NASA Blue Marble / Black Marble satellite imagery, OpenStreetMap streets when you zoom in) of where the connections to every monitored server come from, with a route from each source to its server, moving packets (requests to the server, responses back), a *Live flows* panel with requests and responses per database for each route, the countries and regions, a timeline, a source → server → database diagram, top clients, applications, logins and databases. Measures: requests and responses (TDS packets), data in/out (approximate), CPU time, logical reads, connections opened.

- The database sees the address of whoever connects, usually your application servers, not end users. Name your own networks (CIDR → name and place) under **Places & networks**, and place each server (Azure region or latitude/longitude).
- Places come from an offline IP table: **Download country table** (about 5 MB) or **Download city table** (about 85 MB, about 150 MB of server memory; puts addresses in their city), both DB-IP Lite (free, CC BY 4.0), or upload a CSV. No address is looked up online. IP geolocation is city level at best; give named networks and servers exact coordinates.
- The browser loads map tiles from `gibs.earthdata.nasa.gov` and `tile.openstreetmap.org` (only on this page). Without internet access it shows the built-in NASA globe (country/city level); without WebGL, or with `?map=flat`, the flat map. Other tile servers: `Traffic:MapDayTiles`, `Traffic:MapNightTiles`, `Traffic:MapStreetTiles`.
- Changing places, networks or the table needs Admin or the "Alert and AI settings" permission. Settings: `Traffic:PollSeconds` (30), `Traffic:KeepDays` (30), `Traffic:Enabled`. Details: `docs/traffic/README.md`.

## DBA Intelligence (backup compliance, disk, incidents, notifications)

Open **DBA Intelligence** from the Monitor group. It checks every connection you switch on with deterministic rules: the on-premises backup schedule (full weekly, differential every 3 hours, log every 5 minutes, all configurable), disk space (Warning above 70%, Critical above 85%, Emergency above 95%, plus free-space and a growth forecast), availability and collector health. Problems become incidents (deduplicated, reminded, escalated, resolved by themselves) and are sent by email through a durable queue with retries. Monitoring is read-only and off until you enable it per connection; a server is only ever shown Healthy when its data is fresh and complete. See `docs/dba/` (architecture, runbook, rule catalog, limitations, implementation status) and `sql/dba/` (least-privilege login scripts).

Also included: performance, blocking, deadlock, query and index/statistics advice (advice never alerts); Azure SQL Database, elastic pool and Managed Instance resource monitoring; usual-range baselines; daily/weekly digests; WhatsApp (official Business Platform) and SMS (Twilio or webhook) channels in addition to email; and collector pools with a stand-alone `src/VishAi.Collector` worker for servers the app cannot reach (`Dba:Pools`, `Dba:RunCollectors`, `Dba:RunDispatcher`).

## Users, roles and the application database

- **Administrators** create accounts under **Users & roles** and choose **Administrator** (everything) or **Viewer** (read-only: dashboards, health, alerts, scores, report history; no queries, console, audit log, job dashboard, edits or administration). Passwords are stored as salted hashes; five wrong passwords lock an account for ten minutes; disabling an account signs the person out within about half a minute. Everyone can change their own password under **My account**.
- **Every account, `admin` included, is a database account** (`rpt.AppUsers`). There is no configuration or hard-coded sign-in. Create, verify and reset the administrator with `dotnet ReportScheduler.dll admin provision | verify | reset-password` or the scripts in `sql/admin/` (see `sql/admin/README.md`). The last active administrator cannot be disabled, demoted or deleted. Changing a password, role or status ends that person's other sessions within about 30 seconds.
- **Navigation.** Signed out, every address leads to the sign-in page (API calls get `401`). Signed in, the left menu starts with **Dashboard** and shows only the modules your role may open; the header shows the page title, breadcrumbs and your account menu (profile, change password, sign out). **Azure Storage › Bulk cleanup** cleans many containers at once: tick them (or all), one dry run, then one typed confirmation (the number of files) deletes what it listed (see `docs/azure-storage/README.md`). **Monitoring › Database users & roles** manages logins, database users, roles and permissions on any registered instance: every change is previewed, needs the server's Allow changes, is audited, and passwords are never stored (see `docs/db-users/README.md`). The **bell** opens the alerts in a side panel on the page you are on: read the details, Fix, Acknowledge or Clear there without leaving the page (Ctrl+click opens the full Alerts page). When a session ends, signing in again returns you to the page you were on. The full map of menu labels, routes and required permissions is `docs/NAVIGATION-MAP.md`. List tables can be sorted by clicking a column header and are paged at 50 rows.
- Everything the console stores lives in one SQL Server database. See what it holds under **Application database**. Back it up like production data.

## Customizing the tiles

Press **Customize layout** above any group of tiles (home, dashboard, Command center cards and servers, database tiles). Drag a tile to reorder it, or use ◀ ▶, and pick a size: **S** compact, **M** normal, **L** wide, **XL** wider. The layout is remembered for you on every browser. **Reset layout** returns to the default.

## DB Migration (its own menu)

**DB Migration** (top menu, administrators only) moves data between SQL Server, Azure SQL Database and Managed Instance, in both directions, without linked servers: the application opens two independent connections and carries the data. Three modes: **generate SQL scripts**, **direct transfer** and **hybrid** (generate, approve, then run exactly those scripts). The **wizard** walks through source, destination, tables, dependencies, column mapping, strategy, mode, SQL preview, dry run, execution and reconciliation. Batches are idempotent with durable checkpoints, transient and Azure throttling errors are retried, and the destination is only written after an explicit approval. **Compare databases** keeps the older tools: records matched by business key, structure and procedures, row counts and leftover tables, module diagrams. Full guide: `docs/migration/README.md`; deployment (workstation, on-prem server, Docker, VPN, firewall, Entra, private endpoint): `docs/migration/DEPLOYMENT.md`.

**ZnodeUpgrade menu.** One menu holds the whole 9x to 10x journey:
- **Upgrade Center** (`/UpgradeCenter`): a live hub with what is running, what needs attention, the journey as a diagram and recent activity across the three tools.
- **ZnodeUpgrade from 9x to 10x**: each run now shows a flow diagram (one box per script with its From → To version, coloured by status) and a script timeline.
- **Post Migration Scripts**, with the menus you add nested under it. Runs show the same flow diagram.
- **Scheduled script jobs.**

Each part can be granted to custom roles (view/run; script jobs also create and edit); approving script jobs and managing the shared upgrade scripts stay with administrators.

**Scheduled script jobs** (ZnodeUpgrade › Scheduled script jobs, `/ScriptJobs`) run sequential T-SQL steps, each on one database of any added instance: SQL Server, Managed Instance or Azure SQL Database, mixed in one job. They run on a schedule (every N minutes up to monthly, or cron, in a chosen time zone) or on demand, but only after an administrator approved exactly the current steps by typing the job name. Each step is one transaction with optional retries and stop-or-continue on failure. Registered servers need **Allow changes**. The page shows the jobs, the runs going now, a 48-hour schedule timeline, flow diagrams and a step timeline per run. Guide: `docs/script-jobs/README.md`.

**Azure Storage Command Center** (menu **Azure Storage**, `/Storage`) connects any number of Azure Storage accounts. Sign-in can be a connection string, a key, a SAS, a Microsoft Entra service principal or a managed identity; secrets are encrypted and never shown.
- **Browse and manage files:** containers, folders, search, upload, download, zip, preview, copy, rename, delete, tiers, metadata, tags, temporary links.
- **Backup center:** recognises backup files (full, differential, log, .bacpac, archives) and shows a recovery view per backup set. Retention policies (daily / weekly / monthly / yearly, newest kept, restore chains kept, protection) decide what a cleanup may delete.
- **Cleanups are a dry run first.** Deleting the files of a dry run, or approving a deleting job, is for administrators, with a typed confirmation. Every delete is checked by ETag, Azure leases / holds / immutability are never bypassed, and every operation is audited.
- **Scheduled jobs** (inventory scans and cleanups) run on Hangfire.
- **Overview:** shows consumption, growth and the largest and oldest files from real inventory scans.

Custom roles can get read-only, developer (files) or storage-administrator rights. Guide, Azure permissions per operation and settings: `docs/azure-storage/README.md`.

## Insights: AI Query Assistant, Data Quality Monitor, Performance Advisor

Open **Insights** (or the tiles on the home page and in the **All tools** menu). Each tool works on any registered database.

- **AI Query Assistant.** Type what you want to know. It writes one read-only `SELECT` from table and column names (never row data), checks it compiles on your database, and shows its assumptions and warnings. You can run it (read-only, audited), refine it, ask for an explanation, let the AI fix an error, or **save it as a scheduled report**. A reply that is not a single read-only `SELECT` is shown but cannot be run. Needs the Anthropic key (**Monitor & AI settings**).
- **Data Quality Monitor.** No AI, no data leaves the server. Scans for tables without a primary key, disabled or untrusted constraints, orphan rows (declared and implied relationships), empty and padded text, impossible dates, negative amounts, duplicate emails/SKUs, always-NULL columns and stale feeds. It gives a 0-100 score with a history and trend, plus your own rules: one read-only `SELECT` returning a violation count. Settings: `Monitor:QualitySampleRows`, `QualityMaxTables`, `QualityScanRowLimit`, `QualityMaxRelationChecks`, `QualityMaxMinutes`.
- **Performance Advisor.** Reads DMVs only. Scores a database and ranks findings across indexes (missing, unused, duplicate, foreign keys without an index, heaps), statistics, fragmentation, heavy queries, waits, storage IO, Query Store, settings and live blocking. It proposes scripts to review. It never changes anything. Use **AI tuning** for a deeper, AI-written analysis.

## Site24x7 in detail

Monitoring → Site24x7 collects every monitor with status, availability, outages and response time on a schedule. Click a monitor for everything
Site24x7 has on it, read live: configuration, current status per location, summary, availability, response-time trend, outages and poll logs.
The **Account** tab shows outages of every monitor, monitor groups, maintenance windows, today's alert logs, threshold, location and notification
profiles. Each report loads on its own (one the plan or token does not offer is explained, the others still show); nothing is changed in Site24x7.

## SQL Profiler, SP Diagnostics and reviewed fixes

Four menu entries directly under Dashboard. **SQL Profiler** captures only the stored procedures and entity calls you select in one database
(Extended Events; SQL Server, Managed Instance and Azure SQL Database). **SP Diagnostics** analyses a procedure with deterministic rules (no AI) and
prepares a fix. A fix is tested on a non-production copy, reviewed on **Fix Review**, applied with a typed confirmation and a live-definition check,
verified, accepted, and can be rolled back; **Fix History** keeps all of it. Setup, permissions, limits and what was verified: `docs/profiler/README.md`.

## Safety

- **Use read-only database users.** This is the real protection.
- **Guardrails** (Admin › Guardrails, details in `docs/guardrails/README.md`). Every module that changes a database (console, Toolkit, DBA actions, AI tuning, ZnodeUpgrade, Post Migration, script jobs, DB Migration, CSV import, Profiler) passes one gate first:
  - an administrator's **Lock all changes** switch
  - **Allow changes** on the server, which is off for every server after the guardrails upgrade
  - never VishAi's own database
  - Server Vault run grants
  - commands that are never allowed, even hidden in dynamic SQL (`SHUTDOWN`, `DROP DATABASE`, `xp_cmdshell`, OLE automation, registry writes)
  - the database name typed for production servers and destructive statements

  Each decision is audited before anything runs. The audit trails cannot be changed or deleted, and are sealed with a keyed hash chain: set `Guard:AuditKey` (32+ random bytes, base64) outside the database. Rate limits apply to sign-in, AI, the console and heavy reports. The job monitor is read-only. Text sent to the AI service always loses literal values and secrets.
- The app also rejects queries that contain `INSERT/UPDATE/DELETE/MERGE/DROP/ALTER/TRUNCATE/CREATE/...` (configurable in `Reporting:BlockedKeywords`). Comments, string literals and `[bracketed names]` are ignored when checking.
- Every report runs inside a transaction that is **always rolled back** (`Reporting:WrapInRollbackTransaction`).
- Results are capped at `MaxRowsPerResult` rows. The email body shows the first `MaxHtmlRows` rows, and the attachments hold the rest. Watch your mail provider's attachment limits (Office 365 allows about 25–35 MB).
- Target connection strings are encrypted with ASP.NET Core Data Protection. Keys are stored in `[rpt].[DataProtectionKeys]`, so they survive redeploys and scale-out.
- The panel and `/hangfire` require login. For company-wide use, you can swap the simple admin login for Microsoft Entra ID (`Microsoft.Identity.Web`) or App Service Authentication ("Easy Auth").
- **Maintenance (administrators).** Admin › Background jobs shows every job queue and server and can reset a queue, restart the counters and delete old job history. Azure Storage › Storage jobs / Bulk cleanup › Maintenance does the same for storage runs. Every reset needs a typed word (RESET / DELETE) and is audited; the audit trails themselves are never deleted.
- **HTTPS only.** Outside Development every request must arrive over HTTPS (directly, or through a proxy that sends `X-Forwarded-Proto: https` with `Hosting:BehindProxy=true`). A plain-http page request is redirected to https, any other plain-http request gets 400; `/healthz` and calls made on the server itself are exempt. `Hosting:RequireHttps=false` turns this off (test rigs only). HSTS is sent for one year. `Hosting:KnownProxies` (comma-separated IPs) limits whose forwarded headers are believed.
- **Everything the app sends out is encrypted.** `Ai:BaseUrl`, `App:PublicBaseUrl` (reset/invite links), `Dba:PublicBaseUrl` (notification links), Toolkit links and VishAI web learning accept `https://` only (plain http only to localhost). SMTP always uses TLS: Automatic means SSL on 465 and required STARTTLS elsewhere; None is only for a relay on the same machine. A target database on the network can only be saved with Encrypt on (tick Trust server certificate for a self-signed certificate). Connections saved earlier without Encrypt keep working until they are edited.
- **Optional:** set `Reporting:UseReadOnlyIntent=true` to send reports to the readable secondary replica on Premium, Business Critical or Hyperscale tiers. This keeps reporting load off the primary.

## Troubleshooting

| Symptom | Fix |
|---|---|
| Jobs don't fire on time | App Service **Always On** is off, or Container Apps min replicas is 0 |
| `Cannot open server ... requested by the login` | Azure SQL firewall: allow Azure services or the app's outbound IPs |
| `Login failed for user '<token-identified principal>'` | Managed Identity user not created in that database (`CREATE USER ... FROM EXTERNAL PROVIDER`) |
| `5.7.139 Authentication unsuccessful` | Office 365 SMTP AUTH is disabled for the mailbox |
| Time zone shows a raw id | The OS uses the other naming style (Windows vs IANA). Re-select the zone from the dropdown and save. |
| Need details of a failure | **Run history** (expand the error), or `/hangfire` → Failed jobs |
