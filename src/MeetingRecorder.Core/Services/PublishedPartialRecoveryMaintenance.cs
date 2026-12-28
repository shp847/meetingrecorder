using System.Security.Cryptography;
using System.Text.Json;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

/// <summary>Reconciles completed partial publications during the existing idle rotation.</summary>
internal static class PublishedPartialRecoveryMaintenance
{
    private const int AssessmentVersion = 1;
    private const int MaxReceiptBytes = PartialAudioRecoveryProcessor.MaxRecoveryReceiptBytes;
    private const long MaxAudioBytesPerPass = 256L * 1024 * 1024;
    private static readonly TimeSpan TerminalReassessmentInterval = TimeSpan.FromDays(1);
    private enum Outcome { ClosedWithGaps, ReviewNeeded, WaitingForLocalCopy, ArtifactRestored }
    private enum RestoreResult { Restored, WaitForSpace, Invalid }
    private sealed record Assessment(int Version, string Evidence, Outcome Outcome, DateTimeOffset CheckedAtUtc,
        string Detail, long BytesReclaimed, int NextItem);
    private sealed record Item(string Source, string Destination, string Hash);
    private sealed record Receipt(int Version, string SessionId, string Stem, PartialAudioRecoveryInfo Coverage,
        Item[] Items, string Audio, string Markdown, string Json, string Ready);

    internal static async Task<string?> ReadStatusAsync(string manifestPath, CancellationToken token)
    {
        try
        {
            var state = await ReadLocalAsync<Assessment>(Path.Combine(Path.GetDirectoryName(manifestPath)!, "processing",
                "published-partial-assessment.json"), token);
            return state is { Version: AssessmentVersion, Detail.Length: > 0 and <= 300 } ? state.Detail : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static async Task<PublishedSessionWorkCleanupResult> RunAsync(SessionManifestStore store,
        string manifestPath, AppConfig config, Func<bool> mayContinue, CancellationToken token,
        Func<string, long, bool>? hasWorkingSpace = null,
        Func<string, bool>? isCloudOnly = null,
        Func<string, string, Action, CancellationToken, Task<ICloudComparisonLease?>>? acquireCloudProof = null,
        Func<CloudHydrationIntent.Record, CancellationToken, Task<CloudHydrationIntent.RestoreDecision>>? restoreCloudIntent = null,
        Func<bool>? externalWorkerRunning = null,
        Func<DateTimeOffset>? utcNow = null,
        long? maximumAudioBytesForTesting = null)
    {
        var maximumAudioBytes = maximumAudioBytesForTesting ?? MaxAudioBytesPerPass;
        if (maximumAudioBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumAudioBytesForTesting));
        var workerRunning = externalWorkerRunning ?? HasWorkerProcess;
        if (!mayContinue() || workerRunning() || !MeetingRecoverySourceInspector.InputsWithinRoots([manifestPath], [config.WorkDir]) ||
            !CloudFileStorageOptimizer.IsLocalContentReadable(manifestPath))
            return PublishedSessionWorkCleanupResult.Empty;
        var firstRead = await store.LoadAsync(manifestPath, token);
        if (!CanAssess(firstRead)) return PublishedSessionWorkCleanupResult.Empty;

        var sessionRoot = Path.GetDirectoryName(manifestPath)!;
        var processing = Path.Combine(sessionRoot, "processing");
        var assessmentPath = Path.Combine(processing, "published-partial-assessment.json");
        if (!Directory.Exists(processing) || !TranscriptFirstRetention.IsOwnedPath(assessmentPath) ||
            !TranscriptFirstRetention.IsOwnedPath(manifestPath + ".artifact-lock"))
            return PublishedSessionWorkCleanupResult.Empty;
        using var protectedDirectories = CloudProtectedDirectoryChain.Open(config.WorkDir, processing);
        using var workerLease = MeetingWorkerLifetimeGuard.TryAcquire(manifestPath);
        if (workerLease is null) return PublishedSessionWorkCleanupResult.Empty;
        await using var mutationLock = MeetingArtifactMutationLock.TryAcquire(manifestPath);
        if (mutationLock is null || HasPendingMutation(manifestPath))
            return PublishedSessionWorkCleanupResult.Empty;
        var manifest = await store.LoadAsync(manifestPath, token);
        if (!CanAssess(manifest) || ProtectedPublicationTransaction.Exists(manifestPath)) return PublishedSessionWorkCleanupResult.Empty;
        var coverage = manifest.PartialAudioRecovery!;
        var builder = new ArtifactPathBuilder();
        var title = string.IsNullOrWhiteSpace(manifest.DetectedTitle) ? manifest.SessionId : manifest.DetectedTitle;
        var stem = builder.BuildFileStem(manifest.Platform, manifest.StartedAtUtc, title);
        if (string.IsNullOrWhiteSpace(stem) || Path.GetFileName(stem) != stem)
            return PublishedSessionWorkCleanupResult.Empty;

        var receiptPath = Path.Combine(processing, coverage.IsSegmentedCapture
            ? "segmented-capture-transaction.json" : "partial-recovery-transaction.json");
        var markdown = Path.GetFullPath(Path.Combine(config.TranscriptOutputDir, stem + ".md"));
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
        var json = Path.GetFullPath(Path.Combine(sidecars, stem + ".json"));
        var ready = Path.GetFullPath(Path.Combine(sidecars, stem + ".ready"));
        var receipt = await ReadLocalAsync<Receipt>(receiptPath, token);
        var items = VerifyReceipt(receipt, manifest, processing, stem, config.AudioOutputDir, markdown, json, ready);
        var capturePaths = manifest.RawChunkPaths.Concat(manifest.MicrophoneChunkPaths)
            .Concat(manifest.LoopbackCaptureSegments.SelectMany(segment => segment.ChunkPaths))
            .Concat(manifest.MicrophoneCaptureSegments.SelectMany(segment => segment.ChunkPaths))
            .Append(manifest.MergedAudioPath).Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var workAudio = Directory.EnumerateFiles(processing, "*.wav", SearchOption.TopDirectoryOnly).ToArray();
        var cleanupHeld = IsHeld();
        var evidence = new[] { manifestPath, receiptPath, markdown, json, ready, Path.Combine(sessionRoot, "keep-audio") }
            .Concat(capturePaths.Where(path => MeetingRecoverySourceInspector.InputsWithinRoots([path], [sessionRoot])))
            .Concat(workAudio)
            .Concat(items.SelectMany(item => new[] { item.Source, item.Destination }));
        var fingerprint = Observe(evidence, token);
        var previous = await ReadLocalAsync<Assessment>(assessmentPath, token);
        var pendingCloudRestore = CloudHydrationIntent.Exists(sessionRoot);
        var now = (utcNow ?? (() => DateTimeOffset.UtcNow))();
        if (!pendingCloudRestore && previous is { Version: AssessmentVersion } && previous.Evidence == fingerprint &&
            previous.Outcome is Outcome.ClosedWithGaps or Outcome.ReviewNeeded &&
            previous.CheckedAtUtc <= now && now - previous.CheckedAtUtc < TerminalReassessmentInterval)
            return PublishedSessionWorkCleanupResult.Empty;
        if (!pendingCloudRestore && previous is { Version: AssessmentVersion, Outcome: Outcome.WaitingForLocalCopy } &&
            previous.Evidence == fingerprint && previous.CheckedAtUtc <= now &&
            now - previous.CheckedAtUtc < TimeSpan.FromMinutes(previous.NextItem > 0 && previous.NextItem < items.Length - 3 ? 1 : 30))
            return PublishedSessionWorkCleanupResult.Empty;

        void CheckIdle()
        {
            token.ThrowIfCancellationRequested();
            if (!mayContinue()) throw new OperationCanceledException("Published partial recovery paused while the app is busy.");
        }

        async Task RecordAsync(Outcome outcome, string detail, long bytes = 0, int nextItem = 0)
        {
            CheckIdle();
            var state = new Assessment(AssessmentVersion, Observe(evidence, token), outcome,
                (utcNow ?? (() => DateTimeOffset.UtcNow))(), detail, (previous?.BytesReclaimed ?? 0) + bytes, nextItem);
            var temp = assessmentPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(state), token);
                CheckIdle();
                File.Move(temp, assessmentPath, overwrite: true);
            }
            finally { File.Delete(temp); }
        }

        CheckIdle();
        if (items.Length == 0)
        {
            await RecordAsync(Outcome.ReviewNeeded, "The original recovery receipt could not verify this publication.");
            return PublishedSessionWorkCleanupResult.Empty;
        }
        var allowedCloudTargets = items[..^3].ToDictionary(item => item.Destination, item => item.Hash, StringComparer.OrdinalIgnoreCase);
        Task<CloudHydrationIntent.Result> RestoreCloudIntentAsync() => CloudHydrationIntent.RestoreCoreAsync(sessionRoot,
            manifest.SessionId, config.AudioOutputDir, allowedCloudTargets, IsHeld,
            (record, cancellation) => restoreCloudIntent is null
                ? CloudHydrationIntent.RestoreOneDriveAsync(record, IsHeld, cancellation)
                : restoreCloudIntent(record, cancellation), token);
        if (await RestoreCloudIntentAsync() == CloudHydrationIntent.Result.Waiting)
            return PublishedSessionWorkCleanupResult.Empty;
        var restoredTranscript = 0;
        bool verifiedTranscript;
        try { verifiedTranscript = await TranscriptFirstRetention.HasVerifiedTranscriptAsync(markdown, json, ready, manifest.SessionId, token); }
        catch (JsonException)
        {
            await RecordAsync(Outcome.ReviewNeeded, "The published transcript metadata is invalid; existing files were kept for review.");
            return PublishedSessionWorkCleanupResult.Empty;
        }
        if (!verifiedTranscript)
        {
            restoredTranscript = await RestoreMissingTranscriptFileAsync(items[^3..], manifest, CheckIdle,
                hasWorkingSpace ?? HasWorkingSpace, token) ? 1 : 0;
            if (restoredTranscript == 0)
            {
                await RecordAsync(Outcome.WaitingForLocalCopy, "Waiting for a readable published transcript and completion marker.");
                return PublishedSessionWorkCleanupResult.Empty;
            }
        }
        await using var markdownLease = File.Open(markdown, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var jsonLease = File.Open(json, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var readyLease = File.Open(ready, FileMode.Open, FileAccess.Read, FileShare.Read);
        bool matchesPublication;
        try
        {
            matchesPublication = await TranscriptFirstRetention.HasVerifiedTranscriptAsync(markdown, json, ready, manifest.SessionId, token) &&
                await TranscriptFirstRetention.HasMatchingRecoveryCoverageAsync(json, coverage, token);
        }
        catch (JsonException) { matchesPublication = false; }
        if (!matchesPublication)
        {
            await RecordAsync(Outcome.ReviewNeeded, "The published recovery metadata differs from the work manifest.");
            return PublishedSessionWorkCleanupResult.Empty;
        }

        long reclaimed = 0;
        long examined = 0;
        var restored = restoredTranscript;
        var audioItems = items[..^3];
        var waiting = false;
        var moreWork = false;
        var missingPlayback = false;
        var nextItem = previous?.Evidence == fingerprint && previous.NextItem >= 0 && previous.NextItem < audioItems.Length
            ? previous.NextItem : 0;
        for (var index = nextItem; index < audioItems.Length; index++)
        {
            CheckIdle();
            var item = audioItems[index];
            var destExists = File.Exists(item.Destination);
            if (capturePaths.Contains(item.Source) || !IsLocalStageFile(item.Source))
            {
                missingPlayback |= !destExists;
                continue;
            }
            if (destExists && cleanupHeld || !destExists && Directory.Exists(item.Destination)) continue;
            var cloudOnly = destExists && (isCloudOnly?.Invoke(item.Destination) ??
                (OneDriveAudioRetention.IsUnderConfiguredRoot(item.Destination) &&
                 !CloudFileStorageOptimizer.IsLocalContentReadable(item.Destination)));
            if (destExists && !cloudOnly && (!CloudFileStorageOptimizer.IsLocalContentReadable(item.Destination) ||
                OneDriveAudioRetention.IsUnderConfiguredRoot(item.Destination) && !OneDriveAudioRetention.IsSynced(item.Destination)))
            {
                waiting = true;
                continue;
            }
            var length = new FileInfo(item.Source).Length;
            if (length > maximumAudioBytes)
            {
                missingPlayback |= !destExists;
                continue;
            }
            if (examined + length > maximumAudioBytes)
            {
                moreWork = true;
                nextItem = index;
                break;
            }
            examined += length;
            if (!destExists)
            {
                var audioSpace = hasWorkingSpace ?? HasAudioWorkingSpace;
                if (!audioSpace(item.Destination, length)) { waiting = true; continue; }
                var recovery = await RestoreAbsentAsync(item, CheckIdle, audioSpace, token);
                if (recovery == RestoreResult.Restored) restored++;
                else if (recovery == RestoreResult.WaitForSpace) waiting = true;
                else missingPlayback = true;
                continue;
            }
            if (!OperatingSystem.IsWindows() || !Path.GetExtension(item.Source).Equals(".wav", StringComparison.OrdinalIgnoreCase))
                continue;
            if (new FileInfo(item.Destination).Length != length) continue;
            using var removal = OneDriveAudioRetention.OpenLocalAudioForVerifiedRemoval(item.Source);
            if (removal.IsInvalid) { waiting = true; continue; }
            await using var source = new FileStream(removal, FileAccess.Read, 256 * 1024, isAsync: false);
            if (cloudOnly)
            {
                async Task<ICloudComparisonLease?> AcquireDefaultAsync() =>
                    await DirectCloudAudioLease.AcquireAsync(item.Destination, item.Hash, CheckIdle, token,
                        (identity, cancellation) => CloudHydrationIntent.BeginAsync(sessionRoot, manifest.SessionId,
                            config.AudioOutputDir, item.Destination, identity, item.Hash, cancellation));
                ICloudComparisonLease? proof = null;
                try
                {
                    proof = acquireCloudProof is null
                        ? await AcquireDefaultAsync()
                        : await acquireCloudProof(item.Destination, item.Hash, CheckIdle, token);
                    if (proof is null) { waiting = true; continue; }
                    if (source.Length != length ||
                        !string.Equals(await IdleRetentionHash.ComputeAsync(source, CheckIdle, token), item.Hash, StringComparison.OrdinalIgnoreCase))
                        continue;
                    CheckIdle();
                    if (workerRunning()) { waiting = true; continue; }
                    if (!IsHeld() && proof.IsStillValid() && OneDriveAudioRetention.RemoveVerifiedLocalAudio(removal))
                        reclaimed += length;
                }
                finally
                {
                    if (proof is not null) await proof.DisposeAsync();
                    if (CloudHydrationIntent.Exists(sessionRoot) && await RestoreCloudIntentAsync() == CloudHydrationIntent.Result.Waiting)
                        waiting = true;
                }
                continue;
            }
            await using var retained = File.Open(item.Destination, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (source.Length != retained.Length ||
                !string.Equals(await IdleRetentionHash.ComputeAsync(source, CheckIdle, token), item.Hash, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(await IdleRetentionHash.ComputeAsync(retained, CheckIdle, token), item.Hash, StringComparison.OrdinalIgnoreCase))
                continue;

            CheckIdle();
            if (workerRunning()) { waiting = true; continue; }
            if (!IsHeld() && OneDriveAudioRetention.RemoveVerifiedLocalAudio(removal))
                reclaimed += length;
        }
        if (restored > 0)
            await RecordAsync(Outcome.ArtifactRestored, "Restored missing published files from verified recovery copies.", reclaimed);
        else if (waiting || moreWork)
            await RecordAsync(Outcome.WaitingForLocalCopy, "Some recovery copies still need local access or another idle pass.",
                reclaimed, moreWork ? nextItem : 0);
        else if (missingPlayback)
            await RecordAsync(Outcome.ReviewNeeded, "A playback file is absent and its staged copy could not be verified.", reclaimed);
        else
        {
            var result = AssessCapture(manifest, sessionRoot, workAudio.Length > 0, CheckIdle, token);
            await RecordAsync(result.Outcome, result.Detail, reclaimed);
        }
        return new(reclaimed > 0 ? 1 : 0, reclaimed) { PartialRecoveryArtifactsRestored = restored };

        bool IsHeld() => File.Exists(Path.Combine(sessionRoot, "keep-audio")) ||
            manifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true;
    }

    private static bool CanAssess(MeetingSessionManifest manifest) =>
        manifest.State == SessionState.Published && manifest.ImportedSourceAudio is null &&
        manifest.PartialAudioRecovery is { Parts.Count: > 0, Gaps: not null } coverage &&
        (coverage.IsSegmentedCapture || coverage.Gaps.Count > 0) &&
        manifest.AutomaticModelRecoveryAttemptId is null &&
        manifest.AutomaticModelRecoveryRetryAfterUtc is null &&
        manifest.ProcessingOverrides is not ({ RecoverPartialAudio: true } or { ForceTranscription: true } or { ForceSpeakerLabeling: true }) &&
        new[] { manifest.TranscriptionStatus, manifest.PublishStatus, manifest.DiarizationStatus, manifest.SummarizationStatus }
            .All(stage => stage.State is not (StageExecutionState.Running or StageExecutionState.Queued));

    internal static bool HasWorkerProcess()
    {
        try
        {
            var processes = System.Diagnostics.Process.GetProcessesByName("MeetingRecorder.ProcessingWorker");
            try { return processes.Length > 0; }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        { return true; }
    }

    internal static bool HasPendingMutation(string path)
    {
        // Newer app versions use tagged per-manifest journals. Defer only the
        // affected meeting; legacy rename receipts are inspected conservatively.
        try
        {
            var manifest = Path.GetFullPath(path);
            var tag = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(manifest.ToUpperInvariant())));
            foreach (var name in new[] { "rename-transactions", "deletion-transactions" })
            {
                var root = Path.Combine(AppDataPaths.GetAppRoot(), name);
                try
                {
                    var attributes = File.GetAttributes(root);
                    if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0 ||
                        !TranscriptFirstRetention.IsOwnedPath(root)) return true;
                }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                foreach (var directory in Directory.EnumerateDirectories(root))
                {
                    var directoryName = Path.GetFileName(directory);
                    var tagged = directoryName.Length == 99 && directoryName.StartsWith("m-", StringComparison.OrdinalIgnoreCase) &&
                        directoryName[66] == '-' && directoryName.AsSpan(2, 64).ToString().All(Uri.IsHexDigit) &&
                        Guid.TryParseExact(directoryName[67..], "N", out _);
                    var legacyRename = name == "rename-transactions" && Guid.TryParseExact(directoryName, "N", out _);
                    if (!legacyRename && (!tagged || !string.Equals(directoryName.Substring(2, 64), tag, StringComparison.OrdinalIgnoreCase))) continue;
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return true;
                    var receipt = Path.Combine(directory, "transaction.json");
                    try { _ = File.GetAttributes(receipt); }
                    catch (FileNotFoundException) { continue; }
                    catch (DirectoryNotFoundException) { continue; }
                    if (tagged) return true;
                    if (!CloudFileStorageOptimizer.IsLocalContentReadable(receipt) || new FileInfo(receipt).Length > 100_000) return true;
                    using var input = new FileStream(receipt, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var document = JsonDocument.Parse(input);
                    var rootElement = document.RootElement;
                    if (rootElement.ValueKind != JsonValueKind.Object ||
                        rootElement.EnumerateObject().GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1) ||
                        !rootElement.TryGetProperty("Version", out var version) || !version.TryGetInt32(out var number) || number != 1 ||
                        !rootElement.TryGetProperty("Entries", out var entries) || entries.ValueKind != JsonValueKind.Array ||
                        entries.GetArrayLength() is < 1 or > 5) return true;
                    foreach (var entry in entries.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.Object ||
                            entry.EnumerateObject().GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1) ||
                            !entry.TryGetProperty("Source", out var source) ||
                            source.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(source.GetString())) return true;
                        if (string.Equals(Path.GetFullPath(source.GetString()!), manifest, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
            }
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            JsonException or InvalidOperationException or System.Security.SecurityException)
        { return true; }
    }

    private static (Outcome Outcome, string Detail) AssessCapture(MeetingSessionManifest manifest, string sessionRoot,
        bool hasUnclassifiedWorkAudio, Action checkIdle, CancellationToken token)
    {
        var coverage = manifest.PartialAudioRecovery!;
        if (coverage.IsSegmentedCapture)
        {
            try
            {
                var current = BoundedCaptureAudioWriter.InspectGaps(manifest, sessionRoot, token, checkIdle);
                if (coverage.Gaps.Count == 0 && current.Count == 0 && !hasUnclassifiedWorkAudio)
                    return (Outcome.ClosedWithGaps, "Split recording copies were checked against the published recording.");
                if (coverage.Gaps.Count > 0 && coverage.Gaps.All(gap => current.Any(candidate => candidate == gap)) && !hasUnclassifiedWorkAudio)
                    return (Outcome.ClosedWithGaps, "Original capture still has the documented gaps. New audio can reopen recovery.");
                return (Outcome.ReviewNeeded, "The current capture and published coverage differ or an unverified work WAV remains.");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or FormatException)
            {
                return (Outcome.ReviewNeeded, "The original capture does not establish a reliable timeline for these gaps.");
            }
        }
        var plan = PartialAudioRecoveryPlanner.Scan(manifest, sessionRoot, checkIdle, resolveCachedInputs: false);
        if (manifest.RawChunkPaths.Concat(manifest.MicrophoneChunkPaths).Any(path =>
            MeetingRecoverySourceInspector.InputsWithinRoots([path], [sessionRoot]) && File.Exists(path) &&
            !CloudFileStorageOptimizer.IsLocalContentReadable(path)))
            return (Outcome.WaitingForLocalCopy, "An original portion is unavailable locally. Recovery will check again when it is local.");
        if (!hasUnclassifiedWorkAudio &&
            coverage.Gaps.All(gap => plan.Gaps.Any(current => current.Track == gap.Track && current.Index == gap.Index)))
            return (Outcome.ClosedWithGaps, "The original recording portions still have the documented gaps. New audio can reopen recovery.");
        return (Outcome.ReviewNeeded, "Some remaining audio may need review. These portions lack a verified shared timeline.");
    }

    private static Item[] VerifyReceipt(Receipt? receipt, MeetingSessionManifest manifest, string processing,
        string stem, string output, string markdown, string json, string ready)
    {
        if (receipt is not { Version: 1, Coverage.Parts: not null, Coverage.Gaps: not null, Items: not null } ||
            receipt.SessionId != manifest.SessionId || receipt.Stem != stem ||
            manifest.PartialAudioRecovery is not { } coverage ||
            coverage.IsSegmentedCapture != receipt.Coverage.IsSegmentedCapture ||
            !coverage.Parts.SequenceEqual(receipt.Coverage.Parts) || !coverage.Gaps.SequenceEqual(receipt.Coverage.Gaps) ||
            coverage.Parts.Any(part => part is null || string.IsNullOrWhiteSpace(part.FileName) ||
                Path.GetFileName(part.FileName) != part.FileName ||
                !Path.GetExtension(part.FileName).Equals(".wav", StringComparison.OrdinalIgnoreCase)))
            return [];
        var partRoot = Path.GetFullPath(Path.Combine(output, stem + " recovered portions"));
        var expected = new[] { Path.GetFullPath(Path.Combine(output, stem + ".wav")) }
            .Concat(coverage.Parts.Select(part => Path.Combine(partRoot, part.FileName)))
            .Concat(coverage.IsSegmentedCapture ? [Path.Combine(partRoot, "Play recording.m3u")] : [])
            .Concat([markdown, json, ready]).ToArray();
        if (receipt.Items.Length != expected.Length ||
            !string.Equals(receipt.Audio, expected[0], StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(receipt.Markdown, markdown, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(receipt.Json, json, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(receipt.Ready, ready, StringComparison.OrdinalIgnoreCase) ||
            expected.Distinct(StringComparer.OrdinalIgnoreCase).Count() != expected.Length ||
            receipt.Items.Any(item => item is null || item.Hash is not { Length: 64 } || !item.Hash.All(Uri.IsHexDigit) ||
                string.IsNullOrWhiteSpace(item.Source) || string.IsNullOrWhiteSpace(item.Destination) ||
                !Path.IsPathFullyQualified(item.Source) || !Path.IsPathFullyQualified(item.Destination) ||
                !MeetingRecoverySourceInspector.InputsWithinRoots([item.Source], [processing])) ||
            !receipt.Items.Select(item => Path.GetFullPath(item.Destination)).SequenceEqual(expected, StringComparer.OrdinalIgnoreCase) ||
            receipt.Items.Select(item => Path.GetFullPath(item.Source)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != expected.Length)
            return [];

        var stage = Path.GetRelativePath(processing, receipt.Items[0].Source).Split(Path.DirectorySeparatorChar)[0];
        if (coverage.IsSegmentedCapture ? stage != "segmented-capture-stage" :
            !stage.StartsWith("partial-recovery-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(stage["partial-recovery-".Length..], "N", out _))
            return [];
        var stageRoot = Path.Combine(processing, stage);
        var allItems = receipt.Items
            .Select(item => item with { Source = Path.GetFullPath(item.Source), Destination = Path.GetFullPath(item.Destination) }).ToArray();
        return allItems.All(item => TranscriptFirstRetention.IsOwnedPath(item.Destination) &&
            TranscriptFirstRetention.IsOwnedPath(item.Source) &&
            MeetingRecoverySourceInspector.InputsWithinRoots([item.Source], [stageRoot]) &&
            string.Equals(Path.GetExtension(item.Source), Path.GetExtension(item.Destination), StringComparison.OrdinalIgnoreCase))
            ? allItems : [];
    }

    private static async Task<bool> RestoreMissingTranscriptFileAsync(Item[] textItems, MeetingSessionManifest manifest,
        Action checkIdle, Func<string, long, bool> hasWorkingSpace, CancellationToken token)
    {
        var absent = textItems.Where(item => !File.Exists(item.Destination)).ToArray();
        if (absent is not [var missing] || Directory.Exists(missing.Destination) ||
            !textItems.All(item => IsLocalStageFile(item.Source)) ||
            !await TranscriptFirstRetention.HasVerifiedTranscriptAsync(textItems[0].Source, textItems[1].Source,
                textItems[2].Source, manifest.SessionId, token) ||
            !await TranscriptFirstRetention.HasMatchingRecoveryCoverageAsync(textItems[1].Source, manifest.PartialAudioRecovery, token) ||
            !hasWorkingSpace(missing.Destination, new FileInfo(missing.Source).Length))
            return false;

        // A surviving exact publication anchors the old revision. Hold both
        // originals until the absent file is restored so an edit cannot race it.
        var surviving = textItems.Where(item => item != missing).ToArray();
        if (surviving.Any(item => !CloudFileStorageOptimizer.IsLocalContentReadable(item.Destination))) return false;
        await using var first = File.Open(surviving[0].Destination, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var second = File.Open(surviving[1].Destination, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!string.Equals(await IdleRetentionHash.ComputeAsync(first, checkIdle, token), surviving[0].Hash, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(await IdleRetentionHash.ComputeAsync(second, checkIdle, token), surviving[1].Hash, StringComparison.OrdinalIgnoreCase))
            return false;
        return await RestoreAbsentAsync(missing, checkIdle, hasWorkingSpace, token) == RestoreResult.Restored;
    }

    private static bool HasWorkingSpace(string target, long bytes)
    {
        var drive = Path.GetPathRoot(target);
        return drive is not null && new DriveInfo(drive).AvailableFreeSpace >= TranscriptFirstRetention.LowSpaceBytes + bytes;
    }

    private static bool HasAudioWorkingSpace(string target, long bytes)
    {
        var drive = Path.GetPathRoot(target);
        var reserve = TranscriptFirstRetention.PressureEvictionBytes;
        return drive is not null && bytes >= 0 && bytes <= long.MaxValue - reserve &&
            new DriveInfo(drive).AvailableFreeSpace >= reserve + bytes;
    }

    private static bool IsLocalStageFile(string path) =>
        CloudFileStorageOptimizer.IsLocalContentReadable(path) &&
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 &&
        !OneDriveAudioRetention.IsUnderConfiguredRoot(path);

    private static async Task<RestoreResult> RestoreAbsentAsync(Item item, Action checkIdle, Func<string, long, bool> hasWorkingSpace,
        CancellationToken token)
    {
        var parent = Path.GetDirectoryName(item.Destination)!;
        if (!Directory.Exists(parent)) return RestoreResult.Invalid;
        var temp = item.Destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var input = File.Open(item.Source, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 256 * 1024, true))
            {
                if (!hasWorkingSpace(item.Destination, input.Length)) return RestoreResult.WaitForSpace;
                var buffer = new byte[256 * 1024];
                while (true)
                {
                    checkIdle();
                    if (!hasWorkingSpace(item.Destination, input.Length - output.Position)) return RestoreResult.WaitForSpace;
                    var count = await input.ReadAsync(buffer, token);
                    if (count == 0) break;
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                }
                output.Position = 0;
                if (!string.Equals(await IdleRetentionHash.ComputeAsync(output, checkIdle, token), item.Hash, StringComparison.OrdinalIgnoreCase))
                    return RestoreResult.Invalid;
                output.Flush(flushToDisk: true);
            }
            checkIdle();
            if (!hasWorkingSpace(item.Destination, 0)) return RestoreResult.WaitForSpace;
            if (!TranscriptFirstRetention.IsOwnedPath(item.Destination)) return RestoreResult.Invalid;
            File.Move(temp, item.Destination);
            return RestoreResult.Restored;
        }
        finally { File.Delete(temp); }
    }

    private static string Observe(IEnumerable<string> paths, CancellationToken token)
    {
        var evidence = paths.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(path =>
        {
            token.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            return file.Exists
                ? new { Path = path, Size = file.Length, Write = file.LastWriteTimeUtc.Ticks, Attributes = (int)file.Attributes }
                : new { Path = path, Size = -1L, Write = 0L, Attributes = 0 };
        });
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(evidence)));
    }

    private static async Task<T?> ReadLocalAsync<T>(string path, CancellationToken token)
    {
        if (!CloudFileStorageOptimizer.IsLocalContentReadable(path)) return default;
        await using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxReceiptBytes) return default;
        try
        {
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            if (document.RootElement.ValueKind != JsonValueKind.Object || HasDuplicateFields(document.RootElement)) return default;
            return document.RootElement.Deserialize<T>();
        }
        catch (JsonException) { return default; }
    }

    private static bool HasDuplicateFields(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
            .Any(group => group.Count() > 1 || HasDuplicateFields(group.First().Value)),
        JsonValueKind.Array => element.EnumerateArray().Any(HasDuplicateFields),
        _ => false,
    };
}
