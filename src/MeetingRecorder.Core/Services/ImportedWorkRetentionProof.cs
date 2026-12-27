using System.Security.Cryptography;

namespace MeetingRecorder.Core.Services;

/// <summary>Bounded, interruptible byte proof over already-held evidence handles.</summary>
internal static class ImportedWorkRetentionProof
{
    internal static async Task<string?> CompareAsync(Stream staged, Stream source, long length,
        Action check, CancellationToken token)
    {
        if (length is <= 0 or > ImportedWorkRetentionReceipt.MaximumAudioBytes ||
            !staged.CanRead || !source.CanRead || !staged.CanSeek || !source.CanSeek ||
            staged.Length != length || source.Length != length) return null;
        staged.Position = source.Position = 0;
        using var first = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var second = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var left = new byte[128 * 1024];
        var right = new byte[left.Length];
        long consumed = 0;
        var burst = 0;
        while (consumed < length)
        {
            token.ThrowIfCancellationRequested();
            check();
            var count = (int)Math.Min(left.Length, length - consumed);
            await staged.ReadExactlyAsync(left.AsMemory(0, count), token);
            await source.ReadExactlyAsync(right.AsMemory(0, count), token);
            first.AppendData(left, 0, count);
            second.AppendData(right, 0, count);
            consumed += count;
            burst += count;
            if (burst >= 8 * 1024 * 1024)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), token);
                burst = 0;
            }
        }
        token.ThrowIfCancellationRequested();
        check();
        var stageHash = first.GetHashAndReset();
        var sourceHash = second.GetHashAndReset();
        return CryptographicOperations.FixedTimeEquals(stageHash, sourceHash) ? Convert.ToHexString(stageHash) : null;
    }
}
