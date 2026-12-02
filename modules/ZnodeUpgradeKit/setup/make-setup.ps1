<#
.SYNOPSIS
  Builds a ready-to-run setup folder: the published application (app\), a bundle exported from an existing database (bundle\),
  setup.ps1, start.ps1 and README.md. Optionally zips it.

.EXAMPLE
  # from a VishAi application database (schema rpt); the connection string is read from the environment, never from a file
  $env:ZUK_SOURCE = "<connection string of the VishAi or kit database>"
  powershell -ExecutionPolicy Bypass -File modules\ZnodeUpgradeKit\setup\make-setup.ps1 -Out E:\ZnodeUpgradeKit-setup -SourceSchema rpt -Zip

.NOTES
  The export only reads. Hangfire is not started and no table is created in the source database.
  The bundle holds the Znode upgrade scripts and client post-migration scripts: share it only where those may go (never a public repository).
#>
param(
    [Parameter(Mandatory)] [string]$Out,
    [string]$SourceSchema = "rpt",
    [switch]$Zip
)
$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$kit = Split-Path -Parent $here
if ([string]::IsNullOrWhiteSpace($env:ZUK_SOURCE)) { throw "Set `$env:ZUK_SOURCE to the connection string of the database to export from." }
if ((Test-Path $Out) -and (Get-ChildItem $Out -Force | Select-Object -First 1)) { throw "$Out is not empty. Choose a new folder." }
New-Item -ItemType Directory -Force $Out | Out-Null

Write-Host "Publishing the application..." -ForegroundColor Cyan
& dotnet publish (Join-Path $kit "src\Znode.UpgradeKit.Host") -c Release -o (Join-Path $Out "app") --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }
Remove-Item (Join-Path $Out "app\appsettings.Development.json") -ErrorAction SilentlyContinue

Write-Host "Exporting the bundle (read only)..." -ForegroundColor Cyan
$saved = @{ cs = $env:ConnectionStrings__ZnodeUpgradeKit; schema = $env:ZnodeUpgradeKit__Schema; hf = $env:ZnodeUpgradeKit__Hangfire; env = $env:ASPNETCORE_ENVIRONMENT }
try {
    $env:ConnectionStrings__ZnodeUpgradeKit = $env:ZUK_SOURCE
    $env:ZnodeUpgradeKit__Schema = $SourceSchema
    $env:ZnodeUpgradeKit__Hangfire = "Host"
    $env:ASPNETCORE_ENVIRONMENT = "Production"
    Push-Location (Join-Path $Out "app")
    & dotnet (Join-Path $Out "app\Znode.UpgradeKit.Host.dll") setup export --out (Join-Path $Out "bundle") 2>&1 | Where-Object { $_ -notmatch '^(info|warn):|^\s{6}' }
    if ($LASTEXITCODE -ne 0) { throw "The export failed." }
}
finally {
    Pop-Location
    $env:ConnectionStrings__ZnodeUpgradeKit = $saved.cs; $env:ZnodeUpgradeKit__Schema = $saved.schema; $env:ZnodeUpgradeKit__Hangfire = $saved.hf; $env:ASPNETCORE_ENVIRONMENT = $saved.env
}

Copy-Item (Join-Path $here "setup.ps1"), (Join-Path $here "start.ps1"), (Join-Path $here "README.md") $Out
if ($Zip) {
    $zip = "$Out.zip"
    if (Test-Path $zip) { Remove-Item $zip }
    Compress-Archive -Path (Join-Path $Out "*") -DestinationPath $zip
    Write-Host "Zipped: $zip"
}
Write-Host "Setup folder ready: $Out" -ForegroundColor Green
