using System.Security.Cryptography;
using System.Text.Json;

namespace MeetingRecorder.Core.Services;

// A staging temporary can be reclaimed only after a matching final staging
// file exists and its held bytes prove the temporary is a duplicate prefix.
internal static class CaptureRecoveryStagingOwner
{
    internal sealed record Record(int Version, Guid Generation, string SessionId, string DestinationName,
        string TemporaryName, string TemporaryIdentity, string OwnerIdentity, long Length, string Sha256);
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static byte[] Encode(Record record) => JsonSerializer.SerializeToUtf8Bytes(record, Options);

    internal static async Task<string> HashAsync(Stream content, CancellationToken token)
    {
        content.Position = 0;
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(content, token));
        content.Position = 0;
        return hash;
    }

    internal static async Task ReclaimAsync(string sessionRoot, string destination, Guid generation, string sessionId,
        Stream expected, string hash, ImportedWorkReceiptLease final, Action checkStorage, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(destination)!;
        var name = Path.GetFileName(destination);
        _ = ImportedOwnedRestage.GetIdentity(final.Content.SafeFileHandle);
        foreach (var ownerPath in Directory.EnumerateFiles(directory, "*.owner"))
        {
            token.ThrowIfCancellationRequested();
            var ownerName = Path.GetFileName(ownerPath);
            if (!ownerName.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase) ||
                !ownerName.EndsWith(".tmp.owner", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                await using var owner = ImportedWorkReceiptLease.Open(ownerPath, sessionRoot, distinguishUnsafe: true);
                if (owner.Content.Length is <= 0 or > 4096) continue;
                var bytes = new byte[(int)owner.Content.Length];
                await owner.Content.ReadExactlyAsync(bytes, token);
                var record = JsonSerializer.Deserialize<Record>(bytes, Options);
                if (record is not { Version: 1 } || record.Generation != generation || record.SessionId != sessionId ||
                    record.DestinationName != name || string.IsNullOrWhiteSpace(record.TemporaryName) ||
                    string.IsNullOrWhiteSpace(record.TemporaryIdentity) || string.IsNullOrWhiteSpace(record.OwnerIdentity) ||
                    record.Length != expected.Length || record.Sha256 != hash ||
                    record.TemporaryName != ownerName[..^".owner".Length] ||
                    !record.TemporaryName.StartsWith(name + ".", StringComparison.Ordinal) ||
                    !record.TemporaryName.EndsWith(".tmp", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(record.TemporaryName.Substring(name.Length + 1,
                        record.TemporaryName.Length - name.Length - 5), "N", out _) ||
                    record.OwnerIdentity != ImportedOwnedRestage.GetIdentity(owner.Content.SafeFileHandle) ||
                    !Encode(record).AsSpan().SequenceEqual(bytes)) continue;
                var temporary = Path.Combine(directory, record.TemporaryName);
                if (!ImportedOwnedRestage.ExistsOrThrow(temporary))
                {
                    if (!File.Exists(Path.Combine(sessionRoot, "keep-audio")))
                    { checkStorage(); owner.Retire(); }
                    continue;
                }
                await using var orphan = ImportedWorkReceiptLease.Open(temporary, sessionRoot, distinguishUnsafe: true);
                if (record.TemporaryIdentity != ImportedOwnedRestage.GetIdentity(orphan.Content.SafeFileHandle) ||
                    orphan.Content.Length > expected.Length) continue;
                expected.Position = 0;
                var left = orphan.Content.Length;
                var original = new byte[32768];
                var candidate = new byte[32768];
                var equal = true;
                while (left > 0)
                {
                    checkStorage();
                    var count = (int)Math.Min(left, original.Length);
                    await orphan.Content.ReadExactlyAsync(original.AsMemory(0, count), token);
                    await expected.ReadExactlyAsync(candidate.AsMemory(0, count), token);
                    if (!original.AsSpan(0, count).SequenceEqual(candidate.AsSpan(0, count))) { equal = false; break; }
                    left -= count;
                }
                if (!equal || File.Exists(Path.Combine(sessionRoot, "keep-audio"))) continue;
                checkStorage();
                orphan.Retire();
                owner.Retire();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            { /* Unknown, busy or changed material stays for a later review. */ }
        }
        expected.Position = 0;
    }
}
