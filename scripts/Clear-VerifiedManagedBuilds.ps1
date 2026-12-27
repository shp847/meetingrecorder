param(
    [Parameter(Mandatory = $true)][string]$RepositoryRoot,
    [Parameter(Mandatory = $true)][string]$BundleRoot,
    [Parameter(Mandatory = $true)][string]$ReleaseZip,
    [ValidateRange(1, 4096)][int]$MaximumFiles = 2048
)

# Retire only exact binary duplicates inside explicitly owned, unlocked build
# scratch. The final package remains authoritative; unknown files stay put.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\')
$artifacts = Join-Path $repo '.artifacts'
$managed = Join-Path $artifacts 'managed-builds'
$publish = Join-Path $artifacts 'publish'
$installers = Join-Path $artifacts 'installer'
$bundle = [IO.Path]::GetFullPath($BundleRoot).TrimEnd('\')
$zip = [IO.Path]::GetFullPath($ReleaseZip)
if (-not $bundle.StartsWith($publish + '\', [StringComparison]::OrdinalIgnoreCase) -or
    -not $zip.StartsWith($installers + '\', [StringComparison]::OrdinalIgnoreCase) -or
    -not $zip.EndsWith('.zip', [StringComparison]::OrdinalIgnoreCase) -or
    -not (Test-Path -LiteralPath $zip -PathType Leaf) -or
    -not (Test-Path -LiteralPath $managed -PathType Container) -or
    -not (Test-Path -LiteralPath $bundle -PathType Container)) {
    Write-Host 'No verified managed build cleanup is available.'
    return
}

function Test-OrdinaryDirectoryChain([string]$Path, [string]$Boundary) {
    $current = [IO.Path]::GetFullPath($Path)
    $limit = [IO.Path]::GetFullPath($Boundary).TrimEnd('\')
    if ($current -ne $limit -and -not $current.StartsWith($limit + '\', [StringComparison]::OrdinalIgnoreCase)) { return $false }
    while ($true) {
        $item = Get-Item -LiteralPath $current -Force -ErrorAction Stop
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return $false }
        if ($current -eq $limit) { return $true }
        $current = [IO.Path]::GetDirectoryName($current)
        if ([string]::IsNullOrEmpty($current)) { return $false }
    }
}

function Get-OrdinaryFiles([string]$Root) {
    $stack = New-Object 'System.Collections.Generic.Stack[string]'
    $stack.Push($Root)
    while ($stack.Count -gt 0) {
        $directory = $stack.Pop()
        foreach ($item in Get-ChildItem -LiteralPath $directory -Force -ErrorAction Stop) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            if ($item.PSIsContainer) { $stack.Push($item.FullName) }
            else { $item }
        }
    }
}

function Get-Sha256([string]$Path) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '') }
    finally { $hash.Dispose(); $stream.Dispose() }
}

if (-not (Test-OrdinaryDirectoryChain $managed $repo) -or -not (Test-OrdinaryDirectoryChain $bundle $repo) -or
    -not (Test-OrdinaryDirectoryChain ([IO.Path]::GetDirectoryName($zip)) $repo)) {
    throw 'Managed cleanup roots are unavailable or redirected.'
}
$integrityPath = Join-Path $bundle 'bundle-integrity.json'
$sourcePath = Join-Path $bundle 'release-source.json'
if (-not (Test-Path -LiteralPath $integrityPath -PathType Leaf) -or
    -not (Test-Path -LiteralPath $sourcePath -PathType Leaf) -or
    ((Get-Item -LiteralPath $integrityPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    ((Get-Item -LiteralPath $sourcePath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Retained package verification metadata is unavailable.'
}
$integrity = Get-Content -LiteralPath $integrityPath -Raw | ConvertFrom-Json
$source = Get-Content -LiteralPath $sourcePath -Raw | ConvertFrom-Json
if ($integrity.formatVersion -ne 1 -or @($integrity.requiredFiles).Count -eq 0 -or
    $source.gitCommit -notmatch '^[a-fA-F0-9]{40}$') { throw 'Retained package metadata is invalid.' }
foreach ($entry in $integrity.requiredFiles) {
    if ([string]::IsNullOrWhiteSpace($entry.relativePath) -or [IO.Path]::IsPathRooted($entry.relativePath)) { throw 'Invalid package entry.' }
    $path = [IO.Path]::GetFullPath((Join-Path $bundle $entry.relativePath))
    if (-not $path.StartsWith($bundle + '\', [StringComparison]::OrdinalIgnoreCase) -or
        -not (Test-Path -LiteralPath $path -PathType Leaf) -or
        -not (Test-OrdinaryDirectoryChain ([IO.Path]::GetDirectoryName($path)) $bundle)) { throw 'Package entry is unavailable.' }
    $item = Get-Item -LiteralPath $path -Force
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -ne $entry.lengthBytes -or
        (Get-Sha256 $path) -ne $entry.sha256) { throw 'Retained package integrity check failed.' }
}

if (-not ('ManagedBuildDuplicate' -as [type])) {
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$compileArgs = @{}
if ($PSVersionTable.PSEdition -ne 'Core') { $compileArgs.ReferencedAssemblies = @('System.IO.Compression', 'System.IO.Compression.FileSystem') }
Add-Type @compileArgs -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

public static class ManagedBuildDuplicate
{
    const uint Read = 0x80000000, Delete = 0x00010000, Attributes = 0x80;
    const uint OpenReparse = 0x00200000, NoRecall = 0x00100000, BackupSemantics = 0x02000000;
    [StructLayout(LayoutKind.Sequential)]
    struct Info {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, High, Low, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info info);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte value, int size);

    static string Extended(string path) {
        string full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        if (full.StartsWith(@"\\.\", StringComparison.Ordinal)) throw new IOException("Device path.");
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
    }
    static SafeFileHandle Open(string path, uint access, uint share, bool directory) {
        var h = CreateFileW(Extended(path), access, share, IntPtr.Zero, 3,
            OpenReparse | NoRecall | (directory ? BackupSemantics : 0), IntPtr.Zero);
        Info i;
        if (h.IsInvalid || !GetFileInformationByHandle(h, out i) ||
            (i.Attributes & 0x400) != 0 || ((i.Attributes & 0x10) != 0) != directory ||
            (!directory && i.Links != 1)) { h.Dispose(); throw new IOException("Unsafe or unavailable file."); }
        return h;
    }
    static void HoldDirectories(string boundary, string parent, List<SafeFileHandle> held) {
        string root = Path.GetFullPath(boundary).TrimEnd('\\');
        string current = Path.GetFullPath(parent).TrimEnd('\\');
        if (!current.Equals(root, StringComparison.OrdinalIgnoreCase) &&
            !current.StartsWith(root + @"\", StringComparison.OrdinalIgnoreCase)) throw new IOException("Outside boundary.");
        var chain = new Stack<string>();
        while (!current.Equals(root, StringComparison.OrdinalIgnoreCase)) {
            chain.Push(current);
            current = Path.GetDirectoryName(current);
            if (String.IsNullOrEmpty(current)) throw new IOException("Missing boundary.");
        }
        chain.Push(root);
        while (chain.Count > 0) held.Add(Open(chain.Pop(), Attributes, 3, true));
    }
    static bool Equal(byte[] a, byte[] b) {
        if (a.Length != b.Length) return false;
        int diff = 0; for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }
    static bool ArchiveContains(ZipArchive archive, string name, long expectedLength, byte[] expected, SHA256 sha) {
        ZipArchiveEntry match = null;
        foreach (var entry in archive.Entries) {
            if (!entry.FullName.Replace('/', '\\').Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (match != null) return false;
            match = entry;
        }
        if (match == null || match.Length != expectedLength) return false;
        using (var stream = match.Open()) return Equal(expected, sha.ComputeHash(stream));
    }
    static bool ArchiveMatchesFile(ZipArchive archive, string name, string path, SHA256 sha) {
        using (var handle = Open(path, Read | Attributes, 1, false))
        using (var stream = new FileStream(handle, FileAccess.Read)) {
            if (stream.Length > 1024 * 1024) return false;
            return ArchiveContains(archive, name, stream.Length, sha.ComputeHash(stream), sha);
        }
    }
    public static bool RetireIfIdentical(string candidate, string repositoryRoot, string retained, string scratchRoot,
        byte[] expectedMarkerHash, string bundleRoot, string zipPath) {
        var directories = new List<SafeFileHandle>();
        try {
            HoldDirectories(repositoryRoot, Path.GetDirectoryName(candidate), directories);
            HoldDirectories(repositoryRoot, Path.GetDirectoryName(retained), directories);
            HoldDirectories(repositoryRoot, Path.GetDirectoryName(zipPath), directories);
            // Acquire the live-build lock only after pinning every parent directory.
            // Validate the marker through a held, no-follow handle under those parents.
            using (var lockHandle = Open(Path.Combine(scratchRoot, ".active.lock"), Read | Attributes, 0, false))
            using (var markerHandle = Open(Path.Combine(scratchRoot, ".managed-build.json"), Read | Attributes, 1, false))
            using (var left = Open(candidate, Read | Delete | Attributes, 1, false))
            using (var right = Open(retained, Read | Attributes, 1, false))
            using (var zipHandle = Open(zipPath, Read | Attributes, 1, false)) {
                Info a, b;
                if (!GetFileInformationByHandle(left, out a) || !GetFileInformationByHandle(right, out b) ||
                    (a.Volume == b.Volume && a.IndexHigh == b.IndexHigh && a.IndexLow == b.IndexLow) ||
                    a.High != b.High || a.Low != b.Low) return false;
                using (var l = new FileStream(left, FileAccess.Read))
                using (var r = new FileStream(right, FileAccess.Read))
                using (var marker = new FileStream(markerHandle, FileAccess.Read))
                using (var zipStream = new FileStream(zipHandle, FileAccess.Read))
                using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Read))
                using (var sha = SHA256.Create()) {
                    if (l.Length > 1024L * 1024 * 1024) return false;
                    byte[] observedMarkerHash = sha.ComputeHash(marker);
                    if (expectedMarkerHash == null || expectedMarkerHash.Length != observedMarkerHash.Length) return false;
                    if (!Equal(observedMarkerHash, expectedMarkerHash)) return false;
                    byte[] x = sha.ComputeHash(l), y = sha.ComputeHash(r);
                    string root = Path.GetFullPath(bundleRoot).TrimEnd('\\') + @"\";
                    string fullRetained = Path.GetFullPath(retained);
                    if (!fullRetained.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !Equal(x, y) ||
                        !ArchiveContains(archive, @"MeetingRecorder\" + fullRetained.Substring(root.Length), l.Length, x, sha) ||
                        !ArchiveMatchesFile(archive, @"MeetingRecorder\bundle-integrity.json", Path.Combine(bundleRoot, "bundle-integrity.json"), sha) ||
                        !ArchiveMatchesFile(archive, @"MeetingRecorder\release-source.json", Path.Combine(bundleRoot, "release-source.json"), sha)) return false;
                    byte disposition = 1;
                    return SetFileInformationByHandle(l.SafeFileHandle, 4, ref disposition, 1);
                }
            }
        }
        catch (IOException) { return false; }
        catch (InvalidDataException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        finally { for (int i = directories.Count - 1; i >= 0; i--) directories[i].Dispose(); }
    }
}
'@
}

$watch = [Diagnostics.Stopwatch]::StartNew()
$lookup = @{}
foreach ($file in Get-OrdinaryFiles $bundle) {
    if ($watch.Elapsed.TotalSeconds -ge 30) { break }
    if ($file.Extension -notin @('.dll', '.pdb', '.exe')) { continue }
    $key = $file.Name.ToUpperInvariant() + ':' + $file.Length
    if (-not $lookup.ContainsKey($key)) { $lookup[$key] = New-Object 'System.Collections.Generic.List[string]' }
    $lookup[$key].Add($file.FullName)
}
$removed = 0
foreach ($scratch in Get-ChildItem -LiteralPath $managed -Directory -Force | Sort-Object Name) {
    if ($removed -ge $MaximumFiles -or $watch.Elapsed.TotalSeconds -ge 30) { break }
    if (($scratch.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $scratch.Name -cnotmatch '^[a-f0-9]{32}$') { continue }
    $marker = Join-Path $scratch.FullName '.managed-build.json'
    $lockPath = Join-Path $scratch.FullName '.active.lock'
    if (-not (Test-Path -LiteralPath $marker -PathType Leaf) -or -not (Test-Path -LiteralPath $lockPath -PathType Leaf)) { continue }
    try {
        if (((Get-Item -LiteralPath $marker -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            ((Get-Item -LiteralPath $lockPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
        $markerStream = [IO.File]::Open($marker, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        $markerReader = New-Object IO.BinaryReader($markerStream)
        try { $markerBytes = $markerReader.ReadBytes(16385) } finally { $markerReader.Dispose() }
        if ($markerBytes.Length -gt 16384) { continue }
        $owner = [Text.Encoding]::UTF8.GetString($markerBytes).TrimStart([char]0xfeff) | ConvertFrom-Json
        $markerSha = [Security.Cryptography.SHA256]::Create()
        try { $markerHash = $markerSha.ComputeHash($markerBytes) } finally { $markerSha.Dispose() }
        if ($owner.version -ne 1 -or $owner.id -cne $scratch.Name -or $owner.kind -cne 'release-intermediate' -or
            $owner.repository -ine $repo) { continue }
            foreach ($name in @('bin', 'obj')) {
                $folder = Join-Path $scratch.FullName $name
                if (-not (Test-Path -LiteralPath $folder -PathType Container) -or
                    -not (Test-OrdinaryDirectoryChain $folder $scratch.FullName)) { continue }
                foreach ($file in Get-OrdinaryFiles $folder) {
                    if ($removed -ge $MaximumFiles -or $watch.Elapsed.TotalSeconds -ge 30) { break }
                    if ($file.Extension -notin @('.dll', '.pdb', '.exe')) { continue }
                    $key = $file.Name.ToUpperInvariant() + ':' + $file.Length
                    if (-not $lookup.ContainsKey($key)) { continue }
                    foreach ($retained in $lookup[$key]) {
                        if ([ManagedBuildDuplicate]::RetireIfIdentical($file.FullName, $repo, $retained, $scratch.FullName, $markerHash, $bundle, $zip)) {
                            $removed++; break
                        }
                    }
                }
            }
    }
    catch [IO.IOException] { continue }
    catch [UnauthorizedAccessException] { continue }
    catch [ArgumentException] { continue }
    catch [System.Management.Automation.RuntimeException] { continue }
}
Write-Host ("Removed {0} verified duplicate managed build file(s)." -f $removed)
