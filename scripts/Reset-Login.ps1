<#
.SYNOPSIS  Gets you back into the console when sign-in is refused. Safe to run any time; nothing here is permanent unless you pass -SetPassword.
.DESCRIPTION
  Does, in order:
   1. Removes leftover Admin__* / Ai__* environment variables from this shell (they override the saved password).
   2. -SetPassword: asks for a new administrator password (12+ characters) and saves it in your user-secrets.
   3. Clears the "too many failed attempts" lock of the running app, without a restart (only works from this PC).
   4. Tells you which user name to type and whether the app answers.
.EXAMPLE   powershell -File scripts\Reset-Login.ps1
.EXAMPLE   powershell -File scripts\Reset-Login.ps1 -SetPassword
#>
param([switch]$SetPassword, [string]$Base = 'https://localhost:7180')
$ErrorActionPreference = 'Stop'
$app = Join-Path (Split-Path $PSScriptRoot) 'src\ReportScheduler'

foreach ($n in 'Admin__Username', 'Admin__Password') {
    if (Test-Path "Env:$n") { Write-Host "Removed leftover $n from this shell." -ForegroundColor Yellow; Remove-Item "Env:$n" }
}

Push-Location $app
try {
    if ($SetPassword) {
        $a = Read-Host 'New administrator password (12+ characters)' -AsSecureString
        $b = Read-Host 'Repeat it' -AsSecureString
        $p1 = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($a))
        $p2 = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($b))
        if ($p1 -ne $p2) { throw 'The two passwords differ.' }
        if ($p1.Length -lt 12) { throw 'Use at least 12 characters.' }
        dotnet user-secrets set 'Admin:Password' $p1 | Out-Null
        Write-Host 'Saved. The running app picks it up on the next sign-in (no restart needed).' -ForegroundColor Green
    }
    $secrets = dotnet user-secrets list 2>$null
    $u = ($secrets | Where-Object { $_ -match '^Admin:Username = ' }) -replace '^Admin:Username = ', ''
    $hasPw = [bool]($secrets | Where-Object { $_ -match '^Admin:Password = ' })
} finally { Pop-Location }

Write-Host ("User name to type : {0}" -f $(if ($u) { $u } else { 'admin' }))
Write-Host ("Password          : {0}" -f $(if ($hasPw) { 'the one saved in user-secrets (use -SetPassword to change it)' } else { 'NONE SAVED. Run this script with -SetPassword' }))

$json = curl.exe -sk -X POST -H "X-VishAi-Request: 1" --max-time 8 "$Base/_local/unlock-login" 2>$null
if ($LASTEXITCODE -eq 0 -and $json -match '"cleared":(\d+)') {
    Write-Host ("Sign-in lock cleared ({0} entr{1})." -f $Matches[1], $(if ($Matches[1] -eq '1') { 'y' } else { 'ies' })) -ForegroundColor Green
} else {
    Write-Host "The app did not answer at $Base. Start it with: powershell -File scripts\Start-VishAi.ps1" -ForegroundColor Yellow
}
