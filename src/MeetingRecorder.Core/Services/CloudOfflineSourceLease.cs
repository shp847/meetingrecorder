using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MeetingRecorder.Core.Services;

// Opens the placeholder itself, never its data stream, and blocks competing
// writes and renames while its content is checked separately.
internal sealed class CloudOfflineSourceLease : ICloudHydrationSource
{
    internal enum PinState { Unavailable, Unspecified, Pinned, Unpinned }
    private readonly SafeFileHandle _handle;
    private readonly CloudProtectedDirectoryChain _parents;
    private readonly FileInfoNative _initial;
    private readonly bool _wasUnpinned;
    internal string Identity => $"{_initial.VolumeSerialNumber:X8}:{_initial.FileIndexHigh:X8}{_initial.FileIndexLow:X8}";
    internal long LastWriteUtcTicks => DateTime.FromFileTimeUtc(((long)(uint)_initial.LastWriteTime.dwHighDateTime << 32) |
        (uint)_initial.LastWriteTime.dwLowDateTime).Ticks;
    string ICloudEvidenceGuard.Identity => Identity;
    long ICloudEvidenceGuard.Length => checked((long)(((ulong)_initial.FileSizeHigh << 32) | _initial.FileSizeLow));
    bool ICloudEvidenceGuard.WasUnpinned => _wasUnpinned;
    bool ICloudEvidenceGuard.IsStillSynced() => IsStillSynced();
    long ICloudHydrationSource.LastWriteUtcTicks => LastWriteUtcTicks;
    bool ICloudHydrationSource.IsCurrentlyUnpinned => CurrentPinState() == PinState.Unpinned;
    bool ICloudHydrationSource.IsCurrentlyUnpinnedOrUnspecified => CurrentPinState() is PinState.Unpinned or PinState.Unspecified;
    bool ICloudHydrationSource.TryGetAllocatedBytes(out long bytes) => TryGetAllocatedBytes(out bytes);

    private CloudOfflineSourceLease(SafeFileHandle handle, CloudProtectedDirectoryChain parents, FileInfoNative initial, bool wasUnpinned)
    { _handle = handle; _parents = parents; _initial = initial; _wasUnpinned = wasUnpinned; }

    internal static bool IsEligible(bool configuredRoot, uint attributes, uint state, uint links)
    {
        const uint placeholder = 0x1, inSync = 0x8;
        return configuredRoot && (attributes & (uint)FileAttributes.Directory) == 0 &&
            (attributes & (uint)FileAttributes.ReparsePoint) != 0 && state != uint.MaxValue &&
            (state & (placeholder | inSync)) == (placeholder | inSync) && links == 1;
    }

    internal static CloudOfflineSourceLease Open(string path)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path) ||
            !OneDriveAudioRetention.IsUnderConfiguredRoot(path) || !TranscriptFirstRetention.IsOwnedPath(path))
            throw new IOException("Cloud source path is unavailable.");
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full) ?? throw new IOException("Cloud source parent is unavailable.");
        CloudProtectedDirectoryChain? parents = null;
        SafeFileHandle? handle = null;
        using var visibility = CloudPlaceholderVisibility.Enter();
        if (!visibility.Available) throw new IOException("Cloud metadata is unavailable.");
        try
        {
            parents = CloudProtectedDirectoryChain.Open(parent, parent);
            const uint readData = 0x1, readAttributes = 0x80, openExisting = 3;
            const uint noRecall = 0x00100000, openReparse = 0x00200000;
            handle = CreateFile(ImportedOwnedRestage.ToExtendedPath(full), readData | readAttributes, (uint)FileShare.Read, IntPtr.Zero,
                openExisting, noRecall | openReparse, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException("Cloud source metadata is unavailable.", new Win32Exception(Marshal.GetLastWin32Error()));
            if (!ReadState(handle, out var initial, out var attributes) || initial.FileIndexHigh == 0 && initial.FileIndexLow == 0)
                throw new IOException("Cloud source is not verified and synced.");
            var lease = new CloudOfflineSourceLease(handle, parents, initial, (attributes & 0x00100000) != 0);
            handle = null; parents = null;
            return lease;
        }
        finally { handle?.Dispose(); parents?.Dispose(); }
    }

    internal bool IsStillSynced()
    {
        using var visibility = CloudPlaceholderVisibility.Enter();
        if (!visibility.Available || _handle.IsClosed || !ReadState(_handle, out var current, out _)) return false;
        return current.VolumeSerialNumber == _initial.VolumeSerialNumber && current.FileIndexHigh == _initial.FileIndexHigh &&
            current.FileIndexLow == _initial.FileIndexLow && current.FileSizeHigh == _initial.FileSizeHigh &&
            current.FileSizeLow == _initial.FileSizeLow && current.LastWriteTime.dwHighDateTime == _initial.LastWriteTime.dwHighDateTime &&
            current.LastWriteTime.dwLowDateTime == _initial.LastWriteTime.dwLowDateTime;
    }

    internal PinState CurrentPinState()
    {
        using var visibility = CloudPlaceholderVisibility.Enter();
        if (!visibility.Available || _handle.IsClosed || !ReadState(_handle, out var current, out var attributes) ||
            current.VolumeSerialNumber != _initial.VolumeSerialNumber || current.FileIndexHigh != _initial.FileIndexHigh ||
            current.FileIndexLow != _initial.FileIndexLow || current.FileSizeHigh != _initial.FileSizeHigh ||
            current.FileSizeLow != _initial.FileSizeLow || current.LastWriteTime.dwHighDateTime != _initial.LastWriteTime.dwHighDateTime ||
            current.LastWriteTime.dwLowDateTime != _initial.LastWriteTime.dwLowDateTime) return PinState.Unavailable;
        var pinned = (attributes & 0x00080000) != 0;
        var unpinned = (attributes & 0x00100000) != 0;
        return pinned && unpinned ? PinState.Unavailable : pinned ? PinState.Pinned : unpinned ? PinState.Unpinned : PinState.Unspecified;
    }

    // Allocation is read from the guarded placeholder handle, not from a path
    // that could have been replaced. Recheck identity and sync around it.
    internal bool TryGetAllocatedBytes(out long bytes)
    {
        bytes = 0;
        try
        {
            if (!IsStillSynced()) return false;
            var observed = ImportedOwnedRestage.GetAllocatedBytes(_handle);
            if (!IsStillSynced() || observed < 0) return false;
            bytes = observed;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or ObjectDisposedException)
        { return false; }
    }

    private static bool ReadState(SafeFileHandle handle, out FileInfoNative info, out uint attributes)
    {
        info = default;
        attributes = 0;
        try
        {
            if (!GetFileInformationByHandle(handle, out info) ||
                !GetFileInformationByHandleEx(handle, 9, out var tag, 8)) return false;
            var state = CfGetPlaceholderStateFromAttributeTag(tag.Attributes, tag.ReparseTag);
            attributes = tag.Attributes;
            return IsEligible(true, tag.Attributes, state, info.NumberOfLinks);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return false; }
    }

    public void Dispose() { _handle.Dispose(); _parents.Dispose(); }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo { public uint Attributes; public uint ReparseTag; }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out AttributeTagInfo info, uint size);
    [DllImport("cldapi.dll")]
    private static extern uint CfGetPlaceholderStateFromAttributeTag(uint attributes, uint reparseTag);
}
