[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [string]$PublishDirectory,
    [string]$OutputDirectory,
    [string]$PreviousFullZip,
    [string]$PreviousManifestPath
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

# Automatic script-path variables can be empty while PowerShell evaluates param()
# default expressions. Resolve paths in the script body instead, where -File has
# established PSCommandPath, and derive all defaults from the script location.
$scriptFilePath = $PSCommandPath
if ([string]::IsNullOrWhiteSpace($scriptFilePath)) {
    $scriptFilePath = $MyInvocation.MyCommand.Path
}
if ([string]::IsNullOrWhiteSpace($scriptFilePath)) {
    throw 'Unable to determine the script path. Run BuildReleaseAssets.ps1 using PowerShell -File.'
}
$scriptDirectory = Split-Path -Parent $scriptFilePath
$projectRoot = [IO.Path]::GetFullPath((Join-Path $scriptDirectory '..'))

if ([string]::IsNullOrWhiteSpace($PublishDirectory)) {
    $PublishDirectory = Join-Path $projectRoot 'bin\Publish\win-x64'
}
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $projectRoot 'release-assets'
}

$Version = $Version.Trim()
if ($Version.StartsWith('v', [StringComparison]::OrdinalIgnoreCase)) { $Version = $Version.Substring(1) }
if ($Version -notmatch '^\d+(\.\d+){1,3}$') { throw "Version must be numeric, like 0.0.17. Got '$Version'." }

$sourceVersionPath = Join-Path $projectRoot 'version.txt'
if (-not (Test-Path -LiteralPath $sourceVersionPath -PathType Leaf)) { throw "version.txt was not found: $sourceVersionPath" }
$sourceVersion = (Get-Content -LiteralPath $sourceVersionPath -Raw).Trim()
if ($sourceVersion -ne $Version) {
    throw "The requested package version ($Version) does not match version.txt ($sourceVersion). Update version.txt yourself, rebuild Publish, and rerun this script. The script never edits version.txt or info.md."
}

$publish = [IO.Path]::GetFullPath($PublishDirectory)
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (-not (Test-Path -LiteralPath $publish -PathType Container)) { throw "Publish directory does not exist: $publish" }
New-Item -ItemType Directory -Path $output -Force | Out-Null

$work = Join-Path ([IO.Path]::GetTempPath()) ("TSC-release-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work -Force | Out-Null

function Test-ReservedPath([string]$RelativePath) {
    $p = $RelativePath.Replace('\', '/')
    $parts = $p.Split('/')
    if ($parts.Count -eq 1 -and $parts[0] -in @('gameConfig.json', 'keybinds.json', 'tsc_crash.log', 'info.md', 'version.txt', '.tsc-update-state.json', '.tsc-skin-state.json')) { return $true }
    if ($parts.Count -ge 3 -and $parts[0] -ieq 'skins' -and $parts[-1] -ieq 'skinSettings.json') { return $true }
    if ($parts[0] -ieq 'tools' -and $parts[-1] -ieq 'ffmpeg.exe') { return $true }
    return $false
}

function Get-FilePolicy([string]$RelativePath, $Rules) {
    $policy = [pscustomobject]@{ ownership = 'application'; updateMode = 'replace' }
    foreach ($rule in @($Rules.rules)) {
        $pattern = [string]$rule.path
        if ([string]::IsNullOrWhiteSpace($pattern)) { throw 'Package file policy contains a rule without a path pattern.' }
        if ($RelativePath -like $pattern) {
            $ownership = ([string]$rule.ownership).ToLowerInvariant()
            $updateMode = ([string]$rule.updateMode).ToLowerInvariant()
            if ($ownership -notin @('application', 'user-modifiable', 'user-data', 'generated')) {
                throw "Package file policy has unsupported ownership '$ownership' for '$pattern'."
            }
            if ([string]::IsNullOrWhiteSpace($updateMode)) {
                $updateMode = if ($ownership -eq 'user-modifiable') { 'replace-if-unmodified' } else { 'replace' }
            }
            if ($updateMode -notin @('replace', 'replace-if-unmodified', 'install-if-missing')) {
                throw "Package file policy has unsupported update mode '$updateMode' for '$pattern'."
            }
            if ($ownership -eq 'application' -and $updateMode -ne 'replace') {
                throw "Application-owned files must use updateMode 'replace': '$pattern'."
            }
            if ($ownership -eq 'user-modifiable' -and $updateMode -eq 'replace') {
                throw "User-modifiable files must use 'replace-if-unmodified' or 'install-if-missing': '$pattern'."
            }
            $policy = [pscustomobject]@{ ownership = $ownership; updateMode = $updateMode }
        }
    }
    return $policy
}

function Get-RelativePath([string]$Root, [string]$Path) {
    # Works with both Windows PowerShell 5.1 (.NET Framework) and PowerShell 7+.
    $rootFull = [IO.Path]::GetFullPath($Root)
    if (-not $rootFull.EndsWith([IO.Path]::DirectorySeparatorChar.ToString(), [StringComparison]::OrdinalIgnoreCase)) {
        $rootFull += [IO.Path]::DirectorySeparatorChar
    }
    $rootUri = [System.Uri]::new($rootFull)
    $pathUri = [System.Uri]::new([IO.Path]::GetFullPath($Path))
    return [Uri]::UnescapeDataString($rootUri.MakeRelativeUri($pathUri).ToString()).Replace('/', [IO.Path]::DirectorySeparatorChar)
}

function Copy-DirectoryContents([string]$SourceRoot, [string]$DestinationRoot) {
    foreach ($file in Get-ChildItem -LiteralPath $SourceRoot -File -Recurse -Force) {
        $relative = Get-RelativePath $SourceRoot $file.FullName
        $target = Join-Path $DestinationRoot $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $target -Force
    }
}

function Get-ManagedManifest([string]$Root, [string]$PackVersion, [string]$Kind, $Rules) {
    $files = @()
    foreach ($file in Get-ChildItem -LiteralPath $Root -File -Recurse -Force) {
        $relative = (Get-RelativePath $Root $file.FullName).Replace('\', '/')
        if ($relative -ieq '.tsc-package-manifest.json' -or (Test-ReservedPath $relative)) { continue }
        $policy = Get-FilePolicy $relative $Rules
        if ($policy.ownership -in @('user-data', 'generated')) { continue }
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        $files += [pscustomobject]@{
            path = $relative
            size = [long]$file.Length
            sha256 = $hash
            ownership = $policy.ownership
            updateMode = $policy.updateMode
        }
    }
    return [pscustomobject]@{ schemaVersion = 1; version = $PackVersion; kind = $Kind; files = @($files | Sort-Object path) }
}

function Remove-ExcludedFiles([string]$Root, $Rules) {
    # Update mode lives in each backend-specific host; the small Native AOT launcher is at root.
    # Remove leftovers if this publish directory was previously built by an older version.
    foreach ($legacyName in @('updater', 'updater.next', 'updater.old', 'data/updater', 'data/updater.next', 'data/updater.old')) {
        $legacyPath = Join-Path $Root $legacyName
        if (Test-Path -LiteralPath $legacyPath) {
            Remove-Item -LiteralPath $legacyPath -Recurse -Force
        }
    }

    foreach ($file in Get-ChildItem -LiteralPath $Root -File -Recurse -Force) {
        $relative = (Get-RelativePath $Root $file.FullName).Replace('\', '/')
        if ($relative -ieq 'info.md' -or $relative -ieq 'version.txt' -or $relative -ieq '.tsc-package-manifest.json' -or $relative -ieq 'patch-manifest.json' -or (Test-ReservedPath $relative)) {
            # Reserved settings and locally installed tools are never package artifacts.
            Remove-Item -LiteralPath $file.FullName -Force
            continue
        }
        $policy = Get-FilePolicy $relative $Rules
        if ($policy.ownership -in @('user-data', 'generated')) {
            Remove-Item -LiteralPath $file.FullName -Force
            continue
        }
    }
    Get-ChildItem -LiteralPath $Root -Directory -Recurse | Sort-Object FullName -Descending | ForEach-Object {
        if (-not (Get-ChildItem -LiteralPath $_.FullName -Force | Select-Object -First 1)) {
            Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue
        }
    }
}

function Write-AssetZip([string]$Root, [string]$ZipPath) {
    if (Test-Path -LiteralPath $ZipPath) { Remove-Item -LiteralPath $ZipPath -Force }

    # Write entries individually with ZIP-standard '/' separators. Windows PowerShell
    # can inherit legacy .NET Framework ZIP behavior that stores '\' separators;
    # the older updater expected 'files/' and would then miss otherwise-valid payloads.
    $archiveStream = [IO.File]::Open($ZipPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $archive = $null
    try {
        $archive = [IO.Compression.ZipArchive]::new($archiveStream, [IO.Compression.ZipArchiveMode]::Create, $false)
        foreach ($file in Get-ChildItem -LiteralPath $Root -File -Recurse -Force) {
            $relative = (Get-RelativePath $Root $file.FullName).Replace('\', '/')
            $entry = $archive.CreateEntry($relative, [IO.Compression.CompressionLevel]::Optimal)
            $inputStream = [IO.File]::OpenRead($file.FullName)
            $outputStream = $entry.Open()
            try {
                $inputStream.CopyTo($outputStream)
            }
            finally {
                $outputStream.Dispose()
                $inputStream.Dispose()
            }
        }
    }
    finally {
        if ($null -ne $archive) { $archive.Dispose() }
        else { $archiveStream.Dispose() }
    }
}

function Assert-NoEmbeddedManifest([string]$ZipPath, [string]$ManifestEntryName) {
    $archive = [IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        if ($archive.GetEntry($ManifestEntryName)) {
            throw "Release ZIP '$ZipPath' unexpectedly contains '$ManifestEntryName'. Manifests must be separate release assets."
        }
    }
    finally {
        $archive.Dispose()
    }
}

function Expand-Zip([string]$ZipPath, [string]$Destination) {
    if (Test-Path -LiteralPath $Destination) { Remove-Item -LiteralPath $Destination -Recurse -Force }
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    [IO.Compression.ZipFile]::ExtractToDirectory($ZipPath, $Destination)
}

function Get-StreamSha256([IO.Stream]$Stream) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return ([BitConverter]::ToString($sha.ComputeHash($Stream))).Replace('-', '')
    }
    finally {
        $sha.Dispose()
    }
}

function Assert-PatchZipMatchesManifest([string]$ZipPath, $Manifest) {
    # Catch mismatched patch ZIP/manifest pairs before they are uploaded. The updater
    # relies on each manifest file having a matching files/<relative-path> entry.
    $archive = [IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        $payloads = @{}
        foreach ($entry in $archive.Entries) {
            $entryPath = $entry.FullName.Replace('\', '/')
            if (-not $entryPath.StartsWith('files/', [StringComparison]::OrdinalIgnoreCase) -or [string]::IsNullOrEmpty($entry.Name)) { continue }
            $relative = $entryPath.Substring(6)
            if ($payloads.ContainsKey($relative)) {
                throw "Patch ZIP validation failed: duplicate payload path 'files/$relative'."
            }
            $payloads[$relative] = $entry
        }

        $expected = @{}
        foreach ($file in @($Manifest.files)) {
            $relative = ([string]$file.path).Replace('\', '/')
            $expected[$relative] = $true
            if (-not $payloads.ContainsKey($relative)) {
                throw "Patch ZIP validation failed: the patch manifest lists '$relative', but '$ZipPath' has no 'files/$relative' payload. Rebuild the patch ZIP and combined manifest together, then upload both from the same build."
            }

            $entry = $payloads[$relative]
            if ([long]$entry.Length -ne [long]$file.size) {
                throw "Patch ZIP validation failed: payload '$relative' has size $($entry.Length), but the manifest expects $($file.size)."
            }
            $stream = $entry.Open()
            try { $hash = Get-StreamSha256 $stream }
            finally { $stream.Dispose() }
            if ($hash -ine [string]$file.sha256) {
                throw "Patch ZIP validation failed: payload '$relative' does not match its SHA-256 in the patch manifest."
            }
        }

        foreach ($relative in $payloads.Keys) {
            if (-not $expected.ContainsKey($relative)) {
                throw "Patch ZIP validation failed: payload 'files/$relative' is not listed in the patch manifest."
            }
        }
    }
    finally {
        $archive.Dispose()
    }
}

try {
    $policyPath = Join-Path $projectRoot 'Updater/PackageFileRules.json'
    $policyRules = [pscustomobject]@{ rules = @() }
    if (Test-Path -LiteralPath $policyPath -PathType Leaf) {
        $policyRules = Get-Content -LiteralPath $policyPath -Raw | ConvertFrom-Json
        if ($policyRules.schemaVersion -ne 1) { throw "Unsupported package file policy schema in '$policyPath'." }
        if ($null -eq $policyRules.rules) { throw "Package file policy is missing its rules array: $policyPath" }
    }

    foreach ($required in @(
        'TSC.exe', 'songs/README.txt',
        'data/DesktopGL/TSC.exe', 'data/DesktopGL/TSC.dll', 'data/DesktopGL/TSC.deps.json', 'data/DesktopGL/TSC.runtimeconfig.json',
        'data/DesktopVK/TSC.exe', 'data/DesktopVK/TSC.dll', 'data/DesktopVK/TSC.deps.json', 'data/DesktopVK/TSC.runtimeconfig.json',
        'data/WindowsDX12/TSC.exe', 'data/WindowsDX12/TSC.dll', 'data/WindowsDX12/TSC.deps.json', 'data/WindowsDX12/TSC.runtimeconfig.json',
        'Skins/Default/scripts/skin.lua', 'Skins/Neo-Classic/scripts/playfieldConfig.lua'
    )) {
        $requiredPath = Join-Path $publish ($required.Replace('/', [IO.Path]::DirectorySeparatorChar))
        if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf)) {
            throw "Publish output is incomplete; missing '$requiredPath'. Run build/Publish-DualBackend.ps1 successfully before packaging."
        }
    }
    $sharedHostFxr = Get-ChildItem -LiteralPath (Join-Path $publish 'runtime/host/fxr') -Filter 'hostfxr.dll' -File -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    $sharedCoreClr = Get-ChildItem -LiteralPath (Join-Path $publish 'runtime/shared/Microsoft.NETCore.App') -Filter 'coreclr.dll' -File -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    $sharedWindowsForms = Get-ChildItem -LiteralPath (Join-Path $publish 'runtime/shared/Microsoft.WindowsDesktop.App') -Filter 'System.Windows.Forms.dll' -File -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $sharedHostFxr -or -not $sharedCoreClr -or -not $sharedWindowsForms) {
        throw 'Publish output is incomplete; the shared .NET 8 and Windows Desktop runtimes must be present under runtime/. Run build/Publish-DualBackend.ps1.'
    }
    $launcherSize = (Get-Item -LiteralPath (Join-Path $publish 'TSC.exe')).Length
    if ($launcherSize -gt 5MB) { throw "Launcher is too large ($launcherSize bytes). The release package must use the small Native AOT launcher." }

    $fullRoot = Join-Path $work 'full'
    New-Item -ItemType Directory -Path $fullRoot -Force | Out-Null
    Copy-DirectoryContents $publish $fullRoot
    Remove-ExcludedFiles $fullRoot $policyRules

    $fullManifest = Get-ManagedManifest $fullRoot $Version 'full' $policyRules
    $releaseManifestPath = Join-Path $output "TSC-win-x64-$Version-manifest.json"
    $legacyMinimalManifestPath = Join-Path $output "TSC-win-x64-$Version-minimal-manifest.json"
    $legacyPatchManifestPath = Join-Path $output "TSC-win-x64-$Version-patch-manifest.json"
    $legacyMinimalZipPath = Join-Path $output "TSC-win-x64-$Version-minimal.zip"

    # Remove obsolete minimal assets as well as stale metadata before rebuilding.
    # This prevents a reused output directory from accidentally publishing the old flavor.
    foreach ($staleAsset in @($releaseManifestPath, $legacyMinimalManifestPath, $legacyPatchManifestPath, $legacyMinimalZipPath)) {
        if (Test-Path -LiteralPath $staleAsset) { Remove-Item -LiteralPath $staleAsset -Force }
    }
    Get-ChildItem -LiteralPath $output -File -Filter 'TSC-win-x64-*-minimal.zip' -ErrorAction SilentlyContinue |
        Remove-Item -Force
    Get-ChildItem -LiteralPath $output -File -Filter 'TSC-win-x64-*-minimal-manifest.json' -ErrorAction SilentlyContinue |
        Remove-Item -Force

    $neoSkinFiles = @($fullManifest.files | Where-Object { ([string]$_.path).StartsWith('Skins/Neo-Classic/', [StringComparison]::OrdinalIgnoreCase) })
    if ($neoSkinFiles.Count -eq 0) {
        throw 'The release manifest contains no Neo Classic skin files. Check the publish layout and package file policy.'
    }
    $skinSettingsPayloads = @($fullManifest.files | Where-Object {
        ([string]$_.path) -match '(?i)^Skins/(Default|Neo-Classic)/skinSettings\.json$'
    })
    if ($skinSettingsPayloads.Count -gt 0) {
        throw 'The release manifest must not include player-generated skinSettings.json files.'
    }

    $fullZip = Join-Path $output "TSC-win-x64-$Version.zip"
    Write-AssetZip $fullRoot $fullZip
    Assert-NoEmbeddedManifest $fullZip '.tsc-package-manifest.json'
    $fullArchive = [IO.Compression.ZipFile]::OpenRead($fullZip)
    try {
        foreach ($skinFile in $neoSkinFiles) {
            if ($null -eq $fullArchive.GetEntry([string]$skinFile.path)) {
                throw "The full release ZIP is missing Neo Classic payload '$($skinFile.path)'."
            }
        }
    }
    finally { $fullArchive.Dispose() }
    Write-Host "Created $fullZip with $($neoSkinFiles.Count) Neo Classic skin files."

    # The release manifest contains the full package and, when available, its patch.
    # New releases no longer publish or select a minimal package.
    $patchManifest = $null

    if (-not [string]::IsNullOrWhiteSpace($PreviousFullZip)) {
        $previousZip = [IO.Path]::GetFullPath($PreviousFullZip)
        if (-not (Test-Path -LiteralPath $previousZip -PathType Leaf)) { throw "Previous full ZIP not found: $previousZip" }
        $previousRoot = Join-Path $work 'previous'
        Expand-Zip $previousZip $previousRoot
        $embeddedPreviousManifest = Join-Path $previousRoot '.tsc-package-manifest.json'
        if (Test-Path -LiteralPath $embeddedPreviousManifest -PathType Leaf) {
            # Compatibility with previous releases that embedded the manifest in the ZIP.
            $previousManifest = Get-Content -LiteralPath $embeddedPreviousManifest -Raw | ConvertFrom-Json
        }
        else {
            $candidateManifestPaths = @()
            if (-not [string]::IsNullOrWhiteSpace($PreviousManifestPath)) {
                $candidateManifestPaths += [IO.Path]::GetFullPath($PreviousManifestPath)
            }
            $zipBase = [IO.Path]::GetFileName($previousZip)
            if ($zipBase -match '^TSC-win-x64-(?<version>\d+(?:\.\d+){1,3})\.zip$') {
                $previousVersionFromName = $Matches['version']
                $manifestName = "TSC-win-x64-$previousVersionFromName-manifest.json"
                $candidateManifestPaths += (Join-Path (Split-Path -Parent $previousZip) $manifestName)
                $candidateManifestPaths += (Join-Path $output $manifestName)
            }
            $foundPreviousManifest = $candidateManifestPaths | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
            if (-not $foundPreviousManifest) {
                throw 'The previous ZIP has no embedded manifest and no matching external manifest was found. Keep TSC-win-x64-<previous-version>-manifest.json beside the ZIP or pass -PreviousManifestPath.'
            }
            $previousDocument = Get-Content -LiteralPath $foundPreviousManifest -Raw | ConvertFrom-Json
            # Combined release manifests contain the full package; older releases stored
            # that package manifest directly at the JSON root.
            if ($null -ne $previousDocument.full -and $null -ne $previousDocument.full.files) {
                $previousManifest = $previousDocument.full
            }
            else {
                $previousManifest = $previousDocument
            }
        }
        $fromVersion = [string]$previousManifest.version
        if ([version]$fromVersion -ge [version]$Version) { throw "Previous package version ($fromVersion) must be lower than target version ($Version)." }

        $patchRoot = Join-Path $work 'patch'
        $payloadRoot = Join-Path $patchRoot 'files'
        New-Item -ItemType Directory -Path $payloadRoot -Force | Out-Null
        $targetByPath = @{}
        foreach ($entry in $fullManifest.files) { $targetByPath[[string]$entry.path] = $entry }
        $previousByPath = @{}
        foreach ($entry in $previousManifest.files) { $previousByPath[[string]$entry.path] = $entry }

        $changed = @()
        foreach ($entry in $fullManifest.files) {
            $rel = [string]$entry.path
            $old = $previousByPath[$rel]
            if ($null -ne $old -and [string]$old.sha256 -ieq [string]$entry.sha256) { continue }
            $source = Join-Path $fullRoot ($rel.Replace('/', [IO.Path]::DirectorySeparatorChar))
            $target = Join-Path $payloadRoot ($rel.Replace('/', [IO.Path]::DirectorySeparatorChar))
            New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
            Copy-Item -LiteralPath $source -Destination $target -Force
            $changed += [pscustomobject]@{
                path = $rel
                fromSha256 = if ($null -ne $old) { [string]$old.sha256 } else { $null }
                size = [long]$entry.size
                sha256 = [string]$entry.sha256
                ownership = [string]$entry.ownership
                updateMode = [string]$entry.updateMode
            }
        }

        $deleted = @()
        foreach ($entry in $previousManifest.files) {
            $rel = [string]$entry.path
            if (-not $targetByPath.ContainsKey($rel)) {
                $deleted += [pscustomobject]@{
                    path = $rel
                    fromSha256 = [string]$entry.sha256
                    ownership = [string]$entry.ownership
                    updateMode = [string]$entry.updateMode
                }
            }
        }
        $patchManifest = [pscustomobject]@{
            schemaVersion = 1
            fromVersion = $fromVersion
            toVersion = $Version
            files = @($changed | Sort-Object path)
            deletedFiles = @($deleted | Sort-Object path)
            # Hash the archive itself so the updater can detect when someone uploads
            # a ZIP and combined manifest from different packaging runs.
            assetSize = [long]0
            assetSha256 = ''
        }
        $patchZip = Join-Path $output "TSC-win-x64-$Version-patch.zip"
        Write-AssetZip $patchRoot $patchZip
        Assert-NoEmbeddedManifest $patchZip 'patch-manifest.json'
        $patchZipInfo = Get-Item -LiteralPath $patchZip
        $patchManifest.assetSize = [long]$patchZipInfo.Length
        $patchManifest.assetSha256 = (Get-FileHash -LiteralPath $patchZip -Algorithm SHA256).Hash
        Assert-PatchZipMatchesManifest $patchZip $patchManifest
        Write-Host "Created and verified $patchZip"
    }
    else {
        # Avoid accidentally leaving an old patch for this version in the output
        # folder when building the first release or rebuilding without a base ZIP.
        $stalePatch = Join-Path $output "TSC-win-x64-$Version-patch.zip"
        if (Test-Path -LiteralPath $stalePatch) { Remove-Item -LiteralPath $stalePatch -Force }
        Write-Host 'No patch ZIP created: pass -PreviousFullZip when a prior release package exists.'
    }

    $releaseManifest = [pscustomobject]@{
        schemaVersion = 2
        version = $Version
        full = $fullManifest
        patch = $patchManifest
    }
    [IO.File]::WriteAllText($releaseManifestPath, ($releaseManifest | ConvertTo-Json -Depth 12), [Text.UTF8Encoding]::new($false))
    # Clean up outputs left by older packaging versions so the release directory
    # has exactly one manifest for this version.
    foreach ($legacyManifest in @($legacyMinimalManifestPath, $legacyPatchManifestPath)) {
        if (Test-Path -LiteralPath $legacyManifest) { Remove-Item -LiteralPath $legacyManifest -Force }
    }
    Write-Host "Created $releaseManifestPath"
}
finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}
