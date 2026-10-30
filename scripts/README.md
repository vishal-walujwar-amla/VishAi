# Scripts

| Script | When you need it |
|---|---|
| `Start-VishAi.ps1` | Start or restart the console on this PC the right way (cleans leftover settings from the shell, builds, starts, shows which login applies). |
| `Reset-Login.ps1` | "Invalid username or password" or "too many attempts". Clears the lock at once; `-SetPassword` saves a new administrator password (no restart needed). |
| `Security-Scan.ps1` | The whole security check in one go: vulnerable packages, package signatures, secrets in code, tamper check of `E:\VishAi-IIS\site`, malware scan, live attack simulation. Report in `reports\`. |
| `Scan-Malware.ps1` | Only the malware part. Uses ClamAV if installed, Defender if it is running, plus built-in checks for scripts, web shells and broken signatures in web folders. |
| `Install-ClamAV.ps1` | One-time: portable ClamAV + signatures into `tools\clamav` (needs the internet; nothing is installed system-wide). |

After you deploy a new version on purpose: `Security-Scan.ps1 -SaveBaseline` records the new known-good state of the deployed folder.

## Why sign-in broke after test runs
A setting left in the PowerShell window (`Admin__Username`, `Admin__Password`, `Ai__BaseUrl`, `Ai__ApiKey`), **even an empty one**, overrides what is saved in user-secrets.
`Start-VishAi.ps1` and the QA scripts now remove them. If it ever happens again run `Reset-Login.ps1`, then `Start-VishAi.ps1`.
