using System.Text.Json.Serialization;

namespace MeetingRecorder.Core.Domain;

[JsonConverter(typeof(JsonStringEnumConverter<MeetingAttendeeSource>))]
public enum MeetingAttendeeSource
{
    Unknown = 0,
    OutlookCalendar = 1,
    TeamsLiveRoster = 2,
}

[JsonConverter(typeof(JsonStringEnumConverter<AudioSourceMatchKind>))]
public enum AudioSourceMatchKind
{
    EndpointFallback = 0,
    Process = 1,
    Window = 2,
    BrowserWindow = 3,
    BrowserTab = 4,
}

[JsonConverter(typeof(JsonStringEnumConverter<AudioSourceConfidence>))]
public enum AudioSourceConfidence
{
    Low = 0,
    Medium = 1,
    High = 2,
}

public sealed record MeetingAttendee(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("sources")] IReadOnlyList<MeetingAttendeeSource> Sources);

public sealed record DetectedAudioSource(
    [property: JsonPropertyName("appName")] string AppName,
    [property: JsonPropertyName("windowTitle")] string? WindowTitle,
    [property: JsonPropertyName("browserTabTitle")] string? BrowserTabTitle,
    [property: JsonPropertyName("matchKind")] AudioSourceMatchKind MatchKind,
    [property: JsonPropertyName("confidence")] AudioSourceConfidence Confidence,
    [property: JsonPropertyName("observedAtUtc")] DateTimeOffset ObservedAtUtc);

public sealed record MeetingProcessingOverrides(
    string? TranscriptionModelPath,
    string? TranscriptionModelFileName,
    bool SkipSpeakerLabeling = false,
    bool ForceTranscription = false,
    bool ForceSpeakerLabeling = false,
    bool ProtectExistingPublishedArtifacts = false,
    bool ReusePriorTranscriptForRecovery = false,
    bool RecoverPartialAudio = false,
    bool RequireNewPublishedArtifacts = false);

public enum DiarizationAttributionMode
{
    SegmentOverlap = 0,
}

[JsonConverter(typeof(JsonStringEnumConverter<DiarizationExecutionProvider>))]
public enum DiarizationExecutionProvider
{
    Cpu = 0,
    Directml = 1,
}

[JsonConverter(typeof(JsonStringEnumConverter<SpeakerNameSource>))]
public enum SpeakerNameSource
{
    None = 0,
    UserEdited = 1,
    AutoAppliedVoiceProfile = 2,
    SuggestedVoiceProfile = 3,
}

[JsonConverter(typeof(JsonStringEnumConverter<SpeakerNameDecisionReason>))]
public enum SpeakerNameDecisionReason
{
    None = 0,
    AutoAppliedHighConfidence = 1,
    SuggestedBelowAutoApplyThreshold = 2,
    SuggestedAmbiguousProfileMargin = 3,
    SuggestedProfileNeedsMoreSamples = 4,
    SuggestedSampleTooShort = 5,
    SuggestedDuplicateProfileCandidate = 6,
    SuggestedHighConfidence = 7,
}

public sealed record SpeakerIdentity(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("isUserEdited")] bool IsUserEdited,
    [property: JsonPropertyName("profileId")] string? ProfileId = null,
    [property: JsonPropertyName("nameSource")] SpeakerNameSource NameSource = SpeakerNameSource.None,
    [property: JsonPropertyName("confidence")] double? Confidence = null,
    [property: JsonPropertyName("suggestedDisplayName")] string? SuggestedDisplayName = null,
    [property: JsonPropertyName("decisionReason")] SpeakerNameDecisionReason? DecisionReason = null);

public sealed record SpeakerTurn(
    [property: JsonPropertyName("speakerId")] string SpeakerId,
    [property: JsonPropertyName("start")] TimeSpan Start,
    [property: JsonPropertyName("end")] TimeSpan End);

/// <summary>Auditable, user-confirmed canonical mapping; it contains no audio or identity profile data.</summary>
public sealed record SpeakerClusterMergeMetadata(
    [property: JsonPropertyName("operationId")] string OperationId,
    [property: JsonPropertyName("artifactRevision")] string ArtifactRevision,
    [property: JsonPropertyName("sourceSpeakerIds")] IReadOnlyList<string> SourceSpeakerIds,
    [property: JsonPropertyName("canonicalSpeakerId")] string CanonicalSpeakerId,
    [property: JsonPropertyName("evidenceFingerprint")] string EvidenceFingerprint,
    [property: JsonPropertyName("createdAtUtc")] DateTimeOffset CreatedAtUtc,
    [property: JsonPropertyName("actorSource")] string ActorSource = "user");

public sealed record SpeakerVoiceSample(
    [property: JsonPropertyName("speakerId")] string SpeakerId,
    [property: JsonPropertyName("embeddingModelFileName")] string EmbeddingModelFileName,
    [property: JsonPropertyName("embeddingDimension")] int EmbeddingDimension,
    [property: JsonPropertyName("embedding")] IReadOnlyList<float> Embedding,
    [property: JsonPropertyName("speechDuration")] TimeSpan SpeechDuration,
    [property: JsonPropertyName("createdAtUtc")] DateTimeOffset CreatedAtUtc);

public sealed record DiarizationMetadata
{
    [JsonConstructor]
    public DiarizationMetadata(
        string provider,
        string segmentationModelFileName,
        string embeddingModelFileName,
        string bundleVersion,
        DiarizationAttributionMode attributionMode,
        DiarizationExecutionProvider executionProvider,
        bool gpuAccelerationRequested,
        bool gpuAccelerationAvailable,
        string? diagnosticMessage)
    {
        Provider = provider;
        SegmentationModelFileName = segmentationModelFileName;
        EmbeddingModelFileName = embeddingModelFileName;
        BundleVersion = bundleVersion;
        AttributionMode = attributionMode;
        ExecutionProvider = executionProvider;
        GpuAccelerationRequested = gpuAccelerationRequested;
        GpuAccelerationAvailable = gpuAccelerationAvailable;
        DiagnosticMessage = diagnosticMessage;
    }

    [JsonPropertyName("provider")]
    public string Provider { get; init; }

    [JsonPropertyName("segmentationModelFileName")]
    public string SegmentationModelFileName { get; init; }

    [JsonPropertyName("embeddingModelFileName")]
    public string EmbeddingModelFileName { get; init; }

    [JsonPropertyName("bundleVersion")]
    public string BundleVersion { get; init; }

    [JsonPropertyName("attributionMode")]
    public DiarizationAttributionMode AttributionMode { get; init; }

    [JsonPropertyName("executionProvider")]
    public DiarizationExecutionProvider ExecutionProvider { get; init; }

    [JsonPropertyName("gpuAccelerationRequested")]
    public bool GpuAccelerationRequested { get; init; }

    [JsonPropertyName("gpuAccelerationAvailable")]
    public bool GpuAccelerationAvailable { get; init; }

    [JsonPropertyName("diagnosticMessage")]
    public string? DiagnosticMessage { get; init; }

    [JsonPropertyName("windowReconciliation")]
    public DiarizationWindowReconciliationMetrics? WindowReconciliation { get; init; }
}

/// <summary>Aggregate counts only; contains no voice, speaker, or transcript content.</summary>
public sealed record DiarizationWindowReconciliationMetrics(
    int WindowCount,
    int RawSpeakerCount,
    int RawTurnCount,
    int? ReconciledSpeakerCount,
    int? ReconciledTurnCount,
    int SelectedSpeakerCount,
    int SelectedTurnCount,
    bool EmbeddingExtractionSucceeded);

public sealed record MeetingProcessingMetadata(
    string? TranscriptionModelFileName,
    bool HasSpeakerLabels,
    IReadOnlyList<SpeakerIdentity>? Speakers = null,
    IReadOnlyList<SpeakerTurn>? SpeakerTurns = null,
    DiarizationMetadata? DiarizationMetadata = null,
    IReadOnlyList<SpeakerVoiceSample>? SpeakerVoiceSamples = null,
    IReadOnlyList<SpeakerClusterMergeMetadata>? SpeakerClusterMerges = null)
{
    [JsonPropertyName("diarizationSourceSha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DiarizationSourceSha256 { get; init; }
    [JsonPropertyName("diarizationTurnsSha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DiarizationTurnsSha256 { get; init; }
}
