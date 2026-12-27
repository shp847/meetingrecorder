using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;
using NAudio.Wave;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MeetingRecorder.Core.Tests;

public sealed class MeetingOutputCatalogServiceTests
{
    [Fact]
    public async Task DurationProbe_DoesNotOpenOneDriveAudio()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var audio = Path.Combine(root, "audio.wav");
        try
        {
            await WriteSilentWaveFileAsync(audio, TimeSpan.FromSeconds(5));
            Assert.Null(MeetingOutputCatalogService.TryReadAudioDuration(audio, _ => true));
            Assert.InRange(MeetingOutputCatalogService.TryReadAudioDuration(audio, _ => false)!.Value.TotalSeconds, 4.9, 5.1);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManifestlessSplitSidecarKeepsPartsInOneMeetingWithLowercaseMetadata(bool uppercaseMetadata)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var scope = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        var audio = Path.Combine(root, "audio");
        var transcripts = Path.Combine(root, "transcripts");
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcripts);
        Directory.CreateDirectory(audio);
        Directory.CreateDirectory(sidecars);
        try
        {
            var builder = new ArtifactPathBuilder();
            var stem = builder.BuildFileStem(MeetingPlatform.Manual, DateTimeOffset.UtcNow, "Split fixture");
            var parts = Path.Combine(audio, stem + " recovered portions");
            Directory.CreateDirectory(parts);
            await File.WriteAllTextAsync(Path.Combine(audio, stem + ".wav"), "main");
            await File.WriteAllTextAsync(Path.Combine(parts, "part-0001.wav"), "part");
            await File.WriteAllTextAsync(Path.Combine(parts, "Play recording.m3u"), "#EXTM3U\npart-0001.wav\n");
            await File.WriteAllTextAsync(Path.Combine(transcripts, stem + ".md"), "## Transcript\n");
            await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".ready"), "ready");
            var document = """{"SessionId":"fixture","segments":[{"text":"words"}],"partialAudioRecovery":{"parts":[{"fileName":"part-0001.wav"}],"gaps":[],"isSegmentedCapture":true}}""";
            if (uppercaseMetadata) document = document.Replace("partialAudioRecovery", "PARTIALAUDIORECOVERY")
                .Replace("\"parts\"", "\"PARTS\"").Replace("fileName", "FILENAME").Replace("isSegmentedCapture", "ISSEGMENTEDCAPTURE");
            await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".json"), document);
            var record = Assert.Single(new MeetingOutputCatalogService(builder).ListMeetings(audio, transcripts));
            Assert.True(record.IsPartialRecovery);
            Assert.True(record.IsSegmentedCapture);
            Assert.Equal(Path.Combine(audio, stem + ".wav"), record.AudioPath);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ListMeetings_ExcludesOwnedRecoveryPortionsAndTheirAccidentalTranscripts()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var scope = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        try
        {
            var audio = Path.Combine(root, "Recordings");
            var transcripts = Path.Combine(root, "Transcripts");
            var work = Path.Combine(root, "work");
            Directory.CreateDirectory(audio);
            Directory.CreateDirectory(transcripts);
            Directory.CreateDirectory(work);
            var builder = new ArtifactPathBuilder();
            var store = new SessionManifestStore(builder);
            var owner = await store.CreateAsync(work, MeetingPlatform.Teams, "Original meeting", []);
            var ownerPath = Path.Combine(work, owner.SessionId, "manifest.json");
            var ownerStem = builder.BuildFileStem(owner.Platform, owner.StartedAtUtc, owner.DetectedTitle);
            var partDirectory = Path.Combine(audio, ownerStem + " recovered portions");
            Directory.CreateDirectory(partDirectory);
            var fragment = Path.Combine(partDirectory, "0001-microphone.wav");
            await File.WriteAllTextAsync(fragment, "source audio");
            await File.WriteAllTextAsync(Path.Combine(audio, ownerStem + ".wav"), "owner audio");
            owner = owner with { State = SessionState.Published, PartialAudioRecovery = new PartialAudioRecoveryInfo(
                [new PartialAudioRecoveryPart("microphone", 0, "0001-microphone.wav", TimeSpan.Zero, TimeSpan.FromSeconds(1))], []) };
            await store.SaveAsync(owner, ownerPath);
            var staleRecord = new MeetingOutputRecord("0001-microphone", "0001-microphone", owner.StartedAtUtc,
                MeetingPlatform.Teams, null, fragment, null, null, null, null, null, [], false, null);
            var service = new MeetingOutputCatalogService(builder);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateSyntheticManifestForPublishedMeetingAsync(staleRecord, work, audioOutputDir: audio));

            var generated = owner with { SessionId = "imported-fixture", DetectedTitle = "0001-microphone",
                StartedAtUtc = owner.StartedAtUtc.AddMinutes(1), PartialAudioRecovery = null };
            var generatedRoot = Path.Combine(work, generated.SessionId);
            Directory.CreateDirectory(generatedRoot);
            var generatedPath = Path.Combine(generatedRoot, "manifest.json");
            await store.SaveAsync(generated, generatedPath);
            var generatedStem = builder.BuildFileStem(generated.Platform, generated.StartedAtUtc, generated.DetectedTitle);
            await File.WriteAllTextAsync(Path.Combine(audio, generatedStem + ".wav"), "generated audio");
            await File.WriteAllTextAsync(Path.Combine(transcripts, generatedStem + ".md"), "generated transcript");
            var receipt = await new AutomaticMeetingRecoveryService().PrepareAsync(
                MeetingCleanupExecutionService.GetArchiveRoot(audio), "fragment-recovery", "RegenerateTranscript", ["0001-microphone"], [fragment]);
            var ledger = new MeetingRecorder.App.Services.MeetingCleanupWorkLedgerService();
            ledger.Record(receipt.Receipt.Fingerprint, MeetingRecorder.App.Services.CleanupWorkState.Completed,
                generatedPath, action: MeetingCleanupAction.RegenerateTranscript, recoveryVerified: true);

            var legitimate = generated with { SessionId = "imported-legitimate", StartedAtUtc = owner.StartedAtUtc.AddMinutes(2) };
            var legitimateRoot = Path.Combine(work, legitimate.SessionId);
            Directory.CreateDirectory(legitimateRoot);
            await store.SaveAsync(legitimate, Path.Combine(legitimateRoot, "manifest.json"));
            var legitimateStem = builder.BuildFileStem(legitimate.Platform, legitimate.StartedAtUtc, legitimate.DetectedTitle);
            await File.WriteAllTextAsync(Path.Combine(audio, legitimateStem + ".wav"), "legitimate meeting");

            var unrelated = Path.Combine(audio, "other folder", "0002-system.wav");
            Directory.CreateDirectory(Path.GetDirectoryName(unrelated)!);
            await File.WriteAllTextAsync(unrelated, "unrelated meeting");
            var extra = Path.Combine(partDirectory, "personal-recording.wav");
            await File.WriteAllTextAsync(extra, "unrelated file");

            var records = service.ListMeetings(audio, transcripts, work);
            Assert.Contains(records, item => item.Stem == ownerStem);
            Assert.Contains(records, item => item.AudioPath == unrelated);
            Assert.Contains(records, item => item.AudioPath == extra);
            Assert.Contains(records, item => item.Stem == legitimateStem);
            Assert.DoesNotContain(records, item => item.AudioPath == fragment || item.Stem == generatedStem);
            Assert.True(File.Exists(fragment));
            Assert.True(File.Exists(Path.Combine(transcripts, generatedStem + ".md")));
            var outsideFolder = Path.Combine(root, "other", ownerStem + " recovered portions");
            Directory.CreateDirectory(outsideFolder);
            var outsideAudio = Path.Combine(outsideFolder, "0001-microphone.wav");
            await File.WriteAllTextAsync(outsideAudio, "independent recording");
            var independent = staleRecord with { AudioPath = outsideAudio };
            Assert.True(File.Exists(await service.CreateSyntheticManifestForPublishedMeetingAsync(independent, work, audioOutputDir: audio)));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ListMeetings_UsesPublishedRecoveryMetadataWhenWorkManifestIsMissing()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var audio = Path.Combine(root, "Recordings");
            var transcripts = Path.Combine(root, "Transcripts");
            var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcripts);
            Directory.CreateDirectory(audio);
            Directory.CreateDirectory(sidecars);
            var builder = new ArtifactPathBuilder();
            var owner = new MeetingSessionManifest { SessionId = "owner", Platform = MeetingPlatform.Teams,
                StartedAtUtc = DateTimeOffset.UtcNow, DetectedTitle = "Original",
                PartialAudioRecovery = new PartialAudioRecoveryInfo(
                    [new PartialAudioRecoveryPart("system audio", 0, "0001-system.wav", TimeSpan.Zero, TimeSpan.FromSeconds(1))], []) };
            var stem = builder.BuildFileStem(owner.Platform, owner.StartedAtUtc, owner.DetectedTitle);
            var folder = Path.Combine(audio, stem + " recovered portions");
            Directory.CreateDirectory(folder);
            var fragment = Path.Combine(folder, "0001-system.wav");
            await File.WriteAllTextAsync(fragment, "fragment");
            await File.WriteAllTextAsync(Path.Combine(audio, stem + ".wav"), "audio");
            await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".json"), new TranscriptRenderer().RenderJson(owner, []));
            var records = new MeetingOutputCatalogService(builder).ListMeetings(audio, transcripts);
            Assert.Single(records, item => item.Stem == stem);
            Assert.DoesNotContain(records, item => item.AudioPath == fragment);
            Assert.True(File.Exists(fragment));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RenameMeetingAsync_Renames_All_Published_Artifacts_And_Updates_Transcript_Title()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);

        var service = new MeetingOutputCatalogService(new ArtifactPathBuilder());
        var sourceStem = "2026-03-15_235430_teams_echo";
        var transcriptJsonDir = Path.Combine(transcriptDir, "json");
        Directory.CreateDirectory(transcriptJsonDir);

        var audioPath = Path.Combine(audioDir, $"{sourceStem}.wav");
        var markdownPath = Path.Combine(transcriptDir, $"{sourceStem}.md");
        var jsonPath = Path.Combine(transcriptJsonDir, $"{sourceStem}.json");
        var readyPath = Path.Combine(transcriptJsonDir, $"{sourceStem}.ready");

        await File.WriteAllTextAsync(audioPath, "audio");
        await File.WriteAllTextAsync(markdownPath, "# Echo" + Environment.NewLine + Environment.NewLine + "Body");
        await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(new
        {
            SessionId = "session-1",
            Platform = "Teams",
            Title = "Echo",
            Segments = Array.Empty<object>(),
        }));
        await File.WriteAllTextAsync(readyPath, "ready");

        var renamed = await service.RenameMeetingAsync(audioDir, transcriptDir, sourceStem, "Client Weekly Sync");

        var expectedStem = "2026-03-15_235430_teams_client-weekly-sync";
        Assert.Equal(expectedStem, renamed.Stem);
        Assert.True(File.Exists(Path.Combine(audioDir, $"{expectedStem}.wav")));
        Assert.True(File.Exists(Path.Combine(transcriptDir, $"{expectedStem}.md")));
        Assert.True(File.Exists(Path.Combine(transcriptJsonDir, $"{expectedStem}.json")));
        Assert.True(File.Exists(Path.Combine(transcriptJsonDir, $"{expectedStem}.ready")));
        Assert.False(File.Exists(audioPath));
        Assert.False(File.Exists(markdownPath));
        Assert.False(File.Exists(jsonPath));
        Assert.False(File.Exists(readyPath));

        var markdown = await File.ReadAllTextAsync(Path.Combine(transcriptDir, $"{expectedStem}.md"));
        Assert.StartsWith("# Client Weekly Sync", markdown, StringComparison.Ordinal);

        var json = await File.ReadAllTextAsync(Path.Combine(transcriptJsonDir, $"{expectedStem}.json"));
        Assert.Contains("\"Title\": \"Client Weekly Sync\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListMeetings_Prefers_WorkManifest_Title_When_Present()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(workDir);

        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var service = new MeetingOutputCatalogService(pathBuilder);
        var manifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            "Quarterly business review",
            Array.Empty<DetectionSignal>());

        var sessionRoot = Path.Combine(workDir, manifest.SessionId);
        var manifestPath = Path.Combine(sessionRoot, "manifest.json");
        await manifestStore.SaveAsync(manifest, manifestPath);

        var stem = pathBuilder.BuildFileStem(MeetingPlatform.Teams, manifest.StartedAtUtc, manifest.DetectedTitle);
        await File.WriteAllTextAsync(Path.Combine(audioDir, $"{stem}.wav"), "audio");

        var meetings = service.ListMeetings(audioDir, transcriptDir, workDir);
        var meeting = Assert.Single(meetings);
        Assert.Equal("Quarterly business review", meeting.Title);
    }

    [Fact]
    public async Task RenameMeetingAsync_Updates_WorkManifest_Title_When_Present()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(workDir);

        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var service = new MeetingOutputCatalogService(pathBuilder);
        var manifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            "Initial Title",
            Array.Empty<DetectionSignal>());

        var sessionRoot = Path.Combine(workDir, manifest.SessionId);
        var manifestPath = Path.Combine(sessionRoot, "manifest.json");
        await manifestStore.SaveAsync(manifest, manifestPath);

        var sourceStem = pathBuilder.BuildFileStem(MeetingPlatform.Teams, manifest.StartedAtUtc, manifest.DetectedTitle);
        await File.WriteAllTextAsync(Path.Combine(audioDir, $"{sourceStem}.wav"), "audio");

        await service.RenameMeetingAsync(audioDir, transcriptDir, sourceStem, "Updated Title", workDir);

        var updatedManifest = await manifestStore.LoadAsync(manifestPath);
        Assert.Equal("Updated Title", updatedManifest.DetectedTitle);
    }

    [Fact]
    public async Task ListMeetings_Includes_Matching_WorkManifest_Path_And_State()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(workDir);

        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var service = new MeetingOutputCatalogService(pathBuilder);
        var manifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            "Retry Candidate",
            Array.Empty<DetectionSignal>());

        var sessionRoot = Path.Combine(workDir, manifest.SessionId);
        var manifestPath = Path.Combine(sessionRoot, "manifest.json");
        await manifestStore.SaveAsync(manifest with { State = SessionState.Failed }, manifestPath);

        var stem = pathBuilder.BuildFileStem(MeetingPlatform.Teams, manifest.StartedAtUtc, manifest.DetectedTitle);
        await File.WriteAllTextAsync(Path.Combine(audioDir, $"{stem}.wav"), "audio");

        var meetings = service.ListMeetings(audioDir, transcriptDir, workDir);
        var meeting = Assert.Single(meetings);
        Assert.Equal(manifestPath, meeting.ManifestPath);
        Assert.Equal(SessionState.Failed, meeting.ManifestState);
    }

    [Fact]
    public async Task ListMeetings_Prefers_Published_Artifacts_Over_A_Queued_Imported_Source_Manifest()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var transcriptJsonDir = Path.Combine(transcriptDir, "json");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(transcriptJsonDir);
        Directory.CreateDirectory(workDir);

        var startedAtUtc = new DateTimeOffset(2026, 03, 24, 19, 31, 15, TimeSpan.Zero);
        const string title = "Google Vmo Offsite Deck";
        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var service = new MeetingOutputCatalogService(pathBuilder);
        var stem = pathBuilder.BuildFileStem(MeetingPlatform.Teams, startedAtUtc, title);
        var audioPath = Path.Combine(audioDir, $"{stem}.wav");
        var jsonPath = Path.Combine(transcriptJsonDir, $"{stem}.json");
        var readyPath = Path.Combine(transcriptJsonDir, $"{stem}.ready");
        await File.WriteAllTextAsync(audioPath, "audio");
        await File.WriteAllTextAsync(
            jsonPath,
            JsonSerializer.Serialize(new
            {
                title,
                segments = Array.Empty<object>(),
            }));
        await File.WriteAllTextAsync(readyPath, "ready");

        var manifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            title,
            Array.Empty<DetectionSignal>());
        var manifestPath = Path.Combine(workDir, manifest.SessionId, "manifest.json");
        var importedManifest = manifest with
        {
            StartedAtUtc = startedAtUtc,
            State = SessionState.Queued,
            ImportedSourceAudio = new ImportedSourceAudioInfo(audioPath, new FileInfo(audioPath).Length, DateTimeOffset.UtcNow),
            MergedAudioPath = Path.Combine(workDir, manifest.SessionId, "processing", "imported-source.wav"),
        };
        await manifestStore.SaveAsync(importedManifest, manifestPath);

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir));

        Assert.Equal(audioPath, meeting.AudioPath);
        Assert.Equal(jsonPath, meeting.JsonPath);
        Assert.Equal(manifestPath, meeting.ManifestPath);
        Assert.Null(meeting.ManifestState);
        Assert.Equal(SessionState.Published.ToString(), MeetingOutputStatusResolver.ResolveDisplayStatus(meeting));
    }

    [Fact]
    public async Task ListMeetings_Prefers_A_Published_Primary_Manifest_Over_A_Queued_Imported_Source_Reprocess_Manifest()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var transcriptJsonDir = Path.Combine(transcriptDir, "json");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(transcriptJsonDir);
        Directory.CreateDirectory(workDir);

        var startedAtUtc = new DateTimeOffset(2026, 03, 24, 15, 30, 10, TimeSpan.Zero);
        const string title = "Google Cloud Vmo Working Team Connect";
        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var service = new MeetingOutputCatalogService(pathBuilder);
        var stem = pathBuilder.BuildFileStem(MeetingPlatform.Teams, startedAtUtc, title);
        var audioPath = Path.Combine(audioDir, $"{stem}.wav");
        await File.WriteAllTextAsync(audioPath, "audio");
        await File.WriteAllTextAsync(
            Path.Combine(transcriptJsonDir, $"{stem}.json"),
            JsonSerializer.Serialize(new
            {
                title,
                segments = Array.Empty<object>(),
            }));

        var primaryManifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            title,
            Array.Empty<DetectionSignal>());
        var primaryManifestPath = Path.Combine(workDir, primaryManifest.SessionId, "manifest.json");
        await manifestStore.SaveAsync(
            primaryManifest with
            {
                StartedAtUtc = startedAtUtc,
                State = SessionState.Published,
                ProjectName = "IonQ",
            },
            primaryManifestPath);

        var importedManifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            title,
            Array.Empty<DetectionSignal>());
        var importedManifestPath = Path.Combine(workDir, importedManifest.SessionId, "manifest.json");
        await manifestStore.SaveAsync(
            importedManifest with
            {
                StartedAtUtc = startedAtUtc,
                State = SessionState.Queued,
                ProjectName = "Wrong Project",
                ImportedSourceAudio = new ImportedSourceAudioInfo(audioPath, new FileInfo(audioPath).Length, DateTimeOffset.UtcNow),
                MergedAudioPath = Path.Combine(workDir, importedManifest.SessionId, "processing", "imported-source.wav"),
            },
            importedManifestPath);

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir));

        Assert.Equal(primaryManifestPath, meeting.ManifestPath);
        Assert.Equal(SessionState.Published, meeting.ManifestState);
        Assert.Equal("IonQ", meeting.ProjectName);
        Assert.NotEqual(importedManifestPath, meeting.ManifestPath);
    }

    [Fact]
    public async Task ListMeetings_Uses_Imported_Source_Original_Stem_To_Avoid_Duplicate_Reprocess_Rows()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(workDir);

        var startedAtUtc = new DateTimeOffset(2026, 04, 20, 13, 55, 10, TimeSpan.Zero);
        const string primaryTitle = "Tyler, Colin";
        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var service = new MeetingOutputCatalogService(pathBuilder);
        var primaryStem = pathBuilder.BuildFileStem(MeetingPlatform.Teams, startedAtUtc, primaryTitle);
        var audioPath = Path.Combine(audioDir, $"{primaryStem}.wav");
        await File.WriteAllTextAsync(audioPath, "audio");

        var primaryManifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            primaryTitle,
            Array.Empty<DetectionSignal>());
        var primaryManifestPath = Path.Combine(workDir, primaryManifest.SessionId, "manifest.json");
        await manifestStore.SaveAsync(
            primaryManifest with
            {
                StartedAtUtc = startedAtUtc,
                State = SessionState.Processing,
                ProjectName = "IonQ",
            },
            primaryManifestPath);

        var importedManifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            "Tyler Colin.wav",
            Array.Empty<DetectionSignal>());
        var importedManifestPath = Path.Combine(workDir, importedManifest.SessionId, "manifest.json");
        await manifestStore.SaveAsync(
            importedManifest with
            {
                StartedAtUtc = startedAtUtc,
                State = SessionState.Queued,
                ImportedSourceAudio = new ImportedSourceAudioInfo(audioPath, new FileInfo(audioPath).Length, DateTimeOffset.UtcNow),
                MergedAudioPath = Path.Combine(workDir, importedManifest.SessionId, "processing", "imported-source.wav"),
            },
            importedManifestPath);

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir));

        Assert.Equal(primaryStem, meeting.Stem);
        Assert.Equal(primaryManifestPath, meeting.ManifestPath);
        Assert.Equal(SessionState.Processing, meeting.ManifestState);
        Assert.Equal("IonQ", meeting.ProjectName);
        Assert.NotEqual(importedManifestPath, meeting.ManifestPath);
    }

    [Theory]
    [InlineData(SessionState.Finalizing)]
    [InlineData(SessionState.Queued)]
    [InlineData(SessionState.Processing)]
    [InlineData(SessionState.Failed)]
    public async Task ListMeetings_Includes_ManifestOnly_Eligible_Work_Meeting_When_Published_Artifacts_Are_Missing(SessionState manifestState)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(workDir);

        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var service = new MeetingOutputCatalogService(pathBuilder);
        var manifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            "Recent Queue Candidate",
            Array.Empty<DetectionSignal>());

        var manifestPath = Path.Combine(workDir, manifest.SessionId, "manifest.json");
        var queuedManifest = manifest with
        {
            State = manifestState,
        };
        await manifestStore.SaveAsync(queuedManifest, manifestPath);

        var meetings = service.ListMeetings(audioDir, transcriptDir, workDir);

        var meeting = Assert.Single(meetings);
        Assert.Equal("Recent Queue Candidate", meeting.Title);
        Assert.Equal(manifestPath, meeting.ManifestPath);
        Assert.Equal(manifestState, meeting.ManifestState);
        Assert.Null(meeting.AudioPath);
        Assert.Null(meeting.MarkdownPath);
        Assert.Null(meeting.JsonPath);
    }

    [Fact]
    public async Task ListMeetings_Does_Not_Include_ManifestOnly_Recording_Meeting_When_Published_Artifacts_Are_Missing()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(workDir);

        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var service = new MeetingOutputCatalogService(pathBuilder);
        var manifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.GoogleMeet,
            "Still Recording",
            Array.Empty<DetectionSignal>());

        var manifestPath = Path.Combine(workDir, manifest.SessionId, "manifest.json");
        await manifestStore.SaveAsync(manifest with
        {
            State = SessionState.Recording,
        }, manifestPath);

        var meetings = service.ListMeetings(audioDir, transcriptDir, workDir);

        Assert.Empty(meetings);
    }

    [Fact]
    public async Task ListMeetings_Prefers_Manifest_Duration_When_End_Time_Is_Present()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(workDir);

        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var service = new MeetingOutputCatalogService(pathBuilder);
        var manifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            "Duration Test",
            Array.Empty<DetectionSignal>());

        var endedAtUtc = manifest.StartedAtUtc.AddMinutes(42);
        var sessionRoot = Path.Combine(workDir, manifest.SessionId);
        var manifestPath = Path.Combine(sessionRoot, "manifest.json");
        await manifestStore.SaveAsync(manifest with
        {
            EndedAtUtc = endedAtUtc,
            State = SessionState.Published,
        }, manifestPath);

        var stem = pathBuilder.BuildFileStem(MeetingPlatform.Teams, manifest.StartedAtUtc, manifest.DetectedTitle);
        await WriteSilentWaveFileAsync(Path.Combine(audioDir, $"{stem}.wav"), TimeSpan.FromSeconds(3));

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir));

        Assert.Equal(TimeSpan.FromMinutes(42), meeting.Duration);
    }

    [Fact]
    public async Task ListMeetings_Falls_Back_To_Audio_Duration_When_Manifest_Is_Missing()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);

        var service = new MeetingOutputCatalogService(new ArtifactPathBuilder());
        var stem = "2026-03-16_004645_teams_audio-duration";
        await WriteSilentWaveFileAsync(Path.Combine(audioDir, $"{stem}.wav"), TimeSpan.FromSeconds(5));

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir: null));

        Assert.NotNull(meeting.Duration);
        Assert.InRange(meeting.Duration.Value.TotalSeconds, 4.9d, 5.1d);
    }

    [Fact]
    public async Task ListMeetings_Does_Not_Read_Offline_Audio_Duration_When_Manifest_Is_Missing()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);

        var service = new MeetingOutputCatalogService(new ArtifactPathBuilder());
        var stem = "2026-03-16_004645_teams_offline-placeholder";
        var audioPath = Path.Combine(audioDir, $"{stem}.wav");
        await WriteSilentWaveFileAsync(audioPath, TimeSpan.FromSeconds(5));

        try
        {
            File.SetAttributes(audioPath, File.GetAttributes(audioPath) | FileAttributes.Offline);

            var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir: null));

            Assert.Null(meeting.Duration);
        }
        finally
        {
            if (File.Exists(audioPath))
            {
                File.SetAttributes(audioPath, File.GetAttributes(audioPath) & ~FileAttributes.Offline);
            }
        }
    }

    [Fact]
    public async Task ListMeetings_Prefers_Repaired_Artifact_Duration_When_A_Stale_Manifest_Reuses_The_Same_Stem()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(workDir);

        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var service = new MeetingOutputCatalogService(pathBuilder);
        var manifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            "[INT] GlobalFoundries daily",
            Array.Empty<DetectionSignal>());

        var sessionRoot = Path.Combine(workDir, manifest.SessionId);
        var manifestPath = Path.Combine(sessionRoot, "manifest.json");
        await manifestStore.SaveAsync(manifest with
        {
            EndedAtUtc = manifest.StartedAtUtc.AddMinutes(1).AddSeconds(36),
            State = SessionState.Published,
        }, manifestPath);

        var stem = pathBuilder.BuildFileStem(MeetingPlatform.Teams, manifest.StartedAtUtc, manifest.DetectedTitle);
        await WriteSilentWaveFileAsync(Path.Combine(audioDir, $"{stem}.wav"), TimeSpan.FromMinutes(8).Add(TimeSpan.FromSeconds(44)));
        await File.WriteAllTextAsync(
            Path.Combine(transcriptDir, $"{stem}.md"),
            string.Join(
                Environment.NewLine,
                "# [INT] GlobalFoundries daily",
                string.Empty,
                "- Session ID: cleanup-20260324-merge-split-pairs",
                "- Platform: Teams",
                string.Empty,
                "## Transcript",
                string.Empty,
                "[00:00:00 - 00:08:44] **Speaker 1:** merged"));

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir));

        Assert.NotNull(meeting.Duration);
        Assert.InRange(meeting.Duration.Value.TotalSeconds, 523.9d, 524.1d);
    }

    [Fact]
    public async Task ListMeetings_Returns_Legacy_Published_Files_Without_A_WorkManifest()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(Path.Combine(transcriptDir, "json"));

        var service = new MeetingOutputCatalogService(new ArtifactPathBuilder());
        var stem = "2026-03-15_235430_teams_legacy-sync";
        await File.WriteAllTextAsync(Path.Combine(audioDir, $"{stem}.wav"), "audio");
        await File.WriteAllTextAsync(
            Path.Combine(transcriptDir, "json", $"{stem}.json"),
            JsonSerializer.Serialize(new
            {
                Title = "Legacy Sync",
                Segments = Array.Empty<object>(),
            }));

        var meetings = service.ListMeetings(audioDir, transcriptDir, workDir: null);

        var meeting = Assert.Single(meetings);
        Assert.Equal(stem, meeting.Stem);
        Assert.Equal("Legacy Sync", meeting.Title);
        Assert.Null(meeting.ManifestPath);
        Assert.Null(meeting.ManifestState);
        Assert.Equal(MeetingPlatform.Teams, meeting.Platform);
        Assert.Empty(meeting.Attendees);
        Assert.Null(meeting.TranscriptionModelFileName);
        Assert.False(meeting.HasSpeakerLabels);
    }

    [Fact]
    public async Task ListMeetings_Prefers_Manifest_Attendees_And_Processing_Metadata_Over_Json_Sidecar()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var transcriptJsonDir = Path.Combine(transcriptDir, "json");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(transcriptJsonDir);
        Directory.CreateDirectory(workDir);

        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var service = new MeetingOutputCatalogService(pathBuilder);
        var manifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            "Client Sync",
            Array.Empty<DetectionSignal>());

        var manifestPath = Path.Combine(workDir, manifest.SessionId, "manifest.json");
        var enrichedManifest = manifest with
        {
            Attendees = [new MeetingAttendee("Manifest Person", [MeetingAttendeeSource.TeamsLiveRoster])],
            ProcessingMetadata = new MeetingProcessingMetadata("manifest-model.bin", true),
        };
        await manifestStore.SaveAsync(enrichedManifest, manifestPath);

        var stem = pathBuilder.BuildFileStem(MeetingPlatform.Teams, manifest.StartedAtUtc, manifest.DetectedTitle);
        await File.WriteAllTextAsync(Path.Combine(audioDir, $"{stem}.wav"), "audio");
        await File.WriteAllTextAsync(
            Path.Combine(transcriptJsonDir, $"{stem}.json"),
            JsonSerializer.Serialize(new
            {
                title = "Client Sync",
                attendees = new[]
                {
                    new
                    {
                        name = "Json Person",
                        sources = new[] { "OutlookCalendar" },
                    },
                },
                transcriptionModelFileName = "json-model.bin",
                hasSpeakerLabels = false,
                segments = Array.Empty<object>(),
            }));

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir));

        Assert.Collection(meeting.Attendees, attendee => Assert.Equal("Manifest Person", attendee.Name));
        Assert.Equal("manifest-model.bin", meeting.TranscriptionModelFileName);
        Assert.True(meeting.HasSpeakerLabels);
    }

    [Fact]
    public async Task ListMeetings_Prefers_Manifest_Detected_Audio_Source_Over_Json_Sidecar()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var transcriptJsonDir = Path.Combine(transcriptDir, "json");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(transcriptJsonDir);
        Directory.CreateDirectory(workDir);

        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var service = new MeetingOutputCatalogService(pathBuilder);
        var manifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            "Client Sync",
            Array.Empty<DetectionSignal>());

        var manifestPath = Path.Combine(workDir, manifest.SessionId, "manifest.json");
        var enrichedManifest = manifest with
        {
            DetectedAudioSource = new DetectedAudioSource(
                "Microsoft Teams",
                "Client Sync | Microsoft Teams",
                null,
                AudioSourceMatchKind.Window,
                AudioSourceConfidence.High,
                DateTimeOffset.UtcNow),
        };
        await manifestStore.SaveAsync(enrichedManifest, manifestPath);

        var stem = pathBuilder.BuildFileStem(MeetingPlatform.Teams, manifest.StartedAtUtc, manifest.DetectedTitle);
        await File.WriteAllTextAsync(Path.Combine(audioDir, $"{stem}.wav"), "audio");
        await File.WriteAllTextAsync(
            Path.Combine(transcriptJsonDir, $"{stem}.json"),
            JsonSerializer.Serialize(new
            {
                title = "Client Sync",
                detectedAudioSource = new
                {
                    appName = "Google Meet",
                    matchKind = "BrowserTab",
                    confidence = "Medium",
                    observedAtUtc = DateTimeOffset.UtcNow,
                },
                segments = Array.Empty<object>(),
            }));

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir));

        Assert.NotNull(meeting.DetectedAudioSource);
        Assert.Equal("Microsoft Teams", meeting.DetectedAudioSource!.AppName);
        Assert.Equal(AudioSourceMatchKind.Window, meeting.DetectedAudioSource.MatchKind);
    }

    [Fact]
    public async Task ListMeetings_Projects_Capture_Timeline_And_Loopback_Segments_From_The_Manifest()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(workDir);

        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var service = new MeetingOutputCatalogService(pathBuilder);
        var manifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            "Capture Timeline",
            Array.Empty<DetectionSignal>());

        var manifestPath = Path.Combine(workDir, manifest.SessionId, "manifest.json");
        var enrichedManifest = manifest with
        {
            LoopbackCaptureSegments =
            [
                new LoopbackCaptureSegment(
                    manifest.StartedAtUtc,
                    manifest.StartedAtUtc.AddMinutes(2),
                    [Path.Combine(workDir, manifest.SessionId, "raw", "loopback-0001-chunk-0001.wav")],
                    "device-1",
                    "Laptop speakers",
                    "Multimedia"),
                new LoopbackCaptureSegment(
                    manifest.StartedAtUtc.AddMinutes(2),
                    manifest.StartedAtUtc.AddMinutes(10),
                    [Path.Combine(workDir, manifest.SessionId, "raw", "loopback-0002-chunk-0001.wav")],
                    "device-2",
                    "USB headset",
                    "Communications"),
            ],
            CaptureTimeline =
            [
                new CaptureTimelineEntry(manifest.StartedAtUtc, CaptureTimelineEventKind.Started, "Started on Laptop speakers (Multimedia).", null),
                new CaptureTimelineEntry(manifest.StartedAtUtc.AddMinutes(2), CaptureTimelineEventKind.Swapped, "Swapped to USB headset (Communications).", "Meeting audio moved."),
            ],
        };
        await manifestStore.SaveAsync(enrichedManifest, manifestPath);

        var stem = pathBuilder.BuildFileStem(MeetingPlatform.Teams, manifest.StartedAtUtc, manifest.DetectedTitle);
        await File.WriteAllTextAsync(Path.Combine(audioDir, $"{stem}.wav"), "audio");

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir));

        Assert.Equal(2, meeting.LoopbackCaptureSegments?.Count);
        Assert.Equal(2, meeting.CaptureTimeline?.Count);
        Assert.Equal(CaptureTimelineEventKind.Swapped, meeting.CaptureTimeline?[1].Kind);
    }

    [Fact]
    public async Task ListMeetings_Falls_Back_To_Json_Attendees_And_Processing_Metadata_When_Manifest_Is_Missing()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var transcriptJsonDir = Path.Combine(transcriptDir, "json");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(transcriptJsonDir);

        var service = new MeetingOutputCatalogService(new ArtifactPathBuilder());
        var stem = "2026-03-15_235430_teams_json-fallback";
        await File.WriteAllTextAsync(Path.Combine(audioDir, $"{stem}.wav"), "audio");
        await File.WriteAllTextAsync(
            Path.Combine(transcriptJsonDir, $"{stem}.json"),
            JsonSerializer.Serialize(new
            {
                title = "Json Fallback",
                attendees = new[]
                {
                    new
                    {
                        name = "Jane Smith",
                        sources = new[] { "OutlookCalendar", "TeamsLiveRoster" },
                    },
                },
                transcriptionModelFileName = "ggml-small.bin",
                hasSpeakerLabels = true,
                segments = new[]
                {
                    new
                    {
                        speakerLabel = "Jane Smith",
                        text = "Hello",
                    },
                },
            }));

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir: null));

        Assert.Collection(meeting.Attendees, attendee =>
        {
            Assert.Equal("Jane Smith", attendee.Name);
            Assert.Equal(
                [MeetingAttendeeSource.OutlookCalendar, MeetingAttendeeSource.TeamsLiveRoster],
                attendee.Sources);
        });
        Assert.Equal("ggml-small.bin", meeting.TranscriptionModelFileName);
        Assert.True(meeting.HasSpeakerLabels);
    }

    [Fact]
    public async Task ListMeetings_Infers_Speaker_Labels_From_Legacy_Json_Segments_When_Metadata_Is_Missing()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var transcriptJsonDir = Path.Combine(transcriptDir, "json");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(transcriptJsonDir);

        var service = new MeetingOutputCatalogService(new ArtifactPathBuilder());
        var stem = "2026-03-15_235430_teams_legacy-speakers";
        await File.WriteAllTextAsync(Path.Combine(audioDir, $"{stem}.wav"), "audio");
        await File.WriteAllTextAsync(
            Path.Combine(transcriptJsonDir, $"{stem}.json"),
            JsonSerializer.Serialize(new
            {
                title = "Legacy Speakers",
                segments = new[]
                {
                    new
                    {
                        speakerLabel = "Speaker 1",
                        text = "Hello",
                    },
                },
            }));

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir: null));

        Assert.True(meeting.HasSpeakerLabels);
        Assert.Empty(meeting.Attendees);
        Assert.Null(meeting.TranscriptionModelFileName);
    }

    [Fact]
    public async Task ListMeetings_Flags_SuspiciousSpeakerLabels_When_Json_Has_Many_Fragment_Speakers()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var transcriptJsonDir = Path.Combine(transcriptDir, "json");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(transcriptJsonDir);

        var service = new MeetingOutputCatalogService(new ArtifactPathBuilder());
        var stem = "2026-05-21_220300_teams_google-cloud-vmo-daily-touchpoints";
        await File.WriteAllTextAsync(Path.Combine(audioDir, $"{stem}.wav"), "audio");
        await File.WriteAllTextAsync(
            Path.Combine(transcriptJsonDir, $"{stem}.json"),
            JsonSerializer.Serialize(new
            {
                title = "Google Cloud VMO - daily touchpoints",
                hasSpeakerLabels = true,
                speakers = Enumerable.Range(1, 12)
                    .Select(index => new
                    {
                        id = $"speaker-{index}",
                        displayName = $"Speaker {index}",
                    })
                    .ToArray(),
                segments = Enumerable.Range(1, 12)
                    .Select(index => new
                    {
                        start = TimeSpan.FromSeconds(index).ToString("c"),
                        end = TimeSpan.FromSeconds(index + 1).ToString("c"),
                        speakerId = $"speaker-{index}",
                        speakerLabel = $"Speaker {index}",
                        text = index == 1 ? "the way I was thinking about it was just creating a script" : "um",
                    })
                    .ToArray(),
            }));

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir: null));

        Assert.True(meeting.HasSpeakerLabels);
        Assert.True(meeting.HasSuspiciousSpeakerLabels);
    }

    [Fact]
    public async Task ListMeetings_Does_Not_Flag_SuspiciousSpeakerLabels_For_Compact_TwoSpeaker_Json()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var transcriptJsonDir = Path.Combine(transcriptDir, "json");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(transcriptJsonDir);

        var service = new MeetingOutputCatalogService(new ArtifactPathBuilder());
        var stem = "2026-05-21_220300_teams_terry-one-on-one";
        await File.WriteAllTextAsync(Path.Combine(audioDir, $"{stem}.wav"), "audio");
        await File.WriteAllTextAsync(
            Path.Combine(transcriptJsonDir, $"{stem}.json"),
            JsonSerializer.Serialize(new
            {
                title = "Terry one on one",
                hasSpeakerLabels = true,
                speakers = new[]
                {
                    new { id = "speaker-1", displayName = "Speaker 1" },
                    new { id = "speaker-2", displayName = "Speaker 2" },
                },
                segments = new[]
                {
                    new { start = "00:00:00", end = "00:00:04", speakerId = "speaker-1", speakerLabel = "Speaker 1", text = "I was thinking we should do this" },
                    new { start = "00:00:04", end = "00:00:07", speakerId = "speaker-2", speakerLabel = "Speaker 2", text = "That sounds right to me" },
                    new { start = "00:00:07", end = "00:00:10", speakerId = "speaker-1", speakerLabel = "Speaker 1", text = "Great I will write it up" },
                },
            }));

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir: null));

        Assert.True(meeting.HasSpeakerLabels);
        Assert.False(meeting.HasSuspiciousSpeakerLabels);
    }

    [Fact]
    public async Task ListMeetings_Returns_Audio_Only_Records_When_Transcript_Files_Are_Missing()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);

        var service = new MeetingOutputCatalogService(new ArtifactPathBuilder());
        var stem = "2026-03-16_004645_teams_test-call-3";
        await File.WriteAllTextAsync(Path.Combine(audioDir, $"{stem}.wav"), "audio");

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir: null));

        Assert.Equal(stem, meeting.Stem);
        Assert.Equal("Test Call 3", meeting.Title);
        Assert.Equal(MeetingPlatform.Teams, meeting.Platform);
        Assert.NotNull(meeting.AudioPath);
        Assert.Null(meeting.MarkdownPath);
        Assert.Null(meeting.JsonPath);
        Assert.Null(meeting.ManifestPath);
    }

    [Fact]
    public async Task CreateSyntheticManifestForPublishedMeetingAsync_Creates_A_Queued_WorkManifest_For_Audio_Only_Record()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(workDir);

        var pathBuilder = new ArtifactPathBuilder();
        var service = new MeetingOutputCatalogService(pathBuilder);
        var stem = "2026-03-16_004645_teams_test-call-3";
        var audioPath = Path.Combine(audioDir, $"{stem}.wav");
        await File.WriteAllTextAsync(audioPath, "audio");
        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir));

        var manifestPath = await service.CreateSyntheticManifestForPublishedMeetingAsync(meeting, workDir);

        var manifest = await new SessionManifestStore(pathBuilder).LoadAsync(manifestPath);
        Assert.Equal(SessionState.Queued, manifest.State);
        Assert.Equal(MeetingPlatform.Teams, manifest.Platform);
        Assert.Equal("Test Call 3", manifest.DetectedTitle);
        Assert.Equal(audioPath, manifest.MergedAudioPath);
        Assert.Empty(manifest.RawChunkPaths);
    }

    [Fact]
    public async Task MergeMeetingsAsync_Creates_A_Queued_Merged_WorkManifest_With_Combined_Audio()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(workDir);

        var pathBuilder = new ArtifactPathBuilder();
        var service = new MeetingOutputCatalogService(pathBuilder);
        var firstStem = "2026-03-17_130551_teams_microsoft-teams";
        var secondStem = "2026-03-17_130926_teams_ducey-gallina-nick-tyler-yang";
        await WriteSilentWaveFileAsync(Path.Combine(audioDir, $"{firstStem}.wav"), TimeSpan.FromSeconds(2));
        await WriteSilentWaveFileAsync(Path.Combine(audioDir, $"{secondStem}.wav"), TimeSpan.FromSeconds(3));

        var meetings = service.ListMeetings(audioDir, transcriptDir, workDir: null)
            .OrderBy(record => record.StartedAtUtc)
            .ToArray();

        var mergeResult = await service.MergeMeetingsAsync(
            meetings,
            "Dream Team Reboot",
            workDir);

        var manifest = await new SessionManifestStore(pathBuilder).LoadAsync(mergeResult.ManifestPath);

        Assert.Equal("Dream Team Reboot", manifest.DetectedTitle);
        Assert.Equal(MeetingPlatform.Teams, manifest.Platform);
        Assert.Equal(SessionState.Queued, manifest.State);
        Assert.NotNull(manifest.MergedAudioPath);
        Assert.True(File.Exists(manifest.MergedAudioPath));
        Assert.Equal(new DateTimeOffset(2026, 03, 17, 13, 05, 51, TimeSpan.Zero), manifest.StartedAtUtc);
        Assert.Equal("2026-03-17_130551_teams_dream-team-reboot", mergeResult.ExpectedStem);

        using var reader = new AudioFileReader(manifest.MergedAudioPath);
        Assert.InRange(reader.TotalTime.TotalSeconds, 4.9d, 5.1d);
    }

    [Fact]
    public async Task SplitMeetingAsync_Creates_Two_Queued_WorkManifests_With_Split_Audio()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var workDir = Path.Combine(root, "work");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(workDir);

        var pathBuilder = new ArtifactPathBuilder();
        var service = new MeetingOutputCatalogService(pathBuilder);
        var stem = "2026-03-17_130551_teams_client-sync";
        await WriteSilentWaveFileAsync(Path.Combine(audioDir, $"{stem}.wav"), TimeSpan.FromSeconds(5));

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir: null));

        var splitResult = await service.SplitMeetingAsync(
            meeting,
            TimeSpan.FromSeconds(2),
            workDir);

        var manifestStore = new SessionManifestStore(pathBuilder);
        var firstManifest = await manifestStore.LoadAsync(splitResult.FirstManifestPath);
        var secondManifest = await manifestStore.LoadAsync(splitResult.SecondManifestPath);

        Assert.Equal("Client Sync part 1", firstManifest.DetectedTitle);
        Assert.Equal("Client Sync part 2", secondManifest.DetectedTitle);
        Assert.Equal(MeetingPlatform.Teams, firstManifest.Platform);
        Assert.Equal(MeetingPlatform.Teams, secondManifest.Platform);
        Assert.Equal(SessionState.Queued, firstManifest.State);
        Assert.Equal(SessionState.Queued, secondManifest.State);
        Assert.Equal(new DateTimeOffset(2026, 03, 17, 13, 05, 51, TimeSpan.Zero), firstManifest.StartedAtUtc);
        Assert.Equal(new DateTimeOffset(2026, 03, 17, 13, 05, 53, TimeSpan.Zero), secondManifest.StartedAtUtc);
        Assert.True(File.Exists(firstManifest.MergedAudioPath));
        Assert.True(File.Exists(secondManifest.MergedAudioPath));
        Assert.Equal("2026-03-17_130551_teams_client-sync-part-1", splitResult.FirstExpectedStem);
        Assert.Equal("2026-03-17_130553_teams_client-sync-part-2", splitResult.SecondExpectedStem);

        using var firstReader = new AudioFileReader(firstManifest.MergedAudioPath);
        using var secondReader = new AudioFileReader(secondManifest.MergedAudioPath);
        Assert.InRange(firstReader.TotalTime.TotalSeconds, 1.9d, 2.1d);
        Assert.InRange(secondReader.TotalTime.TotalSeconds, 2.9d, 3.1d);
    }

    [Fact]
    public async Task RenameSpeakerLabelsAsync_Updates_Json_And_Markdown_Transcript_Artifacts()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        Directory.CreateDirectory(Path.Combine(transcriptDir, "json"));

        var service = new MeetingOutputCatalogService(new ArtifactPathBuilder());
        var stem = "2026-03-15_235430_teams_client-call";
        var audioPath = Path.Combine(audioDir, $"{stem}.wav");
        var markdownPath = Path.Combine(transcriptDir, $"{stem}.md");
        var jsonPath = Path.Combine(transcriptDir, "json", $"{stem}.json");

        await File.WriteAllTextAsync(audioPath, "audio");
        await File.WriteAllTextAsync(
            markdownPath,
            string.Join(
                Environment.NewLine,
                "# Client Call",
                string.Empty,
                "## Transcript",
                string.Empty,
                "[00:00:00 - 00:00:05] **Speaker 1:** Hello there",
                "[00:00:05 - 00:00:10] **Speaker 2:** Thanks everyone"));
        await File.WriteAllTextAsync(
            jsonPath,
            JsonSerializer.Serialize(new
            {
                Title = "Client Call",
                Speakers = new object[]
                {
                    new
                    {
                        displayName = "Speaker 1",
                        isUserEdited = false,
                        profileId = "voice_wrong",
                        nameSource = "SuggestedVoiceProfile",
                        confidence = 0.82d,
                        suggestedDisplayName = "Pranav",
                    },
                    new
                    {
                        displayName = "Speaker 2",
                        isUserEdited = false,
                    },
                },
                Segments = new object[]
                {
                    new { Start = "00:00:00", End = "00:00:05", SpeakerLabel = "Speaker 1", Text = "Hello there" },
                    new { Start = "00:00:05", End = "00:00:10", SpeakerLabel = "Speaker 2", Text = "Thanks everyone" },
                },
            }));

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir: null));
        Assert.Equal(new[] { "Speaker 1", "Speaker 2" }, service.ListSpeakerLabels(meeting));
        var speakerDetails = service.ListSpeakerLabelDetails(meeting);
        Assert.Equal("voice_wrong", speakerDetails[0].ProfileId);
        Assert.Equal("Pranav", speakerDetails[0].SuggestedDisplayName);
        Assert.Equal(SpeakerNameSource.SuggestedVoiceProfile, speakerDetails[0].NameSource);

        await service.RenameSpeakerLabelsAsync(
            meeting,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Speaker 1"] = "Pranav",
                ["Speaker 2"] = "Emily",
            });

        var updatedMarkdown = await File.ReadAllTextAsync(markdownPath);
        Assert.Contains("**Pranav:** Hello there", updatedMarkdown, StringComparison.Ordinal);
        Assert.Contains("**Emily:** Thanks everyone", updatedMarkdown, StringComparison.Ordinal);
        Assert.DoesNotContain("**Speaker 1:**", updatedMarkdown, StringComparison.Ordinal);

        var updatedJson = await File.ReadAllTextAsync(jsonPath);
        Assert.Contains("\"SpeakerLabel\": \"Pranav\"", updatedJson, StringComparison.Ordinal);
        Assert.Contains("\"SpeakerLabel\": \"Emily\"", updatedJson, StringComparison.Ordinal);
        var updatedDocument = JsonNode.Parse(updatedJson)?.AsObject()
            ?? throw new InvalidOperationException("Expected updated transcript JSON.");
        var updatedSpeaker = updatedDocument["Speakers"]?[0]?.AsObject()
            ?? throw new InvalidOperationException("Expected updated speaker metadata.");
        Assert.Equal("Pranav", updatedSpeaker["displayName"]?.GetValue<string>());
        Assert.True(updatedSpeaker["isUserEdited"]?.GetValue<bool>());
        Assert.Equal("UserEdited", updatedSpeaker["nameSource"]?.GetValue<string>());
        Assert.Null(updatedSpeaker["profileId"]);
        Assert.Null(updatedSpeaker["confidence"]);
        Assert.Null(updatedSpeaker["suggestedDisplayName"]);
    }

    [Fact]
    public async Task ListSpeakerLabels_Falls_Back_To_Markdown_When_Json_Is_Missing()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);

        var service = new MeetingOutputCatalogService(new ArtifactPathBuilder());
        var stem = "2026-03-15_235430_teams_client-call";
        await File.WriteAllTextAsync(Path.Combine(audioDir, $"{stem}.wav"), "audio");
        await File.WriteAllTextAsync(
            Path.Combine(transcriptDir, $"{stem}.md"),
            string.Join(
                Environment.NewLine,
                "# Client Call",
                string.Empty,
                "## Transcript",
                string.Empty,
                "[00:00:00 - 00:00:05] **Speaker 1:** Hello there",
                "[00:00:05 - 00:00:10] **Speaker 1:** Follow up",
                "[00:00:10 - 00:00:12] **Speaker 2:** Thanks everyone"));

        var meeting = Assert.Single(service.ListMeetings(audioDir, transcriptDir, workDir: null));

        Assert.Equal(new[] { "Speaker 1", "Speaker 2" }, service.ListSpeakerLabels(meeting));
    }

    [Fact]
    public async Task AddSpeakerClusterMergeIfCurrentAsync_Writes_Effective_Labels_Without_Rewriting_Source_Ids_Or_Profiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var workDir = Path.Combine(root, "work");
        var jsonDir = Path.Combine(transcriptDir, "json");
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(jsonDir);

        var service = new MeetingOutputCatalogService(new ArtifactPathBuilder());
        var manifestStore = new SessionManifestStore(new ArtifactPathBuilder());
        var stem = "2026-03-15_235430_teams_merge-test";
        var manifest = await manifestStore.CreateAsync(workDir, MeetingPlatform.Teams, "Merge test", Array.Empty<DetectionSignal>());
        var manifestPath = Path.Combine(workDir, manifest.SessionId, "manifest.json");
        var speakers = new[]
        {
            new SpeakerIdentity("speaker-a", "Alex", false, "profile-alex", SpeakerNameSource.AutoAppliedVoiceProfile, 0.95d),
            new SpeakerIdentity("speaker-b", "Speaker B", false, "profile-b", SpeakerNameSource.SuggestedVoiceProfile, 0.72d),
        };
        await manifestStore.SaveAsync(
            manifest with
            {
                State = SessionState.Published,
                ProcessingMetadata = new MeetingProcessingMetadata(
                    "model.bin",
                    true,
                    speakers,
                    [
                        new SpeakerTurn("speaker-a", TimeSpan.Zero, TimeSpan.FromSeconds(3)),
                        new SpeakerTurn("speaker-b", TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6)),
                    ],
                    SpeakerVoiceSamples:
                    [
                        new SpeakerVoiceSample("speaker-a", "embed.bin", 2, [1f, 0f], TimeSpan.FromSeconds(3), DateTimeOffset.Parse("2026-03-15T23:54:30Z")),
                    ]),
            },
            manifestPath);

        var audioPath = Path.Combine(audioDir, $"{stem}.wav");
        var markdownPath = Path.Combine(transcriptDir, $"{stem}.md");
        var jsonPath = Path.Combine(jsonDir, $"{stem}.json");
        await File.WriteAllTextAsync(audioPath, "audio");
        await File.WriteAllTextAsync(
            markdownPath,
            "[00:00:00 - 00:00:03] **Alex:** First" + Environment.NewLine +
            "[00:00:03 - 00:00:06] **Speaker B:** Second");
        await File.WriteAllTextAsync(
            jsonPath,
            JsonSerializer.Serialize(new
            {
                speakers,
                segments = new object[]
                {
                    new { speakerId = "speaker-a", speakerLabel = "Alex", displaySpeakerLabel = "Alex", text = "First" },
                    new { speakerId = "speaker-b", speakerLabel = "Speaker B", displaySpeakerLabel = "Speaker B", text = "Second" },
                },
            }));

        var record = new MeetingOutputRecord(
            stem,
            "Merge test",
            manifest.StartedAtUtc,
            MeetingPlatform.Teams,
            null,
            audioPath,
            markdownPath,
            jsonPath,
            null,
            manifestPath,
            SessionState.Published,
            Array.Empty<MeetingAttendee>(),
            true,
            "model.bin");
        var revision = MeetingOutputCatalogService.GetSpeakerArtifactRevision(record);
        var merge = new SpeakerClusterMergeMetadata(
            "merge-1",
            revision,
            ["speaker-a", "speaker-b"],
            "speaker-a",
            "evidence-1",
            DateTimeOffset.Parse("2026-03-16T00:00:00Z"));

        var result = await service.AddSpeakerClusterMergeIfCurrentAsync(record, revision, merge);

        Assert.True(result.IsApplied, result.ConflictReason);
        var savedManifest = await manifestStore.LoadAsync(manifestPath);
        var savedMerge = Assert.Single(savedManifest.ProcessingMetadata!.SpeakerClusterMerges!);
        Assert.Equal("speaker-a", savedMerge.CanonicalSpeakerId);
        Assert.Equal("user", savedMerge.ActorSource);
        Assert.Equal("profile-alex", savedManifest.ProcessingMetadata.Speakers![0].ProfileId);
        Assert.Equal("profile-b", savedManifest.ProcessingMetadata.Speakers![1].ProfileId);
        Assert.Single(savedManifest.ProcessingMetadata.SpeakerVoiceSamples!);

        var document = JsonNode.Parse(await File.ReadAllTextAsync(jsonPath))!.AsObject();
        Assert.Equal("speaker-b", document["segments"]![1]!["speakerId"]!.GetValue<string>());
        Assert.Equal("Alex", document["segments"]![1]!["speakerLabel"]!.GetValue<string>());
        Assert.Equal("Speaker B", document["segments"]![1]!["displaySpeakerLabel"]!.GetValue<string>());
        Assert.Equal("speaker-a", document["speakerClusterMerges"]![0]!["canonicalSpeakerId"]!.GetValue<string>());
        Assert.Equal("user", document["speakerClusterMerges"]![0]!["actorSource"]!.GetValue<string>());

        var effectiveReviewRows = service.ListSpeakerLabelDetails(record);
        Assert.Equal(2, effectiveReviewRows.Count);
        Assert.All(effectiveReviewRows, reviewRow => Assert.Equal("Alex", reviewRow.DisplayName));
        Assert.Equal(new[] { "speaker-a", "speaker-b" }, effectiveReviewRows.Select(reviewRow => reviewRow.SpeakerId));

        var markdown = await File.ReadAllTextAsync(markdownPath);
        Assert.Contains("**Alex:** Second", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("**Speaker B:**", markdown, StringComparison.Ordinal);
        var rendered = MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath);
        Assert.Contains(rendered.StructuredSegments, row => row.SpeakerLabel == "Alex" && row.Text == "Second");

        var reverseRevision = MeetingOutputCatalogService.GetSpeakerArtifactRevision(record);
        var reverse = await service.ReverseSpeakerClusterMergeIfCurrentAsync(record, reverseRevision, "merge-1");

        Assert.True(reverse.IsApplied, reverse.ConflictReason);
        savedManifest = await manifestStore.LoadAsync(manifestPath);
        Assert.Empty(savedManifest.ProcessingMetadata!.SpeakerClusterMerges ?? Array.Empty<SpeakerClusterMergeMetadata>());
        Assert.Equal("profile-alex", savedManifest.ProcessingMetadata.Speakers![0].ProfileId);
        Assert.Equal("profile-b", savedManifest.ProcessingMetadata.Speakers![1].ProfileId);
        Assert.Single(savedManifest.ProcessingMetadata.SpeakerVoiceSamples!);

        document = JsonNode.Parse(await File.ReadAllTextAsync(jsonPath))!.AsObject();
        Assert.Equal("speaker-b", document["segments"]![1]!["speakerId"]!.GetValue<string>());
        Assert.Equal("Speaker B", document["segments"]![1]!["speakerLabel"]!.GetValue<string>());
        Assert.Equal("Speaker B", document["segments"]![1]!["displaySpeakerLabel"]!.GetValue<string>());
        Assert.Empty(document["speakerClusterMerges"]!.AsArray());
        markdown = await File.ReadAllTextAsync(markdownPath);
        Assert.Contains("**Speaker B:** Second", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("**Alex:** Second", markdown, StringComparison.Ordinal);
        rendered = MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath);
        Assert.Contains(rendered.StructuredSegments, row => row.SpeakerLabel == "Speaker B" && row.Text == "Second");
    }

    [Fact]
    public async Task AddSpeakerClusterMergeIfCurrentAsync_Rejects_A_Stale_Revision_Without_Writing_An_Audit_Record()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var manifestPath = Path.Combine(root, "work", "session-merge", "manifest.json");
        var jsonPath = Path.Combine(root, "transcripts", "json", "merge.json");
        var markdownPath = Path.Combine(root, "transcripts", "merge.md");
        Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(markdownPath)!);

        var manifestStore = new SessionManifestStore(new ArtifactPathBuilder());
        await manifestStore.SaveAsync(
            new MeetingSessionManifest
            {
                SessionId = "session-merge",
                Platform = MeetingPlatform.Teams,
                DetectedTitle = "Merge test",
                StartedAtUtc = DateTimeOffset.Parse("2026-03-15T23:54:30Z"),
                State = SessionState.Published,
                ProcessingMetadata = new MeetingProcessingMetadata(
                    "model.bin",
                    true,
                    [new SpeakerIdentity("speaker-a", "Alex", false), new SpeakerIdentity("speaker-b", "Speaker B", false)]),
            },
            manifestPath);
        await File.WriteAllTextAsync(jsonPath, "{\"segments\":[]}");
        await File.WriteAllTextAsync(markdownPath, "# Merge test");
        var record = new MeetingOutputRecord("merge", "Merge test", DateTimeOffset.UtcNow, MeetingPlatform.Teams, null, null, markdownPath, jsonPath, null, manifestPath, SessionState.Published, Array.Empty<MeetingAttendee>(), true, "model.bin");
        var revision = MeetingOutputCatalogService.GetSpeakerArtifactRevision(record);
        await File.AppendAllTextAsync(markdownPath, Environment.NewLine + "changed");

        var result = await new MeetingOutputCatalogService(new ArtifactPathBuilder()).AddSpeakerClusterMergeIfCurrentAsync(
            record,
            revision,
            new SpeakerClusterMergeMetadata("merge-stale", revision, ["speaker-a", "speaker-b"], "speaker-a", "evidence", DateTimeOffset.UtcNow));

        Assert.False(result.IsApplied);
        var savedManifest = await manifestStore.LoadAsync(manifestPath);
        Assert.Empty(savedManifest.ProcessingMetadata!.SpeakerClusterMerges ?? Array.Empty<SpeakerClusterMergeMetadata>());
    }

    [Fact]
    public async Task ApplySegmentAttributionOverrideIfCurrentAsync_Updates_Json_And_Markdown_Without_Rewriting_Source_Id()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var manifestPath = Path.Combine(root, "work", "session-override", "manifest.json");
        var jsonPath = Path.Combine(root, "transcripts", "json", "override.json");
        var markdownPath = Path.Combine(root, "transcripts", "override.md");
        Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(markdownPath)!);
        var pathBuilder = new ArtifactPathBuilder();
        var manifestStore = new SessionManifestStore(pathBuilder);
        var manifest = new MeetingSessionManifest
        {
            SessionId = "session-override",
            Platform = MeetingPlatform.Teams,
            DetectedTitle = "Override test",
            StartedAtUtc = DateTimeOffset.Parse("2026-03-16T00:00:00Z"),
            State = SessionState.Published,
            ProcessingMetadata = new MeetingProcessingMetadata("model.bin", true,
                [new SpeakerIdentity("speaker-a", "Alex", false), new SpeakerIdentity("speaker-b", "Blair", false)]),
        };
        await manifestStore.SaveAsync(manifest, manifestPath);
        await File.WriteAllTextAsync(jsonPath, """{ "segments":[{"segmentId":"seg-1","start":"00:00:00","end":"00:00:02","speakerId":"speaker-a","speakerLabel":"Alex","displaySpeakerLabel":"Alex","text":"Hello"}] }""");
        await File.WriteAllTextAsync(markdownPath, "# old transcript");
        var record = new MeetingOutputRecord("override", "Override test", manifest.StartedAtUtc, MeetingPlatform.Teams, null, null, markdownPath, jsonPath, null, manifestPath, SessionState.Published, Array.Empty<MeetingAttendee>(), true, "model.bin");
        var revision = MeetingOutputCatalogService.GetSegmentAttributionRevision(record);
        var value = new SegmentAttributionOverride("override-1", revision, "seg-1", "speaker-a", SegmentAttributionOverrideTargetKind.Speaker, "speaker-b", "UserOverride", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var result = await new MeetingOutputCatalogService(pathBuilder).ApplySegmentAttributionOverrideIfCurrentAsync(record, revision, value);

        Assert.True(result.IsApplied, result.ConflictReason);
        var document = JsonNode.Parse(await File.ReadAllTextAsync(jsonPath))!.AsObject();
        Assert.Equal("speaker-a", document["segments"]![0]!["speakerId"]!.GetValue<string>());
        Assert.Equal("speaker-b", document["speakerAttributionOverrides"]![0]!["targetValue"]!.GetValue<string>());
        Assert.Contains("**Blair:** Hello", await File.ReadAllTextAsync(markdownPath), StringComparison.Ordinal);
        var transcript = MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath);
        Assert.Single(transcript.SafeAttributionOverrides);

        var revertRevision = MeetingOutputCatalogService.GetSegmentAttributionRevision(record);
        var revert = await new MeetingOutputCatalogService(pathBuilder).RevertSegmentAttributionOverrideIfCurrentAsync(record, revertRevision, "override-1");

        Assert.True(revert.IsApplied, revert.ConflictReason);
        document = JsonNode.Parse(await File.ReadAllTextAsync(jsonPath))!.AsObject();
        Assert.NotNull(document["speakerAttributionOverrides"]![0]!["revertedAtUtc"]);
        Assert.Contains("**Alex:** Hello", await File.ReadAllTextAsync(markdownPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SplitPassage_PersistsCorrectionsAndUndoWithoutChangingSource()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var manifestPath = Path.Combine(root, "work", "session", "manifest.json");
        var jsonPath = Path.Combine(root, "transcripts", "json", "split.json");
        var markdownPath = Path.Combine(root, "transcripts", "split.md");
        Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
        var builder = new ArtifactPathBuilder();
        var manifest = new MeetingSessionManifest
        {
            SessionId = "session", Platform = MeetingPlatform.Teams, DetectedTitle = "Split test",
            StartedAtUtc = DateTimeOffset.Parse("2026-03-16T00:00:00Z"), State = SessionState.Published,
            ProcessingMetadata = new MeetingProcessingMetadata("model.bin", true,
                [new SpeakerIdentity("a", "Alex", false), new SpeakerIdentity("b", "Blair", false)]),
        };
        await new SessionManifestStore(builder).SaveAsync(manifest, manifestPath);
        await File.WriteAllTextAsync(jsonPath, """{"segments":[{"segmentId":"one","start":"00:00:00","end":"00:00:05","speakerId":"a","speakerLabel":"Alex","text":"Hello there"}]}""");
        await File.WriteAllTextAsync(markdownPath, "old");
        var record = new MeetingOutputRecord("split", "Split test", manifest.StartedAtUtc, MeetingPlatform.Teams, null, null,
            markdownPath, jsonPath, null, manifestPath, SessionState.Published, Array.Empty<MeetingAttendee>(), true, "model.bin");
        var service = new MeetingOutputCatalogService(builder);
        var sourceRevision = MeetingOutputCatalogService.GetSegmentAttributionRevision(record);

        var split = await service.ChangePassageSplitIfCurrentAsync(record, MeetingOutputCatalogService.GetSpeakerArtifactRevision(record),
            "one", "Hello there", 6, "split1", false, expectedSpeakerId: "a");
        Assert.True(split.IsApplied, split.ConflictReason);
        Assert.Equal(sourceRevision, MeetingOutputCatalogService.GetSegmentAttributionRevision(record));
        var transcript = MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath);
        Assert.Equal(new[] { "Hello ", "there" }, transcript.StructuredSegments.Select(segment => segment.Text));
        var second = transcript.StructuredSegments[1];
        var nestedSplit = await service.ChangePassageSplitIfCurrentAsync(record, MeetingOutputCatalogService.GetSpeakerArtifactRevision(record),
            second.SegmentId!, second.Text, 3, "split2", false, expectedSpeakerId: "a");
        Assert.True(nestedSplit.IsApplied, nestedSplit.ConflictReason);
        var nested = MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath).StructuredSegments;
        Assert.Equal(new[] { "Hello ", "the", "re" }, nested.Select(segment => segment.Text));
        var nestedUndo = await service.ChangePassageSplitIfCurrentAsync(record, MeetingOutputCatalogService.GetSpeakerArtifactRevision(record),
            nested[1].SegmentId!, nested[1].Text, 0, "split2", true, expectedSpeakerId: "a");
        Assert.True(nestedUndo.IsApplied, nestedUndo.ConflictReason);
        var overrideValue = new SegmentAttributionOverride("override", sourceRevision, second.SegmentId!, "a",
            SegmentAttributionOverrideTargetKind.Speaker, "b", "UserOverride", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var correction = await service.ApplySegmentAttributionOverrideIfCurrentAsync(record, sourceRevision, overrideValue);
        Assert.True(correction.IsApplied, correction.ConflictReason);
        Assert.Contains("**Blair:** there", await File.ReadAllTextAsync(markdownPath), StringComparison.Ordinal);
        var rename = await service.UpdateSpeakerIdentitiesIfCurrentAsync(record, MeetingOutputCatalogService.GetSpeakerArtifactRevision(record),
            [new SpeakerIdentity("a", "Avery", true), new SpeakerIdentity("b", "Blair", false)]);
        Assert.True(rename.IsApplied, rename.ConflictReason);
        sourceRevision = MeetingOutputCatalogService.GetSegmentAttributionRevision(record);
        Assert.Equal(sourceRevision, Assert.Single(MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath).SafeAttributionOverrides).ArtifactRevision);
        Assert.Contains("**Blair:** there", await File.ReadAllTextAsync(markdownPath), StringComparison.Ordinal);
        var mergeRevision = MeetingOutputCatalogService.GetSpeakerArtifactRevision(record);
        var merge = await service.AddSpeakerClusterMergeIfCurrentAsync(record, mergeRevision,
            new SpeakerClusterMergeMetadata("merge", mergeRevision, ["a", "b"], "a", "evidence", DateTimeOffset.UtcNow));
        Assert.True(merge.IsApplied, merge.ConflictReason);
        sourceRevision = MeetingOutputCatalogService.GetSegmentAttributionRevision(record);
        Assert.Equal(sourceRevision, Assert.Single(MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath).SafeAttributionOverrides).ArtifactRevision);
        Assert.Contains("**Blair:** there", await File.ReadAllTextAsync(markdownPath), StringComparison.Ordinal);
        var reverse = await service.ReverseSpeakerClusterMergeIfCurrentAsync(record, MeetingOutputCatalogService.GetSpeakerArtifactRevision(record), "merge");
        Assert.True(reverse.IsApplied, reverse.ConflictReason);
        sourceRevision = MeetingOutputCatalogService.GetSegmentAttributionRevision(record);
        Assert.Equal(sourceRevision, Assert.Single(MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath).SafeAttributionOverrides).ArtifactRevision);
        var restoreName = await service.UpdateSpeakerIdentitiesIfCurrentAsync(record, MeetingOutputCatalogService.GetSpeakerArtifactRevision(record),
            [new SpeakerIdentity("a", "Alex", false)]);
        Assert.True(restoreName.IsApplied, restoreName.ConflictReason);
        var restoredManifest = await new SessionManifestStore(builder).LoadAsync(manifestPath);
        Assert.Equal(new SpeakerIdentity("a", "Alex", false), restoredManifest.ProcessingMetadata!.Speakers!.Single(speaker => speaker.Id == "a"));
        sourceRevision = MeetingOutputCatalogService.GetSegmentAttributionRevision(record);
        Assert.Equal(sourceRevision, Assert.Single(MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath).SafeAttributionOverrides).ArtifactRevision);
        var protectedUndo = await service.ChangePassageSplitIfCurrentAsync(record, MeetingOutputCatalogService.GetSpeakerArtifactRevision(record),
            second.SegmentId!, second.Text, 0, "split1", true, expectedSpeakerId: "a");
        Assert.False(protectedUndo.IsApplied);
        Assert.True((await service.RevertSegmentAttributionOverrideIfCurrentAsync(record, sourceRevision, "override")).IsApplied);
        var undo = await service.ChangePassageSplitIfCurrentAsync(record, MeetingOutputCatalogService.GetSpeakerArtifactRevision(record),
            second.SegmentId!, second.Text, 0, "split1", true, expectedSpeakerId: "a");
        Assert.True(undo.IsApplied, undo.ConflictReason);
        var restored = MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath);
        Assert.Equal("Hello there", Assert.Single(restored.StructuredSegments).Text);
        Assert.Equal("Hello there", JsonNode.Parse(await File.ReadAllTextAsync(jsonPath))!["segments"]![0]!["text"]!.GetValue<string>());

        var displayCorrection = new SegmentAttributionOverride("display", sourceRevision, "one", "a",
            SegmentAttributionOverrideTargetKind.DisplayName, "Casey", "UserOverride", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        Assert.True((await service.ApplySegmentAttributionOverrideIfCurrentAsync(record, sourceRevision, displayCorrection)).IsApplied);
        Assert.Equal(sourceRevision, MeetingOutputCatalogService.GetSegmentAttributionRevision(record));
        Assert.True((await service.RevertSegmentAttributionOverrideIfCurrentAsync(record, sourceRevision, "display")).IsApplied);
    }

    [Fact]
    public async Task SelectionCorrectionCommitsAndUndoesAcrossPublishedPassages()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var manifestPath = Path.Combine(root, "work", "session", "manifest.json");
        var jsonPath = Path.Combine(root, "transcripts", "selection.json");
        var markdownPath = Path.Combine(root, "transcripts", "selection.md");
        Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
        var builder = new ArtifactPathBuilder();
        var manifest = new MeetingSessionManifest
        {
            SessionId = "session", Platform = MeetingPlatform.Teams, DetectedTitle = "Selection test",
            StartedAtUtc = DateTimeOffset.Parse("2026-03-16T00:00:00Z"), State = SessionState.Published,
            ProcessingMetadata = new MeetingProcessingMetadata("model.bin", true,
                [new SpeakerIdentity("a", "Alex", false), new SpeakerIdentity("b", "Blair", false)]),
        };
        await new SessionManifestStore(builder).SaveAsync(manifest, manifestPath);
        const string original = """{"segments":[{"segmentId":"one","start":"00:00:00","end":"00:00:05","speakerId":"a","speakerLabel":"Alex","text":"Hello there"},{"segmentId":"two","start":"00:00:06","end":"00:00:08","speakerId":"a","speakerLabel":"Alex","text":"good friend"}]}""";
        await File.WriteAllTextAsync(jsonPath, original);
        await File.WriteAllTextAsync(markdownPath, "# Preserved header\n\n## Transcript\nold");
        var record = new MeetingOutputRecord("selection", "Selection test", manifest.StartedAtUtc, MeetingPlatform.Teams, null, null,
            markdownPath, jsonPath, null, manifestPath, SessionState.Published, Array.Empty<MeetingAttendee>(), true, "model.bin");
        var service = new MeetingOutputCatalogService(builder);
        var differentSpeaker = original.Replace("\"speakerId\":\"a\",\"speakerLabel\":\"Alex\",\"text\":\"good friend\"",
            "\"speakerId\":\"b\",\"speakerLabel\":\"Blair\",\"text\":\"good friend\"", StringComparison.Ordinal);
        await File.WriteAllTextAsync(jsonPath, differentSpeaker);
        var crossSpeaker = await service.ChangeSelectionCorrectionIfCurrentAsync(record, MeetingOutputCatalogService.GetSpeakerArtifactRevision(record),
            [new TranscriptSelectionSlice("one", "a", "Hello there", 6, 5), new TranscriptSelectionSlice("two", "b", "good friend", 0, 4)],
            "cross-speaker", false, SegmentAttributionOverrideTargetKind.Speaker, "b");
        Assert.False(crossSpeaker.IsApplied);
        Assert.Contains("single speaker block", crossSpeaker.ConflictReason!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(differentSpeaker, await File.ReadAllTextAsync(jsonPath));
        await File.WriteAllTextAsync(jsonPath, original);
        var snapshot = MeetingOutputCatalogService.GetSpeakerArtifactRevision(record);
        var revision = MeetingOutputCatalogService.GetSegmentAttributionRevision(record);
        var slices = new[] { new TranscriptSelectionSlice("one", "a", "Hello there", 6, 5), new TranscriptSelectionSlice("two", "a", "good friend", 0, 4) };

        // Hold the second destination open without delete sharing so promotion fails after JSON replacement.
        using (var lockedMarkdown = new FileStream(markdownPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => service.ChangeSelectionCorrectionIfCurrentAsync(record, snapshot, slices,
                "failed-op", false, SegmentAttributionOverrideTargetKind.Speaker, "b"));
            Assert.Equal(original, await File.ReadAllTextAsync(jsonPath));
            Assert.Equal("# Preserved header\n\n## Transcript\nold", await File.ReadAllTextAsync(markdownPath));
        }

        var result = await service.ChangeSelectionCorrectionIfCurrentAsync(record, snapshot, slices, "selection-op", false,
            SegmentAttributionOverrideTargetKind.Speaker, "b");
        Assert.True(result.IsApplied, result.ConflictReason);
        Assert.Equal(revision, MeetingOutputCatalogService.GetSegmentAttributionRevision(record));
        Assert.Equal("selection-op", MeetingOutputCatalogService.GetLatestSelectionCorrectionId(record));
        Assert.Contains("**Blair:** there good", await File.ReadAllTextAsync(markdownPath));
        Assert.StartsWith("# Preserved header", await File.ReadAllTextAsync(markdownPath));
        var document = JsonNode.Parse(await File.ReadAllTextAsync(jsonPath))!;
        Assert.Equal("Hello there", document["segments"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("good friend", document["segments"]![1]!["text"]!.GetValue<string>());
        var renamed = await service.UpdateSpeakerIdentitiesIfCurrentAsync(record, MeetingOutputCatalogService.GetSpeakerArtifactRevision(record),
            [new SpeakerIdentity("a", "Avery", true), new SpeakerIdentity("b", "Blair", false)]);
        Assert.True(renamed.IsApplied, renamed.ConflictReason);
        Assert.Equal("selection-op", MeetingOutputCatalogService.GetLatestSelectionCorrectionId(record));
        Assert.Contains("**Blair:** there good", await File.ReadAllTextAsync(markdownPath));
        var stale = await service.ChangeSelectionCorrectionIfCurrentAsync(record, snapshot, [], "selection-op", true);
        Assert.False(stale.IsApplied);
        var undone = await service.ChangeSelectionCorrectionIfCurrentAsync(record, MeetingOutputCatalogService.GetSpeakerArtifactRevision(record), [], "selection-op", true);
        Assert.True(undone.IsApplied, undone.ConflictReason);
        Assert.Null(MeetingOutputCatalogService.GetLatestSelectionCorrectionId(record));
        Assert.Equal(new[] { "Hello there", "good friend" }, MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath).StructuredSegments.Select(s => s.Text));
    }

    [Fact]
    public void ListMeetingsHonorsCancellationBeforeScanning()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var service = new MeetingOutputCatalogService(new ArtifactPathBuilder());
        Assert.Throws<OperationCanceledException>(() => service.ListMeetings("missing-audio", "missing-transcripts", "missing-work", cancellation.Token));
    }

    private static Task WriteSilentWaveFileAsync(string path, TimeSpan duration)
    {
        var format = new WaveFormat(16000, 16, 1);
        var totalBytes = (int)(format.AverageBytesPerSecond * duration.TotalSeconds);
        var buffer = new byte[totalBytes];

        using var writer = new WaveFileWriter(path, format);
        writer.Write(buffer, 0, buffer.Length);
        writer.Flush();
        return Task.CompletedTask;
    }
}
