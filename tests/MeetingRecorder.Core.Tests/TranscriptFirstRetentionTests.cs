using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;
using MeetingRecorder.App.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class TranscriptFirstRetentionTests
{
    [Theory]
    [InlineData(43218196582L, true)] // Approximately 40.25 GiB free.
    [InlineData(51539607551L, true)] // One byte below 48 GiB.
    [InlineData(51539607552L, false)]
    public void PressureEvictionUsesTheRecordingDriveBoundary(long freeBytes, bool expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var audio = Path.Combine(root, "synthetic.wav");
            File.WriteAllBytes(audio, [1]);
            var now = DateTimeOffset.UtcNow;
            File.SetLastWriteTimeUtc(audio, now.AddDays(-31).UtcDateTime);
            Assert.Equal(expected, TranscriptFirstRetention.EligibleForPressureEviction(now.AddDays(-31), now,
                [audio], _ => freeBytes));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, true, false, false, true)]
    [InlineData(true, true, false, false, true)]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(true, true, true, false, false)]
    [InlineData(false, true, false, true, false)]
    public async Task LowSpaceEvictsOldVerifiedAudioWithoutExpiringCloudCopy(bool manifestless, bool lowSpace, bool replaced, bool held, bool expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var scope = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        try
        {
            var work = Path.Combine(root, "work");
            var session = Path.Combine(work, "session");
            var audioRoot = Path.Combine(root, "audio");
            var transcriptRoot = Path.Combine(root, "transcripts");
            var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcriptRoot);
            foreach (var directory in new[] { session, audioRoot, sidecars }) Directory.CreateDirectory(directory);
            var builder = new ArtifactPathBuilder();
            var now = DateTimeOffset.UtcNow;
            var started = now.AddDays(-45);
            var manifest = new MeetingSessionManifest { SessionId = "session", DetectedTitle = "Old meeting",
                StartedAtUtc = started, EndedAtUtc = started.AddHours(1), Platform = MeetingPlatform.Manual,
                State = SessionState.Published };
            var stem = builder.BuildFileStem(manifest.Platform, manifest.StartedAtUtc, manifest.DetectedTitle);
            var audio = Path.Combine(audioRoot, stem + ".wav");
            var markdown = Path.Combine(transcriptRoot, stem + ".md");
            var json = Path.Combine(sidecars, stem + ".json");
            var ready = Path.Combine(sidecars, stem + ".ready");
            using (var writer = new NAudio.Wave.WaveFileWriter(audio, new NAudio.Wave.WaveFormat(16000, 16, 1))) writer.WriteSample(0.1f);
            if (!replaced) File.SetLastWriteTimeUtc(audio, started.UtcDateTime);
            await File.WriteAllTextAsync(markdown, "- Session ID: session\n\nKeep these words.");
            await File.WriteAllTextAsync(json, """{"sessionId":"session","segments":[{"text":"Keep these words."}]}""");
            await File.WriteAllTextAsync(ready, "ready");
            var config = new AppConfig { WorkDir = work, AudioOutputDir = audioRoot, TranscriptOutputDir = transcriptRoot };
            var requested = 0;
            Task<int> Apply(IReadOnlyList<string> files, bool delete, Action check, Func<Task>? beforeDelete)
            {
                Assert.False(delete);
                Assert.Null(beforeDelete);
                Assert.Equal(audio, Assert.Single(files));
                requested++;
                return Task.FromResult(1);
            }
            long Free(string _) => lowSpace ? 40L * 1024 * 1024 * 1024 : 48L * 1024 * 1024 * 1024;
            PublishedSessionWorkCleanupResult result;
            if (manifestless)
            {
                var meeting = new MeetingOutputRecord(stem, "Old meeting", started, MeetingPlatform.Manual,
                    TimeSpan.FromHours(1), audio, markdown, json, ready, null, null, [], false, null);
                result = await ManifestlessAudioRetention.RunAsync(meeting, config, () => true, CancellationToken.None,
                    _ => true, Apply, Free);
            }
            else
            {
                var store = new SessionManifestStore(builder);
                var path = Path.Combine(session, "manifest.json");
                await store.SaveAsync(manifest, path);
                if (held) await File.WriteAllTextAsync(Path.Combine(session, "keep-audio"), "");
                result = await TranscriptFirstRetention.RunAsync(store, path, config, () => true, _ => false, CancellationToken.None,
                    Free, _ => true, Apply);
                Assert.Null((await store.LoadAsync(path)).PlaybackAudioExpiryStartedAtUtc);
            }
            Assert.Equal(expected ? 1 : 0, requested);
            Assert.Equal(expected ? 1 : 0, result.RetentionCandidates);
            Assert.True(File.Exists(audio));
            Assert.True(File.Exists(markdown));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task TranscriptVerificationSkipsContentThatIsNotFullyLocal()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var markdown = Path.Combine(root, "meeting.md");
            var json = Path.Combine(root, "meeting.json");
            var ready = Path.Combine(root, "meeting.ready");
            await File.WriteAllTextAsync(markdown, "transcript");
            await File.WriteAllTextAsync(json, "not valid JSON");
            await File.WriteAllTextAsync(ready, "ready");

            var verified = await TranscriptFirstRetention.HasVerifiedTranscriptAsync(markdown, json, ready, "session",
                CancellationToken.None, path => path != json);

            Assert.False(verified);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ReceiptReplacementRetriesWhileDestinationIsTemporarilyLocked()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var destination = Path.Combine(root, "state.json");
            var temporary = Path.Combine(root, "candidate.tmp");
            await File.WriteAllTextAsync(destination, "old receipt");
            await File.WriteAllTextAsync(temporary, "new receipt");
            await using (var held = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var replace = ManifestlessAudioRetention.ReplaceFileWithRetryAsync(temporary, destination, CancellationToken.None);
                await Task.Delay(250);
                Assert.False(replace.IsCompleted);
                await held.DisposeAsync();
                await replace;
            }
            Assert.Equal("new receipt", await File.ReadAllTextAsync(destination));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(0x00000020, true)]
    [InlineData(0x00080020, true)]
    [InlineData(0x00001020, false)]
    [InlineData(0x00040020, false)]
    [InlineData(0x00400020, false)]
    public void CloudFilesThatWouldRecallDataAreNotReadDuringRetention(int attributes, bool expected)
    {
        Assert.Equal(expected, TranscriptFirstRetention.IsFullyLocal((FileAttributes)attributes));
    }

    [Fact]
    public async Task FileIdentityRemainsReadableWhileExpiryHoldsItsDeleteHandle()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "audio.wav");
            await File.WriteAllTextAsync(path, "synthetic audio");
            var version = ManifestlessAudioRetention.ReadVersions([path]);
            using (var lease = OpenMetadataDeleteHandle(path, 0x10080, (uint)FileShare.Read, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero))
            {
                Assert.False(lease.IsInvalid);
                Assert.True(ManifestlessAudioRetention.MatchesPresentVersions(version, [path]));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateFileW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenMetadataDeleteHandle(
        string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [Fact]
    public async Task IdleHashVerifiesStreamsLargerThanTheOldLimit()
    {
        const long length = 257L * 1024 * 1024;
        using var expectedStream = new ZeroStream(length);
        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expectedStream));
        using var actualStream = new ZeroStream(length);
        var checks = 0;
        var actual = await IdleRetentionHash.ComputeAsync(actualStream, () => checks++, CancellationToken.None);
        Assert.Equal(expected, actual);
        Assert.True(checks > 1);
    }

    [Fact]
    public async Task IdleHashCancelsWhileAReadIsInFlight()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new BlockingReadStream();
        var hashing = IdleRetentionHash.ComputeAsync(stream, () => { }, cancellation.Token);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hashing);
    }

    private sealed class BlockingReadStream : Stream
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ZeroStream(long length) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, length - _position);
            Array.Clear(buffer, offset, read);
            _position += read;
            return read;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = (int)Math.Min(buffer.Length, length - _position);
            buffer.Span[..read].Clear();
            _position += read;
            return ValueTask.FromResult(read);
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownManifestDataDefersFailedAudioExpiry(bool nested)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var raw = Path.Combine(root, "session", "raw");
        Directory.CreateDirectory(raw);
        try
        {
            var wav = Path.Combine(raw, "capture.wav");
            await File.WriteAllBytesAsync(wav, [1, 2, 3]);
            File.SetCreationTimeUtc(wav, DateTime.UtcNow.AddDays(-100));
            File.SetLastWriteTimeUtc(wav, DateTime.UtcNow.AddDays(-100));
            var failedAt = DateTimeOffset.UtcNow.AddDays(-61);
            var path = Path.Combine(root, "session", "manifest.json");
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            await store.SaveAsync(new MeetingSessionManifest { SessionId = "unknown-retention", StartedAtUtc = failedAt,
                State = SessionState.Failed, RawChunkPaths = [wav], ProcessingOverrides = new MeetingProcessingOverrides(null, null),
                TranscriptionStatus = new("transcription", StageExecutionState.Failed, failedAt, "Failed") }, path);
            var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            if (nested) json["processingOverrides"]!["futureField"] = "keep";
            else json["futureField"] = "keep";
            var edited = json.ToJsonString();
            await File.WriteAllTextAsync(path, edited);
            var config = new AppConfig { AudioOutputDir = Path.Combine(root, "audio"), TranscriptOutputDir = Path.Combine(root, "text") };
            var result = await TranscriptFirstRetention.RunAsync(store, path, config, () => true, _ => true,
                CancellationToken.None, availableFreeBytes: _ => 0);
            Assert.Equal(0, result.BytesReclaimed);
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(wav));
            Assert.Equal(edited, await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(59, true, true, false, 0, false)]
    [InlineData(61, false, true, false, 0, false)]
    [InlineData(61, true, false, false, 0, false)]
    [InlineData(61, true, true, false, 0, true)]
    [InlineData(1, true, true, true, 61, true)]
    [InlineData(1, true, true, true, 59, false)]
    [InlineData(1, true, true, false, 61, false)]
    [InlineData(-1, true, true, true, 61, false)]
    public async Task OldFailedAudioRequiresBothTerminalQueueEvidenceAndLowSpace(int age, bool terminal, bool lowSpace,
        bool requireNew, int firstFailureAge, bool shouldExpire)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var raw = Path.Combine(root, "session", "raw");
        Directory.CreateDirectory(raw);
        try
        {
            var wav = Path.Combine(raw, "capture.wav");
            await File.WriteAllBytesAsync(wav, new byte[128]);
            File.SetCreationTimeUtc(wav, DateTime.UtcNow.AddDays(-100));
            File.SetLastWriteTimeUtc(wav, DateTime.UtcNow.AddDays(-100));
            var other = Path.Combine(raw, "other.wav");
            await File.WriteAllBytesAsync(other, new byte[128]);
            var manifestPath = Path.Combine(root, "session", "manifest.json");
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var failure = DateTimeOffset.UtcNow.AddDays(-age);
            await store.SaveAsync(new MeetingSessionManifest
            {
                SessionId = "retention-test", StartedAtUtc = failure, State = SessionState.Failed,
                ProcessingOverrides = requireNew ? new MeetingProcessingOverrides(null, null, RequireNewPublishedArtifacts: true) : null,
                AutomaticStorageRecoveryAttemptCount = firstFailureAge > 0 ? 1 : 0,
                AutomaticStorageRecoveryFirstFailureAtUtc = firstFailureAge > 0 ? DateTimeOffset.UtcNow.AddDays(-firstFailureAge) : null,
                RawChunkPaths = [wav], TranscriptionStatus = new("transcription", StageExecutionState.Failed, failure, "Failed"),
            }, manifestPath);
            var config = new AppConfig { AudioOutputDir = Path.Combine(root, "audio"), TranscriptOutputDir = Path.Combine(root, "transcript") };
            var result = await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => terminal,
                CancellationToken.None, availableFreeBytes: _ => lowSpace ? 0 : TranscriptFirstRetention.LowSpaceBytes);
            Assert.Equal(shouldExpire ? 128 : 0, result.BytesReclaimed);
            Assert.Equal(!shouldExpire, File.Exists(wav));
            Assert.True(File.Exists(other));
            var saved = await store.LoadAsync(manifestPath);
            Assert.Equal(shouldExpire, saved.FailedAudioExpiredAtUtc is not null);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedAudioChangedAfterReviewStartedIsPreserved(bool backdateLastWrite)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var raw = Path.Combine(root, "session", "raw");
        Directory.CreateDirectory(raw);
        try
        {
            var wav = Path.Combine(raw, "capture.wav");
            await File.WriteAllBytesAsync(wav, [1, 2, 3]);
            if (backdateLastWrite) File.SetLastWriteTimeUtc(wav, DateTime.UtcNow.AddDays(-100));
            else File.SetCreationTimeUtc(wav, DateTime.UtcNow.AddDays(-100));
            var oldChunk = Path.Combine(raw, "earlier.wav");
            await File.WriteAllBytesAsync(oldChunk, [4, 5, 6]);
            File.SetCreationTimeUtc(oldChunk, DateTime.UtcNow.AddDays(-100));
            File.SetLastWriteTimeUtc(oldChunk, DateTime.UtcNow.AddDays(-100));
            var failedAt = DateTimeOffset.UtcNow.AddDays(-61);
            var manifestPath = Path.Combine(root, "session", "manifest.json");
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            await store.SaveAsync(new MeetingSessionManifest { SessionId = "edited-failed-audio", StartedAtUtc = failedAt,
                State = SessionState.Failed, RawChunkPaths = [oldChunk, wav],
                TranscriptionStatus = new("transcription", StageExecutionState.Failed, failedAt, "Failed") }, manifestPath);
            var config = new AppConfig { AudioOutputDir = Path.Combine(root, "audio"), TranscriptOutputDir = Path.Combine(root, "transcript") };
            var result = await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => true,
                CancellationToken.None, availableFreeBytes: _ => 0);
            Assert.Equal(0, result.BytesReclaimed);
            Assert.True(File.Exists(oldChunk));
            Assert.True(File.Exists(wav));
            var saved = await store.LoadAsync(manifestPath);
            Assert.Null(saved.FailedAudioExpiredAtUtc);
            Assert.Contains(wav, saved.RawChunkPaths);
            File.SetCreationTimeUtc(wav, DateTime.UtcNow.AddDays(-100));
            File.SetLastWriteTimeUtc(wav, DateTime.UtcNow.AddDays(-100));
            using (var editor = new FileStream(wav, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                await Assert.ThrowsAsync<IOException>(() => TranscriptFirstRetention.RunAsync(store, manifestPath, config,
                    () => true, _ => true, CancellationToken.None, availableFreeBytes: _ => 0));
                Assert.True(File.Exists(oldChunk));
                Assert.True(File.Exists(wav));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(29, 30, false)]
    [InlineData(30, 30, true)]
    [InlineData(119, 120, false)]
    [InlineData(120, 120, true)]
    public void UsesSeparateLocalAndCloudDeadlines(int elapsedDays, int deadline, bool eligible)
    {
        var verified = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(eligible, TranscriptFirstRetention.HasExpired(verified, verified.AddDays(elapsedDays), deadline));
    }

    [Theory]
    [InlineData(3, 3, false, false, true)]
    [InlineData(2, 3, false, false, false)]
    [InlineData(2, 3, true, false, false)]
    [InlineData(2, 3, true, true, true)]
    [InlineData(0, 3, true, true, true)]
    [InlineData(0, 3, false, true, false)]
    public void MissingPlaybackPartsOnlyAllowResumingAnAdmittedExpiry(int present, int expected, bool expire, bool started, bool allowed)
    {
        Assert.Equal(allowed, TranscriptFirstRetention.CanProcessPlaybackParts(present, expected, expire, started));
    }

    [Fact]
    public async Task FailedAudioCleanupResumesInBoundedBatchesWithoutRemovingUnownedFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var session = Path.Combine(root, "session");
        var raw = Path.Combine(session, "raw");
        Directory.CreateDirectory(raw);
        try
        {
            var chunks = Enumerable.Range(0, 260).Select(i => Path.Combine(raw, $"chunk-{i:0000}.wav")).ToArray();
            foreach (var chunk in chunks)
            {
                await File.WriteAllBytesAsync(chunk, [1, 2, 3]);
                File.SetCreationTimeUtc(chunk, DateTime.UtcNow.AddDays(-100));
                File.SetLastWriteTimeUtc(chunk, DateTime.UtcNow.AddDays(-100));
            }
            var unrelated = Path.Combine(raw, "unowned.wav");
            await File.WriteAllBytesAsync(unrelated, [4, 5]);
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var manifestPath = Path.Combine(session, "manifest.json");
            var failedAt = DateTimeOffset.UtcNow.AddDays(-61);
            await store.SaveAsync(new MeetingSessionManifest { SessionId = "batch-test", StartedAtUtc = failedAt,
                State = SessionState.Failed, RawChunkPaths = chunks,
                TranscriptionStatus = new("transcription", StageExecutionState.Failed, failedAt, "Failed") }, manifestPath);
            var config = new AppConfig { AudioOutputDir = Path.Combine(root, "audio"), TranscriptOutputDir = Path.Combine(root, "transcript") };

            var first = await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => true,
                CancellationToken.None, availableFreeBytes: _ => 0);
            var afterFirst = await store.LoadAsync(manifestPath);
            Assert.Equal(256 * 3, first.BytesReclaimed);
            Assert.Null(afterFirst.FailedAudioExpiredAtUtc);
            Assert.Equal(260, afterFirst.RawChunkPaths.Count);
            Assert.Equal(4, chunks.Count(File.Exists));

            var second = await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => true,
                CancellationToken.None, availableFreeBytes: _ => 0);
            var afterSecond = await store.LoadAsync(manifestPath);
            Assert.Equal(4 * 3, second.BytesReclaimed);
            Assert.NotNull(afterSecond.FailedAudioExpiredAtUtc);
            Assert.Empty(afterSecond.RawChunkPaths);
            Assert.True(File.Exists(unrelated));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task VerifiedDuplicateWorkAudioCanBeRemovedWithoutTouchingThePublishedMeeting()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work", "meeting");
        var raw = Path.Combine(work, "raw");
        var processing = Path.Combine(work, "processing");
        Directory.CreateDirectory(raw);
        Directory.CreateDirectory(processing);
        try
        {
            var config = new AppConfig { AudioOutputDir = Path.Combine(root, "audio"), TranscriptOutputDir = Path.Combine(root, "text") };
            Directory.CreateDirectory(config.AudioOutputDir);
            var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
            Directory.CreateDirectory(sidecars);
            var builder = new ArtifactPathBuilder();
            var now = DateTimeOffset.UtcNow;
            var stem = builder.BuildFileStem(MeetingPlatform.Manual, now, "Retention test");
            var capture = Path.Combine(raw, "capture.wav");
            var workAudio = Path.Combine(processing, stem + ".wav");
            var playback = Path.Combine(config.AudioOutputDir, stem + ".wav");
            var markdown = Path.Combine(config.TranscriptOutputDir, stem + ".md");
            var json = Path.Combine(sidecars, stem + ".json");
            var ready = Path.Combine(sidecars, stem + ".ready");
            foreach (var path in new[] { capture, workAudio, playback })
            {
                using var audio = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(16000, 16, 1));
                audio.Write(new byte[128], 0, 128);
            }
            var expected = new FileInfo(capture).Length + new FileInfo(workAudio).Length;
            await File.WriteAllTextAsync(markdown, "- Session ID: keep-text\n\n## Transcript");
            await File.WriteAllTextAsync(json, """{"SessionId":"keep-text","segments":[{"text":"Verified text"}]}""");
            await File.WriteAllTextAsync(ready, "ready");
            var store = new SessionManifestStore(builder);
            var manifestPath = Path.Combine(work, "manifest.json");
            await store.SaveAsync(new MeetingSessionManifest { SessionId = "keep-text", DetectedTitle = "Retention test",
                Platform = MeetingPlatform.Manual, StartedAtUtc = now, State = SessionState.Published,
                RawChunkPaths = [capture], MergedAudioPath = workAudio, PublishStatus = new("publish", StageExecutionState.Succeeded, now, null) }, manifestPath);

            await File.WriteAllTextAsync(Path.Combine(work, "keep-audio"), "");
            var protectedResult = await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => false, CancellationToken.None);
            Assert.Equal(0, protectedResult.BytesReclaimed);
            File.Delete(Path.Combine(work, "keep-audio"));
            var unprotected = await store.LoadAsync(manifestPath);
            await store.SaveAsync(unprotected with { ProcessingOverrides = new MeetingProcessingOverrides(null, null,
                ProtectExistingPublishedArtifacts: true) }, manifestPath);
            var protectedArtifacts = await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => false, CancellationToken.None);
            Assert.Equal(0, protectedArtifacts.BytesReclaimed);
            Assert.True(File.Exists(capture));
            Assert.True(File.Exists(workAudio));
            await store.SaveAsync(unprotected, manifestPath);
            var originalChunk = await File.ReadAllBytesAsync(capture);
            var changedChunk = (byte[])originalChunk.Clone();
            changedChunk[^1] ^= 1;
            await File.WriteAllBytesAsync(capture, changedChunk);
            var differentChunk = await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => false, CancellationToken.None);
            Assert.Equal(0, differentChunk.BytesReclaimed);
            Assert.True(File.Exists(capture));
            Assert.True(File.Exists(workAudio));
            await File.WriteAllBytesAsync(capture, originalChunk);
            using (var busyPlayback = new FileStream(playback, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                await Assert.ThrowsAsync<IOException>(() => TranscriptFirstRetention.RunAsync(
                    store, manifestPath, config, () => true, _ => false, CancellationToken.None));
                Assert.True(File.Exists(capture));
                Assert.True(File.Exists(workAudio));
            }
            var checks = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TranscriptFirstRetention.RunAsync(
                store, manifestPath, config, () => ++checks < 5, _ => false, CancellationToken.None));
            Assert.True(File.Exists(capture));
            Assert.True(File.Exists(workAudio));
            using (new FileStream(playback, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            var result = await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => false, CancellationToken.None);
            Assert.Equal(expected, result.BytesReclaimed);
            var saved = await store.LoadAsync(manifestPath);
            Assert.NotNull(saved.AudioRetentionVerifiedAtUtc);
            Assert.False(File.Exists(capture));
            Assert.False(File.Exists(workAudio));
            Assert.All(new[] { playback, markdown, json, ready }, path => Assert.True(File.Exists(path)));

            // A replacement at the same path gets its own retention period.
            await store.SaveAsync(saved with { AudioRetentionVerifiedAtUtc = now.AddDays(-121) }, manifestPath);
            var oldVersion = Assert.Single(saved.AudioRetentionPlaybackVersions!);
            var replacement = playback + ".replacement";
            await File.WriteAllBytesAsync(replacement, new byte[oldVersion.Length]);
            File.SetLastWriteTimeUtc(replacement, new DateTime(oldVersion.LastWriteTimeUtcTicks, DateTimeKind.Utc));
            File.Move(replacement, playback, overwrite: true);
            await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => false, CancellationToken.None);
            var replaced = await store.LoadAsync(manifestPath);
            Assert.True(replaced.AudioRetentionVerifiedAtUtc > now.AddMinutes(-1));
            Assert.Equal(oldVersion.Length, Assert.Single(replaced.AudioRetentionPlaybackVersions!).Length);
            Assert.True(File.Exists(playback));

            // A changed file during a previously admitted expiry is protected.
            await store.SaveAsync(replaced with { PlaybackAudioExpiryStartedAtUtc = now.AddDays(-1) }, manifestPath);
            await File.WriteAllBytesAsync(playback, new byte[1024]);
            await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => false, CancellationToken.None);
            var interrupted = await store.LoadAsync(manifestPath);
            Assert.NotNull(interrupted.PlaybackAudioExpiryStartedAtUtc);
            Assert.Null(interrupted.PlaybackAudioExpiredAtUtc);
            Assert.True(File.Exists(playback));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PlaybackStaysLocalUntilAllVerifiedWorkBatchesAreRemoved()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work", "meeting");
        var raw = Path.Combine(work, "raw");
        var processing = Path.Combine(work, "processing");
        var config = new AppConfig { AudioOutputDir = Path.Combine(root, "audio"), TranscriptOutputDir = Path.Combine(root, "text") };
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
        foreach (var directory in new[] { raw, processing, config.AudioOutputDir, sidecars }) Directory.CreateDirectory(directory);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var builder = new ArtifactPathBuilder();
            var stem = builder.BuildFileStem(MeetingPlatform.Manual, now, "Batched cleanup");
            var chunks = Enumerable.Range(0, 260).Select(i => Path.Combine(raw, $"chunk-{i:0000}.wav")).ToArray();
            var merged = Path.Combine(processing, stem + ".wav");
            var playback = Path.Combine(config.AudioOutputDir, stem + ".wav");
            foreach (var path in new[] { merged, playback })
            {
                using var writer = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(16000, 16, 1));
                writer.Write(new byte[128], 0, 128);
            }
            foreach (var chunk in chunks) File.Copy(playback, chunk);
            var markdown = Path.Combine(config.TranscriptOutputDir, stem + ".md");
            await File.WriteAllTextAsync(markdown, "- Session ID: batched\n\n## Transcript");
            await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".json"), """{"SessionId":"batched","segments":[{"text":"Verified"}]}""");
            await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".ready"), "ready");
            var store = new SessionManifestStore(builder);
            var manifestPath = Path.Combine(work, "manifest.json");
            await store.SaveAsync(new MeetingSessionManifest { SessionId = "batched", DetectedTitle = "Batched cleanup",
                Platform = MeetingPlatform.Manual, StartedAtUtc = now, State = SessionState.Published,
                RawChunkPaths = chunks, MergedAudioPath = merged, AudioRetentionVerifiedAtUtc = now.AddDays(-31),
                AudioRetentionPlaybackVersions = ManifestlessAudioRetention.ReadVersions([playback]) }, manifestPath);
            var requests = 0;
            Task<int> RequestCloud(IReadOnlyList<string> paths, bool delete, Action check, Func<Task>? beforeDelete)
            {
                Assert.False(delete);
                Assert.All(chunks, path => Assert.False(File.Exists(path)));
                Assert.False(File.Exists(merged));
                requests++;
                return Task.FromResult(paths.Count);
            }

            await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => false,
                CancellationToken.None, isOneDrive: _ => true, applyCloud: RequestCloud);
            Assert.Equal(0, requests);
            Assert.Equal(4, chunks.Count(File.Exists));
            await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => false,
                CancellationToken.None, isOneDrive: _ => true, applyCloud: RequestCloud);
            Assert.Equal(1, requests);
            Assert.True(File.Exists(playback));
            Assert.True(File.Exists(markdown));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    public async Task ExpiredPlaybackLeavesOneReadableTranscriptInTheLibrary(bool hasManifest, bool segmented, bool catalogKnowsSplit)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var scope = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        var work = Path.Combine(root, "work");
        var audioRoot = Path.Combine(root, "audio");
        var transcriptRoot = Path.Combine(root, "transcripts");
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcriptRoot);
        foreach (var path in new[] { work, audioRoot, sidecars }) Directory.CreateDirectory(path);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var builder = new ArtifactPathBuilder();
            var manifest = new MeetingSessionManifest { SessionId = "expire-test", DetectedTitle = "Expired playback",
                Platform = MeetingPlatform.Manual, StartedAtUtc = now, State = SessionState.Published,
                TranscriptionStatus = new("transcription", StageExecutionState.Succeeded, now, null),
                DiarizationStatus = new("diarization", StageExecutionState.Succeeded, now, null),
                PublishStatus = new("publish", StageExecutionState.Succeeded, now, null) };
            if (segmented)
                manifest = manifest with { PartialAudioRecovery = new PartialAudioRecoveryInfo(
                    [new PartialAudioRecoveryPart("mixed", 0, "part-0001.wav", TimeSpan.Zero, TimeSpan.FromSeconds(2))], [])
                    { IsSegmentedCapture = true } };
            var stem = builder.BuildFileStem(manifest.Platform, now, manifest.DetectedTitle);
            var audio = Path.Combine(audioRoot, stem + ".wav");
            var markdown = Path.Combine(transcriptRoot, stem + ".md");
            var json = Path.Combine(sidecars, stem + ".json");
            var ready = Path.Combine(sidecars, stem + ".ready");
            var playback = new List<string> { audio };
            if (segmented)
            {
                var parts = Path.Combine(audioRoot, stem + " recovered portions");
                Directory.CreateDirectory(parts);
                var part = Path.Combine(parts, "part-0001.wav");
                var playlist = Path.Combine(parts, "Play recording.m3u");
                await File.WriteAllTextAsync(part, "synthetic part");
                await File.WriteAllTextAsync(playlist, "#EXTM3U\npart-0001.wav\n");
                playback.Add(part);
                playback.Add(playlist);
            }
            var segments = new[] { new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(2), "speaker", "Speaker", "Important words") };
            var renderer = new TranscriptRenderer();
            await File.WriteAllTextAsync(audio, "synthetic playback");
            await File.WriteAllTextAsync(markdown, renderer.RenderMarkdown(manifest, segments));
            await File.WriteAllTextAsync(json, renderer.RenderJson(manifest, segments));
            await File.WriteAllTextAsync(ready, "ready");
            var config = new AppConfig { WorkDir = work, AudioOutputDir = audioRoot, TranscriptOutputDir = transcriptRoot };
            async Task<int> ExpireSyntheticAudio(IReadOnlyList<string> paths, bool delete, Action check, Func<Task>? beforeDelete)
            {
                Assert.True(delete);
                check();
                await beforeDelete!();
                foreach (var path in paths) File.Delete(path);
                return paths.Count;
            }

            if (hasManifest)
            {
                var store = new SessionManifestStore(builder);
                var manifestPath = Path.Combine(work, manifest.SessionId, "manifest.json");
                await store.SaveAsync(manifest with { AudioRetentionVerifiedAtUtc = now.AddDays(-121),
                    AudioRetentionPlaybackVersions = ManifestlessAudioRetention.ReadVersions(playback) }, manifestPath);
                await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => false,
                    CancellationToken.None, isOneDrive: _ => true, applyCloud: ExpireSyntheticAudio);
                Assert.NotNull((await store.LoadAsync(manifestPath)).PlaybackAudioExpiredAtUtc);
            }
            else
            {
                var meeting = new MeetingOutputRecord(stem, manifest.DetectedTitle, now, manifest.Platform, null,
                    audio, markdown, json, ready, null, null, [], false, null) with
                    { IsPartialRecovery = segmented && catalogKnowsSplit, IsSegmentedCapture = segmented && catalogKnowsSplit };
                await ManifestlessAudioRetention.RunAsync(meeting, config, () => true, CancellationToken.None, _ => true);
                var statePath = Assert.Single(Directory.GetFiles(Path.Combine(work, ".audio-retention"), "*.json"));
                var state = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(statePath))!;
                state["VerifiedAtUtc"] = now.AddDays(-121);
                await File.WriteAllTextAsync(statePath, state.ToJsonString());
                await ManifestlessAudioRetention.RunAsync(meeting, config, () => true, CancellationToken.None,
                    _ => true, ExpireSyntheticAudio);
            }

            Assert.All(playback, path => Assert.False(File.Exists(path)));
            var record = Assert.Single(new MeetingOutputCatalogService(builder).ListMeetings(audioRoot, transcriptRoot, work));
            Assert.Null(record.AudioPath);
            Assert.Equal("Transcript only", MeetingLibraryStatusResolver.Resolve(record, [], true).Label);
            var transcript = MeetingTranscriptDocumentReader.Read(record.JsonPath, record.MarkdownPath);
            Assert.True(transcript.HasTranscript);
            Assert.Equal("Important words", Assert.Single(transcript.StructuredSegments).Text);
            Assert.True(File.Exists(ready));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task HiddenPartialRecoveryMetadataNeverStartsSingleAudioExpiry(int propertyStyle)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work");
        var audioRoot = Path.Combine(root, "audio");
        var textRoot = Path.Combine(root, "text");
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(textRoot);
        foreach (var directory in new[] { work, audioRoot, sidecars }) Directory.CreateDirectory(directory);
        try
        {
            const string stem = "partial-recording";
            var audio = Path.Combine(audioRoot, stem + ".wav");
            var markdown = Path.Combine(textRoot, stem + ".md");
            var json = Path.Combine(sidecars, stem + ".json");
            var ready = Path.Combine(sidecars, stem + ".ready");
            await File.WriteAllTextAsync(audio, "synthetic audio");
            await File.WriteAllTextAsync(markdown, "- Session ID: partial\n\n## Transcript");
            var document = """{"SessionId":"partial","segments":[{"text":"Verified"}],"partialAudioRecovery":{"Parts":[{"Track":"mic","Index":0,"FileName":"part.wav","Start":"00:00:00","Duration":"00:01:00"}],"Gaps":[],"IsSegmentedCapture":false}}""";
            if (propertyStyle == 1) document = document.Replace("\"partialAudioRecovery\"", "\"PartialAudioRecovery\"");
            if (propertyStyle == 2) document = document.Replace("\"partialAudioRecovery\":{", "\"partialAudioRecovery\":null,\"PartialAudioRecovery\":{");
            if (propertyStyle == 3) document = document.Replace("\"partialAudioRecovery\"", "\"PARTIALAUDIORECOVERY\"");
            await File.WriteAllTextAsync(json, document);
            await File.WriteAllTextAsync(ready, "ready");
            var meeting = new MeetingOutputRecord(stem, stem, DateTimeOffset.UtcNow, MeetingPlatform.Manual,
                null, audio, markdown, json, ready, null, null, [], false, null);
            var config = new AppConfig { WorkDir = work, AudioOutputDir = audioRoot, TranscriptOutputDir = textRoot };
            await ManifestlessAudioRetention.RunAsync(meeting, config, () => true, CancellationToken.None, _ => true);
            Assert.False(Directory.Exists(Path.Combine(work, ".audio-retention")));
            Assert.True(File.Exists(audio));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task SplitCleanupRequiresReceiptCoverageToMatchTheManifest()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var processing = Path.Combine(root, "processing");
        Directory.CreateDirectory(processing);
        try
        {
            var retained = Path.Combine(root, "part.wav");
            await File.WriteAllBytesAsync(retained, [1, 2, 3]);
            var part = new PartialAudioRecoveryPart("mixed", 0, "part.wav", TimeSpan.Zero, TimeSpan.FromSeconds(2));
            var coverage = new PartialAudioRecoveryInfo([part], []) { IsSegmentedCapture = true };
            var manifest = new MeetingSessionManifest { SessionId = "receipt-test", PartialAudioRecovery = coverage };
            var manifestPath = Path.Combine(root, "manifest.json");
            var receiptPath = Path.Combine(processing, "segmented-capture-transaction.json");
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(retained)));
            async Task WriteReceipt(PartialAudioRecoveryInfo value) => await File.WriteAllTextAsync(receiptPath,
                System.Text.Json.JsonSerializer.Serialize(new { Version = 1, SessionId = manifest.SessionId, Stem = "test",
                    Coverage = value, Items = new[] { new { Source = "staged", Destination = retained, Hash = hash } },
                    Audio = retained, Markdown = "", Json = "", Ready = "" }));

            await WriteReceipt(coverage);
            Assert.True(await PartialAudioRecoveryProcessor.VerifyRetainedSplitAsync(manifestPath, manifest, [retained], () => { }, CancellationToken.None));
            await WriteReceipt(coverage with { Gaps = [new PartialAudioRecoveryGap("mixed", 1, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3))] });
            Assert.False(await PartialAudioRecoveryProcessor.VerifyRetainedSplitAsync(manifestPath, manifest, [retained], () => { }, CancellationToken.None));
            await WriteReceipt(coverage with { Parts = [part with { Duration = TimeSpan.FromSeconds(1) }] });
            Assert.False(await PartialAudioRecoveryProcessor.VerifyRetainedSplitAsync(manifestPath, manifest, [retained], () => { }, CancellationToken.None));
            var duplicate = coverage with { Parts = [part, part] };
            await WriteReceipt(duplicate);
            Assert.False(await PartialAudioRecoveryProcessor.VerifyRetainedSplitAsync(
                manifestPath, manifest with { PartialAudioRecovery = duplicate }, [retained], () => { }, CancellationToken.None));
            var duplicateIndex = coverage with { Parts = [part, part with { FileName = "part-2.wav" }] };
            await WriteReceipt(duplicateIndex);
            Assert.False(await PartialAudioRecoveryProcessor.VerifyRetainedSplitAsync(
                manifestPath, manifest with { PartialAudioRecovery = duplicateIndex }, [retained], () => { }, CancellationToken.None));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false, false, false, 121)]
    [InlineData(true, false, false, 29)]
    [InlineData(true, false, false, 30)]
    [InlineData(true, false, false, 121)]
    [InlineData(true, true, false, 121)]
    [InlineData(true, false, true, 121)]
    public async Task SplitRecoveryWithKnownGapsKeepsCloudAudioAndRequiresMatchingManifest(bool hasManifest, bool manifestOmitsGap, bool held, int ageDays)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work");
        var audioRoot = Path.Combine(root, "audio");
        var textRoot = Path.Combine(root, "text");
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(textRoot);
        foreach (var directory in new[] { work, audioRoot, sidecars }) Directory.CreateDirectory(directory);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var builder = new ArtifactPathBuilder();
            var manifest = new MeetingSessionManifest { SessionId = "gap-protection", DetectedTitle = "Incomplete split",
                StartedAtUtc = now, Platform = MeetingPlatform.Manual, State = SessionState.Published,
                PartialAudioRecovery = new PartialAudioRecoveryInfo(
                    [new PartialAudioRecoveryPart("mixed", 0, "part-0001.wav", TimeSpan.Zero, TimeSpan.FromSeconds(2))],
                    [new PartialAudioRecoveryGap("mixed", 1, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3))])
                    { IsSegmentedCapture = true } };
            var stem = builder.BuildFileStem(manifest.Platform, now, manifest.DetectedTitle);
            var audio = Path.Combine(audioRoot, stem + ".wav");
            var markdown = Path.Combine(textRoot, stem + ".md");
            var json = Path.Combine(sidecars, stem + ".json");
            var ready = Path.Combine(sidecars, stem + ".ready");
            var partRoot = Path.Combine(audioRoot, stem + " recovered portions");
            Directory.CreateDirectory(partRoot);
            var part = Path.Combine(partRoot, "part-0001.wav");
            var playlist = Path.Combine(partRoot, "Play recording.m3u");
            await File.WriteAllTextAsync(audio, "main");
            await File.WriteAllTextAsync(part, "part");
            await File.WriteAllTextAsync(playlist, "#EXTM3U\npart-0001.wav\n");
            var renderer = new TranscriptRenderer();
            var segments = new[] { new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(2), null, "Speaker", "Keep this") };
            await File.WriteAllTextAsync(markdown, renderer.RenderMarkdown(manifest, segments));
            await File.WriteAllTextAsync(json, renderer.RenderJson(manifest, segments));
            await File.WriteAllTextAsync(ready, "ready");
            var playback = new[] { audio, part, playlist };
            var config = new AppConfig { WorkDir = work, AudioOutputDir = audioRoot, TranscriptOutputDir = textRoot };
            var requests = 0;
            var deletes = 0;
            Task<int> RequestCloud(IReadOnlyList<string> paths, bool delete, Action check, Func<Task>? receipt)
            { requests++; if (delete) deletes++; return Task.FromResult(0); }
            if (hasManifest)
            {
                var store = new SessionManifestStore(builder);
                var manifestPath = Path.Combine(work, manifest.SessionId, "manifest.json");
                var savedManifest = manifestOmitsGap
                    ? manifest with { PartialAudioRecovery = manifest.PartialAudioRecovery! with { Gaps = [] } }
                    : manifest;
                await store.SaveAsync(savedManifest with { AudioRetentionVerifiedAtUtc = now.AddDays(-ageDays),
                    AudioRetentionPlaybackVersions = ManifestlessAudioRetention.ReadVersions(playback) }, manifestPath);
                if (held) await File.WriteAllTextAsync(Path.Combine(work, manifest.SessionId, "keep-audio"), "hold");
                await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => false,
                    CancellationToken.None, isOneDrive: _ => true, applyCloud: RequestCloud);
            }
            else
            {
                // Catalog metadata can be unavailable; JSON still must protect the gaps.
                var meeting = new MeetingOutputRecord(stem, manifest.DetectedTitle, now, manifest.Platform, null,
                    audio, markdown, json, ready, null, null, [], false, null);
                await ManifestlessAudioRetention.RunAsync(meeting, config, () => true, CancellationToken.None, _ => true, RequestCloud);
                Assert.False(Directory.Exists(Path.Combine(work, ".audio-retention")));
            }
            Assert.Equal(hasManifest && !manifestOmitsGap && !held && ageDays >= 30 ? 1 : 0, requests);
            Assert.Equal(0, deletes);
            Assert.All(playback, path => Assert.True(File.Exists(path)));
            Assert.True(File.Exists(markdown));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task InterruptedManifestlessSplitExpiryResumesAfterMainAudioIsGone()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        using var scope = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        var work = Path.Combine(root, "work");
        var audioRoot = Path.Combine(root, "audio");
        var textRoot = Path.Combine(root, "text");
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(textRoot);
        foreach (var directory in new[] { work, audioRoot, sidecars }) Directory.CreateDirectory(directory);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var builder = new ArtifactPathBuilder();
            var manifest = new MeetingSessionManifest { SessionId = "resume-expiry", DetectedTitle = "Resumable expiry",
                StartedAtUtc = now, Platform = MeetingPlatform.Manual, State = SessionState.Published,
                PartialAudioRecovery = new PartialAudioRecoveryInfo(
                    [new PartialAudioRecoveryPart("mixed", 0, "part-0001.wav", TimeSpan.Zero, TimeSpan.FromSeconds(2))], [])
                    { IsSegmentedCapture = true } };
            var stem = builder.BuildFileStem(manifest.Platform, now, manifest.DetectedTitle);
            var audio = Path.Combine(audioRoot, stem + ".wav");
            var markdown = Path.Combine(textRoot, stem + ".md");
            var json = Path.Combine(sidecars, stem + ".json");
            var ready = Path.Combine(sidecars, stem + ".ready");
            var parts = Path.Combine(audioRoot, stem + " recovered portions");
            Directory.CreateDirectory(parts);
            var part = Path.Combine(parts, "part-0001.wav");
            var playlist = Path.Combine(parts, "Play recording.m3u");
            await File.WriteAllTextAsync(audio, "main");
            await File.WriteAllTextAsync(part, "part");
            await File.WriteAllTextAsync(playlist, "#EXTM3U\npart-0001.wav\n");
            var segment = new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(2), null, "Speaker", "Keep these words");
            var renderer = new TranscriptRenderer();
            await File.WriteAllTextAsync(markdown, renderer.RenderMarkdown(manifest, [segment]));
            await File.WriteAllTextAsync(json, renderer.RenderJson(manifest, [segment]));
            await File.WriteAllTextAsync(ready, "ready");
            var config = new AppConfig { WorkDir = work, AudioOutputDir = audioRoot, TranscriptOutputDir = textRoot };
            var meeting = new MeetingOutputRecord(stem, manifest.DetectedTitle, now, manifest.Platform, null,
                audio, markdown, json, ready, null, null, [], false, null) with { IsPartialRecovery = true, IsSegmentedCapture = true };
            Assert.False(ManifestlessAudioRetention.HasPendingExpiry(meeting with { AudioPath = null }, config));
            await ManifestlessAudioRetention.RunAsync(meeting, config, () => true, CancellationToken.None, _ => true);
            var statePath = Assert.Single(Directory.GetFiles(Path.Combine(work, ".audio-retention"), "*.json"));
            var state = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(statePath))!;
            state["VerifiedAtUtc"] = now.AddDays(-121);
            await File.WriteAllTextAsync(statePath, state.ToJsonString());

            await ManifestlessAudioRetention.RunAsync(meeting, config, () => true, CancellationToken.None, _ => true,
                async (paths, delete, check, beforeDelete) =>
                {
                    Assert.True(delete);
                    await beforeDelete!();
                    File.Delete(paths[0]);
                    return 1;
                });
            Assert.False(File.Exists(audio));
            Assert.True(File.Exists(part));
            var catalog = new MeetingOutputCatalogService(builder);
            var transcriptOnly = Assert.Single(catalog.ListMeetings(audioRoot, textRoot, work));
            Assert.Null(transcriptOnly.AudioPath);
            Assert.True(transcriptOnly.IsSegmentedCapture);
            Assert.True(ManifestlessAudioRetention.HasPendingExpiry(transcriptOnly, config));

            var resumed = await ManifestlessAudioRetention.RunAsync(transcriptOnly, config, () => true, CancellationToken.None, _ => true,
                async (paths, delete, check, beforeDelete) =>
                {
                    Assert.True(delete);
                    await beforeDelete!();
                    foreach (var path in paths) File.Delete(path);
                    return paths.Count;
                });
            Assert.Equal(2, resumed.CloudDeletionRequests);
            Assert.False(File.Exists(part));
            Assert.False(File.Exists(playlist));
            Assert.False(ManifestlessAudioRetention.HasPendingExpiry(transcriptOnly, config));
            Assert.True(MeetingTranscriptDocumentReader.Read(transcriptOnly.JsonPath, transcriptOnly.MarkdownPath).HasTranscript);

            await File.WriteAllTextAsync(audio, "replacement");
            await File.WriteAllTextAsync(part, "new part");
            await File.WriteAllTextAsync(playlist, "#EXTM3U\npart-0001.wav\n");
            var restored = Assert.Single(catalog.ListMeetings(audioRoot, textRoot, work));
            await ManifestlessAudioRetention.RunAsync(restored, config, () => true, CancellationToken.None, _ => true);
            var restarted = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(statePath))!;
            Assert.True((DateTimeOffset)restarted["VerifiedAtUtc"]! > now.AddMinutes(-1));
            Assert.Null(restarted["ExpiredAtUtc"]);
            Assert.True(File.Exists(audio));

            // A crash after the last deletion must also retire the receipt.
            restarted["VerifiedAtUtc"] = now.AddDays(-121);
            await File.WriteAllTextAsync(statePath, restarted.ToJsonString());
            await Assert.ThrowsAsync<IOException>(() => ManifestlessAudioRetention.RunAsync(restored, config, () => true,
                CancellationToken.None, _ => true, async (paths, _, _, beforeDelete) =>
                {
                    await beforeDelete!();
                    foreach (var path in paths) File.Delete(path);
                    throw new IOException("Synthetic interruption after deletion.");
                }));
            transcriptOnly = Assert.Single(catalog.ListMeetings(audioRoot, textRoot, work));
            Assert.True(ManifestlessAudioRetention.HasPendingExpiry(transcriptOnly, config));
            await ManifestlessAudioRetention.RunAsync(transcriptOnly, config, () => true, CancellationToken.None, _ => true,
                (_, _, _, _) => throw new InvalidOperationException("No files need deletion."));
            Assert.False(ManifestlessAudioRetention.HasPendingExpiry(transcriptOnly, config));
            Assert.True(MeetingTranscriptDocumentReader.Read(transcriptOnly.JsonPath, transcriptOnly.MarkdownPath).HasTranscript);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task MissingAudioWithoutExpiryReceiptDoesNotBecomeAnExpiredRecording()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work");
        var output = Path.Combine(root, "audio");
        var transcript = Path.Combine(root, "transcript");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcript));
        try
        {
            var now = DateTimeOffset.UtcNow;
            var paths = new ArtifactPathBuilder();
            var stem = paths.BuildFileStem(MeetingPlatform.Manual, now, "Missing audio");
            await File.WriteAllTextAsync(Path.Combine(transcript, stem + ".md"), "- Session ID: no-receipt\n\n## Transcript");
            var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcript);
            await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".json"), """{"SessionId":"no-receipt","segments":[{"text":"Text"}]}""");
            await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".ready"), "ready");
            var store = new SessionManifestStore(paths);
            var manifestPath = Path.Combine(work, "manifest.json");
            await store.SaveAsync(new MeetingSessionManifest { SessionId = "no-receipt", DetectedTitle = "Missing audio",
                Platform = MeetingPlatform.Manual, StartedAtUtc = now, State = SessionState.Published,
                AudioRetentionVerifiedAtUtc = now.AddDays(-121) }, manifestPath);

            await TranscriptFirstRetention.RunAsync(store, manifestPath,
                new AppConfig { AudioOutputDir = output, TranscriptOutputDir = transcript }, () => true, _ => false, CancellationToken.None);
            Assert.Null((await store.LoadAsync(manifestPath)).PlaybackAudioExpiredAtUtc);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ExpiryReceiptIsNotWrittenForAnUnavailableCloudFile()
    {
        var receiptWritten = false;
        var reasons = new List<string>();
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.wav");
        var changed = await OneDriveAudioRetention.ApplyAsync([missing], delete: true, () => { }, () =>
        {
            receiptWritten = true;
            return Task.CompletedTask;
        }, reasons.Add);
        Assert.Equal(0, changed);
        Assert.False(receiptWritten);
        if (OperatingSystem.IsWindows()) Assert.Single(reasons);
    }

    [Fact]
    public async Task BusyTranscriptPreventsDeletionOfDuplicateAudio()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var session = Path.Combine(root, "work", "session");
        var raw = Path.Combine(session, "raw");
        var processing = Path.Combine(session, "processing");
        var audioRoot = Path.Combine(root, "audio");
        var transcriptRoot = Path.Combine(root, "transcript");
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcriptRoot);
        foreach (var folder in new[] { raw, processing, audioRoot, sidecars }) Directory.CreateDirectory(folder);
        try
        {
            var started = DateTimeOffset.UtcNow;
            var builder = new ArtifactPathBuilder();
            var stem = builder.BuildFileStem(MeetingPlatform.Manual, started, "Busy transcript");
            var chunk = Path.Combine(raw, "chunk.wav");
            var merged = Path.Combine(processing, stem + ".wav");
            var playback = Path.Combine(audioRoot, stem + ".wav");
            foreach (var path in new[] { chunk, merged, playback })
            {
                using var writer = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(16000, 16, 1));
                writer.Write(new byte[128], 0, 128);
            }
            var markdown = Path.Combine(transcriptRoot, stem + ".md");
            await File.WriteAllTextAsync(markdown, "- Session ID: busy\n\n## Transcript");
            await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".json"), """{"SessionId":"busy","segments":[{"text":"text"}]}""");
            await File.WriteAllTextAsync(Path.Combine(sidecars, stem + ".ready"), "ready");
            var store = new SessionManifestStore(builder);
            var manifestPath = Path.Combine(session, "manifest.json");
            await store.SaveAsync(new MeetingSessionManifest { SessionId = "busy", DetectedTitle = "Busy transcript",
                Platform = MeetingPlatform.Manual, StartedAtUtc = started, State = SessionState.Published,
                RawChunkPaths = [chunk], MergedAudioPath = merged }, manifestPath);
            var config = new AppConfig { AudioOutputDir = audioRoot, TranscriptOutputDir = transcriptRoot };
            await using (var editor = new FileStream(markdown, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                await Assert.ThrowsAnyAsync<IOException>(() => TranscriptFirstRetention.RunAsync(store, manifestPath,
                    config, () => true, _ => false, CancellationToken.None));
                Assert.True(File.Exists(chunk));
                Assert.True(File.Exists(merged));
            }
            var result = await TranscriptFirstRetention.RunAsync(store, manifestPath, config, () => true, _ => false, CancellationToken.None);
            Assert.True(result.BytesReclaimed > 0);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManifestlessMeetingReceivesDurableClockWithoutCreatingAWorkManifest(bool segmented)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work");
        var audioRoot = Path.Combine(root, "audio");
        var transcriptRoot = Path.Combine(root, "transcripts");
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcriptRoot);
        foreach (var path in new[] { work, audioRoot, sidecars }) Directory.CreateDirectory(path);
        try
        {
            const string stem = "meeting";
            var audio = Path.Combine(audioRoot, stem + ".wav");
            var markdown = Path.Combine(transcriptRoot, stem + ".md");
            var json = Path.Combine(sidecars, stem + ".json");
            var ready = Path.Combine(sidecars, stem + ".ready");
            await File.WriteAllBytesAsync(audio, [1, 2, 3]);
            await File.WriteAllTextAsync(markdown, "- Session ID: legacy\n\n## Transcript");
            var coverage = segmented
                ? ""","partialAudioRecovery":{"Parts":[{"Track":"mixed audio","Index":0,"FileName":"part-0001.wav","Start":"00:00:00","Duration":"00:01:00"}],"Gaps":[],"IsSegmentedCapture":true}"""
                : string.Empty;
            await File.WriteAllTextAsync(json, """{"SessionId":"legacy","segments":[{"text":"text"}]""" + coverage + "}");
            await File.WriteAllTextAsync(ready, "ready");
            var meeting = new MeetingOutputRecord(stem, stem, DateTimeOffset.UtcNow, MeetingPlatform.Manual,
                null, audio, markdown, json, ready, null, null, [], false, null) with
                { IsPartialRecovery = segmented, IsSegmentedCapture = segmented };
            if (segmented)
            {
                var parts = Path.Combine(audioRoot, stem + " recovered portions");
                Directory.CreateDirectory(parts);
                await File.WriteAllBytesAsync(Path.Combine(parts, "part-0001.wav"), [1, 2, 3]);
                await File.WriteAllTextAsync(Path.Combine(parts, "Play recording.m3u"), "#EXTM3U\npart-0001.wav\n");
            }
            var config = new AppConfig { WorkDir = work, AudioOutputDir = audioRoot, TranscriptOutputDir = transcriptRoot };
            await ManifestlessAudioRetention.RunAsync(meeting, config, () => true, CancellationToken.None, _ => true);
            var state = Assert.Single(Directory.GetFiles(Path.Combine(work, ".audio-retention"), "*.json"));
            var initial = await File.ReadAllTextAsync(state);
            await ManifestlessAudioRetention.RunAsync(meeting, config, () => true, CancellationToken.None, _ => true);
            Assert.Equal(initial, await File.ReadAllTextAsync(state));
            await File.WriteAllBytesAsync(audio, [1, 2, 3, 4]);
            await ManifestlessAudioRetention.RunAsync(meeting, config, () => true, CancellationToken.None, _ => true);
            var replacedAudio = await File.ReadAllTextAsync(state);
            Assert.NotEqual(initial, replacedAudio);
            if (segmented)
            {
                var parts = Path.Combine(audioRoot, stem + " recovered portions");
                await File.WriteAllBytesAsync(Path.Combine(parts, "part-0002.wav"), [4, 5, 6]);
                await File.WriteAllTextAsync(Path.Combine(parts, "Play recording.m3u"), "#EXTM3U\npart-0002.wav\n");
                await File.WriteAllTextAsync(json, (await File.ReadAllTextAsync(json)).Replace("part-0001.wav", "part-0002.wav"));
                await ManifestlessAudioRetention.RunAsync(meeting, config, () => true, CancellationToken.None, _ => true);
                Assert.NotEqual(replacedAudio, await File.ReadAllTextAsync(state));
            }
            else
            {
                var ledger = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(state))!;
                ledger["VerifiedAtUtc"] = DateTimeOffset.UtcNow.AddDays(-121);
                await File.WriteAllTextAsync(state, ledger.ToJsonString());
                var oldWriteTime = File.GetLastWriteTimeUtc(audio);
                var newAudio = audio + ".replacement";
                await File.WriteAllBytesAsync(newAudio, [5, 6, 7, 8]);
                File.SetLastWriteTimeUtc(newAudio, oldWriteTime);
                File.Move(newAudio, audio, overwrite: true);
                await ManifestlessAudioRetention.RunAsync(meeting, config, () => true, CancellationToken.None, _ => true,
                    (_, _, _, _) => throw new InvalidOperationException("Replacement audio must not expire."));
                var reset = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(state))!;
                Assert.True((DateTimeOffset)reset["VerifiedAtUtc"]! > DateTimeOffset.UtcNow.AddMinutes(-1));
                reset["VerifiedAtUtc"] = DateTimeOffset.UtcNow.AddDays(-121);
                await File.WriteAllTextAsync(state, reset.ToJsonString());
                await Assert.ThrowsAsync<IOException>(() => ManifestlessAudioRetention.RunAsync(meeting, config,
                    () => true, CancellationToken.None, _ => true, async (_, _, _, beforeDelete) =>
                    {
                        // Simulate replacement after the first version check
                        // and before the cloud helper finishes admission.
                        await File.WriteAllBytesAsync(audio, [9, 8, 7, 6, 5]);
                        await beforeDelete!();
                        return 1;
                    }));
                var unchanged = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(state))!;
                Assert.False((bool)unchanged["ExpiryStarted"]!);
            }
            Assert.Empty(Directory.GetFiles(work, "manifest.json", SearchOption.AllDirectories));
            Assert.True(File.Exists(audio));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
