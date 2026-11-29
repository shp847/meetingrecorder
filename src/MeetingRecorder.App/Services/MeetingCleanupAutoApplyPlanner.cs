using MeetingRecorder.App;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.App.Services;

internal sealed record CleanupSchedulerStatus(
    int SafeFixCount,
    int EligibleNowCount,
    int QueuedCount,
    int ProcessingCount,
    int DisabledSpeakerLabelCount,
    int BlockedSummaryCount,
    int DisabledCleanupCount,
    int ManualReviewCount,
    int ContainmentHeldCount = 0,
    int RetryableFailedCount = 0,
    int ResolvedCount = 0,
    int DeferredCount = 0,
    int ReviewRequiredCount = 0,
    int ProviderBlockedCount = 0)
{
    public IReadOnlyList<CleanupAttentionItem> AttentionItems { get; init; } = Array.Empty<CleanupAttentionItem>();
    public IReadOnlyList<CleanupWorkLedgerEntry> LedgerEntries { get; init; } = Array.Empty<CleanupWorkLedgerEntry>();
    public string PrimaryBlocker => DisabledSpeakerLabelCount > 0
        ? $"{DisabledSpeakerLabelCount} speaker-label fix(es) are disabled by the work plan."
        : DisabledCleanupCount > 0
                ? $"{DisabledCleanupCount} safe cleanup fix(es) are disabled by the work plan."
                : string.Empty;
}

internal sealed record CleanupAttentionItem(
    string Fingerprint,
    CleanupWorkLedgerEntry? Entry,
    MeetingCleanupRecommendation? Recommendation)
{
    public bool IsUnlinked => Recommendation is null;
}

internal static class MeetingCleanupAutoApplyPlanner
{
    public const int MaxAutomaticFixesPerBatch = 5;
    public static readonly TimeSpan AutomaticBatchCooldown = TimeSpan.FromMinutes(2);

    public static IReadOnlyList<MeetingCleanupRecommendation> GetEligibleRecommendations(
        IReadOnlyList<MeetingCleanupRecommendation> recommendations,
        MeetingCleanupAutoApplyCacheService cacheService,
        MeetingCleanupWorkLedgerService? ledger = null)
    {
        return MainWindowInteractionLogic
            .GetAutoApplicableMeetingCleanupRecommendations(recommendations)
            .Where(recommendation => ledger is null
                ? !cacheService.ShouldSkipAutomaticApply(recommendation.Fingerprint)
                : ledger.IsEligibleForAutomaticApply(recommendation.Fingerprint))
            .ToArray();
    }

    public static IReadOnlyList<MeetingCleanupRecommendation> GetEligibleScheduledRecommendations(
        IReadOnlyList<MeetingCleanupRecommendation> recommendations,
        MeetingCleanupWorkLedgerService ledger,
        Func<MeetingCleanupRecommendation, bool> isScheduled)
    {
        ArgumentNullException.ThrowIfNull(isScheduled);
        ledger.ReconsiderLegacyTranscriptRecovery(recommendations.Where(isScheduled));
        return recommendations
            .Where(recommendation => recommendation.Action != MeetingCleanupAction.GenerateSummary)
            .Where(isScheduled)
            .Where(recommendation => ledger.IsEligibleForAutomaticApply(recommendation.Fingerprint))
            .ToArray();
    }

    public static CleanupSchedulerStatus BuildSchedulerStatus(
        IReadOnlyList<MeetingCleanupRecommendation> recommendations,
        MeetingCleanupWorkLedgerService ledger,
        Func<MeetingCleanupRecommendation, bool> isScheduled,
        Func<MeetingCleanupRecommendation, bool> isSummaryBlocked,
        IReadOnlySet<string>? activeManifestPaths = null,
        Func<CleanupWorkLedgerEntry?, MeetingCleanupRecommendation?, bool>? hasActionableDecision = null)
    {
        ArgumentNullException.ThrowIfNull(isScheduled);
        ArgumentNullException.ThrowIfNull(isSummaryBlocked);

        var allEntries = ledger.GetEntries()
            .Where(entry => entry.Action != MeetingCleanupAction.GenerateSummary)
            .ToArray();
        var entriesByFingerprint = allEntries.ToDictionary(entry => entry.Fingerprint, StringComparer.Ordinal);
        bool IsPending(MeetingCleanupRecommendation recommendation) =>
            !entriesByFingerprint.TryGetValue(recommendation.Fingerprint, out var entry) || entry.State == CleanupWorkState.Pending;
        var safeFixes = MainWindowInteractionLogic.GetAutoApplicableMeetingCleanupRecommendations(recommendations);
        var pendingSafeFixes = safeFixes.Where(IsPending).ToArray();
        var currentFingerprints = recommendations.Select(item => item.Fingerprint).ToHashSet(StringComparer.Ordinal);
        var recommendationsByFingerprint = recommendations.ToDictionary(item => item.Fingerprint, StringComparer.Ordinal);
        var ledgerEntries = allEntries.Where(entry => currentFingerprints.Contains(entry.Fingerprint) ||
            entry.State is CleanupWorkState.Queued or CleanupWorkState.Processing ||
            entry.State is CleanupWorkState.ManualReview or CleanupWorkState.Failed)
            .ToArray();
        var activePaths = activeManifestPaths ?? new HashSet<string>(StringComparer.Ordinal);
        var processingEntries = ledgerEntries
            .Where(entry => entry.State is CleanupWorkState.Queued or CleanupWorkState.Processing)
            .ToArray();
        var activeEntries = processingEntries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.ManifestPath) && activePaths.Contains(entry.ManifestPath))
            .ToArray();
        var containmentHeld = ledgerEntries.Count(entry =>
            entry.State == CleanupWorkState.ManualReview &&
            (entry.Action is MeetingCleanupAction.Archive or MeetingCleanupAction.Merge or MeetingCleanupAction.RegenerateTranscript));
        bool CanRetry(CleanupWorkLedgerEntry entry) =>
            MeetingCleanupWorkLedgerService.IsRetryableSafeWork(entry) &&
            recommendationsByFingerprint.TryGetValue(entry.Fingerprint, out var recommendation) &&
            isScheduled(recommendation);
        var retryableFailed = ledgerEntries.Count(entry => entry.State == CleanupWorkState.Failed && CanRetry(entry) &&
            entry.AutomaticRetryCount < 3 && MeetingCleanupWorkLedgerService.IsTransientFailure(entry.Detail));
        const int providerBlocked = 0;
        var deferred = pendingSafeFixes.Count(recommendation =>
            !isScheduled(recommendation) &&
            !isSummaryBlocked(recommendation));
        var attentionItems = ledgerEntries
            .Where(entry => entry.State is CleanupWorkState.ManualReview or CleanupWorkState.Failed)
            .Where(entry => hasActionableDecision?.Invoke(entry, recommendationsByFingerprint.GetValueOrDefault(entry.Fingerprint)) == true)
            .Select(entry => new CleanupAttentionItem(entry.Fingerprint, entry, recommendationsByFingerprint.GetValueOrDefault(entry.Fingerprint)))
            .ToList();
        attentionItems.AddRange(recommendations
            .Where(recommendation => recommendation.Action != MeetingCleanupAction.GenerateSummary &&
                !entriesByFingerprint.ContainsKey(recommendation.Fingerprint) &&
                CleanupReviewProjection.Resolve(recommendation, null, isScheduled(recommendation),
                    hasActionableDecision?.Invoke(null, recommendation) == true).NeedsAttention)
            .Select(recommendation => new CleanupAttentionItem(recommendation.Fingerprint, null, recommendation)));

        return new CleanupSchedulerStatus(
            safeFixes.Count,
            recommendations.Count(recommendation => recommendation.Action != MeetingCleanupAction.GenerateSummary && isScheduled(recommendation) && IsPending(recommendation)),
            processingEntries.Count(entry => entry.State == CleanupWorkState.Queued && !activeEntries.Contains(entry)),
            processingEntries.Count(entry => entry.State == CleanupWorkState.Processing || activeEntries.Contains(entry)),
            pendingSafeFixes.Count(recommendation => IsSpeakerLabelAction(recommendation.Action) && !isScheduled(recommendation)),
            0,
            pendingSafeFixes.Count(recommendation =>
                !IsSpeakerLabelAction(recommendation.Action) && !isScheduled(recommendation)),
            ledgerEntries.Count(entry => entry.State is CleanupWorkState.ManualReview or CleanupWorkState.Failed),
            containmentHeld,
            retryableFailed,
            allEntries.Count(entry => entry.State == CleanupWorkState.Completed),
            deferred,
            attentionItems.Count,
            providerBlocked) { AttentionItems = attentionItems.ToArray(), LedgerEntries = allEntries };
    }

    public static IReadOnlyList<MeetingCleanupRecommendation> GetNextAutomaticBatch(
        IReadOnlyList<MeetingCleanupRecommendation> recommendations,
        MeetingCleanupAutoApplyCacheService cacheService,
        int automaticAttemptCount,
        MeetingCleanupWorkLedgerService? ledger = null,
        int maximumBatchSize = MaxAutomaticFixesPerBatch)
    {
        var availableSlots = Math.Max(0, maximumBatchSize - automaticAttemptCount);

        return MainWindowInteractionLogic
            .GetAutoApplicableMeetingCleanupRecommendations(recommendations)
            .Where(recommendation => ledger is null
                ? !cacheService.ShouldSkipAutomaticApply(recommendation.Fingerprint)
                : ledger.IsEligibleForAutomaticApply(recommendation.Fingerprint))
            .Take(availableSlots)
            .ToArray();
    }

    public static IReadOnlyList<MeetingCleanupRecommendation> GetNextScheduledBatch(
        IReadOnlyList<MeetingCleanupRecommendation> recommendations,
        MeetingCleanupWorkLedgerService ledger,
        Func<MeetingCleanupRecommendation, bool> isScheduled,
        int maximumBatchSize)
    {
        ArgumentNullException.ThrowIfNull(isScheduled);
        return GetEligibleScheduledRecommendations(recommendations, ledger, isScheduled)
            .Take(Math.Max(0, maximumBatchSize))
            .ToArray();
    }

    public static bool ShouldStartAutomaticApply(
        MeetingRefreshMode refreshMode,
        bool isRefreshCurrent,
        bool isShutdownRequested,
        bool isMeetingActionInProgress,
        bool isAutoApplyInProgress,
        int eligibleRecommendationCount)
    {
        return refreshMode == MeetingRefreshMode.Full &&
               isRefreshCurrent &&
               !isShutdownRequested &&
               !isMeetingActionInProgress &&
               !isAutoApplyInProgress &&
               eligibleRecommendationCount > 0;
    }

    public static bool ShouldSuppressSuccessfulAutomaticApply(MeetingCleanupAction action)
    {
        return action is MeetingCleanupAction.RegenerateTranscript or
            MeetingCleanupAction.GenerateSpeakerLabels or
            MeetingCleanupAction.RepairSpeakerLabels;
    }

    public static bool IsAutomaticBatchRefillDue(
        int automaticAttemptCount,
        DateTimeOffset? lastBatchStartedUtc,
        DateTimeOffset nowUtc,
        bool isProcessingQueueIdle)
    {
        return automaticAttemptCount > 0 &&
               lastBatchStartedUtc.HasValue &&
               nowUtc - lastBatchStartedUtc.Value >= AutomaticBatchCooldown &&
               isProcessingQueueIdle;
    }

    private static bool IsSpeakerLabelAction(MeetingCleanupAction action)
    {
        return action is MeetingCleanupAction.GenerateSpeakerLabels or MeetingCleanupAction.RepairSpeakerLabels;
    }

}
