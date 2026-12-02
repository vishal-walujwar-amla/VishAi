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

Needs the .NET 10 SDK (or only the ASP.NET Core Runtime 10 for a published copy) and a SQL Server the application can reach. LocalDB, SQL Express, a full SQL Server or Azure SQL all work. **Nothing has to be configured or created first.**

```powershell
git clone https://github.com/vishal-walujwar-amla/VishAi.git
cd VishAi/modules/ZnodeUpgradeKit/src/Znode.UpgradeKit.Host
dotnet run                     # https://localhost:7290 opens the Setup page
```

**First start: the Setup page.** It opens by itself while nothing is configured.

1. It looks for a SQL Server on this machine (LocalDB, `localhost`, `.\SQLEXPRESS`) and fills it in. You can also type any other server: SQL login, Microsoft Entra and Azure SQL are supported.
2. It **creates the database** (default `ZnodeUpgradeKit`) when it does not exist, then creates all tables.
3. It creates the first **administrator** with the name and password you type.
4. It **loads the upgrade scripts** from one of these sources:
   - a scripts bundle found next to the application (`setup\bundle`, or `bundle\` beside `app\` in a setup folder);
   - an uploaded setup or bundle zip;
   - an existing VishAi database (copied read only).
5. It **restarts itself** and opens the sign-in page. The scripts finish loading in the background; the Configuration page shows their progress.

The settings are kept in `App_Data/zuk-settings.json` next to the application. Passwords in it are encrypted, the file is not in git, and later starts go straight to the application.

**Configuration tab** (administrators, `⚙️ Configuration` in the menu):

| Section | What you can do |
|---|---|
| Database | Test it, or move to another server or database. It is created and filled; the accounts come along. |
| Upgrade scripts | Load from the bundle next to the app, an uploaded zip, or a VishAi database. Safe to repeat. |
| E-mail | SMTP settings, with a test mail. |
| General | Product name, public https address, background workers. |

Saving restarts the application by itself. A restart is refused while an upgrade, post-migration run or script job is active.

> Opening `/Setup` from another machine (server install) asks for the **setup token**. The token is printed in the application log and written to `App_Data/setup-token.txt`; it is not needed from the machine itself. Values in appsettings, user-secrets or environment variables (`ConnectionStrings__ZnodeUpgradeKit`, ...) always win over the Setup and Configuration pages, so unattended installs still work.

**In VS Code:** open `modules/ZnodeUpgradeKit` on its own and press **F5** ("Znode UpgradeKit Host"). The Setup page opens in the browser.

Command line (optional, for scripts):

| Command | What it does |
|---|---|
| `dotnet Znode.UpgradeKit.Host.dll user add --name admin --role Admin` | Add a user |
| `dotnet Znode.UpgradeKit.Host.dll user reset-password --name admin` | Set a new password |
| `dotnet Znode.UpgradeKit.Host.dll setup export --out <folder>` | Export the scripts to a bundle folder |
| `dotnet Znode.UpgradeKit.Host.dll setup import --folder <bundle>` | Import a bundle folder |

Each command uses the saved settings or `ConnectionStrings__ZnodeUpgradeKit`. A command that asks for a password also reads it from `ZUK_PASSWORD`, if set.

### Docker

```powershell
cd modules/ZnodeUpgradeKit
docker build -t znode-upgradekit .
docker run -d -p 8080:8080 -v zuk-data:/app/App_Data znode-upgradekit
```

1. Open the app and finish `/Setup`, using the token from `docker logs`. The settings and keys stay in the `zuk-data` volume.
2. Point Setup at a SQL Server the container can reach. Windows authentication is not available in a Linux container, so use a SQL login or Microsoft Entra.
3. Put a TLS proxy in front of it. The container listens on plain http 8080 and sets `Hosting__BehindProxy=true`.

## Setup folder (scripts already loaded)

`setup/` builds a ready-to-run folder: the published app, a **bundle** exported from an existing VishAi or kit database (upgrade script library in order, client projects with plans and post-migration scripts, Post Migration menus, script jobs for reference), `setup.ps1` and `start.ps1`. See [setup/README.md](setup/README.md).

```powershell
$env:ZUK_SOURCE = "<connection string of the VishAi database>"
powershell -ExecutionPolicy Bypass -File setup\make-setup.ps1 -Out E:\ZnodeUpgradeKit-setup -SourceSchema rpt -Zip
```

The host's command line does the same in parts: `setup export --out <folder>` and `setup import --folder <bundle>` (idempotent: same name = new revision only when the content changed). The bundle holds the Znode upgrade scripts and client scripts: keep it out of public repositories.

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
