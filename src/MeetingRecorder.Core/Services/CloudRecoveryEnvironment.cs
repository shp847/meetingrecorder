using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace MeetingRecorder.Core.Services;

internal enum RecoveryFileKind { Local, HydratedCloud, OfflineCloud, OtherReparse, Unavailable }
internal sealed record RecoveryFileObservation(RecoveryFileKind Kind, long Length, DateTime LastWriteUtc);

/// <summary>Reads cloud and network metadata without opening file contents.</summary>
internal static class CloudRecoveryEnvironment
{
    private const uint Placeholder = 1;
    private const uint Partial = 0x10;
    private const uint InvalidState = 0xffffffff;

    internal static RecoveryFileKind Classify(FileAttributes attributes, uint placeholderState)
    {
        if (placeholderState == InvalidState) return RecoveryFileKind.Unavailable;
        if ((placeholderState & Placeholder) != 0)
            return attributes.HasFlag(FileAttributes.Offline) || (placeholderState & Partial) != 0
                ? RecoveryFileKind.OfflineCloud : RecoveryFileKind.HydratedCloud;
        return (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0
            ? RecoveryFileKind.OtherReparse : RecoveryFileKind.Local;
    }

    internal static RecoveryFileObservation Observe(string path)
    {
        if (!OperatingSystem.IsWindows()) return new(RecoveryFileKind.Unavailable, 0, default);
        using var visibility = CloudPlaceholderVisibility.Enter();
        if (!visibility.Available) return new(RecoveryFileKind.Unavailable, 0, default);
        var handle = FindFirstFile(path, out var data);
        if (handle == new IntPtr(-1)) return new(RecoveryFileKind.Unavailable, 0, default);
        try
        {
            var attributes = (FileAttributes)data.Attributes;
            if (attributes.HasFlag(FileAttributes.Directory)) return new(RecoveryFileKind.Unavailable, 0, default);
            var state = (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) == 0
                ? 0u : CfGetPlaceholderStateFromAttributeTag(data.Attributes, data.Reserved0);
            var ticks = ((long)(uint)data.LastWriteTime.dwHighDateTime << 32) | (uint)data.LastWriteTime.dwLowDateTime;
            return new(Classify(attributes, state), ((long)data.FileSizeHigh << 32) | data.FileSizeLow,
                DateTime.FromFileTimeUtc(ticks));
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or ArgumentOutOfRangeException)
        { return new(RecoveryFileKind.Unavailable, 0, default); }
        finally { FindClose(handle); }
    }

    internal static bool IsConfirmedUnmeteredCost(uint cost) => cost == 1;

    internal static bool IsConfirmedUnmetered()
    {
        if (!OperatingSystem.IsWindows()) return false;
        object? manager = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
            if (type is null || (manager = Activator.CreateInstance(type)) is not INetworkCostManager costManager) return false;
            return costManager.GetCost(out var cost, IntPtr.Zero) == 0 && IsConfirmedUnmeteredCost(cost);
        }
        catch (Exception)
        { return false; }
        finally { if (manager is not null && Marshal.IsComObject(manager)) Marshal.ReleaseComObject(manager); }
    }

    [ComImport, Guid("DCB00008-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INetworkCostManager
    {
        [PreserveSig] int GetCost(out uint cost, IntPtr destination);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public uint Attributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint Reserved0;
        public uint Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string FileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "FindFirstFileW")]
    private static extern IntPtr FindFirstFile(string path, out FindData findData);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr findHandle);
    [DllImport("cldapi.dll")]
    private static extern uint CfGetPlaceholderStateFromAttributeTag(uint attributes, uint reparseTag);
}
