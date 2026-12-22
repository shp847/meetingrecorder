using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class MeetingArtifactMutationLockTests
{
    [Fact]
    public async Task SameMeetingWaitsForReleaseAndDifferentMeetingCanProceed()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var first = Path.Combine(root, "first.json");
            var other = Path.Combine(root, "other.json");
            await using var held = await MeetingArtifactMutationLock.AcquireAsync(first, CancellationToken.None);
            await using var independent = await MeetingArtifactMutationLock.AcquireAsync(other, CancellationToken.None);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await MeetingArtifactMutationLock.AcquireAsync(first, cancellation.Token));
            await held.DisposeAsync();
            await using var reopened = await MeetingArtifactMutationLock.AcquireAsync(first, CancellationToken.None);
            Assert.True(File.Exists(first + ".artifact-lock"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
