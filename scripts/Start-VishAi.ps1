<#
.SYNOPSIS  Starts (or restarts) the VishAi console cleanly on this PC.
.DESCRIPTION
  * Stops a running copy, builds (unless -NoBuild) and starts it again.
  * Removes leftover Admin__*, Ai__* and VISHAI_* environment variables from THIS shell first. A leftover variable, even an empty one, overrides the password
    saved in your user-secrets and is the usual reason for "Invalid username or password" after test runs.
  * Prints which login the app will use (never the password).
.EXAMPLE   powershell -File scripts\Start-VishAi.ps1
.EXAMPLE   powershell -File scripts\Start-VishAi.ps1 -NoBuild
#>
param([switch]$NoBuild, [string]$Urls = 'https://localhost:7180;http://localhost:5180')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$app = Join-Path $root 'src\ReportScheduler'

foreach ($n in 'Admin__Username', 'Admin__Password', 'Ai__BaseUrl', 'Ai__ApiKey', 'VISHAI_SUPPRESS_ALERT_EMAIL', 'Site24x7__AccountsRoot', 'Site24x7__ApiRoot', 'ConnectionStrings__SchedulerDb') {
    if (Test-Path "Env:$n") { Write-Host "Removing leftover setting $n from this shell (it would override your saved value)"; Remove-Item "Env:$n" }
}

Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'ReportScheduler.exe' } | ForEach-Object { Write-Host "Stopping the running app (pid $($_.ProcessId))"; Stop-Process -Id $_.ProcessId -Force }
Start-Sleep 2

if (-not $NoBuild) {
    Write-Host 'Building...'
    $out = dotnet build $app -c Debug --nologo -v q 2>&1
    $errs = $out | Select-String -Pattern ' error ' | Select-Object -First 8
    if ($errs) { $errs | ForEach-Object { $_.Line }; throw 'Build failed' }
}

Set-Location $app
$env:ASPNETCORE_ENVIRONMENT = 'Development'          # user-secrets (connection string, admin password) are only read in Development
$secrets = dotnet user-secrets list 2>$null
$u = ($secrets | Where-Object { $_ -match '^Admin:Username = ' }) -replace '^Admin:Username = ', ''
$hasPw = [bool]($secrets | Where-Object { $_ -match '^Admin:Password = ' })
Write-Host ("Sign-in: user name '{0}', password {1}" -f $(if ($u) { $u } else { 'admin' }), $(if ($hasPw) { 'is set in user-secrets' } else { 'NOT SET (run scripts\Reset-Login.ps1 -SetPassword)' }))

Start-Process -FilePath dotnet -ArgumentList 'run', '--no-build', '--no-launch-profile', '--urls', $Urls `
    -RedirectStandardOutput "$env:TEMP\vishai-out.log" -RedirectStandardError "$env:TEMP\vishai-err.log" -WindowStyle Hidden
for ($i = 0; $i -lt 60; $i++) {
    Start-Sleep 1
    if ((curl.exe -sk -o NUL -w '%{http_code}' https://localhost:7180/healthz) -eq '200') { Write-Host 'VishAi is up: https://localhost:7180'; exit 0 }
}
throw "The app did not become healthy. See $env:TEMP\vishai-err.log"
