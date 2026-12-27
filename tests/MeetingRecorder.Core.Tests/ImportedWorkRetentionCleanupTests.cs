using System.Security.Cryptography;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class ImportedWorkRetentionCleanupTests
{
    [Fact]
    public async Task VerifiedCopyCanBeReclaimedRestoredAndReclaimedAgain()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = fixture.Activate();
        var length = fixture.Bytes.Length;
        Assert.Equal(length, await fixture.ReclaimAsync());
        Assert.False(File.Exists(fixture.Stage));
        Assert.Equal(fixture.Bytes, await File.ReadAllBytesAsync(fixture.Source));
        Assert.True(File.Exists(fixture.Markdown));
        ImportedWorkRetentionReceipt receipt;
        await using (var journal = await ImportedWorkRetentionJournal.TryOpenAsync(fixture.Session, default))
        {
            Assert.NotNull(journal);
            receipt = journal!.Receipt;
            Assert.Equal(Convert.ToHexString(SHA256.HashData(fixture.Bytes)), receipt.Sha256);
        }
        var restored = await ImportedWorkRestager.RestoreCoreAsync(receipt, fixture.Stage,
            fixture.Guard, _ => File.OpenRead(fixture.Source), () => true, () => true, () => true,
            (_, _) => Task.FromResult(true), _ => Task.FromResult(true), default);
        Assert.Equal(ImportedWorkRestager.Outcome.Ready, restored.Outcome);
        Assert.Equal(fixture.Bytes, await File.ReadAllBytesAsync(fixture.Stage));
        Assert.Equal(length, await fixture.ReclaimAsync());
        Assert.False(File.Exists(fixture.Stage));
    }

    [Fact]
    public async Task DifferentWorkCopyCanBeRestoredExactlyFromRetainedDifference()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = fixture.Activate();
        var changed = fixture.Bytes.ToArray(); changed[12] ^= 1;
        await File.WriteAllBytesAsync(fixture.Source, changed);
        Assert.True(await fixture.ReclaimAsync() > 0);
        Assert.False(File.Exists(fixture.Stage));
        await using var journal = await ImportedWorkRetentionJournal.TryOpenAsync(fixture.Session, default);
        Assert.NotNull(journal);
        var receipt = journal!.Receipt;
        Assert.Equal(2, receipt.Version);
        await using var difference = ImportedWorkReceiptLease.Open(Path.Combine(fixture.Session, "processing",
            $".import-delta-{receipt.Intent:N}.bin"), fixture.Session);
        var restored = await ImportedWorkRestager.RestoreCoreAsync(receipt, fixture.Stage,
            fixture.Guard, _ => File.OpenRead(fixture.Source), () => true, () => true, () => true,
            (_, _) => Task.FromResult(true), _ => Task.FromResult(true), default, difference.Content);
        Assert.Equal(ImportedWorkRestager.Outcome.Ready, restored.Outcome);
        Assert.Equal(fixture.Bytes, await File.ReadAllBytesAsync(fixture.Stage));
        Assert.Equal(changed, await File.ReadAllBytesAsync(fixture.Source));
    }

    [Fact]
    public async Task DifferencePreparationStopsIfRecoveryReserveDisappears()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = fixture.Activate();
        var changed = fixture.Bytes.ToArray(); changed[12] ^= 1;
        await File.WriteAllBytesAsync(fixture.Source, changed);
        var calls = 0;
        await Assert.ThrowsAsync<IOException>(() => fixture.ReclaimAsync(free: _ =>
            ++calls == 1 ? long.MaxValue : TranscriptFirstRetention.PressureEvictionBytes - 1));
        Assert.True(File.Exists(fixture.Stage));
        Assert.Equal(fixture.Bytes, await File.ReadAllBytesAsync(fixture.Stage));
        Assert.False(ImportedWorkRetentionReceipt.Exists(fixture.Session));
        Assert.True(await fixture.ReclaimAsync() > 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EitherMeetingHoldPreventsReclaim(bool holdImport)
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = fixture.Activate();
        await File.WriteAllTextAsync(Path.Combine(holdImport ? fixture.Session : fixture.SourceSession, "keep-audio"), "keep");
        Assert.Equal(0, await fixture.ReclaimAsync());
        Assert.True(File.Exists(fixture.Stage));
        Assert.False(ImportedWorkRetentionReceipt.Exists(fixture.Session));
    }

    [Fact]
    public async Task AmbiguousCatalogAndUnverifiedTranscriptPreserveStage()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = fixture.Activate();
        Assert.Equal(0, await fixture.ReclaimAsync([fixture.Record, fixture.Record]));
        await File.WriteAllTextAsync(fixture.Ready, "not ready");
        Assert.Equal(0, await fixture.ReclaimAsync());
        Assert.True(File.Exists(fixture.Stage));
        Assert.False(ImportedWorkRetentionReceipt.Exists(fixture.Session));
    }

    [Fact]
    public async Task SyncLossDuringComparisonPreservesStage()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = fixture.Activate();
        var count = 0;
        fixture.Synced = () => ++count < 3;
        await Assert.ThrowsAsync<IOException>(() => fixture.ReclaimAsync());
        Assert.True(File.Exists(fixture.Stage));
        Assert.False(ImportedWorkRetentionReceipt.Exists(fixture.Session));
    }

    [Fact]
    public async Task DurableReceiptLeftBeforeDeletionCanBeSafelyCompletedLater()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = fixture.Activate();
        var job = (await new ExternalAudioImportJobStore(Path.Combine(fixture.Session, "import-job.json")).LoadAsync()).Job!;
        using var source = fixture.Guard();
        var receipt = new ImportedWorkRetentionReceipt(1, Guid.NewGuid(), job.JobId, "import-id", "source-id",
            fixture.SourceManifest, fixture.Source, fixture.Stage, source.Identity,
            Convert.ToHexString(SHA256.HashData(fixture.Bytes)), fixture.Bytes.Length, File.GetLastWriteTimeUtc(fixture.Stage).Ticks);
        await using (var held = await ImportedWorkRetentionJournal.TryCreateAsync(fixture.Session, receipt, () => { }, default))
            Assert.NotNull(held);
        Assert.Equal(fixture.Bytes.Length, await fixture.ReclaimAsync());
        Assert.False(File.Exists(fixture.Stage));
        await using var journal = await ImportedWorkRetentionJournal.TryOpenAsync(fixture.Session, default);
        Assert.Equal(receipt, journal?.Receipt);
    }

    [Fact]
    public async Task ActiveSourceWorkerPreventsReclaim()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = fixture.Activate();
        using var worker = MeetingWorkerLifetimeGuard.TryAcquire(fixture.SourceManifest);
        Assert.NotNull(worker);
        Assert.Equal(0, await fixture.ReclaimAsync());
        Assert.True(File.Exists(fixture.Stage));
        Assert.False(ImportedWorkRetentionReceipt.Exists(fixture.Session));
    }

    [Fact]
    public async Task CloudExpiryWaitsForPendingImportThenProceeds()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = fixture.Activate();
        Assert.Equal(fixture.Bytes.Length, await fixture.ReclaimAsync());
        ImportedWorkRetentionReceipt receipt;
        await using (var journal = await ImportedWorkRetentionJournal.TryOpenAsync(fixture.Session, default))
            receipt = journal!.Receipt;
        var restored = await ImportedWorkRestager.RestoreCoreAsync(receipt, fixture.Stage,
            fixture.Guard, _ => File.OpenRead(fixture.Source), () => true, () => true, () => true,
            (_, _) => Task.FromResult(true), _ => Task.FromResult(true), default);
        Assert.Equal(ImportedWorkRestager.Outcome.Ready, restored.Outcome);
        var import = await fixture.Store.LoadAsync(fixture.Manifest);
        var request = new ImportedWorkResumeRequest(1, receipt.Intent, receipt.JobId, ImportedWorkResumeStage.FullPass, null, null, null);
        await fixture.Store.SaveAsync(import with { ImportedWorkResume = request }, fixture.Manifest);
        var source = await fixture.Store.LoadAsync(fixture.SourceManifest);
        await fixture.Store.SaveAsync(source with { AudioRetentionVerifiedAtUtc = DateTimeOffset.UtcNow.AddDays(-121),
            AudioRetentionPlaybackVersions = ManifestlessAudioRetention.ReadVersions([fixture.Source]) }, fixture.SourceManifest);
        var calls = 0;
        async Task<int> Apply(IReadOnlyList<string> paths, bool delete, Action check, Func<Task>? beforeDelete)
        {
            calls++;
            Assert.True(delete);
            check();
            await beforeDelete!();
            foreach (var path in paths) File.Delete(path);
            return paths.Count;
        }
        await TranscriptFirstRetention.RunAsync(fixture.Store, fixture.SourceManifest, fixture.Config, () => true, _ => false,
            default, isOneDrive: _ => true, applyCloud: Apply);
        Assert.Equal(0, calls);
        Assert.True(File.Exists(fixture.Source));
        await fixture.Store.SaveAsync(import with { ImportedWorkResume = null }, fixture.Manifest);
        var hold = Path.Combine(fixture.Session, "keep-audio");
        await File.WriteAllTextAsync(hold, "keep");
        await TranscriptFirstRetention.RunAsync(fixture.Store, fixture.SourceManifest, fixture.Config, () => true, _ => false,
            default, isOneDrive: _ => true, applyCloud: Apply);
        Assert.Equal(0, calls);
        File.Delete(hold);
        await fixture.Store.SaveAsync(import with { ImportedWorkResume = request,
            ImportedWorkReviewSinceUtc = DateTimeOffset.UtcNow.AddDays(-59) }, fixture.Manifest);
        await TranscriptFirstRetention.RunAsync(fixture.Store, fixture.SourceManifest, fixture.Config, () => true, _ => false,
            default, isOneDrive: _ => true, applyCloud: Apply);
        Assert.Equal(0, calls);
        await fixture.Store.SaveAsync(import with { ImportedWorkResume = request,
            ImportedWorkReviewSinceUtc = DateTimeOffset.UtcNow.AddDays(-61) }, fixture.Manifest);
        await Assert.ThrowsAsync<IOException>(() => TranscriptFirstRetention.RunAsync(fixture.Store, fixture.SourceManifest,
            fixture.Config, () => true, _ => false, default, isOneDrive: _ => true,
            applyCloud: async (_, _, _, beforeDelete) =>
            {
                await File.WriteAllTextAsync(hold, "keep");
                await beforeDelete!();
                return 0;
            }));
        Assert.True(File.Exists(fixture.Source));
        File.Delete(hold);
        await TranscriptFirstRetention.RunAsync(fixture.Store, fixture.SourceManifest, fixture.Config, () => true, _ => false,
            default, isOneDrive: _ => true, applyCloud: Apply);
        Assert.Equal(1, calls);
        Assert.False(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.Markdown));
        Assert.Empty(Directory.GetFiles(fixture.SourceSession, ".imported-work-ref-*.json"));
        await File.WriteAllTextAsync(hold, "keep");
        Assert.Equal(0, await fixture.ReclaimAsync());
        Assert.True(File.Exists(fixture.Stage));
        File.Delete(hold);
        Assert.Equal(fixture.Bytes.Length, await fixture.ReclaimAsync());
        Assert.False(File.Exists(fixture.Stage));
        Assert.True(File.Exists(fixture.Markdown));
    }

    [Fact]
    public async Task MalformedSourceReferenceFailsClosed()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = fixture.Activate();
        Assert.Equal(fixture.Bytes.Length, await fixture.ReclaimAsync());
        var reference = Assert.Single(Directory.GetFiles(fixture.SourceSession, ".imported-work-ref-*.json"));
        await File.WriteAllTextAsync(reference, "{");
        Assert.True(await ImportedWorkSourceReference.HasActiveAsync(fixture.Store, fixture.SourceManifest,
            "source-id", fixture.Config, default));
        Assert.Equal("{", await File.ReadAllTextAsync(reference));
        Assert.True(File.Exists(fixture.Source));
    }

    [Fact]
    public async Task DifferenceExpiresOnlyAfterSourceExpiryAndHoldsAreCleared()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = fixture.Activate();
        var changed = fixture.Bytes.ToArray(); changed[12] ^= 1;
        await File.WriteAllBytesAsync(fixture.Source, changed);
        Assert.True(await fixture.ReclaimAsync() > 0);
        ImportedWorkRetentionReceipt receipt;
        await using (var journal = await ImportedWorkRetentionJournal.TryOpenAsync(fixture.Session, default))
            receipt = journal!.Receipt;
        var delta = Path.Combine(fixture.Session, "processing", $".import-delta-{receipt.Intent:N}.bin");
        Assert.True(File.Exists(delta));
        var source = await fixture.Store.LoadAsync(fixture.SourceManifest);
        var expired = DateTimeOffset.UtcNow.AddMinutes(-1);
        await fixture.Store.SaveAsync(source with { AudioRetentionVerifiedAtUtc = expired.AddDays(-121),
            PlaybackAudioExpiredAtUtc = expired }, fixture.SourceManifest);
        File.Delete(fixture.Source);
        var hold = Path.Combine(fixture.Session, "keep-audio");
        await File.WriteAllTextAsync(hold, "keep");
        Assert.Equal(0, await fixture.ReclaimAsync());
        Assert.True(File.Exists(delta));
        File.Delete(hold);
        Assert.True(await fixture.ReclaimAsync() > 0);
        Assert.False(File.Exists(delta));
        Assert.True(File.Exists(fixture.Markdown));
    }

    private sealed class FakeGuard(string identity, long length, Func<bool> synced) : ICloudEvidenceGuard
    {
        public string Identity => identity;
        public long Length => length;
        public bool WasUnpinned => false;
        public bool IsStillSynced() => synced();
        public void Dispose() { }
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly string Root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        internal readonly byte[] Bytes = RandomNumberGenerator.GetBytes(400_000);
        internal Func<bool> Synced = () => true;
        internal string Work => Path.Combine(Root, "work");
        internal string Session => Path.Combine(Work, "import");
        internal string SourceSession => Path.Combine(Work, "source");
        internal string Audio => Path.Combine(Root, "audio");
        internal string Transcripts => Path.Combine(Root, "transcripts");
        internal string Manifest => Path.Combine(Session, "manifest.json");
        internal string SourceManifest => Path.Combine(SourceSession, "manifest.json");
        private static readonly DateTimeOffset SourceStarted = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private static string SourceStem => new ArtifactPathBuilder().BuildFileStem(MeetingPlatform.Manual, SourceStarted, "source");
        internal string Source => Path.Combine(Audio, SourceStem + ".wav");
        internal string Stage => Path.Combine(Session, "processing", "imported-source.wav");
        internal string Markdown => Path.Combine(Transcripts, SourceStem + ".md");
        internal string Json => Path.Combine(Transcripts, "json", SourceStem + ".json");
        internal string Ready => Path.Combine(Transcripts, "json", SourceStem + ".ready");
        internal SessionManifestStore Store { get; } = new(new ArtifactPathBuilder());
        internal AppConfig Config => new() { WorkDir = Work, AudioOutputDir = Audio, TranscriptOutputDir = Transcripts };
        internal MeetingOutputRecord Record => new(SourceStem, "source", SourceStarted, MeetingPlatform.Manual,
            null, Source, Markdown, Json, Ready, SourceManifest, SessionState.Published, [], false, null);

        internal static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
            Directory.CreateDirectory(Path.Combine(fixture.Session, "processing"));
            Directory.CreateDirectory(fixture.SourceSession);
            Directory.CreateDirectory(fixture.Audio);
            Directory.CreateDirectory(Path.GetDirectoryName(fixture.Json)!);
            await File.WriteAllBytesAsync(fixture.Source, fixture.Bytes);
            await File.WriteAllBytesAsync(fixture.Stage, fixture.Bytes);
            await File.WriteAllTextAsync(fixture.Markdown, "- Session ID: source-id\n");
            await File.WriteAllTextAsync(fixture.Json, "{\"sessionId\":\"source-id\",\"segments\":[{\"text\":\"hello\"}]}");
            await File.WriteAllTextAsync(fixture.Ready, "ready");
            var observation = ExternalAudioImportSourceObservation.Create(fixture.Source, "source.wav", ExternalAudioImportMethod.FilePicker,
                fixture.Bytes.Length, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            var job = new ExternalAudioImportJob { JobId = Guid.NewGuid(), SessionId = "import-id", Source = observation,
                StagedWorkIdentity = Path.Combine("processing", "imported-source.wav"), State = ExternalAudioImportJobState.Published };
            await new ExternalAudioImportJobStore(Path.Combine(fixture.Session, "import-job.json")).SaveAsync(job);
            await fixture.Store.SaveAsync(new MeetingSessionManifest { SessionId = "import-id", State = SessionState.Published,
                MergedAudioPath = fixture.Stage, ImportedSourceAudio = new ImportedSourceAudioInfo(fixture.Source, fixture.Bytes.Length,
                    DateTimeOffset.UtcNow, "source.wav", ExternalAudioImportMethod.FilePicker, null, sourceRetained: true) }, fixture.Manifest);
            await fixture.Store.SaveAsync(new MeetingSessionManifest { SessionId = "source-id", State = SessionState.Published,
                Platform = MeetingPlatform.Manual, StartedAtUtc = SourceStarted, DetectedTitle = "source" }, fixture.SourceManifest);
            return fixture;
        }

        internal ICloudEvidenceGuard Guard()
        {
            using var stream = File.OpenRead(Source);
            Assert.True(OneDriveAudioRetention.TryGetFileIdentity(stream.SafeFileHandle, out var id));
            return new FakeGuard(id, stream.Length, Synced);
        }

        internal IDisposable Activate() => AppDataPaths.PushTestAppRoot(Path.Combine(Root, "app"));

        internal Task<long> ReclaimAsync(IReadOnlyList<MeetingOutputRecord>? records = null, Func<string, long>? free = null) =>
            ImportedWorkRetentionCleanup.TryReclaimAsync(Store, Manifest, Config, records ?? [Record], () => true, default,
                _ => true, _ => Guard(), _ => true, availableFreeBytes: free ?? (_ => long.MaxValue));

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }
}
