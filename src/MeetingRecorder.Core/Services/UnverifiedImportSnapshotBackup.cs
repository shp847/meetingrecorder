using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

// Additive backup only: this does not associate a snapshot with the original
// meeting, prove a transcript, or authorize deletion of any audio.
internal static class UnverifiedImportSnapshotBackup
{
    internal enum Outcome { Deferred, Review, AlreadyPresent, Created }
    private const long ReserveBytes = 5L * 1024 * 1024 * 1024;
    private const long MaximumBackupBytes = 512L * 1024 * 1024;
    private const int MaximumSnapshotBytes = 64 * 1024 * 1024;
    private const string FolderName = "Unverified recovery snapshots";
    private static readonly Regex OwnedName = new(
        @"\A(?:import-[0-9a-f]{64}-[0-9a-f]{64}\.(?:json|md)|\.import-restage-[0-9a-f]{32}-[0-9a-f]{32}\.(?:tmp|owner|owner\.tmp))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool IsBackupArtifact(string path, string transcriptRoot)
    {
        if (string.IsNullOrWhiteSpace(transcriptRoot) || path.IndexOf(FolderName, StringComparison.OrdinalIgnoreCase) < 0) return false;
        try
        {
            return string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.Combine(Path.GetFullPath(transcriptRoot), FolderName),
                StringComparison.OrdinalIgnoreCase) && OwnedName.IsMatch(Path.GetFileName(path));
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    internal static async Task<Outcome> RunAsync(SessionManifestStore store, string manifestPath, AppConfig config,
        Func<bool> mayContinue, CancellationToken token, Func<string, bool>? isCloud = null,
        Func<bool>? workerRunning = null, Func<string, long>? freeBytes = null, Action<string>? checkpoint = null,
        long? maximumBackupBytes = null)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var running = workerRunning ?? PublishedPartialRecoveryMaintenance.HasWorkerProcess;
            var cloud = isCloud ?? OneDriveAudioRetention.IsUnderConfiguredRoot;
            long Free(string path) => freeBytes?.Invoke(path) ?? new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
            if (!mayContinue() || running() || !Path.IsPathFullyQualified(manifestPath) ||
                !MeetingRecoverySourceInspector.InputsWithinRoots([manifestPath], [config.WorkDir])) return Outcome.Deferred;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.WorkDir));
            var session = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
            if (!string.Equals(Path.GetDirectoryName(session), root, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(manifestPath), "manifest.json", StringComparison.OrdinalIgnoreCase)) return Outcome.Review;
            using var budget = MeetingWorkerLifetimeGuard.TryAcquireBudget(root);
            using var worker = MeetingWorkerLifetimeGuard.TryAcquire(manifestPath);
            if (budget is null || worker is null) return Outcome.Deferred;
            await using var mutation = MeetingArtifactMutationLock.TryAcquire(manifestPath);
            if (mutation is null) return Outcome.Deferred;
            var processing = Path.Combine(session, "processing");
            using var workParents = CloudProtectedDirectoryChain.Open(root, processing);
            await using var manifestFile = ImportedWorkReceiptLease.Open(manifestPath, session, canRetire: false);
            await using var jobFile = ImportedWorkReceiptLease.Open(Path.Combine(session, "import-job.json"), session, canRetire: false);
            var manifest = await store.LoadAsync(manifestPath, token);
            var job = await ImportedCloudHydrationRecovery.ReadJobAsync(jobFile.Content, token);
            if (manifest.State != SessionState.Published || !ImportedWorkRetentionCleanup.IsCandidate(manifest) ||
                !string.Equals(manifest.SessionId, Path.GetFileName(session), StringComparison.Ordinal) || job?.Source is null ||
                job.JobId == Guid.Empty || job.IsReadOnly || job.State != ExternalAudioImportJobState.Published ||
                job.SessionId != manifest.SessionId || !job.Source.SourceRetained ||
                !ExternalAudioImportJobSchemaCompatibility.Resolve(job).CanRead || !ExternalAudioImportJobSchemaCompatibility.Resolve(job).CanWrite ||
                string.IsNullOrWhiteSpace(job.Source.OriginalLocator) || string.IsNullOrWhiteSpace(job.StagedWorkIdentity)) return Outcome.Review;
            var source = Path.GetFullPath(manifest.ImportedSourceAudio!.OriginalPath);
            var stage = Path.Combine(processing, "imported-source.wav");
            if (!cloud(source) || !string.Equals(Path.GetDirectoryName(source), Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.AudioOutputDir)), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(source, Path.GetFullPath(job.Source.OriginalLocator), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(stage, Path.GetFullPath(Path.Combine(session, job.StagedWorkIdentity)), StringComparison.OrdinalIgnoreCase)) return Outcome.Review;
            using var audioParents = CloudProtectedDirectoryChain.Open(config.AudioOutputDir, config.AudioOutputDir);
            bool SourceMissing()
            {
                try { _ = File.GetAttributes(source); return false; }
                catch (FileNotFoundException) { return true; }
                catch (DirectoryNotFoundException) { return true; }
            }
            if (!SourceMissing()) return Outcome.Deferred;
            await using var stageFile = CloudTranscriptReadLease.Open(stage, root);
            await using var snapshotFile = CloudTranscriptReadLease.Open(Path.Combine(processing, "transcription.snapshot.json"), root);
            if (snapshotFile.Content.Length is <= 0 or > MaximumSnapshotBytes) return Outcome.Review;
            var bytes = new byte[checked((int)snapshotFile.Content.Length)];
            await snapshotFile.Content.ReadExactlyAsync(bytes, token);
            var content = UnverifiedImportSnapshot.Read(bytes, manifest.SessionId, Path.GetFileName(source));
            if (content is null) return Outcome.Review;

            void Check()
            {
                token.ThrowIfCancellationRequested();
                if (!mayContinue() || running() || !snapshotFile.IsStillValid() || !stageFile.IsStillValid() || !SourceMissing() ||
                    ImportedOwnedRestage.ExistsOrThrow(Path.Combine(session, "keep-audio")) ||
                    PublishedPartialRecoveryMaintenance.HasPendingMutation(manifestPath) || ProtectedPublicationTransaction.Exists(manifestPath) ||
                    ImportedCloudHydrationIntent.Exists(session) || Free(config.TranscriptOutputDir) < ReserveBytes)
                    throw new IOException("Unverified snapshot backup deferred.");
            }
            Check();
            var targetRoot = Path.GetFullPath(config.TranscriptOutputDir);
            if (string.Equals(targetRoot, root, StringComparison.OrdinalIgnoreCase) ||
                MeetingRecoverySourceInspector.InputsWithinRoots([targetRoot], [root]) ||
                MeetingRecoverySourceInspector.InputsWithinRoots([root], [targetRoot])) return Outcome.Review;
            using var targetParent = CloudProtectedDirectoryChain.Open(targetRoot, targetRoot);
            var directory = Path.Combine(targetRoot, FolderName);
            Directory.CreateDirectory(directory);
            using var targetDirectory = CloudProtectedDirectoryChain.Open(targetRoot, directory);
            var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.SessionId)));
            var prefix = "import-" + identity + "-";
            var stem = prefix + content.Hash;
            var existingVersions = Directory.EnumerateFiles(directory, prefix + "*").Take(17).Count();
            var missing = new[] { ".json", ".md" }.Count(suffix => !ImportedOwnedRestage.ExistsOrThrow(Path.Combine(directory, stem + suffix)));
            if (existingVersions + missing > 16) return Outcome.Review;
            // Bound total retained backup size across sessions. Count logical
            // sizes without opening cloud content; foreign files are untouched.
            long total = 0;
            var enumerated = 0;
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                if (++enumerated > 16_384) return Outcome.Review;
                var name = Path.GetFileName(path);
                if (!name.StartsWith("import-", StringComparison.OrdinalIgnoreCase) || !OwnedName.IsMatch(name)) continue;
                total = checked(total + new FileInfo(path).Length);
            }
            var additional = (ImportedOwnedRestage.ExistsOrThrow(Path.Combine(directory, stem + ".json")) ? 0L : content.Original.LongLength) +
                (ImportedOwnedRestage.ExistsOrThrow(Path.Combine(directory, stem + ".md")) ? 0L : content.Markdown.LongLength);
            if (checked(total + additional) > (maximumBackupBytes ?? MaximumBackupBytes)) return Outcome.Review;
            var created = false;
            foreach (var (suffix, data) in new[] { (".json", content.Original), (".md", content.Markdown) })
            {
                Check();
                var destination = Path.Combine(directory, stem + suffix);
                var hash = Convert.ToHexString(SHA256.HashData(data));
                var intentBytes = SHA256.HashData(Encoding.UTF8.GetBytes(destination.ToUpperInvariant()));
                var intent = new Guid(intentBytes.AsSpan(0, 16));
                var swept = ImportedOwnedRestage.Sweep(intent, directory, destination);
                if (swept.Deferred || swept.ReviewCount != 0) return Outcome.Review;
                // A fresh interrupted receipt cannot yet be retired. Do not
                // create another temporary on every idle pass while it ages.
                if (Directory.EnumerateFiles(directory, ".import-restage-" + intent.ToString("N") + "-*").Take(1).Any())
                    return Outcome.Deferred;
                if (ImportedOwnedRestage.ExistsOrThrow(destination))
                {
                    await using var existing = CloudTranscriptReadLease.Open(destination, targetRoot);
                    if (existing.Content.Length != data.Length ||
                        !string.Equals(await IdleRetentionHash.ComputeAsync(existing.Content, Check, token), hash, StringComparison.OrdinalIgnoreCase) ||
                        !existing.IsStillValid()) return Outcome.Review;
                    continue;
                }
                Check();
                checkpoint?.Invoke("before-" + suffix);
                await using var input = new MemoryStream(data, writable: false);
                await ImportedOwnedRestage.CopyAsync(intent, input, destination, hash, data.Length, DateTime.UtcNow, Check, token,
                    afterMove: () => checkpoint?.Invoke("moved-" + suffix),
                    afterCreate: () => checkpoint?.Invoke("temp-" + suffix),
                    beforeOwnerCommit: () => checkpoint?.Invoke("owner-" + suffix),
                    beforeMove: () => checkpoint?.Invoke("commit-" + suffix));
                created = true;
                checkpoint?.Invoke("after-" + suffix);
            }
            return created ? Outcome.Created : Outcome.AlreadyPresent;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (UnsafeImportedWorkReceiptException) { return Outcome.Review; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or
            NotSupportedException or System.Security.SecurityException or System.Text.Json.JsonException or OverflowException)
        { return Outcome.Deferred; }
    }
}
