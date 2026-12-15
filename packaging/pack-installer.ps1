# Builds the Velopack installer + update feed from the portable folder made by build-release.ps1.
#   powershell -ExecutionPolicy Bypass -File packaging\pack-installer.ps1 -Version 1.1.1 [-ReleaseNotes notes.md] [-OutRoot release]
# Output (in <OutRoot>\installer):
#   EnglishPlayer-Setup.exe, EnglishPlayerApp-<ver>-full.nupkg (+delta), releases.win.json, assets.win.json, RELEASES
# Requires the vpk tool: dotnet tool install -g vpk
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$ReleaseNotes = "",
    [string]$OutRoot = "",
    [switch]$KeepSetupName   # CI: keep vpk's Setup name so `vpk upload` finds it (the asset is renamed on GitHub afterwards)
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutRoot) { $OutRoot = Join-Path $root 'release' }
$dist = Join-Path $OutRoot 'EnglishPlayer'
$packDir = Join-Path $OutRoot '_vpk'
$outDir = Join-Path $OutRoot 'installer'
if (-not (Test-Path (Join-Path $dist 'EnglishPlayer.exe'))) { throw "Run build-release.ps1 first ($dist missing)" }

# The installed app must NOT carry a data\ folder (that switches the app to portable mode).
if (Test-Path $packDir) { Remove-Item $packDir -Recurse -Force }
New-Item -ItemType Directory -Force $packDir | Out-Null
Get-ChildItem $dist | Where-Object { $_.Name -ne 'data' } | Copy-Item -Destination $packDir -Recurse
New-Item -ItemType Directory -Force $outDir | Out-Null

# Display name, built from code points so this file stays ASCII (Windows PowerShell 5.1 reads BOM-less scripts as ANSI).
$title = -join ([char[]]@(0xC601, 0xC5B4, 0x20, 0xB4E3, 0xAE30, 0x20, 0xD50C, 0xB808, 0xC774, 0xC5B4))

$vpkArgs = @('pack', '--packId', 'EnglishPlayerApp', '--packVersion', $Version, '--packDir', $packDir,
    '--mainExe', 'EnglishPlayer.exe', '--packTitle', $title, '--packAuthors', 'uyan21',
    '--icon', (Join-Path $root 'app.ico'), '--noPortable', '--delta', 'none', '--outputDir', $outDir)
if ($ReleaseNotes -and (Test-Path $ReleaseNotes)) { $vpkArgs += @('--releaseNotes', $ReleaseNotes) }
& vpk @vpkArgs
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed" }

$setup = Get-ChildItem $outDir -Filter '*-Setup.exe' | Where-Object { $_.Name -ne 'EnglishPlayer-Setup.exe' } | Select-Object -First 1
if ($setup -and -not $KeepSetupName) { Move-Item $setup.FullName (Join-Path $outDir 'EnglishPlayer-Setup.exe') -Force }
Remove-Item $packDir -Recurse -Force
Get-ChildItem $outDir | ForEach-Object { "{0}  {1:N1} MB" -f $_.Name, ($_.Length / 1MB) }
