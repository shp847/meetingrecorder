using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.App.Services;

/// <summary>Stages at most one bounded cloud source during an idle cleanup cycle.</summary>
internal sealed class CloudRecoveryCycle(SessionManifestStore store, CloudRecoveryCopyCache cache)
{
    public async Task<bool> RunAsync(IReadOnlyList<MeetingOutputRecord> records, string workRoot, CancellationToken cancellationToken,
        string? archiveRoot = null, string? audioRoot = null, string? transcriptRoot = null)
    {
        foreach (var meeting in records.Where(record => record.ManifestState == SessionState.Failed &&
                     string.IsNullOrWhiteSpace(record.MarkdownPath) && string.IsNullOrWhiteSpace(record.JsonPath) &&
                     !string.IsNullOrWhiteSpace(record.ManifestPath)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!MeetingRecoverySourceInspector.InputsWithinRoots([meeting.ManifestPath], [workRoot])) continue;
                var manifest = await store.LoadAsync(meeting.ManifestPath!, cancellationToken);
                if (manifest.State != SessionState.Failed || manifest.ImportedSourceAudio is not null ||
                    manifest.TranscriptionStatus.State is not (StageExecutionState.Failed or StageExecutionState.Succeeded)) continue;
                var sessionRoot = Path.GetDirectoryName(meeting.ManifestPath!)!;
                var previous = manifest.TranscriptionStatus.State == StageExecutionState.Succeeded
                    ? new[] { Path.Combine(sessionRoot, "processing", meeting.Stem + ".md"),
                        Path.Combine(sessionRoot, "processing", meeting.Stem + ".json"),
                        Path.Combine(sessionRoot, "processing", "transcription.snapshot.json") }
                    : Array.Empty<string>();
                var sources = previous.Concat(manifest.RawChunkPaths).Concat(manifest.MicrophoneChunkPaths)
                    .Concat(manifest.MicrophoneCaptureSegments.SelectMany(segment => segment.ChunkPaths))
                    .Append(manifest.MergedAudioPath).Where(path => !string.IsNullOrWhiteSpace(path))
                    .Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var source in sources)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!MeetingRecoverySourceInspector.InputsWithinRoots([source], [sessionRoot]) ||
                        !MeetingRecoverySourceInspector.HasNoReparseAncestors(source, sessionRoot)) continue;
                    if (await cache.TryStageAsync(manifest.SessionId, source, cancellationToken)) return true;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
            { /* Leave inaccessible or changed sources for a later check. */ }
        }
        return archiveRoot is not null && audioRoot is not null && transcriptRoot is not null &&
            await StageMergeEvidenceAsync(archiveRoot, audioRoot, transcriptRoot, cancellationToken);
    }

    private async Task<bool> StageMergeEvidenceAsync(string archiveRoot, string audioRoot, string transcriptRoot, CancellationToken cancellationToken)
    {
        var recoveryRoot = AutomaticMeetingRecoveryService.GetRoot(archiveRoot);
        if (!Directory.Exists(recoveryRoot)) return false;
        foreach (var directory in Directory.EnumerateDirectories(recoveryRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var receipt = Path.Combine(directory, "recovery-receipt.json");
            if (File.Exists(receipt) && MeetingRecoverySourceInspector.HasNoReparseAncestors(receipt, archiveRoot) &&
                await cache.TryStageAsync("recovery-receipt:" + Path.GetFullPath(directory), receipt, cancellationToken)) return true;
        }

        var service = new AutomaticMeetingRecoveryService();
        var snapshots = await service.FindAsync(archiveRoot, cancellationToken);
        foreach (var snapshot in snapshots.Where(item => item.Receipt.Action == "Merge" && item.Receipt.State == "Dispatched"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var context = snapshot.Receipt.MergeContext;
            string survivor;
            if (context is not null) survivor = context.SurvivingStem;
            else if (!InterruptedMergeRecoveryPolicy.TryGetLegacySurvivorStem(snapshot.Receipt, out survivor)) continue;
            if (string.IsNullOrWhiteSpace(survivor) || Path.GetFileName(survivor) != survivor ||
                File.Exists(Path.Combine(audioRoot, survivor + ".wav")) ||
                File.Exists(Path.Combine(transcriptRoot, survivor + ".md")) ||
                snapshot.Receipt.Artifacts.All(item => File.Exists(item.OriginalPath)) ||
                InterruptedMergeRecoveryPolicy.HasManualArchiveReceipt(archiveRoot, snapshot.Receipt.MeetingStems)) continue;
            var roots = context is not null ? new[] { context.ArchiveDirectory } : Directory.EnumerateDirectories(archiveRoot).ToArray();
            var candidates = roots.Where(root => !string.IsNullOrWhiteSpace(root) &&
                MeetingRecoverySourceInspector.InputsWithinRoots([Path.Combine(root, "sentinel")], [archiveRoot]) &&
                snapshot.Receipt.Artifacts.All(item =>
                {
                    var stem = Path.GetFileNameWithoutExtension(item.OriginalPath);
                    var archived = Path.Combine(root, "merge-split-pairs", stem, Path.GetFileName(item.OriginalPath));
                    return snapshot.Receipt.MeetingStems.Contains(stem, StringComparer.OrdinalIgnoreCase) &&
                        File.Exists(archived) && new FileInfo(archived).Length == item.Length;
                })).ToArray();
            if (candidates.Length != 1) continue;
            foreach (var item in snapshot.Receipt.Artifacts)
            {
                if (!MeetingRecoverySourceInspector.InputsWithinRoots([item.OriginalPath], [audioRoot, transcriptRoot])) continue;
                var backup = Path.Combine(snapshot.DirectoryPath, item.BackupFile);
                var stem = Path.GetFileNameWithoutExtension(item.OriginalPath);
                var archived = Path.Combine(candidates[0], "merge-split-pairs", stem, Path.GetFileName(item.OriginalPath));
                foreach (var path in new[] { backup, archived })
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!MeetingRecoverySourceInspector.InputsWithinRoots([path], [archiveRoot]) || !File.Exists(path) ||
                        !MeetingRecoverySourceInspector.HasNoReparseAncestors(path, archiveRoot) || new FileInfo(path).Length != item.Length) continue;
                    if (await cache.TryStageAsync(snapshot.Receipt.Fingerprint, path, cancellationToken)) return true;
                }
            }
        }
        return false;
    }
}
