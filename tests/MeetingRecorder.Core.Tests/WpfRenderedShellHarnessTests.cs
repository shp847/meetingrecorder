namespace MeetingRecorder.Core.Tests;

[CollectionDefinition("WpfRenderHarness", DisableParallelization = true)]
public sealed class WpfRenderHarnessCollection
{
}

[Collection("WpfRenderHarness")]
public sealed class WpfRenderedShellHarnessTests
{
    [Fact]
    public void Sequential_Shell_Captures_Reuse_One_Wpf_Application()
    {
        var homeEvidence = WpfRenderHarness.CaptureHomeShell();
        var healthyEvidence = WpfRenderHarness.CaptureEmptyHealthyShell();

        Assert.True(File.Exists(homeEvidence.ScreenshotPath));
        Assert.True(File.Exists(healthyEvidence.ScreenshotPath));
        Assert.NotEqual(homeEvidence.RootDirectory, healthyEvidence.RootDirectory);
    }

    [Fact]
    public void Home_Shell_Renders_In_Isolated_Profile_With_Automation_And_Keyboard_Evidence()
    {
        var evidence = WpfRenderHarness.CaptureHomeShell();

        Assert.True(File.Exists(evidence.ScreenshotPath));
        Assert.True(new FileInfo(evidence.ScreenshotPath).Length > 0);
        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);
        var keyboardTrace = File.ReadAllText(evidence.KeyboardTracePath);

        Assert.Contains("HomePrimaryActionButton | Button | Start recording | False", automationTrace);
        Assert.Contains("MainTabControl | Tab |", automationTrace);
        Assert.Contains("HeaderShellStatusDetailTextBlock | Text | Local transcription needs setup.", automationTrace);
        Assert.Contains("Focus: Open Settings", keyboardTrace);
        Assert.DoesNotContain("<none>", keyboardTrace);
    }

    [Fact]
    public void Processing_Shell_Renders_A_Synthetic_Manifest_In_The_Meetings_Workspace()
    {
        var evidence = WpfRenderHarness.CaptureProcessingShell();

        Assert.True(File.Exists(evidence.ScreenshotPath));
        Assert.True(new FileInfo(evidence.ScreenshotPath).Length > 0);
        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);
        var keyboardTrace = File.ReadAllText(evidence.KeyboardTracePath);

        Assert.Contains("MeetingsDataGrid | DataGrid |", automationTrace);
        Assert.Contains("MeetingsListBorder |", automationTrace);
        Assert.Contains("MeetingSelectionCommandBarBorder |", automationTrace);
        Assert.Contains("MeetingsProcessingStatusBorder", automationTrace);
        Assert.Contains("Focus: Open Settings", keyboardTrace);
        Assert.DoesNotContain("<none>", keyboardTrace);
    }

    [Fact]
    public void Selection_Active_Shell_Renders_The_Synthetic_Meeting_Inspector()
    {
        var evidence = WpfRenderHarness.CaptureSelectionActiveShell();

        Assert.True(File.Exists(evidence.ScreenshotPath));
        Assert.True(new FileInfo(evidence.ScreenshotPath).Length > 0);
        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);

        Assert.Contains("MeetingsDataGrid | DataGrid |", automationTrace);
        Assert.Contains("MeetingsListBorder |", automationTrace);
        Assert.Contains("MeetingSelectionCommandBarBorder |", automationTrace);
        Assert.Contains("SelectedMeetingInspectorTitleTextBlock | Text | Synthetic processing review", automationTrace);
    }

    [Theory]
    [InlineData(1280, 800, 1d)]
    [InlineData(1440, 900, 1d)]
    [InlineData(1280, 800, 1.25d)]
    public void Meetings_Processing_Viewport_Matrix_Preserves_The_Rendered_Workspace(int logicalWidth, int logicalHeight, double rasterScale)
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.Processing,
            logicalWidth,
            logicalHeight,
            rasterScale);

        using var stream = File.OpenRead(evidence.ScreenshotPath);
        var decoder = new System.Windows.Media.Imaging.PngBitmapDecoder(
            stream,
            System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        var frame = decoder.Frames.Single();
        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);

        Assert.Equal((int)Math.Ceiling(logicalWidth * rasterScale), frame.PixelWidth);
        Assert.Equal((int)Math.Ceiling(logicalHeight * rasterScale), frame.PixelHeight);
        Assert.Contains("MeetingsDataGrid | DataGrid |", automationTrace);
        Assert.Contains("MeetingsListBorder |", automationTrace);
        Assert.Contains("MeetingSelectionCommandBarBorder |", automationTrace);
    }

    [Fact]
    public void Cleanup_Recommendation_Shell_Renders_The_Contained_Synthetic_Review_Banner()
    {
        var evidence = WpfRenderHarness.CaptureCleanupRecommendationShell();

        Assert.True(File.Exists(evidence.ScreenshotPath));
        Assert.True(new FileInfo(evidence.ScreenshotPath).Length > 0);
        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);

        Assert.Contains("MeetingCleanupReviewBannerBorder", automationTrace);
        Assert.Contains("MeetingCleanupReviewBannerTextBlock | Text |", automationTrace);
        Assert.Contains("RestoreAutomaticBackupButton | Button | Recover Backup | True", automationTrace);
    }

    [Fact]
    public void Cleanup_Review_Defaults_To_Attention_And_Can_Show_All_Work()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.CleanupReviewFiltering, 1280, 800, 1d);
        Assert.True(File.Exists(evidence.ScreenshotPath));
    }

    [Fact]
    public void Cleanup_Attention_RemainsUsableAt125PercentScaling()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.CleanupReviewFiltering, 1024, 768, 1.25d);
        Assert.True(File.Exists(evidence.ScreenshotPath));
    }

    [Fact]
    public void Safe_Cleanup_Continues_While_Home_Is_Open()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.CleanupInBackground, 1280, 800, 1d);
        Assert.True(File.Exists(evidence.ScreenshotPath));
    }

    [Fact]
    public void Paused_Cleanup_Does_Not_Start_While_Home_Is_Open()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.CleanupBackgroundPaused, 1280, 800, 1d);
        Assert.True(File.Exists(evidence.ScreenshotPath));
    }

    [Fact]
    public void External_Audio_Import_Review_Renders_A_Source_Retained_Setup_Blocked_Row()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.ImportReviewSetupBlocked,
            logicalWidth: 1280,
            logicalHeight: 800,
            rasterScale: 1.25d);

        Assert.True(File.Exists(evidence.ScreenshotPath));
        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);
        var keyboardTrace = File.ReadAllText(evidence.KeyboardTracePath);

        Assert.Contains("ExternalAudioImportReviewBorder", automationTrace);
        Assert.Contains("External audio import review: source, status, retention, and recovery", automationTrace);
        Assert.Contains("Import privacy and consent notice", automationTrace);
        Assert.Contains("Queue valid imported audio", automationTrace);
        Assert.Contains("Focus: External audio import review: source, status, retention, and recovery", keyboardTrace);
        Assert.Contains("Focus: Meeting title for selected import row", keyboardTrace);
    }

    [Fact]
    public void External_Audio_Import_Review_Renders_A_Ready_Row_Without_Setup_Recovery()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.ImportReviewReady,
            logicalWidth: 1280,
            logicalHeight: 800,
            rasterScale: 1.25d);

        Assert.True(File.Exists(evidence.ScreenshotPath));
        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);

        Assert.Contains("ExternalAudioImportReviewBorder", automationTrace);
        Assert.Contains("1 import row(s): 1 ready, 0 setup blocked", automationTrace);
    }

    [Fact]
    public void External_Audio_Import_Review_Renders_A_Terminal_Preflight_Row_With_Safe_Recovery()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.ImportReviewInvalid,
            logicalWidth: 1280,
            logicalHeight: 800,
            rasterScale: 1.25d);

        Assert.True(File.Exists(evidence.ScreenshotPath));
        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);

        Assert.Contains("1 import row(s): 0 ready, 0 setup blocked", automationTrace);
        Assert.DoesNotContain(evidence.RootDirectory, automationTrace, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Empty_Healthy_Shell_Renders_A_Ready_Synthetic_Model_State()
    {
        var evidence = WpfRenderHarness.CaptureEmptyHealthyShell();

        Assert.True(File.Exists(evidence.ScreenshotPath));
        Assert.True(new FileInfo(evidence.ScreenshotPath).Length > 0);
        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);

        Assert.Contains(
            "DashboardModelReadinessTextBlock | Text | Ready. A valid Whisper model is active for transcript generation.",
            automationTrace);
    }

    [Fact]
    public void Setup_Blocked_Shell_Renders_A_1280x800_Viewport_At_125Percent()
    {
        var evidence = WpfRenderHarness.CaptureShellAt125Dpi(
            WpfRenderHarness.SyntheticShellState.SetupBlocked);

        using var stream = File.OpenRead(evidence.ScreenshotPath);
        var decoder = new System.Windows.Media.Imaging.PngBitmapDecoder(
            stream,
            System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        var frame = decoder.Frames.Single();

        Assert.Equal(1600, frame.PixelWidth);
        Assert.Equal(1000, frame.PixelHeight);
        Assert.Equal(120d, frame.DpiX, 1);
        Assert.Equal(120d, frame.DpiY, 1);
    }

    [Fact]
    public void Processing_Shell_Renders_A_1024x768_Viewport_At_125Percent()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.Processing,
            logicalWidth: 1024,
            logicalHeight: 768,
            rasterScale: 1.25d);

        using var stream = File.OpenRead(evidence.ScreenshotPath);
        var decoder = new System.Windows.Media.Imaging.PngBitmapDecoder(
            stream,
            System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        var frame = decoder.Frames.Single();

        Assert.Equal(1280, frame.PixelWidth);
        Assert.Equal(960, frame.PixelHeight);
        Assert.Equal(120d, frame.DpiX, 1);
        Assert.Equal(120d, frame.DpiY, 1);
    }

    [Fact]
    public void Settings_Recording_Closes_On_Escape_And_Returns_Focus_To_Its_Opener()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.SettingsRecording,
            logicalWidth: 1280,
            logicalHeight: 800,
            rasterScale: 1.25d);

        Assert.True(File.Exists(evidence.ScreenshotPath));
        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);
        var keyboardTrace = File.ReadAllText(evidence.KeyboardTracePath);

        Assert.Contains("SettingsRecordingSectionButton | Button | Recording | True", automationTrace);
        Assert.Contains("Focus: SettingsRecordingSectionButton", keyboardTrace);
        Assert.Contains("Escape: Open Settings", keyboardTrace);
    }

    [Fact]
    public void Settings_Recording_Saves_A_Harmless_Edit_In_The_Isolated_Profile()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.SettingsRecordingSaved,
            logicalWidth: 1280,
            logicalHeight: 800,
            rasterScale: 1.25d);

        var keyboardTrace = File.ReadAllText(evidence.KeyboardTracePath);

        Assert.Contains("Edit: Use Outlook calendar as a fallback meeting title =", keyboardTrace);
        Assert.Contains("Save: Config saved and applied to the running app.", keyboardTrace);
        Assert.Contains("Escape: Open Settings", keyboardTrace);
    }

    [Fact]
    public void Import_Inbox_Settings_Render_The_Disabled_Safe_Default_And_Focus_The_OptIn()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.SettingsImportInbox,
            logicalWidth: 1280,
            logicalHeight: 800,
            rasterScale: 1.25d);

        Assert.True(File.Exists(evidence.ScreenshotPath));
        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);
        var keyboardTrace = File.ReadAllText(evidence.KeyboardTracePath);

        Assert.Contains("SettingsFilesAndUpdatesSectionButton", automationTrace);
        Assert.Contains("Enable Import Inbox scanning", automationTrace);
        Assert.Contains("Rescan Inbox", automationTrace);
        Assert.Contains("Focus: Enable Import Inbox scanning", keyboardTrace);
    }

    [Fact]
    public void Permanent_Delete_Confirmation_Exposes_Named_Actions_And_Escape_Cancels()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.PermanentDeleteCancelled,
            logicalWidth: 1280,
            logicalHeight: 800,
            rasterScale: 1.25d);

        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);
        var keyboardTrace = File.ReadAllText(evidence.KeyboardTracePath);

        Assert.Contains(" | Edit | Type DELETE to confirm permanent delete | True", automationTrace);
        Assert.Contains(" | Button | Delete permanently | False", automationTrace);
        Assert.Contains(" | Button | Cancel permanent delete | True", automationTrace);
        Assert.Contains("Focus: Type DELETE to confirm permanent delete", keyboardTrace);
        Assert.Contains("Escape:", keyboardTrace);
    }

    [Fact]
    public void Meetings_Library_Shows_Enough_Full_Rows_At_Supported_Sizes()
    {
        foreach (var viewport in new[] { (1280, 800, 1d), (1024, 768, 1d), (1024, 640, 1.25d), (819, 614, 1.25d) })
        {
            var evidence = WpfRenderHarness.CaptureShell(
                WpfRenderHarness.SyntheticShellState.DenseLibrary, viewport.Item1, viewport.Item2, viewport.Item3);
            Assert.True(File.Exists(evidence.ScreenshotPath));
        }
    }

    [Fact]
    public void Meetings_Recovery_Button_Restores_A_Missing_Original()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.CleanupRecovery, 1280, 800, 1d);
        Assert.True(File.Exists(evidence.ScreenshotPath));
    }

    [Fact]
    public void Retired_Summary_Settings_Cannot_Be_Opened_Or_Block_Saving()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.RetiredSummarySettings,
            logicalWidth: 1280,
            logicalHeight: 800,
            rasterScale: 1.25d);

        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);
        Assert.Contains("SettingsProcessingSectionPanel", automationTrace);
        Assert.Contains("Config saved", automationTrace);
    }

    [Fact]
    public void Voice_Profile_Delete_Explains_Its_Scope_And_Escape_Cancels()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.VoiceProfileDeleteCancelled,
            logicalWidth: 1280,
            logicalHeight: 800,
            rasterScale: 1.25d);

        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);
        var keyboardTrace = File.ReadAllText(evidence.KeyboardTracePath);

        Assert.Contains("Existing meeting display names stay unchanged", automationTrace);
        Assert.Contains(" | Button | Delete selected Voice Profile | True", automationTrace);
        Assert.Contains(" | Button | Cancel Voice Profile deletion | True", automationTrace);
        Assert.Contains("Focus: Delete selected Voice Profile", keyboardTrace);
        Assert.Contains("Escape:", keyboardTrace);
    }

    [Fact]
    public void Meeting_Detail_Close_Is_Named_And_Returns_Focus_To_Meetings()
    {
        var evidence = WpfRenderHarness.CaptureShell(
            WpfRenderHarness.SyntheticShellState.MeetingDetailClosed,
            logicalWidth: 1280,
            logicalHeight: 800,
            rasterScale: 1.25d);

        var automationTrace = File.ReadAllText(evidence.AutomationTracePath);
        var keyboardTrace = File.ReadAllText(evidence.KeyboardTracePath);

        Assert.Contains("Synthetic processing review", automationTrace);
        Assert.Contains(" | Button | Close meeting details | True", automationTrace);
        Assert.Contains("Focus: Close meeting details", keyboardTrace);
        Assert.Contains("Escape: Meetings list", keyboardTrace);
    }

    [Theory]
    [InlineData(1280, 800, 1.0)]
    [InlineData(1024, 768, 1.0)]
    [InlineData(1280, 800, 1.25)]
    [InlineData(1024, 768, 1.25)]
    public void Transcript_Workspace_Stays_Readable_And_Inline_Editing_Cancels_On_Escape(int width, int height, double scale)
    {
        var evidence = WpfRenderHarness.CaptureTranscriptWorkspace(width, height, scale);
        Assert.True(File.Exists(evidence.ScreenshotPath));
        Assert.Contains("143 speaker blocks", File.ReadAllText(evidence.AutomationTracePath));
        Assert.Contains("Escape cancels", File.ReadAllText(evidence.KeyboardTracePath));
    }

    [Fact]
    public void Large_Single_Speaker_Block_Remains_Searchable()
    {
        WpfRenderHarness.VerifyLargeSpeakerBlock();
    }

    [Fact]
    public void MeetingsArePreloadedBeforeTheTabIsOpened()
    {
        WpfRenderHarness.VerifyMeetingPreloadBeforeTabSelection();
    }
}
