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

    [Fact]
    public async Task StagesEarlierCloudTranscriptOnUnmeteredNetworkAndUsesVerifiedCopies()
    {
        var work = Path.Combine(_root, "work");
        var session = Path.Combine(work, "session");
        var processing = Path.Combine(session, "processing");
        Directory.CreateDirectory(processing);
        var builder = new ArtifactPathBuilder();
        var store = new SessionManifestStore(builder);
        var started = DateTimeOffset.UtcNow;
        var manifest = new MeetingSessionManifest { SessionId = "session", State = SessionState.Failed,
            Platform = MeetingPlatform.Teams, StartedAtUtc = started, DetectedTitle = "Meeting",
            TranscriptionStatus = new("transcription", StageExecutionState.Succeeded, started, "done") };
        var manifestPath = Path.Combine(session, "manifest.json");
        await store.SaveAsync(manifest, manifestPath);
        var stem = builder.BuildFileStem(manifest.Platform, started, manifest.DetectedTitle);
        var md = Path.Combine(processing, stem + ".md");
        var json = Path.Combine(processing, stem + ".json");
        await File.WriteAllTextAsync(md, "# Meeting\n\n## Transcript\n\nSaved words");
        await File.WriteAllTextAsync(json, new TranscriptRenderer().RenderJson(manifest,
            [new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), null, null, "Saved words")]));
        RecoveryFileObservation Observe(string path)
        {
            if (!File.Exists(path)) return new(RecoveryFileKind.Unavailable, 0, DateTime.MinValue);
            var file = new FileInfo(path);
            return new(RecoveryFileKind.OfflineCloud, file.Length, file.LastWriteTimeUtc);
        }
        var cache = new CloudRecoveryCopyCache(Path.Combine(_root, "cache"), Observe, () => true);
        var meeting = new MeetingOutputRecord(stem, "Meeting", started, MeetingPlatform.Teams,
            null, null, null, null, null, manifestPath, SessionState.Failed, [], false, null);
        var cycle = new CloudRecoveryCycle(store, cache);
        Assert.True(await cycle.RunAsync([meeting], work, CancellationToken.None));
        Assert.True(await cycle.RunAsync([meeting], work, CancellationToken.None));
        var candidate = await PriorStagedTranscript.FindAsync(session, stem, "session", null, CancellationToken.None, cloudCache: cache);
        Assert.NotNull(candidate);
        Assert.Equal(cache.Resolve("session", md), candidate!.MarkdownPath);
        Assert.Equal(cache.Resolve("session", json), candidate.JsonPath);
        Assert.Equal("# Meeting\n\n## Transcript\n\nSaved words", await File.ReadAllTextAsync(md));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
