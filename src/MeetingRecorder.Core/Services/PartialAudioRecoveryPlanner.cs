using MeetingRecorder.Core.Domain;
using NAudio.Wave;

namespace MeetingRecorder.Core.Services;

/// <summary>Describes recoverable local audio without inventing positions for missing chunks.</summary>
internal static class PartialAudioRecoveryPlanner
{
    internal sealed record Span(string Track, int Index, string Path, TimeSpan? Start, TimeSpan Duration);
    internal sealed record Gap(string Track, int Index, TimeSpan? Start, TimeSpan? End, MeetingRecommendationAvailability Availability);
    internal sealed record Plan(IReadOnlyList<Span> Spans, IReadOnlyList<Gap> Gaps)
    {
        public bool HasPartialAudio => Spans.Count > 0 && Gaps.Count > 0;
    }

    public static Plan Scan(MeetingSessionManifest manifest, string sessionRoot) =>
        Scan(manifest, sessionRoot, checkAdmission: null, resolveCachedInputs: true);

    internal static Plan Scan(MeetingSessionManifest manifest, string sessionRoot, Action? checkAdmission,
        bool resolveCachedInputs)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (resolveCachedInputs) manifest = new CloudRecoveryCopyCache().ResolveInputs(manifest);
        var spans = new List<Span>();
        var gaps = new List<Gap>();
        var loopbackGroups = manifest.LoopbackCaptureSegments.Select(segment =>
            new Group(segment.ChunkPaths, segment.StartedAtUtc, segment.EndedAtUtc)).ToArray();
        if (!SamePaths(manifest.RawChunkPaths, loopbackGroups.SelectMany(group => group.Paths)))
            loopbackGroups = [new Group(manifest.RawChunkPaths, null, null)];
        var microphoneGroups = manifest.MicrophoneCaptureSegments.Select(segment =>
            new Group(segment.ChunkPaths, segment.StartedAtUtc, segment.EndedAtUtc)).ToArray();
        if (manifest.MicrophoneChunkPaths.Count > 0 && !SamePaths(manifest.MicrophoneChunkPaths, microphoneGroups.SelectMany(group => group.Paths)))
            microphoneGroups = [new Group(manifest.MicrophoneChunkPaths.Concat(microphoneGroups.SelectMany(group => group.Paths))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), null, null)];

        ScanTrack("system audio", loopbackGroups);
        ScanTrack("microphone", microphoneGroups);
        return new Plan(spans, gaps);

        void ScanTrack(string track, IReadOnlyList<Group> groups)
        {
            var index = 0;
            foreach (var group in groups)
            {
                TimeSpan? next = manifest.StartedAtUtc != default && group.Start is { } start && start >= manifest.StartedAtUtc
                    ? start - manifest.StartedAtUtc : null;
                for (var i = 0; i < group.Paths.Count; i++, index++)
                {
                    checkAdmission?.Invoke();
                    var path = group.Paths[i];
                    var cacheRoot = CloudRecoveryCopyCache.GetDefaultRoot();
                    var withinSession = MeetingRecoverySourceInspector.InputsWithinRoots([path], [sessionRoot]) &&
                        MeetingRecoverySourceInspector.HasNoReparseAncestors(path, sessionRoot);
                    var withinCache = resolveCachedInputs && MeetingRecoverySourceInspector.InputsWithinRoots([path], [cacheRoot]) &&
                        MeetingRecoverySourceInspector.HasNoReparseAncestors(path, cacheRoot);
                    var availability = withinSession || withinCache
                        ? MeetingRecoverySourceInspector.InspectPaths([path]) : MeetingRecommendationAvailability.Unknown;
                    TimeSpan? duration = null;
                    if (availability == MeetingRecommendationAvailability.Available)
                    {
                        try
                        {
                            using var wave = new WaveFileReader(path);
                            if (wave.Length > 0 && wave.WaveFormat.BlockAlign > 0 &&
                                wave.Length % wave.WaveFormat.BlockAlign == 0 && wave.Length <= new FileInfo(path).Length - 44)
                                duration = wave.TotalTime;
                            else availability = MeetingRecommendationAvailability.Unknown;
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
                        { availability = MeetingRecommendationAvailability.Unknown; }
                    }
                    if (duration is { } availableDuration)
                    {
                        spans.Add(new Span(track, index, path, next, availableDuration));
                        // The manifest dates capture groups, not individual chunks. A chunk's
                        // duration alone cannot prove when the next chunk started.
                        next = null;
                    }
                    else
                    {
                        var end = i == group.Paths.Count - 1 && group.End is { } endTime && endTime >= manifest.StartedAtUtc
                            ? endTime - manifest.StartedAtUtc : (TimeSpan?)null;
                        if (end < next) end = null;
                        gaps.Add(new Gap(track, index, next, end, availability));
                        next = null;
                    }
                }
            }
        }
    }

    private static bool SamePaths(IEnumerable<string> expected, IEnumerable<string> actual) =>
        expected.SequenceEqual(actual, StringComparer.OrdinalIgnoreCase);

    private sealed record Group(IReadOnlyList<string> Paths, DateTimeOffset? Start, DateTimeOffset? End);
}
