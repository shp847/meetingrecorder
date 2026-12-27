using System.Text.Json;

namespace MeetingRecorder.Core.Services;

/// <summary>Reconciles owned interrupted differences against still-held evidence.</summary>
internal static class ImportedWorkDeltaRecovery
{
    internal static async Task<int> SweepAsync(string sessionRoot, Stream staged, Stream source,
        ImportedWorkRetentionReceipt? committed, bool receiptKnownAbsent, Action check, CancellationToken token)
    {
        if (!staged.CanRead || !staged.CanSeek || !source.CanRead || !source.CanSeek ||
            staged.Length is <= 44 or > ImportedWorkRetentionReceipt.MaximumAudioBytes ||
            committed is null && !receiptKnownAbsent) return 0;
        var processing = Path.Combine(sessionRoot, "processing");
        if (!Directory.Exists(processing)) return 0;
        staged.Position = 0;
        var stageHash = await IdleRetentionHash.ComputeAsync(staged, check, token);
        var stageLength = staged.Length;
        var recovered = receiptKnownAbsent && committed is null
            ? await SweepUncommittedOwnersAsync(sessionRoot, stageHash, stageLength, check, token) : 0;
        const string prefix = ".import-delta-";
        foreach (var path in Directory.EnumerateFiles(processing, prefix + "*.owner", SearchOption.TopDirectoryOnly).Take(8))
        {
            token.ThrowIfCancellationRequested(); check();
            var name = Path.GetFileName(path);
            if (name.Length != prefix.Length + 32 + 6 || !name.EndsWith(".owner", StringComparison.Ordinal) ||
                !Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out var intent)) continue;
            var result = await ImportedWorkDeltaLease.RecoverAsync(sessionRoot, intent,
                async (owner, candidate, isFinal, cancellation) =>
                {
                    if (owner.StageLength != stageLength ||
                        !string.Equals(owner.StageSha256, stageHash, StringComparison.OrdinalIgnoreCase))
                        return ImportedWorkDeltaLease.RecoveryDecision.Wait;
                    if (receiptKnownAbsent && committed is null)
                        return ImportedWorkDeltaLease.RecoveryDecision.RemoveRedundant;
                    if (committed is not { Version: 2 } || committed.Intent != owner.Intent || !isFinal || candidate is null ||
                        committed.SourceSha256 is null || committed.DeltaSha256 is null ||
                        committed.Length != stageLength || !string.Equals(committed.Sha256, stageHash, StringComparison.OrdinalIgnoreCase))
                        return ImportedWorkDeltaLease.RecoveryDecision.Wait;
                    var proof = new ImportedWorkDeltaCodec.Proof(committed.Length, committed.DeltaLength,
                        committed.SourceSha256, committed.Sha256, committed.DeltaSha256);
                    return await ImportedWorkDeltaCodec.VerifyAsync(source, candidate, null, proof, check, cancellation)
                        ? ImportedWorkDeltaLease.RecoveryDecision.RetainCommitted
                        : ImportedWorkDeltaLease.RecoveryDecision.Wait;
                }, check, token);
            if (result == ImportedWorkDeltaLease.RecoveryResult.Recovered) recovered++;
        }
        return recovered;
    }

    private static async Task<int> SweepUncommittedOwnersAsync(string sessionRoot, string stageHash, long stageLength,
        Action check, CancellationToken token)
    {
        var processing = Path.Combine(sessionRoot, "processing");
        const string prefix = ".import-delta-";
        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(processing, prefix + "*.owner.tmp", SearchOption.TopDirectoryOnly).Take(8))
        {
            token.ThrowIfCancellationRequested(); check();
            var name = Path.GetFileName(path);
            if (name.Length != prefix.Length + 32 + 10 || !name.EndsWith(".owner.tmp", StringComparison.Ordinal) ||
                !Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out var intent)) continue;
            var stem = prefix + intent.ToString("N");
            var committed = Path.Combine(processing, stem + ".owner");
            var final = Path.Combine(processing, stem + ".bin");
            var temporary = Path.Combine(processing, stem + ".tmp");
            try
            {
                if (ImportedOwnedRestage.ExistsOrThrow(committed) || ImportedOwnedRestage.ExistsOrThrow(final)) continue;
                await using var ledger = ImportedWorkReceiptLease.Open(path, sessionRoot, distinguishUnsafe: true);
                if (ledger.Content.Length is <= 0 or > 4096) continue;
                using var document = await JsonDocument.ParseAsync(ledger.Content, cancellationToken: token);
                if (document.RootElement.ValueKind != JsonValueKind.Object || document.RootElement.EnumerateObject()
                    .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1)) continue;
                var owner = document.RootElement.Deserialize<ImportedWorkDeltaLease.Owner>();
                if (owner is not { Version: 1 } || owner.Intent != intent || owner.TemporaryName != stem + ".tmp" ||
                    owner.FinalName != stem + ".bin" || owner.StageLength != stageLength ||
                    !string.Equals(owner.StageSha256, stageHash, StringComparison.OrdinalIgnoreCase)) continue;
                if (!ImportedOwnedRestage.ExistsOrThrow(temporary))
                {
                    check();
                    if (ImportedOwnedRestage.ExistsOrThrow(committed) || ImportedOwnedRestage.ExistsOrThrow(final) ||
                        ImportedOwnedRestage.ExistsOrThrow(temporary)) continue;
                    ledger.Retire();
                    removed++;
                    continue;
                }
                await using var temp = ImportedWorkReceiptLease.Open(temporary, sessionRoot, distinguishUnsafe: true);
                if (temp.Content.Length != 0 || ImportedOwnedRestage.GetIdentity(temp.Content.SafeFileHandle) != owner.Identity) continue;
                check();
                if (ImportedOwnedRestage.ExistsOrThrow(committed) || ImportedOwnedRestage.ExistsOrThrow(final)) continue;
                temp.Retire();
                ledger.Retire();
                removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException) { }
        }
        foreach (var path in Directory.EnumerateFiles(processing, prefix + "*.tmp", SearchOption.TopDirectoryOnly).Take(8))
        {
            token.ThrowIfCancellationRequested(); check();
            var name = Path.GetFileName(path);
            if (name.Length != prefix.Length + 32 + 4 || !name.EndsWith(".tmp", StringComparison.Ordinal) ||
                !Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out var intent)) continue;
            var stem = Path.Combine(processing, prefix + intent.ToString("N"));
            try
            {
                if (ImportedOwnedRestage.ExistsOrThrow(stem + ".owner") || ImportedOwnedRestage.ExistsOrThrow(stem + ".owner.tmp") ||
                    ImportedOwnedRestage.ExistsOrThrow(stem + ".bin")) continue;
                await using var temp = ImportedWorkReceiptLease.Open(path, sessionRoot, distinguishUnsafe: true);
                if (temp.Content.Length != 0) continue;
                check();
                if (ImportedOwnedRestage.ExistsOrThrow(stem + ".owner") || ImportedOwnedRestage.ExistsOrThrow(stem + ".owner.tmp") ||
                    ImportedOwnedRestage.ExistsOrThrow(stem + ".bin")) continue;
                temp.Retire();
                removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return removed;
    }
}
