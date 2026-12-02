# Znode UpgradeKit

The ZnodeUpgrade module of VishAi as a separate, reusable package. It runs on its own as a small web application, or plugs into another ASP.NET Core application (for example a Znode admin site) with three lines of code.

It covers everything VishAi has for the Znode 9x → 10x upgrade:

| Area | What it does | Pages |
|---|---|---|
| **Upgrade Center** | Hub: counters, the upgrade journey diagram, the latest runs of the three modules | `/ZnodeUpgrade` |
| **ZnodeUpgrade 9x → 10x** | Shared upgrade script library with revisions, version check, ordered runs. Each script runs as one transaction. On an error the run stops and you choose Retry, Ignore, Stop or Resume. Also client projects and stages, backup and restore, Azure SQL readiness, reports (CSV, HTML, zip) | `/ZnodeUpgrade/Upgrade`, `/ZnodeUpgrade/Upgrade/History` |
| **Post Migration Scripts** | Menus you define (User migration, Order migration...), each with ordered scripts, run on a target database and an optional source database | `/ZnodeUpgrade/PostMigration`, `/ZnodeUpgrade/PostMigration/{id}`, `.../History` |
| **Scheduled script jobs** | Sequential T-SQL steps on any instance, on a cron schedule or on demand. Needs approval. Supports retry from the failed step and linked servers | `/ZnodeUpgrade/ScriptJobs`, `.../Edit/{id}`, `.../Run/{id}` |
| **Connections** | The SQL Server, Managed Instance and Azure SQL instances the modules use. Passwords are encrypted | `/ZnodeUpgrade/Connections` |
| **Audit** | Every upload, run, approval, restore and connection change | `/ZnodeUpgrade/Audit` |

There is no AI anywhere in the kit.

## Folder

```
modules/ZnodeUpgradeKit/
  ZnodeUpgradeKit.sln
  src/Znode.UpgradeKit/          the kit: Razor Class Library, net8.0 + net10.0 (code, pages, JS, CSS, schema migrations)
    Integration/                 options, rights, connection source, audit, e-mail, DI + endpoint registration
    ZnodeUpgrade/ PostMigration/ ScriptJobs/   the three modules (same code as VishAi, namespace Znode.UpgradeKit.*)
    Data/                        entities, ZukDbContext, ZukMigrations (idempotent SQL, configurable schema)
    Areas/ZnodeUpgrade/Pages/    the pages (Razor Pages area "ZnodeUpgrade")
    wwwroot/                     served at /_content/Znode.UpgradeKit/...
  src/Znode.UpgradeKit.Host/     standalone app: sign-in, users and permissions, Hangfire dashboard (net10.0)
  samples/EmbedInMyApp/          an existing .NET 8 app with its own sign-in and layout, adding the kit
  tests/Znode.UpgradeKit.Tests/  xUnit (unit + LocalDB), tests/qa/qa_kit.py (browser, Playwright)
  docs/                          user guides of the three modules
  INTEGRATION.md                 how to add the kit to another application
  Dockerfile                     container of the standalone host
```

## Run it on its own

**In VS Code:** open this folder on its own (`code modules/ZnodeUpgradeKit`). Then:

1. Run the task **set database (user-secrets)** (Terminal › Run Task) and paste the connection string. It is stored in user-secrets, never in the repo.
2. Run the task **create first administrator**.
3. Press **F5** and pick "Znode UpgradeKit Host" or "Sample: embed in a .NET 8 app".

The **test** task runs the tests.

Or from a terminal:

Needs the .NET 10 SDK and a SQL Server database for the kit's own tables (LocalDB is fine for a try-out).

```powershell
cd modules/ZnodeUpgradeKit/src/Znode.UpgradeKit.Host
dotnet user-secrets set "ConnectionStrings:ZnodeUpgradeKit" "Server=...;Database=ZnodeUpgradeKit;..."
dotnet run -- user add --name admin --role Admin      # once: the first administrator (asks for the password, or reads ZUK_PASSWORD)
dotnet run                                            # https://localhost:7290 → /ZnodeUpgrade
```

On first start the kit creates its schema (`zup` by default) and the Hangfire schema (`ZukHangFire`). Then:

1. **Connections** › Add connection: the instances that hold the Znode databases.
2. **ZnodeUpgrade 9x → 10x** › Manage Upgrade Scripts: upload the shared upgrade scripts once.
3. Choose the instance and database, press **Check Version**, review, then start.

The administrator can create more users under **Users**. A user gets only the permissions that are ticked: `view.znode`, `znode.run`, `view.postmig`, `postmig.run`, `view.scriptjobs`, `scriptjobs.edit`, `scriptjobs.run`. Some actions stay with administrators and are never granted to users:

- managing the script library and the post-migration menus
- approving script jobs
- restoring a database

Other commands: `dotnet Znode.UpgradeKit.Host.dll user reset-password --name admin`.

### Docker

```powershell
cd modules/ZnodeUpgradeKit
docker build -t znode-upgradekit .
docker run -d -p 8080:8080 -e ConnectionStrings__ZnodeUpgradeKit="..." znode-upgradekit
docker exec -it <container> dotnet Znode.UpgradeKit.Host.dll user add --name admin --role Admin
```

The container listens on http 8080 and expects a TLS-terminating proxy in front (`Hosting__BehindProxy=true`). Windows authentication to SQL Server is not available inside a Linux container: use SQL logins or Microsoft Entra.

## Add it to another application

See [INTEGRATION.md](INTEGRATION.md). In short:

```csharp
builder.Services.AddZnodeUpgradeKit(builder.Configuration);   // + "ZnodeUpgradeKit" settings with a connection string
app.MapRazorPages();
app.MapZnodeUpgradeKit();
```

## Settings (`ZnodeUpgradeKit` section)

| Setting | Default | Meaning |
|---|---|---|
| `ConnectionString` (or `ConnectionStrings:ZnodeUpgradeKit`) | required | The kit's own database. It can be the host's database, because every table lives in `Schema` |
| `Schema` | `zup` | Schema of the kit's tables. Set it to `rpt` to use the tables of an existing VishAi database (same tables, same migration ids) |
| `ApplyMigrationsOnStart` | `true` | Create and upgrade the kit's tables at start (idempotent, safe with several instances) |
| `AdminRole` | `Admin` | Role that may do everything |
| `PermissionClaim` | `perm` | Claim type of the permissions. One claim per permission, or a comma-separated list |
| `Layout` | kit layout | Layout of the kit's pages, for example `/Pages/Shared/_Layout.cshtml` of the host |
| `Hangfire` | `Own` | `Own`: the kit sets up Hangfire storage (`HangfireSchema`) and a server. `Host`: the host already uses Hangfire |
| `HangfireSchema`, `HangfireWorkers` | `ZukHangFire`, `5` | Used only with `Own` |
| `PersistDataProtectionKeys` | `false` | Keep the Data Protection keys in the kit's database (the standalone host sets it to `true`) |
| `Connections` | none | Connections defined in configuration, used as `s:<Key>`: `Key`, `Name`, `Group`, `ConnectionString`, `AllowChanges` |
| `Smtp` | off | `Host`, `Port`, `Security` (Auto/StartTls/SslOnConnect/None for loopback only), `UserName`, `Password`, `From` |
| `ProductName`, `PublicBaseUrl`, `SignOutPath`, `ExtraNav` | | Title, links in e-mails, sign-out button and extra menu links of the kit's layout |
| `Upgrade:*` | | Upgrade options, as in VishAi (`ZupOptions`: batch timeout, maximum file size...) |

Never put connection strings or passwords in `appsettings*.json`. Use user-secrets, environment variables (`ZnodeUpgradeKit__Connections__0__ConnectionString`) or a key vault.

## Safety (same rules as VishAi)

- **Upgrade scripts.** Every script runs in one transaction. A failure rolls it back and the run waits for a person. The run holds a session app lock on the target database for its whole length (`VishAi_ZnodeUpgrade`, the same lock name as VishAi, so VishAi and the kit never upgrade the same database at once). It never writes `ZnodeMultifront` itself.
- **Write confirmation.** A run against a database is confirmed by typing that database name. Script jobs only run after approval, and only on connections with **Allow changes** on. `SHUTDOWN`, `xp_cmdshell` and `DROP DATABASE` are always refused.
- **Credentials.** Connection strings and backup secrets are encrypted with ASP.NET Core Data Protection and never sent to the browser.
- **Requests.** Every page needs a signed-in user, and every API request is checked against the exact right. Write requests must carry the `X-ZnodeUpgrade-Request` header.
- **Audit.** Audit rows are only ever added; the kit has no way to delete them.

## Tests

```powershell
dotnet test modules/ZnodeUpgradeKit/tests/Znode.UpgradeKit.Tests     # 142 tests; the LocalDB ones need SQL Server LocalDB
# browser: start the host on a scratch database (see the header of tests/qa/qa_kit.py), then
python modules/ZnodeUpgradeKit/tests/qa/qa_kit.py
```

## Relation to VishAi

VishAi still has its own copy of these modules. The kit was copied from VishAi on 2026-12-02 (VishAi commit `f40252c`), with the namespace changed and the VishAi services replaced by the kit's integration points:

| In VishAi | In the kit |
|---|---|
| registered servers, Server Vault, saved migration connections | `IZukConnectionSource` |
| `MonitorAuditor` | `ZukAuditor` |
| `EmailSender`, `AppUsers` | `IZukMailer`, `IZukUserDirectory` |
| VishAi roles and permissions | `ZukAccess` |
| `NavCatalog` | the kit's own menu |

A fix made in one copy has to be made in the other until VishAi itself uses the kit.
