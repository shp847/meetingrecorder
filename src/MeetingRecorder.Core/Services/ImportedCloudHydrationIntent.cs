using System.Security.Cryptography;
using System.Text.Json;
using MeetingRecorder.Core.Configuration;

namespace MeetingRecorder.Core.Services;

// Durable intent for an initially unpinned imported source. This file contains
// linkage and allocation metadata, not a claim about the source audio hash.
// Callers must hold both meeting worker/mutation leases and validate the job,
// holds, source identity and sync state before invoking cloud operations.
internal static class ImportedCloudHydrationIntent
{
    internal const string Name = "import-cloud-hydration.json";
    private const int MaximumBytes = 8192;
    internal const long AllocationSlack = 64L * 1024;
    internal enum OpenState { Missing, Ready, Unavailable, Review }
    internal enum BeginState { Created, Existing, Unavailable, Review }
    internal enum SettleState { Waiting, Settled, UserPinned }
    internal sealed record Record(int Version, Guid Intent, Guid JobId, string ImportSessionId, string ImportManifest,
        string SourceSessionId, string SourceManifest, string SourcePath, string SourceIdentity, long SourceLength,
        long SourceLastWriteUtcTicks, long InitialAllocatedBytes, bool InitiallyUnpinned);
    internal sealed record OpenResult(OpenState State, Lease? Held = null);
    internal sealed record Observation(bool IdentityMatches, bool Synced, bool Pinned, bool Unpinned, long AllocatedBytes);

    internal sealed class Lease(ImportedWorkReceiptLease held, Record record) : IAsyncDisposable
    {
        private int _disposed;
        internal Record Record { get; } = record;
        internal bool IsHeld
        {
            get
            {
                if (Volatile.Read(ref _disposed) != 0) return false;
                try { return !held.Content.SafeFileHandle.IsClosed; }
                catch (ObjectDisposedException) { return false; }
            }
        }
        internal void Retire()
        {
            if (!IsHeld) throw new IOException("Cloud hydration intent is no longer held.");
            held.Retire();
        }
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            await held.DisposeAsync();
        }
    }

    internal static bool Exists(string sessionRoot)
    {
        try { _ = File.GetAttributes(Path.Combine(sessionRoot, "processing", Name)); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    internal static Guid IntentFor(Guid jobId, string importSessionId, string sourcePath, string sourceIdentity) =>
        new(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { JobId = jobId, ImportSessionId = importSessionId, SourcePath = Path.GetFullPath(sourcePath).ToUpperInvariant(), SourceIdentity = sourceIdentity.ToUpperInvariant() })).AsSpan(0, 16));

    // Caller has observed an unpinned, synced source under a protected handle.
    // An existing intent must be settled before another hydration is attempted.
    internal static async Task<BeginState> BeginAsync(string sessionRoot, AppConfig config, Record record,
        Action check, CancellationToken token, Action<string>? checkpoint = null)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (!Valid(sessionRoot, config, record)) return BeginState.Review;
            var processing = Path.Combine(sessionRoot, "processing");
            if (!Directory.Exists(processing)) return BeginState.Unavailable;
            using var parents = CloudProtectedDirectoryChain.Open(sessionRoot, processing);
            check();
            var path = Path.Combine(processing, Name);
            var sweep = ImportedOwnedRestage.Sweep(record.Intent, processing, path);
            if (sweep.ReviewCount != 0) return BeginState.Review;
            if (sweep.Deferred) return BeginState.Unavailable;
            if (ImportedOwnedRestage.ExistsOrThrow(path))
            {
                var existing = await OpenAsync(sessionRoot, config, token);
                if (existing.State != OpenState.Ready) return existing.State == OpenState.Review ? BeginState.Review : BeginState.Unavailable;
                await using var held = existing.Held!;
                return SameLink(held.Record, record) ? BeginState.Existing : BeginState.Review;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record);
            if (bytes.Length is <= 0 or > MaximumBytes) return BeginState.Review;
            using var input = new MemoryStream(bytes, writable: false);
            await ImportedOwnedRestage.CopyAsync(record.Intent, input, path, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length,
                DateTime.UtcNow, check, token,
                afterCreate: () => checkpoint?.Invoke("temporary-created"),
                beforeOwnerCommit: () => checkpoint?.Invoke("before-owner"),
                beforeMove: () => checkpoint?.Invoke("before-commit"),
                afterMove: () => checkpoint?.Invoke("after-commit"));
            return BeginState.Created;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        { return BeginState.Unavailable; }
    }

    internal static async Task<OpenResult> OpenAsync(string sessionRoot, AppConfig config, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ImportedWorkReceiptLease? held = null;
        try
        {
            var path = Path.Combine(sessionRoot, "processing", Name);
            if (!ImportedOwnedRestage.ExistsOrThrow(path)) return new(OpenState.Missing);
            held = ImportedWorkReceiptLease.Open(path, sessionRoot, distinguishUnsafe: true);
            if (held.Content.Length is <= 0 or > MaximumBytes) return new(OpenState.Review);
            using var document = await JsonDocument.ParseAsync(held.Content, cancellationToken: token);
            var root = document.RootElement;
            if (!Exact(root, "Version", "Intent", "JobId", "ImportSessionId", "ImportManifest", "SourceSessionId", "SourceManifest",
                    "SourcePath", "SourceIdentity", "SourceLength", "SourceLastWriteUtcTicks", "InitialAllocatedBytes", "InitiallyUnpinned")) return new(OpenState.Review);
            var record = root.Deserialize<Record>();
            if (record is null || !Valid(sessionRoot, config, record)) return new(OpenState.Review);
            var result = new Lease(held, record);
            held = null;
            return new(OpenState.Ready, result);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is JsonException or UnsafeImportedWorkReceiptException or ArgumentException) { return new(OpenState.Review); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException) { return new(OpenState.Unavailable); }
        finally { if (held is not null) await held.DisposeAsync(); }
    }

    internal static bool Reconcile(string sessionRoot, AppConfig config, Lease intent, Action check)
    {
        try
        {
            if (!intent.IsHeld || !Valid(sessionRoot, config, intent.Record)) return false;
            var processing = Path.Combine(sessionRoot, "processing");
            using var parents = CloudProtectedDirectoryChain.Open(sessionRoot, processing);
            check();
            var result = ImportedOwnedRestage.Sweep(intent.Record.Intent, processing, Path.Combine(processing, Name));
            check();
            return intent.IsHeld && !result.Deferred && result.ReviewCount == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        { return false; }
    }

    // This decision does not change cloud state. A caller must read the current
    // state under the same verified source identity and restore unpin separately.
    internal static SettleState Assess(Record record, Observation observation)
    {
        if (!observation.IdentityMatches || !observation.Synced || observation.AllocatedBytes < 0 || observation.Pinned && observation.Unpinned)
            return SettleState.Waiting;
        if (observation.Pinned) return SettleState.UserPinned;
        if (!observation.Unpinned || record.InitialAllocatedBytes > long.MaxValue - AllocationSlack) return SettleState.Waiting;
        return observation.AllocatedBytes <= record.InitialAllocatedBytes + AllocationSlack ? SettleState.Settled : SettleState.Waiting;
    }

    // Caller holds the global hydration gate and both meeting worker/mutation
    // leases throughout. It must retire the global gate before this local
    // intent, only after this method confirms settlement.
    internal static async Task<SettleState> SettleAsync(Lease intent, ImportedCloudHydrationGate.Lease gate,
        ImportedWorkReceiptLease sourceReference, Func<bool> held,
        Func<Record, CancellationToken, Task<bool>> revalidateLink,
        Func<Record, CancellationToken, Task<Observation>> restoreAndObserve, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (!intent.IsHeld || !gate.IsHeld || gate.Record != intent.Record || held() ||
                !await ImportedWorkSourceReference.MatchesCloudIntentAsync(sourceReference, intent, token) ||
                !await revalidateLink(intent.Record, token) || held()) return SettleState.Waiting;
            var observation = await restoreAndObserve(intent.Record, token);
            token.ThrowIfCancellationRequested();
            if (!intent.IsHeld || !gate.IsHeld || gate.Record != intent.Record || held() ||
                !await ImportedWorkSourceReference.MatchesCloudIntentAsync(sourceReference, intent, token) ||
                !await revalidateLink(intent.Record, token) || held()) return SettleState.Waiting;
            return Assess(intent.Record, observation);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        { return SettleState.Waiting; }
    }

    // No audio content is read here. The source's user pin, sync, identity,
    // length and allocation are checked under a no-recall metadata handle.
    internal static async Task<Observation> RestoreAndObserveOneDriveAsync(Record record, Func<bool> held, CancellationToken token)
    {
        var unavailable = new Observation(false, false, false, false, -1);
        token.ThrowIfCancellationRequested();
        try
        {
            if (held()) return unavailable;
            var restored = await CloudHydrationIntent.RestoreOneDriveAsync(record.SourcePath, record.SourceIdentity, held, token,
                record.SourceLastWriteUtcTicks, record.SourceLength);
            if (restored == CloudHydrationIntent.RestoreDecision.Wait || held()) return unavailable;
            Observation observed;
            using (var source = CloudHydrationSettlementLease.Open(record))
            {
                if (source is null || held()) return unavailable;
                observed = source.Observe();
            }
            if (ShouldRetryExistingUnpin(record, observed) && !held())
            {
                _ = OneDriveAudioRetention.RetryExistingUnpin(record, held);
                using var refreshed = CloudHydrationSettlementLease.Open(record);
                if (refreshed is null || held()) return unavailable;
                observed = refreshed.Observe();
            }
            return held() ? unavailable : observed;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        { return unavailable; }
    }

    internal static bool ShouldRetryExistingUnpin(Record record, Observation observed) =>
        observed is { IdentityMatches: true, Synced: true, Pinned: false, Unpinned: true } &&
        observed.AllocatedBytes > record.InitialAllocatedBytes + AllocationSlack;

    internal static bool Valid(string sessionRoot, AppConfig config, Record record)
    {
        try
        {
            if (record is not { Version: 1, InitiallyUnpinned: true } || config is null || record.JobId == Guid.Empty || record.Intent == Guid.Empty ||
                !Path.IsPathFullyQualified(sessionRoot) || !Path.IsPathFullyQualified(config.WorkDir) || !Path.IsPathFullyQualified(config.AudioOutputDir) ||
                !Path.IsPathFullyQualified(record.ImportManifest) || !Path.IsPathFullyQualified(record.SourceManifest) || !Path.IsPathFullyQualified(record.SourcePath) ||
                string.IsNullOrWhiteSpace(record.ImportSessionId) || record.ImportSessionId.Length > 256 || record.ImportSessionId.Any(char.IsControl) ||
                string.IsNullOrWhiteSpace(record.SourceSessionId) || record.SourceSessionId.Length > 256 || record.SourceSessionId.Any(char.IsControl) ||
                record.ImportSessionId == record.SourceSessionId || record.SourceIdentity is not { Length: 25 } || record.SourceIdentity[8] != ':' ||
                record.SourceIdentity.Where((_, index) => index != 8).Any(character => !Uri.IsHexDigit(character)) ||
                record.SourceLength is <= 44 or > ImportedWorkRetentionReceipt.MaximumAudioBytes || record.InitialAllocatedBytes < 0 ||
                record.SourceLastWriteUtcTicks < DateTime.FromFileTimeUtc(0).Ticks || record.SourceLastWriteUtcTicks > DateTime.MaxValue.Ticks ||
                record.InitialAllocatedBytes > record.SourceLength + AllocationSlack) return false;
            var work = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.WorkDir));
            var session = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionRoot));
            var sourceManifest = Path.GetFullPath(record.SourceManifest);
            var sourceRoot = Path.GetDirectoryName(sourceManifest);
            var source = Path.GetFullPath(record.SourcePath);
            return string.Equals(Path.GetDirectoryName(session), work, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFullPath(record.ImportManifest), Path.Combine(session, "manifest.json"), StringComparison.OrdinalIgnoreCase) &&
                sourceRoot is not null && string.Equals(Path.GetDirectoryName(sourceRoot), work, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(sourceRoot, session, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileName(sourceManifest), "manifest.json", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetDirectoryName(source), Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.AudioOutputDir)), StringComparison.OrdinalIgnoreCase) &&
                Path.GetExtension(source).Equals(".wav", StringComparison.OrdinalIgnoreCase) &&
                record.Intent == IntentFor(record.JobId, record.ImportSessionId, source, record.SourceIdentity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return false; }
    }

    private static bool SameLink(Record left, Record right) => left.Version == right.Version && left.Intent == right.Intent && left.JobId == right.JobId &&
        left.ImportSessionId == right.ImportSessionId && left.SourceSessionId == right.SourceSessionId && left.InitiallyUnpinned && right.InitiallyUnpinned &&
        left.SourceLength == right.SourceLength && left.SourceLastWriteUtcTicks == right.SourceLastWriteUtcTicks &&
        string.Equals(left.SourceIdentity, right.SourceIdentity, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.ImportManifest, right.ImportManifest, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.SourceManifest, right.SourceManifest, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.SourcePath, right.SourcePath, StringComparison.OrdinalIgnoreCase);

    private static bool Exact(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var actual = value.EnumerateObject().Select(property => property.Name).ToArray();
        return actual.Length == names.Length && actual.Distinct(StringComparer.Ordinal).Count() == names.Length &&
            names.All(name => actual.Contains(name, StringComparer.Ordinal));
    }
}
