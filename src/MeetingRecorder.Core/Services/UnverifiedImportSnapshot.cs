using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MeetingRecorder.Core.Services;

// A snapshot is a preserved recovery hint, not evidence that a transcript is
// complete or belongs to the original recording. It never authorizes expiry.
internal static class UnverifiedImportSnapshot
{
    internal sealed record Content(string Hash, byte[] Original, byte[] Markdown);
    private const int MaximumBytes = 64 * 1024 * 1024;
    private const int MaximumCharacters = 8 * 1024 * 1024;

    internal static Content? Read(byte[] bytes, string sessionId, string? sourceName = null)
    {
        if (bytes.Length is <= 0 or > MaximumBytes || string.IsNullOrWhiteSpace(sessionId)) return null;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object || HasDuplicates(document.RootElement)) return null;
            var snapshot = document.RootElement.Deserialize<PersistedTranscriptionSnapshot>(new JsonSerializerOptions
                { PropertyNameCaseInsensitive = true });
            if (snapshot?.Segments is not { Length: > 0 and <= 100_000 } ||
                snapshot.SessionId is not null && !string.Equals(snapshot.SessionId, sessionId, StringComparison.Ordinal)) return null;
            var output = new StringBuilder("# Unverified transcript snapshot\n\nThis text was recovered from an import work folder. Its recording and completeness could not be confirmed. It may be incomplete or belong to a different recording. Compare it with other available transcripts before relying on it.\n\n");
            output.Append("Import work folder: \n\n    ").Append(SafeLabel(sessionId)).Append("\n\n");
            if (!string.IsNullOrWhiteSpace(sourceName))
                output.Append("Source name recorded by import (unverified):\n\n    ").Append(SafeLabel(sourceName)).Append("\n\n");
            long count = 0;
            foreach (var segment in snapshot.Segments)
            {
                if (segment is null || string.IsNullOrWhiteSpace(segment.Text)) return null;
                count += segment.Text.Length;
                if (count > MaximumCharacters) return null;
                // Indented code avoids rendering transcript text as Markdown or HTML.
                foreach (var line in segment.Text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
                {
                    output.Append("    ");
                    foreach (var character in line)
                        output.Append(char.IsControl(character) && character != '\t' ? '\uFFFD' : character);
                    output.Append('\n');
                }
                output.Append('\n');
            }
            return new(Convert.ToHexString(SHA256.HashData(bytes)), bytes.ToArray(), Encoding.UTF8.GetBytes(output.ToString()));
        }
        catch (JsonException) { return null; }
    }

    private static string SafeLabel(string value) => new(value.Take(255)
        .Select(character => char.IsControl(character) ? '\uFFFD' : character).ToArray());

    private static bool HasDuplicates(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Any(g => g.Count() != 1 || HasDuplicates(g.First().Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(HasDuplicates),
        _ => false,
    };
}
