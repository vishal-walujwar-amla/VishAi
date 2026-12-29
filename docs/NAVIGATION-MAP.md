# Navigation map

Generated from `Pages/Shared/NavCatalog.cs` and the access rules (`ViewerAccess`, `RoleAccess`). Do not edit by hand:
`VISHAI_WRITE_DOCS=1 dotnet test tests/ReportScheduler.Tests --filter NavigationMapDocTests`.

A menu entry is shown only to people who may open it, and the same rule is enforced on the server for the page and its API
(signed out: redirect to `/Login`, API `401`; not permitted: `/AccessDenied`, API `403`). *Custom role* lists the permissions that
make the entry visible to a custom role (any = every role).

| Group | Menu label | Route | Built-in roles | Custom role |
|---|---|---|---|---|
| (first entry) | Dashboard | `/Dashboard` | Every signed-in role | any |
| SQL Profiler & fixes (top-level entries after Dashboard) | SQL Profiler | `/Profiler` | Admin | `view.profiler`, `profiler.capture`, `profiler.analyze`, `profiler.edit`, `profiler.review`, `profiler.deploy`, `profiler.rollback` |
| SQL Profiler & fixes (top-level entries after Dashboard) | SP Diagnostics (header account menu) | `/Profiler/Diagnostics` | Admin | `view.profiler`, `profiler.capture`, `profiler.analyze`, `profiler.edit`, `profiler.review`, `profiler.deploy`, `profiler.rollback` |
| SQL Profiler & fixes (top-level entries after Dashboard) | Fix Review (header account menu) | `/Profiler/Review` | Admin | `view.profiler`, `profiler.capture`, `profiler.analyze`, `profiler.edit`, `profiler.review`, `profiler.deploy`, `profiler.rollback` |
| SQL Profiler & fixes (top-level entries after Dashboard) | Fix History (header account menu) | `/Profiler/History` | Admin | `view.profiler`, `profiler.capture`, `profiler.analyze`, `profiler.edit`, `profiler.review`, `profiler.deploy`, `profiler.rollback` |
| ZnodeUpgrade | Upgrade Center | `/UpgradeCenter` | Admin | `view.znode`, `view.scriptjobs`, `view.postmig`, `znode.run`, `postmig.run`, `scriptjobs.edit`, `scriptjobs.run` |
| ZnodeUpgrade | ZnodeUpgrade from 9x to 10x | `/ZnodeUpgrade` | Admin | `view.znode`, `znode.run` |
| ZnodeUpgrade | Upgrade history (header account menu) | `/ZnodeUpgrade/History` | Admin | `view.znode`, `znode.run` |
| ZnodeUpgrade | Post Migration Scripts | `/PostMigration` | Admin | `view.postmig`, `postmig.run` |
| ZnodeUpgrade | Post-migration run history (header account menu) | `/PostMigration/History` | Admin | `view.postmig`, `postmig.run` |
| ZnodeUpgrade | Scheduled script jobs | `/ScriptJobs` | Admin | `view.scriptjobs`, `scriptjobs.edit`, `scriptjobs.run` |
| Azure Storage | Storage overview | `/Storage` | Admin | `view.azstorage`, `azstorage.files`, `azstorage.manage`, `azstorage.delete` |
| Azure Storage | Storage accounts | `/Storage/Accounts` | Admin | `view.azstorage`, `azstorage.files`, `azstorage.manage`, `azstorage.delete` |
| Azure Storage | Containers & files | `/Storage/Explorer` | Admin | `view.azstorage`, `azstorage.files`, `azstorage.manage`, `azstorage.delete` |
| Azure Storage | Backup center | `/Storage/Backups` | Admin | `view.azstorage`, `azstorage.files`, `azstorage.manage`, `azstorage.delete` |
| Azure Storage | Bulk cleanup | `/Storage/Cleanup` | Admin | `view.azstorage`, `azstorage.files`, `azstorage.manage`, `azstorage.delete` |
| Azure Storage | Blob insights | `/Storage/Insights` | Admin | `view.azstorage`, `azstorage.files`, `azstorage.manage`, `azstorage.delete` |
| Azure Storage | Storage jobs | `/Storage/Jobs` | Admin | `view.azstorage`, `azstorage.files`, `azstorage.manage`, `azstorage.delete` |
| Azure Storage | Storage audit | `/Storage/Audit` | Admin | `view.azstorage`, `azstorage.files`, `azstorage.manage`, `azstorage.delete` |
| Reports | Reports | `/Reports` | Every signed-in role | any |
| Reports | New report | `/Reports/Edit` | Admin | `reports.manage` |
| Reports | Run history | `/Reports/History` | Every signed-in role | any |
| Backups | Backups | `/Backups` | Every signed-in role | any |
| Backups | One-time backup | `/Backups/RunNow` | Admin | `backups.manage` |
| Monitoring | Command center | `/Monitor` | Every signed-in role | any |
| Monitoring | Database health | `/Monitor/Databases` | Every signed-in role | any |
| Monitoring | Database traffic | `/Monitor/Traffic` | Every signed-in role | any |
| Monitoring | Website traffic | `/Monitor/WebTraffic` | Every signed-in role | any |
| Monitoring | Alerts | `/Monitor/Alerts` | Every signed-in role | any |
| Monitoring | Database users & roles | `/Monitor/Users` | Admin | `dba.security` |
| Monitoring | SQL Agent jobs | `/Monitor/Agents` | Admin | `view.monitor`, `monitor.alerts`, `monitor.actions`, `dba.security`, `monitor.console`, `monitor.audit`, `monitor.tuning`, `monitor.settings`, `claude.desktop` |
| Monitoring | Site24x7 | `/Monitor/Site24x7` | Every signed-in role | any |
| DBA Intelligence | DBA Intelligence | `/Dba` | Every signed-in role | any |
| DBA Intelligence | DBA incidents | `/Dba/Incidents` | Every signed-in role | any |
| DBA Intelligence | DBA recommendations | `/Dba/Recommendations` | Every signed-in role | any |
| DBA Intelligence | Collectors | `/Dba/Collectors` | Every signed-in role | any |
| DBA Intelligence | Maintenance windows | `/Dba/Maintenance` | Every signed-in role | any |
| DBA Intelligence | DBA rule catalog | `/Dba/Rules` | Every signed-in role | any |
| DBA Intelligence | DBA audit | `/Dba/Audit` | Admin, Operator | `dba.operate` |
| Query & audit | Query Toolkit | `/Tools/Toolkit` | Admin | `view.reports`, `view.backups`, `view.servers`, `view.monitor`, `view.insights`, `view.vishai`, `view.dba`, `view.profiler`, `view.znode`, `view.scriptjobs`, `view.postmig`, `view.azstorage`, `reports.manage`, `backups.manage`, `servers.manage`, `monitor.alerts`, `monitor.actions`, `dba.security`, `monitor.console`, `monitor.audit`, `monitor.tuning`, `monitor.settings`, `claude.desktop`, `insights.assistant`, `dba.operate`, `vishai.teach`, `profiler.capture`, `profiler.analyze`, `profiler.edit`, `profiler.review`, `profiler.deploy`, `profiler.rollback`, `znode.run`, `postmig.run`, `scriptjobs.edit`, `scriptjobs.run`, `azstorage.files`, `azstorage.manage`, `azstorage.delete`, `config.manage` |
| Query & audit | Query console | `/Monitor/Console` | Admin | `monitor.console` |
| Query & audit | Change & delete audit | `/Monitor/Changes` | Admin | `monitor.audit` |
| Query & audit | Security investigation | `/Monitor/Investigate` | Admin | `monitor.audit` |
| Query & audit | Audit log | `/Monitor/Audit` | Admin | `monitor.audit` |
| AI & Insights | VishAI | `/VishAI` | Every signed-in role | any |
| AI & Insights | Insights | `/Insights` | Every signed-in role | any |
| AI & Insights | AI Query Assistant | `/Insights/Assistant` | Admin | `insights.assistant` |
| AI & Insights | Data Quality Monitor | `/Insights/Quality` | Every signed-in role | any |
| AI & Insights | Performance Advisor | `/Insights/Advisor` | Every signed-in role | any |
| AI & Insights | AI tuning | `/Monitor/Tuning` | Admin | `monitor.tuning` |
| Migration | DB Migration | `/Migration` | Admin | not grantable |
| Migration | Migration wizard | `/Migration/Wizard` | Admin | not grantable |
| Migration | Migration runs | `/Migration/Runs` | Admin | not grantable |
| Migration | Migration connections | `/Migration/Connections` | Admin | not grantable |
| Migration | Compare databases | `/Migration/Compare` | Admin | not grantable |
| Administration | Users & roles | `/Admin/Users` | Admin | not grantable |
| Administration | Roles & permissions | `/Admin/Roles` | Admin | not grantable |
| Administration | Application database | `/Admin/Database` | Admin | not grantable |
| Administration | Guardrails | `/Admin/Guardrails` | Admin | not grantable |
| Administration | Background jobs | `/Admin/Jobs` | Admin | not grantable |
| Administration | Job monitor | `/hangfire` (new tab) | Admin | not grantable |
| Settings | Databases | `/Databases` | Admin | `view.servers`, `servers.manage` |
| Settings | Email delivery | `/Configure` | Admin | `config.manage` |
| Settings | Backup settings | `/Backups/Settings` | Admin | not grantable |
| Settings | Monitor & AI settings | `/Monitor/Settings` | Admin | `monitor.settings` |
| Settings | Claude Desktop connector | `/Monitor/ClaudeDesktop` | Admin | `claude.desktop` |
| Settings | DBA policies | `/Dba/Policies` | Admin | `view.dba`, `dba.operate` |
| Settings | DBA notifications | `/Dba/Notifications` | Admin, Operator | `dba.operate` |
| Settings | Downloads & mobile app | `/Downloads` | Every signed-in role | any |
| Settings | About VishAi | `/About` | Every signed-in role | any |
| Settings | My account (header account menu) | `/Account` | Every signed-in role | any |

Header (every signed-in user): page title and breadcrumbs, alerts bell (opens the alert drawer on the current page; Ctrl+click opens `/Monitor/Alerts`; buttons and data stay permission-checked), theme switch, account menu with **My profile** (`/Account`), **Change password** (`/Account#password`) and **Sign out** (`POST /Logout`).
