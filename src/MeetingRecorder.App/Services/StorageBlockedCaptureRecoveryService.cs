using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.App.Services;

/// <summary>Resumes a failed initial capture once its inputs and disk space are available.</summary>
internal sealed class StorageBlockedCaptureRecoveryService(SessionManifestStore store, ArtifactPathBuilder paths)
{
    private const long ReserveBytes = 20L * 1024 * 1024 * 1024;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromDays(1);

    internal async Task<bool> TryQueueNextAsync(AppConfig config, Func<string, CancellationToken, Task<bool>> modelReady,
        Func<bool> mayDispatch, Func<string, bool> hasWork, Func<string, CancellationToken, Task> enqueue,
        CancellationToken token, Func<string, long>? availableBytes = null, Func<string, long>? fileLength = null)
    {
        if (!mayDispatch() || !Directory.Exists(config.WorkDir) ||
            config.TranscriptionProviderPreference != TranscriptionProviderPreference.WhisperNet ||
            !CloudFileStorageOptimizer.IsLocalContentReadable(config.TranscriptionModelPath)) return false;
        availableBytes ??= path => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
        fileLength ??= path => new FileInfo(path).Length;
        if (availableBytes(config.WorkDir) < ReserveBytes || availableBytes(config.AudioOutputDir) < ReserveBytes ||
            availableBytes(config.TranscriptOutputDir) < ReserveBytes ||
            !await modelReady(config.TranscriptionModelPath, token)) return false;

        foreach (var directory in Directory.EnumerateDirectories(config.WorkDir).Order(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            if (!mayDispatch()) return false;
            var manifestPath = Path.Combine(directory, "manifest.json");
            if (hasWork(manifestPath) || !CloudFileStorageOptimizer.IsLocalContentReadable(manifestPath) ||
                !MeetingRecoverySourceInspector.HasNoReparseAncestors(manifestPath, config.WorkDir)) continue;
            try
            {
                var manifest = await store.LoadAsync(manifestPath, token);
                if (!StorageRecoveryManifestGuard.IsSafeToRewrite(manifestPath, directory, manifest, token) ||
                    !IsCandidate(manifest, directory, config, paths)) continue;
                var progressPath = Path.Combine(directory, "processing", CaptureSplitProgress.FileName);
                var stagePath = Path.Combine(directory, "processing", "segmented-capture-stage");
                long? publicationBytes = null;
                if (File.Exists(progressPath) || Directory.Exists(stagePath))
                {
                    if (manifest.AutomaticStorageRecoveryGeneration is not { } generation) continue;
                    await using var marker = await CaptureSplitProgress.OpenAsync(directory, manifest.SessionId, generation, token);
                    if (marker is null) continue;
                    var transactionPath = Path.Combine(directory, "processing", "segmented-capture-transaction.json");
                    if (File.Exists(transactionPath))
                    {
                        var stem = BuildStem(paths, manifest);
                        if (string.IsNullOrWhiteSpace(stem)) continue;
                        publicationBytes = await PartialAudioRecoveryProcessor.GetAutomaticPublicationBytesAsync(manifest, manifestPath, stem, config, token);
                        if (publicationBytes is null) continue;
                    }
                }
                var inputs = manifest.RawChunkPaths.Concat(manifest.MicrophoneChunkPaths)
                    .Concat(manifest.LoopbackCaptureSegments.SelectMany(segment => segment.ChunkPaths))
                    .Concat(manifest.MicrophoneCaptureSegments.SelectMany(segment => segment.ChunkPaths))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (inputs.Length == 0 || !MeetingRecoverySourceInspector.InputsWithinRoots(inputs, [Path.Combine(directory, "raw")]) ||
                    inputs.Any(path => !MeetingRecoverySourceInspector.HasNoReparseAncestors(path, directory))) continue;
                var inputBytes = inputs.Sum(fileLength);
                if (inputBytes < 0) continue;
                var splitBudget = new CaptureRecoverySpaceBudget(config.WorkDir, config.AudioOutputDir,
                    config.TranscriptOutputDir, availableBytes);
                bool HasSpace() => StorageRecoveryManifestGuard.IsSafeToRewrite(manifestPath, directory, manifest, token) &&
                    HasNoPriorAutomaticStage(directory) && (publicationBytes is { } remaining
                    ? splitBudget.CanResumePublication(remaining) : splitBudget.CanAdmit(manifest, inputs.Length));
                if (!HasSpace()) continue;
                if (publicationBytes is null)
                {
                    void CheckIdle()
                    {
                        token.ThrowIfCancellationRequested();
                        if (!mayDispatch()) throw new IOException("Split recovery paused while the app was busy.");
                    }
                    using var heldInputs = CaptureAudioInputLease.Open(directory,
                        manifest.RawChunkPaths.Concat(manifest.MicrophoneChunkPaths), CheckIdle, token);
                    var timeline = CaptureGapTimelineReader.Read(heldInputs, manifest, CheckIdle, token);
                    if (timeline.Spans.Count == 0) continue;
                }
                var queued = manifest with { State = SessionState.Queued, ErrorSummary = null,
                    AutomaticStorageRecoveryAttemptCount = manifest.AutomaticStorageRecoveryAttemptCount + 1,
                    AutomaticStorageRecoveryFirstFailureAtUtc = manifest.AutomaticStorageRecoveryFirstFailureAtUtc ??
                        manifest.TranscriptionStatus.UpdatedAtUtc,
                    AutomaticStorageRecoveryGeneration = manifest.AutomaticStorageRecoveryGeneration ?? Guid.NewGuid(),
                    ProcessingOverrides = (manifest.ProcessingOverrides ?? new MeetingProcessingOverrides(null, null)) with
                    {
                        RequireNewPublishedArtifacts = true,
                        RecoverPartialAudio = false,
                    },
                    TranscriptionStatus = new("transcription", StageExecutionState.Queued, DateTimeOffset.UtcNow,
                        "Retrying recovery in bounded audio parts.") };
                var admitted = await MeetingReprocessingTransaction.QueueIfUnchangedAsync(manifestPath, manifest, queued,
                    (item, cancellation) => store.SaveAsync(item, manifestPath, cancellation),
                    cancellation => store.LoadAsync(manifestPath, cancellation),
                    cancellation => enqueue(manifestPath, cancellation), () => hasWork(manifestPath),
                    () => mayDispatch() && HasSpace() && IsCandidate(manifest, directory, config, paths),
                    null, token, prepareForSave: store.PrepareForSave,
                    restoreAsync: async (previous, cancellation) =>
                    {
                        if (!StorageRecoveryManifestGuard.IsSafeToRewrite(manifestPath, directory, store.PrepareForSave(queued), cancellation))
                            throw new IOException("The queued meeting changed; its current metadata was kept.");
                        await store.SaveAsync(previous, manifestPath, cancellation);
                    });
                if (admitted) return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or OverflowException or System.Text.Json.JsonException) { }
        }
        return false;
    }

    private static bool HasNoPriorAutomaticStage(string sessionRoot)
    {
        var processing = Path.Combine(sessionRoot, "processing");
        if (!Directory.Exists(processing)) return !File.Exists(processing);
        if (!MeetingRecoverySourceInspector.HasNoReparseAncestors(processing, sessionRoot)) return false;
        // Leave old stages in place. Empty ordinary directories contain no
        // staged transcript or audio and do not need to block a new retry.
        foreach (var entry in new[] { "automatic-recovery-*", "partial-recovery-*" }
            .SelectMany(pattern => Directory.EnumerateFileSystemEntries(processing, pattern, SearchOption.TopDirectoryOnly)))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0 ||
                Directory.EnumerateFileSystemEntries(entry).Any()) return false;
        }
        return true;
    }

    private static bool IsCandidate(MeetingSessionManifest manifest, string root, AppConfig config, ArtifactPathBuilder paths)
    {
        var count = manifest.AutomaticStorageRecoveryAttemptCount;
        var failureAt = manifest.TranscriptionStatus.UpdatedAtUtc;
        var now = DateTimeOffset.UtcNow;
        var firstFailure = manifest.AutomaticStorageRecoveryFirstFailureAtUtc;
        var progress = Path.Combine(root, "processing", CaptureSplitProgress.FileName);
        var stage = Path.Combine(root, "processing", "segmented-capture-stage");
        var transaction = Path.Combine(root, "processing", "segmented-capture-transaction.json");
        var hasProgress = File.Exists(progress) && manifest.AutomaticStorageRecoveryGeneration is not null &&
            CloudFileStorageOptimizer.IsLocalContentReadable(progress) &&
            MeetingRecoverySourceInspector.HasNoReparseAncestors(progress, root);
        var hasTransaction = File.Exists(transaction) && hasProgress &&
            CloudFileStorageOptimizer.IsLocalContentReadable(transaction) &&
            MeetingRecoverySourceInspector.HasNoReparseAncestors(transaction, root);
        var knownRiffFailure = string.Equals(manifest.ErrorSummary, "Not a WAVE file - no RIFF header", StringComparison.OrdinalIgnoreCase);
        var knownPartialTimingFailure = string.Equals(manifest.ErrorSummary, "A recovered transcript has invalid portion timing.", StringComparison.OrdinalIgnoreCase) &&
            manifest.ProcessingOverrides?.RecoverPartialAudio == true;
        var protectedKnownRetry = manifest.ProcessingOverrides is { ForceTranscription: true, ProtectExistingPublishedArtifacts: true } &&
            (knownRiffFailure || knownPartialTimingFailure || count > 0 && hasProgress);
        if (manifest.State != SessionState.Failed || manifest.TranscriptionStatus.State != StageExecutionState.Failed ||
            count < 0 || count == int.MaxValue || failureAt == default || failureAt > now ||
            manifest.AutomaticStorageRecoveryGeneration == Guid.Empty ||
            count == 0 && manifest.AutomaticStorageRecoveryGeneration is not null ||
            firstFailure is { } first && (first == default || first > failureAt || count == 0) ||
            count > 0 && now - failureAt < RetryDelay || manifest.EndedAtUtc is null ||
            manifest.ImportedSourceAudio is not null || manifest.PartialAudioRecovery is not null ||
            manifest.ProcessingMetadata is not null || manifest.Summary is not null ||
            manifest.AutomaticModelRecoveryAttemptId is not null || manifest.AutomaticModelRecoveryRetryAfterUtc is not null ||
            manifest.TranscriptionBlockReason is not null ||
            !protectedKnownRetry && (manifest.ProcessingOverrides?.ForceTranscription == true ||
                manifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true) ||
            manifest.ProcessingOverrides?.RecoverPartialAudio == true && !knownPartialTimingFailure ||
            manifest.ProcessingOverrides is { ForceSpeakerLabeling: true } or
                { ReusePriorTranscriptForRecovery: true } or
                { TranscriptionModelPath: not null } ||
            count == 0 && manifest.ProcessingOverrides?.RequireNewPublishedArtifacts == true ||
            File.Exists(Path.Combine(root, "keep-audio")) ||
            !((manifest.ErrorSummary ?? "").Contains("not enough space on the disk", StringComparison.OrdinalIgnoreCase) ||
              (manifest.ErrorSummary ?? "").Contains("not enough free space to stage", StringComparison.OrdinalIgnoreCase) ||
              knownRiffFailure ||
              knownPartialTimingFailure && protectedKnownRetry ||
              count > 0 && hasProgress)) return false;
        if (File.Exists(stage) || Directory.Exists(progress) || Directory.Exists(transaction) ||
            File.Exists(progress) && !hasProgress || File.Exists(transaction) && !hasTransaction ||
            Directory.Exists(stage) && (!hasProgress || !MeetingRecoverySourceInspector.HasNoReparseAncestors(stage, root))) return false;
        var stem = BuildStem(paths, manifest);
        if (string.IsNullOrWhiteSpace(stem) || Path.GetFileName(stem) != stem) return false;
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
        var outputPaths = new[] { Path.Combine(config.AudioOutputDir, stem + ".wav"),
            Path.Combine(config.AudioOutputDir, stem + " recovered portions"), Path.Combine(config.TranscriptOutputDir, stem + ".md"),
            Path.Combine(sidecars, stem + ".json"), Path.Combine(sidecars, stem + ".ready") };
        if (!hasTransaction && outputPaths.Any(path => File.Exists(path) || Directory.Exists(path))) return false;
        var occupied = new[] {
            Path.Combine(root, "processing", "transcription.snapshot.json"), Path.Combine(root, "processing", "protected-publication.json"),
            Path.Combine(root, "processing", "partial-recovery-transaction.json") };
        return occupied.All(path => !File.Exists(path) && !Directory.Exists(path));
    }

    private static string BuildStem(ArtifactPathBuilder paths, MeetingSessionManifest manifest)
    {
        var title = string.IsNullOrWhiteSpace(manifest.DetectedTitle) ? manifest.SessionId : manifest.DetectedTitle;
        return paths.BuildFileStem(manifest.Platform, manifest.StartedAtUtc, title);
    }
}
