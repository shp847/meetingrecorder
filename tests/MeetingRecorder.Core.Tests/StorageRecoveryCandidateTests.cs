using System.Diagnostics;
using System.Text;
using MeetingRecorder.App.Services;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Processing;
using MeetingRecorder.Core.Services;
using NAudio.Wave;

namespace MeetingRecorder.Core.Tests;

public sealed class StorageRecoveryCandidateTests
{
    [Theory]
    [InlineData("empty", "Not a WAVE file - no RIFF header", true)]
    [InlineData("nonempty", "Not a WAVE file - no RIFF header", false)]
    [InlineData("file", "Not a WAVE file - no RIFF header", false)]
    [InlineData("growing", "Not a WAVE file - no RIFF header", false)]
    [InlineData("empty", "Different RIFF error", false)]
    [InlineData("protected", "Not a WAVE file - no RIFF header", true)]
    [InlineData("protected-existing", "Not a WAVE file - no RIFF header", false)]
    [InlineData("protected-race", "Not a WAVE file - no RIFF header", true)]
    [InlineData("protected-resume", "Not a WAVE file - no RIFF header", true)]
    public async Task RiffFailureRetriesOnlyWithEmptyLegacyStage(string legacyKind, string error, bool shouldQueue)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        var session = Path.Combine(root, "work", "session");
        var raw = Path.Combine(session, "raw");
        var processing = Path.Combine(session, "processing");
        Directory.CreateDirectory(raw);
        Directory.CreateDirectory(processing);
        try
        {
            var start = DateTimeOffset.UtcNow.AddMinutes(-10);
            var source = WriteWave(raw, "one.wav", start);
            var original = await File.ReadAllBytesAsync(source);
            var legacy = Path.Combine(processing, "automatic-recovery-legacy");
            if (legacyKind == "file") await File.WriteAllTextAsync(legacy, "keep");
            else
            {
                Directory.CreateDirectory(legacy);
                if (legacyKind == "nonempty") await File.WriteAllTextAsync(Path.Combine(legacy, "notes.md"), "keep");
            }
            var model = Path.Combine(root, "model.bin");
            var worker = Path.Combine(root, "worker.bin");
            await File.WriteAllTextAsync(model, "synthetic model");
            await File.WriteAllTextAsync(worker, "synthetic worker");
            var manifestPath = Path.Combine(session, "manifest.json");
            var builder = new ArtifactPathBuilder();
            var store = new SessionManifestStore(builder);
            await store.SaveAsync(new MeetingSessionManifest { SessionId = "riff-retry", DetectedTitle = "Synthetic",
                Platform = MeetingPlatform.Manual, StartedAtUtc = start, EndedAtUtc = start.AddSeconds(1),
                State = SessionState.Failed, RawChunkPaths = [source],
                LoopbackCaptureSegments = [new(start, start.AddSeconds(1), [source], "device", "Speakers", "default")],
                ProcessingOverrides = legacyKind.StartsWith("protected", StringComparison.Ordinal)
                    ? new MeetingProcessingOverrides(null, null, ForceTranscription: true, ProtectExistingPublishedArtifacts: true) : null,
                ErrorSummary = error,
                TranscriptionStatus = new("transcription", StageExecutionState.Failed, start, error) }, manifestPath);
            var active = false;
            var checks = 0;
            var config = Config(root);
            var priorTranscript = Path.Combine(config.TranscriptOutputDir, builder.BuildFileStem(MeetingPlatform.Manual, start, "Synthetic") + ".md");
            if (legacyKind == "protected-existing")
            {
                Directory.CreateDirectory(config.TranscriptOutputDir);
                await File.WriteAllTextAsync(priorTranscript, "preserve transcript");
            }
            async Task<bool> QueueAsync() => await new StorageBlockedCaptureRecoveryService(store, builder).TryQueueNextAsync(config,
                (_, _) => Task.FromResult(true), () => true, _ => active,
                (_, _) => { active = true; return Task.CompletedTask; }, CancellationToken.None,
                _ =>
                {
                    if (legacyKind == "growing" && ++checks == 3) File.WriteAllText(Path.Combine(legacy, "notes.md"), "keep");
                    return 30L * 1024 * 1024 * 1024;
                });
            var queued = await QueueAsync();
            Assert.Equal(shouldQueue, queued);
            if (shouldQueue)
            {
                if (legacyKind == "protected-race")
                {
                    await Assert.ThrowsAnyAsync<IOException>(() => Processor(store, builder, model, worker, () =>
                    {
                        Directory.CreateDirectory(config.TranscriptOutputDir);
                        File.WriteAllText(priorTranscript, "preserve transcript");
                    }).ProcessAsync(manifestPath, config));
                    Assert.Equal("preserve transcript", await File.ReadAllTextAsync(priorTranscript));
                }
                else
                {
                    if (legacyKind == "protected-resume")
                    {
                        await Assert.ThrowsAsync<IOException>(() => Processor(store, builder, model, worker,
                            () => throw new IOException("Synthetic interruption.")).ProcessAsync(manifestPath, config));
                        var failed = await store.LoadAsync(manifestPath);
                        var old = DateTimeOffset.UtcNow.AddDays(-2);
                        await store.SaveAsync(failed with { AutomaticStorageRecoveryFirstFailureAtUtc = old.AddHours(-1),
                            TranscriptionStatus = failed.TranscriptionStatus with { UpdatedAtUtc = old } }, manifestPath);
                        active = false;
                        Assert.True(await QueueAsync());
                    }
                    var result = await Processor(store, builder, model, worker, () => { }).ProcessAsync(manifestPath, config);
                    Assert.True(File.Exists(result.MarkdownPath));
                    Assert.True(File.Exists(result.JsonPath));
                }
                Assert.True(Directory.Exists(legacy));
                Assert.Empty(Directory.EnumerateFileSystemEntries(legacy));
            }
            else if (legacyKind == "file") Assert.Equal("keep", await File.ReadAllTextAsync(legacy));
            else if (legacyKind is "nonempty" or "growing") Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(legacy, "notes.md")));
            else
            {
                Assert.Empty(Directory.EnumerateFileSystemEntries(legacy));
                if (legacyKind == "protected-existing") Assert.Equal("preserve transcript", await File.ReadAllTextAsync(priorTranscript));
            }
            Assert.Equal(original, await File.ReadAllBytesAsync(source));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task QueueFailureDoesNotRollBackOverNewUnknownMetadata()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        var session = Path.Combine(root, "work", "session");
        var raw = Path.Combine(session, "raw");
        Directory.CreateDirectory(raw);
        try
        {
            var start = DateTimeOffset.UtcNow.AddMinutes(-2);
            var source = WriteWave(raw, "one.wav", start);
            var original = await File.ReadAllBytesAsync(source);
            await File.WriteAllTextAsync(Path.Combine(root, "model.bin"), "synthetic model");
            var path = Path.Combine(session, "manifest.json");
            var builder = new ArtifactPathBuilder();
            var store = new SessionManifestStore(builder);
            await store.SaveAsync(new MeetingSessionManifest { SessionId = "queue-edit", DetectedTitle = "Synthetic",
                Platform = MeetingPlatform.Manual, StartedAtUtc = start, EndedAtUtc = start.AddSeconds(1),
                State = SessionState.Failed, RawChunkPaths = [source], ErrorSummary = "There is not enough space on the disk.",
                TranscriptionStatus = new("transcription", StageExecutionState.Failed, DateTimeOffset.UtcNow.AddDays(-2), "Disk full") }, path);
            string? edited = null;
            var queued = await new StorageBlockedCaptureRecoveryService(store, builder).TryQueueNextAsync(Config(root),
                (_, _) => Task.FromResult(true), () => true, _ => false, (_, _) =>
                {
                    var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
                    json["futureField"] = "keep";
                    edited = json.ToJsonString();
                    File.WriteAllText(path, edited);
                    throw new IOException("Synthetic queue failure.");
                }, CancellationToken.None, _ => 30L * 1024 * 1024 * 1024);
            Assert.False(queued);
            Assert.NotNull(edited);
            Assert.Equal(edited, await File.ReadAllTextAsync(path));
            Assert.Equal(original, await File.ReadAllBytesAsync(source));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("root")]
    [InlineData("nested")]
    [InlineData("rename")]
    public async Task ConcurrentMeetingChangesAreNotOverwritten(string scenario)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        var session = Path.Combine(root, "work", "session");
        var raw = Path.Combine(session, "raw");
        Directory.CreateDirectory(raw);
        try
        {
            var start = DateTimeOffset.UtcNow.AddMinutes(-2);
            var source = WriteWave(raw, "one.wav", start);
            var original = await File.ReadAllBytesAsync(source);
            var model = Path.Combine(root, "model.bin");
            var worker = Path.Combine(root, "worker.bin");
            await File.WriteAllTextAsync(model, "synthetic model");
            await File.WriteAllTextAsync(worker, "synthetic worker");
            var manifestPath = Path.Combine(session, "manifest.json");
            var builder = new ArtifactPathBuilder();
            var store = new SessionManifestStore(builder);
            var old = DateTimeOffset.UtcNow.AddDays(-2);
            await store.SaveAsync(new MeetingSessionManifest { SessionId = "candidate-edit", DetectedTitle = "Synthetic",
                Platform = MeetingPlatform.Manual, StartedAtUtc = start, EndedAtUtc = start.AddSeconds(1),
                State = SessionState.Failed, RawChunkPaths = [source],
                ErrorSummary = "There is not enough space on the disk.",
                TranscriptionStatus = new("transcription", StageExecutionState.Failed, old, "Disk full") }, manifestPath);
            var config = Config(root);
            var active = false;
            Assert.True(await new StorageBlockedCaptureRecoveryService(store, builder).TryQueueNextAsync(config,
                (_, _) => Task.FromResult(true), () => true, _ => active,
                (_, _) => { active = true; return Task.CompletedTask; }, CancellationToken.None,
                _ => 30L * 1024 * 1024 * 1024));
            var edit = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
            if (scenario == "nested") edit["processingOverrides"]!["futureField"] = "keep";
            if (scenario == "root") edit["futureField"] = "keep";
            var editedJson = edit.ToJsonString();
            var tag = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(Path.GetFullPath(manifestPath).ToUpperInvariant())));
            var receipt = Path.Combine(root, "app", "rename-transactions", "m-" + tag + "-" + Guid.NewGuid().ToString("N"), "transaction.json");
            var processor = Processor(store, builder, model, worker, () =>
            {
                if (scenario != "rename") File.WriteAllText(manifestPath, editedJson);
                else { Directory.CreateDirectory(Path.GetDirectoryName(receipt)!); File.WriteAllText(receipt, "pending rename"); }
            });
            if (scenario == "rename")
            {
                await Assert.ThrowsAsync<IOException>(() => processor.ProcessAsync(manifestPath, config));
                Assert.Equal("pending rename", await File.ReadAllTextAsync(receipt));
            }
            else
            {
                await Assert.ThrowsAsync<AutomaticRecoveryConflictException>(() => processor.ProcessAsync(manifestPath, config));
                Assert.Equal(editedJson, await File.ReadAllTextAsync(manifestPath));
            }
            Assert.Equal(original, await File.ReadAllBytesAsync(source));
            Assert.Empty(Directory.Exists(config.TranscriptOutputDir) ? Directory.GetFiles(config.TranscriptOutputDir, "*.md") : []);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchedulerResumesInterruptedSingleTrackWithoutReplacingUserData(bool terminateWorker)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        var session = Path.Combine(root, "work", "session");
        var raw = Path.Combine(session, "raw");
        Directory.CreateDirectory(raw);
        Process? child = null;
        try
        {
            var start = DateTimeOffset.UtcNow.AddMinutes(-10);
            var sources = new[] { WriteWave(raw, "one.wav", start), WriteWave(raw, "two.wav", start.AddSeconds(5)) };
            var originals = sources.Select(File.ReadAllBytes).ToArray();
            var model = Path.Combine(root, "model.bin");
            var worker = Path.Combine(root, "worker.bin");
            await File.WriteAllTextAsync(model, "synthetic model");
            await File.WriteAllTextAsync(worker, "synthetic worker");
            var manifestPath = Path.Combine(session, "manifest.json");
            var builder = new ArtifactPathBuilder();
            var store = new SessionManifestStore(builder);
            var old = DateTimeOffset.UtcNow.AddDays(-2);
            await store.SaveAsync(new MeetingSessionManifest { SessionId = "candidate", DetectedTitle = "Synthetic",
                Platform = MeetingPlatform.Manual, StartedAtUtc = start, EndedAtUtc = start.AddSeconds(6),
                State = SessionState.Failed, RawChunkPaths = sources,
                LoopbackCaptureSegments = [new(start, start.AddSeconds(1), [sources[0]], "device", "Speakers", "default"),
                    new(start.AddSeconds(5), start.AddSeconds(6), [sources[1]], "device", "Speakers", "default")],
                ErrorSummary = "There is not enough space on the disk.",
                TranscriptionStatus = new("transcription", StageExecutionState.Failed, old, "Disk full") }, manifestPath);
            var config = Config(root);
            var active = false;
            async Task<bool> QueueAsync() => await new StorageBlockedCaptureRecoveryService(store, builder).TryQueueNextAsync(
                config, (_, _) => Task.FromResult(true), () => true, _ => active,
                (_, _) => { active = true; return Task.CompletedTask; }, CancellationToken.None,
                _ => 30L * 1024 * 1024 * 1024);
            Assert.True(await QueueAsync());
            if (terminateWorker)
            {
                var ready = Path.Combine(root, "child-ready");
                static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
                var assemblyDirectory = Quote(Path.GetDirectoryName(typeof(StorageRecoveryCandidateTests).Assembly.Location)!);
                var script = "$ErrorActionPreference='Stop'; $d=" + assemblyDirectory + "; " +
                    "@('xunit.abstractions.dll','xunit.assert.dll','xunit.core.dll','NAudio.Core.dll','NAudio.dll','NAudio.Wasapi.dll','MeetingRecorder.Core.dll','MeetingRecorder.App.dll','MeetingRecorder.Core.Tests.dll') | " +
                    "ForEach-Object { [void][Reflection.Assembly]::LoadFrom((Join-Path $d $_)) }; " +
                    "$m=[MeetingRecorder.Core.Tests.StorageRecoveryCandidateTests].GetMethod('HoldDuringSecondPart',[Reflection.BindingFlags]'Static,NonPublic'); " +
                    "$m.Invoke($null,@(" + Quote(root) + "," + Quote(ready) + "))";
                var info = new ProcessStartInfo("pwsh.exe") { UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardError = true, RedirectStandardOutput = true };
                info.ArgumentList.Add("-NoProfile"); info.ArgumentList.Add("-EncodedCommand");
                info.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
                child = Process.Start(info) ?? throw new InvalidOperationException("Synthetic worker did not start.");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                while (!File.Exists(ready))
                {
                    if (child.HasExited) throw new InvalidOperationException(await child.StandardError.ReadToEndAsync());
                    await Task.Delay(50, timeout.Token);
                }
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            else
            {
                var calls = 0;
                await Assert.ThrowsAsync<IOException>(() => Processor(store, builder, model, worker,
                    () => { if (++calls == 2) throw new IOException("Synthetic interruption."); }).ProcessAsync(manifestPath, config));
                Assert.Equal(2, calls);
            }
            var staged = Path.Combine(session, "processing", "segmented-capture-stage");
            var note = Path.Combine(staged, "user.md");
            await File.WriteAllTextAsync(note, "preserve user text");
            var failed = await store.LoadAsync(manifestPath);
            await store.SaveAsync(failed with { State = SessionState.Failed, ErrorSummary = "Synthetic worker stopped.",
                AutomaticStorageRecoveryFirstFailureAtUtc = old.AddHours(-1),
                TranscriptionStatus = failed.TranscriptionStatus with { State = StageExecutionState.Failed, UpdatedAtUtc = old } }, manifestPath);
            active = false;
            var queued = false;
            for (var attempt = 0; !queued && attempt < 21; attempt++)
            {
                queued = await QueueAsync();
                if (!queued && attempt < 20) await Task.Delay(100);
            }
            Assert.True(queued);
            var resumedCalls = 0;
            var result = await Processor(store, builder, model, worker, () => resumedCalls++).ProcessAsync(manifestPath, config);
            Assert.Equal(1, resumedCalls);
            Assert.Contains("timing is uncertain", await File.ReadAllTextAsync(result.MarkdownPath));
            Assert.True(File.Exists(result.JsonPath));
            Assert.Equal("preserve user text", await File.ReadAllTextAsync(note));
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(session, "processing"), "automatic-recovery-*"));
            var copies = Directory.GetFiles(staged, "*.wav", SearchOption.AllDirectories);
            Assert.NotEmpty(copies);
            var cleanup = await PublishedPartialRecoveryMaintenance.RunAsync(store, manifestPath, config, () => true,
                CancellationToken.None, externalWorkerRunning: () => false);
            var status = await PublishedPartialRecoveryMaintenance.ReadStatusAsync(manifestPath, CancellationToken.None);
            Assert.True(cleanup.BytesReclaimed > 0, $"No verified copies reclaimed: {status ?? "none"}");
            Assert.All(copies, copy => Assert.False(File.Exists(copy)));
            Assert.Equal("preserve user text", await File.ReadAllTextAsync(note));
            Assert.True(File.Exists(result.MarkdownPath));
            Assert.True(File.Exists(result.JsonPath));
            for (var index = 0; index < sources.Length; index++) Assert.Equal(originals[index], await File.ReadAllBytesAsync(sources[index]));
        }
        finally
        {
            if (child is not null) { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } child.Dispose(); }
            for (var attempt = 0; Directory.Exists(root); attempt++)
                try { Directory.Delete(root, true); } catch (IOException) when (attempt < 20) { await Task.Delay(100); }
        }
    }

    internal static void HoldDuringSecondPart(string root, string ready)
    {
        using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        var store = new SessionManifestStore(new ArtifactPathBuilder());
        var calls = 0;
        Processor(store, store.PathBuilder, Path.Combine(root, "model.bin"), Path.Combine(root, "worker.bin"), () =>
        {
            if (++calls != 2) return;
            File.WriteAllText(ready, "ready");
            Thread.Sleep(Timeout.Infinite);
        }).ProcessAsync(Path.Combine(root, "work", "session", "manifest.json"), Config(root)).GetAwaiter().GetResult();
    }

    private static SessionProcessor Processor(SessionManifestStore store, ArtifactPathBuilder builder, string model, string worker, Action onRun) =>
        new(store, builder, new WaveChunkMerger(), new Provider(model, worker, onRun), new NoDiarization(),
            new TranscriptRenderer(), new FilePublishService());

    private static AppConfig Config(string root) => new() { WorkDir = Path.Combine(root, "work"),
        AudioOutputDir = Path.Combine(root, "audio"), TranscriptOutputDir = Path.Combine(root, "text"),
        TranscriptionModelPath = Path.Combine(root, "model.bin"), TranscriptionProviderPreference = TranscriptionProviderPreference.WhisperNet };

    private static string WriteWave(string root, string name, DateTimeOffset start)
    {
        var path = Path.Combine(root, name);
        using (var wave = new WaveFileWriter(path, new WaveFormat(16000, 16, 1))) wave.Write(new byte[32000], 0, 32000);
        File.SetCreationTimeUtc(path, start.UtcDateTime);
        File.SetLastWriteTimeUtc(path, start.AddSeconds(1).UtcDateTime);
        return path;
    }

    private sealed class Provider(string model, string worker, Action onRun) : IProfileBoundTranscriptionProvider
    {
        public string ProviderId => "synthetic";
        public string ModelPath => model;
        public string WorkerAssemblyPath => worker;
        public string LanguagePolicy => "synthetic-v1";
        public Task<TranscriptionResult> TranscribeAsync(string audioPath, CancellationToken token)
        {
            onRun();
            return Task.FromResult(new TranscriptionResult([new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), null, "Synthetic")], "en", null));
        }
    }

    private sealed class NoDiarization : IDiarizationProvider
    {
        public Task<DiarizationResult> ApplySpeakerLabelsAsync(string audioPath, IReadOnlyList<TranscriptSegment> segments, CancellationToken token) =>
            throw new InvalidOperationException("Split recovery should not start diarization.");
    }
}
