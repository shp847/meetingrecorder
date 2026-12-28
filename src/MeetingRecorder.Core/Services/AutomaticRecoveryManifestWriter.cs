using System.Text.Json;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

internal sealed class AutomaticRecoveryConflictException(Guid? attemptId) : IOException("Meeting data changed during automatic recovery; the current version was kept.")
{
    internal Guid? AttemptId { get; } = attemptId;
}

/// <summary>Revision-checked cooperative manifest writes for an automatic recovery.</summary>
internal sealed class AutomaticRecoveryManifestWriter
{
    private readonly SessionManifestStore _store;
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _expected;
    private readonly Guid? _attemptId;

    private AutomaticRecoveryManifestWriter(SessionManifestStore store, string path, MeetingSessionManifest current)
        => (_store, _path, _expected, _attemptId) = (store, path, JsonSerializer.Serialize(current), current.AutomaticModelRecoveryAttemptId);

    internal static async Task<AutomaticRecoveryManifestWriter> CreateAsync(SessionManifestStore store, string path,
        MeetingSessionManifest expected, CancellationToken token)
    {
        await using var held = await MeetingArtifactMutationLock.AcquireAsync(path, token);
        if (PublishedPartialRecoveryMaintenance.HasPendingMutation(path))
            throw new IOException("The previous meeting change needs recovery before processing can continue.");
        var current = await store.LoadAsync(path, token);
        if (!string.Equals(JsonSerializer.Serialize(current), JsonSerializer.Serialize(expected), StringComparison.Ordinal))
            throw new AutomaticRecoveryConflictException(expected.AutomaticModelRecoveryAttemptId);
        return new(store, path, current);
    }

    internal async Task SaveAsync(MeetingSessionManifest value, CancellationToken token)
    {
        await using var lease = await AcquireCommitAsync(token);
        await lease.SaveAsync(value, token);
    }

    internal async Task<CommitLease> AcquireCommitAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        FileStream? held = null;
        try
        {
            held = await MeetingArtifactMutationLock.AcquireAsync(_path, token);
            await VerifyAsync(token);
            return new(this, held);
        }
        catch
        {
            if (held is not null) await held.DisposeAsync();
            _gate.Release();
            throw;
        }
    }

    private async Task VerifyAsync(CancellationToken token)
    {
        if (PublishedPartialRecoveryMaintenance.HasPendingMutation(_path))
            throw new IOException("The previous meeting change needs recovery before processing can continue.");
        var current = await _store.LoadAsync(_path, token);
        if (!string.Equals(_expected, JsonSerializer.Serialize(current), StringComparison.Ordinal))
            throw new AutomaticRecoveryConflictException(_attemptId);
    }

    internal sealed class CommitLease(AutomaticRecoveryManifestWriter owner, FileStream held) : IAsyncDisposable
    {
        private bool _disposed;
        internal Task VerifyAsync(CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return owner.VerifyAsync(token);
        }

        internal async Task SaveAsync(MeetingSessionManifest value, CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await owner.VerifyAsync(token);
            await owner._store.SaveAsync(value, owner._path, token);
            owner._expected = JsonSerializer.Serialize(await owner._store.LoadAsync(owner._path, token));
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            try { await held.DisposeAsync(); }
            finally { owner._gate.Release(); }
        }
    }
}
