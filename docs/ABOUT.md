# About VishAi

_For people who use the console. The same text is in the app: Settings › About VishAi (`/About`). Keep the two in step._

## What VishAi does

VishAi is a web console for SQL Server, Azure SQL Managed Instance and Azure SQL Database. It runs the jobs Azure SQL has no SQL Agent for, watches every registered server, and gives DBAs and developers one guarded place to investigate and fix problems.

- **📊 Reports**: Scheduled read-only queries e-mailed as HTML, Excel or CSV.
- **💾 Backups**: Scheduled backups to Azure Blob Storage (.bacpac or copy-only .bak) with a time-limited download link.
- **🖥️ Monitoring**: Health of every server, alerts with evidence, DBA panels, SQL Agent jobs, database health, users and roles.
- **🌍 Database traffic**: Who connects to which database and from where, on a 3D globe, with attack detection.
- **🩺 DBA Intelligence**: Backup compliance, disk, performance, deadlocks and incidents, with notifications.
- **🔬 SQL Profiler**: Trace stored procedures, review proposed fixes, apply and roll back with approval.
- **🔐 Security investigation**: One click: SQL injection, changed objects, risky permissions, failed sign-ins, with a report to download.
- **⬆️ ZnodeUpgrade & migration**: Znode 9x to 10x upgrade scripts, post-migration scripts, scheduled script jobs and the DB Migration wizard.
- **☁️ Azure Storage**: Browse containers, retention policies, dry-run cleanups and audited deletes.
- **🧰 Query Toolkit & console**: A library of read-only DBA queries and a guarded query window for one or many servers.
- **✨ AI & Insights**: The VishAI assistant, plain-English to SQL, data quality checks and performance advice.
- **📱 Mobile app**: Alerts, server health and one-click fixes on your phone (Downloads & mobile app).

## Technologies

Everything runs on one server you control. Only the items marked external reach outside it, and only when that feature is used.

| Area | Technology | Used for |
|---|---|---|
| Application | .NET 10, ASP.NET Core Razor Pages, C# | The web console and its APIs |
| Own database | SQL Server, Entity Framework Core 10 | Settings, history, alerts, audit trail (schema rpt) |
| Database access | Microsoft.Data.SqlClient 6 | Connecting to the servers you register |
| Background jobs | Hangfire 1.8 (SQL Server storage) | Schedules, backups, upgrades, scans; safe across restarts |
| Schedules | Cronos | Cron expressions with time zones |
| SQL understanding | Microsoft SqlServer ScriptDom (DacFx) | Reading T-SQL to check it is safe, find injection and risky statements |
| Monitoring data | SQL Server DMVs, Extended Events, Query Store | Health, performance, deadlocks, traces (read-only) |
| Excel files | ClosedXML | Report and export workbooks |
| E-mail | MailKit (SMTP) or SendGrid (external) | Reports, alerts, invitations |
| Azure | Azure.Storage.Blobs, Azure.Identity (external) | Backups and the Storage Command Center |
| AI | Anthropic Claude API (external) | VishAI assistant, query assistant, tuning advice (optional) |
| Secrets | ASP.NET Core Data Protection | Encrypting stored passwords, keys and connection strings |
| Interface | Bootstrap 5.3, plain JavaScript and CSS (no bundler) | Pages, six colour themes, phone layout |
| Maps | MapLibre GL 6, NASA GIBS imagery, OpenStreetMap (external) | The traffic globe (map pictures load in your browser) |
| IP places | DB-IP Lite table, stored offline | Country or city of client addresses; no address is looked up online |
| Hosting | Docker (Linux), IIS or Azure App Service | Running the console |
| Quality | xUnit (about 2,000 tests), Playwright browser checks | Every change is tested, including against a real SQL Server |

## How your databases are kept safe

- **Read-only unless you say otherwise.** Reports, monitoring, investigations and the query window only read. A server can only be changed after an administrator ticks _Allow changes_ for it (Admin › Guardrails).
- **One gate for every change.** Upgrades, scripts, migrations, imports, fixes and console writes all pass the same checks: the server must allow changes, VishAi's own database is never a target, and commands such as `SHUTDOWN`, `DROP DATABASE` and `xp_cmdshell` are always refused.
- **You confirm what matters.** Production servers and destructive statements (drop, truncate, delete without a filter) need the server or database name typed first.
- **Everything is recorded.** Every change and every refusal is written to a sealed audit trail; rows cannot be edited or deleted, and any tampering is detected.
- **Your sign-in is protected.** Accounts lock after repeated wrong passwords, sessions are re-checked every 30 seconds, and the app only works over HTTPS.
- **Roles.** Administrators can do everything; Viewers only look; custom roles get exactly the features they need.

## Your data

- VishAi keeps its own settings and history in its own database. Your table data is never copied there.
- Passwords, keys and connection strings are stored encrypted and are never shown in lists.
- When you use the AI features, only questions, schema names and SQL with every value replaced by `?` are sent. Table data is never sent, and secrets are removed first.
- The traffic page shows who opens connections to your databases (usually your app servers), never your end users.

## Tips

- **Themes:** the 🌙 / ☀️ button at the top right offers Light, Dark, Midnight blue, Dim grey, Sepia and High contrast.
- **Find any page:** the 🧭 Nexus button, or the search box in the menu.
- **Ask VishAI:** the assistant button explains alerts, writes queries and finds the right page.
- **Layout:** many tile pages have _Customize layout_; your layout follows you to any browser.
- **Phone:** install the mobile app from Downloads & mobile app.
