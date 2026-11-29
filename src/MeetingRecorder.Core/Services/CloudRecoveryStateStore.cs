using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MeetingRecorder.Core.Services;

/// <summary>Keeps reconciliation state locally when its source receipt lives in cloud storage.</summary>
internal static class CloudRecoveryStateStore
{
    private sealed record State(string Fingerprint, string Value);

    public static string? Read(string receiptPath, string fingerprint)
    {
        try
        {
            var path = GetPath(receiptPath);
            if (path is null || !File.Exists(path) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(path)) return null;
            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(path));
            return state?.Fingerprint == fingerprint && IsValid(state.Value) ? state.Value : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return null; }
    }

    public static async Task WriteAsync(string receiptPath, string fingerprint, string value, CancellationToken cancellationToken)
    {
        var path = GetPath(receiptPath) ?? throw new IOException("Cloud recovery receipt metadata is unavailable.");
        if (!IsValid(value)) throw new ArgumentOutOfRangeException(nameof(value));
        var root = CloudRecoveryCopyCache.GetDefaultRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!MeetingRecoverySourceInspector.HasNoReparseAncestors(path, root)) throw new IOException("Local recovery state is unavailable.");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(new State(fingerprint, value)), cancellationToken);
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static bool IsValid(string state) => state is "Prepared" or "Dispatched" or "Completed" or "Restored" or "Review";

    private static string? GetPath(string receiptPath)
    {
        var observation = CloudRecoveryEnvironment.Observe(receiptPath);
        if (observation.Kind is not (RecoveryFileKind.OfflineCloud or RecoveryFileKind.HydratedCloud)) return null;
        var key = $"{Path.GetFullPath(receiptPath).ToUpperInvariant()}|{observation.Length}|{observation.LastWriteUtc.Ticks}";
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(CloudRecoveryCopyCache.GetDefaultRoot(), "states", digest + ".json");
    }
}
