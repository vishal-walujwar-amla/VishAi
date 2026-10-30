<#
.SYNOPSIS
  Refreshes the "Last verification" block of IMPLEMENTATION_STATUS.md (build + tests) and checks that no handoff file contains a secret.
.DESCRIPTION
  Run it at the end of a session or milestone. It writes only between the HANDOFF:VERIFY markers, so the hand-written parts of the file are never overwritten.
  -SkipTests       build only
  -Filter <expr>   a dotnet test filter (default: the whole suite)
#>
param([switch]$SkipTests, [string]$Filter = "")
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$files = 'PROJECT_CONTEXT.md', 'IMPLEMENTATION_STATUS.md', 'NEXT_STEPS.md'

# 1. no secrets in the handoff files
$patterns = @(
    '(?i)password\s*=\s*[^;\s<]{3,}', '(?i)pwd\s*=\s*[^;\s<]{3,}', '(?i)user id\s*=\s*[^;\s<]+;.*password', '(?i)AccountKey\s*=', '(?i)SharedAccessSignature', '(?i)[?&]sig=[A-Za-z0-9%]{10,}',
    'sk-ant-[A-Za-z0-9_\-]{10,}', 'SG\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}', '(?i)bearer\s+[A-Za-z0-9\-_\.]{20,}', '(?i)client_secret\s*[:=]'
)
$bad = @()
foreach ($f in $files) {
    if (-not (Test-Path $f)) { Write-Warning "$f is missing"; continue }
    $text = Get-Content $f -Raw
    foreach ($p in $patterns) { if ($text -match $p) { $bad += "$f matches /$p/" } }
}
if ($bad.Count -gt 0) { $bad | ForEach-Object { Write-Error $_ -ErrorAction Continue }; throw "A handoff file looks like it contains a secret. Remove it before continuing." }

# 2. build and tests (the running dev app locks bin: stop it first)
Get-NetTCPConnection -LocalPort 7180 -State Listen -ErrorAction SilentlyContinue | ForEach-Object { Stop-Process -Id $_.OwningProcess -Force -ErrorAction SilentlyContinue }
$build = (dotnet build src/ReportScheduler -v q 2>&1 | Select-String -Pattern 'Build succeeded|error' | Select-Object -First 3 | ForEach-Object { $_.Line.Trim() }) -join ' | '
$tests = 'not run'
if (-not $SkipTests) {
    $args2 = @('test', 'tests/ReportScheduler.Tests')
    if ($Filter) { $args2 += @('--filter', $Filter) }
    $tests = (& dotnet @args2 2>&1 | Select-String -Pattern 'Passed!|Failed!' | Select-Object -Last 1 | ForEach-Object { $_.Line.Trim() })
    if (-not $tests) { $tests = 'no summary line (see the console output)' }
}

# 3. write the verification block
$stamp = Get-Date -Format 'yyyy-MM-dd HH:mm'
$changed = Get-ChildItem src, tests, scripts, docs -Recurse -File -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -notmatch '\\(bin|obj|publish)\\' } | Sort-Object LastWriteTime -Descending | Select-Object -First 12 |
    ForEach-Object { '  - ' + $_.FullName.Substring($root.Length + 1) + ' (' + $_.LastWriteTime.ToString('yyyy-MM-dd HH:mm') + ')' }
$block = @("<!-- HANDOFF:VERIFY:BEGIN -->", "- $stamp build: $build", "- $stamp tests$(if ($Filter) { " ($Filter)" }): $tests", "- Most recently changed files:") + $changed + "<!-- HANDOFF:VERIFY:END -->"
$status = Get-Content 'IMPLEMENTATION_STATUS.md' -Raw
$pattern = '(?s)<!-- HANDOFF:VERIFY:BEGIN -->.*?<!-- HANDOFF:VERIFY:END -->'
if ($status -match $pattern) { $status = [regex]::Replace($status, $pattern, ($block -join "`n")) } else { $status = $status.TrimEnd() + "`n`n## Last verification`n" + ($block -join "`n") + "`n" }
Set-Content 'IMPLEMENTATION_STATUS.md' $status -Encoding utf8 -NoNewline
Write-Host "IMPLEMENTATION_STATUS.md updated: $build / $tests"
