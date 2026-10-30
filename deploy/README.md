# Putting VishAi online

The app is a normal ASP.NET Core 10 web app. Backups and reports run **on the server** (Hangfire), so closing your browser or phone never stops
them. They only stop if the machine hosting the app is switched off, which is why you host it on an always-on service.

## Option A: Azure App Service (recommended, one command)

```powershell
az login
./deploy/deploy-azure.ps1 -AppName vishai-ops -ResourceGroup rg-vishai -Location centralus -DryRun      # preview, creates nothing
./deploy/deploy-azure.ps1 -AppName vishai-ops -ResourceGroup rg-vishai -Location centralus `
    -SchedulerDbConnectionString "<azure sql connection string>" `
    -AdminPassword (Read-Host -AsSecureString "Admin password (12+ characters)")
```

It creates a Linux **B1** plan (about the cheapest plan that supports **Always On**), a web app with HTTPS-only, TLS 1.2, HTTP/2, Always On, a
`/healthz` health check, and stores all secrets as App Service settings. Then open `https://<AppName>.azurewebsites.net` on any device.

After the first deploy:

1. **Firewalls.** The script prints the app's outbound IP addresses. Add them to the Azure SQL firewall of the scheduler database **and of every
   database you back up** (direct BACPAC export connects from the app).
2. **Scheduler database.** Create an empty Azure SQL database for the app's own tables (the app creates them on first start). It is *not* one of the
   databases you back up.
3. **Sign in**, then add the SMTP settings (Configure), the storage account (Backups → Storage & access) and your connections (Databases).
4. **Phone:** open the URL, then *Add to Home screen* (Chrome/Edge) or *Share → Add to Home Screen* (Safari). It then opens like an app.

### Disk space for large backups

Direct BACPAC export and the staging `.bak` flow stage a temporary file about the size of the database. `Backup__TempPath` (default
`/home/vishai-tmp` on App Service) lives on the plan's persistent storage, which is limited (about 10 GB on B1, 50 GB on S1). For databases
larger than that, use a bigger plan, mount an Azure Files share and point `Backup__TempPath` at it, or run the container (Option B) on a VM / Container
Apps with a volume. The *Azure export API* backup type needs no local disk (Azure writes straight to your storage), at the price of needing the
service principal.

### What happens if the app restarts during a backup

* Closing the browser or phone: nothing happens, the backup continues.
* A deployment or restart: the running backup is recorded as **Interrupted** (not Failed, no failure email) and Hangfire **restarts it automatically**
  from the beginning. A crash or kill is detected the same way after a few minutes. An export cannot resume part-way, so a restart costs the time already spent.
* Keep **Always On** enabled, otherwise Azure unloads an idle app and scheduled jobs don't fire.

## Option A2: Windows Server with IIS

An IIS-ready build lives in `publish\iis` (zipped as `publish\VishAi-iis.zip`) with a one-command server setup: see **[IIS.md](IIS.md)**.

## Option B: Container (Container Apps, a VM, anywhere with Docker)

```bash
docker build -t vishai .
docker run -d --restart unless-stopped -p 8080:8080 -v vishai-tmp:/data/tmp \
  -e ConnectionStrings__SchedulerDb="<azure sql connection string>" \
  -e Admin__Username=admin -e Admin__Password="<12+ characters>" \
  -e Reporting__DefaultTimeZone="India Standard Time" vishai
```

Put it behind HTTPS (the platform's ingress, Caddy, nginx...). On Azure Container Apps set **min replicas = 1**. The app trusts `X-Forwarded-*` headers.
The Dockerfile has not been built on the machine used to prepare this repository, so build it once and check `/healthz` before relying on it.

## Security checklist (the site is on the public internet)

* Use a long, unique **Admin password**; the app logs a warning at start-up if it is shorter than 12 characters. Failed sign-ins are rate-limited
  (5 wrong passwords → 10-minute lockout per client address).
* Everything except the landing page, sign-in page and `/healthz` requires sign-in, including the Hangfire dashboard and all `/api/*` calls.
  The sign-in cookie is `Secure`, `HttpOnly` and `SameSite=Lax`; HSTS and basic security headers are sent.
* For company-wide use, put **Microsoft Entra ID** in front (App Service Authentication / "Easy Auth") instead of a shared password.
* Secrets (storage keys, SMTP password, connection strings) are encrypted in the scheduler database with ASP.NET Data Protection. Back that database up,
  and restrict who can read it.
* Download links in emails are read-only, expire (default 72 h) and point at your own storage account.

## Settings reference

| App Service setting | Meaning |
|---|---|
| `ConnectionStrings:SchedulerDb` (type *SQLAzure*) | the scheduler's own Azure SQL database |
| `Admin__Username`, `Admin__Password` | upgrade only: moved once into the database on startup, then remove them. New installs: `dotnet ReportScheduler.dll admin provision` (see `sql/admin/README.md`) |
| `Reporting__DefaultTimeZone` | e.g. `India Standard Time` or `Asia/Kolkata` |
| `Backup__TempPath` | folder for temporary `.bacpac` files |
| `Backup__ProbeDatabaseSize` | `false` to skip reading the database size (no time estimate) |
| `Backup__ArmEndpoint`, `Backup__LoginEndpoint` | only for sovereign clouds (Azure China / US Gov) |
| `Monitor__Enabled`, `Monitor__PollSeconds` | server monitoring on/off and its polling interval (default 30 s) |
| `Ai__ApiKey` | Anthropic API key for AI tuning (a secret: use an App Service setting / pool variable, not a file) |

The **Monitoring** tab connects out from this app to every monitored server, so the host's public IP must be allowed in each Azure SQL firewall and the app needs outbound HTTPS (443) to `api.anthropic.com` for AI tuning.

