using MeetingRecorder.Core.Domain;
using NAudio.Wave;

namespace MeetingRecorder.Core.Services;

// Builds review-only timeline hints from headers while a caller-owned lease
// keeps every source stable. A manifest/worker lease and publication checks
// are still required before the result can be used to recover a meeting.
internal static class CaptureGapTimelineReader
{
    private sealed record Group(DateTimeOffset Start, DateTimeOffset? End, IReadOnlyList<string> Paths);

    internal static CaptureGapTimeline.Result Read(CaptureAudioInputLease lease, MeetingSessionManifest manifest,
        Action checkAdmission, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(checkAdmission);
        token.ThrowIfCancellationRequested();
        if (manifest.EndedAtUtc is not { } end || end <= manifest.StartedAtUtc || !lease.IsCurrent())
            throw new IOException("Capture timeline inputs are unavailable.");
        var system = manifest.RawChunkPaths.ToArray();
        var microphone = manifest.MicrophoneChunkPaths.ToArray();
        var paths = system.Concat(microphone).ToArray();
        if (paths.Length == 0 || paths.Length != lease.Count ||
            paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
            throw new InvalidDataException("Capture tracks contain missing or repeated input paths.");
        var systemGroups = manifest.LoopbackCaptureSegments.Select(group => new Group(group.StartedAtUtc, group.EndedAtUtc, group.ChunkPaths)).ToArray();
        var microphoneGroups = manifest.MicrophoneCaptureSegments.Select(group => new Group(group.StartedAtUtc, group.EndedAtUtc, group.ChunkPaths)).ToArray();
        var excludedSystem = ValidateGroups(system, systemGroups, manifest.StartedAtUtc, end, lease);
        var excludedMicrophone = ValidateGroups(microphone, microphoneGroups, manifest.StartedAtUtc, end, lease);
        var left = ReadTrack(system, systemGroups, excludedSystem, lease, manifest.StartedAtUtc, end, checkAdmission, token);
        var right = ReadTrack(microphone, microphoneGroups, excludedMicrophone, lease, manifest.StartedAtUtc, end, checkAdmission, token);
        token.ThrowIfCancellationRequested();
        checkAdmission();
        if (!lease.IsCurrent()) throw new IOException("Capture input metadata changed during planning.");
        var result = CaptureGapTimeline.Build(manifest.StartedAtUtc, end, left, right, token);
        var uncertain = new List<CaptureGapTimeline.Gap>(result.Gaps);
        if (excludedSystem.Count > 0) uncertain.Add(new(CaptureGapTimeline.Track.System, TimeSpan.Zero, end - manifest.StartedAtUtc));
        if (excludedMicrophone.Count > 0) uncertain.Add(new(CaptureGapTimeline.Track.Microphone, TimeSpan.Zero, end - manifest.StartedAtUtc));
        result = result with { Gaps = CaptureGapTimeline.MergeGaps(uncertain).AsReadOnly() };
        if (!lease.IsCurrent()) throw new IOException("Capture input metadata changed during planning.");
        return result;
    }

    private static HashSet<string> ValidateGroups(string[] paths, Group[] groups, DateTimeOffset start, DateTimeOffset end,
        CaptureAudioInputLease lease)
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (groups.Length == 0) return excluded;
        if (!paths.SequenceEqual(groups.SelectMany(group => group.Paths), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Capture paths do not match their recorded groups.");
        DateTimeOffset? priorEnd = null;
        for (var index = 0; index < groups.Length; index++)
        {
            var group = groups[index];
            if (group.Start < start || group.Start >= end || group.End is { } groupEnd && (groupEnd < group.Start || groupEnd > end) ||
                priorEnd is { } prior && group.Start < prior || group.End is null && index + 1 < groups.Length)
            {
                // Some captures end with a tiny trailing file whose group was
                // opened just after the session closed. Keep it, exclude it
                // from transcription, and mark the track uncertain throughout.
                if (index != groups.Length - 1 || group.Paths.Count != 1 || group.Start < end ||
                    group.Start > end.AddSeconds(1) || group.End != end ||
                    !lease.TryGetSnapshot(group.Paths[0], out var snapshot) || snapshot is null ||
                    snapshot.Length is <= 0 or > 64 || snapshot.CreatedAt < end.AddSeconds(-1) ||
                    snapshot.CreatedAt > end.AddSeconds(1) || snapshot.WrittenAt < snapshot.CreatedAt ||
                    snapshot.WrittenAt > end.AddSeconds(1) || priorEnd is { } previousEnd && group.Start < previousEnd)
                    throw new InvalidDataException("Capture groups have inconsistent times.");
                excluded.Add(group.Paths[0]);
            }
            priorEnd = group.End;
        }
        return excluded;
    }

    private static CaptureGapTimeline.Input[] ReadTrack(string[] paths, Group[] groups, HashSet<string> excluded, CaptureAudioInputLease lease,
        DateTimeOffset sessionStart, DateTimeOffset sessionEnd, Action checkAdmission, CancellationToken token)
    {
        var bounds = new Dictionary<string, (DateTimeOffset Start, DateTimeOffset End)>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
            foreach (var path in group.Paths) bounds.Add(path, (group.Start, group.End ?? sessionEnd));
        var result = new List<CaptureGapTimeline.Input>(paths.Length);
        var inspector = new WavInputInspector();
        for (var index = 0; index < paths.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            checkAdmission();
            var path = paths[index];
            if (excluded.Contains(path)) continue;
            if (!lease.TryGetSnapshot(path, out var snapshot) || snapshot is null)
                throw new IOException("A capture input changed during planning.");
            var group = bounds.GetValueOrDefault(path, (Start: sessionStart, End: sessionEnd));
            // Timestamp uncertainty is deliberately bounded; unsupported timing
            // remains review-only rather than being guessed onto the timeline.
            if (snapshot.CreatedAt < group.Start.AddSeconds(-2) || snapshot.CreatedAt >= group.End.AddSeconds(2) ||
                snapshot.WrittenAt > group.End.AddSeconds(2) || snapshot.WrittenAt < snapshot.CreatedAt)
                throw new InvalidDataException("Capture file times do not match their group.");
            TimeSpan? duration = null;
            try
            {
                var inspection = inspector.Inspect(path);
                using var wave = new WaveFileReader(path);
                if (inspection.Disposition == WavInputDisposition.Valid && wave.WaveFormat.BlockAlign > 0 &&
                    wave.WaveFormat.Channels is 1 or 2 && wave.Length >= 0 && wave.Length <= snapshot.Length - 44 &&
                    wave.Length % wave.WaveFormat.BlockAlign == 0)
                    duration = wave.TotalTime;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or FormatException)
            { /* Invalid or unavailable audio remains an explicitly unknown interval. */ }
            result.Add(new(new CaptureTimestampPairing.Observation(index, snapshot.CreatedAt, snapshot.WrittenAt), duration));
        }
        return result.ToArray();
    }
}
