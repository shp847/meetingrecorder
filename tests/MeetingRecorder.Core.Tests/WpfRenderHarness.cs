using MeetingRecorder.App;
using MeetingRecorder.App.Services;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;
using System.IO;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MeetingRecorder.Core.Tests;

internal sealed record WpfRenderEvidence(
    string RootDirectory,
    string ScreenshotPath,
    string AutomationTracePath,
    string KeyboardTracePath);

/// <summary>
/// Renders the real main shell in a dedicated STA thread. It does not start
/// the application entry point, acquire the single-instance mutex, open audio
/// devices, or use the installed profile.
/// </summary>
internal static class WpfRenderHarness
{
    private static readonly object CaptureGate = new();
    private static readonly ManualResetEventSlim ApplicationReady = new();
    private static Dispatcher? applicationDispatcher;
    private static Window? applicationAnchor;
    private static Exception? applicationStartupFailure;

    public static WpfRenderEvidence CaptureTranscriptWorkspace(int physicalWidth, int physicalHeight, double scale)
    {
        lock (CaptureGate)
        {
            return GetApplicationDispatcher().Invoke(() =>
            {
                var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderWpfHarness", "transcript-workspace", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                var screenshot = Path.Combine(root, $"transcript-{physicalWidth}x{physicalHeight}-{scale:0.00}.png");
                var automation = Path.Combine(root, "automation.txt");
                var keyboard = Path.Combine(root, "keyboard.txt");
                var detail = new MeetingDetailWindow
                {
                    Width = physicalWidth / scale,
                    Height = physicalHeight / scale,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -10000, Top = -10000, ShowInTaskbar = false,
                };
                try
                {
                    detail.Show();
                    RequireElement<TextBlock>(detail, "MeetingTitleTextBlock").Text = "Synthetic meeting with a long, readable title";
                    RequireElement<TextBlock>(detail, "MeetingSubtitleTextBlock").Text = "Teams | 11/25/2026 1:03 PM | 13:57";
                    RequireElement<Border>(detail, "DetailTaskCenterBorder").Visibility = Visibility.Collapsed;
                    var rows = Enumerable.Range(0, 142).Select(index => new MeetingTranscriptSegmentRow(
                        $"00:{index / 60:00}:{index % 60:00}", index < 2 || index % 2 != 0 ? "Speaker 1" : "Speaker 2",
                        index == 0 ? "A readable passage with enough words to check the width of the transcript." : $"Passage number {index}.",
                        index < 2 || index % 2 != 0 ? "speaker-1" : "speaker-2", $"segment-{index}",
                        EffectiveSpeakerKey: index < 2 || index % 2 != 0 ? "speaker-1" : "speaker-2", SourceSegmentId: $"segment-{index}")).ToArray();
                    typeof(MeetingDetailWindow).GetField("_allTranscriptSegments", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(detail, rows);
                    typeof(MeetingDetailWindow).GetField("_allTranscriptBlocks", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(detail, TranscriptSpeakerBlockBuilder.Build(rows).Select(block => block.AsRow()).ToArray());
                    detail.SetTranscriptSelectionState("snapshot", null);
                    var grid = RequireElement<DataGrid>(detail, "SpeakerLabelsDataGrid");
                    grid.ItemsSource = new[] { new MeetingDetailSpeakerLabelEditorRow("Speaker 1", speakerId: "speaker-1", artifactRevision: "revision") };
                    var list = RequireElement<ListBox>(detail, "TranscriptSegmentsListBox");
                    list.Tag = new[] { new MeetingDetailSpeakerMergeChoice("speaker-1", "Speaker 1") };
                    typeof(MeetingDetailWindow).GetMethod("ApplyTranscriptFilter", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(detail, null);
                    detail.UpdateLayout();
                    PumpDispatcher(detail.Dispatcher, DispatcherPriority.Loaded);
                    var count = RequireElement<TextBlock>(detail, "TranscriptStatusTextBlock");
                    if (count.Text != "141 speaker blocks") throw new InvalidOperationException("Transcript count does not match visible speaker blocks.");
                    var search = RequireElement<TextBox>(detail, "TranscriptSearchTextBox");
                    search.Text = "Passage number 42";
                    if (count.Text != "1 of 141 speaker blocks") throw new InvalidOperationException("Filtered transcript count is incorrect.");
                    search.Text = "transcript. Passage number 1";
                    if (count.Text != "1 of 141 speaker blocks") throw new InvalidOperationException("Search across passages did not match the whole block.");
                    search.Text = string.Empty;
                    detail.UpdateLayout();
                    PumpDispatcher(detail.Dispatcher, DispatcherPriority.Loaded);
                    var text = FindDescendant<RichTextBox>(list, candidate => candidate.Name == "TranscriptBlockText" && candidate.DataContext is MeetingTranscriptSegmentRow row && row.SegmentId == "segment-0")
                        ?? throw new InvalidOperationException("Transcript passage was not rendered.");
                    if (text.ActualWidth < 250) throw new InvalidOperationException($"Transcript text is too narrow: {text.ActualWidth:0}.");
                    var cue = new SpeakerEvidenceCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Passage number 1.", SpeakerEvidenceSourceKind.StructuredTranscript, 1);
                    var cueButton = new Button { DataContext = cue };
                    typeof(MeetingDetailWindow).GetMethod("ShowSpeakerEvidenceCueButton_OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(detail, [cueButton, new RoutedEventArgs()]);
                    PumpDispatcher(detail.Dispatcher, DispatcherPriority.Loaded);
                    if (text.Selection.Text != "Passage number 1.") throw new InvalidOperationException("Evidence did not navigate to the interior passage.");
                    if (!text.Focus() || !ApplicationCommands.SelectAll.CanExecute(null, text)) throw new InvalidOperationException("Transcript text is not keyboard accessible.");
                    ApplicationCommands.SelectAll.Execute(null, text);
                    var allSelection = ((int Start, int Length))typeof(MeetingDetailWindow).GetMethod("GetTextSelection", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [text])!;
                    if (allSelection.Start != 0 || allSelection.Length != ((MeetingTranscriptSegmentRow)text.DataContext).Text.Length)
                        throw new InvalidOperationException("Keyboard select all did not select the block text.");
                    text.Selection.Select(text.Document.ContentStart, text.Document.ContentStart);
                    SaveScreenshot(detail, screenshot, scale);
                    var speaker = FindDescendant<ToggleButton>(list, candidate => AutomationProperties.GetName(candidate) == "Rename Speaker 1 in this meeting")
                        ?? throw new InvalidOperationException("Inline speaker editor is unavailable.");
                    list.SelectedIndex = 0;
                    if (!speaker.Focus()) throw new InvalidOperationException("Speaker label must accept keyboard focus.");
                    typeof(MeetingDetailWindow).GetMethod("ApplyTranscriptFilter", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(detail, null);
                    detail.UpdateLayout();
                    PumpDispatcher(detail.Dispatcher, DispatcherPriority.Loaded);
                    var restoredFocus = Keyboard.FocusedElement as FrameworkElement;
                    if (restoredFocus?.Name != "InlineSpeakerToggle" ||
                        (restoredFocus.DataContext as MeetingTranscriptSegmentRow)?.SegmentId != "segment-0")
                        throw new InvalidOperationException("Refresh did not restore focus to the same transcript control.");
                    if ((list.SelectedItem as MeetingTranscriptSegmentRow)?.SegmentId != "segment-0")
                        throw new InvalidOperationException("Refresh did not preserve the selected passage.");
                    speaker = (ToggleButton)restoredFocus;
                    string? submittedName = null;
                    detail.ApplySpeakerNamesRequested += (_, args) => { submittedName = args.Rows.Single().EditedLabel; args.OnSaved?.Invoke(); };
                    speaker.IsChecked = true;
                    detail.UpdateLayout();
                    var nameInput = FindDescendant<ComboBox>(list, candidate => AutomationProperties.GetName(candidate) == "Speaker name for this meeting" && candidate.IsVisible)
                        ?? throw new InvalidOperationException("Inline speaker name field is unavailable.");
                    nameInput.Text = "Alex";
                    var saveName = FindDescendant<Button>(list, candidate => Equals(candidate.Content, "Save name") && candidate.IsVisible)
                        ?? throw new InvalidOperationException("Inline speaker save action is unavailable.");
                    saveName.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (submittedName != "Alex" || speaker.IsChecked == true) throw new InvalidOperationException("Inline speaker rename was not submitted.");
                    speaker.IsChecked = true;
                    detail.UpdateLayout();
                    SaveScreenshot(detail, Path.Combine(root, "inline-speaker-edit.png"), scale);
                    var source = PresentationSource.FromVisual(detail) ?? throw new InvalidOperationException("No WPF presentation source.");
                    detail.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    if (speaker.IsChecked == true || !detail.IsVisible) throw new InvalidOperationException("Escape must cancel inline editing before closing details.");
                    list.SelectedIndex = 0;
                    detail.UpdateLayout();
                    var firstBlock = (MeetingTranscriptSegmentRow)list.SelectedItem;
                    text = FindDescendant<RichTextBox>(list, candidate => candidate.Name == "TranscriptBlockText" && ReferenceEquals(candidate.DataContext, firstBlock))!;
                    var paragraph = (Paragraph)text.Document.Blocks.FirstBlock;
                    var selectedStart = firstBlock.Text.IndexOf("transcript. Passage", StringComparison.Ordinal);
                    if (selectedStart < 0) throw new InvalidOperationException($"Unexpected selected block: {firstBlock.Text}");
                    var findPosition = typeof(MeetingDetailWindow).GetMethod("FindTextPosition", BindingFlags.Static | BindingFlags.NonPublic)!;
                    var startPointer = (TextPointer?)findPosition.Invoke(null, [paragraph.ContentStart, selectedStart]);
                    var endPointer = (TextPointer?)findPosition.Invoke(null, [paragraph.ContentStart, selectedStart + "transcript. Passage".Length]);
                    if (startPointer is null || endPointer is null) throw new InvalidOperationException($"Could not map selected transcript text. Document: '{new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text}'; expected: '{firstBlock.Text}'.");
                    text.Focus();
                    text.Selection.Select(startPointer, endPointer);
                    if (!RequireElement<TextBlock>(detail, "TranscriptSelectionTimeTextBlock").Text.Contains("00:00:01"))
                        throw new InvalidOperationException("Selected passage timestamps are unavailable.");
                    search.Text = "transcript";
                    detail.UpdateLayout();
                    PumpDispatcher(detail.Dispatcher, DispatcherPriority.Loaded);
                    text = FindDescendant<RichTextBox>(list, candidate => candidate.Name == "TranscriptBlockText" && candidate.DataContext is MeetingTranscriptSegmentRow row && row.SegmentId == "segment-0")!;
                    if (text.Selection.Text != "transcript. Passage") throw new InvalidOperationException("Refresh did not preserve selected text.");
                    var correctionToggle = FindDescendant<ToggleButton>(list, candidate => Equals(candidate.Content, "Correct selected speaker") && candidate.IsVisible)
                        ?? throw new InvalidOperationException("Passage correction is unavailable.");
                    correctionToggle.IsChecked = true;
                    detail.UpdateLayout();
                    var choice = FindDescendant<ComboBox>(list, candidate => AutomationProperties.GetName(candidate) == "Choose speaker for this passage" && candidate.IsVisible)
                        ?? throw new InvalidOperationException("Passage speaker choices are unavailable.");
                    if (choice.Items.Count != 1) throw new InvalidOperationException("Passage speaker choices did not bind.");
                    choice.Focus();
                    choice.SelectedIndex = 0;
                    SaveScreenshot(detail, Path.Combine(root, "selection-correction.png"), scale);
                    SegmentAttributionOverrideChoice? submittedChoice = null;
                    IReadOnlyList<TranscriptSelectionSlice>? submittedSlices = null;
                    detail.ChangeSelectionCorrectionRequested += (_, args) => { submittedChoice = args.Choice; submittedSlices = args.Slices; args.OnSaved?.Invoke(); };
                    var apply = FindDescendant<Button>(list, candidate => Equals(candidate.Content, "Apply to selection") && candidate.IsVisible)!
                        ?? throw new InvalidOperationException("Passage save action is unavailable.");
                    apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (submittedChoice?.TargetValue != "speaker-1" || submittedSlices?.Count != 2)
                        throw new InvalidOperationException("Cross-passage correction was not submitted.");
                    var splitToggle = FindDescendant<ToggleButton>(list, candidate => Equals(candidate.Content, "Split passage") && candidate.IsVisible)
                        ?? throw new InvalidOperationException("Passage split is unavailable.");
                    splitToggle.IsChecked = true;
                    detail.UpdateLayout();
                    var splitInput = FindDescendant<TextBox>(list, candidate => AutomationProperties.GetName(candidate) == "Choose passage split position" && candidate.IsVisible)
                        ?? throw new InvalidOperationException("Passage split field is unavailable.");
                    splitInput.CaretIndex = 5;
                    var submittedOffset = -1;
                    detail.ChangePassageSplitRequested += (_, args) => { submittedOffset = args.Offset; args.OnSaved?.Invoke(); };
                    var splitButton = FindDescendant<Button>(list, candidate => Equals(candidate.Content, "Split at cursor") && candidate.IsVisible)
                        ?? throw new InvalidOperationException("Passage split action is unavailable.");
                    splitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (submittedOffset != 5) throw new InvalidOperationException("Passage split position was not submitted.");
                    text.Focus();
                    var prefix = rows[0].Text[..selectedStart];
                    var suffix = rows[0].Text[selectedStart..];
                    var changed = new[]
                    {
                        rows[0] with { SegmentId = "first-prefix", Text = prefix },
                        rows[0] with { SegmentId = "first-selected", Text = suffix, SourceTextOffset = selectedStart, SpeakerLabel = "Speaker 2", SpeakerId = "speaker-2", EffectiveSpeakerKey = "speaker-2" },
                        rows[1] with { SegmentId = "second-selected", Text = "Passage", SpeakerLabel = "Speaker 2", SpeakerId = "speaker-2", EffectiveSpeakerKey = "speaker-2" },
                        rows[1] with { SegmentId = "second-suffix", Text = rows[1].Text[7..], SourceTextOffset = 7 },
                    }.Concat(rows.Skip(2)).ToArray();
                    typeof(MeetingDetailWindow).GetField("_allTranscriptSegments", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(detail, changed);
                    typeof(MeetingDetailWindow).GetField("_allTranscriptBlocks", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(detail, TranscriptSpeakerBlockBuilder.Build(changed).Select(block => block.AsRow()).ToArray());
                    typeof(MeetingDetailWindow).GetMethod("ApplyTranscriptFilter", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(detail, null);
                    detail.UpdateLayout();
                    PumpDispatcher(detail.Dispatcher, DispatcherPriority.Loaded);
                    var correctedText = FindDescendant<RichTextBox>(list, candidate => candidate.Name == "TranscriptBlockText" &&
                        candidate.DataContext is MeetingTranscriptSegmentRow row && row.SegmentId == "first-selected")
                        ?? throw new InvalidOperationException("Corrected block is unavailable after refresh.");
                    if (correctedText.Selection.Text != "transcript. Passage" || !correctedText.IsKeyboardFocusWithin)
                        throw new InvalidOperationException("Refresh did not retain selection and keyboard focus after regrouping.");
                    search.Text = string.Empty;
                    detail.UpdateLayout();
                    PumpDispatcher(detail.Dispatcher, DispatcherPriority.Loaded);
                    var toolsToggle = RequireElement<ToggleButton>(detail, "MeetingToolsToggle");
                    toolsToggle.IsChecked = true;
                    RequireElement<Expander>(detail, "SpeakerReviewExpander").IsExpanded = true;
                    detail.UpdateLayout();
                    FlushDispatcher(detail.Dispatcher, DispatcherPriority.Render);
                    if (grid.Columns.Sum(column => column.ActualWidth) > grid.ActualWidth - 2)
                        throw new InvalidOperationException("Speaker review controls exceed the available width.");
                    SaveScreenshot(detail, Path.Combine(root, "speaker-tools.png"), scale);
                    detail.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    if (toolsToggle.IsChecked == true || !detail.IsVisible) throw new InvalidOperationException("Escape must close meeting tools before details.");
                    File.WriteAllText(automation, $"{count.Text}\nTranscript width: {text.ActualWidth:0}\nSearch transcript\nRename Speaker 1 in this meeting");
                    File.WriteAllText(keyboard, "Escape cancels inline speaker editing");
                    return new WpfRenderEvidence(root, screenshot, automation, keyboard);
                }
                finally { detail.Close(); }
            });
        }
    }

    public static WpfRenderEvidence CaptureHomeShell()
    {
        return CaptureShell(SyntheticShellState.SetupBlocked, 1280, 800, 1d);
    }

    public static void VerifyMeetingPreloadBeforeTabSelection()
    {
        lock (CaptureGate)
        {
            GetApplicationDispatcher().Invoke(() =>
            {
                var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderWpfHarness", "meeting-preload", Guid.NewGuid().ToString("N"));
                var documents = Path.Combine(root, "documents");
                Directory.CreateDirectory(documents);
                using var profileScope = AppDataPaths.PushTestAppRoot(root);
                var configStore = new AppConfigStore(Path.Combine(root, "config", "appsettings.json"), documents);
                var config = configStore.LoadOrCreateAsync().GetAwaiter().GetResult() with { SmartCleanupEnabled = false };
                Directory.CreateDirectory(config.TranscriptOutputDir);
                var stem = new ArtifactPathBuilder().BuildFileStem(MeetingPlatform.Teams, DateTimeOffset.UtcNow, "Preloaded synthetic meeting");
                File.WriteAllText(Path.Combine(config.TranscriptOutputDir, stem + ".md"), "# Preloaded synthetic meeting\n\n## Transcript\nSynthetic text.");
                var loggerPath = Path.Combine(root, "logs", "preload.log");
                var window = new MainWindow(new LiveAppConfig(configStore, config), new FileLogWriter(loggerPath))
                {
                    Width = 1024, Height = 768, WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -10000, Top = -10000, ShowInTaskbar = false,
                };
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var loaded = (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), window,
                    typeof(MainWindow).GetMethod("OnLoaded", flags | BindingFlags.DeclaredOnly)!);
                window.Loaded -= loaded;
                try
                {
                    window.Show();
                    var tabs = RequireElement<TabControl>(window, "MainTabControl");
                    if (ReferenceEquals(tabs.SelectedItem, RequireElement<TabItem>(window, "MeetingsTabItem")))
                        throw new InvalidOperationException("Expected Home to be visible before preload.");
                    typeof(MainWindow).GetMethod("RequestMeetingRefreshForCurrentContext", flags)!
                        .Invoke(window, [MeetingRefreshMode.Fast, "synthetic startup", null, false]);
                    var preloader = (MeetingCatalogPreloader<MeetingCatalogSnapshot>)typeof(MainWindow)
                        .GetField("_meetingCatalogPreloader", flags)!.GetValue(window)!;
                    var paths = new MeetingCatalogPaths(config.AudioOutputDir, config.TranscriptOutputDir, config.WorkDir);
                    var preload = preloader.TryGet(paths) ?? throw new InvalidOperationException("Startup did not begin preloading while Home was visible.");
                    if (!preload.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Synthetic meeting preload did not finish.");
                    if (preload.Result.Records.Count != 1) throw new InvalidOperationException("Preload did not read the synthetic meeting.");
                    var grid = RequireElement<ListView>(window, "MeetingsDataGrid");
                    if (grid.Items.Count != 0) throw new InvalidOperationException("Hidden preload applied meeting rows on the UI thread.");
                    var watch = Stopwatch.StartNew();
                    tabs.SelectedItem = RequireElement<TabItem>(window, "MeetingsTabItem");
                    WaitForCondition(window.Dispatcher, () => grid.Items.Count > 0, TimeSpan.FromSeconds(10));
                    watch.Stop();
                    if (grid.Items.Count != 1) throw new InvalidOperationException("Opening Meetings did not show the preloaded meeting.");
                    if (watch.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidOperationException("Opening the preloaded list took too long.");
                    if (!File.ReadAllText(loggerPath).Contains("Using the preloaded meeting catalog for the visible list.", StringComparison.Ordinal))
                        throw new InvalidOperationException("Opening Meetings did not reuse the completed scan.");
                }
                finally
                {
                    ((CancellationTokenSource)typeof(MainWindow).GetField("_lifetimeCts", flags)!.GetValue(window)!).Cancel();
                    typeof(MainWindow).GetMethod("CancelMeetingBackgroundWork", flags)!.Invoke(window, null);
                    window.Hide();
                }
            });
        }
    }

    public static void VerifyLargeSpeakerBlock()
    {
        lock (CaptureGate)
        {
            GetApplicationDispatcher().Invoke(() =>
            {
                var window = new MeetingDetailWindow
                {
                    Width = 1024, Height = 768, WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -10000, Top = -10000, ShowInTaskbar = false,
                };
                try
                {
                    window.Show();
                    var rows = Enumerable.Range(0, 3000).Select(index => new MeetingTranscriptSegmentRow(
                        $"00:{index / 60:00}:{index % 60:00}", "Speaker 1", $"Sentence number {index}.",
                        "speaker-1", $"segment-{index}", EffectiveSpeakerKey: "speaker-1", SourceSegmentId: $"segment-{index}")).ToArray();
                    var watch = Stopwatch.StartNew();
                    typeof(MeetingDetailWindow).GetField("_allTranscriptSegments", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, rows);
                    typeof(MeetingDetailWindow).GetField("_allTranscriptBlocks", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(window, TranscriptSpeakerBlockBuilder.Build(rows).Select(block => block.AsRow()).ToArray());
                    typeof(MeetingDetailWindow).GetMethod("ApplyTranscriptFilter", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
                    window.UpdateLayout();
                    PumpDispatcher(window.Dispatcher, DispatcherPriority.Loaded);
                    var list = RequireElement<ListBox>(window, "TranscriptSegmentsListBox");
                    var scroller = FindDescendant<ScrollViewer>(list, candidate => candidate.ScrollableHeight > 10)
                        ?? throw new InvalidOperationException("A long speaker block cannot scroll.");
                    scroller.ScrollToVerticalOffset(scroller.ScrollableHeight / 2);
                    PumpDispatcher(window.Dispatcher, DispatcherPriority.Loaded);
                    if (scroller.VerticalOffset <= 0) throw new InvalidOperationException("Scrolling cannot reach the middle of a long speaker block.");
                    RequireElement<TextBox>(window, "TranscriptSearchTextBox").Text = "Sentence number 2999";
                    window.UpdateLayout();
                    PumpDispatcher(window.Dispatcher, DispatcherPriority.Loaded);
                    watch.Stop();
                    if (RequireElement<TextBlock>(window, "TranscriptStatusTextBlock").Text != "1 of 1 speaker blocks")
                        throw new InvalidOperationException("A long speaker block was not searchable.");
                    if (watch.Elapsed > TimeSpan.FromSeconds(15))
                        throw new InvalidOperationException($"A 3,000-passage block took {watch.Elapsed.TotalSeconds:0.0} seconds to display and search.");
                }
                finally { window.Close(); }
            });
        }
    }

    public static WpfRenderEvidence CaptureProcessingShell()
    {
        return CaptureShell(SyntheticShellState.Processing, 1280, 800, 1d);
    }

    public static WpfRenderEvidence CaptureSelectionActiveShell()
    {
        return CaptureShell(SyntheticShellState.SelectionActive, 1280, 800, 1d);
    }

    public static WpfRenderEvidence CaptureCleanupRecommendationShell()
    {
        return CaptureShell(SyntheticShellState.CleanupRecommendation, 1280, 800, 1d);
    }

    public static WpfRenderEvidence CaptureEmptyHealthyShell()
    {
        return CaptureShell(SyntheticShellState.EmptyHealthy, 1280, 800, 1d);
    }

    public static WpfRenderEvidence CaptureShellAt125Dpi(SyntheticShellState state)
    {
        return CaptureShell(state, 1280, 800, 1.25d);
    }

    public static WpfRenderEvidence CaptureShell(
        SyntheticShellState state,
        int logicalWidth,
        int logicalHeight,
        double rasterScale)
    {
        lock (CaptureGate)
        {
            var dispatcher = GetApplicationDispatcher();
            var capture = dispatcher.InvokeAsync(
                () => CaptureShellOnStaThread(state, logicalWidth, logicalHeight, rasterScale));
            if (!capture.Task.Wait(TimeSpan.FromSeconds(15)))
            {
                throw new TimeoutException("WPF render harness did not finish within 15 seconds.");
            }

            try
            {
                return capture.Task.GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("WPF render harness failed.", exception);
            }
        }
    }

    private static Dispatcher GetApplicationDispatcher()
    {
        if (applicationDispatcher is not null)
        {
            return applicationDispatcher;
        }

        ApplicationReady.Reset();
        applicationStartupFailure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var application = new Application
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown,
                };
                application.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/AppPlatform.Shell.Wpf;component/ShellTheme.xaml", UriKind.Relative),
                });
                applicationAnchor = new Window
                {
                    Width = 1,
                    Height = 1,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                };
                application.Startup += (_, _) =>
                {
                    applicationDispatcher = application.Dispatcher;
                    ApplicationReady.Set();
                };
                application.Exit += (_, _) =>
                {
                    if (!ApplicationReady.IsSet)
                    {
                        applicationStartupFailure = new InvalidOperationException(
                            "WPF render harness application stopped before its dispatcher started.");
                        ApplicationReady.Set();
                    }
                };
                application.Run(applicationAnchor);
            }
            catch (Exception exception)
            {
                applicationStartupFailure = exception;
                ApplicationReady.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();

        if (!ApplicationReady.Wait(TimeSpan.FromSeconds(15)))
        {
            throw new TimeoutException("WPF render harness application did not start within 15 seconds.");
        }

        if (applicationStartupFailure is not null)
        {
            throw new InvalidOperationException("WPF render harness application failed to start.", applicationStartupFailure);
        }

        return applicationDispatcher
            ?? throw new InvalidOperationException("WPF render harness application produced no dispatcher.");
    }

    private static WpfRenderEvidence CaptureShellOnStaThread(
        SyntheticShellState state,
        int logicalWidth,
        int logicalHeight,
        double rasterScale)
    {
        var evidenceRoot = Environment.GetEnvironmentVariable("MEETINGRECORDER_WPF_HARNESS_EVIDENCE_ROOT");
        var rootDirectory = Path.Combine(
            string.IsNullOrWhiteSpace(evidenceRoot)
                ? Path.Combine(Path.GetTempPath(), "MeetingRecorderWpfHarness")
                : Path.GetFullPath(evidenceRoot),
            DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss"),
            Guid.NewGuid().ToString("N"));
        var documentsDirectory = Path.Combine(rootDirectory, "documents");
        Directory.CreateDirectory(documentsDirectory);
        var progressPath = Path.Combine(rootDirectory, "harness-progress.log");
        WriteProgress(progressPath, "root-created");

        var previousSynchronizationContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(
            new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

        using var profileScope = AppDataPaths.PushTestAppRoot(rootDirectory);
        var configPath = Path.Combine(rootDirectory, "config", "appsettings.json");
        var configStore = new AppConfigStore(configPath, documentsDirectory);
        var config = configStore.LoadOrCreateAsync().GetAwaiter().GetResult();
        WriteProgress(progressPath, "config-loaded");
        config = PrepareSyntheticShellState(configStore, config, state);
        PrepareSyntheticVoiceProfiles(state);
        WriteProgress(progressPath, "fixture-prepared");
        var liveConfig = new LiveAppConfig(configStore, config);
        var logger = new FileLogWriter(Path.Combine(rootDirectory, "logs", "wpf-harness.log"));
        var window = new MainWindow(liveConfig, logger)
        {
            Width = logicalWidth,
            Height = logicalHeight,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            ShowInTaskbar = false,
        };
        Window? settingsWindow = null;

        try
        {
            window.Show();
            WriteProgress(progressPath, "window-shown");
            window.UpdateLayout();
            FlushDispatcher(window.Dispatcher, DispatcherPriority.Render);
            WriteProgress(progressPath, "initial-rendered");

            if (Math.Abs(window.ActualWidth - logicalWidth) > 0.5 || Math.Abs(window.ActualHeight - logicalHeight) > 0.5)
            {
                throw new InvalidOperationException(
                    $"Requested {logicalWidth}x{logicalHeight} viewport but WPF rendered " +
                    $"{window.ActualWidth:0}x{window.ActualHeight:0}.");
            }

            var homeAction = RequireElement<Button>(window, "HomePrimaryActionButton");
            var settingsAction = RequireElement<Button>(window, "HeaderSettingsButton");
            var tabControl = RequireElement<TabControl>(window, "MainTabControl");
            var shellStatusDetail = RequireElement<TextBlock>(window, "HeaderShellStatusDetailTextBlock");
            if (state is SyntheticShellState.CleanupInBackground or SyntheticShellState.CleanupBackgroundPaused)
            {
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var recoveryPending = typeof(MainWindow).GetField("_automaticRecoveryPending", flags)!;
                WaitForCondition(window.Dispatcher, () => !(bool)recoveryPending.GetValue(window)!, TimeSpan.FromSeconds(10));
                if ((bool)recoveryPending.GetValue(window)!)
                    throw new InvalidOperationException("Synthetic startup recovery did not finish.");
                var ledger = (MeetingCleanupWorkLedgerService)typeof(MainWindow)
                    .GetField("_meetingCleanupWorkLedgerService", flags)!.GetValue(window)!;
                var refreshVersion = typeof(MainWindow).GetField("_meetingRefreshVersion", flags)!;
                var before = (int)refreshVersion.GetValue(window)!;
                typeof(MainWindow).GetMethod("TryStartBackgroundCleanupCatalogRefresh", flags)!.Invoke(window, null);
                if (state == SyntheticShellState.CleanupBackgroundPaused)
                {
                    if ((int)refreshVersion.GetValue(window)! != before || ledger.GetEntries().Any(entry => entry.State == CleanupWorkState.Completed))
                        throw new InvalidOperationException("Paused cleanup must not start a background scan or change artifacts.");
                }
                else
                {
                    WaitForCondition(window.Dispatcher, () => ledger.GetEntries().Any(entry =>
                        entry.Action == MeetingCleanupAction.Archive && entry.State == CleanupWorkState.Completed), TimeSpan.FromSeconds(30));
                    if (!ledger.GetEntries().Any(entry => entry.Action == MeetingCleanupAction.Archive && entry.State == CleanupWorkState.Completed))
                        throw new InvalidOperationException("Safe cleanup did not complete while Home was open.");
                    var dispatching = typeof(MainWindow).GetField("_isDispatchingPendingMeetingCleanupWork", flags)!;
                    WaitForCondition(window.Dispatcher, () => !(bool)dispatching.GetValue(window)!, TimeSpan.FromSeconds(10));
                    typeof(MainWindow).GetMethod("TryScheduleMeetingCleanupAutomaticBatchRefill", flags)!
                        .Invoke(window, [DateTimeOffset.UtcNow]);
                    WaitForCondition(window.Dispatcher, () => ledger.GetEntries().Count(entry =>
                        entry.Action == MeetingCleanupAction.Archive && entry.State == CleanupWorkState.Completed) >= 2, TimeSpan.FromSeconds(30));
                    if (ledger.GetEntries().Count(entry => entry.Action == MeetingCleanupAction.Archive && entry.State == CleanupWorkState.Completed) < 2)
                        throw new InvalidOperationException("Background cleanup did not refill after the first item.");
                    var archiveRoot = MeetingCleanupExecutionService.GetArchiveRoot(config.AudioOutputDir);
                    var recovery = new AutomaticMeetingRecoveryService();
                    var snapshots = Task.Run(() => recovery.FindAsync(archiveRoot)).GetAwaiter().GetResult();
                    if (snapshots.Count(snapshot => snapshot.Receipt.State == "Completed" &&
                        Task.Run(() => recovery.CanRestoreAsync(snapshot, [config.AudioOutputDir, config.TranscriptOutputDir])).GetAwaiter().GetResult()) < 2)
                        throw new InvalidOperationException("Background cleanup must preserve a verified recovery copy.");
                }
                if (!ReferenceEquals(tabControl.SelectedItem, RequireElement<TabItem>(window, "DashboardTabItem")))
                    throw new InvalidOperationException("Background cleanup changed the active tab.");
            }
            var stateToken = state switch
            {
                SyntheticShellState.ImportReviewSetupBlocked => "import-review-setup-blocked",
                SyntheticShellState.ImportReviewReady => "import-review-ready",
                SyntheticShellState.ImportReviewInvalid => "import-review-invalid",
                SyntheticShellState.MeetingDetailClosed => "meeting-detail-closed",
                SyntheticShellState.VoiceProfileDeleteCancelled => "voice-profile-delete-cancelled",
                SyntheticShellState.RetiredSummarySettings => "hosted-summary-consent-cancelled",
                SyntheticShellState.PermanentDeleteCancelled => "permanent-delete-cancelled",
                SyntheticShellState.SettingsRecordingSaved => "settings-recording-saved",
                SyntheticShellState.SettingsRecording => "settings-recording",
                SyntheticShellState.SettingsImportInbox => "settings-import-inbox",
                SyntheticShellState.Processing => "processing",
                SyntheticShellState.SelectionActive => "selection-active",
                SyntheticShellState.CleanupRecommendation => "cleanup-recommendation",
                SyntheticShellState.CleanupRecovery => "cleanup-recovery",
                SyntheticShellState.DenseLibrary => "dense-library",
                SyntheticShellState.CleanupReviewFiltering => "cleanup-review-filtering",
                SyntheticShellState.CleanupInBackground => "cleanup-in-background",
                SyntheticShellState.CleanupBackgroundPaused => "cleanup-background-paused",
                SyntheticShellState.EmptyHealthy => "empty-healthy",
                _ => "setup-blocked",
            };
            if (state is SyntheticShellState.Processing or SyntheticShellState.SelectionActive or SyntheticShellState.CleanupRecommendation or SyntheticShellState.CleanupRecovery or SyntheticShellState.DenseLibrary or SyntheticShellState.CleanupReviewFiltering or SyntheticShellState.PermanentDeleteCancelled or SyntheticShellState.MeetingDetailClosed or SyntheticShellState.ImportReviewSetupBlocked or SyntheticShellState.ImportReviewReady or SyntheticShellState.ImportReviewInvalid)
            {
                tabControl.SelectedItem = RequireElement<TabItem>(window, "MeetingsTabItem");
                WriteProgress(progressPath, "meetings-selected");
                if (state is not (SyntheticShellState.ImportReviewSetupBlocked or SyntheticShellState.ImportReviewReady or SyntheticShellState.ImportReviewInvalid))
                {
                    RequireElement<Button>(window, "RefreshMeetingsButton").RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    WaitForMeetingRows(window);
                    WriteProgress(progressPath, "meeting-rows-loaded");
                    if (state == SyntheticShellState.DenseLibrary)
                    {
                        var list = RequireElement<ListView>(window, "MeetingsDataGrid");
                        WaitForCondition(window.Dispatcher, () => list.Items.Count >= 25, TimeSpan.FromSeconds(10));
                        RequireElement<Border>(window, "MeetingsProcessingStatusBorder").Visibility = Visibility.Visible;
                        RequireElement<Border>(window, "MeetingCleanupReviewBannerBorder").Visibility = Visibility.Visible;
                        window.UpdateLayout();
                        FlushDispatcher(window.Dispatcher, DispatcherPriority.Render);
                        var firstItem = list.ItemContainerGenerator.ContainerFromIndex(0) as ListViewItem
                            ?? throw new InvalidOperationException("Meeting rows were not rendered.");
                        DependencyObject? ancestor = firstItem;
                        while (ancestor is not null && ancestor is not ScrollContentPresenter)
                            ancestor = VisualTreeHelper.GetParent(ancestor);
                        var viewport = ancestor as ScrollContentPresenter
                            ?? throw new InvalidOperationException("Meeting list viewport is unavailable.");
                        var rows = Enumerable.Range(0, list.Items.Count)
                            .Select(index => list.ItemContainerGenerator.ContainerFromIndex(index) as ListViewItem)
                            .Where(item => item is { IsVisible: true })
                            .Count(item =>
                            {
                                var bounds = item!.TransformToAncestor(viewport).TransformBounds(new Rect(item.RenderSize));
                                return bounds.Top >= 0 && bounds.Bottom <= viewport.ActualHeight;
                            });
                        var minimumRows = logicalWidth * rasterScale <= 1024 ? 10 : 12;
                        if (rows < minimumRows)
                            throw new InvalidOperationException($"Only {rows} full meeting rows fit; expected at least {minimumRows}.");
                        if (logicalWidth == 1280 && rasterScale == 1d)
                        {
                            list.SelectedItems.Add(list.Items[0]);
                            list.SelectedItems.Add(list.Items[1]);
                            var oldItems = list.ItemsSource;
                            RequireElement<Button>(window, "RefreshMeetingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            WaitForCondition(window.Dispatcher, () => !ReferenceEquals(oldItems, list.ItemsSource), TimeSpan.FromSeconds(10));
                            if (ReferenceEquals(oldItems, list.ItemsSource) || list.SelectedItems.Count != 2)
                                throw new InvalidOperationException("Refreshing must preserve both selected meetings.");

                            list.SelectedItems.Remove(list.SelectedItems[1]);
                            var titleDraft = RequireElement<TextBox>(window, "SelectedMeetingTitleTextBox");
                            titleDraft.Text = "Unsaved title draft";
                            oldItems = list.ItemsSource;
                            RequireElement<Button>(window, "RefreshMeetingsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            WaitForCondition(window.Dispatcher, () => !ReferenceEquals(oldItems, list.ItemsSource), TimeSpan.FromSeconds(10));
                            if (ReferenceEquals(oldItems, list.ItemsSource) || list.SelectedItems.Count != 1 || titleDraft.Text != "Unsaved title draft")
                                throw new InvalidOperationException("Refreshing must preserve the selected meeting and its title draft.");

                            var toolsButton = RequireElement<Button>(window, "MeetingsToolsButton");
                            toolsButton.Focus();
                            toolsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            var overlay = RequireElement<Border>(window, "MeetingsToolsOverlay");
                            var source = PresentationSource.FromVisual(window)
                                ?? throw new InvalidOperationException("Meeting window has no presentation source.");
                            overlay.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
                            {
                                RoutedEvent = Keyboard.PreviewKeyDownEvent,
                            });
                            if (overlay.Visibility == Visibility.Visible || !ReferenceEquals(Keyboard.FocusedElement, toolsButton))
                                throw new InvalidOperationException("Escape must close meeting activity and restore focus to its opener.");
                            list.SelectedItems.Clear();
                        }
                    }
                    if (state == SyntheticShellState.SelectionActive)
                    {
                        var meetings = RequireElement<ListView>(window, "MeetingsDataGrid");
                        meetings.SelectedItem = meetings.Items[0];
                        window.UpdateLayout();
                        FlushDispatcher(window.Dispatcher, DispatcherPriority.Render);
                    }

                    if (state == SyntheticShellState.CleanupReviewFiltering)
                    {
                        var list = RequireElement<ListView>(window, "MeetingsDataGrid");
                        var row = list.Items[0];
                        var meeting = (MeetingOutputRecord)(row.GetType().GetProperty("Source")?.GetValue(row)
                            ?? throw new InvalidOperationException("Synthetic meeting source is missing."));
                        MeetingCleanupRecommendation Recommendation(string id, MeetingCleanupAction action, bool automatic) =>
                            new(id, action, MeetingCleanupConfidence.High, id, "Synthetic recommendation", meeting.Stem,
                                [meeting.Stem], automatic, null, null);
                        var recommendations = new[] { Recommendation("automatic", MeetingCleanupAction.GenerateSpeakerLabels, true),
                            Recommendation("optional", MeetingCleanupAction.Rename, false),
                            Recommendation("failed", MeetingCleanupAction.GenerateSpeakerLabels, true) };
                        var fields = BindingFlags.Instance | BindingFlags.NonPublic;
                        typeof(MainWindow).GetField("_meetingCleanupRecommendations", fields)!.SetValue(window, recommendations);
                        var ledger = (MeetingCleanupWorkLedgerService)typeof(MainWindow).GetField("_meetingCleanupWorkLedgerService", fields)!.GetValue(window)!;
                        ledger.Record("failed", CleanupWorkState.Failed, action: MeetingCleanupAction.GenerateSpeakerLabels);
                        ledger.Record("unlinked", CleanupWorkState.ManualReview, detail: "Unknown outcome", action: MeetingCleanupAction.Merge);
                        typeof(MainWindow).GetMethod("UpdateMeetingCleanupRecommendationsEditor", fields)!.Invoke(window, [null]);
                        RequireElement<Button>(window, "MeetingsToolsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var attention = RequireElement<DataGrid>(window, "MeetingAttentionDataGrid");
                        if (attention.Items.Count != 2 || !RequireElement<Button>(window, "MeetingsToolsButton").Content.ToString()!.StartsWith("2 ", StringComparison.Ordinal))
                            throw new InvalidOperationException("Attention count must match the linked and unlinked entries, regardless of meeting selection.");
                        var attentionSearch = RequireElement<TextBox>(window, "MeetingAttentionSearchTextBox");
                        attentionSearch.Text = "unlinked";
                        if (attention.Items.Count != 1 || !RequireElement<TextBlock>(window, "MeetingAttentionStatusTextBlock").Text.Contains("1 of 2", StringComparison.Ordinal))
                            throw new InvalidOperationException("Attention search must disclose both the filtered and total counts.");
                        attentionSearch.Clear();
                        if (attention.Items.Count != 2) throw new InvalidOperationException("Clearing attention search must restore all counted items.");
                        window.UpdateLayout();
                        FlushDispatcher(window.Dispatcher, DispatcherPriority.Render);
                        SaveScreenshot(window, Path.Combine(rootDirectory, "attention-before.png"), rasterScale);
                        var orphan = attention.Items.Cast<object>().Single(item =>
                            (string?)item.GetType().GetProperty("Meeting")!.GetValue(item) == "Unlinked record");
                        attention.SelectedItem = orphan;
                        if (!RequireElement<TextBlock>(window, "MeetingAttentionActionStatusTextBlock").Text.Contains("Recorded detail: Unknown outcome", StringComparison.Ordinal))
                            throw new InvalidOperationException("The selected unlinked record must expose its recorded details.");
                        var acknowledge = RequireElement<Button>(window, "AcknowledgeMeetingAttentionButton");
                        if (!acknowledge.IsEnabled) throw new InvalidOperationException("An unlinked unknown item must be acknowledgeable.");
                        acknowledge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if (attention.Items.Count != 1 || ledger.GetEntries().Single(entry => entry.Fingerprint == "unlinked").State != CleanupWorkState.AcknowledgedUnknown ||
                            RequireElement<DataGrid>(window, "AcknowledgedAttentionDataGrid").Items.Count != 1)
                            throw new InvalidOperationException("Acknowledgment must remove the attention item while preserving unknown history.");
                        var acknowledged = RequireElement<DataGrid>(window, "AcknowledgedAttentionDataGrid");
                        acknowledged.SelectedItem = acknowledged.Items[0];
                        if (!RequireElement<TextBlock>(window, "AcknowledgedAttentionDetailsTextBlock").Text.Contains("Recorded detail: Unknown outcome", StringComparison.Ordinal))
                            throw new InvalidOperationException("Acknowledged history must still expose the recorded details.");
                        RequireElement<Expander>(window, "MeetingsOtherActivityExpander").IsExpanded = true;
                        var review = RequireElement<Expander>(window, "LegacyMeetingCleanupReviewExpander");
                        review.IsExpanded = true;
                        review.BringIntoView();
                        var grid = RequireElement<DataGrid>(window, "MeetingCleanupRecommendationsDataGrid");
                        var showAll = RequireElement<CheckBox>(window, "ShowAllCleanupSuggestionsCheckBox");
                        if (grid.Items.Count != 1) throw new InvalidOperationException("Review must initially show only failed work.");
                        showAll.IsChecked = true;
                        if (grid.Items.Count != 3) throw new InvalidOperationException("Show all must include automatic and optional work.");
                        showAll.IsChecked = false;
                        window.UpdateLayout();
                    }

                    if (state == SyntheticShellState.CleanupRecommendation)
                    {
                        RequireElement<Button>(window, "MeetingsToolsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        RequireElement<Expander>(window, "MeetingsOtherActivityExpander").IsExpanded = true;
                        WaitForCleanupRecommendation(window);
                        WriteProgress(progressPath, "cleanup-recommendation-loaded");
                    }
                    if (state == SyntheticShellState.CleanupRecovery)
                    {
                        RequireElement<Button>(window, "MeetingsToolsButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        RequireElement<Expander>(window, "MeetingsOtherActivityExpander").IsExpanded = true;
                        var restore = RequireElement<Button>(window, "RestoreAutomaticBackupButton");
                        var transcript = Path.Combine(config.TranscriptOutputDir, "synthetic-recovery.md");
                        WaitForCondition(window.Dispatcher, () => restore.IsVisible &&
                            RequireElement<Button>(window, "RefreshMeetingsButton").IsEnabled, TimeSpan.FromSeconds(10));
                        if (!restore.IsVisible) throw new InvalidOperationException("Recovery action was not shown.");
                        restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        WaitForCondition(window.Dispatcher, () => File.Exists(transcript), TimeSpan.FromSeconds(10));
                        if (!File.Exists(transcript) || File.ReadAllText(transcript) != "original transcript")
                            throw new InvalidOperationException("Recovery did not restore the original transcript.");
                    }
                }
            }

            if (state is SyntheticShellState.ImportReviewSetupBlocked or SyntheticShellState.ImportReviewReady or SyntheticShellState.ImportReviewInvalid)
            {
                return CaptureExternalAudioImportReview(
                    window,
                    logicalWidth,
                    logicalHeight,
                    rasterScale,
                    rootDirectory,
                    state);
            }

            if (state == SyntheticShellState.PermanentDeleteCancelled)
            {
                return CapturePermanentDeleteCancellation(
                    window,
                    logicalWidth,
                    logicalHeight,
                    rasterScale,
                    rootDirectory);
            }

            if (state == SyntheticShellState.MeetingDetailClosed)
            {
                return CaptureMeetingDetailClose(
                    window,
                    logicalWidth,
                    logicalHeight,
                    rasterScale,
                    rootDirectory);
            }

            IReadOnlyList<string> settingsInteractionTrace = Array.Empty<string>();
            if (state is SyntheticShellState.SettingsRecording or SyntheticShellState.SettingsRecordingSaved or SyntheticShellState.SettingsImportInbox or SyntheticShellState.RetiredSummarySettings or SyntheticShellState.VoiceProfileDeleteCancelled)
            {
                if (!settingsAction.Focus())
                {
                    throw new InvalidOperationException("Open Settings must accept focus before opening the Settings window.");
                }

                settingsAction.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                settingsWindow = Application.Current.Windows
                    .Cast<Window>()
                    .Single(candidate => IsVisibleCaptureWindow(candidate, window));
                settingsWindow.UpdateLayout();
                FlushDispatcher(settingsWindow.Dispatcher, DispatcherPriority.Render);
                WriteProgress(progressPath, "settings-opened");

                if (state == SyntheticShellState.RetiredSummarySettings)
                {
                    return CaptureRetiredSummarySettingsSafe(
                        window,
                        settingsWindow,
                        liveConfig,
                        logicalWidth,
                        logicalHeight,
                        rasterScale,
                        rootDirectory);
                }

                if (state == SyntheticShellState.VoiceProfileDeleteCancelled)
                {
                    return CaptureVoiceProfileDeleteCancellation(
                        window,
                        settingsWindow,
                        logicalWidth,
                        logicalHeight,
                        rasterScale,
                        rootDirectory);
                }

                if (state == SyntheticShellState.SettingsImportInbox)
                {
                    return CaptureImportInboxSettings(
                        window,
                        settingsWindow,
                        logicalWidth,
                        logicalHeight,
                        rasterScale,
                        rootDirectory);
                }

                if (state == SyntheticShellState.SettingsRecordingSaved)
                {
                    settingsInteractionTrace = SaveHarmlessSettingsEdit(settingsWindow, window, liveConfig);
                    WriteProgress(progressPath, "settings-edit-saved");
                }
            }

            var scaleToken = ((int)Math.Round(rasterScale * 100d)).ToString();
            var screenshotPath = Path.Combine(rootDirectory, $"{stateToken}-{logicalWidth}x{logicalHeight}-{scaleToken}.png");
            var automationTracePath = Path.Combine(rootDirectory, $"{stateToken}-automation-tree-{scaleToken}.txt");
            var keyboardTracePath = Path.Combine(rootDirectory, $"{stateToken}-keyboard-trace-{scaleToken}.txt");

            SaveScreenshot(settingsWindow ?? window, screenshotPath, rasterScale);
            var traceElements = state is SyntheticShellState.SettingsRecording or SyntheticShellState.SettingsRecordingSaved
                ? new FrameworkElement[]
                {
                    RequireElement<Button>(settingsWindow!, "SettingsRecordingSectionButton"),
                    RequireElement<Button>(settingsWindow!, "SaveChangesButton"),
                    RequireElement<TextBlock>(settingsWindow!, "FooterStatusTextBlock"),
                    RequireElement<CheckBox>(window, "ConfigCalendarTitleFallbackCheckBox"),
                }
                : state is SyntheticShellState.Processing or SyntheticShellState.SelectionActive or SyntheticShellState.CleanupRecommendation or SyntheticShellState.DenseLibrary or SyntheticShellState.CleanupReviewFiltering
                ? new FrameworkElement[]
                {
                    homeAction,
                    tabControl,
                    shellStatusDetail,
                    RequireElement<ListView>(window, "MeetingsDataGrid"),
                    RequireElement<Border>(window, "MeetingsListBorder"),
                    RequireElement<Border>(window, "MeetingSelectionCommandBarBorder"),
                    RequireElement<Border>(window, "MeetingsProcessingStatusBorder"),
                    RequireElement<TextBlock>(window, "SelectedMeetingInspectorTitleTextBlock"),
                    RequireElement<Border>(window, "MeetingCleanupReviewBannerBorder"),
                    RequireElement<TextBlock>(window, "MeetingCleanupReviewBannerTextBlock"),
                    RequireElement<Button>(window, "RestoreAutomaticBackupButton"),
                    RequireElement<TextBlock>(window, "DashboardModelReadinessTextBlock"),
                }
                : new FrameworkElement[]
                {
                    homeAction,
                    tabControl,
                    shellStatusDetail,
                    RequireElement<TextBlock>(window, "DashboardModelReadinessTextBlock"),
                };
            File.WriteAllLines(automationTracePath, CreateAutomationTrace(traceElements));
            var keyboardTrace = settingsWindow is null
                ? CreateKeyboardTrace(settingsAction, tabControl)
                : settingsInteractionTrace.Concat(CreateSettingsKeyboardTrace(settingsWindow, settingsAction));
            File.WriteAllLines(keyboardTracePath, keyboardTrace);

            return new WpfRenderEvidence(rootDirectory, screenshotPath, automationTracePath, keyboardTracePath);
        }
        finally
        {
            WriteProgress(progressPath, "capture-cleanup-started");
            settingsWindow?.Hide();
            WriteProgress(progressPath, "settings-hidden");
            window.Hide();
            WriteProgress(progressPath, "main-window-hidden");
            SynchronizationContext.SetSynchronizationContext(previousSynchronizationContext);
            WriteProgress(progressPath, "synchronization-context-restored");
        }
    }

    private static AppConfig PrepareSyntheticShellState(
        AppConfigStore configStore,
        AppConfig config,
        SyntheticShellState state)
    {
        if (state is SyntheticShellState.DenseLibrary or SyntheticShellState.CleanupReviewFiltering)
        {
            Directory.CreateDirectory(config.AudioOutputDir);
            Directory.CreateDirectory(config.TranscriptOutputDir);
            var builder = new ArtifactPathBuilder();
            for (var index = 0; index < 30; index++)
            {
                var stem = builder.BuildFileStem(MeetingPlatform.Teams,
                    new DateTimeOffset(2026, 9, 29, 15, 0, 0, TimeSpan.Zero).AddMinutes(-index),
                    $"Synthetic library meeting {index:D2}");
                WriteSyntheticWaveFile(Path.Combine(config.AudioOutputDir, stem + ".wav"));
                File.WriteAllText(Path.Combine(config.TranscriptOutputDir, stem + ".md"), "## Transcript\nSynthetic meeting.");
            }
            var libraryConfig = config with { SmartCleanupEnabled = false, MeetingsViewPresetInitialized = true };
            configStore.SaveAsync(libraryConfig).GetAwaiter().GetResult();
            return libraryConfig;
        }

        if (state is SyntheticShellState.CleanupInBackground or SyntheticShellState.CleanupBackgroundPaused)
        {
            Directory.CreateDirectory(config.AudioOutputDir);
            Directory.CreateDirectory(config.TranscriptOutputDir);
            var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
            Directory.CreateDirectory(sidecars);
            for (var index = 0; index < 2; index++)
            {
                var stem = new ArtifactPathBuilder().BuildFileStem(MeetingPlatform.Teams,
                    new DateTimeOffset(2026, 9, 29, 15, 0, 0, TimeSpan.Zero).AddHours(index), "Microsoft Teams");
                WriteSyntheticWaveFile(Path.Combine(config.AudioOutputDir, stem + ".wav"));
                File.WriteAllText(Path.Combine(config.TranscriptOutputDir, stem + ".md"), "Synthetic transcript");
                File.WriteAllText(Path.Combine(sidecars, stem + ".json"), "{}");
                File.WriteAllText(Path.Combine(sidecars, stem + ".ready"), "ready");
            }
            var cleanupConfig = config with { SmartCleanupEnabled = state == SyntheticShellState.CleanupInBackground };
            configStore.SaveAsync(cleanupConfig).GetAwaiter().GetResult();
            return cleanupConfig;
        }

        if (state is SyntheticShellState.EmptyHealthy or SyntheticShellState.ImportReviewReady)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(config.TranscriptionModelPath)!);
            using var model = File.Create(config.TranscriptionModelPath);
            model.SetLength(WhisperModelService.MinimumExpectedModelBytes + 1);
            return config;
        }

        if (state is not (SyntheticShellState.Processing or SyntheticShellState.SelectionActive or SyntheticShellState.CleanupRecommendation or SyntheticShellState.CleanupRecovery or SyntheticShellState.PermanentDeleteCancelled or SyntheticShellState.MeetingDetailClosed))
        {
            return config;
        }

        var processingConfig = config with
        {
            MeetingsViewPreset = state == SyntheticShellState.CleanupRecommendation
                ? MeetingsViewPreset.NeedsAttention
                : MeetingsViewPreset.Processing,
            MeetingsViewPresetInitialized = true,
            SmartCleanupEnabled = state is SyntheticShellState.CleanupRecommendation or SyntheticShellState.CleanupRecovery ? false : config.SmartCleanupEnabled,
        };
        var pathBuilder = new ArtifactPathBuilder();
        var sessionId = "synthetic-processing";
        var sessionRoot = pathBuilder.BuildSessionRoot(processingConfig.WorkDir, sessionId);
        Directory.CreateDirectory(sessionRoot);
        var startedAtUtc = new DateTimeOffset(2026, 9, 29, 15, 0, 0, TimeSpan.Zero);
        var manifest = new MeetingSessionManifest
        {
            SessionId = sessionId,
            Platform = MeetingPlatform.Teams,
            DetectedTitle = "Synthetic processing review",
            StartedAtUtc = startedAtUtc,
            State = SessionState.Processing,
            DetectionEvidence = Array.Empty<DetectionSignal>(),
            RawChunkPaths = Array.Empty<string>(),
            MicrophoneChunkPaths = Array.Empty<string>(),
            TranscriptionStatus = new ProcessingStageStatus(
                "transcription",
                StageExecutionState.Running,
                startedAtUtc,
                "Synthetic fixture: transcribing locally."),
            DiarizationStatus = new ProcessingStageStatus(
                "diarization",
                StageExecutionState.NotStarted,
                startedAtUtc,
                null),
            PublishStatus = new ProcessingStageStatus(
                "publish",
                StageExecutionState.NotStarted,
                startedAtUtc,
                null),
        };
        var manifestPath = Path.Combine(sessionRoot, "manifest.json");
        new SessionManifestStore(pathBuilder).SaveAsync(manifest, manifestPath).GetAwaiter().GetResult();
        if (state is SyntheticShellState.CleanupRecommendation or SyntheticShellState.CleanupRecovery or SyntheticShellState.PermanentDeleteCancelled)
        {
            var artifactPath = Path.Combine(
                processingConfig.AudioOutputDir,
                pathBuilder.BuildFileStem(MeetingPlatform.Teams, startedAtUtc, manifest.DetectedTitle) + ".wav");
            Directory.CreateDirectory(Path.GetDirectoryName(artifactPath)!);
            File.WriteAllBytes(artifactPath, Array.Empty<byte>());
            if (state is SyntheticShellState.CleanupRecommendation or SyntheticShellState.CleanupRecovery)
            {
                var recovery = new AutomaticMeetingRecoveryService();
                var archiveRoot = MeetingCleanupExecutionService.GetArchiveRoot(processingConfig.AudioOutputDir);
                var stem = pathBuilder.BuildFileStem(MeetingPlatform.Teams, startedAtUtc, manifest.DetectedTitle);
                Task.Run(async () =>
                {
                    var transcript = Path.Combine(processingConfig.TranscriptOutputDir, "synthetic-recovery.md");
                    if (state == SyntheticShellState.CleanupRecovery)
                    {
                        Directory.CreateDirectory(processingConfig.TranscriptOutputDir);
                        await File.WriteAllTextAsync(transcript, "original transcript");
                    }
                    var snapshot = await recovery.PrepareAsync(archiveRoot, "synthetic-recovery", "Archive", [stem],
                        state == SyntheticShellState.CleanupRecovery ? [artifactPath, transcript] : [artifactPath]);
                    await recovery.SetStateAsync(snapshot, "Completed");
                    if (state == SyntheticShellState.CleanupRecovery) File.Delete(transcript);
                }).GetAwaiter().GetResult();
            }
        }
        configStore.SaveAsync(processingConfig).GetAwaiter().GetResult();
        return processingConfig;
    }

    private static void PrepareSyntheticVoiceProfiles(SyntheticShellState state)
    {
        if (state != SyntheticShellState.VoiceProfileDeleteCancelled)
        {
            return;
        }

        var profileStore = new VoiceProfileStore(AppDataPaths.GetVoiceProfileStorePath());
        Task.Run(() => profileStore.SaveAsync(
                new VoiceProfileStoreDocument(
                    VoiceProfileStore.CurrentSchemaVersion,
                    DateTimeOffset.UtcNow,
                    [
                        new VoiceProfile(
                            "synthetic-voice-profile",
                            "Synthetic Voice Profile",
                            "embedding.onnx",
                            3,
                            [1f, 0f, 0f],
                            2,
                            ["synthetic-meeting"],
                            null,
                            VoiceProfileStatus.Active),
                    ])))
            .GetAwaiter()
            .GetResult();
    }

    private static void WaitForMeetingRows(FrameworkElement window)
    {
        var meetings = RequireElement<ListView>(window, "MeetingsDataGrid");
        WaitForCondition(window.Dispatcher, () => meetings.Items.Count > 0, TimeSpan.FromSeconds(10));

        if (meetings.Items.Count == 0)
        {
            throw new InvalidOperationException("Synthetic processing manifest did not appear in the Meetings workspace.");
        }
        window.UpdateLayout();
        FlushDispatcher(window.Dispatcher, DispatcherPriority.Render);
    }

    private static WpfRenderEvidence CaptureExternalAudioImportReview(
        Window window,
        int logicalWidth,
        int logicalHeight,
        double rasterScale,
        string rootDirectory,
        SyntheticShellState state)
    {
        var sourcePath = Path.Combine(rootDirectory, "synthetic-import.wav");
        if (state == SyntheticShellState.ImportReviewInvalid)
        {
            File.WriteAllBytes(sourcePath, []);
        }
        else
        {
            WriteSyntheticWaveFile(sourcePath);
        }
        File.SetLastWriteTimeUtc(sourcePath, DateTime.UtcNow.AddMinutes(-1));

        var addImports = typeof(MainWindow).GetMethod(
            "AddExternalAudioImportsAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Import review action is unavailable to the WPF harness.");
        var addTask = addImports.Invoke(
            window,
            [new[] { sourcePath }, ExternalAudioImportMethod.FilePicker]) as Task
            ?? throw new InvalidOperationException("Import review action did not return a task.");
        WaitForCondition(window.Dispatcher, () => addTask.IsCompleted, TimeSpan.FromSeconds(10));
        addTask.GetAwaiter().GetResult();

        var reviewBorder = RequireElement<Border>(window, "ExternalAudioImportReviewBorder");
        var reviewGrid = RequireElement<DataGrid>(window, "ExternalAudioImportDataGrid");
        var reviewSummary = RequireElement<TextBlock>(window, "ExternalAudioImportSummaryTextBlock");
        var privacyNotice = RequireElement<TextBlock>(window, "ExternalAudioImportPrivacyNoticeTextBlock");
        var queueButton = RequireElement<Button>(window, "QueueExternalAudioImportsButton");
        var titleEditor = RequireElement<TextBox>(window, "ExternalAudioImportTitleTextBox");
        WaitForCondition(
            window.Dispatcher,
            () => reviewBorder.Visibility == Visibility.Visible && reviewGrid.Items.Count == 1,
            TimeSpan.FromSeconds(10));
        var expectQueueEnabled = state != SyntheticShellState.ImportReviewInvalid;
        if (reviewBorder.Visibility != Visibility.Visible ||
            reviewGrid.Items.Count != 1 ||
            queueButton.IsEnabled != expectQueueEnabled)
        {
            throw new InvalidOperationException("Synthetic import review must show one safely stageable row.");
        }

        var expectedSummary = state switch
        {
            SyntheticShellState.ImportReviewSetupBlocked => "1 import row(s): 0 ready, 1 setup blocked",
            SyntheticShellState.ImportReviewReady => "1 import row(s): 1 ready, 0 setup blocked",
            SyntheticShellState.ImportReviewInvalid => "1 import row(s): 0 ready, 0 setup blocked",
            _ => throw new InvalidOperationException("Unsupported import review fixture state."),
        };
        if (!reviewSummary.Text.StartsWith(expectedSummary, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Synthetic import review did not show its expected safe preflight state.");
        }

        if (reviewGrid.Columns.Count != 8 || reviewGrid.Columns.Any(column => column.ActualWidth < 85d))
        {
            throw new InvalidOperationException("Import review columns must retain readable widths at the supported viewport.");
        }

        if (!privacyNotice.Text.Contains("Original files stay in place", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Import review must visibly state the source-retention boundary.");
        }

        window.UpdateLayout();
        FlushDispatcher(window.Dispatcher, DispatcherPriority.Render);
        var scaleToken = ((int)Math.Round(rasterScale * 100d)).ToString();
        var stateToken = state switch
        {
            SyntheticShellState.ImportReviewSetupBlocked => "import-review-setup-blocked",
            SyntheticShellState.ImportReviewReady => "import-review-ready",
            SyntheticShellState.ImportReviewInvalid => "import-review-invalid",
            _ => throw new InvalidOperationException("Unsupported import review fixture state."),
        };
        var screenshotPath = Path.Combine(rootDirectory, $"{stateToken}-{logicalWidth}x{logicalHeight}-{scaleToken}.png");
        var automationTracePath = Path.Combine(rootDirectory, $"{stateToken}-automation-tree-{scaleToken}.txt");
        var keyboardTracePath = Path.Combine(rootDirectory, $"{stateToken}-keyboard-trace-{scaleToken}.txt");
        SaveScreenshot(window, screenshotPath, rasterScale);
        var automationTrace = CreateAutomationTrace(
            reviewBorder,
            reviewGrid,
            reviewSummary,
            privacyNotice,
            queueButton,
            titleEditor);
        if (automationTrace.Any(line => line.Contains(rootDirectory, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Import review evidence must not expose the synthetic source locator.");
        }

        File.WriteAllLines(automationTracePath, automationTrace);
        if (!reviewGrid.Focus())
        {
            throw new InvalidOperationException("Import review grid must accept keyboard focus after adding a file.");
        }

        var keyboardTrace = new List<string> { "Focus: " + GetFocusedName() };
        if (!titleEditor.Focus())
        {
            throw new InvalidOperationException("Import review title editor must accept keyboard focus.");
        }

        keyboardTrace.Add("Focus: " + GetFocusedName());
        File.WriteAllLines(keyboardTracePath, keyboardTrace);
        return new WpfRenderEvidence(rootDirectory, screenshotPath, automationTracePath, keyboardTracePath);
    }

    private static WpfRenderEvidence CaptureImportInboxSettings(
        Window window,
        Window settingsWindow,
        int logicalWidth,
        int logicalHeight,
        double rasterScale,
        string rootDirectory)
    {
        var filesSection = RequireElement<Button>(settingsWindow, "SettingsFilesAndUpdatesSectionButton");
        filesSection.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var inboxEnabled = RequireElement<CheckBox>(window, "ConfigImportInboxEnabledCheckBox");
        var inboxPath = RequireElement<TextBox>(window, "ConfigImportInboxDirTextBox");
        var rescan = RequireElement<Button>(window, "RescanImportInboxButton");
        var status = RequireElement<TextBlock>(window, "ConfigImportInboxStatusTextBlock");
        WaitForCondition(
            settingsWindow.Dispatcher,
            () => inboxEnabled.IsVisible && inboxPath.IsVisible && status.IsVisible,
            TimeSpan.FromSeconds(10));
        if (!inboxEnabled.IsVisible || inboxEnabled.IsChecked == true ||
            !status.Text.StartsWith("Paused.", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Synthetic Inbox settings must show the disabled-safe default and clear recovery copy.");
        }

        settingsWindow.UpdateLayout();
        FlushDispatcher(settingsWindow.Dispatcher, DispatcherPriority.Render);
        var scaleToken = ((int)Math.Round(rasterScale * 100d)).ToString();
        var screenshotPath = Path.Combine(rootDirectory, $"settings-import-inbox-{logicalWidth}x{logicalHeight}-{scaleToken}.png");
        var automationTracePath = Path.Combine(rootDirectory, $"settings-import-inbox-automation-tree-{scaleToken}.txt");
        var keyboardTracePath = Path.Combine(rootDirectory, $"settings-import-inbox-keyboard-trace-{scaleToken}.txt");
        SaveScreenshot(settingsWindow, screenshotPath, rasterScale);
        var automationTrace = CreateAutomationTrace(filesSection, inboxEnabled, inboxPath, rescan, status);
        if (automationTrace.Any(line => line.Contains(rootDirectory, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Import Inbox settings evidence must not expose the synthetic path.");
        }

        File.WriteAllLines(automationTracePath, automationTrace);
        if (!inboxEnabled.Focus())
        {
            throw new InvalidOperationException("Import Inbox opt-in must accept keyboard focus.");
        }

        File.WriteAllLines(keyboardTracePath, ["Focus: " + GetFocusedName()]);
        return new WpfRenderEvidence(rootDirectory, screenshotPath, automationTracePath, keyboardTracePath);
    }

    private static void WriteSyntheticWaveFile(string path)
    {
        const int sampleRate = 16_000;
        const short channels = 1;
        const short bitsPerSample = 16;
        const int durationSeconds = 1;
        var byteRate = sampleRate * channels * bitsPerSample / 8;
        var dataLength = byteRate * durationSeconds;
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataLength);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write((short)(channels * bitsPerSample / 8));
        writer.Write(bitsPerSample);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        writer.Write(dataLength);
        writer.Write(new byte[dataLength]);
    }

    private static void WriteProgress(string path, string stage)
    {
        File.AppendAllText(path, $"{DateTimeOffset.UtcNow:O} {stage}{Environment.NewLine}");
    }

    private static void WaitForCleanupRecommendation(FrameworkElement window)
    {
        var banner = RequireElement<Border>(window, "MeetingCleanupReviewBannerBorder");
        WaitForCondition(window.Dispatcher, () => banner.Visibility == Visibility.Visible, TimeSpan.FromSeconds(10));

        if (banner.Visibility != Visibility.Visible)
        {
            throw new InvalidOperationException("Synthetic cleanup recommendation did not become visible.");
        }
        window.UpdateLayout();
        FlushDispatcher(window.Dispatcher, DispatcherPriority.Render);
    }

    private static void WaitForCondition(
        Dispatcher dispatcher,
        Func<bool> condition,
        TimeSpan timeout)
    {
        if (condition())
        {
            return;
        }

        var deadline = DateTime.UtcNow.Add(timeout);
        var frame = new DispatcherFrame();
        using var signal = new System.Threading.Timer(
            _ => dispatcher.BeginInvoke(
                new Action(() =>
                {
                    if (condition() || DateTime.UtcNow >= deadline)
                    {
                        frame.Continue = false;
                    }
                }),
                DispatcherPriority.Send),
            null,
            TimeSpan.FromMilliseconds(25),
            TimeSpan.FromMilliseconds(25));
        Dispatcher.PushFrame(frame);
    }

    private static void FlushDispatcher(Dispatcher dispatcher, DispatcherPriority priority)
    {
        if (dispatcher.CheckAccess())
        {
            return;
        }

        dispatcher.Invoke(() => { }, priority);
    }

    private static void PumpDispatcher(Dispatcher dispatcher, DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static bool IsVisibleCaptureWindow(Window candidate, Window currentWindow)
    {
        return candidate.IsVisible &&
            !ReferenceEquals(candidate, currentWindow) &&
            !ReferenceEquals(candidate, applicationAnchor);
    }

    private static T RequireElement<T>(FrameworkElement window, string name)
        where T : FrameworkElement
    {
        return window.FindName(name) as T
            ?? throw new InvalidOperationException($"Could not find WPF element '{name}'.");
    }

    private static void SaveScreenshot(FrameworkElement element, string path, double rasterScale)
    {
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth * rasterScale));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight * rasterScale));
        var dpi = 96d * rasterScale;
        var bitmap = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(element);

        using var stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
    }

    private static IReadOnlyList<string> CreateAutomationTrace(params FrameworkElement[] elements)
    {
        return elements.Select(element =>
        {
            var peer = UIElementAutomationPeer.CreatePeerForElement(element)
                ?? FrameworkElementAutomationPeer.CreatePeerForElement(element);
            var name = AutomationProperties.GetName(element);
            return string.Join(" | ", new[]
            {
                element.Name,
                peer?.GetAutomationControlType().ToString() ?? "None",
                string.IsNullOrWhiteSpace(name) ? peer?.GetName() ?? string.Empty : name,
                peer?.IsKeyboardFocusable().ToString() ?? "False",
            });
        }).ToArray();
    }

    private static IReadOnlyList<string> CreateKeyboardTrace(Button settingsAction, TabControl tabControl)
    {
        var trace = new List<string>();
        if (!settingsAction.IsEnabled)
        {
            throw new InvalidOperationException("Open Settings must be enabled in the synthetic profile.");
        }

        if (!settingsAction.Focus())
        {
            throw new InvalidOperationException("Open Settings must accept keyboard focus.");
        }
        trace.Add("Focus: " + GetFocusedName());

        settingsAction.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        trace.Add("Tab: " + GetFocusedName());

        if (!tabControl.Focus())
        {
            throw new InvalidOperationException("Primary navigation must accept keyboard focus.");
        }
        trace.Add("Primary navigation: " + GetFocusedName());
        return trace;
    }

    private static IReadOnlyList<string> CreateSettingsKeyboardTrace(
        Window settingsWindow,
        Button settingsAction)
    {
        var sectionButton = RequireElement<Button>(settingsWindow, "SettingsRecordingSectionButton");
        if (!sectionButton.Focus())
        {
            throw new InvalidOperationException("Settings Recording section must accept keyboard focus.");
        }

        var trace = new List<string>
        {
            "Focus: " + GetFocusedName(),
        };
        sectionButton.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        trace.Add("Tab: " + GetFocusedName());

        var source = PresentationSource.FromVisual(settingsWindow)
            ?? throw new InvalidOperationException("Settings window has no presentation source for Escape validation.");
        settingsWindow.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        });
        FlushDispatcher(settingsWindow.Dispatcher, DispatcherPriority.Background);
        if (settingsWindow.IsVisible)
        {
            throw new InvalidOperationException("Escape must close the Settings window.");
        }

        WaitForCondition(
            settingsWindow.Dispatcher,
            () => string.Equals(GetFocusedName(), "Open Settings", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5));

        trace.Add("Escape: " + GetFocusedName());
        if (!string.Equals(GetFocusedName(), "Open Settings", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Escape must return focus to Open Settings; actual focus was '{GetFocusedName()}'.");
        }

        return trace;
    }

    private static IReadOnlyList<string> SaveHarmlessSettingsEdit(
        Window settingsWindow,
        FrameworkElement mainWindow,
        LiveAppConfig liveConfig)
    {
        var calendarFallback = RequireElement<CheckBox>(mainWindow, "ConfigCalendarTitleFallbackCheckBox");
        var saveChanges = RequireElement<Button>(settingsWindow, "SaveChangesButton");
        var footerStatus = RequireElement<TextBlock>(settingsWindow, "FooterStatusTextBlock");
        var nextValue = calendarFallback.IsChecked != true;
        calendarFallback.IsChecked = nextValue;
        WaitForCondition(settingsWindow.Dispatcher, () => saveChanges.IsEnabled, TimeSpan.FromSeconds(10));
        if (!saveChanges.IsEnabled)
        {
            throw new InvalidOperationException("A harmless Settings edit must enable Save Changes.");
        }

        saveChanges.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitForCondition(
            settingsWindow.Dispatcher,
            () => liveConfig.Current.CalendarTitleFallbackEnabled == nextValue &&
                !saveChanges.IsEnabled &&
                string.Equals(
                    footerStatus.Text,
                    "Config saved and applied to the running app.",
                    StringComparison.Ordinal),
            TimeSpan.FromSeconds(10));
        if (liveConfig.Current.CalendarTitleFallbackEnabled != nextValue || saveChanges.IsEnabled)
        {
            throw new InvalidOperationException("The harmless Settings edit was not saved to the isolated profile.");
        }

        return
        [
            "Edit: Use Outlook calendar as a fallback meeting title = " + nextValue,
            "Save: " + footerStatus.Text,
        ];
    }

    private static WpfRenderEvidence CapturePermanentDeleteCancellation(
        Window window,
        int logicalWidth,
        int logicalHeight,
        double rasterScale,
        string rootDirectory)
    {
        var scaleToken = ((int)Math.Round(rasterScale * 100d)).ToString();
        var screenshotPath = Path.Combine(rootDirectory, $"permanent-delete-cancelled-{logicalWidth}x{logicalHeight}-{scaleToken}.png");
        var automationTracePath = Path.Combine(rootDirectory, $"permanent-delete-cancelled-automation-tree-{scaleToken}.txt");
        var keyboardTracePath = Path.Combine(rootDirectory, $"permanent-delete-cancelled-keyboard-trace-{scaleToken}.txt");
        var meetings = RequireElement<ListView>(window, "MeetingsDataGrid");
        if (meetings.Items.Count == 0)
        {
            throw new InvalidOperationException("Permanent-delete fixture needs one synthetic meeting.");
        }

        meetings.SelectedItem = meetings.Items[0];
        if (!meetings.Focus())
        {
            throw new InvalidOperationException("Meetings list must accept focus before a destructive confirmation.");
        }

        var deleteAction = RequireElement<MenuItem>(window, "DeleteMeetingPermanentlyMenuItem");
        Window? confirmationWindow = null;
        var dialogObserved = false;
        var keyboardTrace = new List<string>();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var cancellationTimer = new DispatcherTimer(DispatcherPriority.Send, window.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(25),
        };
        cancellationTimer.Tick += (_, _) =>
        {
            confirmationWindow ??= Application.Current.Windows
                .Cast<Window>()
                .SingleOrDefault(candidate => IsVisibleCaptureWindow(candidate, window));
            if (confirmationWindow is null)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    cancellationTimer.Stop();
                    window.Close();
                }

                return;
            }

            cancellationTimer.Stop();
            dialogObserved = true;
            confirmationWindow.UpdateLayout();
            FlushDispatcher(confirmationWindow.Dispatcher, DispatcherPriority.Render);
            var confirmationText = FindDescendant<TextBox>(confirmationWindow)
                ?? throw new InvalidOperationException("Permanent-delete confirmation must provide typed confirmation.");
            var deleteButton = FindDescendant<Button>(confirmationWindow, button =>
                string.Equals(AutomationProperties.GetName(button), "Delete permanently", StringComparison.Ordinal));
            var cancelButton = FindDescendant<Button>(confirmationWindow, button =>
                string.Equals(AutomationProperties.GetName(button), "Cancel permanent delete", StringComparison.Ordinal));
            if (deleteButton is null || cancelButton is null)
            {
                throw new InvalidOperationException("Permanent-delete confirmation must expose named delete and cancel actions.");
            }

            SaveScreenshot(confirmationWindow, screenshotPath, rasterScale);
            File.WriteAllLines(
                automationTracePath,
                CreateAutomationTrace(confirmationText, deleteButton, cancelButton));
            if (!confirmationText.Focus())
            {
                throw new InvalidOperationException("Permanent-delete confirmation input must accept keyboard focus.");
            }

            keyboardTrace.Add("Focus: " + GetFocusedName());
            var source = PresentationSource.FromVisual(confirmationWindow)
                ?? throw new InvalidOperationException("Permanent-delete confirmation has no presentation source for Escape validation.");
            confirmationWindow.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            });
        };

        cancellationTimer.Start();
        deleteAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        cancellationTimer.Stop();
        FlushDispatcher(window.Dispatcher, DispatcherPriority.Background);
        if (!dialogObserved || confirmationWindow?.IsVisible == true)
        {
            throw new InvalidOperationException("Permanent-delete confirmation did not open and close through Escape.");
        }

        keyboardTrace.Add("Escape: " + GetFocusedName());
        var status = RequireElement<TextBlock>(window, "MeetingCleanupRecommendationsStatusTextBlock");
        if (!status.Text.Contains("Permanent delete cancelled", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Escape must cancel permanent deletion without changing synthetic meeting artifacts.");
        }

        File.WriteAllLines(keyboardTracePath, keyboardTrace);
        return new WpfRenderEvidence(rootDirectory, screenshotPath, automationTracePath, keyboardTracePath);
    }

    private static WpfRenderEvidence CaptureMeetingDetailClose(
        Window window,
        int logicalWidth,
        int logicalHeight,
        double rasterScale,
        string rootDirectory)
    {
        var scaleToken = ((int)Math.Round(rasterScale * 100d)).ToString();
        var screenshotPath = Path.Combine(rootDirectory, $"meeting-detail-closed-{logicalWidth}x{logicalHeight}-{scaleToken}.png");
        var automationTracePath = Path.Combine(rootDirectory, $"meeting-detail-closed-automation-tree-{scaleToken}.txt");
        var keyboardTracePath = Path.Combine(rootDirectory, $"meeting-detail-closed-keyboard-trace-{scaleToken}.txt");
        var meetings = RequireElement<ListView>(window, "MeetingsDataGrid");
        meetings.SelectedItem = meetings.Items[0];
        if (!meetings.Focus())
        {
            throw new InvalidOperationException("Meetings list must accept focus before opening details.");
        }

        var openDetails = RequireElement<Button>(window, "OpenMeetingDetailsButton");
        if (!openDetails.IsEnabled)
        {
            throw new InvalidOperationException("Detail fixture requires a synthetic meeting eligible for Open Details.");
        }

        var keyboardTrace = new List<string>();
        openDetails.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitForCondition(
            window.Dispatcher,
            () => Application.Current.Windows.Cast<Window>().Any(candidate => IsVisibleCaptureWindow(candidate, window)),
            TimeSpan.FromSeconds(10));
        var detailWindow = Application.Current.Windows.Cast<Window>().SingleOrDefault(candidate => IsVisibleCaptureWindow(candidate, window))
            ?? throw new InvalidOperationException("Meeting detail did not open.");
        detailWindow.UpdateLayout();
        FlushDispatcher(detailWindow.Dispatcher, DispatcherPriority.Render);
        var title = RequireElement<TextBlock>(detailWindow, "MeetingTitleTextBlock");
        WaitForCondition(
            detailWindow.Dispatcher,
            () => string.Equals(title.Text, "Synthetic processing review", StringComparison.Ordinal),
            TimeSpan.FromSeconds(10));
        var closeButton = FindDescendant<Button>(detailWindow, button =>
            string.Equals(AutomationProperties.GetName(button), "Close meeting details", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Meeting detail must expose a named Close action.");
        SaveScreenshot(detailWindow, screenshotPath, rasterScale);
        File.WriteAllLines(automationTracePath, CreateAutomationTrace(title, closeButton));
        if (!closeButton.Focus())
        {
            throw new InvalidOperationException("Meeting detail Close must accept keyboard focus.");
        }

        keyboardTrace.Add("Focus: " + GetFocusedName());
        var source = PresentationSource.FromVisual(detailWindow)
            ?? throw new InvalidOperationException("Meeting detail has no presentation source for Escape validation.");
        detailWindow.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        });
        FlushDispatcher(window.Dispatcher, DispatcherPriority.Background);
        if (detailWindow.IsVisible)
        {
            throw new InvalidOperationException("Escape must close meeting detail.");
        }

        WaitForCondition(
            window.Dispatcher,
            () => string.Equals(GetFocusedName(), "Meetings list", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5));
        keyboardTrace.Add("Escape: " + GetFocusedName());
        if (!string.Equals(GetFocusedName(), "Meetings list", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Closing meeting detail must return focus to the Meetings list; actual focus was '{GetFocusedName()}'.");
        }

        File.WriteAllLines(keyboardTracePath, keyboardTrace);
        return new WpfRenderEvidence(rootDirectory, screenshotPath, automationTracePath, keyboardTracePath);
    }

    private static WpfRenderEvidence CaptureRetiredSummarySettingsSafe(
        Window window, Window settingsWindow, LiveAppConfig liveConfig,
        int logicalWidth, int logicalHeight, double rasterScale, string rootDirectory)
    {
        var sectionButton = RequireElement<Button>(settingsWindow, "SettingsSummariesSectionButton");
        if (sectionButton.IsVisible) throw new InvalidOperationException("The retired section must not be visible.");
        sectionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var summaryPanel = RequireElement<ScrollViewer>(window, "SettingsSummariesSectionPanel");
        var processingPanel = RequireElement<ScrollViewer>(window, "SettingsProcessingSectionPanel");
        settingsWindow.UpdateLayout();
        FlushDispatcher(settingsWindow.Dispatcher, DispatcherPriority.Render);
        if (summaryPanel.IsVisible || !processingPanel.IsVisible)
            throw new InvalidOperationException("Legacy summary navigation must open Processing.");
        RequireElement<CheckBox>(window, "ConfigSummaryGenerationEnabledCheckBox").IsChecked = true;
        RequireElement<TextBox>(window, "ConfigSummaryRequestTimeoutTextBox").Text = "invalid";
        var save = RequireElement<Button>(settingsWindow, "SaveChangesButton");
        WaitForCondition(settingsWindow.Dispatcher, () => save.IsEnabled, TimeSpan.FromSeconds(10));
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var footer = RequireElement<TextBlock>(settingsWindow, "FooterStatusTextBlock");
        WaitForCondition(settingsWindow.Dispatcher,
            () => footer.Text.Contains("Config saved", StringComparison.Ordinal), TimeSpan.FromSeconds(10));
        if (liveConfig.Current.SummaryGenerationMode != MeetingSummaryGenerationMode.Disabled ||
            !footer.Text.Contains("Config saved", StringComparison.Ordinal))
            throw new InvalidOperationException("Hidden legacy values must not enable summaries or block settings save.");
        var screenshotPath = Path.Combine(rootDirectory, "retired-summary-settings.png");
        var automationPath = Path.Combine(rootDirectory, "retired-summary-settings-automation.txt");
        var keyboardPath = Path.Combine(rootDirectory, "retired-summary-settings-keyboard.txt");
        SaveScreenshot(settingsWindow, screenshotPath, rasterScale);
        File.WriteAllLines(automationPath, CreateAutomationTrace(sectionButton, processingPanel, footer));
        File.WriteAllText(keyboardPath, "Retired route redirected to Processing; unrelated settings saved.");
        return new WpfRenderEvidence(rootDirectory, screenshotPath, automationPath, keyboardPath);
    }

    private static WpfRenderEvidence CaptureVoiceProfileDeleteCancellation(
        Window window,
        Window settingsWindow,
        int logicalWidth,
        int logicalHeight,
        double rasterScale,
        string rootDirectory)
    {
        var scaleToken = ((int)Math.Round(rasterScale * 100d)).ToString();
        var screenshotPath = Path.Combine(rootDirectory, $"voice-profile-delete-cancelled-{logicalWidth}x{logicalHeight}-{scaleToken}.png");
        var automationTracePath = Path.Combine(rootDirectory, $"voice-profile-delete-cancelled-automation-tree-{scaleToken}.txt");
        var keyboardTracePath = Path.Combine(rootDirectory, $"voice-profile-delete-cancelled-keyboard-trace-{scaleToken}.txt");
        RequireElement<Button>(settingsWindow, "SettingsProcessingSectionButton").RaiseEvent(
            new RoutedEventArgs(Button.ClickEvent));
        var profiles = RequireElement<DataGrid>(window, "VoiceProfilesDataGrid");
        var deleteProfile = RequireElement<Button>(window, "DeleteVoiceProfileButton");
        var status = RequireElement<TextBlock>(window, "ConfigSpeakerNameLearningStatusTextBlock");
        WaitForCondition(settingsWindow.Dispatcher, () => profiles.Items.Count == 1, TimeSpan.FromSeconds(10));
        if (profiles.Items.Count != 1)
        {
            throw new InvalidOperationException("Voice-profile deletion fixture needs one synthetic local profile.");
        }

        profiles.SelectedItem = profiles.Items[0];
        WaitForCondition(settingsWindow.Dispatcher, () => deleteProfile.IsEnabled, TimeSpan.FromSeconds(10));
        if (!deleteProfile.IsEnabled)
        {
            throw new InvalidOperationException("Delete Profile must become available after selecting a synthetic profile.");
        }

        Window? confirmationWindow = null;
        var dialogObserved = false;
        var keyboardTrace = new List<string>();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var cancellationTimer = new DispatcherTimer(DispatcherPriority.Send, window.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(25),
        };
        cancellationTimer.Tick += (_, _) =>
        {
            confirmationWindow ??= Application.Current.Windows.Cast<Window>().SingleOrDefault(candidate =>
                IsVisibleCaptureWindow(candidate, window) && !ReferenceEquals(candidate, settingsWindow));
            if (confirmationWindow is null)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    cancellationTimer.Stop();
                    window.Close();
                }

                return;
            }

            cancellationTimer.Stop();
            dialogObserved = true;
            confirmationWindow.UpdateLayout();
            FlushDispatcher(confirmationWindow.Dispatcher, DispatcherPriority.Render);
            var consequence = FindDescendant<TextBlock>(confirmationWindow, textBlock =>
                AutomationProperties.GetName(textBlock).Contains("Existing meeting display names stay unchanged", StringComparison.Ordinal));
            var deleteButton = FindDescendant<Button>(confirmationWindow, button =>
                string.Equals(AutomationProperties.GetName(button), "Delete selected Voice Profile", StringComparison.Ordinal));
            var cancelButton = FindDescendant<Button>(confirmationWindow, button =>
                string.Equals(AutomationProperties.GetName(button), "Cancel Voice Profile deletion", StringComparison.Ordinal));
            if (consequence is null || deleteButton is null || cancelButton is null)
            {
                throw new InvalidOperationException("Voice-profile deletion must expose its scope, consequence, and named choices.");
            }

            SaveScreenshot(confirmationWindow, screenshotPath, rasterScale);
            File.WriteAllLines(automationTracePath, CreateAutomationTrace(consequence, deleteButton, cancelButton));
            if (!deleteButton.Focus())
            {
                throw new InvalidOperationException("Voice-profile deletion must expose a keyboard-focusable delete choice.");
            }

            keyboardTrace.Add("Focus: " + GetFocusedName());
            var source = PresentationSource.FromVisual(confirmationWindow)
                ?? throw new InvalidOperationException("Voice-profile deletion confirmation has no presentation source for Escape validation.");
            confirmationWindow.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            });
        };

        cancellationTimer.Start();
        deleteProfile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        cancellationTimer.Stop();
        FlushDispatcher(window.Dispatcher, DispatcherPriority.Background);
        if (!dialogObserved || confirmationWindow?.IsVisible == true)
        {
            throw new InvalidOperationException("Voice-profile deletion confirmation did not open and cancel through Escape.");
        }

        var profileStore = new VoiceProfileStore(AppDataPaths.GetVoiceProfileStorePath());
        var remainingProfiles = Task.Run(() => profileStore.LoadOrCreateAsync())
            .GetAwaiter()
            .GetResult()
            .Profiles;
        if (profiles.Items.Count != 1 || remainingProfiles.Count != 1 ||
            !string.Equals(status.Text, "Voice Profile deletion cancelled.", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Cancelling Voice-profile deletion must leave the isolated profile unchanged.");
        }

        keyboardTrace.Add("Escape: " + GetFocusedName());
        File.WriteAllLines(keyboardTracePath, keyboardTrace);
        return new WpfRenderEvidence(rootDirectory, screenshotPath, automationTracePath, keyboardTracePath);
    }

    private static T? FindDescendant<T>(DependencyObject root, Func<T, bool>? predicate = null)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match && (predicate is null || predicate(match)))
            {
                return match;
            }

            if (FindDescendant(child, predicate) is { } nestedMatch)
            {
                return nestedMatch;
            }
        }

        return null;
    }

    private static string GetFocusedName()
    {
        return Keyboard.FocusedElement is FrameworkElement element
            ? string.IsNullOrWhiteSpace(AutomationProperties.GetName(element))
                ? element.Name
                : AutomationProperties.GetName(element)
            : "<none>";
    }

    public enum SyntheticShellState
    {
        SetupBlocked,
        Processing,
        SelectionActive,
        CleanupRecommendation,
        CleanupRecovery,
        DenseLibrary,
        CleanupReviewFiltering,
        CleanupInBackground,
        CleanupBackgroundPaused,
        EmptyHealthy,
        ImportReviewSetupBlocked,
        ImportReviewReady,
        ImportReviewInvalid,
        SettingsRecording,
        SettingsRecordingSaved,
        SettingsImportInbox,
        PermanentDeleteCancelled,
        RetiredSummarySettings,
        VoiceProfileDeleteCancelled,
        MeetingDetailClosed,
    }
}
