$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$destination = Join-Path (Split-Path $PSScriptRoot -Parent) 'vendor\MediaTools'
New-Item -ItemType Directory -Path $destination -Force | Out-Null
function Get-ReleaseAsset([string]$Repository, [string]$AssetName, [string]$Target) {
    $headers = @{ 'User-Agent' = 'Flux-MediaTools-Installer' }
    if ($env:GITHUB_TOKEN) {
        $headers['Authorization'] = "Bearer $($env:GITHUB_TOKEN)"
    }
    $release = Invoke-RestMethod "https://api.github.com/repos/$Repository/releases/latest" -Headers $headers
    $asset = $release.assets | Where-Object name -eq $AssetName | Select-Object -First 1
    if (-not $asset) { throw "Release asset not found: $Repository / $AssetName" }
    Invoke-WebRequest $asset.browser_download_url -OutFile $Target -TimeoutSec 600 -Headers @{ 'User-Agent' = 'Flux-MediaTools-Installer' }
    if ($asset.digest -and $asset.digest.StartsWith('sha256:')) {
        if ((Get-FileHash -LiteralPath $Target -Algorithm SHA256).Hash -ne $asset.digest.Substring(7)) { throw "Checksum mismatch: $AssetName" }
    }
}
$temporary = Join-Path ([IO.Path]::GetTempPath()) ('FluxMedia-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temporary | Out-Null
if (-not (Test-Path (Join-Path $destination 'ffmpeg.exe')) -or -not (Test-Path (Join-Path $destination 'ffprobe.exe'))) {
    $zip = Join-Path $temporary 'ffmpeg.zip'
    Get-ReleaseAsset 'BtbN/FFmpeg-Builds' 'ffmpeg-master-latest-win64-gpl.zip' $zip
    Expand-Archive -LiteralPath $zip -DestinationPath (Join-Path $temporary 'ffmpeg')
    Get-ChildItem (Join-Path $temporary 'ffmpeg') -Recurse -File | Where-Object Name -in @('ffmpeg.exe', 'ffprobe.exe', 'LICENSE', 'COPYING.GPLv3') | Copy-Item -Destination $destination
}
Write-Host "Media tools ready: $destination"
Copy-Item (Join-Path $PSScriptRoot 'MediaTools.NOTICE.txt') $destination -Force
