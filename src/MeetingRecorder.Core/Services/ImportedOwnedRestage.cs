using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace MeetingRecorder.Core.Services;

internal sealed class ImportedRestageContentMismatchException(string message) : IOException(message);
internal static class ImportedOwnedRestage
{
    private const uint Read = 0x80000000, Write = 0x40000000, Delete = 0x10000, Attributes = 0x80;
    private const uint OpenReparsePoint = 0x00200000, WriteThrough = 0x80000000, Normal = 0x80;
    private const string Prefix = ".import-restage-";
    private sealed record Owner(int Version, Guid Intent, string Temp, string Destination, string Identity);
    internal sealed record SweepResult(bool Deferred, int ReviewCount);
    private sealed class UnsafeOwnedFileException(string message) : IOException(message);

    internal static async Task CopyAsync(Guid intent, Stream source, string destination, string expectedHash, long length,
        DateTime timestampUtc, Action check, CancellationToken token, Action? afterMove = null, Action? afterCreate = null,
        Action? beforeOwnerCommit = null, Action? beforeMove = null, Func<Stream, CancellationToken, Task>? producer = null)
    {
        if (!OperatingSystem.IsWindows() || intent == Guid.Empty || expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit) ||
            length < 1 || length > 128L * 1024 * 1024 || !Path.IsPathFullyQualified(destination))
            throw new IOException("Unsafe restage request.");
        var directory = Path.GetDirectoryName(destination) ?? throw new IOException("Missing destination directory.");
        var name = Path.GetFileName(destination);
        if (name.Length == 0 || name != Path.GetFileName(name)) throw new IOException("Unsafe destination.");
        if (File.Exists(destination)) throw new IOException("Destination exists.");
        check();
        var id = Guid.NewGuid().ToString("N");
        var boundPrefix = Prefix + intent.ToString("N") + "-";
        var tempName = boundPrefix + id + ".tmp";
        var ownerName = boundPrefix + id + ".owner";
        var temp = Path.Combine(directory, tempName);
        var ownerPath = Path.Combine(directory, ownerName);
        var ownerTemporary = ownerPath + ".tmp";
        SafeFileHandle? handle = null;
        SafeFileHandle? ledgerHandle = null;
        FileStream? stream = null;
        FileStream? ledger = null;
        try
        {
            handle = CreateFile(ToExtendedPath(temp), Read | Write | Delete | Attributes, (uint)(FileShare.Read | FileShare.Delete),
                IntPtr.Zero, 1, Normal | OpenReparsePoint | WriteThrough, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException("Could not create owned temporary file.", new Win32Exception());
            var identity = GetIdentity(handle);
            stream = new FileStream(handle, FileAccess.ReadWrite, 131072, false);
            handle = null;
            afterCreate?.Invoke();
            var owner = new Owner(1, intent, tempName, name, identity);
            ledgerHandle = CreateFile(ToExtendedPath(ownerTemporary), Read | Write | Delete | Attributes, (uint)(FileShare.Read | FileShare.Delete),
                IntPtr.Zero, 1, Normal | OpenReparsePoint | WriteThrough, IntPtr.Zero);
            if (ledgerHandle.IsInvalid) throw new IOException("Could not create ownership receipt.", new Win32Exception());
            _ = GetIdentity(ledgerHandle);
            ledger = new FileStream(ledgerHandle, FileAccess.ReadWrite, 4096, false);
            ledgerHandle = null;
            await JsonSerializer.SerializeAsync(ledger, owner, cancellationToken: token);
            ledger.Flush(true);
            beforeOwnerCommit?.Invoke();
            RenameHandle(ledger.SafeFileHandle, ownerPath);
            ledger.Flush(true);
            if (producer is not null)
            {
                await producer(stream, token);
                if (stream.Length != length) throw new ImportedRestageContentMismatchException("Restaged length does not match the retained receipt.");
                stream.Position = 0;
                var actual = await IdleRetentionHash.ComputeAsync(stream, check, token);
                if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new ImportedRestageContentMismatchException("Restaged bytes do not match the retained receipt.");
            }
            else
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[131072];
                long total = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    check();
                    var count = await source.ReadAsync(buffer, token);
                    if (count == 0) break;
                    total = checked(total + count);
                    if (total > length) throw new IOException("Source grew during restage.");
                    await stream.WriteAsync(buffer.AsMemory(0, count), token);
                    hash.AppendData(buffer, 0, count);
                }
                if (total != length || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new ImportedRestageContentMismatchException("Source bytes do not match the retained receipt.");
            }
            stream.Flush(true);
            var write = timestampUtc.ToFileTimeUtc();
            if (!SetFileTime(stream.SafeFileHandle, IntPtr.Zero, IntPtr.Zero, ref write))
                throw new IOException("Could not restore staged timestamp.", new Win32Exception());
            stream.Flush(true);
            check();
            beforeMove?.Invoke();
            RenameHandle(stream.SafeFileHandle, destination);
            stream.Flush(true);
            afterMove?.Invoke();
            stream.Dispose();
            stream = null;
            DeleteHandle(ledger.SafeFileHandle);
        }
        finally
        {
            stream?.Dispose();
            ledger?.Dispose();
            handle?.Dispose();
            ledgerHandle?.Dispose();
            // On interruption a durable owner record is deliberately left for Sweep.
        }
    }

    internal static SweepResult Sweep(Guid intent, string directory, string destination)
    {
        if (intent == Guid.Empty) return new(true, 0);
        var boundPrefix = Prefix + intent.ToString("N") + "-";
        var deferred = false;
        var review = 0;
        foreach (var ownerTemporary in Directory.EnumerateFiles(directory, boundPrefix + "*.owner.tmp").Take(64))
        {
            try
            {
                var name = Path.GetFileName(ownerTemporary);
                if (name.Length != boundPrefix.Length + 32 + 10 || !name.EndsWith(".owner.tmp", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(name.AsSpan(boundPrefix.Length, 32), "N", out _)) continue;
                var owner = ownerTemporary[..^4];
                if (ExistsOrThrow(owner)) continue;
                using var ledgerHandle = OpenProtected(ownerTemporary);
                var ledgerInfo = GetInfo(ledgerHandle);
                if (ledgerInfo.SizeHigh != 0 || ledgerInfo.SizeLow > 4096 || !IsOld(ledgerInfo)) continue;
                var temp = ownerTemporary[..^10] + ".tmp";
                if (ExistsOrThrow(temp))
                {
                    using var tempHandle = OpenProtected(temp);
                    var tempInfo = GetInfo(tempHandle);
                    if (tempInfo.SizeHigh != 0 || tempInfo.SizeLow != 0 || !IsOld(tempInfo) || ExistsOrThrow(owner)) continue;
                    DeleteHandle(tempHandle);
                }
                if (!ExistsOrThrow(owner)) DeleteHandle(ledgerHandle);
            }
            catch (UnsafeOwnedFileException) { review++; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            { deferred = true; }
        }
        foreach (var ledger in Directory.EnumerateFiles(directory, boundPrefix + "*.owner").Take(64))
        {
            try
            {
                using var ownerHandle = OpenProtected(ledger);
                using var ownerStream = new FileStream(ownerHandle, FileAccess.Read, 4096, false);
                if (ownerStream.Length is <= 0 or > 4096) { review++; continue; }
                var owner = JsonSerializer.Deserialize<Owner>(ownerStream);
                if (owner is not { Version: 1 } || owner.Intent != intent || owner.Destination != Path.GetFileName(destination) ||
                    !owner.Temp.StartsWith(boundPrefix, StringComparison.Ordinal) ||
                    owner.Temp.Length != boundPrefix.Length + 32 + 4 ||
                    !Guid.TryParseExact(owner.Temp.AsSpan(boundPrefix.Length, 32), "N", out _) ||
                    !owner.Temp.EndsWith(".tmp", StringComparison.Ordinal) ||
                    Path.GetFileName(owner.Temp) != owner.Temp ||
                    Path.GetFileName(ledger) != owner.Temp[..^4] + ".owner") { review++; continue; }
                var temp = Path.Combine(directory, owner.Temp);
                var exists = true;
                try { _ = File.GetAttributes(temp); }
                catch (FileNotFoundException) { exists = false; }
                catch (DirectoryNotFoundException) { exists = false; }
                if (exists)
                {
                    using var tempHandle = OpenProtected(temp);
                    if (GetIdentity(tempHandle) != owner.Identity) { review++; continue; }
                    DeleteHandle(tempHandle);
                }
                DeleteHandle(ownerStream.SafeFileHandle);
            }
            catch (Exception e) when (e is UnsafeOwnedFileException or JsonException) { review++; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            { deferred = true; }
        }
        foreach (var temp in Directory.EnumerateFiles(directory, boundPrefix + "*.tmp").Take(64))
        {
            try
            {
                var name = Path.GetFileName(temp);
                if (name.Length != boundPrefix.Length + 32 + 4 || !name.EndsWith(".tmp", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(name.AsSpan(boundPrefix.Length, 32), "N", out _)) continue;
                var owner = temp[..^4] + ".owner";
                if (ExistsOrThrow(owner)) continue;
                using var handle = OpenProtected(temp);
                var info = GetInfo(handle);
                if (info.SizeHigh != 0 || info.SizeLow != 0) { review++; continue; }
                if (info.SizeHigh == 0 && info.SizeLow == 0 && IsOld(info) &&
                    !ExistsOrThrow(owner))
                    DeleteHandle(handle);
            }
            catch (UnsafeOwnedFileException) { review++; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            { deferred = true; }
        }
        return new(deferred, review);
    }

    internal static bool ExistsOrThrow(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static async Task<bool> VerifyStageAsync(string path, string expectedHash, long expectedLength,
        long expectedTicks, Action check, CancellationToken token)
    {
        using var handle = OpenProtected(path);
        var info = GetInfo(handle);
        var size = ((long)info.SizeHigh << 32) | info.SizeLow;
        var ticks = ((long)(uint)info.Write.dwHighDateTime << 32) | (uint)info.Write.dwLowDateTime;
        if (size != expectedLength || DateTime.FromFileTimeUtc(ticks).Ticks != expectedTicks) return false;
        await using var stream = new FileStream(handle, FileAccess.Read, 131072, false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[131072];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            check();
            var count = await stream.ReadAsync(buffer, token);
            if (count == 0) break;
            hash.AppendData(buffer, 0, count);
        }
        check();
        return string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expectedHash, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOld(FileInfoNative info)
    {
        var ticks = ((long)(uint)info.Creation.dwHighDateTime << 32) | (uint)info.Creation.dwLowDateTime;
        return DateTime.FromFileTimeUtc(ticks) <= DateTime.UtcNow.AddDays(-1);
    }

    internal static SafeFileHandle OpenProtected(string path)
    {
        var handle = CreateFile(ToExtendedPath(path), Read | Delete | Attributes, (uint)FileShare.Read, IntPtr.Zero, 3,
            OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Owned file unavailable (Windows error {error}).", new Win32Exception(error));
        }
        try { _ = GetIdentity(handle); return handle; }
        catch { handle.Dispose(); throw; }
    }

    internal static string GetIdentity(SafeFileHandle handle)
    {
        var info = GetInfo(handle);
        return $"{info.Volume:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}";
    }

    internal static long GetAllocatedBytes(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 1, out var info, (uint)Marshal.SizeOf<FileStandardInfo>()) ||
            info.AllocationSize < 0) throw new IOException("Could not inspect owned file allocation.", new Win32Exception());
        return info.AllocationSize;
    }

    private static FileInfoNative GetInfo(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info) || info.Links != 1 ||
            info.IndexHigh == 0 && info.IndexLow == 0 ||
            (info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory | (uint)FileAttributes.ReadOnly)) != 0)
            throw new UnsafeOwnedFileException("Unsafe owned file.");
        return info;
    }

    internal static FileStream CreateOwnedTemporary(string path)
    {
        var handle = CreateFile(ToExtendedPath(path), Read | Write | Delete | Attributes, (uint)(FileShare.Read | FileShare.Delete),
            IntPtr.Zero, 1, Normal | OpenReparsePoint | WriteThrough, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException("Could not create owned temporary file.", new Win32Exception(error));
        }
        try { _ = GetIdentity(handle); return new FileStream(handle, FileAccess.ReadWrite, 4096, false); }
        catch { handle.Dispose(); throw; }
    }

    // A generated audio part stays pinned until its own handle is either
    // renamed or retired. Other processes cannot replace it by path in between.
    internal static FileStream CreatePinnedTemporary(string path)
    {
        var handle = CreateFile(ToExtendedPath(path), Read | Write | Delete | Attributes, (uint)FileShare.Read,
            IntPtr.Zero, 1, Normal | OpenReparsePoint | WriteThrough, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException("Could not create a protected temporary file.", new Win32Exception(error));
        }
        try { _ = GetIdentity(handle); return new FileStream(handle, FileAccess.ReadWrite, 4096, false); }
        catch { handle.Dispose(); throw; }
    }

    internal static void DeleteHandle(SafeFileHandle handle)
    {
        byte delete = 1;
        if (!SetFileInformationByHandle(handle, 4, ref delete, 1))
            throw new IOException("Could not remove owned file.", new Win32Exception());
    }

    internal static string ToExtendedPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        if (full.StartsWith(@"\\.\", StringComparison.Ordinal)) throw new IOException("Device paths are not supported.");
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    internal static void RenameHandle(SafeFileHandle handle, string destination)
    {
        var path = Path.GetFullPath(destination);
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        if (path.Length < 3 || path[1] != ':' || path[2] != '\\')
            throw new IOException("Only local drive destinations are supported.");
        var bytes = System.Text.Encoding.Unicode.GetBytes(@"\??\" + path);
        var rootOffset = IntPtr.Size == 8 ? 8 : 4;
        var lengthOffset = rootOffset + IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(uint);
        // The Win32 wrapper may inspect a terminator while normalizing the
        // name even though FileNameLength excludes it. Allocate and zero it.
        var size = checked(nameOffset + bytes.Length + sizeof(char));
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            for (var i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.WriteInt32(buffer, lengthOffset, bytes.Length);
            Marshal.Copy(bytes, 0, IntPtr.Add(buffer, nameOffset), bytes.Length);
            if (!SetFileInformationByHandleBuffer(handle, 3, buffer, size))
                throw new IOException("Could not atomically rename owned file.", new Win32Exception());
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        internal long AllocationSize, EndOfFile;
        internal uint NumberOfLinks;
        [MarshalAs(UnmanagedType.U1)] internal bool DeletePending;
        [MarshalAs(UnmanagedType.U1)] internal bool Directory;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileStandardInfo info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte value, int size);
    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    private static extern bool SetFileInformationByHandleBuffer(SafeFileHandle handle, int kind, IntPtr value, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileTime(SafeFileHandle handle, IntPtr creation, IntPtr access, ref long write);
}
