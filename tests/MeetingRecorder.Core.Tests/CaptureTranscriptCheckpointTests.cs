using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CaptureTranscriptCheckpointTests
{
    private static readonly string AudioHash = new('A', 64);
    private const string AudioIdentity = "12345678:1234567890ABCDEF";
    private static readonly TranscriptionProducerIdentity Producer = new("whisper-net", "auto-v1", new string('B', 64), new string('C', 64));

    [Fact]
    public void RoundTripsAllTranscriptFieldsAndRequiresMatchingEvidence()
    {
        var segment = new TranscriptSegment(TimeSpan.FromSeconds(5.1), TimeSpan.FromSeconds(6.5), "speaker", "label", "synthetic", "id")
        {
            TimedWords = [new TimedWord("synthetic", TimeSpan.FromSeconds(5.1), TimeSpan.FromSeconds(6.5))],
            RecoveryPart = "part", RecoveryTimestampRelative = true, SourceSpeakerLabel = "source",
            ManualSplitId = "split", SourceSegmentId = "old", SourceTextOffset = 3, HasReliableTiming = false,
        };
        var payload = CaptureTranscriptCheckpoint.Create("session", 1, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2),
            AudioHash, AudioIdentity, "provider", "model", Producer, [segment]);
        var encoded = CaptureTranscriptCheckpoint.Encode(payload)!;
        var decoded = CaptureTranscriptCheckpoint.Read(encoded);
        Assert.NotNull(decoded);
        Assert.True(CaptureTranscriptCheckpoint.CanReuse(decoded, "session", 1, TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(2), AudioHash, AudioIdentity, Producer));
        Assert.False(CaptureTranscriptCheckpoint.CanReuse(decoded, "session", 1, TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(2), AudioHash, AudioIdentity, Producer with { ModelSha256 = new string('D', 64) }));
        Assert.False(CaptureTranscriptCheckpoint.CanReuse(decoded, "session", 1, TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(2), AudioHash, AudioIdentity, null));
        var restored = Assert.Single(CaptureTranscriptCheckpoint.Restore(decoded));
        Assert.Equal(segment.Start, restored.Start);
        Assert.Equal(segment.End, restored.End);
        Assert.Equal(segment.Text, restored.Text);
        Assert.Equal(segment.TimedWords, restored.TimedWords);
        Assert.Equal(segment.SourceSpeakerLabel, restored.SourceSpeakerLabel);
        Assert.Equal(segment.ManualSplitId, restored.ManualSplitId);
        Assert.Equal(segment.SourceSegmentId, restored.SourceSegmentId);
        Assert.Equal(segment.SourceTextOffset, restored.SourceTextOffset);
        Assert.Equal(segment.HasReliableTiming, restored.HasReliableTiming);
    }

    [Fact]
    public void RejectsEditedOrNoncanonicalCheckpointsWithoutDiscardingThem()
    {
        var payload = CaptureTranscriptCheckpoint.Create("session", 1, TimeSpan.Zero, TimeSpan.FromSeconds(2),
            AudioHash, AudioIdentity, "provider", "model", Producer,
            [new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), null, "synthetic")]);
        var encoded = CaptureTranscriptCheckpoint.Encode(payload)!;
        Assert.Null(CaptureTranscriptCheckpoint.Read(encoded.Replace("synthetic", "changedxx", StringComparison.Ordinal)));
        Assert.Null(CaptureTranscriptCheckpoint.Read(encoded + " "));
        Assert.Null(CaptureTranscriptCheckpoint.Read(encoded[..^1]));
        Assert.Null(CaptureTranscriptCheckpoint.Read(encoded.Replace("\"version\":2", "\"version\":3", StringComparison.Ordinal)));
        Assert.NotNull(CaptureTranscriptCheckpoint.Read(encoded));
    }

    [Fact]
    public void RejectsOutOfRangeSegmentsAndDifferentAudioOrTimeline()
    {
        var payload = CaptureTranscriptCheckpoint.Create("session", 1, TimeSpan.Zero, TimeSpan.FromSeconds(1),
            AudioHash, AudioIdentity, "provider", "model", Producer,
            [new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), null, "synthetic")]);
        Assert.Null(CaptureTranscriptCheckpoint.Encode(payload with { Segments = [payload.Segments[0] with { EndTicks = TimeSpan.FromSeconds(2).Ticks }] }));
        Assert.False(CaptureTranscriptCheckpoint.CanReuse(payload, "session", 1, TimeSpan.Zero, TimeSpan.FromSeconds(1),
            new string('E', 64), AudioIdentity, Producer));
        Assert.False(CaptureTranscriptCheckpoint.CanReuse(payload, "session", 1, TimeSpan.Zero, TimeSpan.FromSeconds(2),
            AudioHash, AudioIdentity, Producer));
        Assert.False(CaptureTranscriptCheckpoint.CanReuse(payload, "session", 1, TimeSpan.Zero, TimeSpan.FromSeconds(1),
            AudioHash, "12345678:1234567890ABCDE0", Producer));
        Assert.Null(CaptureTranscriptCheckpoint.Encode(payload with { Segments = [payload.Segments[0] with { Text = "\ud800" }] }));
    }
}
