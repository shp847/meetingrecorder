using System.Security.Cryptography;
using MeetingRecorder.Core.Processing;

namespace MeetingRecorder.Core.Services;

internal sealed record TranscriptionProducerIdentity(string ProviderId, string LanguagePolicy, string ModelSha256, string WorkerSha256);

/// <summary>Holds the provider-declared model and worker files while their identity is in use.</summary>
internal sealed class TranscriptionProducerLease : IAsyncDisposable
{
    private readonly FileStream _model;
    private readonly FileStream _worker;
    private int _disposed;
    internal TranscriptionProducerIdentity Identity { get; }
    internal bool IsHeld => Volatile.Read(ref _disposed) == 0;

    private TranscriptionProducerLease(FileStream model, FileStream worker, TranscriptionProducerIdentity identity)
        => (_model, _worker, Identity) = (model, worker, identity);

    internal static async Task<TranscriptionProducerLease?> TryAcquireAsync(ITranscriptionProvider provider, CancellationToken token)
    {
        if (provider is not IProfileBoundTranscriptionProvider bound || string.IsNullOrWhiteSpace(bound.ProviderId) ||
            string.IsNullOrWhiteSpace(bound.LanguagePolicy)) return null;
        FileStream? model = null, worker = null;
        try
        {
            model = new FileStream(bound.ModelPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            worker = new FileStream(bound.WorkerAssemblyPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            var identity = new TranscriptionProducerIdentity(bound.ProviderId, bound.LanguagePolicy,
                await HashAsync(model, token), await HashAsync(worker, token));
            return new TranscriptionProducerLease(model, worker, identity);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (worker is not null) await worker.DisposeAsync();
            if (model is not null) await model.DisposeAsync();
            return null;
        }
        catch
        {
            if (worker is not null) await worker.DisposeAsync();
            if (model is not null) await model.DisposeAsync();
            throw;
        }
    }

    internal async Task<bool> IsCurrentAsync(CancellationToken token) =>
        Identity.ModelSha256 == await HashAsync(_model, token) && Identity.WorkerSha256 == await HashAsync(_worker, token);

    private static async Task<string> HashAsync(FileStream stream, CancellationToken token)
    {
        stream.Position = 0;
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await _worker.DisposeAsync(); }
        finally { await _model.DisposeAsync(); }
    }
}
