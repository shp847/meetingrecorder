using System.Text.Json;

namespace MeetingRecorder.Core.Services;

public static class MeetingPublishedTranscriptInspector
{
    public static MeetingRecommendationAvailability Inspect(string? markdown, string? json, string? marker)
    {
        if (string.IsNullOrWhiteSpace(markdown) && string.IsNullOrWhiteSpace(json) && string.IsNullOrWhiteSpace(marker))
            return MeetingRecommendationAvailability.Missing;
        if (string.IsNullOrWhiteSpace(markdown) || string.IsNullOrWhiteSpace(json) || string.IsNullOrWhiteSpace(marker))
            return MeetingRecommendationAvailability.Unknown;
        try
        {
            foreach (var path in new[] { markdown, json, marker })
            {
                _ = File.GetAttributes(path);
                if (CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(path) || new FileInfo(path).Length == 0)
                    return MeetingRecommendationAvailability.Unknown;
            }
            if (!File.ReadAllText(markdown).Contains("## Transcript", StringComparison.Ordinal)) return MeetingRecommendationAvailability.Unknown;
            using var stream = File.OpenRead(json);
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array
                ? MeetingRecommendationAvailability.Available : MeetingRecommendationAvailability.Unknown;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return MeetingRecommendationAvailability.Unknown;
        }
    }
}
