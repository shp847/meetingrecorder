using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using System.Globalization;

namespace MeetingRecorder.Core.Services;

internal sealed record ConfigEditorSnapshot(
    string AudioOutputDir,
    string TranscriptOutputDir,
    string WorkDir,
    bool UseGpuAcceleration,
    string AutoDetectThresholdText,
    string MeetingStopTimeoutText,
    bool MicCaptureEnabled,
    SpeakerNameLearningMode SpeakerNameLearningMode,
    bool LaunchOnLoginEnabled,
    bool AutoDetectEnabled,
    bool CalendarTitleFallbackEnabled,
    bool MeetingAttendeeEnrichmentEnabled,
    bool UpdateCheckEnabled,
    bool AutoInstallUpdatesEnabled,
    string UpdateFeedUrl,
    PreferredTeamsIntegrationMode PreferredTeamsIntegrationMode,
    BackgroundProcessingMode BackgroundProcessingMode,
    BackgroundSpeakerLabelingMode BackgroundSpeakerLabelingMode,
    InitialProcessingStrategy InitialProcessingStrategy,
    InitialProcessingStrategy OvernightInitialProcessingStrategy,
    IncrementalWorkPlan IncrementalWorkPlan,
    string OvernightDrainStartLocal,
    string OvernightDrainEndLocal,
    TranscriptionProviderPreference TranscriptionProviderPreference,
    string TranscriptionCliPath,
    string TranscriptionCliArguments,
    DiarizationProviderPreference DiarizationProviderPreference,
    string DiarizationCliPath,
    string DiarizationCliArguments,
    MeetingSummaryGenerationMode SummaryGenerationMode,
    MeetingSummaryProviderPreference SummaryProviderPreference,
    string SummaryModelProxyBaseUrl,
    string SummaryModelProxyModel,
    string SummaryOpenAiModel,
    string SummaryRequestTimeoutSecondsText,
    string SummaryTranscriptChunkTokenTargetText,
    string SummaryTranscriptChunkOverlapTokensText,
    bool HasPendingSummaryOpenAiSecret,
    SummaryReasoningEffort SummaryReasoningEffort = SummaryReasoningEffort.Medium,
    bool ImportInboxEnabled = false,
    string ImportInboxDir = "",
    bool ImportInboxArchiveAfterQueueEnabled = false,
    bool ImportInboxMoveBlockedToErrorEnabled = false,
    BacklogAccelerationProfile BacklogAccelerationProfile = BacklogAccelerationProfile.Normal);

internal sealed record SpeakerLabelDraft(string OriginalLabel, string EditedLabel);

internal enum ShellStatusTarget
{
    None = 0,
    SettingsSetup = 1,
    SettingsUpdates = 2,
    SettingsGeneral = 3,
}

internal sealed record ShellStatusState(
    string Headline,
    string Body,
    ShellStatusTarget Target,
    string? ActionLabel);

internal enum DashboardPrimaryActionTarget
{
    None = 0,
    Setup = 1,
    SettingsUpdates = 2,
    SettingsGeneral = 3,
}

internal enum ActiveSessionTransitionKind
{
    None = 0,
    Reclassify = 1,
    RollOver = 2,
}

internal enum AppShutdownMode
{
    Deferred = 0,
    Immediate = 1,
}

internal sealed record DashboardPrimaryActionState(
    string Headline,
    string Body,
    DashboardPrimaryActionTarget Target,
    string? ActionLabel);

internal sealed record ConfigDependencyState(
    bool AutoInstallUpdatesEnabled,
    string AutoInstallUpdatesHint,
    bool AutoDetectTuningEnabled,
    string AutoDetectSettingsHint,
    string MicCaptureWarning,
    string MicCapturePendingBadgeText);

internal sealed record UpdateInstallActionState(
    string PrimaryButtonText,
    bool PrimaryButtonEnabled,
    string AvailabilityText,
    bool ShowOverrideButton,
    string OverrideButtonText,
    bool OverrideButtonEnabled);

internal enum ModelsTabSetupActionKind
{
    OpenTranscriptionManagement = 0,
    RetryHigherAccuracyTranscription = 1,
    OpenSpeakerLabelingManagement = 2,
    RetryHigherAccuracySpeakerLabeling = 3,
}

internal sealed record ModelsTabSetupAction(
    ModelsTabSetupActionKind Kind,
    string Label,
    string NextStepStatusText,
    string FocusTargetName);

internal sealed record ModelsTabSetupState(
    string Status,
    string Body,
    ModelsTabSetupAction PrimaryAction)
{
    public string PrimaryActionLabel => PrimaryAction.Label;
}

internal sealed record MeetingInspectorState(
    string Title,
    string StartedAtUtc,
    string Duration,
    string Platform,
    string Status,
    string TranscriptionModelFileName,
    string SpeakerLabelState,
    IReadOnlyList<string> AttendeeNames,
    IReadOnlyList<string> RecommendationBadges)
{
    public string ProjectName { get; init; } = string.Empty;

    public string DetectedAudioSourceSummary { get; init; } = string.Empty;

    public string CaptureDiagnosticsSummary { get; init; } = string.Empty;
}

internal sealed record MeetingContextActionState(
    bool ShowSingleMeetingActionGroup,
    bool ShowBulkMeetingActionGroup,
    bool CanOpenAudio,
    bool CanOpenTranscript,
    bool CanOpenContainingFolder,
    bool CanCopyAudioPath,
    bool CanCopyTranscriptPath,
    bool CanApplyRecommendedAction,
    bool CanRename,
    bool CanSuggestTitle,
    bool CanRegenerateTranscript,
    bool CanReTranscribeWithDifferentModel,
    bool CanAddSpeakerLabels,
    bool CanProcessAsap,
    bool CanClearAsap,
    bool CanSplit,
    bool CanArchive,
    bool CanDeletePermanently,
    bool CanApplyRecommendationsForSelection,
    bool CanMergeSelected,
    bool CanReTranscribeSelectedWithModel,
    bool CanAddSpeakerLabelsToSelected,
    bool CanArchiveSelected,
    bool CanDeleteSelectedPermanently);

internal sealed record MeetingWorkspaceToolState(
    bool ShowCleanupTray,
    bool ShowWorkspaceTools,
    bool ShowProjectTool,
    bool ShowSingleMeetingActions,
    bool ShowMultiMeetingActions,
    bool ShowTitleAndTranscriptTool,
    bool ShowSplitTool,
    bool ShowMergeTool,
    bool ShowSpeakerLabelsTool);

internal sealed record MeetingSelectionCommandState(
    string SummaryText,
    bool ShowSingleMeetingCommands,
    bool ShowBulkMeetingCommands,
    bool CanOpenDetails,
    bool CanOpenAudio,
    bool CanOpenTranscript,
    bool CanOpenContainingFolder,
    bool CanReviewCleanup);

internal sealed record MeetingTranscriptSegmentRow(
    string Timestamp,
    string SpeakerLabel,
    string Text,
    string? SpeakerId = null,
    string? SegmentId = null,
    string? OriginalSpeakerLabel = null,
    EffectiveSegmentAttributionState AttributionState = EffectiveSegmentAttributionState.Source,
    string? AttributionOverrideId = null,
    string? ManualSplitId = null,
    string? EffectiveSpeakerKey = null,
    IReadOnlyList<TranscriptSpeakerBlockPart>? BlockParts = null,
    string? SourceSegmentId = null,
    string? SelectionCorrectionId = null,
    int SourceTextOffset = 0,
    string? InlineRenameSpeakerId = null,
    string? RecoveryPart = null)
{
    public bool CanOpenSpeakerReview => BlockParts is { Count: > 0 } && AttributionState == EffectiveSegmentAttributionState.Override
        ? !string.IsNullOrWhiteSpace(InlineRenameSpeakerId)
        : !string.IsNullOrWhiteSpace(SpeakerId);

    // A displayed override may refer to a different person than the source speaker.
    public bool CanRenameSpeakerInline => !string.IsNullOrWhiteSpace(InlineRenameSpeakerId) ||
        CanOpenSpeakerReview && AttributionState == EffectiveSegmentAttributionState.Source;

    public string SpeakerReviewAutomationName => CanRenameSpeakerInline
        ? $"Rename {SpeakerLabel} in this meeting"
        : $"Speaker label {SpeakerLabel}; speaker review is unavailable";

    public bool CanApplyParagraphOverride =>
        !string.IsNullOrWhiteSpace(SegmentId) &&
        AttributionState != EffectiveSegmentAttributionState.ReviewNeeded;

    public bool HasManualAttributionOverride => BlockParts is { Count: > 0 }
        ? BlockParts.Any(part => part.Row.HasManualAttributionOverride)
        : AttributionState == EffectiveSegmentAttributionState.Override;

    public bool CanRevertParagraphOverride => BlockParts is { Count: > 0 }
        ? BlockParts.Any(part => part.Row.CanRevertParagraphOverride)
        : HasManualAttributionOverride && !string.IsNullOrWhiteSpace(AttributionOverrideId) && string.IsNullOrWhiteSpace(SelectionCorrectionId);

    public bool CanSplitPassage => !string.IsNullOrWhiteSpace(SegmentId) && Text.Trim().Length > 1;

    public bool CanUndoPassageSplit => BlockParts is { Count: > 0 }
        ? BlockParts.Any(part => part.Row.CanUndoPassageSplit)
        : !string.IsNullOrWhiteSpace(ManualSplitId);

    public string AttributionIndicator => AttributionState switch
    {
        EffectiveSegmentAttributionState.Override => "Manual override",
        EffectiveSegmentAttributionState.ReviewNeeded => "Review needed",
        _ => string.Empty,
    };
}

internal enum MeetingDetailSummaryStatus
{
    Disabled,
    Unconfigured,
    Unavailable,
    InProgress,
    Failed,
    Generated,
}

internal sealed record SummaryProviderConfigurationState(
    bool IsEnabled,
    MeetingSummaryProviderPreference Preference,
    bool HasOpenAiKey,
    int HostedConsentVersion = 0);

internal sealed record MeetingDetailSummaryState(
    MeetingDetailSummaryStatus Status,
    string StatusText,
    string? Overview,
    IReadOnlyList<string> KeyPoints,
    IReadOnlyList<string> Decisions,
    IReadOnlyList<MeetingSummaryActionItem> ActionItems,
    IReadOnlyList<string> RisksAndOpenQuestions,
    string ProviderText,
    string GeneratedAtText,
    string WarningText,
    bool ShowGeneratedContent,
    bool CanConfigure,
    bool CanGenerate,
    bool CanRetry,
    bool IsHistoric = false);

internal sealed record MeetingTranscriptReaderResult(
    bool HasTranscript,
    string StatusText,
    IReadOnlyList<MeetingTranscriptSegmentRow> Segments,
    IReadOnlyList<TranscriptSegment> StructuredSegments,
    ProcessingStageStatus? SummarizationStatus,
    MeetingSummary? Summary,
    bool HasStructuredJson,
    IReadOnlyList<SegmentAttributionOverride>? AttributionOverrides = null,
    int PriorAttributionOverrideCount = 0,
    int PriorPassageSplitCount = 0,
    int InvalidPassageSplitCount = 0)
{
    public IReadOnlyList<SegmentAttributionOverride> SafeAttributionOverrides => AttributionOverrides ?? Array.Empty<SegmentAttributionOverride>();
    public MeetingTranscriptReaderResult(
        bool hasTranscript,
        string statusText,
        IReadOnlyList<MeetingTranscriptSegmentRow> segments)
        : this(
            hasTranscript,
            statusText,
            segments,
            Array.Empty<TranscriptSegment>(),
            null,
            null,
            false)
    {
    }
}

internal sealed record MeetingDetailWindowState(
    string Title,
    string Subtitle,
    string StartedAtUtc,
    string Duration,
    string Platform,
    string Status,
    string ProjectName,
    string TranscriptionModelFileName,
    string SpeakerLabelState,
    IReadOnlyList<string> AttendeeNames,
    IReadOnlyList<string> RecommendationBadges,
    string DetectedAudioSourceSummary,
    string CaptureDiagnosticsSummary,
    MeetingDetailSummaryState Summary,
    MeetingTranscriptReaderResult Transcript,
    bool CanOpenAudio,
    bool CanOpenTranscript,
    bool CanRegenerateTranscript,
    bool CanReTranscribeWithDifferentModel,
    bool CanAddSpeakerLabels,
    string SpeakerLabelActionLabel,
    bool CanProcessAsap,
    bool CanClearAsap,
    bool CanSplit,
    bool CanArchive,
    bool CanDeletePermanently);

internal sealed record ProcessingQueueHeaderState(
    bool IsVisible,
    string Label,
    string Detail);

internal sealed record PersistedProcessingBacklogState(
    int QueuedCount,
    int ProcessingCount)
{
    public int TotalRemainingCount => QueuedCount + ProcessingCount;

    public bool HasBacklog => TotalRemainingCount > 0;

    public ProcessingQueueRunState RunState => ProcessingCount > 0
        ? ProcessingQueueRunState.Processing
        : ProcessingQueueRunState.Queued;
}

internal sealed record MeetingsProcessingStripState(
    bool IsVisible,
    string Line1,
    string Line2,
    string Line3,
    string? SecondaryText);

internal static class MainWindowInteractionLogic
{
    public static IReadOnlyList<(BackgroundProcessingMode Value, string Label)> BuildBackgroundProcessingModeOptions(
        int processorCount)
    {
        return
        [
            (BackgroundProcessingMode.Responsive, BuildBackgroundProcessingModeOptionLabel(BackgroundProcessingMode.Responsive, processorCount)),
            (BackgroundProcessingMode.Balanced, BuildBackgroundProcessingModeOptionLabel(BackgroundProcessingMode.Balanced, processorCount)),
            (BackgroundProcessingMode.FastestDrain, BuildBackgroundProcessingModeOptionLabel(BackgroundProcessingMode.FastestDrain, processorCount)),
            (BackgroundProcessingMode.MaximumThroughput, BuildBackgroundProcessingModeOptionLabel(BackgroundProcessingMode.MaximumThroughput, processorCount)),
        ];
    }

    public static IReadOnlyList<(TranscriptionProviderPreference Value, string Label)> BuildTranscriptionProviderOptions()
    {
        return new[]
        {
            (TranscriptionProviderPreference.WhisperNet, "Built-in Whisper.NET"),
            (TranscriptionProviderPreference.LocalCli, "External CLI"),
        };
    }

    public static IReadOnlyList<(DiarizationProviderPreference Value, string Label)> BuildDiarizationProviderOptions()
    {
        return new[]
        {
            (DiarizationProviderPreference.LocalSherpa, "Built-in Sherpa"),
            (DiarizationProviderPreference.LocalCli, "External CLI"),
        };
    }

    public static string BuildBackgroundProcessingModeHelpText(
        BackgroundProcessingMode mode,
        int processorCount)
    {
        var config = new AppConfig { BackgroundProcessingMode = mode };
        var transcriptionThreads = BackgroundProcessingPolicy.GetTranscriptionThreadCount(config, processorCount);
        var diarizationThreads = BackgroundProcessingPolicy.GetDiarizationThreadCount(config, processorCount);
        var priority = BackgroundProcessingPolicy.GetWorkerPriority(config);
        var threadSummary = $"{transcriptionThreads} transcription / {diarizationThreads} speaker-labeling";

        return mode switch
        {
            BackgroundProcessingMode.Responsive =>
                $"Light pauses new backlog work during live recordings, runs workers at {priority} priority, and uses {threadSummary} on this PC.",
            BackgroundProcessingMode.Balanced =>
                $"Balanced keeps backlog work moving during live recordings, runs workers at {priority} priority, and uses {threadSummary} on this PC.",
            BackgroundProcessingMode.FastestDrain =>
                $"Fast does not pause for live recordings, runs workers at {priority} priority, and uses {threadSummary} on this PC.",
            BackgroundProcessingMode.MaximumThroughput =>
                $"Maximum does not pause for live recordings, runs workers at {priority} priority, and uses {threadSummary} on this PC.",
            _ =>
                $"This mode runs workers at {priority} priority and uses {threadSummary} on this PC.",
        };
    }

    public static string BuildSpeakerLabelingModeHelpText(BackgroundSpeakerLabelingMode mode)
    {
        return mode switch
        {
            BackgroundSpeakerLabelingMode.Deferred =>
                "Deferred publishes audio and transcripts first, skips speaker labels in the primary pass, and leaves Add Speaker Labels for later.",
            BackgroundSpeakerLabelingMode.Inline =>
                "Inline runs speaker labeling in the primary pass for labeled output sooner; processing speed follows the selected background mode.",
            _ =>
                "Throttled runs speaker labeling automatically after transcription while keeping the selected background processing budget in control.",
        };
    }

    public static string BuildSpeakerNameRefreshStatusText(SpeakerNameRefreshResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.Warning))
        {
            return result.Warning;
        }

        if (result.Predictions.Count == 0)
        {
            return "Refreshed speaker names. No eligible voice-profile matches were found.";
        }

        var autoAppliedCount = result.Predictions.Count(prediction =>
            prediction.Source == SpeakerNameSource.AutoAppliedVoiceProfile);
        var suggestionCount = result.Predictions.Count(prediction =>
            prediction.Source == SpeakerNameSource.SuggestedVoiceProfile);

        return (autoAppliedCount, suggestionCount) switch
        {
            (> 0, > 0) =>
                $"Refreshed speaker names. Auto-applied {autoAppliedCount} high-confidence match(es); {suggestionCount} suggestion(s) need review.",
            (> 0, 0) =>
                $"Refreshed speaker names. Auto-applied {autoAppliedCount} high-confidence voice-profile match(es).",
            (0, > 0) =>
                $"Refreshed speaker names. Added {suggestionCount} voice-profile suggestion(s) for review.",
            _ =>
                "Refreshed speaker names. No eligible voice-profile matches were found.",
        };
    }

    public static string BuildPastRematchStatusText(PastRematchResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.Warning))
        {
            return result.Warning;
        }

        return result.Outcome switch
        {
            PastRematchOutcome.AutoApplied or PastRematchOutcome.Suggested =>
                BuildSpeakerNameRefreshStatusText(new SpeakerNameRefreshResult(result.Predictions, null)),
            PastRematchOutcome.Unchanged =>
                "Refreshed speaker names. No eligible voice-profile matches were found.",
            PastRematchOutcome.Skipped =>
                "Speaker-name refresh was skipped. No meeting names were changed.",
            PastRematchOutcome.Cancelled =>
                "Speaker-name refresh was cancelled. No meeting names were changed.",
            _ => "Speaker-name refresh could not complete. Reload the meeting and try again.",
        };
    }

    public static string BuildSpeakerNameUndoStatusText(SpeakerNameUndoResult result)
    {
        if (result.UpdatedSpeakerCount == 0)
        {
            return !string.IsNullOrWhiteSpace(result.Warning)
                ? result.Warning
                : "No undoable voice-profile speaker names were found for this meeting.";
        }

        var suppressedText = result.SuppressedMatchCount > 0
            ? $" Suppressed {result.SuppressedMatchCount} profile suggestion(s) for this meeting speaker."
            : " Profile suggestions were cleared from this meeting.";
        return string.IsNullOrWhiteSpace(result.Warning)
            ? $"Undid voice-profile speaker names for {result.UpdatedSpeakerCount} speaker(s).{suppressedText}"
            : $"Undid voice-profile speaker names for {result.UpdatedSpeakerCount} speaker(s). {result.Warning}";
    }

    private static string BuildBackgroundProcessingModeOptionLabel(
        BackgroundProcessingMode mode,
        int processorCount)
    {
        var config = new AppConfig { BackgroundProcessingMode = mode };
        var name = mode switch
        {
            BackgroundProcessingMode.Responsive => "Light",
            BackgroundProcessingMode.Balanced => "Balanced",
            BackgroundProcessingMode.FastestDrain => "Fast",
            BackgroundProcessingMode.MaximumThroughput => "Maximum",
            _ => mode.ToString(),
        };

        return $"{name} ({BuildThreadBudgetSummary(BackgroundProcessingPolicy.GetTranscriptionThreadCount(config, processorCount), BackgroundProcessingPolicy.GetDiarizationThreadCount(config, processorCount))})";
    }

    private static string BuildThreadBudgetSummary(int transcriptionThreads, int diarizationThreads)
    {
        return $"{transcriptionThreads} transcription / {diarizationThreads} labeling";
    }

    public static ActiveSessionTransitionKind GetEligibleActiveSessionTransition(
        DetectionDecision? decision,
        MeetingPlatform activePlatform,
        string? activeSessionTitle,
        bool meetingLifecycleManaged,
        AutoRecordingContinuityPolicy continuityPolicy)
    {
        ArgumentNullException.ThrowIfNull(continuityPolicy);

        if (continuityPolicy.ShouldRollOverManagedSession(
                decision,
                activePlatform,
                activeSessionTitle,
                meetingLifecycleManaged))
        {
            return ActiveSessionTransitionKind.RollOver;
        }

        if (meetingLifecycleManaged &&
            decision is not null &&
            decision.Platform != activePlatform)
        {
            return ActiveSessionTransitionKind.None;
        }

        return continuityPolicy.ShouldReclassifyActiveSession(
                decision,
                activePlatform,
                activeSessionTitle)
            ? ActiveSessionTransitionKind.Reclassify
            : ActiveSessionTransitionKind.None;
    }

    public static DetectionDecision? GetEligibleActiveSessionReclassification(
        DetectionDecision? decision,
        MeetingPlatform activePlatform,
        string? activeSessionTitle,
        AutoRecordingContinuityPolicy continuityPolicy)
    {
        ArgumentNullException.ThrowIfNull(continuityPolicy);

        return GetEligibleActiveSessionTransition(
                decision,
                activePlatform,
                activeSessionTitle,
                meetingLifecycleManaged: false,
                continuityPolicy)
            == ActiveSessionTransitionKind.Reclassify
            ? decision
            : null;
    }

    public static bool ShouldRefreshMeetingCatalogForConfigChange(AppConfig previousConfig, AppConfig currentConfig)
    {
        ArgumentNullException.ThrowIfNull(previousConfig);
        ArgumentNullException.ThrowIfNull(currentConfig);

        return
            !string.Equals(previousConfig.AudioOutputDir, currentConfig.AudioOutputDir, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(previousConfig.TranscriptOutputDir, currentConfig.TranscriptOutputDir, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(previousConfig.WorkDir, currentConfig.WorkDir, StringComparison.OrdinalIgnoreCase) ||
            previousConfig.MeetingAttendeeEnrichmentEnabled != currentConfig.MeetingAttendeeEnrichmentEnabled;
    }

    public static bool ShouldDeferMeetingRefresh(bool isRecording, bool isMeetingsTabSelected)
    {
        // Publishing rows applies an ItemsSource and workspace view on the WPF
        // dispatcher. Defer that UI work while the separate background preload
        // scans the catalog without touching Home or Settings controls.
        // When Meetings is visible, a fast catalog refresh is safe during
        // recording. The caller downgrades the expensive full scan until capture
        // stops, rather than leaving the only meeting-library surface blank.
        return !isMeetingsTabSelected;
    }

    public static bool ShouldPreloadMeetings(bool isRecording, bool isRecordingTransition, bool isMeetingsTabSelected, bool isShuttingDown) =>
        !isRecording && !isRecordingTransition && !isMeetingsTabSelected && !isShuttingDown;

    public static ProcessingQueueHeaderState BuildProcessingQueueHeaderState(
        ProcessingQueueStatusSnapshot snapshot,
        PersistedProcessingBacklogState? persistedBacklog,
        DateTimeOffset nowUtc,
        BacklogRecoveryMetadata? recovery = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var experience = new BacklogExperienceResolver().Resolve(
            new BacklogExperienceInput(snapshot, persistedBacklog, recovery, nowUtc));
        if (!experience.IsVisible)
        {
            return new ProcessingQueueHeaderState(false, string.Empty, string.Empty);
        }

        var label = experience.RemainingCount > 0
            ? $"{experience.Headline} {experience.RemainingCount}"
            : experience.Headline;
        return new ProcessingQueueHeaderState(
            true,
            label,
            AppendRushQueueDetail(experience.Detail, snapshot, includeAsapPrefix: true));
    }

    public static MeetingsProcessingStripState BuildMeetingsProcessingStripState(
        ProcessingQueueStatusSnapshot snapshot,
        string? refreshStateText,
        PersistedProcessingBacklogState? persistedBacklog,
        DateTimeOffset nowUtc,
        BacklogRecoveryMetadata? recovery = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var hasRefreshState = !string.IsNullOrWhiteSpace(refreshStateText);
        var experience = new BacklogExperienceResolver().Resolve(
            new BacklogExperienceInput(snapshot, persistedBacklog, recovery, nowUtc));
        if (!experience.IsVisible && !hasRefreshState)
        {
            return new MeetingsProcessingStripState(false, string.Empty, string.Empty, string.Empty, null);
        }

        if (!experience.IsVisible)
        {
            return new MeetingsProcessingStripState(true, string.Empty, string.Empty, string.Empty, refreshStateText);
        }

        var line1 = experience.RemainingCount > 0
            ? $"{experience.Headline} · {experience.RemainingCount} remaining"
            : experience.Headline;
        if (experience.Kind == BacklogExperienceKind.Paused &&
            snapshot.PauseReason is ProcessingQueuePauseReason.LiveRecordingResponsiveMode or ProcessingQueuePauseReason.LiveRecordingOvernightAcceleration)
        {
            line1 += " · Paused by live recording";
        }

        var line2 = experience.Detail;
        if (snapshot.RushRequest is { } rushRequest)
        {
            line1 += " · ASAP active";
            var lifecycleText = string.IsNullOrWhiteSpace(rushRequest.LifecycleText)
                ? "ASAP"
                : rushRequest.LifecycleText;
            line2 = $"{line2} · {lifecycleText}: {rushRequest.Title}";
        }
        var line3 = experience.RemainingCount > 0
            ? $"Overall queue: {experience.RemainingCount} remaining · {experience.OverallEtaText}"
            : experience.OverallEtaText;

        line3 = AppendRushQueueDetail(line3, snapshot, includeAsapPrefix: false);
        return new MeetingsProcessingStripState(true, line1, line2, line3, refreshStateText);
    }

    public static ShellStatusState BuildShellStatus(
        bool hasValidModel,
        bool isRecording,
        bool micCaptureEnabled,
        bool autoDetectEnabled,
        bool updateChecksEnabled,
        bool autoInstallUpdatesEnabled,
        AppUpdateCheckResult? updateResult)
    {
        if (!hasValidModel)
        {
            return new ShellStatusState(
                "SETUP",
                "Model required",
                ShellStatusTarget.SettingsSetup,
                "Setup");
        }

        if (!micCaptureEnabled)
        {
            return new ShellStatusState(
                "MIC OFF",
                "Own voice omitted",
                ShellStatusTarget.SettingsGeneral,
                "Settings");
        }

        if ((updateResult?.Status == AppUpdateStatusKind.UpdateAvailable && !autoInstallUpdatesEnabled) ||
            updateResult?.Status == AppUpdateStatusKind.RequiresInstallerReset)
        {
            return new ShellStatusState(
                "UPDATE",
                updateResult.Status == AppUpdateStatusKind.RequiresInstallerReset
                    ? "Installer reset"
                    : "Version available",
                ShellStatusTarget.SettingsUpdates,
                "Updates");
        }

        if (!updateChecksEnabled)
        {
            return new ShellStatusState(
                "CHECKS OFF",
                "Manual only",
                ShellStatusTarget.SettingsGeneral,
                "Settings");
        }

        if (isRecording)
        {
            return new ShellStatusState(
                "RECORDING",
                "Audio live",
                ShellStatusTarget.None,
                null);
        }

        if (!autoDetectEnabled)
        {
            return new ShellStatusState(
                "MANUAL",
                "Auto-detect off",
                ShellStatusTarget.SettingsGeneral,
                "Settings");
        }

        return new ShellStatusState(
            "READY",
            "Manual or auto-detect",
            ShellStatusTarget.None,
            null);
    }

    private static bool ShouldShowProcessingQueueStatus(ProcessingQueueStatusSnapshot snapshot)
    {
        return snapshot.TotalRemainingCount > 0 ||
               snapshot.RunState is ProcessingQueueRunState.Processing or ProcessingQueueRunState.Paused or ProcessingQueueRunState.Queued;
    }

    private static string BuildCurrentStageSummary(ProcessingQueueStatusSnapshot snapshot, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(snapshot.CurrentTitle))
        {
            return snapshot.RunState == ProcessingQueueRunState.Paused
                ? "Current: waiting to resume processing."
                : "Current: waiting to start processing.";
        }

        var stageName = string.IsNullOrWhiteSpace(snapshot.CurrentStageName)
            ? "queued"
            : snapshot.CurrentStageName;
        var stageState = snapshot.CurrentStageState?.ToString().ToLowerInvariant() ?? "queued";
        var parts = new List<string>
        {
            $"Current: {snapshot.CurrentTitle}",
            $"{stageName} {stageState}",
        };

        if (snapshot.CurrentItemStartedAtUtc is { } startedAtUtc)
        {
            parts.Add($"{FormatElapsed(nowUtc - startedAtUtc)} elapsed");
        }

        if (!string.IsNullOrWhiteSpace(snapshot.CurrentStageMessage))
        {
            parts.Add(snapshot.CurrentStageMessage);
        }

        parts.Add(FormatApproximateEta(snapshot.CurrentItemEstimatedRemaining, snapshot.LastUpdatedAtUtc, nowUtc) ??
            (string.Equals(snapshot.CurrentStageName, "diarization", StringComparison.OrdinalIgnoreCase) ? "ETA learning" : "ETA unavailable"));
        return string.Join(" · ", parts);
    }

    private static string? FormatApproximateEta(
        TimeSpan? estimatedRemaining,
        DateTimeOffset snapshotUpdatedAtUtc,
        DateTimeOffset nowUtc)
    {
        if (estimatedRemaining is null)
        {
            return null;
        }

        _ = snapshotUpdatedAtUtc;
        _ = nowUtc;
        return $"ETA ~{FormatCompactDuration(estimatedRemaining.Value)}";
    }

    private static string FormatCompactDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1)
        {
            return $"{(int)duration.TotalHours}h {duration.Minutes}m";
        }

        if (duration.TotalMinutes >= 1)
        {
            return $"{Math.Max(1, (int)Math.Floor(duration.TotalMinutes))}m";
        }

        return $"{Math.Max(1, (int)Math.Ceiling(duration.TotalSeconds))}s";
    }

    private static string FormatElapsed(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        return duration.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
    }

    public static DashboardPrimaryActionState BuildDashboardPrimaryAction(
        bool hasValidModel,
        bool isRecording,
        bool savedMicCaptureEnabled,
        bool hasPendingMicCaptureChange,
        bool pendingMicCaptureEnabled,
        bool updateChecksEnabled,
        bool autoInstallUpdatesEnabled,
        AppUpdateCheckResult? updateResult)
    {
        if (!hasValidModel)
        {
            return new DashboardPrimaryActionState(
                "Set up transcription first",
                "Download or import a valid Whisper model so new recordings can be transcribed without extra cleanup later.",
                DashboardPrimaryActionTarget.Setup,
                "Open Setup");
        }

        if (!savedMicCaptureEnabled)
        {
            var body = hasPendingMicCaptureChange && pendingMicCaptureEnabled
                ? "Microphone capture is still off in the saved settings. Save Changes to turn it on for future recordings."
                : "Your own voice may be missing from recordings until microphone capture is turned back on in Settings.";
            return new DashboardPrimaryActionState(
                "Microphone capture is off",
                body,
                DashboardPrimaryActionTarget.SettingsGeneral,
                "Open Settings");
        }

        if ((updateResult?.Status == AppUpdateStatusKind.UpdateAvailable && !autoInstallUpdatesEnabled) ||
            updateResult?.Status == AppUpdateStatusKind.RequiresInstallerReset)
        {
            return new DashboardPrimaryActionState(
                updateResult.Status == AppUpdateStatusKind.RequiresInstallerReset
                    ? "A one-time installer reset is needed"
                    : "A newer app version is ready",
                updateResult.Status == AppUpdateStatusKind.RequiresInstallerReset
                    ? "Open Settings and use the latest release page to reinstall once, then future in-app updates can resume."
                    : "Open Settings and review the Updates section to install it when the app is idle.",
                DashboardPrimaryActionTarget.SettingsUpdates,
                "Review Updates");
        }

        if (!updateChecksEnabled)
        {
            return new DashboardPrimaryActionState(
                "Turn on daily update checks",
                "Enable automatic GitHub checks so the app can keep itself current and reduce manual maintenance.",
                DashboardPrimaryActionTarget.SettingsGeneral,
                "Open Settings");
        }

        if (isRecording)
        {
            return new DashboardPrimaryActionState(
                "Recording is in progress",
                "The app is already capturing audio. You can keep the current meeting title updated here while the recording runs.",
                DashboardPrimaryActionTarget.None,
                null);
        }

        return new DashboardPrimaryActionState(
            "You are ready to record",
            "Core setup looks healthy. Start from Home when you need a manual recording, or let auto-detection watch for supported meetings.",
            DashboardPrimaryActionTarget.None,
            null);
    }

    public static AppShutdownMode GetAppShutdownMode(
        bool installerRequestedShutdown,
        bool isRecording,
        bool isProcessingInProgress)
    {
        return installerRequestedShutdown && !isRecording && !isProcessingInProgress
            ? AppShutdownMode.Immediate
            : AppShutdownMode.Deferred;
    }

    public static ModelsTabSetupState BuildModelsTabTranscriptionSetupState(
        TranscriptionModelProfilePreference requestedProfile,
        TranscriptionModelProfilePreference activeProfile,
        bool hasValidModel,
        bool retryRecommended)
    {
        if (!hasValidModel)
        {
            return new ModelsTabSetupState(
                "Needs setup",
                "Transcription is not ready yet. Download Standard now, choose Higher Accuracy to try the optional larger download, or import an approved local file.",
                new ModelsTabSetupAction(
                    ModelsTabSetupActionKind.OpenTranscriptionManagement,
                    "Open Setup",
                    "Review the transcription setup section below to download Standard, try Higher Accuracy, or import an approved local file.",
                    "UseStandardTranscriptionProfileButton"));
        }

        if (retryRecommended && requestedProfile == TranscriptionModelProfilePreference.HighAccuracyDownloaded)
        {
            return new ModelsTabSetupState(
                "Standard active",
                "Higher Accuracy transcription was requested earlier, but Standard is active right now. Retry Higher Accuracy from Setup when downloads are available.",
                new ModelsTabSetupAction(
                    ModelsTabSetupActionKind.RetryHigherAccuracyTranscription,
                    "Retry Higher Accuracy",
                    "Review the transcription setup section below to retry the Higher Accuracy download. Standard remains the fallback when downloads are unavailable.",
                    "UseHighAccuracyTranscriptionProfileButton"));
        }

        var activeModelText = activeProfile switch
        {
            TranscriptionModelProfilePreference.HighAccuracyDownloaded => "Higher Accuracy transcription is active.",
            TranscriptionModelProfilePreference.Custom => "A custom transcription model is active.",
            _ => "The Standard transcription model is active.",
        };

        return new ModelsTabSetupState(
            activeProfile switch
            {
                TranscriptionModelProfilePreference.HighAccuracyDownloaded => "Higher Accuracy ready",
                TranscriptionModelProfilePreference.Custom => "Custom ready",
                _ => "Standard ready",
            },
            activeModelText,
            new ModelsTabSetupAction(
                ModelsTabSetupActionKind.OpenTranscriptionManagement,
                "Open Setup",
                "Review the transcription setup section below to switch between Standard, Higher Accuracy, or a custom imported model.",
                "UseStandardTranscriptionProfileButton"));
    }

    public static ModelsTabSetupState BuildModelsTabSpeakerLabelingSetupState(
        SpeakerLabelingModelProfilePreference requestedProfile,
        SpeakerLabelingModelProfilePreference activeProfile,
        bool isReady,
        bool retryRecommended,
        BackgroundSpeakerLabelingMode backgroundMode)
    {
        if (requestedProfile == SpeakerLabelingModelProfilePreference.Disabled)
        {
            return new ModelsTabSetupState(
                "Optional",
                "Speaker labeling is off for now. Download Standard or Higher Accuracy later when you want grouped-by-speaker output, or import an approved local bundle.",
                new ModelsTabSetupAction(
                    ModelsTabSetupActionKind.OpenSpeakerLabelingManagement,
                    "Open Setup",
                    "Review the speaker-labeling setup section below to download Standard, try Higher Accuracy, or import an approved local bundle.",
                    "UseStandardSpeakerLabelingProfileButton"));
        }

        if (!isReady)
        {
            return new ModelsTabSetupState(
                "Optional",
                "Speaker labeling is optional right now. Download Standard or Higher Accuracy when you want grouped-by-speaker output, or import an approved local bundle.",
                new ModelsTabSetupAction(
                    ModelsTabSetupActionKind.OpenSpeakerLabelingManagement,
                    "Open Setup",
                    "Review the speaker-labeling setup section below to download Standard, try Higher Accuracy, or import an approved local bundle.",
                    "UseStandardSpeakerLabelingProfileButton"));
        }

        if (backgroundMode == BackgroundSpeakerLabelingMode.Deferred)
        {
            return new ModelsTabSetupState(
                "Deferred",
                "Speaker-labeling assets are installed, but new transcripts currently publish before speaker labeling runs. Keep Deferred on managed machines to avoid endpoint prompts; choose Throttled or Inline only when you explicitly want automatic labels.",
                new ModelsTabSetupAction(
                    ModelsTabSetupActionKind.OpenSpeakerLabelingManagement,
                    "Review mode",
                    "Review the run mode below before enabling automatic speaker labeling.",
                    "SetupSpeakerLabelingRunModeComboBox"));
        }

        if (retryRecommended && requestedProfile == SpeakerLabelingModelProfilePreference.HighAccuracyDownloaded)
        {
            return new ModelsTabSetupState(
                "Standard active",
                "Higher Accuracy speaker labeling was requested earlier, but Standard is active right now. Retry Higher Accuracy from Setup when downloads are available.",
                new ModelsTabSetupAction(
                    ModelsTabSetupActionKind.RetryHigherAccuracySpeakerLabeling,
                    "Retry Higher Accuracy",
                    "Review the speaker-labeling setup section below to retry the Higher Accuracy bundle. Standard remains the fallback when downloads are unavailable.",
                    "UseHighAccuracySpeakerLabelingProfileButton"));
        }

        var configuredPathText = activeProfile switch
        {
            SpeakerLabelingModelProfilePreference.HighAccuracyDownloaded => "Higher Accuracy speaker labeling is active.",
            SpeakerLabelingModelProfilePreference.Custom => "A custom speaker-labeling bundle is active.",
            SpeakerLabelingModelProfilePreference.Disabled => "Speaker labeling is turned off for now.",
            _ => "The Standard speaker-labeling bundle is active.",
        };

        return new ModelsTabSetupState(
            activeProfile switch
            {
                SpeakerLabelingModelProfilePreference.HighAccuracyDownloaded => "Higher Accuracy ready",
                SpeakerLabelingModelProfilePreference.Custom => "Custom ready",
                SpeakerLabelingModelProfilePreference.Disabled => "Optional",
                _ => "Standard ready",
            },
            configuredPathText,
            new ModelsTabSetupAction(
                ModelsTabSetupActionKind.OpenSpeakerLabelingManagement,
                "Open Setup",
                "Review the speaker-labeling setup section below to switch between Standard, Higher Accuracy, or a custom imported bundle.",
                "UseStandardSpeakerLabelingProfileButton"));
    }

    public static BackgroundSpeakerLabelingMode ResolveBackgroundSpeakerLabelingModeAfterProfileSelection(
        BackgroundSpeakerLabelingMode currentMode,
        SpeakerLabelingModelProfilePreference requestedProfile)
    {
        _ = requestedProfile;
        return currentMode;
    }

    public static AppConfig PromotePendingUpdateToInstalledReleaseMetadata(AppConfig config, string currentVersion)
    {
        return config with
        {
            InstalledReleaseVersion = string.IsNullOrWhiteSpace(currentVersion)
                ? config.InstalledReleaseVersion
                : currentVersion,
            InstalledReleasePublishedAtUtc = config.PendingUpdatePublishedAtUtc ?? config.InstalledReleasePublishedAtUtc,
            InstalledReleaseAssetSizeBytes = config.PendingUpdateAssetSizeBytes ?? config.InstalledReleaseAssetSizeBytes,
            PendingUpdateZipPath = string.Empty,
            PendingUpdateVersion = string.Empty,
            PendingUpdatePublishedAtUtc = null,
            PendingUpdateAssetSizeBytes = null,
            PendingUpdateInstallWhenIdleRequested = false,
        };
    }

    public static bool IsPendingUpdateAlreadyInstalled(AppConfig config, string currentVersion)
    {
        return IsPendingUpdateAlreadyInstalled(
            config,
            new AppUpdateLocalState(
                currentVersion,
                string.IsNullOrWhiteSpace(config.InstalledReleaseVersion)
                    ? currentVersion
                    : config.InstalledReleaseVersion,
                config.InstalledReleasePublishedAtUtc,
                config.InstalledReleaseAssetSizeBytes));
    }

    public static bool IsPendingUpdateAlreadyInstalled(AppConfig config, AppUpdateLocalState localState)
    {
        if (string.IsNullOrWhiteSpace(config.PendingUpdateVersion) ||
            string.IsNullOrWhiteSpace(localState.CurrentVersion) ||
            !string.Equals(config.PendingUpdateVersion, localState.CurrentVersion, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (config.PendingUpdatePublishedAtUtc.HasValue &&
            localState.InstalledReleasePublishedAtUtc != config.PendingUpdatePublishedAtUtc.Value)
        {
            return false;
        }

        if (config.PendingUpdateAssetSizeBytes.HasValue &&
            localState.InstalledReleaseAssetSizeBytes != config.PendingUpdateAssetSizeBytes.Value)
        {
            return false;
        }

        return true;
    }

    public static string BuildAutoInstallUpdatesHint(bool updateChecksEnabled)
    {
        return updateChecksEnabled
            ? "If enabled, the app will install newer releases automatically once recording and background processing are idle."
            : "Turn on daily GitHub checks first. Automatic install only works after update checks are enabled.";
    }

    public static UpdateInstallActionState BuildUpdateInstallActionState(
        bool hasDownloadableUpdate,
        bool isAnyUpdateActionBusy,
        bool isRecording,
        bool isProcessingInProgress,
        bool queuedInstallWhenIdleRequested)
    {
        const string installButtonText = "Install Available Update";
        const string queueButtonText = "Queue Install When Idle";
        const string queuedButtonText = "Install Queued";
        const string overrideButtonText = "Install Now Anyway";

        if (isAnyUpdateActionBusy)
        {
            return new UpdateInstallActionState(
                installButtonText,
                false,
                "Working on the current update task. The install controls will unlock again when it finishes.",
                false,
                overrideButtonText,
                false);
        }

        if (!hasDownloadableUpdate)
        {
            return new UpdateInstallActionState(
                installButtonText,
                false,
                "Run Check Now to compare this installation with the latest GitHub release.",
                false,
                overrideButtonText,
                false);
        }

        if (isRecording)
        {
            return new UpdateInstallActionState(
                installButtonText,
                false,
                "Stop the active recording before installing an update.",
                false,
                overrideButtonText,
                false);
        }

        if (isProcessingInProgress)
        {
            return queuedInstallWhenIdleRequested
                ? new UpdateInstallActionState(
                    queuedButtonText,
                    false,
                    "The update ZIP is already downloaded and queued. It will install automatically once background processing is idle. Choose Install Now Anyway to stop background processing now; it will resume on next launch.",
                    true,
                    overrideButtonText,
                    true)
                : new UpdateInstallActionState(
                    queueButtonText,
                    true,
                    "Background processing is active. Queue Install When Idle to download the update now and install it automatically once background processing is idle.",
                    false,
                    overrideButtonText,
                    false);
        }

        return new UpdateInstallActionState(
            installButtonText,
            true,
            "The app is idle and can install this update now.",
            false,
            overrideButtonText,
            false);
    }

    public static ConfigDependencyState BuildConfigDependencyState(
        bool updateChecksEnabled,
        bool autoDetectEnabled,
        bool savedMicCaptureEnabled,
        bool pendingMicCaptureEnabled,
        bool isRecording)
    {
        var hasPendingMicCaptureChange = savedMicCaptureEnabled != pendingMicCaptureEnabled;

        return new ConfigDependencyState(
            AutoInstallUpdatesEnabled: updateChecksEnabled,
            AutoInstallUpdatesHint: BuildAutoInstallUpdatesHint(updateChecksEnabled),
            AutoDetectTuningEnabled: autoDetectEnabled,
            AutoDetectSettingsHint: BuildAutoDetectSettingsHint(autoDetectEnabled),
            MicCaptureWarning: BuildMicCaptureWarning(
                savedMicCaptureEnabled,
                isRecording,
                hasPendingMicCaptureChange,
                pendingMicCaptureEnabled),
            MicCapturePendingBadgeText: BuildMicCapturePendingBadgeText(
                savedMicCaptureEnabled,
                hasPendingMicCaptureChange,
                pendingMicCaptureEnabled));
    }

    public static string? GetPreferredRemoteModelSelectionFileName(
        IReadOnlyList<WhisperRemoteModelAsset> remoteModels,
        string? previouslySelectedFileName)
    {
        if (remoteModels.Count == 0)
        {
            return null;
        }

        var normalizedPreviousSelection = NormalizeText(previouslySelectedFileName);
        if (!string.IsNullOrWhiteSpace(normalizedPreviousSelection))
        {
            var matchingModel = remoteModels.FirstOrDefault(model =>
                string.Equals(
                    NormalizeText(model.FileName),
                    normalizedPreviousSelection,
                    StringComparison.OrdinalIgnoreCase));
            if (matchingModel is not null)
            {
                return matchingModel.FileName;
            }
        }

        return remoteModels.FirstOrDefault(model => model.IsRecommended)?.FileName ??
            remoteModels[0].FileName;
    }

    public static string BuildAutoDetectSettingsHint(bool autoDetectEnabled)
    {
        return autoDetectEnabled
            ? "The audio threshold and stop timeout below apply immediately while auto-detection is on."
            : "Auto-detection is off, so the threshold and timeout fields below are ignored until you turn it back on.";
    }

    public static string BuildDetectionSummary(DetectionDecision? decision, bool autoDetectEnabled)
    {
        if (decision is null)
        {
            return autoDetectEnabled
                ? "No meeting detected."
                : "Auto-detection is off. Start manually or turn it back on.";
        }

        var platformName = GetPlatformName(decision.Platform);
        if (!decision.ShouldKeepRecording)
        {
            return $"{platformName} is open, but the current window is not an active meeting and should not trigger recording.";
        }

        if (!decision.ShouldStart)
        {
            return $"Possible {platformName} meeting '{decision.SessionTitle}' detected, but no active system audio was observed yet.";
        }

        return $"Detected {platformName} meeting '{decision.SessionTitle}' with confidence {decision.Confidence:P0}.";
    }

    public static string BuildRecordingControlsHint(
        bool isRecording,
        bool isRecordingTransitionInProgress,
        bool isUpdateInstallInProgress)
    {
        if (isUpdateInstallInProgress)
        {
            return "Recording controls are temporarily disabled while an update is being installed.";
        }

        if (isRecordingTransitionInProgress)
        {
            return isRecording
                ? "The app is finishing the current recording action."
                : "The app is switching recording state.";
        }

        return isRecording
            ? "Recording is active. Stop when you're ready to finish this session."
            : "Start manually here, or wait for supported auto-detection.";
    }

    public static string BuildDeferredUpdateInstallMessage(string blockReason, string downloadedPath)
    {
        var safeBlockReason = string.IsNullOrWhiteSpace(blockReason)
            ? "The app became busy before the installer handoff could finish."
            : blockReason.Trim();
        var safeDownloadedPath = string.IsNullOrWhiteSpace(downloadedPath)
            ? "the downloaded update ZIP"
            : $"'{downloadedPath}'";

        return
            $"{safeBlockReason} The update ZIP is already downloaded to {safeDownloadedPath}. " +
            "Finish the current recording or background work and try Install Update again. " +
            "If you want the update to apply right away, restarting the app is a safe next step.";
    }

    public static string BuildQueuedUpdateInstallMessage(string versionLabel, string downloadedPath)
    {
        var safeVersionLabel = string.IsNullOrWhiteSpace(versionLabel)
            ? "this update"
            : versionLabel.Trim();
        var safeDownloadedPath = string.IsNullOrWhiteSpace(downloadedPath)
            ? "the downloaded update ZIP"
            : $"'{downloadedPath}'";

        return
            $"Queued update {safeVersionLabel}. The ZIP is already downloaded to {safeDownloadedPath} and will install automatically once background processing is idle. " +
            "If you need it right away, choose Install Now Anyway to stop background processing; it will resume on next launch.";
    }

    public static string BuildRecordingStoppedMessage(bool processingQueued)
    {
        return processingQueued
            ? "Recording stopped. Transcript processing is continuing in the background."
            : "Recording stopped. Processing is deferred until the next app launch.";
    }

    public static string BuildMicCaptureWarning(
        bool savedMicCaptureEnabled,
        bool isRecording,
        bool hasPendingMicCaptureChange = false,
        bool pendingMicCaptureEnabled = false)
    {
        if (!hasPendingMicCaptureChange)
        {
            if (savedMicCaptureEnabled)
            {
                return string.Empty;
            }

            return isRecording
                ? "Microphone capture is off, so this recording may miss your voice. Turn it back on in Config from now on."
                : "Microphone capture is off, so your voice may be missing from the next recording. Turn it back on in Config if you want both sides captured.";
        }

        if (!savedMicCaptureEnabled && pendingMicCaptureEnabled)
        {
            return isRecording
                ? "Microphone capture is still off in the saved config, so this recording may miss your voice. Save Config to turn it on from now on."
                : "Microphone capture is still off in the saved config. Save Config to turn it on for future recordings.";
        }

        if (savedMicCaptureEnabled && !pendingMicCaptureEnabled)
        {
            return string.Empty;
        }

        return isRecording
            ? "Microphone capture is still on in the saved config for this recording. Save Config to turn it off from now on."
            : "Microphone capture is still on in the saved config. Save Config if you want future recordings to stop capturing your microphone.";
    }

    public static string BuildMicCapturePendingBadgeText(
        bool savedMicCaptureEnabled,
        bool hasPendingMicCaptureChange,
        bool pendingMicCaptureEnabled)
    {
        if (!hasPendingMicCaptureChange)
        {
            return string.Empty;
        }

        if (!savedMicCaptureEnabled && pendingMicCaptureEnabled)
        {
            return "Unsaved: will turn on after Save Config";
        }

        if (savedMicCaptureEnabled && !pendingMicCaptureEnabled)
        {
            return "Unsaved: will turn off after Save Config";
        }

        return string.Empty;
    }

    public static bool ShouldPromptToEnableMicCapture(
        bool micCaptureEnabled,
        bool isRecording,
        bool hasDetectedMicrophoneActivity,
        bool alreadyPromptedForSession)
    {
        return !micCaptureEnabled &&
               isRecording &&
               hasDetectedMicrophoneActivity &&
               !alreadyPromptedForSession;
    }

    public static string BuildEnableMicCapturePromptMessage(string? sessionTitle)
    {
        var safeSessionTitle = string.IsNullOrWhiteSpace(sessionTitle)
            ? "this recording"
            : $"'{sessionTitle.Trim()}'";

        return
            $"Meeting Recorder detected live microphone activity during {safeSessionTitle}, but microphone capture is currently turned off. " +
            "Your voice may be missing from this recording. Do you want to turn microphone capture on from now on for this recording and keep it on for later recordings?";
    }

    public static bool ShouldAutoPromoteActiveMeetingTitle(
        MeetingPlatform activePlatform,
        string currentDetectedTitle,
        string currentEditorTitle,
        string proposedTitle,
        bool proposalCameFromCalendarFallback)
    {
        var normalizedCurrentTitle = NormalizeText(currentDetectedTitle);
        var normalizedCurrentEditorTitle = NormalizeText(currentEditorTitle);
        var normalizedProposedTitle = NormalizeText(proposedTitle);

        if (string.IsNullOrWhiteSpace(normalizedCurrentTitle) ||
            string.IsNullOrWhiteSpace(normalizedCurrentEditorTitle) ||
            string.IsNullOrWhiteSpace(normalizedProposedTitle))
        {
            return false;
        }

        if (!string.Equals(normalizedCurrentEditorTitle, normalizedCurrentTitle, StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(normalizedCurrentTitle, normalizedProposedTitle, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!IsGenericMeetingTitle(activePlatform, normalizedCurrentTitle))
        {
            return false;
        }

        return proposalCameFromCalendarFallback ||
            !IsGenericMeetingTitle(activePlatform, normalizedProposedTitle);
    }

    public static bool TryParseMeetingSplitPoint(
        string? text,
        TimeSpan? duration,
        out TimeSpan splitPoint,
        out string errorMessage)
    {
        splitPoint = TimeSpan.Zero;

        if (duration is not { } totalDuration || totalDuration <= TimeSpan.FromSeconds(2))
        {
            errorMessage = "This meeting does not have enough readable audio duration to split yet.";
            return false;
        }

        if (!TryParseClockText(text, out splitPoint))
        {
            errorMessage = "Enter a split point as seconds, mm:ss, or hh:mm:ss.";
            return false;
        }

        var minimumSplitPoint = TimeSpan.FromSeconds(1);
        var maximumSplitPoint = totalDuration - TimeSpan.FromSeconds(1);
        if (splitPoint < minimumSplitPoint || splitPoint > maximumSplitPoint)
        {
            errorMessage =
                $"Enter a split point between {FormatMeetingSplitPoint(minimumSplitPoint)} and {FormatMeetingSplitPoint(maximumSplitPoint)}.";
            splitPoint = TimeSpan.Zero;
            return false;
        }

        errorMessage = string.Empty;
        return true;
    }

    public static string FormatMeetingSplitPoint(TimeSpan value)
    {
        var clamped = value < TimeSpan.Zero ? TimeSpan.Zero : value;
        var wholeSeconds = TimeSpan.FromSeconds(Math.Floor(clamped.TotalSeconds));
        return wholeSeconds.TotalHours >= 1
            ? wholeSeconds.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)
            : wholeSeconds.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }

    public static TimeSpan GetSuggestedMeetingSplitPoint(TimeSpan duration)
    {
        if (duration <= TimeSpan.FromSeconds(2))
        {
            return TimeSpan.Zero;
        }

        var midpointSeconds = Math.Floor(duration.TotalSeconds / 2d);
        var minimumSeconds = 1d;
        var maximumSeconds = Math.Floor(duration.TotalSeconds) - 1d;
        var clampedSeconds = Math.Clamp(midpointSeconds, minimumSeconds, maximumSeconds);
        return TimeSpan.FromSeconds(clampedSeconds);
    }

    public static string BuildMeetingSplitPreview(TimeSpan duration, TimeSpan splitPoint)
    {
        if (duration <= TimeSpan.Zero)
        {
            return "Part-length preview will appear here once a valid meeting is selected.";
        }

        var firstPart = splitPoint < TimeSpan.Zero ? TimeSpan.Zero : splitPoint;
        if (firstPart > duration)
        {
            firstPart = duration;
        }

        var secondPart = duration - firstPart;
        return $"Part 1: {FormatMeetingSplitPoint(firstPart)} | Part 2: {FormatMeetingSplitPoint(secondPart)}";
    }

    public static bool HasPendingMeetingRename(string? currentTitle, string? editedTitle)
    {
        var normalizedEditedTitle = NormalizeText(editedTitle);
        if (string.IsNullOrWhiteSpace(normalizedEditedTitle))
        {
            return false;
        }

        return !string.Equals(
            NormalizeText(currentTitle),
            normalizedEditedTitle,
            StringComparison.Ordinal);
    }

    public static bool IsValidPermanentDeleteConfirmationText(string? confirmationText)
    {
        return string.Equals(confirmationText, "DELETE", StringComparison.Ordinal);
    }

    public static MeetingSessionManifest BuildQueuedMeetingReprocessingManifest(
        MeetingSessionManifest manifest,
        DateTimeOffset now,
        string transcriptionQueuedMessage,
        bool forceSpeakerLabeling,
        bool forceTranscription = false)
    {
        return manifest with
        {
            State = SessionState.Queued,
            ErrorSummary = null,
            ProcessingOverrides = BuildReprocessingOverrides(
                manifest.ProcessingOverrides,
                forceSpeakerLabeling,
                forceTranscription),
            TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Queued, now, transcriptionQueuedMessage),
            DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.NotStarted, now, null),
            PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.NotStarted, now, null),
        };
    }

    public static MeetingSessionManifest BuildQueuedPublishedSpeakerLabelManifest(
        MeetingSessionManifest manifest, DateTimeOffset now, string publishedAudioPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publishedAudioPath);
        var queued = BuildQueuedMeetingReprocessingManifest(manifest, now, "Existing published transcript is ready.",
            forceSpeakerLabeling: true, forceTranscription: false);
        return queued with
        {
            MergedAudioPath = publishedAudioPath,
            TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Succeeded, now, null),
            DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.Queued, now, null),
            PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Succeeded, now, null),
        };
    }

    public static MeetingInspectorState BuildMeetingInspectorState(
        MeetingOutputRecord meeting,
        IReadOnlyList<MeetingCleanupRecommendation> recommendations,
        CultureInfo? culture = null,
        TimeZoneInfo? localTimeZone = null,
        MeetingPrimaryRecommendation? primaryRecommendation = null)
    {
        var attendeeNames = meeting.Attendees
            .Select(attendee => attendee.Name.Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var displayedAttendeeNames = meeting.KeyAttendees is { Count: > 0 }
            ? meeting.KeyAttendees
                .Select(MeetingMetadataNameMatcher.NormalizeDisplayName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : attendeeNames;
        var recommendationBadges = primaryRecommendation is not null
            ? new[] { primaryRecommendation.IsDismissed ? "Recommendation dismissed" : primaryRecommendation.Label }
            : recommendations
                .Select(recommendation => BuildMeetingCleanupActionLabel(recommendation.Action))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

        return new MeetingInspectorState(
            meeting.Title,
            FormatMeetingWorkspaceStartedAt(meeting.StartedAtUtc, culture, localTimeZone),
            FormatMeetingInspectorDuration(meeting.Duration),
            meeting.Platform.ToString(),
            MeetingOutputStatusResolver.ResolveDisplayStatus(meeting),
            string.IsNullOrWhiteSpace(meeting.TranscriptionModelFileName)
                ? "Not recorded"
                : meeting.TranscriptionModelFileName,
            meeting.HasSuspiciousSpeakerLabels
                ? "Speaker labels need repair."
                : meeting.HasSpeakerLabels
                ? "Speaker labels are present."
                : "Speaker labels are missing.",
            displayedAttendeeNames,
            recommendationBadges)
        {
            ProjectName = NormalizeText(meeting.ProjectName),
            DetectedAudioSourceSummary = BuildDetectedAudioSourceSummary(meeting.DetectedAudioSource),
            CaptureDiagnosticsSummary = BuildCaptureDiagnosticsSummary(meeting.LoopbackCaptureSegments, meeting.CaptureTimeline),
        };
    }

    public static MeetingDetailWindowState BuildMeetingDetailWindowState(
        MeetingOutputRecord meeting,
        IReadOnlyList<MeetingCleanupRecommendation> recommendations,
        MeetingTranscriptReaderResult transcript,
        bool canOpenAudio,
        bool canOpenTranscript,
        bool canRegenerateTranscript,
        bool canAddSpeakerLabels,
        bool canProcessAsap,
        bool isSelectedMeetingAsap,
        CultureInfo? culture = null,
        TimeZoneInfo? localTimeZone = null,
        SummaryProviderConfigurationState? summaryProviderConfiguration = null,
        bool isGeneratingSummary = false,
        MeetingPrimaryRecommendation? primaryRecommendation = null)
    {
        var inspectorState = BuildMeetingInspectorState(
            meeting,
            recommendations,
            culture,
            localTimeZone,
            primaryRecommendation);
        var subtitleParts = new[]
        {
            inspectorState.Platform,
            inspectorState.StartedAtUtc,
            inspectorState.Duration,
        }.Where(part => !string.IsNullOrWhiteSpace(part) && !string.Equals(part, "Unknown", StringComparison.Ordinal))
            .ToArray();

        return new MeetingDetailWindowState(
            inspectorState.Title,
            string.Join(" | ", subtitleParts),
            inspectorState.StartedAtUtc,
            inspectorState.Duration,
            inspectorState.Platform,
            inspectorState.Status,
            string.IsNullOrWhiteSpace(inspectorState.ProjectName) ? "None" : inspectorState.ProjectName,
            inspectorState.TranscriptionModelFileName,
            inspectorState.SpeakerLabelState,
            inspectorState.AttendeeNames,
            inspectorState.RecommendationBadges,
            inspectorState.DetectedAudioSourceSummary,
            inspectorState.CaptureDiagnosticsSummary,
            BuildMeetingDetailSummaryState(
                transcript,
                summaryProviderConfiguration ?? new SummaryProviderConfigurationState(
                    false,
                    MeetingSummaryProviderPreference.LocalThenOpenAi,
                    false),
                isGeneratingSummary,
                culture,
                localTimeZone),
            transcript,
            CanOpenAudio: canOpenAudio,
            CanOpenTranscript: canOpenTranscript,
            CanRegenerateTranscript: canRegenerateTranscript,
            CanReTranscribeWithDifferentModel: canRegenerateTranscript,
            CanAddSpeakerLabels: canAddSpeakerLabels,
            SpeakerLabelActionLabel: meeting.HasSuspiciousSpeakerLabels ? "Repair Speaker Labels" : "Add Speaker Labels",
            CanProcessAsap: canProcessAsap && !isSelectedMeetingAsap,
            CanClearAsap: isSelectedMeetingAsap,
            CanSplit: meeting.Duration is { } duration && duration > TimeSpan.FromSeconds(2),
            CanArchive: true,
            CanDeletePermanently: true);
    }

    private static MeetingDetailSummaryState BuildMeetingDetailSummaryState(
        MeetingTranscriptReaderResult transcript,
        SummaryProviderConfigurationState providerConfiguration,
        bool isGeneratingSummary,
        CultureInfo? culture,
        TimeZoneInfo? localTimeZone)
    {
        if (transcript.SummarizationStatus?.State == StageExecutionState.Succeeded &&
            transcript.Summary is { } summary)
        {
            var currentTranscriptFingerprint = MeetingSummaryTranscriptFingerprint.Compute(transcript.StructuredSegments);
            var currentAttributionFingerprint = MeetingSummaryAttributionStateResolver.ComputeAttributionFingerprint(
                currentTranscriptFingerprint,
                transcript.StructuredSegments);
            var generatedSnapshot = string.IsNullOrWhiteSpace(summary.AttributionFingerprint)
                ? null
                : new MeetingSummaryAttributionSnapshot(
                    summary.TranscriptFingerprint,
                    summary.AttributionFingerprint,
                    summary.AttributionSchemaVersion);
            var attributionState = MeetingSummaryAttributionStateResolver.Resolve(new(
                HasSummary: true,
                IsGenerating: false,
                HasFailed: false,
                CurrentTranscriptFingerprint: currentTranscriptFingerprint,
                CurrentAttributionFingerprint: currentAttributionFingerprint,
                GeneratedSnapshot: generatedSnapshot));
            var generatedSummaryExperience = SummaryExperienceResolver.Resolve(new SummaryExperienceInput(
                providerConfiguration.IsEnabled
                    ? MeetingSummaryGenerationMode.Enabled
                    : MeetingSummaryGenerationMode.Disabled,
                providerConfiguration.Preference,
                providerConfiguration.HasOpenAiKey,
                providerConfiguration.HostedConsentVersion));
            var warningParts = new[]
            {
                attributionState.State == MeetingSummaryAttributionState.Current ? null : attributionState.Explanation,
                summary.Provider.FallbackUsed ? "A configured fallback route produced this summary." : null,
            }.Where(part => !string.IsNullOrWhiteSpace(part));
            return new MeetingDetailSummaryState(
                MeetingDetailSummaryStatus.Generated,
                attributionState.Explanation,
                summary.Overview,
                summary.KeyPoints,
                summary.Decisions,
                summary.ActionItems,
                summary.RisksAndOpenQuestions,
                "Summary route recorded with this meeting.",
                FormatSummaryGeneratedAt(summary.GeneratedAtUtc, culture, localTimeZone),
                string.Join(" ", warningParts),
                ShowGeneratedContent: true,
                CanConfigure: true,
                CanGenerate: attributionState.CanRegenerate && generatedSummaryExperience.CanGenerate,
                CanRetry: false,
                IsHistoric: attributionState.State != MeetingSummaryAttributionState.Current);
        }

        if (isGeneratingSummary)
        {
            var copy = UserActionCopyResolver.Resolve(UserActionIntent.GenerateSummary);
            return EmptySummaryState(
                MeetingDetailSummaryStatus.InProgress,
                copy.ProgressText,
                canConfigure: false,
                canGenerate: false,
                canRetry: false);
        }

        var summaryExperience = SummaryExperienceResolver.Resolve(new SummaryExperienceInput(
            providerConfiguration.IsEnabled
                ? MeetingSummaryGenerationMode.Enabled
                : MeetingSummaryGenerationMode.Disabled,
            providerConfiguration.Preference,
            providerConfiguration.HasOpenAiKey,
            providerConfiguration.HostedConsentVersion));

        if (!providerConfiguration.IsEnabled)
        {
            return CreateBlockedSummaryState(
                MeetingDetailSummaryStatus.Disabled,
                UserActionBlockedReasonKind.SummaryDisabled,
                canRetry: false);
        }

        if (!summaryExperience.CanGenerate)
        {
            var reason = summaryExperience.RequiresHostedConsent
                ? UserActionBlockedReasonKind.HostedSummaryConsentRequired
                : UserActionBlockedReasonKind.SummaryProviderNotConfigured;
            return CreateBlockedSummaryState(
                MeetingDetailSummaryStatus.Unconfigured,
                reason,
                canRetry: false);
        }

        if (!transcript.HasStructuredJson || transcript.StructuredSegments.Count == 0)
        {
            return CreateBlockedSummaryState(
                MeetingDetailSummaryStatus.Unavailable,
                UserActionBlockedReasonKind.TranscriptUnavailable,
                canRetry: false);
        }

        if (transcript.SummarizationStatus?.State == StageExecutionState.Failed)
        {
            return CreateBlockedSummaryState(
                MeetingDetailSummaryStatus.Failed,
                UserActionBlockedReasonKind.OperationFailed,
                canRetry: true);
        }

        var generateCopy = UserActionCopyResolver.Resolve(UserActionIntent.GenerateSummary);
        return EmptySummaryState(
            MeetingDetailSummaryStatus.Unavailable,
            generateCopy.HelperText,
            canConfigure: true,
            canGenerate: true,
            canRetry: false);
    }

    private static MeetingDetailSummaryState CreateBlockedSummaryState(
        MeetingDetailSummaryStatus status,
        UserActionBlockedReasonKind reason,
        bool canRetry)
    {
        var copy = UserActionCopyResolver.Resolve(
            canRetry ? UserActionIntent.RetrySummary : UserActionIntent.GenerateSummary,
            reason);
        return EmptySummaryState(
            status,
            copy.BlockedText,
            canConfigure: true,
            canGenerate: false,
            canRetry: canRetry);
    }

    private static MeetingDetailSummaryState EmptySummaryState(
        MeetingDetailSummaryStatus status,
        string statusText,
        bool canConfigure,
        bool canGenerate,
        bool canRetry)
    {
        return new MeetingDetailSummaryState(
            status,
            statusText,
            Overview: null,
            KeyPoints: Array.Empty<string>(),
            Decisions: Array.Empty<string>(),
            ActionItems: Array.Empty<MeetingSummaryActionItem>(),
            RisksAndOpenQuestions: Array.Empty<string>(),
            ProviderText: string.Empty,
            GeneratedAtText: string.Empty,
            WarningText: string.Empty,
            ShowGeneratedContent: false,
            CanConfigure: canConfigure,
            CanGenerate: canGenerate,
            CanRetry: canRetry);
    }

    private static string FormatSummaryGeneratedAt(
        DateTimeOffset generatedAtUtc,
        CultureInfo? culture,
        TimeZoneInfo? localTimeZone)
    {
        var displayCulture = culture ?? CultureInfo.CurrentCulture;
        var displayTimeZone = localTimeZone ?? TimeZoneInfo.Local;
        var local = TimeZoneInfo.ConvertTime(generatedAtUtc, displayTimeZone);
        return local.ToString("g", displayCulture);
    }

    public static string BuildDetectedAudioSourceSummary(DetectedAudioSource? audioSource)
    {
        if (audioSource is null || string.IsNullOrWhiteSpace(audioSource.AppName))
        {
            return "Not captured.";
        }

        var targetTitle = !string.IsNullOrWhiteSpace(audioSource.BrowserTabTitle)
            ? audioSource.BrowserTabTitle.Trim()
            : !string.IsNullOrWhiteSpace(audioSource.WindowTitle)
                ? audioSource.WindowTitle.Trim()
                : null;
        var confidenceLabel = audioSource.Confidence.ToString();

        return string.IsNullOrWhiteSpace(targetTitle)
            ? $"{audioSource.AppName.Trim()} ({confidenceLabel} confidence)"
            : $"{audioSource.AppName.Trim()} from '{targetTitle}' ({confidenceLabel} confidence)";
    }

    public static string BuildCaptureDiagnosticsSummary(
        IReadOnlyList<LoopbackCaptureSegment>? loopbackCaptureSegments,
        IReadOnlyList<CaptureTimelineEntry>? captureTimeline)
    {
        var hasSegments = loopbackCaptureSegments is { Count: > 0 };
        var hasTimeline = captureTimeline is { Count: > 0 };
        if (!hasSegments && !hasTimeline)
        {
            return "No capture diagnostics were recorded.";
        }

        var lines = new List<string>();
        if (hasSegments)
        {
            var lastSegment = loopbackCaptureSegments![^1];
            lines.Add($"Final loopback endpoint: {lastSegment.EndpointName} ({lastSegment.EndpointRole}).");
        }

        if (hasTimeline)
        {
            foreach (var entry in captureTimeline!.TakeLast(3))
            {
                lines.Add(entry.Summary);
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    public static MeetingContextActionState BuildMeetingContextActionState(
        int selectedMeetingCount,
        bool hasFocusedMeeting,
        bool canOpenAudio,
        bool canOpenTranscript,
        bool hasRecommendedAction,
        bool canRegenerateTranscript,
        bool canAddSpeakerLabels,
        bool canProcessAsap,
        bool isSelectedMeetingAsap,
        bool isBusy)
    {
        var isSingleSelection = selectedMeetingCount == 1;
        var isMultiSelection = selectedMeetingCount > 1;
        var canUseSingleMeetingActions = hasFocusedMeeting && isSingleSelection && !isBusy;
        var canUseBulkActions = isMultiSelection && !isBusy;

        return new MeetingContextActionState(
            ShowSingleMeetingActionGroup: isSingleSelection,
            ShowBulkMeetingActionGroup: isMultiSelection,
            CanOpenAudio: canUseSingleMeetingActions && canOpenAudio,
            CanOpenTranscript: canUseSingleMeetingActions && canOpenTranscript,
            CanOpenContainingFolder: canUseSingleMeetingActions && (canOpenAudio || canOpenTranscript),
            CanCopyAudioPath: canUseSingleMeetingActions && canOpenAudio,
            CanCopyTranscriptPath: canUseSingleMeetingActions && canOpenTranscript,
            CanApplyRecommendedAction: canUseSingleMeetingActions && hasRecommendedAction,
            CanRename: canUseSingleMeetingActions,
            CanSuggestTitle: canUseSingleMeetingActions,
            CanRegenerateTranscript: canUseSingleMeetingActions && canRegenerateTranscript,
            CanReTranscribeWithDifferentModel: canUseSingleMeetingActions && canRegenerateTranscript,
            CanAddSpeakerLabels: canUseSingleMeetingActions && canAddSpeakerLabels,
            CanProcessAsap: canUseSingleMeetingActions && canProcessAsap && !isSelectedMeetingAsap,
            CanClearAsap: canUseSingleMeetingActions && isSelectedMeetingAsap,
            CanSplit: canUseSingleMeetingActions,
            CanArchive: canUseSingleMeetingActions,
            CanDeletePermanently: canUseSingleMeetingActions,
            CanApplyRecommendationsForSelection: canUseBulkActions && hasRecommendedAction,
            CanMergeSelected: canUseBulkActions && selectedMeetingCount >= 2,
            CanReTranscribeSelectedWithModel: canUseBulkActions,
            CanAddSpeakerLabelsToSelected: canUseBulkActions && canAddSpeakerLabels,
            CanArchiveSelected: canUseBulkActions,
            CanDeleteSelectedPermanently: canUseBulkActions);
    }

    private static string AppendRushQueueDetail(
        string baseText,
        ProcessingQueueStatusSnapshot snapshot,
        bool includeAsapPrefix)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(baseText))
        {
            parts.Add(baseText);
        }

        if (!string.IsNullOrWhiteSpace(snapshot.BackgroundPolicyStatusText))
        {
            parts.Add(snapshot.BackgroundPolicyStatusText);
        }

        if (snapshot.RushRequest is not { } rushRequest)
        {
            return string.Join(" · ", parts);
        }

        var lifecycleText = string.IsNullOrWhiteSpace(rushRequest.LifecycleText)
            ? "ASAP queued to run next"
            : rushRequest.LifecycleText;
        parts.Add(includeAsapPrefix
            ? string.IsNullOrWhiteSpace(rushRequest.LifecycleText)
                ? $"ASAP: {rushRequest.Title}"
                : $"{lifecycleText} · {rushRequest.Title}"
            : lifecycleText);
        if (snapshot.IsRushPauseBypassActive)
        {
            parts.Add("ignoring recording pause");
        }

        if (snapshot.HasPreemptedItem)
        {
            parts.Add("interrupted work requeued");
        }

        return string.Join(" · ", parts);
    }

    public static MeetingWorkspaceToolState BuildMeetingWorkspaceToolState(
        int selectedMeetingCount,
        bool hasSpeakerLabels,
        bool hasCleanupRecommendations)
    {
        var isSingleSelection = selectedMeetingCount == 1;
        var isMultiSelection = selectedMeetingCount > 1;

        return new MeetingWorkspaceToolState(
            ShowCleanupTray: hasCleanupRecommendations,
            ShowWorkspaceTools: selectedMeetingCount > 0,
            ShowProjectTool: selectedMeetingCount > 0,
            ShowSingleMeetingActions: isSingleSelection,
            ShowMultiMeetingActions: isMultiSelection,
            ShowTitleAndTranscriptTool: isSingleSelection,
            ShowSplitTool: isSingleSelection,
            ShowMergeTool: isMultiSelection,
            ShowSpeakerLabelsTool: isSingleSelection && hasSpeakerLabels);
    }

    public static MeetingSelectionCommandState BuildMeetingSelectionCommandState(
        int selectedMeetingCount,
        bool hasFocusedMeeting,
        bool canOpenAudio,
        bool canOpenTranscript,
        bool hasCleanupRecommendations,
        bool isBusy)
    {
        var isSingleSelection = selectedMeetingCount == 1;
        var isMultiSelection = selectedMeetingCount > 1;
        var canUseSingleCommands = hasFocusedMeeting && isSingleSelection && !isBusy;
        var canReviewCleanup = hasCleanupRecommendations && !isBusy;
        var summaryText = selectedMeetingCount switch
        {
            0 => "Select a meeting to open details, artifacts, or focused actions.",
            1 => "1 meeting selected. Open details for transcript review and focused actions.",
            _ => $"{selectedMeetingCount} meetings selected. Use the context menu for bulk actions, or reduce the selection to open one meeting.",
        };

        return new MeetingSelectionCommandState(
            summaryText,
            ShowSingleMeetingCommands: isSingleSelection,
            ShowBulkMeetingCommands: isMultiSelection,
            CanOpenDetails: canUseSingleCommands,
            CanOpenAudio: canUseSingleCommands && canOpenAudio,
            CanOpenTranscript: canUseSingleCommands && canOpenTranscript,
            CanOpenContainingFolder: canUseSingleCommands && (canOpenAudio || canOpenTranscript),
            CanReviewCleanup: canReviewCleanup);
    }

    public static string FormatMeetingWorkspaceStartedAt(
        DateTimeOffset startedAtUtc,
        CultureInfo? culture = null,
        TimeZoneInfo? localTimeZone = null)
    {
        if (startedAtUtc == DateTimeOffset.MinValue)
        {
            return "Unknown";
        }

        var effectiveCulture = culture ?? CultureInfo.CurrentCulture;
        var effectiveTimeZone = localTimeZone ?? TimeZoneInfo.Local;
        return TimeZoneInfo.ConvertTime(startedAtUtc, effectiveTimeZone).ToString("g", effectiveCulture);
    }

    public static string FormatMeetingWorkspaceGroupHeader(string groupLabel, int itemCount)
    {
        var normalizedLabel = NormalizeText(groupLabel);
        if (string.IsNullOrWhiteSpace(normalizedLabel))
        {
            normalizedLabel = "Other";
        }

        return itemCount > 0
            ? $"{normalizedLabel} ({itemCount})"
            : normalizedLabel;
    }

    public static IReadOnlyDictionary<string, bool> InitializeMeetingWorkspaceGroupExpansionState(
        IReadOnlyList<string> orderedGroupLabels)
    {
        var states = new Dictionary<string, bool>(StringComparer.Ordinal);
        var isFirstVisibleGroup = true;
        foreach (var groupLabel in orderedGroupLabels
                     .Select(NormalizeText)
                     .Where(label => !string.IsNullOrWhiteSpace(label))
                     .Distinct(StringComparer.Ordinal))
        {
            states[groupLabel] = isFirstVisibleGroup;
            isFirstVisibleGroup = false;
        }

        return states;
    }

    public static string BuildMeetingCleanupBadgeText(IReadOnlyList<MeetingCleanupRecommendation> recommendations)
    {
        var primaryRecommendation = GetPrimaryMeetingCleanupRecommendation(recommendations);
        if (primaryRecommendation is null)
        {
            return string.Empty;
        }

        var headline = BuildMeetingCleanupActionLabel(primaryRecommendation.Action);
        return recommendations.Count == 1
            ? headline
            : $"{headline} +{recommendations.Count - 1}";
    }

    public static MeetingCleanupRecommendation? GetPrimaryMeetingCleanupRecommendation(
        IReadOnlyList<MeetingCleanupRecommendation> recommendations)
    {
        return recommendations
            .OrderBy(recommendation => GetMeetingCleanupActionPriority(recommendation.Action))
            .ThenBy(recommendation => recommendation.Confidence)
            .FirstOrDefault();
    }

    private static string FormatMeetingInspectorDuration(TimeSpan? duration)
    {
        if (duration is null)
        {
            return "Unknown";
        }

        var value = duration.Value;
        return value.TotalHours >= 1d
            ? value.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)
            : value.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }

    public static string BuildMeetingCleanupActionLabel(MeetingCleanupAction action)
    {
        return action switch
        {
            MeetingCleanupAction.Archive => "Archive",
            MeetingCleanupAction.Merge => "Merge",
            MeetingCleanupAction.Split => "Split",
            MeetingCleanupAction.Rename => "Rename",
            MeetingCleanupAction.RegenerateTranscript => "Retry Transcript",
            MeetingCleanupAction.GenerateSpeakerLabels => "Add Speaker Labels",
            MeetingCleanupAction.RepairSpeakerLabels => "Repair Speaker Labels",
            MeetingCleanupAction.GenerateSummary => "Generate AI Summary",
            _ => "Review",
        };
    }

    public static bool MeetingMatchesWorkspaceSearch(
        string? searchText,
        string title,
        string platform,
        string status,
        IReadOnlyList<MeetingAttendee> attendees)
    {
        return MeetingMatchesWorkspaceSearch(
            searchText,
            title,
            projectName: null,
            platform,
            status,
            attendees,
            keyAttendees: null);
    }

    public static bool MeetingMatchesWorkspaceSearch(
        string? searchText,
        string title,
        string? projectName,
        string platform,
        string status,
        IReadOnlyList<MeetingAttendee> attendees,
        IReadOnlyList<string>? keyAttendees = null)
    {
        var normalizedSearchText = NormalizeText(searchText);
        if (string.IsNullOrWhiteSpace(normalizedSearchText))
        {
            return true;
        }

        return ContainsSearchText(title, normalizedSearchText) ||
               ContainsSearchText(projectName, normalizedSearchText) ||
               ContainsSearchText(platform, normalizedSearchText) ||
               ContainsSearchText(status, normalizedSearchText) ||
               (keyAttendees?.Any(attendee => ContainsSearchText(attendee, normalizedSearchText)) ?? false) ||
               attendees.Any(attendee => ContainsSearchText(attendee.Name, normalizedSearchText));
    }

    public static string BuildMeetingWorkspaceGroupLabel(
        MeetingsGroupKey groupKey,
        DateTimeOffset startedAtUtc,
        string platform,
        string status,
        string? projectName = null,
        IReadOnlyList<MeetingAttendee>? attendees = null,
        IReadOnlyList<string>? keyAttendees = null,
        CultureInfo? culture = null,
        TimeZoneInfo? localTimeZone = null)
    {
        var effectiveCulture = culture ?? CultureInfo.InvariantCulture;
        return groupKey switch
        {
            MeetingsGroupKey.Week => startedAtUtc == DateTimeOffset.MinValue
                ? "Unknown week"
                : $"Week of {GetMeetingWorkspaceWeekGroupStart(startedAtUtc, localTimeZone):yyyy-MM-dd}",
            MeetingsGroupKey.Month => startedAtUtc == DateTimeOffset.MinValue
                ? "Unknown month"
                : GetMeetingWorkspaceMonthGroupStart(startedAtUtc, localTimeZone).ToString("MMMM yyyy", effectiveCulture),
            MeetingsGroupKey.Platform => string.IsNullOrWhiteSpace(platform)
                ? "Unknown platform"
                : platform.Trim(),
            MeetingsGroupKey.Status => string.IsNullOrWhiteSpace(status)
                ? "Unknown status"
                : status.Trim(),
            MeetingsGroupKey.ClientProject => string.IsNullOrWhiteSpace(projectName)
                ? "No client / project"
                : projectName.Trim(),
            MeetingsGroupKey.Attendee => BuildMeetingWorkspacePrimaryAttendeeLabel(attendees, keyAttendees),
            _ => "Other",
        };
    }

    public static string GetMeetingWorkspaceGroupPropertyName(MeetingsGroupKey groupKey)
    {
        return groupKey switch
        {
            MeetingsGroupKey.Week => "WeekGroupLabel",
            MeetingsGroupKey.Month => "MonthGroupLabel",
            MeetingsGroupKey.Platform => "PlatformGroupLabel",
            MeetingsGroupKey.Status => "StatusGroupLabel",
            MeetingsGroupKey.ClientProject => "ClientProjectGroupLabel",
            MeetingsGroupKey.Attendee => "AttendeeGroupLabel",
            _ => "WeekGroupLabel",
        };
    }

    public static string GetMeetingWorkspaceGroupSortPropertyName(MeetingsGroupKey groupKey)
    {
        return groupKey switch
        {
            MeetingsGroupKey.Week => "WeekGroupSortValue",
            MeetingsGroupKey.Month => "MonthGroupSortValue",
            MeetingsGroupKey.Platform => "PlatformGroupLabel",
            MeetingsGroupKey.Status => "StatusGroupLabel",
            MeetingsGroupKey.ClientProject => "ClientProjectGroupLabel",
            MeetingsGroupKey.Attendee => "AttendeeGroupLabel",
            _ => "WeekGroupSortValue",
        };
    }

    public static string GetMeetingWorkspaceSortPropertyName(MeetingsSortKey sortKey)
    {
        return sortKey switch
        {
            MeetingsSortKey.Started => "StartedAtUtcSortValue",
            MeetingsSortKey.Title => "Title",
            MeetingsSortKey.Duration => "DurationSortValue",
            MeetingsSortKey.Platform => "Platform",
            _ => "StartedAtUtcSortValue",
        };
    }

    public static DateTime GetMeetingWorkspaceWeekGroupStart(
        DateTimeOffset startedAtUtc,
        TimeZoneInfo? localTimeZone = null)
    {
        if (startedAtUtc == DateTimeOffset.MinValue)
        {
            return DateTime.MinValue;
        }

        var date = TimeZoneInfo.ConvertTime(startedAtUtc, localTimeZone ?? TimeZoneInfo.Local).Date;
        var offsetFromMonday = ((int)date.DayOfWeek + 6) % 7;
        return date.AddDays(-offsetFromMonday);
    }

    public static DateTime GetMeetingWorkspaceMonthGroupStart(
        DateTimeOffset startedAtUtc,
        TimeZoneInfo? localTimeZone = null)
    {
        if (startedAtUtc == DateTimeOffset.MinValue)
        {
            return DateTime.MinValue;
        }

        var localStartedAt = TimeZoneInfo.ConvertTime(startedAtUtc, localTimeZone ?? TimeZoneInfo.Local).Date;
        return new DateTime(localStartedAt.Year, localStartedAt.Month, 1);
    }

    public static string BuildMeetingArtifactActionLabel(string? path)
    {
        return string.IsNullOrWhiteSpace(path)
            ? "Missing"
            : "Open";
    }

    public static string BuildMeetingArtifactToolTip(string? path, string artifactName)
    {
        return string.IsNullOrWhiteSpace(path)
            ? $"{artifactName} is unavailable for this meeting."
            : path;
    }

    public static IReadOnlyList<MeetingCleanupRecommendation> FilterMeetingCleanupRecommendations(
        IReadOnlyList<MeetingCleanupRecommendation> recommendations,
        IReadOnlyList<string> selectedStems)
    {
        if (selectedStems.Count == 0)
        {
            return recommendations
                .OrderBy(recommendation => GetMeetingCleanupActionPriority(recommendation.Action))
                .ThenBy(recommendation => recommendation.Confidence)
                .ToArray();
        }

        var stemSet = new HashSet<string>(selectedStems, StringComparer.OrdinalIgnoreCase);
        return recommendations
            .OrderByDescending(recommendation => recommendation.RelatedStems.Any(stem => stemSet.Contains(stem)))
            .ThenBy(recommendation => GetMeetingCleanupActionPriority(recommendation.Action))
            .ThenBy(recommendation => recommendation.Confidence)
            .ToArray();
    }

    public static IReadOnlyList<MeetingCleanupRecommendation> GetAutoApplicableMeetingCleanupRecommendations(
        IReadOnlyList<MeetingCleanupRecommendation> recommendations)
    {
        return recommendations
            .Where(IsSafeMeetingCleanupRecommendation)
            .OrderBy(recommendation => GetMeetingCleanupActionPriority(recommendation.Action))
            .ToArray();
    }

    public static bool IsSafeMeetingCleanupRecommendation(MeetingCleanupRecommendation recommendation)
    {
        return recommendation.CanApplyAutomatically &&
               recommendation.Confidence == MeetingCleanupConfidence.High &&
               recommendation.Action is MeetingCleanupAction.Archive or MeetingCleanupAction.Merge or MeetingCleanupAction.RegenerateTranscript or MeetingCleanupAction.GenerateSpeakerLabels or MeetingCleanupAction.RepairSpeakerLabels;
    }

    public static IReadOnlyList<(InitialProcessingStrategy Value, string Label)> BuildInitialProcessingStrategyOptions()
    {
        return
        [
            (InitialProcessingStrategy.ConfiguredStages, "Use configured stages"),
            (InitialProcessingStrategy.TranscriptFirst, "Transcript first"),
        ];
    }

    public static string BuildInitialProcessingStrategyHelpText(InitialProcessingStrategy strategy)
    {
        return strategy == InitialProcessingStrategy.TranscriptFirst
            ? "Publish audio and transcript first. Speaker labels are handled by the selected incremental work plan."
            : "Use the configured speaker-labeling and AI-summary settings in the primary pass.";
    }

    public static string BuildMeetingCleanupReviewBannerText(
        int recommendationCount,
        int impactedMeetingCount,
        int safeRecommendationCount,
        int eligibleAutomaticCount,
        int automaticBatchSize,
        TimeSpan automaticBatchCooldown)
    {
        var suppressedAutomaticCount = Math.Max(0, safeRecommendationCount - eligibleAutomaticCount);
        return
            $"Found {recommendationCount} cleanup suggestion(s) across {impactedMeetingCount} meeting(s). " +
            $"{safeRecommendationCount} row(s) are marked Safe Fix. " +
            $"{eligibleAutomaticCount} safe fix(es) remain in the automatic backlog; " +
            $"{suppressedAutomaticCount} safe fix(es) are already queued or need manual review after an automatic attempt. " +
            $"Automatic cleanup queues at most {automaticBatchSize} fix(es) at a time and starts another batch after the processing queue is idle and the {automaticBatchCooldown.TotalMinutes:0}-minute cooldown has elapsed. " +
            "Apply Safe Fixes retries all marked rows manually.";
    }

    public static string BuildMeetingCleanupSchedulerBannerText(
        int recommendationCount,
        int impactedMeetingCount,
        int safeRecommendationCount,
        int eligibleNowCount,
        int queuedCount,
        int processingCount,
        int disabledSpeakerLabelCount,
        int blockedSummaryCount,
        int disabledCleanupCount,
        int manualReviewCount,
        string schedulerDetail,
        int containmentHeldCount = 0,
        int retryableFailedCount = 0)
    {
        var reviewDetail = containmentHeldCount > 0 || retryableFailedCount > 0
            ? $" {containmentHeldCount} destructive item(s) stay manual; {retryableFailedCount} failed safe item(s) can be retried from review."
            : string.Empty;
        return
            $"Found {recommendationCount} cleanup suggestion(s) across {impactedMeetingCount} meeting(s). " +
            $"{safeRecommendationCount} row(s) are marked Safe Fix. " +
            $"{eligibleNowCount} eligible now; {queuedCount} queued; {processingCount} processing. " +
            $"{disabledSpeakerLabelCount} speaker-label fix(es) disabled; {blockedSummaryCount} summary fix(es) blocked; " +
            $"{disabledCleanupCount} other safe fix(es) disabled; {manualReviewCount} need manual review.{reviewDetail} {schedulerDetail}";
    }

    public static string BuildMeetingCleanupSafetyLabel(MeetingCleanupRecommendation recommendation)
    {
        return IsSafeMeetingCleanupRecommendation(recommendation)
            ? "Safe Fix"
            : "Review First";
    }

    public static IReadOnlyDictionary<string, string> BuildSpeakerLabelMap(IEnumerable<SpeakerLabelDraft> rows)
    {
        var labelMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var originalLabel = NormalizeText(row.OriginalLabel);
            var editedLabel = NormalizeText(row.EditedLabel);
            if (string.IsNullOrWhiteSpace(originalLabel) ||
                string.IsNullOrWhiteSpace(editedLabel) ||
                string.Equals(originalLabel, editedLabel, StringComparison.Ordinal))
            {
                continue;
            }

            labelMap[originalLabel] = editedLabel;
        }

        return labelMap;
    }

    public static bool HasPendingConfigChanges(AppConfig currentConfig, ConfigEditorSnapshot editor)
    {
        return
            !string.Equals(currentConfig.AudioOutputDir, NormalizeText(editor.AudioOutputDir), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(currentConfig.TranscriptOutputDir, NormalizeText(editor.TranscriptOutputDir), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(currentConfig.WorkDir, NormalizeText(editor.WorkDir), StringComparison.OrdinalIgnoreCase) ||
            currentConfig.ImportInboxEnabled != editor.ImportInboxEnabled ||
            !string.Equals(currentConfig.ImportInboxDir, NormalizeText(editor.ImportInboxDir), StringComparison.OrdinalIgnoreCase) ||
            currentConfig.ImportInboxArchiveAfterQueueEnabled != editor.ImportInboxArchiveAfterQueueEnabled ||
            currentConfig.ImportInboxMoveBlockedToErrorEnabled != editor.ImportInboxMoveBlockedToErrorEnabled ||
            (currentConfig.DiarizationAccelerationPreference == InferenceAccelerationPreference.Auto) != editor.UseGpuAcceleration ||
            !string.Equals(FormatThreshold(currentConfig.AutoDetectAudioPeakThreshold), NormalizeText(editor.AutoDetectThresholdText), StringComparison.Ordinal) ||
            !string.Equals(currentConfig.MeetingStopTimeoutSeconds.ToString(CultureInfo.InvariantCulture), NormalizeText(editor.MeetingStopTimeoutText), StringComparison.Ordinal) ||
            currentConfig.MicCaptureEnabled != editor.MicCaptureEnabled ||
            currentConfig.SpeakerNameLearningMode != editor.SpeakerNameLearningMode ||
            currentConfig.LaunchOnLoginEnabled != editor.LaunchOnLoginEnabled ||
            currentConfig.AutoDetectEnabled != editor.AutoDetectEnabled ||
            currentConfig.CalendarTitleFallbackEnabled != editor.CalendarTitleFallbackEnabled ||
            currentConfig.MeetingAttendeeEnrichmentEnabled != editor.MeetingAttendeeEnrichmentEnabled ||
            currentConfig.UpdateCheckEnabled != editor.UpdateCheckEnabled ||
            currentConfig.AutoInstallUpdatesEnabled != editor.AutoInstallUpdatesEnabled ||
            !string.Equals(currentConfig.UpdateFeedUrl, NormalizeText(editor.UpdateFeedUrl), StringComparison.OrdinalIgnoreCase) ||
            currentConfig.PreferredTeamsIntegrationMode != editor.PreferredTeamsIntegrationMode ||
            currentConfig.BackgroundProcessingMode != editor.BackgroundProcessingMode ||
            currentConfig.BackgroundSpeakerLabelingMode != editor.BackgroundSpeakerLabelingMode ||
            currentConfig.BacklogAccelerationProfile != editor.BacklogAccelerationProfile ||
            currentConfig.InitialProcessingStrategy != editor.InitialProcessingStrategy ||
            currentConfig.OvernightInitialProcessingStrategy != editor.OvernightInitialProcessingStrategy ||
            currentConfig.IncrementalWorkPlan != editor.IncrementalWorkPlan ||
            !string.Equals(currentConfig.OvernightDrainStartLocal, NormalizeText(editor.OvernightDrainStartLocal), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(currentConfig.OvernightDrainEndLocal, NormalizeText(editor.OvernightDrainEndLocal), StringComparison.OrdinalIgnoreCase) ||
            currentConfig.TranscriptionProviderPreference != editor.TranscriptionProviderPreference ||
            !string.Equals(currentConfig.TranscriptionCliPath, NormalizeText(editor.TranscriptionCliPath), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(currentConfig.TranscriptionCliArguments, NormalizeText(editor.TranscriptionCliArguments), StringComparison.Ordinal) ||
            currentConfig.DiarizationProviderPreference != editor.DiarizationProviderPreference ||
            !string.Equals(currentConfig.DiarizationCliPath, NormalizeText(editor.DiarizationCliPath), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(currentConfig.DiarizationCliArguments, NormalizeText(editor.DiarizationCliArguments), StringComparison.Ordinal) ||
            currentConfig.SummaryGenerationMode != editor.SummaryGenerationMode ||
            currentConfig.SummaryProviderPreference != editor.SummaryProviderPreference ||
            !string.Equals(NormalizeSummaryBaseUrl(currentConfig.SummaryModelProxyBaseUrl), NormalizeSummaryBaseUrl(editor.SummaryModelProxyBaseUrl), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(currentConfig.SummaryModelProxyModel, NormalizeText(editor.SummaryModelProxyModel), StringComparison.Ordinal) ||
            !string.Equals(currentConfig.SummaryOpenAiModel, NormalizeText(editor.SummaryOpenAiModel), StringComparison.Ordinal) ||
            currentConfig.SummaryReasoningEffort != editor.SummaryReasoningEffort ||
            !string.Equals(currentConfig.SummaryRequestTimeoutSeconds.ToString(CultureInfo.InvariantCulture), NormalizeText(editor.SummaryRequestTimeoutSecondsText), StringComparison.Ordinal) ||
            !string.Equals(currentConfig.SummaryTranscriptChunkTokenTarget.ToString(CultureInfo.InvariantCulture), NormalizeText(editor.SummaryTranscriptChunkTokenTargetText), StringComparison.Ordinal) ||
            !string.Equals(currentConfig.SummaryTranscriptChunkOverlapTokens.ToString(CultureInfo.InvariantCulture), NormalizeText(editor.SummaryTranscriptChunkOverlapTokensText), StringComparison.Ordinal) ||
            editor.HasPendingSummaryOpenAiSecret;
    }

    private static string FormatThreshold(double threshold)
    {
        return threshold.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string NormalizeSummaryBaseUrl(string text)
    {
        return NormalizeText(text).TrimEnd('/');
    }

    private static bool TryParseClockText(string? text, out TimeSpan value)
    {
        value = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Trim()
            .Split(':', StringSplitOptions.TrimEntries);

        if (parts.Length is < 1 or > 3 || parts.Any(part => part.Length == 0))
        {
            return false;
        }

        if (!parts.All(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
        {
            return false;
        }

        var numbers = parts
            .Select(part => int.Parse(part, CultureInfo.InvariantCulture))
            .ToArray();

        if (numbers.Any(number => number < 0))
        {
            return false;
        }

        value = numbers.Length switch
        {
            1 => TimeSpan.FromSeconds(numbers[0]),
            2 when numbers[1] < 60 => new TimeSpan(0, numbers[0], numbers[1]),
            3 when numbers[1] < 60 && numbers[2] < 60 => new TimeSpan(numbers[0], numbers[1], numbers[2]),
            _ => TimeSpan.Zero,
        };

        return value > TimeSpan.Zero;
    }

    private static string GetPlatformName(MeetingPlatform platform)
    {
        return platform switch
        {
            MeetingPlatform.GoogleMeet => "Google Meet",
            MeetingPlatform.Teams => "Teams",
            MeetingPlatform.Zoom => "Zoom",
            MeetingPlatform.Manual => "Manual",
            _ => "A conferencing app",
        };
    }

    private static int GetMeetingCleanupActionPriority(MeetingCleanupAction action)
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

    private static bool IsGenericMeetingTitle(MeetingPlatform platform, string title)
    {
        var normalizedTitle = NormalizeText(title).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalizedTitle))
        {
            return true;
        }

        if (normalizedTitle is "detected meeting" or "meeting")
        {
            return true;
        }

        return platform switch
        {
            MeetingPlatform.Teams => normalizedTitle is "microsoft teams" or "teams" or "ms-teams" or "sharing control bar" or "search",
            MeetingPlatform.GoogleMeet => IsGenericGoogleMeetTitle(normalizedTitle),
            _ => false,
        };
    }

    private static bool IsGenericGoogleMeetTitle(string normalizedTitle)
    {
        return normalizedTitle is "google meet" or "meet" ||
            normalizedTitle.StartsWith("google meet ", StringComparison.Ordinal);
    }

    private static MeetingProcessingOverrides? BuildReprocessingOverrides(
        MeetingProcessingOverrides? overrides,
        bool forceSpeakerLabeling,
        bool forceTranscription)
    {
        var updated = overrides;
        if ((forceSpeakerLabeling || forceTranscription) && updated is null)
        {
            updated = new MeetingProcessingOverrides(null, null);
        }

        if (updated is null)
        {
            return null;
        }

        if (forceSpeakerLabeling)
        {
            updated = updated with
            {
                SkipSpeakerLabeling = false,
                ForceTranscription = false,
                ForceSpeakerLabeling = true,
            };
        }

        if (forceTranscription)
        {
            updated = updated with
            {
                ForceTranscription = true,
                ForceSpeakerLabeling = false,
            };
        }

        return updated;
    }

    private static string NormalizeText(string? value)
    {
        return value?.Trim() ?? string.Empty;
    }

    private static bool ContainsSearchText(string? value, string normalizedSearchText)
    {
        return NormalizeText(value).Contains(normalizedSearchText, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildMeetingWorkspacePrimaryAttendeeLabel(
        IReadOnlyList<MeetingAttendee>? attendees,
        IReadOnlyList<string>? keyAttendees)
    {
        var mergedNames = MeetingMetadataNameMatcher.MergeNames(
            keyAttendees ?? Array.Empty<string>(),
            attendees?.Select(attendee => attendee.Name).ToArray() ?? Array.Empty<string>());

        return mergedNames.Count == 0
            ? "No attendee"
            : mergedNames[0];
    }
}
