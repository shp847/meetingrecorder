using System.Text.Json;

namespace MeetingRecorder.Core.Services;

// A receipt is only a hint until the caller verifies the exact file identity,
// held inputs and duplicate content. Unknown or edited receipts are preserved.
internal static class CapturePartOwnerRecord
{
    internal sealed record Owner(int Version, Guid Generation, string SessionId, int Index,
        string TemporaryName, string DestinationName, string Identity, string ReceiptIdentity, string InputRevision);
    private const int MaximumBytes = 4096;
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly string[] Fields = ["version", "generation", "sessionId", "index", "temporaryName", "destinationName", "identity", "receiptIdentity", "inputRevision"];

    internal static byte[]? Encode(Owner owner)
    {
        if (!Valid(owner)) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(owner, Options);
        return bytes.Length <= MaximumBytes ? bytes : null;
    }

    internal static Owner? Read(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is <= 0 or > MaximumBytes) return null;
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            var fields = document.RootElement.EnumerateObject().Select(property => property.Name).ToArray();
            if (fields.Length != Fields.Length || fields.Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Length ||
                fields.Any(field => !Fields.Contains(field, StringComparer.Ordinal))) return null;
            var owner = document.RootElement.Deserialize<Owner>(Options);
            return Valid(owner) ? owner : null;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException) { return null; }
    }

    private static bool Valid(Owner? owner)
    {
        if (owner is null || owner.Version != 1 || owner.Generation == Guid.Empty || owner.Index is <= 0 or > 100_000 ||
            string.IsNullOrWhiteSpace(owner.SessionId) || owner.SessionId.Length > 128 ||
            owner.SessionId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')) ||
            !ValidIdentity(owner.Identity) || !ValidIdentity(owner.ReceiptIdentity) ||
            owner.InputRevision is not { Length: 64 } || owner.InputRevision.Any(character => !char.IsAsciiHexDigit(character))) return false;
        var final = $"part-{owner.Index:D4}.wav";
        if (!string.Equals(owner.DestinationName, final, StringComparison.Ordinal) ||
            owner.TemporaryName is null || owner.TemporaryName.Length != final.Length + 37 ||
            !owner.TemporaryName.StartsWith(final + ".", StringComparison.Ordinal) ||
            !owner.TemporaryName.EndsWith(".tmp", StringComparison.Ordinal)) return false;
        var nonce = owner.TemporaryName.AsSpan(final.Length + 1, owner.TemporaryName.Length - final.Length - 5);
        return nonce.Length == 32 && Guid.TryParseExact(nonce, "N", out var id) && id != Guid.Empty;
    }

    private static bool ValidIdentity(string? identity) => identity is { Length: 25 } && identity[8] == ':' &&
        identity.Where((_, index) => index != 8).All(char.IsAsciiHexDigit) && identity[9..].Any(character => character != '0');
}
