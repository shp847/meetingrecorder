using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MeetingRecorder.Core.Domain;
using Microsoft.Win32.SafeHandles;

namespace MeetingRecorder.Core.Services;

// Keeps local capture files and their parent directories stable while a
// recovery plan is used. It never writes, hydrates or deletes audio.
internal sealed class CaptureAudioInputLease : IDisposable
{
    internal sealed record Snapshot(DateTimeOffset CreatedAt, DateTimeOffset WrittenAt, long Length, string Identity);
    private sealed record HeldFile(FileStream Stream, FileInfoNative Initial, Snapshot Snapshot);
    private readonly Dictionary<string, HeldFile> _files;
    private readonly List<CloudProtectedDirectoryChain> _parents;
    private readonly string _sessionRoot;
    private readonly object _sync = new();
    private int _disposed;

    private CaptureAudioInputLease(Dictionary<string, HeldFile> files, List<CloudProtectedDirectoryChain> parents, string sessionRoot)
    { _files = files; _parents = parents; _sessionRoot = sessionRoot; }

    internal int Count => _files.Count;
    internal string SessionRoot => _sessionRoot;

    internal static CaptureAudioInputLease Open(string sessionRoot, IEnumerable<string> paths,
        Action checkAdmission, CancellationToken token) => OpenCore(sessionRoot, paths, "raw", checkAdmission, token);

    // A staged part is held against writes and replacement while its audio is
    // transcribed and bound to the resulting checkpoint.
    internal static CaptureAudioInputLease OpenStagedPart(string sessionRoot, string path, string expectedIdentity,
        Action checkAdmission, CancellationToken token)
    {
        var lease = OpenCore(sessionRoot, [path], "processing", checkAdmission, token);
        if (lease.TryGetSnapshot(path, out var snapshot) &&
            string.Equals(snapshot!.Identity, expectedIdentity, StringComparison.Ordinal)) return lease;
        lease.Dispose();
        throw new IOException("The staged recording part was replaced before transcription.");
    }

    // Observation does not establish ownership and never grants deletion. A
    // caller must compare the held bytes with independently regenerated audio.
    internal static CaptureAudioInputLease ObserveStagedPart(string sessionRoot, string path,
        Action checkAdmission, CancellationToken token) => OpenCore(sessionRoot, [path], "processing", checkAdmission, token);

    private static CaptureAudioInputLease OpenCore(string sessionRoot, IEnumerable<string> paths,
        string permittedDirectory, Action checkAdmission, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(checkAdmission);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(sessionRoot))
            throw new IOException("Capture recovery requires a local protected work folder.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionRoot));
        var rawRoot = Path.Combine(root, permittedDirectory);
        var supplied = paths.Take(8193).ToArray();
        if (supplied.Length > 8192 || supplied.Any(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)))
            throw new IOException("Capture input paths are invalid or exceed the recovery limit.");
        var inputs = supplied.Select(path => Path.GetFullPath(path)).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (inputs.Length is 0 or > 8192 ||
            !MeetingRecoverySourceInspector.InputsWithinRoots(inputs, [rawRoot]))
            throw new IOException("Capture inputs are outside the permitted work folder or exceed the recovery limit.");

        var streams = new Dictionary<string, HeldFile>(inputs.Length, StringComparer.OrdinalIgnoreCase);
        var directories = new List<CloudProtectedDirectoryChain>();
        var openedParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var path in inputs)
            {
                token.ThrowIfCancellationRequested();
                checkAdmission();
                var parent = Path.GetDirectoryName(path) ?? throw new IOException("Capture parent is unavailable.");
                if (!MeetingRecoverySourceInspector.HasNoReparseAncestors(path, root))
                    throw new IOException("Capture input is redirected.");
                if (openedParents.Add(parent)) directories.Add(CloudProtectedDirectoryChain.Open(root, parent));
                const uint read = 0x80000000, attributes = 0x80, openExisting = 3;
                const uint noRecall = 0x00100000, openReparse = 0x00200000;
                SafeFileHandle? handle = CreateFile(ImportedOwnedRestage.ToExtendedPath(path), read | attributes,
                    (uint)FileShare.Read, IntPtr.Zero, openExisting, noRecall | openReparse, IntPtr.Zero);
                try
                {
                    if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) || info.Links != 1 ||
                        info.IndexHigh == 0 && info.IndexLow == 0 ||
                        (info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory)) != 0 ||
                        !TranscriptFirstRetention.IsFullyLocal((FileAttributes)info.Attributes) || info.SizeHigh > int.MaxValue)
                        throw new IOException("Capture input is unavailable or unsafe.", new Win32Exception(Marshal.GetLastWin32Error()));
                    var created = FromFileTime(info.Creation);
                    var written = FromFileTime(info.Write);
                    var length = checked(((long)info.SizeHigh << 32) | info.SizeLow);
                    var stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
                    var identity = ImportedOwnedRestage.GetIdentity(stream.SafeFileHandle);
                    try { streams.Add(path, new HeldFile(stream, info, new Snapshot(created, written, length, identity))); }
                    catch { stream.Dispose(); throw; }
                    handle = null;
                }
                finally { handle?.Dispose(); }
            }
            token.ThrowIfCancellationRequested();
            checkAdmission();
            return new CaptureAudioInputLease(streams, directories, root);
        }
        catch
        {
            foreach (var file in streams.Values) file.Stream.Dispose();
            for (var index = directories.Count - 1; index >= 0; index--) directories[index].Dispose();
            throw;
        }
    }

    internal bool TryGetSnapshot(string path, out Snapshot? snapshot)
    {
        lock (_sync)
        {
            snapshot = null;
            if (_disposed != 0 || !Path.IsPathFullyQualified(path) ||
                !_files.TryGetValue(Path.GetFullPath(path), out var file) || !Matches(file)) return false;
            snapshot = file.Snapshot;
            return true;
        }
    }

    internal bool IsCurrent()
    {
        lock (_sync) return _disposed == 0 && _files.Values.All(Matches);
    }

    internal string HashHeldFile(string path, Action checkAdmission, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(checkAdmission);
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            checkAdmission();
            if (_disposed != 0 || !Path.IsPathFullyQualified(path) ||
                !_files.TryGetValue(Path.GetFullPath(path), out var file) || !Matches(file))
                throw new IOException("Capture part is unavailable or changed.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[256 * 1024];
            long offset = 0;
            while (offset < file.Snapshot.Length)
            {
                token.ThrowIfCancellationRequested();
                checkAdmission();
                var requested = (int)Math.Min(buffer.Length, file.Snapshot.Length - offset);
                var read = RandomAccess.Read(file.Stream.SafeFileHandle, buffer.AsSpan(0, requested), offset);
                if (read <= 0) throw new IOException("Capture part ended during verification.");
                hash.AppendData(buffer, 0, read);
                offset = checked(offset + read);
            }
            token.ThrowIfCancellationRequested();
            checkAdmission();
            if (!Matches(file)) throw new IOException("Capture part changed during verification.");
            return Convert.ToHexString(hash.GetHashAndReset());
        }
    }

    // This fingerprint binds the capture manifest's timeline and held file
    // identities/metadata. It is not a hash of the source audio content.
    internal string ComputeRevision(MeetingSessionManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        lock (_sync)
        {
            if (_disposed != 0 || !_files.Values.All(Matches)) throw new IOException("Capture inputs changed.");
            var system = manifest.RawChunkPaths.ToArray();
            var microphone = manifest.MicrophoneChunkPaths.ToArray();
            var paths = system.Concat(microphone).Select(Path.GetFullPath).ToArray();
            if (paths.Length != _files.Count || paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length ||
                paths.Any(path => !_files.ContainsKey(path))) throw new InvalidDataException("Capture tracks do not match their lease.");
            var document = new
            {
                Version = 1,
                manifest.SessionId,
                Start = manifest.StartedAtUtc.UtcTicks,
                End = manifest.EndedAtUtc?.UtcTicks,
                System = system.Select(path => Path.GetFullPath(path).ToUpperInvariant()).ToArray(),
                Microphone = microphone.Select(path => Path.GetFullPath(path).ToUpperInvariant()).ToArray(),
                SystemGroups = manifest.LoopbackCaptureSegments.Select(group => new { Start = group.StartedAtUtc.UtcTicks,
                    End = group.EndedAtUtc?.UtcTicks, Paths = group.ChunkPaths.Select(path => Path.GetFullPath(path).ToUpperInvariant()).ToArray() }).ToArray(),
                MicrophoneGroups = manifest.MicrophoneCaptureSegments.Select(group => new { Start = group.StartedAtUtc.UtcTicks,
                    End = group.EndedAtUtc?.UtcTicks, Paths = group.ChunkPaths.Select(path => Path.GetFullPath(path).ToUpperInvariant()).ToArray() }).ToArray(),
                Files = _files.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase).Select(item => new
                {
                    Path = item.Key.ToUpperInvariant(), item.Value.Snapshot.Identity,
                    Created = item.Value.Snapshot.CreatedAt.UtcTicks, Written = item.Value.Snapshot.WrittenAt.UtcTicks,
                    item.Value.Snapshot.Length,
                }).ToArray(),
            };
            var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(document)));
            if (!_files.Values.All(Matches)) throw new IOException("Capture inputs changed.");
            return digest;
        }
    }

    // Binds a resumable checkpoint to the actual bytes as well as the capture
    // timeline and file identities. The caller runs this off the UI thread and
    // may pause it between bounded reads; no source file is modified.
    internal string ComputeContentRevision(MeetingSessionManifest manifest, Action checkAdmission, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(checkAdmission);
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            checkAdmission();
            var metadata = ComputeRevision(manifest);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(Convert.FromHexString(metadata));
            var buffer = new byte[256 * 1024];
            foreach (var entry in _files.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                checkAdmission();
                var file = entry.Value;
                if (!Matches(file)) throw new IOException("Capture input changed before verification.");
                long offset = 0;
                while (offset < file.Snapshot.Length)
                {
                    token.ThrowIfCancellationRequested();
                    checkAdmission();
                    var requested = (int)Math.Min(buffer.Length, file.Snapshot.Length - offset);
                    var read = RandomAccess.Read(file.Stream.SafeFileHandle, buffer.AsSpan(0, requested), offset);
                    if (read <= 0) throw new IOException("Capture input ended during verification.");
                    hash.AppendData(buffer, 0, read);
                    offset = checked(offset + read);
                }
                if (!Matches(file)) throw new IOException("Capture input changed during verification.");
            }
            token.ThrowIfCancellationRequested();
            checkAdmission();
            if (!string.Equals(ComputeRevision(manifest), metadata, StringComparison.Ordinal))
                throw new IOException("Capture metadata changed during verification.");
            return Convert.ToHexString(hash.GetHashAndReset());
        }
    }

    private static bool Matches(HeldFile file) => !file.Stream.SafeFileHandle.IsClosed &&
        GetFileInformationByHandle(file.Stream.SafeFileHandle, out var info) && info.Links == 1 &&
        (info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory)) == 0 &&
        TranscriptFirstRetention.IsFullyLocal((FileAttributes)info.Attributes) &&
        info.Volume == file.Initial.Volume && info.IndexHigh == file.Initial.IndexHigh && info.IndexLow == file.Initial.IndexLow &&
        info.SizeHigh == file.Initial.SizeHigh && info.SizeLow == file.Initial.SizeLow &&
        info.Creation.dwHighDateTime == file.Initial.Creation.dwHighDateTime && info.Creation.dwLowDateTime == file.Initial.Creation.dwLowDateTime &&
        info.Write.dwHighDateTime == file.Initial.Write.dwHighDateTime && info.Write.dwLowDateTime == file.Initial.Write.dwLowDateTime;

    private static DateTimeOffset FromFileTime(System.Runtime.InteropServices.ComTypes.FILETIME value)
    {
        var fileTime = ((long)(uint)value.dwHighDateTime << 32) | (uint)value.dwLowDateTime;
        return new DateTimeOffset(DateTime.FromFileTimeUtc(fileTime));
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed != 0) return;
            _disposed = 1;
            try { foreach (var file in _files.Values) file.Stream.Dispose(); }
            finally { for (var index = _parents.Count - 1; index >= 0; index--) _parents[index].Dispose(); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
}
