using MeetingRecorder.Core.Services;

namespace MeetingRecorder.App.Services;

/// <summary>Defers optional automatic cleanup while the work drive needs room for retention and capture.</summary>
internal static class AutomaticCleanupDiskSpacePolicy
{
    internal static TimeSpan MaintenanceCadence(string? workDirectory, Func<string, long>? availableBytes = null) =>
        IsBelow(workDirectory, TranscriptFirstRetention.EarlyEvictionPressureBytes, availableBytes)
            ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(5);

    internal static bool ShouldPause(string? workDirectory, Func<string, long>? availableBytes = null)
        => IsBelow(workDirectory, TranscriptFirstRetention.PressureEvictionBytes, availableBytes);

    private static bool IsBelow(string? workDirectory, long threshold, Func<string, long>? availableBytes)
    {
        if (string.IsNullOrWhiteSpace(workDirectory)) return true;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(workDirectory));
            if (string.IsNullOrWhiteSpace(root)) return true;
            var free = availableBytes?.Invoke(root) ?? new DriveInfo(root).AvailableFreeSpace;
            return free < threshold;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }
}
