using System.Security.Cryptography;
using System.Text.Json;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

/// <summary>Resumes a protected publication only when every previously written file is unchanged.</summary>
internal static class ProtectedPublicationTransaction
{
    private sealed record Item(string Source, string Target, string Hash);
    private sealed record Receipt(string SessionId, string Stem, string Audio, string AudioHash,
        string? RecoveryNote, IReadOnlyList<Item> Items);

    private static string ReceiptPath(string manifestPath) => Path.Combine(Path.GetDirectoryName(manifestPath)!, "processing", "protected-publication.json");

    internal static bool Exists(string manifestPath) => File.Exists(ReceiptPath(manifestPath));

    internal static void MarkCompleted(string manifestPath)
    {
        var path = ReceiptPath(manifestPath);
        try
        {
            if (File.Exists(path)) File.Move(path, path + ".completed-" + Guid.NewGuid().ToString("N"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static async Task<string?> GetRecoveryNoteAsync(MeetingSessionManifest manifest, string manifestPath,
        string stem, AppConfig config, CancellationToken cancellationToken) =>
        (await ReadAsync(manifest, manifestPath, stem, config, cancellationToken)).RecoveryNote;

    internal static async Task<bool> CanResumeAsync(MeetingSessionManifest manifest, string manifestPath, string stem,
        AppConfig config, CancellationToken cancellationToken)
    {
        try
        {
            if (manifest.ProcessingOverrides?.ProtectExistingPublishedArtifacts != true || !Exists(manifestPath)) return false;
            var receipt = await ReadAsync(manifest, manifestPath, stem, config, cancellationToken);
            return await CheckAsync(receipt, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException)
        { return false; }
    }

    internal static async Task<PublishedArtifactSet> PublishAsync(MeetingSessionManifest manifest, string manifestPath,
        string stem, string sourceAudio, string markdown, string json, AppConfig config, FilePublishService publisher,
        CancellationToken cancellationToken)
    {
        var path = ReceiptPath(manifestPath);
        if (!Exists(manifestPath))
        {
            var transcript = Path.GetFullPath(Path.Combine(config.TranscriptOutputDir, stem + ".md"));
            var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
            var targets = new[] { transcript, Path.GetFullPath(Path.Combine(sidecars, stem + ".json")),
                Path.GetFullPath(Path.Combine(sidecars, stem + ".ready")) };
            if (targets.Any(target => File.Exists(target) || Directory.Exists(target)))
                throw new IOException("Existing transcript artifacts must be preserved.");
            var audio = Path.GetFullPath(await publisher.PublishAudioAsync(sourceAudio, config.AudioOutputDir, stem, cancellationToken, true));
            if (CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(audio)) throw new IOException("The published audio is unavailable locally.");
            var stage = Path.GetDirectoryName(markdown)!;
            var ready = Path.Combine(stage, "protected-ready.marker");
            await File.WriteAllTextAsync(ready, "ready", cancellationToken);
            var sources = new[] { markdown, json, ready };
            var items = new List<Item>();
            for (var i = 0; i < targets.Length; i++)
                items.Add(new Item(Path.GetFullPath(sources[i]), targets[i], await HashAsync(sources[i], cancellationToken)));
            var receipt = new Receipt(manifest.SessionId, stem, audio, await HashAsync(audio, cancellationToken), manifest.TranscriptRecoveryNote, items);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(receipt), cancellationToken);
                File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return await ResumeAsync(manifest, manifestPath, stem, config, cancellationToken);
    }

    internal static async Task<PublishedArtifactSet> ResumeAsync(MeetingSessionManifest manifest, string manifestPath,
        string stem, AppConfig config, CancellationToken cancellationToken)
    {
        var receipt = await ReadAsync(manifest, manifestPath, stem, config, cancellationToken);
        await using var audioLock = new FileStream(receipt.Audio, FileMode.Open, FileAccess.Read, FileShare.Read);
        var locks = new List<FileStream>();
        try
        {
            foreach (var item in receipt.Items)
                locks.Add(new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.Read));
            if (!await CheckAsync(receipt, cancellationToken)) throw new IOException("Recovery files changed before publication.");
            foreach (var item in receipt.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(item.Target)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
                var temp = item.Target + ".recovery-" + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await using (var input = new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
                    await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                        await input.CopyToAsync(output, cancellationToken);
                    if (await HashAsync(temp, cancellationToken) != item.Hash) throw new IOException("Recovery copy changed.");
                    File.Move(temp, item.Target);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            return new PublishedArtifactSet(receipt.Audio, receipt.Items[0].Target, receipt.Items[1].Target, receipt.Items[2].Target);
        }
        finally { foreach (var stream in locks) await stream.DisposeAsync(); }
    }

    private static async Task<Receipt> ReadAsync(MeetingSessionManifest manifest, string manifestPath, string stem,
        AppConfig config, CancellationToken cancellationToken)
    {
        var sessionRoot = Path.GetDirectoryName(manifestPath)!;
        var path = ReceiptPath(manifestPath);
        if (!MeetingRecoverySourceInspector.HasNoReparseAncestors(path, sessionRoot) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(path))
            throw new IOException("Recovery record unavailable.");
        var receipt = JsonSerializer.Deserialize<Receipt>(await File.ReadAllTextAsync(path, cancellationToken))
            ?? throw new InvalidDataException("Recovery record invalid.");
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
        var targets = new[] { Path.GetFullPath(Path.Combine(config.TranscriptOutputDir, stem + ".md")),
            Path.GetFullPath(Path.Combine(sidecars, stem + ".json")), Path.GetFullPath(Path.Combine(sidecars, stem + ".ready")) };
        if (Path.GetFileName(stem) != stem || receipt.SessionId != manifest.SessionId || receipt.Stem != stem || receipt.Items is null || receipt.Items.Count != 3 ||
            receipt.Items.Any(item => item is null) ||
            !string.Equals(receipt.Audio, Path.GetFullPath(Path.Combine(config.AudioOutputDir, stem + ".wav")), StringComparison.OrdinalIgnoreCase) ||
            !receipt.Items.Select(item => item.Target).SequenceEqual(targets, StringComparer.OrdinalIgnoreCase) ||
            receipt.Items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Source) || string.IsNullOrWhiteSpace(item.Hash) || item.Hash.Length != 64 ||
                !MeetingRecoverySourceInspector.InputsWithinRoots([item.Source], [Path.Combine(sessionRoot, "processing")]) ||
                !MeetingRecoverySourceInspector.HasNoReparseAncestors(item.Source, sessionRoot)))
            throw new InvalidDataException("Recovery record does not match the meeting.");
        return receipt;
    }

    private static async Task<bool> CheckAsync(Receipt receipt, CancellationToken cancellationToken)
    {
        if (!File.Exists(receipt.Audio) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(receipt.Audio) ||
            await HashAsync(receipt.Audio, cancellationToken) != receipt.AudioHash) return false;
        foreach (var item in receipt.Items)
        {
            if (!File.Exists(item.Source) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(item.Source) ||
                await HashAsync(item.Source, cancellationToken) != item.Hash || Directory.Exists(item.Target)) return false;
            if (File.Exists(item.Target) && (CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(item.Target) ||
                await HashAsync(item.Target, cancellationToken) != item.Hash)) return false;
        }
        return true;
    }

    private static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
    }
}
