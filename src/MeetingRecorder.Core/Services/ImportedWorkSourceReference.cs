using System.Text.Json;
using MeetingRecorder.Core.Configuration;

namespace MeetingRecorder.Core.Services;

/// <summary>Durable reverse link from retained playback to imported work that may need it.</summary>
internal static class ImportedWorkSourceReference
{
    private const string Prefix = ".imported-work-ref-";
    private sealed record Reference(int Version, Guid Intent, Guid JobId, string SourceManifest,
        string SourceSessionId, string ImportManifest, string ImportSessionId, string SourcePath);

    private static string ReferencePath(string sourceRoot, Guid intent) => Path.Combine(sourceRoot, Prefix + intent.ToString("N") + ".json");
    private static Reference FromReceipt(ImportedWorkRetentionReceipt receipt, string importManifest) => new(1,
        receipt.Intent, receipt.JobId, receipt.SourceManifest, receipt.SourceSessionId, importManifest, receipt.SessionId, receipt.SourcePath);

    // Caller holds source and import mutation/worker locks and protected directories.
    internal static async Task<ImportedWorkReceiptLease?> EnsureAsync(ImportedWorkRetentionReceipt receipt,
        string importManifest, AppConfig config, CancellationToken token, Action? beforeCommit = null)
    {
        var expected = FromReceipt(receipt, importManifest);
        return await EnsureCoreAsync(expected, config, token, beforeCommit);
    }

    // The pending cloud intent is already committed and held. Protect its
    // source against expiry before any hydration can start.
    internal static async Task<ImportedWorkReceiptLease?> EnsureCloudIntentAsync(ImportedCloudHydrationIntent.Lease intent,
        AppConfig config, CancellationToken token, Action? beforeCommit = null)
    {
        if (!intent.IsHeld) return null;
        var record = intent.Record;
        var expected = new Reference(1, record.Intent, record.JobId, record.SourceManifest, record.SourceSessionId,
            record.ImportManifest, record.ImportSessionId, record.SourcePath);
        var result = await EnsureCoreAsync(expected, config, token, () =>
        {
            if (!intent.IsHeld) throw new IOException("Cloud hydration intent is no longer held.");
            beforeCommit?.Invoke();
        });
        if (intent.IsHeld) return result;
        if (result is not null) await result.DisposeAsync();
        return null;
    }

    internal static async Task<bool> MatchesCloudIntentAsync(ImportedWorkReceiptLease reference,
        ImportedCloudHydrationIntent.Lease intent, CancellationToken token)
    {
        try
        {
            if (!intent.IsHeld || reference.Content.SafeFileHandle.IsClosed) return false;
            var record = intent.Record;
            var expected = new Reference(1, record.Intent, record.JobId, record.SourceManifest, record.SourceSessionId,
                record.ImportManifest, record.ImportSessionId, record.SourcePath);
            if (!string.Equals(reference.Path,
                    ReferencePath(Path.GetDirectoryName(record.SourceManifest)!, record.Intent), StringComparison.OrdinalIgnoreCase)) return false;
            reference.Content.Position = 0;
            var actual = await ReadAsync(reference, token);
            return intent.IsHeld && actual is not null && Matches(actual, expected);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException or NotSupportedException or System.Security.SecurityException)
        { return false; }
    }

    // Open only the existing reverse reference; comparison must never create a
    // substitute if the durable protection disappeared after admission.
    internal static Task<ImportedWorkReceiptLease?> OpenCloudIntentAsync(ImportedCloudHydrationIntent.Lease intent,
        CancellationToken token)
    {
        if (!intent.IsHeld) return Task.FromResult<ImportedWorkReceiptLease?>(null);
        var record = intent.Record;
        var expected = new Reference(1, record.Intent, record.JobId, record.SourceManifest, record.SourceSessionId,
            record.ImportManifest, record.ImportSessionId, record.SourcePath);
        var root = Path.GetDirectoryName(record.SourceManifest)!;
        return OpenMatchingAsync(ReferencePath(root, record.Intent), root, expected, null, token);
    }

    private static async Task<ImportedWorkReceiptLease?> EnsureCoreAsync(Reference expected, AppConfig config,
        CancellationToken token, Action? beforeCommit)
    {
        var sourceRoot = Path.GetDirectoryName(expected.SourceManifest)!;
        var path = ReferencePath(sourceRoot, expected.Intent);
        if (!IsValid(expected, expected.SourceManifest, expected.SourceSessionId, config)) return null;
        await SweepTemporariesAsync(sourceRoot, expected, DateTimeOffset.UtcNow, token);
        if (ImportedOwnedRestage.ExistsOrThrow(path)) return await OpenMatchingAsync(path, sourceRoot, expected, null, token);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string? identity = null;
        FileStream? writer = null;
        var committed = false;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(expected);
            if (bytes.Length > ImportedWorkRetentionReceipt.MaximumBytes) return null;
            writer = ImportedOwnedRestage.CreateOwnedTemporary(temporary);
            identity = ImportedOwnedRestage.GetIdentity(writer.SafeFileHandle);
            await writer.WriteAsync(bytes, token);
            writer.Flush(true);
            token.ThrowIfCancellationRequested();
            beforeCommit?.Invoke();
            try { ImportedOwnedRestage.RenameHandle(writer.SafeFileHandle, path); }
            catch (IOException) when (ImportedOwnedRestage.ExistsOrThrow(path))
            { return await OpenMatchingAsync(path, sourceRoot, expected, null, token); }
            committed = true;
            writer.Flush(true);
            await writer.DisposeAsync();
            writer = null;
            return await OpenMatchingAsync(path, sourceRoot, expected, identity, token);
        }
        finally
        {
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

    // Called with the source mutation lock held. Request admission also takes
    // that lock, so a new request cannot race the expiry decision.
    internal static async Task<bool> HasActiveAsync(SessionManifestStore store, string sourceManifest,
        string sourceSessionId, AppConfig config, CancellationToken token)
    {
        var root = Path.GetDirectoryName(sourceManifest)!;
        try
        {
            if (await ImportedCloudHydrationGate.BlocksSourceAsync(config, sourceManifest, sourceSessionId, token)) return true;
            var paths = Directory.EnumerateFiles(root, Prefix + "*.json", SearchOption.TopDirectoryOnly).Take(1025).ToArray();
            if (paths.Length > 1024) return true;
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                await using var held = ImportedWorkReceiptLease.Open(path, root, distinguishUnsafe: true);
                var reference = await ReadAsync(held, token);
                if (reference is null || !IsValid(reference, sourceManifest, sourceSessionId, config) ||
                    !string.Equals(path, ReferencePath(root, reference.Intent), StringComparison.OrdinalIgnoreCase) ||
                    !CloudFileStorageOptimizer.IsLocalContentReadable(reference.ImportManifest)) return true;
                var manifest = await store.LoadAsync(reference.ImportManifest, token);
                if (!string.Equals(manifest.SessionId, reference.ImportSessionId, StringComparison.Ordinal)) return true;
                // An import may have hydrated the playback before a retention
                // receipt existed. Preserve its source until that intent settles.
                if (ImportedCloudHydrationIntent.Exists(Path.GetDirectoryName(reference.ImportManifest)!)) return true;
                if (ImportedOwnedRestage.ExistsOrThrow(Path.Combine(Path.GetDirectoryName(reference.ImportManifest)!, "keep-audio")) ||
                    manifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true) return true;
                // A different concurrent request for the same import is held as
                // well. This is conservative and avoids guessing its source.
                if (manifest.ImportedWorkReviewSinceUtc is { } review)
                {
                    if (!TranscriptFirstRetention.HasExpired(review, DateTimeOffset.UtcNow, 60)) return true;
                }
                else if (manifest.ImportedWorkResume is not null) return true;
            }
            return false;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or JsonException or NotSupportedException)
        { return true; }
    }

    // The playback is already confirmed absent. Retire only exact, verified
    // links with no pending request or hold; malformed evidence stays for review.
    internal static async Task PruneExpiredAsync(SessionManifestStore store, string sourceManifest,
        string sourceSessionId, string sourceAudio, AppConfig config, CancellationToken token)
    {
        var root = Path.GetDirectoryName(sourceManifest)!;
        try
        {
            if (await ImportedCloudHydrationGate.BlocksSourceAsync(config, sourceManifest, sourceSessionId, token)) return;
            if (ImportedOwnedRestage.ExistsOrThrow(sourceAudio)) return;
            foreach (var path in Directory.EnumerateFiles(root, Prefix + "*.json", SearchOption.TopDirectoryOnly).Take(1024))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await using var held = ImportedWorkReceiptLease.Open(path, root, distinguishUnsafe: true);
                    var reference = await ReadAsync(held, token);
                    if (reference is null || !IsValid(reference, sourceManifest, sourceSessionId, config) ||
                        !string.Equals(path, ReferencePath(root, reference.Intent), StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(reference.SourcePath, sourceAudio, StringComparison.OrdinalIgnoreCase) ||
                        !CloudFileStorageOptimizer.IsLocalContentReadable(reference.ImportManifest)) continue;
                    var manifest = await store.LoadAsync(reference.ImportManifest, token);
                    if (ImportedCloudHydrationIntent.Exists(Path.GetDirectoryName(reference.ImportManifest)!)) continue;
                    var reviewExpired = manifest.ImportedWorkReviewSinceUtc is { } review &&
                        TranscriptFirstRetention.HasExpired(review, DateTimeOffset.UtcNow, 60);
                    if (manifest.SessionId != reference.ImportSessionId ||
                        (manifest.ImportedWorkResume is not null || manifest.ImportedWorkReviewSinceUtc is not null) && !reviewExpired ||
                        manifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true ||
                        ImportedOwnedRestage.ExistsOrThrow(Path.Combine(Path.GetDirectoryName(reference.ImportManifest)!, "keep-audio"))) continue;
                    if (!ImportedOwnedRestage.ExistsOrThrow(sourceAudio)) held.Retire();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException) { }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    private static async Task<ImportedWorkReceiptLease?> OpenMatchingAsync(string path, string root,
        Reference expected, string? expectedIdentity, CancellationToken token)
    {
        ImportedWorkReceiptLease? held = null;
        try
        {
            held = ImportedWorkReceiptLease.Open(path, root, distinguishUnsafe: true);
            if (expectedIdentity is not null && ImportedOwnedRestage.GetIdentity(held.Content.SafeFileHandle) != expectedIdentity) return null;
            var found = await ReadAsync(held, token);
            if (found is null || !Matches(found, expected)) return null;
            var result = held;
            held = null;
            return result;
        }
        catch (UnsafeImportedWorkReceiptException) { return null; }
        catch (Exception error) when (error is ArgumentException or JsonException) { return null; }
        finally { if (held is not null) await held.DisposeAsync(); }
    }

    private static async Task SweepTemporariesAsync(string sourceRoot, Reference expected, DateTimeOffset now, CancellationToken token)
    {
        var prefix = Prefix + expected.Intent.ToString("N") + ".json.";
        foreach (var path in Directory.EnumerateFiles(sourceRoot, prefix + "*.tmp", SearchOption.TopDirectoryOnly).Take(64))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.Length != prefix.Length + 32 + 4 || !Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out _)) continue;
            try
            {
                await using var held = ImportedWorkReceiptLease.Open(path, sourceRoot, distinguishUnsafe: true);
                if (File.GetLastWriteTimeUtc(path) > now.UtcDateTime.AddDays(-1)) continue;
                var found = await ReadAsync(held, token);
                if (found is not null && Matches(found, expected)) held.Retire();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException) { }
        }
    }

    private static bool Matches(Reference found, Reference expected) =>
        found.Version == expected.Version && found.Intent == expected.Intent && found.JobId == expected.JobId &&
        found.SourceSessionId == expected.SourceSessionId && found.ImportSessionId == expected.ImportSessionId &&
        string.Equals(found.SourceManifest, expected.SourceManifest, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(found.ImportManifest, expected.ImportManifest, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(found.SourcePath, expected.SourcePath, StringComparison.OrdinalIgnoreCase);

    private static async Task<Reference?> ReadAsync(ImportedWorkReceiptLease held, CancellationToken token)
    {
        if (held.Content.Length is <= 0 or > ImportedWorkRetentionReceipt.MaximumBytes) return null;
        using var document = await JsonDocument.ParseAsync(held.Content, cancellationToken: token);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            document.RootElement.EnumerateObject().GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
                .Any(group => group.Count() != 1)) return null;
        return document.RootElement.Deserialize<Reference>();
    }

    private static bool IsValid(Reference reference, string sourceManifest, string sourceSessionId, AppConfig config)
    {
        try
        {
            var work = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.WorkDir));
            var source = Path.GetFullPath(reference.SourceManifest);
            var import = Path.GetFullPath(reference.ImportManifest);
            var sourceRoot = Path.GetDirectoryName(source)!;
            var importRoot = Path.GetDirectoryName(import)!;
            return reference.Version == 1 && reference.Intent != Guid.Empty && reference.JobId != Guid.Empty &&
                !string.IsNullOrWhiteSpace(reference.SourceSessionId) && !string.IsNullOrWhiteSpace(reference.ImportSessionId) &&
                reference.SourceSessionId == sourceSessionId && reference.ImportSessionId != sourceSessionId &&
                string.Equals(source, Path.GetFullPath(sourceManifest), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetDirectoryName(sourceRoot), work, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetDirectoryName(importRoot), work, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(sourceRoot, importRoot, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileName(source), "manifest.json", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileName(import), "manifest.json", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetDirectoryName(Path.GetFullPath(reference.SourcePath)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.AudioOutputDir)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return false; }
    }
}
