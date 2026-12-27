using System.Runtime.InteropServices;
using System.Text.Json;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class ImportedWorkRetentionJournalTests
{
    [Fact]
    public async Task NewReceiptIsDurableAndHeldAgainstReplacement()
    {
        using var fixture = new Fixture();
        await using (var held = await ImportedWorkRetentionJournal.TryCreateAsync(
            fixture.Session, fixture.Receipt, () => { }, CancellationToken.None))
        {
            Assert.NotNull(held);
            Assert.True(ImportedWorkRetentionReceipt.Exists(fixture.Session));
            Assert.Null(await ImportedWorkRetentionJournal.TryCreateAsync(
                fixture.Session, fixture.Receipt, () => { }, CancellationToken.None));
            Assert.Equal(ImportedWorkRetentionJournal.OpenState.Unavailable,
                (await ImportedWorkRetentionJournal.OpenAsync(fixture.Session, CancellationToken.None)).State);
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(fixture.Path, "overwrite"));
            Assert.ThrowsAny<IOException>(() => File.Move(fixture.Path, fixture.Path + ".moved"));
        }

        await using var read = await ImportedWorkRetentionJournal.TryOpenAsync(fixture.Session, CancellationToken.None);
        Assert.NotNull(read);
        Assert.Equal(fixture.Receipt, read!.Receipt);
    }

    [Fact]
    public async Task ReceiptCreationAndLeaseWorkBeyondLegacyWindowsPathLimit()
    {
        using var fixture = new Fixture(longPath: true);
        var temporaryExample = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(fixture.Path)!,
            ".imported-retention-" + new string('a', 32) + "-" + new string('b', 32) + ".tmp");
        Assert.True(temporaryExample.Length > 260);
        await using (var held = await ImportedWorkRetentionJournal.TryCreateAsync(fixture.Session, fixture.Receipt, () => { }, default))
            Assert.NotNull(held);
        await using var read = await ImportedWorkRetentionJournal.TryOpenAsync(fixture.Session, default);
        Assert.Equal(fixture.Receipt, read?.Receipt);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"Version\":1,\"version\":1}")]
    public async Task MalformedReceiptIsPreservedForReview(string contents)
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.Path, contents);
        Assert.Null(await ImportedWorkRetentionJournal.TryOpenAsync(fixture.Session, CancellationToken.None));
        Assert.Equal(ImportedWorkRetentionJournal.OpenState.Invalid,
            (await ImportedWorkRetentionJournal.OpenAsync(fixture.Session, CancellationToken.None)).State);
        Assert.Equal(contents, await File.ReadAllTextAsync(fixture.Path));
    }

    [Fact]
    public async Task InterruptedBeforeCommitLeavesNoPartialReceipt()
    {
        using var fixture = new Fixture();
        var checks = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() => ImportedWorkRetentionJournal.TryCreateAsync(
            fixture.Session, fixture.Receipt,
            () => { if (++checks == 2) throw new OperationCanceledException(); }, CancellationToken.None));
        Assert.False(ImportedWorkRetentionReceipt.Exists(fixture.Session));
        Assert.Empty(Directory.GetFiles(System.IO.Path.GetDirectoryName(fixture.Path)!, ".imported-retention-*.tmp"));
    }

    [Fact]
    public async Task TemporaryPathReplacementDoesNotMoveOrDeleteTheReplacement()
    {
        using var fixture = new Fixture();
        string? replaced = null;
        var checks = 0;
        await using var held = await ImportedWorkRetentionJournal.TryCreateAsync(fixture.Session, fixture.Receipt, () =>
        {
            if (++checks != 2) return;
            replaced = Assert.Single(Directory.GetFiles(System.IO.Path.GetDirectoryName(fixture.Path)!, ".imported-retention-*.tmp"));
            File.Move(replaced, replaced + ".displaced");
            File.WriteAllText(replaced, "user file");
        }, CancellationToken.None);
        Assert.NotNull(held);
        Assert.Equal("user file", await File.ReadAllTextAsync(replaced!));
        Assert.False(File.Exists(replaced + ".displaced"));
    }

    [Fact]
    public async Task SweepRemovesOnlyOldCompleteReceiptMatchingCommittedContent()
    {
        using var fixture = new Fixture();
        var folder = System.IO.Path.GetDirectoryName(fixture.Path)!;
        var old = fixture.Receipt with { Intent = Guid.NewGuid() };
        string Temp(Guid id) => System.IO.Path.Combine(folder, $".imported-retention-{id:N}-{Guid.NewGuid():N}.tmp");
        var matching = Temp(old.Intent);
        var different = Temp(Guid.NewGuid());
        var partial = Temp(Guid.NewGuid());
        await File.WriteAllTextAsync(matching, JsonSerializer.Serialize(old));
        var differentIntent = Guid.ParseExact(System.IO.Path.GetFileName(different).Substring(".imported-retention-".Length, 32), "N");
        await File.WriteAllTextAsync(different, JsonSerializer.Serialize(old with { Intent = differentIntent, Sha256 = new string('B', 64) }));
        await File.WriteAllTextAsync(partial, "{user content");
        foreach (var path in new[] { matching, different, partial }) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        var config = new AppConfig { WorkDir = System.IO.Path.Combine(fixture.Root, "work"), AudioOutputDir = System.IO.Path.Combine(fixture.Root, "audio") };
        Assert.Equal(1, await ImportedWorkRetentionJournal.SweepTemporariesAsync(fixture.Session, fixture.Receipt,
            config, () => { }, DateTimeOffset.UtcNow, default));
        Assert.False(File.Exists(matching));
        Assert.True(File.Exists(different));
        Assert.Equal("{user content", await File.ReadAllTextAsync(partial));
    }

    [Fact]
    public async Task HardLinkedReceiptIsNotAcceptedOrRemoved()
    {
        using var fixture = new Fixture();
        var original = System.IO.Path.Combine(fixture.Root, "user-file.json");
        await File.WriteAllTextAsync(original, "preserve");
        Assert.True(CreateHardLink(fixture.Path, original, IntPtr.Zero));
        Assert.Null(await ImportedWorkRetentionJournal.TryOpenAsync(fixture.Session, CancellationToken.None));
        Assert.Equal(ImportedWorkRetentionJournal.OpenState.Invalid,
            (await ImportedWorkRetentionJournal.OpenAsync(fixture.Session, CancellationToken.None)).State);
        Assert.Equal("preserve", await File.ReadAllTextAsync(original));
        Assert.Equal("preserve", await File.ReadAllTextAsync(fixture.Path));
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string newName, string existingName, IntPtr security);

    private sealed class Fixture : IDisposable
    {
        internal readonly string Root;
        internal string Session => System.IO.Path.Combine(Root, "work", "imported");
        internal string Path => System.IO.Path.Combine(Session, "processing", ImportedWorkRetentionReceipt.FileName);
        internal ImportedWorkRetentionReceipt Receipt { get; }
        internal Fixture(bool longPath = false)
        {
            var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
            Root = longPath ? System.IO.Path.Combine(root, new string('a', 70), new string('b', 70), new string('c', 70)) : root;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            Receipt = new(1, Guid.NewGuid(), Guid.NewGuid(), "import", "source",
                System.IO.Path.Combine(Root, "work", "source", "manifest.json"),
                System.IO.Path.Combine(Root, "audio", "source.wav"),
                System.IO.Path.Combine(Session, "processing", "imported-source.wav"),
                "12345678:0123456789ABCDEF", new string('A', 64), 1024,
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks);
        }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
}
