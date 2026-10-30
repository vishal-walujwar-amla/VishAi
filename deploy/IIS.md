# Hosting VishAi on IIS (Windows Server)

The published, IIS-ready build is in **`publish\iis`** (also zipped as `publish\VishAi-iis.zip`). It is a framework-dependent ASP.NET Core 10 app using
**in-process hosting** with a ready `web.config`. Nothing secret is inside it.

## What the IIS server needs

| Requirement | Why |
|---|---|
| **.NET 10 Hosting Bundle** (download "Hosting Bundle" from <https://dotnet.microsoft.com/download/dotnet/10.0>, then run `iisreset`) | installs the .NET runtime **and** the ASP.NET Core Module IIS uses |
| IIS **Application Initialization** feature | starts the app after a reboot / recycle without waiting for a visitor, so scheduled jobs keep running |
| A free disk with room for the biggest database | direct BACPAC export and staging backups stage a temporary file (`Backup__TempPath`) |
| Outbound internet (443) | Azure Blob Storage, SendGrid/SMTP, Azure SQL, and `api.anthropic.com` for AI tuning |
| The server's **public IP allowed in the Azure SQL firewall** | the app connects to the scheduler database and to the databases you back up |

## Install (one command, elevated PowerShell on the server)

Copy `publish\iis` (or unzip `VishAi-iis.zip`) and `deploy\iis-setup.ps1` to the server, then:

```powershell
.\iis-setup.ps1 -SourcePath C:\drop\iis -HostName vishai.yourcompany.com -CertThumbprint <thumbprint-of-your-https-certificate> `
    -SchedulerDbConnectionString "Server=tcp:your-server.database.windows.net,1433;Database=hangfire;User ID=...;Password=...;Encrypt=True;" `
    -AdminPassword (Read-Host -AsSecureString "Admin password (12+ characters)")
```

Add `-DryRun` first to see every step without changing anything. The script is safe to re-run for upgrades: it puts `app_offline.htm` up, lets a running
backup record "Interrupted", copies the new files, and the job is re-queued automatically.

It creates an application pool with **No Managed Code, Start Mode AlwaysRunning, idle timeout 0, periodic recycling off**: scheduled reports and backups run
inside this process, so it must never be unloaded. Settings and secrets are stored as **application-pool environment variables**, not in `web.config`.

### Doing it by hand instead

1. Install the Hosting Bundle; create an app pool: **.NET CLR version = No Managed Code**, Start Mode = **AlwaysRunning**, Idle Time-out = **0**, Regular Time Interval = **0**.
2. Create a site pointing at the published folder; on the site enable **Preload Enabled**; add an HTTPS binding with your certificate.
3. Give `IIS AppPool\<pool name>` Read on the site folder and Modify on `logs\` and the temp folder.
4. Set these environment variables on the pool (IIS Manager → Configuration Editor → `system.applicationHost/applicationPools` → the pool → `environmentVariables`):
   `ConnectionStrings__SchedulerDb`, (`Admin__Username` / `Admin__Password` only when upgrading an old installation: they are moved into the database once; create the administrator of a new install with `dotnet ReportScheduler.dll admin provision`, see `sql/admin/README.md`), `Reporting__DefaultTimeZone`, `Backup__TempPath`.

## After it is running

1. Browse to the site, sign in, and open **Databases / Configure / Backups → Storage & access** to add connections, SMTP and the storage account.
2. On a phone: open the URL → *Add to Home screen*.
3. Health check for monitoring: `GET /healthz` (200 when the scheduler database is reachable).

## Good to know

* **Restarts.** Recycling the pool or deploying cancels a running backup; it is recorded as *Interrupted* (no failure email) and **restarted automatically from the beginning**.
  Keep periodic recycling off, and avoid deploying during a long backup.
* **HTTPS.** Terminate TLS in IIS (HTTPS binding). If you put a load balancer or reverse proxy in front instead, set the environment variable
  `Hosting__BehindProxy=true` so the real client address and HTTPS are taken from `X-Forwarded-*`. Leave it **off** when clients reach IIS directly, otherwise
  a client could forge those headers to dodge the sign-in lockout.
* **Time zones.** On Windows use ids like `India Standard Time`; the app also accepts IANA ids such as `Asia/Kolkata`.
* **Logs.** Set `stdoutLogEnabled="true"` in `web.config` temporarily to capture start-up errors into `logs\stdout*`. Switch it off afterwards.
* **Not tested on a real IIS.** This build was verified by running the published output under Kestrel in Production mode (health check, static files,
  sign-in protection, lockout), and the setup script was dry-run. It could not be run inside IIS on the machine used to prepare it (no Hosting Bundle / not elevated),
  so expect to check the first start on the server (`logs\stdout*`, Windows Event Viewer → Application).
