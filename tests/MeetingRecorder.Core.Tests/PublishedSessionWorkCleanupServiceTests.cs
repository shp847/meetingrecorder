using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Services;
using NAudio.Wave;

namespace MeetingRecorder.Core.Tests;

public sealed class PublishedSessionWorkCleanupServiceTests
{
    [Fact]
    public async Task PendingCloudIntentProtectsWorkUntilRestored()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Pending", SessionState.Published, true);
            var session = Path.GetDirectoryName(path)!;
            var marker = Path.Combine(session, "processing", "cloud-comparison-unpin.json");
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            await File.WriteAllTextAsync(marker, "pending");
            var before = await store.LoadAsync(path);
            var result = await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, output);
            Assert.Equal(0, result.BytesReclaimed);
            Assert.True(File.Exists(marker));
            Assert.True(File.Exists(Assert.Single(before.RawChunkPaths)));
            Assert.True(File.Exists(before.MergedAudioPath));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task IdleCycleKeepsWorkAudioWhenExplicitlyProtected()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var manifest = await CreateSessionAsync(store, work, output, "Protected", SessionState.Published, true);
            var source = await store.LoadAsync(manifest);
            await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(manifest)!, "keep-audio"), "");

            await new PublishedSessionCleanupCycle(store).RunAsync(work, output, () => true, CancellationToken.None, 1);

            Assert.True(File.Exists(Assert.Single(source.RawChunkPaths)));
            Assert.True(File.Exists(source.MergedAudioPath));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task DifferentOriginalIsRetainedWhenCorrectionsExistOnlyInTranscript()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            var transcriptRoot = Path.Combine(root, "transcripts");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            Directory.CreateDirectory(Path.Combine(transcriptRoot, "json"));
            var path = await CreateSessionAsync(store, work, output, "Corrected", SessionState.Published, true);
            var manifest = await store.LoadAsync(path); var original = manifest.MergedAudioPath!;
            var published = Path.Combine(output, Path.GetFileName(original));
            var bytes = await File.ReadAllBytesAsync(published); bytes[^1] ^= 1; await File.WriteAllBytesAsync(published, bytes);
            static string Hash(string file) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
            var transcript = Path.Combine(transcriptRoot, "json", Path.GetFileNameWithoutExtension(published) + ".json");
            await File.WriteAllTextAsync(transcript, "{\"speakerAttributionOverrides\":[{\"id\":\"saved\"}]}");
            var before = await File.ReadAllTextAsync(transcript);
            await store.SaveAsync(manifest with { PublishedAudioSourceSha256 = Hash(original), PublishedAudioSha256 = Hash(published) }, path);
            await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, output);
            Assert.True(File.Exists(original));
            Assert.Equal(original, (await store.LoadAsync(path)).MergedAudioPath);
            Assert.Equal(before, await File.ReadAllTextAsync(transcript));
            Assert.True(File.Exists(published));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("identical")]
    [InlineData("verified-different")]
    [InlineData("verified-history")]
    [InlineData("different-unbound")]
    [InlineData("changed-evidence")]
    public async Task LegacyPartialCleanupRetriesOnlyWithVerifiedOriginal(string scenario)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Legacy", SessionState.Published, true);
            var manifest = await store.LoadAsync(path); var original = manifest.MergedAudioPath!;
            var published = Path.Combine(output, Path.GetFileName(original));
            var raw = Assert.Single(manifest.RawChunkPaths);
            if (scenario != "identical")
            {
                var bytes = await File.ReadAllBytesAsync(published); bytes[^1] ^= 1; await File.WriteAllBytesAsync(published, bytes);
            }
            static string Hash(string file) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
            var hasEvidence = scenario is "verified-different" or "verified-history" or "changed-evidence";
            await store.SaveAsync(manifest with { MergedAudioPath = published, RawChunkPaths = [], LoopbackCaptureSegments = [],
                PublishedAudioSourceSha256 = hasEvidence ? Hash(original) : null,
                PublishedAudioSha256 = scenario == "changed-evidence" ? new string('A', 64) : hasEvidence ? Hash(published) : null,
                ProcessingMetadata = new MeetingProcessingMetadata("model", true, [new SpeakerIdentity("a", "Alex", true)], [])
                    { DiarizationSourceSha256 = scenario == "verified-history" ? Hash(original) : null } }, path);
            await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, output);
            var saved = await store.LoadAsync(path);
            Assert.Equal(scenario is "different-unbound" or "changed-evidence", File.Exists(raw));
            Assert.Equal("Alex", Assert.Single(saved.ProcessingMetadata!.Speakers!).DisplayName);
            if (scenario is "verified-history" or "verified-different")
            {
                Assert.Equal(original, saved.MergedAudioPath);
                Assert.True(File.Exists(original));
            }
            Assert.True(File.Exists(published));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task IdleCycleResumesAfterActivityInterruptsPartialDeletion()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Interrupted", SessionState.Published, true);
            var before = await store.LoadAsync(path); var raw = Assert.Single(before.RawChunkPaths);
            var cycle = new PublishedSessionCleanupCycle(store); var calls = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cycle.RunAsync(work, output,
                () => ++calls < 7, CancellationToken.None, 1));
            Assert.False(File.Exists(raw));
            var interrupted = await store.LoadAsync(path);
            Assert.Equal(before.MergedAudioPath, interrupted.MergedAudioPath);
            Assert.True(File.Exists(interrupted.MergedAudioPath));
            Assert.True(File.Exists(Path.Combine(output, "merged.wav")));
            await cycle.RunAsync(work, output, () => true, CancellationToken.None, 1);
            var completed = await store.LoadAsync(path);
            Assert.Equal(Path.Combine(output, "merged.wav"), completed.MergedAudioPath);
            Assert.Null(completed.PendingPublishedAudioCleanup);
            Assert.True(File.Exists(completed.MergedAudioPath));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task IdleCycleStopsBeforeDeletionWhenAdmissionChanges()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Pause", SessionState.Published, true);
            var before = await store.LoadAsync(path); var raw = Assert.Single(before.RawChunkPaths);
            var calls = 0; var cycle = new PublishedSessionCleanupCycle(store);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cycle.RunAsync(work, output,
                () => ++calls < 5, CancellationToken.None, 1));
            Assert.True(File.Exists(raw));
            Assert.Equal(before.MergedAudioPath, (await store.LoadAsync(path)).MergedAudioPath);
            await cycle.RunAsync(work, output, () => true, CancellationToken.None, 1);
            Assert.False(File.Exists(raw));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task IdleCycleReviewsSeveralSessionsInOneBoundedPass()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var raw = new List<string>();
            for (var i = 0; i < 3; i++)
            {
                var path = await CreateSessionAsync(store, work, output, "Cycle", SessionState.Published, true);
                raw.Add(Assert.Single((await store.LoadAsync(path)).RawChunkPaths));
            }

            await new PublishedSessionCleanupCycle(store).RunAsync(work, output, () => true, CancellationToken.None);

            Assert.All(raw, path => Assert.False(File.Exists(path)));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task IdleCycleResumesRotationAfterRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var paths = new List<string>();
            for (var i = 0; i < 3; i++) paths.Add(await CreateSessionAsync(store, work, output, "Cycle", SessionState.Published, true));
            paths.Sort(StringComparer.OrdinalIgnoreCase);
            var raw = new List<string>();
            foreach (var path in paths) raw.Add(Assert.Single((await store.LoadAsync(path)).RawChunkPaths));

            await new PublishedSessionCleanupCycle(store).RunAsync(work, output, () => true, CancellationToken.None, 1);
            await new PublishedSessionCleanupCycle(store).RunAsync(work, output, () => true, CancellationToken.None, 1);

            Assert.False(File.Exists(raw[0]));
            Assert.False(File.Exists(raw[1]));
            Assert.True(File.Exists(raw[2]));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task IdleCycleRotatesAndRetriesLockedFilesWithoutRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var paths = new List<string>();
            for (var i = 0; i < 3; i++) paths.Add(await CreateSessionAsync(store, work, output, "Cycle", SessionState.Published, true));
            paths.Sort(StringComparer.OrdinalIgnoreCase);
            var raw = Assert.Single((await store.LoadAsync(paths[0])).RawChunkPaths);
            var cycle = new PublishedSessionCleanupCycle(store);
            await cycle.RunAsync(work, output, () => false, CancellationToken.None, 1);
            Assert.True(File.Exists(raw));
            await using (var locked = new FileStream(raw, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await cycle.RunAsync(work, output, () => true, CancellationToken.None, 1);
                Assert.True(File.Exists(raw));
            }
            await cycle.RunAsync(work, output, () => true, CancellationToken.None, 1);
            await cycle.RunAsync(work, output, () => true, CancellationToken.None, 1);
            Assert.True(File.Exists(raw));
            await cycle.RunAsync(work, output, () => true, CancellationToken.None, 1);
            Assert.False(File.Exists(raw));
            Assert.True(File.Exists(Path.Combine(output, "merged.wav")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("speaker-receipt")]
    [InlineData("snapshot")]
    [InlineData("legacy-name")]
    [InlineData("legacy-unflagged")]
    public async Task CleanupRetainsDifferentOriginalNeededForHistory(string evidence)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "History", SessionState.Published, true);
            var manifest = await store.LoadAsync(path); var original = manifest.MergedAudioPath!;
            var published = Path.Combine(output, Path.GetFileName(original));
            var bytes = await File.ReadAllBytesAsync(published); bytes[^1] ^= 1; await File.WriteAllBytesAsync(published, bytes);
            static string Hash(string file) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
            var displayName = evidence is "legacy-name" or "legacy-unflagged" ? "Alex" : "Speaker 1";
            var metadata = new MeetingProcessingMetadata("model", true, [new SpeakerIdentity("a", displayName, evidence == "legacy-name")], [])
                { DiarizationSourceSha256 = evidence == "speaker-receipt" ? Hash(original) : null };
            if (evidence == "snapshot") await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(original)!, "transcription.snapshot.json"), "unverified");
            await store.SaveAsync(manifest with { ProcessingMetadata = metadata, PublishedAudioSourceSha256 = Hash(original), PublishedAudioSha256 = Hash(published) }, path);
            await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, output);
            var saved = await store.LoadAsync(path);
            Assert.Equal(original, saved.MergedAudioPath);
            Assert.True(File.Exists(original));
            Assert.Equal(displayName, Assert.Single(saved.ProcessingMetadata!.Speakers!).DisplayName);
            Assert.True(File.Exists(published));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ExpiredRawFilesAreNotProtectedByProcessingSnapshotNames()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Raw", SessionState.Published, true);
            var raw = Path.Combine(Path.GetDirectoryName(path)!, "raw");
            var snapshot = Path.Combine(raw, "transcription.snapshot.json");
            var nested = Path.Combine(raw, "history-candidates", "old.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
            await File.WriteAllTextAsync(snapshot, "stale"); await File.WriteAllTextAsync(nested, "stale");
            var original = (await store.LoadAsync(path)).MergedAudioPath;
            await using (var locked = new FileStream(snapshot, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, output);
                Assert.True(File.Exists(snapshot));
                Assert.Equal(original, (await store.LoadAsync(path)).MergedAudioPath);
            }
            await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, output);
            Assert.False(File.Exists(snapshot));
            Assert.False(File.Exists(nested));
            Assert.True(File.Exists(Path.Combine(output, "merged.wav")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("source-changed")]
    [InlineData("published-changed")]
    [InlineData("active")]
    [InlineData("locked")]
    [InlineData("history-receipt")]
    [InlineData("history-name-only")]
    [InlineData("different-no-evidence")]
    [InlineData("history-source-changed")]
    [InlineData("history-published-changed")]
    [InlineData("history-missing")]
    public async Task PendingOriginalCleanupRevalidatesBeforeRetry(string scenario)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Pending", SessionState.Published, true);
            var manifest = await store.LoadAsync(path); var original = manifest.MergedAudioPath!;
            var published = Path.Combine(output, Path.GetFileName(original));
            if (scenario.StartsWith("history-", StringComparison.Ordinal) || scenario == "different-no-evidence")
            {
                var different = await File.ReadAllBytesAsync(published); different[^1] ^= 1; await File.WriteAllBytesAsync(published, different);
            }
            static string Hash(string file) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
            var pending = new PendingPublishedAudioCleanup(original, published, Hash(original), Hash(published));
            await store.SaveAsync(manifest with { MergedAudioPath = published, PendingPublishedAudioCleanup = pending,
                ProcessingMetadata = scenario.StartsWith("history-", StringComparison.Ordinal) ? new MeetingProcessingMetadata("model", true, [new SpeakerIdentity("a", "Alex", true)], [])
                    { DiarizationSourceSha256 = scenario == "history-name-only" ? null : Hash(original) } : manifest.ProcessingMetadata,
                DiarizationStatus = scenario == "active" ? new("diarization", StageExecutionState.Running, DateTimeOffset.UtcNow, null) : manifest.DiarizationStatus }, path);
            if (scenario is "missing" or "history-missing") File.Delete(original);
            if (scenario is "source-changed" or "published-changed" or "history-source-changed" or "history-published-changed")
            {
                var target = scenario.EndsWith("source-changed", StringComparison.Ordinal) ? original : published;
                var bytes = await File.ReadAllBytesAsync(target); bytes[^1] ^= 1; await File.WriteAllBytesAsync(target, bytes);
            }
            await using var locked = scenario == "locked" ? new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, output);
            var saved = await store.LoadAsync(path);
            Assert.Equal(scenario is "valid" or "missing" or "history-receipt" or "history-name-only" or "different-no-evidence", saved.PendingPublishedAudioCleanup is null);
            Assert.Equal(scenario is not ("valid" or "missing" or "history-missing"), File.Exists(original));
            Assert.True(File.Exists(published));
            if (scenario is "history-receipt" or "history-name-only" or "different-no-evidence")
            {
                Assert.Equal(original, saved.MergedAudioPath);
                if (scenario != "different-no-evidence") Assert.Equal("Alex", Assert.Single(saved.ProcessingMetadata!.Speakers!).DisplayName);
            }
            if (scenario == "locked")
            {
                await locked!.DisposeAsync();
                await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, output);
                Assert.Null((await store.LoadAsync(path)).PendingPublishedAudioCleanup);
                Assert.False(File.Exists(original));
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LockedCaptureIsRetriedAfterPartialCleanup()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Retry", SessionState.Published, true);
            var manifest = await store.LoadAsync(path); var raw = Assert.Single(manifest.RawChunkPaths);
            await using (var locked = new FileStream(raw, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, output);
                Assert.True(File.Exists(raw));
            }
            await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, output);
            Assert.False(File.Exists(raw));
            Assert.True(File.Exists(Path.Combine(output, "merged.wav")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("startup")]
    [InlineData("worker-expired")]
    [InlineData("worker-recent")]
    [InlineData("worker-mismatch")]
    [InlineData("idle-expired")]
    public async Task LargeAudioIsVerifiedInWorkerWithoutBypassingRetention(string mode)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Large", SessionState.Published, true);
            var manifest = await store.LoadAsync(path);
            var source = manifest.MergedAudioPath!;
            var published = Path.Combine(output, Path.GetFileName(source));
            using (var writer = new WaveFileWriter(source, new WaveFormat(16000, 16, 1)))
            {
                var block = new byte[1024 * 1024];
                for (var i = 0; i < 65; i++) writer.Write(block, 0, block.Length);
            }
            File.Copy(source, published, overwrite: true);
            if (mode == "worker-mismatch")
            {
                await using var file = new FileStream(published, FileMode.Open, FileAccess.Write, FileShare.None);
                file.Seek(-1, SeekOrigin.End);
                file.WriteByte(1);
            }
            if (mode == "worker-recent")
            {
                manifest = manifest with { EndedAtUtc = DateTimeOffset.UtcNow.AddDays(-1) };
                await store.SaveAsync(manifest, path);
            }
            var raw = Assert.Single(manifest.RawChunkPaths);
            var extra = Path.Combine(Path.GetDirectoryName(source)!, "temporary.tmp");
            await File.WriteAllTextAsync(extra, "temporary");
            if (mode == "startup") await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, output);
            else if (mode == "idle-expired") await new PublishedSessionCleanupCycle(store).RunAsync(work, output, () => true, CancellationToken.None);
            else await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, manifest, output);
            var saved = await store.LoadAsync(path);
            Assert.Equal(mode is not ("worker-expired" or "idle-expired"), File.Exists(raw));
            Assert.Equal(mode is "startup" or "worker-mismatch", File.Exists(extra));
            Assert.Equal(mode is "worker-expired" or "idle-expired" ? published : source, saved.MergedAudioPath);
            Assert.True(File.Exists(published));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("different")]
    [InlineData("corrupt")]
    [InlineData("missing-source")]
    [InlineData("stale-evidence")]
    [InlineData("stale-identical")]
    [InlineData("verified-different")]
    [InlineData("recent-verified")]
    public async Task CleanupRequiresVerifiedRetainedAudioAndHonorsRollbackWindow(string scenario)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Audio", SessionState.Published, true);
            var manifest = await store.LoadAsync(path); var source = manifest.MergedAudioPath!;
            var raw = Assert.Single(manifest.RawChunkPaths); var published = Path.Combine(output, Path.GetFileName(source));
            if (scenario != "stale-identical")
            {
                var bytes = await File.ReadAllBytesAsync(published); bytes[^1] ^= 1; await File.WriteAllBytesAsync(published, bytes);
            }
            static async Task<string> Hash(string file) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(file)));
            if (scenario is "verified-different" or "recent-verified" or "stale-evidence" or "stale-identical")
            {
                manifest = manifest with { PublishedAudioSourceSha256 = await Hash(source),
                    PublishedAudioSha256 = scenario is "stale-evidence" or "stale-identical" ? new string('A', 64) : await Hash(published),
                    EndedAtUtc = scenario == "recent-verified" ? DateTimeOffset.UtcNow.AddDays(-1) : manifest.EndedAtUtc };
                await store.SaveAsync(manifest, path);
            }
            if (scenario == "corrupt") await File.WriteAllTextAsync(published, "not audio");
            if (scenario == "missing-source") File.Delete(source);
            await PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, output);
            var result = await store.LoadAsync(path);
            if (scenario == "verified-different")
            {
                Assert.False(File.Exists(raw));
                Assert.Equal(source, result.MergedAudioPath);
                Assert.True(File.Exists(source));
                Assert.True(File.Exists(published));
            }
            else
            {
                Assert.True(File.Exists(raw));
                Assert.Equal(source, result.MergedAudioPath);
                if (scenario != "missing-source") Assert.True(File.Exists(source));
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupReloadsNamesAndActiveStagesAfterConcurrentEdit(bool stageStarted)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Edited", SessionState.Published, true);
            var stale = await store.LoadAsync(path); var raw = Assert.Single(stale.RawChunkPaths);
            await using (var edit = await MeetingArtifactMutationLock.AcquireAsync(path, CancellationToken.None))
            {
                var cleanup = PublishedSessionWorkCleanupService.PrunePublishedSessionAsync(store, path, stale, output, CancellationToken.None);
                await Task.Delay(150);
                Assert.False(cleanup.IsCompleted);
                var updated = stale with { ProcessingMetadata = new MeetingProcessingMetadata("saved", true,
                    [new SpeakerIdentity("s", "Alex", true)], []),
                    DiarizationStatus = stageStarted ? new("diarization", StageExecutionState.Running, DateTimeOffset.UtcNow, null) : stale.DiarizationStatus };
                await store.SaveAsync(updated, path);
                await edit.DisposeAsync();
                await cleanup;
            }
            var saved = await store.LoadAsync(path);
            Assert.Equal("Alex", Assert.Single(saved.ProcessingMetadata!.Speakers!).DisplayName);
            if (stageStarted)
            {
                Assert.Equal(StageExecutionState.Running, saved.DiarizationStatus.State);
                Assert.True(File.Exists(raw));
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PrunePublishedSessionsAsync_PreservesPromotionJournalCopies()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work"); var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work); Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Journal", SessionState.Published, true);
            var journal = Path.Combine(Path.GetDirectoryName(path)!, "processing", "promotion-journals", "operation");
            Directory.CreateDirectory(journal);
            var receipt = Path.Combine(journal, "receipt.json");
            var backup = Path.Combine(journal, "manifest.old");
            var candidates = Path.Combine(Path.GetDirectoryName(path)!, "processing", "history-candidates");
            Directory.CreateDirectory(candidates);
            var candidate = Path.Combine(candidates, "candidate.pending");
            await File.WriteAllTextAsync(receipt, "receipt");
            await File.WriteAllTextAsync(backup, "original");
            await File.WriteAllTextAsync(candidate, "candidate");

            await PublishedSessionWorkCleanupService.PrunePublishedSessionsAsync(store, work, output);

            Assert.Equal("receipt", await File.ReadAllTextAsync(receipt));
            Assert.Equal("original", await File.ReadAllTextAsync(backup));
            Assert.Equal("candidate", await File.ReadAllTextAsync(candidate));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PrunePublishedSessionsAsync_Preserves_Retained_Audio_Inside_Raw_Directory()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work");
            var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Retained", SessionState.Published, true);
            var manifest = await store.LoadAsync(path);
            var retainedAudio = Assert.Single(manifest.RawChunkPaths);
            await store.SaveAsync(manifest with { MergedAudioPath = retainedAudio }, path);

            await PublishedSessionWorkCleanupService.PrunePublishedSessionsAsync(store, work, null);

            var retained = await store.LoadAsync(path);
            Assert.True(File.Exists(retainedAudio));
            Assert.Equal(retainedAudio, retained.MergedAudioPath);
            Assert.Equal(retainedAudio, Assert.Single(retained.RawChunkPaths));
            Assert.Single(retained.LoopbackCaptureSegments);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PrunePublishedSessionsAsync_Preserves_Capture_References_Outside_Raw_Directory()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work");
            var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "External", SessionState.Published, true);
            var manifest = await store.LoadAsync(path);
            var external = Path.Combine(root, "external.wav");
            await File.WriteAllTextAsync(external, "preserve");
            await store.SaveAsync(manifest with { MicrophoneChunkPaths = [external] }, path);

            await PublishedSessionWorkCleanupService.PrunePublishedSessionsAsync(store, work, output);

            var retained = await store.LoadAsync(path);
            Assert.Equal("preserve", await File.ReadAllTextAsync(external));
            Assert.Single(retained.RawChunkPaths);
            Assert.Equal(external, Assert.Single(retained.MicrophoneChunkPaths));
            Assert.True(File.Exists(retained.RawChunkPaths[0]));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(StageExecutionState.Queued)]
    [InlineData(StageExecutionState.Running)]
    public async Task PrunePublishedSessionsAsync_Preserves_Old_Tracks_When_Stage_Is_Active(StageExecutionState state)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work");
            var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Pending", SessionState.Published, true);
            var manifest = await store.LoadAsync(path);
            await store.SaveAsync(manifest with
            {
                DiarizationStatus = new ProcessingStageStatus("diarization", state, DateTimeOffset.UtcNow, null),
            }, path);

            await PublishedSessionWorkCleanupService.PrunePublishedSessionsAsync(store, work, output);

            var retained = await store.LoadAsync(path);
            Assert.Single(retained.RawChunkPaths);
            Assert.True(File.Exists(retained.RawChunkPaths[0]));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PrunePublishedSessionsAsync_Retains_Recent_Capture_Tracks_And_Timeline()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var work = Path.Combine(root, "work");
            var output = Path.Combine(root, "audio");
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(output);
            var path = await CreateSessionAsync(store, work, output, "Recent", SessionState.Published, true);
            var manifest = await store.LoadAsync(path);
            await store.SaveAsync(manifest with { EndedAtUtc = DateTimeOffset.UtcNow.AddDays(-1) }, path);

            await PublishedSessionWorkCleanupService.PrunePublishedSessionsAsync(store, work, output);

            var retained = await store.LoadAsync(path);
            Assert.Single(retained.RawChunkPaths);
            Assert.Single(retained.LoopbackCaptureSegments);
            Assert.True(File.Exists(retained.RawChunkPaths[0]));
            Assert.Equal(manifest.MergedAudioPath, retained.MergedAudioPath);
            Assert.True(File.Exists(retained.MergedAudioPath));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PrunePublishedSessionsAsync_Reclaims_Raw_Work_Only_For_Published_Sessions_With_Retained_Merged_Audio()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var pathBuilder = new ArtifactPathBuilder();
            var workDir = Path.Combine(root, "work");
            var audioOutputDir = Path.Combine(root, "audio");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(audioOutputDir);
            var manifestStore = new SessionManifestStore(pathBuilder);

            var publishedManifestPath = await CreateSessionAsync(
                manifestStore,
                workDir,
                audioOutputDir,
                "Published Meeting",
                SessionState.Published,
                includeMergedAudio: true);
            var queuedManifestPath = await CreateSessionAsync(
                manifestStore,
                workDir,
                audioOutputDir,
                "Queued Meeting",
                SessionState.Queued,
                includeMergedAudio: true);
            var missingMergedManifestPath = await CreateSessionAsync(
                manifestStore,
                workDir,
                audioOutputDir,
                "Missing Merged Audio",
                SessionState.Published,
                includeMergedAudio: false);

            var publishedRawFile = Path.Combine(Path.GetDirectoryName(publishedManifestPath)!, "raw", "loopback-chunk-0001.wav");
            var queuedRawFile = Path.Combine(Path.GetDirectoryName(queuedManifestPath)!, "raw", "loopback-chunk-0001.wav");
            var missingMergedRawFile = Path.Combine(Path.GetDirectoryName(missingMergedManifestPath)!, "raw", "loopback-chunk-0001.wav");
            var publishedProcessingAudioPath = Path.Combine(Path.GetDirectoryName(publishedManifestPath)!, "processing", "merged.wav");
            var publishedProcessingCachePath = Path.Combine(Path.GetDirectoryName(publishedManifestPath)!, "processing", "diarization-cache.bin");
            var retainedPublishedAudioPath = Path.Combine(audioOutputDir, "merged.wav");
            var missingRetainedPublishedAudioPath = Path.Combine(audioOutputDir, "missing.wav");
            await File.WriteAllTextAsync(publishedProcessingCachePath, "cache");
            var expectedReclaimedBytes = new FileInfo(publishedRawFile).Length +
                new FileInfo(publishedProcessingAudioPath).Length + new FileInfo(publishedProcessingCachePath).Length;

            var result = await PublishedSessionWorkCleanupService.PrunePublishedSessionsAsync(
                manifestStore,
                workDir,
                audioOutputDir,
                CancellationToken.None);

            var publishedManifest = await manifestStore.LoadAsync(publishedManifestPath);
            var queuedManifest = await manifestStore.LoadAsync(queuedManifestPath);
            var missingMergedManifest = await manifestStore.LoadAsync(missingMergedManifestPath);

            Assert.Equal(1, result.SessionsPruned);
            Assert.False(File.Exists(publishedRawFile));
            Assert.False(File.Exists(publishedProcessingAudioPath));
            Assert.False(File.Exists(publishedProcessingCachePath));
            Assert.Equal(Path.GetFullPath(retainedPublishedAudioPath), Path.GetFullPath(publishedManifest.MergedAudioPath!));
            Assert.Empty(publishedManifest.RawChunkPaths);
            Assert.Empty(publishedManifest.LoopbackCaptureSegments);
            Assert.Equal(expectedReclaimedBytes, result.BytesReclaimed);

            Assert.True(File.Exists(queuedRawFile));
            Assert.Single(queuedManifest.RawChunkPaths);
            Assert.Single(queuedManifest.LoopbackCaptureSegments);

            Assert.True(File.Exists(missingMergedRawFile));
            Assert.Single(missingMergedManifest.RawChunkPaths);
            Assert.Single(missingMergedManifest.LoopbackCaptureSegments);
            Assert.NotEqual(Path.GetFullPath(missingRetainedPublishedAudioPath), Path.GetFullPath(missingMergedManifest.MergedAudioPath!));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task PrunePublishedSessionsAsync_Reclaims_Lingering_Processing_Audio_For_Already_Pruned_Sessions()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var pathBuilder = new ArtifactPathBuilder();
            var workDir = Path.Combine(root, "work");
            var audioOutputDir = Path.Combine(root, "audio");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(audioOutputDir);
            var manifestStore = new SessionManifestStore(pathBuilder);

            var manifestPath = await CreateSessionAsync(
                manifestStore,
                workDir,
                audioOutputDir,
                "Published Meeting",
                SessionState.Published,
                includeMergedAudio: true);
            var manifest = await manifestStore.LoadAsync(manifestPath);
            await manifestStore.SaveAsync(
                manifest with
                {
                    RawChunkPaths = Array.Empty<string>(),
                    LoopbackCaptureSegments = Array.Empty<LoopbackCaptureSegment>(),
                    MicrophoneChunkPaths = Array.Empty<string>(),
                    MicrophoneCaptureSegments = Array.Empty<MicrophoneCaptureSegment>(),
                },
                manifestPath);

            var sessionRoot = Path.GetDirectoryName(manifestPath)!;
            var processingAudioPath = Path.Combine(sessionRoot, "processing", "merged.wav");
            var retainedPublishedAudioPath = Path.Combine(audioOutputDir, "merged.wav");

            var result = await PublishedSessionWorkCleanupService.PrunePublishedSessionsAsync(
                manifestStore,
                workDir,
                audioOutputDir,
                CancellationToken.None);

            var updatedManifest = await manifestStore.LoadAsync(manifestPath);

            Assert.Equal(1, result.SessionsPruned);
            Assert.True(result.BytesReclaimed >= 0);
            Assert.False(File.Exists(processingAudioPath));
            Assert.True(File.Exists(retainedPublishedAudioPath));
            Assert.Equal(Path.GetFullPath(retainedPublishedAudioPath), Path.GetFullPath(updatedManifest.MergedAudioPath!));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task PrunePublishedSessionsAsync_Skips_Unreadable_Manifests()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var pathBuilder = new ArtifactPathBuilder();
            var workDir = Path.Combine(root, "work");
            var audioOutputDir = Path.Combine(root, "audio");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(audioOutputDir);
            var manifestStore = new SessionManifestStore(pathBuilder);

            var manifestPath = await CreateSessionAsync(
                manifestStore,
                workDir,
                audioOutputDir,
                "Published Meeting",
                SessionState.Published,
                includeMergedAudio: true);
            var badManifestDir = Path.Combine(workDir, "empty-manifest");
            Directory.CreateDirectory(badManifestDir);
            await File.WriteAllTextAsync(Path.Combine(badManifestDir, "manifest.json"), string.Empty);

            var result = await PublishedSessionWorkCleanupService.PrunePublishedSessionsAsync(
                manifestStore,
                workDir,
                audioOutputDir,
                CancellationToken.None);

            var publishedManifest = await manifestStore.LoadAsync(manifestPath);

            Assert.Equal(1, result.SessionsPruned);
            Assert.Equal(Path.GetFullPath(Path.Combine(audioOutputDir, "merged.wav")), Path.GetFullPath(publishedManifest.MergedAudioPath!));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static async Task<string> CreateSessionAsync(
        SessionManifestStore manifestStore,
        string workDir,
        string audioOutputDir,
        string title,
        SessionState state,
        bool includeMergedAudio)
    {
        var manifest = await manifestStore.CreateAsync(
            workDir,
            MeetingPlatform.Teams,
            title,
            Array.Empty<DetectionSignal>());
        var sessionRoot = Path.Combine(workDir, manifest.SessionId);
        var manifestPath = Path.Combine(sessionRoot, "manifest.json");
        var rawDir = Path.Combine(sessionRoot, "raw");
        var processingDir = Path.Combine(sessionRoot, "processing");
        Directory.CreateDirectory(rawDir);
        Directory.CreateDirectory(processingDir);

        var rawChunkPath = Path.Combine(rawDir, "loopback-chunk-0001.wav");
        await WriteSilentWaveFileAsync(rawChunkPath, TimeSpan.FromSeconds(1));

        var manifestMergedAudioPath = includeMergedAudio
            ? Path.Combine(processingDir, "merged.wav")
            : Path.Combine(processingDir, "missing.wav");
        if (includeMergedAudio)
        {
            await WriteSilentWaveFileAsync(manifestMergedAudioPath, TimeSpan.FromSeconds(1));
        }

        var publishedAudioPath = Path.Combine(audioOutputDir, Path.GetFileName(manifestMergedAudioPath));
        await WriteSilentWaveFileAsync(publishedAudioPath, TimeSpan.FromSeconds(1));

        var historicalStart = DateTimeOffset.UtcNow.AddDays(-61).AddMinutes(-1);
        await manifestStore.SaveAsync(
            manifest with
            {
                State = state,
                StartedAtUtc = historicalStart,
                EndedAtUtc = historicalStart.AddMinutes(1),
                RawChunkPaths = [rawChunkPath],
                LoopbackCaptureSegments =
                [
                    new LoopbackCaptureSegment(
                        historicalStart,
                        historicalStart.AddMinutes(1),
                        [rawChunkPath],
                        "loopback-device",
                        "Loopback Device",
                        "Multimedia"),
                ],
                MergedAudioPath = manifestMergedAudioPath,
            },
            manifestPath);

        return manifestPath;
    }

    private static Task WriteSilentWaveFileAsync(string path, TimeSpan duration)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = new WaveFileWriter(path, new WaveFormat(16_000, 16, 1));
        var totalBytes = (int)Math.Round(duration.TotalSeconds * writer.WaveFormat.AverageBytesPerSecond);
        var buffer = new byte[Math.Min(totalBytes, writer.WaveFormat.AverageBytesPerSecond)];
        var remainingBytes = totalBytes;
        while (remainingBytes > 0)
        {
            var bytesToWrite = Math.Min(buffer.Length, remainingBytes);
            writer.Write(buffer, 0, bytesToWrite);
            remainingBytes -= bytesToWrite;
        }

        return Task.CompletedTask;
    }
}
