param(
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$userProfile = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
if ([string]::IsNullOrWhiteSpace($userProfile)) { throw 'User profile path is unavailable.' }
$testRuntimeParent = Join-Path $userProfile ".meeting-recorder-test"
New-Item -ItemType Directory -Force -Path $testRuntimeParent | Out-Null
if (((Get-Item -LiteralPath (Split-Path -Parent $testRuntimeParent) -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    ((Get-Item -LiteralPath $testRuntimeParent -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw "Test runtime parent must not be a reparse point: $testRuntimeParent"
}
$resolvedTestRuntimeParent = (Resolve-Path -LiteralPath $testRuntimeParent).Path

function Remove-TestRuntimeTree {
    param([string]$Path)

    # Windows PowerShell's Remove-Item can fail on long test fixture paths.
    # Walk extended-length paths explicitly, and never follow reparse points.
    $extended = if ($Path.StartsWith('\\')) { '\\?\UNC\' + $Path.Substring(2) } else { '\\?\' + $Path }
    $pending = New-Object 'System.Collections.Generic.Stack[object]'
    $pending.Push([pscustomobject]@{ Path = $extended; Visited = $false })
    while ($pending.Count -gt 0) {
        $entry = $pending.Pop()
        $attributes = [IO.File]::GetAttributes($entry.Path)
        $isDirectory = ($attributes -band [IO.FileAttributes]::Directory) -ne 0
        if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            if ($isDirectory) { [IO.Directory]::Delete($entry.Path, $false) }
            else { [IO.File]::Delete($entry.Path) }
        }
        elseif ($isDirectory -and -not $entry.Visited) {
            $pending.Push([pscustomobject]@{ Path = $entry.Path; Visited = $true })
            foreach ($child in [IO.Directory]::EnumerateFileSystemEntries($entry.Path)) {
                $pending.Push([pscustomobject]@{ Path = $child; Visited = $false })
            }
        }
        elseif ($isDirectory) {
            [IO.Directory]::Delete($entry.Path, $false)
        }
        else {
            if (($attributes -band [IO.FileAttributes]::ReadOnly) -ne 0) {
                [IO.File]::SetAttributes($entry.Path, [IO.FileAttributes]([int]$attributes -band (-bnot [int][IO.FileAttributes]::ReadOnly)))
            }
            [IO.File]::Delete($entry.Path)
        }
    }
}

function Remove-OwnedTestRuntime {
    param([string]$Path)

    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            if (-not (Test-Path -LiteralPath $Path)) { return }
            $resolved = (Resolve-Path -LiteralPath $Path).Path
            if ($resolved -ne $Path -or (Split-Path -Parent $resolved) -ne $resolvedTestRuntimeParent -or
                ((Get-Item -LiteralPath $resolved -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Test runtime is outside its expected parent or is a reparse point.'
            }
            Remove-TestRuntimeTree -Path $resolved
            return
        }
        catch {
            if ($attempt -eq 3) { Write-Warning "Could not remove test runtime '$Path': $_" }
            else { Start-Sleep -Milliseconds 500 }
        }
    }
}

# A killed process cannot run finally. On a later invocation, reclaim only old
# directories created by this script whose exclusive owner lock is no longer held.
function Remove-StaleTestRuntimes {
    foreach ($candidate in Get-ChildItem -LiteralPath $testRuntimeParent -Directory -Force) {
        if ($candidate.Name -cnotmatch '^([0-9a-f]{16}|[0-9a-f]{32})$' -or
            ($candidate.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            continue
        }

        $markerPath = Join-Path $candidate.FullName '.meeting-recorder-test-run'
        if (-not (Test-Path -LiteralPath $markerPath -PathType Leaf)) { continue }
        $marker = Get-Item -LiteralPath $markerPath -Force -ErrorAction SilentlyContinue
        if ($null -eq $marker -or ($marker.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $marker.LastWriteTimeUtc -gt [DateTime]::UtcNow.AddDays(-1)) { continue }

        try {
            $staleLock = [IO.File]::Open($markerPath, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        }
        catch [IO.IOException] { continue }
        catch [UnauthorizedAccessException] { continue }
        $staleLock.Dispose()

        Remove-OwnedTestRuntime -Path $candidate.FullName
    }
}
Remove-StaleTestRuntimes

$testRuntimeRoot = Join-Path $testRuntimeParent ([guid]::NewGuid().ToString("N").Substring(0, 16))
New-Item -ItemType Directory -Path $testRuntimeRoot | Out-Null
$runLockPath = Join-Path $testRuntimeRoot '.meeting-recorder-test-run'
$runLock = [IO.File]::Open($runLockPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
$originalTemp = $env:TEMP
$originalTmp = $env:TMP

# Windows endpoint protection can quarantine deliberately fake .exe payloads
# under shared system Temp. Installer tests keep their GUID-scoped fixtures in
# this non-source-controlled runtime root for this script invocation only.
$env:TEMP = $testRuntimeRoot
$env:TMP = $testRuntimeRoot

function Invoke-DotnetStep {
    param(
        [string[]]$Arguments
    )

    Write-Host ""
    Write-Host ("dotnet " + ($Arguments -join " "))
    & dotnet @Arguments

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet command failed: dotnet $($Arguments -join ' ')"
    }
}

try {
    Invoke-DotnetStep -Arguments @("build-server", "shutdown")
    Invoke-DotnetStep -Arguments @("build", (Join-Path $repoRoot "src\MeetingRecorder.Core\MeetingRecorder.Core.csproj"), "-c", $Configuration, "-p:RestoreIgnoreFailedSources=true", "-p:NuGetAudit=false", "-v", "minimal")
    Invoke-DotnetStep -Arguments @("build", (Join-Path $repoRoot "src\MeetingRecorder.App\MeetingRecorder.App.csproj"), "-c", $Configuration, "-p:RestoreIgnoreFailedSources=true", "-p:NuGetAudit=false", "-v", "minimal")
    Invoke-DotnetStep -Arguments @("build", (Join-Path $repoRoot "src\MeetingRecorder.ProcessingWorker\MeetingRecorder.ProcessingWorker.csproj"), "-c", $Configuration, "-p:RestoreIgnoreFailedSources=true", "-p:NuGetAudit=false", "-v", "minimal")
    Invoke-DotnetStep -Arguments @("build", (Join-Path $repoRoot "src\MeetingRecorder.Installer\MeetingRecorder.Installer.csproj"), "-c", $Configuration, "-p:RestoreIgnoreFailedSources=true", "-p:NuGetAudit=false", "-v", "minimal")
    Invoke-DotnetStep -Arguments @("build", (Join-Path $repoRoot "tests\MeetingRecorder.Core.Tests\MeetingRecorder.Core.Tests.csproj"), "-c", $Configuration, "-p:RestoreIgnoreFailedSources=true", "-p:NuGetAudit=false", "-v", "minimal")
    Invoke-DotnetStep -Arguments @("build", (Join-Path $repoRoot "tests\MeetingRecorder.IntegrationTests\MeetingRecorder.IntegrationTests.csproj"), "-c", $Configuration, "-p:RestoreIgnoreFailedSources=true", "-p:NuGetAudit=false", "-v", "minimal")
    Invoke-DotnetStep -Arguments @("test", (Join-Path $repoRoot "tests\MeetingRecorder.Core.Tests\MeetingRecorder.Core.Tests.csproj"), "-c", $Configuration, "--no-build", "--no-restore", "-p:NuGetAudit=false", "-v", "minimal")
    Invoke-DotnetStep -Arguments @("test", (Join-Path $repoRoot "tests\MeetingRecorder.IntegrationTests\MeetingRecorder.IntegrationTests.csproj"), "-c", $Configuration, "--no-build", "--no-restore", "-p:NuGetAudit=false", "-v", "minimal")
    Write-Host ""
    Write-Host "Using isolated test runtime root: $testRuntimeRoot"
    Write-Host "Full clean build and test pass completed successfully."
}
finally {
    try {
        & dotnet build-server shutdown
        if ($LASTEXITCODE -ne 0) { Write-Warning 'Could not stop the .NET build servers after testing.' }
    }
    catch {
        Write-Warning "Could not stop the .NET build servers after testing: $_"
    }
    $env:TEMP = $originalTemp
    $env:TMP = $originalTmp
    $runLock.Dispose()
    Remove-OwnedTestRuntime -Path $testRuntimeRoot
    Remove-StaleTestRuntimes
}
