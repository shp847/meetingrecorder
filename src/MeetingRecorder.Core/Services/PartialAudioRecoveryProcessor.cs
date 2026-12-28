using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Processing;

namespace MeetingRecorder.Core.Services;

/// <summary>Stages and promotes incomplete transcripts without replacing existing meeting files.</summary>
internal static class PartialAudioRecoveryProcessor
{
    internal const int MaxRecoveryReceiptBytes = 8 * 1024 * 1024;
    private sealed record Item(string Source, string Destination, string Hash,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Length = null);
    private sealed record Transaction(int Version, string SessionId, string Stem, PartialAudioRecoveryInfo Coverage,
        IReadOnlyList<Item> Items, string Audio, string Markdown, string Json, string Ready,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? AutomaticGeneration = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReceiptIdentity = null);
    private sealed class TransactionLeaseSlot : IAsyncDisposable
    {
        internal IAsyncDisposable? Held { get; set; }
        public ValueTask DisposeAsync() => Held?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    internal static bool HasRetainedRecoveryEvidence(string sessionRoot)
    {
        try
        {
            var processing = Path.Combine(sessionRoot, "processing");
            if (!Directory.Exists(processing)) return false;
            return new[] { "partial-recovery-transaction.json", "segmented-capture-transaction.json" }.Any(name =>
                File.Exists(Path.Combine(processing, name)) ||
                Directory.EnumerateFiles(processing, name + ".renamed-*.saved", SearchOption.TopDirectoryOnly).Any());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return true; }
    }

    internal static async Task<long?> GetAutomaticPublicationBytesAsync(MeetingSessionManifest manifest, string manifestPath,
        string stem, AppConfig config, CancellationToken token)
    {
        if (manifest.AutomaticStorageRecoveryGeneration is not { } generation || generation == Guid.Empty) return null;
        var sessionRoot = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var path = Path.Combine(sessionRoot, "processing", "segmented-capture-transaction.json");
        if (!ImportedOwnedRestage.ExistsOrThrow(path)) return null;
        try
        {
            var (transaction, held) = await OpenAutomaticTransactionAsync(path, sessionRoot, generation, token);
            await using (held)
            {
                Validate(transaction, manifest, stem, sessionRoot, config);
                if (!transaction.Coverage.IsSegmentedCapture) return null;
                return transaction.Items.Aggregate(0L, (total, item) => checked(total + item.Length!.Value));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or
            InvalidOperationException or NotSupportedException or OverflowException) { return null; }
    }

    private static async Task<(Transaction Transaction, ImportedWorkReceiptLease Held)> OpenAutomaticTransactionAsync(
        string path, string sessionRoot, Guid generation, CancellationToken token)
    {
        var held = ImportedWorkReceiptLease.Open(path, sessionRoot, distinguishUnsafe: true);
        try
        {
            var stream = held.Content;
            if (stream.Length is <= 0 or > MaxRecoveryReceiptBytes) throw new InvalidDataException("Split publication record is invalid.");
            var bytes = new byte[(int)stream.Length];
            stream.Position = 0;
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            var transaction = JsonSerializer.Deserialize<Transaction>(bytes);
            if (transaction is not { Version: 1, Coverage.Parts: not null, Coverage.Gaps: not null, Items: not null } ||
                transaction.AutomaticGeneration != generation ||
                !string.Equals(transaction.ReceiptIdentity, ImportedOwnedRestage.GetIdentity(stream.SafeFileHandle), StringComparison.Ordinal) ||
                transaction.Coverage.Parts.Any(part => part is null) || transaction.Coverage.Gaps.Any(gap => gap is null) ||
                transaction.Items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Source) || string.IsNullOrWhiteSpace(item.Destination) ||
                    item.Hash is not { Length: 64 } || !item.Hash.All(char.IsAsciiHexDigit) || item.Length is null or < 0) ||
                transaction.Items.Select(item => item.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count() != transaction.Items.Count ||
                transaction.Items.Select(item => item.Destination).Distinct(StringComparer.OrdinalIgnoreCase).Count() != transaction.Items.Count ||
                !JsonSerializer.SerializeToUtf8Bytes(transaction).AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException("Split publication record was changed or belongs to another attempt.");
            return (transaction, held);
        }
        catch
        {
            await held.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task<bool> VerifyRetainedSplitAsync(string manifestPath, MeetingSessionManifest manifest,
        IReadOnlyList<string> retainedFiles, Action checkAdmission, CancellationToken token)
    {
        var receipt = Path.Combine(Path.GetDirectoryName(manifestPath)!, "processing", "segmented-capture-transaction.json");
        if (!File.Exists(receipt) || new FileInfo(receipt).Length > 1024 * 1024 || new FileInfo(receipt).LinkTarget is not null ||
            !TranscriptFirstRetention.IsFullyLocal(File.GetAttributes(receipt)))
            return false;
        var transaction = JsonSerializer.Deserialize<Transaction>(await File.ReadAllTextAsync(receipt, token));
        if (transaction is not { Version: 1, Coverage.IsSegmentedCapture: true, Coverage.Gaps.Count: 0 } ||
            manifest.PartialAudioRecovery is not { IsSegmentedCapture: true, Parts.Count: > 0, Gaps.Count: 0 } manifestCoverage ||
            transaction.Coverage.Parts is not { Count: > 0 } || transaction.Coverage.Parts.Any(part => part is null ||
                string.IsNullOrWhiteSpace(part.FileName) || Path.GetFileName(part.FileName) != part.FileName ||
                !Path.GetExtension(part.FileName).Equals(".wav", StringComparison.OrdinalIgnoreCase)) ||
            transaction.Coverage.Parts.Select(part => part.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != transaction.Coverage.Parts.Count ||
            transaction.Coverage.Parts.Select(part => part.Index).Distinct().Count() != transaction.Coverage.Parts.Count ||
            !transaction.Coverage.Parts.SequenceEqual(manifestCoverage.Parts) ||
            transaction.Items is null || transaction.SessionId != manifest.SessionId ||
            !transaction.Items.Select(item => item.Destination).SequenceEqual(retainedFiles, StringComparer.OrdinalIgnoreCase)) return false;
        foreach (var item in transaction.Items)
        {
            checkAdmission();
            var file = new FileInfo(item.Destination);
            if (!file.Exists || file.LinkTarget is not null || !TranscriptFirstRetention.IsFullyLocal(file.Attributes)) return false;
            await using var input = new FileStream(item.Destination, FileMode.Open, FileAccess.Read, FileShare.Read,
                256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (!string.Equals(item.Hash, await IdleRetentionHash.ComputeAsync(input, checkAdmission, token), StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    internal static async Task<bool> CanResumeAsync(MeetingSessionManifest manifest, string manifestPath, string stem,
        AppConfig config, CancellationToken cancellationToken)
    {
        if (manifest.State != SessionState.Failed || manifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts != true ||
            manifest.ProcessingOverrides.RecoverPartialAudio != true) return false;
        var root = Path.GetDirectoryName(manifestPath);
        if (root is null) return false;
        var path = Path.Combine(root, "processing", "partial-recovery-transaction.json");
        try
        {
            if (!File.Exists(path) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(path) ||
                !MeetingRecoverySourceInspector.HasNoReparseAncestors(path, root)) return false;
            var transaction = JsonSerializer.Deserialize<Transaction>(await File.ReadAllTextAsync(path, cancellationToken));
            if (transaction is null) return false;
            Validate(transaction, manifest, stem, root, config);
            foreach (var item in transaction.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(await HashAsync(item.Source, cancellationToken), item.Hash, StringComparison.Ordinal) ||
                    Directory.Exists(item.Destination)) return false;
                if (File.Exists(item.Destination) && (CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(item.Destination) ||
                    !string.Equals(await HashAsync(item.Destination, cancellationToken), item.Hash, StringComparison.Ordinal))) return false;
            }
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException)
        { return false; }
    }

    public static async Task<PublishedArtifactSet> ProcessAsync(MeetingSessionManifest manifest, string manifestPath,
        string stem, AppConfig config, SessionManifestStore store, ITranscriptionProvider provider,
        TranscriptRenderer renderer, FilePublishService publisher, CancellationToken cancellationToken, bool splitCapture = false,
        Action<string>? checkpointForTesting = null)
    {
        if (string.IsNullOrWhiteSpace(stem) || Path.GetFileName(stem) != stem)
            throw new InvalidDataException("The recovery output name is invalid.");
        var sessionRoot = Path.GetDirectoryName(manifestPath) ?? throw new InvalidOperationException("Meeting work folder is unavailable.");
        var processingRoot = Path.Combine(sessionRoot, "processing");
        var receiptPath = Path.Combine(processingRoot, splitCapture ? "segmented-capture-transaction.json" : "partial-recovery-transaction.json");
        using var splitLock = splitCapture ? await OpenSplitLockAsync(processingRoot, cancellationToken) : null;
        if (splitCapture && manifest.AutomaticStorageRecoveryGeneration == Guid.Empty)
            throw new InvalidDataException("The automatic recovery generation is invalid.");
        var automaticGeneration = splitCapture && manifest.ProcessingOverrides?.RequireNewPublishedArtifacts == true &&
            manifest.AutomaticStorageRecoveryGeneration is { } storedGeneration ? storedGeneration : (Guid?)null;
        if (automaticGeneration is not null && !StorageRecoveryManifestGuard.IsSafeToRewrite(manifestPath, sessionRoot, manifest, cancellationToken))
            throw new AutomaticRecoveryConflictException(manifest.AutomaticModelRecoveryAttemptId);
        var manifestWriter = automaticGeneration is not null
            ? await AutomaticRecoveryManifestWriter.CreateAsync(store, manifestPath, manifest, cancellationToken) : null;
        Transaction? transaction = null;
        ImportedWorkReceiptLease? transactionLease = null;
        if (File.Exists(receiptPath))
        {
            if ((File.GetAttributes(receiptPath) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                throw new IOException("The partial recovery record is unavailable locally.");
            if (automaticGeneration is { } currentGeneration)
                (transaction, transactionLease) = await OpenAutomaticTransactionAsync(receiptPath, sessionRoot, currentGeneration, cancellationToken);
            else transaction = JsonSerializer.Deserialize<Transaction>(await File.ReadAllTextAsync(receiptPath, cancellationToken));
        }
        await using var heldTransaction = new TransactionLeaseSlot { Held = transactionLease };
        var stagePath = Path.Combine(processingRoot, "segmented-capture-stage");
        var stageAlreadyExists = splitCapture && Directory.Exists(stagePath);
        await using var progress = automaticGeneration is { } generation
            ? await CaptureSplitProgress.OpenOrCreateAsync(sessionRoot, manifest.SessionId, generation,
                !stageAlreadyExists && transaction is null, cancellationToken)
            : null;
        var budget = automaticGeneration is null ? null : new CaptureRecoverySpaceBudget(sessionRoot, config.AudioOutputDir,
            config.TranscriptOutputDir, path => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace);
        void CheckStorage() { cancellationToken.ThrowIfCancellationRequested(); budget?.CheckLive(); }
        using var automaticInputs = automaticGeneration is null ? null : CaptureAudioInputLease.Open(sessionRoot,
            manifest.RawChunkPaths.Concat(manifest.MicrophoneChunkPaths), CheckStorage, cancellationToken);

        if (transaction is null)
        {
            if (splitCapture) EnsureSplitSpace(manifest, sessionRoot, config.AudioOutputDir);
            var plan = splitCapture ? null : PartialAudioRecoveryPlanner.Scan(manifest, sessionRoot);
            if (plan is { HasPartialAudio: false }) throw new InvalidOperationException("No incomplete recording is available to recover.");
            var stage = Path.Combine(processingRoot, splitCapture ? "segmented-capture-stage" : "partial-recovery-" + Guid.NewGuid().ToString("N"));
            var existingStage = stageAlreadyExists;
            if (existingStage)
            {
                if (!MeetingRecoverySourceInspector.HasNoReparseAncestors(stage, processingRoot))
                    throw new IOException("The split processing workspace is redirected.");
                if (automaticGeneration is null)
                    throw new IOException("The existing split processing workspace needs review; its contents were kept.");
                // Existing staged files are checked individually against
                // regenerated content before they can be reused.
            }
            var partsRoot = Path.Combine(stage, "parts");
            Directory.CreateDirectory(partsRoot);
            using var partsParents = automaticGeneration is not null ? CloudProtectedDirectoryChain.Open(sessionRoot, partsRoot) : null;
            var parts = new List<PartialAudioRecoveryPart>();
            var segments = new List<TranscriptSegment>();
            var splitGaps = new List<PartialAudioRecoveryGap>();
            string? firstPartIdentity = null;
            string? firstPartHash = null;
            long checkpointBytes = 0;
            try
            {
                if (splitCapture)
                {
                    var boundProvider = provider as IProfileBoundTranscriptionProvider;
                    await using var producerLease = boundProvider is not null &&
                        CloudFileStorageOptimizer.IsLocalContentReadable(boundProvider.ModelPath) &&
                        CloudFileStorageOptimizer.IsLocalContentReadable(boundProvider.WorkerAssemblyPath)
                            ? await TranscriptionProducerLease.TryAcquireAsync(provider, cancellationToken) : null;
                    if (automaticGeneration is not null && producerLease is null)
                        throw new IOException("The transcription model identity is unavailable for automatic recovery.");
                    CaptureCheckpointReuseGuard.Lease? pendingCheckpoint = null;
                    string? FindRetained(int index, string path, TimeSpan start, TimeSpan duration)
                    {
                        CheckStorage();
                        var checkpointPath = Path.Combine(stage, "checkpoints", $"part-{index:D4}.json");
                        if (ImportedOwnedRestage.ExistsOrThrow(checkpointPath))
                        {
                            pendingCheckpoint = CaptureCheckpointReuseGuard.TryAcquireAsync(sessionRoot, checkpointPath, path,
                                manifest.SessionId, index, start, duration, producerLease, CheckStorage, cancellationToken)
                                .ConfigureAwait(false).GetAwaiter().GetResult();
                            return pendingCheckpoint?.FileIdentity ?? throw new IOException("A transcript checkpoint cannot yet be verified.");
                        }
                        if (!ImportedOwnedRestage.ExistsOrThrow(path)) return null;
                        using var observed = CaptureAudioInputLease.ObserveStagedPart(sessionRoot, path, CheckStorage, cancellationToken);
                        if (!observed.TryGetSnapshot(path, out var snapshot) || snapshot is null)
                            throw new IOException("A retained recording part is unavailable.");
                        return snapshot.Identity;
                    }
                    var portions = automaticGeneration is { } recoveryGeneration
                        ? BoundedCaptureAudioWriter.WritePlannedParts(manifest, automaticInputs!, recoveryGeneration, partsRoot,
                            TimeSpan.FromMinutes(30), cancellationToken, splitGaps, CheckStorage, FindRetained)
                        : BoundedCaptureAudioWriter.WriteParts(manifest, sessionRoot, partsRoot, TimeSpan.FromMinutes(30), cancellationToken, splitGaps);
                    try
                    {
                    foreach (var portion in portions)
                    {
                        if (pendingCheckpoint is not null)
                        {
                            await using var reused = pendingCheckpoint;
                            pendingCheckpoint = null;
                            segments.AddRange(reused.Accept(portion, automaticInputs!));
                            if (parts.Count == 0) { firstPartIdentity = portion.FileIdentity; firstPartHash = reused.AudioSha256; }
                            var checkpointPath = Path.Combine(stage, "checkpoints", $"part-{parts.Count + 1:D4}.json");
                            checkpointBytes = checked(checkpointBytes + new FileInfo(checkpointPath).Length);
                            if (checkpointBytes > CaptureRecoverySpaceBudget.MaximumTranscriptFileBytes)
                                throw new InvalidDataException("The recovered transcript checkpoints exceed their storage limit.");
                            parts.Add(new PartialAudioRecoveryPart("mixed audio", parts.Count, Path.GetFileName(portion.Path), portion.Start, portion.Duration));
                            continue;
                        }
                        using var heldPart = CaptureAudioInputLease.OpenStagedPart(sessionRoot, portion.Path, portion.FileIdentity,
                            CheckStorage, cancellationToken);
                        var audioHash = heldPart.HashHeldFile(portion.Path, CheckStorage, cancellationToken);
                        if (parts.Count == 0) { firstPartIdentity = portion.FileIdentity; firstPartHash = audioHash; }
                        var transcription = provider is IBoundedPcmTranscriptionProvider bounded
                            ? await bounded.TranscribePcmPartAsync(portion.Path, cancellationToken)
                            : await provider.TranscribeAsync(portion.Path, cancellationToken);
                        if (!heldPart.IsCurrent()) throw new IOException("A recording part changed during transcription.");
                        var partSegments = new List<TranscriptSegment>();
                        foreach (var segment in transcription.Segments)
                        {
                            // The recognizer can emit timing in its padding at the
                            // end of a short part. Keep only intervals backed by audio.
                            if (segment.End <= TimeSpan.Zero || segment.Start >= portion.Duration || segment.End <= segment.Start)
                                continue;
                            var start = segment.Start < TimeSpan.Zero ? TimeSpan.Zero : segment.Start;
                            var end = segment.End > portion.Duration ? portion.Duration : segment.End;
                            partSegments.Add(segment with { Start = start + portion.Start, End = end + portion.Start,
                                SegmentId = null, TimedWords = segment.TimedWords?.Where(word => word.End > start && word.Start < end && word.End > word.Start)
                                    .Select(word => word with { Start = (word.Start < start ? start : word.Start) + portion.Start,
                                        End = (word.End > end ? end : word.End) + portion.Start }).ToArray() });
                        }
                        var checkpoints = Path.Combine(stage, "checkpoints");
                        Directory.CreateDirectory(checkpoints);
                        using (CloudProtectedDirectoryChain.Open(sessionRoot, checkpoints))
                        {
                            // These files preserve completed text after interruption.
                            // They are not yet trusted for resume or cleanup.
                            var checkpoint = CaptureTranscriptCheckpoint.Create(manifest.SessionId, parts.Count + 1,
                                portion.Start, portion.Duration, audioHash, portion.FileIdentity, provider.GetType().FullName,
                                Path.GetFileName(config.TranscriptionModelPath), producerLease?.Identity, partSegments);
                            var content = CaptureTranscriptCheckpoint.Encode(checkpoint) ??
                                throw new InvalidDataException("The recovered transcript checkpoint is invalid or too large.");
                            var remaining = CaptureRecoverySpaceBudget.MaximumTranscriptFileBytes - checkpointBytes;
                            if (remaining <= 0) throw new InvalidDataException("The recovered transcript checkpoints exceed their storage limit.");
                            var checkpointPath = Path.Combine(checkpoints, $"part-{parts.Count + 1:D4}.json");
                            if (automaticGeneration is { } checkpointGeneration)
                            {
                                await using var checkpointLease = await CaptureRecoveryTextWriter.OpenOrWriteMatchingAsync(
                                    sessionRoot, checkpointPath, content, checkpointGeneration, manifest.SessionId,
                                    CheckStorage, cancellationToken, maximumBytes: remaining, checkpoint: checkpointForTesting);
                            }
                            else await CaptureRecoveryTextWriter.WriteAsync(checkpointPath, content, CheckStorage, cancellationToken, remaining);
                            var checkpointEncoding = new UTF8Encoding(true, true);
                            checkpointBytes = checked(checkpointBytes + checkpointEncoding.GetByteCount(content) + checkpointEncoding.GetPreamble().Length);
                        }
                        segments.AddRange(partSegments);
                        parts.Add(new PartialAudioRecoveryPart("mixed audio", parts.Count, Path.GetFileName(portion.Path), portion.Start, portion.Duration));
                    }
                    }
                    finally { if (pendingCheckpoint is not null) await pendingCheckpoint.DisposeAsync(); }
                    if (producerLease is not null && !await producerLease.IsCurrentAsync(cancellationToken))
                        throw new IOException("The transcription model changed during split recovery.");
                }
                foreach (var span in plan?.Spans ?? [])
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = $"{parts.Count + 1:0000}-{(span.Track == "microphone" ? "microphone" : "system")}.wav";
                    var copy = Path.Combine(partsRoot, name);
                    var before = await HashAsync(span.Path, cancellationToken);
                    await CopyNewAsync(span.Path, copy, cancellationToken);
                    if (!string.Equals(before, await HashAsync(copy, cancellationToken), StringComparison.Ordinal) ||
                        !string.Equals(before, await HashAsync(span.Path, cancellationToken), StringComparison.Ordinal))
                        throw new IOException("A recording portion changed while recovery was preparing it.");
                    var label = $"{span.Track} {span.Index + 1}";
                    var transcription = await provider.TranscribeAsync(copy, cancellationToken);
                    foreach (var segment in transcription.Segments)
                    {
                        if (segment.Start < TimeSpan.Zero || segment.End < segment.Start || segment.End > span.Duration + TimeSpan.FromSeconds(2))
                            throw new InvalidDataException("A recovered transcript has invalid portion timing.");
                        segments.Add(segment with { Start = segment.Start + (span.Start ?? TimeSpan.Zero),
                            End = segment.End + (span.Start ?? TimeSpan.Zero), RecoveryPart = label,
                            RecoveryTimestampRelative = span.Start is null });
                    }
                    parts.Add(new PartialAudioRecoveryPart(span.Track, span.Index, name, span.Start, span.Duration));
                }

                var coverage = new PartialAudioRecoveryInfo(parts,
                    plan?.Gaps.Select(gap => new PartialAudioRecoveryGap(gap.Track, gap.Index, gap.Start, gap.End)).ToArray() ?? splitGaps.ToArray())
                    { IsSegmentedCapture = splitCapture };
                var note = CoverageNote(coverage);
                // Checkpoints are created after transcription. Their newest
                // creation time stays stable across retries, including when
                // an earlier part had to be transcribed again.
                var stagedAt = DateTimeOffset.UtcNow;
                if (automaticGeneration is not null)
                {
                    stagedAt = DateTimeOffset.MinValue;
                    for (var checkpointIndex = 1; checkpointIndex <= parts.Count; checkpointIndex++)
                    {
                        await using var checkpoint = ImportedWorkReceiptLease.Open(
                            Path.Combine(stage, "checkpoints", $"part-{checkpointIndex:D4}.json"), sessionRoot,
                            distinguishUnsafe: true, canRetire: false);
                        var created = new DateTimeOffset(File.GetCreationTimeUtc(checkpoint.Content.SafeFileHandle), TimeSpan.Zero);
                        if (created > stagedAt) stagedAt = created;
                    }
                }
                var stagedManifest = manifest with { PartialAudioRecovery = coverage, TranscriptRecoveryNote = note,
                    TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Succeeded, stagedAt, note),
                    DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.Skipped, stagedAt, "Speaker labels are unavailable for audio parts."),
                    SummarizationStatus = new ProcessingStageStatus("summarization", StageExecutionState.Skipped, stagedAt, "Unavailable."),
                    PublishStatus = automaticGeneration is not null
                        ? new ProcessingStageStatus("publish", StageExecutionState.Running, stagedAt, null) : manifest.PublishStatus,
                    ProcessingMetadata = new MeetingProcessingMetadata(Path.GetFileName(config.TranscriptionModelPath), false) };
                var markdown = Path.Combine(stage, "staged.md");
                var json = Path.Combine(stage, "staged.json");
                await using var stagedMarkdownLease = automaticGeneration is not null
                    ? await CaptureRecoveryTextWriter.OpenOrWriteMatchingAsync(sessionRoot, markdown,
                        renderer.RenderMarkdown(stagedManifest, segments), automaticGeneration.Value, manifest.SessionId, CheckStorage, cancellationToken)
                    : null;
                if (automaticGeneration is not null) checkpointForTesting?.Invoke("markdown-staged");
                await using var stagedJsonLease = automaticGeneration is not null
                    ? await CaptureRecoveryTextWriter.OpenOrWriteMatchingAsync(sessionRoot, json,
                        renderer.RenderJson(stagedManifest, segments), automaticGeneration.Value, manifest.SessionId, CheckStorage, cancellationToken)
                    : null;
                if (automaticGeneration is not null)
                {
                    checkpointForTesting?.Invoke("json-staged");
                }
                else
                {
                    await File.WriteAllTextAsync(markdown, renderer.RenderMarkdown(stagedManifest, segments), Encoding.UTF8, cancellationToken);
                    await File.WriteAllTextAsync(json, renderer.RenderJson(stagedManifest, segments), Encoding.UTF8, cancellationToken);
                }
                CheckStorage();
                using var stageParents = automaticGeneration is not null ? CloudProtectedDirectoryChain.Open(sessionRoot, stage) : null;
                var stagedAudio = Path.Combine(stage, "audio", stem + ".wav");
                var stagedTranscriptRoot = Path.Combine(stage, "transcripts");
                var stagedSidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(stagedTranscriptRoot);
                var stagedMarkdown = Path.Combine(stagedTranscriptRoot, stem + ".md");
                var stagedJson = Path.Combine(stagedSidecars, stem + ".json");
                var stagedReady = Path.Combine(stagedSidecars, stem + ".ready");
                if (automaticGeneration is not null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(stagedAudio)!);
                    Directory.CreateDirectory(stagedTranscriptRoot);
                }
                using var audioParents = automaticGeneration is not null
                    ? CloudProtectedDirectoryChain.Open(sessionRoot, Path.GetDirectoryName(stagedAudio)!) : null;
                using var transcriptParents = automaticGeneration is not null
                    ? CloudProtectedDirectoryChain.Open(sessionRoot, stagedTranscriptRoot) : null;
                if (automaticGeneration is not null) Directory.CreateDirectory(stagedSidecars);
                using var sidecarParents = automaticGeneration is not null
                    ? CloudProtectedDirectoryChain.Open(sessionRoot, stagedSidecars) : null;
                await using var audioStageLease = automaticGeneration is not null
                    ? await StageAutomaticAudioAsync(sessionRoot, Path.Combine(partsRoot, parts[0].FileName), stagedAudio,
                        firstPartIdentity, firstPartHash, automaticGeneration.Value, manifest.SessionId, CheckStorage, cancellationToken,
                        checkpointForTesting) : null;
                if (automaticGeneration is not null) checkpointForTesting?.Invoke("audio-staged");
                await using var copiedMarkdownLease = automaticGeneration is not null
                    ? await CaptureRecoveryTextWriter.OpenOrWriteMatchingAsync(sessionRoot, stagedMarkdown,
                        renderer.RenderMarkdown(stagedManifest, segments), automaticGeneration.Value, manifest.SessionId, CheckStorage, cancellationToken) : null;
                if (automaticGeneration is not null) checkpointForTesting?.Invoke("publication-markdown-staged");
                await using var copiedJsonLease = automaticGeneration is not null
                    ? await CaptureRecoveryTextWriter.OpenOrWriteMatchingAsync(sessionRoot, stagedJson,
                        renderer.RenderJson(stagedManifest, segments), automaticGeneration.Value, manifest.SessionId, CheckStorage, cancellationToken) : null;
                if (automaticGeneration is not null) checkpointForTesting?.Invoke("publication-json-staged");
                await using var readyStageLease = automaticGeneration is not null
                    ? await CaptureRecoveryTextWriter.OpenOrWriteMatchingAsync(sessionRoot, stagedReady, "ready",
                        automaticGeneration.Value, manifest.SessionId, CheckStorage, cancellationToken, emitBom: false) : null;
                if (automaticGeneration is not null) checkpointForTesting?.Invoke("ready-staged");
                var staged = automaticGeneration is not null
                    ? new PublishedArtifactSet(stagedAudio, stagedMarkdown, stagedJson, stagedReady)
                    : await publisher.PublishAsync(Path.Combine(partsRoot, parts[0].FileName), markdown, json,
                        Path.Combine(stage, "audio"), stagedTranscriptRoot, stem, cancellationToken, protectExisting: true);
                CheckStorage();
                var audio = Path.GetFullPath(Path.Combine(config.AudioOutputDir, stem + ".wav"));
                var transcript = Path.GetFullPath(Path.Combine(config.TranscriptOutputDir, stem + ".md"));
                var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
                var jsonTarget = Path.GetFullPath(Path.Combine(sidecars, stem + ".json"));
                var ready = Path.GetFullPath(Path.Combine(sidecars, stem + ".ready"));
                var partDirectory = Path.GetFullPath(Path.Combine(config.AudioOutputDir, stem + " recovered portions"));
                var candidates = new List<(string Source, string Destination)> { (staged.AudioPath, audio) };
                candidates.AddRange(parts.Select(part => (Path.Combine(partsRoot, part.FileName), Path.Combine(partDirectory, part.FileName))));
                ImportedWorkReceiptLease? playlistLease = null;
                await using var heldPlaylist = new TransactionLeaseSlot();
                if (splitCapture)
                {
                    var playlist = Path.Combine(partsRoot, "Play recording.m3u");
                    var lines = new[] { "#EXTM3U" }.Concat(parts.Select(part => part.FileName)).ToArray();
                    if (automaticGeneration is not null)
                    {
                        playlistLease = await CaptureRecoveryTextWriter.OpenOrWriteMatchingAsync(sessionRoot, playlist,
                            string.Join(Environment.NewLine, lines) + Environment.NewLine, automaticGeneration.Value, manifest.SessionId,
                            CheckStorage, cancellationToken, emitBom: false);
                        heldPlaylist.Held = playlistLease;
                        checkpointForTesting?.Invoke("playlist-staged");
                    }
                    else await File.WriteAllLinesAsync(playlist, lines, cancellationToken);
                    candidates.Add((playlist, Path.Combine(partDirectory, Path.GetFileName(playlist))));
                }
                candidates.Add((staged.MarkdownPath, transcript));
                candidates.Add((staged.JsonPath, jsonTarget));
                candidates.Add((staged.ReadyMarkerPath, ready)); // Reader-visible completion must be last.
                var items = new List<Item>();
                foreach (var candidate in candidates)
                    items.Add(new Item(Path.GetFullPath(candidate.Source), Path.GetFullPath(candidate.Destination),
                        await HashAsync(candidate.Source, cancellationToken),
                        automaticGeneration is null ? null : new FileInfo(candidate.Source).Length));
                Directory.CreateDirectory(processingRoot);
                var temp = receiptPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                var receiptCommitted = false;
                FileStream? receipt = ImportedOwnedRestage.CreatePinnedTemporary(temp);
                try
                {
                    transaction = new Transaction(1, manifest.SessionId, stem, coverage, items, audio, transcript, jsonTarget, ready,
                        automaticGeneration, automaticGeneration is null ? null : ImportedOwnedRestage.GetIdentity(receipt.SafeFileHandle));
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(transaction);
                    if (bytes.Length > MaxRecoveryReceiptBytes) throw new InvalidDataException("The recovery publication record is too large.");
                    await receipt.WriteAsync(bytes, cancellationToken);
                    receipt.Flush(true);
                    CheckStorage();
                    ImportedOwnedRestage.RenameHandle(receipt.SafeFileHandle, receiptPath);
                    receiptCommitted = true;
                    if (automaticGeneration is not null)
                    {
                        heldTransaction.Held = receipt;
                        receipt = null;
                    }
                    checkpointForTesting?.Invoke("transaction-committed");
                }
                finally
                {
                    if (receipt is not null)
                    {
                        if (!receiptCommitted)
                            try { ImportedOwnedRestage.DeleteHandle(receipt.SafeFileHandle); }
                            catch (IOException) { /* Preserve an unretired owned temporary. */ }
                        await receipt.DisposeAsync();
                    }
                }
            }
            catch
            {
                // The stage can contain transcript progress or files created
                // by another actor. Its name alone does not establish ownership.
                // Preserve it until per-file restart and cleanup can verify it.
                throw;
            }
        }

        // Hold the cooperative meeting lock from the final revision check
        // through publication and manifest commit. A title or metadata edit
        // during transcription must remain authoritative.
        await using var manifestCommit = manifestWriter is null ? null : await manifestWriter.AcquireCommitAsync(cancellationToken);
        await using var heldManifest = new TransactionLeaseSlot();
        if (manifestCommit is not null)
        {
            heldManifest.Held = ImportedWorkReceiptLease.Open(manifestPath, sessionRoot, distinguishUnsafe: true, canRetire: false);
            await manifestCommit.VerifyAsync(cancellationToken);
            if (!StorageRecoveryManifestGuard.IsSafeToRewrite(manifestPath, sessionRoot, manifest, cancellationToken))
                throw new AutomaticRecoveryConflictException(manifest.AutomaticModelRecoveryAttemptId);
        }
        if (transaction.Coverage.IsSegmentedCapture != splitCapture)
            throw new InvalidDataException("The recovery record belongs to a different processing mode.");
        Validate(transaction, manifest, stem, sessionRoot, config);
        foreach (var item in transaction.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(await HashAsync(item.Source, cancellationToken), item.Hash, StringComparison.Ordinal))
                throw new IOException("Staged recovery data changed before publication.");
            if (File.Exists(item.Destination))
            {
                if ((File.GetAttributes(item.Destination) & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0 ||
                    !string.Equals(await HashAsync(item.Destination, cancellationToken), item.Hash, StringComparison.Ordinal))
                    throw new IOException("An existing meeting file differs from the recovery copy.");
                continue;
            }
            checkpointForTesting?.Invoke("before-item-copy");
            Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
            var temp = item.Destination + ".recovery-" + Guid.NewGuid().ToString("N") + ".tmp";
            var promoted = false;
            await using (var output = ImportedOwnedRestage.CreatePinnedTemporary(temp))
            {
                try
                {
                    await using var input = new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                    var buffer = new byte[256 * 1024];
                    long copied = 0;
                    int read;
                    while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        CheckStorage();
                        copied = checked(copied + read);
                        if (item.Length is { } expectedLength && copied > expectedLength)
                            throw new IOException("A staged recovery copy grew during publication.");
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                    if (item.Length is { } expected && copied != expected)
                        throw new IOException("A staged recovery copy changed during publication.");
                    output.Flush(true);
                    output.Position = 0;
                    if (!string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(output, cancellationToken)), item.Hash, StringComparison.Ordinal))
                        throw new IOException("A staged recovery copy could not be verified.");
                    CheckStorage();
                    ImportedOwnedRestage.RenameHandle(output.SafeFileHandle, item.Destination);
                    promoted = true;
                }
                finally
                {
                    if (!promoted)
                        try { ImportedOwnedRestage.DeleteHandle(output.SafeFileHandle); }
                        catch (IOException) { /* Preserve an unretired owned temporary. */ }
                }
            }
        }

        var final = manifest with { State = SessionState.Published, PartialAudioRecovery = transaction.Coverage,
            ErrorSummary = null, TranscriptRecoveryNote = CoverageNote(transaction.Coverage),
            TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "Transcript saved."),
            PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "Recording published."),
            ProcessingOverrides = manifest.ProcessingOverrides is { } overrides
                ? overrides with { RecoverPartialAudio = false, ForceTranscription = false } : null };
        if (manifestCommit is null) await store.SaveAsync(final, manifestPath, CancellationToken.None);
        else
        {
            // Keep the file pinned throughout publication. Release it only
            // for the atomic save while retaining the cooperative lock.
            await heldManifest.DisposeAsync();
            heldManifest.Held = null;
            if (!StorageRecoveryManifestGuard.IsSafeToRewrite(manifestPath, sessionRoot, manifest, CancellationToken.None))
                throw new AutomaticRecoveryConflictException(manifest.AutomaticModelRecoveryAttemptId);
            await manifestCommit.SaveAsync(final, CancellationToken.None);
        }
        // A completed stage may also contain unknown or edited material.
        // Do not recursively delete it; verified per-file cleanup must retire it.
        return new PublishedArtifactSet(transaction.Audio, transaction.Markdown, transaction.Json, transaction.Ready);
    }

    private static void Validate(Transaction transaction, MeetingSessionManifest manifest, string stem, string sessionRoot, AppConfig config)
    {
        if (transaction.Version != 1 || transaction.SessionId != manifest.SessionId || transaction.Stem != stem ||
            Path.GetFileName(stem) != stem || transaction.Coverage.Parts.Count == 0 ||
            transaction.Items.Count != transaction.Coverage.Parts.Count + (transaction.Coverage.IsSegmentedCapture ? 5 : 4))
            throw new InvalidDataException("The partial recovery record is invalid.");
        var audio = Path.GetFullPath(Path.Combine(config.AudioOutputDir, stem + ".wav"));
        var markdown = Path.GetFullPath(Path.Combine(config.TranscriptOutputDir, stem + ".md"));
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
        var json = Path.GetFullPath(Path.Combine(sidecars, stem + ".json"));
        var ready = Path.GetFullPath(Path.Combine(sidecars, stem + ".ready"));
        var parts = Path.GetFullPath(Path.Combine(config.AudioOutputDir, stem + " recovered portions"));
        var targets = new[] { audio }.Concat(transaction.Coverage.Parts.Select(part => Path.Combine(parts, part.FileName)))
            .Concat(transaction.Coverage.IsSegmentedCapture ? [Path.Combine(parts, "Play recording.m3u")] : Array.Empty<string>())
            .Concat([markdown, json, ready]).ToArray();
        if (transaction.Coverage.Parts.Any(part => string.IsNullOrWhiteSpace(part.FileName) || Path.GetFileName(part.FileName) != part.FileName) ||
            !transaction.Items.Select(item => item.Destination).SequenceEqual(targets, StringComparer.OrdinalIgnoreCase) ||
            transaction.Audio != audio || transaction.Markdown != markdown || transaction.Json != json || transaction.Ready != ready ||
            transaction.Items.Any(item => !MeetingRecoverySourceInspector.InputsWithinRoots([item.Source], [Path.Combine(sessionRoot, "processing")]) ||
                !MeetingRecoverySourceInspector.HasNoReparseAncestors(item.Source, Path.Combine(sessionRoot, "processing")) ||
                string.IsNullOrWhiteSpace(item.Hash) || item.Hash.Length != 64 ||
                (File.GetAttributes(item.Source) & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0 ||
                transaction.AutomaticGeneration is not null && (item.Length is null or < 0 || new FileInfo(item.Source).Length != item.Length)))
            throw new InvalidDataException("The partial recovery record does not match this meeting.");
    }

    private static string CoverageNote(PartialAudioRecoveryInfo coverage) => coverage.IsSegmentedCapture
        ? coverage.Gaps.Count == 0
            ? "This recording is split into ordered audio parts. Timestamps use the meeting timeline."
            : "This recording is split into ordered audio parts. Some audio is missing or its timing is uncertain, so the transcript is incomplete. Times use the meeting timeline."
        : "This transcript is incomplete. Some recording portions could not be recovered. Times marked with + are relative to that portion. Open Audio plays the first portion; the other portions are in the recovered portions folder.";

    private static async Task<ImportedWorkReceiptLease> StageAutomaticAudioAsync(string sessionRoot, string partPath,
        string destination, string? identity, string? hash, Guid generation, string sessionId, Action checkStorage,
        CancellationToken token, Action<string>? checkpoint)
    {
        if (string.IsNullOrWhiteSpace(identity) || string.IsNullOrWhiteSpace(hash))
            throw new InvalidDataException("The first recording part has no verified identity.");
        using var held = CaptureAudioInputLease.OpenStagedPart(sessionRoot, partPath, identity, checkStorage, token);
        if (!string.Equals(held.HashHeldFile(partPath, checkStorage, token), hash, StringComparison.Ordinal))
            throw new IOException("The first recording part changed before publication staging.");
        using var prepared = new TranscriptionAudioPreparer().PreparePcm16PartInMemory(partPath, 64 * 1024 * 1024, token);
        if (!held.IsCurrent()) throw new IOException("The first recording part changed during publication staging.");
        return await CaptureRecoveryBinaryWriter.OpenOrWriteMatchingAsync(sessionRoot, destination, prepared,
            64L * 1024 * 1024, generation, sessionId, checkStorage, token, checkpoint);
    }

    private static void EnsureSplitSpace(MeetingSessionManifest manifest, string sessionRoot, string audioOutputDir)
    {
        var duration = manifest.EndedAtUtc - manifest.StartedAtUtc;
        if (duration is null || duration.Value <= TimeSpan.Zero)
            throw new InvalidDataException("The capture end time is needed to estimate working space for split processing.");
        var estimate = checked((long)(duration.Value.TotalSeconds * TranscriptionAudioPreparer.WhisperSampleRate * 2));
        var workingDrive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(sessionRoot))!);
        var outputDrive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(audioOutputDir))!);
        const long reserve = 512L * 1024 * 1024;
        var sameDrive = string.Equals(workingDrive.Name, outputDrive.Name, StringComparison.OrdinalIgnoreCase);
        if (workingDrive.AvailableFreeSpace < (sameDrive ? 2 * estimate : estimate) + reserve ||
            !sameDrive && outputDrive.AvailableFreeSpace < estimate + reserve)
            throw new IOException("There is not enough free space to stage and verify the recording parts.");
    }

    internal static async Task<FileStream> OpenSplitLockAsync(string processingRoot, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(processingRoot);
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(Path.Combine(processingRoot, "segmented-capture.lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when (attempt < 20 && (error.HResult & 0xffff) is 32 or 33)
            {
                // A terminated worker's handles can remain busy briefly after
                // process exit. Active workers still retain exclusive access.
                await Task.Delay(100, cancellationToken);
            }
        }
    }

    private static async Task CopyNewAsync(string source, string target, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        await input.CopyToAsync(output, cancellationToken);
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken));
    }
}
