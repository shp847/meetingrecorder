using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.App.Services;

/// <summary>Keep the previous status if queue admission fails before another worker takes ownership.</summary>
internal static class MeetingReprocessingTransaction
{
    public static async Task QueueAsync(
        MeetingSessionManifest previous,
        MeetingSessionManifest queued,
        Func<MeetingSessionManifest, CancellationToken, Task> save,
        Func<CancellationToken, Task<MeetingSessionManifest>> load,
        Func<CancellationToken, Task> enqueue,
        Func<bool> hasWork,
        Action? afterSave,
        CancellationToken cancellationToken)
    {
        if (hasWork()) throw new InvalidOperationException("This meeting is already queued or being processed.");
        await save(queued, cancellationToken);
        try
        {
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
                    if (IsOurQueuedManifest(current, queued)) await save(previous, CancellationToken.None);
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
