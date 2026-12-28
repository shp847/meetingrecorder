using System.Diagnostics;

namespace MeetingRecorder.Core.Services;

// Discovers owned interrupted split parts during the existing idle rotation.
// Discovery is only a hint: the reclaimer reacquires locks and verifies all
// identities, input revisions, holds and duplicate audio before deletion.
internal static class CapturePartOrphanMaintenance
{
    private sealed record Item(string Key, string OrphanOwner, string CandidateOwner, long Bytes);
    private sealed record Owned(string Path, CapturePartOwnerRecord.Owner Record, bool HasTemporary, bool HasDestination);
    private sealed record Small(byte[] Bytes, string Identity);

    internal static async Task<(long Bytes, string? Cursor)> RunAsync(SessionManifestStore store, string workRoot,
        string manifestPath, string? cursor, Func<bool> mayContinue, CancellationToken token)
    {
        var session = Path.GetDirectoryName(manifestPath)!;
        var parts = Path.Combine(session, "processing", "segmented-capture-stage", "parts");
        if (!mayContinue() || !Directory.Exists(parts) || !MeetingRecoverySourceInspector.HasNoReparseAncestors(parts, session))
            return (0, cursor);
        var items = new List<Item>();
        var journalOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(parts, "*.tmp.owner.reclaim.json"))
        {
            token.ThrowIfCancellationRequested();
            if (!mayContinue()) return (0, cursor);
            var saved = await ReadSmallAsync(path, session, token);
            var intent = saved is null ? null : CapturePartReclaimRecord.Read(saved.Bytes);
            if (intent is null || intent.JournalIdentity != saved!.Identity ||
                !(CapturePartReclaimRecord.Encode(intent) ?? []).AsSpan().SequenceEqual(saved.Bytes)) continue;
            var owner = path[..^".reclaim.json".Length];
            if (!string.Equals(intent.OrphanOwnerName, Path.GetFileName(owner), StringComparison.Ordinal)) continue;
            journalOwners.Add(owner);
            var temporary = owner[..^".owner".Length];
            items.Add(new(path, owner, intent.CandidateOwnerPath, File.Exists(temporary) ? new FileInfo(temporary).Length : 0));
        }
        var owners = new List<Owned>();
        var destinationIdentities = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(parts, "*.tmp.owner"))
        {
            token.ThrowIfCancellationRequested();
            if (!mayContinue()) return (0, cursor);
            var saved = await ReadSmallAsync(path, session, token);
            var owner = saved is null ? null : CapturePartOwnerRecord.Read(saved.Bytes);
            if (owner is null || owner.ReceiptIdentity != saved!.Identity ||
                !(CapturePartOwnerRecord.Encode(owner) ?? []).AsSpan().SequenceEqual(saved.Bytes) ||
                !string.Equals(Path.GetFileName(path), owner.TemporaryName + ".owner", StringComparison.Ordinal)) continue;
            var hasTemporary = File.Exists(Path.Combine(parts, owner.TemporaryName));
            var destination = Path.Combine(parts, owner.DestinationName);
            var hasDestination = false;
            if (!hasTemporary && File.Exists(destination))
            {
                if (!destinationIdentities.TryGetValue(destination, out var identity))
                {
                    identity = await ReadIdentityAsync(destination, session);
                    destinationIdentities[destination] = identity;
                }
                hasDestination = identity == owner.Identity;
            }
            owners.Add(new(path, owner, hasTemporary, hasDestination));
        }
        var candidates = owners.Where(item => !item.HasTemporary && item.HasDestination)
            .GroupBy(item => (item.Record.Generation, item.Record.SessionId, item.Record.Index, item.Record.InputRevision))
            .ToDictionary(group => group.Key, group => group.First());
        foreach (var orphan in owners.Where(item => item.HasTemporary && !journalOwners.Contains(item.Path)))
        {
            if (!candidates.TryGetValue((orphan.Record.Generation, orphan.Record.SessionId,
                    orphan.Record.Index, orphan.Record.InputRevision), out var candidate)) continue;
            var temporary = Path.Combine(parts, orphan.Record.TemporaryName);
            var length = new FileInfo(temporary).Length;
            items.Add(new(orphan.Path, orphan.Path, candidate.Path, length));
        }
        var ordered = items.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        if (ordered.Length == 0) return (0, null);
        var start = cursor is null ? 0 : Array.FindIndex(ordered,
            item => string.Compare(item.Key, cursor, StringComparison.OrdinalIgnoreCase) > 0);
        if (start < 0) start = 0;
        var stopwatch = Stopwatch.StartNew();
        string? last = cursor;
        for (var index = 0; index < ordered.Length && (index == 0 || stopwatch.Elapsed < TimeSpan.FromSeconds(3)); index++)
        {
            if (!mayContinue()) break;
            var item = ordered[(start + index) % ordered.Length];
            last = item.Key;
            var outcome = await CapturePartOrphanReclaimer.RunAsync(store, workRoot, manifestPath,
                item.OrphanOwner, item.CandidateOwner, mayContinue, token);
            if (outcome == CapturePartOrphanReclaimer.Outcome.Reclaimed) return (item.Bytes, last);
        }
        return (0, last);
    }

    private static async Task<Small?> ReadSmallAsync(string path, string session, CancellationToken token)
    {
        try
        {
            await using var held = ImportedWorkReceiptLease.Open(path, session, distinguishUnsafe: true, canRetire: false);
            if (held.Content.Length is <= 0 or > 8192) return null;
            var bytes = new byte[(int)held.Content.Length];
            await held.Content.ReadExactlyAsync(bytes, token);
            return new(bytes, ImportedOwnedRestage.GetIdentity(held.Content.SafeFileHandle));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static async Task<string?> ReadIdentityAsync(string path, string session)
    {
        try
        {
            await using var held = ImportedWorkReceiptLease.Open(path, session, distinguishUnsafe: true, canRetire: false);
            return ImportedOwnedRestage.GetIdentity(held.Content.SafeFileHandle);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
