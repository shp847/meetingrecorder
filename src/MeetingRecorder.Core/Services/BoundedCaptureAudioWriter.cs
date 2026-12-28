using MeetingRecorder.Core.Domain;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MeetingRecorder.Core.Services;

/// <summary>Streams finished capture tracks into bounded speech WAVs on a shared timeline.</summary>
internal static class BoundedCaptureAudioWriter
{
    private const int SampleRate = TranscriptionAudioPreparer.WhisperSampleRate;
    private static readonly WaveFormat OutputFormat = new(SampleRate, 16, 1);

    internal sealed record Part(string Path, TimeSpan Start, TimeSpan Duration, string FileIdentity,
        bool ComparedToRetained = false, CaptureAudioInputLease? ComparisonInputs = null);
    private sealed record Chunk(string Path, long Start, long End, long InputOffset = 0);
    private sealed record Group(DateTimeOffset Start, DateTimeOffset? End, IReadOnlyList<string> Paths);

    internal static bool NeedsSplit(MeetingSessionManifest manifest) =>
        NeedsSplit(manifest, path => new FileInfo(path).Length);

    internal static bool NeedsSplit(MeetingSessionManifest manifest, Func<string, long> fileLength) =>
        manifest.ImportedSourceAudio is null &&
        manifest.RawChunkPaths.Concat(manifest.MicrophoneChunkPaths)
            .Concat(manifest.LoopbackCaptureSegments.SelectMany(segment => segment.ChunkPaths))
            .Concat(manifest.MicrophoneCaptureSegments.SelectMany(segment => segment.ChunkPaths))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(File.Exists).Sum(fileLength) >= 3_800_000_000L;

    // Uses the same validated capture timeline and range construction as the
    // writer. This is an estimate for admission only; inputs and free space
    // must still be checked while processing and before publication.
    internal static long EstimateOutputBytes(MeetingSessionManifest manifest, string sessionRoot,
        CancellationToken token, Action checkAdmission)
    {
        ArgumentNullException.ThrowIfNull(checkAdmission);
        token.ThrowIfCancellationRequested();
        var gaps = new List<PartialAudioRecoveryGap>();
        var (system, microphone) = PlanCapture(manifest, sessionRoot, gaps, token, () =>
        {
            token.ThrowIfCancellationRequested();
            checkAdmission();
        });
        var ranges = BuildRanges(system.Concat(microphone), gaps);
        if (ranges.Count == 0) throw new InvalidDataException("No readable capture audio is available to split.");
        var samplesPerPart = Samples(TimeSpan.FromMinutes(30));
        long samples = 0, parts = 0;
        foreach (var (start, end) in ranges)
        {
            token.ThrowIfCancellationRequested();
            checkAdmission();
            var length = checked(end - start);
            if (length <= 0) throw new InvalidDataException("The capture timeline is invalid.");
            samples = checked(samples + length);
            parts = checked(parts + 1 + (length - 1) / samplesPerPart);
        }
        // Reserve substantially more than the WAV header for every part.
        return checked(samples * sizeof(short) + parts * 4096L);
    }

    internal static IEnumerable<Part> WriteParts(MeetingSessionManifest manifest, string sessionRoot, string stagingRoot,
        TimeSpan partDuration, CancellationToken token, List<PartialAudioRecoveryGap>? gaps = null)
    {
        if (partDuration <= TimeSpan.Zero || partDuration > TimeSpan.FromHours(3))
            throw new ArgumentOutOfRangeException(nameof(partDuration));
        var samplesPerPart = Samples(partDuration);
        if (samplesPerPart == 0)
            throw new ArgumentOutOfRangeException(nameof(partDuration));

        var (system, microphone) = PlanCapture(manifest, sessionRoot, gaps, token, token.ThrowIfCancellationRequested);
        foreach (var part in WriteCore(system, microphone, stagingRoot, samplesPerPart, token, gaps, () => { }, null, null, null, null, null, null))
            yield return part;
    }

    // The caller owns the lease and must keep it through transcription and
    // protected publication. This method does not remove any source audio.
    internal static IEnumerable<Part> WritePlannedParts(MeetingSessionManifest manifest, CaptureAudioInputLease lease,
        Guid generation, string stagingRoot, TimeSpan partDuration, CancellationToken token, List<PartialAudioRecoveryGap> gaps,
        Action checkStorage, Func<int, string, TimeSpan, TimeSpan, string?>? reusePart = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(gaps);
        ArgumentNullException.ThrowIfNull(checkStorage);
        if (generation == Guid.Empty || partDuration <= TimeSpan.Zero || partDuration > TimeSpan.FromHours(3))
            throw new ArgumentOutOfRangeException(nameof(partDuration));
        var samplesPerPart = Samples(partDuration);
        if (samplesPerPart == 0) throw new ArgumentOutOfRangeException(nameof(partDuration));
        void CheckStorage()
        {
            token.ThrowIfCancellationRequested();
            checkStorage();
        }
        void Check()
        {
            CheckStorage();
            if (!lease.IsCurrent()) throw new IOException("Capture input metadata changed during recovery.");
        }
        Check();
        var plan = CaptureGapTimelineReader.Read(lease, manifest, CheckStorage, token);
        var inputRevision = lease.ComputeRevision(manifest);
        var system = new List<Chunk>();
        var microphone = new List<Chunk>();
        foreach (var span in plan.Spans)
        {
            token.ThrowIfCancellationRequested();
            var paths = span.Track == CaptureGapTimeline.Track.System ? manifest.RawChunkPaths : manifest.MicrophoneChunkPaths;
            if (span.Index < 0 || span.Index >= paths.Count || span.InputOffset < TimeSpan.Zero)
                throw new InvalidDataException("Capture plan does not match its source tracks.");
            var start = Samples(span.Start);
            var length = Samples(span.Duration);
            var offset = Samples(span.InputOffset);
            if (start < 0 || length <= 0 || offset < 0) throw new InvalidDataException("Capture span is invalid.");
            var chunk = new Chunk(paths[span.Index], start, checked(start + length), offset);
            (span.Track == CaptureGapTimeline.Track.System ? system : microphone).Add(chunk);
        }
        foreach (var gap in plan.Gaps)
            gaps.Add(new PartialAudioRecoveryGap(gap.Track == CaptureGapTimeline.Track.System ? "system audio" : "microphone",
                gaps.Count, gap.Start, gap.End));
        Check();
        foreach (var part in WriteCore(system, microphone, stagingRoot, samplesPerPart, token, gaps, Check,
                     lease.SessionRoot, generation, manifest.SessionId, inputRevision, reusePart, lease))
            yield return part;
    }

    private static IEnumerable<Part> WriteCore(List<Chunk> system, List<Chunk> microphone, string stagingRoot,
        long samplesPerPart, CancellationToken token, List<PartialAudioRecoveryGap>? gaps, Action checkStorage,
        string? sessionRoot, Guid? generation, string? sessionId, string? inputRevision,
        Func<int, string, TimeSpan, TimeSpan, string?>? reusePart, CaptureAudioInputLease? comparisonInputs)
    {
        checkStorage();
        var end = Math.Max(system.LastOrDefault()?.End ?? 0, microphone.LastOrDefault()?.End ?? 0);
        if (end == 0)
            throw new InvalidDataException("No readable capture audio is available to split.");

        Directory.CreateDirectory(stagingRoot);
        using var systemReader = new TrackReader(system);
        using var micReader = new TrackReader(microphone);
        var systemBuffer = new float[8192];
        var micBuffer = new float[systemBuffer.Length];
        var index = 0;
        foreach (var range in BuildRanges(system.Concat(microphone), gaps))
        {
            var position = range.Start;
            while (position < range.End)
            {
                checkStorage();
                var start = position;
                var limit = Math.Min(range.End, start + samplesPerPart);
                var partIndex = ++index;
                var path = Path.Combine(stagingRoot, $"part-{partIndex:0000}.wav");
                var retainedIdentity = reusePart?.Invoke(partIndex, path, Duration(start), Duration(limit - start));
                string identity;
                {
                    using var output = PartOutput.Create(path, partIndex, sessionRoot, generation, sessionId, inputRevision,
                        retainedIdentity, checkStorage, token);
                    using (var wave = new WaveFileWriter(new LeaveOpenStream(output.Content), OutputFormat))
                    {
                        var sinceCheck = 0;
                        while (position < limit)
                        {
                            token.ThrowIfCancellationRequested();
                            if (sinceCheck >= 8 * 1024 * 1024) { checkStorage(); sinceCheck = 0; }
                            var count = (int)Math.Min(systemBuffer.Length, limit - position);
                            systemReader.Read(position, systemBuffer, count);
                            micReader.Read(position, micBuffer, count);
                            for (var i = 0; i < count; i++)
                                systemBuffer[i] = Math.Clamp(systemBuffer[i] + micBuffer[i], -1f, 1f);
                            wave.WriteSamples(systemBuffer, 0, count);
                            sinceCheck += count * sizeof(short);
                            position += count;
                        }
                    }
                    output.Commit(checkStorage, token);
                    identity = output.Identity;
                }
                yield return new Part(path, Duration(start), Duration(position - start), identity, retainedIdentity is not null,
                    retainedIdentity is null ? null : comparisonInputs);
            }
        }
    }

    private sealed class PartOutput : IDisposable
    {
        private readonly FileStream? _legacy;
        private readonly CaptureOwnedPartWrite? _owned;
        private readonly CaptureAudioInputLease? _retainedLease;
        private readonly FileStream? _retained;
        private readonly CapturePartComparisonStream? _comparison;
        private readonly string? _retainedIdentity;
        private readonly string _destination;
        private bool _committed;

        private PartOutput(FileStream? legacy, CaptureOwnedPartWrite? owned, string destination,
            CaptureAudioInputLease? retainedLease = null, FileStream? retained = null,
            CapturePartComparisonStream? comparison = null, string? retainedIdentity = null)
        { _legacy = legacy; _owned = owned; _destination = destination; _retainedLease = retainedLease;
            _retained = retained; _comparison = comparison; _retainedIdentity = retainedIdentity; }

        internal Stream Content => _comparison ?? _owned?.Content ?? _legacy!;
        internal string Identity => _retainedIdentity ?? _owned?.Identity ?? ImportedOwnedRestage.GetIdentity(_legacy!.SafeFileHandle);

        internal static PartOutput Create(string path, int index, string? sessionRoot, Guid? generation, string? sessionId, string? inputRevision,
            string? retainedIdentity, Action check, CancellationToken token)
        {
            if (retainedIdentity is not null)
            {
                if (generation is null || sessionRoot is null) throw new InvalidDataException("Retained capture ownership is unavailable.");
                var lease = CaptureAudioInputLease.OpenStagedPart(sessionRoot, path, retainedIdentity, check, token);
                try
                {
                    var retained = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    return new(null, null, path, lease, retained, new CapturePartComparisonStream(retained), retainedIdentity);
                }
                catch { lease.Dispose(); throw; }
            }
            if (generation is { } value)
            {
                if (sessionRoot is null || string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(inputRevision))
                    throw new InvalidDataException("Capture generation identity is unavailable.");
                return new(null, CaptureOwnedPartWrite.Create(sessionRoot, Path.GetDirectoryName(path)!, value, sessionId,
                    index, inputRevision, check, token, retainReceipt: true), path);
            }
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            return new(ImportedOwnedRestage.CreatePinnedTemporary(temporary), null, path);
        }

        internal void Commit(Action check, CancellationToken token)
        {
            if (_comparison is not null)
            {
                token.ThrowIfCancellationRequested();
                check();
                _comparison.Verify();
                if (!_retainedLease!.IsCurrent()) throw new IOException("The retained recording part changed during comparison.");
                _committed = true;
                return;
            }
            if (_owned is not null) { _owned.Commit(check, token); _committed = true; return; }
            _legacy!.Flush(true);
            token.ThrowIfCancellationRequested();
            check();
            ImportedOwnedRestage.RenameHandle(_legacy.SafeFileHandle, _destination);
            _committed = true;
        }

        public void Dispose()
        {
            if (_comparison is not null)
            {
                try { _comparison.Dispose(); }
                finally { try { _retained!.Dispose(); } finally { _retainedLease!.Dispose(); } }
                return;
            }
            if (_owned is not null) { _owned.Dispose(); return; }
            if (_legacy is null) return;
            try
            {
                if (!_committed)
                    try { ImportedOwnedRestage.DeleteHandle(_legacy.SafeFileHandle); }
                    catch (IOException) { /* Preserve an unretired owned temporary. */ }
            }
            finally { _legacy.Dispose(); }
        }
    }

    private sealed class LeaveOpenStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        protected override void Dispose(bool disposing) { }
    }

    internal static IReadOnlyList<PartialAudioRecoveryGap> InspectGaps(MeetingSessionManifest manifest, string sessionRoot,
        CancellationToken token, Action checkAdmission)
    {
        var gaps = new List<PartialAudioRecoveryGap>();
        var (system, microphone) = PlanCapture(manifest, sessionRoot, gaps, token, checkAdmission);
        if (system.Count == 0 && microphone.Count == 0)
            throw new InvalidDataException("No readable capture audio is available.");
        BuildRanges(system.Concat(microphone), gaps);
        return gaps;
    }

    private static (List<Chunk> System, List<Chunk> Microphone) PlanCapture(MeetingSessionManifest manifest,
        string sessionRoot, List<PartialAudioRecoveryGap>? gaps, CancellationToken token, Action checkAdmission)
    {
        try
        {
            var system = PlanTrack(manifest.RawChunkPaths, manifest.LoopbackCaptureSegments
                .Select(segment => new Group(segment.StartedAtUtc, segment.EndedAtUtc, segment.ChunkPaths)).ToArray(), manifest.StartedAtUtc, sessionRoot, checkAdmission);
            var microphone = PlanTrack(manifest.MicrophoneChunkPaths, manifest.MicrophoneCaptureSegments
                .Select(segment => new Group(segment.StartedAtUtc, segment.EndedAtUtc, segment.ChunkPaths)).ToArray(), manifest.StartedAtUtc, sessionRoot, checkAdmission);
            return (system, microphone);
        }
        catch (InvalidDataException) when (gaps is not null)
        {
            token.ThrowIfCancellationRequested();
            return PlanFromPairedCaptureTimes(manifest, sessionRoot, gaps, checkAdmission);
        }
    }

    private static List<(long Start, long End)> BuildRanges(IEnumerable<Chunk> chunks, List<PartialAudioRecoveryGap>? gaps)
    {
        var ranges = new List<(long Start, long End)>();
        foreach (var chunk in chunks.OrderBy(chunk => chunk.Start))
        {
            var priorEnd = ranges.Count == 0 ? 0 : ranges[^1].End;
            if (chunk.Start > priorEnd + 2 * SampleRate)
            {
                gaps?.Add(new PartialAudioRecoveryGap("both tracks", gaps.Count, Duration(priorEnd), Duration(chunk.Start)));
                ranges.Add((chunk.Start, chunk.End));
            }
            else if (ranges.Count == 0) ranges.Add((0, chunk.End));
            else if (chunk.End > priorEnd) ranges[^1] = (ranges[^1].Start, chunk.End);
        }
        return ranges;
    }

    private static (List<Chunk> System, List<Chunk> Microphone) PlanFromPairedCaptureTimes(MeetingSessionManifest manifest,
        string root, List<PartialAudioRecoveryGap> gaps, Action checkAdmission)
    {
        if (manifest.EndedAtUtc is not { } sessionEnd || manifest.LoopbackCaptureSegments.Count != 1 ||
            manifest.MicrophoneCaptureSegments.Count != 1 || manifest.RawChunkPaths.Count == 0 ||
            manifest.RawChunkPaths.Count != manifest.MicrophoneChunkPaths.Count ||
            !manifest.RawChunkPaths.SequenceEqual(manifest.LoopbackCaptureSegments[0].ChunkPaths, StringComparer.OrdinalIgnoreCase) ||
            !manifest.MicrophoneChunkPaths.SequenceEqual(manifest.MicrophoneCaptureSegments[0].ChunkPaths, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("This capture does not have a matched pair of original audio tracks for timeline recovery.");

        var system = new List<Chunk>();
        var microphone = new List<Chunk>();
        var priorStart = DateTimeOffset.MinValue;
        for (var index = 0; index < manifest.RawChunkPaths.Count; index++)
        {
            checkAdmission();
            var systemInfo = CaptureFile(manifest.RawChunkPaths[index], root);
            var micInfo = CaptureFile(manifest.MicrophoneChunkPaths[index], root);
            var start = new DateTimeOffset(micInfo.CreationTimeUtc);
            if (start < manifest.StartedAtUtc.AddSeconds(-2) || start >= sessionEnd || start <= priorStart ||
                Math.Abs((systemInfo.CreationTimeUtc - micInfo.CreationTimeUtc).TotalSeconds) > 1 ||
                Math.Abs((systemInfo.LastWriteTimeUtc - micInfo.LastWriteTimeUtc).TotalSeconds) > 2)
                throw new InvalidDataException("The paired chunk timestamps do not support a reliable recovery timeline.");
            priorStart = start;
            var offset = Math.Max(0, Samples(start - manifest.StartedAtUtc));
            var systemLength = AddChunk(system, systemInfo, offset);
            var micLength = AddChunk(microphone, micInfo, offset);
            if (systemLength == 0 && micLength == 0)
                throw new InvalidDataException("Neither audio track contains samples in a paired capture chunk.");
            if (micLength - systemLength > SampleRate)
                gaps.Add(new PartialAudioRecoveryGap("system audio", index, Duration(offset + systemLength), Duration(offset + micLength)));
            if (systemLength - micLength > SampleRate)
                gaps.Add(new PartialAudioRecoveryGap("microphone", index, Duration(offset + micLength), Duration(offset + systemLength)));
        }
        return (system, microphone);

        static long AddChunk(List<Chunk> track, FileInfo file, long offset)
        {
            using var reader = new WaveFileReader(file.FullName);
            if (reader.Length > file.Length - 44 || reader.Length % reader.WaveFormat.BlockAlign != 0)
                throw new InvalidDataException("A paired capture chunk has a truncated sample payload.");
            // Closing a chunk can be delayed by sleep or loss of input. Its
            // payload may be shorter than its observed lifetime, never longer.
            if ((reader.TotalTime - (file.LastWriteTimeUtc - file.CreationTimeUtc)).TotalSeconds > 2)
                throw new InvalidDataException("A paired capture chunk's samples disagree with its recorded file times.");
            var length = Samples(reader.TotalTime);
            var start = Math.Max(offset, track.LastOrDefault()?.End ?? 0);
            if (start - offset > SampleRate)
                throw new InvalidDataException("Paired capture chunks overlap by more than one second.");
            if (length > 0) track.Add(new Chunk(file.FullName, start, start + length));
            return length;
        }
    }

    private static FileInfo CaptureFile(string path, string root)
    {
        if (!MeetingRecoverySourceInspector.InputsWithinRoots([path], [root]) ||
            !MeetingRecoverySourceInspector.HasNoReparseAncestors(path, root) ||
            CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(path))
            throw new InvalidDataException("A capture chunk is outside the local meeting work folder or is online only.");
        return new FileInfo(path);
    }

    private static List<Chunk> PlanTrack(IReadOnlyList<string> paths, Group[] groups, DateTimeOffset sessionStart,
        string root, Action checkAdmission)
    {
        if (groups.Length == 0)
            groups = [new Group(sessionStart, null, paths)];
        else if (paths.Count > 0 && !paths.SequenceEqual(groups.SelectMany(group => group.Paths), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Capture chunks do not match their recorded audio groups.");

        var result = new List<Chunk>();
        var inspector = new WavInputInspector();
        foreach (var group in groups)
        {
            var next = Samples(group.Start - sessionStart);
            if (next < 0 || next < (result.LastOrDefault()?.End ?? 0))
                throw new InvalidDataException("Capture audio groups overlap or have invalid start times.");
            foreach (var path in group.Paths)
            {
                checkAdmission();
                var file = CaptureFile(path, root);
                var inspected = inspector.Inspect(path);
                using var wave = new WaveFileReader(path);
                if (inspected.Disposition != WavInputDisposition.Valid || wave.Length <= 0 ||
                    wave.Length % wave.WaveFormat.BlockAlign != 0 || wave.Length > file.Length - 44)
                    throw new InvalidDataException("A capture chunk needs review before the recording can be split.");
                var end = next + Samples(wave.TotalTime);
                if (end > next)
                    result.Add(new Chunk(path, next, end));
                next = end;
            }
            if (group.End is { } groupEnd && Math.Abs(next - Samples(groupEnd - sessionStart)) > 5L * SampleRate)
                throw new InvalidDataException("The capture duration differs from its recorded timeline. Review the audio gaps before publishing.");
        }
        return result;
    }

    private static long Samples(TimeSpan duration) => (long)Math.Round(duration.TotalSeconds * SampleRate);
    private static TimeSpan Duration(long count) => TimeSpan.FromSeconds((double)count / SampleRate);

    private sealed class TrackReader(IReadOnlyList<Chunk> chunks) : IDisposable
    {
        private int _index;
        private AudioFileReader? _reader;
        private ISampleProvider? _samples;

        internal void Read(long position, float[] buffer, int count)
        {
            Array.Clear(buffer, 0, count);
            var offset = 0;
            while (offset < count && _index < chunks.Count)
            {
                var chunk = chunks[_index];
                if (position < chunk.Start)
                {
                    var silence = (int)Math.Min(count - offset, chunk.Start - position);
                    position += silence;
                    offset += silence;
                    continue;
                }
                if (_samples is null)
                {
                    _reader = new AudioFileReader(chunk.Path);
                    if (chunk.InputOffset > 0) _reader.CurrentTime = Duration(chunk.InputOffset);
                    ISampleProvider input = _reader;
                    input = input.WaveFormat.Channels switch
                    {
                        1 => input,
                        2 => new StereoToMonoSampleProvider(input),
                        _ => throw new InvalidDataException("Capture audio has an unsupported channel count."),
                    };
                    _samples = input.WaveFormat.SampleRate == SampleRate
                        ? input : new WdlResamplingSampleProvider(input, SampleRate);
                }
                var take = (int)Math.Min(count - offset, chunk.End - position);
                var read = _samples.Read(buffer, offset, take);
                if (read < take - 1)
                    throw new InvalidDataException("A capture chunk ended before its declared duration.");
                offset += take;
                position += take;
                if (position == chunk.End)
                {
                    Dispose();
                    _index++;
                }
            }
        }

        public void Dispose()
        {
            _samples = null;
            _reader?.Dispose();
            _reader = null;
        }
    }
}
