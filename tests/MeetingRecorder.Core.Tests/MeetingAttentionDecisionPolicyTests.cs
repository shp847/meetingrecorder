using MeetingRecorder.App.Services;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class MeetingAttentionDecisionPolicyTests
{
    [Fact]
    public void MissingOrDamagedAudioDoesNotDemandAUserDecision()
    {
        var blocked = Recommendation(MeetingRecommendationActionTarget.MeetingDetails);
        Assert.False(MeetingAttentionDecisionPolicy.NeedsTranscriptionSetup(blocked));
        Assert.False(MeetingAttentionDecisionPolicy.NeedsTranscriptionSetup(Recommendation(MeetingRecommendationActionTarget.CheckAgain)));
    }

    [Fact]
    public void AUsableSourceBlockedByMissingLocalModelOffersSetup()
    {
        Assert.True(MeetingAttentionDecisionPolicy.NeedsTranscriptionSetup(Recommendation(MeetingRecommendationActionTarget.SettingsSetup)));
        Assert.False(MeetingAttentionDecisionPolicy.NeedsTranscriptionSetup(Recommendation(MeetingRecommendationActionTarget.SettingsSetup) with { IsDismissed = true }));
    }

    private static MeetingPrimaryRecommendation Recommendation(MeetingRecommendationActionTarget target) => new(
        MeetingPrimaryRecommendationKind.Blocked, "label", "reason", MeetingRecommendationSeverity.High,
        target, true, null, "fingerprint", 1, 1, DateTimeOffset.UtcNow, false);
}
