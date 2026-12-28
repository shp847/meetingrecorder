using MeetingRecorder.Core.Services;
using NAudio.Wave;
using System.Buffers.Binary;

namespace MeetingRecorder.Core.Tests;

public sealed class CapturePartPrefixProofTests
{
    [Fact]
    public async Task AcceptsOnlyMatchingGeneratedPrefixes()
    {
        var (candidate, initialHeader) = Wave();
        var initialPartial = initialHeader.Concat(candidate.Skip(initialHeader.Length).Take(1000)).ToArray();
        var finalizedPartial = initialPartial.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(finalizedPartial.AsSpan(4, 4), (uint)(finalizedPartial.Length - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(finalizedPartial.AsSpan(initialHeader.Length - 4, 4), (uint)(finalizedPartial.Length - initialHeader.Length));
        Assert.True(await Check(candidate, candidate));
        Assert.True(await Check(candidate, initialPartial));
        Assert.True(await Check(candidate, finalizedPartial));
        Assert.True(await Check(candidate, []));
        Assert.True(await Check(candidate, initialHeader[..12]));
        var changed = initialPartial.ToArray();
        changed[^1] ^= 1;
        Assert.False(await Check(candidate, changed));
        var wrongHeader = initialPartial.ToArray();
        wrongHeader[20] ^= 1;
        Assert.False(await Check(candidate, wrongHeader));
        Assert.False(await Check(candidate, candidate.Concat(new byte[] { 0 }).ToArray()));
    }

    [Fact]
    public async Task RejectsInvalidCandidateAndHonorsCancellation()
    {
        var (candidate, _) = Wave();
        var invalid = candidate.ToArray();
        invalid[0] ^= 1;
        Assert.False(await Check(invalid, []));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CapturePartPrefixProof.MatchesAsync(
            new MemoryStream(candidate), new MemoryStream(candidate), () => { }, cancelled.Token));
    }

    [Fact]
    public async Task ChecksEveryBlockAndCanPauseMidComparison()
    {
        var (candidate, header) = Wave(512 * 1024);
        var orphan = header.Concat(candidate.Skip(header.Length).Take(300 * 1024)).ToArray();
        Assert.True(await Check(candidate, orphan));
        var changed = orphan.ToArray();
        changed[header.Length + 260 * 1024] ^= 1;
        Assert.False(await Check(candidate, changed));
        var calls = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() => CapturePartPrefixProof.MatchesAsync(
            new MemoryStream(candidate), new MemoryStream(orphan), () =>
            {
                if (++calls == 3) throw new OperationCanceledException();
            }, CancellationToken.None));
    }

    private static Task<bool> Check(byte[] candidate, byte[] orphan) => CapturePartPrefixProof.MatchesAsync(
        new MemoryStream(candidate), new MemoryStream(orphan), () => { }, CancellationToken.None);

    private static (byte[] Finished, byte[] InitialHeader) Wave(int sampleBytes = 32000)
    {
        var stream = new MemoryStream();
        var writer = new WaveFileWriter(stream, new WaveFormat(16000, 16, 1));
        var initial = stream.ToArray();
        writer.Write(new byte[sampleBytes], 0, sampleBytes);
        writer.Dispose();
        return (stream.ToArray(), initial);
    }
}
