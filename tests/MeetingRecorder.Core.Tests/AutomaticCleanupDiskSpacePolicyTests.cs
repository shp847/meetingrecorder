using MeetingRecorder.App.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class AutomaticCleanupDiskSpacePolicyTests
{
    [Theory]
    [InlineData(0L, true)]
    [InlineData(21474836479L, true)]
    [InlineData(21474836480L, false)]
    [InlineData(21474836481L, false)]
    public void OptionalCleanupWaitsForWorkDriveReserve(long freeBytes, bool expected)
    {
        var work = Path.Combine(Path.GetTempPath(), "meeting-work");
        Assert.Equal(expected, AutomaticCleanupDiskSpacePolicy.ShouldPause(work, _ => freeBytes));
    }

    [Fact]
    public void UnknownWorkDrivePausesOptionalCleanup()
    {
        Assert.True(AutomaticCleanupDiskSpacePolicy.ShouldPause(null));
        Assert.True(AutomaticCleanupDiskSpacePolicy.ShouldPause(Path.GetTempPath(), _ => throw new IOException()));
    }
}
