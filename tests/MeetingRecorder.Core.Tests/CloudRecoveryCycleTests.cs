using MeetingRecorder.App.Services;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CloudRecoveryCycleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingRecorder.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task StagesOneFailedMeetingsCloudAudioWithoutChangingItsManifest()
    {
        var work = Path.Combine(_root, "work");
        var session = Path.Combine(work, "session");
        Directory.CreateDirectory(session);
        var audio = Path.Combine(session, "chunk.wav");
        await File.WriteAllBytesAsync(audio, new byte[1024]);
        var file = new FileInfo(audio);
        var cache = new CloudRecoveryCopyCache(Path.Combine(_root, "cache"),
            _ => new(RecoveryFileKind.OfflineCloud, file.Length, file.LastWriteTimeUtc), () => true);
        var store = new SessionManifestStore(new ArtifactPathBuilder());
        var manifestPath = Path.Combine(session, "manifest.json");
        var started = DateTimeOffset.UtcNow;
        var manifest = new MeetingSessionManifest { SessionId = "session", State = SessionState.Failed,
            RawChunkPaths = [audio], TranscriptionStatus = new("transcription", StageExecutionState.Failed, started, "failed") };
        await store.SaveAsync(manifest, manifestPath);
        var before = await File.ReadAllBytesAsync(manifestPath);
        var meeting = new MeetingOutputRecord("meeting", "Meeting", started, MeetingPlatform.Teams,
            null, null, null, null, null, manifestPath, SessionState.Failed, [], false, null);
        Assert.True(await new CloudRecoveryCycle(store, cache).RunAsync([meeting], work, CancellationToken.None));
        Assert.NotNull(cache.Resolve("session", audio));
        Assert.Equal(before, await File.ReadAllBytesAsync(manifestPath));
        Assert.Equal(1024, new FileInfo(audio).Length);
        Assert.False(await new CloudRecoveryCycle(store, cache).RunAsync([meeting], work, CancellationToken.None));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
