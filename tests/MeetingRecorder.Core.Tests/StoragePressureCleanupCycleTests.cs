using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Services;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Tests;

public sealed class StoragePressureCleanupCycleTests
{
    [Fact]
    public void PressureRestartIsRateLimitedAndDoesNotTrustFutureTimestamps()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.True(PublishedSessionCleanupCycle.ShouldRestartForPressure(false, true, null, now));
        Assert.True(PublishedSessionCleanupCycle.ShouldRestartForPressure(false, true, now.AddDays(-1), now));
        Assert.False(PublishedSessionCleanupCycle.ShouldRestartForPressure(false, true, now.AddHours(-23), now));
        Assert.False(PublishedSessionCleanupCycle.ShouldRestartForPressure(false, true, now.AddHours(1), now));
        Assert.False(PublishedSessionCleanupCycle.ShouldRestartForPressure(true, true, null, now));
        Assert.False(PublishedSessionCleanupCycle.ShouldRestartForPressure(false, false, null, now));
    }

    [Fact]
    public async Task NewPressureRevisitsHighPrioritySessionsAndThenContinuesRotation()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        try
        {
            var work = Path.Combine(root, "work");
            var audio = Path.Combine(root, "audio");
            var transcripts = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(audio);
            Directory.CreateDirectory(transcripts);
            for (var i = 0; i < 200; i++) Directory.CreateDirectory(Path.Combine(work, $"session-{i:000}"));
            var cursorPath = Path.Combine(work, ".published-cleanup-cursor.json");
            await File.WriteAllTextAsync(cursorPath, "{\"LastSession\":\"session-150\",\"LastSessionPartial\":false,\"LastSessionBytes\":0,\"SessionPressure\":false,\"SessionOrderVersion\":3}");
            var config = new AppConfig { WorkDir = work, AudioOutputDir = audio, TranscriptOutputDir = transcripts };
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            await new PublishedSessionCleanupCycle(store).RunAsync(work, audio, () => true, default,
                maximumSessions: 15, retentionConfig: config, availableFreeBytes: _ => 40L * 1024 * 1024 * 1024);
            using (var cursor = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(cursorPath)))
                Assert.Equal("session-014", cursor.RootElement.GetProperty("LastSession").GetString());
            await new PublishedSessionCleanupCycle(store).RunAsync(work, audio, () => true, default,
                maximumSessions: 15, retentionConfig: config, availableFreeBytes: _ => 40L * 1024 * 1024 * 1024);
            using var next = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(cursorPath));
            Assert.Equal("session-029", next.RootElement.GetProperty("LastSession").GetString());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RepeatedPressureDoesNotRestartTheSameRotationWithinADay()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        try
        {
            var work = Path.Combine(root, "work");
            var audio = Path.Combine(root, "audio");
            var transcripts = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(audio);
            Directory.CreateDirectory(transcripts);
            for (var i = 0; i < 100; i++) Directory.CreateDirectory(Path.Combine(work, $"session-{i:000}"));
            var cursorPath = Path.Combine(work, ".published-cleanup-cursor.json");
            await File.WriteAllTextAsync(cursorPath, "{\"LastSession\":\"session-060\",\"LastSessionPartial\":false,\"LastSessionBytes\":0,\"SessionPressure\":false,\"SessionOrderVersion\":4}");
            var config = new AppConfig { WorkDir = work, AudioOutputDir = audio, TranscriptOutputDir = transcripts };
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            async Task Run(long free) => await new PublishedSessionCleanupCycle(store).RunAsync(work, audio, () => true,
                default, maximumSessions: 15, retentionConfig: config, availableFreeBytes: _ => free);
            await Run(40L * 1024 * 1024 * 1024);
            await Run(48L * 1024 * 1024 * 1024);
            await Run(40L * 1024 * 1024 * 1024);
            using var cursor = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(cursorPath));
            Assert.Equal("session-044", cursor.RootElement.GetProperty("LastSession").GetString());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void PlaybackRotationPrioritizesLocalFilesOverLargerCloudOnlyPlaceholders()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            MeetingOutputRecord Record(string stem, int bytes)
            {
                var path = Path.Combine(root, stem + ".wav");
                using (var file = File.Create(path)) file.SetLength(bytes);
                return new MeetingOutputRecord(stem, stem, DateTimeOffset.UtcNow, MeetingPlatform.Manual,
                    null, path, null, null, null, null, null, [], false, null);
            }
            var records = new[] { Record("cloud", 300), Record("local-small", 10), Record("local-large", 20) };
            var ordered = PublishedSessionCleanupCycle.OrderManifestless(records, path => !path.EndsWith("cloud.wav", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(new[] { "local-large", "local-small", "cloud" }, ordered.Select(item => item.Stem));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void LinkedSessionRotationPrioritizesLocalFilesOverCloudOnlyPlaceholders()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            MeetingOutputRecord Record(string stem, int bytes)
            {
                var audio = Path.Combine(root, stem + ".wav");
                using (var file = File.Create(audio)) file.SetLength(bytes);
                return new MeetingOutputRecord(stem, stem, DateTimeOffset.UtcNow, MeetingPlatform.Manual,
                    null, audio, null, null, null, Path.Combine(root, stem, "manifest.json"), null, [], false, null);
            }
            var records = new[] { Record("cloud", 300), Record("local", 20) };
            var sessions = new[] { Path.Combine(root, "cloud"), Path.Combine(root, "local") };
            var ordered = PublishedSessionCleanupCycle.OrderSessions(sessions, records,
                path => !path.EndsWith("cloud.wav", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(new[] { "local", "cloud" }, ordered.Select(item => Path.GetFileName(item.Path)));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ImportedCandidatesRotateLargestFirstAcrossRestartAndRemoval()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        try
        {
            var work = Path.Combine(root, "work"); var audio = Path.Combine(root, "audio"); var transcripts = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(audio); Directory.CreateDirectory(transcripts);
            for (var i = 0; i < 4; i++)
            {
                var processing = Path.Combine(work, $"session-{i}", "processing");
                Directory.CreateDirectory(processing);
                await File.WriteAllBytesAsync(Path.Combine(processing, "imported-source.wav"), new byte[100 - i * 10]);
            }
            var config = new AppConfig { WorkDir = work, AudioOutputDir = audio, TranscriptOutputDir = transcripts };
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            await new PublishedSessionCleanupCycle(store).RunAsync(work, audio, () => true, default,
                retentionConfig: config, availableFreeBytes: _ => 30L * 1024 * 1024 * 1024);
            var cursorPath = Path.Combine(work, ".published-cleanup-cursor.json");
            using (var cursor = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(cursorPath)))
                Assert.Equal("session-1", cursor.RootElement.GetProperty("LastImportedSession").GetString());
            File.Delete(Path.Combine(work, "session-1", "processing", "imported-source.wav"));
            await new PublishedSessionCleanupCycle(store).RunAsync(work, audio, () => true, default,
                retentionConfig: config, availableFreeBytes: _ => 30L * 1024 * 1024 * 1024);
            using var next = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(cursorPath));
            Assert.Equal("session-3", next.RootElement.GetProperty("LastImportedSession").GetString());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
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
            await File.WriteAllTextAsync(cursorPath, "{\"LastSession\":\"session-020\",\"SessionPressure\":false,\"SessionOrderVersion\":2}");
            var config = new AppConfig { WorkDir = work, AudioOutputDir = audio, TranscriptOutputDir = transcripts };
            var cycle = new PublishedSessionCleanupCycle(new SessionManifestStore(new ArtifactPathBuilder()));
            await cycle.RunAsync(work, audio, () => true, CancellationToken.None, retentionConfig: config,
                availableFreeBytes: _ => 30L * 1024 * 1024 * 1024);
            using var cursor = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(cursorPath));
            Assert.Equal("session-031", cursor.RootElement.GetProperty("LastSession").GetString());
            Assert.Equal(4, cursor.RootElement.GetProperty("SessionOrderVersion").GetInt32());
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
            Assert.Equal(new[] { sessions[1], sessions[2], sessions[0] },
                PublishedSessionCleanupCycle.OrderSessions(sessions, linked).Select(item => item.Path));
            linked[2] = linked[2] with { IsPartialRecovery = true };
            var prioritized = PublishedSessionCleanupCycle.OrderSessions(sessions, linked);
            Assert.Equal(new[] { sessions[2], sessions[1], sessions[0] }, prioritized.Select(item => item.Path));
            Assert.Equal(1, PublishedSessionCleanupCycle.NextSession(prioritized, sessions[2], true, 20));
            Assert.Equal(0, PublishedSessionCleanupCycle.NextSession(prioritized, sessions[0], false, 10));
            Assert.Equal(0, PublishedSessionCleanupCycle.NextSession(prioritized, "missing", null, null));
            var afterDeletion = prioritized.Where(item => item.Path != sessions[1]).ToArray();
            Assert.Equal(1, PublishedSessionCleanupCycle.NextSession(afterDeletion, sessions[1], false, 30));
            var afterSizeChange = new[] { prioritized[0], prioritized[2], prioritized[1] with { PlaybackBytes = 0 } };
            Assert.Equal(1, PublishedSessionCleanupCycle.NextSession(afterSizeChange, sessions[1], false, 30));
            var tiedSessions = new[]
            {
                new PublishedSessionCleanupCycle.SessionOrder(sessions[0], false, 10),
                new PublishedSessionCleanupCycle.SessionOrder(sessions[1], false, 10),
            };
            Assert.Equal(1, PublishedSessionCleanupCycle.NextSession(tiedSessions, Path.Combine(root, "one-and-a-half"), false, 10));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(0L, "session-095")]
    [InlineData(30L * 1024 * 1024 * 1024, "session-095")]
    [InlineData(40L * 1024 * 1024 * 1024, "session-095")]
    [InlineData(48L * 1024 * 1024 * 1024, "session-063")]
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
            for (var index = 0; index < 96; index++)
                Directory.CreateDirectory(Path.Combine(work, $"session-{index:000}"));

            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var config = new AppConfig { WorkDir = work, AudioOutputDir = output, TranscriptOutputDir = transcripts };
            var result = await new PublishedSessionCleanupCycle(store).RunAsync(work, output, () => true, CancellationToken.None,
                retentionConfig: config, availableFreeBytes: _ => freeBytes);

            Assert.Equal(freeBytes < 48L * 1024 * 1024 * 1024 ? 96 : 64, result.RetentionChecks);
            Assert.Equal(0, result.RetentionCandidates);

            using var cursor = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(work, ".published-cleanup-cursor.json")));
            Assert.Equal(expectedLastSession, cursor.RootElement.GetProperty("LastSession").GetString());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

}
