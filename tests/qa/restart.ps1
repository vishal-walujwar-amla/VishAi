# Stops the running console, builds it and starts it again with a known test administrator (QA only; the password is never saved anywhere).
param([switch]$NoBuild)
$ErrorActionPreference = 'Stop'
Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'ReportScheduler.exe' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep 2
$root = Split-Path (Split-Path $PSScriptRoot)
if (-not $NoBuild) {
    $out = dotnet build "$root\src\ReportScheduler" -c Debug --nologo -v q 2>&1
    $errs = $out | Select-String -Pattern ' error ' | Select-Object -First 8
    if ($errs) { $errs | ForEach-Object { $_.Line.Substring(0, [Math]::Min(300, $_.Line.Length)) }; throw 'build failed' }
}
Set-Location "$root\src\ReportScheduler"
$env:VISHAI_SUPPRESS_ALERT_EMAIL = '1'   # automated runs must never e-mail the real alert recipients
$env:Ai__BaseUrl = 'http://127.0.0.1:5199'; $env:Ai__ApiKey = 'qa-fake-key'   # QA talks to tests/qa/fake_anthropic.py, never to the real Anthropic API
$env:Site24x7__AccountsRoot = 'http://127.0.0.1:5198'; $env:Site24x7__ApiRoot = 'http://127.0.0.1:5198'   # QA talks to tests/qa/fake_zoho.py, never to Zoho
$env:ASPNETCORE_ENVIRONMENT = 'Development'; $env:Admin__Username = 'qaadmin'; $env:Admin__Password = 'QaAdmin-2026-pw1'
try {
    Start-Process -FilePath dotnet -ArgumentList 'run', '--no-build', '--no-launch-profile', '--urls', 'https://localhost:7180;http://localhost:5180' `
        -RedirectStandardOutput "$env:TEMP\vishai-out.log" -RedirectStandardError "$env:TEMP\vishai-err.log" -WindowStyle Hidden
} finally {
    # The app has its own copy now. REMOVE (never blank) the test settings from this shell: a leftover variable, even an empty one, overrides your saved
    # password the next time the app is started from here (that was the cause of 'Invalid username or password').
    foreach ($n in 'Admin__Username', 'Admin__Password', 'Ai__BaseUrl', 'Ai__ApiKey', 'VISHAI_SUPPRESS_ALERT_EMAIL', 'Site24x7__AccountsRoot', 'Site24x7__ApiRoot') { if (Test-Path "Env:$n") { Remove-Item "Env:$n" } }
}
for ($i = 0; $i -lt 40; $i++) { Start-Sleep 1; if ((curl.exe -sk -o NUL -w '%{http_code}' https://localhost:7180/healthz) -eq '200') { 'app is up'; exit 0 } }
throw 'app did not become healthy'
