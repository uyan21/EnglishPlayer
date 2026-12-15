# Builds the portable release folder and zip.
#   powershell -ExecutionPolicy Bypass -File packaging\build-release.ps1 [-FfmpegDir <dir with ffmpeg.exe>] [-YtDlp <path to yt-dlp.exe>]
# Without -FfmpegDir / -YtDlp the tools are downloaded (ffmpeg essentials from gyan.dev, yt-dlp from its GitHub release).
param(
    [string]$FfmpegDir = "",
    [string]$YtDlp = "",
    [string]$OutRoot = "",
    [string]$Version = ""   # optional override of the csproj <Version> (used for local update tests)
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutRoot) { $OutRoot = Join-Path $root 'release' }
$dist = Join-Path $OutRoot 'EnglishPlayer'
$zip = Join-Path $OutRoot 'EnglishPlayer-portable.zip'
$dl = Join-Path $OutRoot '_downloads'

if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item -ItemType Directory -Force $dist, (Join-Path $dist 'tools'), (Join-Path $dist 'data'), $dl | Out-Null

# 1) self-contained single-file exe
dotnet publish (Join-Path $root 'EnglishPlayer.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None -o (Join-Path $OutRoot '_publish') --nologo @(if ($Version) { "-p:Version=$Version" })
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
Copy-Item (Join-Path $OutRoot '_publish\EnglishPlayer.exe') $dist

# 2) ffmpeg
if (-not $FfmpegDir) {
    $ffzip = Join-Path $dl 'ffmpeg.zip'
    if (-not (Test-Path $ffzip)) { Invoke-WebRequest 'https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip' -OutFile $ffzip }
    $ffx = Join-Path $dl 'ffmpeg'
    if (-not (Test-Path $ffx)) { Expand-Archive $ffzip $ffx }
    $FfmpegDir = (Get-ChildItem $ffx -Recurse -Filter ffmpeg.exe | Select-Object -First 1).DirectoryName
}
Copy-Item (Join-Path $FfmpegDir 'ffmpeg.exe') (Join-Path $dist 'tools')
$ffLicense = Get-ChildItem (Split-Path -Parent $FfmpegDir) -Filter 'LICENSE*' -File -ErrorAction SilentlyContinue | Select-Object -First 1
if ($ffLicense) { Copy-Item $ffLicense.FullName (Join-Path $dist 'tools\ffmpeg-LICENSE.txt') }
else { Set-Content (Join-Path $dist 'tools\ffmpeg-LICENSE.txt') "ffmpeg is licensed under the GNU GPL v3 (this build). Source and license: https://ffmpeg.org/legal.html  Build: https://www.gyan.dev/ffmpeg/builds/" -Encoding utf8 }

# 3) yt-dlp (official standalone exe)
if (-not $YtDlp) {
    $YtDlp = Join-Path $dl 'yt-dlp.exe'
    if (-not (Test-Path $YtDlp)) { Invoke-WebRequest 'https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe' -OutFile $YtDlp }
}
Copy-Item $YtDlp (Join-Path $dist 'tools\yt-dlp.exe')
Set-Content (Join-Path $dist 'tools\yt-dlp-LICENSE.txt') "yt-dlp is released into the public domain (The Unlicense). https://github.com/yt-dlp/yt-dlp" -Encoding utf8

# 4) docs, icon, license
Copy-Item (Join-Path $root 'app.ico') $dist
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $dist 'LICENSE.txt')
Get-ChildItem $PSScriptRoot -Filter '*.txt' | Copy-Item -Destination $dist   # the Korean usage guide (no non-ASCII literal: PS 5.1 reads BOM-less scripts as ANSI)

# 5) zip
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path $dist -DestinationPath $zip -CompressionLevel Optimal
Remove-Item (Join-Path $OutRoot '_publish') -Recurse -Force
"{0}  {1:N1} MB" -f $zip, ((Get-Item $zip).Length / 1MB)
