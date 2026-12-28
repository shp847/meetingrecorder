using System.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class UnverifiedImportSnapshotBackupTests
{
    [Fact]
    public async Task CopiesExactlyOnceWithoutTouchingAudioOrSnapshot()
    {
        using var f = await Fixture.CreateAsync();
        using var app = f.Activate();
        var stage = await File.ReadAllBytesAsync(f.Stage);
        var original = await File.ReadAllBytesAsync(f.Snapshot);
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Created, await f.RunAsync());
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.AlreadyPresent, await f.RunAsync());
        var files = Directory.GetFiles(f.Output);
        Assert.Equal(2, files.Length);
        Assert.Equal(original, await File.ReadAllBytesAsync(Assert.Single(files, x => x.EndsWith(".json"))));
        Assert.Contains("Unverified transcript snapshot", await File.ReadAllTextAsync(Assert.Single(files, x => x.EndsWith(".md"))));
        Assert.Equal(stage, await File.ReadAllBytesAsync(f.Stage));
        Assert.Equal(original, await File.ReadAllBytesAsync(f.Snapshot));
        await File.WriteAllTextAsync(Path.Combine(f.Output, "unrelated.md"), "user file");
        var catalog = new MeetingOutputCatalogService(new ArtifactPathBuilder()).ListMeetings(f.Audio, f.Transcripts);
        Assert.Single(catalog);
        Assert.Equal("unrelated", catalog[0].Stem);
    }

    [Fact]
    public async Task EditedOutputIsNeverOverwritten()
    {
        using var f = await Fixture.CreateAsync();
        using var app = f.Activate();
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Created, await f.RunAsync());
        var output = Assert.Single(Directory.GetFiles(f.Output, "*.md"));
        await File.WriteAllTextAsync(output, "user edit");
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Review, await f.RunAsync());
        Assert.Equal("user edit", await File.ReadAllTextAsync(output));
        Assert.True(File.Exists(f.Stage));
    }

    [Fact]
    public async Task InterruptedBetweenFilesResumesWithoutReplacingExistingFile()
    {
        using var f = await Fixture.CreateAsync();
        using var app = f.Activate();
        await Assert.ThrowsAsync<Interrupted>(() => f.RunAsync(point => { if (point == "after-.json") throw new Interrupted(); }));
        var json = Assert.Single(Directory.GetFiles(f.Output));
        var written = await File.ReadAllBytesAsync(json);
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Created, await f.RunAsync());
        Assert.Equal(written, await File.ReadAllBytesAsync(json));
        Assert.Equal(2, Directory.GetFiles(f.Output).Length);
        Assert.True(File.Exists(f.Stage));
    }

    [Fact]
    public async Task HoldsWorkerSourceAndSpaceBlockPublication()
    {
        using var f = await Fixture.CreateAsync();
        using var app = f.Activate();
        await File.WriteAllTextAsync(Path.Combine(f.Session, "keep-audio"), "keep");
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Deferred, await f.RunAsync());
        File.Delete(Path.Combine(f.Session, "keep-audio"));
        using (var worker = MeetingWorkerLifetimeGuard.TryAcquire(f.Manifest))
        {
            Assert.NotNull(worker);
            Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Deferred, await f.RunAsync());
        }
        await File.WriteAllTextAsync(f.Source, "source");
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Deferred, await f.RunAsync());
        File.Delete(f.Source);
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Deferred, await f.RunAsync(free: _ => 0));
        Assert.False(Directory.Exists(f.Output));
        Assert.True(File.Exists(f.Stage));
    }

    [Fact]
    public async Task HoldAppearingImmediatelyBeforeCopyPreventsPublication()
    {
        using var f = await Fixture.CreateAsync();
        using var app = f.Activate();
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Deferred, await f.RunAsync(point =>
        {
            if (point == "before-.json") File.WriteAllText(Path.Combine(f.Session, "keep-audio"), "keep");
        }));
        Assert.Empty(Directory.GetFiles(f.Output));
        Assert.True(File.Exists(f.Stage));
    }

    [Fact]
    public async Task CompetingDestinationIsNeverOverwritten()
    {
        using var f = await Fixture.CreateAsync();
        using var app = f.Activate();
        var sessionHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("import")));
        var snapshotHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(f.Snapshot)));
        var destination = Path.Combine(f.Output, $"import-{sessionHash}-{snapshotHash}.json");
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Deferred, await f.RunAsync(point =>
        {
            if (point == "before-.json") File.WriteAllText(destination, "user file");
        }));
        Assert.Equal("user file", await File.ReadAllTextAsync(destination));
        Assert.True(File.Exists(f.Stage));
    }

    [Fact]
    public async Task SourceReturningDuringAdmissionDefersCopy()
    {
        using var f = await Fixture.CreateAsync();
        using var app = f.Activate();
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Deferred, await f.RunAsync(point =>
        {
            if (point == "before-.json") File.WriteAllText(f.Source, "returned source");
        }));
        Assert.Empty(Directory.GetFiles(f.Output));
        Assert.Equal("returned source", await File.ReadAllTextAsync(f.Source));
        Assert.True(File.Exists(f.Stage));
    }

    [Fact]
    public async Task ChangedSnapshotsHaveBoundedPreservedVersions()
    {
        using var f = await Fixture.CreateAsync();
        using var app = f.Activate();
        var template = await File.ReadAllTextAsync(f.Snapshot);
        for (var i = 0; i < 8; i++)
        {
            await File.WriteAllTextAsync(f.Snapshot, template.Replace("example", "example " + i));
            Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Created, await f.RunAsync());
        }
        await File.WriteAllTextAsync(f.Snapshot, template.Replace("example", "ninth version"));
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Review, await f.RunAsync());
        Assert.Equal(16, Directory.GetFiles(f.Output).Length);
        Assert.True(File.Exists(f.Stage));
    }

    [Fact]
    public async Task GlobalBackupQuotaDefersWithoutRemovingSources()
    {
        using var f = await Fixture.CreateAsync();
        using var app = f.Activate();
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Review, await f.RunAsync(maximumBackupBytes: 1));
        Assert.Empty(Directory.GetFiles(f.Output));
        Assert.True(File.Exists(f.Stage));
        Assert.True(File.Exists(f.Snapshot));
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Created, await f.RunAsync());
    }

    [Fact]
    public async Task FreshInterruptedTemporaryDoesNotAccumulateOnEachPass()
    {
        using var f = await Fixture.CreateAsync();
        using var app = f.Activate();
        await Assert.ThrowsAsync<Interrupted>(() => f.RunAsync(point => { if (point == "temp-.json") throw new Interrupted(); }));
        var temporary = Assert.Single(Directory.GetFiles(f.Output));
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Deferred, await f.RunAsync());
        Assert.Single(Directory.GetFiles(f.Output));
        File.SetCreationTimeUtc(temporary, DateTime.UtcNow.AddDays(-2));
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Created, await f.RunAsync());
        Assert.Equal(2, Directory.GetFiles(f.Output).Length);
        Assert.True(File.Exists(f.Stage));
    }

    [Fact]
    public async Task InterruptedCommitIsRecoveredWithoutReplacingOutput()
    {
        using var f = await Fixture.CreateAsync();
        using var app = f.Activate();
        await Assert.ThrowsAsync<Interrupted>(() => f.RunAsync(point => { if (point == "moved-.json") throw new Interrupted(); }));
        var json = Assert.Single(Directory.GetFiles(f.Output, "*.json"));
        var original = await File.ReadAllBytesAsync(json);
        Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Created, await f.RunAsync());
        Assert.Equal(original, await File.ReadAllBytesAsync(json));
        Assert.Equal(2, Directory.GetFiles(f.Output).Length);
    }

    [Fact]
    public async Task NormalIdleCycleBacksUpAndRevisitsTheImport()
    {
        using var f = await Fixture.CreateAsync();
        using var app = f.Activate();
        var decisions = new List<string>();
        var cycle = new PublishedSessionCleanupCycle(f.Store);
        await cycle.RunAsync(f.Work, f.Audio, () => true, default, 1, f.Config,
            availableFreeBytes: _ => long.MaxValue, cloudDecision: decisions.Add,
            externalWorkerRunning: () => false, unverifiedSnapshotCloud: _ => true);
        Assert.Contains("import-unverified-snapshot-created", decisions);
        Assert.Equal(2, Directory.GetFiles(f.Output).Length);
        Assert.True(File.Exists(f.Stage));
        await cycle.RunAsync(f.Work, f.Audio, () => true, default, 1, f.Config,
            availableFreeBytes: _ => long.MaxValue, externalWorkerRunning: () => false,
            unverifiedSnapshotCloud: _ => true);
        Assert.Equal(2, Directory.GetFiles(f.Output).Length);
        Assert.True(File.Exists(f.Stage));
    }

    [Theory]
    [InlineData("temp-.json")]
    [InlineData("owner-.json")]
    [InlineData("commit-.json")]
    [InlineData("moved-.json")]
    [InlineData("after-.json")]
    public async Task ProcessTerminationResumesWithoutChangingSource(string point)
    {
        using var f = await Fixture.CreateAsync();
        var original = await File.ReadAllBytesAsync(f.Snapshot);
        var audio = await File.ReadAllBytesAsync(f.Stage);
        var ready = Path.Combine(f.Root, "child-ready");
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        var directory = Quote(Path.GetDirectoryName(typeof(UnverifiedImportSnapshotBackupTests).Assembly.Location)!);
        var script = "$ErrorActionPreference='Stop'; $d=" + directory + "; " +
            "@('xunit.abstractions.dll','xunit.assert.dll','xunit.core.dll','NAudio.Core.dll','NAudio.dll','NAudio.Wasapi.dll','MeetingRecorder.Core.dll','MeetingRecorder.App.dll','MeetingRecorder.Core.Tests.dll') | " +
            "ForEach-Object { [void][Reflection.Assembly]::LoadFrom((Join-Path $d $_)) }; " +
            "$a=[Reflection.Assembly]::LoadFrom((Join-Path $d 'MeetingRecorder.Core.Tests.dll')); " +
            "$m=$a.GetType('MeetingRecorder.Core.Tests.UnverifiedImportSnapshotBackupTests').GetMethod('HoldBackup'," +
            "[Reflection.BindingFlags]'Static,NonPublic'); $m.Invoke($null,@(" + Quote(f.Root) + "," + Quote(ready) + "," + Quote(point) + "))";
        var info = new ProcessStartInfo("pwsh.exe") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-EncodedCommand");
        info.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Synthetic backup process could not start.");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (!File.Exists(ready))
            {
                if (child.HasExited) throw new InvalidOperationException(await child.StandardError.ReadToEndAsync());
                await Task.Delay(50, timeout.Token);
            }
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            // Simulate the normal age wait for ownerless pre-commit temporary files.
            foreach (var path in Directory.GetFiles(f.Output, ".import-restage-*"))
            {
                for (var attempt = 0; ; attempt++)
                {
                    try { File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-2)); break; }
                    catch (IOException) when (attempt < 50) { await Task.Delay(100); }
                }
            }
            using var app = f.Activate();
            var outcome = UnverifiedImportSnapshotBackup.Outcome.Deferred;
            for (var attempt = 0; outcome == UnverifiedImportSnapshotBackup.Outcome.Deferred && attempt < 50; attempt++)
            {
                outcome = await f.RunAsync();
                if (outcome == UnverifiedImportSnapshotBackup.Outcome.Deferred) await Task.Delay(100);
            }
            Assert.Equal(UnverifiedImportSnapshotBackup.Outcome.Created, outcome);
            Assert.Equal(2, Directory.GetFiles(f.Output).Length);
            Assert.Equal(original, await File.ReadAllBytesAsync(f.Snapshot));
            Assert.Equal(audio, await File.ReadAllBytesAsync(f.Stage));
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
        }
    }

    private static void HoldBackup(string root, string ready, string point)
    {
        var fixture = new Fixture(root);
        using var app = fixture.Activate();
        fixture.RunAsync(checkpoint =>
        {
            if (checkpoint != point) return;
            File.WriteAllText(ready, "ready");
            Thread.Sleep(Timeout.Infinite);
        }).GetAwaiter().GetResult();
    }

    private sealed class Interrupted : Exception;

    private sealed class Fixture : IDisposable
    {
        private readonly string _root;
        internal Fixture(string? root = null) => _root = root ?? Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        internal string Root => _root;
        internal string Work => Path.Combine(_root, "work");
        internal string Session => Path.Combine(Work, "import");
        internal string Audio => Path.Combine(_root, "audio");
        internal string Transcripts => Path.Combine(_root, "transcripts");
        internal string Output => Path.Combine(Transcripts, "Unverified recovery snapshots");
        internal string Manifest => Path.Combine(Session, "manifest.json");
        internal string Source => Path.Combine(Audio, "missing.wav");
        internal string Stage => Path.Combine(Session, "processing", "imported-source.wav");
        internal string Snapshot => Path.Combine(Session, "processing", "transcription.snapshot.json");
        private readonly SessionManifestStore _store = new(new ArtifactPathBuilder());
        internal SessionManifestStore Store => _store;
        internal AppConfig Config => new() { WorkDir = Work, AudioOutputDir = Audio, TranscriptOutputDir = Transcripts };

        internal static async Task<Fixture> CreateAsync()
        {
            var f = new Fixture();
            Directory.CreateDirectory(Path.GetDirectoryName(f.Stage)!);
            Directory.CreateDirectory(f.Audio);
            Directory.CreateDirectory(f.Transcripts);
            await File.WriteAllBytesAsync(f.Stage, Enumerable.Repeat((byte)42, 128).ToArray());
            await File.WriteAllTextAsync(f.Snapshot, "{\"segments\":[{\"start\":\"00:00:00\",\"end\":\"00:00:01\",\"text\":\"example\"}],\"language\":\"en\"}");
            var source = ExternalAudioImportSourceObservation.Create(f.Source, "missing.wav", ExternalAudioImportMethod.FilePicker,
                128, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            var job = new ExternalAudioImportJob { JobId = Guid.NewGuid(), SessionId = "import", Source = source,
                StagedWorkIdentity = Path.Combine("processing", "imported-source.wav"), State = ExternalAudioImportJobState.Published };
            await new ExternalAudioImportJobStore(Path.Combine(f.Session, "import-job.json")).SaveAsync(job);
            await f._store.SaveAsync(new MeetingSessionManifest { SessionId = "import", State = SessionState.Published,
                MergedAudioPath = f.Stage, ImportedSourceAudio = new ImportedSourceAudioInfo(f.Source, 128,
                    DateTimeOffset.UtcNow, "missing.wav", ExternalAudioImportMethod.FilePicker, null, sourceRetained: true) }, f.Manifest);
            return f;
        }

        internal IDisposable Activate() => AppDataPaths.PushTestAppRoot(Path.Combine(_root, "app"));
        internal Task<UnverifiedImportSnapshotBackup.Outcome> RunAsync(Action<string>? checkpoint = null, Func<string, long>? free = null,
            long? maximumBackupBytes = null) =>
            UnverifiedImportSnapshotBackup.RunAsync(_store, Manifest, Config, () => true, default, _ => true, () => false,
                free ?? (_ => long.MaxValue), checkpoint, maximumBackupBytes);
        public void Dispose()
        {
            for (var attempt = 0; Directory.Exists(_root); attempt++)
            {
                try { Directory.Delete(_root, true); }
                catch (IOException) when (attempt < 50) { Thread.Sleep(100); }
            }
        }
    }
}
