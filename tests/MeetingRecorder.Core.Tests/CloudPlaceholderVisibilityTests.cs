using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CloudPlaceholderVisibilityTests
{
    [Fact]
    public void ExposesPlaceholdersAndRestoresPreviousThreadMode()
    {
        var calls = new List<sbyte>();
        sbyte Set(sbyte mode) { calls.Add(mode); return 1; }
        using (var visibility = CloudPlaceholderVisibility.Enter(Set, isWindows: true))
            Assert.True(visibility.Available);
        Assert.Equal(new sbyte[] { 2, 1 }, calls);
    }

    [Fact]
    public void FailedExposureIsUnavailableAndDoesNotRestoreAnErrorCode()
    {
        var calls = new List<sbyte>();
        sbyte Set(sbyte mode) { calls.Add(mode); return -1; }
        using (var visibility = CloudPlaceholderVisibility.Enter(Set, isWindows: true))
            Assert.False(visibility.Available);
        Assert.Equal(new sbyte[] { 2 }, calls);
    }

    [Fact]
    public void MissingApiFailsClosed()
    {
        using var visibility = CloudPlaceholderVisibility.Enter(_ => throw new EntryPointNotFoundException(), isWindows: true);
        Assert.False(visibility.Available);
    }

    [Fact]
    public void NestedChecksRestoreTheOuterModeBeforeRestoringTheOriginal()
    {
        sbyte current = 1;
        sbyte Set(sbyte mode) { var previous = current; current = mode; return previous; }
        using (CloudPlaceholderVisibility.Enter(Set, isWindows: true))
        {
            Assert.Equal(2, current);
            using (CloudPlaceholderVisibility.Enter(Set, isWindows: true)) Assert.Equal(2, current);
            Assert.Equal(2, current);
        }
        Assert.Equal(1, current);
    }
}
