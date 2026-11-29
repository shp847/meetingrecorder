using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;
using NAudio.Wave;

namespace MeetingRecorder.Core.Tests;

public sealed class PartialAudioRecoveryPlannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingRecorder.Tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void MissingChunkPreservesAvailableSpansAndDoesNotInventLaterOffsets(int missing)
    {
        Directory.CreateDirectory(_root);
        var paths = Enumerable.Range(0, 3).Select(i => Path.Combine(_root, $"{i}.wav")).ToArray();
        foreach (var path in paths.Where((_, index) => index != missing)) WriteWave(path);
        var start = DateTimeOffset.UtcNow;
        var manifest = new MeetingSessionManifest { StartedAtUtc = start, RawChunkPaths = paths,
            LoopbackCaptureSegments = [new LoopbackCaptureSegment(start, start.AddSeconds(3), paths, "id", "device", "role")] };
        var plan = PartialAudioRecoveryPlanner.Scan(manifest, _root);
        Assert.True(plan.HasPartialAudio);
        Assert.Equal(2, plan.Spans.Count);
        Assert.Single(plan.Gaps);
        Assert.All(plan.Spans.Where(span => span.Index == 0), span => Assert.NotNull(span.Start));
        Assert.All(plan.Spans.Where(span => span.Index > 0), span => Assert.Null(span.Start));
        Assert.Equal(missing == 2 ? TimeSpan.FromSeconds(3) : null, plan.Gaps[0].End);
    }

    [Fact]
    public void KeepsMicrophoneAndSystemAudioDistinctAndRecoversTimingAtNextSegment()
    {
        Directory.CreateDirectory(_root);
        var missing = Path.Combine(_root, "missing.wav");
        var system = Path.Combine(_root, "system.wav");
        var microphone = Path.Combine(_root, "mic.wav");
        WriteWave(system); WriteWave(microphone);
        var start = DateTimeOffset.UtcNow;
        var manifest = new MeetingSessionManifest { StartedAtUtc = start, RawChunkPaths = [missing, system],
            LoopbackCaptureSegments = [new LoopbackCaptureSegment(start, start.AddSeconds(1), [missing], "a", "a", "a"),
                new LoopbackCaptureSegment(start.AddSeconds(4), start.AddSeconds(5), [system], "b", "b", "b")],
            MicrophoneChunkPaths = [microphone], MicrophoneCaptureSegments = [new MicrophoneCaptureSegment(start, start.AddSeconds(1), [microphone])] };
        var plan = PartialAudioRecoveryPlanner.Scan(manifest, _root);
        Assert.Equal(TimeSpan.FromSeconds(4), plan.Spans.Single(span => span.Track == "system audio").Start);
        Assert.Equal(TimeSpan.Zero, plan.Spans.Single(span => span.Track == "microphone").Start);
        Assert.Equal(TimeSpan.FromSeconds(1), plan.Gaps.Single().End);
    }

    private static void WriteWave(string path)
    {
        using var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1));
        writer.Write(new byte[32000], 0, 32000);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
