using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MeetingRecorder.Core.Services;

internal sealed class UnsafeImportedWorkReceiptException(string message) : IOException(message);

// Holds a local intent receipt against replacement through verification and
// retires that same file handle, never a later file found at the same path.
internal sealed class ImportedWorkReceiptLease : IAsyncDisposable
{
    private readonly CloudProtectedDirectoryChain _parents;
    internal FileStream Content { get; }
    internal string Path { get; }

    private ImportedWorkReceiptLease(CloudProtectedDirectoryChain parents, FileStream content, string path)
    { _parents = parents; Content = content; Path = path; }

    internal static ImportedWorkReceiptLease Open(string path, string sessionRoot, bool distinguishUnsafe = false, bool canRetire = true)
    {
        IOException Unsafe(string message) => distinguishUnsafe ? new UnsafeImportedWorkReceiptException(message) : new IOException(message);
        if (!OperatingSystem.IsWindows() || !MeetingRecoverySourceInspector.InputsWithinRoots([path], [sessionRoot]) ||
            !MeetingRecoverySourceInspector.HasNoReparseAncestors(path, sessionRoot) || !TranscriptFirstRetention.IsOwnedPath(path))
            throw Unsafe("Recovery intent path is unsafe.");
        var parent = System.IO.Path.GetDirectoryName(path) ?? throw new IOException("Recovery intent parent is unavailable.");
        var parents = CloudProtectedDirectoryChain.Open(sessionRoot, parent);
        SafeFileHandle? handle = null;
        try
        {
            const uint read = 0x80000000, delete = 0x10000, readAttributes = 0x80, openExisting = 3;
            const uint noRecall = 0x00100000, openReparse = 0x00200000;
            handle = CreateFile(ImportedOwnedRestage.ToExtendedPath(path), read | (canRetire ? delete : 0) | readAttributes, (uint)FileShare.Read, IntPtr.Zero, openExisting,
                noRecall | openReparse, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException("Recovery intent is unavailable.", new Win32Exception(Marshal.GetLastWin32Error()));
            if (!GetFileInformationByHandle(handle, out var info))
                throw new IOException("Recovery intent metadata is unavailable.", new Win32Exception(Marshal.GetLastWin32Error()));
            if (info.NumberOfLinks != 1 ||
                (info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory | (uint)FileAttributes.ReadOnly)) != 0 ||
                !TranscriptFirstRetention.IsFullyLocal((FileAttributes)info.Attributes))
                throw Unsafe("Recovery intent is unsafe.");
            var content = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
            handle = null;
            return new ImportedWorkReceiptLease(parents, content, System.IO.Path.GetFullPath(path));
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
