using System.Text.Json;

namespace MeetingRecorder.Core.Services;

// Identifies one automatic split-recovery generation. This marker does not
// authenticate checkpoint text or authorize deletion of any file.
internal static class CaptureSplitProgress
{
    internal const string FileName = "segmented-capture-progress.json";
    private sealed record Record(int Version, string SessionId, Guid Generation, string Identity);
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal sealed class Lease(ImportedWorkReceiptLease held) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => held.DisposeAsync();
    }

    internal static async Task<Lease?> OpenAsync(string sessionRoot, string sessionId, Guid generation, CancellationToken token)
    {
        ValidateRequest(sessionRoot, sessionId, generation);
        var path = Path.Combine(Path.GetFullPath(sessionRoot), "processing", FileName);
        if (!ImportedOwnedRestage.ExistsOrThrow(path)) return null;
        var held = ImportedWorkReceiptLease.Open(path, sessionRoot, distinguishUnsafe: true);
        try
        {
            var stream = held.Content;
            if (stream.Length is <= 0 or > 4096) throw new InvalidDataException("Split recovery marker is invalid.");
            var bytes = new byte[(int)stream.Length];
            stream.Position = 0;
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            var record = JsonSerializer.Deserialize<Record>(bytes, Options);
            if (record is not { Version: 1 } || record.SessionId != sessionId || record.Generation != generation ||
                !string.Equals(record.Identity, ImportedOwnedRestage.GetIdentity(stream.SafeFileHandle), StringComparison.Ordinal) ||
                !JsonSerializer.SerializeToUtf8Bytes(record, Options).AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException("Split recovery marker was changed or belongs to another attempt.");
            return new Lease(held);
        }
        catch
        {
            await held.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task<Lease> OpenOrCreateAsync(string sessionRoot, string sessionId, Guid generation,
        bool allowCreate, CancellationToken token, Action<string>? checkpoint = null)
    {
        ValidateRequest(sessionRoot, sessionId, generation);
        var existing = await OpenAsync(sessionRoot, sessionId, generation, token).ConfigureAwait(false);
        if (existing is not null) return existing;
        if (!allowCreate) throw new InvalidDataException("The existing split workspace has no recovery marker.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionRoot));
        var processing = Path.Combine(root, "processing");
        using var parents = CloudProtectedDirectoryChain.Open(root, processing);
        var destination = Path.Combine(processing, FileName);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var committed = false;
        using (var stream = ImportedOwnedRestage.CreatePinnedTemporary(temporary))
        {
            try
            {
                var record = new Record(1, sessionId, generation, ImportedOwnedRestage.GetIdentity(stream.SafeFileHandle));
                var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Options);
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                stream.Flush(true);
                checkpoint?.Invoke("marker-written");
                token.ThrowIfCancellationRequested();
                ImportedOwnedRestage.RenameHandle(stream.SafeFileHandle, destination);
                committed = true;
                checkpoint?.Invoke("marker-committed");
            }
            finally
            {
                if (!committed)
                    try { ImportedOwnedRestage.DeleteHandle(stream.SafeFileHandle); }
                    catch (IOException) { /* Preserve an unretired temporary. */ }
            }
        }
        return await OpenAsync(root, sessionId, generation, token).ConfigureAwait(false)
            ?? throw new IOException("Split recovery marker is unavailable after creation.");
    }

    private static void ValidateRequest(string root, string sessionId, Guid generation)
    {
        if (!Path.IsPathFullyQualified(root) || generation == Guid.Empty || string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 128)
            throw new InvalidDataException("Split recovery identity is invalid.");
    }
}
