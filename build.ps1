# Builds dist\VRCStream\ (VRCStream.exe + tools\ffmpeg.exe + tools\mediamtx.exe) and dist\VRCStream.zip
# Needs the .NET 8 SDK:  winget install Microsoft.DotNet.SDK.8
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # Invoke-WebRequest is very slow with the progress bar on

$root  = $PSScriptRoot
$dist  = Join-Path $root 'dist'
$out   = Join-Path $dist 'VRCStream'
$tools = Join-Path $out 'tools'
$tmp   = Join-Path ([IO.Path]::GetTempPath()) 'vrcstream-build'

Remove-Item $dist, $tmp -Recurse -Force -ErrorAction SilentlyContinue
New-Item $tools, $tmp -ItemType Directory -Force | Out-Null

Write-Host '> Building app'
dotnet publish (Join-Path $root 'src\VRCStream.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -o $out
if ($LASTEXITCODE) { throw 'dotnet publish failed' }

Write-Host '> Downloading FFmpeg (needs 8.1+ for gfxcapture)'
# shortcut: tracks BtbN master builds; pin a release zip here if a master build ever breaks
$ffZip = Join-Path $tmp 'ffmpeg.zip'
Invoke-WebRequest 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip' -OutFile $ffZip
Expand-Archive $ffZip (Join-Path $tmp 'ffmpeg') -Force
$ffExe = Get-ChildItem (Join-Path $tmp 'ffmpeg') -Recurse -Filter ffmpeg.exe | Select-Object -First 1
if (-not $ffExe) { throw 'ffmpeg.exe not found in the FFmpeg zip' }
Copy-Item $ffExe.FullName $tools
Get-ChildItem (Join-Path $tmp 'ffmpeg') -Recurse -Filter LICENSE.txt | Select-Object -First 1 |
    ForEach-Object { Copy-Item $_.FullName (Join-Path $tools 'FFMPEG-LICENSE.txt') }

Write-Host '> Downloading MediaMTX'
$rel   = Invoke-RestMethod 'https://api.github.com/repos/bluenviron/mediamtx/releases/latest'
$asset = $rel.assets | Where-Object name -like '*windows_amd64.zip' | Select-Object -First 1
if (-not $asset) { throw 'MediaMTX windows_amd64 asset not found' }
$mtxZip = Join-Path $tmp 'mediamtx.zip'
Invoke-WebRequest $asset.browser_download_url -OutFile $mtxZip
Expand-Archive $mtxZip (Join-Path $tmp 'mediamtx') -Force
Copy-Item (Join-Path $tmp 'mediamtx\mediamtx.exe') $tools
Copy-Item (Join-Path $tmp 'mediamtx\LICENSE') (Join-Path $tools 'MEDIAMTX-LICENSE.txt') -ErrorAction SilentlyContinue

Write-Host '> Zipping'
Compress-Archive $out (Join-Path $dist 'VRCStream.zip') -Force
Remove-Item $tmp -Recurse -Force
Write-Host "Done: $dist\VRCStream.zip  (FFmpeg $((& (Join-Path $tools 'ffmpeg.exe') -version | Select-Object -First 1)), MediaMTX $($rel.tag_name))"
