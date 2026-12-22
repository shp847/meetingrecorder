using MeetingRecorder.Core.Domain;
using NAudio.Wave;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;

namespace MeetingRecorder.Core.Services;

public sealed class FilePublishService
{
    internal sealed record AudioPublicationEvidence(string SourceSha256, string PublishedSha256);
    private readonly TranscriptionAudioPreparer _publishedAudioPreparer = new();

    internal async Task<AudioPublicationEvidence> PublishNewAudioWithEvidenceAsync(string sourcePath, string destinationDir,
        string stem, CancellationToken token)
    {
        Directory.CreateDirectory(destinationDir);
        var destination = Path.Combine(destinationDir, stem + ".wav");
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        var sourceHash = Convert.ToHexString(await SHA256.HashDataAsync(source, token));
        try
        {
            await _publishedAudioPreparer.PrepareAsync(sourcePath, temporary, token);
            using (var reader = new WaveFileReader(temporary))
                if (reader.WaveFormat.Encoding != WaveFormatEncoding.Pcm || reader.WaveFormat.SampleRate != TranscriptionAudioPreparer.WhisperSampleRate ||
                    reader.WaveFormat.Channels != TranscriptionAudioPreparer.WhisperChannelCount || reader.WaveFormat.BitsPerSample != TranscriptionAudioPreparer.WhisperBitsPerSample)
                    throw new IOException("Published audio did not match the expected speech-optimized WAV format.");
            string expectedPublishedHash;
            await using (var staged = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
                expectedPublishedHash = Convert.ToHexString(await SHA256.HashDataAsync(staged, token));
            File.Move(temporary, destination);
            await using var published = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            var actualPublishedHash = Convert.ToHexString(await SHA256.HashDataAsync(published, token));
            source.Position = 0;
            var finalSourceHash = Convert.ToHexString(await SHA256.HashDataAsync(source, token));
            if (actualPublishedHash != expectedPublishedHash || finalSourceHash != sourceHash)
                throw new IOException("Audio changed during publication; source evidence was not saved.");
            return new(sourceHash, actualPublishedHash);
        }
        finally { DeleteIfPresent(temporary); }
    }

    public Task<string> PublishAudioAsync(
        string sourceAudioPath,
        string destinationAudioDir,
        string stem,
        CancellationToken cancellationToken = default,
        bool protectExisting = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(destinationAudioDir);

        var audioDestination = Path.Combine(destinationAudioDir, $"{stem}.wav");
        if (protectExisting && File.Exists(audioDestination) || string.Equals(
                Path.GetFullPath(sourceAudioPath),
                Path.GetFullPath(audioDestination),
                StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(audioDestination);
        }

        PublishSpeechOptimizedAudio(sourceAudioPath, audioDestination, cancellationToken, overwrite: !protectExisting);
        return Task.FromResult(audioDestination);
    }

    public Task<PublishedArtifactSet> PublishAsync(
        string finalAudioPath,
        string markdownPath,
        string jsonPath,
        string destinationAudioDir,
        string destinationTranscriptDir,
        string stem,
        CancellationToken cancellationToken = default,
        bool protectExisting = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(destinationTranscriptDir);
        var sidecarTranscriptDir = ArtifactPathBuilder.BuildTranscriptSidecarRoot(destinationTranscriptDir);
        Directory.CreateDirectory(sidecarTranscriptDir);

        var markdownDestination = Path.Combine(destinationTranscriptDir, $"{stem}{Path.GetExtension(markdownPath)}");
        var jsonDestination = Path.Combine(sidecarTranscriptDir, $"{stem}{Path.GetExtension(jsonPath)}");
        var readyDestination = Path.Combine(sidecarTranscriptDir, $"{stem}.ready");
        if (protectExisting && (File.Exists(markdownDestination) || File.Exists(jsonDestination) || File.Exists(readyDestination)))
            throw new IOException("Existing transcript artifacts must be reviewed before automatic recovery.");

        var audioDestination = PublishAudioAsync(finalAudioPath, destinationAudioDir, stem, cancellationToken, protectExisting)
            .GetAwaiter()
            .GetResult();

        // A ready marker is the reader-visible completion contract. Remove any
        // prior marker before changing a current run's artifacts, then create
        // it only after every replacement has promoted successfully.
        if (!protectExisting)
        {
            PreservePriorSummary(markdownDestination, markdownPath, jsonDestination, jsonPath);
            PreservePriorSegmentAttributionOverrides(jsonDestination, jsonPath);
            DeleteIfPresent(readyDestination);
        }
        PublishFile(markdownPath, markdownDestination, cancellationToken, overwrite: !protectExisting);
        PublishFile(jsonPath, jsonDestination, cancellationToken, overwrite: !protectExisting);

        if (!File.Exists(audioDestination) || !File.Exists(markdownDestination) || !File.Exists(jsonDestination))
        {
            throw new IOException("Not all required artifacts were published successfully.");
        }

        WriteReadyMarker(readyDestination, cancellationToken, overwrite: !protectExisting);

        return Task.FromResult(new PublishedArtifactSet(
            audioDestination,
            markdownDestination,
            jsonDestination,
            readyDestination));
    }

    /// <summary>
    /// Replaces only transcript sidecars for a meeting that already published
    /// audio, JSON, Markdown, and its ready marker. The marker remains stable:
    /// enrichment never creates a second completion signal. If either sidecar
    /// cannot promote, the prior readable pair is restored before the failure
    /// reaches the caller.
    /// </summary>
    public Task<PublishedArtifactSet> PublishEnrichmentAsync(
        string markdownPath,
        string jsonPath,
        string destinationAudioDir,
        string destinationTranscriptDir,
        string stem,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var audioDestination = Path.Combine(destinationAudioDir, $"{stem}.wav");
        var markdownDestination = Path.Combine(destinationTranscriptDir, $"{stem}{Path.GetExtension(markdownPath)}");
        var sidecarTranscriptDir = ArtifactPathBuilder.BuildTranscriptSidecarRoot(destinationTranscriptDir);
        var jsonDestination = Path.Combine(sidecarTranscriptDir, $"{stem}{Path.GetExtension(jsonPath)}");
        var readyDestination = Path.Combine(sidecarTranscriptDir, $"{stem}.ready");
        if (!File.Exists(audioDestination) || !File.Exists(markdownDestination) ||
            !File.Exists(jsonDestination) || !File.Exists(readyDestination))
        {
            throw new InvalidOperationException(
                "Enrichment requires the current published audio, transcript sidecars, and ready marker.");
        }

        PreservePriorSummary(markdownDestination, markdownPath, jsonDestination, jsonPath);
        PreservePriorSegmentAttributionOverrides(jsonDestination, jsonPath);
        PublishSidecarsWithRollback(
            markdownPath,
            markdownDestination,
            jsonPath,
            jsonDestination,
            cancellationToken);
        return Task.FromResult(new PublishedArtifactSet(
            audioDestination,
            markdownDestination,
            jsonDestination,
            readyDestination));
    }

    // Summary generation is retired. Carry existing content through transcript
    // replacement as opaque historical data, without contacting a provider.
    private static void PreservePriorSummary(string oldMarkdownPath, string newMarkdownPath, string oldJsonPath, string newJsonPath)
    {
        if (File.Exists(oldJsonPath))
        {
            var oldJson = JsonNode.Parse(File.ReadAllText(oldJsonPath)) as JsonObject
                ?? throw new InvalidDataException("Existing transcript JSON cannot be preserved.");
            var newJson = JsonNode.Parse(File.ReadAllText(newJsonPath)) as JsonObject
                ?? throw new InvalidDataException("Replacement transcript JSON cannot be preserved.");
            var summary = oldJson["summary"] ?? oldJson["Summary"];
            if (summary is not null)
            {
                newJson["summary"] = summary.DeepClone();
                var status = oldJson["summarizationStatus"] ?? oldJson["SummarizationStatus"];
                if (status is not null) newJson["summarizationStatus"] = status.DeepClone();
                File.WriteAllText(newJsonPath, newJson.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
        }

        if (!File.Exists(oldMarkdownPath)) return;
        var oldMarkdown = File.ReadAllText(oldMarkdownPath);
        var start = oldMarkdown.IndexOf("## Summary", StringComparison.Ordinal);
        if (start < 0) return;
        var end = oldMarkdown.IndexOf("## Transcript", start, StringComparison.Ordinal);
        if (end < 0) throw new InvalidDataException("Existing summary boundary cannot be preserved.");
        var newMarkdown = File.ReadAllText(newMarkdownPath);
        var newTranscript = newMarkdown.IndexOf("## Transcript", StringComparison.Ordinal);
        if (newTranscript < 0) throw new InvalidDataException("Replacement transcript boundary cannot be found.");
        var newSummary = newMarkdown.IndexOf("## Summary", StringComparison.Ordinal);
        var prefixEnd = newSummary >= 0 && newSummary < newTranscript ? newSummary : newTranscript;
        File.WriteAllText(newMarkdownPath, newMarkdown[..prefixEnd] + oldMarkdown[start..end] + newMarkdown[newTranscript..]);
    }

    private static void PublishFile(string sourcePath, string destinationPath, CancellationToken cancellationToken, bool overwrite = true)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(sourcePath, tempPath, overwrite: false);
            File.Move(tempPath, destinationPath, overwrite);
        }
        finally
        {
            DeleteIfPresent(tempPath);
        }
    }

    private static void PreservePriorSegmentAttributionOverrides(string existingJsonPath, string nextJsonPath)
    {
        if (!File.Exists(existingJsonPath) || !File.Exists(nextJsonPath))
        {
            return;
        }

        try
        {
            var existing = JsonNode.Parse(File.ReadAllText(existingJsonPath)) as JsonObject;
            var next = JsonNode.Parse(File.ReadAllText(nextJsonPath)) as JsonObject;
            if (existing is null || next is null)
            {
                throw new InvalidDataException("Transcript JSON is not an object.");
            }

            var prior = new JsonArray();
            foreach (var source in new[] { existing["priorSegmentAttributionOverrides"], existing["speakerAttributionOverrides"] })
            {
                if (source is not JsonArray records)
                {
                    continue;
                }

                foreach (var record in records.OfType<JsonObject>())
                {
                    var id = record["id"]?.GetValue<string>() ?? record["Id"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(id) && prior.OfType<JsonObject>().Any(item =>
                            string.Equals(item["id"]?.GetValue<string>() ?? item["Id"]?.GetValue<string>(), id, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    prior.Add(record.DeepClone());
                }
            }

            if (prior.Count > 0)
            {
                next["priorSegmentAttributionOverrides"] = prior;
            }
            var priorSplits = new JsonArray();
            foreach (var source in new[] { existing["priorTranscriptSplits"], existing["manualTranscriptSplits"] })
            {
                if (source is not JsonArray records) continue;
                foreach (var record in records.OfType<JsonObject>())
                {
                    var id = record["id"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(id) && priorSplits.OfType<JsonObject>().Any(item => item["id"]?.GetValue<string>() == id)) continue;
                    priorSplits.Add(record.DeepClone());
                }
            }
            if (priorSplits.Count > 0) next["priorTranscriptSplits"] = priorSplits;
            var priorSelections = new JsonArray();
            foreach (var source in new[] { existing["priorSpeakerSelectionCorrections"], existing["speakerSelectionCorrections"] })
            {
                if (source is not JsonArray records) continue;
                foreach (var record in records.OfType<JsonObject>())
                {
                    var id = record["id"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(id) && priorSelections.OfType<JsonObject>().Any(item => item["id"]?.GetValue<string>() == id)) continue;
                    priorSelections.Add(record.DeepClone());
                }
            }
            if (priorSelections.Count > 0) next["priorSpeakerSelectionCorrections"] = priorSelections;
            if (prior.Count > 0 || priorSplits.Count > 0 || priorSelections.Count > 0)
                File.WriteAllText(nextJsonPath, next.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new InvalidDataException("Existing transcript corrections could not be preserved before publishing.", exception);
        }
    }

    private static void PublishSidecarsWithRollback(
        string markdownSource,
        string markdownDestination,
        string jsonSource,
        string jsonDestination,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(markdownSource) || !File.Exists(jsonSource))
        {
            throw new FileNotFoundException("Enrichment staging artifacts were unavailable.");
        }

        var transactionId = Guid.NewGuid().ToString("N");
        var nextMarkdownPath = $"{markdownDestination}.{transactionId}.next";
        var nextJsonPath = $"{jsonDestination}.{transactionId}.next";
        var previousMarkdownPath = $"{markdownDestination}.{transactionId}.previous";
        var previousJsonPath = $"{jsonDestination}.{transactionId}.previous";
        try
        {
            File.Copy(markdownSource, nextMarkdownPath, overwrite: true);
            File.Copy(jsonSource, nextJsonPath, overwrite: true);
            File.Copy(markdownDestination, previousMarkdownPath, overwrite: true);
            File.Copy(jsonDestination, previousJsonPath, overwrite: true);

            File.Move(nextMarkdownPath, markdownDestination, overwrite: true);
            File.Move(nextJsonPath, jsonDestination, overwrite: true);
        }
        catch
        {
            RestoreIfPresent(previousMarkdownPath, markdownDestination);
            RestoreIfPresent(previousJsonPath, jsonDestination);
            throw;
        }
        finally
        {
            DeleteIfPresent(nextMarkdownPath);
            DeleteIfPresent(nextJsonPath);
            DeleteIfPresent(previousMarkdownPath);
            DeleteIfPresent(previousJsonPath);
        }
    }

    private static void RestoreIfPresent(string sourcePath, string destinationPath)
    {
        if (File.Exists(sourcePath))
        {
            File.Copy(sourcePath, destinationPath, overwrite: true);
        }
    }

    private static void DeleteIfPresent(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void WriteReadyMarker(string readyDestination, CancellationToken cancellationToken, bool overwrite = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var temporaryMarker = $"{readyDestination}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryMarker, "ready");
            File.Move(temporaryMarker, readyDestination, overwrite);
        }
        finally
        {
            DeleteIfPresent(temporaryMarker);
        }
    }

    private void PublishSpeechOptimizedAudio(string sourcePath, string destinationPath, CancellationToken cancellationToken, bool overwrite)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            _publishedAudioPreparer.PrepareAsync(sourcePath, tempPath, cancellationToken)
                .GetAwaiter()
                .GetResult();

            using (var reader = new WaveFileReader(tempPath))
            {
                if (reader.WaveFormat.Encoding != WaveFormatEncoding.Pcm ||
                    reader.WaveFormat.SampleRate != TranscriptionAudioPreparer.WhisperSampleRate ||
                    reader.WaveFormat.Channels != TranscriptionAudioPreparer.WhisperChannelCount ||
                    reader.WaveFormat.BitsPerSample != TranscriptionAudioPreparer.WhisperBitsPerSample)
                {
                    throw new IOException("Published audio did not match the expected speech-optimized WAV format.");
                }
            }

            File.Move(tempPath, destinationPath, overwrite);
        }
        finally
        {
            DeleteIfPresent(tempPath);
        }
    }
}
