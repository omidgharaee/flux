param(
    [switch]$NoVersionBump,
    [string]$Version = ''
)

$ErrorActionPreference = 'Stop'
foreach ($command in @('dotnet', 'wix', 'robocopy')) {
    if (-not (Get-Command $command -ErrorAction SilentlyContinue)) { throw "$command is required but was not found." }
}

function Set-CsprojVersionTags {
    param(
        [Parameter(Mandatory)] [string]$Path,
        [Parameter(Mandatory)] [hashtable]$Tags
    )
    $content = [System.IO.File]::ReadAllText($Path)
    foreach ($entry in $Tags.GetEnumerator()) {
        $tag = [regex]::Escape($entry.Key)
        $pattern = "(<$tag>)[^<]*(</$tag>)"
        if ($content -notmatch $pattern) {
            throw "Could not find <$($entry.Key)> in $Path"
        }
        $replacement = "`${1}$($entry.Value)`${2}"
        $content = [regex]::Replace($content, $pattern, $replacement, 1)
    }
    [System.IO.File]::WriteAllText($Path, $content, [System.Text.UTF8Encoding]::new($false))
}

$root = $PSScriptRoot
$projectFile = Join-Path $root 'src\DownloadManager.App\DownloadManager.App.csproj'
$bridgeProjectFile = Join-Path $root 'src\DownloadManager.BrowserBridge\DownloadManager.BrowserBridge.csproj'
$versionPattern = '^(0|[1-9]\d*)\.(0|[1-9]\d*)(?:\.(0|[1-9]\d*))?$'

if ([string]::IsNullOrWhiteSpace($Version)) {
    $displayVersion = (& dotnet msbuild $projectFile -getProperty:ApplicationDisplayVersion | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Could not read ApplicationDisplayVersion from the application project.' }
    if ($displayVersion -notmatch $versionPattern) {
        throw "ApplicationDisplayVersion must have two or three numeric parts (for example 1.0 or 1.0.2): $displayVersion"
    }
    $versionParts = @($displayVersion.Split('.') | ForEach-Object { [long]$_ })
    if ($versionParts.Count -eq 2) { $versionParts += 0 }
    if (-not $NoVersionBump) {
        $nextVersion = "$($versionParts[0]).$($versionParts[1]).$($versionParts[2] + 1)"
        do {
            $answer = ([string](Read-Host "Increase version from $displayVersion to $nextVersion before building the installer? [y/N]")).Trim()
        } until ($answer -in @('', 'n', 'no', 'y', 'yes'))
        if ($answer -in @('y', 'yes')) {
            $versionParts[2]++
        } else {
            $NoVersionBump = $true
        }
    }
} else {
    $trimmedVersion = $Version.Trim().TrimStart('v', 'V')
    if ($trimmedVersion -notmatch $versionPattern) {
        throw "Version must have two or three numeric parts (for example 1.0 or 1.0.2): $Version"
    }
    $versionParts = @($trimmedVersion.Split('.') | ForEach-Object { [long]$_ })
    if ($versionParts.Count -eq 2) { $versionParts += 0 }
}

if ($versionParts[0] -gt 255 -or $versionParts[1] -gt 255 -or $versionParts[2] -gt 65535) {
    throw 'MSI version limits are 255.255.65535.'
}
$Version = $versionParts -join '.'
$fourPartVersion = "$Version.0"
$displayVersion = $Version
Write-Host "Building installer for application version $displayVersion (MSI version $Version)."

$appProjectOriginal = [System.IO.File]::ReadAllText($projectFile)
$bridgeProjectOriginal = [System.IO.File]::ReadAllText($bridgeProjectFile)
$versionFilesModified = $false
$buildSucceeded = $false

$buildRoot = Join-Path $root ('artifacts\installer-build\' + [guid]::NewGuid().ToString('N'))
$publishDir = Join-Path $buildRoot 'publish'
$outputFile = Join-Path $root 'Flux-Installer.exe'
$temporaryMsi = Join-Path $buildRoot 'Flux-Installer.msi'
$temporaryExe = Join-Path $buildRoot 'Flux-Installer.exe'
New-Item -ItemType Directory -Path $buildRoot -Force | Out-Null

Push-Location $root
try {
    if (-not $NoVersionBump) {
        Set-CsprojVersionTags -Path $projectFile -Tags @{
            ApplicationDisplayVersion = $Version
            Version                   = $Version
            FileVersion               = $fourPartVersion
            AssemblyVersion           = $fourPartVersion
        }
        if (Test-Path -LiteralPath $bridgeProjectFile) {
            Set-CsprojVersionTags -Path $bridgeProjectFile -Tags @{
                Version         = $Version
                FileVersion     = $fourPartVersion
                AssemblyVersion = $fourPartVersion
            }
        }
        $versionFilesModified = $true
    }

    & robocopy (Join-Path $root 'src') (Join-Path $buildRoot 'src') /E /XD bin obj /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -gt 7) { throw "Source copy failed: $LASTEXITCODE" }

    if ($NoVersionBump) {
        $buildAppProject = Join-Path $buildRoot 'src\DownloadManager.App\DownloadManager.App.csproj'
        $buildBridgeProject = Join-Path $buildRoot 'src\DownloadManager.BrowserBridge\DownloadManager.BrowserBridge.csproj'
        Set-CsprojVersionTags -Path $buildAppProject -Tags @{
            ApplicationDisplayVersion = $Version
            Version                   = $Version
            FileVersion               = $fourPartVersion
            AssemblyVersion           = $fourPartVersion
        }
        if (Test-Path -LiteralPath $buildBridgeProject) {
            Set-CsprojVersionTags -Path $buildBridgeProject -Tags @{
                Version         = $Version
                FileVersion     = $fourPartVersion
                AssemblyVersion = $fourPartVersion
            }
        }
    }

    Copy-Item (Join-Path $root 'browser-extension') $buildRoot -Recurse
    Copy-Item (Join-Path $root 'global.json') $buildRoot
    & (Join-Path $root 'tools\Install-MediaTools.ps1')
    New-Item -ItemType Directory -Path (Join-Path $buildRoot 'vendor') -Force | Out-Null
    Copy-Item (Join-Path $root 'vendor\MediaTools') (Join-Path $buildRoot 'vendor') -Recurse

    & dotnet publish (Join-Path $buildRoot 'src\DownloadManager.App\DownloadManager.App.csproj') `
        -c Release -r win-x64 --self-contained true -p:PublishTrimmed=false `
        "-p:ApplicationDisplayVersion=$Version" "-p:Version=$Version" `
        "-p:FileVersion=$fourPartVersion" "-p:AssemblyVersion=$fourPartVersion" -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $LASTEXITCODE" }

    & wix build (Join-Path $root 'installer\Flux.wxs') -arch x64 -ext WixToolset.UI.wixext `
        -d "PublishDir=$publishDir" -d "ProductVersion=$Version" -d "InstallerDir=$(Join-Path $root 'installer')" -out $temporaryMsi
    if ($LASTEXITCODE -ne 0) { throw "WiX build failed: $LASTEXITCODE" }
    $bootDir = Join-Path $buildRoot 'bootstrapper'
    & dotnet publish (Join-Path $root 'installer\Bootstrapper\FluxSetup.csproj') -c Release -o $bootDir
    if ($LASTEXITCODE -ne 0) { throw "Bootstrapper publish failed: $LASTEXITCODE" }
    & wix build (Join-Path $root 'installer\Bundle.wxs') -arch x64 -d "BootDir=$bootDir" `
        -d "MsiFile=$temporaryMsi" -d "ProductVersion=$Version" -d "IconFile=$(Join-Path $publishDir 'appicon.ico')" -out $temporaryExe
    if ($LASTEXITCODE -ne 0) { throw "WiX bundle build failed: $LASTEXITCODE" }
    Move-Item -LiteralPath $temporaryExe -Destination $outputFile -Force
    $buildSucceeded = $true
    Write-Host "Installer $Version created: $outputFile"
}
finally {
    if ($versionFilesModified -and -not $buildSucceeded) {
        [System.IO.File]::WriteAllText($projectFile, $appProjectOriginal, [System.Text.UTF8Encoding]::new($false))
        if (Test-Path -LiteralPath $bridgeProjectFile) {
            [System.IO.File]::WriteAllText($bridgeProjectFile, $bridgeProjectOriginal, [System.Text.UTF8Encoding]::new($false))
        }
        Write-Warning "Build failed; restored project files to previous version state."
    }
    Pop-Location
}
