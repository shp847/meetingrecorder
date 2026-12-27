using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MeetingRecorder.Core.Services;

internal static class OneDriveAudioRetention
{
    private const uint Placeholder = 1;
    private const uint InSync = 8;
    private const uint Pinned = 0x00080000;
    private const uint Unpinned = 0x00100000;
    private const uint OpenReparsePoint = 0x00200000;

    internal static bool IsUnderConfiguredRoot(string path) =>
        MeetingRecoverySourceInspector.InputsWithinRoots([path],
            [Environment.GetEnvironmentVariable("OneDrive"), Environment.GetEnvironmentVariable("OneDriveCommercial"),
                Environment.GetEnvironmentVariable("OneDriveConsumer")]);

    internal static async Task<int> ApplyAsync(IReadOnlyList<string> paths, bool delete, Action checkAdmission,
        Func<Task>? beforeDelete = null, Action<string>? report = null, string? expectedIdentity = null)
    {
        if (!OperatingSystem.IsWindows() || paths.Count == 0 || expectedIdentity is not null && paths.Count != 1) return 0;
        var handles = new List<SafeFileHandle>();
        try
        {
            foreach (var path in paths)
            {
                using var visibility = CloudPlaceholderVisibility.Enter();
                if (!visibility.Available) { report?.Invoke("placeholder-visibility-unavailable"); return 0; }
                checkAdmission();
                if (!IsUnderConfiguredRoot(path)) { report?.Invoke("outside-onedrive"); return 0; }
                const uint readAttributes = 0x80;
                const uint writeAttributes = 0x100;
                const uint deleteAccess = 0x10000;
                // Opening the reparse point for metadata avoids downloading the audio.
                var handle = CreateFile(ImportedOwnedRestage.ToExtendedPath(path), readAttributes | (delete ? deleteAccess : writeAttributes),
                    (uint)FileShare.Read, IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero);
                handles.Add(handle);
                if (handle.IsInvalid) { report?.Invoke($"open-error-{Marshal.GetLastWin32Error()}"); return 0; }
                if (!IsSynced(handle, out var attributes, report))
                {
                    if (report is not null && GetFileInformationByHandle(handle, out var sample))
                    {
                        report($"not-synced-sample-bytes-{((long)sample.FileSizeHigh << 32) | sample.FileSizeLow}");
                        report($"not-synced-sample-id-{sample.VolumeSerialNumber:X8}-{sample.FileIndexHigh:X8}{sample.FileIndexLow:X8}");
                        using var readHandle = CreateFile(ImportedOwnedRestage.ToExtendedPath(path), readAttributes, (uint)(FileShare.ReadWrite | FileShare.Delete),
                            IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero);
                        if (!readHandle.IsInvalid)
                        {
                            report(IsSynced(readHandle, out _) ? "read-handle-synced" : "read-handle-not-synced");
                            if (GetFileInformationByHandle(readHandle, out var readInfo))
                                report(sample.VolumeSerialNumber == readInfo.VolumeSerialNumber &&
                                    sample.FileIndexHigh == readInfo.FileIndexHigh && sample.FileIndexLow == readInfo.FileIndexLow
                                    ? "read-handle-same-file" : "read-handle-different-file");
                        }
                        else report("read-handle-open-failed");
                    }
                    report?.Invoke("not-synced");
                    return 0;
                }
                if (expectedIdentity is not null && (!TryGetFileIdentity(handle, out var identity) ||
                    !string.Equals(identity, expectedIdentity, StringComparison.Ordinal))) return 0;
                if ((attributes & Pinned) != 0) { report?.Invoke("pinned"); return 0; }
            }

            // Persist the receipt while every validated audio handle is held.
            // A pinned or unavailable file must not create a false receipt.
            if (delete && beforeDelete is not null)
            {
                checkAdmission();
                await beforeDelete();
            }
            var changed = 0;
            foreach (var handle in handles)
            {
                using var visibility = CloudPlaceholderVisibility.Enter();
                if (!visibility.Available) { report?.Invoke("placeholder-visibility-unavailable"); break; }
                checkAdmission();
                if (!IsSynced(handle, out var attributes, report) || (attributes & Pinned) != 0) { report?.Invoke("changed-before-request"); break; }
                if (expectedIdentity is not null && (!TryGetFileIdentity(handle, out var identity) ||
                    !string.Equals(identity, expectedIdentity, StringComparison.Ordinal))) break;
                if (delete)
                {
                    byte disposition = 1;
                    if (!SetFileInformationByHandle(handle, 4, ref disposition, sizeof(byte))) { report?.Invoke($"delete-error-{Marshal.GetLastWin32Error()}"); break; }
                }
                else
                {
                    if ((attributes & Unpinned) != 0) { report?.Invoke("already-unpinned"); continue; }
                    var status = CfSetPinState(handle, 2, 0, IntPtr.Zero);
                    if (status != 0) { report?.Invoke($"unpin-error-0x{unchecked((uint)status):X8}"); break; }
                }
                changed++;
                report?.Invoke(delete ? "delete-requested" : "unpin-requested");
            }
            return changed;
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            report?.Invoke("cloud-api-unavailable");
            return 0;
        }
        finally
        {
            foreach (var handle in handles) handle.Dispose();
        }
    }

    internal static bool IsSynced(string path)
    {
        if (!OperatingSystem.IsWindows() || !IsUnderConfiguredRoot(path)) return false;
        try
        {
            using var visibility = CloudPlaceholderVisibility.Enter();
            if (!visibility.Available) return false;
            using var handle = CreateFile(ImportedOwnedRestage.ToExtendedPath(path), 0x80, (uint)(FileShare.ReadWrite | FileShare.Delete), IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero);
            return !handle.IsInvalid && IsSynced(handle, out _);
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException) { return false; }
    }

    internal static bool IsFullyLocalPlaceholder(string path)
    {
        if (!OperatingSystem.IsWindows() || !IsUnderConfiguredRoot(path)) return false;
        try
        {
            using var visibility = CloudPlaceholderVisibility.Enter();
            if (!visibility.Available) return false;
            using var handle = CreateFile(ImportedOwnedRestage.ToExtendedPath(path), 0x80, (uint)(FileShare.ReadWrite | FileShare.Delete), IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 9, out var info, 8)) return false;
            var state = CfGetPlaceholderStateFromAttributeTag(info.Attributes, info.ReparseTag);
            const uint partial = 0x10;
            const uint partiallyOnDisk = 0x20;
            return state != uint.MaxValue && (state & Placeholder) != 0 && (state & (partial | partiallyOnDisk)) == 0;
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException) { return false; }
    }

    internal static bool TryGetFileIdentity(string path, out string identity)
    {
        identity = string.Empty;
        if (!OperatingSystem.IsWindows()) return false;
        using var visibility = CloudPlaceholderVisibility.Enter();
        if (!visibility.Available) return false;
        using var handle = CreateFile(ImportedOwnedRestage.ToExtendedPath(path), 0x80, (uint)(FileShare.ReadWrite | FileShare.Delete), IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero);
        return TryGetFileIdentity(handle, out identity, requireSingleLink: false);
    }

    // Reissue a user's existing unpin intent after app-owned hydration. The
    // provider may act asynchronously; success is not evidence of eviction.
    // Exclusive access prevents a concurrent user pin from being overwritten.
    internal static bool RetryExistingUnpin(ImportedCloudHydrationIntent.Record record, Func<bool> held)
    {
        if (!OperatingSystem.IsWindows() || !IsUnderConfiguredRoot(record.SourcePath) || held()) return false;
        try
        {
            var parent = Path.GetDirectoryName(record.SourcePath) ?? throw new IOException("Cloud source parent is unavailable.");
            using var parents = CloudProtectedDirectoryChain.Open(parent, parent);
            using var visibility = CloudPlaceholderVisibility.Enter();
            if (!visibility.Available) return false;
            const uint readData = 0x1, readAttributes = 0x80, writeAttributes = 0x100, noRecall = 0x00100000;
            using var handle = CreateFile(ImportedOwnedRestage.ToExtendedPath(record.SourcePath), readData | readAttributes | writeAttributes,
                0, IntPtr.Zero, 3, OpenReparsePoint | noRecall, IntPtr.Zero);
            if (handle.IsInvalid || held() || !IsSynced(handle, out var attributes) || (attributes & Pinned) != 0 ||
                (attributes & Unpinned) == 0 || !TryGetFileIdentity(handle, out var identity) ||
                !string.Equals(identity, record.SourceIdentity, StringComparison.OrdinalIgnoreCase) ||
                !GetFileInformationByHandle(handle, out var info)) return false;
            var length = checked((long)(((ulong)info.FileSizeHigh << 32) | info.FileSizeLow));
            var ticks = DateTime.FromFileTimeUtc(((long)(uint)info.LastWriteTime.dwHighDateTime << 32) |
                (uint)info.LastWriteTime.dwLowDateTime).Ticks;
            if (length != record.SourceLength || ticks != record.SourceLastWriteUtcTicks || held() ||
                !IsSynced(handle, out attributes) || (attributes & Pinned) != 0 || (attributes & Unpinned) == 0) return false;
            return CfSetPinState(handle, 2, 0, IntPtr.Zero) == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or
            NotSupportedException or System.Security.SecurityException or EntryPointNotFoundException or DllNotFoundException or OverflowException)
        { return false; }
    }

    internal static bool TryGetFileIdentity(SafeFileHandle handle, out string identity, bool requireSingleLink = true)
    {
        identity = string.Empty;
        if (handle.IsInvalid || handle.IsClosed || !GetFileInformationByHandle(handle, out var info) ||
            requireSingleLink && info.NumberOfLinks != 1 || info.FileIndexHigh == 0 && info.FileIndexLow == 0) return false;
        identity = $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
        return true;
    }

    internal static SafeFileHandle OpenLocalAudioForVerifiedRemoval(string path) =>
        CreateFile(ImportedOwnedRestage.ToExtendedPath(path), 0x80000000 | 0x10000, (uint)FileShare.Read, IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero);

    internal static bool RemoveVerifiedLocalAudio(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info) || info.NumberOfLinks != 1 ||
            (info.Attributes & (Pinned | (uint)FileAttributes.ReparsePoint)) != 0 ||
            !TranscriptFirstRetention.IsFullyLocal((FileAttributes)info.Attributes)) return false;
        byte disposition = 1;
        return SetFileInformationByHandle(handle, 4, ref disposition, sizeof(byte));
    }

    private static bool IsSynced(SafeFileHandle handle, out uint attributes, Action<string>? report = null)
    {
        attributes = 0;
        if (!GetFileInformationByHandleEx(handle, 9, out var info, 8))
        {
            report?.Invoke($"metadata-error-{Marshal.GetLastWin32Error()}");
            return false;
        }
        attributes = info.Attributes;
        var state = CfGetPlaceholderStateFromAttributeTag(info.Attributes, info.ReparseTag);
        var synced = state != uint.MaxValue && (state & (Placeholder | InSync)) == (Placeholder | InSync);
        if (!synced) report?.Invoke($"placeholder-state-0x{state:X8}-attributes-0x{info.Attributes:X8}-tag-0x{info.ReparseTag:X8}");
        return synced;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        public uint Attributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out AttributeTagInfo info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInfo info);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref byte info, uint size);

    [DllImport("cldapi.dll")]
    private static extern uint CfGetPlaceholderStateFromAttributeTag(uint attributes, uint reparseTag);

    [DllImport("cldapi.dll")]
    private static extern int CfSetPinState(SafeFileHandle handle, int pinState, uint flags, IntPtr overlapped);
}
