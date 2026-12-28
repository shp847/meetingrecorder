using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CaptureTimestampPairingTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static CaptureTimestampPairing.Observation Item(int index, double startSeconds, double endSeconds) =>
        new(index, Start.AddSeconds(startSeconds), Start.AddSeconds(endSeconds));

    [Fact]
    public void MatchesAcrossMissingChunksAndReportsUnpairedInputs()
    {
        var result = CaptureTimestampPairing.Match(
            [Item(0, 0, 60), Item(1, 60, 120), Item(2, 120, 180), Item(3, 180, 240)],
            [Item(8, .4, 60.2), Item(9, 120.3, 180.1), Item(10, 240, 300)], CancellationToken.None);
        Assert.Equal([(0, 8), (2, 9)], result.Pairs.Select(pair => (pair.SystemIndex, pair.MicrophoneIndex)));
        Assert.All(result.Pairs, pair => Assert.Equal(CaptureTimestampPairing.PairState.Aligned, pair.State));
        Assert.Equal([1, 3], result.UnmatchedSystem);
        Assert.Equal([10], result.UnmatchedMicrophone);
        Assert.Empty(result.AmbiguousSystem);
        Assert.Empty(result.AmbiguousMicrophone);
    }

    [Fact]
    public void DoesNotChooseAnAmbiguousOrConflictingPair()
    {
        var result = CaptureTimestampPairing.Match(
            [Item(1, 0, 20), Item(2, .8, 20), Item(3, 60, 80)],
            [Item(4, .5, 20), Item(5, 60, 90)], CancellationToken.None);
        var pair = Assert.Single(result.Pairs);
        Assert.Equal((3, 5, CaptureTimestampPairing.PairState.ConflictingEnd),
            (pair.SystemIndex, pair.MicrophoneIndex, pair.State));
        Assert.Equal([1, 2], result.AmbiguousSystem);
        Assert.Equal([4], result.AmbiguousMicrophone);
        Assert.Empty(result.UnmatchedSystem);
        Assert.Empty(result.UnmatchedMicrophone);
    }

    [Fact]
    public void RejectsDuplicateIndicesAndInvalidTimes()
    {
        Assert.Throws<InvalidDataException>(() => CaptureTimestampPairing.Match(
            [Item(1, 0, 2), Item(1, 3, 4)], [], CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => CaptureTimestampPairing.Match(
            [Item(1, 2, 1)], [], CancellationToken.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => CaptureTimestampPairing.Match([], [], cancelled.Token));
    }

    [Fact]
    public void HandlesThousandsOfUnsortedChunksWithoutPairingAcrossGaps()
    {
        const int total = 4097;
        var left = Enumerable.Range(0, total).Select(index => Item(index, index * 60, index * 60 + 59)).Reverse().ToArray();
        var right = Enumerable.Range(0, total).Where(index => index != 2048)
            .Select(index => Item(index, index * 60 + .25, index * 60 + 59)).Reverse().ToArray();
        var result = CaptureTimestampPairing.Match(left, right, CancellationToken.None);
        Assert.Equal(total - 1, result.Pairs.Count);
        Assert.Equal([2048], result.UnmatchedSystem);
        Assert.Empty(result.UnmatchedMicrophone);
        Assert.Empty(result.AmbiguousSystem);
        Assert.Empty(result.AmbiguousMicrophone);
        Assert.All(result.Pairs, pair => Assert.Equal(pair.SystemIndex, pair.MicrophoneIndex));
    }
}
