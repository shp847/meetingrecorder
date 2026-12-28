param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$PackageRoot = ".artifacts\installer\win-x64",
    [string]$PublishOutputRoot = "",
    [string]$StableAppHostPath = "",
    [string]$StableDeploymentCliAppHostPath = "",
    [string]$StableWorkerAppHostPath = "",
    [string]$TrustedStableAppHostManifestPath = "",
    [switch]$FrameworkDependent,
    [switch]$KeepStaging,
    [string]$CodeSigningCertificateThumbprint = "",
    [string]$CodeSigningCertificateStorePath = "",
    [string]$CodeSigningTimestampUrl = ""
)

$ErrorActionPreference = "Stop"

function Get-ReleaseVersionLabel {
    param(
        [string]$RepoRoot
    )

    $propsPath = Join-Path $RepoRoot "Directory.Build.props"
    if (-not (Test-Path $propsPath)) {
        throw "Could not find Directory.Build.props at $propsPath"
    }

    [xml]$props = Get-Content -Path $propsPath
    $propertyGroup = $props.Project.PropertyGroup
    $informationalVersion = [string]$propertyGroup.InformationalVersion
    $versionValue = if (-not [string]::IsNullOrWhiteSpace($informationalVersion)) {
        $informationalVersion.Trim()
    }
    else {
        ([string]$propertyGroup.Version).Trim()
    }

    if ([string]::IsNullOrWhiteSpace($versionValue)) {
        throw "Could not resolve a release version from Directory.Build.props"
    }

    if ($versionValue.StartsWith("v", [StringComparison]::OrdinalIgnoreCase)) {
        return $versionValue
    }

    return "v" + $versionValue
}

$repoRoot = Split-Path -Parent $PSScriptRoot

function Resolve-ArtifactRoot {
    param(
        [string]$CandidatePath,
        [string]$RepositoryRoot
    )

    $resolvedRepositoryRoot = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\\')
    $resolvedPath = if ([System.IO.Path]::IsPathRooted($CandidatePath)) {
        [System.IO.Path]::GetFullPath($CandidatePath)
    }
    else {
        [System.IO.Path]::GetFullPath((Join-Path $RepositoryRoot $CandidatePath))
    }

    if ($resolvedPath.TrimEnd('\\') -eq $resolvedRepositoryRoot -or
        $resolvedPath -eq [System.IO.Path]::GetPathRoot($resolvedPath)) {
        throw "Installer artifact root must be a dedicated directory, not '$resolvedPath'."
    }

    return $resolvedPath
}

$packagePath = Resolve-ArtifactRoot -CandidatePath $PackageRoot -RepositoryRoot $repoRoot
$publishOutputRoot = if ([string]::IsNullOrWhiteSpace($PublishOutputRoot)) {
    ".artifacts\publish\$Runtime"
}
else {
    $PublishOutputRoot
}
$publishOutputPath = Resolve-ArtifactRoot -CandidatePath $publishOutputRoot -RepositoryRoot $repoRoot
$stagingPath = Join-Path $packagePath "staging"
$bundleRoot = Join-Path $stagingPath "MeetingRecorder"
$versionLabel = Get-ReleaseVersionLabel -RepoRoot $repoRoot
$zipPath = Join-Path $packagePath "MeetingRecorder-$versionLabel-$Runtime.zip"
$installerMsiPath = Join-Path $packagePath "MeetingRecorderInstaller.msi"
$bootstrapCommandPath = Join-Path $packagePath "Install-LatestFromGitHub.cmd"
$bootstrapScriptPath = Join-Path $packagePath "Install-LatestFromGitHub.ps1"
$releaseSourceMetadataPath = Join-Path $packagePath "release-source.json"
$publishScript = Join-Path $PSScriptRoot "Publish-Portable.ps1"
$publishedAppPath = Join-Path $publishOutputPath "MeetingRecorder"
$modelCatalogSourcePath = Join-Path $repoRoot "src\MeetingRecorder.Core\Assets\model-catalog.json"
$msiProjectPath = Join-Path $repoRoot "src\MeetingRecorder.Setup\MeetingRecorder.Setup.wixproj"
$msiTemp = Join-Path $packagePath "msi-temp"
$msiGeneratedAuthoringPath = Join-Path $msiTemp "generated\AppFiles.wxs"
$msiBuildOutputPath = Join-Path $packagePath "msi-build"
$msiStagingPath = Join-Path $packagePath "msi-staging"
$gitHubReleaseLimitBytes = [long]2GB

function Resolve-CodeSigningConfiguration {
    param(
        [string]$ExplicitThumbprint,
        [string]$ExplicitStorePath,
        [string]$ExplicitTimestampUrl
    )

    $thumbprint = if (-not [string]::IsNullOrWhiteSpace($ExplicitThumbprint)) {
        $ExplicitThumbprint.Trim()
    }
    elseif (-not [string]::IsNullOrWhiteSpace($env:MEETINGRECORDER_SIGNING_CERT_THUMBPRINT)) {
        $env:MEETINGRECORDER_SIGNING_CERT_THUMBPRINT.Trim()
    }
    else {
        ""
    }

    if ([string]::IsNullOrWhiteSpace($thumbprint)) {
        return $null
    }

    $storePath = if (-not [string]::IsNullOrWhiteSpace($ExplicitStorePath)) {
        $ExplicitStorePath.Trim()
    }
    elseif (-not [string]::IsNullOrWhiteSpace($env:MEETINGRECORDER_SIGNING_CERT_STORE_PATH)) {
        $env:MEETINGRECORDER_SIGNING_CERT_STORE_PATH.Trim()
    }
    else {
        "Cert:\CurrentUser\My"
    }

    $timestampUrl = if (-not [string]::IsNullOrWhiteSpace($ExplicitTimestampUrl)) {
        $ExplicitTimestampUrl.Trim()
    }
    elseif (-not [string]::IsNullOrWhiteSpace($env:MEETINGRECORDER_SIGNING_TIMESTAMP_URL)) {
        $env:MEETINGRECORDER_SIGNING_TIMESTAMP_URL.Trim()
    }
    else {
        ""
    }

    return [pscustomobject]@{
        Thumbprint = $thumbprint
        StorePath = $storePath
        TimestampUrl = $timestampUrl
    }
}

function Get-CodeSigningCertificate {
    param(
        [pscustomobject]$Configuration
    )

    if ($null -eq $Configuration) {
        return $null
    }

    if (-not (Test-Path $Configuration.StorePath)) {
        throw "Configured signing certificate store path '$($Configuration.StorePath)' does not exist."
    }

    $certificate = Get-ChildItem -Path $Configuration.StorePath |
        Where-Object { $_.Thumbprint -eq $Configuration.Thumbprint } |
        Select-Object -First 1

    if ($null -eq $certificate) {
        throw "Could not find a signing certificate with thumbprint '$($Configuration.Thumbprint)' in '$($Configuration.StorePath)'."
    }

    if (-not $certificate.HasPrivateKey) {
        throw "The signing certificate '$($Configuration.Thumbprint)' does not have an accessible private key."
    }

    return $certificate
}

function Invoke-AuthenticodeSigning {
    param(
        [System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate,
        [string]$FilePath,
        [string]$TimestampUrl
    )

    if (-not (Test-Path $FilePath)) {
        throw "Cannot sign missing file '$FilePath'."
    }

    $signatureParameters = @{
        FilePath = $FilePath
        Certificate = $Certificate
        HashAlgorithm = "SHA256"
    }

    if (-not [string]::IsNullOrWhiteSpace($TimestampUrl)) {
        $signatureParameters["TimestampServer"] = $TimestampUrl
    }

    $signature = Set-AuthenticodeSignature @signatureParameters

    if ($null -eq $signature.SignerCertificate -or $signature.Status -in @("HashMismatch", "NotSigned")) {
        throw "Authenticode signing failed for '$FilePath'. Status: $($signature.Status)"
    }

    Write-Host ("Signed artifact: {0} [{1}]" -f $FilePath, $signature.Status)
}

function Sign-ArtifactFiles {
    param(
        [pscustomobject]$SigningConfiguration,
        [string[]]$FilePaths
    )

    if ($null -eq $SigningConfiguration) {
        return
    }

    $certificate = Get-CodeSigningCertificate -Configuration $SigningConfiguration
    foreach ($filePath in $FilePaths | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique) {
        Invoke-AuthenticodeSigning `
            -Certificate $certificate `
            -FilePath $filePath `
            -TimestampUrl $SigningConfiguration.TimestampUrl
    }
}

function Reset-PackageOutputDirectory {
    param(
        [string]$DirectoryPath
    )

    New-Item -ItemType Directory -Force -Path $DirectoryPath | Out-Null
    Get-ChildItem -LiteralPath $DirectoryPath -Force -ErrorAction SilentlyContinue | ForEach-Object {
        if (-not $_.PSIsContainer -and (Test-PreservedReleaseAsset -FileInfo $_)) {
            return
        }

        if (-not (Test-Path -LiteralPath $_.FullName)) {
            return
        }

        Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Test-PreservedReleaseAsset {
    param(
        [System.IO.FileInfo]$FileInfo
    )

    if ($null -eq $FileInfo -or $FileInfo.PSIsContainer) {
        return $false
    }

    if ($FileInfo.Extension -eq ".bin") {
        return $true
    }

    $diarizationExtensions = @(".zip", ".exe", ".onnx", ".json", ".yaml", ".yml")
    return $FileInfo.Name -match "diarization" -and $diarizationExtensions -contains $FileInfo.Extension.ToLowerInvariant()
}

# Package cleanup is destructive. Reject recovery/source paths, redirected
# ancestors and unrecognized package files before touching either output root.
function Assert-InstallerOutputSafety {
    param([string]$PackagePath, [string]$PublishPath, [string]$RepositoryRoot)

    function Test-Overlap([string]$Left, [string]$Right) {
        $leftPath = [IO.Path]::GetFullPath($Left).TrimEnd('\')
        $rightPath = [IO.Path]::GetFullPath($Right).TrimEnd('\')
        return $leftPath -ieq $rightPath -or
            $leftPath.StartsWith($rightPath + '\', [StringComparison]::OrdinalIgnoreCase) -or
            $rightPath.StartsWith($leftPath + '\', [StringComparison]::OrdinalIgnoreCase)
    }

    function Assert-NoRedirectedAncestor([string]$Path) {
        $current = [IO.Path]::GetFullPath($Path)
        while (-not [string]::IsNullOrWhiteSpace($current)) {
            if (Test-Path -LiteralPath $current) {
                $item = Get-Item -LiteralPath $current -Force -ErrorAction Stop
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                    throw 'Installer output cannot use redirected paths.'
                }
            }
            $parent = [IO.Path]::GetDirectoryName($current)
            if ([string]::IsNullOrWhiteSpace($parent) -or $parent -eq $current) { break }
            $current = $parent
        }
    }

    $repo = [IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\')
    $artifactRoot = Join-Path $repo '.artifacts'
    if (Test-Overlap $PackagePath $PublishPath) { throw 'Installer and publish output roots must not overlap.' }
    foreach ($output in @($PackagePath, $PublishPath)) {
        $full = [IO.Path]::GetFullPath($output).TrimEnd('\')
        if ($full.IndexOfAny([char[]]@('[', ']', '*', '?')) -ge 0) {
            throw 'Installer output paths cannot contain wildcard characters.'
        }
        $components = $full.Split([char[]]@('\', '/'), [StringSplitOptions]::RemoveEmptyEntries)
        if (@($components | Where-Object { $_ -in @('.local-recovery', '.git', '.codex', '.agents') }).Count -gt 0) {
            throw 'Installer output is inside protected recovery or repository metadata.'
        }
        if ($full -ieq $artifactRoot -or $repo.StartsWith($full + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Installer output must not contain the repository or its entire artifact directory.'
        }
        foreach ($protected in @('.local-recovery', '.git', '.codex', '.agents', 'src', 'tests', 'docs', 'scripts', 'assets')) {
            if (Test-Overlap $full (Join-Path $repo $protected)) { throw 'Installer output overlaps protected repository content.' }
        }
        Assert-NoRedirectedAncestor $full
    }

    if (-not (Test-Path -LiteralPath $PackagePath)) { return }
    $package = Get-Item -LiteralPath $PackagePath -Force -ErrorAction Stop
    if (-not $package.PSIsContainer) { throw 'Installer package output is not a directory.' }
    $knownDirectories = @('staging', 'msi-temp', 'msi-build', 'msi-staging')
    $knownMsiBuildFiles = @(
        'AppPlatform.Abstractions.deps.json', 'AppPlatform.Abstractions.dll', 'AppPlatform.Abstractions.pdb',
        'AppPlatform.Configuration.deps.json', 'AppPlatform.Configuration.dll', 'AppPlatform.Configuration.pdb',
        'AppPlatform.Deployment.Wix.deps.json', 'AppPlatform.Deployment.Wix.dll', 'AppPlatform.Deployment.Wix.pdb',
        'MeetingRecorder.Core.deps.json', 'MeetingRecorder.Core.dll', 'MeetingRecorder.Core.pdb',
        'MeetingRecorder.Product.deps.json', 'MeetingRecorder.Product.dll', 'MeetingRecorder.Product.pdb',
        'MeetingRecorder.product.json', 'MeetingRecorderInstaller.msi', 'MeetingRecorderInstaller.wixpdb',
        'PerUserInstallLayout.wxi', 'ggml-base-whisper.dll', 'ggml-cpu-whisper.dll', 'ggml-whisper.dll', 'whisper.dll')
    $knownFiles = @((Split-Path -Leaf $zipPath), (Split-Path -Leaf $installerMsiPath),
        (Split-Path -Leaf $bootstrapCommandPath), (Split-Path -Leaf $bootstrapScriptPath),
        (Split-Path -Leaf $releaseSourceMetadataPath))
    foreach ($entry in Get-ChildItem -LiteralPath $PackagePath -Force -ErrorAction Stop) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Installer package contains a redirected item.' }
        if (-not $entry.PSIsContainer) {
            if ($entry.Name -notin $knownFiles -and -not (Test-PreservedReleaseAsset -FileInfo $entry)) {
                throw 'Installer package contains an unexpected file; it was kept.'
            }
            continue
        }
        if ($entry.Name -notin $knownDirectories) { throw 'Installer package contains an unexpected directory; it was kept.' }
        $pending = [Collections.Generic.Stack[string]]::new()
        $pending.Push($entry.FullName)
        $visited = 0
        while ($pending.Count -gt 0) {
            foreach ($child in Get-ChildItem -LiteralPath $pending.Pop() -Force -ErrorAction Stop) {
                if (++$visited -gt 100000) { throw 'Installer intermediate inventory is too large to verify.' }
                if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Installer intermediate contains a redirected item.' }
                if ($child.PSIsContainer) { $pending.Push($child.FullName); continue }
                if ($entry.Name -ine 'msi-build' -or $child.Name -notin $knownMsiBuildFiles) {
                    throw 'Installer intermediate contains possible user content; it was kept.'
                }
            }
        }
    }
}

function New-ZipAsset {
    param(
        [string]$SourceRoot,
        [string]$PreferredPath
    )

    Compress-Archive -Path (Join-Path $SourceRoot "*") -DestinationPath $PreferredPath -Force
    return $PreferredPath
}

function Publish-StableAsset {
    param(
        [string]$SourcePath,
        [string]$PreferredPath
    )

    Copy-Item -Path $SourcePath -Destination $PreferredPath -Force
    return $PreferredPath
}

function Assert-ModelAssetIsMaterialized {
    param(
        [string]$AssetPath
    )

    if (-not (Test-Path $AssetPath)) {
        throw "Expected curated model asset at '$AssetPath', but the file does not exist."
    }

    $headerLines = Get-Content -Path $AssetPath -TotalCount 3 -ErrorAction Stop
    $headerText = ($headerLines -join "`n")
    if ($headerText -like "*git-lfs.github.com/spec/v1*") {
        throw "Curated model asset '$AssetPath' is still a Git LFS pointer. Run 'git lfs pull' and rebuild the installer assets."
    }
}

function Read-ModelCatalog {
    param(
        [string]$CatalogPath
    )

    if (-not (Test-Path $CatalogPath)) {
        throw "Required model catalog was not found at '$CatalogPath'."
    }

    return Get-Content -Path $CatalogPath -Raw | ConvertFrom-Json
}

function Publish-CuratedModelReleaseAssets {
    param(
        [string]$RepoRoot,
        [string]$CatalogPath,
        [string]$PackagePath
    )

    $catalog = Read-ModelCatalog -CatalogPath $CatalogPath
    $assetsToPublish = @(
        @{
            SourcePath = Join-Path $RepoRoot ("assets\models\asr\" + $catalog.transcription.standard.fileName)
            PreferredPath = Join-Path $PackagePath $catalog.transcription.standard.fileName
        },
        @{
            SourcePath = Join-Path $RepoRoot ("assets\models\asr\" + $catalog.transcription.highAccuracy.fileName)
            PreferredPath = Join-Path $PackagePath $catalog.transcription.highAccuracy.fileName
        },
        @{
            SourcePath = Join-Path $RepoRoot ("assets\models\diarization\" + $catalog.speakerLabeling.standard.fileName)
            PreferredPath = Join-Path $PackagePath $catalog.speakerLabeling.standard.fileName
        },
        @{
            SourcePath = Join-Path $RepoRoot ("assets\models\diarization\" + $catalog.speakerLabeling.highAccuracy.fileName)
            PreferredPath = Join-Path $PackagePath $catalog.speakerLabeling.highAccuracy.fileName
        }
    )

    foreach ($asset in $assetsToPublish) {
        if (-not (Test-Path $asset.SourcePath)) {
            throw "Required curated model release asset was not found at '$($asset.SourcePath)'."
        }

        Assert-ModelAssetIsMaterialized -AssetPath $asset.SourcePath
        Publish-StableAsset -SourcePath $asset.SourcePath -PreferredPath $asset.PreferredPath | Out-Null
    }
}

function Convert-ToWixIdentifier {
    param(
        [string]$Prefix,
        [string]$Value,
        [hashtable]$UsedIdentifiers
    )

    $normalizedValue = if ([string]::IsNullOrWhiteSpace($Value)) { "value" } else { $Value }
    $base = ($normalizedValue -replace '[^A-Za-z0-9_.]', '_')
    if ($base -notmatch '^[A-Za-z_]') {
        $base = "_" + $base
    }

    $identifierHasher = [System.Security.Cryptography.MD5]::Create()
    try {
        $hash = [System.BitConverter]::ToString(
            $identifierHasher.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($normalizedValue))
        ).Replace("-", [string]::Empty).Substring(0, 8)
    }
    finally {
        $identifierHasher.Dispose()
    }

    $maxBaseLength = [Math]::Max(8, 64 - $Prefix.Length - $hash.Length - 1)
    if ($base.Length -gt $maxBaseLength) {
        $base = $base.Substring(0, $maxBaseLength)
    }

    $identifier = "{0}{1}_{2}" -f $Prefix, $base, $hash
    $suffix = 1
    while ($UsedIdentifiers.ContainsKey($identifier)) {
        $identifier = "{0}{1}_{2}_{3}" -f $Prefix, $base, $hash, $suffix
        $suffix += 1
    }

    $UsedIdentifiers[$identifier] = $true
    return $identifier
}

function New-DeterministicGuid {
    param(
        [string]$Value
    )

    $guidHasher = [System.Security.Cryptography.MD5]::Create()
    try {
        $hashBytes = $guidHasher.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($Value))
        return [Guid]::new($hashBytes)
    }
    finally {
        $guidHasher.Dispose()
    }
}

function Escape-WixXml {
    param(
        [string]$Value
    )

    return [System.Security.SecurityElement]::Escape($Value)
}

function Get-RelativePathCompat {
    param(
        [string]$BasePath,
        [string]$TargetPath
    )

    $baseUri = New-Object System.Uri(($BasePath.TrimEnd('\') + '\'))
    $targetUri = New-Object System.Uri($TargetPath)
    return [System.Uri]::UnescapeDataString(
        $baseUri.MakeRelativeUri($targetUri).ToString().Replace('/', '\'))
}

function Copy-MsiPayload {
    param(
        [string]$SourceRoot,
        [string]$DestinationRoot
    )

    Remove-Item -Recurse -Force $DestinationRoot -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $DestinationRoot | Out-Null
    Copy-Item -Path (Join-Path $SourceRoot "*") -Destination $DestinationRoot -Recurse -Force

    foreach ($excludedName in @(
        "portable.mode",
        "bundle-mode.txt",
        "Install-LatestFromGitHub.cmd",
        "Install-LatestFromGitHub.ps1",
        "SETUP.md")) {
        Remove-Item -Path (Join-Path $DestinationRoot $excludedName) -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Assert-MsiPayloadIntegrity {
    param(
        [string]$SourceRoot,
        [string]$DestinationRoot
    )

    function Get-MsiFileSha256([string]$Path) {
        $stream = [System.IO.File]::OpenRead($Path)
        try {
            $sha256 = [System.Security.Cryptography.SHA256]::Create()
            try { return ([BitConverter]::ToString($sha256.ComputeHash($stream))).Replace('-', '') }
            finally { $sha256.Dispose() }
        }
        finally { $stream.Dispose() }
    }

    $integrityPath = Join-Path $SourceRoot "bundle-integrity.json"
    if (-not (Test-Path -LiteralPath $integrityPath -PathType Leaf)) {
        throw "Portable bundle integrity manifest is missing."
    }
    $integrity = Get-Content -LiteralPath $integrityPath -Raw | ConvertFrom-Json
    if ($null -eq $integrity.requiredFiles -or @($integrity.requiredFiles).Count -eq 0) {
        throw "Portable bundle integrity manifest has no required files."
    }
    $destinationPrefix = [System.IO.Path]::GetFullPath($DestinationRoot).TrimEnd('\') + '\'
    foreach ($entry in $integrity.requiredFiles) {
        $relativePath = [string]$entry.relativePath
        if ([string]::IsNullOrWhiteSpace($relativePath) -or [System.IO.Path]::IsPathRooted($relativePath)) {
            throw "Portable bundle integrity manifest contains an invalid path."
        }
        $destinationPath = [System.IO.Path]::GetFullPath((Join-Path $DestinationRoot $relativePath))
        if (-not $destinationPath.StartsWith($destinationPrefix, [StringComparison]::OrdinalIgnoreCase) -or
            -not (Test-Path -LiteralPath $destinationPath -PathType Leaf)) {
            throw "MSI staging is missing required bundle file: $relativePath"
        }
        $file = Get-Item -LiteralPath $destinationPath
        if ($file.Length -ne [long]$entry.lengthBytes -or
            (Get-MsiFileSha256 $destinationPath) -ne [string]$entry.sha256) {
            throw "MSI staging differs from the required bundle file: $relativePath"
        }
    }

    foreach ($name in @("Check-Dependencies.ps1", "Install-Dependencies.cmd", "Install-Dependencies.ps1")) {
        $sourcePath = Join-Path $SourceRoot $name
        $destinationPath = Join-Path $DestinationRoot $name
        if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf) -or
            -not (Test-Path -LiteralPath $destinationPath -PathType Leaf) -or
            (Get-MsiFileSha256 $sourcePath) -ne (Get-MsiFileSha256 $destinationPath)) {
            throw "MSI staging is missing or changed launcher support file: $name"
        }
    }
}

function Write-MsiHarvestAuthoring {
    param(
        [string]$SourceRoot,
        [string]$OutputPath
    )

    $sourceDirectory = Get-Item -Path $SourceRoot -ErrorAction Stop
    $usedIdentifiers = @{}
    $componentIds = New-Object System.Collections.Generic.List[string]
    $builder = New-Object System.Text.StringBuilder
    $componentRegistryKey = "Software\Meeting Recorder\Installer\Components"
    $directoryRegistryKey = "Software\Meeting Recorder\Installer\Directories"

    function Add-Line {
        param([string]$Text)
        [void]$builder.AppendLine($Text)
    }

    function Write-DirectoryContent {
        param(
            [string]$CurrentPath,
            [int]$IndentLevel
        )

        $indent = "  " * $IndentLevel
        foreach ($file in Get-ChildItem -Path $CurrentPath -File | Sort-Object Name) {
            $relativePath = Get-RelativePathCompat -BasePath $sourceDirectory.FullName -TargetPath $file.FullName
            $componentId = Convert-ToWixIdentifier -Prefix "cmp_" -Value $relativePath -UsedIdentifiers $usedIdentifiers
            $fileId = if ($relativePath -ieq "MeetingRecorder.App.exe") {
                "MainExecutableFile"
            }
            else {
                Convert-ToWixIdentifier -Prefix "fil_" -Value $relativePath -UsedIdentifiers $usedIdentifiers
            }
            $registryValueName = Convert-ToWixIdentifier -Prefix "reg_" -Value $relativePath -UsedIdentifiers $usedIdentifiers

            $componentIds.Add($componentId)
            $componentGuid = (New-DeterministicGuid -Value ("msi|" + $relativePath)).ToString().ToUpperInvariant()
            Add-Line ($indent + ('<Component Id="{0}" Guid="{1}">' -f $componentId, $componentGuid))
            Add-Line ($indent + '  ' + ('<File Id="{0}" Source="{1}" />' -f $fileId, (Escape-WixXml $file.FullName)))
            Add-Line ($indent + '  ' + ('<RegistryValue Root="HKCU" Key="{0}" Name="{1}" Type="integer" Value="1" KeyPath="yes" />' -f $componentRegistryKey, $registryValueName))
            Add-Line ($indent + '</Component>')
        }

        foreach ($directory in Get-ChildItem -Path $CurrentPath -Directory | Sort-Object Name) {
            $relativeDirectoryPath = Get-RelativePathCompat -BasePath $sourceDirectory.FullName -TargetPath $directory.FullName
            $directoryId = Convert-ToWixIdentifier -Prefix "dir_" -Value $relativeDirectoryPath -UsedIdentifiers $usedIdentifiers
            $cleanupComponentId = Convert-ToWixIdentifier -Prefix "cmpdir_" -Value $relativeDirectoryPath -UsedIdentifiers $usedIdentifiers
            $removeFolderId = Convert-ToWixIdentifier -Prefix "rmv_" -Value $relativeDirectoryPath -UsedIdentifiers $usedIdentifiers
            $directoryRegistryName = Convert-ToWixIdentifier -Prefix "dirreg_" -Value $relativeDirectoryPath -UsedIdentifiers $usedIdentifiers
            Add-Line ($indent + ('<Directory Id="{0}" Name="{1}">' -f $directoryId, (Escape-WixXml $directory.Name)))
            Write-DirectoryContent -CurrentPath $directory.FullName -IndentLevel ($IndentLevel + 1)
            $componentIds.Add($cleanupComponentId)
            $cleanupComponentGuid = (New-DeterministicGuid -Value ("msi-dir|" + $relativeDirectoryPath)).ToString().ToUpperInvariant()
            Add-Line (($indent + '  ') + ('<Component Id="{0}" Guid="{1}">' -f $cleanupComponentId, $cleanupComponentGuid))
            Add-Line (($indent + '  ') + ('  <RemoveFolder Id="{0}" Directory="{1}" On="uninstall" />' -f $removeFolderId, $directoryId))
            Add-Line (($indent + '  ') + ('  <RegistryValue Root="HKCU" Key="{0}" Name="{1}" Type="integer" Value="1" KeyPath="yes" />' -f $directoryRegistryKey, $directoryRegistryName))
            Add-Line (($indent + '  ') + '</Component>')
            Add-Line ($indent + '</Directory>')
        }
    }

    Add-Line '<?xml version="1.0" encoding="utf-8"?>'
    Add-Line '<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">'
    Add-Line '  <Fragment>'
    Add-Line '    <DirectoryRef Id="INSTALLFOLDER">'
    Write-DirectoryContent -CurrentPath $sourceDirectory.FullName -IndentLevel 3
    Add-Line '    </DirectoryRef>'
    Add-Line '  </Fragment>'
    Add-Line '  <Fragment>'
    Add-Line '    <ComponentGroup Id="AppFiles">'
    foreach ($componentId in $componentIds) {
        Add-Line ('      <ComponentRef Id="{0}" />' -f $componentId)
    }
    Add-Line '    </ComponentGroup>'
    Add-Line '  </Fragment>'
    Add-Line '</Wix>'

    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $OutputPath) | Out-Null
    Set-Content -Path $OutputPath -Value $builder.ToString() -Encoding UTF8
}

function Invoke-DotnetBuildMsi {
    param(
        [string]$ProjectPath,
        [string]$ProductVersion,
        [string]$GeneratedWixSource,
        [string]$OutputDirectory
    )

    $restoreArgs = @(
        "restore",
        $ProjectPath,
        "-p:RestoreIgnoreFailedSources=true",
        "-p:NuGetAudit=false",
        "-m:1",
        "-nodeReuse:false"
    )

    & dotnet @restoreArgs | Out-Host

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet restore failed for $ProjectPath"
    }

    $buildArgs = @(
        "build",
        $ProjectPath,
        "-c",
        $Configuration,
        "-p:ProductVersion=$ProductVersion",
        "-p:GeneratedWixSource=$GeneratedWixSource",
        "-p:RestoreIgnoreFailedSources=true",
        "-p:NuGetAudit=false",
        "-m:1",
        "-nodeReuse:false",
        "-o",
        $OutputDirectory
    )

    & dotnet @buildArgs | Out-Host

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed for $ProjectPath"
    }

    $msi = Get-ChildItem -Path $OutputDirectory -Filter "*.msi" -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1

    if ($null -eq $msi) {
        throw "Built MSI package was not found under $OutputDirectory"
    }

    return $msi.FullName
}

function Set-MsiPerUserNoElevationSummaryInfo {
    param(
        [string]$MsiPath
    )

    if (-not (Test-Path $MsiPath)) {
        throw "Cannot stamp MSI summary information because '$MsiPath' does not exist."
    }

    $dtfAssemblyPath = Get-ChildItem -Path (Join-Path $env:USERPROFILE ".nuget\\packages\\wixtoolset.sdk") `
        -Directory `
        -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending |
        ForEach-Object { Join-Path $_.FullName "tools\\net6.0\\WixToolset.Dtf.WindowsInstaller.dll" } |
        Where-Object { Test-Path $_ } |
        Select-Object -First 1

    if ([string]::IsNullOrWhiteSpace($dtfAssemblyPath)) {
        throw "Could not locate WixToolset.Dtf.WindowsInstaller.dll to stamp MSI summary information."
    }

    Add-Type -Path $dtfAssemblyPath

    $database = [WixToolset.Dtf.WindowsInstaller.Database]::new(
        $MsiPath,
        [WixToolset.Dtf.WindowsInstaller.DatabaseOpenMode]::Transact)

    try {
        $summaryInfo = $database.SummaryInfo
        try {
            $summaryInfo.WordCount = 10
            $summaryInfo.Persist()
        }
        finally {
            $summaryInfo.Dispose()
        }

        $database.Commit()
    }
    finally {
        $database.Dispose()
    }
}

function Get-FileSizeSummary {
    param(
        [string]$FilePath
    )

    $file = Get-Item -Path $FilePath -ErrorAction Stop
    return [pscustomobject]@{
        Path = $file.FullName
        Bytes = [long]$file.Length
        MB = [math]::Round($file.Length / 1MB, 1)
    }
}

function Assert-WithinGitHubReleaseLimit {
    param(
        [pscustomobject]$FileSummary,
        [long]$LimitBytes
    )

    if ($FileSummary.Bytes -gt $LimitBytes) {
        $limitMB = [math]::Round($LimitBytes / 1MB, 1)
        throw "Main release ZIP exceeds GitHub's $limitMB MB asset limit. Built size: $($FileSummary.MB) MB. Remove bundled models or reduce packaged assets before publishing."
    }
}

$signingConfiguration = Resolve-CodeSigningConfiguration `
    -ExplicitThumbprint $CodeSigningCertificateThumbprint `
    -ExplicitStorePath $CodeSigningCertificateStorePath `
    -ExplicitTimestampUrl $CodeSigningTimestampUrl

Assert-InstallerOutputSafety -PackagePath $packagePath -PublishPath $publishOutputPath -RepositoryRoot $repoRoot
Reset-PackageOutputDirectory -DirectoryPath $packagePath
Remove-Item -LiteralPath $msiTemp -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $msiBuildOutputPath -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $msiStagingPath -Recurse -Force -ErrorAction SilentlyContinue

& $publishScript `
    -Configuration $Configuration `
    -Runtime $Runtime `
    -OutputRoot $publishOutputPath `
    -StableAppHostPath $StableAppHostPath `
    -StableDeploymentCliAppHostPath $StableDeploymentCliAppHostPath `
    -StableWorkerAppHostPath $StableWorkerAppHostPath `
    -TrustedStableAppHostManifestPath $TrustedStableAppHostManifestPath `
    -FrameworkDependent:$FrameworkDependent

if ($LASTEXITCODE -ne 0) {
    throw "Portable publish failed while building the installer bundle."
}

Copy-MsiPayload -SourceRoot $publishedAppPath -DestinationRoot $msiStagingPath
Assert-MsiPayloadIntegrity -SourceRoot $publishedAppPath -DestinationRoot $msiStagingPath
Write-MsiHarvestAuthoring -SourceRoot $msiStagingPath -OutputPath $msiGeneratedAuthoringPath
$installerMsiBuiltPath = Invoke-DotnetBuildMsi `
    -ProjectPath $msiProjectPath `
    -ProductVersion (([xml](Get-Content -Path (Join-Path $repoRoot "Directory.Build.props"))).Project.PropertyGroup.Version.Trim()) `
    -GeneratedWixSource $msiGeneratedAuthoringPath `
    -OutputDirectory $msiBuildOutputPath
Set-MsiPerUserNoElevationSummaryInfo -MsiPath $installerMsiBuiltPath

Sign-ArtifactFiles `
    -SigningConfiguration $signingConfiguration `
    -FilePaths @(
        (Join-Path $publishedAppPath "MeetingRecorder.App.exe"),
        (Join-Path $publishedAppPath "MeetingRecorder.ProcessingWorker.exe"),
        (Join-Path $publishedAppPath "AppPlatform.Deployment.Cli.exe")
    )

$publishedPowerShellScripts = Get-ChildItem -Path $publishedAppPath -Filter "*.ps1" -File -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty FullName
Sign-ArtifactFiles -SigningConfiguration $signingConfiguration -FilePaths $publishedPowerShellScripts

$publishedReleaseSourceMetadataPath = Join-Path $publishedAppPath "release-source.json"
if (-not (Test-Path $publishedReleaseSourceMetadataPath)) {
    throw "Portable publish is missing release-source.json at '$publishedReleaseSourceMetadataPath'. Rebuild the portable bundle before packaging installer assets."
}

New-Item -ItemType Directory -Force -Path $stagingPath | Out-Null
New-Item -ItemType Directory -Force -Path $bundleRoot | Out-Null
Copy-Item -Path (Join-Path $publishedAppPath "*") -Destination $bundleRoot -Recurse -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Run-MeetingRecorder.cmd") -Destination (Join-Path $stagingPath "Run-MeetingRecorder.cmd") -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Install-LatestFromGitHub.ps1") -Destination (Join-Path $stagingPath "Install-LatestFromGitHub.ps1") -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Install-LatestFromGitHub.cmd") -Destination (Join-Path $stagingPath "Install-LatestFromGitHub.cmd") -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Install-MeetingRecorder.ps1") -Destination (Join-Path $stagingPath "Install-MeetingRecorder.ps1") -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Install-MeetingRecorder.cmd") -Destination (Join-Path $stagingPath "Install-MeetingRecorder.cmd") -Force
Copy-Item -Path (Join-Path $repoRoot "SETUP.md") -Destination (Join-Path $stagingPath "SETUP.md") -Force

$stagedPowerShellScripts = Get-ChildItem -Path $stagingPath -Filter "*.ps1" -File -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty FullName
Sign-ArtifactFiles -SigningConfiguration $signingConfiguration -FilePaths $stagedPowerShellScripts

$zipPath = New-ZipAsset -SourceRoot $stagingPath -PreferredPath $zipPath
$installerMsiPath = Publish-StableAsset -SourcePath $installerMsiBuiltPath -PreferredPath $installerMsiPath
$bootstrapCommandPath = Publish-StableAsset -SourcePath (Join-Path $PSScriptRoot "Install-LatestFromGitHub.cmd") -PreferredPath $bootstrapCommandPath
$bootstrapScriptPath = Publish-StableAsset -SourcePath (Join-Path $PSScriptRoot "Install-LatestFromGitHub.ps1") -PreferredPath $bootstrapScriptPath
$releaseSourceMetadataPath = Publish-StableAsset -SourcePath $publishedReleaseSourceMetadataPath -PreferredPath $releaseSourceMetadataPath
Publish-CuratedModelReleaseAssets -RepoRoot $repoRoot -CatalogPath $modelCatalogSourcePath -PackagePath $packagePath

Sign-ArtifactFiles -SigningConfiguration $signingConfiguration -FilePaths @($bootstrapScriptPath)

$mainZipSummary = Get-FileSizeSummary -FilePath $zipPath
$installerMsiSummary = Get-FileSizeSummary -FilePath $installerMsiPath
$bootstrapCommandSummary = Get-FileSizeSummary -FilePath $bootstrapCommandPath
$bootstrapScriptSummary = Get-FileSizeSummary -FilePath $bootstrapScriptPath

Assert-WithinGitHubReleaseLimit -FileSummary $mainZipSummary -LimitBytes $gitHubReleaseLimitBytes

Write-Host "Main installer bundle assembled at $($mainZipSummary.Path) [$($mainZipSummary.MB) MB]"
Write-Host "Installer MSI assembled at $($installerMsiSummary.Path) [$($installerMsiSummary.MB) MB]"
Write-Host "Bootstrap command assembled at $($bootstrapCommandSummary.Path) [$($bootstrapCommandSummary.MB) MB]"
Write-Host "Bootstrap PowerShell script assembled at $($bootstrapScriptSummary.Path) [$($bootstrapScriptSummary.MB) MB]"

if ($null -ne $signingConfiguration) {
    Write-Host ("Artifacts were code signed with certificate thumbprint {0} from {1}" -f $signingConfiguration.Thumbprint, $signingConfiguration.StorePath)
}

if (-not $KeepStaging.IsPresent) {
    Remove-Item -LiteralPath $stagingPath -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $msiStagingPath -Recurse -Force -ErrorAction SilentlyContinue
}

Remove-Item -LiteralPath $msiTemp -Recurse -Force -ErrorAction SilentlyContinue
