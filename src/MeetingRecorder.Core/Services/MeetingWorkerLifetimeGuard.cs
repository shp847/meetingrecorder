using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MeetingRecorder.Core.Services;

// Shared by workers and recovery maintenance. Keep the parent directories open
// without delete sharing so the lock cannot be replaced while in use.
internal static class MeetingWorkerLifetimeGuard
{
    internal enum Failure { None, Busy, Unavailable }
    internal sealed class Lease(FileStream held, SafeFileHandle directory, SafeFileHandle appRoot) : IDisposable
    {
        public void Dispose()
        {
            try { held.Dispose(); }
            finally { directory.Dispose(); appRoot.Dispose(); }
        }
    }

    internal sealed class BudgetLease(FileStream held, SafeFileHandle directory) : IDisposable
    {
        public void Dispose() { try { held.Dispose(); } finally { directory.Dispose(); } }
    }

    internal static BudgetLease? TryAcquireBudget(string workRoot)
    {
        if (!OperatingSystem.IsWindows()) return null;
        SafeFileHandle? directory = null;
        FileStream? held = null;
        try
        {
            var root = Path.GetFullPath(workRoot);
            if (!Directory.Exists(root) || !TranscriptFirstRetention.IsOwnedPath(root)) return null;
            directory = OpenProtected(root, directory: true);
            var handle = OpenProtected(Path.Combine(root, ".partial-improvement-budget.lock"), directory: false);
            try { held = new FileStream(handle, FileAccess.ReadWrite, 4096, isAsync: false); }
            catch { handle.Dispose(); throw; }
            if (held.Length != 0) return null;
            var lease = new BudgetLease(held, directory);
            held = null; directory = null;
            return lease;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException) { return null; }
        finally { held?.Dispose(); directory?.Dispose(); }
    }

    internal static Lease? TryAcquire(string manifestPath) => TryAcquire(manifestPath, out _);

    internal static Lease? TryAcquire(string manifestPath, out Failure failure)
    {
        failure = Failure.Unavailable;
        if (!OperatingSystem.IsWindows()) return null;
        FileStream? held = null;
        SafeFileHandle? rootHandle = null, directoryHandle = null;
        try
        {
            if (!Path.IsPathFullyQualified(manifestPath)) return null;
            var canonical = CanonicalPath(manifestPath);
            var root = Path.GetFullPath(AppDataPaths.GetAppRoot());
            Directory.CreateDirectory(root);
            if (!TranscriptFirstRetention.IsOwnedPath(root)) return null;
            rootHandle = OpenProtected(root, directory: true);
            var directory = Path.Combine(root, "worker-lifetime-locks");
            Directory.CreateDirectory(directory);
            if (!TranscriptFirstRetention.IsOwnedPath(directory)) return null;
            directoryHandle = OpenProtected(directory, directory: true);
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToUpperInvariant())));
            var lockHandle = OpenProtected(Path.Combine(directory, id + ".lock"), directory: false);
            try { held = new FileStream(lockHandle, FileAccess.ReadWrite, 4096, isAsync: false); }
            catch { lockHandle.Dispose(); throw; }
            if (held.Length != 0) return null;
            var result = new Lease(held, directoryHandle, rootHandle);
            held = null; directoryHandle = null; rootHandle = null;
            failure = Failure.None;
            return result;
        }
        catch (IOException e) when (e.InnerException is Win32Exception { NativeErrorCode: 32 or 33 })
        { failure = Failure.Busy; return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException) { return null; }
        finally { held?.Dispose(); directoryHandle?.Dispose(); rootHandle?.Dispose(); }
    }

    // Busy means another cooperating worker or recovery owns the lease.
    // Wait rather than marking an otherwise valid meeting failed. The caller
    // cancels this wait on shutdown or when its worker process is stopped.
    internal static async Task<Lease?> WaitAsync(string manifestPath, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var lease = TryAcquire(manifestPath, out var failure);
            if (lease is not null || failure != Failure.Busy) return lease;
            await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
        }
    }

    private static string CanonicalPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase) || !TranscriptFirstRetention.IsOwnedPath(full))
            throw new ArgumentException("Unsafe meeting path.");
        using var handle = CreateFile(ImportedOwnedRestage.ToExtendedPath(full), 0x80, (uint)(FileShare.ReadWrite | FileShare.Delete), IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 9, out var info, 8) ||
            !GetFileInformationByHandle(handle, out var identity) || identity.NumberOfLinks != 1 ||
            (info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory)) != 0 ||
            !TranscriptFirstRetention.IsFullyLocal((FileAttributes)info.Attributes))
            throw new IOException("Meeting identity is unavailable.");
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity) throw new IOException("Meeting identity is unavailable.");
        var canonical = buffer.ToString();
        // Match the existing worker lock protocol's ordinary Win32 spelling.
        if (canonical.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + canonical[8..];
        if (canonical.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase)) return canonical[4..];
        return canonical;
    }

    private static SafeFileHandle OpenProtected(string path, bool directory)
    {
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var handle = CreateFile(ImportedOwnedRestage.ToExtendedPath(path), directory ? 0x80u : 0xC0000080u,
            directory ? (uint)FileShare.ReadWrite : (uint)FileShare.None, IntPtr.Zero,
            directory ? 3u : 4u, openReparsePoint | (directory ? backupSemantics : 0), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException("Worker lease is unavailable.", new Win32Exception(error));
        }
        if (!GetFileInformationByHandleEx(handle, 9, out var info, 8) ||
            !TranscriptFirstRetention.IsFullyLocal((FileAttributes)info.Attributes) ||
            (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
            (((FileAttributes)info.Attributes & FileAttributes.Directory) != 0) != directory ||
            !directory && ((info.Attributes & (uint)FileAttributes.ReadOnly) != 0 ||
                !GetFileInformationByHandle(handle, out var identity) || identity.NumberOfLinks != 1))
        {
            handle.Dispose();
            throw new IOException("Worker lease is unavailable.");
        }
        return handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo { public uint Attributes; public uint ReparseTag; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out AttributeTagInfo info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInfo info);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
}
