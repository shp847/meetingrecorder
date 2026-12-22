using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Processing;

namespace MeetingRecorder.Core.Services;

/// <summary>Stages and promotes incomplete transcripts without replacing existing meeting files.</summary>
internal static class PartialAudioRecoveryProcessor
{
    private sealed record Item(string Source, string Destination, string Hash);
    private sealed record Transaction(int Version, string SessionId, string Stem, PartialAudioRecoveryInfo Coverage,
        IReadOnlyList<Item> Items, string Audio, string Markdown, string Json, string Ready);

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
        TranscriptRenderer renderer, FilePublishService publisher, CancellationToken cancellationToken, bool splitCapture = false)
    {
        var sessionRoot = Path.GetDirectoryName(manifestPath) ?? throw new InvalidOperationException("Meeting work folder is unavailable.");
        var processingRoot = Path.Combine(sessionRoot, "processing");
        var receiptPath = Path.Combine(processingRoot, splitCapture ? "segmented-capture-transaction.json" : "partial-recovery-transaction.json");
        using var splitLock = splitCapture ? OpenSplitLock(processingRoot) : null;
        Transaction? transaction = null;
        if (File.Exists(receiptPath))
        {
            if ((File.GetAttributes(receiptPath) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                throw new IOException("The partial recovery record is unavailable locally.");
            transaction = JsonSerializer.Deserialize<Transaction>(await File.ReadAllTextAsync(receiptPath, cancellationToken));
        }

        if (transaction is null)
        {
            if (splitCapture) EnsureSplitSpace(manifest, sessionRoot, config.AudioOutputDir);
            var plan = splitCapture ? null : PartialAudioRecoveryPlanner.Scan(manifest, sessionRoot);
            if (plan is { HasPartialAudio: false }) throw new InvalidOperationException("No incomplete recording is available to recover.");
            var stage = Path.Combine(processingRoot, splitCapture ? "segmented-capture-stage" : "partial-recovery-" + Guid.NewGuid().ToString("N"));
            if (splitCapture && Directory.Exists(stage))
            {
                if (!MeetingRecoverySourceInspector.HasNoReparseAncestors(stage, processingRoot))
                    throw new IOException("The split processing workspace is redirected.");
                Directory.Delete(stage, recursive: true);
            }
            var partsRoot = Path.Combine(stage, "parts");
            Directory.CreateDirectory(partsRoot);
            var parts = new List<PartialAudioRecoveryPart>();
            var segments = new List<TranscriptSegment>();
            var splitGaps = new List<PartialAudioRecoveryGap>();
            try
            {
                if (splitCapture)
                {
                    foreach (var portion in BoundedCaptureAudioWriter.WriteParts(manifest, sessionRoot, partsRoot, TimeSpan.FromMinutes(30), cancellationToken, splitGaps))
                    {
                        var transcription = await provider.TranscribeAsync(portion.Path, cancellationToken);
                        foreach (var segment in transcription.Segments)
                        {
                            // The recognizer can emit timing in its padding at the
                            // end of a short part. Keep only intervals backed by audio.
                            if (segment.End <= TimeSpan.Zero || segment.Start >= portion.Duration || segment.End <= segment.Start)
                                continue;
                            var start = segment.Start < TimeSpan.Zero ? TimeSpan.Zero : segment.Start;
                            var end = segment.End > portion.Duration ? portion.Duration : segment.End;
                            segments.Add(segment with { Start = start + portion.Start, End = end + portion.Start,
                                SegmentId = null, TimedWords = segment.TimedWords?.Where(word => word.End > start && word.Start < end && word.End > word.Start)
                                    .Select(word => word with { Start = (word.Start < start ? start : word.Start) + portion.Start,
                                        End = (word.End > end ? end : word.End) + portion.Start }).ToArray() });
                        }
                        parts.Add(new PartialAudioRecoveryPart("mixed audio", parts.Count, Path.GetFileName(portion.Path), portion.Start, portion.Duration));
                    }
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
                var stagedManifest = manifest with { PartialAudioRecovery = coverage, TranscriptRecoveryNote = note,
                    TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, note),
                    DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.Skipped, DateTimeOffset.UtcNow, "Speaker labels are unavailable for audio parts."),
                    SummarizationStatus = new ProcessingStageStatus("summarization", StageExecutionState.Skipped, DateTimeOffset.UtcNow, "Unavailable."),
                    ProcessingMetadata = new MeetingProcessingMetadata(Path.GetFileName(config.TranscriptionModelPath), false) };
                var markdown = Path.Combine(stage, "staged.md");
                var json = Path.Combine(stage, "staged.json");
                await File.WriteAllTextAsync(markdown, renderer.RenderMarkdown(stagedManifest, segments), Encoding.UTF8, cancellationToken);
                await File.WriteAllTextAsync(json, renderer.RenderJson(stagedManifest, segments), Encoding.UTF8, cancellationToken);
                var staged = await publisher.PublishAsync(Path.Combine(partsRoot, parts[0].FileName), markdown, json,
                    Path.Combine(stage, "audio"), Path.Combine(stage, "transcripts"), stem, cancellationToken, protectExisting: true);
                var audio = Path.GetFullPath(Path.Combine(config.AudioOutputDir, stem + ".wav"));
                var transcript = Path.GetFullPath(Path.Combine(config.TranscriptOutputDir, stem + ".md"));
                var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
                var jsonTarget = Path.GetFullPath(Path.Combine(sidecars, stem + ".json"));
                var ready = Path.GetFullPath(Path.Combine(sidecars, stem + ".ready"));
                var partDirectory = Path.GetFullPath(Path.Combine(config.AudioOutputDir, stem + " recovered portions"));
                var candidates = new List<(string Source, string Destination)> { (staged.AudioPath, audio) };
                candidates.AddRange(parts.Select(part => (Path.Combine(partsRoot, part.FileName), Path.Combine(partDirectory, part.FileName))));
                if (splitCapture)
                {
                    var playlist = Path.Combine(partsRoot, "Play recording.m3u");
                    await File.WriteAllLinesAsync(playlist, new[] { "#EXTM3U" }.Concat(parts.Select(part => part.FileName)), cancellationToken);
                    candidates.Add((playlist, Path.Combine(partDirectory, Path.GetFileName(playlist))));
                }
                candidates.Add((staged.MarkdownPath, transcript));
                candidates.Add((staged.JsonPath, jsonTarget));
                candidates.Add((staged.ReadyMarkerPath, ready)); // Reader-visible completion must be last.
                var items = new List<Item>();
                foreach (var candidate in candidates)
                    items.Add(new Item(Path.GetFullPath(candidate.Source), Path.GetFullPath(candidate.Destination), await HashAsync(candidate.Source, cancellationToken)));
                transaction = new Transaction(1, manifest.SessionId, stem, coverage, items, audio, transcript, jsonTarget, ready);
                Directory.CreateDirectory(processingRoot);
                var temp = receiptPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(transaction), cancellationToken);
                    File.Move(temp, receiptPath); // Never replace an existing transaction.
                }
                finally { File.Delete(temp); }
            }
            catch
            {
                if (!File.Exists(receiptPath)) TryDeleteStage(stage);
                throw;
            }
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
            Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
            var temp = item.Destination + ".recovery-" + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await CopyNewAsync(item.Source, temp, cancellationToken);
                if (!string.Equals(await HashAsync(temp, cancellationToken), item.Hash, StringComparison.Ordinal))
                    throw new IOException("A staged recovery copy could not be verified.");
                File.Move(temp, item.Destination); // A competing file is never replaced.
            }
            finally { File.Delete(temp); }
        }

        var final = manifest with { State = SessionState.Published, PartialAudioRecovery = transaction.Coverage,
            ErrorSummary = null, TranscriptRecoveryNote = CoverageNote(transaction.Coverage),
            TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "Transcript saved."),
            PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "Recording published."),
            ProcessingOverrides = manifest.ProcessingOverrides is { } overrides
                ? overrides with { RecoverPartialAudio = false, ForceTranscription = false } : null };
        await store.SaveAsync(final, manifestPath, CancellationToken.None);
        if (splitCapture)
        {
            var stage = Path.GetDirectoryName(Path.GetDirectoryName(transaction.Items[0].Source));
            if (stage is not null && Path.GetDirectoryName(stage) == processingRoot &&
                Path.GetFileName(stage) == "segmented-capture-stage")
                TryDeleteStage(stage);
        }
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
                (File.GetAttributes(item.Source) & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0))
            throw new InvalidDataException("The partial recovery record does not match this meeting.");
    }

    private static string CoverageNote(PartialAudioRecoveryInfo coverage) => coverage.IsSegmentedCapture
        ? "This recording is split into ordered audio parts. The transcript uses the full meeting timeline."
        : "This transcript is incomplete. Some recording portions could not be recovered. Times marked with + are relative to that portion. Open Audio plays the first portion; the other portions are in the recovered portions folder.";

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

    private static void TryDeleteStage(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static FileStream OpenSplitLock(string processingRoot)
    {
        Directory.CreateDirectory(processingRoot);
        return new FileStream(Path.Combine(processingRoot, "segmented-capture.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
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
