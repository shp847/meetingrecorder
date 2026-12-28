namespace MeetingRecorder.Core.Services;

// Conservative metadata projection only. It neither opens audio nor grants
// permission to publish or expire it. Callers must validate and hold every
// source while using these hints and must preserve the original capture.
internal static class CaptureGapTimeline
{
    internal enum Track { System, Microphone }
    internal sealed record Input(CaptureTimestampPairing.Observation Timestamp, TimeSpan? ValidDuration);
    internal sealed record Span(Track Track, int Index, TimeSpan Start, TimeSpan Duration, TimeSpan InputOffset);
    internal sealed record Gap(Track Track, TimeSpan Start, TimeSpan End);
    internal sealed record Result(IReadOnlyList<Span> Spans, IReadOnlyList<Gap> Gaps,
        CaptureTimestampPairing.Result Pairing);

    internal static Result Build(DateTimeOffset sessionStart, DateTimeOffset sessionEnd,
        IReadOnlyList<Input> system, IReadOnlyList<Input> microphone, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(microphone);
        token.ThrowIfCancellationRequested();
        if (sessionStart == default || sessionEnd <= sessionStart || system.Any(item => item is null || item.Timestamp is null) ||
            microphone.Any(item => item is null || item.Timestamp is null))
            throw new InvalidDataException("Capture timeline metadata is invalid.");
        var end = sessionEnd - sessionStart;
        var left = system.ToArray();
        var right = microphone.ToArray();
        var pairing = CaptureTimestampPairing.Match(left.Select(item => item.Timestamp).ToArray(),
            right.Select(item => item.Timestamp).ToArray(), token);
        var leftById = left.ToDictionary(item => item.Timestamp.Index);
        var rightById = right.ToDictionary(item => item.Timestamp.Index);
        var leftNext = NextStarts(left, sessionEnd);
        var rightNext = NextStarts(right, sessionEnd);
        var singleTrack = left.Length == 0 ? right : right.Length == 0 ? left : Array.Empty<Input>();
        var repeatedStarts = singleTrack.GroupBy(item => item.Timestamp.CreatedAt.UtcTicks)
            .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet();
        var spans = new List<Span>();
        var uncertain = new List<Gap>();

        foreach (var pair in pairing.Pairs)
        {
            token.ThrowIfCancellationRequested();
            var a = leftById[pair.SystemIndex];
            var b = rightById[pair.MicrophoneIndex];
            if (pair.State != CaptureTimestampPairing.PairState.Aligned)
            {
                AddUncertain(Track.System, a, leftNext[a.Timestamp.Index]);
                AddUncertain(Track.Microphone, b, rightNext[b.Timestamp.Index]);
                continue;
            }
            // Both timestamps are close, but placement remains approximate.
            AddSpan(Track.System, a, b.Timestamp.CreatedAt, leftNext[a.Timestamp.Index]);
            AddSpan(Track.Microphone, b, b.Timestamp.CreatedAt, rightNext[b.Timestamp.Index]);
        }
        foreach (var id in pairing.UnmatchedSystem.Concat(pairing.AmbiguousSystem))
            AddUnpaired(Track.System, leftById[id], leftNext[id], right.Length == 0);
        foreach (var id in pairing.UnmatchedMicrophone.Concat(pairing.AmbiguousMicrophone))
            AddUnpaired(Track.Microphone, rightById[id], rightNext[id], left.Length == 0);

        var accepted = new List<Span>();
        var gaps = new List<Gap>();
        foreach (var track in new[] { Track.System, Track.Microphone })
        {
            var cursor = TimeSpan.Zero;
            foreach (var span in spans.Where(span => span.Track == track).OrderBy(span => span.Start).ThenBy(span => span.Index))
            {
                token.ThrowIfCancellationRequested();
                var spanEnd = span.Start + span.Duration;
                if (span.Start < cursor)
                {
                    var overlap = cursor - span.Start;
                    if (overlap < TimeSpan.FromSeconds(1) && cursor < spanEnd)
                    {
                        // Keep the later, non-overlapping audio and explicitly
                        // label the conflicting interval. Raw inputs remain intact.
                        uncertain.Add(new(track, span.Start, cursor));
                        accepted.Add(span with { Start = cursor, Duration = spanEnd - cursor, InputOffset = overlap });
                        cursor = spanEnd;
                    }
                    else uncertain.Add(new(track, span.Start, spanEnd));
                    continue;
                }
                if (span.Start > cursor) gaps.Add(new(track, cursor, span.Start));
                accepted.Add(span);
                cursor = spanEnd;
            }
            if (cursor < end) gaps.Add(new(track, cursor, end));
        }
        gaps.AddRange(uncertain);
        return new(accepted.AsReadOnly(), MergeGaps(gaps).AsReadOnly(), pairing);

        void AddUnpaired(Track track, Input input, DateTimeOffset next, bool onlyTrack)
        {
            if (!onlyTrack || repeatedStarts.Contains(input.Timestamp.CreatedAt.UtcTicks))
            {
                AddUncertain(track, input, next);
                return;
            }

            // A single available track still contains recoverable speech. Its
            // timestamps have no independent track to corroborate them, so
            // retain each accepted interval as explicitly uncertain coverage.
            var before = spans.Count;
            AddSpan(track, input, input.Timestamp.CreatedAt, next);
            if (spans.Count > before)
            {
                var span = spans[^1];
                uncertain.Add(new(track, span.Start, span.Start + span.Duration));
            }
        }

        void AddSpan(Track track, Input input, DateTimeOffset anchoredAt, DateTimeOffset next)
        {
            token.ThrowIfCancellationRequested();
            var duration = input.ValidDuration;
            if (input.Timestamp.CreatedAt < sessionStart || input.Timestamp.CreatedAt >= sessionEnd ||
                anchoredAt < sessionStart || anchoredAt >= sessionEnd || duration is null || duration <= TimeSpan.Zero ||
                (duration > TimeSpan.FromSeconds(2) && duration.Value - TimeSpan.FromSeconds(2) > input.Timestamp.WrittenAt - input.Timestamp.CreatedAt) ||
                duration > sessionEnd - anchoredAt)
            {
                AddUncertain(track, input, next);
                return;
            }
            spans.Add(new(track, input.Timestamp.Index, anchoredAt - sessionStart, duration.Value, TimeSpan.Zero));
        }

        void AddUncertain(Track track, Input input, DateTimeOffset next)
        {
            token.ThrowIfCancellationRequested();
            var from = Clamp(input.Timestamp.CreatedAt);
            var until = input.Timestamp.WrittenAt > next ? input.Timestamp.WrittenAt : next;
            if (input.ValidDuration is null || input.ValidDuration < TimeSpan.Zero)
            {
                // An unreadable duration has no reliable upper bound.
                until = sessionEnd;
            }
            else if (input.ValidDuration > TimeSpan.Zero && input.Timestamp.CreatedAt < sessionEnd)
            {
                var available = sessionEnd - input.Timestamp.CreatedAt;
                var audioEnd = input.ValidDuration >= available ? sessionEnd : input.Timestamp.CreatedAt + input.ValidDuration.Value;
                if (audioEnd > until) until = audioEnd;
            }
            var to = Clamp(until);
            if (to > from) uncertain.Add(new(track, from, to));
        }

        TimeSpan Clamp(DateTimeOffset value) => value <= sessionStart ? TimeSpan.Zero :
            value >= sessionEnd ? end : value - sessionStart;
    }

    private static Dictionary<int, DateTimeOffset> NextStarts(IEnumerable<Input> inputs, DateTimeOffset sessionEnd)
    {
        var ordered = inputs.OrderBy(input => input.Timestamp.CreatedAt.UtcTicks).ThenBy(input => input.Timestamp.Index).ToArray();
        var result = new Dictionary<int, DateTimeOffset>();
        for (var index = 0; index < ordered.Length; index++)
            result.Add(ordered[index].Timestamp.Index, index + 1 < ordered.Length ? ordered[index + 1].Timestamp.CreatedAt : sessionEnd);
        return result;
    }

    internal static List<Gap> MergeGaps(IEnumerable<Gap> gaps)
    {
        var result = new List<Gap>();
        foreach (var gap in gaps.Where(gap => gap.End > gap.Start).OrderBy(gap => gap.Track).ThenBy(gap => gap.Start))
        {
            if (result.Count > 0 && result[^1].Track == gap.Track && result[^1].End >= gap.Start)
                result[^1] = result[^1] with { End = result[^1].End > gap.End ? result[^1].End : gap.End };
            else result.Add(gap);
        }
        return result;
    }
}
