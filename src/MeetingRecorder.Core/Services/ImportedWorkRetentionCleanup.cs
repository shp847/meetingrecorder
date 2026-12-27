using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

/// <summary>Reclaims only a byte-proven imported work copy with a durable restage receipt.</summary>
internal static class ImportedWorkRetentionCleanup
{
    internal static async Task<long> TryReclaimAsync(SessionManifestStore store, string manifestPath, AppConfig config,
        IReadOnlyList<MeetingOutputRecord> catalog, Func<bool> mayContinue, CancellationToken token,
        Func<string, bool>? isCloudSource = null, Func<string, ICloudEvidenceGuard>? openSource = null,
        Func<string, bool>? isLocalSource = null, Action<string>? checkpoint = null,
        Func<string, long>? availableFreeBytes = null)
    {
        isCloudSource ??= OneDriveAudioRetention.IsUnderConfiguredRoot;
        openSource ??= path => CloudOfflineSourceLease.Open(path);
        isLocalSource ??= CloudFileStorageOptimizer.IsLocalContentReadable;
        if (!mayContinue() || !MeetingRecoverySourceInspector.InputsWithinRoots([manifestPath], [config.WorkDir]) ||
            !CloudFileStorageOptimizer.IsLocalContentReadable(manifestPath)) return 0;
        var first = await store.LoadAsync(manifestPath, token);
        if (!IsCandidate(first)) return 0;
        var sourcePath = Path.GetFullPath(first.ImportedSourceAudio!.OriginalPath);
        if (!isCloudSource(sourcePath) ||
            !string.Equals(Path.GetDirectoryName(sourcePath), Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.AudioOutputDir)),
                StringComparison.OrdinalIgnoreCase)) return 0;
        try { _ = File.GetAttributes(sourcePath); }
        catch (FileNotFoundException)
        { return await ImportedWorkExpiredStageCleanup.TryReclaimAsync(store, manifestPath, config, mayContinue, token); }
        catch (DirectoryNotFoundException)
        { return await ImportedWorkExpiredStageCleanup.TryReclaimAsync(store, manifestPath, config, mayContinue, token); }
        if (!isLocalSource(sourcePath)) return 0;
        var matches = catalog.Where(record => record.AudioPath is not null &&
            string.Equals(Path.GetFullPath(record.AudioPath), sourcePath, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(record.ManifestPath)).Take(2).ToArray();
        if (matches.Length != 1 || matches[0] is not { ManifestPath: { } sourceManifestPath, MarkdownPath: { } markdown,
                JsonPath: { } json, ReadyMarkerPath: { } ready } ||
            !MeetingRecoverySourceInspector.InputsWithinRoots([sourceManifestPath], [config.WorkDir]) ||
            !MeetingRecoverySourceInspector.InputsWithinRoots([markdown, json, ready], [config.TranscriptOutputDir]) ||
            string.Equals(Path.GetFullPath(sourceManifestPath), Path.GetFullPath(manifestPath), StringComparison.OrdinalIgnoreCase)) return 0;

        var sessionRoot = Path.GetDirectoryName(manifestPath)!;
        var sourceRoot = Path.GetDirectoryName(sourceManifestPath)!;
        var processing = Path.Combine(sessionRoot, "processing");
        var stagePath = Path.Combine(processing, "imported-source.wav");
        var jobPath = Path.Combine(sessionRoot, "import-job.json");
        if (!Directory.Exists(processing) || !CloudFileStorageOptimizer.IsLocalContentReadable(jobPath) ||
            !CloudFileStorageOptimizer.IsLocalContentReadable(sourceManifestPath) ||
            !new[] { manifestPath + ".artifact-lock", sourceManifestPath + ".artifact-lock", stagePath }
                .All(TranscriptFirstRetention.IsOwnedPath)) return 0;
        using var importWorker = MeetingWorkerLifetimeGuard.TryAcquire(manifestPath);
        if (importWorker is null) return 0;
        using var sourceWorker = MeetingWorkerLifetimeGuard.TryAcquire(sourceManifestPath);
        if (sourceWorker is null) return 0;
        using var importParents = CloudProtectedDirectoryChain.Open(config.WorkDir, processing);
        using var sourceParents = CloudProtectedDirectoryChain.Open(config.WorkDir, sourceRoot);
        using var textParents = CloudProtectedDirectoryChain.Open(config.TranscriptOutputDir, Path.GetDirectoryName(markdown)!);
        using var sidecarParents = CloudProtectedDirectoryChain.Open(config.TranscriptOutputDir, Path.GetDirectoryName(json)!);
        if (!string.Equals(Path.GetDirectoryName(json), Path.GetDirectoryName(ready), StringComparison.OrdinalIgnoreCase)) return 0;
        await using var importMutation = MeetingArtifactMutationLock.TryAcquire(manifestPath);
        if (importMutation is null) return 0;
        await using var sourceMutation = MeetingArtifactMutationLock.TryAcquire(sourceManifestPath);
        if (sourceMutation is null || PublishedPartialRecoveryMaintenance.HasPendingMutation(manifestPath) ||
            PublishedPartialRecoveryMaintenance.HasPendingMutation(sourceManifestPath) ||
            ProtectedPublicationTransaction.Exists(manifestPath) || ProtectedPublicationTransaction.Exists(sourceManifestPath)) return 0;

        // Hold metadata and transcript handles throughout proof and removal.
        await using var importManifestHandle = File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var sourceManifestHandle = File.Open(sourceManifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var jobHandle = File.Open(jobPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var manifest = await store.LoadAsync(manifestPath, token);
        var sourceManifest = await store.LoadAsync(sourceManifestPath, token);
        var loaded = await new ExternalAudioImportJobStore(jobPath).LoadAsync(token);
        var job = loaded.Job;
        if (!IsCandidate(manifest) || sourceManifest.State != SessionState.Published ||
            sourceManifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true ||
            sourceManifest.ImportedWorkResume is not null || job is null || !loaded.Schema.CanRead || !loaded.Schema.CanWrite ||
            job.IsReadOnly || (job.State != ExternalAudioImportJobState.Published &&
                !(ReviewExpired(manifest) && job.State is (ExternalAudioImportJobState.Queued or ExternalAudioImportJobState.Processing or ExternalAudioImportJobState.Failed))) ||
            !string.Equals(job.SessionId, manifest.SessionId, StringComparison.Ordinal) ||
            !job.Source.SourceRetained || string.IsNullOrWhiteSpace(job.Source.OriginalLocator) ||
            !string.Equals(Path.GetFullPath(job.Source.OriginalLocator), sourcePath, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(job.StagedWorkIdentity) ||
            !string.Equals(Path.GetFullPath(Path.Combine(sessionRoot, job.StagedWorkIdentity)), stagePath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(manifest.ImportedSourceAudio!.OriginalPath), sourcePath, StringComparison.OrdinalIgnoreCase) ||
            job.ProbeReceipt is null && job.ReadinessSnapshot is not null) return 0;
        var existingMarker = ImportedWorkRetentionReceipt.Exists(sessionRoot);
        if (!existingMarker && (manifest.ImportedSourceAudio.OutputStem is not null || job.ProbeReceipt is not null ||
            job.ReadinessSnapshot is not null || job.QueueIntent != ExternalAudioImportQueueIntent.None)) return 0;

        bool Held() => ImportedOwnedRestage.ExistsOrThrow(Path.Combine(sessionRoot, "keep-audio")) ||
            ImportedOwnedRestage.ExistsOrThrow(Path.Combine(sourceRoot, "keep-audio")) ||
            manifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true ||
            sourceManifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true;
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (!mayContinue()) throw new OperationCanceledException("Import retention paused.");
            if (Held()) throw new IOException("Import retention is held.");
        }
        if (Held()) return 0;
        Check();
        if (!new[] { markdown, json, ready }.All(CloudFileStorageOptimizer.IsLocalContentReadable)) return 0;
        await using var markdownHandle = File.Open(markdown, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var jsonHandle = File.Open(json, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var readyHandle = File.Open(ready, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!await TranscriptFirstRetention.HasVerifiedTranscriptAsync(markdown, json, ready, sourceManifest.SessionId, token) ||
            !await TranscriptFirstRetention.HasMatchingRecoveryCoverageAsync(json, sourceManifest.PartialAudioRecovery, token)) return 0;

        using var stageHandle = OneDriveAudioRetention.OpenLocalAudioForVerifiedRemoval(stagePath);
        if (stageHandle.IsInvalid) return 0;
        var stageIdentity = ImportedOwnedRestage.GetIdentity(stageHandle);
        await using var staged = new FileStream(stageHandle, FileAccess.Read, 131072, false);
        if (staged.Length is <= 44 or > ImportedWorkRetentionReceipt.MaximumAudioBytes) return 0;
        var lastWrite = File.GetLastWriteTimeUtc(stagePath);
        using var source = openSource(sourcePath);
        if (!source.IsStillSynced()) return 0;
        await using var audio = ImportedWorkRestager.OpenVerifiedContent(sourcePath, source.Identity);
        void CheckProof()
        {
            Check();
            if (!source.IsStillSynced() || !isLocalSource(sourcePath))
                throw new IOException("Retained source changed during import verification.");
        }
        var existingUsesDelta = false;
        if (existingMarker)
        {
            var existing = await ImportedWorkRetentionJournal.OpenAsync(sessionRoot, token);
            if (existing.State != ImportedWorkRetentionJournal.OpenState.Ready) return 0;
            await using var held = existing.Lease!;
            existingUsesDelta = held.Receipt.Version == 2;
        }
        var hash = await ImportedWorkRetentionProof.CompareAsync(staged, audio, staged.Length, CheckProof, token);
        if (hash is null || existingUsesDelta)
        {
            var identity = new ImportedWorkRetentionReceipt(1, Guid.NewGuid(), job.JobId, manifest.SessionId, sourceManifest.SessionId,
                sourceManifestPath, sourcePath, stagePath, source.Identity, new string('0', 64), staged.Length, lastWrite.Ticks);
            async Task<bool> FinalCheck(CancellationToken cancellation) =>
                !PublishedPartialRecoveryMaintenance.HasPendingMutation(manifestPath) &&
                !PublishedPartialRecoveryMaintenance.HasPendingMutation(sourceManifestPath) &&
                ImportedOwnedRestage.GetIdentity(staged.SafeFileHandle) == stageIdentity &&
                File.GetLastWriteTimeUtc(stagePath) == lastWrite &&
                await TranscriptFirstRetention.HasVerifiedTranscriptAsync(markdown, json, ready, sourceManifest.SessionId, cancellation);
            return await ImportedWorkDeltaCleanup.TryReclaimAsync(config, sessionRoot, manifestPath, identity, staged, audio,
                existingMarker, CheckProof, FinalCheck, token, checkpoint, availableFreeBytes);
        }
        var receipt = new ImportedWorkRetentionReceipt(1, Guid.NewGuid(), job.JobId, manifest.SessionId, sourceManifest.SessionId,
            sourceManifestPath, sourcePath, stagePath, source.Identity, hash, staged.Length, lastWrite.Ticks);
        if (!receipt.IsValid(config.WorkDir, sessionRoot, config.AudioOutputDir, job.JobId, manifest.SessionId, sourcePath, stagePath)) return 0;
        IAsyncDisposable? journal = null;
        var durableReceipt = receipt;
        try
        {
            if (existingMarker)
            {
                var opened = await ImportedWorkRetentionJournal.OpenAsync(sessionRoot, token);
                if (opened.State != ImportedWorkRetentionJournal.OpenState.Ready) return 0;
                var held = opened.Lease!;
                journal = held;
                var prior = held.Receipt;
                if (!prior.IsValid(config.WorkDir, sessionRoot, config.AudioOutputDir, job.JobId, manifest.SessionId, sourcePath, stagePath) ||
                    prior.SourceSessionId != sourceManifest.SessionId ||
                    !string.Equals(prior.SourceManifest, sourceManifestPath, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(prior.Sha256, hash, StringComparison.OrdinalIgnoreCase) ||
                    prior.Length != staged.Length || prior.LastWriteUtcTicks != lastWrite.Ticks) return 0;
                durableReceipt = prior;
            }
            else
            {
                journal = await ImportedWorkRetentionJournal.TryCreateAsync(sessionRoot, receipt, CheckProof, token,
                    () => checkpoint?.Invoke("receipt-temp"));
                if (journal is null) return 0;
            }
            checkpoint?.Invoke("receipt");
            await ImportedWorkRetentionJournal.SweepTemporariesAsync(sessionRoot, durableReceipt, config,
                CheckProof, DateTimeOffset.UtcNow, token);
            await using var reference = await ImportedWorkSourceReference.EnsureAsync(durableReceipt, manifestPath, config, token,
                () => checkpoint?.Invoke("reference-temp"));
            if (reference is null) return 0;
            checkpoint?.Invoke("reference");
            CheckProof();
            if (PublishedPartialRecoveryMaintenance.HasPendingMutation(manifestPath) ||
                PublishedPartialRecoveryMaintenance.HasPendingMutation(sourceManifestPath) ||
                ImportedOwnedRestage.GetIdentity(staged.SafeFileHandle) != stageIdentity ||
                File.GetLastWriteTimeUtc(stagePath) != lastWrite ||
                !await TranscriptFirstRetention.HasVerifiedTranscriptAsync(markdown, json, ready, sourceManifest.SessionId, token)) return 0;
            CheckProof();
            if (!OneDriveAudioRetention.RemoveVerifiedLocalAudio(staged.SafeFileHandle)) return 0;
            var reclaimed = staged.Length;
            checkpoint?.Invoke("deleted");
            return reclaimed;
        }
        finally { if (journal is not null) await journal.DisposeAsync(); }
    }

    internal static bool ReviewExpired(MeetingSessionManifest manifest) =>
        manifest.ImportedWorkReviewSinceUtc is { } review && TranscriptFirstRetention.HasExpired(review, DateTimeOffset.UtcNow, 60);

    internal static bool IsCandidate(MeetingSessionManifest manifest)
    {
        var reviewExpired = ReviewExpired(manifest);
        return (manifest.State == SessionState.Published || reviewExpired && manifest.State is (SessionState.Queued or SessionState.Processing or SessionState.Failed)) &&
            manifest.ImportedSourceAudio is { SourceRetained: true } &&
            (manifest.ImportedWorkResume is null || reviewExpired) && manifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts != true &&
            manifest.PartialAudioRecovery is null && manifest.PendingPublishedAudioCleanup is null &&
            (!PublishedSessionWorkCleanupService.HasPendingStageWork(manifest) || reviewExpired);
    }
}
