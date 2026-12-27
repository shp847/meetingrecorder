using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using System.Diagnostics;
using System.Text.Json;

namespace MeetingRecorder.Core.Services;

/// <summary>Revisits a bounded rotating slice of published work during an existing idle cycle.</summary>
internal sealed class PublishedSessionCleanupCycle(SessionManifestStore store)
{
    private string? _lastSession;
    private string? _workRoot;
    private string? _lastManifestlessStem;
    private sealed record Cursor(string? LastSession, string? LastManifestlessStem);

    internal async Task<PublishedSessionWorkCleanupResult> RunAsync(string workDir, string outputDir,
        Func<bool> mayContinue, CancellationToken cancellationToken, int maximumSessions = 16,
        AppConfig? retentionConfig = null, Func<MeetingSessionManifest, bool>? terminalFailure = null,
        Func<string, long>? availableFreeBytes = null)
    {
        ArgumentNullException.ThrowIfNull(mayContinue);
        if (maximumSessions <= 0) throw new ArgumentOutOfRangeException(nameof(maximumSessions));
        cancellationToken.ThrowIfCancellationRequested();
        if (!mayContinue() || string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
            return PublishedSessionWorkCleanupResult.Empty;
        var root = Path.GetFullPath(workDir);
        var lowSpace = retentionConfig is not null &&
            (availableFreeBytes?.Invoke(root) ?? new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace) < 20L * 1024 * 1024 * 1024;
        if (!string.Equals(root, _workRoot, StringComparison.OrdinalIgnoreCase))
        {
            _workRoot = root;
            var cursor = ReadCursor(root);
            _lastSession = cursor?.LastSession is { } name ? Path.Combine(root, name) : null;
            _lastManifestlessStem = cursor?.LastManifestlessStem;
        }
        var sessions = Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var manifestlessUnpin = 0;
        var manifestlessExpired = 0;
        if (retentionConfig is not null && mayContinue())
        {
            var records = new MeetingOutputCatalogService(new ArtifactPathBuilder())
                .ListMeetings(outputDir, retentionConfig.TranscriptOutputDir, root, cancellationToken)
                .Where(record => string.IsNullOrWhiteSpace(record.ManifestPath) &&
                    (!string.IsNullOrWhiteSpace(record.AudioPath) || ManifestlessAudioRetention.HasPendingExpiry(record, retentionConfig)))
                .OrderBy(record => record.Stem, StringComparer.OrdinalIgnoreCase).ToArray();
            if (records.Length == 0) _lastManifestlessStem = null;
            else
            {
                var next = _lastManifestlessStem is null ? 0 : Array.FindIndex(records,
                    record => string.Compare(record.Stem, _lastManifestlessStem, StringComparison.OrdinalIgnoreCase) > 0);
                if (next < 0) next = 0;
                var budget = Stopwatch.StartNew();
                for (var i = 0; i < Math.Min(lowSpace ? 64 : 8, records.Length); i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!mayContinue() || i > 0 && budget.Elapsed >= TimeSpan.FromSeconds(10)) break;
                    var record = records[(next + i) % records.Length];
                    try
                    {
                        var result = await ManifestlessAudioRetention.RunAsync(record, retentionConfig, mayContinue, cancellationToken);
                        manifestlessUnpin += result.UnpinRequests;
                        manifestlessExpired += result.CloudDeletionRequests;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or
                        ArgumentException or FormatException or System.Text.Json.JsonException) { }
                    _lastManifestlessStem = record.Stem;
                    SaveCursor(root);
                }
            }
        }
        if (sessions.Length == 0) { _lastSession = null; return new(0, 0) { UnpinRequests = manifestlessUnpin, CloudDeletionRequests = manifestlessExpired }; }
        var start = _lastSession is null ? 0 : Array.FindIndex(sessions, path => string.Compare(path, _lastSession, StringComparison.OrdinalIgnoreCase) > 0);
        if (start < 0) start = 0;
        var count = Math.Min(lowSpace && maximumSessions == 16 ? 128 : maximumSessions, sessions.Length);
        var pruned = 0; long bytes = 0; var unpin = manifestlessUnpin; var expired = manifestlessExpired;
        var sessionBudget = Stopwatch.StartNew();
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!mayContinue() || i > 0 && sessionBudget.Elapsed >= TimeSpan.FromSeconds(10)) break;
            var session = sessions[(start + i) % sessions.Length];
            try
            {
                if ((File.GetAttributes(session) & FileAttributes.ReparsePoint) == 0)
                {
                    var manifestPath = Path.Combine(session, "manifest.json");
                    if (retentionConfig is not null)
                    {
                        var retained = await TranscriptFirstRetention.RunAsync(store, manifestPath, retentionConfig, mayContinue,
                            terminalFailure ?? (_ => false), cancellationToken);
                        pruned += retained.SessionsPruned;
                        bytes += retained.BytesReclaimed;
                        unpin += retained.UnpinRequests;
                        expired += retained.CloudDeletionRequests;
                    }
                    var result = await PublishedSessionWorkCleanupService.PrunePublishedSessionWhenIdleAsync(store,
                        manifestPath, outputDir, mayContinue, cancellationToken);
                    pruned += result.SessionsPruned;
                    bytes += result.BytesReclaimed;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or
                ArgumentException or FormatException or System.Text.Json.JsonException)
            { /* Try another session; this one will be revisited on the next rotation. */ }
            _lastSession = session;
            SaveCursor(root);
        }
        return new(pruned, bytes) { UnpinRequests = unpin, CloudDeletionRequests = expired };
    }

    private static string CursorPath(string root) => Path.Combine(root, ".published-cleanup-cursor.json");

    private static bool IsSimpleName(string? name) => name is null ||
        (!string.IsNullOrWhiteSpace(name) && name != "." && name != ".." && Path.GetFileName(name) == name);

    private static Cursor? ReadCursor(string root)
    {
        try
        {
            var path = CursorPath(root);
            if (!CloudFileStorageOptimizer.IsLocalContentReadable(path) || new FileInfo(path).Length > 4096) return null;
            var cursor = JsonSerializer.Deserialize<Cursor>(File.ReadAllText(path));
            return cursor is not null && IsSimpleName(cursor.LastSession) && IsSimpleName(cursor.LastManifestlessStem) ? cursor : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        { return null; }
    }

    private void SaveCursor(string root)
    {
        var path = CursorPath(root);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (!TranscriptFirstRetention.IsOwnedPath(path) || !TranscriptFirstRetention.IsOwnedPath(temporary)) return;
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Cursor(
                _lastSession is null ? null : Path.GetFileName(_lastSession), _lastManifestlessStem)));
            File.Move(temporary, path, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { }
        finally { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
