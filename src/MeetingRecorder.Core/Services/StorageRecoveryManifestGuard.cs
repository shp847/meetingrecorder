using System.Text.Json;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

// Automatic recovery must not save a typed manifest over fields that this
// version of the app cannot round-trip. Unknown or normalized-away data is
// preserved for review rather than silently discarded.
internal static class StorageRecoveryManifestGuard
{
    private const long MaximumManifestBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static bool IsSafeToRewrite(string manifestPath, string sessionRoot, MeetingSessionManifest expected,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var lease = new SynchronousLease(ImportedWorkReceiptLease.Open(manifestPath, sessionRoot,
                distinguishUnsafe: true, canRetire: false));
            var stream = lease.Held.Content;
            if (stream.Length is <= 0 or > MaximumManifestBytes) return false;
            using var original = JsonDocument.Parse(stream);
            token.ThrowIfCancellationRequested();
            var encoded = JsonSerializer.SerializeToElement(expected, Options);
            return Preserved(original.RootElement, encoded, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        { return false; }
    }

    private static bool Preserved(JsonElement original, JsonElement encoded, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (original.ValueKind != encoded.ValueKind) return false;
        switch (original.ValueKind)
        {
            case JsonValueKind.Object:
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in original.EnumerateObject())
                    if (!seen.Add(property.Name) || !encoded.TryGetProperty(property.Name, out var saved) ||
                        !Preserved(property.Value, saved, token)) return false;
                return true;
            case JsonValueKind.Array:
                if (original.GetArrayLength() != encoded.GetArrayLength()) return false;
                var index = 0;
                foreach (var item in original.EnumerateArray())
                    if (!Preserved(item, encoded[index++], token)) return false;
                return true;
            case JsonValueKind.String:
                return string.Equals(original.GetString(), encoded.GetString(), StringComparison.Ordinal);
            case JsonValueKind.Number:
                return string.Equals(original.GetRawText(), encoded.GetRawText(), StringComparison.Ordinal);
            default:
                return true;
        }
    }

    private sealed class SynchronousLease(ImportedWorkReceiptLease held) : IDisposable
    {
        internal ImportedWorkReceiptLease Held { get; } = held;
        public void Dispose() => Held.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
