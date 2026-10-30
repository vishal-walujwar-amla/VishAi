<#
.SYNOPSIS
  Deploys VishAi (the report scheduler + database backup console) to Azure App Service (Linux, .NET 10) so it is reachable from any browser or phone.

.DESCRIPTION
  Creates: resource group, Linux App Service plan, web app (HTTPS only, Always On, health check at /healthz), then publishes and zip-deploys the app.
  Re-running with the same -AppName updates the existing app (settings + code); it never deletes anything.

  Always On matters: without it Azure unloads an idle app and scheduled jobs would not fire. Always On needs the Basic (B1) plan or higher.

.EXAMPLE
  # See exactly what would run, without creating anything:
  ./deploy/deploy-azure.ps1 -AppName vishai-ops -ResourceGroup rg-vishai -Location centralus -DryRun

.EXAMPLE
  ./deploy/deploy-azure.ps1 -AppName vishai-ops -ResourceGroup rg-vishai -Location centralus `
      -SchedulerDbConnectionString $env:SCHEDULER_DB -AdminPassword (Read-Host -AsSecureString "Admin password")
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $AppName,                      # becomes https://<AppName>.azurewebsites.net (must be globally unique)
    [Parameter(Mandatory)] [string] $ResourceGroup,
    [Parameter(Mandatory)] [string] $Location,                     # e.g. centralus, eastus, southindia
    [string] $Sku = 'B1',                                          # B1 = cheapest plan that supports Always On. Use S1+ for a bigger temp disk.
    [string] $SchedulerDbConnectionString,                         # Azure SQL database that holds the scheduler's own tables (see deploy/README.md)
    [string] $AdminUser = 'admin',
    [securestring] $AdminPassword,                                 # the console login. Use 12+ characters: this site is on the public internet.
    [string] $DefaultTimeZone = 'India Standard Time',
    [string] $TempPath = '/home/vishai-tmp',                       # where large .bacpac files are staged; the plan's persistent storage quota applies
    [switch] $DryRun                                               # print the plan, change nothing
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src/ReportScheduler/ReportScheduler.csproj'
$planName = "plan-$AppName"

function Invoke-Az {
    param([string[]] $Arguments, [string[]] $Secret = @())
    $shown = ($Arguments | ForEach-Object {
        $a = $_
        foreach ($s in $Secret) { if ($s) { $a = $a.Replace($s, '********') } }
        if ($a -match '\s') { "`"$a`"" } else { $a }
    }) -join ' '
    Write-Host "az $shown" -ForegroundColor Cyan
    if ($DryRun) { return }
    & az @Arguments
    if ($LASTEXITCODE -ne 0) { throw "az $($Arguments[0]) $($Arguments[1]) failed (exit $LASTEXITCODE)" }
}

if (-not $DryRun) {
    if (-not (Get-Command az -ErrorAction SilentlyContinue)) { throw 'Azure CLI (az) is not installed. https://aka.ms/installazurecli' }
    $acct = az account show --query name -o tsv 2>$null
    if (-not $acct) { throw 'Not signed in. Run: az login' }
    Write-Host "Subscription: $acct" -ForegroundColor Yellow
    if (-not $SchedulerDbConnectionString) { throw "-SchedulerDbConnectionString is required (the Azure SQL database for the scheduler's own tables)." }
    if (-not $AdminPassword) { throw '-AdminPassword is required.' }
}
$adminPlain = if ($AdminPassword) { [System.Net.NetworkCredential]::new('', $AdminPassword).Password } else { '<admin-password>' }
if (-not $DryRun -and $adminPlain.Length -lt 12) { throw 'Use an admin password of at least 12 characters: the site is reachable from the internet.' }
$dbConn = if ($SchedulerDbConnectionString) { $SchedulerDbConnectionString } else { '<scheduler-db-connection-string>' }

Write-Host "`n== 1/5 Resource group, plan and web app ==" -ForegroundColor Green
Invoke-Az @('group', 'create', '--name', $ResourceGroup, '--location', $Location, '-o', 'none')
Invoke-Az @('appservice', 'plan', 'create', '--name', $planName, '--resource-group', $ResourceGroup, '--location', $Location, '--is-linux', '--sku', $Sku, '-o', 'none')
Invoke-Az @('webapp', 'create', '--name', $AppName, '--resource-group', $ResourceGroup, '--plan', $planName, '--runtime', 'DOTNETCORE:10.0', '-o', 'none')

Write-Host "`n== 2/5 Hardening and always-on ==" -ForegroundColor Green
Invoke-Az @('webapp', 'update', '--name', $AppName, '--resource-group', $ResourceGroup, '--https-only', 'true', '-o', 'none')
Invoke-Az @('webapp', 'config', 'set', '--name', $AppName, '--resource-group', $ResourceGroup,
            '--always-on', 'true', '--http20-enabled', 'true', '--min-tls-version', '1.2', '--ftps-state', 'Disabled', '-o', 'none')
$healthFile = Join-Path ([IO.Path]::GetTempPath()) 'vishai-health.json'
if (-not $DryRun) { Set-Content -LiteralPath $healthFile -Value '{"healthCheckPath": "/healthz"}' -Encoding ascii }
Invoke-Az @('webapp', 'config', 'set', '--name', $AppName, '--resource-group', $ResourceGroup, '--generic-configurations', "@$healthFile", '-o', 'none')

Write-Host "`n== 3/5 Settings (secrets are stored as App Service settings, never in the code) ==" -ForegroundColor Green
Invoke-Az -Arguments @('webapp', 'config', 'connection-string', 'set', '--name', $AppName, '--resource-group', $ResourceGroup,
                       '--connection-string-type', 'SQLAzure', '--settings', "SchedulerDb=$dbConn", '-o', 'none') -Secret @($SchedulerDbConnectionString)
Invoke-Az -Arguments @('webapp', 'config', 'appsettings', 'set', '--name', $AppName, '--resource-group', $ResourceGroup, '--settings',
                       'ASPNETCORE_ENVIRONMENT=Production', 'Hosting__BehindProxy=true', "Admin__Username=$AdminUser", "Admin__Password=$adminPlain",
                       "Reporting__DefaultTimeZone=$DefaultTimeZone", "Backup__TempPath=$TempPath", 'SCM_DO_BUILD_DURING_DEPLOYMENT=false', '-o', 'none') -Secret @($adminPlain)

Write-Host "`n== 4/5 Build and publish ==" -ForegroundColor Green
$out = Join-Path ([IO.Path]::GetTempPath()) "vishai-publish-$AppName"
$zip = "$out.zip"
Write-Host "dotnet publish $project -c Release -o $out" -ForegroundColor Cyan
if (-not $DryRun) {
    if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
    dotnet publish $project -c Release -o $out --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip
}

Write-Host "`n== 5/5 Deploy ==" -ForegroundColor Green
Invoke-Az @('webapp', 'deploy', '--name', $AppName, '--resource-group', $ResourceGroup, '--src-path', $zip, '--type', 'zip', '-o', 'none')

Write-Host "`nOutbound IP addresses (add these to the Azure SQL firewall of the scheduler database AND of every database you back up):" -ForegroundColor Yellow
Invoke-Az @('webapp', 'show', '--name', $AppName, '--resource-group', $ResourceGroup, '--query', 'possibleOutboundIpAddresses', '-o', 'tsv')

Write-Host "`nDone. Open: https://$AppName.azurewebsites.net   (health: /healthz)" -ForegroundColor Green
if ($DryRun) { Write-Host '(dry run: nothing was created)' -ForegroundColor Yellow }


