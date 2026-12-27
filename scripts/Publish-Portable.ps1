param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$OutputRoot = ".artifacts\publish\win-x64",
    [string]$StableAppHostPath = "",
    [string]$StableDeploymentCliAppHostPath = "",
    [string]$StableWorkerAppHostPath = "",
    [string]$TrustedStableAppHostManifestPath = "",
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"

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
        throw "Portable publish output root must be a dedicated directory, not '$resolvedPath'."
    }

    return $resolvedPath
}

$outputPath = Resolve-ArtifactRoot -CandidatePath $OutputRoot -RepositoryRoot $repoRoot
New-Item -ItemType Directory -Force -Path $outputPath | Out-Null
$publishLock = [IO.File]::Open((Join-Path $outputPath '.publish.lock'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
try {
$appTemp = Join-Path $outputPath "app-temp"
$cliTemp = Join-Path $outputPath "cli-temp"
$workerTemp = Join-Path $outputPath "worker-temp"
$finalPath = Join-Path $outputPath "MeetingRecorder"
$appAssetPath = Join-Path $repoRoot "src\MeetingRecorder.App\Assets\MeetingRecorder.ico"
$productManifestPath = Join-Path $repoRoot "src\MeetingRecorder.Product\MeetingRecorder.product.json"
$modelCatalogSourcePath = Join-Path $repoRoot "src\MeetingRecorder.Core\Assets\model-catalog.json"
$directMlSherpaRuntimePath = Join-Path $repoRoot "assets\native\sherpa-onnx-directml\$Runtime"
$selfContained = -not $FrameworkDependent.IsPresent
$selfContainedValue = if ($selfContained) { "true" } else { "false" }
$bundleMode = if ($selfContained) { "self-contained" } else { "framework-dependent" }

function Invoke-GitQuery {
    param(
        [string]$RepoRoot,
        [string[]]$Arguments
    )

    $output = & git -C $RepoRoot @Arguments 2>$null
    if ($LASTEXITCODE -ne 0) {
        throw "git $($Arguments -join ' ') failed while generating release metadata."
    }

    return @($output)
}

function Get-SourceStatePathspec {
    return @(
        ".",
        ":(exclude).artifacts",
        ":(glob,exclude)**/bin/**",
        ":(glob,exclude)**/obj/**"
    )
}

function Get-ReleaseSourceMetadata {
    param(
        [string]$RepoRoot
    )

    # release-source.json captures the exact source snapshot using:
    # git rev-parse HEAD
    # git status --short
    $gitCommit = (Invoke-GitQuery -RepoRoot $RepoRoot -Arguments @("rev-parse", "HEAD") | Select-Object -First 1).Trim()
    $gitCommitShort = (Invoke-GitQuery -RepoRoot $RepoRoot -Arguments @("rev-parse", "--short", "HEAD") | Select-Object -First 1).Trim()
    $worktreeStatus = Invoke-GitQuery -RepoRoot $RepoRoot -Arguments (@("status", "--short", "--untracked-files=all", "--") + (Get-SourceStatePathspec))

    return [ordered]@{
        formatVersion   = 1
        builtAtUtc      = [DateTimeOffset]::UtcNow.ToString("O")
        gitCommit       = $gitCommit
        gitCommitShort  = $gitCommitShort
        isWorktreeDirty = ($worktreeStatus.Count -gt 0)
    }
}

function Invoke-DotnetPublish {
    param(
        [string]$ProjectPath,
        [string]$PublishOutput
    )

    $restoreArgs = @(
        "restore",
        $ProjectPath,
        "-p:RestoreIgnoreFailedSources=true",
        "-p:NuGetAudit=false",
        "-m:1",
        "-nodeReuse:false"
    )

    if ($selfContained) {
        $restoreArgs += @("-r", $Runtime)
    }

    & dotnet @restoreArgs

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet restore failed for $ProjectPath"
    }

    $publishArgs = @(
        "publish",
        $ProjectPath,
        "-c",
        $Configuration,
        "--force",
        "--self-contained",
        $selfContainedValue,
        "-p:UseAppHost=true",
        "-p:RestoreIgnoreFailedSources=true",
        "-p:NuGetAudit=false",
        "-m:1",
        "-nodeReuse:false",
        "-o",
        $PublishOutput
    )

    if ($selfContained) {
        $publishArgs += @("-r", $Runtime)
    }

    & dotnet @publishArgs

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed for $ProjectPath"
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

function Get-Sha256Hash {
    param(
        [string]$Path
    )

    $stream = [System.IO.File]::OpenRead($Path)
    $hasher = [System.Security.Cryptography.SHA256]::Create()
    try {
        return ([System.BitConverter]::ToString($hasher.ComputeHash($stream))).Replace("-", [string]::Empty).ToLowerInvariant()
    }
    finally {
        $hasher.Dispose()
        $stream.Dispose()
    }
}

function New-BundleIntegrityEntry {
    param(
        [string]$BundleRoot,
        [string]$RelativePath
    )

    $resolvedPath = Join-Path $BundleRoot $RelativePath
    if (-not (Test-Path $resolvedPath)) {
        throw "Portable bundle is missing required file '$RelativePath'."
    }

    $item = Get-Item -Path $resolvedPath
    return [ordered]@{
        relativePath = $RelativePath
        lengthBytes  = [int64]$item.Length
        sha256       = Get-Sha256Hash -Path $resolvedPath
    }
}

function Assert-LooseFileWpfShellPublishLayout {
    param(
        [string]$PublishRoot
    )

    $requiredAppShellPath = Join-Path $PublishRoot "MeetingRecorder.App.exe"
    if (-not (Test-Path $requiredAppShellPath)) {
        throw "Portable app publish is missing the WPF apphost '$requiredAppShellPath'."
    }

    $requiredAppPublishArtifacts = @(
        "MeetingRecorder.App.dll",
        "MeetingRecorder.App.deps.json",
        "MeetingRecorder.App.runtimeconfig.json",
        "WindowsBase.dll",
        "PresentationCore.dll",
        "PresentationFramework.dll",
        "PresentationUI.dll",
        "System.Xaml.dll",
        "WindowsFormsIntegration.dll",
        "UIAutomationClient.dll",
        "UIAutomationClientSideProviders.dll",
        "UIAutomationProvider.dll",
        "UIAutomationTypes.dll"
    )

    $missingArtifacts = @(
        $requiredAppPublishArtifacts |
            ForEach-Object {
                $candidatePath = Join-Path $PublishRoot $_
                if (-not (Test-Path $candidatePath)) {
                    $_
                }
            }
    )

    if ($missingArtifacts.Count -gt 0) {
        throw "Portable app publish is missing loose-file WPF shell artifacts: $($missingArtifacts -join '; ')."
    }
}

function Restore-VerifiedStableAppHostIfNeeded {
    param(
        [string]$PublishRoot,
        [string]$AppHostFileName,
        [string]$ProjectName,
        [string]$ConfiguredStableAppHostPath,
        [string]$TrustedManifestPath
    )

    $publishedAppHostPath = Join-Path $PublishRoot $AppHostFileName
    if (Test-Path -LiteralPath $publishedAppHostPath) {
        return
    }

    if ([string]::IsNullOrWhiteSpace($ConfiguredStableAppHostPath)) {
        return
    }

    if (-not (Test-Path -LiteralPath $ConfiguredStableAppHostPath)) {
        throw "Configured stable apphost '$ConfiguredStableAppHostPath' does not exist."
    }

    $manifestHash = $null
    if (-not [string]::IsNullOrWhiteSpace($TrustedManifestPath)) {
        $expectedManifestPath = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "stable-apphosts.win-x64.json"))
        $resolvedManifestPath = [System.IO.Path]::GetFullPath($TrustedManifestPath)
        if (-not [string]::Equals($resolvedManifestPath, $expectedManifestPath, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Trusted stable apphost manifest must be '$expectedManifestPath'."
        }

        if (-not (Test-Path -LiteralPath $resolvedManifestPath)) {
            throw "Trusted stable apphost manifest '$resolvedManifestPath' does not exist."
        }

        try {
            $manifest = Get-Content -LiteralPath $resolvedManifestPath -Raw | ConvertFrom-Json -ErrorAction Stop
        }
        catch {
            throw "Trusted stable apphost manifest '$resolvedManifestPath' is not valid JSON."
        }

        if ($manifest.schemaVersion -ne 1 -or
            $manifest.runtime -ne $Runtime -or
            $manifest.targetFramework -ne "net8.0-windows" -or
            $null -eq $manifest.appHosts) {
            throw "Trusted stable apphost manifest is not compatible with runtime '$Runtime'."
        }

        $matchingEntries = @($manifest.appHosts | Where-Object {
                $_.project -eq $ProjectName -and $_.fileName -eq $AppHostFileName
            })
        if ($matchingEntries.Count -ne 1 -or $matchingEntries[0].sha256 -notmatch '^[A-Fa-f0-9]{64}$') {
            throw "Trusted stable apphost manifest has no valid exact entry for '$ProjectName/$AppHostFileName'."
        }

        $manifestHash = $matchingEntries[0].sha256.ToUpperInvariant()
    }

    $buildRoot = if ([string]::IsNullOrWhiteSpace($env:MeetingRecorderBuildRoot)) {
        Join-Path ([System.IO.Path]::GetTempPath()) "MeetingRecorderBuild"
    }
    else {
        $env:MeetingRecorderBuildRoot
    }
    $expectedAppHostPath = Join-Path $buildRoot "obj\$ProjectName\$Configuration\net8.0-windows\$Runtime\apphost.exe"
    $expectedHash = $null
    if (Test-Path -LiteralPath $expectedAppHostPath) {
        $expectedHash = Get-Sha256Hash -Path $expectedAppHostPath
        if ($null -ne $manifestHash -and $manifestHash -ne $expectedHash) {
            throw "Trusted stable apphost manifest hash does not match the current build apphost."
        }
    }
    elseif ($null -ne $manifestHash) {
        $expectedHash = $manifestHash
    }
    else {
        throw "Cannot verify stable apphost because current build apphost '$expectedAppHostPath' does not exist."
    }

    $stableHash = Get-Sha256Hash -Path $ConfiguredStableAppHostPath
    if ($stableHash -ne $expectedHash) {
        throw "Configured stable apphost hash does not match the current build apphost."
    }

    Copy-Item -LiteralPath $ConfiguredStableAppHostPath -Destination $publishedAppHostPath -Force
    if (-not (Test-Path -LiteralPath $publishedAppHostPath) -or
        (Get-Sha256Hash -Path $publishedAppHostPath) -ne $expectedHash) {
        throw "Verified stable apphost could not be restored to '$publishedAppHostPath'."
    }

    Write-Host "Restored a hash-verified stable apphost after publish-output removal."
}

function Assert-LooseFileWpfShellBundleLayout {
    param(
        [string]$BundleRoot
    )

    $requiredAppShellPath = Join-Path $BundleRoot "MeetingRecorder.App.exe"
    if (-not (Test-Path $requiredAppShellPath)) {
        throw "Portable bundle is missing the WPF apphost '$requiredAppShellPath'."
    }

    $requiredBundleArtifacts = @(
        "MeetingRecorder.App.dll",
        "MeetingRecorder.App.deps.json",
        "MeetingRecorder.App.runtimeconfig.json"
    )

    $missingArtifacts = @(
        $requiredBundleArtifacts |
            ForEach-Object {
                $candidatePath = Join-Path $BundleRoot $_
                if (-not (Test-Path $candidatePath)) {
                    $_
                }
            }
    )

    if ($missingArtifacts.Count -gt 0) {
        throw "Portable bundle is missing loose-file WPF shell artifacts: $($missingArtifacts -join '; ')."
    }
}

function Copy-SherpaDirectMlRuntimeIfAvailable {
    param(
        [string]$SourceRoot,
        [string]$DestinationRoot
    )

    if (-not (Test-Path $SourceRoot)) {
        Write-Host "No bundled DirectML speaker-labeling runtime found at '$SourceRoot'; speaker labeling will use the default packaged runtime."
        return
    }

    $requiredRuntimeFiles = @(
        "sherpa-onnx-c-api.dll",
        "onnxruntime.dll",
        "DirectML.dll"
    )

    $manifestPath = Join-Path $SourceRoot "sherpa-directml-runtime.json"
    if (-not (Test-Path $manifestPath)) {
        throw "Bundled DirectML speaker-labeling runtime at '$SourceRoot' is missing sherpa-directml-runtime.json."
    }

    $missingRuntimeFiles = @(
        $requiredRuntimeFiles |
            Where-Object { -not (Test-Path (Join-Path $SourceRoot $_)) }
    )

    if ($missingRuntimeFiles.Count -gt 0) {
        throw "Bundled DirectML speaker-labeling runtime at '$SourceRoot' is incomplete. Missing: $($missingRuntimeFiles -join '; ')."
    }

    $runtimeManifest = Get-Content -Path $manifestPath -Raw | ConvertFrom-Json
    foreach ($runtimeFile in $requiredRuntimeFiles) {
        $runtimeFilePath = Join-Path $SourceRoot $runtimeFile
        $manifestEntry = @(
            $runtimeManifest.files |
                Where-Object { $_.name -eq $runtimeFile } |
                Select-Object -First 1
        )

        if ($manifestEntry.Count -eq 0) {
            throw "Bundled DirectML speaker-labeling runtime manifest does not list required file '$runtimeFile'."
        }

        $runtimeFileItem = Get-Item -Path $runtimeFilePath
        if ([int64]$manifestEntry[0].lengthBytes -ne [int64]$runtimeFileItem.Length) {
            throw "Bundled DirectML speaker-labeling runtime file '$runtimeFile' length does not match sherpa-directml-runtime.json. Git LFS may not have fetched the runtime binaries."
        }

        $runtimeFileSha256 = Get-Sha256Hash -Path $runtimeFilePath
        if ($runtimeFileSha256 -ne [string]$manifestEntry[0].sha256) {
            throw "Bundled DirectML speaker-labeling runtime file '$runtimeFile' hash does not match sherpa-directml-runtime.json."
        }
    }

    Copy-Item -Path (Join-Path $SourceRoot "*.dll") -Destination $DestinationRoot -Force
    Copy-Item -Path $manifestPath -Destination (Join-Path $DestinationRoot "sherpa-directml-runtime.json") -Force

    Write-Host "Bundled DirectML speaker-labeling runtime from '$SourceRoot'."
}

if (@(@($appTemp, $cliTemp, $workerTemp) | Where-Object { Test-Path -LiteralPath $_ }).Count -gt 0) {
    & (Join-Path $PSScriptRoot "Clear-VerifiedPublishIntermediates.ps1") -OutputRoot $outputPath
    if (@(@($appTemp, $cliTemp, $workerTemp) | Where-Object { Test-Path -LiteralPath $_ }).Count -gt 0) {
        throw "Previous publish intermediates contain unverified files and were kept for review."
    }
}
Remove-Item -Recurse -Force $finalPath -ErrorAction SilentlyContinue

Invoke-DotnetPublish -ProjectPath (Join-Path $repoRoot "src\MeetingRecorder.App\MeetingRecorder.App.csproj") -PublishOutput $appTemp
Restore-VerifiedStableAppHostIfNeeded `
    -PublishRoot $appTemp `
    -AppHostFileName "MeetingRecorder.App.exe" `
    -ProjectName "MeetingRecorder.App" `
    -ConfiguredStableAppHostPath $StableAppHostPath `
    -TrustedManifestPath $TrustedStableAppHostManifestPath
Assert-LooseFileWpfShellPublishLayout -PublishRoot $appTemp
Invoke-DotnetPublish -ProjectPath (Join-Path $repoRoot "src\AppPlatform.Deployment.Cli\AppPlatform.Deployment.Cli.csproj") -PublishOutput $cliTemp
Restore-VerifiedStableAppHostIfNeeded `
    -PublishRoot $cliTemp `
    -AppHostFileName "AppPlatform.Deployment.Cli.exe" `
    -ProjectName "AppPlatform.Deployment.Cli" `
    -ConfiguredStableAppHostPath $StableDeploymentCliAppHostPath `
    -TrustedManifestPath $TrustedStableAppHostManifestPath
Invoke-DotnetPublish -ProjectPath (Join-Path $repoRoot "src\MeetingRecorder.ProcessingWorker\MeetingRecorder.ProcessingWorker.csproj") -PublishOutput $workerTemp
Restore-VerifiedStableAppHostIfNeeded `
    -PublishRoot $workerTemp `
    -AppHostFileName "MeetingRecorder.ProcessingWorker.exe" `
    -ProjectName "MeetingRecorder.ProcessingWorker" `
    -ConfiguredStableAppHostPath $StableWorkerAppHostPath `
    -TrustedManifestPath $TrustedStableAppHostManifestPath

New-Item -ItemType Directory -Force -Path $finalPath | Out-Null
Copy-Item -Path (Join-Path $appTemp "*") -Destination $finalPath -Recurse -Force
Copy-Item -Path (Join-Path $cliTemp "*") -Destination $finalPath -Recurse -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Run-MeetingRecorder.cmd") -Destination (Join-Path $finalPath "Run-MeetingRecorder.cmd") -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Launch-MeetingRecorder-AfterInstall.vbs") -Destination (Join-Path $finalPath "Launch-MeetingRecorder-AfterInstall.vbs") -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Apply-DownloadedUpdate.ps1") -Destination (Join-Path $finalPath "Apply-DownloadedUpdate.ps1") -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Install-LatestFromGitHub.ps1") -Destination (Join-Path $finalPath "Install-LatestFromGitHub.ps1") -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Install-LatestFromGitHub.cmd") -Destination (Join-Path $finalPath "Install-LatestFromGitHub.cmd") -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Check-Dependencies.ps1") -Destination (Join-Path $finalPath "Check-Dependencies.ps1") -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Install-Dependencies.ps1") -Destination (Join-Path $finalPath "Install-Dependencies.ps1") -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Install-Dependencies.cmd") -Destination (Join-Path $finalPath "Install-Dependencies.cmd") -Force
Copy-Item -Path (Join-Path $repoRoot "SETUP.md") -Destination (Join-Path $finalPath "SETUP.md") -Force
Copy-Item -Path $productManifestPath -Destination (Join-Path $finalPath "MeetingRecorder.product.json") -Force
Set-Content -Path (Join-Path $finalPath "portable.mode") -Value "portable" -NoNewline
Set-Content -Path (Join-Path $finalPath "bundle-mode.txt") -Value $bundleMode -NoNewline
Copy-Item -Path $modelCatalogSourcePath -Destination (Join-Path $finalPath "model-catalog.json") -Force

if (Test-Path $appAssetPath) {
    Copy-Item -Path $appAssetPath -Destination (Join-Path $finalPath "MeetingRecorder.ico") -Force
}

Copy-Item -Path (Join-Path $workerTemp "*") -Destination $finalPath -Recurse -Force
Copy-SherpaDirectMlRuntimeIfAvailable -SourceRoot $directMlSherpaRuntimePath -DestinationRoot $finalPath

Assert-LooseFileWpfShellBundleLayout -BundleRoot $finalPath

$bundleLayout = [ordered]@{
    formatVersion          = 1
    layoutVersion          = 2
    stableExecutableFiles  = @(
        "MeetingRecorder.App.exe",
        "AppPlatform.Deployment.Cli.exe",
        "MeetingRecorder.ProcessingWorker.exe"
    )
}
$bundleLayout |
    ConvertTo-Json -Depth 4 |
    Set-Content -Path (Join-Path $finalPath "bundle-layout.json") -Encoding UTF8

$bundleIntegrityManifest = [ordered]@{
    formatVersion = 1
    requiredFiles = @(
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "bundle-layout.json"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "MeetingRecorder.App.exe"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "MeetingRecorder.App.dll"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "MeetingRecorder.App.deps.json"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "MeetingRecorder.App.runtimeconfig.json"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "AppPlatform.Deployment.Cli.exe"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "MeetingRecorder.ProcessingWorker.exe"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "MeetingRecorder.ProcessingWorker.dll"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "MeetingRecorder.ProcessingWorker.deps.json"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "MeetingRecorder.ProcessingWorker.runtimeconfig.json"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "MeetingRecorder.Core.dll"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "MeetingRecorder.product.json"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "model-catalog.json"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "Run-MeetingRecorder.cmd"),
        (New-BundleIntegrityEntry -BundleRoot $finalPath -RelativePath "Launch-MeetingRecorder-AfterInstall.vbs")
    )
}
$bundleIntegrityManifest |
    ConvertTo-Json -Depth 6 |
    Set-Content -Path (Join-Path $finalPath "bundle-integrity.json") -Encoding UTF8

$releaseSourceMetadata = Get-ReleaseSourceMetadata -RepoRoot $repoRoot
$releaseSourceMetadata |
    ConvertTo-Json -Depth 4 |
    Set-Content -Path (Join-Path $finalPath "release-source.json") -Encoding UTF8

try {
    & (Join-Path $PSScriptRoot "Clear-VerifiedPublishIntermediates.ps1") -OutputRoot $outputPath
}
catch {
    Write-Warning "Publish intermediates were retained because verification or cleanup failed: $($_.Exception.Message)"
}

Write-Host "Portable publish assembled at $finalPath"
}
finally {
    $publishLock.Dispose()
}
