using System.Text;
using System.Text.Json;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

// Holds and verifies a complete published transcript set. OneDrive files must
// be fully local and reported synced; no cloud-only content is recalled.
internal sealed class DurableTranscriptEvidence : IAsyncDisposable
{
    private const long MaximumBytes = 64L * 1024 * 1024;
    private readonly List<CloudTranscriptReadLease> _files;
    private DurableTranscriptEvidence(List<CloudTranscriptReadLease> files) => _files = files;

    internal bool IsStillDurable() => _files.Count == 3 && _files.All(file => file.IsDurable());

    internal static async Task<DurableTranscriptEvidence?> OpenAsync(string root, string markdown, string json, string ready,
        string sessionId, PartialAudioRecoveryInfo? coverage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var files = new List<CloudTranscriptReadLease>();
        try
        {
            if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 256 || sessionId.Any(char.IsControl)) return null;
            foreach (var path in new[] { markdown, json, ready })
            {
                token.ThrowIfCancellationRequested();
                files.Add(CloudTranscriptReadLease.Open(path, root));
            }
            if (files.Any(file => !file.IsDurable() || file.Content.Length is <= 0 or > MaximumBytes) || files[2].Content.Length > 4096) return null;
            using var md = new StreamReader(files[0].Content, Encoding.UTF8, true, 4096, leaveOpen: true);
            using var marker = new StreamReader(files[2].Content, Encoding.UTF8, true, 4096, leaveOpen: true);
            var text = await md.ReadToEndAsync(token);
            var readyText = await marker.ReadToEndAsync(token);
            if (!text.Split('\n').Select(line => line.TrimEnd('\r')).Contains("- Session ID: " + sessionId, StringComparer.Ordinal) ||
                !string.Equals(readyText.Trim(), "ready", StringComparison.OrdinalIgnoreCase)) return null;
            using var document = await JsonDocument.ParseAsync(files[1].Content, cancellationToken: token);
            var value = document.RootElement;
            if (HasDuplicates(value) || !Unique(value, "sessionId", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != sessionId ||
                !Unique(value, "segments", out var segments) || segments.ValueKind != JsonValueKind.Array ||
                !segments.EnumerateArray().Any(segment => Unique(segment, "text", out var item) && item.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(item.GetString()))) return null;
            var hasCoverage = Unique(value, "partialAudioRecovery", out var recovery);
            if (coverage is null)
            {
                if (hasCoverage && recovery.ValueKind != JsonValueKind.Null) return null;
            }
            else
            {
                if (!hasCoverage || recovery.ValueKind != JsonValueKind.Object) return null;
                var actual = recovery.Deserialize<PartialAudioRecoveryInfo>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (actual is null || actual.Parts is null || actual.Gaps is null ||
                    actual.IsSegmentedCapture != coverage.IsSegmentedCapture || !actual.Parts.SequenceEqual(coverage.Parts) ||
                    !actual.Gaps.SequenceEqual(coverage.Gaps)) return null;
            }
            if (files.Any(file => !file.IsDurable())) return null;
            var result = new DurableTranscriptEvidence(files);
            files = [];
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException or NotSupportedException or System.Security.SecurityException)
        { return null; }
        finally { for (var index = files.Count - 1; index >= 0; index--) await files[index].DisposeAsync(); }
    }

    private static bool Unique(JsonElement value, string name, out JsonElement result)
    {
        result = default;
        if (value.ValueKind != JsonValueKind.Object) return false;
        var found = false;
        foreach (var property in value.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (found) return false;
            found = true; result = property.Value;
        }
        return found;
    }

    private static bool HasDuplicates(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
            .Any(group => group.Count() != 1 || HasDuplicates(group.First().Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(HasDuplicates),
        _ => false,
    };

    public async ValueTask DisposeAsync()
    {
        for (var index = _files.Count - 1; index >= 0; index--) await _files[index].DisposeAsync();
    }
}
