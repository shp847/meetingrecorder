using System.Text.Json;

namespace MeetingRecorder.Core.Services;

// Durable intent for retiring one byte-proven temporary part. The record
// itself does not authorize deletion; live handles and proof must be rechecked.
internal static class CapturePartReclaimRecord
{
    internal sealed record Intent(int Version, Guid Generation, string SessionId, int Index, string InputRevision,
        string OrphanOwnerName, string OrphanOwnerIdentity, string OrphanOwnerHash, string OrphanIdentity,
        string CandidateOwnerPath, string CandidateOwnerIdentity, string CandidateOwnerHash, string CandidateIdentity,
        string CandidateHash, long OrphanLength, string JournalIdentity);

    private const int MaximumBytes = 8192;
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly string[] Fields = ["version", "generation", "sessionId", "index", "inputRevision",
        "orphanOwnerName", "orphanOwnerIdentity", "orphanOwnerHash", "orphanIdentity", "candidateOwnerPath",
        "candidateOwnerIdentity", "candidateOwnerHash", "candidateIdentity", "candidateHash", "orphanLength", "journalIdentity"];

    internal static byte[]? Encode(Intent intent)
    {
        if (!Valid(intent)) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(intent, Options);
        return bytes.Length <= MaximumBytes ? bytes : null;
    }

    internal static Intent? Read(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is <= 0 or > MaximumBytes) return null;
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            var fields = document.RootElement.EnumerateObject().Select(property => property.Name).ToArray();
            if (fields.Length != Fields.Length || fields.Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Length ||
                fields.Any(field => !Fields.Contains(field, StringComparer.Ordinal))) return null;
            var intent = document.RootElement.Deserialize<Intent>(Options);
            return Valid(intent) ? intent : null;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException) { return null; }
    }

    private static bool Valid(Intent? intent)
    {
        if (intent is null || intent.Version != 1 || intent.Generation == Guid.Empty || intent.Index is <= 0 or > 100_000 ||
            intent.OrphanLength is < 0 or > 128L * 1024 * 1024 || !Hash(intent.InputRevision) || !Hash(intent.OrphanOwnerHash) ||
            !Hash(intent.CandidateOwnerHash) || !Hash(intent.CandidateHash) || !Identity(intent.JournalIdentity) ||
            !Identity(intent.OrphanOwnerIdentity) || !Identity(intent.OrphanIdentity) ||
            !Identity(intent.CandidateOwnerIdentity) || !Identity(intent.CandidateIdentity) ||
            !CanonicalPath(intent.CandidateOwnerPath)) return false;
        return OwnerName(intent.OrphanOwnerName, intent, intent.OrphanIdentity, intent.OrphanOwnerIdentity) &&
            OwnerName(Path.GetFileName(intent.CandidateOwnerPath), intent, intent.CandidateIdentity, intent.CandidateOwnerIdentity);
    }

    private static bool OwnerName(string? name, Intent intent, string partIdentity, string receiptIdentity)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) || Path.GetFileName(name) != name ||
            !name.EndsWith(".owner", StringComparison.Ordinal)) return false;
        var owner = new CapturePartOwnerRecord.Owner(1, intent.Generation, intent.SessionId, intent.Index,
            name[..^6], $"part-{intent.Index:D4}.wav", partIdentity, receiptIdentity, intent.InputRevision);
        return CapturePartOwnerRecord.Encode(owner) is not null;
    }

    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static bool CanonicalPath(string? path)
    {
        try { return !string.IsNullOrWhiteSpace(path) && path.Length <= 1024 && Path.IsPathFullyQualified(path) &&
            !path.Any(char.IsControl) && string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
    private static bool Identity(string? value) => value is { Length: 25 } && value[8] == ':' &&
        value.Where((_, index) => index != 8).All(char.IsAsciiHexDigit) && value[9..].Any(character => character != '0');
}
