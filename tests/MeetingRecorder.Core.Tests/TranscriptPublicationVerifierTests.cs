using MeetingRecorder.App.Services;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class TranscriptPublicationVerifierTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingRecorder.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ACompletedWorkerNeedsReadablePublishedArtifactsBeforeRecoveryIsComplete()
    {
        var audio = Path.Combine(_root, "audio");
        var transcripts = Path.Combine(_root, "transcripts");
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcripts);
        Directory.CreateDirectory(audio);
        Directory.CreateDirectory(sidecars);
        var now = DateTimeOffset.UtcNow;
        var manifest = new MeetingSessionManifest { SessionId = "test", DetectedTitle = "Meeting", StartedAtUtc = now,
            Platform = MeetingPlatform.Teams, State = SessionState.Published,
            TranscriptionStatus = new("transcription", StageExecutionState.Succeeded, now, null),
            PublishStatus = new("publish", StageExecutionState.Succeeded, now, null) };
        var stem = new ArtifactPathBuilder().BuildFileStem(manifest.Platform, now, manifest.DetectedTitle);
        await File.WriteAllTextAsync(Path.Combine(audio, stem + ".wav"), "audio");
        await File.WriteAllTextAsync(Path.Combine(transcripts, stem + ".md"), "# Meeting\n## Transcript\n");
        await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".json"), "{invalid");
        Assert.False(TranscriptPublicationVerifier.IsVerified(manifest, audio, transcripts));
        await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".ready"), "ready");
        Assert.False(TranscriptPublicationVerifier.IsVerified(manifest, audio, transcripts));
        await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".json"), "{\"segments\":[]}");
        Assert.True(TranscriptPublicationVerifier.IsVerified(manifest, audio, transcripts));
    }

    [Fact]
    public async Task LedgerDoesNotCompleteRecoveryUntilPublicationIsVerified()
    {
        var audio = Path.Combine(_root, "audio");
        var transcripts = Path.Combine(_root, "transcripts");
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcripts);
        Directory.CreateDirectory(audio);
        Directory.CreateDirectory(sidecars);
        var now = DateTimeOffset.UtcNow;
        var manifest = new MeetingSessionManifest { SessionId = "test", DetectedTitle = "Meeting", StartedAtUtc = now,
            Platform = MeetingPlatform.Teams, State = SessionState.Published,
            TranscriptionStatus = new("transcription", StageExecutionState.Succeeded, now, null),
            PublishStatus = new("publish", StageExecutionState.Succeeded, now, null) };
        var stem = new ArtifactPathBuilder().BuildFileStem(manifest.Platform, now, manifest.DetectedTitle);
        var manifestPath = Path.Combine(_root, "work", "manifest.json");
        var store = new SessionManifestStore(new ArtifactPathBuilder());
        await store.SaveAsync(manifest, manifestPath);
        var ledger = new MeetingCleanupWorkLedgerService(Path.Combine(_root, "ledger.json"),
            item => TranscriptPublicationVerifier.IsVerified(item, audio, transcripts));
        ledger.Record("recovery", CleanupWorkState.Processing, manifestPath, action: MeetingCleanupAction.RegenerateTranscript);
        await ledger.ReconcileCompletionForManifestAsync(store, manifestPath, true, null);
        Assert.Equal(CleanupWorkState.ManualReview, Assert.Single(ledger.GetEntries()).State);

        await File.WriteAllTextAsync(Path.Combine(audio, stem + ".wav"), "audio");
        await File.WriteAllTextAsync(Path.Combine(transcripts, stem + ".md"), "# Meeting\n## Transcript\n");
        await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".json"), "{\"segments\":[]}");
        await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".ready"), "ready");
        await ledger.ReconcileTerminalManifestStatesAsync(store);
        Assert.Equal(CleanupWorkState.Completed, Assert.Single(ledger.GetEntries()).State);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
