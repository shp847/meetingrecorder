namespace MeetingRecorder.Core.Domain;

public enum TranscriptRevisionQuality
{
    Preliminary = 1,
    Accepted = 2,
}

// A content binding, not evidence that a model or quality benchmark was approved.
public sealed record TranscriptQualityRevisionBinding(int SchemaVersion, string SessionId, string TranscriptSha256);
