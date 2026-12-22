using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class RetentionManifestCompatibilityTests
{
    [Fact]
    public async Task SavingAnExistingManifestPreservesStageIdentityAndBlockReason()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "manifest.json");
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var manifest = new MeetingSessionManifest
            {
                SessionId = "compatibility-test",
                TranscriptionBlockReason = ProcessingBlockReason.BlockedProvider,
                DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.Succeeded,
                    DateTimeOffset.UtcNow, null) { OperationId = "existing-operation" },
            };
            await store.SaveAsync(manifest, path);
            var loaded = await store.LoadAsync(path);
            await store.SaveAsync(loaded with { AudioRetentionVerifiedAtUtc = DateTimeOffset.UtcNow }, path);
            var saved = await store.LoadAsync(path);
            Assert.Equal(ProcessingBlockReason.BlockedProvider, saved.TranscriptionBlockReason);
            Assert.Equal("existing-operation", saved.DiarizationStatus.OperationId);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
