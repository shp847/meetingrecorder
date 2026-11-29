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
        TranscriptRenderer renderer, FilePublishService publisher, CancellationToken cancellationToken)
    {
        var sessionRoot = Path.GetDirectoryName(manifestPath) ?? throw new InvalidOperationException("Meeting work folder is unavailable.");
        var processingRoot = Path.Combine(sessionRoot, "processing");
        var receiptPath = Path.Combine(processingRoot, "partial-recovery-transaction.json");
        Transaction? transaction = null;
        if (File.Exists(receiptPath))
        {
            if ((File.GetAttributes(receiptPath) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                throw new IOException("The partial recovery record is unavailable locally.");
            transaction = JsonSerializer.Deserialize<Transaction>(await File.ReadAllTextAsync(receiptPath, cancellationToken));
        }

        if (transaction is null)
        {
            var plan = PartialAudioRecoveryPlanner.Scan(manifest, sessionRoot);
            if (!plan.HasPartialAudio) throw new InvalidOperationException("No incomplete recording is available to recover.");
            var stage = Path.Combine(processingRoot, "partial-recovery-" + Guid.NewGuid().ToString("N"));
            var partsRoot = Path.Combine(stage, "parts");
            Directory.CreateDirectory(partsRoot);
            var parts = new List<PartialAudioRecoveryPart>();
            var segments = new List<TranscriptSegment>();
            foreach (var span in plan.Spans)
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
                plan.Gaps.Select(gap => new PartialAudioRecoveryGap(gap.Track, gap.Index, gap.Start, gap.End)).ToArray());
            var note = "This transcript is incomplete. Some recording portions could not be recovered. Times marked with + are relative to that portion. Open Audio plays the first portion; the other portions are in the recovered portions folder.";
            var stagedManifest = manifest with { PartialAudioRecovery = coverage, TranscriptRecoveryNote = note,
                TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, note),
                DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.Skipped, DateTimeOffset.UtcNow, "Incomplete recording."),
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
            candidates.Add((staged.MarkdownPath, transcript));
            candidates.Add((staged.JsonPath, jsonTarget));
            candidates.Add((staged.ReadyMarkerPath, ready)); // Reader-visible completion must be last.
            var items = new List<Item>();
            foreach (var candidate in candidates)
                items.Add(new Item(Path.GetFullPath(candidate.Source), Path.GetFullPath(candidate.Destination), await HashAsync(candidate.Source, cancellationToken)));
            transaction = new Transaction(1, manifest.SessionId, stem, coverage, items, audio, transcript, jsonTarget, ready);
            Directory.CreateDirectory(processingRoot);
            var temp = receiptPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(transaction), cancellationToken);
            File.Move(temp, receiptPath); // Never replace an existing transaction.
        }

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
            await CopyNewAsync(item.Source, temp, cancellationToken);
            if (!string.Equals(await HashAsync(temp, cancellationToken), item.Hash, StringComparison.Ordinal))
                throw new IOException("A staged recovery copy could not be verified.");
            File.Move(temp, item.Destination); // A competing file is never replaced.
        }

        var final = manifest with { State = SessionState.Published, PartialAudioRecovery = transaction.Coverage,
            TranscriptRecoveryNote = "This transcript is incomplete. Some recording portions could not be recovered. Times marked with + are relative to that portion. Open Audio plays the first portion; the other portions are in the recovered portions folder.",
            TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "Incomplete transcript recovered."),
            PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "Incomplete recovery published."),
            ProcessingOverrides = manifest.ProcessingOverrides! with { RecoverPartialAudio = false, ForceTranscription = false } };
        await store.SaveAsync(final, manifestPath, CancellationToken.None);
        return new PublishedArtifactSet(transaction.Audio, transaction.Markdown, transaction.Json, transaction.Ready);
    }

    private static void Validate(Transaction transaction, MeetingSessionManifest manifest, string stem, string sessionRoot, AppConfig config)
    {
        if (transaction.Version != 1 || transaction.SessionId != manifest.SessionId || transaction.Stem != stem ||
            Path.GetFileName(stem) != stem || transaction.Coverage.Parts.Count == 0 || transaction.Items.Count != transaction.Coverage.Parts.Count + 4)
            throw new InvalidDataException("The partial recovery record is invalid.");
        var audio = Path.GetFullPath(Path.Combine(config.AudioOutputDir, stem + ".wav"));
        var markdown = Path.GetFullPath(Path.Combine(config.TranscriptOutputDir, stem + ".md"));
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
        var json = Path.GetFullPath(Path.Combine(sidecars, stem + ".json"));
        var ready = Path.GetFullPath(Path.Combine(sidecars, stem + ".ready"));
        var parts = Path.GetFullPath(Path.Combine(config.AudioOutputDir, stem + " recovered portions"));
        var targets = new[] { audio }.Concat(transaction.Coverage.Parts.Select(part => Path.Combine(parts, part.FileName)))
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
