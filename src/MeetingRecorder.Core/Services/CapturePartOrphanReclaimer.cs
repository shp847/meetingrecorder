using System.Security.Cryptography;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

// Reclaims only an identity-bound temporary whose audio is a proven prefix of
// a retained, identity-bound regenerated part. Mutations are journaled.
internal static class CapturePartOrphanReclaimer
{
    internal enum Outcome { Reclaimed, Settled, Deferred, Review }
    private const string JournalSuffix = ".reclaim.json";

    internal static async Task<Outcome> RunAsync(SessionManifestStore store, string workRoot, string manifestPath,
        string orphanOwnerPath, string candidateOwnerPath, Func<bool> mayContinue, CancellationToken token,
        Action<string>? checkpoint = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(mayContinue);
        token.ThrowIfCancellationRequested();
        ImportedWorkReceiptLease? manifestFile = null, orphanOwnerFile = null, candidateOwnerFile = null;
        ImportedWorkReceiptLease? orphanFile = null, candidateFile = null, existingJournal = null;
        FileStream? newJournal = null;
        var newJournalCommitted = false;
        try
        {
            if (!mayContinue() || !Path.IsPathFullyQualified(workRoot) || !Path.IsPathFullyQualified(manifestPath) ||
                !Path.IsPathFullyQualified(orphanOwnerPath) || !Path.IsPathFullyQualified(candidateOwnerPath)) return Outcome.Deferred;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workRoot));
            var manifest = Path.GetFullPath(manifestPath);
            var sessionRoot = Path.GetDirectoryName(manifest);
            if (sessionRoot is null || !string.Equals(Path.GetDirectoryName(sessionRoot), root, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(manifest), "manifest.json", StringComparison.OrdinalIgnoreCase)) return Outcome.Review;
            var processing = Path.Combine(sessionRoot, "processing");
            var orphanOwner = Path.GetFullPath(orphanOwnerPath);
            var candidateOwner = Path.GetFullPath(candidateOwnerPath);
            if (!string.Equals(orphanOwner, orphanOwnerPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(candidateOwner, candidateOwnerPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(orphanOwner, candidateOwner, StringComparison.OrdinalIgnoreCase) ||
                !MeetingRecoverySourceInspector.InputsWithinRoots([orphanOwner, candidateOwner], [processing]) ||
                !string.Equals(Path.GetFileName(Path.GetDirectoryName(orphanOwner)), "parts", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(Path.GetDirectoryName(candidateOwner)), "parts", StringComparison.OrdinalIgnoreCase) ||
                !orphanOwner.EndsWith(".tmp.owner", StringComparison.Ordinal) || !candidateOwner.EndsWith(".tmp.owner", StringComparison.Ordinal) ||
                !TranscriptFirstRetention.IsOwnedPath(manifest + ".artifact-lock")) return Outcome.Review;
            var journalPath = orphanOwner + JournalSuffix;
            var orphanPath = orphanOwner[..^6];
            var hasJournal = ImportedOwnedRestage.ExistsOrThrow(journalPath);
            var hasOwner = ImportedOwnedRestage.ExistsOrThrow(orphanOwner);
            var hasOrphan = ImportedOwnedRestage.ExistsOrThrow(orphanPath);
            if (!hasJournal && !hasOwner && !hasOrphan) return Outcome.Settled;
            if (!hasJournal && (!hasOwner || !hasOrphan) || hasOrphan && !hasOwner) return Outcome.Review;
            using var worker = MeetingWorkerLifetimeGuard.TryAcquire(manifest);
            if (worker is null) return Outcome.Deferred;
            await using var mutation = MeetingArtifactMutationLock.TryAcquire(manifest);
            if (mutation is null || PublishedPartialRecoveryMaintenance.HasPendingMutation(manifest)) return Outcome.Deferred;
            manifestFile = ImportedWorkReceiptLease.Open(manifest, sessionRoot, distinguishUnsafe: true);
            var current = await store.LoadAsync(manifest, token);
            if (current.State is not (SessionState.Failed or SessionState.Published) || current.ImportedSourceAudio is not null ||
                current.ProcessingOverrides is { ProtectExistingPublishedArtifacts: true } or { ForceTranscription: true } or
                    { ForceSpeakerLabeling: true } or { RecoverPartialAudio: true } or { ReusePriorTranscriptForRecovery: true } ||
                current.AutomaticModelRecoveryAttemptId is not null ||
                current.AutomaticModelRecoveryRetryAfterUtc is not null ||
                new[] { current.TranscriptionStatus, current.PublishStatus, current.DiarizationStatus, current.SummarizationStatus }
                    .Any(status => status.State is StageExecutionState.Queued or StageExecutionState.Running) ||
                ProtectedPublicationTransaction.Exists(manifest)) return Outcome.Deferred;
            void Check()
            {
                token.ThrowIfCancellationRequested();
                if (!mayContinue() || ImportedOwnedRestage.ExistsOrThrow(Path.Combine(sessionRoot, "keep-audio")))
                    throw new OperationCanceledException("Capture cleanup paused.");
            }
            Check();
            var inputs = current.RawChunkPaths.Concat(current.MicrophoneChunkPaths).ToArray();
            using var inputLease = CaptureAudioInputLease.Open(sessionRoot, inputs, Check, token);
            var revision = inputLease.ComputeRevision(current);
            candidateOwnerFile = ImportedWorkReceiptLease.Open(candidateOwner, sessionRoot, distinguishUnsafe: true);
            var candidateOwnerBytes = await ReadSmallAsync(candidateOwnerFile.Content, token);
            var candidate = CapturePartOwnerRecord.Read(candidateOwnerBytes);
            if (candidate is null || !string.Equals(candidate.ReceiptIdentity, ImportedOwnedRestage.GetIdentity(candidateOwnerFile.Content.SafeFileHandle), StringComparison.Ordinal) ||
                !(CapturePartOwnerRecord.Encode(candidate) ?? []).AsSpan().SequenceEqual(candidateOwnerBytes) ||
                !string.Equals(Path.GetFileName(candidateOwner), candidate.TemporaryName + ".owner", StringComparison.Ordinal) ||
                candidate.SessionId != current.SessionId || !string.Equals(candidate.InputRevision, revision, StringComparison.Ordinal)) return Outcome.Review;
            var candidateDirectory = Path.GetDirectoryName(candidateOwner)!;
            var candidatePath = Path.Combine(candidateDirectory, candidate.DestinationName);
            if (ImportedOwnedRestage.ExistsOrThrow(Path.Combine(candidateDirectory, candidate.TemporaryName))) return Outcome.Review;
            candidateFile = ImportedWorkReceiptLease.Open(candidatePath, sessionRoot, distinguishUnsafe: true);
            if (candidateFile.Content.Length is <= 0 or > 128L * 1024 * 1024 ||
                !string.Equals(candidate.Identity, ImportedOwnedRestage.GetIdentity(candidateFile.Content.SafeFileHandle), StringComparison.Ordinal)) return Outcome.Review;
            var candidateHash = await HashAsync(candidateFile.Content, Check, token);
            var candidateOwnerHash = Hash(candidateOwnerBytes);

            CapturePartOwnerRecord.Owner? owner = null;
            byte[]? ownerBytes = null;
            if (hasOwner)
            {
                orphanOwnerFile = ImportedWorkReceiptLease.Open(orphanOwner, sessionRoot, distinguishUnsafe: true);
                ownerBytes = await ReadSmallAsync(orphanOwnerFile.Content, token);
                owner = CapturePartOwnerRecord.Read(ownerBytes);
                if (owner is null || !string.Equals(owner.ReceiptIdentity, ImportedOwnedRestage.GetIdentity(orphanOwnerFile.Content.SafeFileHandle), StringComparison.Ordinal) ||
                    !(CapturePartOwnerRecord.Encode(owner) ?? []).AsSpan().SequenceEqual(ownerBytes) ||
                    !string.Equals(Path.GetFileName(orphanOwner), owner.TemporaryName + ".owner", StringComparison.Ordinal) ||
                    owner.SessionId != current.SessionId || owner.Generation != candidate.Generation || owner.Index != candidate.Index ||
                    !string.Equals(owner.InputRevision, revision, StringComparison.Ordinal) ||
                    string.Equals(owner.Identity, candidate.Identity, StringComparison.Ordinal)) return Outcome.Review;
            }
            if (hasOrphan)
            {
                orphanFile = ImportedWorkReceiptLease.Open(orphanPath, sessionRoot, distinguishUnsafe: true);
                if (owner is null || !string.Equals(owner.Identity, ImportedOwnedRestage.GetIdentity(orphanFile.Content.SafeFileHandle), StringComparison.Ordinal) ||
                    orphanFile.Content.Length > candidateFile.Content.Length ||
                    !await CapturePartPrefixProof.MatchesAsync(candidateFile.Content, orphanFile.Content, Check, token)) return Outcome.Review;
            }

            CapturePartReclaimRecord.Intent? intent;
            FileStream journalStream;
            if (hasJournal)
            {
                existingJournal = ImportedWorkReceiptLease.Open(journalPath, sessionRoot, distinguishUnsafe: true);
                journalStream = existingJournal.Content;
                var journalBytes = await ReadSmallAsync(journalStream, token);
                intent = CapturePartReclaimRecord.Read(journalBytes);
                if (intent is null || !(CapturePartReclaimRecord.Encode(intent) ?? []).AsSpan().SequenceEqual(journalBytes)) return Outcome.Review;
            }
            else
            {
                if (owner is null || ownerBytes is null || orphanFile is null) return Outcome.Review;
                var temporaryJournal = journalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                newJournal = ImportedOwnedRestage.CreatePinnedTemporary(temporaryJournal);
                var identity = ImportedOwnedRestage.GetIdentity(newJournal.SafeFileHandle);
                intent = new(1, owner.Generation, owner.SessionId, owner.Index, revision, Path.GetFileName(orphanOwner),
                    owner.ReceiptIdentity, Hash(ownerBytes), owner.Identity, candidateOwner, candidate.ReceiptIdentity,
                    candidateOwnerHash, candidate.Identity, candidateHash, orphanFile.Content.Length, identity);
                var bytes = CapturePartReclaimRecord.Encode(intent);
                if (bytes is null) return Outcome.Review;
                await newJournal.WriteAsync(bytes, token);
                newJournal.Flush(true);
                checkpoint?.Invoke("journal-written");
                Check();
                ImportedOwnedRestage.RenameHandle(newJournal.SafeFileHandle, journalPath);
                newJournalCommitted = true;
                checkpoint?.Invoke("journal-committed");
                journalStream = newJournal;
            }

            if (intent is null || intent.Generation != candidate.Generation || intent.SessionId != current.SessionId || intent.Index != candidate.Index ||
                !string.Equals(intent.InputRevision, revision, StringComparison.Ordinal) ||
                !string.Equals(intent.OrphanOwnerName, Path.GetFileName(orphanOwner), StringComparison.Ordinal) ||
                !string.Equals(intent.CandidateOwnerPath, candidateOwner, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(intent.CandidateOwnerIdentity, candidate.ReceiptIdentity, StringComparison.Ordinal) ||
                !string.Equals(intent.CandidateOwnerHash, candidateOwnerHash, StringComparison.Ordinal) ||
                !string.Equals(intent.CandidateIdentity, candidate.Identity, StringComparison.Ordinal) ||
                !string.Equals(intent.CandidateHash, candidateHash, StringComparison.Ordinal) ||
                !string.Equals(intent.JournalIdentity, ImportedOwnedRestage.GetIdentity(journalStream.SafeFileHandle), StringComparison.Ordinal) ||
                owner is not null && (!string.Equals(intent.OrphanOwnerIdentity, owner.ReceiptIdentity, StringComparison.Ordinal) ||
                    !string.Equals(intent.OrphanOwnerHash, Hash(ownerBytes!), StringComparison.Ordinal) ||
                    !string.Equals(intent.OrphanIdentity, owner.Identity, StringComparison.Ordinal)) ||
                orphanFile is not null && orphanFile.Content.Length != intent.OrphanLength) return Outcome.Review;
            Check();
            if (!inputLease.IsCurrent() || !string.Equals(inputLease.ComputeRevision(current), revision, StringComparison.Ordinal)) return Outcome.Deferred;
            if (orphanFile is not null)
            {
                checkpoint?.Invoke("before-orphan-retire");
                Check();
                if (!inputLease.IsCurrent() || !string.Equals(inputLease.ComputeRevision(current), revision, StringComparison.Ordinal) ||
                    !string.Equals(ImportedOwnedRestage.GetIdentity(orphanFile.Content.SafeFileHandle), intent.OrphanIdentity, StringComparison.Ordinal) ||
                    !string.Equals(ImportedOwnedRestage.GetIdentity(candidateFile.Content.SafeFileHandle), intent.CandidateIdentity, StringComparison.Ordinal))
                    return Outcome.Deferred;
                orphanFile.Retire();
                await orphanFile.DisposeAsync();
                orphanFile = null;
                checkpoint?.Invoke("orphan-retired");
            }
            if (orphanOwnerFile is not null)
            {
                Check();
                if (!string.Equals(ImportedOwnedRestage.GetIdentity(orphanOwnerFile.Content.SafeFileHandle), intent.OrphanOwnerIdentity, StringComparison.Ordinal))
                    return Outcome.Review;
                orphanOwnerFile.Retire();
                await orphanOwnerFile.DisposeAsync();
                orphanOwnerFile = null;
                checkpoint?.Invoke("owner-retired");
            }
            Check();
            if (!string.Equals(ImportedOwnedRestage.GetIdentity(journalStream.SafeFileHandle), intent.JournalIdentity, StringComparison.Ordinal))
                return Outcome.Review;
            ImportedOwnedRestage.DeleteHandle(journalStream.SafeFileHandle);
            checkpoint?.Invoke("journal-retired");
            return Outcome.Reclaimed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Outcome.Deferred; }
        catch (UnsafeImportedWorkReceiptException) { return Outcome.Review; }
        catch (InvalidDataException) { return Outcome.Review; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or NotSupportedException or System.Text.Json.JsonException or System.Security.SecurityException)
        { return Outcome.Deferred; }
        finally
        {
            if (newJournal is not null && !newJournalCommitted)
                try { ImportedOwnedRestage.DeleteHandle(newJournal.SafeFileHandle); } catch (IOException) { }
            if (orphanFile is not null) await orphanFile.DisposeAsync();
            if (candidateFile is not null) await candidateFile.DisposeAsync();
            if (orphanOwnerFile is not null) await orphanOwnerFile.DisposeAsync();
            if (candidateOwnerFile is not null) await candidateOwnerFile.DisposeAsync();
            if (existingJournal is not null) await existingJournal.DisposeAsync();
            if (newJournal is not null) await newJournal.DisposeAsync();
            if (manifestFile is not null) await manifestFile.DisposeAsync();
        }
    }

    private static async Task<byte[]> ReadSmallAsync(Stream stream, CancellationToken token)
    {
        if (stream.Length is <= 0 or > 8192) throw new InvalidDataException("Capture receipt is invalid.");
        stream.Position = 0;
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static async Task<string> HashAsync(Stream stream, Action check, CancellationToken token)
    {
        stream.Position = 0;
        return await IdleRetentionHash.ComputeAsync(stream, check, token);
    }
}
