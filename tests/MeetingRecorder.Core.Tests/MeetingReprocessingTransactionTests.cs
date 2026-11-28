using MeetingRecorder.App.Services;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Tests;

public sealed class MeetingReprocessingTransactionTests
{
    [Fact]
    public async Task FailedAdmissionRestoresPriorFailure()
    {
        var previous = Failed();
        var queued = Queued(previous);
        var stored = previous;
        await Assert.ThrowsAsync<IOException>(() => MeetingReprocessingTransaction.QueueAsync(previous, queued,
            (manifest, _) => { stored = manifest; return Task.CompletedTask; }, _ => Task.FromResult(stored),
            _ => Task.FromException(new IOException("queue unavailable")), () => false, null, CancellationToken.None));
        Assert.Equal(SessionState.Failed, stored.State);
        Assert.Equal("prior failure", stored.ErrorSummary);
    }

    [Fact]
    public async Task CancellationBeforeAdmissionRestoresPriorFailure()
    {
        var previous = Failed();
        var queued = Queued(previous);
        var stored = previous;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MeetingReprocessingTransaction.QueueAsync(previous, queued,
            (manifest, _) => { stored = manifest; return Task.CompletedTask; }, _ => Task.FromResult(stored),
            _ => Task.FromCanceled(new CancellationToken(true)), () => false, null, CancellationToken.None));
        Assert.Equal(SessionState.Failed, stored.State);
    }

    [Fact]
    public async Task AcceptedOrAlreadyRunningWorkIsNeverRolledBack()
    {
        var previous = Failed();
        var queued = Queued(previous);
        var stored = previous;
        var admitted = false;
        await MeetingReprocessingTransaction.QueueAsync(previous, queued,
            (manifest, _) => { stored = manifest; return Task.CompletedTask; }, _ => Task.FromResult(stored),
            _ => { admitted = true; return Task.CompletedTask; }, () => admitted, null, CancellationToken.None);
        Assert.Equal(SessionState.Queued, stored.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => MeetingReprocessingTransaction.QueueAsync(previous, queued,
            (_, _) => throw new InvalidOperationException("duplicate must not save"), _ => Task.FromResult(stored),
            _ => Task.CompletedTask, () => admitted, null, CancellationToken.None));
    }

    [Fact]
    public async Task AChangedManifestIsNotOverwrittenAfterAnAdmissionError()
    {
        var previous = Failed();
        var queued = Queued(previous);
        var stored = previous;
        await Assert.ThrowsAsync<IOException>(() => MeetingReprocessingTransaction.QueueAsync(previous, queued,
            (manifest, _) => { stored = manifest; return Task.CompletedTask; }, _ => Task.FromResult(stored),
            _ => { stored = queued with { State = SessionState.Processing }; return Task.FromException(new IOException("late error")); },
            () => false, null, CancellationToken.None));
        Assert.Equal(SessionState.Processing, stored.State);
    }

    private static MeetingSessionManifest Failed() => new() { SessionId = "session", State = SessionState.Failed,
        ErrorSummary = "prior failure", TranscriptionStatus = new("transcription", StageExecutionState.Failed, DateTimeOffset.UtcNow, "prior failure") };
    private static MeetingSessionManifest Queued(MeetingSessionManifest previous) => previous with { State = SessionState.Queued,
        ErrorSummary = null, TranscriptionStatus = new("transcription", StageExecutionState.Queued, DateTimeOffset.UtcNow.AddSeconds(1), null) };
}
