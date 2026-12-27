using System.Security.Cryptography;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class ImportedOwnedRestageTests
{
    [Fact]
    public async Task CopyPreservesBytesTimestampAndImportObservation()
    {
        using var fixture = new Fixture();
        await fixture.CopyAsync();
        Assert.Equal(fixture.Bytes, await File.ReadAllBytesAsync(fixture.Stage));
        var actual = new FileInfo(fixture.Stage);
        Assert.Equal(fixture.Timestamp, actual.LastWriteTimeUtc);
        Assert.Equal(
            ExternalAudioImportIdentity.BuildObservationKey(fixture.Stage, fixture.Bytes.Length, new DateTimeOffset(fixture.Timestamp)),
            ExternalAudioImportIdentity.BuildObservationKey(fixture.Stage, actual.Length, new DateTimeOffset(actual.LastWriteTimeUtc)));
        Assert.Empty(Directory.GetFiles(fixture.Root, ".import-restage-*"));
    }

    [Fact]
    public async Task InterruptedCopyLeavesNoStageAndCanRemoveOnlyOwnedTemporary()
    {
        using var fixture = new Fixture();
        var checks = 0;
        await Assert.ThrowsAsync<IOException>(() => fixture.CopyAsync(() =>
        {
            if (++checks == 4) throw new IOException("synthetic interruption");
        }));
        Assert.False(File.Exists(fixture.Stage));
        Assert.Single(Directory.GetFiles(fixture.Root, ".import-restage-*.owner"));
        var result = ImportedOwnedRestage.Sweep(fixture.Intent, fixture.Root, fixture.Stage);
        Assert.False(result.Deferred);
        Assert.Equal(0, result.ReviewCount);
        Assert.Empty(Directory.GetFiles(fixture.Root, ".import-restage-*"));
    }

    [Fact]
    public async Task WrongSourceHashNeverCommitsAStage()
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<ImportedRestageContentMismatchException>(() => fixture.CopyAsync(hash: new string('A', 64)));
        Assert.False(File.Exists(fixture.Stage));
        Assert.False(ImportedOwnedRestage.Sweep(fixture.Intent, fixture.Root, fixture.Stage).Deferred);
        Assert.Empty(Directory.GetFiles(fixture.Root, ".import-restage-*"));
    }

    [Fact]
    public async Task DestinationCreatedDuringCopyIsNeverOverwritten()
    {
        using var fixture = new Fixture();
        var checks = 0;
        await Assert.ThrowsAsync<IOException>(() => fixture.CopyAsync(() =>
        {
            if (++checks == 4) File.WriteAllText(fixture.Stage, "keep");
        }));
        Assert.Equal("keep", await File.ReadAllTextAsync(fixture.Stage));
        Assert.False(ImportedOwnedRestage.Sweep(fixture.Intent, fixture.Root, fixture.Stage).Deferred);
        Assert.Equal("keep", await File.ReadAllTextAsync(fixture.Stage));
    }

    [Fact]
    public async Task ReplacedTempIsReportedButDoesNotPreventASeparateRestage()
    {
        using var fixture = new Fixture();
        var checks = 0;
        await Assert.ThrowsAsync<IOException>(() => fixture.CopyAsync(() =>
        {
            if (++checks == 4) throw new IOException("synthetic interruption");
        }));
        var temp = Assert.Single(Directory.GetFiles(fixture.Root, ".import-restage-*.tmp")
            .Where(path => !path.EndsWith(".owner.tmp", StringComparison.Ordinal)));
        var displaced = Path.Combine(fixture.Root, "displaced");
        File.Move(temp, displaced);
        await File.WriteAllTextAsync(temp, "user data");
        var result = ImportedOwnedRestage.Sweep(fixture.Intent, fixture.Root, fixture.Stage);
        Assert.False(result.Deferred);
        Assert.True(result.ReviewCount > 0);
        await fixture.CopyAsync();
        Assert.Equal(fixture.Bytes, await File.ReadAllBytesAsync(fixture.Stage));
        Assert.Equal("user data", await File.ReadAllTextAsync(temp));
        File.Delete(fixture.Stage);
        File.Delete(temp);
        File.Move(displaced, temp);
        Assert.False(ImportedOwnedRestage.Sweep(fixture.Intent, fixture.Root, fixture.Stage).Deferred);
    }

    [Fact]
    public async Task RenamesUseTheHeldFileEvenIfItsTemporaryPathIsReplaced()
    {
        using var fixture = new Fixture();
        string? substituted = null;
        var displaced = Path.Combine(fixture.Root, "displaced");
        await fixture.CopyAsync(beforeMove: () =>
        {
            substituted = Directory.GetFiles(fixture.Root, ".import-restage-*.tmp")
                .Single(path => !path.EndsWith(".owner.tmp", StringComparison.Ordinal));
            File.Move(substituted, displaced);
            File.WriteAllText(substituted, "user data");
        });
        Assert.Equal(fixture.Bytes, await File.ReadAllBytesAsync(fixture.Stage));
        Assert.NotNull(substituted);
        Assert.Equal("user data", await File.ReadAllTextAsync(substituted!));
        Assert.False(File.Exists(displaced));
    }

    [Fact]
    public async Task UnrelatedIntentIsNotDeletedOrBlocked()
    {
        using var fixture = new Fixture();
        var other = Guid.NewGuid();
        var checks = 0;
        await Assert.ThrowsAsync<IOException>(() => fixture.CopyAsync(() =>
        {
            if (++checks == 4) throw new IOException("synthetic interruption");
        }, intent: other));
        Assert.False(ImportedOwnedRestage.Sweep(fixture.Intent, fixture.Root, fixture.Stage).Deferred);
        Assert.Single(Directory.GetFiles(fixture.Root, ".import-restage-*.owner"));
        Assert.False(ImportedOwnedRestage.Sweep(other, fixture.Root, fixture.Stage).Deferred);
        Assert.Empty(Directory.GetFiles(fixture.Root, ".import-restage-*"));
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly string Root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        internal readonly Guid Intent = Guid.NewGuid();
        internal readonly byte[] Bytes = RandomNumberGenerator.GetBytes(1024 * 1024);
        internal readonly DateTime Timestamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        internal string Stage => Path.Combine(Root, "stage.wav");
        internal Fixture() => Directory.CreateDirectory(Root);
        internal async Task CopyAsync(Action? check = null, string? hash = null, Guid? intent = null, Action? beforeMove = null)
        {
            await using var source = new MemoryStream(Bytes);
            await ImportedOwnedRestage.CopyAsync(intent ?? Intent, source, Stage,
                hash ?? Convert.ToHexString(SHA256.HashData(Bytes)), Bytes.Length, Timestamp,
                check ?? (() => { }), CancellationToken.None, beforeMove: beforeMove);
        }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
}
