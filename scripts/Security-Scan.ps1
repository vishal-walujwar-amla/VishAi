<#
.SYNOPSIS  One command for the whole security check: dependencies, package signatures, secrets in code, tamper check of the deployed folder, malware scan, and a live attack simulation.
.DESCRIPTION
  1. Vulnerable NuGet packages (direct + transitive), all projects
  2. NuGet package signatures (supply-chain: every package must be signed by its author / nuget.org)
  3. Secrets accidentally written into the source (keys, passwords, connection strings)
  4. Integrity of the deployed folder: SHA-256 of every file against a saved baseline (-SaveBaseline records it after a deliberate deployment)
  5. Malware scan (scripts\Scan-Malware.ps1)
  6. Live attack simulation against the running app (tests\qa\qa_security.py): headers, cookies, anonymous access, CSRF, XSS, SQL injection, path traversal, open redirect, brute force
  A markdown report is written to reports\security-<date>.md. Exit code 1 if anything needs attention.
.EXAMPLE   powershell -File scripts\Security-Scan.ps1
.EXAMPLE   powershell -File scripts\Security-Scan.ps1 -SaveBaseline      (after you deploy a new version on purpose)
#>
param([switch]$SaveBaseline, [string]$DeployFolder = 'E:\VishAi-IIS\site', [switch]$SkipLive)
$ErrorActionPreference = 'Continue'
$root = Split-Path $PSScriptRoot
New-Item -ItemType Directory -Force -Path "$root\reports" | Out-Null
$report = "$root\reports\security-$(Get-Date -Format 'yyyyMMdd-HHmm').md"
$lines = New-Object System.Collections.Generic.List[string]; $problems = 0
function Section($t) { $lines.Add(""); $lines.Add("## $t"); Write-Host "`n== $t" -ForegroundColor Cyan }
function Pass($t) { $lines.Add("- PASS: $t"); Write-Host "  PASS $t" -ForegroundColor Green }
function Attn($t) { $script:problems++; $lines.Add("- **ATTENTION:** $t"); Write-Host "  !!   $t" -ForegroundColor Red }
function Note($t) { $lines.Add("- $t"); Write-Host "  $t" }
$lines.Add("# VishAi security report"); $lines.Add("Generated $(Get-Date -Format 'yyyy-MM-dd HH:mm') on $env:COMPUTERNAME")

# ---------------------------------------------------------------- 1 packages
Section '1. Vulnerable NuGet packages'
$projects = Get-ChildItem "$root\src", "$root\tests" -Filter *.csproj -Recurse | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' }
foreach ($p in $projects) {
    $o = dotnet list $p.FullName package --vulnerable --include-transitive 2>&1 | Out-String
    if ($o -match 'has no vulnerable packages') { Pass "$($p.BaseName): no known vulnerabilities" }
    elseif ($o -match 'following vulnerable packages') { Attn "$($p.BaseName): vulnerable packages found"; ($o -split "`n" | Where-Object { $_ -match '>' }) | ForEach-Object { $lines.Add("    $($_.Trim())") } }
    else { Note "$($p.BaseName): could not check (no access to nuget.org?)" }
}

# ---------------------------------------------------------------- 2 signatures
Section '2. NuGet package signatures'
$assets = Get-Content "$root\src\ReportScheduler\obj\project.assets.json" -Raw -ErrorAction SilentlyContinue | ConvertFrom-Json
if ($assets) {
    $cache = Join-Path $env:USERPROFILE '.nuget\packages'
    $pk = $assets.libraries.PSObject.Properties | Where-Object { $_.Value.type -eq 'package' } | ForEach-Object { $id, $ver = $_.Name -split '/'; Join-Path $cache "$($id.ToLower())\$ver\$($id.ToLower()).$ver.nupkg" } | Where-Object { Test-Path $_ }
    $fail = @()
    foreach ($batch in ($pk | ForEach-Object -Begin { $i = 0 } -Process { [pscustomobject]@{ g = [math]::Floor($i++ / 25); f = $_ } } | Group-Object g)) {
        $files = $batch.Group.f
        $o = dotnet nuget verify @files 2>&1 | Out-String
        foreach ($f in $files) { $n = Split-Path $f -Leaf; if ($o -notmatch [regex]::Escape($n) ) { continue } }
        $fail += ($o -split "`n" | Where-Object { $_ -match 'error|NU3\d\d\d' } | ForEach-Object { $_.Trim() })
    }
    if ($fail.Count -eq 0) { Pass "$($pk.Count) packages verified (signed, signature intact)" } else { Attn "$($fail.Count) signature problem(s): $($fail | Select-Object -First 5 -Unique | Out-String)" }
} else { Note 'project.assets.json not found: build the project first' }

# ---------------------------------------------------------------- 3 secrets
Section '3. Secrets written into the source'
$rx = @(
    @('Azure storage key', 'AccountKey=[A-Za-z0-9+/=]{40,}'), @('SAS token', 'sig=[A-Za-z0-9%+/=]{30,}&?'), @('Anthropic key', 'sk-ant-[A-Za-z0-9_\-]{20,}'), @('Private key', '-----BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY-----'),
    @('Connection string password', '(?i)(Password|Pwd)\s*=\s*(?!CHANGE_ME|<|\{|\$|"\s*\+|;|\*|x{3}|\.\.\.|your|password|secret|\*\*)[^;"'' <]{6,}'), @('Bearer token', '(?i)Bearer\s+[A-Za-z0-9\-_\.]{30,}'), @('Slack/GitHub token', '(xox[baprs]-[A-Za-z0-9-]{10,}|ghp_[A-Za-z0-9]{30,})'))
$hits = @()
Get-ChildItem $root -Recurse -File -ErrorAction SilentlyContinue | Where-Object { $_.FullName -notmatch '\\(bin|obj|publish|tools|\.git|node_modules|reports|__pycache__|\.vs)\\' -and $_.Extension -in '.cs', '.cshtml', '.json', '.config', '.ps1', '.md', '.js', '.py', '.sql', '.yml', '.yaml', '.txt', '.xml', '.env' } | ForEach-Object {
    $t = Get-Content $_.FullName -Raw -ErrorAction SilentlyContinue; if (-not $t) { return }
    $isTest = $_.FullName -match '[\\/]tests[\\/]'
    foreach ($r in $rx) {
        if ($r[0] -eq 'Connection string password' -and ($isTest -or $_.Extension -in '.cs', '.py', '.js', '.cshtml')) { continue }   # code that BUILDS connection strings is not a stored secret; real values live in config files
        if ($isTest -and $r[0] -ne 'Private key' -and $r[0] -ne 'Azure storage key') { continue }                                      # test fixtures use fake keys on purpose
        if ($t -match $r[1]) { $hits += "$($r[0]) in $($_.FullName.Substring($root.Length + 1))" }
    }
}
$hits = $hits | Where-Object { $_ -notmatch 'qa_common\.py|restart\.ps1|README\.md|run_all' }   # the documented QA test login is not a secret
if ($hits) { Attn "possible secrets: $($hits.Count)"; $hits | Select-Object -First 15 | ForEach-Object { $lines.Add("    $_") } } else { Pass 'no keys, tokens, private keys or passwords found in source files' }

# ---------------------------------------------------------------- 4 integrity
Section "4. Integrity of the deployed folder ($DeployFolder)"
if (Test-Path $DeployFolder) {
    $baseFile = "$root\reports\integrity-baseline.json"
    $now = @{}; Get-ChildItem $DeployFolder -Recurse -File -ErrorAction SilentlyContinue | Where-Object { $_.FullName -notmatch '\\(logs|temp)\\' -and $_.Name -ne 'web.config' } | ForEach-Object { $now[$_.FullName.Substring($DeployFolder.Length + 1)] = (Get-FileHash $_.FullName -Algorithm SHA256).Hash }
    if ($SaveBaseline -or -not (Test-Path $baseFile)) { $now | ConvertTo-Json | Set-Content $baseFile -Encoding utf8; Note "baseline saved: $($now.Count) files ($baseFile). web.config is excluded because it holds your settings." }
    else {
        $base = Get-Content $baseFile -Raw | ConvertFrom-Json -AsHashtable
        $changed = $now.Keys | Where-Object { $base.ContainsKey($_) -and $base[$_] -ne $now[$_] }; $added = $now.Keys | Where-Object { -not $base.ContainsKey($_) }; $gone = $base.Keys | Where-Object { -not $now.ContainsKey($_) }
        if (-not ($changed -or $added -or $gone)) { Pass "all $($now.Count) files match the baseline" }
        else { Attn "the deployed folder differs from the baseline: $(@($changed).Count) changed, $(@($added).Count) added, $(@($gone).Count) removed (if you deployed a new version on purpose, run with -SaveBaseline)"; @($changed | Select-Object -First 8) + @($added | Select-Object -First 8) | ForEach-Object { $lines.Add("    $_") } }
    }
} else { Note "folder not found: $DeployFolder" }

# ---------------------------------------------------------------- 5 malware
Section '5. Malware scan'
$out = & "$PSScriptRoot\Scan-Malware.ps1" -Quiet 2>&1 | Out-String; $code = $LASTEXITCODE
$lines.Add('```'); $out.Trim().Split("`n") | ForEach-Object { $lines.Add($_.TrimEnd()) }; $lines.Add('```')
if ($code -eq 0) { Pass 'no malware found' } elseif ($code -eq 2) { Note 'no antivirus engine on this PC: only the built-in checks ran. Run scripts\Install-ClamAV.ps1 for a real on-demand scan.' } else { Attn 'the malware scan reported findings' }

# ---------------------------------------------------------------- 6 live
Section '6. Live attack simulation'
if ($SkipLive) { Note 'skipped' }
elseif ((curl.exe -sk -o NUL -w '%{http_code}' https://localhost:7180/healthz) -eq '200') {
    Write-Host '  (needs a sign-in: it uses the QA administrator, so run scripts\..\tests\qa\restart.ps1 first if the app was started normally)' -ForegroundColor DarkGray
    $o = python "$root\tests\qa\qa_security.py" 2>&1 | Out-String
    $lines.Add('```'); $o.Trim().Split("`n") | Select-Object -Last 70 | ForEach-Object { $lines.Add($_.TrimEnd()) }; $lines.Add('```')
    if ($o -match ' 0 failed') { Pass 'live attack simulation: nothing got through' } else { Attn 'the live attack simulation found problems (see the report)' }
} else { Note 'the app is not running: start it to run the live checks' }

$lines | Set-Content $report -Encoding utf8
Write-Host "`nReport: $report" -ForegroundColor Cyan
if ($problems) { Write-Host "$problems item(s) need attention." -ForegroundColor Red; exit 1 } else { Write-Host 'All checks passed.' -ForegroundColor Green; exit 0 }
