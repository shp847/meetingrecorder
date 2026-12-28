using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class ImportedCloudHydrationIntentTests
{
    [Fact]
    public void ImportFailureDiagnosticDoesNotExposeExceptionMessages()
    {
        var error = new IOException("private meeting and path", new System.ComponentModel.Win32Exception(32));
        var diagnostic = PublishedSessionCleanupCycle.DescribeImportFailure("cloud-source-open", error);
        Assert.StartsWith("import-work-error-cloud-source-open-IOException-", diagnostic);
        Assert.EndsWith("-32", diagnostic);
        Assert.DoesNotContain("private", diagnostic, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AmbiguousCatalogReportsOnlyTheAdmissionPhase()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var catalog = await fixture.CreateCatalogAsync();
        string? phase = null;
        Assert.Equal(ImportedCloudHydrationAdmission.Outcome.Review,
            await fixture.AdmitAsync([catalog[0], catalog[0]], checkpoint: point => phase = point));
        Assert.Equal("source-catalog", phase);
        Assert.False(File.Exists(fixture.IntentPath));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.Stage));
    }

    [Fact]
    public async Task IntentIsDurableAndNeverOverwritesDifferentLinkage()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var record = fixture.Record();
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Created, await fixture.BeginAsync(record));
        var bytes = await File.ReadAllBytesAsync(fixture.IntentPath);
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Existing, await fixture.BeginAsync(record with { InitialAllocatedBytes = 8192 }));
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Review, await fixture.BeginAsync(record with { SourceLastWriteUtcTicks = record.SourceLastWriteUtcTicks + 1 }));
        var changed = record with { SourceIdentity = "00000001:0000000000000002" };
        changed = changed with { Intent = ImportedCloudHydrationIntent.IntentFor(changed.JobId, changed.ImportSessionId, changed.SourcePath, changed.SourceIdentity) };
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Review, await fixture.BeginAsync(changed));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(fixture.IntentPath));
        var opened = await ImportedCloudHydrationIntent.OpenAsync(fixture.ImportRoot, fixture.Config, CancellationToken.None);
        Assert.Equal(ImportedCloudHydrationIntent.OpenState.Ready, opened.State);
        await using var lease = opened.Held!;
        Assert.Equal(record.InitialAllocatedBytes, lease.Record.InitialAllocatedBytes);
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.Stage));
    }

    [Fact]
    public void UnpinAloneDoesNotMeanDiskSpaceWasReturned()
    {
        using var fixture = new Fixture();
        var record = fixture.RecordForIdentity("00000001:0000000000000001");
        var baseline = record.InitialAllocatedBytes;
        Assert.Equal(ImportedCloudHydrationIntent.SettleState.Waiting, ImportedCloudHydrationIntent.Assess(record,
            new(true, true, false, true, baseline + ImportedCloudHydrationIntent.AllocationSlack + 1)));
        Assert.Equal(ImportedCloudHydrationIntent.SettleState.Settled, ImportedCloudHydrationIntent.Assess(record,
            new(true, true, false, true, baseline + ImportedCloudHydrationIntent.AllocationSlack)));
        Assert.Equal(ImportedCloudHydrationIntent.SettleState.UserPinned, ImportedCloudHydrationIntent.Assess(record,
            new(true, true, true, false, baseline + 90_000)));
        Assert.Equal(ImportedCloudHydrationIntent.SettleState.Waiting, ImportedCloudHydrationIntent.Assess(record,
            new(false, true, false, true, baseline)));
        Assert.Equal(ImportedCloudHydrationIntent.SettleState.Waiting, ImportedCloudHydrationIntent.Assess(record,
            new(true, false, false, true, baseline)));
        Assert.Equal(ImportedCloudHydrationIntent.SettleState.Waiting, ImportedCloudHydrationIntent.Assess(record,
            new(true, true, true, true, baseline)));
        Assert.True(ImportedCloudHydrationIntent.ShouldRetryExistingUnpin(record,
            new(true, true, false, true, baseline + ImportedCloudHydrationIntent.AllocationSlack + 1)));
        Assert.False(ImportedCloudHydrationIntent.ShouldRetryExistingUnpin(record,
            new(true, true, true, false, baseline + 100_000)));
        Assert.False(ImportedCloudHydrationIntent.ShouldRetryExistingUnpin(record,
            new(false, true, false, true, baseline + 100_000)));
        Assert.False(ImportedCloudHydrationIntent.ShouldRetryExistingUnpin(record,
            new(true, true, false, true, baseline + ImportedCloudHydrationIntent.AllocationSlack)));
    }

    [Fact]
    public async Task SettlementRechecksHoldsAndLinkageAndKeepsIntentUntilCallerRetiresIt()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var record = fixture.Record();
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Created, await fixture.BeginAsync(record));
        var opened = await ImportedCloudHydrationIntent.OpenAsync(fixture.ImportRoot, fixture.Config, CancellationToken.None);
        await using var intent = opened.Held!;
        await using var reference = await ImportedWorkSourceReference.EnsureCloudIntentAsync(intent, fixture.Config, CancellationToken.None);
        Assert.NotNull(reference);
        var gateResult = await ImportedCloudHydrationGate.BeginAsync(fixture.Config, intent, reference, () => { }, CancellationToken.None);
        Assert.Equal(ImportedCloudHydrationGate.State.Created, gateResult.Status);
        await using var gate = gateResult.Held!;
        var called = 0;
        Task<bool> Valid(ImportedCloudHydrationIntent.Record _, CancellationToken __) => Task.FromResult(true);
        Task<ImportedCloudHydrationIntent.Observation> Observe(ImportedCloudHydrationIntent.Record _, CancellationToken __)
        { called++; return Task.FromResult(new ImportedCloudHydrationIntent.Observation(true, true, false, true, record.InitialAllocatedBytes)); }
        Assert.Equal(ImportedCloudHydrationIntent.SettleState.Waiting,
            await ImportedCloudHydrationIntent.SettleAsync(intent, gate, reference, () => true, Valid, Observe, CancellationToken.None));
        Assert.Equal(0, called);
        var checks = 0;
        Task<bool> Changed(ImportedCloudHydrationIntent.Record _, CancellationToken __) => Task.FromResult(++checks == 1);
        Assert.Equal(ImportedCloudHydrationIntent.SettleState.Waiting,
            await ImportedCloudHydrationIntent.SettleAsync(intent, gate, reference, () => false, Changed, Observe, CancellationToken.None));
        Assert.True(File.Exists(fixture.IntentPath));
        Assert.Equal(ImportedCloudHydrationIntent.SettleState.Settled,
            await ImportedCloudHydrationIntent.SettleAsync(intent, gate, reference, () => false, Valid, Observe, CancellationToken.None));
        Assert.True(File.Exists(fixture.IntentPath));
        Assert.Equal(ImportedCloudHydrationIntent.SettleState.UserPinned,
            await ImportedCloudHydrationIntent.SettleAsync(intent, gate, reference, () => false, Valid,
                (_, _) => Task.FromResult(new ImportedCloudHydrationIntent.Observation(true, true, true, false, 100_000)), CancellationToken.None));
        Assert.True(File.Exists(fixture.IntentPath));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.Stage));
    }

    [Fact]
    public async Task PendingCloudIntentProtectsSourceFromExpiry()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var record = fixture.Record();
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Created, await fixture.BeginAsync(record));
        var opened = await ImportedCloudHydrationIntent.OpenAsync(fixture.ImportRoot, fixture.Config, CancellationToken.None);
        Assert.Equal(ImportedCloudHydrationIntent.OpenState.Ready, opened.State);
        await using (var intent = opened.Held!)
        {
            await using (var reference = await ImportedWorkSourceReference.EnsureCloudIntentAsync(intent, fixture.Config, CancellationToken.None))
                Assert.NotNull(reference);
            Assert.True(await ImportedWorkSourceReference.HasActiveAsync(fixture.Store, fixture.SourceManifest, "source-id", fixture.Config, CancellationToken.None));
            intent.Retire(); // Synthetic fixture models a separately verified settlement.
        }
        Assert.False(await ImportedWorkSourceReference.HasActiveAsync(fixture.Store, fixture.SourceManifest, "source-id", fixture.Config, CancellationToken.None));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.Stage));
    }

    [Fact]
    public async Task CorruptIntentRemainsAndBlocksAnExistingSourceReference()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var record = fixture.Record();
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Created, await fixture.BeginAsync(record));
        var opened = await ImportedCloudHydrationIntent.OpenAsync(fixture.ImportRoot, fixture.Config, CancellationToken.None);
        await using (var intent = opened.Held!)
        await using (var reference = await ImportedWorkSourceReference.EnsureCloudIntentAsync(intent, fixture.Config, CancellationToken.None))
            Assert.NotNull(reference);
        await File.WriteAllTextAsync(fixture.IntentPath, "{\"Version\":1,\"Version\":1}");
        Assert.Equal(ImportedCloudHydrationIntent.OpenState.Review,
            (await ImportedCloudHydrationIntent.OpenAsync(fixture.ImportRoot, fixture.Config, CancellationToken.None)).State);
        Assert.True(await ImportedWorkSourceReference.HasActiveAsync(fixture.Store, fixture.SourceManifest, "source-id", fixture.Config, CancellationToken.None));
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Review, await fixture.BeginAsync(record));
        Assert.Equal("{\"Version\":1,\"Version\":1}", await File.ReadAllTextAsync(fixture.IntentPath));
    }

    [Fact]
    public async Task InterruptedIntentPublicationCanResumeWithoutChangingAudio()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var record = fixture.Record();
        var before = await File.ReadAllBytesAsync(fixture.Stage);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImportedCloudHydrationIntent.BeginAsync(fixture.ImportRoot,
            fixture.Config, record, () => { }, CancellationToken.None,
            checkpoint: point => { if (point == "before-commit") throw new OperationCanceledException(); }));
        Assert.False(File.Exists(fixture.IntentPath));
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Created, await fixture.BeginAsync(record));
        Assert.Equal(before, await File.ReadAllBytesAsync(fixture.Stage));
        Assert.True(File.Exists(fixture.Source));
    }

    [Fact]
    public async Task OutsideSourceOrFalseInitialPinIsNotAccepted()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var record = fixture.Record();
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Review, await fixture.BeginAsync(record with { InitiallyUnpinned = false }));
        var outside = Path.Combine(fixture.Root, "outside.wav");
        var invalid = record with { SourcePath = outside, Intent = ImportedCloudHydrationIntent.IntentFor(record.JobId, record.ImportSessionId, outside, record.SourceIdentity) };
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Review, await fixture.BeginAsync(invalid));
        Assert.False(File.Exists(fixture.IntentPath));
    }

    [Fact]
    public async Task GlobalGateRequiresHeldIntentAndMatchingSourceReference()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var record = fixture.Record();
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Created, await fixture.BeginAsync(record));
        var opened = await ImportedCloudHydrationIntent.OpenAsync(fixture.ImportRoot, fixture.Config, CancellationToken.None);
        await using var intent = opened.Held!;
        var unrelatedPath = Path.Combine(fixture.SourceRoot, "unrelated.json");
        await File.WriteAllTextAsync(unrelatedPath, "{}");
        await using (var unrelated = ImportedWorkReceiptLease.Open(unrelatedPath, fixture.SourceRoot))
            Assert.Equal(ImportedCloudHydrationGate.State.Review,
                (await ImportedCloudHydrationGate.BeginAsync(fixture.Config, intent, unrelated, () => { }, CancellationToken.None)).Status);
        Assert.False(File.Exists(fixture.GatePath));
        await using var reference = await ImportedWorkSourceReference.EnsureCloudIntentAsync(intent, fixture.Config, CancellationToken.None);
        Assert.NotNull(reference);
        var result = await ImportedCloudHydrationGate.BeginAsync(fixture.Config, intent, reference, () => { }, CancellationToken.None);
        Assert.Equal(ImportedCloudHydrationGate.State.Created, result.Status);
        await using (var gate = result.Held!)
        {
            Assert.True(ImportedCloudHydrationGate.Reconcile(fixture.Config, gate, () => { }));
            Assert.Equal(record, gate.Record);
        }
        var resumed = await ImportedCloudHydrationGate.OpenAsync(fixture.Config, CancellationToken.None);
        Assert.Equal(ImportedCloudHydrationGate.State.Existing, resumed.Status);
        await using (var gate = resumed.Held!) Assert.Equal(record, gate.Record);
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.Stage));
    }

    [Fact]
    public async Task ConflictingGlobalGateIsNeverOverwritten()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var record = fixture.Record();
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Created, await fixture.BeginAsync(record));
        var opened = await ImportedCloudHydrationIntent.OpenAsync(fixture.ImportRoot, fixture.Config, CancellationToken.None);
        await using var intent = opened.Held!;
        await using var reference = await ImportedWorkSourceReference.EnsureCloudIntentAsync(intent, fixture.Config, CancellationToken.None);
        Assert.NotNull(reference);
        var differentJob = Guid.NewGuid();
        var other = record with { JobId = differentJob, Intent = ImportedCloudHydrationIntent.IntentFor(differentJob,
            record.ImportSessionId, record.SourcePath, record.SourceIdentity) };
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(other);
        await File.WriteAllBytesAsync(fixture.GatePath, bytes);
        Assert.Equal(ImportedCloudHydrationGate.State.Busy,
            (await ImportedCloudHydrationGate.BeginAsync(fixture.Config, intent, reference, () => { }, CancellationToken.None)).Status);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(fixture.GatePath));
        await File.WriteAllTextAsync(fixture.GatePath, "user data");
        Assert.Equal(ImportedCloudHydrationGate.State.Review,
            (await ImportedCloudHydrationGate.BeginAsync(fixture.Config, intent, reference, () => { }, CancellationToken.None)).Status);
        Assert.Equal("user data", await File.ReadAllTextAsync(fixture.GatePath));
    }

    [Fact]
    public async Task FileAppearingDuringGateCommitIsPreserved()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Created, await fixture.BeginAsync(fixture.Record()));
        var opened = await ImportedCloudHydrationIntent.OpenAsync(fixture.ImportRoot, fixture.Config, CancellationToken.None);
        await using var intent = opened.Held!;
        await using var reference = await ImportedWorkSourceReference.EnsureCloudIntentAsync(intent, fixture.Config, CancellationToken.None);
        Assert.NotNull(reference);
        var result = await ImportedCloudHydrationGate.BeginAsync(fixture.Config, intent, reference, () => { }, CancellationToken.None,
            checkpoint: point => { if (point == "before-commit") File.WriteAllText(fixture.GatePath, "existing user data"); });
        Assert.Equal(ImportedCloudHydrationGate.State.Unavailable, result.Status);
        Assert.Equal("existing user data", await File.ReadAllTextAsync(fixture.GatePath));
        Assert.True(File.Exists(fixture.IntentPath));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.Stage));
    }

    [Fact]
    public async Task GlobalGateProtectsSourceEvenIfLocalIntentDisappears()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Created, await fixture.BeginAsync(fixture.Record()));
        var opened = await ImportedCloudHydrationIntent.OpenAsync(fixture.ImportRoot, fixture.Config, CancellationToken.None);
        await using var intent = opened.Held!;
        await using var reference = await ImportedWorkSourceReference.EnsureCloudIntentAsync(intent, fixture.Config, CancellationToken.None);
        Assert.NotNull(reference);
        var started = await ImportedCloudHydrationGate.BeginAsync(fixture.Config, intent, reference, () => { }, CancellationToken.None);
        Assert.Equal(ImportedCloudHydrationGate.State.Created, started.Status);
        await using (var gate = started.Held!)
        {
            intent.Retire(); // Synthetic fixture models a missing local marker.
            await intent.DisposeAsync();
            Assert.True(await ImportedWorkSourceReference.HasActiveAsync(fixture.Store, fixture.SourceManifest, "source-id", fixture.Config, CancellationToken.None));
        }
        await reference.DisposeAsync();
        Assert.False(File.Exists(fixture.IntentPath));
        Assert.True(await ImportedWorkSourceReference.HasActiveAsync(fixture.Store, fixture.SourceManifest, "source-id", fixture.Config, CancellationToken.None));
        var active = await ImportedCloudHydrationGate.OpenAsync(fixture.Config, CancellationToken.None);
        await using (var gate = active.Held!) gate.Retire(); // Synthetic settled fixture only.
        Assert.False(await ImportedWorkSourceReference.HasActiveAsync(fixture.Store, fixture.SourceManifest, "source-id", fixture.Config, CancellationToken.None));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.Stage));
    }

    [Fact]
    public async Task DamagedGlobalGateBlocksSourceExpiryForReview()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        await File.WriteAllTextAsync(fixture.GatePath, "damaged user data");
        Assert.True(await ImportedWorkSourceReference.HasActiveAsync(fixture.Store, fixture.SourceManifest, "source-id", fixture.Config, CancellationToken.None));
        Assert.Equal("damaged user data", await File.ReadAllTextAsync(fixture.GatePath));
        Assert.True(File.Exists(fixture.Source));
    }

    [Fact]
    public async Task RecoveryWaitsForAllocationOrHonorsALaterUserPin()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        await fixture.PrepareGateAsync();
        var initial = fixture.Record().InitialAllocatedBytes;
        var waiting = await ImportedCloudHydrationRecovery.RecoverGlobalAsync(fixture.Store, fixture.Config, () => true, CancellationToken.None,
            (_, _) => Task.FromResult(new ImportedCloudHydrationIntent.Observation(true, true, false, true,
                initial + ImportedCloudHydrationIntent.AllocationSlack + 1)), () => false);
        Assert.Equal(ImportedCloudHydrationRecovery.Outcome.Waiting, waiting);
        Assert.True(File.Exists(fixture.GatePath));
        Assert.True(File.Exists(fixture.IntentPath));
        var changedBeforeRetirement = await ImportedCloudHydrationRecovery.RecoverGlobalAsync(fixture.Store, fixture.Config, () => true, CancellationToken.None,
            (_, _) => Task.FromResult(new ImportedCloudHydrationIntent.Observation(true, true, false, true, initial)), () => false,
            finalGuard: _ => new FakeSettlement(new(true, true, false, true, initial + ImportedCloudHydrationIntent.AllocationSlack + 1)));
        Assert.Equal(ImportedCloudHydrationRecovery.Outcome.Waiting, changedBeforeRetirement);
        Assert.True(File.Exists(fixture.GatePath));
        Assert.True(File.Exists(fixture.IntentPath));
        var pinned = await ImportedCloudHydrationRecovery.RecoverGlobalAsync(fixture.Store, fixture.Config, () => true, CancellationToken.None,
            (_, _) => Task.FromResult(new ImportedCloudHydrationIntent.Observation(true, true, true, false, 100_000)), () => false,
            finalGuard: _ => new FakeSettlement(new(true, true, true, false, 100_000)));
        Assert.Equal(ImportedCloudHydrationRecovery.Outcome.UserPinned, pinned);
        Assert.False(File.Exists(fixture.GatePath));
        Assert.False(File.Exists(fixture.IntentPath));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.Stage));
    }

    [Fact]
    public async Task RecoveryDoesNotChangeCloudStateWhileHeldOrJobLinkChanges()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        await fixture.PrepareGateAsync();
        var called = 0;
        Task<ImportedCloudHydrationIntent.Observation> Observe(ImportedCloudHydrationIntent.Record _, CancellationToken __)
        { called++; return Task.FromResult(new ImportedCloudHydrationIntent.Observation(true, true, false, true, 0)); }
        var hold = Path.Combine(fixture.ImportRoot, "keep-audio");
        await File.WriteAllTextAsync(hold, "keep");
        Assert.Equal(ImportedCloudHydrationRecovery.Outcome.Waiting,
            await ImportedCloudHydrationRecovery.RecoverGlobalAsync(fixture.Store, fixture.Config, () => true, CancellationToken.None, Observe, () => false));
        File.Delete(hold);
        var jobStore = new ExternalAudioImportJobStore(Path.Combine(fixture.ImportRoot, "import-job.json"));
        var loaded = await jobStore.LoadAsync();
        await jobStore.SaveAsync(loaded.Job! with { JobId = Guid.NewGuid() });
        Assert.Equal(ImportedCloudHydrationRecovery.Outcome.Review,
            await ImportedCloudHydrationRecovery.RecoverGlobalAsync(fixture.Store, fixture.Config, () => true, CancellationToken.None, Observe, () => false));
        Assert.Equal(0, called);
        Assert.True(File.Exists(fixture.IntentPath));
        Assert.True(File.Exists(fixture.GatePath));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.Stage));
    }

    [Fact]
    public async Task OrphanIntentAndInterruptedGateRetirementCanResume()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        Assert.Equal(ImportedCloudHydrationIntent.BeginState.Created, await fixture.BeginAsync(fixture.Record()));
        Task<ImportedCloudHydrationIntent.Observation> Observe(ImportedCloudHydrationIntent.Record _, CancellationToken __) =>
            Task.FromResult(new ImportedCloudHydrationIntent.Observation(true, true, false, true, 0));
        var interrupted = await ImportedCloudHydrationRecovery.RecoverOrphanAsync(fixture.Store, fixture.Config, fixture.ImportManifest,
            () => true, CancellationToken.None, Observe, () => false,
            point => { if (point == "gate-retired") throw new IOException("synthetic interruption"); },
            _ => new FakeSettlement(new(true, true, false, true, 0)));
        Assert.Equal(ImportedCloudHydrationRecovery.Outcome.Waiting, interrupted);
        Assert.False(File.Exists(fixture.GatePath));
        Assert.True(File.Exists(fixture.IntentPath));
        var resumed = await ImportedCloudHydrationRecovery.RecoverOrphanAsync(fixture.Store, fixture.Config, fixture.ImportManifest,
            () => true, CancellationToken.None, Observe, () => false, finalGuard: _ => new FakeSettlement(new(true, true, false, true, 0)));
        Assert.Equal(ImportedCloudHydrationRecovery.Outcome.Settled, resumed);
        Assert.False(File.Exists(fixture.GatePath));
        Assert.False(File.Exists(fixture.IntentPath));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.Stage));
    }

    [Theory]
    [InlineData("intent-created")]
    [InlineData("gate-created")]
    public async Task InterruptedAdmissionCanSettleWithoutReadingOrRemovingAudio(string point)
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var catalog = await fixture.CreateCatalogAsync();
        Assert.Equal(ImportedCloudHydrationAdmission.Outcome.Deferred, await fixture.AdmitAsync(catalog, checkpoint: current =>
        {
            if (current == point) throw new IOException("Synthetic interruption");
        }));
        Assert.True(File.Exists(fixture.IntentPath));
        Assert.Equal(point == "gate-created", File.Exists(fixture.GatePath));
        Task<ImportedCloudHydrationIntent.Observation> Observe(ImportedCloudHydrationIntent.Record _, CancellationToken __) =>
            Task.FromResult(new ImportedCloudHydrationIntent.Observation(true, true, false, true, 0));
        var result = point == "gate-created"
            ? await ImportedCloudHydrationRecovery.RecoverGlobalAsync(fixture.Store, fixture.Config, () => true, CancellationToken.None,
                Observe, () => false, finalGuard: _ => new FakeSettlement(new(true, true, false, true, 0)))
            : await ImportedCloudHydrationRecovery.RecoverOrphanAsync(fixture.Store, fixture.Config, fixture.ImportManifest, () => true,
                CancellationToken.None, Observe, () => false, finalGuard: _ => new FakeSettlement(new(true, true, false, true, 0)));
        Assert.Equal(ImportedCloudHydrationRecovery.Outcome.Settled, result);
        Assert.False(File.Exists(fixture.GatePath));
        Assert.False(File.Exists(fixture.IntentPath));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.Stage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloudComparisonReclaimsOnlyWithRestorableProof(bool different)
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        if (different)
        {
            var changed = await File.ReadAllBytesAsync(fixture.Stage);
            changed[500] = 1;
            await File.WriteAllBytesAsync(fixture.Stage, changed);
        }
        var expectedStage = await File.ReadAllBytesAsync(fixture.Stage);
        var expectedSource = await File.ReadAllBytesAsync(fixture.Source);
        var catalog = await fixture.CreateCatalogAsync();
        Assert.Equal(ImportedCloudHydrationAdmission.Outcome.Ready, await fixture.AdmitAsync(catalog));
        await using (var execution = await ImportedCloudHydrationExecution.OpenAsync(fixture.Config, fixture.ImportManifest, CancellationToken.None))
        {
            Assert.NotNull(execution);
            Assert.True(await fixture.CompareAsync(catalog, execution!) > 0);
        }
        Assert.False(File.Exists(fixture.Stage));
        Assert.Equal(expectedSource, await File.ReadAllBytesAsync(fixture.Source));
        await using var journal = await ImportedWorkRetentionJournal.TryOpenAsync(fixture.ImportRoot, CancellationToken.None);
        Assert.NotNull(journal);
        Assert.Equal(different ? 2 : 1, journal!.Receipt.Version);
        if (different)
        {
            await using var delta = ImportedWorkReceiptLease.Open(Path.Combine(fixture.ImportRoot, "processing",
                $".import-delta-{journal.Receipt.Intent:N}.bin"), fixture.ImportRoot);
            await using var original = File.OpenRead(fixture.Source);
            await ImportedWorkRestager.RestoreDifferenceAsync(journal.Receipt, original, delta.Content,
                fixture.Stage, () => { }, CancellationToken.None);
            Assert.Equal(expectedStage, await File.ReadAllBytesAsync(fixture.Stage));
        }
        Assert.True(File.Exists(fixture.GatePath));
        Assert.True(File.Exists(fixture.IntentPath));
    }

    [Fact]
    public async Task CloudComparisonStopsBeforeDeletionIfNetworkChanges()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var catalog = await fixture.CreateCatalogAsync();
        Assert.Equal(ImportedCloudHydrationAdmission.Outcome.Ready, await fixture.AdmitAsync(catalog));
        var online = true;
        string? failurePhase = null;
        await using var execution = await ImportedCloudHydrationExecution.OpenAsync(fixture.Config, fixture.ImportManifest, CancellationToken.None);
        Assert.NotNull(execution);
        await Assert.ThrowsAsync<IOException>(() => fixture.CompareAsync(catalog, execution!, () => online,
            point => { if (point == "receipt") online = false; if (point.StartsWith("proof-")) failurePhase = point; }));
        Assert.Equal("proof-network", failurePhase);
        Assert.True(File.Exists(fixture.Stage));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.GatePath));
        Assert.True(File.Exists(fixture.IntentPath));
    }

    [Fact]
    public async Task CloudComparisonContinuesWhenHydrationClearsUnpinnedFlag()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var catalog = await fixture.CreateCatalogAsync();
        Assert.Equal(ImportedCloudHydrationAdmission.Outcome.Ready, await fixture.AdmitAsync(catalog));
        var unspecified = false;
        await using var execution = await ImportedCloudHydrationExecution.OpenAsync(fixture.Config, fixture.ImportManifest, CancellationToken.None);
        Assert.NotNull(execution);
        Assert.True(await fixture.CompareAsync(catalog, execution!, checkpoint: point =>
        {
            if (point == "comparison") unspecified = true;
        }, unspecified: () => unspecified) > 0);
        Assert.False(File.Exists(fixture.Stage));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.IntentPath));
        Assert.True(File.Exists(fixture.GatePath));
    }

    [Theory]
    [InlineData("pin")]
    [InlineData("unavailable")]
    [InlineData("reserve")]
    [InlineData("hold")]
    public async Task CloudComparisonRechecksSafetyImmediatelyBeforeDeletion(string change)
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var catalog = await fixture.CreateCatalogAsync();
        Assert.Equal(ImportedCloudHydrationAdmission.Outcome.Ready, await fixture.AdmitAsync(catalog));
        var changed = false;
        var unspecified = false;
        await using var execution = await ImportedCloudHydrationExecution.OpenAsync(fixture.Config, fixture.ImportManifest, CancellationToken.None);
        Assert.NotNull(execution);
        await Assert.ThrowsAsync<IOException>(() => fixture.CompareAsync(catalog, execution!, checkpoint: point =>
        {
            if (point == "comparison") unspecified = true;
            if (point != "receipt") return;
            changed = true;
            if (change == "hold") File.WriteAllText(Path.Combine(fixture.ImportRoot, "keep-audio"), "hold");
        }, pinned: () => changed && change == "pin", free: () => changed && change == "reserve" ? 0 : long.MaxValue,
            unspecified: () => unspecified, unavailable: () => changed && change == "unavailable"));
        Assert.True(File.Exists(fixture.Stage));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.GatePath));
        Assert.True(File.Exists(fixture.IntentPath));
    }

    [Fact]
    public async Task ExecutionRequiresMatchingGateIntentAndExistingReference()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        await fixture.PrepareGateAsync();
        await using (var execution = await ImportedCloudHydrationExecution.OpenAsync(fixture.Config, fixture.ImportManifest, CancellationToken.None))
        {
            Assert.NotNull(execution);
            Assert.True(execution.IsHeld);
            Assert.Null(await ImportedCloudHydrationExecution.OpenAsync(fixture.Config, fixture.ImportManifest, CancellationToken.None));
        }
        var reference = Assert.Single(Directory.GetFiles(fixture.SourceRoot, ".imported-work-ref-*.json"));
        File.Delete(reference); // Only the synthetic test fixture.
        Assert.Null(await ImportedCloudHydrationExecution.OpenAsync(fixture.Config, fixture.ImportManifest, CancellationToken.None));
        Assert.True(File.Exists(fixture.GatePath));
        Assert.True(File.Exists(fixture.IntentPath));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(fixture.Stage));
    }

    [Fact]
    public async Task AdmissionRequiresPublishedImportTranscriptWhenPresentAndPreservesAudio()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var catalog = await fixture.CreateCatalogAsync();
        var beforeSource = await File.ReadAllBytesAsync(fixture.Source);
        var beforeStage = await File.ReadAllBytesAsync(fixture.Stage);
        await File.WriteAllTextAsync(catalog[1].ReadyMarkerPath!, "not ready");
        Assert.Equal(ImportedCloudHydrationAdmission.Outcome.Deferred, await fixture.AdmitAsync(catalog));
        Assert.False(File.Exists(fixture.IntentPath));
        await File.WriteAllTextAsync(catalog[1].ReadyMarkerPath!, "ready");
        Assert.Equal(ImportedCloudHydrationAdmission.Outcome.Ready, await fixture.AdmitAsync(catalog));
        Assert.True(File.Exists(fixture.IntentPath));
        Assert.True(File.Exists(fixture.GatePath));
        Assert.Equal(beforeSource, await File.ReadAllBytesAsync(fixture.Source));
        Assert.Equal(beforeStage, await File.ReadAllBytesAsync(fixture.Stage));
    }

    [Fact]
    public async Task LegacySourceProjectionUsesVerifiedSourceTranscript()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var catalog = (await fixture.CreateCatalogAsync()).Take(1).ToArray();
        Assert.Equal(ImportedCloudHydrationAdmission.Outcome.Ready, await fixture.AdmitAsync(catalog));
        await using var execution = await ImportedCloudHydrationExecution.OpenAsync(fixture.Config, fixture.ImportManifest, CancellationToken.None);
        Assert.NotNull(execution);
        Assert.True(await fixture.CompareAsync(catalog, execution!) > 0);
        Assert.False(File.Exists(fixture.Stage));
        Assert.True(File.Exists(fixture.Source));
        Assert.True(File.Exists(catalog[0].JsonPath));
    }

    [Fact]
    public async Task HistoricalTimestampDifferenceDoesNotReplaceCurrentByteProof()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var jobStore = new ExternalAudioImportJobStore(Path.Combine(fixture.ImportRoot, "import-job.json"));
        var job = (await jobStore.LoadAsync()).Job!;
        await jobStore.SaveAsync(job with { Source = job.Source with { SourceLastWriteUtc = job.Source.SourceLastWriteUtc.AddDays(-1) } });
        var manifest = await fixture.Store.LoadAsync(fixture.ImportManifest);
        await fixture.Store.SaveAsync(manifest with { ImportedSourceAudio = manifest.ImportedSourceAudio! with
            { SourceLastWriteUtc = manifest.ImportedSourceAudio.SourceLastWriteUtc.AddDays(-1) } }, fixture.ImportManifest);
        var catalog = (await fixture.CreateCatalogAsync()).Take(1).ToArray();
        Assert.Equal(ImportedCloudHydrationAdmission.Outcome.Ready, await fixture.AdmitAsync(catalog));
        await using var execution = await ImportedCloudHydrationExecution.OpenAsync(fixture.Config, fixture.ImportManifest, CancellationToken.None);
        Assert.NotNull(execution);
        Assert.True(await fixture.CompareAsync(catalog, execution!) > 0);
        await using var journal = await ImportedWorkRetentionJournal.TryOpenAsync(fixture.ImportRoot, CancellationToken.None);
        Assert.NotNull(journal);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(fixture.Source))), journal!.Receipt.Sha256);
    }

    [Theory]
    [InlineData("network")]
    [InlineData("space")]
    [InlineData("pinned")]
    [InlineData("hold")]
    public async Task AdmissionDefersWithoutChangingAudioWhenConditionsAreUnsafe(string condition)
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var catalog = await fixture.CreateCatalogAsync();
        if (condition == "hold") await File.WriteAllTextAsync(Path.Combine(fixture.ImportRoot, "keep-audio"), "hold");
        Assert.Equal(ImportedCloudHydrationAdmission.Outcome.Deferred, await fixture.AdmitAsync(catalog, condition));
        Assert.False(File.Exists(fixture.IntentPath));
        Assert.False(File.Exists(fixture.GatePath));
        Assert.Equal(100_000, new FileInfo(fixture.Source).Length);
        Assert.Equal(100_000, new FileInfo(fixture.Stage).Length);
    }

    [Fact]
    public async Task ChangedSourceAfterAdmissionIsNotReadOrReclaimed()
    {
        using var fixture = new Fixture();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync();
        var catalog = await fixture.CreateCatalogAsync();
        Assert.Equal(ImportedCloudHydrationAdmission.Outcome.Ready, await fixture.AdmitAsync(catalog));
        await using var execution = await ImportedCloudHydrationExecution.OpenAsync(fixture.Config, fixture.ImportManifest, CancellationToken.None);
        Assert.NotNull(execution);
        Assert.Equal(0, await fixture.CompareAsync(catalog, execution!, changedSource: true));
        Assert.True(File.Exists(fixture.Stage));
        Assert.True(File.Exists(fixture.Source));
    }

    private sealed class FakeSource(string identity, long lastWrite, bool pinned, Func<bool>? laterPin = null,
        Func<bool>? unspecified = null, Func<bool>? unavailable = null) : ICloudHydrationSource
    {
        public string Identity => identity;
        public long Length => 100_000;
        public long LastWriteUtcTicks => lastWrite;
        public bool WasUnpinned => !pinned;
        public bool IsCurrentlyUnpinned => !pinned && laterPin?.Invoke() != true && unspecified?.Invoke() != true;
        public bool IsCurrentlyUnpinnedOrUnspecified => !pinned && laterPin?.Invoke() != true && unavailable?.Invoke() != true;
        public bool IsStillSynced() => true;
        public bool TryGetAllocatedBytes(out long bytes) { bytes = 0; return true; }
        public void Dispose() { }
    }

    private sealed class FakeSettlement(ImportedCloudHydrationIntent.Observation observation) : ICloudHydrationSettlementLease
    {
        public ImportedCloudHydrationIntent.Observation Observe() => observation;
        public void Dispose() { }
    }

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "import-cloud-intent-" + Guid.NewGuid().ToString("N"));
        internal string AppRoot => Path.Combine(Root, "app");
        internal string Work => Path.Combine(Root, "work");
        internal string ImportRoot => Path.Combine(Work, "import");
        internal string SourceRoot => Path.Combine(Work, "source");
        internal string ImportManifest => Path.Combine(ImportRoot, "manifest.json");
        internal string SourceManifest => Path.Combine(SourceRoot, "manifest.json");
        internal string Source => Path.Combine(Root, "audio", "source.wav");
        internal string Stage => Path.Combine(ImportRoot, "processing", "imported-source.wav");
        internal string IntentPath => Path.Combine(ImportRoot, "processing", ImportedCloudHydrationIntent.Name);
        internal string GatePath => Path.Combine(Work, ImportedCloudHydrationGate.Name);
        internal string Transcripts => Path.Combine(Root, "transcripts");
        internal AppConfig Config => new() { WorkDir = Work, AudioOutputDir = Path.Combine(Root, "audio"), TranscriptOutputDir = Transcripts };
        internal SessionManifestStore Store { get; private set; } = null!;
        private readonly Guid _job = Guid.NewGuid();
        internal async Task CreateAsync()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Stage)!);
            Directory.CreateDirectory(SourceRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
            await File.WriteAllBytesAsync(Source, new byte[100_000]);
            await File.WriteAllBytesAsync(Stage, new byte[100_000]);
            Store = new SessionManifestStore(new ArtifactPathBuilder());
            var now = DateTimeOffset.UtcNow;
            var sourceLastWrite = new DateTimeOffset(File.GetLastWriteTimeUtc(Source));
            var observation = ExternalAudioImportSourceObservation.Create(Source, "source.wav", ExternalAudioImportMethod.FilePicker,
                100_000, sourceLastWrite, now);
            var job = new ExternalAudioImportJob { JobId = _job, SessionId = "import-id", Source = observation,
                StagedWorkIdentity = Path.Combine("processing", "imported-source.wav"), State = ExternalAudioImportJobState.Published };
            await new ExternalAudioImportJobStore(Path.Combine(ImportRoot, "import-job.json")).SaveAsync(job);
            await Store.SaveAsync(new MeetingSessionManifest { SessionId = "import-id", State = SessionState.Published,
                MergedAudioPath = Stage, ImportedSourceAudio = new ImportedSourceAudioInfo(Source, 100_000, sourceLastWrite,
                    "source.wav", ExternalAudioImportMethod.FilePicker, null, sourceRetained: true) }, ImportManifest);
            await Store.SaveAsync(new MeetingSessionManifest { SessionId = "source-id", State = SessionState.Published }, SourceManifest);
        }
        internal ImportedCloudHydrationIntent.Record Record()
        {
            Assert.True(OneDriveAudioRetention.TryGetFileIdentity(Source, out var identity));
            return RecordForIdentity(identity, File.GetLastWriteTimeUtc(Source).Ticks);
        }
        internal ImportedCloudHydrationIntent.Record RecordForIdentity(string identity, long? lastWriteTicks = null) => new(1,
            ImportedCloudHydrationIntent.IntentFor(_job, "import-id", Source, identity), _job, "import-id", ImportManifest,
            "source-id", SourceManifest, Source, identity, 100_000, lastWriteTicks ?? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks, 4096, true);
        internal Task<ImportedCloudHydrationIntent.BeginState> BeginAsync(ImportedCloudHydrationIntent.Record record) =>
            ImportedCloudHydrationIntent.BeginAsync(ImportRoot, Config, record, () => { }, CancellationToken.None);
        internal async Task<MeetingOutputRecord[]> CreateCatalogAsync()
        {
            Directory.CreateDirectory(Transcripts);
            async Task<MeetingOutputRecord> Output(string id, string manifest, string? audio)
            {
                var markdown = Path.Combine(Transcripts, id + ".md");
                var json = Path.Combine(Transcripts, id + ".json");
                var ready = Path.Combine(Transcripts, id + ".ready");
                await File.WriteAllTextAsync(markdown, "- Session ID: " + id + "\n");
                await File.WriteAllTextAsync(json, "{\"sessionId\":\"" + id + "\",\"segments\":[{\"text\":\"hello\"}]}");
                await File.WriteAllTextAsync(ready, "ready");
                return new MeetingOutputRecord(id, id, DateTimeOffset.UtcNow, default, null, audio, markdown, json, ready,
                    manifest, SessionState.Published, [], false, null);
            }
            return [await Output("source-id", SourceManifest, Source), await Output("import-id", ImportManifest, null)];
        }
        internal Task<ImportedCloudHydrationAdmission.Outcome> AdmitAsync(MeetingOutputRecord[] catalog, string? condition = null,
            Action<string>? checkpoint = null)
        {
            Assert.True(OneDriveAudioRetention.TryGetFileIdentity(Source, out var identity));
            return ImportedCloudHydrationAdmission.TryBeginAsync(Store, ImportManifest, Config, catalog, () => true, CancellationToken.None,
                _ => new FakeSource(identity, File.GetLastWriteTimeUtc(Source).Ticks, condition == "pinned"),
                _ => true, _ => false, () => condition != "network", _ => condition == "space" ? 0 : long.MaxValue, () => false, checkpoint);
        }
        internal Task<long> CompareAsync(MeetingOutputRecord[] catalog, ImportedCloudHydrationExecution execution,
            Func<bool>? online = null, Action<string>? checkpoint = null, bool changedSource = false,
            Func<bool>? pinned = null, Func<long>? free = null, Func<bool>? unspecified = null, Func<bool>? unavailable = null) =>
            ImportedWorkRetentionCleanup.TryReclaimAsync(Store, ImportManifest, Config, catalog, () => true, CancellationToken.None,
                _ => true, _ => new FakeSource(execution.Record.SourceIdentity, execution.Record.SourceLastWriteUtcTicks + (changedSource ? 1 : 0), false, pinned, unspecified, unavailable),
                _ => false, checkpoint, _ => free?.Invoke() ?? long.MaxValue, execution, online ?? (() => true));
        internal async Task PrepareGateAsync()
        {
            Assert.Equal(ImportedCloudHydrationIntent.BeginState.Created, await BeginAsync(Record()));
            var opened = await ImportedCloudHydrationIntent.OpenAsync(ImportRoot, Config, CancellationToken.None);
            await using var intent = opened.Held!;
            await using var reference = await ImportedWorkSourceReference.EnsureCloudIntentAsync(intent, Config, CancellationToken.None);
            Assert.NotNull(reference);
            var result = await ImportedCloudHydrationGate.BeginAsync(Config, intent, reference, () => { }, CancellationToken.None);
            Assert.Equal(ImportedCloudHydrationGate.State.Created, result.Status);
            await using var gate = result.Held!;
        }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
    }
}
