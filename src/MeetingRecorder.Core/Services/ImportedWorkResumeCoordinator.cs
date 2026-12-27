using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

/// <summary>Persists exactly which requested pass is waiting on retained import audio.</summary>
internal static class ImportedWorkResumeCoordinator
{
    internal const string ReviewMessage = "Imported audio recovery needs review; automatic checks will continue.";
    internal enum Outcome { NotApplicable, Ready, Deferred, Review }
    internal sealed record Result(Outcome Outcome, ImportedWorkResumeRequest? Request = null, DateTimeOffset? RetryAfter = null);

    // Caller holds the session worker lease, including across worker launch.
    internal static async Task<Result> PrepareAsync(SessionManifestStore store, string manifestPath, AppConfig config,
        ImportedWorkResumeStage stage, Guid? workId, string? workRevision, DateTimeOffset now, CancellationToken token)
    {
        var root = Path.GetDirectoryName(manifestPath);
        if (root is null || !ImportedWorkRetentionReceipt.Exists(root)) return new(Outcome.NotApplicable);
        try
        {
            if (!MeetingRecoverySourceInspector.InputsWithinRoots([manifestPath], [config.WorkDir]) ||
                !TranscriptFirstRetention.IsOwnedPath(manifestPath + ".artifact-lock")) return new(Outcome.Review);
            using var parents = CloudProtectedDirectoryChain.Open(config.WorkDir, Path.Combine(root, "processing"));
            await using var mutation = MeetingArtifactMutationLock.TryAcquire(manifestPath);
            if (mutation is null) return new(Outcome.Deferred);
            var manifest = await store.LoadAsync(manifestPath, token);
            if (manifest.ImportedSourceAudio is null || !manifest.ImportedSourceAudio.SourceRetained) return new(Outcome.Review);
            if (manifest.ImportedWorkReviewRetryAfterUtc is { } reviewRetry && reviewRetry > now)
                return new(Outcome.Deferred, manifest.ImportedWorkResume, reviewRetry);
            var jobPath = Path.Combine(root, "import-job.json");
            try { _ = File.GetAttributes(jobPath); }
            catch (FileNotFoundException) { return new(Outcome.Review); }
            catch (DirectoryNotFoundException) { return new(Outcome.Review); }
            if (!CloudFileStorageOptimizer.IsLocalContentReadable(jobPath)) return new(Outcome.Deferred);
            ExternalAudioImportJobLoadResult loaded;
            try { loaded = await new ExternalAudioImportJobStore(jobPath).LoadAsync(token); }
            catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException)
            { return new(Outcome.Review); }
            var job = loaded.Job;
            if (job is null || !loaded.Schema.CanRead || !loaded.Schema.CanWrite || job.IsReadOnly ||
                string.IsNullOrWhiteSpace(job.StagedWorkIdentity) ||
                !string.Equals(job.SessionId, manifest.SessionId, StringComparison.Ordinal)) return new(Outcome.Review);
            var stagePath = Path.GetFullPath(Path.Combine(root, job.StagedWorkIdentity));
            var opened = await ImportedWorkRetentionJournal.OpenAsync(root, token);
            if (opened.State != ImportedWorkRetentionJournal.OpenState.Ready)
                return new(opened.State == ImportedWorkRetentionJournal.OpenState.Invalid ? Outcome.Review : Outcome.Deferred);
            await using var journal = opened.Lease!;
            var receipt = journal.Receipt;
            if (!receipt.IsValid(config.WorkDir, root, config.AudioOutputDir, job.JobId, manifest.SessionId,
                    manifest.ImportedSourceAudio.OriginalPath, stagePath)) return new(Outcome.Review);
            async Task<Result> CommitRequestAsync()
            {
                var request = new ImportedWorkResumeRequest(1, receipt.Intent, job.JobId, stage, workId, workRevision, null);
                if (!request.IsValid) return new(Outcome.Review);
                if (manifest.ImportedWorkResume is { } previous)
                {
                    if (!SameRequest(previous, request)) return new(Outcome.Review);
                    if (previous.RetryAfterUtc is { } retry && retry > now) return new(Outcome.Deferred, previous);
                    return new(Outcome.Ready, previous);
                }
                await store.SaveAsync(manifest with { ImportedWorkResume = request }, manifestPath, token);
                return new(Outcome.Ready, request);
            }
            if (ImportedOwnedRestage.ExistsOrThrow(stagePath))
            {
                var matches = await ImportedOwnedRestage.VerifyStageAsync(stagePath, receipt.Sha256, receipt.Length,
                    receipt.LastWriteUtcTicks, token.ThrowIfCancellationRequested, token);
                return matches ? await CommitRequestAsync() : new(Outcome.Review);
            }
            var sourceRoot = Path.GetDirectoryName(receipt.SourceManifest)!;
            if (!TranscriptFirstRetention.IsOwnedPath(receipt.SourceManifest + ".artifact-lock")) return new(Outcome.Review);
            try { _ = File.GetAttributes(receipt.SourceManifest); }
            catch (FileNotFoundException) { return new(Outcome.Review); }
            catch (DirectoryNotFoundException) { return new(Outcome.Review); }
            using var sourceParents = CloudProtectedDirectoryChain.Open(config.WorkDir, sourceRoot);
            using var sourceWorker = MeetingWorkerLifetimeGuard.TryAcquire(receipt.SourceManifest);
            if (sourceWorker is null) return new(Outcome.Deferred);
            await using var sourceMutation = MeetingArtifactMutationLock.TryAcquire(receipt.SourceManifest);
            if (sourceMutation is null) return new(Outcome.Deferred);
            try { _ = File.GetAttributes(receipt.SourcePath); }
            catch (FileNotFoundException) { return new(Outcome.Review); }
            catch (DirectoryNotFoundException) { return new(Outcome.Review); }
            var sourceManifest = await store.LoadAsync(receipt.SourceManifest, token);
            if (!string.Equals(sourceManifest.SessionId, receipt.SourceSessionId, StringComparison.Ordinal)) return new(Outcome.Review);
            await using var reference = await ImportedWorkSourceReference.EnsureAsync(receipt, manifestPath, config, token);
            if (reference is null) return new(Outcome.Review);
            return await CommitRequestAsync();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or System.Text.Json.JsonException or NotSupportedException)
        { return new(Outcome.Deferred); }
    }

    internal static bool SameRequest(ImportedWorkResumeRequest first, ImportedWorkResumeRequest second) =>
        first.IsValid && second.IsValid && first.RetentionIntent == second.RetentionIntent &&
        first.ImportJobId == second.ImportJobId && first.Stage == second.Stage &&
        first.StagedWorkId == second.StagedWorkId &&
        string.Equals(first.StagedWorkRevision, second.StagedWorkRevision, StringComparison.Ordinal);

    // Caller holds the session worker lease. Never clear a newer request.
    internal static async Task<bool> UpdateAsync(SessionManifestStore store, string manifestPath,
        ImportedWorkResumeRequest expected, DateTimeOffset? retryAfter, bool completed, CancellationToken token)
    {
        await using var mutation = MeetingArtifactMutationLock.TryAcquire(manifestPath);
        if (mutation is null) return false;
        var manifest = await store.LoadAsync(manifestPath, token);
        if (manifest.ImportedWorkResume is not { } current || !SameRequest(current, expected)) return false;
        await store.SaveAsync(manifest with
        {
            ImportedWorkResume = completed ? null : current with { RetryAfterUtc = retryAfter },
            ImportedWorkReviewSinceUtc = completed ? null : manifest.ImportedWorkReviewSinceUtc,
            ImportedWorkReviewRetryAfterUtc = completed ? null : manifest.ImportedWorkReviewRetryAfterUtc,
            ErrorSummary = completed && manifest.ErrorSummary == ReviewMessage ? null : manifest.ErrorSummary,
        }, manifestPath, token);
        return true;
    }

    // Caller holds the session worker lease. Preserve the first review time so
    // repeated checks cannot reset the user's 60-day audio review period.
    internal static async Task<(bool Recorded, bool First, ImportedWorkResumeRequest? Request)> MarkReviewAsync(
        SessionManifestStore store, string manifestPath, ImportedWorkResumeRequest? expected,
        DateTimeOffset now, DateTimeOffset retryAfter, CancellationToken token)
    {
        await using var mutation = MeetingArtifactMutationLock.TryAcquire(manifestPath);
        if (mutation is null) return (false, false, expected);
        var manifest = await store.LoadAsync(manifestPath, token);
        if (expected is not null && (manifest.ImportedWorkResume is not { } current || !SameRequest(current, expected)))
            return (false, false, expected);
        var first = manifest.ImportedWorkReviewSinceUtc is null;
        var request = manifest.ImportedWorkResume is { } resume ? resume with { RetryAfterUtc = retryAfter } : null;
        await store.SaveAsync(manifest with { ImportedWorkResume = request,
            ImportedWorkReviewSinceUtc = manifest.ImportedWorkReviewSinceUtc ?? now,
            ImportedWorkReviewRetryAfterUtc = retryAfter, ErrorSummary = ReviewMessage }, manifestPath, token);
        return (true, first, request);
    }
}
