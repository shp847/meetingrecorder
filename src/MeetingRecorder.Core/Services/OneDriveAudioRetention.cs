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
        Func<Task>? beforeDelete = null)
    {
        if (!OperatingSystem.IsWindows() || paths.Count == 0) return 0;
        var handles = new List<SafeFileHandle>();
        try
        {
            foreach (var path in paths)
            {
                checkAdmission();
                if (!IsUnderConfiguredRoot(path)) return 0;
                const uint readAttributes = 0x80;
                const uint writeAttributes = 0x100;
                const uint deleteAccess = 0x10000;
                // Opening the reparse point for metadata avoids downloading the audio.
                var handle = CreateFile(path, readAttributes | (delete ? deleteAccess : writeAttributes),
                    (uint)FileShare.Read, IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero);
                handles.Add(handle);
                if (handle.IsInvalid || !IsSynced(handle, out var attributes) || (attributes & Pinned) != 0) return 0;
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
                checkAdmission();
                if (!IsSynced(handle, out var attributes) || (attributes & Pinned) != 0) break;
                if (delete)
                {
                    byte disposition = 1;
                    if (!SetFileInformationByHandle(handle, 4, ref disposition, sizeof(byte))) break;
                }
                else
                {
                    if ((attributes & Unpinned) != 0) continue;
                    if (CfSetPinState(handle, 2, 0, IntPtr.Zero) != 0) break;
                }
                changed++;
            }
            return changed;
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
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
            using var handle = CreateFile(path, 0x80, (uint)(FileShare.ReadWrite | FileShare.Delete), IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero);
            return !handle.IsInvalid && IsSynced(handle, out _);
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException) { return false; }
    }

    internal static bool IsFullyLocalPlaceholder(string path)
    {
        if (!OperatingSystem.IsWindows() || !IsUnderConfiguredRoot(path)) return false;
        try
        {
            using var handle = CreateFile(path, 0x80, (uint)(FileShare.ReadWrite | FileShare.Delete), IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero);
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
        using var handle = CreateFile(path, 0x80, (uint)(FileShare.ReadWrite | FileShare.Delete), IntPtr.Zero, 3, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            info.FileIndexHigh == 0 && info.FileIndexLow == 0) return false;
        identity = $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
        return true;
    }

    private static bool IsSynced(SafeFileHandle handle, out uint attributes)
    {
        attributes = 0;
        if (!GetFileInformationByHandleEx(handle, 9, out var info, 8))
            return false;
        attributes = info.Attributes;
        var state = CfGetPlaceholderStateFromAttributeTag(info.Attributes, info.ReparseTag);
        return state != uint.MaxValue && (state & (Placeholder | InSync)) == (Placeholder | InSync);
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
