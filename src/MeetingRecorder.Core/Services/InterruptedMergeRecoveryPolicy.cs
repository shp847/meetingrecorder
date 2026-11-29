using System.Security.Cryptography;
using System.Globalization;
using MeetingRecorder.Core.Domain;
using NAudio.Wave;

namespace MeetingRecorder.Core.Services;

internal enum InterruptedMergeRecoveryDecision { Hold, RestoreLostSources, MergeAlreadyCompleted }

/// <summary>Requires explicit lineage and verified archived inputs before restoring an interrupted merge.</summary>
internal static class InterruptedMergeRecoveryPolicy
{
    public static async Task<InterruptedMergeRecoveryDecision> EvaluateAsync(AutomaticRecoverySnapshot snapshot,
        string archiveRoot, string audioRoot, string transcriptRoot, AutomaticMeetingRecoveryService recovery,
        CancellationToken cancellationToken)
    {
        var context = snapshot.Receipt.MergeContext ?? await TryResolveLegacyContextAsync(snapshot, archiveRoot, recovery, cancellationToken);
        if (snapshot.Receipt.Action != "Merge" || snapshot.Receipt.State != "Dispatched" || context is null ||
            string.IsNullOrWhiteSpace(context.ArchiveDirectory) ||
            string.IsNullOrWhiteSpace(context.SurvivingStem) || Path.GetFileName(context.SurvivingStem) != context.SurvivingStem ||
            snapshot.Receipt.MeetingStems.Count < 2 || snapshot.Receipt.MeetingStems.Any(stem =>
                string.IsNullOrWhiteSpace(stem) || Path.GetFileName(stem) != stem) ||
            !MeetingRecoverySourceInspector.InputsWithinRoots([Path.Combine(context.ArchiveDirectory, "sentinel")], [archiveRoot]))
            return InterruptedMergeRecoveryDecision.Hold;
        try
        {
            if (HasManualArchiveReceipt(archiveRoot, snapshot.Receipt.MeetingStems)) return InterruptedMergeRecoveryDecision.Hold;
            var localBackups = TryGetLocalBackups(snapshot, archiveRoot);
            if (localBackups is null) return InterruptedMergeRecoveryDecision.Hold;
            var copies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var artifact in snapshot.Receipt.Artifacts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stem = Path.GetFileNameWithoutExtension(artifact.OriginalPath);
                if (!snapshot.Receipt.MeetingStems.Contains(stem, StringComparer.OrdinalIgnoreCase)) return InterruptedMergeRecoveryDecision.Hold;
                var archived = Path.Combine(context.ArchiveDirectory, "merge-split-pairs", stem, Path.GetFileName(artifact.OriginalPath));
                var local = ResolveLocalCopy(snapshot.Receipt.Fingerprint, archived, archiveRoot);
                if (local is null) return InterruptedMergeRecoveryDecision.Hold;
                copies[artifact.OriginalPath] = local;
            }
            if (!await recovery.CanRestoreAsync(snapshot, [audioRoot, transcriptRoot], cancellationToken, localBackups) ||
                !await recovery.AreCopiesVerifiedAsync(snapshot, copies, cancellationToken, localBackups)) return InterruptedMergeRecoveryDecision.Hold;

            var audio = Path.Combine(audioRoot, context.SurvivingStem + ".wav");
            var markdown = Path.Combine(transcriptRoot, context.SurvivingStem + ".md");
            if (File.Exists(audio) || File.Exists(markdown))
            {
                if (!File.Exists(audio) || !File.Exists(markdown) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(audio) ||
                    CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(markdown) ||
                    MeetingRecoverySourceInspector.InspectPaths([audio]) != MeetingRecommendationAvailability.Available ||
                    !(await File.ReadAllTextAsync(markdown, cancellationToken)).Contains("## Transcript", StringComparison.Ordinal))
                    return InterruptedMergeRecoveryDecision.Hold;
                var sourceAudio = snapshot.Receipt.Artifacts.Where(item =>
                    string.Equals(Path.GetExtension(item.OriginalPath), ".wav", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (sourceAudio.Length != snapshot.Receipt.MeetingStems.Count) return InterruptedMergeRecoveryDecision.Hold;
                var total = TimeSpan.Zero;
                foreach (var item in sourceAudio)
                {
                    using var reader = new WaveFileReader(copies[item.OriginalPath]);
                    total += reader.TotalTime;
                }
                using var survivor = new WaveFileReader(audio);
                if ((survivor.TotalTime - total).Duration() > TimeSpan.FromSeconds(2)) return InterruptedMergeRecoveryDecision.Hold;
                return InterruptedMergeRecoveryDecision.MergeAlreadyCompleted;
            }

            var missing = false;
            foreach (var item in snapshot.Receipt.Artifacts)
            {
                if (Directory.Exists(item.OriginalPath)) return InterruptedMergeRecoveryDecision.Hold;
                if (!File.Exists(item.OriginalPath)) { missing = true; continue; }
                if (CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(item.OriginalPath)) return InterruptedMergeRecoveryDecision.Hold;
                await using var input = new FileStream(item.OriginalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                if (input.Length != item.Length || !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken)), item.Sha256, StringComparison.Ordinal))
                    return InterruptedMergeRecoveryDecision.Hold;
            }
            return missing ? InterruptedMergeRecoveryDecision.RestoreLostSources : InterruptedMergeRecoveryDecision.Hold;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or NotSupportedException)
        { return InterruptedMergeRecoveryDecision.Hold; }
    }

    private static async Task<AutomaticMergeContext?> TryResolveLegacyContextAsync(AutomaticRecoverySnapshot snapshot,
        string archiveRoot, AutomaticMeetingRecoveryService recovery, CancellationToken cancellationToken)
    {
        if (snapshot.Receipt.Action != "Merge" || snapshot.Receipt.State != "Dispatched" ||
            !TryGetLegacySurvivorStem(snapshot.Receipt, out var survivor)) return null;
        try
        {
            var localBackups = TryGetLocalBackups(snapshot, archiveRoot);
            if (localBackups is null) return null;
            string? matchedDirectory = null;
            foreach (var directory in Directory.EnumerateDirectories(archiveRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var copies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in snapshot.Receipt.Artifacts)
                {
                    var stem = Path.GetFileNameWithoutExtension(item.OriginalPath);
                    var archived = Path.Combine(directory, "merge-split-pairs", stem, Path.GetFileName(item.OriginalPath));
                    var local = ResolveLocalCopy(snapshot.Receipt.Fingerprint, archived, archiveRoot);
                    if (!snapshot.Receipt.MeetingStems.Contains(stem, StringComparer.OrdinalIgnoreCase) || local is null)
                    { copies.Clear(); break; }
                    copies[item.OriginalPath] = local;
                }
                if (copies.Count != snapshot.Receipt.Artifacts.Count ||
                    !await recovery.AreCopiesVerifiedAsync(snapshot, copies, cancellationToken, localBackups)) continue;
                if (matchedDirectory is not null) return null; // Duplicate evidence does not identify the operation.
                matchedDirectory = directory;
            }
            return matchedDirectory is null ? null : new AutomaticMergeContext(matchedDirectory, survivor);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or NotSupportedException)
        { return null; }
    }

    internal static bool TryGetLegacySurvivorStem(AutomaticRecoveryReceipt receipt, out string survivor)
    {
        survivor = string.Empty;
        var fields = receipt.Fingerprint.Split('|');
        if (fields.Length != 6 || fields[0] != "Merge" || receipt.MeetingStems.Count < 2 ||
            !fields[3].Split(',').OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(receipt.MeetingStems.OrderBy(value => value, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase)) return false;
        var parsed = new List<(string Stem, DateTimeOffset Started, MeetingPlatform Platform, string Slug)>();
        foreach (var stem in receipt.MeetingStems)
        {
            var pieces = stem.Split('_', 4);
            if (pieces.Length != 4 || !DateTimeOffset.TryParseExact(pieces[0] + "_" + pieces[1], "yyyy-MM-dd_HHmmss",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start)) return false;
            var platform = pieces[2] switch { "teams" => MeetingPlatform.Teams, "gmeet" => MeetingPlatform.GoogleMeet,
                "zoom" => MeetingPlatform.Zoom, "manual" => MeetingPlatform.Manual, "unknown" => MeetingPlatform.Unknown, _ => (MeetingPlatform?)null };
            if (platform is null || string.IsNullOrWhiteSpace(pieces[3]) || Path.GetFileName(stem) != stem) return false;
            parsed.Add((stem, start, platform.Value, pieces[3]));
        }
        var first = parsed.OrderBy(item => item.Started).ThenBy(item => item.Stem, StringComparer.OrdinalIgnoreCase).First();
        if (string.IsNullOrWhiteSpace(fields[4]))
        {
            if (parsed.Any(item => !string.Equals(item.Slug, first.Slug, StringComparison.OrdinalIgnoreCase))) return false;
            survivor = first.Stem;
        }
        else survivor = new ArtifactPathBuilder().BuildFileStem(first.Platform, first.Started, fields[4]);
        return true;
    }

    internal static IReadOnlyDictionary<string, string>? TryGetLocalBackups(AutomaticRecoverySnapshot snapshot, string archiveRoot)
    {
        var local = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var artifact in snapshot.Receipt.Artifacts)
        {
            var backup = Path.Combine(snapshot.DirectoryPath, artifact.BackupFile);
            if (!MeetingRecoverySourceInspector.InputsWithinRoots([backup], [AutomaticMeetingRecoveryService.GetRoot(archiveRoot)])) return null;
            var available = ResolveLocalCopy(snapshot.Receipt.Fingerprint, backup, archiveRoot);
            if (available is null) return null;
            if (!string.Equals(available, backup, StringComparison.OrdinalIgnoreCase)) local[backup] = available;
        }
        return local;
    }

    private static string? ResolveLocalCopy(string fingerprint, string path, string archiveRoot)
    {
        if (!File.Exists(path) || !MeetingRecoverySourceInspector.InputsWithinRoots([path], [archiveRoot]) ||
            !MeetingRecoverySourceInspector.HasNoReparseAncestors(path, archiveRoot)) return null;
        return CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(path)
            ? new CloudRecoveryCopyCache().Resolve(fingerprint, path) : path;
    }

    internal static bool HasManualArchiveReceipt(string archiveRoot, IEnumerable<string> stems)
    {
        var roots = Directory.EnumerateDirectories(archiveRoot).Prepend(archiveRoot);
        foreach (var root in roots)
        foreach (var stem in stems)
            if (File.Exists(Path.Combine(root, "manual-archive", stem, MeetingArchiveReceiptService.ReceiptFileName))) return true;
        return false;
    }
}
