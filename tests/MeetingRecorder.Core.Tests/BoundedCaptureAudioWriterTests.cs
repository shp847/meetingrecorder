using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Processing;
using MeetingRecorder.Core.Services;
using NAudio.Wave;
using System.Text.Json;

namespace MeetingRecorder.Core.Tests;

public sealed class BoundedCaptureAudioWriterTests
{
    [Fact]
    public void SplitDetectionIncludesSegmentOnlyLoopbackChunksWithoutDoubleCounting()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "chunk.wav");
            File.WriteAllText(path, "synthetic");
            var start = DateTimeOffset.UtcNow;
            var manifest = new MeetingSessionManifest
            {
                SessionId = "segment-only", StartedAtUtc = start,
                LoopbackCaptureSegments = [new(start, start.AddSeconds(1), [path], "device", "Speakers", "default")],
            };
            Assert.True(BoundedCaptureAudioWriter.NeedsSplit(manifest, _ => 3_800_000_000L));
            Assert.False(BoundedCaptureAudioWriter.NeedsSplit(manifest with { RawChunkPaths = [path] }, _ => 2_000_000_000L));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void WritesOrderedPartsWithContinuousSamplesAndLeavesSourcesIntact()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var first = Path.Combine(root, "first.wav");
            var second = Path.Combine(root, "second.wav");
            WaveFileWriter.CreateWaveFile(first, new RawSourceWaveStream(new MemoryStream(new byte[32000]), new WaveFormat(16000, 16, 1)));
            WaveFileWriter.CreateWaveFile(second, new RawSourceWaveStream(new MemoryStream(new byte[32000]), new WaveFormat(16000, 16, 1)));
            var manifest = new MeetingSessionManifest { RawChunkPaths = [first, second], StartedAtUtc = DateTimeOffset.UtcNow };
            var parts = BoundedCaptureAudioWriter.WriteParts(manifest, root, Path.Combine(root, "parts"),
                TimeSpan.FromMilliseconds(750), CancellationToken.None).ToArray();

            Assert.Equal([TimeSpan.Zero, TimeSpan.FromMilliseconds(750), TimeSpan.FromMilliseconds(1500)], parts.Select(part => part.Start));
            Assert.Equal(TimeSpan.FromSeconds(2).Ticks, parts.Sum(part => part.Duration.Ticks));
            foreach (var part in parts)
            {
                using var reader = new WaveFileReader(part.Path);
                Assert.Equal(part.Duration, reader.TotalTime);
                Assert.True(reader.Length <= 24000);
            }
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PublicationKeepsOneTranscriptAndPlaylistAcrossACaptureGap()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var work = Path.Combine(root, "work", "session");
            Directory.CreateDirectory(work);
            var first = Path.Combine(work, "first.wav");
            var second = Path.Combine(work, "second.wav");
            var format = new WaveFormat(16000, 16, 1);
            using (var a = new WaveFileWriter(first, format)) a.Write(new byte[32000], 0, 32000);
            using (var b = new WaveFileWriter(second, format)) b.Write(new byte[32000], 0, 32000);
            var start = DateTimeOffset.UtcNow;
            var manifest = new MeetingSessionManifest
            {
                SessionId = "audio-parts", DetectedTitle = "Audio parts", StartedAtUtc = start, EndedAtUtc = start.AddSeconds(6), State = SessionState.Failed,
                RawChunkPaths = [first, second], LoopbackCaptureSegments =
                [new(start, start.AddSeconds(1), [first], "device", "Speakers", "default"),
                    new(start.AddSeconds(5), start.AddSeconds(6), [second], "device", "Speakers", "default")],
            };
            var config = new AppConfig { AudioOutputDir = Path.Combine(root, "audio"), TranscriptOutputDir = Path.Combine(root, "text") };
            var path = Path.Combine(work, "manifest.json");
            var paths = new ArtifactPathBuilder();
            var stem = paths.BuildFileStem(manifest.Platform, start, manifest.DetectedTitle);
            var store = new SessionManifestStore(paths);
            var retained = Path.Combine(work, "processing", "segmented-capture-stage", "user.md");
            var result = await PartialAudioRecoveryProcessor.ProcessAsync(manifest, path, stem, config,
                store, new TestTranscriptionProvider(onRun: () => File.WriteAllText(retained, "preserve transcript")),
                new TranscriptRenderer(), new FilePublishService(), CancellationToken.None, splitCapture: true);

            var saved = await store.LoadAsync(path);
            Assert.True(saved.PartialAudioRecovery?.IsSegmentedCapture);
            Assert.Single(saved.PartialAudioRecovery!.Gaps);
            Assert.True(File.Exists(result.ReadyMarkerPath));
            var playlist = await File.ReadAllLinesAsync(Path.Combine(config.AudioOutputDir, stem + " recovered portions", "Play recording.m3u"));
            Assert.Equal(["#EXTM3U", "part-0001.wav", "part-0002.wav"], playlist);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(result.JsonPath));
            var segments = document.RootElement.GetProperty("segments");
            Assert.Equal(2, segments.GetArrayLength());
            Assert.Equal("00:00:05", segments[1].GetProperty("start").GetString());
            Assert.Equal("00:00:06", segments[1].GetProperty("end").GetString());
            Assert.Equal("preserve transcript", await File.ReadAllTextAsync(retained));
            Assert.True(File.Exists(first) && File.Exists(second));
            var row = Assert.Single(new MeetingOutputCatalogService(paths).ListMeetings(config.AudioOutputDir, config.TranscriptOutputDir, Path.Combine(root, "work")));
            Assert.True(row.IsSegmentedCapture);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task InterruptedTranscriptionRetainsItsStageAndSource()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var audio = Path.Combine(root, "capture.wav");
            using (var writer = new WaveFileWriter(audio, new WaveFormat(16000, 16, 1))) writer.Write(new byte[32000], 0, 32000);
            var start = DateTimeOffset.UtcNow;
            var manifest = new MeetingSessionManifest { SessionId = "interrupted", StartedAtUtc = start,
                EndedAtUtc = start.AddSeconds(1), RawChunkPaths = [audio] };
            var config = new AppConfig { AudioOutputDir = Path.Combine(root, "audio"), TranscriptOutputDir = Path.Combine(root, "text") };
            var retained = Path.Combine(root, "processing", "segmented-capture-stage", "user.md");
            await Assert.ThrowsAsync<OperationCanceledException>(() => PartialAudioRecoveryProcessor.ProcessAsync(manifest,
                Path.Combine(root, "manifest.json"), "interrupted", config, new SessionManifestStore(new ArtifactPathBuilder()),
                new TestTranscriptionProvider(cancel: true, onRun: () => File.WriteAllText(retained, "preserve transcript")),
                new TranscriptRenderer(), new FilePublishService(), CancellationToken.None, splitCapture: true));
            Assert.True(File.Exists(audio));
            Assert.Equal("preserve transcript", await File.ReadAllTextAsync(retained));
            Assert.False(Directory.Exists(config.AudioOutputDir));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class TestTranscriptionProvider(bool cancel = false, Action? onRun = null) : ITranscriptionProvider
    {
        public Task<TranscriptionResult> TranscribeAsync(string audioPath, CancellationToken cancellationToken)
        {
            onRun?.Invoke();
            return cancel ? throw new OperationCanceledException() : Task.FromResult(new TranscriptionResult([
                    new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(4), null, null, "Test utterance"),
                    new TranscriptSegment(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), null, null, "Padding"),
                ], "en", null));
        }
    }
}
