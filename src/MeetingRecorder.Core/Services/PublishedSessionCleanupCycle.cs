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
    private long? _lastManifestlessBytes;
    private bool? _manifestlessPressure;
    private bool? _sessionPressure;
    private const int SessionOrderVersion = 1;
    private const int ManifestlessOrderVersion = 1;
    private sealed record Cursor(string? LastSession, string? LastManifestlessStem, bool? ManifestlessPressure = null,
        bool? SessionPressure = null, int SessionOrderVersion = 0, int ManifestlessOrderVersion = 0,
        long? LastManifestlessBytes = null);

    private static long PlaybackSize(MeetingOutputRecord record)
    {
        try { return string.IsNullOrWhiteSpace(record.AudioPath) ? 0 : new FileInfo(record.AudioPath).Length; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return 0; }
    }

    internal static MeetingOutputRecord[] OrderManifestless(IEnumerable<MeetingOutputRecord> records) =>
        records.OrderByDescending(PlaybackSize).ThenBy(record => record.Stem, StringComparer.OrdinalIgnoreCase).ToArray();

    internal static string[] OrderSessions(IEnumerable<string> sessions, IEnumerable<MeetingOutputRecord> records, bool lowSpace)
    {
        var linked = records.Where(record => !string.IsNullOrWhiteSpace(record.ManifestPath)).ToArray();
        var partial = linked.Where(record => record.IsPartialRecovery).Select(record => record.ManifestPath!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sizes = linked
            .GroupBy(record => record.ManifestPath!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Max(PlaybackSize), StringComparer.OrdinalIgnoreCase);
        return sessions.OrderByDescending(session => partial.Contains(Path.Combine(session, "manifest.json")))
            .ThenByDescending(session => lowSpace ? sizes.GetValueOrDefault(Path.Combine(session, "manifest.json")) : 0)
            .ThenBy(session => session, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static int NextSession(string[] sessions, string? previous)
    {
        if (previous is null || sessions.Length == 0) return 0;
        var index = Array.FindIndex(sessions, path => string.Equals(path, previous, StringComparison.OrdinalIgnoreCase)) + 1;
        return index >= sessions.Length ? 0 : index;
    }

    internal static int NextManifestless(MeetingOutputRecord[] records, string? previous, long? previousBytes)
    {
        if (previous is null || records.Length == 0) return 0;
        var index = Array.FindIndex(records, record => string.Equals(record.Stem, previous, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) return (index + 1) % records.Length;
        if (previousBytes is null or < 0) return 0;
        var sizeAtCursor = previousBytes.Value;
        index = Array.FindIndex(records, record =>
        {
            var size = PlaybackSize(record);
            return size < sizeAtCursor || size == sizeAtCursor &&
                string.Compare(record.Stem, previous, StringComparison.OrdinalIgnoreCase) > 0;
        });
        return index < 0 ? 0 : index;
    }

    internal async Task<PublishedSessionWorkCleanupResult> RunAsync(string workDir, string outputDir,
        Func<bool> mayContinue, CancellationToken cancellationToken, int maximumSessions = 16,
        AppConfig? retentionConfig = null, Func<MeetingSessionManifest, bool>? terminalFailure = null,
        Func<string, long>? availableFreeBytes = null, Action<string>? cloudDecision = null)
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
            _lastSession = cursor is { SessionOrderVersion: SessionOrderVersion, LastSession: { } name } ? Path.Combine(root, name) : null;
            _lastManifestlessStem = cursor is { ManifestlessOrderVersion: ManifestlessOrderVersion, LastManifestlessBytes: >= 0 }
                ? cursor.LastManifestlessStem : null;
            _lastManifestlessBytes = _lastManifestlessStem is null ? null : cursor!.LastManifestlessBytes;
            _manifestlessPressure = cursor?.ManifestlessPressure;
            _sessionPressure = cursor?.SessionPressure;
        }
        var sessions = Directory.EnumerateDirectories(root).ToArray();
        IReadOnlyList<MeetingOutputRecord> catalog = [];
        var manifestlessUnpin = 0;
        var manifestlessExpired = 0;
        var checks = 0;
        var candidates = 0;
        var errors = 0;
        if (retentionConfig is not null && mayContinue())
        {
            _manifestlessPressure = lowSpace;
            catalog = new MeetingOutputCatalogService(new ArtifactPathBuilder())
                .ListMeetings(outputDir, retentionConfig.TranscriptOutputDir, root, cancellationToken);
            var records = OrderManifestless(catalog.Where(record => string.IsNullOrWhiteSpace(record.ManifestPath) &&
                    (!string.IsNullOrWhiteSpace(record.AudioPath) || ManifestlessAudioRetention.HasPendingExpiry(record, retentionConfig))));
            if (records.Length == 0) { _lastManifestlessStem = null; _lastManifestlessBytes = null; }
            else
            {
                var next = NextManifestless(records, _lastManifestlessStem, _lastManifestlessBytes);
                var budget = Stopwatch.StartNew();
                for (var i = 0; i < Math.Min(64, records.Length); i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!mayContinue() || i > 0 && budget.Elapsed >= TimeSpan.FromSeconds(10)) break;
                    var record = records[(next + i) % records.Length];
                    var playbackBytes = PlaybackSize(record);
                    try
                    {
                        checks++;
                        var result = await ManifestlessAudioRetention.RunAsync(record, retentionConfig, mayContinue, cancellationToken,
                            cloudDecision: cloudDecision);
                        manifestlessUnpin += result.UnpinRequests;
                        manifestlessExpired += result.CloudDeletionRequests;
                        candidates += result.RetentionCandidates;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or
                        ArgumentException or FormatException or System.Text.Json.JsonException) { errors++; }
                    _lastManifestlessStem = record.Stem;
                    _lastManifestlessBytes = playbackBytes;
                    SaveCursor(root);
                }
            }
        }
        if (_sessionPressure != lowSpace) { _lastSession = null; _sessionPressure = lowSpace; }
        sessions = OrderSessions(sessions, catalog, lowSpace);
        if (sessions.Length == 0) { _lastSession = null; return new(0, 0) { UnpinRequests = manifestlessUnpin, CloudDeletionRequests = manifestlessExpired, RetentionChecks = checks, RetentionCandidates = candidates, RetentionErrors = errors }; }
        var start = NextSession(sessions, _lastSession);
        var count = Math.Min(lowSpace && maximumSessions == 16 ? 128 : maximumSessions, sessions.Length);
        var pruned = 0; long bytes = 0; var unpin = manifestlessUnpin; var expired = manifestlessExpired;
        var restored = 0;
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
                        checks++;
                        var recovery = await PublishedPartialRecoveryMaintenance.RunAsync(store, manifestPath,
                            retentionConfig, mayContinue, cancellationToken);
                        pruned += recovery.SessionsPruned;
                        bytes += recovery.BytesReclaimed;
                        restored += recovery.PartialRecoveryArtifactsRestored;
                        var retained = await TranscriptFirstRetention.RunAsync(store, manifestPath, retentionConfig, mayContinue,
                            terminalFailure ?? (_ => false), cancellationToken, cloudDecision: cloudDecision);
                        pruned += retained.SessionsPruned;
                        bytes += retained.BytesReclaimed;
                        unpin += retained.UnpinRequests;
                        expired += retained.CloudDeletionRequests;
                        candidates += retained.RetentionCandidates;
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
            { errors++; /* Try another session; this one will be revisited on the next rotation. */ }
            _lastSession = session;
            SaveCursor(root);
        }
        return new(pruned, bytes) { UnpinRequests = unpin, CloudDeletionRequests = expired, RetentionChecks = checks,
            RetentionCandidates = candidates, RetentionErrors = errors, PartialRecoveryArtifactsRestored = restored };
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
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (!TranscriptFirstRetention.IsOwnedPath(path) || !TranscriptFirstRetention.IsOwnedPath(temporary)) return;
                File.WriteAllText(temporary, JsonSerializer.Serialize(new Cursor(
                    _lastSession is null ? null : Path.GetFileName(_lastSession), _lastManifestlessStem, _manifestlessPressure, _sessionPressure,
                    SessionOrderVersion, ManifestlessOrderVersion, _lastManifestlessBytes)));
                File.Move(temporary, path, true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                if (attempt < 2) Thread.Sleep(attempt == 0 ? 25 : 75);
            }
            finally { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
    }
}
