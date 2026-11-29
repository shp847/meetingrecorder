using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CloudRecoveryEnvironmentTests
{
    [Theory]
    [InlineData(0u, false)]
    [InlineData(1u, true)]
    [InlineData(2u, false)]
    [InlineData(4u, false)]
    [InlineData(0x10001u, false)]
    [InlineData(0x40001u, false)]
    public void OnlyExplicitlyUnrestrictedNetworksAreAllowed(uint cost, bool expected) =>
        Assert.Equal(expected, CloudRecoveryEnvironment.IsConfirmedUnmeteredCost(cost));

    [Fact]
    public void MetadataDistinguishesCloudFilesOtherReparsePointsAndInvalidStates()
    {
        Assert.Equal(RecoveryFileKind.Local, CloudRecoveryEnvironment.Classify(FileAttributes.Normal, 0));
        Assert.Equal(RecoveryFileKind.HydratedCloud, CloudRecoveryEnvironment.Classify(FileAttributes.ReparsePoint, 1));
        Assert.Equal(RecoveryFileKind.OfflineCloud, CloudRecoveryEnvironment.Classify(FileAttributes.ReparsePoint, 0x11));
        Assert.Equal(RecoveryFileKind.OtherReparse, CloudRecoveryEnvironment.Classify(FileAttributes.ReparsePoint, 0));
        Assert.Equal(RecoveryFileKind.Unavailable, CloudRecoveryEnvironment.Classify(FileAttributes.ReparsePoint, uint.MaxValue));
    }

    [Fact]
    public void RealLocalFileMetadataCanBeReadWithoutReadingContents()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "test");
            var result = CloudRecoveryEnvironment.Observe(path);
            Assert.Equal(RecoveryFileKind.Local, result.Kind);
            Assert.Equal(4, result.Length);
        }
        finally { File.Delete(path); }
    }
}
