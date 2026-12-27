using System.Text.Json;

namespace MeetingRecorder.Core.Services;

// A durable, create-once record restores an earlier unpinned intent after a
// cloud comparison, including when the process exits during hydration.
internal static class CloudHydrationIntent
{
    internal enum Result { None, Waiting, Restored }
    internal enum RestoreDecision { Wait, Restored, UserPinned }
    internal sealed record Record(int Version, string SessionId, string Target, string Identity, string Hash);
    private const int MaximumBytes = 8192;
    private const string Name = "cloud-comparison-unpin.json";

    internal static bool Exists(string sessionRoot)
    {
        try { _ = File.GetAttributes(Path.Combine(sessionRoot, "processing", Name)); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    internal static async Task<bool> BeginAsync(string sessionRoot, string sessionId, string audioRoot,
        string target, string identity, string hash, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Valid(sessionRoot, sessionId, audioRoot, target, identity, hash)) return false;
        var path = Path.Combine(sessionRoot, "processing", Name);
        if (!Directory.Exists(Path.GetDirectoryName(path)) || !TranscriptFirstRetention.IsOwnedPath(path) ||
            !MeetingRecoverySourceInspector.HasNoReparseAncestors(path, sessionRoot)) return false;
        var record = new Record(1, sessionId, Path.GetFullPath(target), identity, hash.ToUpperInvariant());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record);
        if (bytes.Length > MaximumBytes) return false;
        if (File.Exists(path)) return await MatchesAsync(path, sessionRoot, record, token);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
            {
                await stream.WriteAsync(bytes, token);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            if (!TranscriptFirstRetention.IsOwnedPath(path)) return false;
            try { File.Move(temporary, path); return true; }
            catch (IOException) when (File.Exists(path)) { return await MatchesAsync(path, sessionRoot, record, token); }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static async Task<Result> RestoreCoreAsync(string sessionRoot, string sessionId, string audioRoot,
        IReadOnlyDictionary<string, string> allowed, Func<bool> held,
        Func<Record, CancellationToken, Task<RestoreDecision>> restore, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = Path.Combine(sessionRoot, "processing", Name);
        try
        {
            try { _ = File.GetAttributes(path); }
            catch (FileNotFoundException) { return Result.None; }
            catch (DirectoryNotFoundException) { return Result.None; }
            if (held() || !TranscriptFirstRetention.IsOwnedPath(path) ||
                !MeetingRecoverySourceInspector.HasNoReparseAncestors(path, sessionRoot)) return Result.Waiting;
            await using var receipt = RecoveryIntentReceiptLease.Open(path, sessionRoot);
            var record = await ReadAsync(receipt.Content, token);
            if (record is null || !Valid(sessionRoot, sessionId, audioRoot, record.Target, record.Identity, record.Hash) ||
                record.Version != 1 || record.SessionId != sessionId || !allowed.Any(item =>
                    string.Equals(Path.GetFullPath(item.Key), record.Target, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(item.Value, record.Hash, StringComparison.OrdinalIgnoreCase))) return Result.Waiting;
            var decision = await restore(record, token);
            token.ThrowIfCancellationRequested();
            if (held() || decision is not (RestoreDecision.Restored or RestoreDecision.UserPinned)) return Result.Waiting;
            receipt.Retire();
            return Result.Restored;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException)
        { return Result.Waiting; }
    }

    internal static async Task<RestoreDecision> RestoreOneDriveAsync(Record record, Func<bool> held, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            CloudOfflineSourceLease.PinState state;
            using (var source = CloudOfflineSourceLease.Open(record.Target))
            {
                if (source.Identity != record.Identity || !source.IsStillSynced()) return RestoreDecision.Wait;
                state = source.CurrentPinState();
            }
            if (state == CloudOfflineSourceLease.PinState.Pinned) return RestoreDecision.UserPinned;
            if (state == CloudOfflineSourceLease.PinState.Unpinned) return RestoreDecision.Restored;
            if (state != CloudOfflineSourceLease.PinState.Unspecified || held()) return RestoreDecision.Wait;
            await OneDriveAudioRetention.ApplyAsync([record.Target], false, () =>
            {
                token.ThrowIfCancellationRequested();
                if (held()) throw new IOException("Cloud restore is held.");
            }, expectedIdentity: record.Identity);
            using var verified = CloudOfflineSourceLease.Open(record.Target);
            if (verified.Identity != record.Identity || !verified.IsStillSynced()) return RestoreDecision.Wait;
            return verified.CurrentPinState() switch
            {
                CloudOfflineSourceLease.PinState.Unpinned => RestoreDecision.Restored,
                CloudOfflineSourceLease.PinState.Pinned => RestoreDecision.UserPinned,
                _ => RestoreDecision.Wait,
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return RestoreDecision.Wait; }
    }

    private static bool Valid(string sessionRoot, string sessionId, string audioRoot, string target, string identity, string hash)
    {
        return Path.IsPathFullyQualified(sessionRoot) && Path.IsPathFullyQualified(audioRoot) && Path.IsPathFullyQualified(target) &&
            !string.IsNullOrWhiteSpace(sessionId) && sessionId.Length <= 256 &&
            MeetingRecoverySourceInspector.InputsWithinRoots([target], [audioRoot]) &&
            string.Equals(Path.GetExtension(target), ".wav", StringComparison.OrdinalIgnoreCase) &&
            identity is { Length: 25 } && identity[8] == ':' &&
            identity.Where((_, index) => index != 8).All(Uri.IsHexDigit) &&
            hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    }

    private static async Task<bool> MatchesAsync(string path, string sessionRoot, Record wanted, CancellationToken token)
    {
        try
        {
            await using var receipt = RecoveryIntentReceiptLease.Open(path, sessionRoot);
            return await ReadAsync(receipt.Content, token) == wanted;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    private static async Task<Record?> ReadAsync(Stream stream, CancellationToken token)
    {
        if (stream.Length is <= 0 or > MaximumBytes) return null;
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            document.RootElement.EnumerateObject().GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() != 1))
            return null;
        return document.RootElement.Deserialize<Record>();
    }
}
