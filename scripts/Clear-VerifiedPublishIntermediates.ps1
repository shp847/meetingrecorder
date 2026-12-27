param(
    [Parameter(Mandatory = $true)][string]$OutputRoot,
    [string[]]$DependencyRoots
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($OutputRoot).TrimEnd([IO.Path]::DirectorySeparatorChar)
$bundle = Join-Path $root 'MeetingRecorder'
if (-not $PSBoundParameters.ContainsKey('DependencyRoots')) {
    $DependencyRoots = @((Join-Path $env:USERPROFILE '.nuget\packages'), (Join-Path (Split-Path -Parent $PSScriptRoot) 'assets'))
}

function Get-Sha256([string]$Path) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '') }
    finally { $hash.Dispose(); $stream.Dispose() }
}

function Test-ContainedOrdinaryPath([string]$Path, [string]$Boundary) {
    $boundaryPath = [IO.Path]::GetFullPath($Boundary)
    $current = [IO.Path]::GetFullPath($Path)
    if ($current -ne $boundaryPath -and -not $current.StartsWith($boundaryPath + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { return $false }
    while ($true) {
        $item = Get-Item -LiteralPath $current -Force -ErrorAction Stop
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { return $false }
        if ($current -eq $boundaryPath) { return $true }
        $current = [IO.Path]::GetDirectoryName($current)
        if ([string]::IsNullOrWhiteSpace($current)) { return $false }
    }
}

function Test-RetainedDependency([IO.FileInfo]$File, [string]$Hash) {
    if ($File.Extension -ine '.dll') { return $false }
    foreach ($dependencyRoot in $DependencyRoots) {
        if (-not (Test-Path -LiteralPath $dependencyRoot -PathType Container) -or
            -not (Test-ContainedOrdinaryPath $dependencyRoot $dependencyRoot)) { continue }
        foreach ($candidate in Get-ChildItem -LiteralPath $dependencyRoot -Filter $File.Name -File -Recurse -Force -ErrorAction SilentlyContinue) {
            if ($candidate.Name -ine $File.Name -or $candidate.Length -ne $File.Length -or
                -not (Test-ContainedOrdinaryPath $candidate.FullName $dependencyRoot)) { continue }
            $insideStaging = @('app-temp','cli-temp','worker-temp') | Where-Object {
                $candidate.FullName.StartsWith((Join-Path $root $_) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)
            }
            if (@($insideStaging).Count -gt 0) { continue }
            if ((Get-Sha256 $candidate.FullName) -eq $Hash) { return $true }
        }
    }
    return $false
}

if (-not (Test-ContainedOrdinaryPath $bundle $root)) { throw 'Publish bundle is missing or has a reparse point.' }
$integrityPath = Join-Path $bundle 'bundle-integrity.json'
$sourcePath = Join-Path $bundle 'release-source.json'
if (-not (Test-ContainedOrdinaryPath $integrityPath $bundle) -or -not (Test-ContainedOrdinaryPath $sourcePath $bundle)) {
    throw 'Publish bundle verification files are unavailable.'
}
$integrity = Get-Content -LiteralPath $integrityPath -Raw | ConvertFrom-Json
$source = Get-Content -LiteralPath $sourcePath -Raw | ConvertFrom-Json
if ($integrity.formatVersion -ne 1 -or @($integrity.requiredFiles).Count -eq 0 -or $source.gitCommit -notmatch '^[a-fA-F0-9]{40}$') {
    throw 'Publish bundle verification metadata is invalid.'
}
foreach ($entry in $integrity.requiredFiles) {
    if ([string]::IsNullOrWhiteSpace($entry.relativePath) -or [IO.Path]::IsPathRooted($entry.relativePath)) { throw 'Invalid bundle entry.' }
    $retained = [IO.Path]::GetFullPath((Join-Path $bundle $entry.relativePath))
    if (-not (Test-ContainedOrdinaryPath $retained $bundle) -or (Get-Item -LiteralPath $retained).Length -ne $entry.lengthBytes -or
        (Get-Sha256 $retained) -ne $entry.sha256) { throw 'Publish bundle integrity check failed.' }
}

$removed = 0
foreach ($name in @('app-temp','cli-temp','worker-temp')) {
    $staging = Join-Path $root $name
    if (-not (Test-Path -LiteralPath $staging -PathType Container)) { continue }
    if (-not (Test-ContainedOrdinaryPath $staging $root)) { Write-Warning 'Skipped a staging directory with a reparse point.'; continue }
    foreach ($file in Get-ChildItem -LiteralPath $staging -File -Recurse -Force) {
        $relative = $file.FullName.Substring($staging.Length + 1)
        $retained = Join-Path $bundle $relative
        if (-not (Test-ContainedOrdinaryPath $file.FullName $staging)) { continue }
        $hash = Get-Sha256 $file.FullName
        $inBundle = (Test-Path -LiteralPath $retained -PathType Leaf) -and
            (Test-ContainedOrdinaryPath $retained $bundle) -and $file.Length -eq (Get-Item -LiteralPath $retained).Length -and
            $hash -eq (Get-Sha256 $retained)
        if (-not $inBundle -and -not (Test-RetainedDependency $file $hash)) { continue }
        Remove-Item -LiteralPath $file.FullName -Force
        $removed++
    }
    $directories = @(Get-ChildItem -LiteralPath $staging -Directory -Recurse -Force | Sort-Object { $_.FullName.Length } -Descending) + @(Get-Item -LiteralPath $staging)
    foreach ($directory in $directories) {
        if ((Test-ContainedOrdinaryPath $directory.FullName $root) -and @(Get-ChildItem -LiteralPath $directory.FullName -Force).Count -eq 0) {
            try { [IO.Directory]::Delete($directory.FullName, $false) }
            catch [IO.IOException] { }
            catch [UnauthorizedAccessException] { }
        }
    }
}
Write-Host "Removed $removed verified duplicate publish intermediate file(s)."
