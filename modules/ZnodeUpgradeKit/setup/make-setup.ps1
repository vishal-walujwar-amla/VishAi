<#
.SYNOPSIS
  Builds a ready-to-run setup folder: the published application (app\), a bundle exported from an existing database (bundle\),
  the package and guide to add the kit to another application (integration\), setup.ps1, start.ps1 and README.md. Optionally zips it.

.EXAMPLE
  # new folder, from a VishAi application database (schema rpt); the connection string is read from the environment, never from a file
  $env:ZUK_SOURCE = "<connection string of the VishAi or kit database>"
  powershell -ExecutionPolicy Bypass -File modules\ZnodeUpgradeKit\setup\make-setup.ps1 -Out E:\ZnodeUpgradeKit-setup -SourceSchema rpt -Zip

.EXAMPLE
  # existing folder: bring app\, integration\ and the scripts up to date with this code. bundle\ and app\App_Data (settings) are kept;
  # no database is needed
  powershell -ExecutionPolicy Bypass -File modules\ZnodeUpgradeKit\setup\make-setup.ps1 -Out E:\ZnodeUpgradeKit-setup -Update

.NOTES
  The export only reads. Hangfire is not started and no table is created in the source database.
  The bundle holds the Znode upgrade scripts and client post-migration scripts: share it only where those may go (never a public repository).
  Stop the application of the folder before -Update (its files are replaced).
#>
param(
    [Parameter(Mandatory)] [string]$Out,
    [string]$SourceSchema = "rpt",
    [switch]$Update,
    [switch]$Zip
)
$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$kit = Split-Path -Parent $here

if ($Update) {
    # a setup folder: its application, its bundle or its saved settings (an update interrupted earlier may have left app\ incomplete; this one repairs it)
    if (-not ((Test-Path (Join-Path $Out "app\Znode.UpgradeKit.Host.dll")) -or (Test-Path (Join-Path $Out "bundle\manifest.json")) -or (Test-Path (Join-Path $Out "app\App_Data")))) { throw "$Out is not a setup folder (no app\ or bundle\ found)." }
    New-Item -ItemType Directory -Force (Join-Path $Out "app") | Out-Null
    if (Get-Process Znode.UpgradeKit.Host -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$((Resolve-Path $Out).Path)*" }) { throw "The application of $Out is running. Stop it first." }
}
else {
    if ([string]::IsNullOrWhiteSpace($env:ZUK_SOURCE)) { throw "Set `$env:ZUK_SOURCE to the connection string of the database to export from." }
    if ((Test-Path $Out) -and (Get-ChildItem $Out -Force | Select-Object -First 1)) { throw "$Out is not empty. Choose a new folder, or use -Update." }
    New-Item -ItemType Directory -Force $Out | Out-Null
}

# ---- app\: the standalone application
Write-Host "Publishing the application..." -ForegroundColor Cyan
$pub = Join-Path ([IO.Path]::GetTempPath()) ("zuk-pub-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
& dotnet publish (Join-Path $kit "src\Znode.UpgradeKit.Host") -c Release -o $pub --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }
Remove-Item (Join-Path $pub "appsettings.Development.json") -ErrorAction SilentlyContinue
$app = Join-Path $Out "app"
if ($Update) {
    # Make app\ equal to the new build, except the saved settings (App_Data) and an appsettings.json changed on this installation.
    # robocopy /MIR copies in one pass and retries a file another program holds for a moment (antivirus scanning a new DLL),
    # where Copy-Item stopped half way and left app\ incomplete.
    $keepSettings = (Test-Path "$app\appsettings.json") -and ((Get-Content "$app\appsettings.json" -Raw) -replace '\s', '') -ne ((Get-Content "$pub\appsettings.json" -Raw) -replace '\s', '')
    $rc = @($pub, $app, "/MIR", "/XD", (Join-Path $app "App_Data"), "/R:10", "/W:2", "/NFL", "/NDL", "/NJH", "/NJS", "/NP")
    if ($keepSettings) { $rc += @("/XF", "appsettings.json") }
    & robocopy @rc | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying the new application into $app failed (robocopy exit $LASTEXITCODE). Run -Update again; App_Data was not touched." }
    if ($keepSettings) { Write-Host "  app\appsettings.json was changed on this installation: kept." }
}
else { Copy-Item $pub $app -Recurse }
Remove-Item $pub -Recurse -Force

# ---- integration\: NuGet package, guide and a sample that uses the package, to add the kit to another application
Write-Host "Packing the kit for other applications..." -ForegroundColor Cyan
$int = Join-Path $Out "integration"
if (Test-Path $int) { Remove-Item $int -Recurse -Force }
New-Item -ItemType Directory -Force "$int\packages" | Out-Null
& dotnet pack (Join-Path $kit "src\Znode.UpgradeKit") -c Release -o "$int\packages" --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet pack failed." }
$pkg = Get-ChildItem "$int\packages\Znode.UpgradeKit.*.nupkg" | Where-Object { $_.Name -notlike "*.snupkg" } | Select-Object -First 1
$ver = $pkg.BaseName.Substring("Znode.UpgradeKit.".Length)
# the guide links to the sample and to the kit's settings reference: point them at their places in this folder
Copy-Item (Join-Path $kit "README.md") "$int\KIT-README.md"
(Get-Content (Join-Path $kit "INTEGRATION.md") -Raw) -replace '\]\(samples/EmbedInMyApp\)', '](sample/EmbedInMyApp)' -replace '\]\(README\.md#', '](KIT-README.md#' | Set-Content "$int\INTEGRATION.md" -Encoding UTF8
$sample = "$int\sample\EmbedInMyApp"
New-Item -ItemType Directory -Force $sample | Out-Null
Get-ChildItem (Join-Path $kit "samples\EmbedInMyApp") -Force | Where-Object { $_.Name -notin "bin", "obj" } | Copy-Item -Destination $sample -Recurse
# the sample references the package (not the source project) and finds it in ..\..\packages
$csproj = "$sample\EmbedInMyApp.csproj"
(Get-Content $csproj -Raw) -replace '<ProjectReference Include="[^"]*Znode\.UpgradeKit\.csproj" />', "<PackageReference Include=`"Znode.UpgradeKit`" Version=`"$ver`" />" | Set-Content $csproj -Encoding UTF8
@"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="znode-upgradekit-local" value="..\..\packages" />
  </packageSources>
</configuration>
"@ | Set-Content "$sample\nuget.config" -Encoding UTF8
Write-Host "  integration\packages\$($pkg.Name)"

# ---- bundle\: scripts, projects and menus exported from the source database (a new folder only)
if (-not $Update) {
    Write-Host "Exporting the bundle (read only)..." -ForegroundColor Cyan
    $saved = @{ cs = $env:ConnectionStrings__ZnodeUpgradeKit; schema = $env:ZnodeUpgradeKit__Schema; hf = $env:ZnodeUpgradeKit__Hangfire; env = $env:ASPNETCORE_ENVIRONMENT }
    try {
        $env:ConnectionStrings__ZnodeUpgradeKit = $env:ZUK_SOURCE
        $env:ZnodeUpgradeKit__Schema = $SourceSchema
        $env:ZnodeUpgradeKit__Hangfire = "Host"
        $env:ASPNETCORE_ENVIRONMENT = "Production"
        Push-Location $app
        & dotnet (Join-Path $app "Znode.UpgradeKit.Host.dll") setup export --out (Join-Path $Out "bundle") 2>&1 | Where-Object { $_ -notmatch '^(info|warn):|^\s{6}' }
        if ($LASTEXITCODE -ne 0) { throw "The export failed." }
    }
    finally {
        Pop-Location
        $env:ConnectionStrings__ZnodeUpgradeKit = $saved.cs; $env:ZnodeUpgradeKit__Schema = $saved.schema; $env:ZnodeUpgradeKit__Hangfire = $saved.hf; $env:ASPNETCORE_ENVIRONMENT = $saved.env
    }
}

Copy-Item (Join-Path $here "setup.ps1"), (Join-Path $here "start.ps1"), (Join-Path $here "README.md") $Out -Force
if ($Zip) {
    # not $zip: PowerShell names ignore case, so it would be the -Zip switch itself
    $zipPath = "$((Resolve-Path $Out).Path.TrimEnd('\')).zip"
    $tmpZip = "$zipPath.new.zip"
    if (Test-Path $tmpZip) { Remove-Item $tmpZip }
    Compress-Archive -Path (Join-Path $Out "*") -DestinationPath $tmpZip
    Move-Item $tmpZip $zipPath -Force   # the previous zip is replaced only once the new one is complete
    Write-Host "Zipped: $zipPath"
}
Write-Host "Setup folder ready: $Out (kit $ver)" -ForegroundColor Green
