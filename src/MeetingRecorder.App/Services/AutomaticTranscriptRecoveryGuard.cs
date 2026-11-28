using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.App.Services;

internal static class AutomaticTranscriptRecoveryGuard
{
    public static IReadOnlyList<string> GetProtectedInputs(
        MeetingOutputRecord meeting, MeetingSessionManifest? manifest, string audioRoot, string transcriptRoot, string workRoot)
    {
        if (string.IsNullOrWhiteSpace(meeting.Stem) || Path.GetFileName(meeting.Stem) != meeting.Stem)
            throw new InvalidOperationException("The meeting output name is invalid.");
        if (manifest is not null && (manifest.State != SessionState.Failed ||
            manifest.TranscriptionStatus.State != StageExecutionState.Failed || manifest.ImportedSourceAudio is not null))
            throw new InvalidOperationException("The prior transcription failure needs review before automatic recovery.");
        if (manifest is not null)
        {
            var title = string.IsNullOrWhiteSpace(manifest.DetectedTitle) ? manifest.SessionId : manifest.DetectedTitle;
            var expectedStem = new ArtifactPathBuilder().BuildFileStem(manifest.Platform, manifest.StartedAtUtc, title);
            if (!string.Equals(meeting.Stem, expectedStem, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The meeting output name changed and needs review.");
        }
        if (!string.IsNullOrWhiteSpace(meeting.MarkdownPath) || !string.IsNullOrWhiteSpace(meeting.JsonPath) ||
            !string.IsNullOrWhiteSpace(meeting.ReadyMarkerPath))
            throw new InvalidOperationException("Existing transcript artifacts need review before automatic recovery.");

        var sidecarRoot = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcriptRoot);
        var targets = new[] { Path.Combine(transcriptRoot, meeting.Stem + ".md"),
            Path.Combine(sidecarRoot, meeting.Stem + ".json"), Path.Combine(sidecarRoot, meeting.Stem + ".ready") };
        if (targets.Any(path => File.Exists(path) || Directory.Exists(path)))
            throw new InvalidOperationException("Existing transcript artifacts need review before automatic recovery.");

        var sourcePaths = MeetingRecoverySourceInspector.GetProcessorSourcePaths(meeting.AudioPath, manifest);
        var paths = sourcePaths.Concat(new[] { meeting.AudioPath, meeting.ManifestPath })
            .Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => Path.GetFullPath(path!))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var roots = new[] { audioRoot, transcriptRoot, workRoot }.Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .ToArray();
        if (paths.Length == 0 || paths.Any(path => !roots.Any(root => path.StartsWith(root, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("Recovery inputs are outside the configured meeting folders.");
        if (MeetingRecoverySourceInspector.Inspect(meeting.AudioPath, manifest) != MeetingRecommendationAvailability.Available)
            throw new InvalidOperationException("Source audio is not ready for automatic recovery.");
        return paths;
    }
}
