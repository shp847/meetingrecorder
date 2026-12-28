using System.Text.Json.Serialization;

namespace MeetingRecorder.Core.Domain;

public sealed record MeetingSessionManifest
{
    public string SessionId { get; init; } = string.Empty;

    public MeetingPlatform Platform { get; init; }

    public string DetectedTitle { get; init; } = string.Empty;

    public MeetingIdentitySnapshot? IdentitySnapshot { get; init; }

    public DateTimeOffset StartedAtUtc { get; init; }

    public DateTimeOffset? EndedAtUtc { get; init; }

    public SessionState State { get; init; }

    public IReadOnlyList<DetectionSignal> DetectionEvidence { get; init; } = Array.Empty<DetectionSignal>();

    public IReadOnlyList<string> RawChunkPaths { get; init; } = Array.Empty<string>();

    public IReadOnlyList<LoopbackCaptureSegment> LoopbackCaptureSegments { get; init; } = Array.Empty<LoopbackCaptureSegment>();

    public IReadOnlyList<string> MicrophoneChunkPaths { get; init; } = Array.Empty<string>();

    public IReadOnlyList<MicrophoneCaptureSegment> MicrophoneCaptureSegments { get; init; } = Array.Empty<MicrophoneCaptureSegment>();

    public IReadOnlyList<CaptureTimelineEntry> CaptureTimeline { get; init; } = Array.Empty<CaptureTimelineEntry>();

    public string? MergedAudioPath { get; init; }

    public ImportedSourceAudioInfo? ImportedSourceAudio { get; init; }

    /// <summary>Durable request to resume an explicitly queued pass after import restaging is possible.</summary>
    public ImportedWorkResumeRequest? ImportedWorkResume { get; init; }

    /// <summary>Import recovery needs review; the timestamp starts its audio review period.</summary>
    public DateTimeOffset? ImportedWorkReviewSinceUtc { get; init; }

    public DateTimeOffset? ImportedWorkReviewRetryAfterUtc { get; init; }

    public string? ProjectName { get; init; }

    public IReadOnlyList<string> KeyAttendees { get; init; } = Array.Empty<string>();

    public DetectedAudioSource? DetectedAudioSource { get; init; }

    public IReadOnlyList<MeetingAttendee> Attendees { get; init; } = Array.Empty<MeetingAttendee>();

    public MeetingProcessingOverrides? ProcessingOverrides { get; init; }

    public MeetingProcessingMetadata? ProcessingMetadata { get; init; }

    public ProcessingStageStatus TranscriptionStatus { get; init; } =
        new("transcription", StageExecutionState.NotStarted, DateTimeOffset.UtcNow, null);

    public ProcessingStageStatus DiarizationStatus { get; init; } =
        new("diarization", StageExecutionState.NotStarted, DateTimeOffset.UtcNow, null);

    public ProcessingStageStatus SummarizationStatus { get; init; } =
        new("summarization", StageExecutionState.NotStarted, DateTimeOffset.UtcNow, null);

    public MeetingSummary? Summary { get; init; }

    public ProcessingStageStatus PublishStatus { get; init; } =
        new("publish", StageExecutionState.NotStarted, DateTimeOffset.UtcNow, null);

    public string? ErrorSummary { get; init; }

    /// <summary>Quality state of the current generated transcript revision; null denotes legacy unknown.</summary>
    public TranscriptRevisionQuality? TranscriptRevisionQuality { get; init; }

    public TranscriptQualityRevisionBinding? TranscriptQualityRevisionBinding { get; init; }

    /// <summary>Typed reason for a transcription prerequisite failure; not a retry authorization.</summary>
    public ProcessingBlockReason? TranscriptionBlockReason { get; init; }

    /// <summary>Model bytes already tried by unattended first-pass recovery.</summary>
    public string? AutomaticModelRecoverySha256 { get; init; }

    public string? AutomaticModelRecoveryAudioSha256 { get; init; }

    public string? AutomaticModelRecoveryPublishedAudioSha256 { get; init; }

    public Guid? AutomaticModelRecoveryAttemptId { get; init; }

    /// <summary>Ownership protocol bound to this automatic recovery attempt, if any.</summary>
    public int? AutomaticModelRecoveryOwnershipVersion { get; init; }

    public int AutomaticModelRecoveryAttemptCount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AutomaticStorageRecoveryAttemptCount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTimeOffset? AutomaticStorageRecoveryFirstFailureAtUtc { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? AutomaticStorageRecoveryGeneration { get; init; }

    public DateTimeOffset? AutomaticModelRecoveryRetryAfterUtc { get; init; }

    public string? PublishedAudioSourceSha256 { get; init; }

    public string? PublishedAudioSha256 { get; init; }

    /// <summary>Verified final source awaiting cleanup after the published copy became authoritative.</summary>
    public PendingPublishedAudioCleanup? PendingPublishedAudioCleanup { get; init; }

    /// <summary>Visible provenance when an older transcript was recovered without verified source identity.</summary>
    public string? TranscriptRecoveryNote { get; init; }

    public PartialAudioRecoveryInfo? PartialAudioRecovery { get; init; }

    public DateTimeOffset? AudioRetentionVerifiedAtUtc { get; init; }

    public IReadOnlyList<AudioRetentionFileVersion>? AudioRetentionPlaybackVersions { get; init; }

    /// <summary>Local playback removal was submitted; OneDrive cloud propagation is not confirmed.</summary>
    public DateTimeOffset? PlaybackAudioExpiredAtUtc { get; init; }

    /// <summary>Audio expiry was admitted but may have been interrupted before all files were removed.</summary>
    public DateTimeOffset? PlaybackAudioExpiryStartedAtUtc { get; init; }

    public DateTimeOffset? FailedAudioExpiredAtUtc { get; init; }

    // Recorded only when the Teams accessibility tree proves this was playback.
    public TeamsRecordingPlaybackProvenance? TeamsRecordingPlayback { get; init; }
}

public sealed record PendingPublishedAudioCleanup(string OriginalPath, string PublishedPath, string OriginalSha256, string PublishedSha256);

public enum ImportedWorkResumeStage { FullPass = 0, Transcript = 1, Diarization = 2, Summary = 3 }

public sealed record ImportedWorkResumeRequest(
    int Version, Guid RetentionIntent, Guid ImportJobId, ImportedWorkResumeStage Stage,
    Guid? StagedWorkId, string? StagedWorkRevision, DateTimeOffset? RetryAfterUtc)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Version == 1 && RetentionIntent != Guid.Empty && ImportJobId != Guid.Empty &&
        Enum.IsDefined(Stage) &&
        (StagedWorkId is null && StagedWorkRevision is null ||
         StagedWorkId is { } id && id != Guid.Empty && !string.IsNullOrWhiteSpace(StagedWorkRevision) && StagedWorkRevision.Length <= 1024);
}

public sealed record AudioRetentionFileVersion(string Path, long Length, long LastWriteTimeUtcTicks, string? FileIdentity = null);

public sealed record PartialAudioRecoveryPart(string Track, int Index, string FileName, TimeSpan? Start, TimeSpan Duration);
public sealed record PartialAudioRecoveryGap(string Track, int Index, TimeSpan? Start, TimeSpan? End);
public sealed record PartialAudioRecoveryInfo(IReadOnlyList<PartialAudioRecoveryPart> Parts, IReadOnlyList<PartialAudioRecoveryGap> Gaps)
{
    public bool IsSegmentedCapture { get; init; }
}

public sealed record TeamsRecordingPlaybackProvenance(
    string RecordingId,
    string NormalizedTitle,
    string LocalDate,
    DateTimeOffset LastObservedAtUtc)
{
    public const string DetectionSignalSource = "teams-recording-playback";

    public string GroupKey => $"{RecordingId.Trim().ToUpperInvariant()}|{LocalDate}";
}

public enum ExternalAudioImportMethod
{
    WatchedFolder = 0,
    FilePicker = 1,
    DragDrop = 2,
    ImportInbox = 3,
}

public sealed record ImportedSourceAudioInfo
{
    public ImportedSourceAudioInfo()
    {
    }

    public ImportedSourceAudioInfo(
        string originalPath,
        long sourceSizeBytes,
        DateTimeOffset sourceLastWriteUtc)
        : this(
            originalPath,
            sourceSizeBytes,
            sourceLastWriteUtc,
            Path.GetFileName(originalPath),
            ExternalAudioImportMethod.WatchedFolder,
            probedDuration: null,
            sourceRetained: true)
    {
    }

    public ImportedSourceAudioInfo(
        string originalPath,
        long sourceSizeBytes,
        DateTimeOffset sourceLastWriteUtc,
        string? sourceDisplayName,
        ExternalAudioImportMethod importMethod,
        TimeSpan? probedDuration,
        bool sourceRetained)
    {
        OriginalPath = originalPath;
        SourceSizeBytes = sourceSizeBytes;
        SourceLastWriteUtc = sourceLastWriteUtc;
        SourceDisplayName = sourceDisplayName ?? string.Empty;
        ImportMethod = importMethod;
        ProbedDuration = probedDuration;
        SourceRetained = sourceRetained;
    }

    public string OriginalPath { get; init; } = string.Empty;

    public long SourceSizeBytes { get; init; }

    public DateTimeOffset SourceLastWriteUtc { get; init; }

    public string SourceDisplayName { get; init; } = string.Empty;

    public ExternalAudioImportMethod ImportMethod { get; init; } = ExternalAudioImportMethod.WatchedFolder;

    public TimeSpan? ProbedDuration { get; init; }

    public bool SourceRetained { get; init; } = true;

    /// <summary>
    /// The app-owned published stem selected for this imported session. Legacy
    /// manifests omit it and continue to use their read-only source-stem
    /// catalog projection until they are processed again.
    /// </summary>
    public string? OutputStem { get; init; }
}

public sealed record MicrophoneCaptureSegment(
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc,
    IReadOnlyList<string> ChunkPaths);
