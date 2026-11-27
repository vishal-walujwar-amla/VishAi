# Full QA run: unit + LocalDB tests, then the browser suites against a freshly built app. Exits non-zero when anything fails.
#   powershell -File tests\qa\run_all.ps1            (add -SkipUnit to run only the browser suites)
param([switch]$SkipUnit)
$root = Split-Path (Split-Path $PSScriptRoot)
$failed = @()

if (-not $SkipUnit) {
    Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'ReportScheduler.exe' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
    Start-Sleep 2
    "== dotnet test (unit + LocalDB) =="
    dotnet test "$root\tests\ReportScheduler.Tests" --nologo -v q 2>&1 | Select-String -Pattern 'FAIL|Passed!|Failed!' | ForEach-Object { $_.Line }
    if ($LASTEXITCODE -ne 0) { $failed += 'dotnet test' }
}

"== starting the app =="
& "$PSScriptRoot\restart.ps1" -NoBuild:$(-not $SkipUnit -eq $false)
if ($LASTEXITCODE -ne 0 -and $null -ne $LASTEXITCODE) { $failed += 'app start' }

foreach ($s in 'qa_sanity', 'qa_security', 'qa_smoke', 'qa_users', 'qa_agent', 'qa_connections', 'qa_alerts', 'qa_alert_drawer', 'qa_sage', 'qa_site24x7', 'qa_toolkit', 'qa_toolkit_library', 'qa_investigate', 'qa_progress', 'qa_quality_dupes', 'qa_dock', 'qa_responsive', 'qa_vishai', 'qa_mobile', 'qa_modules') {
    "== $s =="
    for ($try = 1; $try -le 2; $try++) {        # one retry: the browser suites talk to real servers and can hit a slow answer
        python "$PSScriptRoot\$s.py" 2>&1 | Select-String -Pattern 'FAIL|passed|Traceback|Error' | ForEach-Object { $_.Line }
        if ($LASTEXITCODE -eq 0) { break }
        if ($try -eq 2) { $failed += $s } else { 'retrying once…' }
    }
}
if ($failed.Count) { "FAILED: " + ($failed -join ', '); exit 1 } else { 'ALL GREEN'; exit 0 }
