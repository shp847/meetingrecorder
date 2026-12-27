using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MeetingRecorder.Core.Services;

// Opens a fully local transcript without recalling cloud-only bytes. A
// no-follow metadata handle authenticates the Cloud Files state and pins the
// file while a second no-recall data handle reads that same file identity.
internal sealed class CloudTranscriptReadLease : IDisposable, IAsyncDisposable
{
    private readonly SafeFileHandle _metadata;
    private readonly CloudProtectedDirectoryChain _parents;
    private readonly FileInfoNative _initial;
    private readonly bool _inOneDrive;
    private int _disposed;
    internal FileStream Content { get; }

    private CloudTranscriptReadLease(SafeFileHandle metadata, FileStream content, CloudProtectedDirectoryChain parents,
        FileInfoNative initial, bool inOneDrive)
    { _metadata = metadata; Content = content; _parents = parents; _initial = initial; _inOneDrive = inOneDrive; }

    internal static CloudTranscriptReadLease Open(string path, string root)
    {
        using var visibility = CloudPlaceholderVisibility.Enter();
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(root) ||
            !visibility.Available ||
            !MeetingRecoverySourceInspector.InputsWithinRoots([path], [root]) || !TranscriptFirstRetention.IsOwnedPath(path) ||
            !CloudFileStorageOptimizer.IsLocalContentReadable(path)) throw new IOException("Transcript content is unavailable locally.");
        var parent = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new IOException("Transcript parent is unavailable.");
        CloudProtectedDirectoryChain? parents = null;
        SafeFileHandle? metadata = null, content = null;
        try
        {
            parents = CloudProtectedDirectoryChain.Open(root, parent);
            const uint readData = 0x1, readAttributes = 0x80, genericRead = 0x80000000, openExisting = 3;
            const uint noRecall = 0x00100000, openReparse = 0x00200000;
            var full = ImportedOwnedRestage.ToExtendedPath(path);
            var inOneDrive = OneDriveAudioRetention.IsUnderConfiguredRoot(path);
            metadata = CreateFile(full, readData | readAttributes, (uint)FileShare.Read, IntPtr.Zero, openExisting, noRecall | openReparse, IntPtr.Zero);
            if (metadata.IsInvalid || !GetFileInformationByHandle(metadata, out var initial) || !Safe(initial) ||
                !CloudPublicationState.Query(metadata, inOneDrive).CanRead) throw new IOException("Transcript metadata is unavailable.", new Win32Exception());
            content = CreateFile(full, genericRead, (uint)FileShare.Read, IntPtr.Zero, openExisting, noRecall, IntPtr.Zero);
            if (content.IsInvalid || !GetFileInformationByHandle(content, out var actual) || !Safe(actual) || !Same(initial, actual) ||
                !CloudPublicationState.Query(content, inOneDrive).CanRead || !CloudFileStorageOptimizer.IsLocalContentReadable(path))
                throw new IOException("Transcript content changed or is unavailable.", new Win32Exception());
            var stream = new FileStream(content, FileAccess.Read, 4096, isAsync: false);
            content = null;
            var result = new CloudTranscriptReadLease(metadata, stream, parents, initial, inOneDrive);
            metadata = null; parents = null;
            return result;
        }
        finally { content?.Dispose(); metadata?.Dispose(); parents?.Dispose(); }
    }

    internal bool IsStillValid()
    {
        if (Volatile.Read(ref _disposed) != 0 || _metadata.IsClosed || Content.SafeFileHandle.IsClosed) return false;
        return GetFileInformationByHandle(_metadata, out var metadata) && Safe(metadata) && Same(_initial, metadata) &&
            GetFileInformationByHandle(Content.SafeFileHandle, out var content) && Safe(content) && Same(_initial, content) &&
            CloudPublicationState.Query(_metadata, _inOneDrive).CanRead && CloudPublicationState.Query(Content.SafeFileHandle, _inOneDrive).CanRead;
    }

    // Expiry requires a local non-cloud file or a confirmed synced cloud
    // placeholder, not merely a readable but pending OneDrive upload.
    internal bool IsDurable()
    {
        return IsStillValid() && CloudPublicationState.Query(_metadata, _inOneDrive).PublicationReady &&
            CloudPublicationState.Query(Content.SafeFileHandle, _inOneDrive).PublicationReady;
    }

    private static bool Safe(FileInfoNative info) => info.NumberOfLinks == 1 && (info.FileIndexHigh != 0 || info.FileIndexLow != 0) &&
        (info.Attributes & (uint)FileAttributes.Directory) == 0;
    private static bool Same(FileInfoNative left, FileInfoNative right) => left.VolumeSerialNumber == right.VolumeSerialNumber &&
        left.FileIndexHigh == right.FileIndexHigh && left.FileIndexLow == right.FileIndexLow && left.FileSizeHigh == right.FileSizeHigh &&
        left.FileSizeLow == right.FileSizeLow && left.LastWriteTime.dwHighDateTime == right.LastWriteTime.dwHighDateTime &&
        left.LastWriteTime.dwLowDateTime == right.LastWriteTime.dwLowDateTime;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Content.Dispose(); }
        finally { try { _metadata.Dispose(); } finally { _parents.Dispose(); } }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await Content.DisposeAsync(); }
        finally { try { _metadata.Dispose(); } finally { _parents.Dispose(); } }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
}
