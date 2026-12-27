using System.Security.Cryptography;
using System.Text.Json;
using MeetingRecorder.Core.Configuration;

namespace MeetingRecorder.Core.Services;

// One durable gate per work root prevents a crash from allowing another
// cloud-only source to hydrate before the first source's allocation settles.
// Callers also hold the global budget lease and both meeting locks.
internal static class ImportedCloudHydrationGate
{
    internal const string Name = ".import-cloud-active.json";
    private const int MaximumBytes = 8192;
    internal enum State { Missing, Created, Existing, Busy, Unavailable, Review }
    internal sealed record Result(State Status, Lease? Held = null);

    internal static bool Exists(string workRoot)
    {
        try { _ = File.GetAttributes(Path.Combine(workRoot, Name)); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    // Must be called under the global budget lock before creating a new
    // intent. An orphan could represent a crash after the gate was removed.
    internal static bool HasUnsettledLocalIntent(string workRoot, Action check, CancellationToken token)
    {
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(workRoot, "*", SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested(); check();
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return true;
                if (ImportedCloudHydrationIntent.Exists(directory)) return true;
            }
            return false;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return true; }
    }

    internal sealed class Lease(ImportedWorkReceiptLease held, ImportedCloudHydrationIntent.Record record) : IAsyncDisposable
    {
        private int _disposed;
        internal ImportedCloudHydrationIntent.Record Record { get; } = record;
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
            if (!IsHeld) throw new IOException("Cloud hydration gate is no longer held.");
            held.Retire();
        }
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            await held.DisposeAsync();
        }
    }

    internal static async Task<Result> BeginAsync(AppConfig config, ImportedCloudHydrationIntent.Lease intent,
        ImportedWorkReceiptLease reference, Action check, CancellationToken token, Action<string>? checkpoint = null)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var record = intent.Record;
            var root = Path.GetFullPath(config.WorkDir);
            var session = Path.GetDirectoryName(record.ImportManifest)!;
            if (!intent.IsHeld || !ImportedCloudHydrationIntent.Valid(session, config, record) ||
                !await ImportedWorkSourceReference.MatchesCloudIntentAsync(reference, intent, token)) return new(State.Review);
            using var parents = CloudProtectedDirectoryChain.Open(root, root);
            Check();
            var path = Path.Combine(root, Name);
            if (ImportedOwnedRestage.ExistsOrThrow(path)) return await ExistingAsync(config, record, token);
            var sweep = ImportedOwnedRestage.Sweep(record.Intent, root, path);
            if (sweep.ReviewCount != 0) return new(State.Review);
            if (sweep.Deferred) return new(State.Unavailable);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record);
            if (bytes.Length is <= 0 or > MaximumBytes) return new(State.Review);
            using var input = new MemoryStream(bytes, writable: false);
            await ImportedOwnedRestage.CopyAsync(record.Intent, input, path, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length,
                DateTime.UtcNow, Check, token,
                afterCreate: () => checkpoint?.Invoke("temporary-created"),
                beforeOwnerCommit: () => checkpoint?.Invoke("before-owner"),
                beforeMove: () => checkpoint?.Invoke("before-commit"),
                afterMove: () => checkpoint?.Invoke("after-commit"));
            var created = await OpenAsync(config, token);
            if (created.Status != State.Existing || created.Held is null) return created;
            if (created.Held.Record != record || !intent.IsHeld ||
                !await ImportedWorkSourceReference.MatchesCloudIntentAsync(reference, intent, token))
            { await created.Held.DisposeAsync(); return new(State.Review); }
            return new(State.Created, created.Held);

            void Check()
            {
                token.ThrowIfCancellationRequested(); check();
                if (!intent.IsHeld || reference.Content.SafeFileHandle.IsClosed) throw new IOException("Cloud protection is no longer held.");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        { return new(State.Unavailable); }
    }

    private static async Task<Result> ExistingAsync(AppConfig config, ImportedCloudHydrationIntent.Record expected, CancellationToken token)
    {
        var existing = await OpenAsync(config, token);
        if (existing.Status != State.Existing || existing.Held is null) return existing;
        if (existing.Held.Record == expected) return existing;
        await existing.Held.DisposeAsync();
        return new(State.Busy);
    }

    // Reconcile only owned publication leftovers bound to the held gate.
    // Caller holds the global budget lease while checking and retiring it.
    internal static bool Reconcile(AppConfig config, Lease gate, Action check)
    {
        try
        {
            if (!gate.IsHeld) return false;
            var root = Path.GetFullPath(config.WorkDir);
            using var parents = CloudProtectedDirectoryChain.Open(root, root);
            check();
            var result = ImportedOwnedRestage.Sweep(gate.Record.Intent, root, Path.Combine(root, Name));
            check();
            return gate.IsHeld && !result.Deferred && result.ReviewCount == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        { return false; }
    }

    // Source retention holds that meeting's mutation lock while calling this.
    // A malformed or currently locked gate is treated conservatively.
    internal static async Task<bool> BlocksSourceAsync(AppConfig config, string sourceManifest, string sourceSessionId, CancellationToken token)
    {
        var result = await OpenAsync(config, token);
        if (result.Status == State.Missing) return false;
        if (result.Status != State.Existing || result.Held is null) return true;
        await using var gate = result.Held;
        try
        {
            return string.Equals(Path.GetFullPath(gate.Record.SourceManifest), Path.GetFullPath(sourceManifest), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(gate.Record.SourceSessionId, sourceSessionId, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return true; }
    }

    internal static async Task<Result> OpenAsync(AppConfig config, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ImportedWorkReceiptLease? held = null;
        try
        {
            if (config is null || !Path.IsPathFullyQualified(config.WorkDir)) return new(State.Review);
            var root = Path.GetFullPath(config.WorkDir);
            var path = Path.Combine(root, Name);
            if (!ImportedOwnedRestage.ExistsOrThrow(path)) return new(State.Missing);
            held = ImportedWorkReceiptLease.Open(path, root, distinguishUnsafe: true);
            if (held.Content.Length is <= 0 or > MaximumBytes) return new(State.Review);
            using var document = await JsonDocument.ParseAsync(held.Content, cancellationToken: token);
            var json = document.RootElement;
            var names = new[] { "Version", "Intent", "JobId", "ImportSessionId", "ImportManifest", "SourceSessionId", "SourceManifest",
                "SourcePath", "SourceIdentity", "SourceLength", "SourceLastWriteUtcTicks", "InitialAllocatedBytes", "InitiallyUnpinned" };
            if (json.ValueKind != JsonValueKind.Object) return new(State.Review);
            var actual = json.EnumerateObject().Select(property => property.Name).ToArray();
            if (actual.Length != names.Length || actual.Distinct(StringComparer.Ordinal).Count() != names.Length ||
                !names.All(name => actual.Contains(name, StringComparer.Ordinal))) return new(State.Review);
            var record = json.Deserialize<ImportedCloudHydrationIntent.Record>();
            var session = record is null ? null : Path.GetDirectoryName(record.ImportManifest);
            if (record is null || session is null || !ImportedCloudHydrationIntent.Valid(session, config, record)) return new(State.Review);
            var result = new Lease(held, record);
            held = null;
            return new(State.Existing, result);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is JsonException or UnsafeImportedWorkReceiptException or ArgumentException) { return new(State.Review); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException) { return new(State.Unavailable); }
        finally { if (held is not null) await held.DisposeAsync(); }
    }
}
