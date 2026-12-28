using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CaptureRecoverySpaceBudgetTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static MeetingSessionManifest Manifest(TimeSpan duration) => new() { StartedAtUtc = Start, EndedAtUtc = Start + duration };

    [Fact]
    public void BudgetIncludesTimelineOutputMultipleCopiesAndReserve()
    {
        var manifest = Manifest(TimeSpan.FromHours(20.48));
        var output = CaptureRecoverySpaceBudget.UpperOutputBytes(manifest, 2459);
        var required = CaptureRecoverySpaceBudget.RequiredAdmissionBytes(manifest, 2459);
        Assert.True(output > 20.48 * 3600 * 32000);
        Assert.Equal(CaptureRecoverySpaceBudget.ReserveBytes + CaptureRecoverySpaceBudget.SafetyBytes + 6 * output, required);
        Assert.InRange(required, 33L * 1024 * 1024 * 1024, 40L * 1024 * 1024 * 1024);
        var budget = new CaptureRecoverySpaceBudget("work", "audio", "transcripts", _ => 43L * 1024 * 1024 * 1024);
        Assert.True(budget.CanAdmit(manifest, 2459));
    }

    [Fact]
    public void ChecksEveryVolumeAndStopsIfFreeSpaceFalls()
    {
        var free = new Dictionary<string, long> { ["work"] = long.MaxValue, ["audio"] = long.MaxValue, ["transcripts"] = long.MaxValue };
        var budget = new CaptureRecoverySpaceBudget("work", "audio", "transcripts", path => free[path]);
        var manifest = Manifest(TimeSpan.FromHours(1));
        Assert.True(budget.CanAdmit(manifest, 10));
        budget.CheckLive();
        free["audio"] = CaptureRecoverySpaceBudget.ReserveBytes + CaptureRecoverySpaceBudget.SafetyBytes - 1;
        Assert.False(budget.CanAdmit(manifest, 10));
        Assert.Throws<IOException>(budget.CheckLive);
        free["audio"] = long.MaxValue;
        free["transcripts"] = CaptureRecoverySpaceBudget.ReserveBytes;
        Assert.Throws<IOException>(budget.CheckLive);
    }

    [Fact]
    public void CompletedStagingNeedsOnlyBoundedPublicationCopiesAndReserve()
    {
        var free = new Dictionary<string, long> { ["work"] = 25L << 30, ["audio"] = 25L << 30, ["transcripts"] = 25L << 30 };
        var budget = new CaptureRecoverySpaceBudget("work", "audio", "transcripts", path => free[path]);
        Assert.False(budget.CanAdmit(Manifest(TimeSpan.FromHours(20)), 2459));
        Assert.True(budget.CanResumePublication(2L << 30));
        free["audio"] = 23L << 30;
        Assert.True(budget.CanResumePublication(2L << 30));
        free["audio"]--;
        Assert.False(budget.CanResumePublication(2L << 30));
        Assert.False(budget.CanResumePublication(-1));
        Assert.Throws<OverflowException>(() => budget.CanResumePublication(long.MaxValue));
    }

    [Fact]
    public void RejectsInvalidDurationOrInputCount()
    {
        Assert.Throws<InvalidDataException>(() => CaptureRecoverySpaceBudget.UpperOutputBytes(Manifest(TimeSpan.Zero), 1));
        Assert.Throws<InvalidDataException>(() => CaptureRecoverySpaceBudget.UpperOutputBytes(new MeetingSessionManifest(), 1));
        Assert.Throws<InvalidDataException>(() => CaptureRecoverySpaceBudget.UpperOutputBytes(Manifest(TimeSpan.FromHours(1)), 0));
        Assert.Throws<InvalidDataException>(() => CaptureRecoverySpaceBudget.UpperOutputBytes(Manifest(TimeSpan.FromHours(1)), 8193));
    }
}
