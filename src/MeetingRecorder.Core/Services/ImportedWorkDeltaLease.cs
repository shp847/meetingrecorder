using System.Text.Json;

namespace MeetingRecorder.Core.Services;

/// <summary>
/// Owns a difference file through its durable rename. A caller must hold the
/// session's worker and mutation locks and protected directory chain. The owner
/// record remains after interruption so a later recovery can identify the file.
/// </summary>
internal sealed class ImportedWorkDeltaLease : IAsyncDisposable
{
    internal sealed record Owner(int Version, Guid Intent, string TemporaryName, string FinalName, string Identity,
        string StageSha256, long StageLength);
    internal enum RecoveryDecision { Wait, RetainCommitted, RemoveRedundant }
    internal enum RecoveryResult { None, Recovered, Deferred, Review }
    private readonly FileStream _owner;
    private bool _committed;
    internal FileStream Content { get; }
    internal string FinalPath { get; }

    private ImportedWorkDeltaLease(FileStream content, FileStream owner, string finalPath)
    { Content = content; _owner = owner; FinalPath = finalPath; }

    internal static async Task<ImportedWorkDeltaLease> CreateAsync(string processing, Guid intent, string stageSha256, long stageLength,
        Action check, CancellationToken token, Action<string>? checkpoint = null)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(processing) || intent == Guid.Empty ||
            !Directory.Exists(processing) || stageSha256 is not { Length: 64 } || !stageSha256.All(Uri.IsHexDigit) ||
            stageLength is <= 44 or > ImportedWorkRetentionReceipt.MaximumAudioBytes)
            throw new IOException("Unsafe difference destination.");
        var stem = $".import-delta-{intent:N}";
        var tempName = stem + ".tmp";
        var finalName = stem + ".bin";
        var ownerName = stem + ".owner";
        var temporary = Path.Combine(processing, tempName);
        var final = Path.Combine(processing, finalName);
        var ownerPath = Path.Combine(processing, ownerName);
        var ownerTemporary = ownerPath + ".tmp";
        FileStream? content = null, ledger = null;
        var ownerCommitted = false;
        try
        {
            check();
            if (ImportedOwnedRestage.ExistsOrThrow(final) || ImportedOwnedRestage.ExistsOrThrow(ownerPath))
                throw new IOException("Difference intent already exists.");
            content = ImportedOwnedRestage.CreateOwnedTemporary(temporary);
            var identity = ImportedOwnedRestage.GetIdentity(content.SafeFileHandle);
            checkpoint?.Invoke("delta-empty");
            ledger = ImportedOwnedRestage.CreateOwnedTemporary(ownerTemporary);
            var owner = new Owner(1, intent, tempName, finalName, identity, stageSha256, stageLength);
            await JsonSerializer.SerializeAsync(ledger, owner, cancellationToken: token);
            ledger.Flush(true);
            check();
            checkpoint?.Invoke("delta-owner-temp");
            ImportedOwnedRestage.RenameHandle(ledger.SafeFileHandle, ownerPath);
            ownerCommitted = true;
            ledger.Flush(true);
            checkpoint?.Invoke("delta-owner");
            var result = new ImportedWorkDeltaLease(content, ledger, final);
            content = ledger = null;
            return result;
        }
        finally
        {
            // Before committing the ledger the content is necessarily empty.
            // Afterward leave both handles' files for ownership-based recovery.
            if (!ownerCommitted)
            {
                try { if (content is not null) ImportedOwnedRestage.DeleteHandle(content.SafeFileHandle); }
                catch (IOException) { }
                try { if (ledger is not null) ImportedOwnedRestage.DeleteHandle(ledger.SafeFileHandle); }
                catch (IOException) { }
            }
            if (content is not null) await content.DisposeAsync();
            if (ledger is not null) await ledger.DisposeAsync();
        }
    }

    internal void Commit(Action check)
    {
        if (_committed) throw new IOException("Difference already committed.");
        Content.Flush(true);
        check();
        _ = ImportedOwnedRestage.GetIdentity(Content.SafeFileHandle);
        ImportedOwnedRestage.RenameHandle(Content.SafeFileHandle, FinalPath);
        Content.Flush(true);
        _committed = true;
    }

    // Only after a protected durable retention receipt identifies the committed
    // difference. This is not a substitute for validating that receipt.
    internal void RetireOwner()
    {
        if (!_committed) throw new IOException("Difference is not committed.");
        ImportedOwnedRestage.DeleteHandle(_owner.SafeFileHandle);
    }

    // Caller must independently hold and verify either the original stage or
    // the committed receipt, source and difference before choosing a decision.
    // Both the owner and candidate are held against replacement through removal.
    internal static async Task<RecoveryResult> RecoverAsync(string sessionRoot, Guid intent,
        Func<Owner, FileStream?, bool, CancellationToken, Task<RecoveryDecision>> decide,
        Action check, CancellationToken token)
    {
        if (intent == Guid.Empty || !Path.IsPathFullyQualified(sessionRoot)) return RecoveryResult.Review;
        var processing = Path.Combine(sessionRoot, "processing");
        var stem = $".import-delta-{intent:N}";
        var ownerPath = Path.Combine(processing, stem + ".owner");
        try
        {
            if (!ImportedOwnedRestage.ExistsOrThrow(ownerPath)) return RecoveryResult.None;
            await using var ledger = ImportedWorkReceiptLease.Open(ownerPath, sessionRoot, distinguishUnsafe: true);
            if (ledger.Content.Length is <= 0 or > 4096) return RecoveryResult.Review;
            using var doc = await JsonDocument.ParseAsync(ledger.Content, cancellationToken: token);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                doc.RootElement.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .Any(g => g.Count() != 1)) return RecoveryResult.Review;
            var owner = doc.RootElement.Deserialize<Owner>();
            if (owner is not { Version: 1 } || owner.Intent != intent ||
                owner.TemporaryName != stem + ".tmp" || owner.FinalName != stem + ".bin" ||
                owner.StageSha256 is not { Length: 64 } || !owner.StageSha256.All(Uri.IsHexDigit) ||
                owner.StageLength is <= 44 or > ImportedWorkRetentionReceipt.MaximumAudioBytes ||
                owner.Identity is not { Length: 25 } || owner.Identity[8] != ':' ||
                owner.Identity.Where((_, i) => i != 8).Any(c => !Uri.IsHexDigit(c))) return RecoveryResult.Review;
            var temporary = Path.Combine(processing, owner.TemporaryName);
            var final = Path.Combine(processing, owner.FinalName);
            var hasTemp = ImportedOwnedRestage.ExistsOrThrow(temporary);
            var hasFinal = ImportedOwnedRestage.ExistsOrThrow(final);
            if (hasTemp && hasFinal) return RecoveryResult.Review;
            if (!hasTemp && !hasFinal)
            {
                check();
                var missingDecision = await decide(owner, null, false, token);
                check();
                if (missingDecision != RecoveryDecision.RemoveRedundant) return RecoveryResult.Deferred;
                if (ImportedOwnedRestage.ExistsOrThrow(temporary) || ImportedOwnedRestage.ExistsOrThrow(final)) return RecoveryResult.Deferred;
                ledger.Retire();
                return RecoveryResult.Recovered;
            }
            await using var candidate = ImportedWorkReceiptLease.Open(hasFinal ? final : temporary, sessionRoot, distinguishUnsafe: true);
            if (ImportedOwnedRestage.GetIdentity(candidate.Content.SafeFileHandle) != owner.Identity) return RecoveryResult.Review;
            check();
            var decision = await decide(owner, candidate.Content, hasFinal, token);
            check();
            if (decision == RecoveryDecision.Wait) return RecoveryResult.Deferred;
            if (decision == RecoveryDecision.RetainCommitted && !hasFinal) return RecoveryResult.Review;
            if (decision == RecoveryDecision.RemoveRedundant) candidate.Retire();
            else if (decision != RecoveryDecision.RetainCommitted) return RecoveryResult.Review;
            ledger.Retire();
            return RecoveryResult.Recovered;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is JsonException or UnsafeImportedWorkReceiptException or ArgumentException)
        { return RecoveryResult.Review; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return RecoveryResult.Deferred; }
    }

    public async ValueTask DisposeAsync()
    {
        try { await Content.DisposeAsync(); }
        finally { await _owner.DisposeAsync(); }
    }
}
