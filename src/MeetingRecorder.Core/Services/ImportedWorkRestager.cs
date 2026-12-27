using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

/// <summary>Restores an app-owned import staging file from previously retained evidence.</summary>
internal static class ImportedWorkRestager
{
    private const long ReserveBytes = TranscriptFirstRetention.PressureEvictionBytes;
    internal enum Outcome { None, Ready, Deferred, Review }
    internal sealed record Result(Outcome Outcome, int ReviewCount = 0);

    // A crashed restage may leave a cloud file hydrated. Restore its prior
    // unpin intent during idle maintenance without re-creating staged audio.
    internal static async Task RestorePendingUnpinAsync(SessionManifestStore store, string manifestPath,
        AppConfig config, Func<bool> mayContinue, CancellationToken token)
    {
        var root = Path.GetDirectoryName(manifestPath);
        if (root is null || !mayContinue() || !ImportedWorkRetentionReceipt.Exists(root) ||
            !CloudHydrationIntent.Exists(root) || !CloudFileStorageOptimizer.IsLocalContentReadable(manifestPath)) return;
        using var worker = MeetingWorkerLifetimeGuard.TryAcquire(manifestPath);
        if (worker is null || !mayContinue()) return;
        var manifest = await store.LoadAsync(manifestPath, token);
        var jobPath = Path.Combine(root, "import-job.json");
        if (manifest.ImportedSourceAudio is null || !CloudFileStorageOptimizer.IsLocalContentReadable(jobPath)) return;
        var loaded = await new ExternalAudioImportJobStore(jobPath).LoadAsync(token);
        var job = loaded.Job;
        if (job is null || !loaded.Schema.CanRead || string.IsNullOrWhiteSpace(job.StagedWorkIdentity) ||
            !string.Equals(job.SessionId, manifest.SessionId, StringComparison.Ordinal)) return;
        var stage = Path.GetFullPath(Path.Combine(root, job.StagedWorkIdentity));
        if (!mayContinue()) return;
        _ = await TryRestoreAsync(store, manifest, job, manifestPath, stage, config, token, restoreUnpinOnly: true);
    }

    internal static async Task<Result> TryRestoreAsync(SessionManifestStore store, MeetingSessionManifest manifest,
        ExternalAudioImportJob job, string manifestPath, string stagedPath, AppConfig? config, CancellationToken token,
        bool restoreUnpinOnly = false)
    {
        var sessionRoot = Path.GetDirectoryName(manifestPath);
        if (sessionRoot is null || !ImportedWorkRetentionReceipt.Exists(sessionRoot)) return new(Outcome.None);
        if (ImportedCloudHydrationIntent.Exists(sessionRoot)) return new(Outcome.Deferred);
        if (config is null || manifest.ImportedSourceAudio is null ||
            !MeetingRecoverySourceInspector.InputsWithinRoots([manifestPath], [config.WorkDir]) ||
            !TranscriptFirstRetention.IsOwnedPath(manifestPath + ".artifact-lock"))
            return new(Outcome.Review);
        try
        {
            var processing = Path.Combine(sessionRoot, "processing");
            using var parents = CloudProtectedDirectoryChain.Open(config.WorkDir, processing);
            await using var mutation = MeetingArtifactMutationLock.TryAcquire(manifestPath);
            if (mutation is null || ImportedCloudHydrationIntent.Exists(sessionRoot)) return new(Outcome.Deferred);
            // Holds may have changed after the caller's initial observation.
            manifest = await store.LoadAsync(manifestPath, token);
            if (manifest.ImportedSourceAudio is null ||
                !string.Equals(manifest.SessionId, job.SessionId, StringComparison.Ordinal)) return new(Outcome.Review);
            var opened = await ImportedWorkRetentionJournal.OpenAsync(sessionRoot, token);
            if (opened.State != ImportedWorkRetentionJournal.OpenState.Ready)
                return new(opened.State == ImportedWorkRetentionJournal.OpenState.Invalid ? Outcome.Review : Outcome.Deferred);
            await using var journal = opened.Lease!;
            var receipt = journal.Receipt;
            if (!receipt.IsValid(config.WorkDir, sessionRoot, config.AudioOutputDir, job.JobId, manifest.SessionId,
                    manifest.ImportedSourceAudio.OriginalPath, stagedPath))
                return new(Outcome.Review);

            var sourceRoot = Path.GetDirectoryName(receipt.SourceManifest)!;
            var needsSource = !ImportedOwnedRestage.ExistsOrThrow(stagedPath) || CloudHydrationIntent.Exists(sessionRoot);
            using var sourceParents = needsSource ? CloudProtectedDirectoryChain.Open(config.WorkDir, sourceRoot) : null;
            if (needsSource && !TranscriptFirstRetention.IsOwnedPath(receipt.SourceManifest + ".artifact-lock"))
                return new(Outcome.Review);
            using var sourceWorker = needsSource ? MeetingWorkerLifetimeGuard.TryAcquire(receipt.SourceManifest) : null;
            if (needsSource && sourceWorker is null) return new(Outcome.Deferred);
            await using var sourceMutation = needsSource ? MeetingArtifactMutationLock.TryAcquire(receipt.SourceManifest) : null;
            if (needsSource && sourceMutation is null) return new(Outcome.Deferred);
            var sourceProtected = false;
            if (needsSource)
            {
                try
                {
                    _ = File.GetAttributes(receipt.SourceManifest);
                    _ = File.GetAttributes(receipt.SourcePath);
                }
                catch (FileNotFoundException) { return new(Outcome.Review); }
                catch (DirectoryNotFoundException) { return new(Outcome.Review); }
                var sourceManifest = await store.LoadAsync(receipt.SourceManifest, token);
                if (!string.Equals(sourceManifest.SessionId, receipt.SourceSessionId, StringComparison.Ordinal))
                    return new(Outcome.Review);
                sourceProtected = sourceManifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true;
            }
            bool IsHeld() => File.Exists(Path.Combine(sessionRoot, "keep-audio")) ||
                File.Exists(Path.Combine(sourceRoot, "keep-audio")) || sourceProtected ||
                manifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true;
            var allowed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            { [receipt.SourcePath] = receipt.Version == 2 ? receipt.SourceSha256! : receipt.Sha256 };
            async Task<bool> RestoreUnpin(CancellationToken cancellation)
            {
                var restored = await CloudHydrationIntent.RestoreCoreAsync(sessionRoot, receipt.SessionId,
                    config.AudioOutputDir, allowed, IsHeld,
                    (record, ct) => CloudHydrationIntent.RestoreOneDriveAsync(record, IsHeld, ct), cancellation);
                return restored != CloudHydrationIntent.Result.Waiting;
            }
            Task<bool> PreserveUnpin(string identity, CancellationToken cancellation) =>
                CloudHydrationIntent.BeginAsync(sessionRoot, receipt.SessionId, config.AudioOutputDir,
                    receipt.SourcePath, identity, receipt.Version == 2 ? receipt.SourceSha256! : receipt.Sha256, cancellation);

            if (restoreUnpinOnly)
                return new(await RestoreUnpin(token) ? Outcome.Ready : Outcome.Deferred);

            long Free(string path) => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
            var workDrive = Path.GetPathRoot(Path.GetFullPath(config.WorkDir));
            var audioDrive = Path.GetPathRoot(Path.GetFullPath(receipt.SourcePath));
            if (workDrive is null || audioDrive is null) return new(Outcome.Deferred);
            bool EnoughInitialSpace() => HasInitialSpace(Free(config.WorkDir), Free(receipt.SourcePath),
                string.Equals(workDrive, audioDrive, StringComparison.OrdinalIgnoreCase), receipt.Length);
            bool ReserveStillAvailable() => Free(config.WorkDir) >= ReserveBytes && Free(receipt.SourcePath) >= ReserveBytes;

            var deltaPath = Path.Combine(processing, $".import-delta-{receipt.Intent:N}.bin");
            var needsDifference = receipt.Version == 2 && !ImportedOwnedRestage.ExistsOrThrow(stagedPath);
            if (needsDifference && !ImportedOwnedRestage.ExistsOrThrow(deltaPath)) return new(Outcome.Review);
            await using var difference = needsDifference
                ? ImportedWorkReceiptLease.Open(deltaPath, sessionRoot, distinguishUnsafe: true)
                : null;
            return await RestoreCoreAsync(receipt, stagedPath,
                () => CloudOfflineSourceLease.Open(receipt.SourcePath),
                identity => OpenVerifiedContent(receipt.SourcePath, identity),
                EnoughInitialSpace, ReserveStillAvailable, CloudRecoveryEnvironment.IsConfirmedUnmetered,
                PreserveUnpin, RestoreUnpin, token, difference?.Content);
        }
        catch (OperationCanceledException) { throw; }
        catch (UnsafeImportedWorkReceiptException) { return new(Outcome.Review); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException)
        { return new(Outcome.Deferred); }
    }

    internal static bool HasInitialSpace(long workFree, long audioFree, bool sameDrive, long length) =>
        length is > 0 and <= ImportedWorkRetentionReceipt.MaximumAudioBytes &&
        (sameDrive ? workFree >= ReserveBytes + 2 * length :
            workFree >= ReserveBytes + length && audioFree >= ReserveBytes + length);

    // Caller keeps protected source and delta handles open, and holds the
    // session locks and source-synchronization guard for the entire operation.
    internal static Task RestoreDifferenceAsync(ImportedWorkRetentionReceipt receipt, Stream source, Stream delta,
        string stagedPath, Action check, CancellationToken token)
    {
        if (receipt.Version != 2 || receipt.SourceSha256 is null || receipt.DeltaSha256 is null)
            throw new IOException("A valid difference receipt is required.");
        var proof = new ImportedWorkDeltaCodec.Proof(receipt.Length, receipt.DeltaLength,
            receipt.SourceSha256, receipt.Sha256, receipt.DeltaSha256);
        return ImportedOwnedRestage.CopyAsync(receipt.Intent, Stream.Null, stagedPath, receipt.Sha256, receipt.Length,
            new DateTime(receipt.LastWriteUtcTicks, DateTimeKind.Utc), check, token,
            producer: async (output, cancellation) =>
            {
                if (!await ImportedWorkDeltaCodec.VerifyAsync(source, delta, output, proof, check, cancellation))
                    throw new ImportedRestageContentMismatchException("Difference or retained source does not match its receipt.");
            });
    }

    internal static async Task<Result> RestoreCoreAsync(ImportedWorkRetentionReceipt receipt, string stagedPath,
        Func<ICloudEvidenceGuard> openSource, Func<string, Stream> openContent,
        Func<bool> enoughInitialSpace, Func<bool> reserveStillAvailable, Func<bool> unmetered,
        Func<string, CancellationToken, Task<bool>> preserveUnpin,
        Func<CancellationToken, Task<bool>> restoreUnpin, CancellationToken token, Stream? difference = null)
    {
        var directory = Path.GetDirectoryName(stagedPath)!;
        var sweep = ImportedOwnedRestage.Sweep(receipt.Intent, directory, stagedPath);
        if (sweep.Deferred) return new(Outcome.Deferred, sweep.ReviewCount);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!await restoreUnpin(token)) return new(Outcome.Deferred, sweep.ReviewCount);
            if (ImportedOwnedRestage.ExistsOrThrow(stagedPath))
            {
                var verified = await ImportedOwnedRestage.VerifyStageAsync(stagedPath, receipt.Sha256, receipt.Length,
                    receipt.LastWriteUtcTicks, token.ThrowIfCancellationRequested, token);
                return new(verified ? Outcome.Ready : Outcome.Review, sweep.ReviewCount + (verified ? 0 : 1));
            }
            if (!unmetered() || !enoughInitialSpace()) return new(Outcome.Deferred, sweep.ReviewCount);
            var pendingUnpin = false;
            var outcome = Outcome.Deferred;
            try
            {
                using var source = openSource();
                // OneDrive can replace a synced placeholder without changing its
                // content. Bind the open handle to its current identity, then
                // require the durable content hash before publishing the stage.
                if (source.Length != receipt.Length)
                    return new(Outcome.Review, sweep.ReviewCount + 1);
                if (!source.IsStillSynced()) return new(Outcome.Deferred, sweep.ReviewCount);
                if (source.WasUnpinned)
                {
                    if (!await preserveUnpin(source.Identity, token)) return new(Outcome.Deferred, sweep.ReviewCount);
                    pendingUnpin = true;
                }
                using var content = openContent(source.Identity);
                void Check()
                {
                    token.ThrowIfCancellationRequested();
                    if (!source.IsStillSynced() || !unmetered() || !reserveStillAvailable())
                        throw new IOException("Imported restaging conditions changed.");
                }
                if (receipt.Version == 2)
                {
                    if (difference is null) throw new ImportedRestageContentMismatchException("Difference is unavailable.");
                    await RestoreDifferenceAsync(receipt, content, difference, stagedPath, Check, token);
                }
                else
                    await ImportedOwnedRestage.CopyAsync(receipt.Intent, content, stagedPath, receipt.Sha256, receipt.Length,
                        new DateTime(receipt.LastWriteUtcTicks, DateTimeKind.Utc), Check, token);
                outcome = Outcome.Ready;
            }
            catch (ImportedRestageContentMismatchException) { outcome = Outcome.Review; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { outcome = Outcome.Deferred; }
            finally
            {
                if (pendingUnpin)
                {
                    try { if (!await restoreUnpin(CancellationToken.None)) outcome = Outcome.Deferred; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { outcome = Outcome.Deferred; }
                }
            }
            return new(outcome, sweep.ReviewCount + (outcome == Outcome.Review ? 1 : 0));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(Outcome.Deferred, sweep.ReviewCount); }
    }

    internal static Stream OpenVerifiedContent(string path, string expectedIdentity)
    {
        var content = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
        if (OneDriveAudioRetention.TryGetFileIdentity(content.SafeFileHandle, out var identity) && identity == expectedIdentity)
            return content;
        content.Dispose();
        throw new IOException("Retained source identity changed.");
    }
}
