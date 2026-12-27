using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Services;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Tests;

public sealed class StoragePressureCleanupCycleTests
{
    [Fact]
    public async Task OldCursorRestartsOnceForTheNewSessionOrder()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        try
        {
            var work = Path.Combine(root, "work"); var audio = Path.Combine(root, "audio"); var transcripts = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(audio); Directory.CreateDirectory(transcripts);
            for (var i = 0; i < 32; i++) Directory.CreateDirectory(Path.Combine(work, $"session-{i:000}"));
            var cursorPath = Path.Combine(work, ".published-cleanup-cursor.json");
            await File.WriteAllTextAsync(cursorPath, "{\"LastSession\":\"session-020\",\"SessionPressure\":false}");
            var config = new AppConfig { WorkDir = work, AudioOutputDir = audio, TranscriptOutputDir = transcripts };
            var cycle = new PublishedSessionCleanupCycle(new SessionManifestStore(new ArtifactPathBuilder()));
            await cycle.RunAsync(work, audio, () => true, CancellationToken.None, retentionConfig: config,
                availableFreeBytes: _ => 30L * 1024 * 1024 * 1024);
            using var cursor = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(cursorPath));
            Assert.Equal("session-015", cursor.RootElement.GetProperty("LastSession").GetString());
            Assert.Equal(1, cursor.RootElement.GetProperty("SessionOrderVersion").GetInt32());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void PressureRotationVisitsLargerRecordingsFirstAndResumesFairly()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            MeetingOutputRecord Record(string stem, int bytes)
            {
                var audio = Path.Combine(root, stem + ".wav");
                File.WriteAllBytes(audio, new byte[bytes]);
                return new(stem, stem, DateTimeOffset.UtcNow, MeetingPlatform.Manual, null, audio,
                    null, null, null, null, null, [], false, null);
            }
            var records = new[] { Record("a", 10), Record("b", 30), Record("c", 20) };
            var pressure = PublishedSessionCleanupCycle.OrderManifestless(records);
            Assert.Equal(new[] { "b", "c", "a" }, pressure.Select(record => record.Stem));
            Assert.Equal(1, PublishedSessionCleanupCycle.NextManifestless(pressure, "b", 30));
            Assert.Equal(0, PublishedSessionCleanupCycle.NextManifestless(pressure, "a", 10));
            Assert.Equal(0, PublishedSessionCleanupCycle.NextManifestless(pressure, "missing", null));
            var remaining = pressure.Where(record => record.Stem != "c").ToArray();
            Assert.Equal(1, PublishedSessionCleanupCycle.NextManifestless(remaining, "c", 20));
            var tied = PublishedSessionCleanupCycle.OrderManifestless([Record("a-tie", 30), records[1], Record("d", 30), records[2]]);
            Assert.Equal(1, PublishedSessionCleanupCycle.NextManifestless(tied.Where(record => record.Stem != "b").ToArray(), "b", 30));
            var sessions = new[] { Path.Combine(root, "one"), Path.Combine(root, "two"), Path.Combine(root, "three") };
            var linked = records.Select((record, index) => record with { ManifestPath = Path.Combine(sessions[index], "manifest.json") }).ToArray();
            Assert.Equal(new[] { sessions[1], sessions[2], sessions[0] }, PublishedSessionCleanupCycle.OrderSessions(sessions, linked, true));
            Assert.Equal(sessions.Order(StringComparer.OrdinalIgnoreCase), PublishedSessionCleanupCycle.OrderSessions(sessions, linked, false));
            linked[2] = linked[2] with { IsPartialRecovery = true };
            var prioritized = PublishedSessionCleanupCycle.OrderSessions(sessions, linked, false);
            Assert.Equal(new[] { sessions[2], sessions[0], sessions[1] }, prioritized);
            Assert.Equal(1, PublishedSessionCleanupCycle.NextSession(prioritized, sessions[2]));
            Assert.Equal(0, PublishedSessionCleanupCycle.NextSession(prioritized, sessions[1]));
            Assert.Equal(0, PublishedSessionCleanupCycle.NextSession(prioritized, "missing"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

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
            var result = await new PublishedSessionCleanupCycle(store).RunAsync(work, output, () => true, CancellationToken.None,
                retentionConfig: config, availableFreeBytes: _ => freeBytes);

            Assert.Equal(freeBytes == 0 ? 32 : 16, result.RetentionChecks);
            Assert.Equal(0, result.RetentionCandidates);

            using var cursor = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(work, ".published-cleanup-cursor.json")));
            Assert.Equal(expectedLastSession, cursor.RootElement.GetProperty("LastSession").GetString());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

}
