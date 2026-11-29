using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.App.Services;

internal static class AutomaticTranscriptRecoveryGuard
{
    public static async Task<bool> HasUsablePriorTranscriptAsync(MeetingOutputRecord meeting,
        MeetingSessionManifest? manifest, CancellationToken cancellationToken)
    {
        if (manifest?.TranscriptionStatus.State != StageExecutionState.Succeeded ||
            string.IsNullOrWhiteSpace(meeting.ManifestPath) || string.IsNullOrWhiteSpace(manifest.MergedAudioPath))
            return false;
        var sessionRoot = Path.GetDirectoryName(meeting.ManifestPath);
        var effectiveAudio = new CloudRecoveryCopyCache().ResolveInputs(manifest).MergedAudioPath;
        if (string.IsNullOrWhiteSpace(effectiveAudio) ||
            !MeetingRecoverySourceInspector.InputsWithinRoots([effectiveAudio], [sessionRoot, CloudRecoveryCopyCache.GetDefaultRoot()]) ||
            MeetingRecoverySourceInspector.InspectPaths([effectiveAudio]) != MeetingRecommendationAvailability.Available)
            return false;
        var path = Path.Combine(sessionRoot!, "processing", "transcription.snapshot.json");
        return await PriorStagedTranscript.FindAsync(sessionRoot!, meeting.Stem, manifest.SessionId, effectiveAudio, cancellationToken) is not null ||
            await SessionProcessor.TryLoadRecoverySnapshotAsync(path, manifest.SessionId, effectiveAudio, cancellationToken, sessionRoot) is not null;
    }

    public static IReadOnlyList<string> GetProtectedInputs(
        MeetingOutputRecord meeting, MeetingSessionManifest? manifest, string audioRoot, string transcriptRoot, string workRoot)
    {
        if (string.IsNullOrWhiteSpace(meeting.Stem) || Path.GetFileName(meeting.Stem) != meeting.Stem)
            throw new InvalidOperationException("The meeting output name is invalid.");
        if (manifest is not null && (manifest.State != SessionState.Failed ||
            manifest.TranscriptionStatus.State is not (StageExecutionState.Failed or StageExecutionState.Succeeded) || manifest.ImportedSourceAudio is not null))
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

        var sessionRoot = string.IsNullOrWhiteSpace(meeting.ManifestPath) ? null : Path.GetDirectoryName(meeting.ManifestPath);
        var availability = MeetingRecoverySourceInspector.Inspect(meeting.AudioPath, manifest, sessionRoot);
        var partialPlan = availability == MeetingRecommendationAvailability.Partial && manifest is not null && sessionRoot is not null
            ? PartialAudioRecoveryPlanner.Scan(manifest, sessionRoot) : null;
        var sourcePaths = partialPlan is { HasPartialAudio: true }
            ? partialPlan.Spans.Select(span => (string?)span.Path).ToArray()
            : MeetingRecoverySourceInspector.GetProcessorSourcePaths(meeting.AudioPath, manifest);
        if (partialPlan is not null && (Directory.Exists(Path.Combine(audioRoot, meeting.Stem + " recovered portions")) ||
            !string.IsNullOrWhiteSpace(meeting.AudioPath)))
            throw new InvalidOperationException("Existing audio needs to be preserved before partial recovery can publish.");
        if (manifest is not null && (manifest.RawChunkPaths.Count > 0 || manifest.MicrophoneCaptureSegments.Count > 0) &&
            partialPlan is null && sourcePaths.Length == 1 && string.Equals(sourcePaths[0], manifest.MergedAudioPath, StringComparison.OrdinalIgnoreCase) &&
            !MeetingRecoverySourceInspector.InputsWithinRoots(sourcePaths, [Path.GetDirectoryName(meeting.ManifestPath), CloudRecoveryCopyCache.GetDefaultRoot()]))
            throw new InvalidOperationException("The saved merged audio is outside this meeting's work folder.");
        var priorSnapshot = manifest?.TranscriptionStatus.State == StageExecutionState.Succeeded && !string.IsNullOrWhiteSpace(meeting.ManifestPath)
            ? Path.Combine(Path.GetDirectoryName(meeting.ManifestPath)!, "processing", "transcription.snapshot.json") : null;
        if (priorSnapshot is not null && File.Exists(priorSnapshot) &&
            ((File.GetAttributes(priorSnapshot) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0 ||
             !MeetingRecoverySourceInspector.HasNoReparseAncestors(priorSnapshot, sessionRoot!)))
            priorSnapshot = null;
        var stageRoot = sessionRoot is null ? null : Path.Combine(sessionRoot, "processing");
        var stagedMarkdown = stageRoot is null ? null : Path.Combine(stageRoot, meeting.Stem + ".md");
        var stagedJson = stageRoot is null ? null : Path.Combine(stageRoot, meeting.Stem + ".json");
        var hasPriorStage = manifest?.TranscriptionStatus.State == StageExecutionState.Succeeded &&
            File.Exists(stagedMarkdown) && File.Exists(stagedJson) &&
            MeetingRecoverySourceInspector.HasNoReparseAncestors(stagedMarkdown!, sessionRoot!) &&
            MeetingRecoverySourceInspector.HasNoReparseAncestors(stagedJson!, sessionRoot!) &&
            (File.GetAttributes(stagedMarkdown!) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) == 0 &&
            (File.GetAttributes(stagedJson!) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) == 0;
        var paths = sourcePaths.Concat(new[] { meeting.AudioPath, meeting.ManifestPath, File.Exists(priorSnapshot) ? priorSnapshot : null,
                hasPriorStage ? stagedMarkdown : null, hasPriorStage ? stagedJson : null })
            .Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => Path.GetFullPath(path!))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!MeetingRecoverySourceInspector.InputsWithinRoots(paths, [audioRoot, transcriptRoot, workRoot, CloudRecoveryCopyCache.GetDefaultRoot()]))
            throw new InvalidOperationException("Recovery inputs are outside the configured meeting folders.");
        if (paths.Any(path => (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0))
            throw new InvalidOperationException("Recovery inputs are not available locally.");
        if (availability is not (MeetingRecommendationAvailability.Available or MeetingRecommendationAvailability.Partial))
            throw new InvalidOperationException("Source audio is not ready for automatic recovery.");
        return paths;
    }
}
