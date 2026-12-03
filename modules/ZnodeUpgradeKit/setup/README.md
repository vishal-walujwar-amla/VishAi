# Znode UpgradeKit: setup folder

This folder sets up Znode UpgradeKit on a new machine with everything already in it. Nothing has to be built.

| Item | What it is |
|---|---|
| `app\` | The application (published, .NET 10). |
| `bundle\` | The upgrade script library, client projects and Post Migration menus, exported from the existing installation. |
| `bundle\manifest.json` | Lists every file in `bundle\` with its order, From/To version, enabled flag and SHA-256. |
| `bundle\library\` | The shared upgrade scripts, numbered in run order (for example `001_UpgradeScriptFrom960To961.sql`). |
| `bundle\projects\<client>\` | Post-migration scripts of each client project. The saved plan of each project is in the manifest. |
| `bundle\post-migration\<menu>\` | Scripts of each Post Migration menu. |
| `bundle\script-jobs\*.json` | Scheduled script jobs, for reference only (see "After setup"). |
| `start.ps1` | Starts the application and opens it in the browser. The first start shows the Setup page (database, administrator, scripts). |
| `setup.ps1` | Optional: the same setup without the browser (unattended installs). |
| `integration\` | To add the kit to **another application** instead of running it on its own: the NuGet package, `INTEGRATION.md` and a sample (see "Add the kit to another application"). |

> The bundle contains Znode upgrade scripts and client scripts. Keep it on internal shares only. Never put it in a public repository.

## Requirements

- Windows with PowerShell 5.1 or later.
- **ASP.NET Core Runtime 10**. On an IIS server, install the **Hosting Bundle**. Both are at https://dotnet.microsoft.com/download/dotnet/10.0.
- A **SQL Server** the application can reach: LocalDB, SQL Express, SQL Server, Managed Instance or Azure SQL Database. The database is **created by Setup**. That needs a login that may create databases (`dbcreator`); otherwise create an empty database first and Setup uses it.
- For `start.ps1` over HTTPS on localhost: a trusted development certificate. If the .NET SDK is installed, create it once with `dotnet dev-certs https --trust`. On a server, use IIS (next section) instead.

## Steps

```powershell
cd <this folder>
powershell -ExecutionPolicy Bypass -File .\start.ps1        # opens https://localhost:7290
```

The first start opens the **Setup** page:

1. **Database.** The SQL Server on this machine is found and filled in. Or type another server and sign-in. Keep "Create the database if it does not exist" ticked.
2. **Administrator.** Type the name and password: at least 10 characters with a letter and a digit.
3. **Upgrade scripts.** The `bundle\` in this folder is found and chosen.
4. Press **Set up and start**. The database and tables are created, the application restarts, and the sign-in page opens. The scripts load in the background; their progress is on **Configuration**.

Later starts go straight to the application. Everything can be changed on **Configuration**: database, e-mail, name, and loading scripts again.

The settings are kept in `app\App_Data\zuk-settings.json`, with passwords encrypted for this machine. To move the installation, copy the whole folder including `App_Data`.

**Unattended install (optional).** `setup.ps1` does the same as the Setup page from the command line:

```powershell
$env:ConnectionStrings__ZnodeUpgradeKit = "..."
.\setup.ps1 -Remember
```

## After setup (in the application)

1. **Connections › Add connection**: add the SQL Server, Managed Instance or Azure SQL instances that hold the Znode databases. Use **Test connection** to check each one. Turn on **Allow changes** only where scheduled script jobs may write.
2. **ZnodeUpgrade 9x → 10x**: the upgrade scripts are already in the library, in order. Choose the instance and database, press **Check Version**, review, then start. Try it on a copy of the database first.
3. **Client projects**: the projects, their post-migration scripts and saved plans were imported. Their stages (Dev, UAT...) pointed at servers of the old installation, so add them again by choosing the instance and database. `setup.ps1` prints the stage names and databases.
4. **Scheduled script jobs**: recreate each job from `bundle\script-jobs\<job>.json`, which holds its steps, scripts and schedule. Choose the instances again. An administrator must then approve it.
5. **Users**: add the people who will use the kit and tick their permissions.

## Run it on a server (IIS)

1. Install the ASP.NET Core **Hosting Bundle 10**, and turn on IIS **Application Initialization**.
2. Copy `app\` to the server, for example `C:\inetpub\ZnodeUpgradeKit`. To load the scripts from Setup, copy `bundle\` next to it. Create a site or application on `app\` with an HTTPS binding. Set the application pool to **No Managed Code**, **AlwaysRunning** and **Preload Enabled**.
3. Give the app pool identity **write** access to `app\App_Data`. This is where the settings are saved.
4. Browse to the site and finish **Setup**. From another machine, enter the setup token from `App_Data\setup-token.txt`.
   - **Windows sign-in to SQL Server** uses the app pool identity.
   - **After a Configuration change** IIS starts the application again on the next request.

## Add the kit to another application

Use this to show the ZnodeUpgrade pages inside an existing ASP.NET Core application (.NET 8 or 10), with that application's sign-in and layout, instead of running `app\`.

| Item | What it is |
|---|---|
| `integration\packages\Znode.UpgradeKit.<version>.nupkg` | The kit as a NuGet package: pages, scripts, styles, APIs and jobs. |
| `integration\INTEGRATION.md` | The developer guide: registration, rights, settings, layout, path base, Hangfire. |
| `integration\KIT-README.md` | The kit's reference: every setting of the `ZnodeUpgradeKit` section, pages, permissions. |
| `integration\sample\EmbedInMyApp\` | A small .NET 8 application that adds the kit with three lines. It uses the package above through its `nuget.config`. |

1. Copy `integration\packages\*.nupkg` to your NuGet feed, or to a folder named in the application's `nuget.config`.
2. `dotnet add package Znode.UpgradeKit --version <version>`
3. In `Program.cs`:
   ```csharp
   builder.Services.AddZnodeUpgradeKit(builder.Configuration, o => o.AdminRole = "Administrator");
   // ... after UseAuthentication / UseAuthorization:
   app.MapRazorPages();
   app.MapZnodeUpgradeKit();
   ```
4. Set `ConnectionStrings:ZnodeUpgradeKit` (user-secrets, environment or key vault). The kit creates its `zup` schema on first start. Its pages are under `/ZnodeUpgrade`.

To load the scripts of `bundle\` into that application's kit database, run the import once against the same database:
`$env:ConnectionStrings__ZnodeUpgradeKit = "..."; dotnet app\Znode.UpgradeKit.Host.dll setup import --folder bundle`

Try the sample: `cd integration\sample\EmbedInMyApp`, set the connection string with `dotnet user-secrets set ConnectionStrings:ZnodeUpgradeKit "..."`, then `dotnet run`. It needs the .NET 8 SDK.

## Updating a setup folder

From the code repository, bring `app\`, `integration\` and the scripts of an existing folder up to date. `bundle\` and the settings in `app\App_Data` are kept, and no database is needed. Stop the application first.

```powershell
powershell -ExecutionPolicy Bypass -File modules\ZnodeUpgradeKit\setup\make-setup.ps1 -Out E:\ZnodeUpgradeKit-setup -Update
```

## Making a new setup folder (from the code repository)

```powershell
$env:ZUK_SOURCE = "<connection string of the VishAi or kit database>"
powershell -ExecutionPolicy Bypass -File modules\ZnodeUpgradeKit\setup\make-setup.ps1 -Out E:\ZnodeUpgradeKit-setup -SourceSchema rpt -Zip
```

The `-SourceSchema` value depends on where you export from:

| Source | `-SourceSchema` |
|---|---|
| VishAi database | `rpt` |
| Kit database | `zup` |

The export only reads from the source database.

## Command line

| Command | What it does |
|---|---|
| `dotnet app\Znode.UpgradeKit.Host.dll setup import --folder bundle [--no-projects] [--no-menus]` | Import a bundle |
| `dotnet app\Znode.UpgradeKit.Host.dll setup export --out <new folder>` | Export the current library, projects and menus |
| `dotnet app\Znode.UpgradeKit.Host.dll user add --name <n> --role Admin\|User [--perm znode.run,view.znode]` | Add a user |
| `dotnet app\Znode.UpgradeKit.Host.dll user reset-password --name <n>` | Set a new password |

Every command reads the database from `ConnectionStrings__ZnodeUpgradeKit`. A command that asks for a password also reads it from `ZUK_PASSWORD`, if set.
