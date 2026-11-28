using System.IO;

namespace MeetingRecorder.Core.Tests;

public sealed class MeetingCleanupAutoApplySourceTests
{
    [Fact]
    public void Full_Cleanup_Refresh_Hands_Off_Automatic_Work_After_Recommendations_Are_Published()
    {
        var sourcePath = GetPath("src", "MeetingRecorder.App", "MainWindow.xaml.cs");
        var source = File.ReadAllText(sourcePath);
        var methodStart = source.IndexOf("private async Task RunMeetingCleanupRecommendationRefreshAsync", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private void StartMeetingAttendeeBackfillRefresh", methodStart, StringComparison.Ordinal);
        var methodBlock = source[methodStart..methodEnd];

        var publishIndex = methodBlock.IndexOf("ApplyMeetingRowsUpdate(records, _meetingCleanupRecommendations, preserveEditorDrafts: true);", StringComparison.Ordinal);
        var dispatchRequestIndex = methodBlock.IndexOf("RequestPendingMeetingCleanupWorkDispatch(", StringComparison.Ordinal);

        Assert.True(publishIndex >= 0, "Expected cleanup refresh to publish the visible recommendations.");
        Assert.True(dispatchRequestIndex > publishIndex, "Automatic safe fixes should be handed off only after recommendation rows are published.");
        Assert.DoesNotContain("Dispatcher.InvokeAsync", methodBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("SeedMeetingCleanupAutoApplySuppressionFromPriorAttempts", methodBlock, StringComparison.Ordinal);
        Assert.Contains("RequestPendingMeetingCleanupWorkDispatch(", methodBlock, StringComparison.Ordinal);
        Assert.Contains("AutomationCatalogSnapshot.Create(", methodBlock, StringComparison.Ordinal);
        Assert.Contains("ToAutomationCatalogRefreshMode(refreshMode)", methodBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void Automatic_Cleanup_Dispatch_Waits_For_Baseline_Refresh_Release()
    {
        var source = File.ReadAllText(GetPath("src", "MeetingRecorder.App", "MainWindow.xaml.cs"));
        var refreshStart = source.IndexOf("private async Task RefreshMeetingListAsync", StringComparison.Ordinal);
        var refreshEnd = source.IndexOf("private void StartMeetingCleanupRecommendationRefresh", refreshStart, StringComparison.Ordinal);
        var refreshBlock = source[refreshStart..refreshEnd];
        var decrementIndex = refreshBlock.IndexOf("Interlocked.Decrement(ref _meetingBaselineRefreshOperations);", StringComparison.Ordinal);
        var dispatchIndex = refreshBlock.IndexOf("TryDispatchPendingMeetingCleanupWork();", StringComparison.Ordinal);
        var dispatcherStart = source.IndexOf("private void TryDispatchPendingMeetingCleanupWork()", StringComparison.Ordinal);
        var dispatcherEnd = source.IndexOf("private async Task DispatchPendingMeetingCleanupWorkAsync", dispatcherStart, StringComparison.Ordinal);
        var dispatcherBlock = source[dispatcherStart..dispatcherEnd];

        Assert.True(decrementIndex >= 0, "Expected the baseline refresh to release its busy state.");
        Assert.True(dispatchIndex > decrementIndex, "Cleanup dispatch must run only after the baseline refresh is released.");
        Assert.Contains("Volatile.Read(ref _meetingBaselineRefreshOperations) > 0", dispatcherBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("IsMeetingActionInProgress()", dispatcherBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void Automatic_Safe_Fix_Cache_Does_Not_Reuse_The_Legacy_Seeded_V1_File()
    {
        var sourcePath = GetPath(
            "src",
            "MeetingRecorder.App",
            "Services",
            "MeetingCleanupAutoApplyCacheService.cs");
        var source = File.ReadAllText(sourcePath);

        Assert.Contains("meeting-cleanup-auto-apply-v2.json", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Automatic_Cleanup_Respects_The_Production_Containment_Fence()
    {
        var source = File.ReadAllText(GetPath("src", "MeetingRecorder.App", "MainWindow.xaml.cs"));
        var methodStart = source.IndexOf("private bool IsScheduledIncrementalRecommendation", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private bool CanExecuteAutomaticCleanupRecommendation", methodStart, StringComparison.Ordinal);
        var methodBlock = source[methodStart..methodEnd];

        Assert.Contains("AutomaticMutationContainmentPolicy.CanDispatch", methodBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("RecordContainmentHold", methodBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("ReleaseContainmentHold", methodBlock, StringComparison.Ordinal);
        var executionStart = source.IndexOf("private async Task ExecuteAutomaticMeetingCleanupRecommendationAsync", StringComparison.Ordinal);
        var executionEnd = source.IndexOf("private async Task<bool> VerifyAutomaticArchiveAsync", executionStart, StringComparison.Ordinal);
        var execution = source[executionStart..executionEnd];
        Assert.Contains("_automaticMeetingRecoveryService.PrepareAsync", execution, StringComparison.Ordinal);
        Assert.Contains("_automaticMeetingRecoveryService.AreOriginalsUnchangedAsync", execution, StringComparison.Ordinal);
    }

    [Fact]
    public void Automatic_Queue_Style_Work_Is_Persisted_In_Ledger_Until_Worker_Completion()
    {
        var sourcePath = GetPath("src", "MeetingRecorder.App", "MainWindow.xaml.cs");
        var source = File.ReadAllText(sourcePath);
        var methodStart = source.IndexOf("private async Task ExecuteAutomaticMeetingCleanupRecommendationAsync", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private static string BuildAutomaticMeetingCleanupApplyStatusText", methodStart, StringComparison.Ordinal);
        var methodBlock = source[methodStart..methodEnd];

        var executionIndex = methodBlock.IndexOf("await ExecuteMeetingCleanupRecommendationAsync(", StringComparison.Ordinal);

        Assert.Contains("ShouldSuppressSuccessfulAutomaticApply(recommendation.Action)", methodBlock, StringComparison.Ordinal);
        Assert.True(executionIndex >= 0, "Queue-style automatic fixes should execute through the shared queue path.");
        Assert.Contains("_meetingCleanupWorkLedgerService.Record(", methodBlock, StringComparison.Ordinal);
        Assert.Contains("CleanupWorkState.Failed", methodBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("RecordQueuedSuccess(", methodBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void Cleanup_Scheduler_Uses_A_Persisted_Ledger_And_Priority_Queue()
    {
        var mainWindow = File.ReadAllText(GetPath("src", "MeetingRecorder.App", "MainWindow.xaml.cs"));
        var queue = File.ReadAllText(GetPath("src", "MeetingRecorder.App", "Services", "ProcessingQueueService.cs"));

        Assert.Contains("MeetingCleanupWorkLedgerService", mainWindow, StringComparison.Ordinal);
        Assert.Contains("ProcessingQueue_OnWorkCompleted", mainWindow, StringComparison.Ordinal);
        Assert.Contains("ProcessingWorkPriority.Cleanup", mainWindow, StringComparison.Ordinal);
        Assert.Contains("SelectFairQueueIndexLocked", queue, StringComparison.Ordinal);
        Assert.Contains("OvernightAccelerationPolicyResolver.Resolve", queue, StringComparison.Ordinal);
    }

    [Fact]
    public void Automatic_Safe_Fix_Batch_Reuses_One_Catalog_Snapshot()
    {
        var sourcePath = GetPath("src", "MeetingRecorder.App", "MainWindow.xaml.cs");
        var source = File.ReadAllText(sourcePath);
        var methodStart = source.IndexOf("private async Task TryAutoApplyMeetingCleanupSafeFixesAsync", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private async Task ExecuteAutomaticMeetingCleanupRecommendationAsync", methodStart, StringComparison.Ordinal);
        var methodBlock = source[methodStart..methodEnd];

        Assert.Contains("var meetingsByStem = records.ToDictionary(", methodBlock, StringComparison.Ordinal);
        Assert.Contains("meetingsByStem,", methodBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("_meetingOutputCatalogService.ListMeetings(", methodBlock, StringComparison.Ordinal);
        Assert.Contains("outstandingCleanupCount >= maximumOutstanding", methodBlock, StringComparison.Ordinal);
        Assert.Contains("worker allowance", methodBlock, StringComparison.Ordinal);
        Assert.Contains("AutomationSchedulerCoordinator.Resolve", methodBlock, StringComparison.Ordinal);
        Assert.Contains("IsAutomationCatalogSnapshotCurrent", methodBlock, StringComparison.Ordinal);
        Assert.Contains("CanExecuteAutomaticCleanupRecommendation", source, StringComparison.Ordinal);
        Assert.Contains("AutomationDispatchSkippedException", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Baseline_Meeting_Refresh_Preserves_Previous_Cleanup_Recommendations_Until_Background_Scan_Completes()
    {
        var sourcePath = GetPath("src", "MeetingRecorder.App", "MainWindow.xaml.cs");
        var source = File.ReadAllText(sourcePath);
        var methodStart = source.IndexOf("private async Task RefreshMeetingListAsync", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private void StartMeetingCleanupRecommendationRefresh", methodStart, StringComparison.Ordinal);
        var methodBlock = source[methodStart..methodEnd];
        Assert.DoesNotContain(
            "_meetingCleanupRecommendations = Array.Empty<MeetingCleanupRecommendation>();",
            methodBlock,
            StringComparison.Ordinal);
        Assert.Contains(
            "var records = snapshot.Records;",
            methodBlock,
            StringComparison.Ordinal);
        Assert.Contains(
            "_allMeetingRows = BuildMeetingRows(records, _meetingCleanupRecommendations);",
            methodBlock,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Cleanup_Review_Banner_Collapses_When_No_Recommendation_Is_Actionable()
    {
        var xamlPath = GetPath("src", "MeetingRecorder.App", "MainWindow.xaml");
        var sourcePath = GetPath("src", "MeetingRecorder.App", "MainWindow.xaml.cs");
        var xaml = File.ReadAllText(xamlPath);
        var source = File.ReadAllText(sourcePath);
        var bannerStart = xaml.IndexOf("x:Name=\"MeetingCleanupReviewBannerBorder\"", StringComparison.Ordinal);
        var bannerEnd = xaml.IndexOf("</Border>", bannerStart, StringComparison.Ordinal);
        var bannerBlock = xaml[bannerStart..bannerEnd];
        var methodStart = source.IndexOf("private void UpdateMeetingCleanupReviewBanner", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private async Task TryAutoApplyMeetingCleanupSafeFixesAsync", methodStart, StringComparison.Ordinal);
        var methodBlock = source[methodStart..methodEnd];

        Assert.Contains("Visibility=\"Collapsed\"", bannerBlock, StringComparison.Ordinal);
        Assert.Contains("MinHeight=\"104\"", bannerBlock, StringComparison.Ordinal);
        Assert.Contains("MeetingCleanupHeadlineTextBlock", bannerBlock, StringComparison.Ordinal);
        Assert.Contains("MeetingCleanupQueueTextBlock", bannerBlock, StringComparison.Ordinal);
        Assert.Contains("MeetingCleanupSecondaryTextBlock", bannerBlock, StringComparison.Ordinal);
        Assert.Contains("MeetingCleanupLibraryTextBlock", bannerBlock, StringComparison.Ordinal);
        Assert.Contains("RunReadyMeetingCleanupWorkButton_OnClick", bannerBlock, StringComparison.Ordinal);
        Assert.Contains("View suggestions", bannerBlock, StringComparison.Ordinal);
        Assert.Contains("MeetingCleanupReviewBannerBorder.Visibility = Visibility.Collapsed;", methodBlock, StringComparison.Ordinal);
        Assert.Contains("MeetingCleanupReviewBannerBorder.Visibility = Visibility.Visible;", methodBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void Cleanup_Scheduler_Uses_A_Narrow_Blocker_And_Reports_Plan_Disabled_Work()
    {
        var source = File.ReadAllText(GetPath("src", "MeetingRecorder.App", "MainWindow.xaml.cs"));

        Assert.Contains("private bool IsAutomaticCleanupSchedulerBlocked()", source, StringComparison.Ordinal);
        Assert.Contains("GetAutomaticCleanupSchedulerBlockerReason()", source, StringComparison.Ordinal);
        Assert.Contains("IsUserMeetingMaintenanceInProgress()", source, StringComparison.Ordinal);
        Assert.Contains("IsAutomaticCleanupSchedulerBlocked()", source, StringComparison.Ordinal);
        Assert.Contains("GetCleanupSchedulerStatus()", source, StringComparison.Ordinal);
        Assert.Contains("GetMaximumOutstandingCleanupWorkCount()", source, StringComparison.Ordinal);
        Assert.Contains("WindowsUserIdleProbe.TryGetIdleDuration", source, StringComparison.Ordinal);
        Assert.Contains("SmartCleanupEnabled", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PROVIDER BLOCKED", source, StringComparison.Ordinal);
        Assert.Contains("SettingsWindowSection.Summaries", source, StringComparison.Ordinal);
        Assert.DoesNotContain("UNCHANGED", source, StringComparison.Ordinal);
        Assert.Contains("disabledLabels=", source, StringComparison.Ordinal);
        Assert.DoesNotContain("IsMeetingActionInProgress() ||\r\n            outstandingCleanupCount", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Cleanup_Execution_Offloads_The_Catalog_Scan_From_The_Ui_Thread()
    {
        var sourcePath = GetPath("src", "MeetingRecorder.App", "MainWindow.xaml.cs");
        var source = File.ReadAllText(sourcePath);
        var methodStart = source.IndexOf("private async Task ExecuteMeetingCleanupRecommendationAsync", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private static string ResolveMeetingCleanupArchiveCategory", methodStart, StringComparison.Ordinal);
        var methodBlock = source[methodStart..methodEnd];

        Assert.Contains("meetingsByStem = await Task.Run(", methodBlock, StringComparison.Ordinal);
        Assert.Contains("cancellationToken);", methodBlock, StringComparison.Ordinal);
    }

    private static string GetPath(params string[] segments)
    {
        var repositoryRoot = FindRepositoryRoot();
        return Path.Combine([repositoryRoot, .. segments]);
    }

    private static string FindRepositoryRoot()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("MEETINGRECORDER_REPOSITORY_ROOT");
        if (!string.IsNullOrWhiteSpace(configuredRoot) &&
            File.Exists(Path.Combine(configuredRoot, "MeetingRecorder.sln")))
        {
            return Path.GetFullPath(configuredRoot);
        }

        foreach (var origin in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var directory = new DirectoryInfo(origin); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "MeetingRecorder.sln")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Meeting Recorder repository root.");
    }

}
