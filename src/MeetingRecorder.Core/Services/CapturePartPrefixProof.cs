using System.Buffers.Binary;
using NAudio.Wave;

namespace MeetingRecorder.Core.Services;

// Content comparison only. A caller must separately hold the original inputs,
// candidate and creation-bound orphan handles before acting on this result.
internal static class CapturePartPrefixProof
{
    private const long MaximumPartBytes = 128L * 1024 * 1024;
    private static readonly byte[] InitialHeader = CreateInitialHeader();

    internal static async Task<bool> MatchesAsync(Stream candidate, Stream orphan, Action checkAdmission,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(orphan);
        ArgumentNullException.ThrowIfNull(checkAdmission);
        token.ThrowIfCancellationRequested();
        checkAdmission();
        if (!candidate.CanRead || !candidate.CanSeek || !orphan.CanRead || !orphan.CanSeek ||
            candidate.Length <= InitialHeader.Length || candidate.Length > MaximumPartBytes ||
            orphan.Length < 0 || orphan.Length > candidate.Length) return false;
        var candidateLength = candidate.Length;
        var orphanLength = orphan.Length;
        candidate.Position = 0;
        var header = new byte[InitialHeader.Length];
        await candidate.ReadExactlyAsync(header, token);
        if (!MatchesFormat(header) || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4)) != candidateLength - 8 ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(header.Length - 4, 4)) != candidateLength - header.Length)
            return false;
        orphan.Position = 0;
        if (orphanLength == 0) return Finish();
        var orphanHeaderLength = (int)Math.Min(orphanLength, header.Length);
        var orphanHeader = new byte[orphanHeaderLength];
        await orphan.ReadExactlyAsync(orphanHeader, token);
        if (orphanHeaderLength < header.Length)
            return (orphanHeader.AsSpan().SequenceEqual(InitialHeader.AsSpan(0, orphanHeaderLength)) ||
                orphanHeader.AsSpan().SequenceEqual(header.AsSpan(0, orphanHeaderLength))) && Finish();
        if (!MatchesFormat(orphanHeader)) return false;
        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(orphanHeader.AsSpan(4, 4));
        var dataSize = BinaryPrimitives.ReadUInt32LittleEndian(orphanHeader.AsSpan(header.Length - 4, 4));
        if (!((riffSize == 0 && dataSize == 0) || (riffSize == orphanLength - 8 && dataSize == orphanLength - header.Length)))
            return false;
        var remaining = orphanLength - header.Length;
        var left = new byte[128 * 1024];
        var right = new byte[left.Length];
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            checkAdmission();
            var count = (int)Math.Min(remaining, left.Length);
            await candidate.ReadExactlyAsync(left.AsMemory(0, count), token);
            await orphan.ReadExactlyAsync(right.AsMemory(0, count), token);
            if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count))) return false;
            remaining -= count;
        }
        return Finish();

        bool Finish()
        {
            token.ThrowIfCancellationRequested();
            checkAdmission();
            return candidate.Length == candidateLength && orphan.Length == orphanLength;
        }
    }

    private static bool MatchesFormat(ReadOnlySpan<byte> header)
    {
        if (header.Length != InitialHeader.Length) return false;
        for (var index = 0; index < header.Length; index++)
        {
            if (index is >= 4 and < 8 || index >= header.Length - 4) continue;
            if (header[index] != InitialHeader[index]) return false;
        }
        return true;
    }

    private static byte[] CreateInitialHeader()
    {
        using var memory = new MemoryStream();
        using var wave = new WaveFileWriter(memory, new WaveFormat(TranscriptionAudioPreparer.WhisperSampleRate, 16, 1));
        return memory.ToArray();
    }
}
