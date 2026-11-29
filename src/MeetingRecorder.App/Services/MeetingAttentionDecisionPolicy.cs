using MeetingRecorder.Core.Services;

namespace MeetingRecorder.App.Services;

internal static class MeetingAttentionDecisionPolicy
{
    // A setup action is useful only after the resolver has established that
    // source audio exists and the local model is the remaining blocker.
    public static bool NeedsTranscriptionSetup(MeetingPrimaryRecommendation recommendation) =>
        recommendation.HasPrimaryAction && recommendation.Kind == MeetingPrimaryRecommendationKind.Blocked &&
        recommendation.ActionTarget == MeetingRecommendationActionTarget.SettingsSetup;
}
