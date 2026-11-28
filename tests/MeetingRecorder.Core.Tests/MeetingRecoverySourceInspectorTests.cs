using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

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
        File.WriteAllText(chunk, "audio");
        var manifest = new MeetingSessionManifest { RawChunkPaths = [chunk, Path.Combine(_root, "missing.wav")] };
        Assert.Equal(MeetingRecommendationAvailability.Missing, MeetingRecoverySourceInspector.Inspect(null, manifest));
        Assert.Equal(MeetingRecommendationAvailability.Available,
            MeetingRecoverySourceInspector.Inspect(null, manifest with { RawChunkPaths = [chunk] }));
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
