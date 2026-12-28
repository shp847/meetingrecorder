namespace MeetingRecorder.Core.Services;

// Metadata-only hints for recovery. A pair is not proof of audio identity or
// coverage; callers must validate inputs and mark missing intervals separately.
internal static class CaptureTimestampPairing
{
    internal sealed record Observation(int Index, DateTimeOffset CreatedAt, DateTimeOffset WrittenAt);
    internal enum PairState { Aligned, ConflictingEnd }
    internal sealed record Pair(int SystemIndex, int MicrophoneIndex, PairState State);
    internal sealed record Result(IReadOnlyList<Pair> Pairs, IReadOnlyList<int> UnmatchedSystem,
        IReadOnlyList<int> UnmatchedMicrophone, IReadOnlyList<int> AmbiguousSystem,
        IReadOnlyList<int> AmbiguousMicrophone);

    internal static Result Match(IReadOnlyList<Observation> system, IReadOnlyList<Observation> microphone,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(microphone);
        token.ThrowIfCancellationRequested();
        if (system.Count > 100_000 || microphone.Count > 100_000)
            throw new InvalidDataException("There are too many capture chunks to pair safely.");
        var left = ValidateAndSort(system);
        var right = ValidateAndSort(microphone);
        var leftCandidates = Candidates(left, right, token);
        var rightCandidates = Candidates(right, left, token);
        var pairs = new List<Pair>();
        var unmatchedLeft = new List<int>();
        var unmatchedRight = new List<int>();
        var ambiguousLeft = new List<int>();
        var ambiguousRight = new List<int>();
        var usedRight = new bool[right.Length];
        for (var index = 0; index < left.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var (count, candidate) = leftCandidates[index];
            if (count == 0) { unmatchedLeft.Add(left[index].Index); continue; }
            if (count != 1 || rightCandidates[candidate].Count != 1)
            { ambiguousLeft.Add(left[index].Index); continue; }
            var other = right[candidate];
            var closeDifference = Math.Abs(left[index].WrittenAt.UtcTicks - other.WrittenAt.UtcTicks);
            pairs.Add(new(left[index].Index, other.Index, closeDifference <= TimeSpan.FromSeconds(2).Ticks
                ? PairState.Aligned : PairState.ConflictingEnd));
            usedRight[candidate] = true;
        }
        for (var index = 0; index < right.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (usedRight[index]) continue;
            if (rightCandidates[index].Count == 0) unmatchedRight.Add(right[index].Index);
            else ambiguousRight.Add(right[index].Index);
        }
        return new(pairs.AsReadOnly(), unmatchedLeft.AsReadOnly(), unmatchedRight.AsReadOnly(),
            ambiguousLeft.AsReadOnly(), ambiguousRight.AsReadOnly());
    }

    private static Observation[] ValidateAndSort(IReadOnlyList<Observation> source)
    {
        var items = source.ToArray();
        if (items.Any(item => item is null || item.Index < 0 || item.CreatedAt == default ||
                item.WrittenAt == default || item.WrittenAt < item.CreatedAt) ||
            items.Select(item => item.Index).Distinct().Count() != items.Length)
            throw new InvalidDataException("Capture timestamp metadata is invalid.");
        return items.OrderBy(item => item.CreatedAt.UtcTicks).ThenBy(item => item.Index).ToArray();
    }

    private static (int Count, int Candidate)[] Candidates(Observation[] source, Observation[] target,
        CancellationToken token)
    {
        var result = new (int Count, int Candidate)[source.Length];
        var start = 0;
        var end = 0;
        var tolerance = TimeSpan.FromSeconds(1).Ticks;
        for (var index = 0; index < source.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var ticks = source[index].CreatedAt.UtcTicks;
            while (start < target.Length && target[start].CreatedAt.UtcTicks < ticks - tolerance) start++;
            if (end < start) end = start;
            while (end < target.Length && target[end].CreatedAt.UtcTicks <= ticks + tolerance) end++;
            result[index] = (end - start, end - start == 1 ? start : -1);
        }
        return result;
    }
}
