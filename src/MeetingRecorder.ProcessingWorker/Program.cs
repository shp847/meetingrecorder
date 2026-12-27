using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Services;
using System.Text.Json;
using Whisper.net;

namespace MeetingRecorder.ProcessingWorker;

internal static class Program
{
    private static readonly JsonSerializerOptions LocalDiarizationJsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<int> Main(string[] args)
    {
        if (HasArgument(args, "--probe-whisper-model"))
        {
            try
            {
                var model = TryGetOption(args, "--model");
                if (string.IsNullOrWhiteSpace(model)) throw new InvalidOperationException();
                using var factory = WhisperFactory.FromPath(model);
                using var processor = factory.CreateBuilder().WithThreads(1).Build();
                Console.WriteLine("Local transcription model loaded.");
                return 0;
            }
            catch (Exception)
            {
                Console.Error.WriteLine("Local transcription model could not be loaded.");
                return 2;
            }
        }

        if (HasArgument(args, "--run-local-diarization"))
        {
            return await RunLocalDiarizationHelperAsync(args);
        }

        if (HasArgument(args, "--probe-directml"))
        {
            return await RunDirectMlProbeAsync(args);
        }

        if (HasArgument(args, "--probe-diarization-cpu"))
        {
            return await RunCpuDiarizationProbeAsync(args);
        }

        if (HasArgument(args, "--probe-transcription-cli"))
        {
            return await RunExternalProviderProbeAsync(args, ProviderProbeKind.Transcription);
        }

        if (HasArgument(args, "--probe-diarization-cli"))
        {
            return await RunExternalProviderProbeAsync(args, ProviderProbeKind.Diarization);
        }

        if (!TryParseArguments(args, out var manifestPath, out var configPath, out var stage, out var workLease, out var parseError))
        {
            Console.Error.WriteLine(parseError);
            return 1;
        }

        // Hold the same per-meeting lease as recovery maintenance throughout
        // processing. A busy lease is transient; keep waiting until the owner
        // finishes instead of recording a spurious processing failure.
        using var meetingLease = await MeetingWorkerLifetimeGuard.WaitAsync(manifestPath, CancellationToken.None);
        if (meetingLease is null)
        {
            Console.Error.WriteLine("Meeting processing cannot acquire its safety lease.");
            return 2;
        }

        var resolvedConfigPath = string.IsNullOrWhiteSpace(configPath)
            ? AppDataPaths.GetConfigPath()
            : configPath;
        var sessionRoot = Path.GetDirectoryName(manifestPath)
            ?? throw new InvalidOperationException("Manifest path must include a session directory.");
        var logger = new FileLogWriter(Path.Combine(sessionRoot, "logs", "processing.log"));

        logger.Log(workLease is null
            ? $"Worker starting for manifest '{manifestPath}'."
            : $"Worker starting staged {stage} work '{workLease.WorkId:D}' for manifest '{manifestPath}'.");

        try
        {
            var configStore = new AppConfigStore(resolvedConfigPath);
            var config = await configStore.LoadOrCreateAsync();
            var pathBuilder = new ArtifactPathBuilder();
            var manifestStore = new SessionManifestStore(pathBuilder);
            var transcriptionThreadCount = BackgroundProcessingPolicy.GetTranscriptionThreadCount(config, Environment.ProcessorCount);
            var diarizationThreadCount = BackgroundProcessingPolicy.GetDiarizationThreadCount(config, Environment.ProcessorCount);
            var voiceProfileStore = new VoiceProfileStore(AppDataPaths.GetVoiceProfileStorePath());
            var speakerNameCorrectionService = new SpeakerNameCorrectionService(
                new MeetingOutputCatalogService(pathBuilder),
                manifestStore,
                new SpeakerNameLearningService(voiceProfileStore),
                new VoiceProfileMatcher(),
                voiceProfileStore);
            var processor = new SessionProcessor(
                manifestStore,
                pathBuilder,
                new WaveChunkMerger(),
                CreateTranscriptionProvider(config, transcriptionThreadCount, logger),
                CreateDiarizationProvider(config, diarizationThreadCount, logger, resolvedConfigPath),
                new TranscriptRenderer(),
                new FilePublishService(),
                NoOpMeetingSummarizationProvider.Instance,
                speakerNameCorrectionService: speakerNameCorrectionService);

            var published = await processor.ProcessAsync(manifestPath, config, stage);
            logger.Log($"Processing completed successfully. Ready marker: '{published.ReadyMarkerPath}'.");
            Console.WriteLine(workLease is null
                ? published.ReadyMarkerPath
                : JsonSerializer.Serialize(new SessionProcessingWorkReceipt(
                    SessionProcessingWorkReceipt.CurrentSchemaVersion,
                    workLease.WorkId,
                    workLease.WorkRevision,
                    workLease.LeaseToken,
                    stage)));
            return 0;
        }
        catch (ImportedWorkRestageDeferredException exception)
        {
            logger.Log("Imported audio recovery deferred until conditions improve.");
            Console.Error.WriteLine(exception.Message);
            return ImportedWorkRestageDeferredException.WorkerExitCode;
        }
        catch (ImportedWorkRestageReviewException exception)
        {
            logger.Log("Imported audio recovery needs review; existing files were preserved.");
            Console.Error.WriteLine(exception.Message);
            return ImportedWorkRestageReviewException.WorkerExitCode;
        }
        catch (Exception exception)
        {
            logger.Log($"Processing failed: {exception}");
            Console.Error.WriteLine(exception.Message);
            return 2;
        }
    }

    private static async Task<int> RunDirectMlProbeAsync(IReadOnlyList<string> args)
    {
        var configPath = TryGetOption(args, "--config") ?? AppDataPaths.GetConfigPath();
        var logger = new FileLogWriter(AppDataPaths.GetGlobalLogPath());
        var assetCatalogService = new DiarizationAssetCatalogService();
        string? diarizationAssetPath = null;

        try
        {
            var configStore = new AppConfigStore(configPath);
            var config = await configStore.LoadOrCreateAsync();
            diarizationAssetPath = config.DiarizationAssetPath;
            var diarizationThreadCount = BackgroundProcessingPolicy.GetDiarizationThreadCount(config, Environment.ProcessorCount);
            LocalSpeakerDiarizationProvider.ProbeDirectMl(diarizationAssetPath, diarizationThreadCount, logger);
            await TryWriteDirectMlProbeStatusAsync(
                assetCatalogService,
                diarizationAssetPath,
                succeeded: true,
                message: "DirectML probe succeeded.",
                logger);
            Console.WriteLine("DirectML probe succeeded.");
            return 0;
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("DirectML-enabled speaker-labeling runtime", StringComparison.OrdinalIgnoreCase))
        {
            logger.Log("DirectML probe unavailable: DirectML-enabled Sherpa runtime is not packaged.");
            await TryWriteDirectMlProbeStatusAsync(
                assetCatalogService,
                diarizationAssetPath,
                succeeded: false,
                message: exception.Message,
                logger);
            Console.Error.WriteLine(exception.Message);
            return 2;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.Log($"DirectML probe failed safely: {exception.GetType().Name}");
            await TryWriteDirectMlProbeStatusAsync(
                assetCatalogService,
                diarizationAssetPath,
                succeeded: false,
                message: "DirectML probe failed.",
                logger);
            Console.Error.WriteLine("DirectML probe failed.");
            return 2;
        }
    }

    private static async Task<int> RunCpuDiarizationProbeAsync(IReadOnlyList<string> args)
    {
        var configPath = TryGetOption(args, "--config") ?? AppDataPaths.GetConfigPath();
        var logger = new FileLogWriter(AppDataPaths.GetGlobalLogPath());

        try
        {
            var configStore = new AppConfigStore(configPath);
            var config = await configStore.LoadOrCreateAsync();
            var diarizationThreadCount = BackgroundProcessingPolicy.GetDiarizationThreadCount(config, Environment.ProcessorCount);
            LocalSpeakerDiarizationProvider.ProbeCpu(config.DiarizationAssetPath, diarizationThreadCount, logger);
            Console.WriteLine("CPU speaker-labeling probe succeeded.");
            return 0;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.Log($"CPU speaker-labeling probe failed safely: {exception.GetType().Name}");
            Console.Error.WriteLine("CPU speaker-labeling probe failed.");
            return 2;
        }
    }

    private static MeetingRecorder.Core.Processing.ITranscriptionProvider CreateTranscriptionProvider(
        MeetingRecorder.Core.Configuration.AppConfig config,
        int transcriptionThreadCount,
        FileLogWriter logger)
    {
        if (config.TranscriptionProviderPreference == MeetingRecorder.Core.Configuration.TranscriptionProviderPreference.LocalCli &&
            CliProviderProcess.HasCurrentSuccessfulProbe(config.TranscriptionCliPath, config.TranscriptionCliProviderProbe) &&
            CliProviderProcess.ProbeExecutable(config.TranscriptionCliPath, "Transcription", logger))
        {
            return new LocalCliTranscriptionProvider(
                config.TranscriptionCliPath,
                config.TranscriptionCliArguments,
                logger);
        }

        if (config.TranscriptionProviderPreference == MeetingRecorder.Core.Configuration.TranscriptionProviderPreference.LocalCli)
        {
            logger.Log("Falling back to Whisper.NET transcription provider because the configured CLI provider has no current successful probe.");
        }

        return new WhisperNetTranscriptionProvider(config.TranscriptionModelPath, transcriptionThreadCount, logger);
    }

    private static MeetingRecorder.Core.Processing.IDiarizationProvider CreateDiarizationProvider(
        MeetingRecorder.Core.Configuration.AppConfig config,
        int diarizationThreadCount,
        FileLogWriter logger,
        string configPath)
    {
        if (config.SpeakerLabelingModelProfilePreference == SpeakerLabelingModelProfilePreference.Disabled)
        {
            logger.Log("Speaker labeling is disabled by local configuration; publishing transcripts without labels.");
            return DisabledDiarizationProvider.Instance;
        }

        if (config.DiarizationProviderPreference == MeetingRecorder.Core.Configuration.DiarizationProviderPreference.LocalCli &&
            CliProviderProcess.HasCurrentSuccessfulProbe(config.DiarizationCliPath, config.DiarizationCliProviderProbe) &&
            CliProviderProcess.ProbeExecutable(config.DiarizationCliPath, "Diarization", logger))
        {
            return new LocalCliDiarizationProvider(
                config.DiarizationCliPath,
                config.DiarizationCliArguments,
                logger);
        }

        if (config.DiarizationProviderPreference == MeetingRecorder.Core.Configuration.DiarizationProviderPreference.LocalCli)
        {
            logger.Log("Falling back to local Sherpa diarization provider because the configured CLI provider has no current successful probe.");
        }

        return new BoundedLocalDiarizationProvider(configPath, logger);
    }

    private static async Task<int> RunLocalDiarizationHelperAsync(IReadOnlyList<string> args)
    {
        var requestPath = TryGetOption(args, "--diarization-request");
        var resultPath = TryGetOption(args, "--diarization-result");
        var configPath = TryGetOption(args, "--config") ?? AppDataPaths.GetConfigPath();
        if (string.IsNullOrWhiteSpace(requestPath) || string.IsNullOrWhiteSpace(resultPath) || !File.Exists(requestPath))
        {
            Console.Error.WriteLine("Missing local diarization helper request or result path.");
            return 1;
        }

        var helperPhase = "request_read";
        try
        {
            var serializedRequest = await File.ReadAllTextAsync(requestPath);
            helperPhase = "request_deserialize";
            var request = DeserializeLocalDiarizationHelperRequest(serializedRequest)
                ?? throw new InvalidOperationException("Local diarization helper request was empty.");
            helperPhase = "config";
            var config = await new AppConfigStore(configPath).LoadOrCreateAsync();
            helperPhase = "provider";
            var logger = new FileLogWriter(Path.Combine(Path.GetDirectoryName(requestPath)!, "helper.log"));
            var provider = new LocalSpeakerDiarizationProvider(
                config.DiarizationAssetPath,
                config.DiarizationAccelerationPreference,
                BackgroundProcessingPolicy.GetDiarizationThreadCount(config, Environment.ProcessorCount),
                logger,
                config.SpeakerNameLearningMode,
                new SpeakerNameRecognitionOptions(
                    config.SpeakerNameAutoApplyConfidenceThreshold,
                    config.SpeakerNameSuggestionConfidenceThreshold,
                    config.SpeakerNameMatchMarginThreshold),
                AppDataPaths.GetVoiceProfileStorePath());
            helperPhase = "audio_preparation";
            provider.ProgressChanged += progress =>
            {
                helperPhase = GetSafeHelperPhase(progress.Phase);
                _ = TryWriteHelperProgress(request.ProgressPath, progress);
            };
            var result = await provider.ApplySpeakerLabelsAsync(request.AudioPath, request.TranscriptSegments, CancellationToken.None);
            await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(LocalDiarizationHelperResult.From(result)));
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"helper_failure phase={helperPhase} exception={GetSafeHelperExceptionKind(exception)}");
            return 2;
        }
    }

    private static string GetSafeHelperPhase(string? phase) => phase switch
    {
        "Preparing normalized PCM" => "audio_preparation",
        "Prepared audio" => "audio_prepared",
        "Provider selected" => "provider_selection",
        "Loading samples" => "sample_loading",
        "Samples loaded" => "samples_loaded",
        "Native inference" => "native_inference",
        "Completed" => "completed",
        _ => "initializing",
    };

    private static string GetSafeHelperExceptionKind(Exception exception) => exception switch
    {
        FileNotFoundException => "file_not_found",
        DirectoryNotFoundException => "directory_not_found",
        UnauthorizedAccessException => "access_denied",
        NotSupportedException => "not_supported",
        AudioPreparationException preparationException => "audio_" + preparationException.Stage,
        InvalidOperationException => "invalid_operation",
        InvalidDataException => "invalid_data",
        ArgumentException => "invalid_argument",
        FormatException => "format",
        TypeLoadException => "type_load",
        NAudio.MmException => "naudio",
        System.Runtime.InteropServices.COMException => "com",
        System.Runtime.InteropServices.ExternalException => "external",
        IOException => "io",
        OperationCanceledException => "cancelled",
        _ => "other",
    };

    internal static bool TryWriteHelperProgress(string? progressPath, MeetingRecorder.Core.Processing.DiarizationProgress progress)
    {
        if (string.IsNullOrWhiteSpace(progressPath))
        {
            return false;
        }

        try
        {
            var temporaryPath = progressPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(progress));
            File.Move(temporaryPath, progressPath, overwrite: true);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static LocalDiarizationHelperRequest? DeserializeLocalDiarizationHelperRequest(string serializedRequest) =>
        JsonSerializer.Deserialize<LocalDiarizationHelperRequest>(serializedRequest, LocalDiarizationJsonOptions);

    private static async Task<int> RunExternalProviderProbeAsync(
        IReadOnlyList<string> args,
        ProviderProbeKind kind)
    {
        var configPath = TryGetOption(args, "--config") ?? AppDataPaths.GetConfigPath();
        var logger = new FileLogWriter(AppDataPaths.GetGlobalLogPath());
        var configStore = new AppConfigStore(configPath);
        var config = await configStore.LoadOrCreateAsync();
        var providerName = kind == ProviderProbeKind.Transcription ? "Transcription" : "Diarization";
        var executablePath = kind == ProviderProbeKind.Transcription
            ? config.TranscriptionCliPath
            : config.DiarizationCliPath;

        var snapshot = await CliProviderProcess.ProbeAsync(executablePath, providerName, CancellationToken.None);
        var nextConfig = kind == ProviderProbeKind.Transcription
            ? config with { TranscriptionCliProviderProbe = snapshot }
            : config with { DiarizationCliProviderProbe = snapshot };
        await configStore.SaveAsync(nextConfig);

        logger.Log($"{providerName} CLI probe result: Succeeded={snapshot.Succeeded}. Message={snapshot.Message}");
        Console.WriteLine(snapshot.Message);
        return snapshot.Succeeded ? 0 : 2;
    }

    private static async Task TryWriteDirectMlProbeStatusAsync(
        DiarizationAssetCatalogService assetCatalogService,
        string? diarizationAssetPath,
        bool succeeded,
        string message,
        FileLogWriter logger)
    {
        if (string.IsNullOrWhiteSpace(diarizationAssetPath))
        {
            return;
        }

        try
        {
            await assetCatalogService.WriteDirectMlProbeStatusAsync(
                diarizationAssetPath,
                succeeded,
                message,
                DateTimeOffset.UtcNow);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.Log($"Unable to write DirectML probe status: {exception.Message}");
        }
    }

    internal static bool TryParseArguments(
        IReadOnlyList<string> args,
        out string manifestPath,
        out string? configPath,
        out SessionProcessingStage stage,
        out SessionProcessingWorkLease? workLease,
        out string? error)
    {
        manifestPath = string.Empty;
        configPath = null;
        stage = SessionProcessingStage.FullPass;
        workLease = null;
        error = null;
        Guid? workId = null;
        string? workRevision = null;
        string? leaseToken = null;
        var hasWorkLeaseArgument = false;

        for (var index = 0; index < args.Count; index++)
        {
            var current = args[index];
            if (string.Equals(current, "--manifest", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Count)
            {
                manifestPath = args[++index];
                continue;
            }

            if (string.Equals(current, "--config", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Count)
            {
                configPath = args[++index];
                continue;
            }

            if (string.Equals(current, "--stage", StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 >= args.Count || !SessionProcessingStageParser.TryParse(args[++index], out stage))
                {
                    error = "Invalid --stage value. Expected transcript, diarization, summary, or full-pass.";
                    return false;
                }

                continue;
            }

            if (string.Equals(current, "--work-id", StringComparison.OrdinalIgnoreCase))
            {
                hasWorkLeaseArgument = true;
                if (index + 1 >= args.Count || !Guid.TryParse(args[++index], out var parsedWorkId) || parsedWorkId == Guid.Empty)
                {
                    error = "Invalid --work-id value. Expected a non-empty GUID.";
                    return false;
                }

                workId = parsedWorkId;
                continue;
            }

            if (string.Equals(current, "--work-revision", StringComparison.OrdinalIgnoreCase))
            {
                hasWorkLeaseArgument = true;
                if (index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[++index]))
                {
                    error = "Invalid --work-revision value. Expected a non-empty opaque revision.";
                    return false;
                }

                workRevision = args[index];
                continue;
            }

            if (string.Equals(current, "--lease-token", StringComparison.OrdinalIgnoreCase))
            {
                hasWorkLeaseArgument = true;
                if (index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[++index]))
                {
                    error = "Invalid --lease-token value. Expected a non-empty opaque token.";
                    return false;
                }

                leaseToken = args[index];
            }
        }

        if (string.IsNullOrWhiteSpace(manifestPath))
        {
            error = "Missing required argument: --manifest <path>";
            return false;
        }

        if (hasWorkLeaseArgument)
        {
            if (workId is null || string.IsNullOrWhiteSpace(workRevision) || string.IsNullOrWhiteSpace(leaseToken))
            {
                error = "Staged work requires --work-id, --work-revision, and --lease-token together.";
                return false;
            }

            workLease = new SessionProcessingWorkLease(workId.Value, workRevision, leaseToken);
        }

        return true;
    }

    private static bool HasArgument(IReadOnlyList<string> args, string name)
    {
        return args.Any(argument => string.Equals(argument, name, StringComparison.OrdinalIgnoreCase));
    }

    private static string? TryGetOption(IReadOnlyList<string> args, string name)
    {
        for (var index = 0; index < args.Count - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private enum ProviderProbeKind
    {
        Transcription,
        Diarization,
    }
}
