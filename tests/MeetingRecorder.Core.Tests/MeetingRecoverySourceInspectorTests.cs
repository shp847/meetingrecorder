using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;
using NAudio.Wave;

namespace MeetingRecorder.Core.Tests;

public sealed class MeetingRecoverySourceInspectorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingRecorder.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void ManifestPathAloneDoesNotProveAudioExists()
    {
        var manifest = new MeetingSessionManifest { MergedAudioPath = Path.Combine(_root, "missing.wav") };
        Assert.Equal(MeetingRecommendationAvailability.Missing, MeetingRecoverySourceInspector.Inspect(null, manifest));
    }

    [Fact]
    public void EveryChunkActuallyUsedByProcessorMustBeReadable()
    {
        Directory.CreateDirectory(_root);
        var chunk = Path.Combine(_root, "audio.wav");
        using (var writer = new WaveFileWriter(chunk, new WaveFormat(16000, 16, 1))) writer.Write(new byte[320], 0, 320);
        var manifest = new MeetingSessionManifest { RawChunkPaths = [chunk, Path.Combine(_root, "missing.wav")] };
        Assert.Equal(MeetingRecommendationAvailability.Missing, MeetingRecoverySourceInspector.Inspect(null, manifest));
        Assert.Equal(MeetingRecommendationAvailability.Available,
            MeetingRecoverySourceInspector.Inspect(null, manifest with { RawChunkPaths = [chunk] }));
    }

    [Fact]
    public void ReadableMergedAudioCanRecoverWhenRawChunksAreMissing()
    {
        Directory.CreateDirectory(_root);
        var merged = Path.Combine(_root, "merged.wav");
        using (var writer = new WaveFileWriter(merged, new WaveFormat(16000, 16, 1))) writer.Write(new byte[320], 0, 320);
        var started = DateTimeOffset.UtcNow;
        var manifest = new MeetingSessionManifest { State = SessionState.Failed, MergedAudioPath = merged,
            StartedAtUtc = started, EndedAtUtc = started.AddMilliseconds(10),
            RawChunkPaths = [Path.Combine(_root, "missing.wav")] };
        Assert.Equal(MeetingRecommendationAvailability.Available, MeetingRecoverySourceInspector.Inspect(null, manifest));
        Assert.Equal(new[] { merged }, MeetingRecoverySourceInspector.GetProcessorSourcePaths(null, manifest));
        Assert.Equal(MeetingRecommendationAvailability.Missing,
            MeetingRecoverySourceInspector.Inspect(null, manifest with { EndedAtUtc = started.AddMinutes(10) }));
    }

    [Fact]
    public void InvalidWaveAndOutsideFolderAreNotPresentedAsSafe()
    {
        Directory.CreateDirectory(_root);
        var chunk = Path.Combine(_root, "broken.wav");
        File.WriteAllText(chunk, "not a WAV file");
        Assert.Equal(MeetingRecommendationAvailability.Invalid, MeetingRecoverySourceInspector.InspectPaths([chunk]));
        Assert.False(MeetingRecoverySourceInspector.InputsWithinRoots([chunk], [Path.Combine(_root, "other")]));
        Assert.True(MeetingRecoverySourceInspector.InputsWithinRoots([chunk], [_root]));
    }

    [Fact]
    public void MergeLimitLeavesRoomForWaveHeaders()
    {
        Assert.False(MeetingRecoverySourceInspector.ExceedsWaveMergeLimit(uint.MaxValue - 4096L));
        Assert.True(MeetingRecoverySourceInspector.ExceedsWaveMergeLimit(uint.MaxValue - 4095L));
    }

    [Fact]
    public void ImportedSourceNeedsSeparateReceiptVerification()
    {
        var manifest = new MeetingSessionManifest { ImportedSourceAudio = new ImportedSourceAudioInfo() };
        Assert.Equal(MeetingRecommendationAvailability.Unknown, MeetingRecoverySourceInspector.Inspect(null, manifest));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
