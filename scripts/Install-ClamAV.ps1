<#
.SYNOPSIS  Installs a PORTABLE ClamAV (open-source antivirus engine) into tools\clamav and downloads its virus signatures. Nothing is installed system-wide.
.DESCRIPTION
  Why: Windows Defender is switched off on many company PCs (an EDR such as CrowdStrike replaces it), which leaves no scanner you can run on demand.
  ClamAV runs as a normal user, on demand, and is updated by `freshclam`. It complements (does not replace) your company's real-time protection.
  Download source: the official Cisco-Talos/clamav release on GitHub (over HTTPS). Signatures: database.clamav.net.
  Re-run any time to update the signatures. Add -Force to reinstall the program.
#>
param([switch]$Force, [string]$Version = '1.5.4')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$dir = Join-Path $root 'tools\clamav'
$exe = Join-Path $dir 'clamscan.exe'

if ($Force -or -not (Test-Path $exe)) {
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $zip = Join-Path $env:TEMP "clamav-$Version.win.x64.zip"
    $url = "https://github.com/Cisco-Talos/clamav/releases/download/clamav-$Version/clamav-$Version.win.x64.zip"
    if (-not (Test-Path $zip)) { Write-Host "Downloading ClamAV $Version (about 215 MB)..."; curl.exe -L --fail --silent --show-error -o $zip $url; if ($LASTEXITCODE -ne 0) { throw "Download failed ($url)" } }
    $tmp = Join-Path $env:TEMP "clamav-extract-$([guid]::NewGuid().ToString('N'))"
    Write-Host 'Unpacking...'
    Expand-Archive -Path $zip -DestinationPath $tmp -Force
    $inner = Get-ChildItem $tmp -Directory | Select-Object -First 1
    Copy-Item -Path (Join-Path $inner.FullName '*') -Destination $dir -Recurse -Force
    Remove-Item $tmp -Recurse -Force
}
if (-not (Test-Path $exe)) { throw "clamscan.exe not found in $dir" }

$db = Join-Path $dir 'database'; New-Item -ItemType Directory -Force -Path $db | Out-Null
$conf = Join-Path $dir 'freshclam.conf'
@"
DatabaseDirectory $db
DatabaseMirror database.clamav.net
Checks 1
"@ | Set-Content -Path $conf -Encoding ascii

Write-Host 'Updating virus signatures (first time: several hundred MB)...'
& (Join-Path $dir 'freshclam.exe') --config-file=$conf --datadir=$db
if ($LASTEXITCODE -ne 0) { throw 'freshclam failed. Check the internet access to database.clamav.net.' }
& $exe --version
Write-Host "ClamAV is ready: $dir" -ForegroundColor Green
