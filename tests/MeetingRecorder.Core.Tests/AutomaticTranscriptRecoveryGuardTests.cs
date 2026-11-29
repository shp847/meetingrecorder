using MeetingRecorder.App.Services;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;
using NAudio.Wave;

namespace MeetingRecorder.Core.Tests;

public sealed class AutomaticTranscriptRecoveryGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingRecorder.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void PartialRecordingProtectsOnlyAvailablePartsAndThePriorManifest()
    {
        var session = Path.Combine(_root, "work", "session");
        Directory.CreateDirectory(session);
        var source = Path.Combine(session, "part.wav");
        using (var writer = new WaveFileWriter(source, new WaveFormat(16000, 16, 1))) writer.Write(new byte[32000], 0, 32000);
        var manifestPath = Path.Combine(session, "manifest.json");
        File.WriteAllText(manifestPath, "failure evidence");
        var started = DateTimeOffset.UtcNow;
        var manifest = new MeetingSessionManifest { SessionId = "session", DetectedTitle = "Test", Platform = MeetingPlatform.Teams,
            State = SessionState.Failed, StartedAtUtc = started, EndedAtUtc = started.AddSeconds(2),
            RawChunkPaths = [source, Path.Combine(session, "missing.wav")],
            TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Failed, started, "failed") };
        var stem = new ArtifactPathBuilder().BuildFileStem(manifest.Platform, started, manifest.DetectedTitle);
        var meeting = new MeetingOutputRecord(stem, "Test", started, manifest.Platform, null, null, null, null, null,
            manifestPath, SessionState.Failed, [], false, null, RecoverySource: MeetingRecommendationAvailability.Partial,
            TranscriptionStage: StageExecutionState.Failed, RecoveryInputsWithinConfiguredFolders: true);
        Assert.Equal(MeetingRecommendationAvailability.Partial, MeetingRecoverySourceInspector.Inspect(null, manifest, session));
        var inputs = AutomaticTranscriptRecoveryGuard.GetProtectedInputs(meeting, manifest,
            Path.Combine(_root, "audio"), Path.Combine(_root, "transcripts"), Path.Combine(_root, "work"));
        Assert.Contains(source, inputs);
        Assert.Contains(manifestPath, inputs);
        Assert.DoesNotContain(Path.Combine(session, "missing.wav"), inputs);
    }

    [Fact]
    public void MissingTranscript_RequiresReadableSource_AndProtectsPriorManifest()
    {
        var audioRoot = Path.Combine(_root, "audio");
        var transcriptRoot = Path.Combine(_root, "transcripts");
        var workRoot = Path.Combine(_root, "work");
        Directory.CreateDirectory(workRoot);
        var source = Path.Combine(workRoot, "source.wav");
        var manifestPath = Path.Combine(workRoot, "manifest.json");
        using (var writer = new WaveFileWriter(source, new WaveFormat(16000, 16, 1))) writer.Write(new byte[320], 0, 320);
        File.WriteAllText(manifestPath, "prior failure evidence");
        var started = DateTimeOffset.UtcNow;
        var manifest = new MeetingSessionManifest { State = SessionState.Failed, DetectedTitle = "Test",
            SessionId = "session", Platform = MeetingPlatform.Teams, StartedAtUtc = started, MergedAudioPath = source,
            TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Failed, started, "failure") };
        var stem = new ArtifactPathBuilder().BuildFileStem(manifest.Platform, started, manifest.DetectedTitle);
        var meeting = new MeetingOutputRecord(stem, "Test", started, manifest.Platform, null, null, null, null, null,
            manifestPath, SessionState.Failed, [], false, null, RecoverySource: MeetingRecommendationAvailability.Available,
            TranscriptionStage: StageExecutionState.Failed);

        var inputs = AutomaticTranscriptRecoveryGuard.GetProtectedInputs(meeting, manifest, audioRoot, transcriptRoot, workRoot);
        Assert.Contains(source, inputs);
        Assert.Contains(manifestPath, inputs);
        Directory.CreateDirectory(transcriptRoot);
        File.WriteAllText(Path.Combine(transcriptRoot, stem + ".md"), "user edit");
        Assert.Throws<InvalidOperationException>(() => AutomaticTranscriptRecoveryGuard.GetProtectedInputs(meeting, manifest, audioRoot, transcriptRoot, workRoot));
        Assert.Equal("user edit", File.ReadAllText(Path.Combine(transcriptRoot, stem + ".md")));
    }

    [Fact]
    public void RecoveryRejectsInputsOutsideMeetingFolders()
    {
        Directory.CreateDirectory(_root);
        var external = Path.Combine(_root, "outside.wav");
        File.WriteAllText(external, "audio");
        var meeting = new MeetingOutputRecord("safe", "Test", DateTimeOffset.UtcNow, MeetingPlatform.Teams,
            null, external, null, null, null, null, null, [], false, null);
        Assert.Throws<InvalidOperationException>(() => AutomaticTranscriptRecoveryGuard.GetProtectedInputs(meeting, null,
            Path.Combine(_root, "audio"), Path.Combine(_root, "transcripts"), Path.Combine(_root, "work")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
