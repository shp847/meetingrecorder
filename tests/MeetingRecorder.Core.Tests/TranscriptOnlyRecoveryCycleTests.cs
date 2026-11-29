using MeetingRecorder.App.Services;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;
using MeetingRecorder.Core.Processing;
using System.Text.Json.Nodes;

namespace MeetingRecorder.Core.Tests;

public sealed class TranscriptOnlyRecoveryCycleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingRecorder.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RecoversALikelySnapshotWhenNoAudioOrStagedExportExists()
    {
        var work = Path.Combine(_root, "work");
        var audio = Path.Combine(_root, "audio");
        var transcripts = Path.Combine(_root, "transcripts");
        Directory.CreateDirectory(work); Directory.CreateDirectory(audio); Directory.CreateDirectory(transcripts);
        var builder = new ArtifactPathBuilder();
        var store = new SessionManifestStore(builder);
        var manifest = await store.CreateAsync(work, MeetingPlatform.Teams, "Snapshot", []);
        var session = Path.Combine(work, manifest.SessionId);
        var manifestPath = Path.Combine(session, "manifest.json");
        manifest = manifest with { State = SessionState.Failed, EndedAtUtc = manifest.StartedAtUtc.AddMinutes(1),
            RawChunkPaths = [Path.Combine(session, "missing.wav")],
            TranscriptionStatus = new("transcription", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "done") };
        await store.SaveAsync(manifest, manifestPath);
        var snapshot = Path.Combine(session, "processing", "transcription.snapshot.json");
        await SessionProcessor.SavePersistedTranscriptionSnapshotAsync(snapshot,
            new TranscriptionResult([new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), null, null, "Snapshot words")], "en", null),
            CancellationToken.None);
        var sourceBefore = await File.ReadAllBytesAsync(snapshot);
        var catalog = new MeetingOutputCatalogService(builder);
        var cycle = new TranscriptOnlyRecoveryCycle(store, builder, Path.Combine(_root, "cache"));
        Assert.True(await cycle.RunAsync(catalog.ListMeetings(audio, transcripts, work), work, transcripts, CancellationToken.None));
        var meeting = Assert.Single(catalog.ListMeetings(audio, transcripts, work));
        Assert.True(meeting.RecoveredTranscriptWithoutAudio);
        Assert.Contains("Snapshot words", await File.ReadAllTextAsync(meeting.MarkdownPath!));
        Assert.Contains("source could not be verified", await File.ReadAllTextAsync(meeting.MarkdownPath!));
        Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(snapshot));
    }

    [Fact]
    public async Task RecoversStagedTranscriptWithoutAudioAndResumesWithoutOverwritingEdits()
    {
        var work = Path.Combine(_root, "work");
        var audio = Path.Combine(_root, "audio");
        var transcripts = Path.Combine(_root, "transcripts");
        Directory.CreateDirectory(work); Directory.CreateDirectory(audio); Directory.CreateDirectory(transcripts);
        var builder = new ArtifactPathBuilder();
        var store = new SessionManifestStore(builder);
        var manifest = await store.CreateAsync(work, MeetingPlatform.Teams, "Meeting", []);
        var session = Path.Combine(work, manifest.SessionId);
        var manifestPath = Path.Combine(session, "manifest.json");
        var stem = builder.BuildFileStem(manifest.Platform, manifest.StartedAtUtc, manifest.DetectedTitle);
        manifest = manifest with { State = SessionState.Failed, EndedAtUtc = manifest.StartedAtUtc.AddMinutes(1),
            RawChunkPaths = [Path.Combine(session, "missing.wav")],
            TranscriptionStatus = new("transcription", StageExecutionState.Succeeded, DateTimeOffset.UtcNow, "done") };
        await store.SaveAsync(manifest, manifestPath);
        var md = Path.Combine(session, "processing", stem + ".md");
        var json = Path.Combine(session, "processing", stem + ".json");
        var segment = new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), null, null, "Saved words");
        var document = JsonNode.Parse(new TranscriptRenderer().RenderJson(manifest, [segment]))!.AsObject();
        document["userEditMarker"] = "preserved edit";
        await File.WriteAllTextAsync(md, "# Meeting\n\n## Transcript\n\nSaved text with edits.");
        await File.WriteAllTextAsync(json, document.ToJsonString());
        var originalMd = await File.ReadAllBytesAsync(md);
        var originalJson = await File.ReadAllBytesAsync(json);
        var catalog = new MeetingOutputCatalogService(builder);
        var cycle = new TranscriptOnlyRecoveryCycle(store, builder, Path.Combine(_root, "cache"));
        var records = catalog.ListMeetings(audio, transcripts, work);
        Assert.True(await cycle.RunAsync(records, work, transcripts, CancellationToken.None));
        var recovered = Assert.Single(catalog.ListMeetings(audio, transcripts, work), item => item.Stem == stem);
        Assert.True(recovered.RecoveredTranscriptWithoutAudio);
        Assert.Contains("source could not be verified", await File.ReadAllTextAsync(recovered.MarkdownPath!));
        Assert.Contains("preserved edit", await File.ReadAllTextAsync(recovered.JsonPath!));
        Assert.Null(recovered.ReadyMarkerPath);
        Assert.Equal(originalMd, await File.ReadAllBytesAsync(md));
        Assert.Equal(originalJson, await File.ReadAllBytesAsync(json));

        File.Delete(recovered.MarkdownPath!); // Simulate a stop between promoting the two copies.
        Assert.True(await cycle.RunAsync(catalog.ListMeetings(audio, transcripts, work), work, transcripts, CancellationToken.None));
        Assert.True(File.Exists(recovered.MarkdownPath));
        File.Delete(recovered.MarkdownPath!);
        await File.AppendAllTextAsync(recovered.JsonPath!, "user edit");
        Assert.False(await cycle.RunAsync(catalog.ListMeetings(audio, transcripts, work), work, transcripts, CancellationToken.None));
        Assert.EndsWith("user edit", await File.ReadAllTextAsync(recovered.JsonPath!));
        Assert.False(File.Exists(recovered.MarkdownPath));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
