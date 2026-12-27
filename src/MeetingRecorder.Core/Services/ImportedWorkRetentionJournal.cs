using System.Text.Json;
using MeetingRecorder.Core.Configuration;

namespace MeetingRecorder.Core.Services;

/// <summary>
/// Durable evidence for an imported work copy. A writer must keep the returned
/// lease open through the final proof and deletion of that same work handle.
/// </summary>
internal static class ImportedWorkRetentionJournal
{
    internal enum OpenState { Ready, Unavailable, Invalid }
    internal sealed record OpenResult(OpenState State, ReadLease? Lease = null);

    internal sealed class ReadLease(ImportedWorkReceiptLease held, ImportedWorkRetentionReceipt receipt) : IAsyncDisposable
    {
        internal ImportedWorkRetentionReceipt Receipt { get; } = receipt;
        public ValueTask DisposeAsync() => held.DisposeAsync();
    }

    internal static async Task<ImportedWorkReceiptLease?> TryCreateAsync(string sessionRoot, ImportedWorkRetentionReceipt receipt,
        Action check, CancellationToken token, Action? beforeCommit = null)
    {
        var path = Path.Combine(sessionRoot, "processing", ImportedWorkRetentionReceipt.FileName);
        if (!Directory.Exists(Path.GetDirectoryName(path)) || !TranscriptFirstRetention.IsOwnedPath(path) ||
            !MeetingRecoverySourceInspector.HasNoReparseAncestors(path, sessionRoot)) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt);
        if (bytes.Length is <= 0 or > ImportedWorkRetentionReceipt.MaximumBytes) return null;
        var temporary = Path.Combine(sessionRoot, "processing", $".imported-retention-{receipt.Intent:N}-{Guid.NewGuid():N}.tmp");
        string? identity = null;
        ImportedWorkReceiptLease? lease = null;
        FileStream? writer = null;
        var committed = false;
        try
        {
            check();
            if (ImportedOwnedRestage.ExistsOrThrow(path)) return null;
            writer = ImportedOwnedRestage.CreateOwnedTemporary(temporary);
            identity = ImportedOwnedRestage.GetIdentity(writer.SafeFileHandle);
            await writer.WriteAsync(bytes, token);
            writer.Flush(true);
            check();
            _ = ImportedOwnedRestage.GetIdentity(writer.SafeFileHandle);
            beforeCommit?.Invoke();
            try { ImportedOwnedRestage.RenameHandle(writer.SafeFileHandle, path); }
            catch (IOException) when (ImportedOwnedRestage.ExistsOrThrow(path)) { return null; }
            committed = true;
            writer.Flush(true);
            await writer.DisposeAsync();
            writer = null;
            lease = ImportedWorkReceiptLease.Open(path, sessionRoot, distinguishUnsafe: true);
            if (ImportedOwnedRestage.GetIdentity(lease.Content.SafeFileHandle) != identity || lease.Content.Length != bytes.Length)
                return null;
            var observed = new byte[bytes.Length];
            await lease.Content.ReadExactlyAsync(observed, token);
            if (!observed.AsSpan().SequenceEqual(bytes)) return null;
            lease.Content.Position = 0;
            check();
            var result = lease;
            lease = null;
            return result;
        }
        finally
        {
            if (lease is not null) await lease.DisposeAsync();
            if (writer is not null)
            {
                try
                {
                    if (!committed) ImportedOwnedRestage.DeleteHandle(writer.SafeFileHandle);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
                await writer.DisposeAsync();
            }
        }
    }

    internal static async Task<ReadLease?> TryOpenAsync(string sessionRoot, CancellationToken token) =>
        (await OpenAsync(sessionRoot, token)).Lease;

    // A process can stop while writing its temporary receipt. Retire only old,
    // complete temporary receipts that match a later committed proof for this
    // same job and content. Unknown or partial files remain untouched.
    internal static async Task<int> SweepTemporariesAsync(string sessionRoot, ImportedWorkRetentionReceipt committed,
        AppConfig config, Action check, DateTimeOffset now, CancellationToken token)
    {
        var processing = Path.Combine(sessionRoot, "processing");
        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(processing, ".imported-retention-*.tmp", SearchOption.TopDirectoryOnly).Take(64))
        {
            token.ThrowIfCancellationRequested();
            check();
            var name = Path.GetFileName(path);
            const string prefix = ".imported-retention-";
            if (name.Length != prefix.Length + 32 + 1 + 32 + 4 || name[prefix.Length + 32] != '-' ||
                !Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out var intent) ||
                !Guid.TryParseExact(name.AsSpan(prefix.Length + 33, 32), "N", out _)) continue;
            try
            {
                await using var held = ImportedWorkReceiptLease.Open(path, sessionRoot, distinguishUnsafe: true);
                if (File.GetLastWriteTimeUtc(path) > now.UtcDateTime.AddDays(-1) ||
                    held.Content.Length is <= 0 or > ImportedWorkRetentionReceipt.MaximumBytes) continue;
                using var document = await JsonDocument.ParseAsync(held.Content, cancellationToken: token);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    document.RootElement.EnumerateObject().GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
                        .Any(group => group.Count() != 1)) continue;
                var old = document.RootElement.Deserialize<ImportedWorkRetentionReceipt>();
                if (old is null || old.Intent != intent || !old.IsValid(config.WorkDir, sessionRoot, config.AudioOutputDir,
                        committed.JobId, committed.SessionId, committed.SourcePath, committed.StagePath) ||
                    old.Version != committed.Version || old.SourceSessionId != committed.SourceSessionId ||
                    !string.Equals(old.SourceManifest, committed.SourceManifest, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(old.Sha256, committed.Sha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(old.SourceSha256, committed.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(old.DeltaSha256, committed.DeltaSha256, StringComparison.OrdinalIgnoreCase) ||
                    old.DeltaLength != committed.DeltaLength ||
                    old.Length != committed.Length || old.LastWriteUtcTicks != committed.LastWriteUtcTicks) continue;
                check();
                held.Retire();
                removed++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException) { }
        }
        return removed;
    }

    internal static async Task<OpenResult> OpenAsync(string sessionRoot, CancellationToken token)
    {
        ImportedWorkReceiptLease? held = null;
        try
        {
            var path = Path.Combine(sessionRoot, "processing", ImportedWorkRetentionReceipt.FileName);
            held = ImportedWorkReceiptLease.Open(path, sessionRoot, distinguishUnsafe: true);
            if (held.Content.Length is <= 0 or > ImportedWorkRetentionReceipt.MaximumBytes) return new(OpenState.Invalid);
            using var doc = await JsonDocument.ParseAsync(held.Content, cancellationToken: token);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                doc.RootElement.EnumerateObject().GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
                    .Any(group => group.Count() != 1)) return new(OpenState.Invalid);
            var receipt = doc.RootElement.Deserialize<ImportedWorkRetentionReceipt>();
            if (receipt is null) return new(OpenState.Invalid);
            var result = new ReadLease(held, receipt);
            held = null;
            return new(OpenState.Ready, result);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or UnsafeImportedWorkReceiptException) { return new(OpenState.Invalid); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(OpenState.Unavailable); }
        finally { if (held is not null) await held.DisposeAsync(); }
    }
}
