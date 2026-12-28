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

    [Fact]
    public void PressureRunsMaintenanceMoreOftenUntilTheReserveIsRestored()
    {
        var work = Path.GetTempPath();
        Assert.Equal(TimeSpan.FromMinutes(1), AutomaticCleanupDiskSpacePolicy.MaintenanceCadence(work, _ => 0));
        Assert.False(AutomaticCleanupDiskSpacePolicy.ShouldPause(work, _ => 30L * 1024 * 1024 * 1024));
        Assert.Equal(TimeSpan.FromMinutes(1), AutomaticCleanupDiskSpacePolicy.MaintenanceCadence(work, _ => 30L * 1024 * 1024 * 1024));
        Assert.Equal(TimeSpan.FromMinutes(1), AutomaticCleanupDiskSpacePolicy.MaintenanceCadence(work, _ => 40L * 1024 * 1024 * 1024));
        Assert.Equal(TimeSpan.FromMinutes(5), AutomaticCleanupDiskSpacePolicy.MaintenanceCadence(work, _ => 48L * 1024 * 1024 * 1024));
        Assert.Equal(TimeSpan.FromMinutes(5), AutomaticCleanupDiskSpacePolicy.MaintenanceCadence(work, _ => long.MaxValue));
    }
}
