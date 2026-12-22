using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Processing;
using MeetingRecorder.Core.Services;
using NAudio.Wave;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace MeetingRecorder.Core.Tests;

public sealed class SessionProcessorTests
{
    [Fact]
    public async Task AutomaticTranscriptRecovery_PreservesOriginalChunksAndPublishesVerifiedArtifacts()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work");
        var audio = Path.Combine(root, "audio");
        var transcripts = Path.Combine(root, "transcripts");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(audio);
        Directory.CreateDirectory(transcripts);
        try
        {
            var builder = new ArtifactPathBuilder();
            var store = new SessionManifestStore(builder);
            var manifest = await store.CreateAsync(work, MeetingPlatform.Teams, "Recovery test", Array.Empty<DetectionSignal>());
            var session = Path.Combine(work, manifest.SessionId);
            var path = Path.Combine(session, "manifest.json");
            var raw = Path.Combine(session, "raw", "original.wav");
            await WriteSilentWaveFileAsync(raw, TimeSpan.FromSeconds(1));
            var bytes = await File.ReadAllBytesAsync(raw);
            await store.SaveAsync(manifest with
            {
                State = SessionState.Queued,
                EndedAtUtc = manifest.StartedAtUtc.AddSeconds(1),
                RawChunkPaths = [raw],
                ProcessingOverrides = new MeetingProcessingOverrides(null, null, SkipSpeakerLabeling: true,
                    ForceTranscription: true, ProtectExistingPublishedArtifacts: true),
            }, path);
            var processor = new SessionProcessor(store, builder, new WaveChunkMerger(), new FakeTranscriptionProvider(),
                new TrackingDiarizationProvider(), new TranscriptRenderer(), new FilePublishService());

            var published = await processor.ProcessAsync(path, new AppConfig
            {
                WorkDir = work, AudioOutputDir = audio, TranscriptOutputDir = transcripts,
                TranscriptionModelPath = Path.Combine(root, "models", "dummy.bin"),
            });
            var completed = await store.LoadAsync(path);
            Assert.Equal(SessionState.Published, completed.State);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(raw));
            Assert.Contains(raw, completed.RawChunkPaths);
            Assert.True(File.Exists(published.MarkdownPath));
            Assert.True(File.Exists(published.JsonPath));
            Assert.True(File.Exists(published.ReadyMarkerPath));
            await PublishedSessionWorkCleanupService.PrunePublishedSessionsAsync(store, work, audio);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(raw));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ProcessAsync_Marks_Source_Audio_Preparation_Failure_As_Failed()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var pathBuilder = new ArtifactPathBuilder();
            var workDir = Path.Combine(root, "work");
            var audioDir = Path.Combine(root, "audio");
            var transcriptDir = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(audioDir);
            Directory.CreateDirectory(transcriptDir);

            var manifestStore = new SessionManifestStore(pathBuilder);
            var manifest = await manifestStore.CreateAsync(
                workDir,
                MeetingPlatform.Teams,
                "Queued Session",
                Array.Empty<DetectionSignal>());
            var manifestPath = Path.Combine(workDir, manifest.SessionId, "manifest.json");
            await manifestStore.SaveAsync(manifest with { State = SessionState.Queued }, manifestPath);

            var processor = new SessionProcessor(
                manifestStore,
                pathBuilder,
                new WaveChunkMerger(),
                new FakeTranscriptionProvider(),
                new TrackingDiarizationProvider(),
                new TranscriptRenderer(),
                new FilePublishService());

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                processor.ProcessAsync(
                    manifestPath,
                    new AppConfig
                    {
                        WorkDir = workDir,
                        AudioOutputDir = audioDir,
                        TranscriptOutputDir = transcriptDir,
                        TranscriptionModelPath = Path.Combine(root, "models", "dummy.bin"),
                    }));
            var failedManifest = await manifestStore.LoadAsync(manifestPath);

            Assert.Contains("No raw audio chunks", exception.Message, StringComparison.Ordinal);
            Assert.Equal(SessionState.Failed, failedManifest.State);
            Assert.Equal(StageExecutionState.Failed, failedManifest.TranscriptionStatus.State);
            Assert.Equal(StageExecutionState.Skipped, failedManifest.DiarizationStatus.State);
            Assert.Equal(StageExecutionState.Skipped, failedManifest.PublishStatus.State);
            Assert.Contains("No raw audio chunks", failedManifest.ErrorSummary, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task ProcessAsync_Skips_Diarization_When_Manifest_Overrides_Disable_Speaker_Labeling()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var pathBuilder = new ArtifactPathBuilder();
            var workDir = Path.Combine(root, "work");
            var audioDir = Path.Combine(root, "audio");
            var transcriptDir = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(audioDir);
            Directory.CreateDirectory(transcriptDir);

            var manifestStore = new SessionManifestStore(pathBuilder);
            var manifest = await manifestStore.CreateAsync(
                workDir,
                MeetingPlatform.Teams,
                "Queued Session",
                Array.Empty<DetectionSignal>());
            var manifestPath = Path.Combine(workDir, manifest.SessionId, "manifest.json");
            var sourceAudioPath = Path.Combine(workDir, manifest.SessionId, "processing", "existing-audio.wav");
            await WriteSilentWaveFileAsync(sourceAudioPath, TimeSpan.FromSeconds(1));

            var updatedManifest = manifest with
            {
                State = SessionState.Queued,
                EndedAtUtc = manifest.StartedAtUtc.AddMinutes(1),
                MergedAudioPath = sourceAudioPath,
                ProcessingOverrides = new MeetingProcessingOverrides(null, null, true),
            };
            await manifestStore.SaveAsync(updatedManifest, manifestPath);

            var transcriptionProvider = new FakeTranscriptionProvider();
            var diarizationProvider = new TrackingDiarizationProvider();
            var processor = new SessionProcessor(
                manifestStore,
                pathBuilder,
                new WaveChunkMerger(),
                transcriptionProvider,
                diarizationProvider,
                new TranscriptRenderer(),
                new FilePublishService());

            var published = await processor.ProcessAsync(
                manifestPath,
                new AppConfig
                {
                    WorkDir = workDir,
                    AudioOutputDir = audioDir,
                    TranscriptOutputDir = transcriptDir,
                    TranscriptionModelPath = Path.Combine(root, "models", "dummy.bin"),
                });

            var finalManifest = await manifestStore.LoadAsync(manifestPath);

            Assert.Equal(0, diarizationProvider.CallCount);
            Assert.Equal(SessionState.Published, finalManifest.State);
            Assert.Equal(StageExecutionState.Skipped, finalManifest.DiarizationStatus.State);
            Assert.True(File.Exists(published.AudioPath));
            Assert.True(File.Exists(published.MarkdownPath));
            Assert.True(File.Exists(published.JsonPath));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task ProcessAsync_Clears_ForceSpeakerLabeling_After_Diarization_Attempt()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync();

        try
        {
            var manifest = await context.ManifestStore.LoadAsync(context.ManifestPath);
            await context.ManifestStore.SaveAsync(
                manifest with
                {
                    ProcessingOverrides = new MeetingProcessingOverrides(
                        TranscriptionModelPath: null,
                        TranscriptionModelFileName: null,
                        ForceSpeakerLabeling: true),
                },
                context.ManifestPath);
            var diarizationProvider = new TrackingDiarizationProvider();
            var processor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                new FakeTranscriptionProvider(),
                diarizationProvider,
                new TrackingSummaryProvider());

            await processor.ProcessAsync(
                context.ManifestPath,
                new AppConfig
                {
                    WorkDir = context.WorkDir,
                    AudioOutputDir = context.AudioDir,
                    TranscriptOutputDir = context.TranscriptDir,
                    TranscriptionModelPath = Path.Combine(context.Root, "models", "dummy.bin"),
                    ProcessingSpeedProfile = ProcessingSpeedProfile.TranscriptOnlyDrain,
                });

            var finalManifest = await context.ManifestStore.LoadAsync(context.ManifestPath);
            Assert.Equal(1, diarizationProvider.CallCount);
            Assert.False(finalManifest.ProcessingOverrides?.ForceSpeakerLabeling == true);
        }
        finally
        {
            DeleteDirectory(context.Root);
        }
    }

    [Fact]
    public async Task ProcessAsync_TranscriptOnlyDrain_Skips_Diarization_And_Summaries()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var pathBuilder = new ArtifactPathBuilder();
            var workDir = Path.Combine(root, "work");
            var audioDir = Path.Combine(root, "audio");
            var transcriptDir = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(audioDir);
            Directory.CreateDirectory(transcriptDir);

            var manifestStore = new SessionManifestStore(pathBuilder);
            var manifest = await manifestStore.CreateAsync(workDir, MeetingPlatform.Teams, "Queued Session", Array.Empty<DetectionSignal>());
            var manifestPath = Path.Combine(workDir, manifest.SessionId, "manifest.json");
            var sourceAudioPath = Path.Combine(workDir, manifest.SessionId, "processing", "existing-audio.wav");
            await WriteSilentWaveFileAsync(sourceAudioPath, TimeSpan.FromSeconds(1));
            await manifestStore.SaveAsync(
                manifest with
                {
                    State = SessionState.Queued,
                    EndedAtUtc = manifest.StartedAtUtc.AddMinutes(1),
                    MergedAudioPath = sourceAudioPath,
                },
                manifestPath);

            var diarizationProvider = new TrackingDiarizationProvider();
            var summaryProvider = new TrackingSummaryProvider();
            var processor = new SessionProcessor(
                manifestStore,
                pathBuilder,
                new WaveChunkMerger(),
                new FakeTranscriptionProvider(),
                diarizationProvider,
                new TranscriptRenderer(),
                new FilePublishService(),
                summaryProvider);

            await processor.ProcessAsync(
                manifestPath,
                new AppConfig
                {
                    WorkDir = workDir,
                    AudioOutputDir = audioDir,
                    TranscriptOutputDir = transcriptDir,
                    TranscriptionModelPath = Path.Combine(root, "models", "dummy.bin"),
                    BackgroundSpeakerLabelingMode = BackgroundSpeakerLabelingMode.Inline,
                    ProcessingSpeedProfile = ProcessingSpeedProfile.TranscriptOnlyDrain,
                    SummaryGenerationMode = MeetingSummaryGenerationMode.Enabled,
                });

            var finalManifest = await manifestStore.LoadAsync(manifestPath);

            Assert.Equal(0, diarizationProvider.CallCount);
            Assert.Equal(0, summaryProvider.CallCount);
            Assert.Equal(StageExecutionState.Skipped, finalManifest.DiarizationStatus.State);
            Assert.Equal(StageExecutionState.Skipped, finalManifest.SummarizationStatus.State);
            Assert.Contains("processing speed profile", finalManifest.DiarizationStatus.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("processing speed profile", finalManifest.SummarizationStatus.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ProcessAsync_Publishes_Transcript_When_Optional_Diarization_Times_Out()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var pathBuilder = new ArtifactPathBuilder();
            var workDir = Path.Combine(root, "work");
            var audioDir = Path.Combine(root, "audio");
            var transcriptDir = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(audioDir);
            Directory.CreateDirectory(transcriptDir);

            var manifestStore = new SessionManifestStore(pathBuilder);
            var manifest = await manifestStore.CreateAsync(workDir, MeetingPlatform.Teams, "Queued Session", Array.Empty<DetectionSignal>());
            var manifestPath = Path.Combine(workDir, manifest.SessionId, "manifest.json");
            var sourceAudioPath = Path.Combine(workDir, manifest.SessionId, "processing", "existing-audio.wav");
            await WriteSilentWaveFileAsync(sourceAudioPath, TimeSpan.FromSeconds(1));
            await manifestStore.SaveAsync(
                manifest with
                {
                    State = SessionState.Queued,
                    EndedAtUtc = manifest.StartedAtUtc.AddMinutes(1),
                    MergedAudioPath = sourceAudioPath,
                },
                manifestPath);

            var processor = new SessionProcessor(
                manifestStore,
                pathBuilder,
                new WaveChunkMerger(),
                new FakeTranscriptionProvider(),
                new CancelingDiarizationProvider(),
                new TranscriptRenderer(),
                new FilePublishService());

            var published = await processor.ProcessAsync(
                manifestPath,
                new AppConfig
                {
                    WorkDir = workDir,
                    AudioOutputDir = audioDir,
                    TranscriptOutputDir = transcriptDir,
                    TranscriptionModelPath = Path.Combine(root, "models", "dummy.bin"),
                    BackgroundSpeakerLabelingMode = BackgroundSpeakerLabelingMode.Inline,
                });

            var finalManifest = await manifestStore.LoadAsync(manifestPath);

            Assert.Equal(SessionState.Published, finalManifest.State);
            Assert.Equal(StageExecutionState.Skipped, finalManifest.DiarizationStatus.State);
            Assert.Contains("45-minute", finalManifest.DiarizationStatus.Message, StringComparison.Ordinal);
            Assert.True(File.Exists(published.JsonPath));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ProtectedRecoveryPublishesPriorStagedTranscriptWithoutDiscardingItsEdits()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync(skipSpeakerLabeling: true);
        try
        {
            var manifest = await context.ManifestStore.LoadAsync(context.ManifestPath);
            var stem = context.PathBuilder.BuildFileStem(manifest.Platform, manifest.StartedAtUtc, manifest.DetectedTitle);
            var processing = Path.Combine(context.SessionRoot, "processing");
            var stagedMd = Path.Combine(processing, stem + ".md");
            var stagedJson = Path.Combine(processing, stem + ".json");
            var segments = new[] { new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), null, null, "Edited words") };
            var document = System.Text.Json.Nodes.JsonNode.Parse(new TranscriptRenderer().RenderJson(manifest, segments))!.AsObject();
            document["userEditMarker"] = "keep my edit";
            await File.WriteAllTextAsync(stagedMd, "# Meeting\n\n## Transcript\n\nMy edited transcript text.");
            await File.WriteAllTextAsync(stagedJson, document.ToJsonString());
            var beforeMd = await File.ReadAllBytesAsync(stagedMd);
            var beforeJson = await File.ReadAllBytesAsync(stagedJson);
            var failed = manifest with { State = SessionState.Failed,
                TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "done") };
            await context.ManifestStore.SaveAsync(failed, context.ManifestPath);
            var catalog = new MeetingOutputCatalogService(context.PathBuilder);
            var priorMeeting = Assert.Single(catalog.ListMeetings(context.AudioDir, context.TranscriptDir, context.WorkDir), item => item.Stem == stem);
            Assert.True(priorMeeting.HasUsablePriorTranscript);
            Assert.True(await MeetingRecorder.App.Services.AutomaticTranscriptRecoveryGuard.HasUsablePriorTranscriptAsync(priorMeeting, failed, CancellationToken.None));
            manifest = manifest with { State = SessionState.Queued,
                ProcessingOverrides = new MeetingProcessingOverrides(null, null, SkipSpeakerLabeling: true, ForceTranscription: true,
                    ProtectExistingPublishedArtifacts: true, ReusePriorTranscriptForRecovery: true) };
            await context.ManifestStore.SaveAsync(manifest, context.ManifestPath);
            var provider = new TrackingTranscriptionProvider();
            var processor = new SessionProcessor(context.ManifestStore, context.PathBuilder, new WaveChunkMerger(), provider,
                new TrackingDiarizationProvider(), new TranscriptRenderer(), new FilePublishService());
            var published = await processor.ProcessAsync(context.ManifestPath, context.CreateConfig());
            Assert.Equal(0, provider.CallCount);
            Assert.Contains("My edited transcript text", await File.ReadAllTextAsync(published.MarkdownPath));
            Assert.Contains("original recording could not be verified", await File.ReadAllTextAsync(published.MarkdownPath));
            Assert.Contains("keep my edit", await File.ReadAllTextAsync(published.JsonPath));
            Assert.Equal(beforeMd, await File.ReadAllBytesAsync(stagedMd));
            Assert.Equal(beforeJson, await File.ReadAllBytesAsync(stagedJson));
        }
        finally { DeleteDirectory(context.Root); }
    }

    [Fact]
    public async Task ProtectedPublicationResumesVerifiedFilesAndPreservesUserChanges()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync(skipSpeakerLabeling: true);
        try
        {
            var original = await context.ManifestStore.LoadAsync(context.ManifestPath);
            var manifest = original with { State = SessionState.Failed,
                ProcessingOverrides = new MeetingProcessingOverrides(null, null, ProtectExistingPublishedArtifacts: true) };
            var stem = context.PathBuilder.BuildFileStem(manifest.Platform, manifest.StartedAtUtc, manifest.DetectedTitle);
            var stage = Path.Combine(context.SessionRoot, "processing", "test-publication");
            Directory.CreateDirectory(stage);
            var markdown = Path.Combine(stage, "staged.md");
            var json = Path.Combine(stage, "staged.json");
            await File.WriteAllTextAsync(markdown, "# preserved text");
            await File.WriteAllTextAsync(json, "{\"text\":\"preserved\"}");
            var result = await ProtectedPublicationTransaction.PublishAsync(manifest, context.ManifestPath, stem,
                manifest.MergedAudioPath!, markdown, json, context.CreateConfig(), new FilePublishService(), CancellationToken.None);
            File.Delete(result.JsonPath);
            File.Delete(result.ReadyMarkerPath);
            Assert.True(await ProtectedPublicationTransaction.CanResumeAsync(manifest, context.ManifestPath, stem, context.CreateConfig(), CancellationToken.None));
            await File.WriteAllTextAsync(result.MarkdownPath, "user edit");
            Assert.False(await ProtectedPublicationTransaction.CanResumeAsync(manifest, context.ManifestPath, stem, context.CreateConfig(), CancellationToken.None));
            await Assert.ThrowsAsync<IOException>(() => ProtectedPublicationTransaction.ResumeAsync(manifest, context.ManifestPath, stem, context.CreateConfig(), CancellationToken.None));
            Assert.Equal("user edit", await File.ReadAllTextAsync(result.MarkdownPath));
            await File.WriteAllTextAsync(result.MarkdownPath, "# preserved text");
            await context.ManifestStore.SaveAsync(manifest, context.ManifestPath);
            var provider = new TrackingTranscriptionProvider();
            var processor = new SessionProcessor(context.ManifestStore, context.PathBuilder, new WaveChunkMerger(), provider,
                new TrackingDiarizationProvider(), new TranscriptRenderer(), new FilePublishService());
            await processor.ProcessAsync(context.ManifestPath, context.CreateConfig());
            Assert.Equal(0, provider.CallCount);
            Assert.Equal(SessionState.Published, (await context.ManifestStore.LoadAsync(context.ManifestPath)).State);
            Assert.False(ProtectedPublicationTransaction.Exists(context.ManifestPath));
            Assert.Equal("{\"text\":\"preserved\"}", await File.ReadAllTextAsync(result.JsonPath));
            Assert.True(File.Exists(result.ReadyMarkerPath));
        }
        finally { DeleteDirectory(context.Root); }
    }

    [Fact]
    public async Task PartialRecoveryPublishesAvailablePortionsWithHonestTimingAndCanResumeAfterConflict()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync(skipSpeakerLabeling: true);
        try
        {
            var manifest = await context.ManifestStore.LoadAsync(context.ManifestPath);
            var first = Path.Combine(context.SessionRoot, "first.wav");
            var missing = Path.Combine(context.SessionRoot, "missing.wav");
            var last = Path.Combine(context.SessionRoot, "last.wav");
            await WriteSilentWaveFileAsync(first, TimeSpan.FromSeconds(1));
            await WriteSilentWaveFileAsync(last, TimeSpan.FromSeconds(1));
            var originalFirst = await File.ReadAllBytesAsync(first);
            var originalLast = await File.ReadAllBytesAsync(last);
            var paths = new[] { first, missing, last };
            manifest = manifest with { State = SessionState.Failed, EndedAtUtc = manifest.StartedAtUtc.AddSeconds(3),
                MergedAudioPath = null, RawChunkPaths = paths,
                TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Failed, DateTimeOffset.UtcNow, "missing audio"),
                LoopbackCaptureSegments = [new LoopbackCaptureSegment(manifest.StartedAtUtc, manifest.StartedAtUtc.AddSeconds(3), paths, "id", "device", "role")],
                ProcessingOverrides = new MeetingProcessingOverrides(null, null, ProtectExistingPublishedArtifacts: true, RecoverPartialAudio: true) };
            await context.ManifestStore.SaveAsync(manifest, context.ManifestPath);
            Directory.CreateDirectory(context.AudioDir);
            var stem = context.PathBuilder.BuildFileStem(manifest.Platform, manifest.StartedAtUtc, manifest.DetectedTitle);
            var catalog = new MeetingOutputCatalogService(context.PathBuilder);
            var before = Assert.Single(catalog.ListMeetings(context.AudioDir, context.TranscriptDir, context.WorkDir), item => item.Stem == stem);
            Assert.Equal(MeetingRecommendationAvailability.Partial, before.RecoverySource);
            Assert.True(before.RecoveryInputsWithinConfiguredFolders);
            var conflict = Path.Combine(context.AudioDir, stem + ".wav");
            await File.WriteAllTextAsync(conflict, "existing audio");
            var provider = new TrackingTranscriptionProvider();
            var processor = new SessionProcessor(context.ManifestStore, context.PathBuilder, new WaveChunkMerger(), provider,
                new TrackingDiarizationProvider(), new TranscriptRenderer(), new FilePublishService());

            await Assert.ThrowsAsync<IOException>(() => processor.ProcessAsync(context.ManifestPath, context.CreateConfig()));
            Assert.Equal("existing audio", await File.ReadAllTextAsync(conflict));
            Assert.Equal(2, provider.CallCount);
            var failedAttempt = await context.ManifestStore.LoadAsync(context.ManifestPath);
            Assert.False(await PartialAudioRecoveryProcessor.CanResumeAsync(failedAttempt, context.ManifestPath, stem, context.CreateConfig(), CancellationToken.None));
            File.Delete(conflict); // The test fixture removes its own simulated conflict.
            Assert.True(await PartialAudioRecoveryProcessor.CanResumeAsync(failedAttempt, context.ManifestPath, stem, context.CreateConfig(), CancellationToken.None));
            var output = await processor.ProcessAsync(context.ManifestPath, context.CreateConfig());
            Assert.Equal(2, provider.CallCount); // Resume the staged transaction without transcribing again.
            var final = await context.ManifestStore.LoadAsync(context.ManifestPath);
            Assert.NotNull(final.PartialAudioRecovery);
            Assert.Single(final.PartialAudioRecovery!.Gaps);
            Assert.Equal(2, final.PartialAudioRecovery.Parts.Count);
            Assert.Contains("incomplete", await File.ReadAllTextAsync(output.MarkdownPath), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("system audio 3 + 00:00:00", await File.ReadAllTextAsync(output.MarkdownPath));
            var read = MeetingTranscriptDocumentReader.Read(output.JsonPath, output.MarkdownPath);
            Assert.Equal(2, read.StructuredSegments.Count);
            Assert.True(read.StructuredSegments[1].RecoveryTimestampRelative);
            var meeting = Assert.Single(catalog.ListMeetings(context.AudioDir, context.TranscriptDir, context.WorkDir), item => item.Stem == stem);
            Assert.True(meeting.IsPartialRecovery);
            await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(context.ManifestStore, context.ManifestPath,
                final with { ProcessingOverrides = null }, context.AudioDir);
            Assert.Equal(originalFirst, await File.ReadAllBytesAsync(first));
            Assert.Equal(originalLast, await File.ReadAllBytesAsync(last));
        }
        finally { DeleteDirectory(context.Root); }
    }

    [Fact]
    public async Task RecoverySnapshotRejectsContradictoryIdentityAndInvalidTiming()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var audio = Path.Combine(root, "audio.wav");
            await WriteSilentWaveFileAsync(audio, TimeSpan.FromSeconds(1));
            var snapshot = Path.Combine(root, "snapshot.json");
            await File.WriteAllTextAsync(snapshot, """
                { "sessionId": "another-session", "segments": [{ "start": "00:00:00", "end": "00:00:01", "text": "Words" }] }
                """);
            Assert.Null(await SessionProcessor.TryLoadRecoverySnapshotAsync(snapshot, "expected", audio, CancellationToken.None));
            await File.WriteAllTextAsync(snapshot, """
                { "segments": [{ "start": "00:00:00", "end": "00:30:00", "text": "Words" }] }
                """);
            Assert.Null(await SessionProcessor.TryLoadRecoverySnapshotAsync(snapshot, "expected", audio, CancellationToken.None));
            await File.WriteAllTextAsync(snapshot, """
                { "sessionId": "expected", "sourceSha256": "WRONG", "segments": [{ "start": "00:00:00", "end": "00:00:01", "text": "Words" }] }
                """);
            Assert.Null(await SessionProcessor.TryLoadRecoverySnapshotAsync(snapshot, "expected", audio, CancellationToken.None));
        }
        finally { DeleteDirectory(root); }
    }

    [Fact]
    public async Task ProtectedRecoveryReusesLikelyLegacySnapshotAndLabelsItsUncertainty()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var pathBuilder = new ArtifactPathBuilder();
            var workDir = Path.Combine(root, "work");
            var audioDir = Path.Combine(root, "audio");
            var transcriptDir = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(workDir);
            var store = new SessionManifestStore(pathBuilder);
            var manifest = await store.CreateAsync(workDir, MeetingPlatform.Teams, "Recovery", Array.Empty<DetectionSignal>());
            var sessionRoot = Path.Combine(workDir, manifest.SessionId);
            var manifestPath = Path.Combine(sessionRoot, "manifest.json");
            var audio = Path.Combine(sessionRoot, "processing", "existing.wav");
            await WriteSilentWaveFileAsync(audio, TimeSpan.FromSeconds(1));
            var snapshot = SessionProcessor.GetPersistedTranscriptionSnapshotPath(Path.Combine(sessionRoot, "processing"));
            await File.WriteAllTextAsync(snapshot, """
                { "segments": [{ "start": "00:00:00", "end": "00:00:01", "text": "Earlier words" }], "language": "en" }
                """);
            await store.SaveAsync(manifest with { State = SessionState.Queued, MergedAudioPath = audio,
                ProcessingOverrides = new MeetingProcessingOverrides(null, null, SkipSpeakerLabeling: true,
                    ForceTranscription: true, ProtectExistingPublishedArtifacts: true, ReusePriorTranscriptForRecovery: true) }, manifestPath);
            var provider = new TrackingTranscriptionProvider();
            var processor = new SessionProcessor(store, pathBuilder, new WaveChunkMerger(), provider,
                new TrackingDiarizationProvider(), new TranscriptRenderer(), new FilePublishService());
            var output = await processor.ProcessAsync(manifestPath, new AppConfig { WorkDir = workDir,
                AudioOutputDir = audioDir, TranscriptOutputDir = transcriptDir, TranscriptionModelPath = Path.Combine(root, "dummy.bin") });
            Assert.Equal(0, provider.CallCount);
            Assert.Contains("Earlier words", await File.ReadAllTextAsync(output.MarkdownPath));
            Assert.Contains("original recording could not be verified", await File.ReadAllTextAsync(output.MarkdownPath));
            Assert.Contains("original recording could not be verified", await File.ReadAllTextAsync(output.JsonPath));
            Assert.NotNull((await store.LoadAsync(manifestPath)).TranscriptRecoveryNote);
            Assert.True(File.Exists(snapshot));
        }
        finally { DeleteDirectory(root); }
    }

    [Fact]
    public async Task ProcessAsync_Reuses_A_Persisted_Transcription_Snapshot_For_A_Repaired_Session()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var pathBuilder = new ArtifactPathBuilder();
            var workDir = Path.Combine(root, "work");
            var audioDir = Path.Combine(root, "audio");
            var transcriptDir = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(audioDir);
            Directory.CreateDirectory(transcriptDir);

            var manifestStore = new SessionManifestStore(pathBuilder);
            var manifest = await manifestStore.CreateAsync(
                workDir,
                MeetingPlatform.Teams,
                "Queued Session",
                Array.Empty<DetectionSignal>());
            var sessionRoot = Path.Combine(workDir, manifest.SessionId);
            var manifestPath = Path.Combine(sessionRoot, "manifest.json");
            var sourceAudioPath = Path.Combine(sessionRoot, "processing", "existing-audio.wav");
            await WriteSilentWaveFileAsync(sourceAudioPath, TimeSpan.FromSeconds(1));

            var updatedManifest = manifest with
            {
                State = SessionState.Queued,
                EndedAtUtc = manifest.StartedAtUtc.AddMinutes(1),
                MergedAudioPath = sourceAudioPath,
                TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "done"),
                ProcessingOverrides = new MeetingProcessingOverrides(null, null, true),
            };
            await manifestStore.SaveAsync(updatedManifest, manifestPath);

            var persistedTranscriptionPath = SessionProcessor.GetPersistedTranscriptionSnapshotPath(Path.Combine(sessionRoot, "processing"));
            await File.WriteAllTextAsync(
                persistedTranscriptionPath,
                """
                {
                  "segments": [
                    {
                      "start": "00:00:00",
                      "end": "00:00:01",
                      "speakerId": null,
                      "speakerLabel": null,
                      "text": "persisted text"
                    }
                  ],
                  "language": "en",
                  "message": "persisted"
                }
                """);
            var loadedSnapshot = await SessionProcessor.LoadPersistedTranscriptionSnapshotAsync(persistedTranscriptionPath);
            Assert.NotNull(loadedSnapshot);
            Assert.Single(loadedSnapshot.Segments);
            Assert.Equal("persisted text", loadedSnapshot.Segments[0].Text);

            var transcriptionProvider = new TrackingTranscriptionProvider();
            var diarizationProvider = new TrackingDiarizationProvider();
            var processor = new SessionProcessor(
                manifestStore,
                pathBuilder,
                new WaveChunkMerger(),
                transcriptionProvider,
                diarizationProvider,
                new TranscriptRenderer(),
                new FilePublishService());

            var published = await processor.ProcessAsync(
                manifestPath,
                new AppConfig
                {
                    WorkDir = workDir,
                    AudioOutputDir = audioDir,
                    TranscriptOutputDir = transcriptDir,
                    TranscriptionModelPath = Path.Combine(root, "models", "dummy.bin"),
                });

            Assert.Equal(0, transcriptionProvider.CallCount);
            Assert.Equal(0, diarizationProvider.CallCount);
            Assert.True(File.Exists(published.MarkdownPath));
            Assert.Contains("persisted text", await File.ReadAllTextAsync(published.MarkdownPath));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task ProcessAsync_Ignores_Persisted_Transcription_Snapshot_When_ForceTranscription_Is_Set()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var pathBuilder = new ArtifactPathBuilder();
            var workDir = Path.Combine(root, "work");
            var audioDir = Path.Combine(root, "audio");
            var transcriptDir = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(audioDir);
            Directory.CreateDirectory(transcriptDir);

            var manifestStore = new SessionManifestStore(pathBuilder);
            var manifest = await manifestStore.CreateAsync(
                workDir,
                MeetingPlatform.Teams,
                "Queued Session",
                Array.Empty<DetectionSignal>());
            var sessionRoot = Path.Combine(workDir, manifest.SessionId);
            var manifestPath = Path.Combine(sessionRoot, "manifest.json");
            var sourceAudioPath = Path.Combine(sessionRoot, "processing", "existing-audio.wav");
            await WriteSilentWaveFileAsync(sourceAudioPath, TimeSpan.FromSeconds(1));

            var updatedManifest = manifest with
            {
                State = SessionState.Queued,
                EndedAtUtc = manifest.StartedAtUtc.AddMinutes(1),
                MergedAudioPath = sourceAudioPath,
                ProcessingOverrides = new MeetingProcessingOverrides(
                    null,
                    null,
                    SkipSpeakerLabeling: true,
                    ForceTranscription: true),
            };
            await manifestStore.SaveAsync(updatedManifest, manifestPath);

            var persistedTranscriptionPath = SessionProcessor.GetPersistedTranscriptionSnapshotPath(Path.Combine(sessionRoot, "processing"));
            await File.WriteAllTextAsync(
                persistedTranscriptionPath,
                """
                {
                  "segments": [
                    {
                      "start": "00:00:00",
                      "end": "00:00:01",
                      "speakerId": null,
                      "speakerLabel": null,
                      "text": "stale persisted text"
                    }
                  ],
                  "language": "en",
                  "message": "persisted"
                }
                """);

            var transcriptionProvider = new TrackingTranscriptionProvider();
            var diarizationProvider = new TrackingDiarizationProvider();
            var processor = new SessionProcessor(
                manifestStore,
                pathBuilder,
                new WaveChunkMerger(),
                transcriptionProvider,
                diarizationProvider,
                new TranscriptRenderer(),
                new FilePublishService());

            var published = await processor.ProcessAsync(
                manifestPath,
                new AppConfig
                {
                    WorkDir = workDir,
                    AudioOutputDir = audioDir,
                    TranscriptOutputDir = transcriptDir,
                    TranscriptionModelPath = Path.Combine(root, "models", "dummy.bin"),
                });

            var finalManifest = await manifestStore.LoadAsync(manifestPath);
            var markdown = await File.ReadAllTextAsync(published.MarkdownPath);

            Assert.Equal(1, transcriptionProvider.CallCount);
            Assert.Equal(0, diarizationProvider.CallCount);
            Assert.False(finalManifest.ProcessingOverrides?.ForceTranscription == true);
            Assert.Contains("should not be used", markdown);
            Assert.DoesNotContain("stale persisted text", markdown);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task ProcessAsync_Retains_Recent_Raw_Capture_Files_After_Successful_Publish()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var pathBuilder = new ArtifactPathBuilder();
            var workDir = Path.Combine(root, "work");
            var audioDir = Path.Combine(root, "audio");
            var transcriptDir = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(audioDir);
            Directory.CreateDirectory(transcriptDir);

            var manifestStore = new SessionManifestStore(pathBuilder);
            var manifest = await manifestStore.CreateAsync(
                workDir,
                MeetingPlatform.Teams,
                "Queued Session",
                Array.Empty<DetectionSignal>());
            var sessionRoot = Path.Combine(workDir, manifest.SessionId);
            var manifestPath = Path.Combine(sessionRoot, "manifest.json");
            var rawDir = Path.Combine(sessionRoot, "raw");
            Directory.CreateDirectory(rawDir);
            var loopbackChunkPath = Path.Combine(rawDir, "loopback-chunk-0001.wav");
            var microphoneChunkPath = Path.Combine(rawDir, "microphone-chunk-0001.wav");
            await WriteSilentWaveFileAsync(loopbackChunkPath, TimeSpan.FromSeconds(1));
            await WriteSilentWaveFileAsync(microphoneChunkPath, TimeSpan.FromSeconds(1));
            var loopbackBeforePublish = await File.ReadAllBytesAsync(loopbackChunkPath);
            var microphoneBeforePublish = await File.ReadAllBytesAsync(microphoneChunkPath);

            var updatedManifest = manifest with
            {
                State = SessionState.Queued,
                EndedAtUtc = manifest.StartedAtUtc.AddMinutes(1),
                RawChunkPaths = [loopbackChunkPath],
                LoopbackCaptureSegments =
                [
                    new LoopbackCaptureSegment(
                        manifest.StartedAtUtc,
                        manifest.StartedAtUtc.AddMinutes(1),
                        [loopbackChunkPath],
                        "loopback-device",
                        "Loopback Device",
                        "Multimedia"),
                ],
                MicrophoneChunkPaths = [microphoneChunkPath],
                MicrophoneCaptureSegments =
                [
                    new MicrophoneCaptureSegment(
                        manifest.StartedAtUtc,
                        manifest.StartedAtUtc.AddMinutes(1),
                        [microphoneChunkPath]),
                ],
                ProcessingOverrides = new MeetingProcessingOverrides(null, null, true),
            };
            await manifestStore.SaveAsync(updatedManifest, manifestPath);

            var processor = new SessionProcessor(
                manifestStore,
                pathBuilder,
                new WaveChunkMerger(),
                new FakeTranscriptionProvider(),
                new TrackingDiarizationProvider(),
                new TranscriptRenderer(),
                new FilePublishService());

            var published = await processor.ProcessAsync(
                manifestPath,
                new AppConfig
                {
                    WorkDir = workDir,
                    AudioOutputDir = audioDir,
                    TranscriptOutputDir = transcriptDir,
                    TranscriptionModelPath = Path.Combine(root, "models", "dummy.bin"),
                });

            var finalManifest = await manifestStore.LoadAsync(manifestPath);

            Assert.Equal(SessionState.Published, finalManifest.State);
            Assert.Equal([loopbackChunkPath], finalManifest.RawChunkPaths);
            Assert.Single(finalManifest.LoopbackCaptureSegments);
            Assert.Equal([microphoneChunkPath], finalManifest.MicrophoneChunkPaths);
            Assert.Single(finalManifest.MicrophoneCaptureSegments);
            Assert.True(File.Exists(loopbackChunkPath));
            Assert.True(File.Exists(microphoneChunkPath));
            Assert.Equal(loopbackBeforePublish, await File.ReadAllBytesAsync(loopbackChunkPath));
            Assert.Equal(microphoneBeforePublish, await File.ReadAllBytesAsync(microphoneChunkPath));
            Assert.True(File.Exists(finalManifest.MergedAudioPath));
            Assert.StartsWith(Path.GetFullPath(sessionRoot) + Path.DirectorySeparatorChar,
                Path.GetFullPath(finalManifest.MergedAudioPath!), StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(published.AudioPath));
            Assert.True(File.Exists(published.MarkdownPath));
            Assert.True(File.Exists(published.JsonPath));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task ProcessAsync_Generates_Summary_After_Diarization_And_Publishes_Artifacts()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync();

        try
        {
            var summaryProvider = new TrackingSummaryProvider();
            var processor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                new FakeTranscriptionProvider(),
                new LabelingDiarizationProvider(),
                summaryProvider);

            var published = await processor.ProcessAsync(
                context.ManifestPath,
                context.CreateConfig() with
                {
                    SummaryGenerationMode = MeetingSummaryGenerationMode.Enabled,
                });

            var finalManifest = await context.ManifestStore.LoadAsync(context.ManifestPath);
            var snapshotPath = SessionProcessor.GetPersistedSummarySnapshotPath(Path.Combine(context.SessionRoot, "processing"));
            var markdown = await File.ReadAllTextAsync(published.MarkdownPath);
            var json = await File.ReadAllTextAsync(published.JsonPath);
            var document = JsonNode.Parse(json)?.AsObject()
                ?? throw new InvalidOperationException("Transcript JSON was not an object.");

            Assert.Equal(1, summaryProvider.CallCount);
            Assert.Equal(StageExecutionState.Succeeded, finalManifest.DiarizationStatus.State);
            Assert.Equal(StageExecutionState.Succeeded, finalManifest.SummarizationStatus.State);
            Assert.Equal("speaker_00", Assert.Single(summaryProvider.LastSegments).SpeakerId);
            Assert.True(File.Exists(snapshotPath));
            Assert.Contains("## Summary", markdown, StringComparison.Ordinal);
            Assert.Contains("The processed meeting has a generated summary.", markdown, StringComparison.Ordinal);
            Assert.Equal("The processed meeting has a generated summary.", document["summary"]?["overview"]?.GetValue<string>());
            Assert.False(string.IsNullOrWhiteSpace(finalManifest.Summary?.AttributionFingerprint));
            Assert.Equal(MeetingSummaryAttributionStateResolver.AttributionSchemaVersion, finalManifest.Summary?.AttributionSchemaVersion);
            Assert.True(File.Exists(published.ReadyMarkerPath));
        }
        finally
        {
            DeleteDirectory(context.Root);
        }
    }

    [Fact]
    public async Task ProcessAsync_Skips_Summary_When_Disabled_Without_Calling_Provider()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync(skipSpeakerLabeling: true);

        try
        {
            var summaryProvider = new TrackingSummaryProvider();
            var processor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                new FakeTranscriptionProvider(),
                new TrackingDiarizationProvider(),
                summaryProvider);

            var published = await processor.ProcessAsync(context.ManifestPath, context.CreateConfig());
            var finalManifest = await context.ManifestStore.LoadAsync(context.ManifestPath);

            Assert.Equal(0, summaryProvider.CallCount);
            Assert.Equal(SessionState.Published, finalManifest.State);
            Assert.Equal(StageExecutionState.Skipped, finalManifest.SummarizationStatus.State);
            Assert.Contains("disabled", finalManifest.SummarizationStatus.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(published.ReadyMarkerPath));
        }
        finally
        {
            DeleteDirectory(context.Root);
        }
    }

    [Fact]
    public async Task ProcessAsync_Marks_Summary_Failed_But_Still_Publishes_Ready_Marker()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync(skipSpeakerLabeling: true);

        try
        {
            var summaryProvider = new TrackingSummaryProvider
            {
                ResultFactory = request => new MeetingSummaryResult(
                    new ProcessingStageStatus(
                        "summarization",
                        StageExecutionState.Failed,
                        DateTimeOffset.UtcNow,
                        "ModelProxy returned HTTP 503 Failure."),
                    null),
            };
            var processor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                new FakeTranscriptionProvider(),
                new TrackingDiarizationProvider(),
                summaryProvider);

            var published = await processor.ProcessAsync(
                context.ManifestPath,
                context.CreateConfig() with
                {
                    SummaryGenerationMode = MeetingSummaryGenerationMode.Enabled,
                });
            var finalManifest = await context.ManifestStore.LoadAsync(context.ManifestPath);
            var markdown = await File.ReadAllTextAsync(published.MarkdownPath);

            Assert.Equal(SessionState.Published, finalManifest.State);
            Assert.Equal(StageExecutionState.Failed, finalManifest.SummarizationStatus.State);
            Assert.True(File.Exists(published.ReadyMarkerPath));
            Assert.DoesNotContain("## Summary", markdown, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectory(context.Root);
        }
    }

    [Fact]
    public async Task ProcessAsync_Reuses_Persisted_Summary_Snapshot_When_Fingerprint_Matches()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync(skipSpeakerLabeling: true);

        try
        {
            var segments = new[]
            {
                new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), null, null, "hello world"),
            };
            var fingerprint = MeetingSummaryTranscriptFingerprint.Compute(segments);
            var snapshotPath = SessionProcessor.GetPersistedSummarySnapshotPath(Path.Combine(context.SessionRoot, "processing"));
            await File.WriteAllTextAsync(
                snapshotPath,
                JsonSerializer.Serialize(
                    CreateSummary(fingerprint, "Loaded persisted summary."),
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
            var summaryProvider = new TrackingSummaryProvider();
            var processor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                new FakeTranscriptionProvider(),
                new TrackingDiarizationProvider(),
                summaryProvider);

            var published = await processor.ProcessAsync(
                context.ManifestPath,
                context.CreateConfig() with
                {
                    SummaryGenerationMode = MeetingSummaryGenerationMode.Enabled,
                });
            var finalManifest = await context.ManifestStore.LoadAsync(context.ManifestPath);
            var markdown = await File.ReadAllTextAsync(published.MarkdownPath);

            Assert.Equal(0, summaryProvider.CallCount);
            Assert.Equal(StageExecutionState.Succeeded, finalManifest.SummarizationStatus.State);
            Assert.Equal("Loaded persisted summary.", finalManifest.Summary?.Overview);
            Assert.False(string.IsNullOrWhiteSpace(finalManifest.Summary?.AttributionFingerprint));
            Assert.Equal(MeetingSummaryAttributionStateResolver.AttributionSchemaVersion, finalManifest.Summary?.AttributionSchemaVersion);
            Assert.Contains("Loaded persisted summary.", markdown, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectory(context.Root);
        }
    }

    [Fact]
    public async Task ProcessAsync_Summarizes_When_Diarization_Fails()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync();

        try
        {
            var summaryProvider = new TrackingSummaryProvider();
            var processor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                new FakeTranscriptionProvider(),
                new ThrowingDiarizationProvider(),
                summaryProvider);

            var published = await processor.ProcessAsync(
                context.ManifestPath,
                context.CreateConfig() with
                {
                    SummaryGenerationMode = MeetingSummaryGenerationMode.Enabled,
                });
            var finalManifest = await context.ManifestStore.LoadAsync(context.ManifestPath);

            Assert.Equal(StageExecutionState.Failed, finalManifest.DiarizationStatus.State);
            Assert.Equal(StageExecutionState.Succeeded, finalManifest.SummarizationStatus.State);
            Assert.Equal(1, summaryProvider.CallCount);
            Assert.True(File.Exists(published.ReadyMarkerPath));
        }
        finally
        {
            DeleteDirectory(context.Root);
        }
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

    [Fact]
    public async Task ProcessAsync_TranscriptStage_Publishes_Without_Invoking_Optional_Enrichment_Providers()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync();

        try
        {
            var transcriptionProvider = new TrackingTranscriptionProvider();
            var diarizationProvider = new TrackingDiarizationProvider();
            var summaryProvider = new TrackingSummaryProvider();
            var processor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                transcriptionProvider,
                diarizationProvider,
                summaryProvider);

            var published = await processor.ProcessAsync(
                context.ManifestPath,
                context.CreateConfig() with { SummaryGenerationMode = MeetingSummaryGenerationMode.Enabled },
                SessionProcessingStage.Transcript);
            var manifest = await context.ManifestStore.LoadAsync(context.ManifestPath);

            Assert.Equal(1, transcriptionProvider.CallCount);
            Assert.Equal(0, diarizationProvider.CallCount);
            Assert.Equal(0, summaryProvider.CallCount);
            Assert.Equal(StageExecutionState.Succeeded, manifest.TranscriptionStatus.State);
            Assert.Equal(StageExecutionState.Skipped, manifest.DiarizationStatus.State);
            Assert.Equal(StageExecutionState.Skipped, manifest.SummarizationStatus.State);
            Assert.True(File.Exists(published.ReadyMarkerPath));
        }
        finally
        {
            DeleteDirectory(context.Root);
        }
    }

    [Fact]
    public async Task ProcessAsync_DiarizationStage_Reuses_Published_Transcript_Without_Rerunning_Transcription_Or_Summary()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync();

        try
        {
            var transcriptionProvider = new TrackingTranscriptionProvider();
            var firstDiarizationProvider = new TrackingDiarizationProvider();
            var summaryProvider = new TrackingSummaryProvider();
            var initialProcessor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                transcriptionProvider,
                firstDiarizationProvider,
                summaryProvider);
            await initialProcessor.ProcessAsync(
                context.ManifestPath,
                context.CreateConfig() with { ProcessingSpeedProfile = ProcessingSpeedProfile.TranscriptOnlyDrain });

            var labelingProvider = new LabelingDiarizationProvider();
            var stagedProcessor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                transcriptionProvider,
                labelingProvider,
                summaryProvider);
            var published = await stagedProcessor.ProcessAsync(
                context.ManifestPath,
                context.CreateConfig(),
                SessionProcessingStage.Diarization);
            var manifest = await context.ManifestStore.LoadAsync(context.ManifestPath);

            Assert.Equal(1, transcriptionProvider.CallCount);
            Assert.Equal(0, firstDiarizationProvider.CallCount);
            Assert.Equal(1, labelingProvider.CallCount);
            Assert.Equal(0, summaryProvider.CallCount);
            Assert.Equal(StageExecutionState.Succeeded, manifest.DiarizationStatus.State);
            Assert.True(manifest.ProcessingMetadata?.HasSpeakerLabels);
            Assert.True(File.Exists(published.JsonPath));
        }
        finally
        {
            DeleteDirectory(context.Root);
        }
    }

    [Fact]
    public async Task PublishedSpeakerRecovery_IgnoresMissingRawChunksAndPreservesPublishedAudio()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync();
        try
        {
            var transcription = new TrackingTranscriptionProvider();
            var initial = CreateProcessor(context.ManifestStore, context.PathBuilder, transcription,
                new TrackingDiarizationProvider(), new TrackingSummaryProvider());
            var config = context.CreateConfig() with { ProcessingSpeedProfile = ProcessingSpeedProfile.TranscriptOnlyDrain };
            var published = await initial.ProcessAsync(context.ManifestPath, config);
            var manifest = await context.ManifestStore.LoadAsync(context.ManifestPath);
            var catalog = new MeetingOutputCatalogService(context.PathBuilder);
            var record = Assert.Single(catalog.ListMeetings(config.AudioOutputDir, config.TranscriptOutputDir, config.WorkDir));
            Assert.True(PublishedSpeakerLabelInputResolver.IsReady(record, manifest, config));
            var originalAudio = await File.ReadAllBytesAsync(published.AudioPath);
            var queued = MainWindowInteractionLogic.BuildQueuedPublishedSpeakerLabelManifest(
                manifest with { RawChunkPaths = [Path.Combine(context.Root, "missing-old-chunk.wav")] },
                DateTimeOffset.UtcNow, published.AudioPath);
            await context.ManifestStore.SaveAsync(queued, context.ManifestPath);
            var labels = new LabelingDiarizationProvider();
            var processor = CreateProcessor(context.ManifestStore, context.PathBuilder, transcription, labels, new TrackingSummaryProvider());

            await processor.ProcessAsync(context.ManifestPath, config, SessionProcessingStage.Diarization);

            Assert.Equal(1, transcription.CallCount);
            Assert.Equal(1, labels.CallCount);
            Assert.Equal(originalAudio, await File.ReadAllBytesAsync(published.AudioPath));
            Assert.Equal(StageExecutionState.Succeeded, (await context.ManifestStore.LoadAsync(context.ManifestPath)).DiarizationStatus.State);
            File.Delete(published.ReadyMarkerPath);
            Assert.False(PublishedSpeakerLabelInputResolver.IsReady(record, manifest, config));
        }
        finally
        {
            DeleteDirectory(context.Root);
        }
    }

    [Fact]
    public async Task ProcessAsync_SummaryStage_Reuses_Published_Transcript_Without_Rerunning_Transcription_Or_Diarization()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync();

        try
        {
            var transcriptionProvider = new TrackingTranscriptionProvider();
            var diarizationProvider = new TrackingDiarizationProvider();
            var summaryProvider = new TrackingSummaryProvider();
            var initialProcessor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                transcriptionProvider,
                diarizationProvider,
                summaryProvider);
            await initialProcessor.ProcessAsync(
                context.ManifestPath,
                context.CreateConfig() with { ProcessingSpeedProfile = ProcessingSpeedProfile.TranscriptOnlyDrain });

            var stagedProcessor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                transcriptionProvider,
                diarizationProvider,
                summaryProvider);
            var published = await stagedProcessor.ProcessAsync(
                context.ManifestPath,
                context.CreateConfig() with { SummaryGenerationMode = MeetingSummaryGenerationMode.Enabled },
                SessionProcessingStage.Summary);
            var manifest = await context.ManifestStore.LoadAsync(context.ManifestPath);

            Assert.Equal(1, transcriptionProvider.CallCount);
            Assert.Equal(0, diarizationProvider.CallCount);
            Assert.Equal(1, summaryProvider.CallCount);
            Assert.Equal(StageExecutionState.Succeeded, manifest.SummarizationStatus.State);
            Assert.NotNull(manifest.Summary);
            Assert.True(File.Exists(published.MarkdownPath));
        }
        finally
        {
            DeleteDirectory(context.Root);
        }
    }

    [Fact]
    public async Task ProcessAsync_SummaryStage_Leaves_Prior_Transcript_Readable_When_Summary_Is_Disabled()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync();

        try
        {
            var transcriptionProvider = new TrackingTranscriptionProvider();
            var diarizationProvider = new TrackingDiarizationProvider();
            var summaryProvider = new TrackingSummaryProvider();
            var processor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                transcriptionProvider,
                diarizationProvider,
                summaryProvider);
            var initial = await processor.ProcessAsync(
                context.ManifestPath,
                context.CreateConfig() with { ProcessingSpeedProfile = ProcessingSpeedProfile.TranscriptOnlyDrain });

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => processor.ProcessAsync(
                context.ManifestPath,
                context.CreateConfig(),
                SessionProcessingStage.Summary));
            var manifest = await context.ManifestStore.LoadAsync(context.ManifestPath);

            Assert.Contains("summary stage is blocked", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, summaryProvider.CallCount);
            Assert.Equal(StageExecutionState.Skipped, manifest.SummarizationStatus.State);
            Assert.True(File.Exists(initial.MarkdownPath));
            Assert.True(File.Exists(initial.JsonPath));
            Assert.True(File.Exists(initial.ReadyMarkerPath));
        }
        finally
        {
            DeleteDirectory(context.Root);
        }
    }

    [Fact]
    public async Task ProcessAsync_DiarizationStage_Marks_A_Previous_Summary_Stale_Without_Regenerating_It()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync(skipSpeakerLabeling: true);

        try
        {
            var transcriptionProvider = new TrackingTranscriptionProvider();
            var summaryProvider = new TrackingSummaryProvider();
            var initialProcessor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                transcriptionProvider,
                new TrackingDiarizationProvider(),
                summaryProvider);
            await initialProcessor.ProcessAsync(
                context.ManifestPath,
                context.CreateConfig() with { SummaryGenerationMode = MeetingSummaryGenerationMode.Enabled });
            var initialManifest = await context.ManifestStore.LoadAsync(context.ManifestPath);
            await context.ManifestStore.SaveAsync(
                initialManifest with
                {
                    ProcessingOverrides = new MeetingProcessingOverrides(null, null, SkipSpeakerLabeling: false),
                },
                context.ManifestPath);

            var stagedProcessor = CreateProcessor(
                context.ManifestStore,
                context.PathBuilder,
                transcriptionProvider,
                new LabelingDiarizationProvider(),
                summaryProvider);
            await stagedProcessor.ProcessAsync(
                context.ManifestPath,
                context.CreateConfig() with { SummaryGenerationMode = MeetingSummaryGenerationMode.Enabled },
                SessionProcessingStage.Diarization);
            var manifest = await context.ManifestStore.LoadAsync(context.ManifestPath);

            Assert.Equal(1, summaryProvider.CallCount);
            Assert.Equal(StageExecutionState.Succeeded, manifest.DiarizationStatus.State);
            Assert.Equal(StageExecutionState.NotStarted, manifest.SummarizationStatus.State);
            Assert.Null(manifest.Summary);
            Assert.Contains("refresh", manifest.SummarizationStatus.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteDirectory(context.Root);
        }
    }

    [Fact]
    public async Task ProcessAsync_Suggests_Names_After_Publication_Without_Automatic_Attribution()
    {
        var context = await CreateQueuedSessionWithExistingAudioAsync();
        try
        {
            var profileStore = new VoiceProfileStore(Path.Combine(context.Root, "speaker-profiles", "voice-profiles.json"));
            await profileStore.SaveAsync(new VoiceProfileStoreDocument(
                1,
                DateTimeOffset.UtcNow,
                [new VoiceProfile(
                    "voice_pranav", "Pranav Sharma", "embedding.onnx", 3, [1f, 0f, 0f], 2,
                    ["older-session"], null, VoiceProfileStatus.Active, [])]));
            var receiptStore = new SpeakerCorrectionReceiptStore(Path.Combine(context.Root, "speaker-corrections", "receipts.json"));
            var namingService = new SpeakerNameCorrectionService(
                new MeetingOutputCatalogService(context.PathBuilder),
                context.ManifestStore,
                new SpeakerNameLearningService(profileStore),
                new VoiceProfileMatcher(),
                profileStore,
                receiptStore);
            var processor = new SessionProcessor(
                context.ManifestStore,
                context.PathBuilder,
                new WaveChunkMerger(),
                new TrackingTranscriptionProvider(),
                new AutoNamingDiarizationProvider(),
                new TranscriptRenderer(),
                new FilePublishService(),
                speakerNameCorrectionService: namingService);

            var published = await processor.ProcessAsync(context.ManifestPath, context.CreateConfig());
            var manifest = await context.ManifestStore.LoadAsync(context.ManifestPath);
            var speaker = Assert.Single(manifest.ProcessingMetadata!.Speakers!);

            Assert.Equal(SessionState.Published, manifest.State);
            Assert.Equal("Speaker 1", speaker.DisplayName);
            Assert.Equal("Pranav Sharma", speaker.SuggestedDisplayName);
            Assert.Equal(SpeakerNameSource.SuggestedVoiceProfile, speaker.NameSource);
            Assert.Contains("**Speaker 1:**", await File.ReadAllTextAsync(published.MarkdownPath), StringComparison.Ordinal);
            Assert.DoesNotContain("**Pranav Sharma:**", await File.ReadAllTextAsync(published.MarkdownPath), StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(context.Root, "speaker-corrections", "receipts.json")));
        }
        finally
        {
            DeleteDirectory(context.Root);
        }
    }

    private static SessionProcessor CreateProcessor(
        SessionManifestStore manifestStore,
        ArtifactPathBuilder pathBuilder,
        ITranscriptionProvider transcriptionProvider,
        IDiarizationProvider diarizationProvider,
        IMeetingSummarizationProvider summarizationProvider)
    {
        return new SessionProcessor(
            manifestStore,
            pathBuilder,
            new WaveChunkMerger(),
            transcriptionProvider,
            diarizationProvider,
            new TranscriptRenderer(),
            new FilePublishService(),
            summarizationProvider);
    }

    private static async Task<ProcessorTestContext> CreateQueuedSessionWithExistingAudioAsync(
        bool skipSpeakerLabeling = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var pathBuilder = new ArtifactPathBuilder();
        var workDir = Path.Combine(root, "work");
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);

        var manifestStore = new SessionManifestStore(pathBuilder);
        var manifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            "Queued Session",
            Array.Empty<DetectionSignal>());
        var sessionRoot = Path.Combine(workDir, manifest.SessionId);
        var manifestPath = Path.Combine(sessionRoot, "manifest.json");
        var sourceAudioPath = Path.Combine(sessionRoot, "processing", "existing-audio.wav");
        await WriteSilentWaveFileAsync(sourceAudioPath, TimeSpan.FromSeconds(1));
        await manifestStore.SaveAsync(
            manifest with
            {
                State = SessionState.Queued,
                EndedAtUtc = manifest.StartedAtUtc.AddMinutes(1),
                MergedAudioPath = sourceAudioPath,
                ProcessingOverrides = new MeetingProcessingOverrides(null, null, skipSpeakerLabeling),
            },
            manifestPath);

        return new ProcessorTestContext(
            root,
            workDir,
            audioDir,
            transcriptDir,
            sessionRoot,
            manifestPath,
            manifestStore,
            pathBuilder);
    }

    private static MeetingSummary CreateSummary(string fingerprint, string overview)
    {
        return new MeetingSummary(
            overview,
            ["Launch remains on track."],
            ["Proceed with the pilot."],
            [new MeetingSummaryActionItem("Send pilot checklist.", "Pranav", "Friday")],
            ["Confirm legal review timing."],
            new MeetingSummaryProviderInfo(SummaryChatProviderKind.OpenAi, "OpenAI", "gpt-5-mini", false),
            DateTimeOffset.Parse("2026-05-22T14:30:00Z", null, System.Globalization.DateTimeStyles.RoundtripKind),
            fingerprint);
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class FakeTranscriptionProvider : ITranscriptionProvider
    {
        public Task<TranscriptionResult> TranscribeAsync(string audioPath, CancellationToken cancellationToken)
        {
            IReadOnlyList<TranscriptSegment> segments =
            [
                new(TimeSpan.Zero, TimeSpan.FromSeconds(1), null, null, "hello world"),
            ];

            return Task.FromResult(new TranscriptionResult(segments, "en", "ok"));
        }
    }

    private sealed class TrackingTranscriptionProvider : ITranscriptionProvider
    {
        public int CallCount { get; private set; }

        public Task<TranscriptionResult> TranscribeAsync(string audioPath, CancellationToken cancellationToken)
        {
            CallCount++;
            IReadOnlyList<TranscriptSegment> segments =
            [
                new(TimeSpan.Zero, TimeSpan.FromSeconds(1), null, null, "should not be used"),
            ];

            return Task.FromResult(new TranscriptionResult(segments, "en", "ok"));
        }
    }

    private sealed class TrackingDiarizationProvider : IDiarizationProvider
    {
        public int CallCount { get; private set; }

        public Task<DiarizationResult> ApplySpeakerLabelsAsync(
            string audioPath,
            IReadOnlyList<TranscriptSegment> transcriptSegments,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new DiarizationResult(transcriptSegments, false, "not expected"));
        }
    }

    private sealed class LabelingDiarizationProvider : IDiarizationProvider
    {
        public int CallCount { get; private set; }

        public Task<DiarizationResult> ApplySpeakerLabelsAsync(
            string audioPath,
            IReadOnlyList<TranscriptSegment> transcriptSegments,
            CancellationToken cancellationToken)
        {
            CallCount++;
            IReadOnlyList<TranscriptSegment> labeledSegments = transcriptSegments
                .Select(segment => segment with
                {
                    SpeakerId = "speaker_00",
                })
                .ToArray();
            return Task.FromResult(new DiarizationResult(
                labeledSegments,
                true,
                "speaker labels applied",
                [new SpeakerIdentity("speaker_00", "Pranav", false)],
                [new SpeakerTurn("speaker_00", TimeSpan.Zero, TimeSpan.FromSeconds(1))],
                null));
        }
    }

    private sealed class AutoNamingDiarizationProvider : IDiarizationProvider
    {
        public Task<DiarizationResult> ApplySpeakerLabelsAsync(
            string audioPath,
            IReadOnlyList<TranscriptSegment> transcriptSegments,
            CancellationToken cancellationToken) => Task.FromResult(new DiarizationResult(
                transcriptSegments.Select(segment => segment with { SpeakerId = "speaker_00" }).ToArray(),
                true,
                "speaker labels applied",
                [new SpeakerIdentity("speaker_00", "Speaker 1", false)],
                [new SpeakerTurn("speaker_00", TimeSpan.Zero, TimeSpan.FromSeconds(9))],
                null,
                [new SpeakerVoiceSample("speaker_00", "embedding.onnx", 3, [1f, 0f, 0f], TimeSpan.FromSeconds(9), DateTimeOffset.UtcNow)]));
    }

    private sealed class ThrowingDiarizationProvider : IDiarizationProvider
    {
        public Task<DiarizationResult> ApplySpeakerLabelsAsync(
            string audioPath,
            IReadOnlyList<TranscriptSegment> transcriptSegments,
            CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("diarization failed");
        }
    }

    private sealed class CancelingDiarizationProvider : IDiarizationProvider
    {
        public Task<DiarizationResult> ApplySpeakerLabelsAsync(
            string audioPath,
            IReadOnlyList<TranscriptSegment> transcriptSegments,
            CancellationToken cancellationToken)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private sealed class TrackingSummaryProvider : IMeetingSummarizationProvider
    {
        public int CallCount { get; private set; }

        public IReadOnlyList<TranscriptSegment> LastSegments { get; private set; } = Array.Empty<TranscriptSegment>();

        public Func<MeetingSummaryRequest, MeetingSummaryResult>? ResultFactory { get; init; }

        public Task<MeetingSummaryResult> SummarizeAsync(
            MeetingSummaryRequest request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastSegments = request.Segments;
            var result = ResultFactory?.Invoke(request) ?? new MeetingSummaryResult(
                new ProcessingStageStatus(
                    "summarization",
                    StageExecutionState.Succeeded,
                    DateTimeOffset.UtcNow,
                    "Summary generated."),
                CreateSummary(
                    MeetingSummaryTranscriptFingerprint.Compute(request.Segments),
                    "The processed meeting has a generated summary."));
            return Task.FromResult(result);
        }
    }

    private sealed record ProcessorTestContext(
        string Root,
        string WorkDir,
        string AudioDir,
        string TranscriptDir,
        string SessionRoot,
        string ManifestPath,
        SessionManifestStore ManifestStore,
        ArtifactPathBuilder PathBuilder)
    {
        public AppConfig CreateConfig()
        {
            return new AppConfig
            {
                WorkDir = WorkDir,
                AudioOutputDir = AudioDir,
                TranscriptOutputDir = TranscriptDir,
                TranscriptionModelPath = Path.Combine(Root, "models", "dummy.bin"),
            };
        }
    }
}
