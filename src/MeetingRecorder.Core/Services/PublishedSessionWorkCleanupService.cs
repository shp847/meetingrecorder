using MeetingRecorder.Core.Domain;
using System.Security.Cryptography;

namespace MeetingRecorder.Core.Services;

internal static class PublishedSessionWorkCleanupService
{
    private static readonly TimeSpan CaptureTrackRetention = TimeSpan.FromDays(60);
    // Startup must not hash an unbounded library on the UI recovery path.
    private const long MaximumStartupVerificationBytes = 64L * 1024 * 1024;
    // Bound lock time until cleanup has a resumable, recording-aware verifier.
    private const long MaximumWorkerVerificationBytes = 512L * 1024 * 1024;
    // Two idle sessions can read at most 1 GiB across source and published copies.
    private const long MaximumIdleVerificationBytes = 256L * 1024 * 1024;
    public static async Task<PublishedSessionWorkCleanupResult> PrunePublishedSessionsAsync(
        SessionManifestStore manifestStore,
        string workDir,
        string? publishedAudioOutputDir = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
        {
            return PublishedSessionWorkCleanupResult.Empty;
        }

        var sessionsPruned = 0;
        long bytesReclaimed = 0;

        foreach (var sessionRoot in Directory.EnumerateDirectories(workDir))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var manifestPath = Path.Combine(sessionRoot, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            PublishedSessionWorkCleanupResult result;
            try
            {
                result = await PrunePublishedSessionAsync(
                    manifestStore,
                    manifestPath,
                    publishedAudioOutputDir,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                continue;
            }

            sessionsPruned += result.SessionsPruned;
            bytesReclaimed += result.BytesReclaimed;
        }

        return new PublishedSessionWorkCleanupResult(sessionsPruned, bytesReclaimed);
    }

    public static async Task<PublishedSessionWorkCleanupResult> PrunePublishedSessionAsync(
        SessionManifestStore manifestStore,
        string manifestPath,
        string? publishedAudioOutputDir = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
        {
            return PublishedSessionWorkCleanupResult.Empty;
        }

        await using var held = await MeetingArtifactMutationLock.AcquireAsync(manifestPath, cancellationToken);
        return await PrunePublishedSessionCoreAsync(manifestStore, manifestPath, publishedAudioOutputDir, cancellationToken, MaximumStartupVerificationBytes);
    }

    internal static async Task<PublishedSessionWorkCleanupResult> PrunePublishedSessionWhenIdleAsync(
        SessionManifestStore manifestStore, string manifestPath, string publishedAudioOutputDir,
        Func<bool> mayContinue, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!mayContinue() || !File.Exists(manifestPath)) return PublishedSessionWorkCleanupResult.Empty;
        await using var held = await MeetingArtifactMutationLock.AcquireAsync(manifestPath, cancellationToken);
        return await PrunePublishedSessionCoreAsync(manifestStore, manifestPath, publishedAudioOutputDir, cancellationToken,
            MaximumIdleVerificationBytes, mayContinue);
    }

    public static async Task<PublishedSessionWorkCleanupResult> PrunePublishedSessionAsync(
        SessionManifestStore manifestStore,
        string manifestPath,
        MeetingSessionManifest manifest,
        string? publishedAudioOutputDir = null,
        CancellationToken cancellationToken = default,
        FileStream? heldMutationLock = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (heldMutationLock is not null)
        {
            if (!heldMutationLock.CanWrite || !string.Equals(Path.GetFullPath(heldMutationLock.Name),
                Path.GetFullPath(manifestPath) + ".artifact-lock", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The current meeting edit lock is required.");
            return await PrunePublishedSessionCoreAsync(manifestStore, manifestPath, publishedAudioOutputDir, cancellationToken, MaximumWorkerVerificationBytes);
        }
        await using var held = await MeetingArtifactMutationLock.AcquireAsync(manifestPath, cancellationToken);
        return await PrunePublishedSessionCoreAsync(manifestStore, manifestPath, publishedAudioOutputDir, cancellationToken, MaximumWorkerVerificationBytes);
    }

    private static async Task<PublishedSessionWorkCleanupResult> PrunePublishedSessionCoreAsync(
        SessionManifestStore manifestStore, string manifestPath, string? publishedAudioOutputDir, CancellationToken cancellationToken,
        long maximumVerificationBytes, Func<bool>? mayContinue = null)
    {
        void CheckAdmission()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mayContinue is not null && !mayContinue()) throw new OperationCanceledException("Cleanup paused while the app is busy.");
        }
        CheckAdmission();
        cancellationToken.ThrowIfCancellationRequested();
        var manifest = await manifestStore.LoadAsync(manifestPath, cancellationToken);
        var sessionRoot = Path.GetDirectoryName(manifestPath)
            ?? throw new InvalidOperationException("Manifest path must include a session directory.");

        if (CloudHydrationIntent.Exists(sessionRoot) || ImportedWorkRetentionReceipt.Exists(sessionRoot) ||
            File.Exists(Path.Combine(sessionRoot, "keep-audio")) ||
            manifest.State != SessionState.Published || manifest.PartialAudioRecovery is not null ||
            manifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true ||
            HasPendingStageWork(manifest))
        {
            return PublishedSessionWorkCleanupResult.Empty;
        }

        if (manifest.PendingPublishedAudioCleanup is not null)
            return await FinishPendingOriginalAsync(manifestStore, manifestPath, manifest, sessionRoot, publishedAudioOutputDir,
                maximumVerificationBytes, cancellationToken, mayContinue);
        var originalAudioPath = manifest.MergedAudioPath;
        var publishedAudioPath = ResolvePublishedAudioPath(manifest, publishedAudioOutputDir);
        var restoringLegacyOriginal = !string.IsNullOrWhiteSpace(originalAudioPath) && !string.IsNullOrWhiteSpace(publishedAudioPath) &&
            AreSamePath(originalAudioPath, publishedAudioPath);
        if (restoringLegacyOriginal)
            originalAudioPath = Path.Combine(sessionRoot, "processing", Path.GetFileName(publishedAudioPath!));
        if (string.IsNullOrWhiteSpace(originalAudioPath) || string.IsNullOrWhiteSpace(publishedAudioPath) ||
            string.IsNullOrWhiteSpace(publishedAudioOutputDir) || AreSamePath(originalAudioPath, publishedAudioPath) ||
            !MeetingRecoverySourceInspector.InputsWithinRoots([originalAudioPath], [sessionRoot]) ||
            !MeetingRecoverySourceInspector.HasNoReparseAncestors(originalAudioPath, sessionRoot) ||
            !MeetingRecoverySourceInspector.HasNoReparseAncestors(publishedAudioPath, publishedAudioOutputDir) ||
            MeetingRecoverySourceInspector.InspectPaths([originalAudioPath, publishedAudioPath]) != MeetingRecommendationAvailability.Available)
        {
            return PublishedSessionWorkCleanupResult.Empty;
        }
        await using var originalAudio = new FileStream(originalAudioPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        await using var publishedAudio = new FileStream(publishedAudioPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (originalAudio.Length > maximumVerificationBytes || publishedAudio.Length > maximumVerificationBytes)
            return PublishedSessionWorkCleanupResult.Empty;
        var originalHash = Convert.ToHexString(await SHA256.HashDataAsync(originalAudio, cancellationToken));
        var publishedHash = Convert.ToHexString(await SHA256.HashDataAsync(publishedAudio, cancellationToken));
        var hasLineageEvidence = manifest.PublishedAudioSourceSha256 is not null || manifest.PublishedAudioSha256 is not null;
        if (hasLineageEvidence
            ? !string.Equals(originalHash, manifest.PublishedAudioSourceSha256, StringComparison.OrdinalIgnoreCase) ||
              !string.Equals(publishedHash, manifest.PublishedAudioSha256, StringComparison.OrdinalIgnoreCase)
            : !string.Equals(originalHash, publishedHash, StringComparison.OrdinalIgnoreCase))
            return PublishedSessionWorkCleanupResult.Empty;
        if (restoringLegacyOriginal) manifest = manifest with { MergedAudioPath = originalAudioPath };
        var retentionElapsed = manifest.EndedAtUtc is { } end && end <= DateTimeOffset.UtcNow - CaptureTrackRetention;
        // Cleanup cannot yet prove that all transcript-only edits and source
        // evidence survive conversion. Preserve a different original until
        // history recovery supplies a verified release decision.
        var retainOriginalForHistory = !string.Equals(originalHash, publishedHash, StringComparison.OrdinalIgnoreCase);
        var retainedAudioPath = retentionElapsed && !retainOriginalForHistory ? publishedAudioPath : originalAudioPath;
        var rawRoot = Path.Combine(sessionRoot, "raw");
        var processingRoot = Path.Combine(sessionRoot, "processing");
        var hadRetainedCaptureArtifacts = manifest.RawChunkPaths.Count > 0 ||
                                         manifest.MicrophoneChunkPaths.Count > 0 ||
                                         manifest.LoopbackCaptureSegments.Count > 0 ||
                                         manifest.MicrophoneCaptureSegments.Count > 0 ||
                                         Directory.Exists(rawRoot);
        // Capture tracks support later attribution and must survive ordinary
        // post-publication cleanup during the retention window. Unknown or
        // future end times remain protected until their age can be established.
        var canPruneCaptureArtifacts = hadRetainedCaptureArtifacts &&
            retentionElapsed &&
            !IsPathWithinDirectory(retainedAudioPath, rawRoot) &&
            CapturePathsAreContained(manifest, rawRoot);
        var processingTreeIsSafe = TreeHasNoReparsePoints(processingRoot);
        var hasPrunableProcessingArtifacts = processingTreeIsSafe && HasPrunableProcessingArtifacts(processingRoot, retainedAudioPath);
        var mergedAudioPathChanged = !AreSamePath(manifest.MergedAudioPath, retainedAudioPath);
        if (!restoringLegacyOriginal && !canPruneCaptureArtifacts && !hasPrunableProcessingArtifacts && !mergedAudioPathChanged)
        {
            return PublishedSessionWorkCleanupResult.Empty;
        }

        // Keep the original referenced until every other eligible file has
        // actually gone; a locked file must leave this pass retryable.
        var updatedManifest = manifest;
        if (canPruneCaptureArtifacts)
        {
            updatedManifest = updatedManifest with
            {
                RawChunkPaths = Array.Empty<string>(),
                LoopbackCaptureSegments = Array.Empty<LoopbackCaptureSegment>(),
                MicrophoneChunkPaths = Array.Empty<string>(),
                MicrophoneCaptureSegments = Array.Empty<MicrophoneCaptureSegment>(),
            };
        }

        CheckAdmission();
        await manifestStore.SaveAsync(updatedManifest, manifestPath, cancellationToken);

        long bytesReclaimed = 0;
        if (canPruneCaptureArtifacts && Directory.Exists(rawRoot))
        {
            bytesReclaimed += DeleteFilesUnderDirectoryExcept(rawRoot, originalAudioPath, CheckAdmission, preserveProcessingEvidence: false);
            TryDeleteEmptyDirectories(rawRoot);
            TryDeleteDirectoryIfEmpty(rawRoot);
        }

        if (processingTreeIsSafe && Directory.Exists(processingRoot))
        {
            bytesReclaimed += DeleteFilesUnderDirectoryExcept(processingRoot, originalAudioPath, CheckAdmission);
            TryDeleteEmptyDirectories(processingRoot);
            TryDeleteDirectoryIfEmpty(processingRoot);
        }

        if (retentionElapsed && !retainOriginalForHistory && processingTreeIsSafe &&
            (!canPruneCaptureArtifacts || !HasPrunableProcessingArtifacts(rawRoot, originalAudioPath, preserveProcessingEvidence: false)) &&
            !HasPrunableProcessingArtifacts(processingRoot, originalAudioPath))
        {
            var originalEligible = IsPathWithinDirectory(originalAudioPath, processingRoot) &&
                    !IsRetainedProcessingFile(originalAudioPath, string.Empty, processingRoot) ||
                canPruneCaptureArtifacts && IsPathWithinDirectory(originalAudioPath, rawRoot);
            updatedManifest = updatedManifest with
            {
                MergedAudioPath = publishedAudioPath,
                PendingPublishedAudioCleanup = originalEligible
                    ? new PendingPublishedAudioCleanup(originalAudioPath, publishedAudioPath, originalHash, publishedHash) : null
            };
            CheckAdmission();
            await manifestStore.SaveAsync(updatedManifest, manifestPath, cancellationToken);
            if (originalEligible)
            {
                await originalAudio.DisposeAsync();
                CheckAdmission();
                bytesReclaimed += DeleteFileIfPresent(originalAudioPath);
                var originalGone = false;
                try { _ = File.GetAttributes(originalAudioPath); }
                catch (FileNotFoundException) { originalGone = true; }
                catch (DirectoryNotFoundException) { originalGone = true; }
                if (originalGone)
                    await manifestStore.SaveAsync(updatedManifest with { PendingPublishedAudioCleanup = null }, manifestPath, cancellationToken);
            }
        }
        return new PublishedSessionWorkCleanupResult(1, bytesReclaimed);
    }

    private static async Task<PublishedSessionWorkCleanupResult> FinishPendingOriginalAsync(SessionManifestStore store,
        string manifestPath, MeetingSessionManifest manifest, string sessionRoot, string? outputRoot, long maximumBytes,
        CancellationToken token, Func<bool>? mayContinue)
    {
        var pending = manifest.PendingPublishedAudioCleanup!;
        var raw = Path.Combine(sessionRoot, "raw"); var processing = Path.Combine(sessionRoot, "processing");
        if (manifest.EndedAtUtc is not { } end || end > DateTimeOffset.UtcNow - CaptureTrackRetention ||
            string.IsNullOrWhiteSpace(outputRoot) || !AreSamePath(manifest.MergedAudioPath, pending.PublishedPath) ||
            AreSamePath(pending.OriginalPath, pending.PublishedPath) ||
            pending.OriginalSha256 is not { Length: 64 } || !pending.OriginalSha256.All(char.IsAsciiHexDigit) ||
            pending.PublishedSha256 is not { Length: 64 } || !pending.PublishedSha256.All(char.IsAsciiHexDigit) ||
            !MeetingRecoverySourceInspector.InputsWithinRoots([pending.PublishedPath], [outputRoot]) ||
            !MeetingRecoverySourceInspector.HasNoReparseAncestors(pending.PublishedPath, outputRoot) ||
            !(IsPathWithinDirectory(pending.OriginalPath, raw) ||
              IsPathWithinDirectory(pending.OriginalPath, processing) && !IsRetainedProcessingFile(pending.OriginalPath, string.Empty, processing)) ||
            !MeetingRecoverySourceInspector.HasNoReparseAncestors(pending.OriginalPath, sessionRoot) ||
            MeetingRecoverySourceInspector.InspectPaths([pending.PublishedPath]) != MeetingRecommendationAvailability.Available)
            return PublishedSessionWorkCleanupResult.Empty;
        var retainForHistory = !string.Equals(pending.OriginalSha256, pending.PublishedSha256, StringComparison.OrdinalIgnoreCase);
        await using var published = new FileStream(pending.PublishedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (published.Length > maximumBytes || !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(published, token)), pending.PublishedSha256, StringComparison.OrdinalIgnoreCase))
            return PublishedSessionWorkCleanupResult.Empty;
        token.ThrowIfCancellationRequested();
        if (mayContinue is not null && !mayContinue()) throw new OperationCanceledException("Cleanup paused while the app is busy.");
        long deleted = 0;
        bool originalExists;
        try
        {
            if ((File.GetAttributes(pending.OriginalPath) & FileAttributes.ReparsePoint) != 0)
                return PublishedSessionWorkCleanupResult.Empty;
            originalExists = true;
        }
        catch (FileNotFoundException) { originalExists = false; }
        catch (DirectoryNotFoundException) { originalExists = false; }
        if (!originalExists && retainForHistory) return PublishedSessionWorkCleanupResult.Empty;
        if (originalExists)
        {
            await using (var original = new FileStream(pending.OriginalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
            {
                if (original.Length > maximumBytes || !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(original, token)), pending.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                    return PublishedSessionWorkCleanupResult.Empty;
                if (retainForHistory)
                {
                    token.ThrowIfCancellationRequested();
                    if (mayContinue is not null && !mayContinue()) throw new OperationCanceledException("Cleanup paused while the app is busy.");
                    await store.SaveAsync(manifest with { MergedAudioPath = pending.OriginalPath, PendingPublishedAudioCleanup = null }, manifestPath, token);
                    return new PublishedSessionWorkCleanupResult(1, 0);
                }
            }
            token.ThrowIfCancellationRequested();
            if (mayContinue is not null && !mayContinue()) throw new OperationCanceledException("Cleanup paused while the app is busy.");
            deleted = DeleteFileIfPresent(pending.OriginalPath);
            // A failed delete must retain the receipt, including when access is
            // denied and File.Exists would report a misleading false.
            try { _ = File.GetAttributes(pending.OriginalPath); return PublishedSessionWorkCleanupResult.Empty; }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        await store.SaveAsync(manifest with { PendingPublishedAudioCleanup = null }, manifestPath, token);
        return new PublishedSessionWorkCleanupResult(1, deleted);
    }

    internal static bool HasPendingStageWork(MeetingSessionManifest manifest)
    {
        return new[] { manifest.TranscriptionStatus, manifest.DiarizationStatus, manifest.SummarizationStatus, manifest.PublishStatus }
            .Any(status => status.State is StageExecutionState.Queued or StageExecutionState.Running);
    }

    private static bool CapturePathsAreContained(MeetingSessionManifest manifest, string rawRoot)
    {
        var paths = manifest.RawChunkPaths
            .Concat(manifest.MicrophoneChunkPaths)
            .Concat(manifest.LoopbackCaptureSegments.SelectMany(segment => segment.ChunkPaths))
            .Concat(manifest.MicrophoneCaptureSegments.SelectMany(segment => segment.ChunkPaths));
        if (!paths.All(path => IsPathWithinDirectory(path, rawRoot))) return false;
        return TreeHasNoReparsePoints(rawRoot);
    }

    private static bool TreeHasNoReparsePoints(string rawRoot)
    {
        try
        {
            if (!Directory.Exists(rawRoot)) return true;
            var pending = new Stack<string>();
            pending.Push(rawRoot);
            while (pending.TryPop(out var directory))
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                }
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long DeleteFilesUnderDirectoryExcept(string root, string retainedPath, Action checkAdmission, bool preserveProcessingEvidence = true)
    {
        long bytesReclaimed = 0;

        foreach (var filePath in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            checkAdmission();
            if (AreSamePath(filePath, retainedPath) || preserveProcessingEvidence && IsRetainedProcessingFile(filePath, retainedPath, root))
            {
                continue;
            }

            bytesReclaimed += DeleteFileIfPresent(filePath);
        }

        return bytesReclaimed;
    }

    private static long DeleteFileIfPresent(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return 0;
        }

        try
        {
            var length = new FileInfo(filePath).Length;
            File.Delete(filePath);
            return length;
        }
        catch
        {
            return 0;
        }
    }

    private static void TryDeleteEmptyDirectories(string root)
    {
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                     .OrderByDescending(path => path.Length))
        {
            TryDeleteDirectoryIfEmpty(directory);
        }
    }

    private static void TryDeleteDirectoryIfEmpty(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static bool IsPathWithinDirectory(string candidatePath, string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        try
        {
            var fullCandidatePath = Path.GetFullPath(candidatePath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullDirectoryPath = Path.GetFullPath(directoryPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                Path.DirectorySeparatorChar;
            return fullCandidatePath.StartsWith(fullDirectoryPath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasPrunableProcessingArtifacts(string processingRoot, string retainedAudioPath, bool preserveProcessingEvidence = true)
    {
        if (!Directory.Exists(processingRoot))
        {
            return false;
        }

        return Directory.EnumerateFiles(processingRoot, "*", SearchOption.AllDirectories)
            .Any(path => !AreSamePath(path, retainedAudioPath) &&
                (!preserveProcessingEvidence || !IsRetainedProcessingFile(path, retainedAudioPath, processingRoot)));
    }

    private static bool IsRetainedProcessingFile(string path, string retainedAudioPath, string processingRoot)
    {
        return AreSamePath(path, retainedAudioPath) ||
               IsPathWithinDirectory(path, Path.Combine(processingRoot, "promotion-journals")) ||
               IsPathWithinDirectory(path, Path.Combine(processingRoot, "history-candidates")) ||
               string.Equals(Path.GetFileName(path), "transcription.snapshot.json", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(Path.GetFileName(path), "summary.snapshot.json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool AreSamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(left),
                Path.GetFullPath(right),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string? ResolvePublishedAudioPath(MeetingSessionManifest manifest, string? publishedAudioOutputDir)
    {
        if (string.IsNullOrWhiteSpace(publishedAudioOutputDir) ||
            string.IsNullOrWhiteSpace(manifest.MergedAudioPath))
        {
            return null;
        }

        var candidatePath = Path.Combine(
            publishedAudioOutputDir,
            Path.GetFileName(manifest.MergedAudioPath));
        return File.Exists(candidatePath)
            ? candidatePath
            : null;
    }
}

internal sealed record PublishedSessionWorkCleanupResult(int SessionsPruned, long BytesReclaimed)
{
    public int UnpinRequests { get; init; }
    public int CloudDeletionRequests { get; init; }
    public int RetentionCandidates { get; init; }
    public int RetentionChecks { get; init; }
    public int RetentionErrors { get; init; }
    public int PartialRecoveryArtifactsRestored { get; init; }
    public static PublishedSessionWorkCleanupResult Empty { get; } = new(0, 0);
}
