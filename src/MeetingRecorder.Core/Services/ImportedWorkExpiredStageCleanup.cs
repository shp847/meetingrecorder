using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

/// <summary>Retires a restored staging copy after its source completed the 120-day policy.</summary>
internal static class ImportedWorkExpiredStageCleanup
{
    internal static async Task<long> TryReclaimAsync(SessionManifestStore store, string manifestPath, AppConfig config,
        Func<bool> mayContinue, CancellationToken token)
    {
        var root = Path.GetDirectoryName(manifestPath)!;
        if (ImportedCloudHydrationIntent.Exists(root) || !ImportedWorkRetentionReceipt.Exists(root) || !mayContinue()) return 0;
        var processing = Path.Combine(root, "processing");
        using var importWorker = MeetingWorkerLifetimeGuard.TryAcquire(manifestPath);
        if (importWorker is null) return 0;
        using var importParents = CloudProtectedDirectoryChain.Open(config.WorkDir, processing);
        await using var importMutation = MeetingArtifactMutationLock.TryAcquire(manifestPath);
        if (importMutation is null || PublishedPartialRecoveryMaintenance.HasPendingMutation(manifestPath) ||
            ProtectedPublicationTransaction.Exists(manifestPath)) return 0;
        await using var importManifestHandle = File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var manifest = await store.LoadAsync(manifestPath, token);
        if (!ImportedWorkRetentionCleanup.IsCandidate(manifest)) return 0;
        var jobPath = Path.Combine(root, "import-job.json");
        if (!CloudFileStorageOptimizer.IsLocalContentReadable(jobPath)) return 0;
        await using var jobHandle = File.Open(jobPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var loaded = await new ExternalAudioImportJobStore(jobPath).LoadAsync(token);
        var job = loaded.Job;
        if (job is null || !loaded.Schema.CanRead || !loaded.Schema.CanWrite || job.IsReadOnly ||
            (job.State != ExternalAudioImportJobState.Published && !(ImportedWorkRetentionCleanup.ReviewExpired(manifest) &&
                job.State is (ExternalAudioImportJobState.Queued or ExternalAudioImportJobState.Processing or ExternalAudioImportJobState.Failed))) ||
            string.IsNullOrWhiteSpace(job.StagedWorkIdentity)) return 0;
        var stage = Path.GetFullPath(Path.Combine(root, job.StagedWorkIdentity));
        var opened = await ImportedWorkRetentionJournal.OpenAsync(root, token);
        if (opened.State != ImportedWorkRetentionJournal.OpenState.Ready) return 0;
        await using var journal = opened.Lease!;
        var receipt = journal.Receipt;
        if (!receipt.IsValid(config.WorkDir, root, config.AudioOutputDir, job.JobId, manifest.SessionId,
                manifest.ImportedSourceAudio!.OriginalPath, stage) ||
            ImportedOwnedRestage.ExistsOrThrow(receipt.SourcePath)) return 0;
        var sourceRoot = Path.GetDirectoryName(receipt.SourceManifest)!;
        using var sourceWorker = MeetingWorkerLifetimeGuard.TryAcquire(receipt.SourceManifest);
        if (sourceWorker is null) return 0;
        using var sourceParents = CloudProtectedDirectoryChain.Open(config.WorkDir, sourceRoot);
        await using var sourceMutation = MeetingArtifactMutationLock.TryAcquire(receipt.SourceManifest);
        if (sourceMutation is null || PublishedPartialRecoveryMaintenance.HasPendingMutation(receipt.SourceManifest) ||
            ProtectedPublicationTransaction.Exists(receipt.SourceManifest)) return 0;
        await using var sourceManifestHandle = File.Open(receipt.SourceManifest, FileMode.Open, FileAccess.Read, FileShare.Read);
        var source = await store.LoadAsync(receipt.SourceManifest, token);
        if (source.SessionId != receipt.SourceSessionId || source.State != SessionState.Published ||
            source.PlaybackAudioExpiredAtUtc is not { } expired || source.AudioRetentionVerifiedAtUtc is not { } verified ||
            expired > DateTimeOffset.UtcNow || !TranscriptFirstRetention.HasExpired(verified, expired, 120) ||
            source.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true || source.ImportedWorkResume is not null) return 0;

        var protectedTranscriptPaths = new List<string>();
        bool Held() => ImportedOwnedRestage.ExistsOrThrow(Path.Combine(root, "keep-audio")) ||
            ImportedOwnedRestage.ExistsOrThrow(Path.Combine(sourceRoot, "keep-audio")) ||
            ImportedCloudHydrationIntent.Exists(root) ||
            manifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true ||
            source.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true;
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (!mayContinue()) throw new OperationCanceledException("Import retention paused.");
            if (Held() || ImportedOwnedRestage.ExistsOrThrow(receipt.SourcePath)) throw new IOException("Expired import retention changed.");
            if (protectedTranscriptPaths.Any(path => OneDriveAudioRetention.IsUnderConfiguredRoot(path) && !OneDriveAudioRetention.IsSynced(path)))
                throw new IOException("Transcript sync changed before audio expiry.");
        }
        if (Held()) return 0;

        var builder = new ArtifactPathBuilder();
        var title = string.IsNullOrWhiteSpace(source.DetectedTitle) ? source.SessionId : source.DetectedTitle;
        var stem = source.ImportedSourceAudio is { } imported
            ? imported.OutputStem ?? builder.BuildImportedFileStem(source.Platform, source.StartedAtUtc, title, source.SessionId)
            : builder.BuildFileStem(source.Platform, source.StartedAtUtc, title);
        if (string.IsNullOrWhiteSpace(stem) || Path.GetFileName(stem) != stem ||
            !string.Equals(stem, Path.GetFileNameWithoutExtension(receipt.SourcePath), StringComparison.OrdinalIgnoreCase)) return 0;
        var transcripts = new List<(string Stem, string SessionId, PartialAudioRecoveryInfo? Coverage)>
        { (stem, source.SessionId, source.PartialAudioRecovery) };
        if (manifest.ImportedSourceAudio.OutputStem is { Length: > 0 } importStem)
        {
            if (Path.GetFileName(importStem) != importStem) return 0;
            transcripts.Add((importStem, manifest.SessionId, manifest.PartialAudioRecovery));
        }
        var sidecarRoot = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
        using var textParents = CloudProtectedDirectoryChain.Open(config.TranscriptOutputDir, config.TranscriptOutputDir);
        using var sidecarParents = CloudProtectedDirectoryChain.Open(config.TranscriptOutputDir, sidecarRoot);
        var leases = new List<FileStream>();
        try
        {
            foreach (var transcript in transcripts)
            {
                var markdown = Path.Combine(config.TranscriptOutputDir, transcript.Stem + ".md");
                var json = Path.Combine(sidecarRoot, transcript.Stem + ".json");
                var ready = Path.Combine(sidecarRoot, transcript.Stem + ".ready");
                var paths = new[] { markdown, json, ready };
                if (paths.Any(path => !CloudFileStorageOptimizer.IsLocalContentReadable(path) ||
                    OneDriveAudioRetention.IsUnderConfiguredRoot(path) && !OneDriveAudioRetention.IsSynced(path))) return 0;
                foreach (var path in paths) leases.Add(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                protectedTranscriptPaths.AddRange(paths);
                if (!await TranscriptFirstRetention.HasVerifiedTranscriptAsync(markdown, json, ready, transcript.SessionId, token) ||
                    !await TranscriptFirstRetention.HasMatchingRecoveryCoverageAsync(json, transcript.Coverage, token)) return 0;
            }
            Check();
            if (receipt.Version == 2)
            {
                var deltaPath = Path.Combine(processing, $".import-delta-{receipt.Intent:N}.bin");
                // A stop after stage removal can leave a committed owner record.
                // Retire it only after the expired receipt and delta agree.
                var ownerResult = await ImportedWorkDeltaLease.RecoverAsync(root, receipt.Intent,
                    async (owner, candidate, isFinal, cancellation) =>
                    {
                        if (owner.StageLength != receipt.Length || receipt.DeltaSha256 is null ||
                            !string.Equals(owner.StageSha256, receipt.Sha256, StringComparison.OrdinalIgnoreCase))
                            return ImportedWorkDeltaLease.RecoveryDecision.Wait;
                        if (candidate is null) return ImportedWorkDeltaLease.RecoveryDecision.RemoveRedundant;
                        if (!isFinal || candidate.Length != receipt.DeltaLength) return ImportedWorkDeltaLease.RecoveryDecision.Wait;
                        var digest = await IdleRetentionHash.ComputeAsync(candidate, Check, cancellation);
                        return string.Equals(digest, receipt.DeltaSha256, StringComparison.OrdinalIgnoreCase)
                            ? ImportedWorkDeltaLease.RecoveryDecision.RetainCommitted
                            : ImportedWorkDeltaLease.RecoveryDecision.Wait;
                    }, Check, token);
                if (ownerResult is ImportedWorkDeltaLease.RecoveryResult.Deferred or ImportedWorkDeltaLease.RecoveryResult.Review) return 0;
                await using var delta = ImportedOwnedRestage.ExistsOrThrow(deltaPath)
                    ? ImportedWorkReceiptLease.Open(deltaPath, root, distinguishUnsafe: true) : null;
                if (delta is not null)
                {
                    if (delta.Content.Length != receipt.DeltaLength || receipt.DeltaSha256 is null) return 0;
                    var deltaHash = await IdleRetentionHash.ComputeAsync(delta.Content, Check, token);
                    if (!string.Equals(deltaHash, receipt.DeltaSha256, StringComparison.OrdinalIgnoreCase)) return 0;
                }
                FileStream? stageStream = null;
                try
                {
                    if (ImportedOwnedRestage.ExistsOrThrow(stage))
                    {
                        var stageHandle = OneDriveAudioRetention.OpenLocalAudioForVerifiedRemoval(stage);
                        if (stageHandle.IsInvalid) { stageHandle.Dispose(); return 0; }
                        stageStream = new FileStream(stageHandle, FileAccess.Read, 131072, false);
                        var stageIdentity = ImportedOwnedRestage.GetIdentity(stageStream.SafeFileHandle);
                        if (stageStream.Length != receipt.Length || File.GetLastWriteTimeUtc(stage).Ticks != receipt.LastWriteUtcTicks) return 0;
                        var stageHash = await IdleRetentionHash.ComputeAsync(stageStream, Check, token);
                        if (!string.Equals(stageHash, receipt.Sha256, StringComparison.OrdinalIgnoreCase) ||
                            ImportedOwnedRestage.GetIdentity(stageStream.SafeFileHandle) != stageIdentity ||
                            File.GetLastWriteTimeUtc(stage).Ticks != receipt.LastWriteUtcTicks) return 0;
                    }
                    Check();
                    if (PublishedPartialRecoveryMaintenance.HasPendingMutation(manifestPath) ||
                        PublishedPartialRecoveryMaintenance.HasPendingMutation(receipt.SourceManifest)) return 0;
                    var saved = 0L;
                    if (stageStream is not null)
                    {
                        var allocated = ImportedOwnedRestage.GetAllocatedBytes(stageStream.SafeFileHandle);
                        if (!OneDriveAudioRetention.RemoveVerifiedLocalAudio(stageStream.SafeFileHandle)) return 0;
                        saved += allocated;
                    }
                    if (delta is not null)
                    {
                        Check();
                        var allocated = ImportedOwnedRestage.GetAllocatedBytes(delta.Content.SafeFileHandle);
                        delta.Retire();
                        saved += allocated;
                    }
                    return saved;
                }
                finally { if (stageStream is not null) await stageStream.DisposeAsync(); }
            }
            using var handle = OneDriveAudioRetention.OpenLocalAudioForVerifiedRemoval(stage);
            if (handle.IsInvalid) return 0;
            var identity = ImportedOwnedRestage.GetIdentity(handle);
            await using var staged = new FileStream(handle, FileAccess.Read, 131072, false);
            if (staged.Length != receipt.Length || File.GetLastWriteTimeUtc(stage).Ticks != receipt.LastWriteUtcTicks) return 0;
            var hash = await IdleRetentionHash.ComputeAsync(staged, Check, token);
            if (!string.Equals(hash, receipt.Sha256, StringComparison.OrdinalIgnoreCase) ||
                ImportedOwnedRestage.GetIdentity(staged.SafeFileHandle) != identity ||
                File.GetLastWriteTimeUtc(stage).Ticks != receipt.LastWriteUtcTicks ||
                PublishedPartialRecoveryMaintenance.HasPendingMutation(manifestPath) ||
                PublishedPartialRecoveryMaintenance.HasPendingMutation(receipt.SourceManifest)) return 0;
            Check();
            return OneDriveAudioRetention.RemoveVerifiedLocalAudio(staged.SafeFileHandle) ? staged.Length : 0;
        }
        finally { foreach (var lease in leases) await lease.DisposeAsync(); }
    }
}
