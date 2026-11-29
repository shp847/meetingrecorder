using MeetingRecorder.Core.Domain;
using System.Security.Cryptography;
using System.Text;

namespace MeetingRecorder.Core.Services;

public enum MeetingCleanupAction
{
    Archive = 0,
    Merge = 1,
    Split = 2,
    Rename = 3,
    RegenerateTranscript = 4,
    GenerateSpeakerLabels = 5,
    RepairSpeakerLabels = 6,
    GenerateSummary = 7,
}

public enum MeetingCleanupConfidence
{
    High = 0,
    Medium = 1,
    Low = 2,
}

public sealed record MeetingCleanupRecommendation(
    string Fingerprint,
    MeetingCleanupAction Action,
    MeetingCleanupConfidence Confidence,
    string Title,
    string Description,
    string PrimaryStem,
    IReadOnlyList<string> RelatedStems,
    bool CanApplyAutomatically,
    string? SuggestedTitle,
    TimeSpan? SuggestedSplitPoint,
    string ReasonCode = "");

internal sealed record MeetingInspectionRecord(
    MeetingOutputRecord Meeting,
    MeetingSessionManifest? Manifest,
    string? SuggestedTitle,
    string? SuggestedTitleSource,
    bool IsDiarizationReady = false,
    bool IsTeamsPlaybackMergeReady = false,
    bool CanGenerateSummary = false,
    bool HasReadableStructuredTranscript = false,
    bool HasPublishedSummary = false);

internal static class MeetingCleanupRecommendationEngine
{
    private static readonly TimeSpan MaximumMergeGap = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaximumMergeOverlap = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaximumStrongContinuityMergeGap = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan MaximumExtendedContinuityMergeGap = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaximumExtendedContinuitySegmentDuration = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan MaximumGoogleMeetFragmentMergeGap = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaximumGoogleMeetFragmentShortDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaximumShortGenericTeamsDuration = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan TeamsPlaybackAbsentBeforeMerge = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaximumShortSplitSegmentDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MinimumSplitEligibleDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MinimumSparseTranscriptReviewDuration = TimeSpan.FromMinutes(10);
    private const double SparseTranscriptCharactersPerMinuteThreshold = 80d;

    public static IReadOnlyList<MeetingCleanupRecommendation> Analyze(IReadOnlyList<MeetingInspectionRecord> inspections)
    {
        if (inspections.Count == 0)
        {
            return Array.Empty<MeetingCleanupRecommendation>();
        }

        var recommendations = new List<MeetingCleanupRecommendation>();
        var blockedStems = inspections.Where(item => item.Meeting.IsPartialRecovery || item.Meeting.RecoveredTranscriptWithoutAudio ||
                item.Manifest?.PartialAudioRecovery is not null)
            .Select(item => item.Meeting.Stem).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byStem = inspections.ToDictionary(item => item.Meeting.Stem, StringComparer.OrdinalIgnoreCase);

        foreach (var inspection in inspections)
        {
            if (blockedStems.Contains(inspection.Meeting.Stem)) continue;
            var archiveRecommendation = TryBuildArchiveRecommendation(inspection);
            if (archiveRecommendation is null)
            {
                continue;
            }

            recommendations.Add(archiveRecommendation);
            blockedStems.Add(inspection.Meeting.Stem);
        }

        foreach (var duplicateRecommendation in BuildDuplicateRecommendations(inspections, blockedStems))
        {
            recommendations.Add(duplicateRecommendation);
            blockedStems.Add(duplicateRecommendation.PrimaryStem);
        }

        foreach (var mergeRecommendation in BuildMergeRecommendations(inspections, blockedStems))
        {
            recommendations.Add(mergeRecommendation);
            foreach (var stem in mergeRecommendation.RelatedStems)
            {
                blockedStems.Add(stem);
            }
        }

        foreach (var inspection in inspections)
        {
            if (blockedStems.Contains(inspection.Meeting.Stem))
            {
                continue;
            }

            if (TryBuildRenameRecommendation(inspection) is { } renameRecommendation)
            {
                recommendations.Add(renameRecommendation);
            }

            if (TryBuildRegenerateRecommendation(inspection) is { } regenerateRecommendation)
            {
                recommendations.Add(regenerateRecommendation);
            }

            if (TryBuildGenerateSpeakerLabelsRecommendation(inspection) is { } generateSpeakerLabelsRecommendation)
            {
                recommendations.Add(generateSpeakerLabelsRecommendation);
            }

            if (TryBuildRepairSpeakerLabelsRecommendation(inspection) is { } repairSpeakerLabelsRecommendation)
            {
                recommendations.Add(repairSpeakerLabelsRecommendation);
            }

            if (TryBuildSplitRecommendation(inspection) is { } splitRecommendation)
            {
                recommendations.Add(splitRecommendation);
            }
        }

        return recommendations
            .OrderBy(recommendation => GetPriority(recommendation.Action))
            .ThenBy(recommendation => recommendation.Confidence)
            .ThenBy(recommendation => ResolveStartedAtUtc(recommendation, byStem))
            .ToArray();
    }

    private static MeetingCleanupRecommendation? TryBuildArchiveRecommendation(MeetingInspectionRecord inspection)
    {
        if (IsEditorGeneratedFalseMeeting(inspection.Meeting))
        {
            return BuildRecommendation(
                inspection.Meeting.Stem,
                MeetingCleanupAction.Archive,
                MeetingCleanupConfidence.High,
                "Archive obvious editor-generated false meeting",
                "This meeting appears to have been created from an editor window title instead of a real meeting.",
                [inspection.Meeting.Stem],
                canApplyAutomatically: true,
                suggestedTitle: null,
                suggestedSplitPoint: null,
                reasonCode: "archive-editor-false-meeting");
        }

        if (IsShortGenericTeamsFalseStart(inspection.Meeting))
        {
            return BuildRecommendation(
                inspection.Meeting.Stem,
                MeetingCleanupAction.Archive,
                MeetingCleanupConfidence.High,
                "Archive short generic Teams false start",
                "This looks like a brief generic Teams shell false start rather than a real meeting.",
                [inspection.Meeting.Stem],
                canApplyAutomatically: true,
                suggestedTitle: null,
                suggestedSplitPoint: null,
                reasonCode: "archive-short-generic-teams");
        }

        if (IsTinyOrEmptyAudioArtifact(inspection.Meeting))
        {
            return BuildRecommendation(
                inspection.Meeting.Stem,
                MeetingCleanupAction.Archive,
                MeetingCleanupConfidence.High,
                "Archive tiny or empty meeting artifact",
                "This meeting has an empty or header-only audio artifact and is unlikely to be useful.",
                [inspection.Meeting.Stem],
                canApplyAutomatically: true,
                suggestedTitle: null,
                suggestedSplitPoint: null,
                reasonCode: "archive-tiny-audio");
        }

        if (IsTranscriptOnlyOrphan(inspection.Meeting))
        {
            return BuildRecommendation(
                inspection.Meeting.Stem,
                MeetingCleanupAction.Archive,
                MeetingCleanupConfidence.High,
                "Archive orphan transcript-only meeting",
                "This meeting has transcript artifacts but no usable audio or manifest context.",
                [inspection.Meeting.Stem],
                canApplyAutomatically: true,
                suggestedTitle: null,
                suggestedSplitPoint: null,
                reasonCode: "archive-orphan-transcript");
        }

        return null;
    }

    private static IReadOnlyList<MeetingCleanupRecommendation> BuildDuplicateRecommendations(
        IReadOnlyList<MeetingInspectionRecord> inspections,
        IReadOnlySet<string> blockedStems)
    {
        var recommendations = new List<MeetingCleanupRecommendation>();

        foreach (var sameStartGroup in inspections
                     .Where(inspection =>
                         !blockedStems.Contains(inspection.Meeting.Stem) &&
                         inspection.Meeting.StartedAtUtc != DateTimeOffset.MinValue &&
                         inspection.Meeting.Platform != MeetingPlatform.Unknown)
                     .GroupBy(inspection => new
                     {
                         inspection.Meeting.Platform,
                         inspection.Meeting.StartedAtUtc,
                     }))
        {
            var candidates = sameStartGroup.ToArray();
            if (candidates.Length < 2)
            {
                continue;
            }

            var hashGroups = candidates
                .Select(candidate => new
                {
                    Candidate = candidate,
                    AudioHash = ComputeAudioIdentity(candidate.Meeting.AudioPath),
                })
                .Where(item => !string.IsNullOrWhiteSpace(item.AudioHash))
                .GroupBy(item => item.AudioHash!, StringComparer.OrdinalIgnoreCase);

            foreach (var hashGroup in hashGroups)
            {
                var duplicateCandidates = hashGroup.Select(item => item.Candidate).ToArray();
                if (duplicateCandidates.Length < 2)
                {
                    continue;
                }

                var canonical = duplicateCandidates
                    .OrderByDescending(GetDuplicateCanonicalScore)
                    .ThenBy(candidate => candidate.Meeting.Stem, StringComparer.OrdinalIgnoreCase)
                    .First();

                foreach (var duplicate in duplicateCandidates)
                {
                    if (ReferenceEquals(duplicate, canonical))
                    {
                        continue;
                    }

                    recommendations.Add(BuildRecommendation(
                        duplicate.Meeting.Stem,
                        MeetingCleanupAction.Archive,
                        MeetingCleanupConfidence.High,
                        "Archive duplicate published meeting",
                        $"This meeting duplicates '{canonical.Meeting.Title}' at the same start time and can be archived safely.",
                        [duplicate.Meeting.Stem, canonical.Meeting.Stem],
                        canApplyAutomatically: true,
                        suggestedTitle: null,
                        suggestedSplitPoint: null,
                        reasonCode: "archive-duplicate-publish"));
                }
            }
        }

        return recommendations;
    }

    private static IReadOnlyList<MeetingCleanupRecommendation> BuildMergeRecommendations(
        IReadOnlyList<MeetingInspectionRecord> inspections,
        IReadOnlySet<string> blockedStems)
    {
        var recommendations = new List<MeetingCleanupRecommendation>();
        var reservedPlaybackStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        recommendations.AddRange(BuildTeamsPlaybackMergeRecommendations(inspections, blockedStems, reservedPlaybackStems));
        recommendations.AddRange(BuildHistoricalTeamsTitleMergeRecommendations(inspections, blockedStems, reservedPlaybackStems));
        recommendations.AddRange(BuildHistoricalGoogleMeetFragmentMergeRecommendations(inspections, blockedStems, reservedPlaybackStems));
        var ordered = inspections
            .Where(inspection =>
                !blockedStems.Contains(inspection.Meeting.Stem) &&
                !reservedPlaybackStems.Contains(inspection.Meeting.Stem))
            .OrderBy(inspection => inspection.Meeting.StartedAtUtc)
            .ToArray();

        for (var index = 1; index < ordered.Length; index++)
        {
            var previous = ordered[index - 1];
            var current = ordered[index];
            if (!TryGetMergeConfidence(previous, current, out var confidence))
            {
                continue;
            }

            recommendations.Add(BuildRecommendation(
                previous.Meeting.Stem,
                MeetingCleanupAction.Merge,
                confidence,
                "Merge likely split meeting pair",
                $"These meetings look like the same call split into two publishes: '{previous.Meeting.Title}' and '{current.Meeting.Title}'.",
                [previous.Meeting.Stem, current.Meeting.Stem],
                canApplyAutomatically: confidence == MeetingCleanupConfidence.High,
                suggestedTitle: ChoosePreferredTitle(previous.Meeting.Title, current.Meeting.Title),
                suggestedSplitPoint: null,
                reasonCode: confidence == MeetingCleanupConfidence.High
                    ? "continuity-repair-v2-split-pair"
                    : "merge-split-pair"));
        }

        return recommendations;
    }

    private static IReadOnlyList<MeetingCleanupRecommendation> BuildTeamsPlaybackMergeRecommendations(
        IReadOnlyList<MeetingInspectionRecord> inspections,
        IReadOnlySet<string> blockedStems,
        ISet<string> reservedStems)
    {
        var recommendations = new List<MeetingCleanupRecommendation>();
        foreach (var group in inspections
                     .Where(inspection =>
                         !blockedStems.Contains(inspection.Meeting.Stem) &&
                         inspection.Meeting.Platform == MeetingPlatform.Teams &&
                         inspection.Manifest?.TeamsRecordingPlayback is not null)
                     .GroupBy(inspection => inspection.Manifest!.TeamsRecordingPlayback!.GroupKey, StringComparer.OrdinalIgnoreCase))
        {
            var members = group
                .OrderBy(inspection => inspection.Meeting.StartedAtUtc)
                .ThenBy(inspection => inspection.Meeting.Stem, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (members.Length < 2)
            {
                continue;
            }

            foreach (var member in members)
            {
                reservedStems.Add(member.Meeting.Stem);
            }

            var lastObservedAtUtc = members.Max(member => member.Manifest!.TeamsRecordingPlayback!.LastObservedAtUtc);
            if (members.Any(member => !member.IsTeamsPlaybackMergeReady) ||
                DateTimeOffset.UtcNow - lastObservedAtUtc < TeamsPlaybackAbsentBeforeMerge ||
                !CanMergePlaybackGroup(members))
            {
                continue;
            }

            var preferredTitle = ChoosePreferredTitle(members.Select(member => member.Meeting.Title));
            recommendations.Add(BuildRecommendation(
                members[0].Meeting.Stem,
                MeetingCleanupAction.Merge,
                MeetingCleanupConfidence.High,
                "Merge Teams recording playback fragments",
                $"Teams recording playback was detected for {members.Length} fragments. The player has been absent for at least two minutes, so they are ready to merge without pause padding.",
                members.Select(member => member.Meeting.Stem).ToArray(),
                canApplyAutomatically: true,
                preferredTitle,
                suggestedSplitPoint: null,
                reasonCode: "continuity-repair-v2-teams-playback"));
        }

        return recommendations;
    }

    private static IReadOnlyList<MeetingCleanupRecommendation> BuildHistoricalTeamsTitleMergeRecommendations(
        IReadOnlyList<MeetingInspectionRecord> inspections,
        IReadOnlySet<string> blockedStems,
        ISet<string> reservedStems)
    {
        var recommendations = new List<MeetingCleanupRecommendation>();
        foreach (var group in inspections
                     .Where(inspection =>
                         !blockedStems.Contains(inspection.Meeting.Stem) &&
                         !reservedStems.Contains(inspection.Meeting.Stem) &&
                         inspection.Meeting.Platform == MeetingPlatform.Teams &&
                         inspection.Manifest?.TeamsRecordingPlayback is null &&
                         !IsGenericTitle(MeetingPlatform.Teams, inspection.Meeting.Title))
                     .GroupBy(inspection => new
                     {
                         LocalDate = inspection.Meeting.StartedAtUtc.LocalDateTime.Date,
                         Title = MeetingTitleNormalizer.NormalizeForComparison(inspection.Meeting.Title),
                     }))
        {
            var members = group
                .OrderBy(inspection => inspection.Meeting.StartedAtUtc)
                .ThenBy(inspection => inspection.Meeting.Stem, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (members.Length < 2 || string.IsNullOrWhiteSpace(group.Key.Title))
            {
                continue;
            }

            foreach (var chain in SplitContinuousTitleChains(members))
            {
                if (chain.Count < 2 || !CanMergePlaybackGroup(chain))
                {
                    continue;
                }
                foreach (var member in chain)
                {
                    reservedStems.Add(member.Meeting.Stem);
                }
                var preferredTitle = ChoosePreferredTitle(chain.Select(member => member.Meeting.Title));
                recommendations.Add(BuildRecommendation(
                    chain[0].Meeting.Stem,
                    MeetingCleanupAction.Merge,
                    MeetingCleanupConfidence.High,
                    "Merge historical Teams continuity fragments",
                    $"{chain.Count} same-day Teams fragments share a non-generic title and are separated by no more than five minutes.",
                    chain.Select(member => member.Meeting.Stem).ToArray(),
                    canApplyAutomatically: true,
                    preferredTitle,
                    suggestedSplitPoint: null,
                    reasonCode: "continuity-repair-v2-historical-title"));
            }
        }

        return recommendations;
    }

    private static IReadOnlyList<MeetingCleanupRecommendation> BuildHistoricalGoogleMeetFragmentMergeRecommendations(
        IReadOnlyList<MeetingInspectionRecord> inspections,
        IReadOnlySet<string> blockedStems,
        ISet<string> reservedStems)
    {
        var recommendations = new List<MeetingCleanupRecommendation>();
        foreach (var group in inspections
                     .Where(inspection =>
                         !blockedStems.Contains(inspection.Meeting.Stem) &&
                         !reservedStems.Contains(inspection.Meeting.Stem) &&
                         inspection.Meeting.Platform == MeetingPlatform.GoogleMeet &&
                         !IsGenericTitle(MeetingPlatform.GoogleMeet, inspection.Meeting.Title))
                     .GroupBy(inspection => new
                     {
                         LocalDate = inspection.Meeting.StartedAtUtc.LocalDateTime.Date,
                         Title = MeetingTitleNormalizer.NormalizeForComparison(inspection.Meeting.Title),
                     }))
        {
            if (string.IsNullOrWhiteSpace(group.Key.Title))
            {
                continue;
            }

            var chain = new List<MeetingInspectionRecord>();
            foreach (var member in group
                         .OrderBy(inspection => inspection.Meeting.StartedAtUtc)
                         .ThenBy(inspection => inspection.Meeting.Stem, StringComparer.OrdinalIgnoreCase))
            {
                if (chain.Count > 0 && !AreGoogleMeetFragmentsContinuous(chain[^1], member))
                {
                    AddGoogleMeetFragmentMergeRecommendation(chain, recommendations, reservedStems);
                    chain.Clear();
                }

                chain.Add(member);
            }

            AddGoogleMeetFragmentMergeRecommendation(chain, recommendations, reservedStems);
        }

        return recommendations;
    }

    private static void AddGoogleMeetFragmentMergeRecommendation(
        IReadOnlyList<MeetingInspectionRecord> members,
        ICollection<MeetingCleanupRecommendation> recommendations,
        ISet<string> reservedStems)
    {
        if (members.Count < 2 ||
            !members.Any(member => member.Meeting.Duration is { } duration && duration <= MaximumGoogleMeetFragmentShortDuration) ||
            !CanMergePlaybackGroup(members))
        {
            return;
        }

        foreach (var member in members)
        {
            reservedStems.Add(member.Meeting.Stem);
        }

        var preferredTitle = ChoosePreferredTitle(members.Select(member => member.Meeting.Title));
        recommendations.Add(BuildRecommendation(
            members[0].Meeting.Stem,
            MeetingCleanupAction.Merge,
            MeetingCleanupConfidence.High,
            "Merge Google Meet continuity fragments",
            $"{members.Count} same-day fragments share a named Google Meet title and are separated by no more than five minutes. Merge them without adding pause padding.",
            members.Select(member => member.Meeting.Stem).ToArray(),
            canApplyAutomatically: true,
            preferredTitle,
            suggestedSplitPoint: null,
            reasonCode: "continuity-repair-v2-google-meet-title"));
    }

    private static bool AreGoogleMeetFragmentsContinuous(
        MeetingInspectionRecord previous,
        MeetingInspectionRecord current)
    {
        if (previous.Meeting.Duration is not { } previousDuration)
        {
            return false;
        }

        var gap = current.Meeting.StartedAtUtc - (previous.Meeting.StartedAtUtc + previousDuration);
        return gap >= -MaximumMergeOverlap && gap <= MaximumGoogleMeetFragmentMergeGap;
    }

    private static IReadOnlyList<IReadOnlyList<MeetingInspectionRecord>> SplitContinuousTitleChains(
        IReadOnlyList<MeetingInspectionRecord> members)
    {
        var chains = new List<IReadOnlyList<MeetingInspectionRecord>>();
        var chain = new List<MeetingInspectionRecord>();
        foreach (var member in members)
        {
            if (chain.Count > 0 && !AreGoogleMeetFragmentsContinuous(chain[^1], member))
            {
                chains.Add(chain.ToArray());
                chain.Clear();
            }
            chain.Add(member);
        }
        if (chain.Count > 0) chains.Add(chain.ToArray());
        return chains;
    }

    private static bool CanMergePlaybackGroup(IReadOnlyList<MeetingInspectionRecord> members)
    {
        return members.All(member =>
            !IsProcessingPending(member.Meeting) &&
            !string.IsNullOrWhiteSpace(member.Meeting.AudioPath) &&
            !string.IsNullOrWhiteSpace(member.Meeting.MarkdownPath) &&
            File.Exists(member.Meeting.AudioPath) &&
            File.Exists(member.Meeting.MarkdownPath));
    }

    private static MeetingCleanupRecommendation? TryBuildRenameRecommendation(MeetingInspectionRecord inspection)
    {
        if (string.IsNullOrWhiteSpace(inspection.SuggestedTitle))
        {
            return null;
        }

        return BuildRecommendation(
            inspection.Meeting.Stem,
            MeetingCleanupAction.Rename,
            MeetingCleanupConfidence.Medium,
            "Rename generic meeting title",
            $"A stronger title suggestion is available for '{inspection.Meeting.Title}'.",
            [inspection.Meeting.Stem],
            canApplyAutomatically: false,
            suggestedTitle: inspection.SuggestedTitle.Trim(),
            suggestedSplitPoint: null,
            reasonCode: "rename-generic-title");
    }

    private static MeetingCleanupRecommendation? TryBuildRegenerateRecommendation(MeetingInspectionRecord inspection)
    {
        if (inspection.Manifest?.State == SessionState.Failed &&
            inspection.Manifest.TranscriptionStatus.State is not (StageExecutionState.Failed or StageExecutionState.Succeeded))
        {
            return null;
        }

        var recoverySource = inspection.Meeting.RecoverySource == MeetingRecommendationAvailability.Unknown
            ? MeetingRecoverySourceInspector.Inspect(inspection.Meeting.AudioPath, inspection.Manifest)
            : inspection.Meeting.RecoverySource;
        if (recoverySource is not (MeetingRecommendationAvailability.Available or MeetingRecommendationAvailability.Partial or MeetingRecommendationAvailability.Invalid or MeetingRecommendationAvailability.TooLarge))
        {
            return null;
        }

        if (IsProcessingPending(inspection.Meeting))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(inspection.Meeting.MarkdownPath) &&
            string.IsNullOrWhiteSpace(inspection.Meeting.JsonPath))
        {
            return BuildRecommendation(
                inspection.Meeting.Stem,
                MeetingCleanupAction.RegenerateTranscript,
                MeetingCleanupConfidence.High,
                "Re-generate missing transcript",
                recoverySource == MeetingRecommendationAvailability.Invalid
                    ? "A source audio file is damaged or is not a readable WAV file. Review the original audio."
                    : recoverySource == MeetingRecommendationAvailability.TooLarge
                        ? "The combined source audio is too large for automatic WAV processing. Review the original audio."
                        : $"Audio exists for '{inspection.Meeting.Title}', but transcript artifacts are missing.",
                [inspection.Meeting.Stem],
                canApplyAutomatically: recoverySource is MeetingRecommendationAvailability.Available or MeetingRecommendationAvailability.Partial,
                suggestedTitle: null,
                suggestedSplitPoint: null,
                reasonCode: "regenerate-missing-transcript");
        }

        if (IsSparsePublishedTranscript(inspection.Meeting))
        {
            return BuildRecommendation(
                inspection.Meeting.Stem,
                MeetingCleanupAction.RegenerateTranscript,
                MeetingCleanupConfidence.Medium,
                "Review sparse transcript",
                $"'{inspection.Meeting.Title}' has a much shorter transcript than expected for its recording duration.",
                [inspection.Meeting.Stem],
                canApplyAutomatically: false,
                suggestedTitle: null,
                suggestedSplitPoint: null,
                reasonCode: "regenerate-sparse-transcript");
        }

        return null;
    }

    private static bool IsSparsePublishedTranscript(MeetingOutputRecord meeting)
    {
        if (meeting.Duration is not { } duration ||
            duration < MinimumSparseTranscriptReviewDuration ||
            IsProcessingPending(meeting) ||
            !MeetingTranscriptDocumentReader.TryReadStructuredSegments(meeting.JsonPath, meeting.MarkdownPath, out var segments) ||
            segments.Count == 0)
        {
            return false;
        }

        var textCharacters = segments.Sum(segment => string.IsNullOrWhiteSpace(segment.Text) ? 0 : segment.Text.Length);
        var charactersPerMinute = textCharacters / Math.Max(1d, duration.TotalMinutes);
        return charactersPerMinute < SparseTranscriptCharactersPerMinuteThreshold;
    }

    private static MeetingCleanupRecommendation? TryBuildSplitRecommendation(MeetingInspectionRecord inspection)
    {
        if (inspection.Manifest is null ||
            inspection.Meeting.Duration is not { } duration ||
            duration < MinimumSplitEligibleDuration ||
            string.IsNullOrWhiteSpace(inspection.Meeting.AudioPath))
        {
            return null;
        }

        var splitPoint = TrySuggestSplitPoint(inspection.Manifest, inspection.Meeting.StartedAtUtc, duration);
        if (splitPoint is null)
        {
            return null;
        }

        return BuildRecommendation(
            inspection.Meeting.Stem,
            MeetingCleanupAction.Split,
            MeetingCleanupConfidence.Medium,
            "Split combined meeting",
            "This meeting looks like two back-to-back calls combined into one published recording.",
            [inspection.Meeting.Stem],
            canApplyAutomatically: false,
            suggestedTitle: null,
            suggestedSplitPoint: splitPoint,
            reasonCode: "split-combined-meeting");
    }

    private static MeetingCleanupRecommendation? TryBuildGenerateSpeakerLabelsRecommendation(MeetingInspectionRecord inspection)
    {
        if (!inspection.IsDiarizationReady ||
            inspection.Meeting.HasSpeakerLabels ||
            IsProcessingPending(inspection.Meeting) ||
            string.IsNullOrWhiteSpace(inspection.Meeting.AudioPath) ||
            !File.Exists(inspection.Meeting.AudioPath) ||
            !HasTranscriptArtifacts(inspection.Meeting))
        {
            return null;
        }

        return BuildRecommendation(
            inspection.Meeting.Stem,
            MeetingCleanupAction.GenerateSpeakerLabels,
            MeetingCleanupConfidence.High,
            "Add missing speaker labels",
            $"Speaker labeling is ready for '{inspection.Meeting.Title}', but the published transcript does not contain speaker labels yet.",
            [inspection.Meeting.Stem],
            canApplyAutomatically: true,
            suggestedTitle: null,
            suggestedSplitPoint: null,
            reasonCode: "generate-speaker-labels");
    }

    private static MeetingCleanupRecommendation? TryBuildRepairSpeakerLabelsRecommendation(MeetingInspectionRecord inspection)
    {
        if (!inspection.IsDiarizationReady ||
            !inspection.Meeting.HasSpeakerLabels ||
            !inspection.Meeting.HasSuspiciousSpeakerLabels ||
            IsProcessingPending(inspection.Meeting) ||
            string.IsNullOrWhiteSpace(inspection.Meeting.AudioPath) ||
            !File.Exists(inspection.Meeting.AudioPath) ||
            !HasTranscriptArtifacts(inspection.Meeting))
        {
            return null;
        }

        return BuildRecommendation(
            inspection.Meeting.Stem,
            MeetingCleanupAction.RepairSpeakerLabels,
            MeetingCleanupConfidence.High,
            "Repair suspicious speaker labels",
            $"'{inspection.Meeting.Title}' has an unusually fragmented speaker-label distribution, so speaker labeling can be re-run from the existing transcript.",
            [inspection.Meeting.Stem],
            canApplyAutomatically: true,
            suggestedTitle: null,
            suggestedSplitPoint: null,
            reasonCode: "repair-speaker-labels");
    }

    private static TimeSpan? TrySuggestSplitPoint(
        MeetingSessionManifest manifest,
        DateTimeOffset startedAtUtc,
        TimeSpan duration)
    {
        var distinctSignals = manifest.DetectionEvidence
            .Where(signal => string.Equals(signal.Source, "window-title", StringComparison.OrdinalIgnoreCase))
            .Select(signal => new
            {
                signal.CapturedAtUtc,
                Title = ExtractComparableSignalTitle(signal.Value),
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.Title) && !IsGenericTitle(manifest.Platform, item.Title))
            .ToArray();
        if (distinctSignals.Length < 4)
        {
            return null;
        }

        var firstClusterTitle = distinctSignals[0].Title;
        var firstClusterLastUtc = distinctSignals
            .Where(item => string.Equals(item.Title, firstClusterTitle, StringComparison.OrdinalIgnoreCase))
            .Max(item => item.CapturedAtUtc);
        var secondCluster = distinctSignals
            .Where(item => !string.Equals(item.Title, firstClusterTitle, StringComparison.OrdinalIgnoreCase))
            .GroupBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Min(item => item.CapturedAtUtc))
            .FirstOrDefault();
        if (secondCluster is null || secondCluster.Count() < 2)
        {
            return null;
        }

        var secondClusterFirstUtc = secondCluster.Min(item => item.CapturedAtUtc);
        if (secondClusterFirstUtc <= firstClusterLastUtc)
        {
            return null;
        }

        var midpointUtc = firstClusterLastUtc + TimeSpan.FromTicks((secondClusterFirstUtc - firstClusterLastUtc).Ticks / 2);
        var splitPoint = midpointUtc - startedAtUtc;
        return splitPoint <= TimeSpan.FromSeconds(1) || splitPoint >= duration - TimeSpan.FromSeconds(1)
            ? null
            : splitPoint;
    }

    private static bool TryGetMergeConfidence(
        MeetingInspectionRecord previousInspection,
        MeetingInspectionRecord currentInspection,
        out MeetingCleanupConfidence confidence)
    {
        confidence = MeetingCleanupConfidence.Low;
        var previous = previousInspection.Meeting;
        var current = currentInspection.Meeting;
        if (previous.Platform == MeetingPlatform.Unknown ||
            previous.Platform != current.Platform ||
            previous.Duration is not { } previousDuration ||
            current.Duration is not { } currentDuration ||
            string.IsNullOrWhiteSpace(previous.AudioPath) ||
            string.IsNullOrWhiteSpace(current.AudioPath) ||
            string.IsNullOrWhiteSpace(previous.MarkdownPath) ||
            string.IsNullOrWhiteSpace(current.MarkdownPath) ||
            !File.Exists(previous.AudioPath) ||
            !File.Exists(current.AudioPath))
        {
            return false;
        }

        var previousComparable = MeetingTitleNormalizer.NormalizeForComparison(previous.Title);
        var currentComparable = MeetingTitleNormalizer.NormalizeForComparison(current.Title);
        if (string.IsNullOrWhiteSpace(previousComparable) ||
            !string.Equals(previousComparable, currentComparable, StringComparison.Ordinal))
        {
            return false;
        }

        var previousEnd = previous.StartedAtUtc + previousDuration;
        var gap = current.StartedAtUtc - previousEnd;
        if (gap < -MaximumMergeOverlap)
        {
            return false;
        }

        var effectiveGap = gap < TimeSpan.Zero ? TimeSpan.Zero : gap;
        var hasExtendedManifestContinuity =
            previous.Platform == MeetingPlatform.Teams &&
            effectiveGap <= MaximumExtendedContinuityMergeGap &&
            (previousDuration <= MaximumExtendedContinuitySegmentDuration ||
             currentDuration <= MaximumExtendedContinuitySegmentDuration) &&
            HasMatchingManifestContinuityEvidence(previousInspection, currentInspection);
        if (effectiveGap > MaximumMergeGap && !hasExtendedManifestContinuity)
        {
            return false;
        }

        var titlesDiffer = !string.Equals(previous.Title.Trim(), current.Title.Trim(), StringComparison.OrdinalIgnoreCase);
        var hasShortSegment = previousDuration <= MaximumShortSplitSegmentDuration || currentDuration <= MaximumShortSplitSegmentDuration;
        var hasStrongManifestContinuity = HasStrongManifestContinuityEvidence(previousInspection, currentInspection, effectiveGap);
        confidence = titlesDiffer || hasShortSegment || hasStrongManifestContinuity || hasExtendedManifestContinuity
            ? MeetingCleanupConfidence.High
            : MeetingCleanupConfidence.Medium;
        return true;
    }

    private static bool HasStrongManifestContinuityEvidence(
        MeetingInspectionRecord previousInspection,
        MeetingInspectionRecord currentInspection,
        TimeSpan gap)
    {
        if (gap > MaximumStrongContinuityMergeGap ||
            previousInspection.Manifest is null ||
            currentInspection.Manifest is null)
        {
            return false;
        }

        return HasMatchingManifestContinuityEvidence(previousInspection, currentInspection);
    }

    private static MeetingCleanupRecommendation? TryBuildGenerateSummaryRecommendation(MeetingInspectionRecord inspection)
    {
        if (!inspection.CanGenerateSummary ||
            !inspection.HasReadableStructuredTranscript ||
            inspection.HasPublishedSummary ||
            IsProcessingPending(inspection.Meeting) ||
            inspection.Manifest?.SummarizationStatus.State is StageExecutionState.Queued or StageExecutionState.Running)
        {
            return null;
        }

        var failedPreviously = inspection.Manifest?.SummarizationStatus.State == StageExecutionState.Failed;
        return BuildRecommendation(
            inspection.Meeting.Stem,
            MeetingCleanupAction.GenerateSummary,
            MeetingCleanupConfidence.High,
            failedPreviously ? "Retry failed AI summary" : "Generate missing AI summary",
            failedPreviously
                ? $"'{inspection.Meeting.Title}' has a failed AI summary and can be retried from its published transcript."
                : $"'{inspection.Meeting.Title}' has a readable published transcript but no AI summary yet.",
            [inspection.Meeting.Stem],
            canApplyAutomatically: true,
            suggestedTitle: null,
            suggestedSplitPoint: null,
            reasonCode: failedPreviously ? "retry-failed-ai-summary" : "generate-missing-ai-summary");
    }

    private static bool HasMatchingManifestContinuityEvidence(
        MeetingInspectionRecord previousInspection,
        MeetingInspectionRecord currentInspection)
    {
        if (previousInspection.Manifest is null ||
            currentInspection.Manifest is null)
        {
            return false;
        }

        var previousDetectedTitle = NormalizeSpecificManifestTitle(previousInspection.Manifest);
        var currentDetectedTitle = NormalizeSpecificManifestTitle(currentInspection.Manifest);
        if (string.IsNullOrWhiteSpace(previousDetectedTitle) ||
            !string.Equals(previousDetectedTitle, currentDetectedTitle, StringComparison.Ordinal))
        {
            return false;
        }

        var previousWindowTitle = TryGetSpecificComparableWindowTitle(previousInspection.Manifest);
        var currentWindowTitle = TryGetSpecificComparableWindowTitle(currentInspection.Manifest);
        return !string.IsNullOrWhiteSpace(previousWindowTitle) &&
               string.Equals(previousWindowTitle, currentWindowTitle, StringComparison.Ordinal);
    }

    private static string? NormalizeSpecificManifestTitle(MeetingSessionManifest manifest)
    {
        var comparableTitle = MeetingTitleNormalizer.NormalizeForComparison(manifest.DetectedTitle);
        return string.IsNullOrWhiteSpace(comparableTitle) || IsGenericTitle(manifest.Platform, comparableTitle)
            ? null
            : comparableTitle;
    }

    private static string? TryGetSpecificComparableWindowTitle(MeetingSessionManifest manifest)
    {
        foreach (var candidate in manifest.DetectionEvidence
                     .Where(signal => string.Equals(signal.Source, "window-title", StringComparison.OrdinalIgnoreCase))
                     .Select(signal => ExtractComparableSignalTitle(signal.Value))
                     .Append(ExtractComparableSignalTitle(manifest.DetectedAudioSource?.WindowTitle ?? string.Empty)))
        {
            var comparableTitle = MeetingTitleNormalizer.NormalizeForComparison(candidate);
            if (!string.IsNullOrWhiteSpace(comparableTitle) &&
                !IsGenericTitle(manifest.Platform, comparableTitle))
            {
                return comparableTitle;
            }
        }

        return null;
    }

    private static string BuildFingerprint(
        MeetingCleanupAction action,
        string primaryStem,
        IReadOnlyList<string> relatedStems,
        string reasonCode,
        string? suggestedTitle,
        TimeSpan? suggestedSplitPoint)
    {
        var builder = new StringBuilder();
        builder.Append(action);
        builder.Append('|');
        builder.Append(primaryStem);
        builder.Append('|');
        builder.Append(reasonCode);
        builder.Append('|');
        builder.Append(string.Join(",", relatedStems.OrderBy(item => item, StringComparer.OrdinalIgnoreCase)));
        builder.Append('|');
        builder.Append(suggestedTitle?.Trim() ?? string.Empty);
        builder.Append('|');
        builder.Append(suggestedSplitPoint?.ToString() ?? string.Empty);
        return builder.ToString();
    }

    private static MeetingCleanupRecommendation BuildRecommendation(
        string primaryStem,
        MeetingCleanupAction action,
        MeetingCleanupConfidence confidence,
        string title,
        string description,
        IReadOnlyList<string> relatedStems,
        bool canApplyAutomatically,
        string? suggestedTitle,
        TimeSpan? suggestedSplitPoint,
        string reasonCode)
    {
        return new MeetingCleanupRecommendation(
            BuildFingerprint(action, primaryStem, relatedStems, reasonCode, suggestedTitle, suggestedSplitPoint),
            action,
            confidence,
            title,
            description,
            primaryStem,
            relatedStems,
            canApplyAutomatically,
            suggestedTitle,
            suggestedSplitPoint,
            reasonCode);
    }

    private static int GetPriority(MeetingCleanupAction action)
    {
        return action switch
        {
            MeetingCleanupAction.Archive => 0,
            MeetingCleanupAction.Merge => 1,
            MeetingCleanupAction.Rename => 2,
            MeetingCleanupAction.RegenerateTranscript => 3,
            MeetingCleanupAction.GenerateSpeakerLabels => 4,
            MeetingCleanupAction.RepairSpeakerLabels => 4,
            MeetingCleanupAction.GenerateSummary => 5,
            MeetingCleanupAction.Split => 5,
            _ => 10,
        };
    }

    private static DateTimeOffset ResolveStartedAtUtc(
        MeetingCleanupRecommendation recommendation,
        IReadOnlyDictionary<string, MeetingInspectionRecord> byStem)
    {
        return byStem.TryGetValue(recommendation.PrimaryStem, out var inspection)
            ? inspection.Meeting.StartedAtUtc
            : DateTimeOffset.MaxValue;
    }

    private static int GetDuplicateCanonicalScore(MeetingInspectionRecord inspection)
    {
        var score = 0;
        if (!IsGenericTitle(inspection.Meeting.Platform, inspection.Meeting.Title))
        {
            score += 10;
        }

        if (!string.IsNullOrWhiteSpace(inspection.Meeting.AudioPath) && File.Exists(inspection.Meeting.AudioPath))
        {
            score += 8;
            score += (int)Math.Min(3, new FileInfo(inspection.Meeting.AudioPath).Length / 1024);
        }

        if (!string.IsNullOrWhiteSpace(inspection.Meeting.MarkdownPath))
        {
            score += 4;
        }

        if (!string.IsNullOrWhiteSpace(inspection.Meeting.JsonPath))
        {
            score += 2;
        }

        return score;
    }

    private static bool IsEditorGeneratedFalseMeeting(MeetingOutputRecord meeting)
    {
        return meeting.Stem.Contains("meeting-recorder-visual-studio-code", StringComparison.OrdinalIgnoreCase) ||
            meeting.Title.Contains("visual studio code", StringComparison.OrdinalIgnoreCase) ||
            meeting.Title.EndsWith(".md - Meeting Recorder - Visual Studio Code", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsShortGenericTeamsFalseStart(MeetingOutputRecord meeting)
    {
        return meeting.Platform == MeetingPlatform.Teams &&
            meeting.Duration is { } duration &&
            duration <= MaximumShortGenericTeamsDuration &&
            IsGenericTitle(meeting.Platform, meeting.Title);
    }

    private static bool HasTranscriptArtifacts(MeetingOutputRecord meeting)
    {
        return (!string.IsNullOrWhiteSpace(meeting.MarkdownPath) && File.Exists(meeting.MarkdownPath)) ||
               (!string.IsNullOrWhiteSpace(meeting.JsonPath) && File.Exists(meeting.JsonPath));
    }

    private static bool IsProcessingPending(MeetingOutputRecord meeting)
    {
        return meeting.ManifestState is SessionState.Queued or SessionState.Processing or SessionState.Finalizing;
    }

    private static bool IsTinyOrEmptyAudioArtifact(MeetingOutputRecord meeting)
    {
        if (string.IsNullOrWhiteSpace(meeting.AudioPath) || !File.Exists(meeting.AudioPath))
        {
            return false;
        }

        var fileLength = new FileInfo(meeting.AudioPath).Length;
        return fileLength <= 128 || meeting.Duration == TimeSpan.Zero;
    }

    private static bool IsTranscriptOnlyOrphan(MeetingOutputRecord meeting)
    {
        return string.IsNullOrWhiteSpace(meeting.AudioPath) &&
            (!string.IsNullOrWhiteSpace(meeting.MarkdownPath) || !string.IsNullOrWhiteSpace(meeting.JsonPath)) &&
            string.IsNullOrWhiteSpace(meeting.ManifestPath);
    }

    private static string? ComputeAudioIdentity(string? audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
        {
            return null;
        }

        if (CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(audioPath))
        {
            return null;
        }

        using var stream = File.OpenRead(audioPath);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    private static string ChoosePreferredTitle(string firstTitle, string secondTitle)
    {
        var firstPunctuationScore = CountHelpfulPunctuation(firstTitle);
        var secondPunctuationScore = CountHelpfulPunctuation(secondTitle);
        if (secondPunctuationScore != firstPunctuationScore)
        {
            return secondPunctuationScore > firstPunctuationScore ? secondTitle.Trim() : firstTitle.Trim();
        }

        return secondTitle.Length > firstTitle.Length ? secondTitle.Trim() : firstTitle.Trim();
    }

    private static string ChoosePreferredTitle(IEnumerable<string> titles)
    {
        var candidates = titles
            .Where(title => !string.IsNullOrWhiteSpace(title))
            .ToArray();
        return candidates.Length == 0
            ? "Teams recording playback"
            : candidates.Aggregate(ChoosePreferredTitle);
    }

    private static int CountHelpfulPunctuation(string title)
    {
        return title.Count(character => character is ',' or '&' or '/' or '(' or ')');
    }

    private static string ExtractComparableSignalTitle(string value)
    {
        var candidate = value.Trim();
        if (candidate.Contains("visual studio code", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        candidate = candidate
            .Replace("- Microsoft Teams", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("| Microsoft Teams", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim()
            .Trim('|', ' ');
        return candidate;
    }

    private static bool IsGenericTitle(MeetingPlatform platform, string? title)
    {
        var normalizedComparable = MeetingTitleNormalizer.NormalizeForComparison(title);
        if (normalizedComparable is "" or "meeting" or "detected meeting")
        {
            return true;
        }

        return platform switch
        {
            MeetingPlatform.Teams => normalizedComparable is "microsoft teams" or "teams" or "ms teams" or "sharing control bar" or "search" or "calls" or "chat",
            MeetingPlatform.GoogleMeet => normalizedComparable is "google meet" or "meet",
            MeetingPlatform.Manual => normalizedComparable.StartsWith("manual session ", StringComparison.Ordinal),
            _ => false,
        };
    }
}
