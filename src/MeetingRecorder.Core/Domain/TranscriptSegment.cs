using System.Text.Json.Serialization;

namespace MeetingRecorder.Core.Domain;

public sealed record TimedWord(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("start")] TimeSpan Start,
    [property: JsonPropertyName("end")] TimeSpan End);

public sealed record TranscriptSegment
{
    [JsonConstructor]
    public TranscriptSegment(
        TimeSpan Start,
        TimeSpan End,
        string? SpeakerId,
        string? SpeakerLabel,
        string Text,
        string? SegmentId = null)
    {
        this.Start = Start;
        this.End = End;
        this.SpeakerId = SpeakerId;
        this.SpeakerLabel = SpeakerLabel;
        this.Text = Text;
        this.SegmentId = SegmentId;
    }

    [JsonPropertyName("start")]
    public TimeSpan Start { get; init; }

    [JsonPropertyName("end")]
    public TimeSpan End { get; init; }

    [JsonPropertyName("speakerId")]
    public string? SpeakerId { get; init; }

    [JsonPropertyName("speakerLabel")]
    public string? SpeakerLabel { get; init; }

    [JsonPropertyName("text")]
    public string Text { get; init; }

    [JsonPropertyName("segmentId")]
    public string? SegmentId { get; init; }

    [JsonPropertyName("timedWords")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TimedWord>? TimedWords { get; init; }

    [JsonPropertyName("recoveryPart")]
    public string? RecoveryPart { get; init; }

    [JsonPropertyName("recoveryTimestampRelative")]
    public bool RecoveryTimestampRelative { get; init; }

    [JsonIgnore]
    public string? SourceSpeakerLabel { get; init; }

    [JsonIgnore]
    public string? ManualSplitId { get; init; }

    [JsonIgnore]
    public string? SourceSegmentId { get; init; }

    [JsonIgnore]
    public int SourceTextOffset { get; init; }

    [JsonIgnore]
    public bool HasReliableTiming { get; init; } = true;

    public TranscriptSegment(TimeSpan Start, TimeSpan End, string? SpeakerLabel, string Text)
        : this(Start, End, null, SpeakerLabel, Text)
    {
    }
}
