using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

// Opt-in live validation uses one previously selected, unheld user recording.
// It never deletes or edits audio; its temporary journal is outside app data.
public sealed class CloudHydrationProviderTests
{
    [Fact]
    public async Task CurrentCloudComparisonRestoresPriorUnpinIntent()
    {
        if (Environment.GetEnvironmentVariable("MEETINGRECORDER_REAL_HYDRATION_TEST") != "1") return;
        var target = Environment.GetEnvironmentVariable("MEETINGRECORDER_TEST_AUDIO")!;
        var audioRoot = Environment.GetEnvironmentVariable("MEETINGRECORDER_TEST_AUDIO_ROOT")!;
        var hash = Environment.GetEnvironmentVariable("MEETINGRECORDER_TEST_AUDIO_HASH")!;
        var holdPath = Environment.GetEnvironmentVariable("MEETINGRECORDER_TEST_HOLD")!;
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var processing = Path.Combine(root, "processing");
        Directory.CreateDirectory(processing);
        var allowed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [target] = hash };
        bool Held() => File.Exists(holdPath);
        async Task<CloudHydrationIntent.Result> Restore() => await CloudHydrationIntent.RestoreCoreAsync(root, "synthetic-validation",
            audioRoot, allowed, Held, (record, token) => CloudHydrationIntent.RestoreOneDriveAsync(record, Held, token), CancellationToken.None);
        try
        {
            Assert.False(Held());
            using (var initial = CloudOfflineSourceLease.Open(target))
                Assert.Equal(CloudOfflineSourceLease.PinState.Unpinned, initial.CurrentPinState());
            await using (var proof = await DirectCloudAudioLease.AcquireAsync(target, hash, () => { }, CancellationToken.None,
                (identity, token) => CloudHydrationIntent.BeginAsync(root, "synthetic-validation", audioRoot, target, identity, hash, token)))
            {
                Assert.NotNull(proof);
                Assert.True(proof.IsStillValid());
                Assert.True(CloudHydrationIntent.Exists(root));
            }
            Assert.Equal(CloudHydrationIntent.Result.Restored, await Restore());
            Assert.False(CloudHydrationIntent.Exists(root));
            using var final = CloudOfflineSourceLease.Open(target);
            Assert.Equal(CloudOfflineSourceLease.PinState.Unpinned, final.CurrentPinState());
        }
        finally
        {
            if (CloudHydrationIntent.Exists(root) && await Restore() != CloudHydrationIntent.Result.Restored)
                throw new IOException("The live validation unpin intent remains available for recovery.");
            if (Directory.Exists(processing) && !Directory.EnumerateFileSystemEntries(processing).Any()) Directory.Delete(processing);
            if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
        }
    }
}
