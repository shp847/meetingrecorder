using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CaptureGapTimelineTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static CaptureGapTimeline.Input Input(int index, double start, double written, double? duration) =>
        new(new CaptureTimestampPairing.Observation(index, Start.AddSeconds(start), Start.AddSeconds(written)),
            duration is null ? null : TimeSpan.FromSeconds(duration.Value));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SingleTrackRetainsReadableAudioAndReportsUncertainTiming(bool systemOnly)
    {
        var recorded = new[] { Input(0, 1, 3, 2), Input(1, 5, 6, 1) };
        var result = CaptureGapTimeline.Build(Start, Start.AddSeconds(10),
            systemOnly ? recorded : [], systemOnly ? [] : recorded, CancellationToken.None);
        var present = systemOnly ? CaptureGapTimeline.Track.System : CaptureGapTimeline.Track.Microphone;
        var absent = systemOnly ? CaptureGapTimeline.Track.Microphone : CaptureGapTimeline.Track.System;
        Assert.Equal(2, result.Spans.Count);
        Assert.All(result.Spans, span => Assert.Equal(present, span.Track));
        Assert.Contains(result.Gaps, gap => gap.Track == absent && gap.Start == TimeSpan.Zero && gap.End == TimeSpan.FromSeconds(10));
        foreach (var span in result.Spans)
            Assert.Contains(result.Gaps, gap => gap.Track == present && gap.Start <= span.Start && gap.End >= span.Start + span.Duration);
    }

    [Fact]
    public void SingleTrackDoesNotAdoptInvalidOrOverlappingChunks()
    {
        var result = CaptureGapTimeline.Build(Start, Start.AddSeconds(10),
            [Input(0, 0, 5, 5), Input(1, 2, 4, 2), Input(2, 6, 7, null)], [], CancellationToken.None);
        var span = Assert.Single(result.Spans);
        Assert.Equal(0, span.Index);
        Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.System &&
            gap.Start <= TimeSpan.FromSeconds(2) && gap.End == TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void SingleTrackWithDuplicateStartTimesDoesNotGuessWhichChunkComesFirst()
    {
        var result = CaptureGapTimeline.Build(Start, Start.AddSeconds(10),
            [Input(0, 1, 4, 3), Input(1, 1, 4, 3)], [], CancellationToken.None);
        Assert.Empty(result.Spans);
        Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.System &&
            gap.Start <= TimeSpan.FromSeconds(1) && gap.End == TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void SingleTrackRejectsWriteTimeBeforeCreationEvenForShortAudio()
    {
        Assert.Throws<InvalidDataException>(() => CaptureGapTimeline.Build(Start, Start.AddSeconds(10),
            [Input(0, 2, 1, 1)], [], CancellationToken.None));
    }

    [Fact]
    public void MarksMissingTrackAndLeadingTrailingIntervals()
    {
        var result = CaptureGapTimeline.Build(Start, Start.AddSeconds(10),
            [Input(0, 0, 1, 0), Input(1, 5, 6, 1)],
            [Input(0, 0, 1, 1), Input(1, 5, 6, 1)], CancellationToken.None);
        Assert.Equal(3, result.Spans.Count);
        Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.System && gap.Start == TimeSpan.Zero && gap.End == TimeSpan.FromSeconds(5));
        Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.Microphone && gap.Start == TimeSpan.FromSeconds(1) && gap.End == TimeSpan.FromSeconds(5));
        Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.System && gap.Start == TimeSpan.FromSeconds(6) && gap.End == TimeSpan.FromSeconds(10));
        Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.Microphone && gap.Start == TimeSpan.FromSeconds(6) && gap.End == TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void ReportsUnpairedAudioAsUncertainEvenWhenAnotherSpanOverlapsIt()
    {
        var result = CaptureGapTimeline.Build(Start, Start.AddSeconds(10),
            [Input(0, 0, 5, 5), Input(1, 2, 3, 1)],
            [Input(0, 0, 5, 5)], CancellationToken.None);
        Assert.Contains(result.Spans, span => span.Track == CaptureGapTimeline.Track.System && span.Index == 0);
        Assert.DoesNotContain(result.Spans, span => span.Track == CaptureGapTimeline.Track.System && span.Index == 1);
        Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.System &&
            gap.Start <= TimeSpan.FromSeconds(2) && gap.End >= TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void UnreadableUnpairedChunkHasNoAssumedEnd()
    {
        var result = CaptureGapTimeline.Build(Start, Start.AddSeconds(10),
            [Input(0, 0, 5, 5), Input(1, 2, 3, null)],
            [Input(0, 0, 5, 5)], CancellationToken.None);
        Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.System &&
            gap.Start <= TimeSpan.FromSeconds(2) && gap.End == TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void ConflictingAndInvalidInputsNeverBecomeAudioSpans()
    {
        var result = CaptureGapTimeline.Build(Start, Start.AddSeconds(10),
            [Input(0, 0, 1, 1), Input(1, 5, 6, null)],
            [Input(0, 0, 4, 1), Input(1, 5, 6, 1)], CancellationToken.None);
        Assert.DoesNotContain(result.Spans, span => span.Index == 0);
        Assert.DoesNotContain(result.Spans, span => span.Track == CaptureGapTimeline.Track.System && span.Index == 1);
        Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.System && gap.Start == TimeSpan.Zero && gap.End == TimeSpan.FromSeconds(10));
        Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.Microphone && gap.Start == TimeSpan.Zero && gap.End == TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void RejectsOverlappingOrOutOfWindowSpansWithoutClaimingCoverage()
    {
        var result = CaptureGapTimeline.Build(Start, Start.AddSeconds(10),
            [Input(0, 0, 5, 5), Input(1, 4, 8, 4), Input(2, 9, 12, 3)],
            [Input(0, 0, 5, 5), Input(1, 4, 8, 4), Input(2, 9, 12, 3)], CancellationToken.None);
        Assert.DoesNotContain(result.Spans, span => span.Index == 1 || span.Index == 2);
        Assert.Contains(result.Gaps, gap => gap.Start <= TimeSpan.FromSeconds(4) && gap.End >= TimeSpan.FromSeconds(8));
        Assert.Contains(result.Gaps, gap => gap.Start <= TimeSpan.FromSeconds(9) && gap.End == TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void KeepsNonoverlappingTailAndMarksSmallOverlapAsUncertain()
    {
        var result = CaptureGapTimeline.Build(Start, Start.AddSeconds(3),
            [Input(0, 0, 2, 2), Input(1, 1.8, 3, 1.2)],
            [Input(0, 0, 2, 2), Input(1, 1.8, 3, 1.2)], CancellationToken.None);
        var later = Assert.Single(result.Spans.Where(span => span.Track == CaptureGapTimeline.Track.System && span.Index == 1));
        Assert.Equal(TimeSpan.FromSeconds(2), later.Start);
        Assert.Equal(TimeSpan.FromSeconds(.2), later.InputOffset);
        Assert.Equal(TimeSpan.FromSeconds(1), later.Duration);
        Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.System &&
            gap.Start == TimeSpan.FromSeconds(1.8) && gap.End == TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void HandlesThousandsOfPairsAndCancellation()
    {
        const int total = 4097;
        var system = Enumerable.Range(0, total).Select(index => Input(index, index * 2, index * 2 + 1, 1)).ToArray();
        var microphone = Enumerable.Range(0, total).Select(index => Input(index, index * 2, index * 2 + 1, 1)).ToArray();
        var result = CaptureGapTimeline.Build(Start, Start.AddSeconds(total * 2), system, microphone, CancellationToken.None);
        Assert.Equal(total * 2, result.Spans.Count);
        Assert.Equal(total * 2, result.Gaps.Count);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => CaptureGapTimeline.Build(Start, Start.AddSeconds(1), [], [], cancellation.Token));
    }

    [Fact]
    public void EmptyInputsReportBothTracksMissing()
    {
        var result = CaptureGapTimeline.Build(Start, Start.AddSeconds(3), [], [], CancellationToken.None);
        Assert.Empty(result.Spans);
        Assert.Equal(2, result.Gaps.Count);
        Assert.All(result.Gaps, gap =>
        {
            Assert.Equal(TimeSpan.Zero, gap.Start);
            Assert.Equal(TimeSpan.FromSeconds(3), gap.End);
        });
    }

    [Fact]
    public void UncoveredTimeIsAlwaysReportedAcrossVariedInputs()
    {
        var random = new Random(4182);
        for (var iteration = 0; iteration < 100; iteration++)
        {
            var system = Enumerable.Range(0, 12).Select(index => Input(index, index * 2, index * 2 + 1,
                random.Next(3) == 0 ? null : random.Next(2))).ToArray();
            var microphone = Enumerable.Range(0, 12).Where(_ => random.Next(4) != 0)
                .Select(index => Input(index, index * 2, index * 2 + 1, random.Next(2))).ToArray();
            var result = CaptureGapTimeline.Build(Start, Start.AddSeconds(24), system, microphone, CancellationToken.None);
            foreach (var track in new[] { CaptureGapTimeline.Track.System, CaptureGapTimeline.Track.Microphone })
            {
                var intervals = result.Spans.Where(span => span.Track == track)
                    .Select(span => (span.Start, End: span.Start + span.Duration))
                    .Concat(result.Gaps.Where(gap => gap.Track == track).Select(gap => (gap.Start, gap.End)))
                    .OrderBy(interval => interval.Start).ToArray();
                var covered = TimeSpan.Zero;
                foreach (var interval in intervals)
                {
                    Assert.True(interval.Start <= covered);
                    Assert.InRange(interval.End, interval.Start, TimeSpan.FromSeconds(24));
                    if (interval.End > covered) covered = interval.End;
                }
                Assert.Equal(TimeSpan.FromSeconds(24), covered);
            }
        }
    }
}
