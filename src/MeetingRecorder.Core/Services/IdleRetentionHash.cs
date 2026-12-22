using System.Security.Cryptography;

namespace MeetingRecorder.Core.Services;

/// <summary>Hashes retained audio in interruptible, rate-limited idle slices.</summary>
internal static class IdleRetentionHash
{
    private const int BufferBytes = 256 * 1024;
    private const int BurstBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan BurstPause = TimeSpan.FromMilliseconds(100);

    internal static async Task<string> ComputeAsync(Stream source, Action checkAdmission, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferBytes];
        var burst = 0;
        while (true)
        {
            checkAdmission();
            var read = await source.ReadAsync(buffer.AsMemory(), token);
            if (read == 0) break;
            hash.AppendData(buffer, 0, read);
            burst += read;
            if (burst >= BurstBytes)
            {
                await Task.Delay(BurstPause, token);
                burst = 0;
            }
        }
        checkAdmission();
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
