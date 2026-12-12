# Builds VRC Stream for one platform:
#   win-x64   -> dist\VRCStream\ + dist\VRCStream.zip
#   linux-x64 -> dist/VRCStream/  + dist/VRCStream-linux-x64.tar.gz
# Needs the .NET 8 SDK (winget install Microsoft.DotNet.SDK.8) and PowerShell 7 on Linux.
param([ValidateSet('win-x64', 'linux-x64')][string]$Rid = 'win-x64')
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # Invoke-WebRequest is very slow with the progress bar on

$win   = $Rid -eq 'win-x64'
$root  = $PSScriptRoot
$dist  = Join-Path $root 'dist'
$out   = Join-Path $dist 'VRCStream'
$tools = Join-Path $out 'tools'
$tmp   = Join-Path ([IO.Path]::GetTempPath()) 'vrcstream-build'
$mtxExe = Join-Path $tools ($(if ($win) { 'mediamtx.exe' } else { 'mediamtx' }))

Remove-Item $dist, $tmp -Recurse -Force -ErrorAction SilentlyContinue
New-Item $tools, $tmp -ItemType Directory -Force | Out-Null

Write-Host "> Building app ($Rid)"
dotnet publish (Join-Path $root 'src/VRCStream.csproj') -c Release -r $Rid --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -o $out
if ($LASTEXITCODE) { throw 'dotnet publish failed' }

Write-Host '> Downloading MediaMTX'
$rel   = Invoke-RestMethod 'https://api.github.com/repos/bluenviron/mediamtx/releases/latest'
$asset = $rel.assets | Where-Object name -like $(if ($win) { '*windows_amd64.zip' } else { '*linux_amd64.tar.gz' }) | Select-Object -First 1
if (-not $asset) { throw "MediaMTX asset for $Rid not found" }
$mtxArchive = Join-Path $tmp $asset.name
$mtxDir = Join-Path $tmp 'mediamtx'
New-Item $mtxDir -ItemType Directory -Force | Out-Null
Invoke-WebRequest $asset.browser_download_url -OutFile $mtxArchive
if ($win) { Expand-Archive $mtxArchive $mtxDir -Force } else { tar -xzf $mtxArchive -C $mtxDir; if ($LASTEXITCODE) { throw 'tar failed' } }
Copy-Item (Join-Path $mtxDir (Split-Path $mtxExe -Leaf)) $tools
Copy-Item (Join-Path $mtxDir 'LICENSE') (Join-Path $tools 'MEDIAMTX-LICENSE.txt') -ErrorAction SilentlyContinue
Copy-Item (Join-Path $root 'src/mediamtx.yml') $tools
if (-not $win) { chmod +x $mtxExe (Join-Path $out 'VRCStream') }

Write-Host '> Smoke test: MediaMTX must start with our exact config and answer on its API'
# A MediaMTX release that renames or drops a config key refuses to start; catch that here, not on users' PCs.
$run = Join-Path $tmp 'run'
New-Item $run -ItemType Directory -Force | Out-Null
$start = @{ FilePath = $mtxExe; ArgumentList = "`"$(Join-Path $tools 'mediamtx.yml')`""; WorkingDirectory = $run; PassThru = $true }
if ($win) { $start.WindowStyle = 'Hidden' }   # not supported on Linux
$mtx = Start-Process @start
$ok = $false
for ($i = 0; $i -lt 20 -and -not $ok; $i++) {
    Start-Sleep -Milliseconds 500
    try { $null = Invoke-RestMethod 'http://127.0.0.1:9997/v3/paths/list' -TimeoutSec 2; $ok = $true } catch { }
    if ($mtx.HasExited) { break }
}
if (-not $mtx.HasExited) { Stop-Process -Id $mtx.Id -Force; $mtx.WaitForExit(5000) | Out-Null }
if (-not $ok) {
    Get-Content (Join-Path $run 'mediamtx.log') -ErrorAction SilentlyContinue | Write-Host
    throw 'MediaMTX did not start with src/mediamtx.yml - see its log above'
}

Write-Host '> Packing'
if ($win) {
    $package = Join-Path $dist 'VRCStream.zip'
    Compress-Archive $out $package -Force
} else {
    $package = Join-Path $dist 'VRCStream-linux-x64.tar.gz'
    tar -czf $package -C $dist VRCStream   # tar keeps the executable bits; zip would drop them
    if ($LASTEXITCODE) { throw 'tar failed' }
}
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue   # cleanup only; never fail the build here
Write-Host "Done: $package  (MediaMTX $($rel.tag_name))"
