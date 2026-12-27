using System.Text.Json;
using System.Text.Json.Serialization;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

// Restores a prior unpin intent without needing an import-retention receipt or
// even a remaining stage file. No audio data is read or deleted here.
internal static class ImportedCloudHydrationRecovery
{
    internal enum Outcome { None, Waiting, Review, Settled, UserPinned }
    private static readonly JsonSerializerOptions JobOptions = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };

    internal static Task<Outcome> RecoverGlobalAsync(SessionManifestStore store, AppConfig config, Func<bool> mayContinue,
        CancellationToken token, Func<ImportedCloudHydrationIntent.Record, CancellationToken, Task<ImportedCloudHydrationIntent.Observation>>? observe = null,
        Func<bool>? workerRunning = null, Action<string>? checkpoint = null,
        Func<ImportedCloudHydrationIntent.Record, ICloudHydrationSettlementLease?>? finalGuard = null) =>
        RecoverAsync(store, config, null, mayContinue, token, observe, workerRunning, checkpoint, finalGuard);

    // Called by the normal session rotation when a local intent exists but
    // the global gate was never committed or was retired before a crash.
    internal static Task<Outcome> RecoverOrphanAsync(SessionManifestStore store, AppConfig config, string importManifest,
        Func<bool> mayContinue, CancellationToken token,
        Func<ImportedCloudHydrationIntent.Record, CancellationToken, Task<ImportedCloudHydrationIntent.Observation>>? observe = null,
        Func<bool>? workerRunning = null, Action<string>? checkpoint = null,
        Func<ImportedCloudHydrationIntent.Record, ICloudHydrationSettlementLease?>? finalGuard = null) =>
        RecoverAsync(store, config, importManifest, mayContinue, token, observe, workerRunning, checkpoint, finalGuard);

    private static async Task<Outcome> RecoverAsync(SessionManifestStore store, AppConfig config, string? orphanManifest,
        Func<bool> mayContinue, CancellationToken token,
        Func<ImportedCloudHydrationIntent.Record, CancellationToken, Task<ImportedCloudHydrationIntent.Observation>>? observe,
        Func<bool>? workerRunning, Action<string>? checkpoint,
        Func<ImportedCloudHydrationIntent.Record, ICloudHydrationSettlementLease?>? finalGuard)
    {
        token.ThrowIfCancellationRequested();
        ImportedCloudHydrationGate.Lease? gate = null;
        ImportedCloudHydrationIntent.Lease? intent = null;
        ImportedWorkReceiptLease? reference = null;
        try
        {
            var running = workerRunning ?? PublishedPartialRecoveryMaintenance.HasWorkerProcess;
            if (!mayContinue() || running() || !Path.IsPathFullyQualified(config.WorkDir)) return Outcome.Waiting;
            using var budget = MeetingWorkerLifetimeGuard.TryAcquireBudget(config.WorkDir);
            if (budget is null) return Outcome.Waiting;
            var active = await ImportedCloudHydrationGate.OpenAsync(config, token);
            if (active.Status == ImportedCloudHydrationGate.State.Review) return Outcome.Review;
            if (active.Status is not (ImportedCloudHydrationGate.State.Missing or ImportedCloudHydrationGate.State.Existing)) return Outcome.Waiting;
            gate = active.Held;
            var importPath = gate?.Record.ImportManifest ?? orphanManifest;
            if (string.IsNullOrWhiteSpace(importPath)) return Outcome.None;
            if (orphanManifest is not null && !string.Equals(Path.GetFullPath(importPath), Path.GetFullPath(orphanManifest), StringComparison.OrdinalIgnoreCase))
                return Outcome.Waiting;
            if (!Path.IsPathFullyQualified(importPath) || !MeetingRecoverySourceInspector.InputsWithinRoots([importPath], [config.WorkDir])) return Outcome.Review;
            var importRoot = Path.GetDirectoryName(Path.GetFullPath(importPath))!;
            var local = await ImportedCloudHydrationIntent.OpenAsync(importRoot, config, token);
            if (local.State == ImportedCloudHydrationIntent.OpenState.Missing) return gate is null ? Outcome.None : Outcome.Review;
            if (local.State == ImportedCloudHydrationIntent.OpenState.Review) return Outcome.Review;
            if (local.State != ImportedCloudHydrationIntent.OpenState.Ready || local.Held is null) return Outcome.Waiting;
            intent = local.Held;
            var record = intent.Record;
            if (gate is not null && gate.Record != record) return Outcome.Review;
            using var importWorker = MeetingWorkerLifetimeGuard.TryAcquire(record.ImportManifest);
            if (importWorker is null) return Outcome.Waiting;
            using var sourceWorker = MeetingWorkerLifetimeGuard.TryAcquire(record.SourceManifest);
            if (sourceWorker is null) return Outcome.Waiting;
            using var importParents = CloudProtectedDirectoryChain.Open(config.WorkDir, Path.Combine(importRoot, "processing"));
            var sourceRoot = Path.GetDirectoryName(record.SourceManifest)!;
            using var sourceParents = CloudProtectedDirectoryChain.Open(config.WorkDir, sourceRoot);
            await using var importMutation = MeetingArtifactMutationLock.TryAcquire(record.ImportManifest);
            if (importMutation is null) return Outcome.Waiting;
            await using var sourceMutation = MeetingArtifactMutationLock.TryAcquire(record.SourceManifest);
            if (sourceMutation is null) return Outcome.Waiting;
            if (!CloudFileStorageOptimizer.IsLocalContentReadable(record.ImportManifest) ||
                !CloudFileStorageOptimizer.IsLocalContentReadable(record.SourceManifest)) return Outcome.Waiting;
            await using var importFile = ImportedWorkReceiptLease.Open(record.ImportManifest, importRoot, distinguishUnsafe: true);
            await using var sourceFile = ImportedWorkReceiptLease.Open(record.SourceManifest, sourceRoot, distinguishUnsafe: true);
            var jobPath = Path.Combine(importRoot, "import-job.json");
            if (!CloudFileStorageOptimizer.IsLocalContentReadable(jobPath)) return Outcome.Waiting;
            await using var jobFile = ImportedWorkReceiptLease.Open(jobPath, importRoot, distinguishUnsafe: true);
            var import = await store.LoadAsync(record.ImportManifest, token);
            var source = await store.LoadAsync(record.SourceManifest, token);
            var job = await ReadJobAsync(jobFile.Content, token);
            if (!Matches(record, import, source, job, importRoot)) return Outcome.Review;

            bool Held() => ImportedOwnedRestage.ExistsOrThrow(Path.Combine(importRoot, "keep-audio")) ||
                ImportedOwnedRestage.ExistsOrThrow(Path.Combine(sourceRoot, "keep-audio")) ||
                import.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true || source.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true;
            void Check()
            {
                token.ThrowIfCancellationRequested();
                if (!mayContinue() || running() || Held() || PublishedPartialRecoveryMaintenance.HasPendingMutation(record.ImportManifest) ||
                    PublishedPartialRecoveryMaintenance.HasPendingMutation(record.SourceManifest) || ProtectedPublicationTransaction.Exists(record.ImportManifest) ||
                    ProtectedPublicationTransaction.Exists(record.SourceManifest)) throw new IOException("Cloud hydration recovery is paused or held.");
            }
            Check();
            reference = await ImportedWorkSourceReference.EnsureCloudIntentAsync(intent, config, token, Check);
            if (reference is null) return Outcome.Waiting;
            if (gate is null)
            {
                var started = await ImportedCloudHydrationGate.BeginAsync(config, intent, reference, Check, token);
                if (started.Status == ImportedCloudHydrationGate.State.Review) return Outcome.Review;
                if (started.Status is not (ImportedCloudHydrationGate.State.Created or ImportedCloudHydrationGate.State.Existing) || started.Held is null)
                    return Outcome.Waiting;
                gate = started.Held;
            }
            if (!ImportedCloudHydrationIntent.Reconcile(importRoot, config, intent, Check) ||
                !ImportedCloudHydrationGate.Reconcile(config, gate, Check)) return Outcome.Review;
            Task<bool> Revalidate(ImportedCloudHydrationIntent.Record current, CancellationToken cancellation)
            {
                cancellation.ThrowIfCancellationRequested(); Check();
                return Task.FromResult(current == record && Matches(current, import, source, job, importRoot));
            }
            var state = await ImportedCloudHydrationIntent.SettleAsync(intent, gate, reference, Held, Revalidate,
                observe ?? ((current, cancellation) => ImportedCloudHydrationIntent.RestoreAndObserveOneDriveAsync(current, Held, cancellation)), token);
            if (state == ImportedCloudHydrationIntent.SettleState.Waiting) return Outcome.Waiting;
            Check();
            if (!await Revalidate(record, token) || !gate.IsHeld || !intent.IsHeld ||
                !await ImportedWorkSourceReference.MatchesCloudIntentAsync(reference, intent, token)) return Outcome.Waiting;
            Check();
            using var finalSource = (finalGuard ?? (current => CloudHydrationSettlementLease.Open(current)))(record);
            if (finalSource is null) return Outcome.Waiting;
            var finalState = ImportedCloudHydrationIntent.Assess(record, finalSource.Observe());
            if (finalState == ImportedCloudHydrationIntent.SettleState.Waiting) return Outcome.Waiting;
            Check();
            if (ImportedCloudHydrationIntent.Assess(record, finalSource.Observe()) != finalState) return Outcome.Waiting;
            gate.Retire();
            checkpoint?.Invoke("gate-retired");
            intent.Retire();
            return finalState == ImportedCloudHydrationIntent.SettleState.UserPinned ? Outcome.UserPinned : Outcome.Settled;
        }
        catch (OperationCanceledException) { throw; }
        catch (UnsafeImportedWorkReceiptException) { return Outcome.Review; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException or NotSupportedException or System.Security.SecurityException)
        { return Outcome.Waiting; }
        finally
        {
            if (reference is not null) await reference.DisposeAsync();
            if (intent is not null) await intent.DisposeAsync();
            if (gate is not null) await gate.DisposeAsync();
        }
    }

    internal static bool Matches(ImportedCloudHydrationIntent.Record record, MeetingSessionManifest import,
        MeetingSessionManifest source, ExternalAudioImportJob? job, string importRoot)
    {
        try
        {
            if (import.TranscriptionStatus is null || import.DiarizationStatus is null || import.SummarizationStatus is null || import.PublishStatus is null ||
                !ImportedWorkRetentionCleanup.IsCandidate(import) || source.State != SessionState.Published ||
                source.ImportedWorkResume is not null || source.ProcessingOverrides?.ProtectExistingPublishedArtifacts == true ||
                import.SessionId != record.ImportSessionId || source.SessionId != record.SourceSessionId || job is null || job.Source is null || job.IsReadOnly ||
                job.JobId != record.JobId || job.SessionId != record.ImportSessionId || !job.Source.SourceRetained ||
                !ExternalAudioImportJobSchemaCompatibility.Resolve(job).CanRead || !ExternalAudioImportJobSchemaCompatibility.Resolve(job).CanWrite ||
                job.State != ExternalAudioImportJobState.Published && !(ImportedWorkRetentionCleanup.ReviewExpired(import) &&
                    job.State is ExternalAudioImportJobState.Queued or ExternalAudioImportJobState.Processing or ExternalAudioImportJobState.Failed) ||
                string.IsNullOrWhiteSpace(job.Source.OriginalLocator) || string.IsNullOrWhiteSpace(job.StagedWorkIdentity) ||
                !string.Equals(Path.GetFullPath(job.Source.OriginalLocator), Path.GetFullPath(record.SourcePath), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFullPath(import.ImportedSourceAudio!.OriginalPath), Path.GetFullPath(record.SourcePath), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFullPath(Path.Combine(importRoot, job.StagedWorkIdentity)), Path.Combine(importRoot, "processing", "imported-source.wav"), StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    internal static async Task<ExternalAudioImportJob?> ReadJobAsync(Stream stream, CancellationToken token)
    {
        if (stream.Length is <= 0 or > 1024 * 1024) return null;
        stream.Position = 0;
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        if (HasDuplicates(document.RootElement)) return null;
        return document.RootElement.Deserialize<ExternalAudioImportJob>(JobOptions);
    }

    private static bool HasDuplicates(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
            .Any(group => group.Count() != 1 || HasDuplicates(group.First().Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(HasDuplicates),
        _ => false,
    };
}
