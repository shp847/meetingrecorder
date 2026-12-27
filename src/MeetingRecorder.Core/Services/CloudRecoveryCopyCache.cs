using System.Security.Cryptography;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

/// <summary>Creates bounded, verified local copies of promising cloud recordings.</summary>
internal sealed class CloudRecoveryCopyCache
{
    internal const long MaximumFileBytes = 128L * 1024 * 1024;
    internal const long MaximumCacheBytes = 1024L * 1024 * 1024;
    private const long MinimumFreeBytes = TranscriptFirstRetention.PressureEvictionBytes;
    private const long ReceiptReserve = 64 * 1024;
    private readonly string _root;
    private readonly Func<string, RecoveryFileObservation> _observe;
    private readonly Func<bool> _unmetered;
    private readonly Func<string, long> _availableFreeBytes;
    private sealed record Receipt(int Version, string SessionId, string Source, long Length, long LastWriteTicks, string Sha256);

    public CloudRecoveryCopyCache(string? root = null, Func<string, RecoveryFileObservation>? observe = null, Func<bool>? unmetered = null,
        Func<string, long>? availableFreeBytes = null)
    {
        _root = Path.GetFullPath(root ?? GetDefaultRoot());
        _observe = observe ?? CloudRecoveryEnvironment.Observe;
        _unmetered = unmetered ?? CloudRecoveryEnvironment.IsConfirmedUnmetered;
        _availableFreeBytes = availableFreeBytes ?? (drive => new DriveInfo(drive).AvailableFreeSpace);
    }

    internal static string GetDefaultRoot() => Path.Combine(AppDataPaths.GetManagedAppRootForCurrentContext(), "recovery-cache");
    internal string Root => _root;

    internal MeetingSessionManifest ResolveInputs(MeetingSessionManifest manifest)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Map(string path)
        {
            if (!resolved.TryGetValue(path, out var value))
                resolved[path] = value = Resolve(manifest.SessionId, path) ?? path;
            return value;
        }
        return manifest with
        {
            RawChunkPaths = manifest.RawChunkPaths.Select(Map).ToArray(),
            MicrophoneChunkPaths = manifest.MicrophoneChunkPaths.Select(Map).ToArray(),
            LoopbackCaptureSegments = manifest.LoopbackCaptureSegments.Select(segment => segment with { ChunkPaths = segment.ChunkPaths.Select(Map).ToArray() }).ToArray(),
            MicrophoneCaptureSegments = manifest.MicrophoneCaptureSegments.Select(segment => segment with { ChunkPaths = segment.ChunkPaths.Select(Map).ToArray() }).ToArray(),
            MergedAudioPath = string.IsNullOrWhiteSpace(manifest.MergedAudioPath) ? null : Map(manifest.MergedAudioPath),
        };
    }

    public string? Resolve(string sessionId, string source)
    {
        try
        {
            var observation = _observe(source);
            if (observation.Kind is not (RecoveryFileKind.OfflineCloud or RecoveryFileKind.HydratedCloud)) return null;
            var (copy, receiptPath) = Paths(sessionId, source, observation);
            if (!File.Exists(copy) || !File.Exists(receiptPath) ||
                !MeetingRecoverySourceInspector.HasNoReparseAncestors(copy, _root) ||
                CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(copy) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(receiptPath)) return null;
            var receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllText(receiptPath));
            if (receipt is null || receipt.Version != 1 || receipt.SessionId != sessionId ||
                !string.Equals(receipt.Source, Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase) ||
                receipt.Length != observation.Length || receipt.LastWriteTicks != observation.LastWriteUtc.Ticks ||
                new FileInfo(copy).Length != receipt.Length || receipt.Sha256.Length != 64) return null;
            using var stream = File.OpenRead(copy);
            return string.Equals(Convert.ToHexString(SHA256.HashData(stream)), receipt.Sha256, StringComparison.Ordinal) ? copy : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        { return null; }
    }

    public async Task<bool> TryStageAsync(string sessionId, string source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var observation = _observe(source);
        if (observation.Kind is not (RecoveryFileKind.OfflineCloud or RecoveryFileKind.HydratedCloud) || observation.Length <= 0 ||
            observation.Length > MaximumFileBytes || !_unmetered()) return false;
        if (Resolve(sessionId, source) is not null) return false;
        Directory.CreateDirectory(_root);
        var used = Directory.EnumerateFiles(_root, "*", new EnumerationOptions { RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline, IgnoreInaccessible = true })
            .Sum(path => new FileInfo(path).Length);
        var drive = Path.GetPathRoot(_root);
        if (used > MaximumCacheBytes - observation.Length - ReceiptReserve || string.IsNullOrWhiteSpace(drive) ||
            new DriveInfo(drive).DriveType != DriveType.Fixed ||
            _availableFreeBytes(drive) < MinimumFreeBytes + observation.Length + ReceiptReserve) return false;
        bool HasSpace(long remaining) => _availableFreeBytes(drive) >= MinimumFreeBytes + remaining + ReceiptReserve;
        var (copy, receiptPath) = Paths(sessionId, source, observation);
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        if (!MeetingRecoverySourceInspector.HasNoReparseAncestors(copy, drive)) return false;
        if (File.Exists(copy) || File.Exists(receiptPath)) return false;
        var temp = copy + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using var networkGuard = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void CheckNetwork()
        {
            try { if (!_unmetered()) networkGuard.Cancel(); }
            catch (ObjectDisposedException) { }
            catch { try { networkGuard.Cancel(); } catch (ObjectDisposedException) { } }
        }
        NetworkAddressChangedEventHandler addressChanged = (_, _) => CheckNetwork();
        NetworkAvailabilityChangedEventHandler availabilityChanged = (_, _) => CheckNetwork();
        NetworkChange.NetworkAddressChanged += addressChanged;
        NetworkChange.NetworkAvailabilityChanged += availabilityChanged;
        try
        {
            long total = 0;
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
            {
                var buffer = new byte[1024 * 1024];
                while (true)
                {
                    networkGuard.Token.ThrowIfCancellationRequested();
                    if (!_unmetered() || !HasSpace(observation.Length - total)) return false;
                    var read = await input.ReadAsync(buffer, networkGuard.Token);
                    if (read == 0) break;
                    total += read;
                    if (total > observation.Length) return false;
                    await output.WriteAsync(buffer.AsMemory(0, read), networkGuard.Token);
                    if (!HasSpace(observation.Length - total)) return false;
                }
            }
            var after = _observe(source);
            if (!_unmetered() || !HasSpace(0) || total != observation.Length || after.Length != observation.Length ||
                after.LastWriteUtc != observation.LastWriteUtc ||
                after.Kind is not (RecoveryFileKind.OfflineCloud or RecoveryFileKind.HydratedCloud)) return false;
            string hash;
            await using (var stream = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
                hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, networkGuard.Token));
            var receipt = new Receipt(1, sessionId, Path.GetFullPath(source), total, observation.LastWriteUtc.Ticks, hash);
            var tempReceipt = receiptPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (!HasSpace(0)) return false;
                await File.WriteAllTextAsync(tempReceipt, JsonSerializer.Serialize(receipt), networkGuard.Token);
                File.Move(temp, copy);
                try { File.Move(tempReceipt, receiptPath); }
                catch
                {
                    using var saved = File.OpenRead(copy);
                    var savedHash = Convert.ToHexString(SHA256.HashData(saved));
                    saved.Close();
                    if (savedHash == hash) File.Delete(copy);
                    throw;
                }
            }
            finally { if (File.Exists(tempReceipt)) File.Delete(tempReceipt); }
            return true;
        }
        finally
        {
            NetworkChange.NetworkAddressChanged -= addressChanged;
            NetworkChange.NetworkAvailabilityChanged -= availabilityChanged;
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private (string Copy, string Receipt) Paths(string sessionId, string source, RecoveryFileObservation observation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var sourcePath = Path.GetFullPath(source);
        var sessionKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)))[..24];
        var identity = $"{sourcePath.ToUpperInvariant()}|{observation.Length}|{observation.LastWriteUtc.Ticks}";
        var sourceKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
        var extension = Path.GetExtension(sourcePath);
        if (extension.ToLowerInvariant() is not (".wav" or ".md" or ".json" or ".ready" or ".backup"))
            throw new ArgumentException("This recovery file type is not supported.");
        var copy = Path.Combine(_root, sessionKey, sourceKey + extension.ToLowerInvariant());
        return (copy, copy + ".json");
    }
}
