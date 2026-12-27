using System.Security.Cryptography;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class ImportedWorkRestagerTests
{
    [Fact]
    public void InitialSpaceAccountsForBothHydrationAndStaging()
    {
        const long reserve = 20L * 1024 * 1024 * 1024;
        const long length = 10L * 1024 * 1024;
        Assert.False(ImportedWorkRestager.HasInitialSpace(reserve + 2 * length - 1, reserve, true, length));
        Assert.True(ImportedWorkRestager.HasInitialSpace(reserve + 2 * length, reserve, true, length));
        Assert.False(ImportedWorkRestager.HasInitialSpace(reserve + length, reserve + length - 1, false, length));
        Assert.True(ImportedWorkRestager.HasInitialSpace(reserve + length, reserve + length, false, length));
    }

    [Fact]
    public async Task RestagesVerifiedBytesAndRestoresUnpinBeforeContinuing()
    {
        using var fixture = new Fixture();
        var source = new FakeSource(fixture.Bytes, fixture.Receipt.SourceIdentity, true);
        var calls = 0;
        var first = await fixture.RunAsync(source, restore: _ => Task.FromResult(++calls == 1));
        Assert.Equal(ImportedWorkRestager.Outcome.Deferred, first.Outcome);
        Assert.True(File.Exists(fixture.Stage));
        Assert.Equal(1, source.Opens);

        var second = await fixture.RunAsync(source);
        Assert.Equal(ImportedWorkRestager.Outcome.Ready, second.Outcome);
        Assert.Equal(1, source.Opens);
        Assert.Equal(fixture.Bytes, await File.ReadAllBytesAsync(fixture.Stage));
        Assert.Equal(fixture.Timestamp, File.GetLastWriteTimeUtc(fixture.Stage));
    }

    [Fact]
    public async Task LowSpaceMeteredAndUnsyncedSourcesDoNotOpenContent()
    {
        using var fixture = new Fixture();
        var source = new FakeSource(fixture.Bytes, fixture.Receipt.SourceIdentity);
        Assert.Equal(ImportedWorkRestager.Outcome.Deferred, (await fixture.RunAsync(source, enough: false)).Outcome);
        Assert.Equal(ImportedWorkRestager.Outcome.Deferred, (await fixture.RunAsync(source, network: false)).Outcome);
        source.Synced = false;
        Assert.Equal(ImportedWorkRestager.Outcome.Deferred, (await fixture.RunAsync(source)).Outcome);
        Assert.Equal(0, source.Opens);
        Assert.False(File.Exists(fixture.Stage));
    }

    [Fact]
    public async Task UnpinIntentMustBeDurableBeforeReading()
    {
        using var fixture = new Fixture();
        var source = new FakeSource(fixture.Bytes, fixture.Receipt.SourceIdentity, true);
        var result = await fixture.RunAsync(source, preserve: false);
        Assert.Equal(ImportedWorkRestager.Outcome.Deferred, result.Outcome);
        Assert.Equal(0, source.Opens);
        Assert.False(File.Exists(fixture.Stage));
    }

    [Fact]
    public async Task ChangedPlaceholderIdentityWithMatchingBytesCanRecover()
    {
        using var fixture = new Fixture();
        var replacement = new FakeSource(fixture.Bytes, "87654321:0123456789ABCDEF");
        Assert.Equal(ImportedWorkRestager.Outcome.Ready, (await fixture.RunAsync(replacement)).Outcome);
        Assert.Equal(fixture.Bytes, await File.ReadAllBytesAsync(fixture.Stage));
    }

    [Fact]
    public async Task ChangedBytesNeedReviewWithoutOverwriting()
    {
        using var fixture = new Fixture();
        var changed = fixture.Bytes.ToArray();
        changed[0] ^= 1;
        var changedSource = new FakeSource(changed, fixture.Receipt.SourceIdentity);
        Assert.Equal(ImportedWorkRestager.Outcome.Review, (await fixture.RunAsync(changedSource)).Outcome);
        Assert.False(File.Exists(fixture.Stage));
        Assert.False(ImportedOwnedRestage.Sweep(fixture.Intent, fixture.Root, fixture.Stage).Deferred);

        await File.WriteAllTextAsync(fixture.Stage, "user edit");
        Assert.Equal(ImportedWorkRestager.Outcome.Review, (await fixture.RunAsync(changedSource)).Outcome);
        Assert.Equal("user edit", await File.ReadAllTextAsync(fixture.Stage));
    }

    [Fact]
    public async Task SyncOrSpaceLossDuringCopyDefersAndKeepsSource()
    {
        using var fixture = new Fixture();
        var checks = 0;
        var source = new FakeSource(fixture.Bytes, fixture.Receipt.SourceIdentity) { SyncCheck = () => ++checks < 4 };
        Assert.Equal(ImportedWorkRestager.Outcome.Deferred, (await fixture.RunAsync(source)).Outcome);
        Assert.False(File.Exists(fixture.Stage));
        Assert.False(ImportedOwnedRestage.Sweep(fixture.Intent, fixture.Root, fixture.Stage).Deferred);
        var spaceChecks = 0;
        source = new FakeSource(fixture.Bytes, fixture.Receipt.SourceIdentity);
        Assert.Equal(ImportedWorkRestager.Outcome.Deferred,
            (await fixture.RunAsync(source, reserve: () => ++spaceChecks < 3)).Outcome);
        Assert.False(File.Exists(fixture.Stage));
        Assert.False(ImportedOwnedRestage.Sweep(fixture.Intent, fixture.Root, fixture.Stage).Deferred);
        Assert.Equal(fixture.Hash, Convert.ToHexString(SHA256.HashData(fixture.Bytes)));
    }

    [Fact]
    public async Task CancellationStillAttemptsUnpinRestoration()
    {
        using var fixture = new Fixture();
        using var stop = new CancellationTokenSource();
        var source = new FakeSource(fixture.Bytes, fixture.Receipt.SourceIdentity, true);
        var checks = 0;
        var restores = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.RunAsync(source,
            reserve: () => { if (++checks == 2) stop.Cancel(); return true; },
            restore: token => { Assert.False(token.IsCancellationRequested); restores++; return Task.FromResult(true); },
            token: stop.Token));
        Assert.Equal(2, restores);
        Assert.False(File.Exists(fixture.Stage));
        Assert.False(ImportedOwnedRestage.Sweep(fixture.Intent, fixture.Root, fixture.Stage).Deferred);
    }

    [Fact]
    public async Task DifferenceRestageChecksSourceAndEncodedBytesBeforePublishing()
    {
        using var fixture = new Fixture();
        var original = fixture.Bytes.ToArray();
        for (var i = 0; i < original.Length; i += 2) original[i] ^= 1;
        await using var old = new MemoryStream(original);
        await using var retained = new MemoryStream(fixture.Bytes);
        await using var difference = new MemoryStream();
        var proof = await ImportedWorkDeltaCodec.CreateAsync(old, retained, difference, original.Length,
            ImportedWorkRetentionReceipt.MaximumAudioBytes, () => { }, default);
        var receipt = fixture.Receipt with { Version = 2, Sha256 = proof.OriginalSha256,
            SourceSha256 = proof.SourceSha256, DeltaSha256 = proof.DeltaSha256, DeltaLength = proof.DeltaBytes };
        var source = new FakeSource(fixture.Bytes, receipt.SourceIdentity);
        Task<ImportedWorkRestager.Result> Run(Stream encoded) => ImportedWorkRestager.RestoreCoreAsync(receipt, fixture.Stage,
            () => source, _ => source.Open(), () => true, () => true, () => true,
            (_, _) => Task.FromResult(true), _ => Task.FromResult(true), default, encoded);
        var corrupt = difference.ToArray(); corrupt[^1] ^= 1;
        await using var bad = new MemoryStream(corrupt);
        Assert.Equal(ImportedWorkRestager.Outcome.Review, (await Run(bad)).Outcome);
        Assert.False(File.Exists(fixture.Stage));
        Assert.Equal(ImportedWorkRestager.Outcome.Ready, (await Run(difference)).Outcome);
        Assert.Equal(original, await File.ReadAllBytesAsync(fixture.Stage));
    }

    private sealed class FakeSource(byte[] bytes, string identity, bool unpinned = false) : ICloudEvidenceGuard
    {
        internal bool Synced { get; set; } = true;
        internal Func<bool>? SyncCheck { get; set; }
        internal int Opens { get; private set; }
        public string Identity => identity;
        public long Length => bytes.Length;
        public bool WasUnpinned => unpinned;
        public bool IsStillSynced() => SyncCheck?.Invoke() ?? Synced;
        internal Stream Open() { Opens++; return new MemoryStream(bytes); }
        public void Dispose() { }
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly string Root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        internal readonly byte[] Bytes = RandomNumberGenerator.GetBytes(1024 * 1024);
        internal readonly Guid Intent = Guid.NewGuid();
        internal readonly DateTime Timestamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        internal string Stage => Path.Combine(Root, "imported-source.wav");
        internal string Hash => Convert.ToHexString(SHA256.HashData(Bytes));
        internal ImportedWorkRetentionReceipt Receipt => new(1, Intent, Guid.NewGuid(), "import", "source",
            Path.Combine(Root, "source", "manifest.json"), Path.Combine(Root, "source.wav"), Stage,
            "12345678:0123456789ABCDEF", Hash, Bytes.Length, Timestamp.Ticks);
        internal Fixture() => Directory.CreateDirectory(Root);
        internal Task<ImportedWorkRestager.Result> RunAsync(FakeSource source, bool enough = true, bool network = true,
            bool preserve = true, Func<bool>? reserve = null, Func<CancellationToken, Task<bool>>? restore = null,
            CancellationToken token = default) =>
            ImportedWorkRestager.RestoreCoreAsync(Receipt, Stage, () => source, _ => source.Open(),
                () => enough, reserve ?? (() => true), () => network, (_, _) => Task.FromResult(preserve),
                restore ?? (_ => Task.FromResult(true)), token);
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
}
