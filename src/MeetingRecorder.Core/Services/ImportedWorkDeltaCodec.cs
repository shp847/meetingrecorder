using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace MeetingRecorder.Core.Services;

/// <summary>Bounded lossless difference between two held, equal-length files.</summary>
internal static class ImportedWorkDeltaCodec
{
    private static readonly byte[] Magic = "MRDELTA1"u8.ToArray();
    private const int ChunkBytes = 128 * 1024;
    internal sealed record Proof(long OriginalBytes, long DeltaBytes, string SourceSha256, string OriginalSha256, string DeltaSha256);

    internal static async Task<Proof> CreateAsync(Stream original, Stream source, Stream delta, long length,
        long maximumDeltaBytes, Action check, CancellationToken token)
    {
        ValidateStreams(original, source, delta, length, maximumDeltaBytes, writing: true);
        original.Position = source.Position = delta.Position = 0;
        using var originalHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sourceHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var header = new byte[Magic.Length + sizeof(long)];
        Magic.CopyTo(header, 0);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(Magic.Length), length);
        if (header.Length > maximumDeltaBytes) throw new IOException("Lossless difference exceeds its storage budget.");
        await delta.WriteAsync(header, token);
        var left = new byte[ChunkBytes]; var right = new byte[ChunkBytes]; var difference = new byte[ChunkBytes];
        var sizeField = new byte[sizeof(int)];
        long remaining = length;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested(); check();
            var count = (int)Math.Min(ChunkBytes, remaining);
            await original.ReadExactlyAsync(left.AsMemory(0, count), token);
            await source.ReadExactlyAsync(right.AsMemory(0, count), token);
            originalHash.AppendData(left, 0, count);
            sourceHash.AppendData(right, 0, count);
            var nonzero = false;
            for (var i = 0; i < count; i++) { difference[i] = (byte)(left[i] ^ right[i]); nonzero |= difference[i] != 0; }
            if (!nonzero)
            {
                if (delta.Position > maximumDeltaBytes - sizeField.Length)
                    throw new IOException("Lossless difference exceeds its storage budget.");
                BinaryPrimitives.WriteInt32LittleEndian(sizeField, 0);
                await delta.WriteAsync(sizeField, token);
            }
            else
            {
                using var compressed = new MemoryStream(count);
                using (var deflater = new DeflateStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
                    await deflater.WriteAsync(difference.AsMemory(0, count), token);
                var useCompressed = compressed.Length < count;
                var bytes = useCompressed ? checked((int)compressed.Length) : count;
                if (delta.Position > maximumDeltaBytes - sizeField.Length - bytes)
                    throw new IOException("Lossless difference exceeds its storage budget.");
                BinaryPrimitives.WriteInt32LittleEndian(sizeField, useCompressed ? bytes : -bytes);
                await delta.WriteAsync(sizeField, token);
                await delta.WriteAsync(useCompressed ? compressed.GetBuffer().AsMemory(0, bytes) : difference.AsMemory(0, bytes), token);
            }
            remaining -= count;
        }
        await delta.FlushAsync(token);
        check();
        var deltaLength = delta.Length;
        delta.Position = 0;
        var deltaHash = await IdleRetentionHash.ComputeAsync(delta, check, token);
        return new Proof(length, deltaLength, Convert.ToHexString(sourceHash.GetHashAndReset()),
            Convert.ToHexString(originalHash.GetHashAndReset()), deltaHash);
    }

    // The caller must hold both source and delta against replacement throughout
    // verification and any subsequent use. Output, if supplied, must be owned.
    internal static async Task<bool> VerifyAsync(Stream source, Stream delta, Stream? output, Proof proof,
        Action check, CancellationToken token)
    {
        if (proof.OriginalBytes is <= 44 or > ImportedWorkRetentionReceipt.MaximumAudioBytes ||
            proof.DeltaBytes is <= 0 or > ImportedWorkRetentionReceipt.MaximumAudioBytes ||
            !IsHash(proof.SourceSha256) || !IsHash(proof.OriginalSha256) || !IsHash(proof.DeltaSha256) ||
            !source.CanRead || !source.CanSeek || !delta.CanRead || !delta.CanSeek ||
            source.Length != proof.OriginalBytes || delta.Length != proof.DeltaBytes || output is { CanWrite: false }) return false;
        try
        {
            delta.Position = 0;
            var deltaHash = await IdleRetentionHash.ComputeAsync(delta, check, token);
            if (!string.Equals(deltaHash, proof.DeltaSha256, StringComparison.OrdinalIgnoreCase)) return false;
            delta.Position = source.Position = 0;
            var header = new byte[Magic.Length + sizeof(long)];
            await delta.ReadExactlyAsync(header, token);
            if (!header.AsSpan(0, Magic.Length).SequenceEqual(Magic) ||
                BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(Magic.Length)) != proof.OriginalBytes) return false;
            using var sourceHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var originalHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var input = new byte[ChunkBytes]; var difference = new byte[ChunkBytes]; var reconstructed = new byte[ChunkBytes];
            var sizeField = new byte[sizeof(int)];
            long remaining = proof.OriginalBytes;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested(); check();
                var count = (int)Math.Min(ChunkBytes, remaining);
                await delta.ReadExactlyAsync(sizeField, token);
                var frameLength = BinaryPrimitives.ReadInt32LittleEndian(sizeField);
                if (frameLength == int.MinValue || frameLength > count + 1024 || frameLength < -count ||
                    frameLength < 0 && -frameLength != count) return false;
                Array.Clear(difference, 0, count);
                if (frameLength < 0)
                    await delta.ReadExactlyAsync(difference.AsMemory(0, count), token);
                else if (frameLength > 0)
                {
                    var frame = new byte[frameLength];
                    await delta.ReadExactlyAsync(frame, token);
                    using var payload = new MemoryStream(frame, writable: false);
                    using var inflater = new DeflateStream(payload, CompressionMode.Decompress);
                    await inflater.ReadExactlyAsync(difference.AsMemory(0, count), token);
                    if (inflater.ReadByte() != -1 || payload.Position != payload.Length) return false;
                }
                await source.ReadExactlyAsync(input.AsMemory(0, count), token);
                sourceHash.AppendData(input, 0, count);
                for (var i = 0; i < count; i++) reconstructed[i] = (byte)(input[i] ^ difference[i]);
                originalHash.AppendData(reconstructed, 0, count);
                if (output is not null) await output.WriteAsync(reconstructed.AsMemory(0, count), token);
                remaining -= count;
            }
            check();
            return delta.Position == delta.Length &&
                string.Equals(Convert.ToHexString(sourceHash.GetHashAndReset()), proof.SourceSha256, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Convert.ToHexString(originalHash.GetHashAndReset()), proof.OriginalSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or OverflowException) { return false; }
    }

    private static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    private static void ValidateStreams(Stream original, Stream source, Stream delta, long length, long maximum, bool writing)
    {
        if (length is <= 44 or > ImportedWorkRetentionReceipt.MaximumAudioBytes || maximum is <= 0 or > ImportedWorkRetentionReceipt.MaximumAudioBytes ||
            !original.CanRead || !original.CanSeek || !source.CanRead || !source.CanSeek ||
            !delta.CanSeek || !delta.CanRead || writing && !delta.CanWrite || original.Length != length || source.Length != length || delta.Length != 0)
            throw new IOException("Unsafe lossless-difference input.");
    }
}
