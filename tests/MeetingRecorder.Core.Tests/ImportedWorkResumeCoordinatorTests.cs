using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class ImportedWorkResumeCoordinatorTests
{
    [Fact]
    public async Task RequestSurvivesReloadAndCannotClearOrReplaceDifferentWork()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = AppDataPaths.PushTestAppRoot(Path.Combine(fixture.Root, "app"));
        var work = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var result = await fixture.Prepare(work, "revision", now);
        Assert.Equal(ImportedWorkResumeCoordinator.Outcome.Ready, result.Outcome);
        var request = Assert.IsType<ImportedWorkResumeRequest>((await fixture.Store.LoadAsync(fixture.ManifestPath)).ImportedWorkResume);
        Assert.Equal(fixture.Intent, request.RetentionIntent);
        Assert.Equal(work, request.StagedWorkId);
        Assert.Equal(ImportedWorkResumeCoordinator.Outcome.Review, (await fixture.Prepare(Guid.NewGuid(), "revision", now)).Outcome);
        Assert.False(await ImportedWorkResumeCoordinator.UpdateAsync(fixture.Store, fixture.ManifestPath,
            request with { StagedWorkId = Guid.NewGuid() }, null, true, default));
        Assert.True(await ImportedWorkResumeCoordinator.UpdateAsync(fixture.Store, fixture.ManifestPath,
            request, now.AddMinutes(5), false, default));
        Assert.Equal(ImportedWorkResumeCoordinator.Outcome.Deferred, (await fixture.Prepare(work, "revision", now)).Outcome);
        Assert.Equal(ImportedWorkResumeCoordinator.Outcome.Ready, (await fixture.Prepare(work, "revision", now.AddMinutes(6))).Outcome);
        Assert.True(await ImportedWorkResumeCoordinator.UpdateAsync(fixture.Store, fixture.ManifestPath, request, null, true, default));
        Assert.Null((await fixture.Store.LoadAsync(fixture.ManifestPath)).ImportedWorkResume);
    }

    [Fact]
    public async Task ReceiptLockDefersAndInvalidReceiptRequiresReview()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = AppDataPaths.PushTestAppRoot(Path.Combine(fixture.Root, "app"));
        var marker = Path.Combine(fixture.Session, "processing", ImportedWorkRetentionReceipt.FileName);
        await using (var held = new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(ImportedWorkResumeCoordinator.Outcome.Deferred, (await fixture.Prepare(null, null, DateTimeOffset.UtcNow)).Outcome);
        await File.WriteAllTextAsync(marker, "{");
        Assert.Equal(ImportedWorkResumeCoordinator.Outcome.Review, (await fixture.Prepare(null, null, DateTimeOffset.UtcNow)).Outcome);
        Assert.Null((await fixture.Store.LoadAsync(fixture.ManifestPath)).ImportedWorkResume);
    }

    [Fact]
    public async Task RequestWaitsForSourceExpiryLockBeforeBecomingDurable()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = AppDataPaths.PushTestAppRoot(Path.Combine(fixture.Root, "app"));
        var sourceManifest = Path.Combine(fixture.Work, "source", "manifest.json");
        await using (var expiry = MeetingArtifactMutationLock.TryAcquire(sourceManifest))
        {
            Assert.NotNull(expiry);
            Assert.Equal(ImportedWorkResumeCoordinator.Outcome.Deferred,
                (await fixture.Prepare(null, null, DateTimeOffset.UtcNow)).Outcome);
            Assert.Null((await fixture.Store.LoadAsync(fixture.ManifestPath)).ImportedWorkResume);
        }
        Assert.Equal(ImportedWorkResumeCoordinator.Outcome.Ready,
            (await fixture.Prepare(null, null, DateTimeOffset.UtcNow)).Outcome);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(sourceManifest)!, ".imported-work-ref-*.json"));
    }

    [Fact]
    public async Task VerifiedStageStillWorksIfSourceExpiredAfterReceiptWasWritten()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = AppDataPaths.PushTestAppRoot(Path.Combine(fixture.Root, "app"));
        var stage = Path.Combine(fixture.Session, "processing", "imported-source.wav");
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(1024);
        await File.WriteAllBytesAsync(stage, bytes);
        var marker = Path.Combine(Path.GetDirectoryName(stage)!, ImportedWorkRetentionReceipt.FileName);
        ImportedWorkRetentionReceipt receipt;
        await using (var read = await ImportedWorkRetentionJournal.TryOpenAsync(fixture.Session, default))
            receipt = read!.Receipt with { Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
                LastWriteUtcTicks = File.GetLastWriteTimeUtc(stage).Ticks };
        File.Delete(marker);
        await using (var held = await ImportedWorkRetentionJournal.TryCreateAsync(fixture.Session, receipt, () => { }, default))
            Assert.NotNull(held);
        File.Delete(Path.Combine(fixture.Audio, "source.wav"));
        File.Delete(Path.Combine(fixture.Work, "source", "manifest.json"));
        Assert.Equal(ImportedWorkResumeCoordinator.Outcome.Ready,
            (await fixture.Prepare(null, null, DateTimeOffset.UtcNow)).Outcome);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(stage));
    }

    [Fact]
    public async Task SourceReferenceSharingConflictIsRetryable()
    {
        using var fixture = await Fixture.CreateAsync();
        using var appRoot = AppDataPaths.PushTestAppRoot(Path.Combine(fixture.Root, "app"));
        Assert.Equal(ImportedWorkResumeCoordinator.Outcome.Ready,
            (await fixture.Prepare(null, null, DateTimeOffset.UtcNow)).Outcome);
        var manifest = await fixture.Store.LoadAsync(fixture.ManifestPath);
        await fixture.Store.SaveAsync(manifest with { ImportedWorkResume = null }, fixture.ManifestPath);
        var reference = Assert.Single(Directory.GetFiles(Path.Combine(fixture.Work, "source"), ".imported-work-ref-*.json"));
        await using (var held = new FileStream(reference, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(ImportedWorkResumeCoordinator.Outcome.Deferred,
                (await fixture.Prepare(null, null, DateTimeOffset.UtcNow)).Outcome);
        Assert.Equal(ImportedWorkResumeCoordinator.Outcome.Ready,
            (await fixture.Prepare(null, null, DateTimeOffset.UtcNow)).Outcome);
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly string Root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        internal string Work => Path.Combine(Root, "work");
        internal string Session => Path.Combine(Work, "import");
        internal string Audio => Path.Combine(Root, "audio");
        internal string ManifestPath => Path.Combine(Session, "manifest.json");
        internal Guid Intent { get; } = Guid.NewGuid();
        internal SessionManifestStore Store { get; } = new(new ArtifactPathBuilder());

        internal static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
            Directory.CreateDirectory(Path.Combine(fixture.Session, "processing"));
            Directory.CreateDirectory(fixture.Audio);
            Directory.CreateDirectory(Path.Combine(fixture.Work, "source"));
            var source = Path.Combine(fixture.Audio, "source.wav");
            await File.WriteAllBytesAsync(source, new byte[1024]);
            await fixture.Store.SaveAsync(new MeetingSessionManifest { SessionId = "source", State = SessionState.Published },
                Path.Combine(fixture.Work, "source", "manifest.json"));
            var stage = Path.Combine(fixture.Session, "processing", "imported-source.wav");
            var job = new ExternalAudioImportJob { JobId = Guid.NewGuid(), SessionId = "import",
                StagedWorkIdentity = Path.Combine("processing", "imported-source.wav"), State = ExternalAudioImportJobState.Queued,
                Source = ExternalAudioImportSourceObservation.Create(source, "source.wav", ExternalAudioImportMethod.FilePicker,
                    1024, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow) };
            await fixture.Store.SaveAsync(new MeetingSessionManifest { SessionId = "import", State = SessionState.Queued,
                ImportedSourceAudio = new ImportedSourceAudioInfo(source, 1024, DateTimeOffset.UtcNow,
                    "source.wav", ExternalAudioImportMethod.FilePicker, null, sourceRetained: true) }, fixture.ManifestPath);
            await new ExternalAudioImportJobStore(Path.Combine(fixture.Session, "import-job.json")).SaveAsync(job);
            var receipt = new ImportedWorkRetentionReceipt(1, fixture.Intent, job.JobId, "import", "source",
                Path.Combine(fixture.Work, "source", "manifest.json"), source, stage,
                "12345678:0123456789ABCDEF", new string('A', 64), 1024,
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks);
            await using var held = await ImportedWorkRetentionJournal.TryCreateAsync(fixture.Session, receipt, () => { }, default);
            Assert.NotNull(held);
            return fixture;
        }

        internal Task<ImportedWorkResumeCoordinator.Result> Prepare(Guid? id, string? revision, DateTimeOffset now) =>
            ImportedWorkResumeCoordinator.PrepareAsync(Store, ManifestPath, new AppConfig { WorkDir = Work, AudioOutputDir = Audio },
                ImportedWorkResumeStage.Transcript, id, revision, now, default);
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
}
