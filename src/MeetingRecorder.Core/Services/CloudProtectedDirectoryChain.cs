using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MeetingRecorder.Core.Services;

// Pin every ancestor against rename/deletion while paths are used. Cloud
// placeholder directories are accepted only inside a configured OneDrive
// root; junctions and other reparse points are rejected by Cloud Files state.
internal sealed class CloudProtectedDirectoryChain : IDisposable
{
    private readonly List<SafeFileHandle> _handles;
    private CloudProtectedDirectoryChain(List<SafeFileHandle> handles) => _handles = handles;

    internal static CloudProtectedDirectoryChain Open(string allowedRoot, string directory)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(allowedRoot) || !Path.IsPathFullyQualified(directory))
            throw new IOException("Protected directory is outside its configured root.");
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(allowedRoot));
        var normalizedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!string.Equals(normalizedRoot, normalizedDirectory, StringComparison.OrdinalIgnoreCase) &&
            !MeetingRecoverySourceInspector.InputsWithinRoots([normalizedDirectory], [normalizedRoot]))
            throw new IOException("Protected directory is outside its configured root.");
        using var visibility = CloudPlaceholderVisibility.Enter();
        if (!visibility.Available) throw new IOException("Cloud directory metadata is unavailable.");
        var target = Path.GetFullPath(directory);
        var root = Path.GetPathRoot(target) ?? throw new IOException("Protected directory has no volume root.");
        var relative = Path.GetRelativePath(root, target);
        var parts = relative == "." ? Array.Empty<string>() : relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(part => part is "." or "..")) throw new IOException("Protected directory path is invalid.");
        var handles = new List<SafeFileHandle>();
        try
        {
            var current = root;
            Add(current);
            foreach (var part in parts)
            {
                current = Path.Combine(current, part);
                Add(current);
            }
            return new CloudProtectedDirectoryChain(handles);
        }
        catch
        {
            foreach (var handle in handles) handle.Dispose();
            throw;
        }

        void Add(string path)
        {
            // Attribute-only opens do not participate in Windows sharing
            // checks, so they do not prevent a rename of this directory.
            const uint listDirectory = 0x1, readAttributes = 0x80, openExisting = 3, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
            var handle = CreateFile(ImportedOwnedRestage.ToExtendedPath(path), listDirectory | readAttributes, (uint)FileShare.ReadWrite, IntPtr.Zero, openExisting,
                openReparsePoint | backupSemantics, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException("Protected directory is unavailable.", new Win32Exception(error));
            }
            if (!CloudPublicationState.IsSafeDirectory(handle, IsAtOrInside(path,
                    [Environment.GetEnvironmentVariable("OneDrive"), Environment.GetEnvironmentVariable("OneDriveCommercial"),
                     Environment.GetEnvironmentVariable("OneDriveConsumer")])))
            {
                handle.Dispose();
                throw new IOException("Protected directory is redirected or unavailable.");
            }
            handles.Add(handle);
        }
    }

    public void Dispose()
    {
        for (var i = _handles.Count - 1; i >= 0; i--) _handles[i].Dispose();
    }

    internal static bool IsAtOrInside(string path, IEnumerable<string?> roots)
    {
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            try
            {
                var canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                var canonicalPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (string.Equals(canonicalRoot, canonicalPath, StringComparison.OrdinalIgnoreCase) ||
                    MeetingRecoverySourceInspector.InputsWithinRoots([canonicalPath], [canonicalRoot])) return true;
            }
            catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { }
        }
        return false;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
}
