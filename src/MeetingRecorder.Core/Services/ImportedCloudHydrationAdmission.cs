using MeetingRecorder.Core.Configuration;

namespace MeetingRecorder.Core.Services;

// Prepares one cloud-only import for a later comparison. It reads metadata and
// transcripts only: it never opens the cloud audio data stream or deletes work.
internal static class ImportedCloudHydrationAdmission
{
    internal enum Outcome { Deferred, Ready, Review }

    internal static async Task<Outcome> TryBeginAsync(SessionManifestStore store, string importManifest, AppConfig config,
        IReadOnlyList<MeetingOutputRecord> catalog, Func<bool> mayContinue, CancellationToken token,
        Func<string, ICloudHydrationSource>? openSource = null, Func<string, bool>? isCloud = null,
        Func<string, bool>? isLocal = null, Func<bool>? unmetered = null, Func<string, long>? availableFreeBytes = null,
        Func<bool>? workerRunning = null, Action<string>? checkpoint = null)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            checkpoint?.Invoke("input");
            var running = workerRunning ?? PublishedPartialRecoveryMaintenance.HasWorkerProcess;
            var cloud = isCloud ?? OneDriveAudioRetention.IsUnderConfiguredRoot;
            var local = isLocal ?? CloudFileStorageOptimizer.IsLocalContentReadable;
            var network = unmetered ?? CloudRecoveryEnvironment.IsConfirmedUnmetered;
            long Free(string path) => availableFreeBytes?.Invoke(path) ?? new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
            if (!mayContinue() || running() || !network() || !Path.IsPathFullyQualified(importManifest) ||
                !MeetingRecoverySourceInspector.InputsWithinRoots([importManifest], [config.WorkDir]) ||
                !CloudFileStorageOptimizer.IsLocalContentReadable(importManifest)) return Outcome.Deferred;
            using var budget = MeetingWorkerLifetimeGuard.TryAcquireBudget(config.WorkDir);
            if (budget is null || ImportedCloudHydrationGate.Exists(config.WorkDir)) return Outcome.Deferred;
            void CheckIdle()
            {
                token.ThrowIfCancellationRequested();
                if (!mayContinue() || running() || !network()) throw new IOException("Cloud import admission paused.");
            }
            if (ImportedCloudHydrationGate.HasUnsettledLocalIntent(config.WorkDir, CheckIdle, token)) return Outcome.Deferred;
            var first = await store.LoadAsync(importManifest, token);
            if (first.TranscriptionStatus is null || first.DiarizationStatus is null || first.SummarizationStatus is null || first.PublishStatus is null ||
                !ImportedWorkRetentionCleanup.IsCandidate(first)) return Outcome.Deferred;
            var sourcePath = Path.GetFullPath(first.ImportedSourceAudio!.OriginalPath);
            if (!cloud(sourcePath) || local(sourcePath) ||
                !string.Equals(Path.GetDirectoryName(sourcePath), Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.AudioOutputDir)), StringComparison.OrdinalIgnoreCase))
                return Outcome.Deferred;
            checkpoint?.Invoke("source-catalog");
            var matches = catalog.Where(record => record.AudioPath is not null &&
                string.Equals(Path.GetFullPath(record.AudioPath), sourcePath, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(record.ManifestPath)).Take(2).ToArray();
            if (matches.Length != 1 || matches[0] is not { ManifestPath: { } sourceManifest, MarkdownPath: { } markdown,
                    JsonPath: { } json, ReadyMarkerPath: { } ready } ||
                string.Equals(Path.GetFullPath(sourceManifest), Path.GetFullPath(importManifest), StringComparison.OrdinalIgnoreCase) ||
                !MeetingRecoverySourceInspector.InputsWithinRoots([sourceManifest], [config.WorkDir]) ||
                !MeetingRecoverySourceInspector.InputsWithinRoots([markdown, json, ready], [config.TranscriptOutputDir])) return Outcome.Review;
            var importRoot = Path.GetDirectoryName(Path.GetFullPath(importManifest))!;
            var sourceRoot = Path.GetDirectoryName(Path.GetFullPath(sourceManifest))!;
            var processing = Path.Combine(importRoot, "processing");
            var stagePath = Path.Combine(processing, "imported-source.wav");
            var jobPath = Path.Combine(importRoot, "import-job.json");
            if (!Directory.Exists(processing) || !CloudFileStorageOptimizer.IsLocalContentReadable(jobPath) ||
                !CloudFileStorageOptimizer.IsLocalContentReadable(sourceManifest)) return Outcome.Deferred;
            using var importWorker = MeetingWorkerLifetimeGuard.TryAcquire(importManifest);
            using var sourceWorker = MeetingWorkerLifetimeGuard.TryAcquire(sourceManifest);
            if (importWorker is null || sourceWorker is null) return Outcome.Deferred;
            using var importParents = CloudProtectedDirectoryChain.Open(config.WorkDir, processing);
            using var sourceParents = CloudProtectedDirectoryChain.Open(config.WorkDir, sourceRoot);
            await using var importMutation = MeetingArtifactMutationLock.TryAcquire(importManifest);
            await using var sourceMutation = MeetingArtifactMutationLock.TryAcquire(sourceManifest);
            if (importMutation is null || sourceMutation is null) return Outcome.Deferred;
            checkpoint?.Invoke("manifest-job");
            await using var importFile = ImportedWorkReceiptLease.Open(importManifest, importRoot, distinguishUnsafe: true);
            await using var sourceFile = ImportedWorkReceiptLease.Open(sourceManifest, sourceRoot, distinguishUnsafe: true);
            await using var jobFile = ImportedWorkReceiptLease.Open(jobPath, importRoot, distinguishUnsafe: true);
            var import = await store.LoadAsync(importManifest, token);
            var source = await store.LoadAsync(sourceManifest, token);
            var job = await ImportedCloudHydrationRecovery.ReadJobAsync(jobFile.Content, token);
            if (job?.Source is null || import.TranscriptionStatus is null || import.DiarizationStatus is null ||
                import.SummarizationStatus is null || import.PublishStatus is null || !ImportedWorkRetentionCleanup.IsCandidate(import)) return Outcome.Review;
            if (!ImportedWorkRetentionReceipt.Exists(importRoot) && (import.ImportedSourceAudio!.OutputStem is not null || job.ProbeReceipt is not null ||
                job.ReadinessSnapshot is not null || job.QueueIntent != Domain.ExternalAudioImportQueueIntent.None)) return Outcome.Deferred;
            bool Held() => ImportedOwnedRestage.ExistsOrThrow(Path.Combine(importRoot, "keep-audio")) ||
                ImportedOwnedRestage.ExistsOrThrow(Path.Combine(sourceRoot, "keep-audio")) ||
                import.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true || source.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true;
            void Check()
            {
                CheckIdle();
                if (Held() || PublishedPartialRecoveryMaintenance.HasPendingMutation(importManifest) ||
                    PublishedPartialRecoveryMaintenance.HasPendingMutation(sourceManifest) || ProtectedPublicationTransaction.Exists(importManifest) ||
                    ProtectedPublicationTransaction.Exists(sourceManifest)) throw new IOException("Cloud import admission is held.");
            }
            Check();
            await using var transcript = await DurableTranscriptEvidence.OpenAsync(config.TranscriptOutputDir, markdown, json, ready,
                source.SessionId, source.PartialAudioRecovery, token);
            if (transcript is null) return Outcome.Deferred;
            checkpoint?.Invoke("import-catalog");
            var importedOutputs = catalog.Where(record => record.ManifestPath is not null &&
                string.Equals(Path.GetFullPath(record.ManifestPath), Path.GetFullPath(importManifest), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (importedOutputs.Length > 1) return Outcome.Review;
            await using var importedTranscript = importedOutputs.Length == 1 && importedOutputs[0] is { MarkdownPath: { } imd, JsonPath: { } ij, ReadyMarkerPath: { } ir }
                ? await DurableTranscriptEvidence.OpenAsync(config.TranscriptOutputDir, imd, ij, ir, import.SessionId, import.PartialAudioRecovery, token)
                : null;
            // Legacy imports can be a projection of the source meeting with
            // no independently published import transcript. Modern imports
            // must have their own durable transcript if present in the catalog.
            var legacyProjection = importedOutputs.Length == 0 && import.ImportedSourceAudio!.OutputStem is null &&
                job.ProbeReceipt is null && job.ReadinessSnapshot is null && job.QueueIntent == Domain.ExternalAudioImportQueueIntent.None;
            if (!legacyProjection && importedTranscript is null) return Outcome.Deferred;
            using var stageHandle = OneDriveAudioRetention.OpenLocalAudioForVerifiedRemoval(stagePath);
            if (stageHandle.IsInvalid) return Outcome.Deferred;
            _ = ImportedOwnedRestage.GetIdentity(stageHandle);
            await using var stage = new FileStream(stageHandle, FileAccess.Read, 131072, false);
            using var sourceGuard = (openSource ?? (path => CloudOfflineSourceLease.Open(path)))(sourcePath);
            if (!sourceGuard.WasUnpinned || !sourceGuard.IsCurrentlyUnpinned || !sourceGuard.IsStillSynced() ||
                !sourceGuard.TryGetAllocatedBytes(out var allocated) || sourceGuard.Length != stage.Length ||
                sourceGuard.Length is <= 44 or > ImportedWorkRetentionReceipt.MaximumAudioBytes) return Outcome.Deferred;
            var workDrive = Path.GetPathRoot(Path.GetFullPath(config.WorkDir));
            var audioDrive = Path.GetPathRoot(sourcePath);
            if (workDrive is null || audioDrive is null || !ImportedWorkRestager.HasInitialSpace(Free(config.WorkDir), Free(sourcePath),
                    string.Equals(workDrive, audioDrive, StringComparison.OrdinalIgnoreCase), sourceGuard.Length)) return Outcome.Deferred;
            var record = new ImportedCloudHydrationIntent.Record(1,
                ImportedCloudHydrationIntent.IntentFor(job.JobId, import.SessionId, sourcePath, sourceGuard.Identity), job.JobId,
                import.SessionId, Path.GetFullPath(importManifest), source.SessionId, Path.GetFullPath(sourceManifest), sourcePath,
                sourceGuard.Identity, sourceGuard.Length, sourceGuard.LastWriteUtcTicks, allocated, true);
            checkpoint?.Invoke("job-linkage");
            if (!ImportedCloudHydrationRecovery.Matches(record, import, source, job, importRoot)) return Outcome.Review;
            void CheckEvidence()
            {
                Check();
                if (!sourceGuard.IsStillSynced() || !sourceGuard.IsCurrentlyUnpinned || local(sourcePath) || !transcript.IsStillDurable() ||
                    importedTranscript is not null && !importedTranscript.IsStillDurable() ||
                    Free(config.WorkDir) < TranscriptFirstRetention.PressureEvictionBytes || Free(sourcePath) < TranscriptFirstRetention.PressureEvictionBytes)
                    throw new IOException("Cloud import evidence changed.");
            }
            CheckEvidence();
            checkpoint?.Invoke("intent-journal");
            var begun = await ImportedCloudHydrationIntent.BeginAsync(importRoot, config, record, CheckEvidence, token);
            if (begun == ImportedCloudHydrationIntent.BeginState.Review) return Outcome.Review;
            if (begun != ImportedCloudHydrationIntent.BeginState.Created) return Outcome.Deferred;
            checkpoint?.Invoke("intent-created");
            var opened = await ImportedCloudHydrationIntent.OpenAsync(importRoot, config, token);
            if (opened.State != ImportedCloudHydrationIntent.OpenState.Ready || opened.Held is null) return Outcome.Deferred;
            await using var intent = opened.Held;
            await using var reference = await ImportedWorkSourceReference.EnsureCloudIntentAsync(intent, config, token, CheckEvidence);
            if (reference is null) return Outcome.Deferred;
            checkpoint?.Invoke("gate-journal");
            var gateResult = await ImportedCloudHydrationGate.BeginAsync(config, intent, reference, CheckEvidence, token);
            if (gateResult.Status == ImportedCloudHydrationGate.State.Review) return Outcome.Review;
            if (gateResult.Status != ImportedCloudHydrationGate.State.Created || gateResult.Held is null) return Outcome.Deferred;
            await using var gate = gateResult.Held;
            checkpoint?.Invoke("gate-created");
            CheckEvidence();
            return gate.IsHeld && intent.IsHeld && await ImportedWorkSourceReference.MatchesCloudIntentAsync(reference, intent, token)
                ? Outcome.Ready : Outcome.Deferred;
        }
        catch (OperationCanceledException) { throw; }
        catch (UnsafeImportedWorkReceiptException) { return Outcome.Review; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException or NotSupportedException or System.Security.SecurityException)
        { return Outcome.Deferred; }
    }
}
