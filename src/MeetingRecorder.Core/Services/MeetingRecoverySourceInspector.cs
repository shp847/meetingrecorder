using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

/// <summary>Checks the inputs the processor will actually read, without opening cloud placeholders.</summary>
public static class MeetingRecoverySourceInspector
{
    public static MeetingRecommendationAvailability Inspect(string? publishedAudioPath, MeetingSessionManifest? manifest)
    {
        if (manifest?.ImportedSourceAudio is not null)
            return MeetingRecommendationAvailability.Unknown; // Imported work requires its staged receipt to be verified.

        return InspectPaths(GetProcessorSourcePaths(publishedAudioPath, manifest));
    }

    public static MeetingRecommendationAvailability InspectPaths(string?[] paths)
    {
        if (paths.Length == 0 || paths.Any(string.IsNullOrWhiteSpace)) return MeetingRecommendationAvailability.Missing;

        try
        {
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                _ = File.GetAttributes(path!);
                if (CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(path!)) return MeetingRecommendationAvailability.Unknown;
                using var stream = new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length == 0) return MeetingRecommendationAvailability.Missing;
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
