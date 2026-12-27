namespace MeetingRecorder.Core.Services;

/// <summary>Prepares a verified difference without deleting either input.</summary>
internal static class ImportedWorkDeltaPreparation
{
    internal sealed class Prepared(ImportedWorkDeltaLease lease, ImportedWorkDeltaCodec.Proof proof) : IAsyncDisposable
    {
        internal ImportedWorkDeltaLease Lease { get; } = lease;
        internal ImportedWorkDeltaCodec.Proof Proof { get; } = proof;
        public ValueTask DisposeAsync() => Lease.DisposeAsync();
    }

    // Caller holds the source/stage and session guards throughout preparation
    // and any subsequent receipt, reference and stage removal transaction.
    internal static async Task<Prepared> PrepareAsync(string processing, Guid intent, Stream stage, Stream source,
        Action check, CancellationToken token, Action<string>? checkpoint = null)
    {
        if (!stage.CanSeek || !stage.CanRead || !source.CanSeek || !source.CanRead ||
            stage.Length is <= 44 or > ImportedWorkRetentionReceipt.MaximumAudioBytes || source.Length != stage.Length)
            throw new IOException("Unsafe difference inputs.");
        var length = stage.Length;
        stage.Position = 0;
        var originalHash = await IdleRetentionHash.ComputeAsync(stage, check, token);
        var lease = await ImportedWorkDeltaLease.CreateAsync(processing, intent, originalHash, length, check, token, checkpoint);
        try
        {
            // Do not spend disk and CPU preserving an insignificant saving.
            var budget = length - Math.Max(1, length / 5);
            var proof = await ImportedWorkDeltaCodec.CreateAsync(stage, source, lease.Content, length, budget, check, token);
            if (!string.Equals(originalHash, proof.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Original work changed during difference creation.");
            lease.Content.Flush(true);
            checkpoint?.Invoke("delta-written");
            if (!await ImportedWorkDeltaCodec.VerifyAsync(source, lease.Content, null, proof, check, token))
                throw new IOException("Difference failed independent restoration proof.");
            check();
            lease.Commit(check);
            checkpoint?.Invoke("delta-final");
            var result = new Prepared(lease, proof);
            lease = null!;
            return result;
        }
        finally { if (lease is not null) await lease.DisposeAsync(); }
    }
}
