using MeetingRecorder.Core.Configuration;

namespace MeetingRecorder.Core.Services;

/// <summary>Compaction transaction over already protected and verified inputs.</summary>
internal static class ImportedWorkDeltaCleanup
{
    internal static async Task<long> TryReclaimAsync(AppConfig config, string sessionRoot, string manifestPath,
        ImportedWorkRetentionReceipt identity, FileStream staged, Stream source, bool receiptExists,
        Action check, Func<CancellationToken, Task<bool>> finalCheck, CancellationToken token, Action<string>? checkpoint = null,
        Func<string, long>? availableFreeBytes = null)
    {
        var processing = Path.Combine(sessionRoot, "processing");
        ImportedWorkDeltaPreparation.Prepared? prepared = null;
        ImportedWorkReceiptLease? delta = null;
        ImportedWorkRetentionJournal.ReadLease? existing = null;
        IAsyncDisposable? created = null;
        try
        {
            ImportedWorkRetentionReceipt receipt;
            Stream difference;
            if (receiptExists)
            {
                var opened = await ImportedWorkRetentionJournal.OpenAsync(sessionRoot, token);
                if (opened.State != ImportedWorkRetentionJournal.OpenState.Ready) return 0;
                existing = opened.Lease!;
                receipt = existing.Receipt;
                if (receipt.Version != 2 || !receipt.IsValid(config.WorkDir, sessionRoot, config.AudioOutputDir,
                        identity.JobId, identity.SessionId, identity.SourcePath, identity.StagePath) ||
                    receipt.SourceSessionId != identity.SourceSessionId ||
                    !string.Equals(receipt.SourceManifest, identity.SourceManifest, StringComparison.OrdinalIgnoreCase) ||
                    receipt.Length != staged.Length || receipt.LastWriteUtcTicks != identity.LastWriteUtcTicks) return 0;
                await ImportedWorkDeltaRecovery.SweepAsync(sessionRoot, staged, source, receipt, false, check, token);
                delta = ImportedWorkReceiptLease.Open(Path.Combine(processing, $".import-delta-{receipt.Intent:N}.bin"),
                    sessionRoot, distinguishUnsafe: true);
                difference = delta.Content;
            }
            else
            {
                await ImportedWorkDeltaRecovery.SweepAsync(sessionRoot, staged, source, null, true, check, token);
                // Unknown owner records are evidence, not disposable scratch.
                if (Directory.EnumerateFiles(processing, ".import-delta-*.owner", SearchOption.TopDirectoryOnly).Any()) return 0;
                long Free() => availableFreeBytes?.Invoke(processing) ??
                    new DriveInfo(Path.GetPathRoot(Path.GetFullPath(processing))!).AvailableFreeSpace;
                if (Free() < TranscriptFirstRetention.PressureEvictionBytes + staged.Length) return 0;
                void CheckBudget()
                {
                    check();
                    if (Free() < TranscriptFirstRetention.PressureEvictionBytes)
                        throw new IOException("Difference preparation paused to preserve recovery space.");
                }
                prepared = await ImportedWorkDeltaPreparation.PrepareAsync(processing, identity.Intent, staged, source, CheckBudget, token, checkpoint);
                var proof = prepared.Proof;
                receipt = identity with { Version = 2, Sha256 = proof.OriginalSha256, SourceSha256 = proof.SourceSha256,
                    DeltaSha256 = proof.DeltaSha256, DeltaLength = proof.DeltaBytes };
                if (!receipt.IsValid(config.WorkDir, sessionRoot, config.AudioOutputDir, identity.JobId, identity.SessionId,
                        identity.SourcePath, identity.StagePath)) return 0;
                created = await ImportedWorkRetentionJournal.TryCreateAsync(sessionRoot, receipt, check, token,
                    () => checkpoint?.Invoke("receipt-temp"));
                if (created is null) return 0;
                checkpoint?.Invoke("receipt");
                difference = prepared.Lease.Content;
            }
            if (receipt.SourceSha256 is null || receipt.DeltaSha256 is null) return 0;
            staged.Position = 0;
            var stageHash = await IdleRetentionHash.ComputeAsync(staged, check, token);
            var expected = new ImportedWorkDeltaCodec.Proof(receipt.Length, receipt.DeltaLength,
                receipt.SourceSha256, receipt.Sha256, receipt.DeltaSha256);
            if (!string.Equals(stageHash, receipt.Sha256, StringComparison.OrdinalIgnoreCase) ||
                !await ImportedWorkDeltaCodec.VerifyAsync(source, difference, null, expected, check, token)) return 0;
            await using var reference = await ImportedWorkSourceReference.EnsureAsync(receipt, manifestPath, config, token,
                () => checkpoint?.Invoke("reference-temp"));
            if (reference is null) return 0;
            checkpoint?.Invoke("reference");
            check();
            if (!await finalCheck(token)) return 0;
            check();
            if (difference is not FileStream deltaFile) return 0;
            var saved = ImportedOwnedRestage.GetAllocatedBytes(staged.SafeFileHandle) -
                ImportedOwnedRestage.GetAllocatedBytes(deltaFile.SafeFileHandle);
            if (saved <= 0) return 0;
            if (!OneDriveAudioRetention.RemoveVerifiedLocalAudio(staged.SafeFileHandle)) return 0;
            checkpoint?.Invoke("deleted");
            if (prepared is not null) prepared.Lease.RetireOwner();
            return saved;
        }
        finally
        {
            if (created is not null) await created.DisposeAsync();
            if (existing is not null) await existing.DisposeAsync();
            if (delta is not null) await delta.DisposeAsync();
            if (prepared is not null) await prepared.DisposeAsync();
        }
    }
}
