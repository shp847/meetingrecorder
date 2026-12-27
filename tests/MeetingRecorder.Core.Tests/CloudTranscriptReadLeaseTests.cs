using System.Text;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CloudTranscriptReadLeaseTests
{
    [Theory]
    [InlineData(0x400u, 0x09u, true, true)]
    [InlineData(0x400u, 0x19u, true, false)]
    [InlineData(0x1400u, 0x09u, true, false)]
    [InlineData(0x400u, 0x09u, false, false)]
    [InlineData(0u, 0u, false, true)]
    public void CloudReadAdmissionRequiresFullyLocalTrustedContent(uint attributes, uint state, bool configuredRoot, bool expected)
    {
        Assert.Equal(expected, CloudPublicationState.Evaluate(attributes, state, configuredRoot).CanRead);
    }

    [Theory]
    [InlineData(0x400u, 0x09u, true, true)]
    [InlineData(0x400u, 0x01u, true, false)]
    [InlineData(0u, 0u, true, false)]
    [InlineData(0u, 0u, false, true)]
    public void DurableTranscriptRequiresSyncedCloudContent(uint attributes, uint state, bool configuredRoot, bool expected)
    {
        Assert.Equal(expected, CloudPublicationState.Evaluate(attributes, state, configuredRoot).PublicationReady);
    }

    [Fact]
    public async Task LocalTranscriptRemainsReadableAndProtectedUntilRelease()
    {
        var root = Path.Combine(Path.GetTempPath(), "transcript-read-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, new string('a', 80), new string('b', 80), "transcript.md");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            await File.WriteAllTextAsync(path, "Synthetic transcript");
            await using (var lease = CloudTranscriptReadLease.Open(path, root))
            {
                Assert.True(lease.IsStillValid());
                Assert.True(lease.IsDurable());
                using var reader = new StreamReader(lease.Content, Encoding.UTF8, true, 1024, leaveOpen: true);
                Assert.Equal("Synthetic transcript", await reader.ReadToEndAsync());
                Assert.True(lease.IsStillValid());
                Assert.Throws<IOException>(() => File.WriteAllText(path, "changed"));
                Assert.Throws<IOException>(() => File.Delete(path));
            }
            await File.WriteAllTextAsync(path, "After release");
            Assert.Equal("After release", await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void FileOutsideConfiguredRootIsNotOpened()
    {
        var root = Path.Combine(Path.GetTempPath(), "transcript-read-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "transcript.md");
        File.WriteAllText(path, "Synthetic transcript");
        try { Assert.Throws<IOException>(() => CloudTranscriptReadLease.Open(path, Path.Combine(root, "other"))); }
        finally { Directory.Delete(root, recursive: true); }
    }
}
