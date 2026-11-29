using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;
using MeetingRecorder.App.Services;
using NAudio.Wave;

namespace MeetingRecorder.Core.Tests;

public sealed class MeetingCleanupRecommendationEngineTests : IDisposable
{
    private readonly string _root;

    public MeetingCleanupRecommendationEngineTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public async Task Analyze_Returns_HighConfidence_Archive_For_Short_Generic_Teams_False_Start()
    {
        var stem = "2026-03-20_130255_teams_microsoft-teams";
        var audioPath = Path.Combine(_root, $"{stem}.wav");
        await WriteSilentWaveFileAsync(audioPath, TimeSpan.FromSeconds(31));

        var recommendation = AnalyzeSingle(
            CreateInspection(
                stem,
                "Microsoft Teams",
                DateTimeOffset.Parse("2026-03-20T13:02:55Z"),
                MeetingPlatform.Teams,
                TimeSpan.FromSeconds(31),
                audioPath: audioPath,
                markdownPath: Path.Combine(_root, $"{stem}.md")));

        Assert.Equal(MeetingCleanupAction.Archive, recommendation.Action);
        Assert.Equal(MeetingCleanupConfidence.High, recommendation.Confidence);
        Assert.True(recommendation.CanApplyAutomatically);
    }

    [Fact]
    public void Analyze_Returns_HighConfidence_Archive_For_Editor_Window_False_Meeting()
    {
        var stem = "2026-03-20_014208_teams_2026-03-20-001940-teams-ducey-gallina-nick-md-meeting-recorder-visual-studio-code";

        var recommendation = AnalyzeSingle(
            CreateInspection(
                stem,
                "2026-03-20_001940_teams_ducey-gallina-nick.md - Meeting Recorder - Visual Studio Code",
                DateTimeOffset.Parse("2026-03-20T01:42:08Z"),
                MeetingPlatform.Teams,
                TimeSpan.FromSeconds(62),
                audioPath: Path.Combine(_root, $"{stem}.wav"),
                markdownPath: Path.Combine(_root, $"{stem}.md")));

        Assert.Equal(MeetingCleanupAction.Archive, recommendation.Action);
        Assert.Equal(MeetingCleanupConfidence.High, recommendation.Confidence);
    }

    [Fact]
    public void Analyze_Returns_HighConfidence_Archive_For_Transcript_Only_Orphan()
    {
        var recommendation = AnalyzeSingle(
            CreateInspection(
                "meeting",
                "meeting",
                DateTimeOffset.MinValue,
                MeetingPlatform.Unknown,
                duration: null,
                audioPath: null,
                markdownPath: Path.Combine(_root, "meeting.md")));

        Assert.Equal(MeetingCleanupAction.Archive, recommendation.Action);
        Assert.Equal(MeetingCleanupConfidence.High, recommendation.Confidence);
    }

    [Fact]
    public async Task Analyze_Returns_HighConfidence_Archive_For_SameStart_Duplicate_Publish()
    {
        var startedAtUtc = DateTimeOffset.Parse("2026-03-16T07:33:58Z");
        var genericStem = "2026-03-16_073358_manual_manual-session-2026-03-16-03-33";
        var betterStem = "2026-03-16_073358_manual_test-mic-only";
        var genericAudioPath = Path.Combine(_root, $"{genericStem}.wav");
        var betterAudioPath = Path.Combine(_root, $"{betterStem}.wav");
        await WriteSilentWaveFileAsync(genericAudioPath, TimeSpan.FromSeconds(81));
        File.Copy(genericAudioPath, betterAudioPath);

        var recommendations = MeetingCleanupRecommendationEngine.Analyze(
            new[]
            {
                CreateInspection(genericStem, "Manual Session 2026 03 16 03 33", startedAtUtc, MeetingPlatform.Manual, TimeSpan.FromSeconds(81), genericAudioPath, Path.Combine(_root, $"{genericStem}.md")),
                CreateInspection(betterStem, "Test-Mic Only", startedAtUtc, MeetingPlatform.Manual, TimeSpan.FromSeconds(81), betterAudioPath, Path.Combine(_root, $"{betterStem}.md")),
            });

        var recommendation = Assert.Single(recommendations, item => item.Action == MeetingCleanupAction.Archive);
        Assert.Equal(MeetingCleanupConfidence.High, recommendation.Confidence);
        Assert.Contains(genericStem, recommendation.RelatedStems);
        Assert.Contains(betterStem, recommendation.RelatedStems);
        Assert.Equal(genericStem, recommendation.PrimaryStem);
    }

    [Fact]
    public async Task Analyze_Skips_DuplicateHash_For_Offline_Audio()
    {
        var startedAtUtc = DateTimeOffset.Parse("2026-03-16T07:33:58Z");
        var firstStem = "2026-03-16_073358_manual_first";
        var secondStem = "2026-03-16_073358_manual_second";
        var firstAudioPath = Path.Combine(_root, $"{firstStem}.wav");
        var secondAudioPath = Path.Combine(_root, $"{secondStem}.wav");
        await WriteSilentWaveFileAsync(firstAudioPath, TimeSpan.FromSeconds(81));
        File.Copy(firstAudioPath, secondAudioPath);

        try
        {
            File.SetAttributes(firstAudioPath, File.GetAttributes(firstAudioPath) | FileAttributes.Offline);

            var recommendations = MeetingCleanupRecommendationEngine.Analyze(
                new[]
                {
                    CreateInspection(firstStem, "First", startedAtUtc, MeetingPlatform.Manual, TimeSpan.FromSeconds(81), firstAudioPath, Path.Combine(_root, $"{firstStem}.md")),
                    CreateInspection(secondStem, "Second", startedAtUtc, MeetingPlatform.Manual, TimeSpan.FromSeconds(81), secondAudioPath, Path.Combine(_root, $"{secondStem}.md")),
                });

            Assert.DoesNotContain(recommendations, item => item.ReasonCode == "archive-duplicate-publish");
        }
        finally
        {
            if (File.Exists(firstAudioPath))
            {
                File.SetAttributes(firstAudioPath, File.GetAttributes(firstAudioPath) & ~FileAttributes.Offline);
            }
        }
    }

    [Fact]
    public async Task Analyze_Returns_HighConfidence_Merge_For_Punctuation_Only_Split_Pair()
    {
        var firstStem = "2026-03-20_132751_teams_wang-stein";
        var secondStem = "2026-03-20_133347_teams_wang-stein";
        var firstAudioPath = Path.Combine(_root, $"{firstStem}.wav");
        var secondAudioPath = Path.Combine(_root, $"{secondStem}.wav");
        await WriteSilentWaveFileAsync(firstAudioPath, TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(4));
        await WriteSilentWaveFileAsync(secondAudioPath, TimeSpan.FromSeconds(109));

        var recommendations = MeetingCleanupRecommendationEngine.Analyze(
            new[]
            {
                CreateInspection(firstStem, "Wang Stein", DateTimeOffset.Parse("2026-03-20T13:27:51Z"), MeetingPlatform.Teams, TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(4), firstAudioPath, Path.Combine(_root, $"{firstStem}.md")),
                CreateInspection(secondStem, "Wang, Stein", DateTimeOffset.Parse("2026-03-20T13:33:47Z"), MeetingPlatform.Teams, TimeSpan.FromSeconds(109), secondAudioPath, Path.Combine(_root, $"{secondStem}.md")),
            });

        var recommendation = Assert.Single(recommendations, item => item.Action == MeetingCleanupAction.Merge);
        Assert.Equal(MeetingCleanupConfidence.High, recommendation.Confidence);
        Assert.True(recommendation.CanApplyAutomatically);
        Assert.Contains(firstStem, recommendation.RelatedStems);
        Assert.Contains(secondStem, recommendation.RelatedStems);
    }

    [Fact]
    public async Task Analyze_Returns_HighConfidence_Merge_For_SameTitle_Teams_Pair_With_Strong_Manifest_Continuity()
    {
        var firstStem = "2026-04-01_103307_teams_ionq-connect";
        var secondStem = "2026-04-01_105114_teams_ionq-connect";
        var firstAudioPath = Path.Combine(_root, $"{firstStem}.wav");
        var secondAudioPath = Path.Combine(_root, $"{secondStem}.wav");
        var firstDuration = TimeSpan.FromMinutes(16) + TimeSpan.FromSeconds(55);
        var secondDuration = TimeSpan.FromMinutes(22) + TimeSpan.FromSeconds(51);
        var firstStartedAtUtc = DateTimeOffset.Parse("2026-04-01T10:33:07Z");
        var secondStartedAtUtc = DateTimeOffset.Parse("2026-04-01T10:51:14Z");
        await WriteSilentWaveFileAsync(firstAudioPath, firstDuration);
        await WriteSilentWaveFileAsync(secondAudioPath, secondDuration);

        var recommendations = MeetingCleanupRecommendationEngine.Analyze(
            new[]
            {
                CreateInspection(
                    firstStem,
                    "IonQ connect",
                    firstStartedAtUtc,
                    MeetingPlatform.Teams,
                    firstDuration,
                    firstAudioPath,
                    Path.Combine(_root, $"{firstStem}.md"),
                    manifest: CreateTeamsManifest(
                        "first-session",
                        "IonQ connect",
                        firstStartedAtUtc,
                        firstStartedAtUtc + firstDuration,
                        "IonQ connect | Microsoft Teams")),
                CreateInspection(
                    secondStem,
                    "IonQ connect",
                    secondStartedAtUtc,
                    MeetingPlatform.Teams,
                    secondDuration,
                    secondAudioPath,
                    Path.Combine(_root, $"{secondStem}.md"),
                    manifest: CreateTeamsManifest(
                        "second-session",
                        "IonQ connect",
                        secondStartedAtUtc,
                        secondStartedAtUtc + secondDuration,
                        "IonQ connect | Microsoft Teams")),
            });

        var recommendation = Assert.Single(recommendations, item => item.Action == MeetingCleanupAction.Merge);
        Assert.Equal(MeetingCleanupConfidence.High, recommendation.Confidence);
        Assert.True(recommendation.CanApplyAutomatically);
        Assert.Contains(firstStem, recommendation.RelatedStems);
        Assert.Contains(secondStem, recommendation.RelatedStems);
    }

    [Fact]
    public void Analyze_DoesNotRecommendSummary_ForLegacyEnabledInspection()
    {
        var inspection =
            CreateInspection(
                "summary-missing",
                "Client planning",
                DateTimeOffset.Parse("2026-08-16T14:00:00Z"),
                MeetingPlatform.Teams,
                TimeSpan.FromMinutes(30),
                audioPath: Path.Combine(_root, "summary-missing.wav"),
                markdownPath: Path.Combine(_root, "summary-missing.md"),
                jsonPath: Path.Combine(_root, "summary-missing.json"),
                manifest: CreateTeamsManifest(
                    "summary-missing",
                    "Client planning",
                    DateTimeOffset.Parse("2026-08-16T14:00:00Z"),
                    DateTimeOffset.Parse("2026-08-16T14:30:00Z"),
                    "Client planning | Microsoft Teams"),
                canGenerateSummary: true,
                hasReadableStructuredTranscript: true);

        Assert.DoesNotContain(MeetingCleanupRecommendationEngine.Analyze([inspection]),
            recommendation => recommendation.Action == MeetingCleanupAction.GenerateSummary);
    }

    [Fact]
    public void Analyze_Skips_GenerateSummary_When_Disabled_Or_Already_Published()
    {
        var disabled = CreateInspection(
            "summary-disabled",
            "Client planning",
            DateTimeOffset.Parse("2026-08-16T14:00:00Z"),
            MeetingPlatform.Teams,
            TimeSpan.FromMinutes(30),
            audioPath: null,
            markdownPath: Path.Combine(_root, "summary-disabled.md"),
            jsonPath: Path.Combine(_root, "summary-disabled.json"),
            hasReadableStructuredTranscript: true);
        var published = CreateInspection(
            "summary-published",
            "Client planning",
            DateTimeOffset.Parse("2026-08-16T15:00:00Z"),
            MeetingPlatform.Teams,
            TimeSpan.FromMinutes(30),
            audioPath: null,
            markdownPath: Path.Combine(_root, "summary-published.md"),
            jsonPath: Path.Combine(_root, "summary-published.json"),
            canGenerateSummary: true,
            hasReadableStructuredTranscript: true,
            hasPublishedSummary: true);

        var recommendations = MeetingCleanupRecommendationEngine.Analyze([disabled, published]);

        Assert.DoesNotContain(recommendations, item => item.Action == MeetingCleanupAction.GenerateSummary);
    }

    [Fact]
    public async Task Analyze_Merges_All_Completed_Teams_Playback_Fragments_After_Player_Absence()
    {
        var startedAtUtc = DateTimeOffset.UtcNow.AddHours(-1);
        var recordingId = Guid.NewGuid().ToString("D");
        var inspections = new List<MeetingInspectionRecord>();
        for (var index = 0; index < 3; index++)
        {
            var stem = $"2026-08-15_150{index}00_teams_alignbridge";
            var audioPath = Path.Combine(_root, $"{stem}.wav");
            var markdownPath = Path.Combine(_root, $"{stem}.md");
            await WriteSilentWaveFileAsync(audioPath, TimeSpan.FromSeconds(2));
            await File.WriteAllTextAsync(markdownPath, "# Alignbridge" + Environment.NewLine + Environment.NewLine + "## Transcript");
            var manifest = CreateTeamsManifest(
                $"session-{index}",
                "Alignbridge - sandbox access and demo",
                startedAtUtc.AddMinutes(index * 4),
                startedAtUtc.AddMinutes(index * 4 + 2),
                "Alignbridge - sandbox access and demo | Microsoft Teams") with
            {
                TeamsRecordingPlayback = new TeamsRecordingPlaybackProvenance(
                    recordingId,
                    "alignbridge sandbox access and demo",
                    "2026-08-15",
                    DateTimeOffset.UtcNow.AddMinutes(-3)),
            };
            inspections.Add(CreateInspection(
                stem,
                "Alignbridge - sandbox access and demo",
                startedAtUtc.AddMinutes(index * 4),
                MeetingPlatform.Teams,
                TimeSpan.FromSeconds(2),
                audioPath,
                markdownPath,
                manifest: manifest,
                teamsPlaybackMergeReady: true));
        }

        var recommendation = Assert.Single(MeetingCleanupRecommendationEngine.Analyze(inspections));

        Assert.Equal("continuity-repair-v2-teams-playback", recommendation.ReasonCode);
        Assert.True(recommendation.CanApplyAutomatically);
        Assert.Equal(3, recommendation.RelatedStems.Count);
    }

    [Fact]
    public async Task Analyze_Defers_Teams_Playback_Merge_When_A_Fragment_Is_Still_Processing()
    {
        var startedAtUtc = DateTimeOffset.UtcNow.AddHours(-1);
        var recordingId = Guid.NewGuid().ToString("D");
        var inspections = new List<MeetingInspectionRecord>();
        for (var index = 0; index < 2; index++)
        {
            var stem = $"2026-08-15_160{index}00_teams_alignbridge";
            var audioPath = Path.Combine(_root, $"{stem}.wav");
            var markdownPath = Path.Combine(_root, $"{stem}.md");
            await WriteSilentWaveFileAsync(audioPath, TimeSpan.FromSeconds(2));
            await File.WriteAllTextAsync(markdownPath, "# Alignbridge" + Environment.NewLine + Environment.NewLine + "## Transcript");
            var manifest = CreateTeamsManifest(
                $"processing-session-{index}",
                "Alignbridge - sandbox access and demo",
                startedAtUtc.AddMinutes(index * 4),
                startedAtUtc.AddMinutes(index * 4 + 2),
                "Alignbridge - sandbox access and demo | Microsoft Teams") with
            {
                TeamsRecordingPlayback = new TeamsRecordingPlaybackProvenance(
                    recordingId,
                    "alignbridge sandbox access and demo",
                    "2026-08-15",
                    DateTimeOffset.UtcNow.AddMinutes(-3)),
            };
            inspections.Add(CreateInspection(
                stem,
                "Alignbridge - sandbox access and demo",
                startedAtUtc.AddMinutes(index * 4),
                MeetingPlatform.Teams,
                TimeSpan.FromSeconds(2),
                audioPath,
                markdownPath,
                manifest: manifest,
                manifestState: index == 1 ? SessionState.Processing : SessionState.Published,
                teamsPlaybackMergeReady: true));
        }

        Assert.DoesNotContain(
            MeetingCleanupRecommendationEngine.Analyze(inspections),
            recommendation => recommendation.ReasonCode == "merge-teams-recording-playback-fragments");
    }

    [Fact]
    public async Task Analyze_Does_Not_Merge_Historical_Teams_Titles_Across_Large_Gap()
    {
        var firstStem = "2026-08-15_140000_teams_alignbridge";
        var secondStem = "2026-08-15_180000_teams_alignbridge";
        var firstAudioPath = Path.Combine(_root, $"{firstStem}.wav");
        var secondAudioPath = Path.Combine(_root, $"{secondStem}.wav");
        var firstMarkdownPath = Path.Combine(_root, $"{firstStem}.md");
        var secondMarkdownPath = Path.Combine(_root, $"{secondStem}.md");
        await WriteSilentWaveFileAsync(firstAudioPath, TimeSpan.FromSeconds(2));
        await WriteSilentWaveFileAsync(secondAudioPath, TimeSpan.FromSeconds(2));
        await File.WriteAllTextAsync(firstMarkdownPath, "# Alignbridge" + Environment.NewLine + Environment.NewLine + "## Transcript");
        await File.WriteAllTextAsync(secondMarkdownPath, "# Alignbridge" + Environment.NewLine + Environment.NewLine + "## Transcript");

        var recommendations = MeetingCleanupRecommendationEngine.Analyze(
        [
            CreateInspection(firstStem, "Alignbridge - sandbox access and demo", DateTimeOffset.Parse("2026-08-15T14:00:00-04:00"), MeetingPlatform.Teams, TimeSpan.FromSeconds(2), firstAudioPath, firstMarkdownPath),
            CreateInspection(secondStem, "Alignbridge - sandbox access and demo", DateTimeOffset.Parse("2026-08-15T18:00:00-04:00"), MeetingPlatform.Teams, TimeSpan.FromSeconds(2), secondAudioPath, secondMarkdownPath),
        ]);

        Assert.DoesNotContain(recommendations, recommendation => recommendation.Action == MeetingCleanupAction.Merge);
    }

    [Fact]
    public async Task Analyze_Merges_Named_GoogleMeet_Fragment_Chain_Within_FiveMinute_Gaps()
    {
        var stems = new[]
        {
            "2026-09-02_140833_gmeet_diginerv-1",
            "2026-09-02_143237_gmeet_diginerv-2",
            "2026-09-02_143848_gmeet_diginerv-3",
            "2026-09-02_145759_gmeet_diginerv-4",
        };
        var starts = new[]
        {
            DateTimeOffset.Parse("2026-09-02T14:08:33Z"),
            DateTimeOffset.Parse("2026-09-02T14:32:37Z"),
            DateTimeOffset.Parse("2026-09-02T14:38:48Z"),
            DateTimeOffset.Parse("2026-09-02T14:57:59Z"),
        };
        var durations = new[]
        {
            TimeSpan.FromMinutes(21) + TimeSpan.FromSeconds(45),
            TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(13),
            TimeSpan.FromMinutes(18) + TimeSpan.FromSeconds(49),
            TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(22),
        };
        var inspections = new List<MeetingInspectionRecord>();
        for (var index = 0; index < stems.Length; index++)
        {
            var audioPath = Path.Combine(_root, $"{stems[index]}.wav");
            var markdownPath = Path.Combine(_root, $"{stems[index]}.md");
            await WriteSilentWaveFileAsync(audioPath, TimeSpan.FromSeconds(2));
            await File.WriteAllTextAsync(markdownPath, "# DigiNerv" + Environment.NewLine + Environment.NewLine + "## Transcript");
            inspections.Add(CreateInspection(
                stems[index],
                index == 0
                    ? "Meet - VIP DigiNerv Logic Walkthrough and 45 more pages - Work - Microsoft Edge"
                    : index == 3
                        ? "Meet - VIP DigiNerv Logic Walkthrough and 31 more pages - Work - Microsoft Edge"
                        : "Meet - VIP DigiNerv Logic Walkthrough and 34 more pages - Work - Microsoft Edge",
                starts[index],
                MeetingPlatform.GoogleMeet,
                durations[index],
                audioPath,
                markdownPath));
        }

        var recommendation = Assert.Single(
            MeetingCleanupRecommendationEngine.Analyze(inspections),
            item => item.ReasonCode == "continuity-repair-v2-google-meet-title");

        Assert.True(recommendation.CanApplyAutomatically);
        Assert.Equal(stems, recommendation.RelatedStems);
    }

    [Fact]
    public async Task Analyze_Does_Not_Merge_Named_GoogleMeet_Fragments_Across_Gap_Over_FiveMinutes()
    {
        var firstStem = "2026-09-02_140000_gmeet_diginerv-1";
        var secondStem = "2026-09-02_143000_gmeet_diginerv-2";
        var firstAudioPath = Path.Combine(_root, $"{firstStem}.wav");
        var secondAudioPath = Path.Combine(_root, $"{secondStem}.wav");
        var firstMarkdownPath = Path.Combine(_root, $"{firstStem}.md");
        var secondMarkdownPath = Path.Combine(_root, $"{secondStem}.md");
        await WriteSilentWaveFileAsync(firstAudioPath, TimeSpan.FromSeconds(2));
        await WriteSilentWaveFileAsync(secondAudioPath, TimeSpan.FromSeconds(2));
        await File.WriteAllTextAsync(firstMarkdownPath, "# DigiNerv" + Environment.NewLine + Environment.NewLine + "## Transcript");
        await File.WriteAllTextAsync(secondMarkdownPath, "# DigiNerv" + Environment.NewLine + Environment.NewLine + "## Transcript");

        var recommendations = MeetingCleanupRecommendationEngine.Analyze(
        [
            CreateInspection(firstStem, "Meet - VIP DigiNerv Logic Walkthrough and 34 more pages - Work - Microsoft Edge", DateTimeOffset.Parse("2026-09-02T14:00:00Z"), MeetingPlatform.GoogleMeet, TimeSpan.FromMinutes(5), firstAudioPath, firstMarkdownPath),
            CreateInspection(secondStem, "Meet - VIP DigiNerv Logic Walkthrough and 31 more pages - Work - Microsoft Edge", DateTimeOffset.Parse("2026-09-02T14:30:01Z"), MeetingPlatform.GoogleMeet, TimeSpan.FromMinutes(2), secondAudioPath, secondMarkdownPath),
        ]);

        Assert.DoesNotContain(
            recommendations,
            item => item.ReasonCode == "merge-historical-google-meet-continuity-fragments");
    }

    [Fact]
    public async Task Analyze_Returns_HighConfidence_Merge_For_Short_Teams_Fragment_After_Extended_Exact_Continuity_Gap()
    {
        var firstStem = "2026-07-28_194443_teams_graszl-kate-villar-juan-pablo";
        var secondStem = "2026-07-28_195219_teams_graszl-kate-villar-juan-pablo";
        var firstAudioPath = Path.Combine(_root, $"{firstStem}.wav");
        var secondAudioPath = Path.Combine(_root, $"{secondStem}.wav");
        var firstDuration = TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(52);
        var secondDuration = TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(21);
        var firstStartedAtUtc = DateTimeOffset.Parse("2026-07-28T19:44:43Z");
        var secondStartedAtUtc = DateTimeOffset.Parse("2026-07-28T19:52:19Z");
        const string title = "Graszl, Kate, Villar, Juan Pablo";
        const string windowTitle = "Graszl, Kate, Villar, Juan Pablo | Kearney | psharm04@atkearney.com | Microsoft Teams";
        await WriteSilentWaveFileAsync(firstAudioPath, firstDuration);
        await WriteSilentWaveFileAsync(secondAudioPath, secondDuration);

        var recommendations = MeetingCleanupRecommendationEngine.Analyze(
            new[]
            {
                CreateInspection(
                    firstStem,
                    title,
                    firstStartedAtUtc,
                    MeetingPlatform.Teams,
                    firstDuration,
                    firstAudioPath,
                    Path.Combine(_root, $"{firstStem}.md"),
                    manifest: CreateTeamsManifest(
                        "first-session",
                        title,
                        firstStartedAtUtc,
                        firstStartedAtUtc + firstDuration,
                        windowTitle)),
                CreateInspection(
                    secondStem,
                    title,
                    secondStartedAtUtc,
                    MeetingPlatform.Teams,
                    secondDuration,
                    secondAudioPath,
                    Path.Combine(_root, $"{secondStem}.md"),
                    manifest: CreateTeamsManifest(
                        "second-session",
                        title,
                        secondStartedAtUtc,
                        secondStartedAtUtc + secondDuration,
                        windowTitle)),
            });

        var recommendation = Assert.Single(recommendations, item => item.Action == MeetingCleanupAction.Merge);
        Assert.Equal(MeetingCleanupConfidence.High, recommendation.Confidence);
        Assert.True(recommendation.CanApplyAutomatically);
    }

    [Fact]
    public async Task Analyze_Returns_HighConfidence_Merge_For_Same_Meet_Title_With_Small_Publish_Overlap()
    {
        var firstStem = "2026-08-12_200217_gmeet_meet-chips-discussion-sw-ionq-and-29-more-pages-work-microsoft-edge";
        var secondStem = "2026-08-12_200333_gmeet_meet-chips-discussion-sw-ionq-work-microsoft-edge";
        var firstAudioPath = Path.Combine(_root, $"{firstStem}.wav");
        var secondAudioPath = Path.Combine(_root, $"{secondStem}.wav");
        await WriteSilentWaveFileAsync(firstAudioPath, TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(16));
        await WriteSilentWaveFileAsync(secondAudioPath, TimeSpan.FromMinutes(31) + TimeSpan.FromSeconds(38));

        var recommendations = MeetingCleanupRecommendationEngine.Analyze(
            new[]
            {
                CreateInspection(
                    firstStem,
                    "Meet - CHIPS Discussion (SW/IonQ) and 29 more pages - Work - Microsoft Edge",
                    DateTimeOffset.Parse("2026-08-12T20:02:17Z"),
                    MeetingPlatform.GoogleMeet,
                    TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(16),
                    firstAudioPath,
                    Path.Combine(_root, $"{firstStem}.md")),
                CreateInspection(
                    secondStem,
                    "Meet - CHIPS Discussion (SW/IonQ) - Work - Microsoft Edge",
                    DateTimeOffset.Parse("2026-08-12T20:03:33Z"),
                    MeetingPlatform.GoogleMeet,
                    TimeSpan.FromMinutes(31) + TimeSpan.FromSeconds(38),
                    secondAudioPath,
                    Path.Combine(_root, $"{secondStem}.md")),
            });

        var recommendation = Assert.Single(recommendations, item => item.Action == MeetingCleanupAction.Merge);
        Assert.Equal(MeetingCleanupConfidence.High, recommendation.Confidence);
        Assert.True(recommendation.CanApplyAutomatically);
    }

    [Fact]
    public async Task Analyze_Does_Not_Merge_Long_Teams_Sessions_Across_Extended_Gap()
    {
        var firstStem = "2026-07-28_140000_teams-recurring-connect";
        var secondStem = "2026-07-28_143300_teams-recurring-connect";
        var firstAudioPath = Path.Combine(_root, $"{firstStem}.wav");
        var secondAudioPath = Path.Combine(_root, $"{secondStem}.wav");
        var duration = TimeSpan.FromMinutes(30);
        var firstStartedAtUtc = DateTimeOffset.Parse("2026-07-28T14:00:00Z");
        var secondStartedAtUtc = DateTimeOffset.Parse("2026-07-28T14:33:00Z");
        const string title = "Recurring connect";
        const string windowTitle = "Recurring connect | Microsoft Teams";
        await WriteSilentWaveFileAsync(firstAudioPath, duration);
        await WriteSilentWaveFileAsync(secondAudioPath, duration);

        var recommendations = MeetingCleanupRecommendationEngine.Analyze(
            new[]
            {
                CreateInspection(
                    firstStem,
                    title,
                    firstStartedAtUtc,
                    MeetingPlatform.Teams,
                    duration,
                    firstAudioPath,
                    Path.Combine(_root, $"{firstStem}.md"),
                    manifest: CreateTeamsManifest(
                        "first-session",
                        title,
                        firstStartedAtUtc,
                        firstStartedAtUtc + duration,
                        windowTitle)),
                CreateInspection(
                    secondStem,
                    title,
                    secondStartedAtUtc,
                    MeetingPlatform.Teams,
                    duration,
                    secondAudioPath,
                    Path.Combine(_root, $"{secondStem}.md"),
                    manifest: CreateTeamsManifest(
                        "second-session",
                        title,
                        secondStartedAtUtc,
                        secondStartedAtUtc + duration,
                        windowTitle)),
            });

        Assert.DoesNotContain(recommendations, item => item.Action == MeetingCleanupAction.Merge);
    }

    [Fact]
    public void Analyze_Returns_Rename_For_Generic_Title_With_Suggested_Title()
    {
        var recommendation = AnalyzeSingle(
            CreateInspection(
                "2026-03-19_173528_teams_microsoft-teams",
                "Microsoft Teams",
                DateTimeOffset.Parse("2026-03-19T17:35:28Z"),
                MeetingPlatform.Teams,
                TimeSpan.FromMinutes(2),
                audioPath: Path.Combine(_root, "rename.wav"),
                markdownPath: Path.Combine(_root, "rename.md"),
                suggestedTitle: "PE Software/SaaS Campaign",
                suggestedTitleSource: "Outlook calendar"));

        Assert.Equal(MeetingCleanupAction.Rename, recommendation.Action);
        Assert.False(recommendation.CanApplyAutomatically);
        Assert.Equal("PE Software/SaaS Campaign", recommendation.SuggestedTitle);
    }

    [Fact]
    public void PartialRecoveryIsNeverAutomaticallyMergedArchivedOrSpeakerLabeledAsFullAudio()
    {
        var inspection = CreateInspection("partial", "Test", DateTimeOffset.UtcNow, MeetingPlatform.Teams,
            TimeSpan.FromSeconds(3), Path.Combine(_root, "partial.wav"), Path.Combine(_root, "partial.md"));
        var partial = inspection with { Meeting = inspection.Meeting with { IsPartialRecovery = true }, IsDiarizationReady = true };
        Assert.Empty(MeetingCleanupRecommendationEngine.Analyze([partial]));
    }

    [Fact]
    public async Task Analyze_OffersRecoveryForFailedManifestWithReadableRawAudio()
    {
        var audioPath = Path.Combine(_root, "raw-recovery.wav");
        await WriteSilentWaveFileAsync(audioPath, TimeSpan.FromSeconds(2));
        var started = DateTimeOffset.Parse("2026-03-19T21:42:58Z");
        var manifest = new MeetingSessionManifest { SessionId = "recovery", DetectedTitle = "Call",
            StartedAtUtc = started, Platform = MeetingPlatform.Teams, State = SessionState.Failed,
            RawChunkPaths = [audioPath], TranscriptionStatus = new("transcription", StageExecutionState.Failed, started, "model failed") };
        var inspection = CreateInspection("recovery-stem", "Call", started, MeetingPlatform.Teams,
            TimeSpan.FromMinutes(1), null, null, manifest: manifest);
        var recommendation = Assert.Single(MeetingCleanupRecommendationEngine.Analyze([inspection]),
            item => item.Action == MeetingCleanupAction.RegenerateTranscript);
        Assert.True(recommendation.CanApplyAutomatically);

        var notTranscription = inspection with { Manifest = manifest with
            { TranscriptionStatus = new("transcription", StageExecutionState.Succeeded, started, null) } };
        Assert.True(Assert.Single(MeetingCleanupRecommendationEngine.Analyze([notTranscription]),
            item => item.Action == MeetingCleanupAction.RegenerateTranscript).CanApplyAutomatically);
        var unknownStage = inspection with { Manifest = manifest with
            { TranscriptionStatus = new("transcription", StageExecutionState.NotStarted, started, null) } };
        Assert.DoesNotContain(MeetingCleanupRecommendationEngine.Analyze([unknownStage]),
            item => item.Action == MeetingCleanupAction.RegenerateTranscript);
    }

    [Fact]
    public async Task Analyze_KeepsDamagedAudioVisibleForReviewWithoutAutomaticRetry()
    {
        var audioPath = Path.Combine(_root, "broken-recovery.wav");
        await File.WriteAllTextAsync(audioPath, "not a wave file");
        var started = DateTimeOffset.Parse("2026-03-19T21:42:58Z");
        var manifest = new MeetingSessionManifest { SessionId = "recovery", DetectedTitle = "Call",
            StartedAtUtc = started, Platform = MeetingPlatform.Teams, State = SessionState.Failed,
            RawChunkPaths = [audioPath], TranscriptionStatus = new("transcription", StageExecutionState.Failed, started, "failed") };
        var inspection = CreateInspection("recovery-stem", "Call", started, MeetingPlatform.Teams,
            TimeSpan.FromMinutes(1), null, null, manifest: manifest);
        var recommendation = Assert.Single(MeetingCleanupRecommendationEngine.Analyze([inspection]),
            item => item.Action == MeetingCleanupAction.RegenerateTranscript);
        Assert.False(recommendation.CanApplyAutomatically);
        Assert.Contains("damaged", recommendation.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Analyze_Returns_RegenerateTranscript_When_Audio_Exists_But_Transcript_Is_Missing()
    {
        var audioPath = Path.Combine(_root, "retry.wav");
        await WriteSilentWaveFileAsync(audioPath, TimeSpan.FromSeconds(30));

        var recommendation = AnalyzeSingle(
            CreateInspection(
                "2026-03-19_214258_teams_microsoft-teams",
                "Microsoft Teams",
                DateTimeOffset.Parse("2026-03-19T21:42:58Z"),
                MeetingPlatform.Teams,
                TimeSpan.FromMinutes(24) + TimeSpan.FromSeconds(7),
                audioPath: audioPath,
                markdownPath: null));

        Assert.Equal(MeetingCleanupAction.RegenerateTranscript, recommendation.Action);
        Assert.Equal(MeetingCleanupConfidence.High, recommendation.Confidence);
        Assert.True(recommendation.CanApplyAutomatically);
    }

    [Fact]
    public async Task Analyze_Does_Not_Return_RegenerateTranscript_When_Transcript_Reprocessing_Is_Already_Queued()
    {
        var audioPath = Path.Combine(_root, "queued-retry.wav");
        await WriteSilentWaveFileAsync(audioPath, TimeSpan.FromSeconds(30));

        var recommendations = MeetingCleanupRecommendationEngine.Analyze(
            new[]
            {
                CreateInspection(
                    "2026-03-19_214258_teams_microsoft-teams",
                    "Microsoft Teams",
                    DateTimeOffset.Parse("2026-03-19T21:42:58Z"),
                    MeetingPlatform.Teams,
                    TimeSpan.FromMinutes(24) + TimeSpan.FromSeconds(7),
                    audioPath: audioPath,
                    markdownPath: null,
                    manifestState: SessionState.Queued),
            });

        Assert.Empty(recommendations);
    }

    [Fact]
    public async Task Analyze_Returns_RegenerateTranscript_When_Published_Transcript_Is_Sparse()
    {
        var stem = "2026-05-13_185954_teams_data-role-connect";
        var audioPath = Path.Combine(_root, $"{stem}.wav");
        var jsonPath = Path.Combine(_root, $"{stem}.json");
        await WriteSilentWaveFileAsync(audioPath, TimeSpan.FromMinutes(32) + TimeSpan.FromSeconds(37));
        await File.WriteAllTextAsync(
            jsonPath,
            """
            {
              "segments": [
                { "start": "00:00:03", "end": "00:00:08", "text": "Hello." },
                { "start": "00:12:20", "end": "00:12:25", "text": "Yes, thanks." },
                { "start": "00:29:01", "end": "00:29:04", "text": "Okay." }
              ]
            }
            """);

        var recommendation = AnalyzeSingle(
            CreateInspection(
                stem,
                "Data Role: Connect",
                DateTimeOffset.Parse("2026-05-13T18:59:54Z"),
                MeetingPlatform.Teams,
                TimeSpan.FromMinutes(32) + TimeSpan.FromSeconds(37),
                audioPath: audioPath,
                markdownPath: null,
                jsonPath: jsonPath));

        Assert.Equal(MeetingCleanupAction.RegenerateTranscript, recommendation.Action);
        Assert.Equal(MeetingCleanupConfidence.Medium, recommendation.Confidence);
        Assert.False(recommendation.CanApplyAutomatically);
        Assert.Equal("regenerate-sparse-transcript", recommendation.ReasonCode);
    }

    [Fact]
    public async Task Analyze_Returns_GenerateSpeakerLabels_When_Diarization_Is_Ready_And_Speaker_Labels_Are_Missing()
    {
        var stem = "2026-03-20_214258_teams_quarterly-review";
        var audioPath = Path.Combine(_root, $"{stem}.wav");
        var markdownPath = Path.Combine(_root, $"{stem}.md");
        var jsonPath = Path.Combine(_root, $"{stem}.json");
        var readyPath = Path.Combine(_root, $"{stem}.ready");
        await WriteSilentWaveFileAsync(audioPath, TimeSpan.FromMinutes(24) + TimeSpan.FromSeconds(7));
        await File.WriteAllTextAsync(markdownPath, "# Quarterly Review");
        await File.WriteAllTextAsync(jsonPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            segments = new[] { new { start = "00:00:00", end = "00:00:02", text = new string('a', 3000) } },
        }));
        await File.WriteAllTextAsync(readyPath, "ready");

        var inspection = CreateInspection(
                stem,
                "Quarterly Review",
                DateTimeOffset.Parse("2026-03-20T21:42:58Z"),
                MeetingPlatform.Teams,
                TimeSpan.FromMinutes(24) + TimeSpan.FromSeconds(7),
                audioPath: audioPath,
                markdownPath: markdownPath,
                jsonPath: jsonPath,
                readyPath: readyPath,
                diarizationReady: true);
        var recommendation = CleanupRecommendationReadiness.Project(AnalyzeSingle(inspection), inspection.Meeting);

        Assert.Equal(MeetingCleanupAction.GenerateSpeakerLabels, recommendation.Action);
        Assert.Equal(MeetingCleanupConfidence.High, recommendation.Confidence);
        Assert.True(recommendation.CanApplyAutomatically);
    }

    [Fact]
    public async Task Analyze_Returns_RepairSpeakerLabels_When_Diarization_Is_Ready_And_Existing_Labels_Are_Suspicious()
    {
        var stem = "2026-05-21_220300_teams_google-cloud-vmo-daily-touchpoints";
        var audioPath = Path.Combine(_root, $"{stem}.wav");
        var markdownPath = Path.Combine(_root, $"{stem}.md");
        var jsonPath = Path.Combine(_root, $"{stem}.json");
        var readyPath = Path.Combine(_root, $"{stem}.ready");
        await WriteSilentWaveFileAsync(audioPath, TimeSpan.FromMinutes(21) + TimeSpan.FromSeconds(12));
        await File.WriteAllTextAsync(markdownPath, "# Google Cloud VMO - daily touchpoints");
        await File.WriteAllTextAsync(jsonPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            segments = new[] { new { start = "00:00:00", end = "00:00:02", text = new string('a', 3000) } },
        }));
        await File.WriteAllTextAsync(readyPath, "ready");

        var inspection = CreateInspection(
                stem,
                "Google Cloud VMO - daily touchpoints",
                DateTimeOffset.Parse("2026-05-21T22:03:00Z"),
                MeetingPlatform.Teams,
                TimeSpan.FromMinutes(21) + TimeSpan.FromSeconds(12),
                audioPath: audioPath,
                markdownPath: markdownPath,
                jsonPath: jsonPath,
                readyPath: readyPath,
                diarizationReady: true,
                hasSpeakerLabels: true,
                hasSuspiciousSpeakerLabels: true);
        var recommendation = CleanupRecommendationReadiness.Project(AnalyzeSingle(inspection), inspection.Meeting);

        Assert.Equal(MeetingCleanupAction.RepairSpeakerLabels, recommendation.Action);
        Assert.Equal(MeetingCleanupConfidence.High, recommendation.Confidence);
        Assert.True(recommendation.CanApplyAutomatically);
        Assert.Equal("repair-speaker-labels", recommendation.ReasonCode);
    }

    [Fact]
    public async Task Analyze_Marks_Speaker_Labels_For_Review_When_Recovery_Sidecars_Are_Missing()
    {
        var audio = Path.Combine(_root, "meeting.wav");
        var markdown = Path.Combine(_root, "meeting.md");
        await WriteSilentWaveFileAsync(audio, TimeSpan.FromMinutes(3));
        await File.WriteAllTextAsync(markdown, "# Meeting");
        var inspection = CreateInspection(
            "meeting", "Customer sync", DateTimeOffset.UtcNow, MeetingPlatform.Teams,
            TimeSpan.FromMinutes(3), audio, markdown, diarizationReady: true);
        var recommendation = CleanupRecommendationReadiness.Project(AnalyzeSingle(inspection), inspection.Meeting);

        Assert.Equal(MeetingCleanupAction.GenerateSpeakerLabels, recommendation.Action);
        Assert.False(recommendation.CanApplyAutomatically);
        Assert.Contains("recovery", recommendation.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Analyze_Does_Not_Automatically_Label_When_Transcript_Segments_Are_Unreadable()
    {
        var audio = Path.Combine(_root, "meeting.wav");
        var markdown = Path.Combine(_root, "meeting.md");
        var json = Path.Combine(_root, "meeting.json");
        var ready = Path.Combine(_root, "meeting.ready");
        await WriteSilentWaveFileAsync(audio, TimeSpan.FromMinutes(3));
        await File.WriteAllTextAsync(markdown, "A transcript without time-aligned segments.");
        await File.WriteAllTextAsync(json, "{}");
        await File.WriteAllTextAsync(ready, "ready");
        var inspection = CreateInspection("meeting", "Customer sync", DateTimeOffset.UtcNow,
            MeetingPlatform.Teams, TimeSpan.FromMinutes(3), audio, markdown, jsonPath: json,
            diarizationReady: true, readyPath: ready);
        var recommendation = CleanupRecommendationReadiness.Project(AnalyzeSingle(inspection), inspection.Meeting);

        Assert.False(recommendation.CanApplyAutomatically);
        Assert.Contains("transcript segments", recommendation.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Analyze_Does_Not_Return_RepairSpeakerLabels_When_Repair_Is_Already_Queued()
    {
        var stem = "2026-05-21_220300_teams_google-cloud-vmo-daily-touchpoints";
        var audioPath = Path.Combine(_root, $"{stem}.wav");
        var markdownPath = Path.Combine(_root, $"{stem}.md");
        await WriteSilentWaveFileAsync(audioPath, TimeSpan.FromMinutes(21) + TimeSpan.FromSeconds(12));
        await File.WriteAllTextAsync(markdownPath, "# Google Cloud VMO - daily touchpoints");

        var recommendations = MeetingCleanupRecommendationEngine.Analyze(
            new[]
            {
                CreateInspection(
                    stem,
                    "Google Cloud VMO - daily touchpoints",
                    DateTimeOffset.Parse("2026-05-21T22:03:00Z"),
                    MeetingPlatform.Teams,
                    TimeSpan.FromMinutes(21) + TimeSpan.FromSeconds(12),
                    audioPath: audioPath,
                    markdownPath: markdownPath,
                    manifestState: SessionState.Queued,
                    diarizationReady: true,
                    hasSpeakerLabels: true,
                    hasSuspiciousSpeakerLabels: true),
            });

        Assert.Empty(recommendations);
    }

    [Fact]
    public async Task Analyze_Does_Not_Return_GenerateSpeakerLabels_When_Diarization_Is_Unavailable()
    {
        var stem = "2026-03-20_214258_teams_quarterly-review";
        var audioPath = Path.Combine(_root, $"{stem}.wav");
        var markdownPath = Path.Combine(_root, $"{stem}.md");
        await WriteSilentWaveFileAsync(audioPath, TimeSpan.FromMinutes(24) + TimeSpan.FromSeconds(7));
        await File.WriteAllTextAsync(markdownPath, "# Quarterly Review");

        var recommendations = MeetingCleanupRecommendationEngine.Analyze(
            new[]
            {
                CreateInspection(
                    stem,
                    "Quarterly Review",
                    DateTimeOffset.Parse("2026-03-20T21:42:58Z"),
                    MeetingPlatform.Teams,
                    TimeSpan.FromMinutes(24) + TimeSpan.FromSeconds(7),
                    audioPath: audioPath,
                    markdownPath: markdownPath,
                    diarizationReady: false),
            });

        Assert.Empty(recommendations);
    }

    [Fact]
    public void Analyze_Returns_Split_Only_When_Strong_Manifest_Evidence_Exists()
    {
        var manifest = new MeetingSessionManifest
        {
            SessionId = "session",
            Platform = MeetingPlatform.Teams,
            DetectedTitle = "Microsoft Teams",
            StartedAtUtc = DateTimeOffset.Parse("2026-03-20T18:00:00Z"),
            EndedAtUtc = DateTimeOffset.Parse("2026-03-20T18:30:00Z"),
            State = SessionState.Published,
            DetectionEvidence =
            [
                new DetectionSignal("window-title", "Alpha Review | Microsoft Teams", 1.0, DateTimeOffset.Parse("2026-03-20T18:01:00Z")),
                new DetectionSignal("window-title", "Alpha Review | Microsoft Teams", 1.0, DateTimeOffset.Parse("2026-03-20T18:09:00Z")),
                new DetectionSignal("window-title", "Beta Review | Microsoft Teams", 1.0, DateTimeOffset.Parse("2026-03-20T18:20:00Z")),
                new DetectionSignal("window-title", "Beta Review | Microsoft Teams", 1.0, DateTimeOffset.Parse("2026-03-20T18:27:00Z")),
            ],
        };

        var recommendations = MeetingCleanupRecommendationEngine.Analyze(
            new[]
            {
                CreateInspection(
                    "2026-03-20_180000_teams_microsoft-teams",
                    "Microsoft Teams",
                    DateTimeOffset.Parse("2026-03-20T18:00:00Z"),
                    MeetingPlatform.Teams,
                    TimeSpan.FromMinutes(30),
                    audioPath: Path.Combine(_root, "split.wav"),
                    markdownPath: Path.Combine(_root, "split.md"),
                    manifest: manifest),
            });

        var recommendation = Assert.Single(recommendations, item => item.Action == MeetingCleanupAction.Split);
        Assert.False(recommendation.CanApplyAutomatically);
        Assert.True(recommendation.SuggestedSplitPoint > TimeSpan.Zero);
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
        }
    }

    private MeetingCleanupRecommendation AnalyzeSingle(MeetingInspectionRecord inspection)
    {
        return Assert.Single(MeetingCleanupRecommendationEngine.Analyze(new[] { inspection }));
    }

    private static MeetingInspectionRecord CreateInspection(
        string stem,
        string title,
        DateTimeOffset startedAtUtc,
        MeetingPlatform platform,
        TimeSpan? duration,
        string? audioPath,
        string? markdownPath,
        string? jsonPath = null,
        MeetingSessionManifest? manifest = null,
        string? suggestedTitle = null,
        string? suggestedTitleSource = null,
        SessionState? manifestState = null,
        bool diarizationReady = false,
        bool hasSpeakerLabels = false,
        bool hasSuspiciousSpeakerLabels = false,
        bool teamsPlaybackMergeReady = false,
        bool canGenerateSummary = false,
        bool hasReadableStructuredTranscript = false,
        bool hasPublishedSummary = false,
        string? readyPath = null)
    {
        return new MeetingInspectionRecord(
            new MeetingOutputRecord(
                stem,
                title,
                startedAtUtc,
                platform,
                duration,
                audioPath,
                markdownPath,
                jsonPath,
                readyPath,
                null,
                manifestState ?? manifest?.State,
                Array.Empty<MeetingAttendee>(),
                hasSpeakerLabels,
                null,
                HasSuspiciousSpeakerLabels: hasSuspiciousSpeakerLabels),
            manifest,
            suggestedTitle,
            suggestedTitleSource,
            diarizationReady,
            teamsPlaybackMergeReady,
            canGenerateSummary,
            hasReadableStructuredTranscript,
            hasPublishedSummary);
    }

    private static MeetingSessionManifest CreateTeamsManifest(
        string sessionId,
        string detectedTitle,
        DateTimeOffset startedAtUtc,
        DateTimeOffset endedAtUtc,
        string windowTitle)
    {
        return new MeetingSessionManifest
        {
            SessionId = sessionId,
            Platform = MeetingPlatform.Teams,
            DetectedTitle = detectedTitle,
            StartedAtUtc = startedAtUtc,
            EndedAtUtc = endedAtUtc,
            State = SessionState.Published,
            DetectionEvidence =
            [
                new DetectionSignal("window-title", windowTitle, 0.85, startedAtUtc),
            ],
            DetectedAudioSource = new DetectedAudioSource(
                "Microsoft Teams",
                windowTitle,
                null,
                AudioSourceMatchKind.Process,
                AudioSourceConfidence.Medium,
                startedAtUtc),
        };
    }

    private static Task WriteSilentWaveFileAsync(string path, TimeSpan duration)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var format = new WaveFormat(16_000, 16, 1);
        using var writer = new WaveFileWriter(path, format);
        var buffer = new byte[format.AverageBytesPerSecond];
        var remainingBytes = (int)Math.Round(duration.TotalSeconds * format.AverageBytesPerSecond);
        while (remainingBytes > 0)
        {
            var bytesToWrite = Math.Min(buffer.Length, remainingBytes);
            writer.Write(buffer, 0, bytesToWrite);
            remainingBytes -= bytesToWrite;
        }

        return Task.CompletedTask;
    }
}
