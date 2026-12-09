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

Write-Host '> Downloading FFmpeg (newest release branch, needs 8.1+ for gfxcapture)'
# A release branch (n8.1, n8.2...) only gets bug fixes; master builds have already broken our options once.
$ffRel = Invoke-RestMethod 'https://api.github.com/repos/BtbN/FFmpeg-Builds/releases/latest'
$ffAsset = $ffRel.assets | Where-Object name -match '^ffmpeg-n(\d+)\.(\d+)-latest-win64-gpl-\d+\.\d+\.zip$' |
    Sort-Object { [version]($_.name -replace '^ffmpeg-n(\d+\.\d+).*', '$1') } | Select-Object -Last 1
if (-not $ffAsset) { throw 'No FFmpeg release-branch build found on BtbN' }
Write-Host "  $($ffAsset.name)"
$ffZip = Join-Path $tmp 'ffmpeg.zip'
Invoke-WebRequest $ffAsset.browser_download_url -OutFile $ffZip
Expand-Archive $ffZip (Join-Path $tmp 'ffmpeg') -Force
$ffExe = Get-ChildItem (Join-Path $tmp 'ffmpeg') -Recurse -Filter ffmpeg.exe | Select-Object -First 1
if (-not $ffExe) { throw 'ffmpeg.exe not found in the FFmpeg zip' }
Copy-Item $ffExe.FullName $tools
Get-ChildItem (Join-Path $tmp 'ffmpeg') -Recurse -Filter LICENSE.txt | Select-Object -First 1 |
    ForEach-Object { Copy-Item $_.FullName (Join-Path $tools 'FFMPEG-LICENSE.txt') }

Write-Host '> Smoke test: the bundled FFmpeg must accept the options Streamer.cs uses'
$ff = Join-Path $tools 'ffmpeg.exe'
if (-not ((& $ff -hide_banner -h filter=gfxcapture) -match '^Filter gfxcapture')) { throw 'This FFmpeg has no gfxcapture filter' }
$raw = Join-Path $tmp 'silence.f32'
[IO.File]::WriteAllBytes($raw, (New-Object byte[] (48000 * 2 * 4)))   # 1 s of stereo float silence
$ts = '(RTCTIME-RTCSTART)/(TB*1000000)'
# Mirrors Streamer.Start (audio pipe input + Compatible chain + encoder options); testsrc2 stands in for gfxcapture.
& $ff -hide_banner -nostdin -loglevel error -f f32le -ar 48000 -ac 2 -i $raw `
    -filter_complex "testsrc2=s=1280x720:r=30,format=bgra,setpts=$ts,fps=30,scale=out_color_matrix=bt709:out_range=tv,format=nv12[v];[0:a]asetpts=$ts,aresample=async=1000:first_pts=0[a]" `
    -map '[v]' -map '[a]' -c:a aac -b:a 160k -ar 48000 -ac 2 `
    -c:v libx264 -preset veryfast -tune zerolatency -b:v 8M -maxrate 8M -bufsize 4000k -g 30 -bf 0 `
    -colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv -profile:v high -t 1 -max_interleave_delta 200000 -f null -
if ($LASTEXITCODE) { throw 'FFmpeg rejected the stream options - see the error above' }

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
