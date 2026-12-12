# Builds dist\VRCStream\ (VRCStream.exe + tools\mediamtx.exe + tools\mediamtx.yml) and dist\VRCStream.zip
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

Write-Host '> Downloading MediaMTX'
$rel   = Invoke-RestMethod 'https://api.github.com/repos/bluenviron/mediamtx/releases/latest'
$asset = $rel.assets | Where-Object name -like '*windows_amd64.zip' | Select-Object -First 1
if (-not $asset) { throw 'MediaMTX windows_amd64 asset not found' }
$mtxZip = Join-Path $tmp 'mediamtx.zip'
Invoke-WebRequest $asset.browser_download_url -OutFile $mtxZip
Expand-Archive $mtxZip (Join-Path $tmp 'mediamtx') -Force
Copy-Item (Join-Path $tmp 'mediamtx\mediamtx.exe') $tools
Copy-Item (Join-Path $tmp 'mediamtx\LICENSE') (Join-Path $tools 'MEDIAMTX-LICENSE.txt') -ErrorAction SilentlyContinue
Copy-Item (Join-Path $root 'src\mediamtx.yml') $tools

Write-Host '> Smoke test: MediaMTX must start with our exact config and answer on its API'
# A MediaMTX release that renames or drops a config key refuses to start; catch that here, not on users' PCs.
$run = Join-Path $tmp 'run'
New-Item $run -ItemType Directory -Force | Out-Null
$mtx = Start-Process (Join-Path $tools 'mediamtx.exe') -ArgumentList "`"$(Join-Path $tools 'mediamtx.yml')`"" `
    -WorkingDirectory $run -WindowStyle Hidden -PassThru
$ok = $false
for ($i = 0; $i -lt 20 -and -not $ok; $i++) {
    Start-Sleep -Milliseconds 500
    try { $null = Invoke-RestMethod 'http://127.0.0.1:9997/v3/paths/list' -TimeoutSec 2; $ok = $true } catch { }
    if ($mtx.HasExited) { break }
}
if (-not $mtx.HasExited) { Stop-Process -Id $mtx.Id -Force; $mtx.WaitForExit(5000) | Out-Null }
if (-not $ok) {
    Get-Content (Join-Path $run 'mediamtx.log') -ErrorAction SilentlyContinue | Write-Host
    throw 'MediaMTX did not start with src\mediamtx.yml - see its log above'
}

Write-Host '> Zipping'
Compress-Archive $out (Join-Path $dist 'VRCStream.zip') -Force
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue   # cleanup only; never fail the build here
Write-Host "Done: $dist\VRCStream.zip  (MediaMTX $($rel.tag_name))"
