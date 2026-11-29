using MeetingRecorder.Core.Services;
using NAudio.Wave;

namespace MeetingRecorder.Core.Tests;

public sealed class InterruptedMergeRecoveryPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingRecorder.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task LegacyMergeCanBeRestoredWhenItsReceiptAndUniqueArchiveProveTheLostResult()
    {
        var stems = new[] { "2026-11-20_120000_teams_first", "2026-11-20_121000_teams_second" };
        var context = await CreateContextAsync(stems);
        var fingerprint = $"Merge|{stems[0]}|split-pair|{string.Join(',', stems)}|Combined|";
        var legacy = context.Snapshot with { Receipt = context.Snapshot.Receipt with { MergeContext = null, Fingerprint = fingerprint } };
        Assert.Equal(InterruptedMergeRecoveryDecision.RestoreLostSources, await EvaluateAsync(context with { Snapshot = legacy }));
    }

    [Fact]
    public async Task RestoresClearlyLostInputsWithoutChangingArchivedCopies()
    {
        var context = await CreateContextAsync();
        Assert.Equal(InterruptedMergeRecoveryDecision.RestoreLostSources, await EvaluateAsync(context));
        var result = await context.Recovery.RestoreAsync(context.Snapshot, [context.Audio, context.Transcripts]);
        Assert.Equal(8, result.RestoredOriginals.Count);
        Assert.Empty(result.ConflictCopies);
        Assert.All(context.Snapshot.Receipt.Artifacts, item => Assert.True(File.Exists(item.OriginalPath)));
        Assert.All(context.Archived, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task HealthySurvivorIsKeptAndManualArchiveBlocksRestoration()
    {
        var context = await CreateContextAsync();
        var survivor = Path.Combine(context.Audio, "combined.wav");
        WriteWave(survivor, 2);
        await File.WriteAllTextAsync(Path.Combine(context.Transcripts, "combined.md"), "# Meeting\n\n## Transcript\nWords");
        Assert.Equal(InterruptedMergeRecoveryDecision.MergeAlreadyCompleted, await EvaluateAsync(context));
        File.Delete(survivor);
        File.Delete(Path.Combine(context.Transcripts, "combined.md"));
        var manual = Path.Combine(context.Archive, "manual-run", "manual-archive", "a");
        Directory.CreateDirectory(manual);
        await File.WriteAllTextAsync(Path.Combine(manual, MeetingArchiveReceiptService.ReceiptFileName), "{} ");
        Assert.Equal(InterruptedMergeRecoveryDecision.Hold, await EvaluateAsync(context));
    }

    [Fact]
    public async Task AmbiguousLegacyOrChangedEvidenceNeverAuthorizesRestoration()
    {
        var context = await CreateContextAsync();
        var legacy = context.Snapshot with { Receipt = context.Snapshot.Receipt with { MergeContext = null } };
        Assert.Equal(InterruptedMergeRecoveryDecision.Hold, await EvaluateAsync(context with { Snapshot = legacy }));
        await File.AppendAllTextAsync(context.Archived[0], "changed");
        Assert.Equal(InterruptedMergeRecoveryDecision.Hold, await EvaluateAsync(context));
    }

    private static Task<InterruptedMergeRecoveryDecision> EvaluateAsync(Context context) =>
        InterruptedMergeRecoveryPolicy.EvaluateAsync(context.Snapshot, context.Archive, context.Audio,
            context.Transcripts, context.Recovery, CancellationToken.None);

    private async Task<Context> CreateContextAsync(string[]? meetingStems = null)
    {
        var archive = Path.Combine(_root, "archive");
        var audio = Path.Combine(_root, "audio");
        var transcripts = Path.Combine(_root, "transcripts");
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcripts);
        var execution = Path.Combine(archive, "execution");
        Directory.CreateDirectory(audio); Directory.CreateDirectory(sidecars); Directory.CreateDirectory(execution);
        var originals = new List<string>();
        meetingStems ??= ["a", "b"];
        foreach (var stem in meetingStems)
        {
            var wav = Path.Combine(audio, stem + ".wav");
            WriteWave(wav, 1);
            var md = Path.Combine(transcripts, stem + ".md");
            var json = Path.Combine(sidecars, stem + ".json");
            var ready = Path.Combine(sidecars, stem + ".ready");
            await File.WriteAllTextAsync(md, "## Transcript\nWords");
            await File.WriteAllTextAsync(json, "{}");
            await File.WriteAllTextAsync(ready, "ready");
            originals.AddRange([wav, md, json, ready]);
        }
        var recovery = new AutomaticMeetingRecoveryService();
        var snapshot = await recovery.PrepareAsync(archive, "merge", "Merge", meetingStems, originals,
            mergeContext: new AutomaticMergeContext(execution, "combined"));
        snapshot = await recovery.SetStateAsync(snapshot, "Dispatched");
        var archived = new List<string>();
        foreach (var path in originals)
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            var dir = Path.Combine(execution, "merge-split-pairs", stem);
            Directory.CreateDirectory(dir);
            var destination = Path.Combine(dir, Path.GetFileName(path));
            File.Move(path, destination);
            archived.Add(destination);
        }
        return new Context(archive, audio, transcripts, recovery, snapshot, archived);
    }

    private static void WriteWave(string path, int seconds)
    {
        using var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1));
        var data = new byte[32000 * seconds];
        writer.Write(data, 0, data.Length);
    }

    private sealed record Context(string Archive, string Audio, string Transcripts, AutomaticMeetingRecoveryService Recovery,
        AutomaticRecoverySnapshot Snapshot, IReadOnlyList<string> Archived);

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
