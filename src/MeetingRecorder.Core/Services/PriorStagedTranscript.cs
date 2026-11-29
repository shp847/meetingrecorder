using System.Text.Json.Nodes;
using MeetingRecorder.Core.Domain;
using NAudio.Wave;

namespace MeetingRecorder.Core.Services;

/// <summary>Finds prior work within one session, preserving its text and edit metadata.</summary>
internal static class PriorStagedTranscript
{
    internal sealed record Candidate(string MarkdownPath, string JsonPath, StageArtifactFingerprint Fingerprint);

    public static async Task<Candidate?> FindAsync(string sessionRoot, string stem, string sessionId, string? audioPath,
        CancellationToken cancellationToken, TimeSpan? expectedDuration = null, CloudRecoveryCopyCache? cloudCache = null)
    {
        var processing = Path.Combine(sessionRoot, "processing");
        var markdown = Path.Combine(processing, stem + ".md");
        var json = Path.Combine(processing, stem + ".json");
        markdown = cloudCache?.Resolve(sessionId, markdown) ?? markdown;
        json = cloudCache?.Resolve(sessionId, json) ?? json;
        var cacheRoot = cloudCache?.Root ?? CloudRecoveryCopyCache.GetDefaultRoot();
        bool Trusted(string path) => MeetingRecoverySourceInspector.InputsWithinRoots([path], [sessionRoot])
            ? MeetingRecoverySourceInspector.HasNoReparseAncestors(path, sessionRoot)
            : MeetingRecoverySourceInspector.InputsWithinRoots([path], [cacheRoot]) && MeetingRecoverySourceInspector.HasNoReparseAncestors(path, cacheRoot);
        try
        {
            if (!File.Exists(markdown) || !File.Exists(json) ||
                !Trusted(markdown) || !Trusted(json) ||
                CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(markdown) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(json)) return null;
            const long maximumTranscriptBytes = 64L * 1024 * 1024;
            if (new FileInfo(markdown).Length > maximumTranscriptBytes || new FileInfo(json).Length > maximumTranscriptBytes) return null;
            var fingerprint = string.IsNullOrWhiteSpace(audioPath)
                ? StageArtifactFingerprint.Capture(markdown, json)
                : StageArtifactFingerprint.Capture(markdown, json, audioPath);
            var document = JsonNode.Parse(await File.ReadAllTextAsync(json, cancellationToken).ConfigureAwait(false)) as JsonObject;
            var originalSession = (document?["SessionId"] ?? document?["sessionId"])?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(originalSession) && !string.Equals(originalSession, sessionId, StringComparison.Ordinal)) return null;
            if (!MeetingTranscriptDocumentReader.TryReadStructuredSegments(json, markdown, out var segments) || segments.Count == 0 ||
                !(await File.ReadAllTextAsync(markdown, cancellationToken).ConfigureAwait(false)).Contains("## Transcript", StringComparison.Ordinal)) return null;
            if (!string.IsNullOrWhiteSpace(audioPath))
            {
                using var audio = new AudioFileReader(audioPath);
                expectedDuration = audio.TotalTime;
            }
            if (segments.Any(segment => segment.Start < TimeSpan.Zero || segment.End < segment.Start ||
                expectedDuration is { } duration && segment.End > duration + TimeSpan.FromSeconds(2)) || !fingerprint.IsCurrent()) return null;
            return new Candidate(markdown, json, fingerprint);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException or FormatException)
        { return null; }
    }
}
