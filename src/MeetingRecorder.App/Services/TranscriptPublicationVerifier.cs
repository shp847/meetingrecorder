using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.App.Services;

internal static class TranscriptPublicationVerifier
{
    public static bool IsVerified(MeetingSessionManifest manifest, string audioRoot, string transcriptRoot)
    {
        try
        {
            if (manifest.State != SessionState.Published || manifest.TranscriptionStatus.State != StageExecutionState.Succeeded ||
                manifest.PublishStatus.State != StageExecutionState.Succeeded || manifest.ImportedSourceAudio is not null) return false;
            var title = string.IsNullOrWhiteSpace(manifest.DetectedTitle) ? manifest.SessionId : manifest.DetectedTitle;
            var stem = new ArtifactPathBuilder().BuildFileStem(manifest.Platform, manifest.StartedAtUtc, title);
            var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcriptRoot);
            var audio = Path.Combine(audioRoot, stem + ".wav");
            var markdown = Path.Combine(transcriptRoot, stem + ".md");
            var json = Path.Combine(sidecars, stem + ".json");
            var marker = Path.Combine(sidecars, stem + ".ready");
            if (!File.Exists(audio) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(audio) || new FileInfo(audio).Length == 0)
                return false;
            return MeetingPublishedTranscriptInspector.Inspect(markdown, json, marker) == MeetingRecommendationAvailability.Available;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
