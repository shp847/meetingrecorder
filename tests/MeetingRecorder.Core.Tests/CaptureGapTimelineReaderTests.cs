using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;
using NAudio.Wave;

namespace MeetingRecorder.Core.Tests;

public sealed class CaptureGapTimelineReaderTests
{
    [Theory]
    [InlineData(14, 0.1, false, true)]
    [InlineData(64, 0.1, false, false)]
    [InlineData(14, 2.1, false, false)]
    [InlineData(14, 0.1, true, false)]
    public void TinyMalformedTerminalGroupIsPreservedAndMarkedUncertain(int payloadBytes, double lateSeconds, bool nonFinal, bool accepted)
    {
        var root = NewRoot();
        try
        {
            var system = Path.Combine(root, "raw", "system.wav");
            var microphone = Path.Combine(root, "raw", "microphone.wav");
            var terminal = Path.Combine(root, "raw", "terminal.wav");
            foreach (var file in new[] { system, microphone })
                using (var wave = new WaveFileWriter(file, new WaveFormat(16000, 16, 1))) wave.Write(new byte[32000], 0, 32000);
            using (var wave = new WaveFileWriter(terminal, new WaveFormat(16000, 16, 1))) wave.Write(new byte[payloadBytes], 0, payloadBytes);
            var original = File.ReadAllBytes(terminal);
            var start = DateTimeOffset.UtcNow.AddMinutes(-10);
            var end = start.AddSeconds(10);
            SetTimes(system, start, start.AddSeconds(1));
            SetTimes(microphone, start, start.AddSeconds(1));
            SetTimes(terminal, end, end);
            var groups = new List<LoopbackCaptureSegment>
            {
                new(start, start.AddSeconds(1), [system], "device", "Speakers", "default"),
                new(end.AddSeconds(lateSeconds), end, [terminal], "device", "Speakers", "default"),
            };
            if (nonFinal) groups.Add(new(end.AddSeconds(1), end.AddSeconds(2), [], "device", "Speakers", "default"));
            var manifest = Manifest(start, system, microphone) with { RawChunkPaths = [system, terminal], LoopbackCaptureSegments = groups };
            using var lease = CaptureAudioInputLease.Open(root, [system, terminal, microphone], () => { }, CancellationToken.None);
            if (accepted)
            {
                var result = CaptureGapTimelineReader.Read(lease, manifest, () => { }, CancellationToken.None);
                Assert.Contains(result.Spans, span => span.Track == CaptureGapTimeline.Track.System && span.Index == 0);
                Assert.DoesNotContain(result.Spans, span => span.Track == CaptureGapTimeline.Track.System && span.Index == 1);
                Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.System && gap.Start == TimeSpan.Zero && gap.End == TimeSpan.FromSeconds(10));
            }
            else Assert.Throws<InvalidDataException>(() => CaptureGapTimelineReader.Read(lease, manifest, () => { }, CancellationToken.None));
            Assert.Equal(original, File.ReadAllBytes(terminal));
            Assert.True(lease.IsCurrent());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ReadsProtectedHeadersAndMarksInvalidTrackAsMissing()
    {
        var root = NewRoot();
        try
        {
            var system = Path.Combine(root, "raw", "system.wav");
            var microphone = Path.Combine(root, "raw", "microphone.wav");
            File.WriteAllText(system, "invalid synthetic audio");
            using (var wave = new WaveFileWriter(microphone, new WaveFormat(16000, 16, 1))) wave.Write(new byte[32000], 0, 32000);
            var start = DateTimeOffset.UtcNow.AddMinutes(-10);
            SetTimes(system, start, start.AddSeconds(1));
            SetTimes(microphone, start, start.AddSeconds(1));
            var manifest = Manifest(start, system, microphone);
            using var lease = CaptureAudioInputLease.Open(root, [system, microphone], () => { }, CancellationToken.None);
            var result = CaptureGapTimelineReader.Read(lease, manifest, () => { }, CancellationToken.None);
            var span = Assert.Single(result.Spans);
            Assert.Equal(CaptureGapTimeline.Track.Microphone, span.Track);
            Assert.Equal(TimeSpan.FromSeconds(1), span.Duration);
            Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.System && gap.Start == TimeSpan.Zero && gap.End == TimeSpan.FromSeconds(10));
            Assert.Contains(result.Gaps, gap => gap.Track == CaptureGapTimeline.Track.Microphone && gap.Start == TimeSpan.FromSeconds(1) && gap.End == TimeSpan.FromSeconds(10));
            Assert.Equal("invalid synthetic audio", File.ReadAllText(system));
            Assert.True(lease.IsCurrent());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void RejectsChangedMetadataAndMismatchedCaptureGroups()
    {
        var root = NewRoot();
        try
        {
            var system = Path.Combine(root, "raw", "system.wav");
            var microphone = Path.Combine(root, "raw", "microphone.wav");
            using (var wave = new WaveFileWriter(system, new WaveFormat(16000, 16, 1))) wave.Write(new byte[32000], 0, 32000);
            using (var wave = new WaveFileWriter(microphone, new WaveFormat(16000, 16, 1))) wave.Write(new byte[32000], 0, 32000);
            var start = DateTimeOffset.UtcNow.AddMinutes(-10);
            SetTimes(system, start, start.AddSeconds(1));
            SetTimes(microphone, start, start.AddSeconds(1));
            var manifest = Manifest(start, system, microphone);
            using var lease = CaptureAudioInputLease.Open(root, [system, microphone], () => { }, CancellationToken.None);
            Assert.Throws<InvalidDataException>(() => CaptureGapTimelineReader.Read(lease,
                manifest with { RawChunkPaths = [microphone] }, () => { }, CancellationToken.None));
            File.SetLastWriteTimeUtc(system, start.AddSeconds(2).UtcDateTime);
            Assert.False(lease.IsCurrent());
            Assert.Throws<IOException>(() => CaptureGapTimelineReader.Read(lease, manifest, () => { }, CancellationToken.None));
            Assert.True(File.Exists(system));
            Assert.True(File.Exists(microphone));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static MeetingSessionManifest Manifest(DateTimeOffset start, string system, string microphone) => new()
    {
        SessionId = "synthetic", StartedAtUtc = start, EndedAtUtc = start.AddSeconds(10),
        RawChunkPaths = [system], MicrophoneChunkPaths = [microphone],
        LoopbackCaptureSegments = [new(start, start.AddSeconds(10), [system], "device", "Speakers", "default")],
        MicrophoneCaptureSegments = [new(start, start.AddSeconds(10), [microphone])],
    };

    private static void SetTimes(string path, DateTimeOffset created, DateTimeOffset written)
    {
        File.SetCreationTimeUtc(path, created.UtcDateTime);
        File.SetLastWriteTimeUtc(path, written.UtcDateTime);
    }

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "raw"));
        return root;
    }
}
