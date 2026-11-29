using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.App.Services;

/// <summary>Publishes usable earlier transcript files without changing their originals or requiring audio.</summary>
internal sealed class TranscriptOnlyRecoveryCycle(SessionManifestStore store, ArtifactPathBuilder paths, string? cacheRoot = null,
    CloudRecoveryCopyCache? cloudCache = null)
{
    private sealed record Transaction(string SessionId, string Stem, string SourceMarkdown, string SourceJson,
        string SourceMarkdownHash, string SourceJsonHash, string StagedMarkdown, string StagedJson,
        string MarkdownHash, string JsonHash);
    private readonly string _cacheRoot = Path.GetFullPath(cacheRoot ?? Path.Combine(AppDataPaths.GetManagedAppRootForCurrentContext(), "transcript-recovery"));
    private readonly CloudRecoveryCopyCache _cloudCache = cloudCache ?? new CloudRecoveryCopyCache();

    public async Task<bool> RunAsync(IReadOnlyList<MeetingOutputRecord> records, string workRoot, string transcriptRoot,
        CancellationToken cancellationToken)
    {
        foreach (var meeting in records.Where(item => item.ManifestState == SessionState.Failed &&
                     item.TranscriptionStage == StageExecutionState.Succeeded && !string.IsNullOrWhiteSpace(item.ManifestPath) &&
                     !(item.RecoveredTranscriptWithoutAudio && !string.IsNullOrWhiteSpace(item.MarkdownPath))))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!MeetingRecoverySourceInspector.InputsWithinRoots([meeting.ManifestPath], [workRoot])) continue;
                var manifest = await store.LoadAsync(meeting.ManifestPath!, cancellationToken);
                if (manifest.State != SessionState.Failed || manifest.TranscriptionStatus.State != StageExecutionState.Succeeded ||
                    manifest.ImportedSourceAudio is not null) continue;
                var root = Path.GetDirectoryName(meeting.ManifestPath!)!;
                var title = string.IsNullOrWhiteSpace(manifest.DetectedTitle) ? manifest.SessionId : manifest.DetectedTitle;
                var stem = paths.BuildFileStem(manifest.Platform, manifest.StartedAtUtc, title);
                if (!string.Equals(stem, meeting.Stem, StringComparison.OrdinalIgnoreCase)) continue;
                var sourceAvailability = MeetingRecoverySourceInspector.Inspect(meeting.AudioPath, manifest, root);
                if (sourceAvailability == MeetingRecommendationAvailability.Available) continue;
                var expectedDuration = manifest.EndedAtUtc is { } end && end > manifest.StartedAtUtc
                    ? end - manifest.StartedAtUtc : (TimeSpan?)null;
                var candidate = await PriorStagedTranscript.FindAsync(root, stem, manifest.SessionId, null, cancellationToken, expectedDuration, _cloudCache);
                if (candidate is not null)
                {
                    if (await PromoteAsync(candidate, manifest, stem, transcriptRoot, cancellationToken)) return true;
                    continue;
                }
                var snapshot = await FindSnapshotCandidateAsync(manifest, root, stem, expectedDuration, cancellationToken);
                if (snapshot is null) continue;
                // Keep the original snapshot stable until both recovered files are published.
                await using var snapshotLock = new FileStream(snapshot.Value.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (await HashAsync(snapshot.Value.Path, cancellationToken) != snapshot.Value.Hash) continue;
                if (await PromoteAsync(snapshot.Value.Candidate, manifest, stem, transcriptRoot, cancellationToken)) return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException or InvalidOperationException or FormatException)
            { /* Existing or changing files remain untouched and can be checked later. */ }
        }
        return false;
    }

    private async Task<(PriorStagedTranscript.Candidate Candidate, string Path, string Hash)?> FindSnapshotCandidateAsync(MeetingSessionManifest manifest,
        string sessionRoot, string stem, TimeSpan? expectedDuration, CancellationToken cancellationToken)
    {
        var originalSnapshot = Path.Combine(sessionRoot, "processing", "transcription.snapshot.json");
        var snapshotPath = _cloudCache.Resolve(manifest.SessionId, originalSnapshot) ?? originalSnapshot;
        var trustedRoot = MeetingRecoverySourceInspector.InputsWithinRoots([snapshotPath], [sessionRoot])
            ? sessionRoot : _cloudCache.Root;
        if (!File.Exists(snapshotPath) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(snapshotPath) ||
            !MeetingRecoverySourceInspector.InputsWithinRoots([snapshotPath], [trustedRoot]) ||
            !MeetingRecoverySourceInspector.HasNoReparseAncestors(snapshotPath, trustedRoot) ||
            new FileInfo(snapshotPath).Length > 64L * 1024 * 1024) return null;
        await using var snapshotLock = new FileStream(snapshotPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var sourceHash = await HashAsync(snapshotPath, cancellationToken);
        var document = JsonNode.Parse(await File.ReadAllTextAsync(snapshotPath, cancellationToken)) as JsonObject;
        var savedSession = (document?["sessionId"] ?? document?["SessionId"])?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(savedSession) && savedSession != manifest.SessionId) return null;
        var transcription = await SessionProcessor.LoadPersistedTranscriptionSnapshotAsync(snapshotPath, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (transcription is null || transcription.Segments.Count == 0 || transcription.Segments.Any(segment =>
                segment.Start < TimeSpan.Zero || segment.End < segment.Start ||
                expectedDuration is { } duration && segment.End > duration + TimeSpan.FromSeconds(2)) ||
            await HashAsync(snapshotPath, cancellationToken) != sourceHash) return null;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.SessionId + "|" + stem + "|" + sourceHash)));
        var directory = Path.Combine(_cacheRoot, "snapshots", key);
        Directory.CreateDirectory(directory);
        var markdown = Path.Combine(directory, "snapshot.md");
        var json = Path.Combine(directory, "snapshot.json");
        if (!MeetingRecoverySourceInspector.HasNoReparseAncestors(markdown, _cacheRoot)) return null;
        var renderer = new TranscriptRenderer();
        var markdownText = renderer.RenderMarkdown(manifest, transcription.Segments);
        var jsonText = renderer.RenderJson(manifest, transcription.Segments);
        if (!HasSpaceFor(Encoding.UTF8.GetByteCount(markdownText) + (long)Encoding.UTF8.GetByteCount(jsonText))) return null;
        if (!await EnsureFileAsync(markdown, markdownText, cancellationToken) ||
            !await EnsureFileAsync(json, jsonText, cancellationToken) || await HashAsync(snapshotPath, cancellationToken) != sourceHash) return null;
        return (new PriorStagedTranscript.Candidate(markdown, json, StageArtifactFingerprint.Capture(markdown, json)), snapshotPath, sourceHash);
    }

    private static async Task<bool> EnsureFileAsync(string path, string content, CancellationToken cancellationToken)
    {
        if (File.Exists(path)) return !CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(path) &&
            string.Equals(await File.ReadAllTextAsync(path, cancellationToken), content, StringComparison.Ordinal);
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteAsync(content.AsMemory(), cancellationToken);
        return true;
    }

    private async Task<bool> PromoteAsync(PriorStagedTranscript.Candidate candidate, MeetingSessionManifest manifest,
        string stem, string transcriptRoot, CancellationToken cancellationToken)
    {
        await using var markdownLock = new FileStream(candidate.MarkdownPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var jsonLock = new FileStream(candidate.JsonPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!candidate.Fingerprint.IsCurrent()) return false;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.SessionId + "|" + stem)));
        var root = Path.Combine(_cacheRoot, key);
        var receiptPath = Path.Combine(root, "transaction.json");
        var markdownTarget = Path.GetFullPath(Path.Combine(transcriptRoot, stem + ".md"));
        var jsonTarget = Path.GetFullPath(Path.Combine(ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcriptRoot), stem + ".json"));
        Transaction? transaction = null;
        if (File.Exists(receiptPath))
        {
            if (CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(receiptPath) ||
                !MeetingRecoverySourceInspector.HasNoReparseAncestors(receiptPath, _cacheRoot)) return false;
            transaction = JsonSerializer.Deserialize<Transaction>(await File.ReadAllTextAsync(receiptPath, cancellationToken));
        }
        if (transaction is null)
        {
            if (File.Exists(markdownTarget) || File.Exists(jsonTarget) || Directory.Exists(markdownTarget) || Directory.Exists(jsonTarget)) return false;
            var note = "This transcript was recovered from earlier work. The recording is unavailable and the transcript source could not be verified.";
            var markdown = await File.ReadAllTextAsync(candidate.MarkdownPath, cancellationToken);
            var heading = markdown.IndexOf("## Transcript", StringComparison.Ordinal);
            if (heading < 0) return false;
            var json = JsonNode.Parse(await File.ReadAllTextAsync(candidate.JsonPath, cancellationToken)) as JsonObject;
            if (json is null) return false;
            json["transcriptRecoveryNote"] = note;
            json["transcriptWithoutAudio"] = true;
            var annotatedMarkdown = markdown.Insert(heading, $"> {note}{Environment.NewLine}{Environment.NewLine}");
            var annotatedJson = json.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            if (!HasSpaceFor(Encoding.UTF8.GetByteCount(annotatedMarkdown) + (long)Encoding.UTF8.GetByteCount(annotatedJson) + 64 * 1024)) return false;
            var stage = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            if (!MeetingRecoverySourceInspector.HasNoReparseAncestors(Path.Combine(stage, "probe"), _cacheRoot)) return false;
            var stagedMd = Path.Combine(stage, "recovered.md");
            var stagedJson = Path.Combine(stage, "recovered.json");
            await File.WriteAllTextAsync(stagedMd, annotatedMarkdown, cancellationToken);
            await File.WriteAllTextAsync(stagedJson, annotatedJson, cancellationToken);
            if (!candidate.Fingerprint.IsCurrent()) return false;
            transaction = new Transaction(manifest.SessionId, stem, candidate.MarkdownPath, candidate.JsonPath,
                await HashAsync(candidate.MarkdownPath, cancellationToken), await HashAsync(candidate.JsonPath, cancellationToken),
                stagedMd, stagedJson, await HashAsync(stagedMd, cancellationToken), await HashAsync(stagedJson, cancellationToken));
            Directory.CreateDirectory(root);
            var tempReceipt = receiptPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(tempReceipt, JsonSerializer.Serialize(transaction), cancellationToken);
            File.Move(tempReceipt, receiptPath);
        }
        if (transaction.SessionId != manifest.SessionId || transaction.Stem != stem ||
            !string.Equals(transaction.SourceMarkdown, candidate.MarkdownPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(transaction.SourceJson, candidate.JsonPath, StringComparison.OrdinalIgnoreCase) ||
            !MeetingRecoverySourceInspector.InputsWithinRoots([transaction.StagedMarkdown, transaction.StagedJson], [root]) ||
            !MeetingRecoverySourceInspector.HasNoReparseAncestors(transaction.StagedMarkdown, root) ||
            !MeetingRecoverySourceInspector.HasNoReparseAncestors(transaction.StagedJson, root) ||
            !candidate.Fingerprint.IsCurrent() ||
            await HashAsync(candidate.MarkdownPath, cancellationToken) != transaction.SourceMarkdownHash ||
            await HashAsync(candidate.JsonPath, cancellationToken) != transaction.SourceJsonHash ||
            await HashAsync(transaction.StagedMarkdown, cancellationToken) != transaction.MarkdownHash ||
            await HashAsync(transaction.StagedJson, cancellationToken) != transaction.JsonHash) return false;
        await PromoteFileAsync(transaction.StagedJson, jsonTarget, transaction.JsonHash, cancellationToken);
        await PromoteFileAsync(transaction.StagedMarkdown, markdownTarget, transaction.MarkdownHash, cancellationToken);
        return true;
    }

    private static async Task PromoteFileAsync(string source, string destination, string hash, CancellationToken cancellationToken)
    {
        if (File.Exists(destination))
        {
            if (CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(destination) || await HashAsync(destination, cancellationToken) != hash)
                throw new IOException("An existing transcript differs from the recovery copy.");
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + ".recovery-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await input.CopyToAsync(output, cancellationToken);
            if (await HashAsync(temporary, cancellationToken) != hash) throw new IOException("The recovery copy changed.");
            File.Move(temporary, destination);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    private bool HasSpaceFor(long bytes)
    {
        const long limit = 1024L * 1024 * 1024;
        try
        {
            Directory.CreateDirectory(_cacheRoot);
            var root = Path.GetPathRoot(_cacheRoot);
            if (string.IsNullOrEmpty(root) || new DriveInfo(root).DriveType != DriveType.Fixed ||
                new DriveInfo(root).AvailableFreeSpace < limit + bytes) return false;
            var used = Directory.EnumerateFiles(_cacheRoot, "*", new EnumerationOptions { RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline, IgnoreInaccessible = true })
                .Sum(path => new FileInfo(path).Length);
            return bytes >= 0 && used <= limit - bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }
}
