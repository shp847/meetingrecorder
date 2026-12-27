using MeetingRecorder.Core.Configuration;

namespace MeetingRecorder.Core.Services;

// Comparison may proceed only while all three durable protections and the
// global hydration budget remain held. Opening this lease does not read audio.
internal sealed class ImportedCloudHydrationExecution : IAsyncDisposable
{
    private readonly MeetingWorkerLifetimeGuard.BudgetLease _budget;
    private readonly ImportedCloudHydrationGate.Lease _gate;
    private readonly ImportedCloudHydrationIntent.Lease _intent;
    private readonly ImportedWorkReceiptLease _reference;
    private bool _disposed;

    private ImportedCloudHydrationExecution(MeetingWorkerLifetimeGuard.BudgetLease budget,
        ImportedCloudHydrationGate.Lease gate, ImportedCloudHydrationIntent.Lease intent,
        ImportedWorkReceiptLease reference)
    { _budget = budget; _gate = gate; _intent = intent; _reference = reference; }

    internal ImportedCloudHydrationIntent.Record Record => _intent.Record;
    internal bool IsHeld => !_disposed && _gate.IsHeld && _intent.IsHeld && !_reference.Content.SafeFileHandle.IsClosed;

    internal static async Task<ImportedCloudHydrationExecution?> OpenAsync(AppConfig config, string importManifest, CancellationToken token)
    {
        MeetingWorkerLifetimeGuard.BudgetLease? budget = null;
        ImportedCloudHydrationGate.Lease? gate = null;
        ImportedCloudHydrationIntent.Lease? intent = null;
        ImportedWorkReceiptLease? reference = null;
        try
        {
            token.ThrowIfCancellationRequested();
            budget = MeetingWorkerLifetimeGuard.TryAcquireBudget(config.WorkDir);
            if (budget is null) return null;
            var global = await ImportedCloudHydrationGate.OpenAsync(config, token);
            gate = global.Held;
            if (global.Status != ImportedCloudHydrationGate.State.Existing || gate is null ||
                !string.Equals(Path.GetFullPath(importManifest), gate.Record.ImportManifest, StringComparison.OrdinalIgnoreCase)) return null;
            var local = await ImportedCloudHydrationIntent.OpenAsync(Path.GetDirectoryName(importManifest)!, config, token);
            intent = local.Held;
            if (local.State != ImportedCloudHydrationIntent.OpenState.Ready || intent is null || gate.Record != intent.Record) return null;
            reference = await ImportedWorkSourceReference.OpenCloudIntentAsync(intent, token);
            if (reference is null || !await ImportedWorkSourceReference.MatchesCloudIntentAsync(reference, intent, token)) return null;
            var result = new ImportedCloudHydrationExecution(budget, gate, intent, reference);
            budget = null; gate = null; intent = null; reference = null;
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        { return null; }
        finally
        {
            if (reference is not null) await reference.DisposeAsync();
            if (intent is not null) await intent.DisposeAsync();
            if (gate is not null) await gate.DisposeAsync();
            budget?.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await _reference.DisposeAsync(); }
        finally
        {
            try { await _intent.DisposeAsync(); }
            finally { try { await _gate.DisposeAsync(); } finally { _budget.Dispose(); } }
        }
    }
}
