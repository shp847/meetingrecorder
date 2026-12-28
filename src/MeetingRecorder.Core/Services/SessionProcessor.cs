using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Processing;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NAudio.Wave;

namespace MeetingRecorder.Core.Services;

public sealed class SessionProcessor
{
    private static readonly IReadOnlyList<SpeakerIdentity> EmptySpeakers = Array.Empty<SpeakerIdentity>();
    private static readonly IReadOnlyList<SpeakerTurn> EmptySpeakerTurns = Array.Empty<SpeakerTurn>();
    private static readonly JsonSerializerOptions TranscriptionSnapshotSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };
    private static readonly JsonSerializerOptions SummarySnapshotSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public SessionProcessor(
        SessionManifestStore manifestStore,
        ArtifactPathBuilder pathBuilder,
        WaveChunkMerger waveChunkMerger,
        ITranscriptionProvider transcriptionProvider,
        IDiarizationProvider diarizationProvider,
        TranscriptRenderer transcriptRenderer,
        FilePublishService publishService,
        IMeetingSummarizationProvider? summarizationProvider = null,
        SessionProcessingInputResolver? processingInputResolver = null,
        SpeakerNameCorrectionService? speakerNameCorrectionService = null)
    {
        ManifestStore = manifestStore;
        PathBuilder = pathBuilder;
        WaveChunkMerger = waveChunkMerger;
        TranscriptionProvider = transcriptionProvider;
        DiarizationProvider = diarizationProvider;
        TranscriptRenderer = transcriptRenderer;
        PublishService = publishService;
        SummarizationProvider = summarizationProvider ?? NoOpMeetingSummarizationProvider.Instance;
        ProcessingInputResolver = processingInputResolver ?? new SessionProcessingInputResolver();
        SpeakerNameCorrectionService = speakerNameCorrectionService;
    }

    public SessionManifestStore ManifestStore { get; }

    public ArtifactPathBuilder PathBuilder { get; }

    public WaveChunkMerger WaveChunkMerger { get; }

    public ITranscriptionProvider TranscriptionProvider { get; }

    public IDiarizationProvider DiarizationProvider { get; }

    public TranscriptRenderer TranscriptRenderer { get; }

    public FilePublishService PublishService { get; }

    public IMeetingSummarizationProvider SummarizationProvider { get; }

    public SessionProcessingInputResolver ProcessingInputResolver { get; }

    /// <summary>Optional post-publication local-only naming. It is absent from test and transcript-only processors.</summary>
    public SpeakerNameCorrectionService? SpeakerNameCorrectionService { get; }

    public Task<PublishedArtifactSet> ProcessAsync(
        string manifestPath,
        AppConfig config,
        CancellationToken cancellationToken = default)
    {
        return ProcessAsync(manifestPath, config, SessionProcessingStage.FullPass, cancellationToken);
    }

    public Task<PublishedArtifactSet> ProcessAsync(
        string manifestPath,
        AppConfig config,
        SessionProcessingStage stage,
        CancellationToken cancellationToken = default)
    {
        return stage switch
        {
            SessionProcessingStage.FullPass => ProcessInternalAsync(manifestPath, config, cancellationToken),
            // The existing full pass already has the tested preparation,
            // transcription, publication, cancellation, and recovery path.
            // Its temporary transcript-only policy ensures this explicit pass
            // does not invoke optional enrichment providers.
            SessionProcessingStage.Transcript => ProcessInternalAsync(
                manifestPath,
                config with
                {
                    ProcessingScheduleMigrationApplied = false,
                    ProcessingSpeedProfile = ProcessingSpeedProfile.TranscriptOnlyDrain,
                },
                cancellationToken),
            SessionProcessingStage.Diarization => ProcessDiarizationStageAsync(manifestPath, config, cancellationToken),
            SessionProcessingStage.Summary => ProcessSummaryStageAsync(manifestPath, config, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "Unknown processing stage."),
        };
    }

    internal static string GetPersistedTranscriptionSnapshotPath(string processingRoot)
    {
        return BuildTranscriptionSnapshotPath(processingRoot, string.Empty);
    }

    internal static string GetPersistedSummarySnapshotPath(string processingRoot)
    {
        return BuildSummarySnapshotPath(processingRoot);
    }

    internal static Task<TranscriptionResult?> LoadPersistedTranscriptionSnapshotAsync(
        string transcriptionSnapshotPath,
        CancellationToken cancellationToken = default)
    {
        return TryLoadPersistedTranscriptionAsync(transcriptionSnapshotPath, cancellationToken);
    }

    private async Task<PublishedArtifactSet> ProcessInternalAsync(
        string manifestPath,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        var manifest = await ManifestStore.LoadAsync(manifestPath, cancellationToken);
        var protectExistingPublishedArtifacts = manifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true ||
            manifest.ProcessingOverrides?.RequireNewPublishedArtifacts == true;
        var storageRecovery = manifest.AutomaticStorageRecoveryGeneration is not null;
        var autoRecoveryRequested = manifest.AutomaticModelRecoveryOwnershipVersion is not null || manifest.AutomaticModelRecoverySha256 is not null ||
            manifest.AutomaticModelRecoveryAudioSha256 is not null || manifest.AutomaticModelRecoveryPublishedAudioSha256 is not null ||
            manifest.AutomaticModelRecoveryAttemptId is not null;
        if (storageRecovery && (manifest.AutomaticStorageRecoveryGeneration == Guid.Empty ||
            manifest.ProcessingOverrides?.RequireNewPublishedArtifacts != true || autoRecoveryRequested ||
            manifest.ImportedSourceAudio is not null || manifest.PartialAudioRecovery is not null ||
            manifest.ProcessingOverrides?.RecoverPartialAudio == true))
            throw new IOException("Conflicting storage recovery work was held; the original meeting was kept.");
        var sessionRoot = Path.GetDirectoryName(manifestPath)
            ?? throw new InvalidOperationException("Manifest path must include a session directory.");
        if (storageRecovery && !StorageRecoveryManifestGuard.IsSafeToRewrite(manifestPath, sessionRoot, manifest, cancellationToken))
            throw new AutomaticRecoveryConflictException(manifest.AutomaticModelRecoveryAttemptId);
        var processingRoot = Path.Combine(sessionRoot, "processing");
        if (protectExistingPublishedArtifacts)
            processingRoot = Path.Combine(processingRoot, "automatic-recovery-" + Guid.NewGuid().ToString("N"));
        var title = string.IsNullOrWhiteSpace(manifest.DetectedTitle) ? manifest.SessionId : manifest.DetectedTitle;
        var stem = manifest.ImportedSourceAudio is null
            ? PathBuilder.BuildFileStem(manifest.Platform, manifest.StartedAtUtc, title)
            : PathBuilder.BuildImportedFileStem(manifest.Platform, manifest.StartedAtUtc, title, manifest.SessionId);
        if (protectExistingPublishedArtifacts && ProtectedPublicationTransaction.Exists(manifestPath))
        {
            if (storageRecovery)
                throw new IOException("A different publication is already in progress; existing meeting files were kept.");
            var recovered = await ProtectedPublicationTransaction.ResumeAsync(manifest, manifestPath, stem, config, cancellationToken);
            var note = await ProtectedPublicationTransaction.GetRecoveryNoteAsync(manifest, manifestPath, stem, config, cancellationToken);
            await ManifestStore.SaveAsync(manifest with { State = SessionState.Published, TranscriptRecoveryNote = note,
                ErrorSummary = null, ProcessingOverrides = manifest.ProcessingOverrides! with { ForceTranscription = false, ReusePriorTranscriptForRecovery = false },
                TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "Transcript recovered."),
                PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "Recovery published.") },
                manifestPath, CancellationToken.None);
            ProtectedPublicationTransaction.MarkCompleted(manifestPath);
            return recovered;
        }
        var splitCapture = !autoRecoveryRequested && manifest.ProcessingOverrides?.RecoverPartialAudio != true &&
            manifest.PartialAudioRecovery is null && (storageRecovery || BoundedCaptureAudioWriter.NeedsSplit(manifest));
        if (splitCapture || protectExistingPublishedArtifacts && manifest.ProcessingOverrides?.RecoverPartialAudio == true)
        {
            try
            {
                return await PartialAudioRecoveryProcessor.ProcessAsync(manifest, manifestPath, stem, config, ManifestStore,
                    TranscriptionProvider, TranscriptRenderer, PublishService, cancellationToken, splitCapture);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                var failed = manifest with { State = SessionState.Failed,
                    ErrorSummary = exception.Message,
                    TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Failed, DateTimeOffset.UtcNow, exception.Message) };
                if (storageRecovery)
                {
                    if (!StorageRecoveryManifestGuard.IsSafeToRewrite(manifestPath, sessionRoot, manifest, CancellationToken.None))
                        throw new AutomaticRecoveryConflictException(manifest.AutomaticModelRecoveryAttemptId);
                    var writer = await AutomaticRecoveryManifestWriter.CreateAsync(ManifestStore, manifestPath, manifest, CancellationToken.None);
                    await writer.SaveAsync(failed, CancellationToken.None);
                }
                else await ManifestStore.SaveAsync(failed, manifestPath, CancellationToken.None);
                throw;
            }
        }
        Directory.CreateDirectory(processingRoot);
        SessionProcessingInput input;
        string sourceAudioPath;
        ExternalAudioImportJob? activeImportJob = null;
        try
        {
            input = await ProcessingInputResolver.ResolveAsync(
                manifest,
                manifestPath,
                processingRoot,
                stem,
                WaveChunkMerger,
                cancellationToken,
                ManifestStore,
                config);
            sourceAudioPath = input.AudioPath;
            activeImportJob = await MarkImportedJobProcessingAsync(input, cancellationToken);
            if (input.Kind == SessionProcessingInputKind.ImportedAudio &&
                !string.Equals(manifest.ImportedSourceAudio?.OutputStem, stem, StringComparison.Ordinal))
            {
                manifest = manifest with
                {
                    ImportedSourceAudio = manifest.ImportedSourceAudio! with { OutputStem = stem },
                };
                await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or ImportedWorkRestageDeferredException or ImportedWorkRestageReviewException))
        {
            var now = DateTimeOffset.UtcNow;
            manifest = manifest with
            {
                State = SessionState.Failed,
                TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Failed, now, exception.Message),
                DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.Skipped, now, "Skipped because source audio processing failed."),
                SummarizationStatus = new ProcessingStageStatus("summarization", StageExecutionState.Skipped, now, "Skipped because source audio processing failed."),
                PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Skipped, now, "Skipped because source audio processing failed."),
                ErrorSummary = exception.Message,
            };
            await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
            throw;
        }

        if (protectExistingPublishedArtifacts && manifest.ProcessingOverrides?.ReusePriorTranscriptForRecovery == true)
        {
            var staged = await PriorStagedTranscript.FindAsync(sessionRoot, stem, manifest.SessionId, sourceAudioPath, cancellationToken);
            if (staged is not null)
                return await PublishPriorStagedTranscriptAsync(staged, manifest, manifestPath, processingRoot, stem,
                    sourceAudioPath, config, cancellationToken);
        }

        var transcriptionSnapshotPath = BuildTranscriptionSnapshotPath(processingRoot, stem);
        var forceTranscription = manifest.ProcessingOverrides?.ForceTranscription == true;
        var currentSnapshot = forceTranscription
            ? null
            : await TryLoadRecoverySnapshotAsync(transcriptionSnapshotPath, manifest.SessionId, sourceAudioPath, cancellationToken, sessionRoot);
        var persistedTranscription = currentSnapshot?.Result;
        var recoveredUnverifiedTranscript = false;
        if (currentSnapshot is not null) recoveredUnverifiedTranscript = !currentSnapshot.Value.SourceVerified;
        if (protectExistingPublishedArtifacts && manifest.ProcessingOverrides?.ReusePriorTranscriptForRecovery == true)
        {
            var previousSnapshot = BuildTranscriptionSnapshotPath(Path.Combine(sessionRoot, "processing"), stem);
            var recovered = await TryLoadRecoverySnapshotAsync(previousSnapshot, manifest.SessionId, sourceAudioPath, cancellationToken, sessionRoot);
            if (recovered is not null)
            {
                persistedTranscription = recovered.Value.Result;
                recoveredUnverifiedTranscript = !recovered.Value.SourceVerified;
            }
        }

        var initialTranscriptionStatus = persistedTranscription is null
            ? new ProcessingStageStatus("transcription", StageExecutionState.Queued, DateTimeOffset.UtcNow, null)
            : new ProcessingStageStatus(
                "transcription",
                StageExecutionState.Succeeded,
                DateTimeOffset.UtcNow,
                "Loaded persisted transcript snapshot from a prior attempt.");

        FilePublishService.AudioPublicationEvidence? audioEvidence = null;
        try
        {
            var outputAudio = Path.Combine(config.AudioOutputDir, stem + ".wav");
            Directory.CreateDirectory(config.AudioOutputDir);
            if (!protectExistingPublishedArtifacts && !File.Exists(outputAudio) &&
                MeetingRecoverySourceInspector.InputsWithinRoots([sourceAudioPath], [sessionRoot]) &&
                MeetingRecoverySourceInspector.HasNoReparseAncestors(sourceAudioPath, sessionRoot) &&
                MeetingRecoverySourceInspector.HasNoReparseAncestors(outputAudio, config.AudioOutputDir))
                audioEvidence = await PublishService.PublishNewAudioWithEvidenceAsync(sourceAudioPath, config.AudioOutputDir, stem, cancellationToken);
            else
                await PublishService.PublishAudioAsync(sourceAudioPath, config.AudioOutputDir, stem, cancellationToken, protectExistingPublishedArtifacts);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var now = DateTimeOffset.UtcNow;
            manifest = manifest with
            {
                State = SessionState.Failed,
                TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Failed, now, exception.Message),
                DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.Skipped, now, "Skipped because audio publication failed."),
                SummarizationStatus = new ProcessingStageStatus("summarization", StageExecutionState.Skipped, now, "Skipped because audio publication failed."),
                PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Failed, now, exception.Message),
                ErrorSummary = exception.Message,
            };
            await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
            await TryMarkImportedJobFailedAsync(input, activeImportJob, cancellationToken);
            throw;
        }

        manifest = manifest with
        {
            State = SessionState.Processing,
            PublishedAudioSourceSha256 = protectExistingPublishedArtifacts ? manifest.PublishedAudioSourceSha256 : audioEvidence?.SourceSha256,
            PublishedAudioSha256 = protectExistingPublishedArtifacts ? manifest.PublishedAudioSha256 : audioEvidence?.PublishedSha256,
            MergedAudioPath = MeetingRecoverySourceInspector.InputsWithinRoots([sourceAudioPath], [CloudRecoveryCopyCache.GetDefaultRoot()])
                ? manifest.MergedAudioPath : sourceAudioPath,
            ProcessingOverrides = persistedTranscription is not null && protectExistingPublishedArtifacts
                ? manifest.ProcessingOverrides! with { ForceTranscription = false, ReusePriorTranscriptForRecovery = false }
                : manifest.ProcessingOverrides,
            TranscriptRecoveryNote = (recoveredUnverifiedTranscript, input.IsRecoveredMerge) switch
            {
                (true, true) => "This transcript and merged audio were recovered from earlier work; their source and completeness could not be verified.",
                (true, false) => "This transcript was recovered from earlier work; its original recording could not be verified.",
                (false, true) => "This transcript uses recovered merged audio; its completeness could not be verified.",
                _ => null,
            },
            TranscriptionStatus = initialTranscriptionStatus,
            DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.NotStarted, DateTimeOffset.UtcNow, null),
            SummarizationStatus = new ProcessingStageStatus("summarization", StageExecutionState.NotStarted, DateTimeOffset.UtcNow, null),
            Summary = null,
            PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.NotStarted, DateTimeOffset.UtcNow, null),
        };
        await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);

        TranscriptionResult transcription;
        if (persistedTranscription is not null)
        {
            transcription = persistedTranscription;
        }
        else
        {
            manifest = manifest with
            {
                TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Running, DateTimeOffset.UtcNow, null),
            };
            await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);

            try
            {
                var sourceHash = await ComputeAudioHashAsync(sourceAudioPath, cancellationToken);
                transcription = await TranscriptionProvider.TranscribeAsync(sourceAudioPath, cancellationToken);
                if (!string.Equals(sourceHash, await ComputeAudioHashAsync(sourceAudioPath, cancellationToken), StringComparison.Ordinal))
                    throw new IOException("The source audio changed during transcription.");
                await SavePersistedTranscriptionSnapshotAsync(transcriptionSnapshotPath, transcription, cancellationToken,
                    manifest.SessionId, sourceHash);
                manifest = manifest with
                {
                    ProcessingOverrides = ClearForceTranscriptionOverride(manifest.ProcessingOverrides),
                    TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, transcription.Message),
                };
            }
            catch (Exception exception)
            {
                manifest = manifest with
                {
                    State = SessionState.Failed,
                    TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Failed, DateTimeOffset.UtcNow, exception.Message),
                    SummarizationStatus = new ProcessingStageStatus("summarization", StageExecutionState.Skipped, DateTimeOffset.UtcNow, "Skipped because transcription failed."),
                    PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Skipped, DateTimeOffset.UtcNow, "Merged audio was published, but transcript artifacts were not generated."),
                    ErrorSummary = exception.Message,
                };
                await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
                await TryMarkImportedJobFailedAsync(input, activeImportJob, cancellationToken);
                throw;
            }

            await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
        }

        IReadOnlyList<TranscriptSegment> transcriptSegments = transcription.Segments;
        IReadOnlyList<SpeakerIdentity> speakers = EmptySpeakers;
        IReadOnlyList<SpeakerTurn> speakerTurns = EmptySpeakerTurns;
        IReadOnlyList<SpeakerVoiceSample> speakerVoiceSamples = Array.Empty<SpeakerVoiceSample>();
        DiarizationMetadata? diarizationMetadata = null;
        var forceSpeakerLabeling = manifest.ProcessingOverrides?.ForceSpeakerLabeling == true;
        if (manifest.ProcessingOverrides?.SkipSpeakerLabeling == true ||
            (BackgroundProcessingPolicy.IsTranscriptOnlyDrainActive(config) && !forceSpeakerLabeling))
        {
            var skipMessage = manifest.ProcessingOverrides?.SkipSpeakerLabeling == true
                ? "Speaker labeling skipped by processing override."
                : "Speaker labeling skipped by processing speed profile.";
            manifest = manifest with
            {
                DiarizationStatus = new ProcessingStageStatus(
                    "diarization",
                    StageExecutionState.Skipped,
                    DateTimeOffset.UtcNow,
                    skipMessage),
            };
            await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
        }
        else
        {
            DiarizationProgress? latestDiarizationProgress = null;
            var progressSource = DiarizationProvider as IDiarizationProgressSource;
            void OnDiarizationProgress(DiarizationProgress progress) => latestDiarizationProgress = progress;
            if (progressSource is not null)
            {
                progressSource.ProgressChanged += OnDiarizationProgress;
            }

            using var diarizationHeartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task? diarizationHeartbeatTask = null;
            try
            {
                manifest = manifest with
                {
                    DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.Running, DateTimeOffset.UtcNow, null),
                };
                await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);

                diarizationHeartbeatTask = PersistDiarizationHeartbeatAsync(
                    manifestPath,
                    () => latestDiarizationProgress,
                    diarizationHeartbeatCts.Token);

                using var diarizationTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                diarizationTimeoutCts.CancelAfter(BackgroundProcessingPolicy.DiarizationTimeout);
                var diarization = await DiarizationProvider.ApplySpeakerLabelsAsync(
                    sourceAudioPath,
                    transcription.Segments,
                    diarizationTimeoutCts.Token);
                transcriptSegments = diarization.Segments;
                speakers = diarization.Speakers ?? EmptySpeakers;
                speakerTurns = diarization.SpeakerTurns ?? EmptySpeakerTurns;
                speakerVoiceSamples = diarization.SpeakerVoiceSamples ?? Array.Empty<SpeakerVoiceSample>();
                diarizationMetadata = diarization.Metadata;
                manifest = manifest with
                {
                    DiarizationStatus = new ProcessingStageStatus(
                        "diarization",
                        diarization.AppliedSpeakerLabels ? StageExecutionState.Succeeded : StageExecutionState.Skipped,
                        DateTimeOffset.UtcNow,
                        diarization.Message),
                };
            }
            catch (WavInputManualReviewException exception)
            {
                manifest = manifest with
                {
                    DiarizationStatus = new ProcessingStageStatus(
                        "diarization",
                        StageExecutionState.Skipped,
                        DateTimeOffset.UtcNow,
                        $"Speaker labeling needs manual review: {exception.Message}"),
                };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                manifest = manifest with
                {
                    DiarizationStatus = new ProcessingStageStatus(
                        "diarization",
                        StageExecutionState.Skipped,
                        DateTimeOffset.UtcNow,
                        $"Speaker labeling skipped after the {BackgroundProcessingPolicy.DiarizationTimeout.TotalMinutes:0}-minute optional processing limit."),
                };
            }
            catch (Exception exception)
            {
                manifest = manifest with
                {
                    DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.Failed, DateTimeOffset.UtcNow, exception.Message),
                };
            }
            finally
            {
                diarizationHeartbeatCts.Cancel();
                if (diarizationHeartbeatTask is not null)
                {
                    try
                    {
                        await diarizationHeartbeatTask;
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected when the diarization stage reaches a final state.
                    }
                }

                if (progressSource is not null)
                {
                    progressSource.ProgressChanged -= OnDiarizationProgress;
                }
            }
        }

        manifest = manifest with
        {
            ProcessingOverrides = ClearForceSpeakerLabelingOverride(manifest.ProcessingOverrides),
        };
        await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);

        manifest = manifest with
        {
            ProcessingMetadata = new MeetingProcessingMetadata(
                Path.GetFileName(config.TranscriptionModelPath),
                transcriptSegments.Any(segment =>
                    !string.IsNullOrWhiteSpace(segment.SpeakerId) ||
                    !string.IsNullOrWhiteSpace(segment.SpeakerLabel)),
                speakers,
                speakerTurns,
                diarizationMetadata,
                speakerVoiceSamples),
        };
        await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);

        manifest = await ApplySummarizationAsync(
            manifest,
            manifestPath,
            processingRoot,
            transcriptSegments,
            config,
            cancellationToken);

        var markdownPath = Path.Combine(processingRoot, $"{stem}.md");
        var jsonPath = Path.Combine(processingRoot, $"{stem}.json");
        try
        {
            await File.WriteAllTextAsync(markdownPath, TranscriptRenderer.RenderMarkdown(manifest, transcriptSegments), Encoding.UTF8, cancellationToken);
            await File.WriteAllTextAsync(jsonPath, TranscriptRenderer.RenderJson(manifest, transcriptSegments), Encoding.UTF8, cancellationToken);

            manifest = manifest with
            {
                PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Running, DateTimeOffset.UtcNow, null),
            };
            await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);

            var published = protectExistingPublishedArtifacts
                ? await ProtectedPublicationTransaction.PublishAsync(manifest, manifestPath, stem, sourceAudioPath, markdownPath,
                    jsonPath, config, PublishService, cancellationToken)
                : await PublishService.PublishAsync(
                sourceAudioPath,
                markdownPath,
                jsonPath,
                config.AudioOutputDir,
                config.TranscriptOutputDir,
                stem,
                cancellationToken,
                protectExistingPublishedArtifacts);

            manifest = manifest with
            {
                State = SessionState.Published,
                PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "Artifacts published."),
            };
            await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
            if (protectExistingPublishedArtifacts) ProtectedPublicationTransaction.MarkCompleted(manifestPath);
            manifest = await ApplyPostPublicationSpeakerNamesAsync(
                manifestPath,
                manifest,
                published,
                stem,
                config,
                cancellationToken);
            await TryMarkImportedJobPublishedAsync(input, activeImportJob, cancellationToken);
            var healMode = config.OngoingMeetingHealRolloutMode;
            if (healMode == OngoingMeetingHealRolloutMode.Live ||
                (healMode == OngoingMeetingHealRolloutMode.Off && config.OngoingMeetingAutoHealEnabled))
            {
                try
                {
                    await OngoingMeetingHealPass.RunOnceAsync(
                        ManifestStore,
                        PathBuilder,
                        config.WorkDir,
                        config.AudioOutputDir,
                        config.TranscriptOutputDir,
                        DateTimeOffset.UtcNow,
                        reviewOnly: false,
                        cancellationToken: cancellationToken);
                }
                catch (IOException)
                {
                    // Publishing has already succeeded; a transient healer issue
                    // must leave both published meetings available for review.
                }
            }
            else if (healMode == OngoingMeetingHealRolloutMode.ReviewOnly)
            {
                await OngoingMeetingHealPass.RunOnceAsync(
                    ManifestStore,
                    PathBuilder,
                    config.WorkDir,
                    config.AudioOutputDir,
                    config.TranscriptOutputDir,
                    DateTimeOffset.UtcNow,
                    reviewOnly: true,
                    cancellationToken: cancellationToken);
            }
            if (!protectExistingPublishedArtifacts)
                await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(
                    ManifestStore,
                    manifestPath,
                    manifest,
                    config.AudioOutputDir,
                    cancellationToken);

            return published;
        }
        catch (Exception exception)
        {
            manifest = manifest with
            {
                State = SessionState.Failed,
                PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Failed, DateTimeOffset.UtcNow, exception.Message),
                ErrorSummary = exception.Message,
            };
            await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
            await TryMarkImportedJobFailedAsync(input, activeImportJob, cancellationToken);
            throw;
        }
    }

    private async Task<PublishedArtifactSet> ProcessDiarizationStageAsync(
        string manifestPath,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        var context = await LoadEnrichmentStageContextAsync(
            manifestPath,
            config,
            SessionProcessingStage.Diarization,
            cancellationToken);
        var manifest = context.Manifest;
        if (manifest.ProcessingOverrides?.SkipSpeakerLabeling == true &&
            manifest.ProcessingOverrides.ForceSpeakerLabeling != true)
        {
            await ThrowStageBlockedAsync(
                manifestPath,
                manifest,
                SessionProcessingStage.Diarization,
                "Speaker labeling was intentionally deferred for this meeting.",
                cancellationToken);
        }

        manifest = manifest with
        {
            State = SessionState.Processing,
            DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.Queued, DateTimeOffset.UtcNow, null),
        };
        await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);

        IReadOnlyList<TranscriptSegment> transcriptSegments = context.TranscriptSegments;
        IReadOnlyList<SpeakerIdentity> speakers = EmptySpeakers;
        IReadOnlyList<SpeakerTurn> speakerTurns = EmptySpeakerTurns;
        IReadOnlyList<SpeakerVoiceSample> speakerVoiceSamples = Array.Empty<SpeakerVoiceSample>();
        DiarizationMetadata? diarizationMetadata = null;
        DiarizationProgress? latestDiarizationProgress = null;
        var progressSource = DiarizationProvider as IDiarizationProgressSource;
        void OnDiarizationProgress(DiarizationProgress progress) => latestDiarizationProgress = progress;
        if (progressSource is not null)
        {
            progressSource.ProgressChanged += OnDiarizationProgress;
        }

        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? heartbeatTask = null;
        try
        {
            manifest = manifest with
            {
                DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.Running, DateTimeOffset.UtcNow, null),
            };
            await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
            heartbeatTask = PersistDiarizationHeartbeatAsync(
                manifestPath,
                () => latestDiarizationProgress,
                heartbeatCts.Token);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(BackgroundProcessingPolicy.DiarizationTimeout);
            var diarization = await DiarizationProvider.ApplySpeakerLabelsAsync(
                context.AudioPath,
                context.TranscriptSegments,
                timeoutCts.Token);
            transcriptSegments = diarization.Segments;
            speakers = diarization.Speakers ?? EmptySpeakers;
            speakerTurns = diarization.SpeakerTurns ?? EmptySpeakerTurns;
            speakerVoiceSamples = diarization.SpeakerVoiceSamples ?? Array.Empty<SpeakerVoiceSample>();
            diarizationMetadata = diarization.Metadata;
            manifest = manifest with
            {
                DiarizationStatus = new ProcessingStageStatus(
                    "diarization",
                    diarization.AppliedSpeakerLabels ? StageExecutionState.Succeeded : StageExecutionState.Skipped,
                    DateTimeOffset.UtcNow,
                    diarization.Message),
            };
        }
        catch (WavInputManualReviewException exception)
        {
            manifest = manifest with
            {
                DiarizationStatus = new ProcessingStageStatus(
                    "diarization",
                    StageExecutionState.Skipped,
                    DateTimeOffset.UtcNow,
                    $"Speaker labeling needs manual review: {exception.Message}"),
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            manifest = manifest with
            {
                DiarizationStatus = new ProcessingStageStatus(
                    "diarization",
                    StageExecutionState.Skipped,
                    DateTimeOffset.UtcNow,
                    $"Speaker labeling skipped after the {BackgroundProcessingPolicy.DiarizationTimeout.TotalMinutes:0}-minute optional processing limit."),
            };
        }
        catch (Exception exception)
        {
            manifest = manifest with
            {
                DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.Failed, DateTimeOffset.UtcNow, exception.Message),
            };
        }
        finally
        {
            heartbeatCts.Cancel();
            if (heartbeatTask is not null)
            {
                try
                {
                    await heartbeatTask;
                }
                catch (OperationCanceledException)
                {
                    // Expected after terminal diarization state.
                }
            }

            if (progressSource is not null)
            {
                progressSource.ProgressChanged -= OnDiarizationProgress;
            }
        }

        manifest = manifest with
        {
            ProcessingOverrides = ClearForceSpeakerLabelingOverride(manifest.ProcessingOverrides),
            ProcessingMetadata = new MeetingProcessingMetadata(
                Path.GetFileName(config.TranscriptionModelPath),
                transcriptSegments.Any(segment =>
                    !string.IsNullOrWhiteSpace(segment.SpeakerId) ||
                    !string.IsNullOrWhiteSpace(segment.SpeakerLabel)),
                speakers,
                speakerTurns,
                diarizationMetadata,
                speakerVoiceSamples),
            // A speaker-attribution change makes any prior summary stale. Do
            // not claim it is current or regenerate it without a distinct,
            // consent-checked summary request.
            SummarizationStatus = manifest.Summary is null
                ? manifest.SummarizationStatus
                : new ProcessingStageStatus("summarization", StageExecutionState.NotStarted, DateTimeOffset.UtcNow, "Summary needs refresh after speaker-label changes."),
            Summary = null,
        };
        await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);

        return await PublishEnrichmentArtifactsAsync(
            manifestPath,
            manifest,
            context,
            transcriptSegments,
            config,
            cancellationToken);
    }

    private async Task<PublishedArtifactSet> ProcessSummaryStageAsync(
        string manifestPath,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        var context = await LoadEnrichmentStageContextAsync(
            manifestPath,
            config,
            SessionProcessingStage.Summary,
            cancellationToken);
        if (config.SummaryGenerationMode != MeetingSummaryGenerationMode.Enabled)
        {
            await ThrowStageBlockedAsync(
                manifestPath,
                context.Manifest,
                SessionProcessingStage.Summary,
                "Summary generation is disabled in the current settings.",
                cancellationToken);
        }

        var manifest = context.Manifest with { State = SessionState.Processing };
        await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
        manifest = await ApplySummarizationAsync(
            manifest,
            manifestPath,
            context.ProcessingRoot,
            context.TranscriptSegments,
            config,
            cancellationToken);

        return await PublishEnrichmentArtifactsAsync(
            manifestPath,
            manifest,
            context,
            context.TranscriptSegments,
            config,
            cancellationToken);
    }

    private async Task<EnrichmentStageContext> LoadEnrichmentStageContextAsync(
        string manifestPath,
        AppConfig config,
        SessionProcessingStage stage,
        CancellationToken cancellationToken)
    {
        var manifest = await ManifestStore.LoadAsync(manifestPath, cancellationToken);
        if (manifest.TranscriptionStatus.State != StageExecutionState.Succeeded ||
            manifest.PublishStatus.State != StageExecutionState.Succeeded)
        {
            await ThrowStageBlockedAsync(
                manifestPath,
                manifest,
                stage,
                "A current published transcript is required before this stage can run.",
                cancellationToken);
        }

        var sessionRoot = Path.GetDirectoryName(manifestPath)
            ?? throw new InvalidOperationException("Manifest path must include a session directory.");
        if (manifest.ImportedSourceAudio is not null && ImportedWorkRetentionReceipt.Exists(sessionRoot))
        {
            var jobPath = Path.Combine(sessionRoot, "import-job.json");
            ExternalAudioImportJobLoadResult? loaded = null;
            try { loaded = await new ExternalAudioImportJobStore(jobPath).LoadAsync(cancellationToken); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { throw new ImportedWorkRestageDeferredException(); }
            catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException) { }
            var job = loaded?.Job;
            if (job is null || !loaded!.Schema.CanRead || string.IsNullOrWhiteSpace(manifest.MergedAudioPath))
                await ThrowStageBlockedAsync(manifestPath, manifest, stage,
                    "The retained import needs review before this stage can run.", cancellationToken);
            var restored = await ImportedWorkRestager.TryRestoreAsync(ManifestStore, manifest, job!, manifestPath,
                manifest.MergedAudioPath!, config, cancellationToken);
            if (restored.Outcome == ImportedWorkRestager.Outcome.Deferred)
                throw new ImportedWorkRestageDeferredException();
            if (restored.Outcome != ImportedWorkRestager.Outcome.Ready)
                throw new ImportedWorkRestageReviewException();
        }

        if (string.IsNullOrWhiteSpace(manifest.MergedAudioPath) || !File.Exists(manifest.MergedAudioPath))
        {
            await ThrowStageBlockedAsync(
                manifestPath,
                manifest,
                stage,
                "The retained meeting audio is unavailable for this stage.",
                cancellationToken);
        }
        var audioPath = manifest.MergedAudioPath!;

        var processingRoot = Path.Combine(sessionRoot, "processing");
        Directory.CreateDirectory(processingRoot);
        var stem = BuildOutputStem(manifest);
        var markdownPath = Path.Combine(config.TranscriptOutputDir, $"{stem}.md");
        var jsonPath = Path.Combine(ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir), $"{stem}.json");
        if (!MeetingTranscriptDocumentReader.TryReadStructuredSegments(jsonPath, markdownPath, out var segments) ||
            segments.Count == 0)
        {
            await ThrowStageBlockedAsync(
                manifestPath,
                manifest,
                stage,
                "The current structured transcript artifact is unavailable for this stage.",
                cancellationToken);
        }
        var inputFingerprint = StageArtifactFingerprint.Capture(audioPath, markdownPath, jsonPath);

        return new EnrichmentStageContext(
            manifest,
            processingRoot,
            stem,
            audioPath,
            segments,
            inputFingerprint);
    }

    private async Task<PublishedArtifactSet> PublishEnrichmentArtifactsAsync(
        string manifestPath,
        MeetingSessionManifest manifest,
        EnrichmentStageContext context,
        IReadOnlyList<TranscriptSegment> segments,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        var markdownPath = Path.Combine(context.ProcessingRoot, $"{context.Stem}.enrichment.md");
        var jsonPath = Path.Combine(context.ProcessingRoot, $"{context.Stem}.enrichment.json");
        try
        {
            if (!context.InputFingerprint.IsCurrent())
            {
                throw new InvalidOperationException(
                    "The published artifact changed before enrichment could be committed. Refresh the stage request before retrying.");
            }

            await File.WriteAllTextAsync(markdownPath, TranscriptRenderer.RenderMarkdown(manifest, segments), Encoding.UTF8, cancellationToken);
            await File.WriteAllTextAsync(jsonPath, TranscriptRenderer.RenderJson(manifest, segments), Encoding.UTF8, cancellationToken);
            manifest = manifest with
            {
                PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Running, DateTimeOffset.UtcNow, "Publishing enrichment artifacts."),
            };
            await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
            var published = await PublishService.PublishEnrichmentAsync(
                markdownPath,
                jsonPath,
                config.AudioOutputDir,
                config.TranscriptOutputDir,
                context.Stem,
                cancellationToken);
            manifest = manifest with
            {
                State = SessionState.Published,
                PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "Enrichment artifacts published."),
            };
            await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
            await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(
                ManifestStore,
                manifestPath,
                manifest,
                config.AudioOutputDir,
                cancellationToken);
            return published;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The already-published transcript remains the readable prior
            // revision. Keep its publication state rather than reclassifying
            // the entire meeting as failed because enrichment could not commit.
            var failed = manifest with
            {
                State = SessionState.Published,
                PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Failed, DateTimeOffset.UtcNow, "Enrichment publication failed; the prior transcript remains available."),
            };
            await ManifestStore.SaveAsync(failed, manifestPath, cancellationToken);
            throw;
        }
    }

    private async Task ThrowStageBlockedAsync(
        string manifestPath,
        MeetingSessionManifest manifest,
        SessionProcessingStage stage,
        string reason,
        CancellationToken cancellationToken)
    {
        var status = new ProcessingStageStatus(
            stage == SessionProcessingStage.Diarization ? "diarization" : "summarization",
            StageExecutionState.Skipped,
            DateTimeOffset.UtcNow,
            $"Stage request blocked: {reason}");
        manifest = stage == SessionProcessingStage.Diarization
            ? manifest with { DiarizationStatus = status }
            : manifest with { SummarizationStatus = status, Summary = null };
        await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
        throw new InvalidOperationException($"The {stage.ToString().ToLowerInvariant()} stage is blocked. {reason}");
    }

    private async Task<MeetingSessionManifest> ApplyPostPublicationSpeakerNamesAsync(
        string manifestPath,
        MeetingSessionManifest manifest,
        PublishedArtifactSet published,
        string stem,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        if (SpeakerNameCorrectionService is null ||
            manifest.ProcessingMetadata?.Speakers is not { Count: > 0 } ||
            manifest.ProcessingMetadata.SpeakerVoiceSamples is not { Count: > 0 })
        {
            return manifest;
        }

        var record = new MeetingOutputRecord(
            stem,
            string.IsNullOrWhiteSpace(manifest.DetectedTitle) ? manifest.SessionId : manifest.DetectedTitle,
            manifest.StartedAtUtc,
            manifest.Platform,
            manifest.EndedAtUtc is { } endedAt ? endedAt - manifest.StartedAtUtc : null,
            published.AudioPath,
            published.MarkdownPath,
            published.JsonPath,
            published.ReadyMarkerPath,
            manifestPath,
            SessionState.Published,
            manifest.Attendees,
            true,
            manifest.ProcessingMetadata.TranscriptionModelFileName,
            manifest.ProjectName,
            manifest.DetectedAudioSource,
            manifest.KeyAttendees,
            manifest.CaptureTimeline,
            manifest.LoopbackCaptureSegments);
        var revision = MeetingOutputCatalogService.GetSpeakerArtifactRevision(record);
        var operationId = "post-publish-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            manifest.SessionId + "\n" + revision)))[..24];
        _ = await SpeakerNameCorrectionService.RefreshSpeakerNameAttributionAsync(
            record,
            config.SpeakerNameLearningMode,
            new SpeakerNameRecognitionOptions(
                config.SpeakerNameAutoApplyConfidenceThreshold,
                config.SpeakerNameSuggestionConfidenceThreshold,
                config.SpeakerNameMatchMarginThreshold),
            DateTimeOffset.UtcNow,
            operationId,
            cancellationToken);
        return await ManifestStore.LoadAsync(manifestPath, cancellationToken);
    }

    private string BuildOutputStem(MeetingSessionManifest manifest)
    {
        var title = string.IsNullOrWhiteSpace(manifest.DetectedTitle) ? manifest.SessionId : manifest.DetectedTitle;
        return manifest.ImportedSourceAudio is null
            ? PathBuilder.BuildFileStem(manifest.Platform, manifest.StartedAtUtc, title)
            : PathBuilder.BuildImportedFileStem(manifest.Platform, manifest.StartedAtUtc, title, manifest.SessionId);
    }

    private sealed record EnrichmentStageContext(
        MeetingSessionManifest Manifest,
        string ProcessingRoot,
        string Stem,
        string AudioPath,
        IReadOnlyList<TranscriptSegment> TranscriptSegments,
        StageArtifactFingerprint InputFingerprint);

    private static string BuildTranscriptionSnapshotPath(string processingRoot, string stem)
    {
        _ = stem;
        return Path.Combine(processingRoot, "transcription.snapshot.json");
    }

    private static string BuildSummarySnapshotPath(string processingRoot)
    {
        return Path.Combine(processingRoot, "summary.snapshot.json");
    }

    private async Task<MeetingSessionManifest> ApplySummarizationAsync(
        MeetingSessionManifest manifest,
        string manifestPath,
        string processingRoot,
        IReadOnlyList<TranscriptSegment> transcriptSegments,
        AppConfig config,
        CancellationToken cancellationToken)
    {
        if (transcriptSegments.Count == 0)
        {
            var skipped = manifest with
            {
                SummarizationStatus = new ProcessingStageStatus(
                    "summarization",
                    StageExecutionState.Skipped,
                    DateTimeOffset.UtcNow,
                    "Summary generation skipped because no transcript segments were available."),
                Summary = null,
            };
            await ManifestStore.SaveAsync(skipped, manifestPath, cancellationToken);
            return skipped;
        }

        if (config.SummaryGenerationMode != MeetingSummaryGenerationMode.Enabled ||
            BackgroundProcessingPolicy.ShouldSkipSummarizationInPrimaryPass(config))
        {
            var message = BackgroundProcessingPolicy.ShouldSkipSummarizationInPrimaryPass(config)
                ? "Summary generation skipped by processing speed profile."
                : "Summary generation disabled.";
            var skipped = manifest with
            {
                SummarizationStatus = new ProcessingStageStatus(
                    "summarization",
                    StageExecutionState.Skipped,
                    DateTimeOffset.UtcNow,
                    message),
                Summary = null,
            };
            await ManifestStore.SaveAsync(skipped, manifestPath, cancellationToken);
            return skipped;
        }

        var fingerprint = MeetingSummaryTranscriptFingerprint.Compute(transcriptSegments);
        var attributionFingerprint = MeetingSummaryAttributionStateResolver.ComputeAttributionFingerprint(
            fingerprint,
            transcriptSegments);
        var summarySnapshotPath = BuildSummarySnapshotPath(processingRoot);
        var persistedSummary = await TryLoadPersistedSummaryAsync(
            summarySnapshotPath,
            fingerprint,
            cancellationToken);
        if (persistedSummary is not null)
        {
            persistedSummary = persistedSummary with
            {
                TranscriptFingerprint = fingerprint,
                AttributionFingerprint = attributionFingerprint,
                AttributionSchemaVersion = MeetingSummaryAttributionStateResolver.AttributionSchemaVersion,
            };
            await SavePersistedSummaryAsync(summarySnapshotPath, persistedSummary, cancellationToken);
            var loaded = manifest with
            {
                SummarizationStatus = new ProcessingStageStatus(
                    "summarization",
                    StageExecutionState.Succeeded,
                    DateTimeOffset.UtcNow,
                    "Loaded persisted summary snapshot from a prior attempt."),
                Summary = persistedSummary,
            };
            await ManifestStore.SaveAsync(loaded, manifestPath, cancellationToken);
            return loaded;
        }

        manifest = manifest with
        {
            SummarizationStatus = new ProcessingStageStatus("summarization", StageExecutionState.Running, DateTimeOffset.UtcNow, null),
            Summary = null,
        };
        await ManifestStore.SaveAsync(manifest, manifestPath, cancellationToken);

        MeetingSummaryResult result;
        try
        {
            result = await SummarizationProvider.SummarizeAsync(
                new MeetingSummaryRequest(manifest, transcriptSegments, config),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            result = new MeetingSummaryResult(
                new ProcessingStageStatus(
                    "summarization",
                    StageExecutionState.Failed,
                    DateTimeOffset.UtcNow,
                    BuildSafeUnexpectedSummaryFailureMessage(exception)),
                null);
        }

        var status = NormalizeSummaryStatus(result.Status);
        var summary = status.State == StageExecutionState.Succeeded
            ? result.Summary
            : null;
        if (status.State == StageExecutionState.Succeeded && summary is null)
        {
            status = new ProcessingStageStatus(
                "summarization",
                StageExecutionState.Failed,
                DateTimeOffset.UtcNow,
                "Summary provider reported success without summary content.");
        }

        if (status.State == StageExecutionState.Succeeded && summary is not null)
        {
            summary = summary with
            {
                TranscriptFingerprint = fingerprint,
                AttributionFingerprint = attributionFingerprint,
                AttributionSchemaVersion = MeetingSummaryAttributionStateResolver.AttributionSchemaVersion,
            };
            await SavePersistedSummaryAsync(summarySnapshotPath, summary, cancellationToken);
        }

        var updated = manifest with
        {
            SummarizationStatus = status,
            Summary = status.State == StageExecutionState.Succeeded ? summary : null,
        };
        await ManifestStore.SaveAsync(updated, manifestPath, cancellationToken);
        return updated;
    }

    private static ProcessingStageStatus NormalizeSummaryStatus(ProcessingStageStatus status)
    {
        return status with
        {
            StageName = "summarization",
        };
    }

    private static string BuildSafeUnexpectedSummaryFailureMessage(Exception exception)
    {
        return exception is HttpRequestException or TimeoutException
            ? exception.Message
            : "Summary generation failed before a usable summary was returned.";
    }

    private static async Task<MeetingSummary?> TryLoadPersistedSummaryAsync(
        string summarySnapshotPath,
        string expectedFingerprint,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(summarySnapshotPath))
        {
            return null;
        }

        try
        {
            var snapshotJson = await File.ReadAllTextAsync(summarySnapshotPath, cancellationToken);
            var summary = JsonSerializer.Deserialize<MeetingSummary>(
                snapshotJson,
                SummarySnapshotSerializerOptions);
            return string.Equals(summary?.TranscriptFingerprint, expectedFingerprint, StringComparison.Ordinal)
                ? summary
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task SavePersistedSummaryAsync(
        string summarySnapshotPath,
        MeetingSummary summary,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(summarySnapshotPath)
            ?? throw new InvalidOperationException("The summary snapshot path must include a directory."));

        await using var stream = File.Create(summarySnapshotPath);
        await JsonSerializer.SerializeAsync(
            stream,
            summary,
            SummarySnapshotSerializerOptions,
            cancellationToken);
    }

    private static async Task<TranscriptionResult?> TryLoadPersistedTranscriptionAsync(
        string transcriptionSnapshotPath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(transcriptionSnapshotPath))
        {
            return null;
        }

        try
        {
            var snapshotJson = await File.ReadAllTextAsync(transcriptionSnapshotPath, cancellationToken).ConfigureAwait(false);
            using var snapshotDocument = JsonDocument.Parse(snapshotJson);
            var root = snapshotDocument.RootElement;
            if (!root.TryGetProperty("segments", out var segmentsElement) || segmentsElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var segments = new List<TranscriptSegment>();
            foreach (var segmentElement in segmentsElement.EnumerateArray())
            {
                var startText = segmentElement.GetProperty("start").GetString();
                var endText = segmentElement.GetProperty("end").GetString();
                var text = segmentElement.GetProperty("text").GetString();
                if (string.IsNullOrWhiteSpace(startText) ||
                    string.IsNullOrWhiteSpace(endText) ||
                    string.IsNullOrWhiteSpace(text))
                {
                    return null;
                }

                segments.Add(new TranscriptSegment(
                    TimeSpan.Parse(startText, CultureInfo.InvariantCulture),
                    TimeSpan.Parse(endText, CultureInfo.InvariantCulture),
                    segmentElement.TryGetProperty("speakerId", out var speakerIdElement) && speakerIdElement.ValueKind != JsonValueKind.Null
                        ? speakerIdElement.GetString()
                        : null,
                    segmentElement.TryGetProperty("speakerLabel", out var speakerLabelElement) && speakerLabelElement.ValueKind != JsonValueKind.Null
                        ? speakerLabelElement.GetString()
                        : null,
                    text));
            }

            var language = root.TryGetProperty("language", out var languageElement) && languageElement.ValueKind != JsonValueKind.Null
                ? languageElement.GetString() ?? string.Empty
                : string.Empty;
            var message = root.TryGetProperty("message", out var messageElement) && messageElement.ValueKind != JsonValueKind.Null
                ? messageElement.GetString()
                : null;
            return new TranscriptionResult(segments, language, message);
        }
        catch
        {
            return null;
        }
    }

    internal static async Task SavePersistedTranscriptionSnapshotAsync(
        string transcriptionSnapshotPath,
        TranscriptionResult transcription,
        CancellationToken cancellationToken,
        string? sessionId = null,
        string? sourceSha256 = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(transcriptionSnapshotPath)
            ?? throw new InvalidOperationException("The transcription snapshot path must include a directory."));

        await using var stream = File.Create(transcriptionSnapshotPath);
        await JsonSerializer.SerializeAsync(
            stream,
            new PersistedTranscriptionSnapshot(
                transcription.Segments.ToArray(),
                transcription.Language,
                transcription.Message,
                sessionId,
                sourceSha256),
            TranscriptionSnapshotSerializerOptions,
            cancellationToken);
    }

    private async Task<PublishedArtifactSet> PublishPriorStagedTranscriptAsync(PriorStagedTranscript.Candidate candidate,
        MeetingSessionManifest manifest, string manifestPath, string processingRoot, string stem, string audioPath,
        AppConfig config, CancellationToken cancellationToken)
    {
        const string note = "This transcript was recovered from earlier work; its original recording could not be verified.";
        await using var markdownLock = new FileStream(candidate.MarkdownPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var jsonLock = new FileStream(candidate.JsonPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var audioLock = new FileStream(audioPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!candidate.Fingerprint.IsCurrent()) throw new IOException("The staged transcript or source audio changed during recovery.");
        var originalMarkdown = await File.ReadAllTextAsync(candidate.MarkdownPath, cancellationToken);
        var heading = originalMarkdown.IndexOf("## Transcript", StringComparison.Ordinal);
        if (heading < 0) throw new InvalidDataException("The staged transcript is unavailable.");
        var stagedMarkdown = originalMarkdown.Insert(heading, $"> {note}{Environment.NewLine}{Environment.NewLine}");
        var document = JsonNode.Parse(await File.ReadAllTextAsync(candidate.JsonPath, cancellationToken)) as JsonObject
            ?? throw new InvalidDataException("The staged transcript is unavailable.");
        document["transcriptRecoveryNote"] = note;
        var markdownPath = Path.Combine(processingRoot, stem + ".md");
        var jsonPath = Path.Combine(processingRoot, stem + ".json");
        await File.WriteAllTextAsync(markdownPath, stagedMarkdown, Encoding.UTF8, cancellationToken);
        await File.WriteAllTextAsync(jsonPath, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8, cancellationToken);
        if (!candidate.Fingerprint.IsCurrent()) throw new IOException("The staged transcript or source audio changed during recovery.");
        var published = await ProtectedPublicationTransaction.PublishAsync(manifest with { TranscriptRecoveryNote = note },
            manifestPath, stem, audioPath, markdownPath, jsonPath, config, PublishService, cancellationToken);
        var completed = manifest with { State = SessionState.Published, TranscriptRecoveryNote = note,
            ProcessingOverrides = manifest.ProcessingOverrides! with { ForceTranscription = false, ReusePriorTranscriptForRecovery = false },
            TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, note),
            PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "Earlier transcript recovered."),
            ErrorSummary = null };
        await ManifestStore.SaveAsync(completed, manifestPath, CancellationToken.None);
        ProtectedPublicationTransaction.MarkCompleted(manifestPath);
        return published;
    }

    internal static async Task<(TranscriptionResult Result, bool SourceVerified)?> TryLoadRecoverySnapshotAsync(
        string path, string sessionId, string audioPath, CancellationToken cancellationToken, string? trustedRoot = null)
    {
        try
        {
            if (!File.Exists(path) || (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0 ||
                trustedRoot is not null && !MeetingRecoverySourceInspector.HasNoReparseAncestors(path, trustedRoot))
                return null;
            var fingerprint = StageArtifactFingerprint.Capture(path, audioPath);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
            var root = document.RootElement;
            var snapshotSession = root.TryGetProperty("sessionId", out var session) && session.ValueKind == JsonValueKind.String
                ? session.GetString() : null;
            var sourceHash = root.TryGetProperty("sourceSha256", out var hash) && hash.ValueKind == JsonValueKind.String
                ? hash.GetString() : null;
            if (!string.IsNullOrWhiteSpace(snapshotSession) && !string.Equals(snapshotSession, sessionId, StringComparison.Ordinal))
                return null;
            if (!string.IsNullOrWhiteSpace(sourceHash) && !string.Equals(sourceHash, await ComputeAudioHashAsync(audioPath, cancellationToken).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase))
                return null;
            var result = await TryLoadPersistedTranscriptionAsync(path, cancellationToken).ConfigureAwait(false);
            using var audio = new AudioFileReader(audioPath);
            if (result is null || result.Segments.Count == 0 || result.Segments.Any(segment =>
                    segment.Start < TimeSpan.Zero || segment.End < segment.Start || segment.End > audio.TotalTime + TimeSpan.FromSeconds(2)) ||
                !fingerprint.IsCurrent())
                return null;
            return (result, !string.IsNullOrWhiteSpace(snapshotSession) && !string.IsNullOrWhiteSpace(sourceHash));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    private static async Task<string> ComputeAudioHashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    private static MeetingProcessingOverrides? ClearForceTranscriptionOverride(MeetingProcessingOverrides? overrides)
    {
        return overrides?.ForceTranscription == true
            ? overrides with { ForceTranscription = false }
            : overrides;
    }

    private static MeetingProcessingOverrides? ClearForceSpeakerLabelingOverride(MeetingProcessingOverrides? overrides)
    {
        return overrides?.ForceSpeakerLabeling == true
            ? overrides with { ForceSpeakerLabeling = false }
            : overrides;
    }

    private async Task PersistDiarizationHeartbeatAsync(
        string manifestPath,
        Func<DiarizationProgress?> getLatestProgress,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            var progress = getLatestProgress();
            var current = await ManifestStore.LoadAsync(manifestPath, cancellationToken);
            if (current.DiarizationStatus.State != StageExecutionState.Running)
            {
                return;
            }

            var message = progress is null
                ? "Speaker labeling is running; waiting for the native provider to report its first pass."
                : FormatDiarizationProgress(progress);
            current = current with
            {
                DiarizationStatus = current.DiarizationStatus with
                {
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                    Message = message,
                },
            };
            await ManifestStore.SaveAsync(current, manifestPath, cancellationToken);
        }
    }

    private static string FormatDiarizationProgress(DiarizationProgress progress)
    {
        var parts = new List<string> { $"Speaker labeling: {progress.Phase}" };
        if (!string.IsNullOrWhiteSpace(progress.ExecutionProvider))
        {
            parts.Add(progress.ExecutionProvider);
        }

        if (progress.Attempt > 0)
        {
            parts.Add(progress.AttemptCount is > 0
                ? $"pass {progress.Attempt}/{progress.AttemptCount}"
                : $"pass {progress.Attempt}");
        }

        if (progress.InputDuration is { } duration && duration > TimeSpan.Zero)
        {
            parts.Add($"input {duration:hh\\:mm\\:ss}");
        }

        if (progress.WorkingSetBytes is { } workingSetBytes && workingSetBytes > 0)
        {
            parts.Add($"memory {workingSetBytes / (1024d * 1024d):0} MB");
        }

        if (!string.IsNullOrWhiteSpace(progress.Detail))
        {
            parts.Add(progress.Detail);
        }

        return string.Join("; ", parts);
    }

    private static async Task<ExternalAudioImportJob?> MarkImportedJobProcessingAsync(
        SessionProcessingInput input,
        CancellationToken cancellationToken)
    {
        if (input.Kind != SessionProcessingInputKind.ImportedAudio ||
            input.ImportJob is null ||
            string.IsNullOrWhiteSpace(input.ImportJobPath))
        {
            return null;
        }

        var store = new ExternalAudioImportJobStore(input.ImportJobPath);
        var loaded = await store.LoadAsync(cancellationToken);
        var current = loaded.Job;
        if (current is null ||
            !loaded.Schema.CanWrite ||
            current.IsReadOnly ||
            current.JobId != input.ImportJob.JobId)
        {
            throw new InvalidOperationException(
                "This imported recording needs recovery before processing can begin. Its import record changed.");
        }

        if (current.State == ExternalAudioImportJobState.Processing)
        {
            return current;
        }

        // The resolver permits Failed only for a receipt-bound, explicitly
        // recorded retry whose staged bytes were verified again.
        if (current.State == ExternalAudioImportJobState.Failed && input.ImportJob.State == ExternalAudioImportJobState.Failed &&
            current.Revision == input.ImportJob.Revision)
        {
            foreach (var next in new[] { ExternalAudioImportJobState.Probing, ExternalAudioImportJobState.ReadyToQueue,
                         ExternalAudioImportJobState.Queued })
            {
                var retry = ExternalAudioImportJobTransitions.TryTransition(current, current.Revision, next,
                    ExternalAudioImportJobReason.None, DateTimeOffset.UtcNow);
                if (!retry.Applied || retry.Job is null)
                    throw new ImportedWorkRestageReviewException();
                current = retry.Job;
            }
        }

        var transitioned = ExternalAudioImportJobTransitions.TryTransition(
            current,
            current.Revision,
            ExternalAudioImportJobState.Processing,
            ExternalAudioImportJobReason.None,
            DateTimeOffset.UtcNow);
        if (!transitioned.Applied || transitioned.Job is null)
        {
            throw new InvalidOperationException(
                "This imported recording needs recovery before processing can begin. Its queue state changed.");
        }

        await store.SaveAsync(transitioned.Job, cancellationToken);
        return transitioned.Job;
    }

    private static async Task TryMarkImportedJobPublishedAsync(
        SessionProcessingInput input,
        ExternalAudioImportJob? activeJob,
        CancellationToken cancellationToken)
    {
        if (activeJob is null || string.IsNullOrWhiteSpace(input.ImportJobPath))
        {
            return;
        }

        try
        {
            await TransitionImportedJobAsync(
                input.ImportJobPath,
                activeJob.JobId,
                ExternalAudioImportJobState.Published,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Publication remains authoritative. Sprint 7 reconciliation can
            // repair a durable job checkpoint that could not be updated here.
        }
    }

    private static async Task TryMarkImportedJobFailedAsync(
        SessionProcessingInput input,
        ExternalAudioImportJob? activeJob,
        CancellationToken cancellationToken)
    {
        if (activeJob is null || string.IsNullOrWhiteSpace(input.ImportJobPath))
        {
            return;
        }

        try
        {
            await TransitionImportedJobAsync(
                input.ImportJobPath,
                activeJob.JobId,
                ExternalAudioImportJobState.Failed,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Preserve the processor failure as the primary, user-visible
            // result; the stale checkpoint remains recoverable.
        }
    }

    private static async Task TransitionImportedJobAsync(
        string jobPath,
        Guid expectedJobId,
        ExternalAudioImportJobState targetState,
        CancellationToken cancellationToken)
    {
        var store = new ExternalAudioImportJobStore(jobPath);
        var loaded = await store.LoadAsync(cancellationToken);
        var current = loaded.Job;
        if (current is null ||
            !loaded.Schema.CanWrite ||
            current.IsReadOnly ||
            current.JobId != expectedJobId)
        {
            return;
        }

        if (current.State == targetState)
        {
            return;
        }

        var transitioned = ExternalAudioImportJobTransitions.TryTransition(
            current,
            current.Revision,
            targetState,
            targetState == ExternalAudioImportJobState.Failed
                ? ExternalAudioImportJobReason.ProcessingFailed
                : ExternalAudioImportJobReason.None,
            DateTimeOffset.UtcNow);
        if (transitioned.Applied && transitioned.Job is not null)
        {
            await store.SaveAsync(transitioned.Job, cancellationToken);
        }
    }
}

internal sealed record PersistedTranscriptionSnapshot(
    TranscriptSegment[] Segments,
    string Language,
    string? Message,
    string? SessionId = null,
    string? SourceSha256 = null);
