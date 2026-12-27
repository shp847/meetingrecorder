using MeetingRecorder.Core.Services;
using System.Security.Cryptography;
using System.Text.Json;

namespace MeetingRecorder.Core.Tests;

public sealed class ImportedWorkDeltaLeaseTests
{
    [Fact]
    public async Task InterruptedPartialDifferenceNeedsIndependentEvidenceToRemove()
    {
        using var fixture = new Fixture();
        await using (var lease = await ImportedWorkDeltaLease.CreateAsync(fixture.Processing, fixture.Intent, new string('A', 64), 1024, () => { }, default))
            await lease.Content.WriteAsync(new byte[] { 1, 2, 3 });
        Assert.Equal(ImportedWorkDeltaLease.RecoveryResult.Deferred,
            await fixture.Recover(ImportedWorkDeltaLease.RecoveryDecision.Wait));
        Assert.True(File.Exists(fixture.Temp));
        Assert.Equal(ImportedWorkDeltaLease.RecoveryResult.Recovered,
            await fixture.Recover(ImportedWorkDeltaLease.RecoveryDecision.RemoveRedundant));
        Assert.False(File.Exists(fixture.Temp));
        Assert.False(File.Exists(fixture.Owner));
    }

    [Fact]
    public async Task CommittedDifferenceCanBeRetainedAfterReceiptVerification()
    {
        using var fixture = new Fixture();
        await using (var lease = await ImportedWorkDeltaLease.CreateAsync(fixture.Processing, fixture.Intent, new string('A', 64), 1024, () => { }, default))
        {
            await lease.Content.WriteAsync(new byte[] { 1, 2, 3 });
            lease.Commit(() => { });
        }
        Assert.Equal(ImportedWorkDeltaLease.RecoveryResult.Recovered,
            await fixture.Recover(ImportedWorkDeltaLease.RecoveryDecision.RetainCommitted));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(fixture.Final));
        Assert.False(File.Exists(fixture.Owner));
    }

    [Fact]
    public async Task ReplacementFileIsNeverRetired()
    {
        using var fixture = new Fixture();
        await using (var lease = await ImportedWorkDeltaLease.CreateAsync(fixture.Processing, fixture.Intent, new string('A', 64), 1024, () => { }, default))
            await lease.Content.WriteAsync(new byte[] { 1, 2, 3 });
        File.Move(fixture.Temp, fixture.Displaced);
        await File.WriteAllTextAsync(fixture.Temp, "keep");
        Assert.Equal(ImportedWorkDeltaLease.RecoveryResult.Review,
            await fixture.Recover(ImportedWorkDeltaLease.RecoveryDecision.RemoveRedundant));
        Assert.Equal("keep", await File.ReadAllTextAsync(fixture.Temp));
        Assert.True(File.Exists(fixture.Owner));
    }

    [Fact]
    public async Task MissingTemporaryStillRequiresIndependentEvidenceToRetireOwner()
    {
        using var fixture = new Fixture();
        await using (await ImportedWorkDeltaLease.CreateAsync(fixture.Processing, fixture.Intent, new string('A', 64), 1024, () => { }, default)) { }
        File.Delete(fixture.Temp);
        Assert.Equal(ImportedWorkDeltaLease.RecoveryResult.Deferred,
            await fixture.Recover(ImportedWorkDeltaLease.RecoveryDecision.Wait));
        Assert.True(File.Exists(fixture.Owner));
        Assert.Equal(ImportedWorkDeltaLease.RecoveryResult.Recovered,
            await fixture.Recover(ImportedWorkDeltaLease.RecoveryDecision.RemoveRedundant));
        Assert.False(File.Exists(fixture.Owner));
    }

    [Fact]
    public async Task ACompetingFinalFileIsNeverOverwritten()
    {
        using var fixture = new Fixture();
        await using (var lease = await ImportedWorkDeltaLease.CreateAsync(fixture.Processing, fixture.Intent, new string('A', 64), 1024, () => { }, default))
        {
            await lease.Content.WriteAsync(new byte[] { 1, 2, 3 });
            await File.WriteAllTextAsync(fixture.Final, "keep");
            Assert.Throws<IOException>(() => lease.Commit(() => { }));
        }
        Assert.Equal(ImportedWorkDeltaLease.RecoveryResult.Review,
            await fixture.Recover(ImportedWorkDeltaLease.RecoveryDecision.RemoveRedundant));
        Assert.Equal("keep", await File.ReadAllTextAsync(fixture.Final));
        Assert.True(File.Exists(fixture.Temp));
    }

    [Fact]
    public async Task RecoveryDiscardsOnlyAnOrphanWhoseOriginalStageStillMatches()
    {
        using var fixture = new Fixture();
        var original = RandomNumberGenerator.GetBytes(1024);
        var hash = Convert.ToHexString(SHA256.HashData(original));
        await using (var lease = await ImportedWorkDeltaLease.CreateAsync(fixture.Processing, fixture.Intent, hash, original.Length, () => { }, default))
            await lease.Content.WriteAsync(new byte[] { 1, 2, 3 });
        await using var staged = new MemoryStream(original);
        await using var source = new MemoryStream(original);
        Assert.Equal(0, await ImportedWorkDeltaRecovery.SweepAsync(fixture.Root, staged, source, null, false, () => { }, default));
        original[0] ^= 1;
        Assert.Equal(0, await ImportedWorkDeltaRecovery.SweepAsync(fixture.Root, staged, source, null, true, () => { }, default));
        Assert.True(File.Exists(fixture.Temp));
        original[0] ^= 1;
        Assert.Equal(1, await ImportedWorkDeltaRecovery.SweepAsync(fixture.Root, staged, source, null, true, () => { }, default));
        Assert.False(File.Exists(fixture.Temp));
    }

    [Fact]
    public async Task RecoveryKeepsCommittedDifferenceOnlyWhenItsProofMatches()
    {
        using var fixture = new Fixture();
        var sourceBytes = RandomNumberGenerator.GetBytes(4096);
        var original = sourceBytes.ToArray();
        for (var i = 0; i < original.Length; i += 2) original[i] ^= 1;
        var hash = Convert.ToHexString(SHA256.HashData(original));
        await using var staged = new MemoryStream(original);
        await using var source = new MemoryStream(sourceBytes);
        ImportedWorkDeltaCodec.Proof proof;
        await using (var lease = await ImportedWorkDeltaLease.CreateAsync(fixture.Processing, fixture.Intent, hash, original.Length, () => { }, default))
        {
            proof = await ImportedWorkDeltaCodec.CreateAsync(staged, source, lease.Content, original.Length, original.Length - 1, () => { }, default);
            lease.Commit(() => { });
        }
        var receipt = new ImportedWorkRetentionReceipt(2, fixture.Intent, Guid.NewGuid(), "import", "source", "manifest",
            "source", "stage", "12345678:0123456789ABCDEF", hash, original.Length, DateTime.UtcNow.Ticks,
            proof.SourceSha256, proof.DeltaSha256, proof.DeltaBytes);
        Assert.Equal(0, await ImportedWorkDeltaRecovery.SweepAsync(fixture.Root, staged, source,
            receipt with { DeltaSha256 = new string('0', 64) }, false, () => { }, default));
        Assert.True(File.Exists(fixture.Owner));
        Assert.Equal(1, await ImportedWorkDeltaRecovery.SweepAsync(fixture.Root, staged, source, receipt, false, () => { }, default));
        Assert.False(File.Exists(fixture.Owner));
        Assert.True(File.Exists(fixture.Final));
    }

    [Fact]
    public async Task PreparationKeepsOriginalAndProducesIndependentlyRestorableEvidence()
    {
        using var fixture = new Fixture();
        var sourceBytes = RandomNumberGenerator.GetBytes(200_000);
        var original = sourceBytes.ToArray();
        for (var i = 0; i < original.Length; i += 2) original[i] ^= 1;
        await using var staged = new MemoryStream(original);
        await using var source = new MemoryStream(sourceBytes);
        await using (var prepared = await ImportedWorkDeltaPreparation.PrepareAsync(fixture.Processing, fixture.Intent,
            staged, source, () => { }, default))
        {
            await using var restored = new MemoryStream();
            Assert.True(await ImportedWorkDeltaCodec.VerifyAsync(source, prepared.Lease.Content, restored,
                prepared.Proof, () => { }, default));
            Assert.Equal(original, restored.ToArray());
            Assert.Equal(original, staged.ToArray());
            Assert.True(prepared.Proof.DeltaBytes < original.Length / 5);
        }
        Assert.True(File.Exists(fixture.Final));
        Assert.True(File.Exists(fixture.Owner));
    }

    [Fact]
    public async Task AllocationIsMeasuredFromTheHeldFileHandle()
    {
        using var fixture = new Fixture();
        await using var lease = await ImportedWorkDeltaLease.CreateAsync(fixture.Processing, fixture.Intent,
            new string('A', 64), 1024, () => { }, default);
        await lease.Content.WriteAsync(new byte[1024]);
        lease.Content.Flush(true);
        Assert.True(ImportedOwnedRestage.GetAllocatedBytes(lease.Content.SafeFileHandle) >= 1024);
    }

    [Fact]
    public async Task CompleteUncommittedOwnerIsRetiredOnlyWithMatchingStageAndEmptyTemporary()
    {
        using var fixture = new Fixture();
        var original = RandomNumberGenerator.GetBytes(1024);
        var hash = Convert.ToHexString(SHA256.HashData(original));
        string identity;
        await using (var temp = ImportedOwnedRestage.CreateOwnedTemporary(fixture.Temp))
            identity = ImportedOwnedRestage.GetIdentity(temp.SafeFileHandle);
        var owner = new ImportedWorkDeltaLease.Owner(1, fixture.Intent, Path.GetFileName(fixture.Temp),
            Path.GetFileName(fixture.Final), identity, hash, original.Length);
        await File.WriteAllTextAsync(fixture.Owner + ".tmp", JsonSerializer.Serialize(owner));
        File.SetLastWriteTimeUtc(fixture.Temp, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(fixture.Owner + ".tmp", DateTime.UtcNow.AddDays(-2));
        await using var staged = new MemoryStream(original);
        await using var source = new MemoryStream(original);
        original[0] ^= 1;
        Assert.Equal(0, await ImportedWorkDeltaRecovery.SweepAsync(fixture.Root, staged, source, null, true, () => { }, default));
        Assert.True(File.Exists(fixture.Temp));
        original[0] ^= 1;
        Assert.Equal(1, await ImportedWorkDeltaRecovery.SweepAsync(fixture.Root, staged, source, null, true, () => { }, default));
        Assert.False(File.Exists(fixture.Temp));
        Assert.False(File.Exists(fixture.Owner + ".tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnjournalledOldTemporaryIsRemovedOnlyWhenEmpty(bool nonempty)
    {
        using var fixture = new Fixture();
        await File.WriteAllBytesAsync(fixture.Temp, nonempty ? new byte[] { 42 } : []);
        File.SetLastWriteTimeUtc(fixture.Temp, DateTime.UtcNow.AddDays(-2));
        await using var staged = new MemoryStream(new byte[1024]);
        await using var source = new MemoryStream(new byte[1024]);
        var count = await ImportedWorkDeltaRecovery.SweepAsync(fixture.Root, staged, source, null, true, () => { }, default);
        Assert.Equal(nonempty ? 0 : 1, count);
        Assert.Equal(nonempty, File.Exists(fixture.Temp));
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly string Root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        internal readonly Guid Intent = Guid.NewGuid();
        internal string Processing => Path.Combine(Root, "processing");
        private string Stem => Path.Combine(Processing, $".import-delta-{Intent:N}");
        internal string Temp => Stem + ".tmp";
        internal string Owner => Stem + ".owner";
        internal string Final => Stem + ".bin";
        internal string Displaced => Path.Combine(Processing, "displaced");
        internal Fixture() => Directory.CreateDirectory(Processing);
        internal Task<ImportedWorkDeltaLease.RecoveryResult> Recover(ImportedWorkDeltaLease.RecoveryDecision decision) =>
            ImportedWorkDeltaLease.RecoverAsync(Root, Intent, (_, _, _, _) => Task.FromResult(decision), () => { }, default);
        public void Dispose()
        {
            foreach (var path in new[] { Temp, Owner, Final, Displaced, Owner + ".tmp" })
                if (File.Exists(path)) File.Delete(path);
            Directory.Delete(Processing);
            Directory.Delete(Root);
        }
    }
}
