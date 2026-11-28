using MeetingRecorder.Core.Domain;
using NAudio.Wave;

namespace MeetingRecorder.Core.Services;

/// <summary>Checks the inputs the processor will actually read, without opening cloud placeholders.</summary>
public static class MeetingRecoverySourceInspector
{
    internal static bool ExceedsWaveMergeLimit(long totalWaveBytes) => totalWaveBytes > uint.MaxValue - 4096L;

    public static bool InputsWithinRoots(IEnumerable<string?> paths, IEnumerable<string?> roots)
    {
        try
        {
            var allowed = roots.Where(root => !string.IsNullOrWhiteSpace(root))
                .Select(root => Path.GetFullPath(root!).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar)
                .ToArray();
            var inputs = paths.Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => Path.GetFullPath(path!)).ToArray();
            return inputs.Length > 0 && inputs.All(path => allowed.Any(root => path.StartsWith(root, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static MeetingRecommendationAvailability Inspect(string? publishedAudioPath, MeetingSessionManifest? manifest)
    {
        if (manifest?.ImportedSourceAudio is not null)
            return MeetingRecommendationAvailability.Unknown; // Imported work requires its staged receipt to be verified.

        return InspectPaths(GetProcessorSourcePaths(publishedAudioPath, manifest), manifest?.RawChunkPaths.Count > 0);
    }

    public static MeetingRecommendationAvailability InspectPaths(string?[] paths, bool enforceMergeLimit = false)
    {
        if (paths.Length == 0 || paths.Any(string.IsNullOrWhiteSpace)) return MeetingRecommendationAvailability.Missing;

        try
        {
            long totalWaveBytes = 0;
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                _ = File.GetAttributes(path!);
                if (CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(path!)) return MeetingRecommendationAvailability.Unknown;
                using var stream = new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length == 0) return MeetingRecommendationAvailability.Missing;
                if (!string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase))
                    return MeetingRecommendationAvailability.Unknown;
                try
                {
                    using var wave = new WaveFileReader(stream);
                    if (wave.Length <= 0 || wave.Length > stream.Length - stream.Position) return MeetingRecommendationAvailability.Invalid;
                    totalWaveBytes = checked(totalWaveBytes + wave.Length);
                    if (enforceMergeLimit && ExceedsWaveMergeLimit(totalWaveBytes))
                        return MeetingRecommendationAvailability.TooLarge;
                }
                catch (Exception exception) when (exception is FormatException or InvalidDataException or EndOfStreamException or ArgumentException or OverflowException)
                {
                    return MeetingRecommendationAvailability.Invalid;
                }
            }
            return MeetingRecommendationAvailability.Available;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return MeetingRecommendationAvailability.Missing;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return MeetingRecommendationAvailability.Unknown;
        }
    }

    public static string?[] GetProcessorSourcePaths(string? publishedAudioPath, MeetingSessionManifest? manifest) =>
        manifest is null
            ? new[] { publishedAudioPath }
            : manifest.RawChunkPaths.Count > 0 || manifest.MicrophoneCaptureSegments.Count > 0
                ? manifest.RawChunkPaths.Concat(manifest.MicrophoneChunkPaths)
                    .Concat(manifest.MicrophoneCaptureSegments.SelectMany(segment => segment.ChunkPaths)).Cast<string?>().ToArray()
                : new[] { manifest.MergedAudioPath };
}
