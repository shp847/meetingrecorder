using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MeetingRecorder.Core.Services;

// Holds a local intent receipt against replacement through verification and
// retires that same file handle, never a later file found at the same path.
internal sealed class RecoveryIntentReceiptLease : IAsyncDisposable
{
    private readonly CloudProtectedDirectoryChain _parents;
    internal FileStream Content { get; }

    private RecoveryIntentReceiptLease(CloudProtectedDirectoryChain parents, FileStream content)
    { _parents = parents; Content = content; }

    internal static RecoveryIntentReceiptLease Open(string path, string sessionRoot)
    {
        if (!OperatingSystem.IsWindows() || !MeetingRecoverySourceInspector.InputsWithinRoots([path], [sessionRoot]) ||
            !MeetingRecoverySourceInspector.HasNoReparseAncestors(path, sessionRoot) || !TranscriptFirstRetention.IsOwnedPath(path))
            throw new IOException("Recovery intent is unavailable.");
        var parent = Path.GetDirectoryName(path) ?? throw new IOException("Recovery intent parent is unavailable.");
        var parents = CloudProtectedDirectoryChain.Open(sessionRoot, parent);
        SafeFileHandle? handle = null;
        try
        {
            const uint read = 0x80000000, delete = 0x10000, readAttributes = 0x80, openExisting = 3;
            const uint noRecall = 0x00100000, openReparse = 0x00200000;
            handle = CreateFile(path, read | delete | readAttributes, (uint)FileShare.Read, IntPtr.Zero, openExisting,
                noRecall | openReparse, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException("Recovery intent is unavailable.", new Win32Exception(Marshal.GetLastWin32Error()));
            if (!GetFileInformationByHandle(handle, out var info) || info.NumberOfLinks != 1 ||
                (info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory | (uint)FileAttributes.ReadOnly)) != 0 ||
                !TranscriptFirstRetention.IsFullyLocal((FileAttributes)info.Attributes))
                throw new IOException("Recovery intent is unsafe.");
            var content = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
            handle = null;
            return new RecoveryIntentReceiptLease(parents, content);
        }
        catch { handle?.Dispose(); parents.Dispose(); throw; }
    }

    internal void Retire()
    {
        byte disposition = 1;
        if (!SetFileInformationByHandle(Content.SafeFileHandle, 4, ref disposition, sizeof(byte)))
            throw new IOException("Recovery intent could not be retired.", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    public async ValueTask DisposeAsync()
    {
        try { await Content.DisposeAsync(); }
        finally { _parents.Dispose(); }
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
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref byte info, uint size);
}
