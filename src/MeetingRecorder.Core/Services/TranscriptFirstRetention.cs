using System.Text.Json;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

internal static class TranscriptFirstRetention
{
    internal const long LowSpaceBytes = 5L * 1024 * 1024 * 1024;
    // Preserve the 20 GiB recovery reserve while requesting safe local
    // OneDrive eviction early enough for the sync client to act.
    internal const long PressureEvictionBytes = 20L * 1024 * 1024 * 1024;
    internal const long EarlyEvictionPressureBytes = 48L * 1024 * 1024 * 1024;
    // Windows can mark partially present files for recall without setting Offline.
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    internal static bool IsFullyLocal(FileAttributes attributes) =>
        (attributes & (FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess)) == 0;

    internal static bool HasExpired(DateTimeOffset from, DateTimeOffset now, int days) =>
        from != default && now >= from && now - from >= TimeSpan.FromDays(days);

    internal static bool CanProcessPlaybackParts(int present, int expected, bool expire, bool expiryStarted) =>
        present == expected || expire && expiryStarted;

    internal static bool EligibleForPressureEviction(DateTimeOffset meetingDate, DateTimeOffset now,
        IReadOnlyList<string> playback, Func<string, long> availableFreeBytes)
    {
        if (!HasExpired(meetingDate, now, 30) || playback.Count == 0 ||
            availableFreeBytes(playback[0]) >= EarlyEvictionPressureBytes) return false;
        return playback.All(path => File.Exists(path) &&
            HasExpired(new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero), now, 30));
    }

    internal static async Task<PublishedSessionWorkCleanupResult> RunAsync(SessionManifestStore store, string manifestPath,
        AppConfig config, Func<bool> mayContinue, Func<MeetingSessionManifest, bool> terminalFailure,
        CancellationToken token, Func<string, long>? availableFreeBytes = null,
        Func<string, bool>? isOneDrive = null,
        Func<IReadOnlyList<string>, bool, Action, Func<Task>?, Task<int>>? applyCloud = null,
        Action<string>? cloudDecision = null)
    {
        isOneDrive ??= OneDriveAudioRetention.IsUnderConfiguredRoot;
        applyCloud ??= (paths, delete, check, beforeDelete) => OneDriveAudioRetention.ApplyAsync(paths, delete, check, beforeDelete, cloudDecision);
        var sessionRoot = Path.GetDirectoryName(manifestPath)!;
        if (!File.Exists(manifestPath) || new FileInfo(manifestPath).LinkTarget is not null || !mayContinue())
            return PublishedSessionWorkCleanupResult.Empty;
        await using var held = await MeetingArtifactMutationLock.AcquireAsync(manifestPath, token);
        void CheckAdmission()
        {
            token.ThrowIfCancellationRequested();
            if (!mayContinue()) throw new OperationCanceledException("Audio retention paused while the app is busy.");
        }

        CheckAdmission();
        var manifest = await store.LoadAsync(manifestPath, token);
        if (!StorageRecoveryManifestGuard.IsSafeToRewrite(manifestPath, sessionRoot, manifest, token) ||
            File.Exists(Path.Combine(sessionRoot, "keep-audio")) ||
            manifest.AutomaticModelRecoveryAttemptId is not null || manifest.AutomaticModelRecoveryRetryAfterUtc is not null ||
            manifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true ||
            manifest.ProcessingOverrides is { ForceTranscription: true } or { ForceSpeakerLabeling: true } or { RecoverPartialAudio: true } ||
            new[] { manifest.TranscriptionStatus, manifest.PublishStatus, manifest.DiarizationStatus, manifest.SummarizationStatus }
                .Any(status => status.State is StageExecutionState.Queued or StageExecutionState.Running))
            return PublishedSessionWorkCleanupResult.Empty;

        var title = string.IsNullOrWhiteSpace(manifest.DetectedTitle) ? manifest.SessionId : manifest.DetectedTitle;
        var builder = new ArtifactPathBuilder();
        var stem = manifest.ImportedSourceAudio is { } imported
            ? imported.OutputStem ?? builder.BuildImportedFileStem(manifest.Platform, manifest.StartedAtUtc, title, manifest.SessionId)
            : builder.BuildFileStem(manifest.Platform, manifest.StartedAtUtc, title);
        if (string.IsNullOrWhiteSpace(stem) || Path.GetFileName(stem) != stem)
            return PublishedSessionWorkCleanupResult.Empty;
        var audio = Path.GetFullPath(Path.Combine(config.AudioOutputDir, stem + ".wav"));
        var markdown = Path.GetFullPath(Path.Combine(config.TranscriptOutputDir, stem + ".md"));
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
        var json = Path.GetFullPath(Path.Combine(sidecars, stem + ".json"));
        var ready = Path.GetFullPath(Path.Combine(sidecars, stem + ".ready"));
        var now = DateTimeOffset.UtcNow;
        var failedReviewStart = manifest.TranscriptionStatus.UpdatedAtUtc;
        if (manifest.AutomaticStorageRecoveryAttemptCount > 0 &&
            manifest.ProcessingOverrides?.RequireNewPublishedArtifacts == true &&
            manifest.AutomaticStorageRecoveryFirstFailureAtUtc is { } firstFailure &&
            failedReviewStart <= now && firstFailure != default && firstFailure <= failedReviewStart)
            failedReviewStart = firstFailure;

        if (manifest.State == SessionState.Failed && manifest.ImportedSourceAudio is null &&
            manifest.FailedAudioExpiredAtUtc is null && manifest.TranscriptionStatus.State == StageExecutionState.Failed &&
            manifest.TranscriptionBlockReason is null && manifest.PartialAudioRecovery is null &&
            terminalFailure(manifest) && HasExpired(failedReviewStart, now, 60) &&
            (availableFreeBytes?.Invoke(sessionRoot) ?? new DriveInfo(Path.GetPathRoot(sessionRoot)!).AvailableFreeSpace) < LowSpaceBytes &&
            !ProtectedPublicationTransaction.Exists(manifestPath) &&
            !PartialAudioRecoveryProcessor.HasRetainedRecoveryEvidence(sessionRoot) &&
            !File.Exists(audio) && !File.Exists(markdown) && !File.Exists(json) && !File.Exists(ready))
        {
            return await RemoveWorkAudioAsync(store, manifest, manifestPath, stem, now,
                failedReviewStart, null, CheckAdmission, token);
        }
        if (manifest.State != SessionState.Published || string.IsNullOrWhiteSpace(manifest.SessionId) ||
            !await HasVerifiedTranscriptAsync(markdown, json, ready, manifest.SessionId, token))
            return PublishedSessionWorkCleanupResult.Empty;

        // Keep transcript files stable across verification and audio deletion.
        // An editor or sync operation holding write access causes this pass to
        // wait for the next idle cycle instead of deleting against stale text.
        await using var markdownLock = new FileStream(markdown, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var jsonLock = new FileStream(json, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var readyLock = new FileStream(ready, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!await HasVerifiedTranscriptAsync(markdown, json, ready, manifest.SessionId, token) ||
            !await HasMatchingRecoveryCoverageAsync(json, manifest.PartialAudioRecovery, token))
            return PublishedSessionWorkCleanupResult.Empty;

        var playback = new List<string> { audio };
        var incompletePlayback = false;
        if (manifest.PartialAudioRecovery is { } recovery)
        {
            if (!recovery.IsSegmentedCapture || recovery.Gaps is null || recovery.Parts is not { Count: > 0 } || recovery.Parts.Any(part =>
                    part is null || string.IsNullOrWhiteSpace(part.FileName) || Path.GetFileName(part.FileName) != part.FileName ||
                    !Path.GetExtension(part.FileName).Equals(".wav", StringComparison.OrdinalIgnoreCase)) ||
                recovery.Parts.Select(part => part.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != recovery.Parts.Count ||
                recovery.Parts.Select(part => part.Index).Distinct().Count() != recovery.Parts.Count)
                return PublishedSessionWorkCleanupResult.Empty;
            incompletePlayback = recovery.Gaps.Count > 0;
            var directory = Path.Combine(config.AudioOutputDir, stem + " recovered portions");
            playback.AddRange(recovery.Parts.Select(part => Path.GetFullPath(Path.Combine(directory, part.FileName))));
            playback.Add(Path.GetFullPath(Path.Combine(directory, "Play recording.m3u")));
        }

        // Publication success is not evidence that retention verified this
        // transcript. Legacy sessions start the clock at their first check.
        var verifiedAt = manifest.AudioRetentionVerifiedAtUtc ?? now;
        if (manifest.AudioRetentionVerifiedAtUtc is null ||
            !ManifestlessAudioRetention.MatchesPresentVersions(manifest.AudioRetentionPlaybackVersions, playback))
        {
            if (manifest.PlaybackAudioExpiryStartedAtUtc is not null || playback.Any(path => !File.Exists(path)))
                return PublishedSessionWorkCleanupResult.Empty;
            verifiedAt = now;
            manifest = manifest with { AudioRetentionVerifiedAtUtc = verifiedAt,
                AudioRetentionPlaybackVersions = ManifestlessAudioRetention.ReadVersions(playback) };
            CheckAdmission();
            await store.SaveAsync(manifest, manifestPath, token);
        }

        var result = PublishedSessionWorkCleanupResult.Empty;
        if (CapturePaths(manifest).Any() && playback.All(IsOwnedPath) &&
            playback.All(CloudFileStorageOptimizer.IsLocalContentReadable))
        {
            // Keep every verified playback file stable until the redundant
            // capture has actually been removed. Otherwise a replacement
            // between verification and deletion could lose the only copy.
            var leases = new List<FileStream>();
            try
            {
                foreach (var path in playback)
                    leases.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                var verifiedCopy = manifest.PartialAudioRecovery switch
                {
                    { IsSegmentedCapture: true, Gaps.Count: 0 } => await PartialAudioRecoveryProcessor.VerifyRetainedSplitAsync(
                        manifestPath, manifest, [.. playback, markdown, json, ready], CheckAdmission, token),
                    null => await HasVerifiedSingleCopyAsync(manifest, sessionRoot, audio, CheckAdmission, token),
                    _ => false,
                };
                if (verifiedCopy)
                {
                    result = await RemoveWorkAudioAsync(store, manifest, manifestPath, stem, null, null, audio, CheckAdmission, token);
                    // Later batches still need this local verified copy. Do not
                    // ask OneDrive to evict it until all duplicate work is gone.
                    if (CapturePaths(manifest).Any(File.Exists) ||
                        manifest.MergedAudioPath is { Length: > 0 } merged && File.Exists(merged))
                        return result;
                }
            }
            finally
            {
                foreach (var lease in leases) await lease.DisposeAsync();
            }
        }

        // Incomplete recovery may free synced local playback, but its cloud
        // copy stays protected until outstanding source review is resolved.
        var expire = !incompletePlayback && HasExpired(verifiedAt, now, 120);
        if (expire && await ImportedWorkSourceReference.HasActiveAsync(store, manifestPath, manifest.SessionId, config, token))
            return result;
        if (!expire && !HasExpired(verifiedAt, now, 30) &&
            !EligibleForPressureEviction(manifest.EndedAtUtc ?? manifest.StartedAtUtc, now, playback,
                availableFreeBytes ?? (path => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace))) return result;
        var archive = MeetingCleanupExecutionService.GetArchiveRoot(AppDataPaths.GetManagedRecordingsRoot());
        if (MeetingRecoverySourceInspector.InputsWithinRoots([audio], [archive])) return result;
        var present = playback.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (expire && present.Length == 0 && manifest.PlaybackAudioExpiredAtUtc is not null)
        {
            await ImportedWorkSourceReference.PruneExpiredAsync(store, manifestPath, manifest.SessionId, audio, config, token);
            return result;
        }
        if (present.Any(path => !IsOwnedPath(path)) ||
            !CanProcessPlaybackParts(present.Length, playback.Count, expire, manifest.PlaybackAudioExpiryStartedAtUtc is not null)) return result;
        if (playback.Any(path => !isOneDrive(path))) return result;
        if (expire && new[] { markdown, json, ready }.Any(path => OneDriveAudioRetention.IsUnderConfiguredRoot(path) && !OneDriveAudioRetention.IsSynced(path)))
            return result;
        if (expire && present.Length == 0 && manifest.PlaybackAudioExpiryStartedAtUtc is not null)
        {
            var current = await store.LoadAsync(manifestPath, CancellationToken.None);
            await store.SaveAsync(current with { PlaybackAudioExpiredAtUtc = now, PlaybackAudioExpiryStartedAtUtc = null }, manifestPath, CancellationToken.None);
            await ImportedWorkSourceReference.PruneExpiredAsync(store, manifestPath, manifest.SessionId, audio, config, token);
            return result;
        }
        var changed = await applyCloud(present, expire, CheckAdmission,
            expire ? async () =>
            {
                if (await ImportedWorkSourceReference.HasActiveAsync(store, manifestPath, manifest.SessionId, config, token))
                    throw new IOException("An imported recording still needs this playback audio.");
                if (!ManifestlessAudioRetention.MatchesPresentVersions(manifest.AudioRetentionPlaybackVersions, playback))
                    throw new IOException("The recording changed before expiry; audio was kept.");
                if (manifest.PlaybackAudioExpiryStartedAtUtc is not null) return;
                var current = await store.LoadAsync(manifestPath, token);
                CheckAdmission();
                await store.SaveAsync(current with { PlaybackAudioExpiryStartedAtUtc = now }, manifestPath, token);
            } : null);
        if (expire && changed > 0 && changed == present.Length && playback.All(path => !File.Exists(path)))
        {
            // Reload because work cleanup may have cleared capture references.
            var current = await store.LoadAsync(manifestPath, CancellationToken.None);
            await store.SaveAsync(current with { PlaybackAudioExpiredAtUtc = now, PlaybackAudioExpiryStartedAtUtc = null }, manifestPath, CancellationToken.None);
            await ImportedWorkSourceReference.PruneExpiredAsync(store, manifestPath, manifest.SessionId, audio, config, token);
        }
        return result with { RetentionCandidates = 1, UnpinRequests = expire ? 0 : changed, CloudDeletionRequests = expire ? changed : 0 };
    }

    internal static async Task<bool> HasVerifiedTranscriptAsync(string markdown, string json, string ready, string sessionId,
        CancellationToken token, Func<string, bool>? canReadLocalContent = null)
    {
        canReadLocalContent ??= CloudFileStorageOptimizer.IsLocalContentReadable;
        var files = new[] { markdown, json, ready }.Select(path => new FileInfo(path)).ToArray();
        if (files.Any(file => !file.Exists || file.Length is <= 0 or > 64L * 1024 * 1024 ||
                !canReadLocalContent(file.FullName))) return false;
        if (!string.Equals((await File.ReadAllTextAsync(ready, token)).Trim(), "ready", StringComparison.OrdinalIgnoreCase)) return false;
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(json, token));
        var root = doc.RootElement;
        return root.ValueKind == JsonValueKind.Object &&
            (root.TryGetProperty("SessionId", out var id) || root.TryGetProperty("sessionId", out id)) &&
            id.ValueKind == JsonValueKind.String && id.GetString() == sessionId &&
            root.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array &&
            segments.EnumerateArray().Any(segment => segment.ValueKind == JsonValueKind.Object && segment.TryGetProperty("text", out var text) &&
                text.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(text.GetString())) &&
            (await File.ReadAllLinesAsync(markdown, token)).Contains($"- Session ID: {sessionId}", StringComparer.Ordinal);
    }

    internal static async Task<bool> HasMatchingRecoveryCoverageAsync(string json, PartialAudioRecoveryInfo? expected, CancellationToken token)
    {
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(json, token));
        var root = doc.RootElement;
        var fields = root.EnumerateObject().Where(property =>
            string.Equals(property.Name, "partialAudioRecovery", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (fields.Length > 1) return false;
        if (fields.Length == 0 || fields[0].Value.ValueKind == JsonValueKind.Null) return expected is null;
        var value = fields[0].Value;
        if (expected is null || value.ValueKind != JsonValueKind.Object) return false;
        var actual = value.Deserialize<PartialAudioRecoveryInfo>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        return actual is not null && actual.IsSegmentedCapture == expected.IsSegmentedCapture &&
            actual.Parts is not null && expected.Parts is not null && actual.Parts.SequenceEqual(expected.Parts) &&
            actual.Gaps is not null && expected.Gaps is not null && actual.Gaps.SequenceEqual(expected.Gaps);
    }

    internal static bool IsOwnedPath(string path)
    {
        if (new FileInfo(path).LinkTarget is not null) return false;
        for (var folder = new FileInfo(path).Directory; folder is not null; folder = folder.Parent)
            if (folder.LinkTarget is not null) return false;
        return true;
    }

    private static async Task<bool> HasVerifiedSingleCopyAsync(MeetingSessionManifest manifest, string sessionRoot,
        string audio, Action checkAdmission, CancellationToken token)
    {
        if (manifest.MergedAudioPath is not { Length: > 0 } source || string.Equals(source, audio, StringComparison.OrdinalIgnoreCase) ||
            !MeetingRecoverySourceInspector.InputsWithinRoots([source], [sessionRoot]) || !IsOwnedPath(source) ||
            !File.Exists(source) || !CloudFileStorageOptimizer.IsLocalContentReadable(audio) ||
            !IsFullyLocal(File.GetAttributes(source)) || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            return false;
        await using var original = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var playback = new FileStream(audio, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (original.Length <= 44 || playback.Length <= 44) return false;
        checkAdmission();
        var originalHash = await IdleRetentionHash.ComputeAsync(original, checkAdmission, token);
        checkAdmission();
        var playbackHash = await IdleRetentionHash.ComputeAsync(playback, checkAdmission, token);
        playback.Position = 0;
        using var reader = new NAudio.Wave.WaveFileReader(playback);
        if (reader.Length <= 0) return false;
        return string.Equals(originalHash, playbackHash, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(originalHash, manifest.PublishedAudioSourceSha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(playbackHash, manifest.PublishedAudioSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> CapturePaths(MeetingSessionManifest manifest) =>
        manifest.RawChunkPaths.Concat(manifest.MicrophoneChunkPaths)
            .Concat(manifest.LoopbackCaptureSegments.SelectMany(segment => segment.ChunkPaths))
            .Concat(manifest.MicrophoneCaptureSegments.SelectMany(segment => segment.ChunkPaths));

    private static async Task<PublishedSessionWorkCleanupResult> RemoveWorkAudioAsync(SessionManifestStore store,
        MeetingSessionManifest manifest, string manifestPath, string stem, DateTimeOffset? failedExpiry,
        DateTimeOffset? failedReviewStart, string? duplicatePlayback, Action checkAdmission, CancellationToken token)
    {
        var sessionRoot = Path.GetDirectoryName(manifestPath)!;
        var rawRoot = Path.Combine(sessionRoot, "raw");
        var processing = Path.Combine(sessionRoot, "processing");
        var raw = CapturePaths(manifest).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (raw.Length == 0 || !MeetingRecoverySourceInspector.InputsWithinRoots(raw, [rawRoot])) return PublishedSessionWorkCleanupResult.Empty;
        var merged = Path.Combine(processing, stem + ".wav");
        if (!string.IsNullOrWhiteSpace(manifest.MergedAudioPath) &&
            !raw.Append(merged).Contains(manifest.MergedAudioPath, StringComparer.OrdinalIgnoreCase))
            return PublishedSessionWorkCleanupResult.Empty;
        var expectedPaths = raw.Append(merged).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var files = expectedPaths.Where(File.Exists).ToArray();
        if (files.Any(path => !Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase) ||
                !IsOwnedPath(path) || !IsFullyLocal(File.GetAttributes(path)) ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
            return PublishedSessionWorkCleanupResult.Empty;
        if (failedExpiry is { } expiredAt)
        {
            if (failedReviewStart is not { } reviewStart || files.Length > 8192)
                return PublishedSessionWorkCleanupResult.Empty;
            return await RemoveExpiredAudioAsync(store, manifest, manifestPath, files, expectedPaths, expiredAt, reviewStart, checkAdmission, token);
        }
        long reclaimed = 0;
        const int maximumFiles = 256;
        string? playbackHash = null;
        if (duplicatePlayback is not null)
        {
            await using var playback = new FileStream(duplicatePlayback, FileMode.Open, FileAccess.Read, FileShare.Read);
            playbackHash = await IdleRetentionHash.ComputeAsync(playback, checkAdmission, token);
        }
        foreach (var path in files.Take(maximumFiles))
        {
            checkAdmission();
            if (File.Exists(Path.Combine(sessionRoot, "keep-audio")) || !IsOwnedPath(path)) break;
            using var parents = CloudProtectedDirectoryChain.Open(sessionRoot, Path.GetDirectoryName(path)!);
            using var handle = ImportedOwnedRestage.OpenProtected(path);
            await using var source = new FileStream(handle, FileAccess.Read);
            if (playbackHash is not null &&
                !string.Equals(await IdleRetentionHash.ComputeAsync(source, checkAdmission, token), playbackHash, StringComparison.Ordinal))
                return new(1, reclaimed);
            checkAdmission();
            if (File.Exists(Path.Combine(sessionRoot, "keep-audio"))) break;
            var bytes = source.Length;
            ImportedOwnedRestage.DeleteHandle(handle);
            reclaimed += bytes;
        }
        if (expectedPaths.All(path => !File.Exists(path)))
            await store.SaveAsync(manifest with { RawChunkPaths = [], MicrophoneChunkPaths = [], LoopbackCaptureSegments = [],
                MicrophoneCaptureSegments = [], MergedAudioPath = null, FailedAudioExpiredAtUtc = failedExpiry }, manifestPath, CancellationToken.None);
        return new(1, reclaimed);
    }

    private static async Task<PublishedSessionWorkCleanupResult> RemoveExpiredAudioAsync(SessionManifestStore store,
        MeetingSessionManifest manifest, string manifestPath, string[] files, string[] expectedPaths, DateTimeOffset expiredAt,
        DateTimeOffset reviewStart, Action checkAdmission, CancellationToken token)
    {
        var sessionRoot = Path.GetDirectoryName(manifestPath)!;
        var directories = new List<CloudProtectedDirectoryChain>();
        var heldFiles = new List<FileStream>();
        long reclaimed = 0;
        try
        {
            foreach (var directory in files.Select(path => Path.GetDirectoryName(path)!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                checkAdmission();
                directories.Add(CloudProtectedDirectoryChain.Open(sessionRoot, directory));
            }
            foreach (var path in files)
            {
                checkAdmission();
                if (File.Exists(Path.Combine(sessionRoot, "keep-audio"))) return PublishedSessionWorkCleanupResult.Empty;
                var handle = ImportedOwnedRestage.OpenProtected(path);
                try { heldFiles.Add(new FileStream(handle, FileAccess.Read)); }
                catch { handle.Dispose(); throw; }
                if (File.GetCreationTimeUtc(handle) > reviewStart.UtcDateTime ||
                    File.GetLastWriteTimeUtc(handle) > reviewStart.UtcDateTime)
                    return PublishedSessionWorkCleanupResult.Empty;
            }
            foreach (var source in heldFiles.Take(256))
            {
                checkAdmission();
                if (File.Exists(Path.Combine(sessionRoot, "keep-audio"))) break;
                var bytes = source.Length;
                ImportedOwnedRestage.DeleteHandle(source.SafeFileHandle);
                reclaimed += bytes;
            }
        }
        finally
        {
            foreach (var source in heldFiles) await source.DisposeAsync();
            foreach (var directory in directories) directory.Dispose();
        }
        if (expectedPaths.All(path => !File.Exists(path)))
            await store.SaveAsync(manifest with { RawChunkPaths = [], MicrophoneChunkPaths = [], LoopbackCaptureSegments = [],
                MicrophoneCaptureSegments = [], MergedAudioPath = null, FailedAudioExpiredAtUtc = expiredAt }, manifestPath, CancellationToken.None);
        return new(1, reclaimed);
    }
}
