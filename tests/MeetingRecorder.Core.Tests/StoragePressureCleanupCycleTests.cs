using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class StoragePressureCleanupCycleTests
{
    [Theory]
    [InlineData(0L, "session-031")]
    [InlineData(30L * 1024 * 1024 * 1024, "session-015")]
    public async Task IdleCycleChecksMoreSessionsUnderDiskPressure(long freeBytes, string expectedLastSession)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        try
        {
            var work = Path.Combine(root, "work");
            var output = Path.Combine(root, "audio");
            var transcripts = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(output);
            Directory.CreateDirectory(transcripts);
            for (var index = 0; index < 32; index++)
                Directory.CreateDirectory(Path.Combine(work, $"session-{index:000}"));

            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var config = new AppConfig { WorkDir = work, AudioOutputDir = output, TranscriptOutputDir = transcripts };
            await new PublishedSessionCleanupCycle(store).RunAsync(work, output, () => true, CancellationToken.None,
                retentionConfig: config, availableFreeBytes: _ => freeBytes);

            using var cursor = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(work, ".published-cleanup-cursor.json")));
            Assert.Equal(expectedLastSession, cursor.RootElement.GetProperty("LastSession").GetString());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

}
