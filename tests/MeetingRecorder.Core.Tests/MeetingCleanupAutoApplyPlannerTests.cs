using MeetingRecorder.App;
using MeetingRecorder.App.Services;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class MeetingCleanupAutoApplyPlannerTests : IDisposable
{
    [Fact]
    public void ReconsidersALinkedLegacyTranscriptFailureWithoutInventingItsHistory()
    {
        var ledger = new MeetingCleanupWorkLedgerService(Path.Combine(_root, "legacy-no-action.json"));
        var recommendation = CreateRecommendation("RegenerateTranscript|meeting|missing|meeting||",
            MeetingCleanupAction.RegenerateTranscript, MeetingCleanupConfidence.High, canApplyAutomatically: true);
        ledger.Record(recommendation.Fingerprint, CleanupWorkState.ManualReview, detail: "older failure");
        Assert.Single(MeetingCleanupAutoApplyPlanner.GetEligibleScheduledRecommendations([recommendation], ledger, _ => true));
        var entry = Assert.Single(ledger.GetEntries());
        Assert.Equal("older failure", entry.Detail);
        Assert.Equal(MeetingCleanupAction.RegenerateTranscript, entry.Action);
    }

    [Fact]
    public void ANewSafeRecoveryPolicyReconsidersAnOlderFailureOnlyOnce()
    {
        var ledger = new MeetingCleanupWorkLedgerService(Path.Combine(_root, "legacy-retry.json"));
        var recommendation = CreateRecommendation("retry", MeetingCleanupAction.RegenerateTranscript,
            MeetingCleanupConfidence.High, canApplyAutomatically: true);
        ledger.Record("retry", CleanupWorkState.ManualReview, detail: "earlier failure", action: MeetingCleanupAction.RegenerateTranscript);
        Assert.Single(MeetingCleanupAutoApplyPlanner.GetEligibleScheduledRecommendations([recommendation], ledger, _ => true));
        ledger.Record("retry", CleanupWorkState.Failed, detail: "new failure", action: MeetingCleanupAction.RegenerateTranscript);
        Assert.Empty(MeetingCleanupAutoApplyPlanner.GetEligibleScheduledRecommendations([recommendation], ledger, _ => true));
        Assert.Equal(1, Assert.Single(ledger.GetEntries()).RecoveryPolicyVersion);
    }

    [Fact]
    public void HistoricalFailuresWithoutAnActionRemainInHistoryAndDoNotDemandAttention()
    {
        var ledger = new MeetingCleanupWorkLedgerService(Path.Combine(_root, "no-attention-ledger.json"));
        ledger.Record("Merge|old|missing|old,other||", CleanupWorkState.Failed, detail: "A published audio file could not be found.");
        var status = MeetingCleanupAutoApplyPlanner.BuildSchedulerStatus([], ledger, _ => false, _ => false);

        Assert.Empty(status.AttentionItems);
        Assert.Equal(0, status.ReviewRequiredCount);
        Assert.Contains(status.LedgerEntries, entry => entry.State == CleanupWorkState.Failed && entry.Detail == "A published audio file could not be found.");
    }

    private readonly string _root;
    private readonly MeetingCleanupAutoApplyCacheService _cacheService;

    public MeetingCleanupAutoApplyPlannerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "MeetingRecorder.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _cacheService = new MeetingCleanupAutoApplyCacheService(
            Path.Combine(_root, "cache", "meeting-cleanup-auto-apply-v1.json"));
    }

    [Fact]
    public void GetEligibleRecommendations_Filters_To_Safe_Fixes_And_Suppresses_Cached_Failures()
    {
        var archive = CreateRecommendation(
            "archive-1",
            MeetingCleanupAction.Archive,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        var regenerate = CreateRecommendation(
            "retry-1",
            MeetingCleanupAction.RegenerateTranscript,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        var rename = CreateRecommendation(
            "rename-1",
            MeetingCleanupAction.Rename,
            MeetingCleanupConfidence.Medium,
            canApplyAutomatically: false);
        _cacheService.RecordFailure(regenerate.Fingerprint, DateTimeOffset.Parse("2026-07-15T12:00:00Z"), "Locked");

        var result = MeetingCleanupAutoApplyPlanner.GetEligibleRecommendations(
            new[] { archive, regenerate, rename },
            _cacheService);

        Assert.Single(result);
        Assert.Equal(archive.Fingerprint, result[0].Fingerprint);
    }

    [Fact]
    public void ShouldStartAutomaticApply_Requires_A_Current_Full_Refresh_With_Eligible_Recommendations()
    {
        Assert.False(MeetingCleanupAutoApplyPlanner.ShouldStartAutomaticApply(
            MeetingRefreshMode.Fast,
            isRefreshCurrent: true,
            isShutdownRequested: false,
            isMeetingActionInProgress: false,
            isAutoApplyInProgress: false,
            eligibleRecommendationCount: 1));
        Assert.False(MeetingCleanupAutoApplyPlanner.ShouldStartAutomaticApply(
            MeetingRefreshMode.Full,
            isRefreshCurrent: false,
            isShutdownRequested: false,
            isMeetingActionInProgress: false,
            isAutoApplyInProgress: false,
            eligibleRecommendationCount: 1));
        Assert.False(MeetingCleanupAutoApplyPlanner.ShouldStartAutomaticApply(
            MeetingRefreshMode.Full,
            isRefreshCurrent: true,
            isShutdownRequested: false,
            isMeetingActionInProgress: true,
            isAutoApplyInProgress: false,
            eligibleRecommendationCount: 1));
        Assert.False(MeetingCleanupAutoApplyPlanner.ShouldStartAutomaticApply(
            MeetingRefreshMode.Full,
            isRefreshCurrent: true,
            isShutdownRequested: false,
            isMeetingActionInProgress: false,
            isAutoApplyInProgress: true,
            eligibleRecommendationCount: 1));
        Assert.False(MeetingCleanupAutoApplyPlanner.ShouldStartAutomaticApply(
            MeetingRefreshMode.Full,
            isRefreshCurrent: true,
            isShutdownRequested: false,
            isMeetingActionInProgress: false,
            isAutoApplyInProgress: false,
            eligibleRecommendationCount: 0));
        Assert.True(MeetingCleanupAutoApplyPlanner.ShouldStartAutomaticApply(
            MeetingRefreshMode.Full,
            isRefreshCurrent: true,
            isShutdownRequested: false,
            isMeetingActionInProgress: false,
            isAutoApplyInProgress: false,
            eligibleRecommendationCount: 1));
    }

    [Fact]
    public void Manual_Safe_Fix_Selection_Bypasses_Automatic_Suppression()
    {
        var repair = CreateRecommendation(
            "repair-1",
            MeetingCleanupAction.RepairSpeakerLabels,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        _cacheService.RecordFailure(repair.Fingerprint, DateTimeOffset.Parse("2026-07-15T12:00:00Z"), "Locked");

        var automaticResult = MeetingCleanupAutoApplyPlanner.GetEligibleRecommendations([repair], _cacheService);
        var manualResult = MainWindowInteractionLogic.GetAutoApplicableMeetingCleanupRecommendations([repair]);

        Assert.Empty(automaticResult);
        Assert.Single(manualResult);
        Assert.Equal(repair.Fingerprint, manualResult[0].Fingerprint);
    }

    [Theory]
    [InlineData(MeetingCleanupAction.RegenerateTranscript, true)]
    [InlineData(MeetingCleanupAction.GenerateSpeakerLabels, true)]
    [InlineData(MeetingCleanupAction.RepairSpeakerLabels, true)]
    [InlineData(MeetingCleanupAction.Archive, false)]
    [InlineData(MeetingCleanupAction.Merge, false)]
    public void ShouldSuppressSuccessfulAutomaticApply_Only_For_Queue_Style_Actions(
        MeetingCleanupAction action,
        bool expected)
    {
        Assert.Equal(expected, MeetingCleanupAutoApplyPlanner.ShouldSuppressSuccessfulAutomaticApply(action));
    }

    [Fact]
    public void GetEligibleRecommendations_Suppresses_A_Previously_Queued_Success()
    {
        var generateLabels = CreateRecommendation(
            "speaker-labels-1",
            MeetingCleanupAction.GenerateSpeakerLabels,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        _cacheService.RecordQueuedSuccess(
            generateLabels.Fingerprint,
            DateTimeOffset.Parse("2026-07-16T04:15:00Z"));

        var automaticResult = MeetingCleanupAutoApplyPlanner.GetEligibleRecommendations(
            [generateLabels],
            _cacheService);
        var manualResult = MainWindowInteractionLogic.GetAutoApplicableMeetingCleanupRecommendations(
            [generateLabels]);

        Assert.Empty(automaticResult);
        Assert.Single(manualResult);
    }

    [Fact]
    public void BuildSchedulerStatus_Separates_Disabled_SpeakerLabels_From_Eligible_Cleanup()
    {
        var ledger = new MeetingCleanupWorkLedgerService(
            Path.Combine(_root, "cache", "meeting-cleanup-work-ledger-v1.json"));
        var archive = CreateRecommendation(
            "archive-1",
            MeetingCleanupAction.Archive,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        var speakerLabels = CreateRecommendation(
            "labels-1",
            MeetingCleanupAction.GenerateSpeakerLabels,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        var manualReview = CreateRecommendation(
            "archive-manual",
            MeetingCleanupAction.Archive,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        var summary = CreateRecommendation(
            "summary-1",
            MeetingCleanupAction.GenerateSummary,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: false);
        ledger.Record(manualReview.Fingerprint, CleanupWorkState.ManualReview, detail: "Needs confirmation");

        var status = MeetingCleanupAutoApplyPlanner.BuildSchedulerStatus(
            [archive, speakerLabels, manualReview, summary],
            ledger,
            recommendation => recommendation.Action == MeetingCleanupAction.Archive,
            recommendation => recommendation.Action == MeetingCleanupAction.GenerateSummary);

        Assert.Equal(3, status.SafeFixCount);
        Assert.Equal(1, status.EligibleNowCount);
        Assert.Equal(1, status.DisabledSpeakerLabelCount);
        Assert.Equal(0, status.BlockedSummaryCount);
        Assert.Equal(1, status.ManualReviewCount);
        Assert.Contains("speaker-label", status.PrimaryBlocker, StringComparison.Ordinal);
    }

    [Fact]
    public void AttentionSnapshot_PreservesHistory_AndRequiresAConcreteDecision()
    {
        var ledger = new MeetingCleanupWorkLedgerService(Path.Combine(_root, "attention-ledger.json"));
        var linked = CreateRecommendation("linked", MeetingCleanupAction.Merge, MeetingCleanupConfidence.High, false);
        ledger.Record("linked", CleanupWorkState.ManualReview, detail: "Needs review", action: linked.Action);
        ledger.Record("unlinked", CleanupWorkState.ManualReview, detail: "Unknown outcome", action: MeetingCleanupAction.Archive);
        ledger.Record("old-failure", CleanupWorkState.Failed, detail: "Unknown failure");
        ledger.Record("summary", CleanupWorkState.Failed, action: MeetingCleanupAction.GenerateSummary);
        Assert.True(ledger.AcknowledgeUnknown("unlinked"));

        var status = MeetingCleanupAutoApplyPlanner.BuildSchedulerStatus([linked], ledger, _ => false, _ => false);

        Assert.Equal(0, status.ReviewRequiredCount);
        Assert.Empty(status.AttentionItems);
        Assert.Contains(status.LedgerEntries, item => item.Fingerprint == "old-failure" && item.State == CleanupWorkState.Failed);
        var actionable = MeetingCleanupAutoApplyPlanner.BuildSchedulerStatus([linked], ledger, _ => false, _ => false,
            hasActionableDecision: (entry, recommendation) => entry?.Fingerprint == "linked" && recommendation is not null);
        Assert.Equal("linked", Assert.Single(actionable.AttentionItems).Fingerprint);
        var historical = new MeetingCleanupWorkLedgerService(Path.Combine(_root, "attention-ledger.json")).GetEntries().Single(item => item.Fingerprint == "unlinked");
        Assert.Equal(CleanupWorkState.AcknowledgedUnknown, historical.State);
        Assert.Equal("Unknown outcome", historical.Detail);
    }

    [Fact]
    public void BuildSchedulerStatus_Leaves_ManualReview_And_Failed_Work_Out_Of_Automatic_Eligibility()
    {
        var ledger = new MeetingCleanupWorkLedgerService(
            Path.Combine(_root, "cache", "meeting-cleanup-work-ledger-v1.json"));
        var manualReview = CreateRecommendation(
            "manual-review-1",
            MeetingCleanupAction.Archive,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        var failed = CreateRecommendation(
            "failed-1",
            MeetingCleanupAction.Archive,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        ledger.Record(manualReview.Fingerprint, CleanupWorkState.ManualReview, detail: "Needs confirmation");
        ledger.Record(failed.Fingerprint, CleanupWorkState.Failed, detail: "Worker failed");

        var status = MeetingCleanupAutoApplyPlanner.BuildSchedulerStatus(
            [manualReview, failed],
            ledger,
            _ => true,
            _ => false);

        Assert.Equal(0, status.EligibleNowCount);
        Assert.Equal(2, status.ManualReviewCount);
    }

    [Fact]
    public void BuildSchedulerStatus_Does_Not_Offer_Retry_For_Failed_Work_Without_Required_Recovery_Files()
    {
        var ledger = new MeetingCleanupWorkLedgerService(Path.Combine(_root, "retry-readiness.json"));
        var missingRecoveryFiles = CreateRecommendation("missing", MeetingCleanupAction.GenerateSpeakerLabels,
            MeetingCleanupConfidence.High, canApplyAutomatically: false);
        ledger.Record("missing", CleanupWorkState.Failed, action: MeetingCleanupAction.GenerateSpeakerLabels);

        var status = MeetingCleanupAutoApplyPlanner.BuildSchedulerStatus(
            [missingRecoveryFiles], ledger, recommendation => recommendation.CanApplyAutomatically, _ => false);

        Assert.Equal(0, status.EligibleNowCount);
        Assert.Equal(0, status.RetryableFailedCount);
        Assert.Equal(0, status.ReviewRequiredCount);
        Assert.Contains(status.LedgerEntries, entry => entry.Fingerprint == "missing" && entry.State == CleanupWorkState.Failed);
    }

    [Fact]
    public void BuildSchedulerStatus_Separates_ProviderBlocked_Deferred_And_Resolved_Work()
    {
        var ledger = new MeetingCleanupWorkLedgerService(
            Path.Combine(_root, "cache", "meeting-cleanup-work-ledger-v1.json"));
        var ready = CreateRecommendation(
            "ready-labels",
            MeetingCleanupAction.GenerateSpeakerLabels,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        var deferred = CreateRecommendation(
            "deferred-labels",
            MeetingCleanupAction.RepairSpeakerLabels,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        var providerBlocked = CreateRecommendation(
            "blocked-summary",
            MeetingCleanupAction.GenerateSummary,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        var resolved = CreateRecommendation(
            "resolved-labels",
            MeetingCleanupAction.GenerateSpeakerLabels,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        ledger.Record(resolved.Fingerprint, CleanupWorkState.Completed, action: resolved.Action);

        var status = MeetingCleanupAutoApplyPlanner.BuildSchedulerStatus(
            [ready, deferred, providerBlocked, resolved],
            ledger,
            recommendation => recommendation.Fingerprint == ready.Fingerprint,
            recommendation => recommendation.Fingerprint == providerBlocked.Fingerprint);

        Assert.Equal(1, status.EligibleNowCount);
        Assert.Equal(0, status.ProviderBlockedCount);
        Assert.Equal(1, status.DeferredCount);
        Assert.Equal(1, status.ResolvedCount);
    }

    [Fact]
    public void BuildSchedulerStatus_Includes_Active_Ledger_Work_When_The_Next_Scan_No_Longer_Returns_Its_Recommendation()
    {
        var ledger = new MeetingCleanupWorkLedgerService(
            Path.Combine(_root, "cache", "meeting-cleanup-work-ledger-v1.json"));
        var visibleRecommendation = CreateRecommendation(
            "visible-1",
            MeetingCleanupAction.Archive,
            MeetingCleanupConfidence.High,
            canApplyAutomatically: true);
        ledger.Record("queued-from-prior-scan", CleanupWorkState.Queued, manifestPath: "C:\\work\\queued.json");
        ledger.Record("processing-from-prior-scan", CleanupWorkState.Processing, manifestPath: "C:\\work\\processing.json");

        var status = MeetingCleanupAutoApplyPlanner.BuildSchedulerStatus(
            [visibleRecommendation],
            ledger,
            _ => true,
            _ => false);

        Assert.Equal(1, status.QueuedCount);
        Assert.Equal(1, status.ProcessingCount);
    }

    [Fact]
    public void BuildSchedulerStatus_Projects_All_Active_Queue_Manifests_And_Separates_Holds_From_Retryable_Failures()
    {
        var ledger = new MeetingCleanupWorkLedgerService(
            Path.Combine(_root, "cache", "meeting-cleanup-work-ledger-v1.json"));
        ledger.Record("active-one", CleanupWorkState.Queued, "C:\\work\\one.json", action: MeetingCleanupAction.GenerateSpeakerLabels);
        ledger.Record("active-two", CleanupWorkState.Queued, "C:\\work\\two.json", action: MeetingCleanupAction.RepairSpeakerLabels);
        ledger.Record("waiting", CleanupWorkState.Queued, "C:\\work\\three.json", action: MeetingCleanupAction.GenerateSpeakerLabels);
        ledger.Record("merge-hold", CleanupWorkState.ManualReview, action: MeetingCleanupAction.Merge);
        ledger.Record("failed-summary", CleanupWorkState.Failed, action: MeetingCleanupAction.GenerateSummary);

        var status = MeetingCleanupAutoApplyPlanner.BuildSchedulerStatus(
            [CreateRecommendation("merge-hold", MeetingCleanupAction.Merge, MeetingCleanupConfidence.High, false)],
            ledger,
            _ => false,
            _ => false,
            new HashSet<string>(["C:\\work\\one.json", "C:\\work\\two.json"], StringComparer.Ordinal));

        Assert.Equal(2, status.ProcessingCount);
        Assert.Equal(1, status.QueuedCount);
        Assert.Equal(1, status.ContainmentHeldCount);
        Assert.Equal(0, status.RetryableFailedCount);
        Assert.Equal(0, status.ResolvedCount);
        Assert.Equal(0, status.DeferredCount);
        Assert.Equal(0, status.ReviewRequiredCount);
        Assert.Contains(status.LedgerEntries, entry => entry.Fingerprint == "merge-hold" && entry.State == CleanupWorkState.ManualReview);
    }

    [Fact]
    public void GetNextAutomaticBatch_Keeps_At_Most_Five_Attempts_Per_Batch()
    {
        var recommendations = Enumerable.Range(1, 10)
            .Select(index => CreateRecommendation(
                $"labels-{index}",
                MeetingCleanupAction.GenerateSpeakerLabels,
                MeetingCleanupConfidence.High,
                canApplyAutomatically: true))
            .ToArray();
        var result = MeetingCleanupAutoApplyPlanner.GetNextAutomaticBatch(
            recommendations,
            _cacheService,
            automaticAttemptCount: 3);

        Assert.Equal(2, result.Count);
        Assert.Equal(["labels-1", "labels-2"], result.Select(item => item.Fingerprint));

        Assert.Empty(MeetingCleanupAutoApplyPlanner.GetNextAutomaticBatch(
            recommendations,
            _cacheService,
            automaticAttemptCount: 5));
    }

    [Fact]
    public void IsAutomaticBatchRefillDue_Requires_A_Previous_Batch_Cooldown_And_Idle_Queue()
    {
        var lastBatchStartedUtc = DateTimeOffset.Parse("2026-07-28T12:00:00Z");
        var afterCooldown = lastBatchStartedUtc + MeetingCleanupAutoApplyPlanner.AutomaticBatchCooldown;

        Assert.False(MeetingCleanupAutoApplyPlanner.IsAutomaticBatchRefillDue(
            automaticAttemptCount: 0,
            lastBatchStartedUtc,
            afterCooldown,
            isProcessingQueueIdle: true));
        Assert.False(MeetingCleanupAutoApplyPlanner.IsAutomaticBatchRefillDue(
            automaticAttemptCount: 5,
            lastBatchStartedUtc,
            afterCooldown.AddSeconds(-1),
            isProcessingQueueIdle: true));
        Assert.False(MeetingCleanupAutoApplyPlanner.IsAutomaticBatchRefillDue(
            automaticAttemptCount: 5,
            lastBatchStartedUtc,
            afterCooldown,
            isProcessingQueueIdle: false));
        Assert.True(MeetingCleanupAutoApplyPlanner.IsAutomaticBatchRefillDue(
            automaticAttemptCount: 1,
            lastBatchStartedUtc,
            afterCooldown,
            isProcessingQueueIdle: true));
        Assert.True(MeetingCleanupAutoApplyPlanner.IsAutomaticBatchRefillDue(
            automaticAttemptCount: MeetingCleanupAutoApplyPlanner.MaxAutomaticFixesPerBatch,
            lastBatchStartedUtc,
            afterCooldown,
            isProcessingQueueIdle: true));
    }

    [Fact]
    public async Task BatchRunner_Continues_After_A_Failure_And_Reports_Per_Item_Results()
    {
        var appliedFingerprints = new List<string>();
        var first = CreateRecommendation("archive-1", MeetingCleanupAction.Archive, MeetingCleanupConfidence.High, true);
        var second = CreateRecommendation("archive-2", MeetingCleanupAction.Archive, MeetingCleanupConfidence.High, true);
        var third = CreateRecommendation("archive-3", MeetingCleanupAction.Archive, MeetingCleanupConfidence.High, true);

        var result = await MeetingCleanupRecommendationBatchRunner.ExecuteAsync(
            new[] { first, second, third },
            (recommendation, _) =>
            {
                appliedFingerprints.Add(recommendation.Fingerprint);
                if (string.Equals(recommendation.Fingerprint, second.Fingerprint, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Simulated failure");
                }

                return Task.CompletedTask;
            },
            continueOnError: true,
            CancellationToken.None);

        Assert.Equal(new[] { first.Fingerprint, second.Fingerprint, third.Fingerprint }, appliedFingerprints);
        Assert.Equal(2, result.SucceededCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal("Simulated failure", Assert.Single(result.Items.Where(item => !item.Succeeded)).ErrorMessage);
    }

    [Fact]
    public async Task BatchRunner_Skips_A_Revoked_Item_Without_Reporting_A_False_Completion()
    {
        var first = CreateRecommendation("archive-1", MeetingCleanupAction.Archive, MeetingCleanupConfidence.High, true);
        var revoked = CreateRecommendation("archive-2", MeetingCleanupAction.Archive, MeetingCleanupConfidence.High, true);

        var result = await MeetingCleanupRecommendationBatchRunner.ExecuteAsync(
            [first, revoked],
            (recommendation, _) =>
            {
                if (string.Equals(recommendation.Fingerprint, revoked.Fingerprint, StringComparison.Ordinal))
                {
                    throw new AutomationDispatchSkippedException("The catalog changed before this item could run.");
                }

                return Task.CompletedTask;
            },
            continueOnError: true,
            CancellationToken.None);

        Assert.Equal(1, result.SucceededCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.True(Assert.Single(result.Items.Where(item => item.Skipped)).Skipped);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup for temp test data.
        }
    }

    private static MeetingCleanupRecommendation CreateRecommendation(
        string fingerprint,
        MeetingCleanupAction action,
        MeetingCleanupConfidence confidence,
        bool canApplyAutomatically)
    {
        return new MeetingCleanupRecommendation(
            fingerprint,
            action,
            confidence,
            "Safe fix",
            "Description",
            "meeting-1",
            new[] { "meeting-1" },
            canApplyAutomatically,
            SuggestedTitle: null,
            SuggestedSplitPoint: null);
    }
}
