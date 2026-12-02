<#
.SYNOPSIS
  Starts Znode UpgradeKit from the setup folder and opens it in the browser. Nothing to configure first.

.DESCRIPTION
  powershell -ExecutionPolicy Bypass -File .\start.ps1 [-Port 7290]
  The first start opens the Setup page: it finds the SQL Server on this machine, creates the database and the administrator and loads
  the upgrade scripts in bundle\. Later starts open the application directly (settings are kept in app\App_Data, passwords encrypted).
  HTTPS on localhost uses the ASP.NET Core development certificate; on a machine with the .NET SDK create it once with
  "dotnet dev-certs https --trust". For a server, use IIS or a reverse proxy with a real certificate (see README.md).
#>
param([int]$Port = 7290)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$app = Join-Path $root "app"
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue) -or -not ((& dotnet --list-runtimes) -match "Microsoft.AspNetCore.App 10\.")) {
    throw "ASP.NET Core Runtime 10 is missing. Install it from https://dotnet.microsoft.com/download/dotnet/10.0"
}
$env:ASPNETCORE_ENVIRONMENT = "Production"
$url = "https://localhost:$Port"
Write-Host "Znode UpgradeKit on $url  (Ctrl+C stops it)" -ForegroundColor Green
Start-Job -ScriptBlock { param($u) Start-Sleep 6; Start-Process "$u/ZnodeUpgrade" } -ArgumentList $url | Out-Null
Push-Location $app
try { & dotnet (Join-Path $app "Znode.UpgradeKit.Host.dll") --urls $url }
finally { Pop-Location }
