using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;
using System.Text.Json;

namespace MeetingRecorder.App.Services;

/// <summary>Keep the previous status if queue admission fails before another worker takes ownership.</summary>
internal static class MeetingReprocessingTransaction
{
    internal static async Task<bool> QueueIfUnchangedAsync(
        string manifestPath, MeetingSessionManifest observed, MeetingSessionManifest queued,
        Func<MeetingSessionManifest, CancellationToken, Task> save,
        Func<CancellationToken, Task<MeetingSessionManifest>> load,
        Func<CancellationToken, Task> enqueue, Func<bool> hasWork,
        Func<bool> reserve, Action? afterSave, CancellationToken cancellationToken, Action? onUndispatched = null,
        Func<MeetingSessionManifest, MeetingSessionManifest>? prepareForSave = null,
        Func<MeetingSessionManifest, CancellationToken, Task<MeetingSessionManifest>>? prepareQueuedAsync = null,
        Func<MeetingSessionManifest, CancellationToken, Task>? restoreAsync = null)
    {
        await using var held = await MeetingArtifactMutationLock.AcquireAsync(manifestPath, cancellationToken);
        var current = await load(cancellationToken);
        if (!string.Equals(JsonSerializer.Serialize(current), JsonSerializer.Serialize(observed), StringComparison.Ordinal) ||
            hasWork()) return false;
        var expectedRestored = prepareForSave?.Invoke(current) ?? current;
        var expectedQueued = prepareForSave?.Invoke(queued) ?? queued;
        if (!reserve()) return false;
        var enqueueStarted = false;
        try
        {
            if (prepareQueuedAsync is not null)
                expectedQueued = await prepareQueuedAsync(expectedQueued, cancellationToken);
            await QueueAsync(expectedRestored, expectedQueued, save, load,
                token => { enqueueStarted = true; return enqueue(token); }, hasWork, afterSave, cancellationToken, restoreAsync);
            return true;
        }
        catch
        {
            // Release only when no enqueue was invoked and the original
            // manifest is confirmed restored under the same meeting lock.
            if (!enqueueStarted && !hasWork())
            {
                var restored = await load(CancellationToken.None);
                var restoredJson = JsonSerializer.Serialize(restored);
                if (string.Equals(restoredJson, JsonSerializer.Serialize(expectedRestored), StringComparison.Ordinal) ||
                    string.Equals(restoredJson, JsonSerializer.Serialize(current), StringComparison.Ordinal))
                    onUndispatched?.Invoke();
            }
            throw;
        }
    }

    public static async Task QueueAsync(
        MeetingSessionManifest previous,
        MeetingSessionManifest queued,
        Func<MeetingSessionManifest, CancellationToken, Task> save,
        Func<CancellationToken, Task<MeetingSessionManifest>> load,
        Func<CancellationToken, Task> enqueue,
        Func<bool> hasWork,
        Action? afterSave,
        CancellationToken cancellationToken,
        Func<MeetingSessionManifest, CancellationToken, Task>? restoreAsync = null)
    {
        if (hasWork()) throw new InvalidOperationException("This meeting is already queued or being processed.");
        try
        {
            await save(queued, cancellationToken);
            afterSave?.Invoke();
            await enqueue(cancellationToken);
            if (!hasWork())
            {
                var current = await load(CancellationToken.None);
                if (IsOurQueuedManifest(current, queued))
                    throw new InvalidOperationException("Processing did not accept the recovery request.");
            }
        }
        catch (Exception enqueueException)
        {
            try
            {
                if (!hasWork())
                {
                    var current = await load(CancellationToken.None);
                    if (IsOurQueuedManifest(current, queued) &&
                        string.Equals(JsonSerializer.Serialize(current), JsonSerializer.Serialize(queued), StringComparison.Ordinal))
                        await (restoreAsync ?? save)(previous, CancellationToken.None);
                }
            }
            catch (Exception restoreException)
            {
                throw new IOException("Queue admission failed and the prior status could not be restored; review recovery evidence.",
                    new AggregateException(enqueueException, restoreException));
            }
            throw;
        }
    }

    private static bool IsOurQueuedManifest(MeetingSessionManifest current, MeetingSessionManifest queued) =>
        current.State == SessionState.Queued && current.SessionId == queued.SessionId &&
        current.TranscriptionStatus.UpdatedAtUtc == queued.TranscriptionStatus.UpdatedAtUtc;
}
