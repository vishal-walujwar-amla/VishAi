<#
.SYNOPSIS
  Creates / updates the IIS site for VishAi on a Windows server and copies the published files into it.
  Run in an ELEVATED PowerShell on the IIS server. Safe to re-run (it updates; it never deletes your data).

.DESCRIPTION
  What it does
    1. Checks the .NET 10 ASP.NET Core Hosting Bundle is installed (needed by IIS; the script cannot install it for you).
    2. Enables IIS + the Application Initialization feature (so the app starts without waiting for a visitor).
    3. Copies the published files (using app_offline.htm so a running copy shuts down cleanly first).
    4. Creates an application pool: No Managed Code, AlwaysRunning, never idles out, no scheduled recycling.
       These matter: scheduled reports and backups run inside this process, so it must not be unloaded or recycled.
    5. Creates the site, binding(s) and a warm-up request to /healthz.
    6. Grants the pool identity the folder permissions it needs and stores settings/secrets as pool environment variables.

.EXAMPLE
  # Preview only (needs no admin rights, changes nothing):
  .\iis-setup.ps1 -SourcePath .\publish\iis -DryRun

.EXAMPLE
  .\iis-setup.ps1 -SourcePath .\publish\iis -HostName vishai.contoso.com -CertThumbprint 1A2B... `
      -SchedulerDbConnectionString "Server=tcp:...;Database=hangfire;User ID=...;Password=...;Encrypt=True;" `
      -AdminPassword (Read-Host -AsSecureString "Admin password (12+ chars)")
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $SourcePath,                    # the folder produced by dotnet publish (contains ReportScheduler.dll + web.config)
    [string] $SiteName = 'VishAi',
    [string] $PhysicalPath = 'C:\inetpub\vishai',
    [string] $HostName = '',                                        # e.g. vishai.contoso.com ('' = any host name)
    [int]    $HttpPort = 80,
    [string] $CertThumbprint = '',                                  # when set, also creates an https binding on 443 using this certificate (LocalMachine\My)
    [string] $SchedulerDbConnectionString,
    [string] $AdminUser = 'admin',
    [securestring] $AdminPassword,
    [string] $DefaultTimeZone = 'India Standard Time',
    [string] $TempPath = 'C:\vishai-temp',                          # large .bacpac files are staged here: put it on a disk with room for the biggest database
    [switch] $DryRun
)

$ErrorActionPreference = 'Stop'
$poolName = $SiteName
$poolIdentity = "IIS AppPool\$poolName"

function Step($text) { Write-Host "`n== $text ==" -ForegroundColor Green }
function Do-It([string] $what, [scriptblock] $action) {
    Write-Host "  $what" -ForegroundColor Cyan
    if (-not $DryRun) { & $action }
}

if (-not $DryRun) {
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $admin) { throw 'Run this script in an elevated (Administrator) PowerShell.' }
    if (-not (Test-Path -LiteralPath (Join-Path $SourcePath 'ReportScheduler.dll'))) { throw "No ReportScheduler.dll in '$SourcePath'. Point -SourcePath at the published folder." }
    if (-not $SchedulerDbConnectionString) { throw "-SchedulerDbConnectionString is required (the scheduler's own Azure SQL / SQL Server database)." }
    if (-not $AdminPassword) { throw '-AdminPassword is required.' }
}
$adminPlain = if ($AdminPassword) { [System.Net.NetworkCredential]::new('', $AdminPassword).Password } else { '<admin-password>' }
if (-not $DryRun -and $adminPlain.Length -lt 12) { throw 'Use an admin password of at least 12 characters if the site is reachable from outside your network.' }
$dbConn = if ($SchedulerDbConnectionString) { $SchedulerDbConnectionString } else { '<scheduler-db-connection-string>' }

Step '1/6  Prerequisites'
$ancm = Join-Path $env:ProgramFiles 'IIS\Asp.Net Core Module\V2\aspnetcorev2.dll'
if (-not $DryRun -and -not (Test-Path -LiteralPath $ancm)) {
    throw ".NET 10 Hosting Bundle not found. Install it from https://dotnet.microsoft.com/download/dotnet/10.0 ('Hosting Bundle'), run 'iisreset', then re-run this script."
}
Write-Host "  ASP.NET Core Module: $(if (Test-Path -LiteralPath $ancm) { 'installed' } else { 'NOT installed (required)' })"
# The module is shared by every .NET version, so also require the .NET 10 shared runtime the app targets.
$aspRuntime = Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.AspNetCore.App'
$has10 = (Test-Path -LiteralPath $aspRuntime) -and (Get-ChildItem -LiteralPath $aspRuntime -Directory -Filter '10.*' -ErrorAction SilentlyContinue)
if (-not $DryRun -and -not $has10) {
    throw "ASP.NET Core 10 runtime not found under '$aspRuntime'. Install the .NET 10 Hosting Bundle, run 'iisreset', then re-run this script."
}
Write-Host "  ASP.NET Core 10 runtime: $(if ($has10) { 'installed' } else { 'NOT installed (required)' })"

Step '2/6  IIS features'
$features = 'IIS-WebServerRole', 'IIS-WebServer', 'IIS-ManagementConsole', 'IIS-ApplicationInit', 'IIS-StaticContent', 'IIS-DefaultDocument', 'IIS-HttpErrors', 'IIS-RequestFiltering', 'IIS-HttpCompressionStatic'
Do-It "Enable: $($features -join ', ')" {
    foreach ($f in $features) {
        $s = Get-WindowsOptionalFeature -Online -FeatureName $f -ErrorAction SilentlyContinue
        if ($s -and $s.State -ne 'Enabled') { Enable-WindowsOptionalFeature -Online -FeatureName $f -All -NoRestart | Out-Null }
    }
}

Step '3/6  Copy the published files'
Do-It "Copy '$SourcePath' -> '$PhysicalPath' (app_offline.htm while copying)" {
    New-Item -ItemType Directory -Force -Path $PhysicalPath | Out-Null
    $offline = Join-Path $PhysicalPath 'app_offline.htm'
    if (Test-Path -LiteralPath (Join-Path $PhysicalPath 'ReportScheduler.dll')) {
        Set-Content -LiteralPath $offline -Value '<html><body><h3>Updating...</h3>Back in a minute.</body></html>'
        Start-Sleep -Seconds 8           # lets a running backup record "Interrupted" and Hangfire re-queue it
    }
    robocopy $SourcePath $PhysicalPath /E /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed (exit $LASTEXITCODE)" }
    if (Test-Path -LiteralPath $offline) { Remove-Item -LiteralPath $offline -Force }
    New-Item -ItemType Directory -Force -Path (Join-Path $PhysicalPath 'logs') | Out-Null
}
Do-It "Create temp folder '$TempPath'" { New-Item -ItemType Directory -Force -Path $TempPath | Out-Null }

Step '4/6  Application pool (always running, never recycled)'
Do-It "Pool '$poolName': No Managed Code, AlwaysRunning, idle timeout 0, periodic recycle off, shutdown limit 90 s" {
    Import-Module WebAdministration
    if (-not (Test-Path "IIS:\AppPools\$poolName")) { New-WebAppPool -Name $poolName | Out-Null }
    Set-ItemProperty "IIS:\AppPools\$poolName" -Name managedRuntimeVersion -Value ''
    Set-ItemProperty "IIS:\AppPools\$poolName" -Name startMode -Value 'AlwaysRunning'
    Set-ItemProperty "IIS:\AppPools\$poolName" -Name processModel.idleTimeout -Value ([TimeSpan]::Zero)
    Set-ItemProperty "IIS:\AppPools\$poolName" -Name processModel.shutdownTimeLimit -Value ([TimeSpan]::FromSeconds(90))
    Set-ItemProperty "IIS:\AppPools\$poolName" -Name recycling.periodicRestart.time -Value ([TimeSpan]::Zero)
}

Step '5/6  Site and bindings'
Do-It "Site '$SiteName' -> $PhysicalPath  (http :$HttpPort$(if ($HostName) { ", host $HostName" }))$(if ($CertThumbprint) { ' + https :443' })" {
    Import-Module WebAdministration
    if (-not (Test-Path "IIS:\Sites\$SiteName")) {
        New-Website -Name $SiteName -PhysicalPath $PhysicalPath -ApplicationPool $poolName -Port $HttpPort -HostHeader $HostName | Out-Null
    } else {
        Set-ItemProperty "IIS:\Sites\$SiteName" -Name physicalPath -Value $PhysicalPath
        Set-ItemProperty "IIS:\Sites\$SiteName" -Name applicationPool -Value $poolName
    }
    Set-ItemProperty "IIS:\Sites\$SiteName" -Name applicationDefaults.preloadEnabled -Value $true
    if ($CertThumbprint -and -not (Get-WebBinding -Name $SiteName -Protocol https -ErrorAction SilentlyContinue)) {
        New-WebBinding -Name $SiteName -Protocol https -Port 443 -HostHeader $HostName -SslFlags $(if ($HostName) { 1 } else { 0 }) | Out-Null
        (Get-WebBinding -Name $SiteName -Protocol https).AddSslCertificate($CertThumbprint, 'My')
    }
    # warm-up request after every start / recycle so scheduled jobs resume without a visitor
    & "$env:windir\System32\inetsrv\appcmd.exe" set config $SiteName -section:system.webServer/applicationInitialization /doAppInitialization:true /+"[initializationPage='/healthz']" /commit:apphost | Out-Null
}

Step '6/6  Permissions and settings'
Do-It "Grant ${poolIdentity}: read on the site folder, modify on logs and temp" {
    icacls $PhysicalPath /grant "${poolIdentity}:(OI)(CI)RX" /T /C | Out-Null
    icacls (Join-Path $PhysicalPath 'logs') /grant "${poolIdentity}:(OI)(CI)M" /T /C | Out-Null
    icacls $TempPath /grant "${poolIdentity}:(OI)(CI)M" /T /C | Out-Null
}
$settings = [ordered]@{
    'ASPNETCORE_ENVIRONMENT'        = 'Production'
    'ConnectionStrings__SchedulerDb' = $dbConn
    'Admin__Username'               = $AdminUser
    'Admin__Password'               = $adminPlain
    'Reporting__DefaultTimeZone'    = $DefaultTimeZone
    'Backup__TempPath'              = $TempPath
}
Do-It "Store settings as application-pool environment variables (secrets are not written into web.config): $($settings.Keys -join ', ')" {
    $appcmd = "$env:windir\System32\inetsrv\appcmd.exe"
    foreach ($k in $settings.Keys) {
        & $appcmd set config -section:system.applicationHost/applicationPools "/-[name='$poolName'].environmentVariables.[name='$k']" /commit:apphost 2>$null | Out-Null
        & $appcmd set config -section:system.applicationHost/applicationPools "/+[name='$poolName'].environmentVariables.[name='$k',value='$($settings[$k])']" /commit:apphost | Out-Null
    }
    & $appcmd recycle apppool $poolName | Out-Null
}

$scheme = if ($CertThumbprint) { 'https' } else { 'http' }
$hostPart = if ($HostName) { $HostName } else { 'localhost' }
Write-Host "`nDone. Open $scheme`://$hostPart/   (health check: /healthz)" -ForegroundColor Green
Write-Host 'Remember: allow THIS server''s public IP in the Azure SQL firewall of the scheduler database and of every database you back up.' -ForegroundColor Yellow
if ($DryRun) { Write-Host '(dry run: nothing was changed)' -ForegroundColor Yellow }
