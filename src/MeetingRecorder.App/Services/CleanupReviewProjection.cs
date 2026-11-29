using MeetingRecorder.Core.Services;

namespace MeetingRecorder.App.Services;

internal sealed record CleanupReviewState(string Label, bool NeedsAttention);

internal static class CleanupReviewProjection
{
    public static CleanupReviewState Resolve(MeetingCleanupRecommendation recommendation, CleanupWorkLedgerEntry? entry, bool isScheduled = true, bool hasActionableDecision = false)
    {
        if (entry?.State == CleanupWorkState.ManualReview)
            return new(hasActionableDecision ? "Decision needed" : "Earlier work unavailable", hasActionableDecision);
        if (entry?.State == CleanupWorkState.Failed)
            return new(hasActionableDecision ? "Decision needed" : "Earlier work unavailable", hasActionableDecision);
        if (entry?.State == CleanupWorkState.Processing)
            return new("In progress", false);
        if (entry?.State == CleanupWorkState.Queued)
            return new("Queued", false);
        if (recommendation.Confidence == MeetingCleanupConfidence.High && !recommendation.CanApplyAutomatically &&
            recommendation.Action is (MeetingCleanupAction.Archive or MeetingCleanupAction.Merge or MeetingCleanupAction.RegenerateTranscript or
                MeetingCleanupAction.GenerateSpeakerLabels or MeetingCleanupAction.RepairSpeakerLabels))
            return new(hasActionableDecision ? "Decision needed" : "Unavailable", hasActionableDecision);
        if (entry?.State == CleanupWorkState.Completed)
            return new("Completed; checking", false);
        return recommendation.CanApplyAutomatically && recommendation.Confidence == MeetingCleanupConfidence.High
            ? new(isScheduled ? "Automatic backlog" : "Automation paused", false)
            : new("Optional suggestion", false);
    }
}
