using System.Security.Cryptography;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class ImportedWorkRetentionProofTests
{
    [Fact]
    public async Task EqualLengthIsInsufficientButEqualBytesProduceTheRecordedHash()
    {
        var bytes = RandomNumberGenerator.GetBytes(300_000);
        var changed = bytes.ToArray();
        changed[^1] ^= 1;
        await using var stage = new MemoryStream(bytes);
        await using var source = new MemoryStream(changed);
        Assert.Null(await ImportedWorkRetentionProof.CompareAsync(stage, source, bytes.Length, () => { }, default));
        await using var matching = new MemoryStream(bytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)),
            await ImportedWorkRetentionProof.CompareAsync(stage, matching, bytes.Length, () => { }, default));
    }

    [Fact]
    public async Task ChangedAdmissionInterruptsLongComparison()
    {
        var bytes = RandomNumberGenerator.GetBytes(300_000);
        await using var stage = new MemoryStream(bytes);
        await using var source = new MemoryStream(bytes);
        var checks = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() => ImportedWorkRetentionProof.CompareAsync(
            stage, source, bytes.Length, () => { if (++checks == 2) throw new OperationCanceledException(); }, default));
        Assert.True(stage.Position < stage.Length);
    }

    [Fact]
    public async Task RejectsZeroOversizeAndLengthMismatch()
    {
        await using var stage = new MemoryStream(new byte[4]);
        await using var source = new MemoryStream(new byte[4]);
        Assert.Null(await ImportedWorkRetentionProof.CompareAsync(stage, source, 0, () => { }, default));
        Assert.Null(await ImportedWorkRetentionProof.CompareAsync(stage, source, 3, () => { }, default));
        Assert.Null(await ImportedWorkRetentionProof.CompareAsync(stage, source,
            ImportedWorkRetentionReceipt.MaximumAudioBytes + 1, () => { }, default));
    }
}
