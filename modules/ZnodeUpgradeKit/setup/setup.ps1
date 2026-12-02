<#
.SYNOPSIS
  One-time setup of Znode UpgradeKit from a setup folder: database, first administrator, upgrade scripts, projects, Post Migration menus.

.DESCRIPTION
  Run from the setup folder (the one that holds app\, bundle\ and this script):
      powershell -ExecutionPolicy Bypass -File .\setup.ps1
  It asks for the SQL Server connection string of the kit's own database (an empty database is fine), then
    1. creates the kit's tables (schema zup) and imports bundle\ (upgrade script library in order, projects, Post Migration menus),
    2. creates the first administrator (asks for the password),
    3. optionally keeps the connection string for your Windows user so start.ps1 can use it.
  Running it again is safe: unchanged scripts are left alone, changed ones become a new revision, nothing is duplicated.
  The connection string is never written to a file by this script.

.PARAMETER Admin
  User name of the first administrator (default admin). Skipped when that user already exists.

.PARAMETER Remember
  Keep the connection string in the user environment variable ConnectionStrings__ZnodeUpgradeKit (only for your Windows user).
#>
param(
    [string]$Admin = "admin",
    [switch]$Remember,
    [switch]$SkipProjects,
    [switch]$SkipMenus
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dll = Join-Path $root "app\Znode.UpgradeKit.Host.dll"
$bundle = Join-Path $root "bundle"
if (-not (Test-Path $dll)) { throw "app\Znode.UpgradeKit.Host.dll not found next to this script." }
if (-not (Test-Path (Join-Path $bundle "manifest.json"))) { throw "bundle\manifest.json not found next to this script." }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw "The .NET runtime is not installed. Install the ASP.NET Core Runtime 10 (Hosting Bundle on IIS servers) from https://dotnet.microsoft.com/download/dotnet/10.0" }
if (-not ((& dotnet --list-runtimes) -match "Microsoft.AspNetCore.App 10\.")) { throw "ASP.NET Core Runtime 10 is missing. Install it from https://dotnet.microsoft.com/download/dotnet/10.0" }

$cs = $env:ConnectionStrings__ZnodeUpgradeKit
if ([string]::IsNullOrWhiteSpace($cs)) {
    Write-Host "Connection string of the kit's database, for example:"
    Write-Host "  Server=MYSQL01;Database=ZnodeUpgradeKit;Integrated Security=true;TrustServerCertificate=true"
    Write-Host "  Server=tcp:myserver.database.windows.net;Database=ZnodeUpgradeKit;User ID=kit;Password=...;Encrypt=True"
    $sec = Read-Host "Connection string (hidden)" -AsSecureString
    $cs = [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
}
if ([string]::IsNullOrWhiteSpace($cs)) { throw "No connection string." }
$env:ConnectionStrings__ZnodeUpgradeKit = $cs
$env:ASPNETCORE_ENVIRONMENT = "Production"

Push-Location (Join-Path $root "app")
try {
    Write-Host "`n[1/2] Creating tables and importing the setup bundle..." -ForegroundColor Cyan
    $importArgs = @($dll, "setup", "import", "--folder", $bundle, "--user", "setup")
    if ($SkipProjects) { $importArgs += "--no-projects" }
    if ($SkipMenus) { $importArgs += "--no-menus" }
    & dotnet @importArgs 2>&1 | Where-Object { $_ -notmatch '^(info|warn):|^\s{6}' } | ForEach-Object { Write-Host "  $_" }
    if ($LASTEXITCODE -ne 0) { throw "The import reported problems (see above)." }

    Write-Host "`n[2/2] First administrator '$Admin'..." -ForegroundColor Cyan
    & dotnet $dll user add --name $Admin --role Admin 2>&1 | Where-Object { $_ -notmatch '^(info|warn):|^\s{6}' } | ForEach-Object { Write-Host "  $_" }
}
finally { Pop-Location }

if ($Remember) {
    [Environment]::SetEnvironmentVariable("ConnectionStrings__ZnodeUpgradeKit", $cs, "User")
    Write-Host "`nThe connection string is kept for your Windows user (environment variable ConnectionStrings__ZnodeUpgradeKit)."
}
Write-Host "`nSetup finished. Start the application with:  powershell -ExecutionPolicy Bypass -File .\start.ps1" -ForegroundColor Green
