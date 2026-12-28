using System.Security.Cryptography;
using System.Text.Json;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;
using NAudio.Wave;

namespace MeetingRecorder.Core.Tests;

public sealed class PublishedPartialRecoveryMaintenanceTests
{
    [Fact]
    public async Task UnfinishedBoundedBatchResumesAfterOneMinute()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("two-parts");
        var start = DateTimeOffset.UtcNow;
        var budget = new FileInfo(fixture.StagedPart).Length;
        Assert.True((await fixture.RunWithBudgetAtAsync(start, budget)).BytesReclaimed > 0);
        Assert.False(File.Exists(fixture.StagedPart));
        Assert.True(File.Exists(fixture.StagedSecondPart));
        Assert.Equal(0, (await fixture.RunWithBudgetAtAsync(start.AddSeconds(30), budget)).BytesReclaimed);
        Assert.True(File.Exists(fixture.StagedSecondPart));
        Assert.True((await fixture.RunWithBudgetAtAsync(start.AddMinutes(1), budget)).BytesReclaimed > 0);
        Assert.False(File.Exists(fixture.StagedSecondPart));
        Assert.True(File.Exists(fixture.PlaybackSecondPart));
    }

    [Fact]
    public async Task HoldAddedBetweenBatchesStillProtectsRemainingAudio()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("two-parts");
        var start = DateTimeOffset.UtcNow;
        var budget = new FileInfo(fixture.StagedPart).Length;
        Assert.True((await fixture.RunWithBudgetAtAsync(start, budget)).BytesReclaimed > 0);
        await File.WriteAllTextAsync(fixture.HoldPath, "keep");
        Assert.Equal(0, (await fixture.RunWithBudgetAtAsync(start.AddMinutes(1), budget)).BytesReclaimed);
        Assert.True(File.Exists(fixture.StagedSecondPart));
    }

    [Fact]
    public async Task UnchangedTerminalAssessmentIsRetriedAfterOneDayWithoutChangingAudio()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("hold");
        var audio = await File.ReadAllBytesAsync(fixture.StagedPart);
        var start = DateTimeOffset.UtcNow;
        await fixture.RunAtAsync(start);
        Assert.Equal(start, await fixture.AssessedAtAsync());
        await fixture.RunAtAsync(start.AddHours(23));
        Assert.Equal(start, await fixture.AssessedAtAsync());
        await fixture.RunAtAsync(start.AddDays(1));
        Assert.Equal(start.AddDays(1), await fixture.AssessedAtAsync());
        Assert.Equal(audio, await File.ReadAllBytesAsync(fixture.StagedPart));
    }

    [Fact]
    public async Task BackwardClockChangeDoesNotLeaveTerminalAssessmentStuck()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("hold");
        var start = DateTimeOffset.UtcNow;
        await fixture.RunAtAsync(start);
        await fixture.RunAtAsync(start.AddHours(-1));
        Assert.Equal(start.AddHours(-1), await fixture.AssessedAtAsync());
        Assert.True(File.Exists(fixture.StagedPart));
    }

    [Fact]
    public async Task PeriodicRetryCanHealAReviewWhenEvidenceMetadataDidNotChange()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("matching");
        var original = await File.ReadAllTextAsync(fixture.Json);
        var temporarilyDifferent = original.Replace("microphone", "MicrophonE", StringComparison.Ordinal);
        Assert.NotEqual(original, temporarilyDifferent);
        await File.WriteAllTextAsync(fixture.Json, temporarilyDifferent);
        var writeTime = File.GetLastWriteTimeUtc(fixture.Json);
        var start = DateTimeOffset.UtcNow;
        Assert.Equal(0, (await fixture.RunAtAsync(start)).BytesReclaimed);
        Assert.True(File.Exists(fixture.StagedPart));

        await File.WriteAllTextAsync(fixture.Json, original);
        File.SetLastWriteTimeUtc(fixture.Json, writeTime);
        Assert.Equal(0, (await fixture.RunAtAsync(start.AddHours(23))).BytesReclaimed);
        Assert.True(File.Exists(fixture.StagedPart));
        Assert.True((await fixture.RunAtAsync(start.AddDays(1))).BytesReclaimed > 0);
        Assert.False(File.Exists(fixture.StagedPart));
        Assert.Equal(original, await File.ReadAllTextAsync(fixture.Json));
    }

    [Fact]
    public async Task OlderWorkerProcessDefersCleanup()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("matching");
        Assert.Equal(0, (await fixture.RunWithWorkerDetectionAsync(() => true)).BytesReclaimed);
        Assert.True(File.Exists(fixture.StagedPart));
        Assert.True((await fixture.RunWithWorkerDetectionAsync(() => false)).BytesReclaimed > 0);
    }

    [Fact]
    public async Task WorkerStartingDuringVerificationPreventsRemoval()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("matching");
        var checks = 0;
        Assert.Equal(0, (await fixture.RunWithWorkerDetectionAsync(() => ++checks >= 2)).BytesReclaimed);
        Assert.True(File.Exists(fixture.StagedPart));
    }

    [Fact]
    public async Task PendingMutationJournalDefersCleanupUntilItIsCleared()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("matching");
        var pending = fixture.CreatePendingMutation();
        Assert.Equal(0, (await fixture.RunAsync()).BytesReclaimed);
        Assert.True(File.Exists(fixture.StagedPart));
        File.Delete(pending);
        Assert.True((await fixture.RunAsync()).BytesReclaimed > 0);
    }

    [Fact]
    public async Task ActiveWorkerLeaseDefersCleanup()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("matching");
        using (var worker = MeetingWorkerLifetimeGuard.TryAcquire(fixture.ManifestPath))
        {
            Assert.NotNull(worker);
            Assert.Equal(0, (await fixture.RunAsync()).BytesReclaimed);
            Assert.True(File.Exists(fixture.StagedPart));
        }
        Assert.True((await fixture.RunAsync()).BytesReclaimed > 0);
    }

    [Fact]
    public async Task AnotherMeetingsTaggedJournalDoesNotBlockThisCleanup()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("matching");
        var pending = fixture.CreatePendingMutation(unrelated: true);
        Assert.True((await fixture.RunAsync()).BytesReclaimed > 0);
        Assert.True(File.Exists(pending));
    }

    [Theory]
    [InlineData("verified", true)]
    [InlineData("not-verified", false)]
    [InlineData("lost-sync", false)]
    [InlineData("hold", false)]
    public async Task CloudOnlyPlaybackRequiresCurrentProofAndHonorsHolds(string scenario, bool shouldReclaim)
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("matching");
        var transcript = await File.ReadAllBytesAsync(fixture.Markdown);
        var result = await fixture.RunCloudAsync(scenario);
        Assert.Equal(shouldReclaim, !File.Exists(fixture.StagedPart));
        Assert.Equal(shouldReclaim, result.BytesReclaimed > 0);
        Assert.True(File.Exists(fixture.PlaybackPart));
        Assert.Equal(transcript, await File.ReadAllBytesAsync(fixture.Markdown));
    }

    [Fact]
    public async Task PendingUnpinIntentBlocksCleanupUntilCloudStateCanBeVerified()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("matching");
        await fixture.CreatePendingUnpinAsync();
        Assert.Equal(0, (await fixture.RunAsync()).BytesReclaimed);
        Assert.True(File.Exists(fixture.StagedPart));
        Assert.True(fixture.HasPendingUnpin);
        Assert.Equal(0, (await fixture.RunAsync()).BytesReclaimed);
        Assert.True(fixture.HasPendingUnpin);
    }

    [Fact]
    public async Task PendingUnpinCanBeRestoredWhenTranscriptNeedsReview()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("matching");
        await fixture.CreatePendingUnpinAsync();
        await File.AppendAllTextAsync(fixture.Json, " invalid");
        var edited = await File.ReadAllBytesAsync(fixture.Json);
        Assert.Equal(0, (await fixture.RunWithRestoredUnpinAsync()).BytesReclaimed);
        Assert.False(fixture.HasPendingUnpin);
        Assert.True(File.Exists(fixture.StagedPart));
        Assert.Equal(edited, await File.ReadAllBytesAsync(fixture.Json));
    }

    [Theory]
    [InlineData("matching", true)]
    [InlineData("different", false)]
    [InlineData("hold", false)]
    [InlineData("capture", false)]
    [InlineData("bad-receipt", false)]
    public async Task OnlyProvenUnheldStagedDuplicatesAreReclaimed(string condition, bool shouldReclaim)
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync(condition);
        var before = await File.ReadAllBytesAsync(fixture.Markdown);
        var result = await fixture.RunAsync();

        Assert.Equal(shouldReclaim, !File.Exists(fixture.StagedPart));
        Assert.Equal(shouldReclaim, result.BytesReclaimed > 0);
        Assert.True(File.Exists(fixture.PlaybackPart));
        Assert.Equal(before, await File.ReadAllBytesAsync(fixture.Markdown));
        Assert.Equal(0, (await fixture.RunAsync()).BytesReclaimed);
    }

    [Fact]
    public async Task NewEvidenceReopensReviewAndRestoresAnAbsentPart()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("hold");
        var before = await File.ReadAllBytesAsync(fixture.Markdown);
        Assert.Equal(0, (await fixture.RunAsync()).PartialRecoveryArtifactsRestored);
        File.Delete(fixture.PlaybackPart);
        Assert.Equal(1, (await fixture.RunAsync()).PartialRecoveryArtifactsRestored);
        Assert.Equal(await File.ReadAllBytesAsync(fixture.StagedPart), await File.ReadAllBytesAsync(fixture.PlaybackPart));
        Assert.Equal(before, await File.ReadAllBytesAsync(fixture.Markdown));
    }

    [Fact]
    public async Task InterruptedSpaceCheckPreservesStagedAudioAndRemovesTemporaryCopy()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("hold");
        File.Delete(fixture.PlaybackPart);
        var checks = 0;
        var result = await fixture.RunWithSpaceAsync((_, _) => ++checks < 2);
        Assert.Equal(0, result.PartialRecoveryArtifactsRestored);
        Assert.True(File.Exists(fixture.StagedPart));
        Assert.False(File.Exists(fixture.PlaybackPart));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(fixture.PlaybackPart)!, "*.tmp"));
        Assert.Contains("another idle pass", await fixture.ReadStatusAsync());
    }

    [Fact]
    public async Task IdleRotationReclaimsAVerifiedDuplicateForAPublishedMeetingWithGaps()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("matching");

        var result = await fixture.RunCycleAsync();

        Assert.True(result.BytesReclaimed > 0);
        Assert.False(File.Exists(fixture.StagedPart));
        Assert.True(File.Exists(fixture.PlaybackPart));
        Assert.True(File.Exists(fixture.Markdown));
    }

    [Fact]
    public async Task IdleRotationDefersWhileItsWorkerIsRunning()
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("matching");
        Assert.Equal(0, (await fixture.RunCycleAsync(workerRunning: true)).BytesReclaimed);
        Assert.True(File.Exists(fixture.StagedPart));
        Assert.True((await fixture.RunCycleAsync()).BytesReclaimed > 0);
        Assert.True(File.Exists(fixture.PlaybackPart));
        Assert.True(File.Exists(fixture.Markdown));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingTranscriptFileIsRestoredOnlyAgainstTheSamePublishedRevision(bool survivingFileEdited)
    {
        using var fixture = new Publication();
        using var app = AppDataPaths.PushTestAppRoot(fixture.AppRoot);
        await fixture.CreateAsync("hold");
        var original = await File.ReadAllBytesAsync(fixture.Markdown);
        File.Delete(fixture.Markdown);
        if (survivingFileEdited)
            await File.AppendAllTextAsync(fixture.Json, "\n");

        var result = await fixture.RunAsync();

        if (survivingFileEdited)
        {
            Assert.Equal(0, result.PartialRecoveryArtifactsRestored);
            Assert.False(File.Exists(fixture.Markdown));
        }
        else
        {
            Assert.Equal(1, result.PartialRecoveryArtifactsRestored);
            Assert.Equal(original, await File.ReadAllBytesAsync(fixture.Markdown));
        }
    }

    private sealed class Publication : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        private SessionManifestStore _store = null!;
        private readonly string _stageName = "partial-recovery-" + Guid.NewGuid().ToString("N");
        private string Session => Path.Combine(_root, "work", "session");
        private string Processing => Path.Combine(Session, "processing");
        private string Stage => Path.Combine(Processing, _stageName);
        private string Manifest => Path.Combine(Session, "manifest.json");
        public string ManifestPath => Manifest;
        private string Receipt => Path.Combine(Processing, "partial-recovery-transaction.json");
        private AppConfig Config => new()
        {
            WorkDir = Path.Combine(_root, "work"),
            AudioOutputDir = Path.Combine(_root, "audio"),
            TranscriptOutputDir = Path.Combine(_root, "transcripts"),
        };
        public string AppRoot => Path.Combine(_root, "app");
        public string StagedPart => Path.Combine(Stage, "parts", "part.wav");
        public string StagedSecondPart => Path.Combine(Stage, "parts", "part2.wav");
        public string HoldPath => Path.Combine(Session, "keep-audio");
        public string PlaybackPart { get; private set; } = null!;
        public string PlaybackSecondPart { get; private set; } = null!;
        public string Markdown { get; private set; } = null!;
        public string Json { get; private set; } = null!;
        public string CreatePendingMutation(bool unrelated = false)
        {
            var path = unrelated ? Path.Combine(Session, "other-manifest.json") : Manifest;
            var tag = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));
            var directory = Path.Combine(AppRoot, "rename-transactions", "m-" + tag + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var receipt = Path.Combine(directory, "transaction.json");
            File.WriteAllText(receipt, "pending");
            return receipt;
        }
        public bool HasPendingUnpin => CloudHydrationIntent.Exists(Session);

        public async Task CreatePendingUnpinAsync()
        {
            Assert.True(OneDriveAudioRetention.TryGetFileIdentity(PlaybackPart, out var identity));
            var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(PlaybackPart)));
            Assert.True(await CloudHydrationIntent.BeginAsync(Session, "session", Config.AudioOutputDir,
                PlaybackPart, identity, hash, CancellationToken.None));
        }

        public async Task CreateAsync(string condition)
        {
            _store = new SessionManifestStore(new ArtifactPathBuilder());
            var parts = new List<PartialAudioRecoveryPart>
            {
                new("microphone", 0, "part.wav", TimeSpan.Zero, TimeSpan.FromSeconds(1)),
            };
            if (condition == "two-parts") parts.Add(new("microphone", 1, "part2.wav", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)));
            var coverage = new PartialAudioRecoveryInfo(
                parts,
                [new PartialAudioRecoveryGap("microphone", 1, null, null)]);
            var manifest = new MeetingSessionManifest
            {
                SessionId = "session", Platform = MeetingPlatform.Manual, DetectedTitle = "Synthetic recovery",
                StartedAtUtc = DateTimeOffset.UtcNow, State = SessionState.Published, PartialAudioRecovery = coverage,
                MicrophoneChunkPaths = condition == "capture" ? [StagedPart] : [],
            };
            Directory.CreateDirectory(Processing);
            await _store.SaveAsync(manifest, Manifest);
            var config = Config;
            var stem = _store.PathBuilder.BuildFileStem(manifest.Platform, manifest.StartedAtUtc, manifest.DetectedTitle);
            var audio = Path.Combine(config.AudioOutputDir, stem + ".wav");
            PlaybackPart = Path.Combine(config.AudioOutputDir, stem + " recovered portions", "part.wav");
            PlaybackSecondPart = Path.Combine(config.AudioOutputDir, stem + " recovered portions", "part2.wav");
            Markdown = Path.Combine(config.TranscriptOutputDir, stem + ".md");
            var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
            Json = Path.Combine(sidecars, stem + ".json");
            var ready = Path.Combine(sidecars, stem + ".ready");
            var stageAudio = Path.Combine(Stage, "audio", stem + ".wav");
            var destinations = new List<string> { audio, PlaybackPart };
            var sources = new List<string> { stageAudio, StagedPart };
            if (condition == "two-parts") { destinations.Add(PlaybackSecondPart); sources.Add(StagedSecondPart); }
            destinations.AddRange([Markdown, Json, ready]);
            sources.AddRange([Path.Combine(Stage, "transcript.md"), Path.Combine(Stage, "transcript.json"), Path.Combine(Stage, "transcript.ready")]);
            foreach (var path in destinations.Concat(sources))
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            WriteWave(audio, 100);
            WriteWave(StagedPart, 500);
            WriteWave(PlaybackPart, condition == "different" ? (short)501 : (short)500);
            if (condition == "two-parts") { WriteWave(StagedSecondPart, 600); WriteWave(PlaybackSecondPart, 600); }
            await File.WriteAllTextAsync(Markdown, "- Session ID: session\n\nEdited transcript text");
            await File.WriteAllTextAsync(Json, JsonSerializer.Serialize(new
            {
                sessionId = "session", segments = new[] { new { text = "Edited transcript text" } },
                partialAudioRecovery = coverage,
            }));
            await File.WriteAllTextAsync(ready, "ready");
            foreach (var (destination, source) in destinations.TakeLast(3).Zip(sources.TakeLast(3)))
                File.Copy(destination, source);
            var items = sources.Zip(destinations, (source, destination) => new
            {
                Source = source,
                Destination = destination,
                Hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source == StagedPart || source == StagedSecondPart ? source : destination))),
            }).ToArray();
            await File.WriteAllTextAsync(Receipt, JsonSerializer.Serialize(new
            {
                Version = 1, manifest.SessionId, Stem = stem, Coverage = coverage, Items = items,
                Audio = condition == "bad-receipt" ? PlaybackPart : audio, Markdown, Json, Ready = ready,
            }));
            if (condition == "hold") File.WriteAllText(Path.Combine(Session, "keep-audio"), string.Empty);
        }

        public Task<PublishedSessionWorkCleanupResult> RunAsync() => PublishedPartialRecoveryMaintenance.RunAsync(
            _store, Manifest, Config, () => true, CancellationToken.None, (_, _) => true, externalWorkerRunning: () => false);

        public Task<PublishedSessionWorkCleanupResult> RunAtAsync(DateTimeOffset now) => PublishedPartialRecoveryMaintenance.RunAsync(
            _store, Manifest, Config, () => true, CancellationToken.None, (_, _) => true, externalWorkerRunning: () => false, utcNow: () => now);

        public Task<PublishedSessionWorkCleanupResult> RunWithBudgetAtAsync(DateTimeOffset now, long budget) => PublishedPartialRecoveryMaintenance.RunAsync(
            _store, Manifest, Config, () => true, CancellationToken.None, (_, _) => true, externalWorkerRunning: () => false,
            utcNow: () => now, maximumAudioBytesForTesting: budget);

        public async Task<DateTimeOffset> AssessedAtAsync()
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Processing, "published-partial-assessment.json")));
            return document.RootElement.GetProperty("CheckedAtUtc").GetDateTimeOffset();
        }

        public Task<PublishedSessionWorkCleanupResult> RunWithWorkerDetectionAsync(Func<bool> running) => PublishedPartialRecoveryMaintenance.RunAsync(
            _store, Manifest, Config, () => true, CancellationToken.None, (_, _) => true, externalWorkerRunning: running);

        public Task<PublishedSessionWorkCleanupResult> RunWithSpaceAsync(Func<string, long, bool> space) => PublishedPartialRecoveryMaintenance.RunAsync(
            _store, Manifest, Config, () => true, CancellationToken.None, space, externalWorkerRunning: () => false);
        public Task<string?> ReadStatusAsync() => PublishedPartialRecoveryMaintenance.ReadStatusAsync(Manifest, CancellationToken.None);

        public Task<PublishedSessionWorkCleanupResult> RunWithRestoredUnpinAsync() => PublishedPartialRecoveryMaintenance.RunAsync(
            _store, Manifest, Config, () => true, CancellationToken.None, (_, _) => true,
            restoreCloudIntent: (_, _) => Task.FromResult(CloudHydrationIntent.RestoreDecision.Restored), externalWorkerRunning: () => false);

        public Task<PublishedSessionWorkCleanupResult> RunCloudAsync(string scenario) => PublishedPartialRecoveryMaintenance.RunAsync(
            _store, Manifest, Config, () => true, CancellationToken.None, (_, _) => true,
            path => string.Equals(path, PlaybackPart, StringComparison.OrdinalIgnoreCase),
            async (path, expected, check, token) =>
            {
                check();
                var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, token)));
                if (scenario == "not-verified" || !string.Equals(hash, expected, StringComparison.OrdinalIgnoreCase)) return null;
                if (scenario == "hold") await File.WriteAllTextAsync(Path.Combine(Session, "keep-audio"), "", token);
                return new CloudProof(scenario != "lost-sync");
            }, externalWorkerRunning: () => false);

        private sealed class CloudProof(bool valid) : ICloudComparisonLease
        {
            public bool IsStillValid() => valid;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        public Task<PublishedSessionWorkCleanupResult> RunCycleAsync(bool workerRunning = false) => new PublishedSessionCleanupCycle(_store).RunAsync(
            Config.WorkDir, Config.AudioOutputDir, () => true, CancellationToken.None, retentionConfig: Config, externalWorkerRunning: () => workerRunning);

        private static void WriteWave(string path, short sample)
        {
            using var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1));
            writer.WriteSample(sample / 32768f);
        }

        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
}
