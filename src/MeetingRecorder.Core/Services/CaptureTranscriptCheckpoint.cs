using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

// A checkpoint preserves transcript progress. Its digest detects edits but is
// not authentication or authority to delete any audio or transcript.
internal static class CaptureTranscriptCheckpoint
{
    internal sealed record Word(string Text, long StartTicks, long EndTicks);
    internal sealed record Segment(long StartTicks, long EndTicks, string? SpeakerId, string? SpeakerLabel,
        string Text, string? SegmentId, Word[]? TimedWords, string? RecoveryPart, bool RecoveryTimestampRelative,
        string? SourceSpeakerLabel, string? ManualSplitId, string? SourceSegmentId, int SourceTextOffset, bool HasReliableTiming);
    internal sealed record Payload(int Version, string SessionId, int Index, long StartTicks, long DurationTicks,
        string AudioSha256, string AudioIdentity, string? Provider, string? ModelName,
        TranscriptionProducerIdentity? Producer, Segment[] Segments);
    private sealed record Envelope(Payload Payload, string Sha256);
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 16 };
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static Payload Create(string sessionId, int index, TimeSpan start, TimeSpan duration, string audioSha256,
        string audioIdentity, string? provider, string? modelName, TranscriptionProducerIdentity? producer,
        IReadOnlyList<TranscriptSegment> segments) => new(2, sessionId, index, start.Ticks, duration.Ticks,
            audioSha256, audioIdentity, provider, modelName, producer,
            segments.Select(segment => new Segment(segment.Start.Ticks, segment.End.Ticks, segment.SpeakerId, segment.SpeakerLabel,
                segment.Text, segment.SegmentId, segment.TimedWords?.Select(word => new Word(word.Text, word.Start.Ticks, word.End.Ticks)).ToArray(),
                segment.RecoveryPart, segment.RecoveryTimestampRelative, segment.SourceSpeakerLabel, segment.ManualSplitId,
                segment.SourceSegmentId, segment.SourceTextOffset, segment.HasReliableTiming)).ToArray());

    internal static string? Encode(Payload? payload)
    {
        if (!Valid(payload)) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Options);
        if (bytes.Length > CaptureRecoverySpaceBudget.MaximumTranscriptFileBytes) return null;
        var content = JsonSerializer.Serialize(new Envelope(payload!, Convert.ToHexString(SHA256.HashData(bytes))), Options);
        return Encoding.UTF8.GetByteCount(content) + Encoding.UTF8.GetPreamble().Length <= CaptureRecoverySpaceBudget.MaximumTranscriptFileBytes
            ? content : null;
    }

    internal static Payload? Read(string content)
    {
        if (string.IsNullOrEmpty(content) || content.Length > CaptureRecoverySpaceBudget.MaximumTranscriptFileBytes) return null;
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(content, Options);
            if (envelope is null || !Valid(envelope.Payload) || !Hash(envelope.Sha256)) return null;
            var canonical = Encode(envelope.Payload);
            return string.Equals(canonical, content, StringComparison.Ordinal) ? envelope.Payload : null;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException or OverflowException)
        { return null; }
    }

    internal static bool CanReuse(Payload? payload, string sessionId, int index, TimeSpan start, TimeSpan duration,
        string audioSha256, string audioIdentity, TranscriptionProducerIdentity? producer) =>
        CanReuseContent(payload, sessionId, index, start, duration, audioSha256, producer) &&
        string.Equals(payload!.AudioIdentity, audioIdentity, StringComparison.Ordinal);

    internal static bool CanReuseContent(Payload? payload, string sessionId, int index, TimeSpan start, TimeSpan duration,
        string audioSha256, TranscriptionProducerIdentity? producer) =>
        Valid(payload) && producer is not null && payload!.Producer == producer && payload.SessionId == sessionId &&
        payload.Index == index && payload.StartTicks == start.Ticks && payload.DurationTicks == duration.Ticks &&
        string.Equals(payload.AudioSha256, audioSha256, StringComparison.Ordinal);

    internal static TranscriptSegment[] Restore(Payload payload) => payload.Segments.Select(segment =>
        new TranscriptSegment(TimeSpan.FromTicks(segment.StartTicks), TimeSpan.FromTicks(segment.EndTicks), segment.SpeakerId,
            segment.SpeakerLabel, segment.Text, segment.SegmentId)
        {
            TimedWords = segment.TimedWords?.Select(word => new TimedWord(word.Text, TimeSpan.FromTicks(word.StartTicks), TimeSpan.FromTicks(word.EndTicks))).ToArray(),
            RecoveryPart = segment.RecoveryPart, RecoveryTimestampRelative = segment.RecoveryTimestampRelative,
            SourceSpeakerLabel = segment.SourceSpeakerLabel, ManualSplitId = segment.ManualSplitId,
            SourceSegmentId = segment.SourceSegmentId, SourceTextOffset = segment.SourceTextOffset, HasReliableTiming = segment.HasReliableTiming,
        }).ToArray();

    private static bool Valid(Payload? payload)
    {
        if (payload is not { Version: 2, Index: > 0 and <= 100000, StartTicks: >= 0, DurationTicks: > 0,
                Segments: not null } || payload.DurationTicks > TimeSpan.FromHours(3).Ticks ||
            payload.StartTicks > long.MaxValue - payload.DurationTicks || string.IsNullOrWhiteSpace(payload.SessionId) ||
            payload.SessionId.Length > 128 || !Unicode(payload.SessionId) || !Unicode(payload.Provider) || !Unicode(payload.ModelName) ||
            !Hash(payload.AudioSha256) || !Identity(payload.AudioIdentity) ||
            payload.Provider is { Length: > 512 } || payload.ModelName is { Length: > 512 } || payload.Segments.Length > 100000 ||
            payload.Producer is { } producer && (string.IsNullOrWhiteSpace(producer.ProviderId) || producer.ProviderId.Length > 256 ||
                string.IsNullOrWhiteSpace(producer.LanguagePolicy) || producer.LanguagePolicy.Length > 256 ||
                !Unicode(producer.ProviderId) || !Unicode(producer.LanguagePolicy) ||
                !Hash(producer.ModelSha256) || !Hash(producer.WorkerSha256))) return false;
        var end = payload.StartTicks + payload.DurationTicks;
        foreach (var segment in payload.Segments)
        {
            if (segment is null || segment.StartTicks < payload.StartTicks || segment.EndTicks <= segment.StartTicks ||
                segment.EndTicks > end || segment.Text is null || segment.Text.Length > 1_000_000 ||
                !Unicode(segment.Text) || !Unicode(segment.SpeakerId) || !Unicode(segment.SpeakerLabel) ||
                !Unicode(segment.SegmentId) || !Unicode(segment.RecoveryPart) || !Unicode(segment.SourceSpeakerLabel) ||
                !Unicode(segment.ManualSplitId) || !Unicode(segment.SourceSegmentId) ||
                segment.SourceTextOffset < 0 || segment.TimedWords is { Length: > 100000 }) return false;
            if (segment.TimedWords is not null && segment.TimedWords.Any(word => word is null || word.Text is null ||
                !Unicode(word.Text) || word.StartTicks < segment.StartTicks || word.EndTicks <= word.StartTicks || word.EndTicks > segment.EndTicks)) return false;
        }
        return true;
    }

    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit) &&
        string.Equals(value, value.ToUpperInvariant(), StringComparison.Ordinal);
    private static bool Identity(string? value) => value is { Length: 25 } && value[8] == ':' &&
        value.Where((_, index) => index != 8).All(char.IsAsciiHexDigit) && value[9..].Any(character => character != '0');
    private static bool Unicode(string? value)
    {
        if (value is null) return true;
        try { _ = StrictUtf8.GetByteCount(value); return true; }
        catch (EncoderFallbackException) { return false; }
    }
}
