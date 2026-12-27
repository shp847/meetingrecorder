using System.Buffers.Binary;
using System.Security.Cryptography;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class ImportedWorkDeltaCodecTests
{
    [Theory]
    [InlineData(45)]
    [InlineData(131072)]
    [InlineData(131073)]
    [InlineData(1048581)]
    public async Task LosslessDeltaRestoresExactBytesAcrossChunkBoundaries(int length)
    {
        var source = RandomNumberGenerator.GetBytes(length);
        var original = source.ToArray();
        for (var i = 0; i < original.Length; i += 2) original[i] ^= 1;
        await using var old = new MemoryStream(original);
        await using var retained = new MemoryStream(source);
        await using var encoded = new MemoryStream();
        var proof = await ImportedWorkDeltaCodec.CreateAsync(old, retained, encoded, length,
            ImportedWorkRetentionReceipt.MaximumAudioBytes, () => { }, default);
        await using var restored = new MemoryStream();
        Assert.True(await ImportedWorkDeltaCodec.VerifyAsync(retained, encoded, restored, proof, () => { }, default));
        Assert.Equal(original, restored.ToArray());
        if (length > 100_000) Assert.True(proof.DeltaBytes < length / 4);
    }

    [Fact]
    public async Task ChangedSourceAndCorruptOrTrailingDeltaAreRejected()
    {
        var source = RandomNumberGenerator.GetBytes(300_000);
        var original = source.ToArray();
        for (var i = 0; i < original.Length; i += 2) original[i] ^= 1;
        await using var old = new MemoryStream(original);
        await using var retained = new MemoryStream(source);
        await using var encoded = new MemoryStream();
        var proof = await ImportedWorkDeltaCodec.CreateAsync(old, retained, encoded, original.Length,
            ImportedWorkRetentionReceipt.MaximumAudioBytes, () => { }, default);
        var changed = source.ToArray(); changed[^1] ^= 1;
        await using var wrongSource = new MemoryStream(changed);
        Assert.False(await ImportedWorkDeltaCodec.VerifyAsync(wrongSource, encoded, null, proof, () => { }, default));
        var malformed = encoded.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(malformed.AsSpan(16, 4), int.MaxValue);
        await using var malformedStream = new MemoryStream(malformed);
        var malformedProof = proof with { DeltaSha256 = Convert.ToHexString(SHA256.HashData(malformed)) };
        Assert.False(await ImportedWorkDeltaCodec.VerifyAsync(retained, malformedStream, null, malformedProof, () => { }, default));
        var trailing = encoded.ToArray().Concat(new byte[] { 42 }).ToArray();
        await using var trailingStream = new MemoryStream(trailing);
        var trailingProof = proof with { DeltaBytes = trailing.Length, DeltaSha256 = Convert.ToHexString(SHA256.HashData(trailing)) };
        Assert.False(await ImportedWorkDeltaCodec.VerifyAsync(retained, trailingStream, null, trailingProof, () => { }, default));
        await using var truncated = new MemoryStream(encoded.ToArray()[..^1]);
        Assert.False(await ImportedWorkDeltaCodec.VerifyAsync(retained, truncated, null, proof, () => { }, default));
    }

    [Fact]
    public async Task BudgetAndCancellationStopBeforeACompleteProof()
    {
        var source = RandomNumberGenerator.GetBytes(300_000);
        var original = RandomNumberGenerator.GetBytes(source.Length);
        await using var old = new MemoryStream(original);
        await using var retained = new MemoryStream(source);
        await using var encoded = new MemoryStream();
        await Assert.ThrowsAsync<IOException>(() => ImportedWorkDeltaCodec.CreateAsync(old, retained, encoded,
            original.Length, 1000, () => { }, default));
        Assert.True(encoded.Length <= 1000);
        await using var another = new MemoryStream();
        var checks = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() => ImportedWorkDeltaCodec.CreateAsync(old, retained, another,
            original.Length, ImportedWorkRetentionReceipt.MaximumAudioBytes,
            () => { if (++checks == 2) throw new OperationCanceledException(); }, default));
        Assert.True(another.Length < original.Length);
    }

    [Fact]
    public async Task ZeroAndIncompressibleFramesRoundTripAndBindAllHashes()
    {
        const int chunk = 131072;
        var source = RandomNumberGenerator.GetBytes(chunk * 2);
        var original = source.ToArray();
        RandomNumberGenerator.Fill(original.AsSpan(chunk));
        await using var old = new MemoryStream(original);
        await using var retained = new MemoryStream(source);
        await using var encoded = new MemoryStream();
        var proof = await ImportedWorkDeltaCodec.CreateAsync(old, retained, encoded, original.Length,
            ImportedWorkRetentionReceipt.MaximumAudioBytes, () => { }, default);
        var bytes = encoded.ToArray();
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16, 4)));
        Assert.Equal(-chunk, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(20, 4)));
        await using var restored = new MemoryStream();
        Assert.True(await ImportedWorkDeltaCodec.VerifyAsync(retained, encoded, restored, proof, () => { }, default));
        Assert.Equal(original, restored.ToArray());
        var otherHash = new string('0', 64);
        Assert.False(await ImportedWorkDeltaCodec.VerifyAsync(retained, encoded, null, proof with { SourceSha256 = otherHash }, () => { }, default));
        Assert.False(await ImportedWorkDeltaCodec.VerifyAsync(retained, encoded, null, proof with { OriginalSha256 = otherHash }, () => { }, default));
        Assert.False(await ImportedWorkDeltaCodec.VerifyAsync(retained, encoded, null, proof with { DeltaSha256 = otherHash }, () => { }, default));
    }

    [Fact]
    public async Task OwnedRestagePublishesOnlyACompleteVerifiedDifference()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var stage = Path.Combine(root, "imported-source.wav");
        var source = RandomNumberGenerator.GetBytes(200000);
        var original = source.ToArray();
        for (var i = 0; i < original.Length; i += 2) original[i] ^= 1;
        await using var old = new MemoryStream(original);
        await using var retained = new MemoryStream(source);
        await using var delta = new MemoryStream();
        var proof = await ImportedWorkDeltaCodec.CreateAsync(old, retained, delta, original.Length,
            ImportedWorkRetentionReceipt.MaximumAudioBytes, () => { }, default);
        var intent = Guid.NewGuid();
        var time = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var receipt = new ImportedWorkRetentionReceipt(2, intent, Guid.NewGuid(), "import", "source", "source-manifest",
            "source", stage, "12345678:0123456789ABCDEF", proof.OriginalSha256, proof.OriginalBytes, time.Ticks,
            proof.SourceSha256, proof.DeltaSha256, proof.DeltaBytes);
        try
        {
            await Assert.ThrowsAsync<ImportedRestageContentMismatchException>(() => ImportedWorkRestager.RestoreDifferenceAsync(
                receipt with { SourceSha256 = new string('0', 64) }, retained, delta, stage, () => { }, default));
            Assert.False(File.Exists(stage));
            Assert.False(ImportedOwnedRestage.Sweep(intent, root, stage).Deferred);
            await ImportedWorkRestager.RestoreDifferenceAsync(receipt, retained, delta, stage, () => { }, default);
            Assert.Equal(original, await File.ReadAllBytesAsync(stage));
            Assert.Equal(time, File.GetLastWriteTimeUtc(stage));
        }
        finally
        {
            if (File.Exists(stage)) File.Delete(stage);
            Directory.Delete(root);
        }
    }
}
