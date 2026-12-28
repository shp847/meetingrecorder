using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;
using System.Diagnostics;
using System.Text.Json;

namespace MeetingRecorder.Core.Services;

/// <summary>Revisits a bounded rotating slice of published work during an existing idle cycle.</summary>
internal sealed class PublishedSessionCleanupCycle(SessionManifestStore store)
{
    private string? _lastSession;
    private bool? _lastSessionPartial;
    private long? _lastSessionBytes;
    private string? _workRoot;
    private string? _lastManifestlessStem;
    private long? _lastManifestlessBytes;
    private bool? _manifestlessPressure;
    private bool? _sessionPressure;
    private DateTimeOffset? _lastPressureRestartUtc;
    private string? _lastImportedSession;
    private long? _lastImportedBytes;
    private readonly Dictionary<string, string> _lastPartOwner = new(StringComparer.OrdinalIgnoreCase);
    private const int SessionOrderVersion = 4;
    private const int ManifestlessOrderVersion = 2;
    private const int ImportedOrderVersion = 1;
    private sealed record Cursor(string? LastSession, string? LastManifestlessStem, bool? ManifestlessPressure = null,
        bool? SessionPressure = null, int SessionOrderVersion = 0, int ManifestlessOrderVersion = 0,
        long? LastManifestlessBytes = null, bool? LastSessionPartial = null, long? LastSessionBytes = null,
        int ImportedOrderVersion = 0, string? LastImportedSession = null, long? LastImportedBytes = null,
        DateTimeOffset? LastPressureRestartUtc = null);

    // A rising pressure signal gets one priority restart per day at most, so
    // fluctuations near the threshold cannot repeatedly starve the rotation.
    internal static bool ShouldRestartForPressure(bool? wasPressure, bool isPressure,
        DateTimeOffset? lastRestart, DateTimeOffset now) =>
        wasPressure == false && isPressure &&
        (lastRestart is null || lastRestart <= now && now - lastRestart >= TimeSpan.FromDays(1));

    internal sealed record ImportedOrder(string Path, long Bytes);

    // Log only an internal phase and numeric error codes. Exception messages
    // may contain meeting names or filesystem paths and must not be included.
    internal static string DescribeImportFailure(string phase, Exception error)
    {
        var native = error.InnerException is System.ComponentModel.Win32Exception win32 ? win32.NativeErrorCode : 0;
        return $"import-work-error-{phase}-{error.GetType().Name}-{unchecked((uint)error.HResult):X8}-{native}";
    }

    internal static ImportedOrder[] OrderImportedSessions(IEnumerable<string> sessions)
    {
        var found = new List<ImportedOrder>();
        foreach (var session in sessions)
        {
            try
            {
                if ((File.GetAttributes(session) & FileAttributes.ReparsePoint) != 0) continue;
                var processing = Path.Combine(session, "processing");
                if (!Directory.Exists(processing)) continue;
                if ((File.GetAttributes(processing) & FileAttributes.ReparsePoint) != 0) continue;
                var stage = Path.Combine(processing, "imported-source.wav");
                if (!File.Exists(stage)) continue;
                var attributes = File.GetAttributes(stage);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                    !TranscriptFirstRetention.IsFullyLocal(attributes)) continue;
                var bytes = new FileInfo(stage).Length;
                if (bytes is > 44 and <= ImportedWorkRetentionReceipt.MaximumAudioBytes) found.Add(new(session, bytes));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return found.OrderByDescending(item => item.Bytes).ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static int NextImported(ImportedOrder[] sessions, string? previous, long? previousBytes)
    {
        if (previous is null || previousBytes is null or < 0 || sessions.Length == 0) return 0;
        var index = Array.FindIndex(sessions, item => item.Bytes < previousBytes || item.Bytes == previousBytes &&
            string.Compare(item.Path, previous, StringComparison.OrdinalIgnoreCase) > 0);
        return index < 0 ? 0 : index;
    }

    private static long PlaybackSize(MeetingOutputRecord record, Func<string, bool>? isLocal = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(record.AudioPath) ||
                !(isLocal ?? CloudFileStorageOptimizer.IsLocalContentReadable)(record.AudioPath)) return 0;
            return new FileInfo(record.AudioPath).Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return 0; }
    }

    internal static MeetingOutputRecord[] OrderManifestless(IEnumerable<MeetingOutputRecord> records, Func<string, bool>? isLocal = null) =>
        records.OrderByDescending(record => PlaybackSize(record, isLocal)).ThenBy(record => record.Stem, StringComparer.OrdinalIgnoreCase).ToArray();

    internal sealed record SessionOrder(string Path, bool IsPartial, long PlaybackBytes);

    internal static SessionOrder[] OrderSessions(IEnumerable<string> sessions, IEnumerable<MeetingOutputRecord> records,
        Func<string, bool>? isLocal = null)
    {
        var linked = records.Where(record => !string.IsNullOrWhiteSpace(record.ManifestPath)).ToArray();
        var properties = linked
            .GroupBy(record => record.ManifestPath!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (Partial: group.Any(record => record.IsPartialRecovery),
                Bytes: group.Max(record => PlaybackSize(record, isLocal))), StringComparer.OrdinalIgnoreCase);
        return sessions.Select(session =>
            {
                var value = properties.GetValueOrDefault(Path.Combine(session, "manifest.json"));
                return new SessionOrder(session, value.Partial, value.Bytes);
            })
            .OrderByDescending(session => session.IsPartial)
            .ThenByDescending(session => session.PlaybackBytes)
            .ThenBy(session => session.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static int NextSession(SessionOrder[] sessions, string? previous, bool? wasPartial, long? previousBytes)
    {
        if (previous is null || wasPartial is null || previousBytes is null or < 0 || sessions.Length == 0) return 0;
        var index = Array.FindIndex(sessions, session =>
            session.IsPartial != wasPartial.Value ? wasPartial.Value && !session.IsPartial :
            session.PlaybackBytes != previousBytes.Value ? session.PlaybackBytes < previousBytes.Value :
            string.Compare(session.Path, previous, StringComparison.OrdinalIgnoreCase) > 0);
        return index < 0 ? 0 : index;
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
        Func<string, long>? availableFreeBytes = null, Action<string>? cloudDecision = null,
        Func<bool>? externalWorkerRunning = null, Func<string, bool>? unverifiedSnapshotCloud = null)
    {
        ArgumentNullException.ThrowIfNull(mayContinue);
        if (maximumSessions <= 0) throw new ArgumentOutOfRangeException(nameof(maximumSessions));
        cancellationToken.ThrowIfCancellationRequested();
        if (!mayContinue() || string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
            return PublishedSessionWorkCleanupResult.Empty;
        var root = Path.GetFullPath(workDir);
        var lowSpace = retentionConfig is not null &&
            (availableFreeBytes?.Invoke(root) ?? new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace) < TranscriptFirstRetention.EarlyEvictionPressureBytes;
        if (!string.Equals(root, _workRoot, StringComparison.OrdinalIgnoreCase))
        {
            _lastPartOwner.Clear();
            _workRoot = root;
            var cursor = ReadCursor(root);
            _lastSession = cursor is { SessionOrderVersion: SessionOrderVersion, LastSession: { } name,
                LastSessionPartial: not null, LastSessionBytes: >= 0 } ? Path.Combine(root, name) : null;
            _lastSessionPartial = _lastSession is null ? null : cursor!.LastSessionPartial;
            _lastSessionBytes = _lastSession is null ? null : cursor!.LastSessionBytes;
            _lastManifestlessStem = cursor is { ManifestlessOrderVersion: ManifestlessOrderVersion, LastManifestlessBytes: >= 0 }
                ? cursor.LastManifestlessStem : null;
            _lastManifestlessBytes = _lastManifestlessStem is null ? null : cursor!.LastManifestlessBytes;
            _manifestlessPressure = cursor?.ManifestlessPressure;
            _sessionPressure = cursor?.SessionPressure;
            _lastPressureRestartUtc = cursor?.LastPressureRestartUtc;
            _lastImportedSession = cursor is { ImportedOrderVersion: ImportedOrderVersion, LastImportedSession: { } imported,
                LastImportedBytes: >= 0 } ? Path.Combine(root, imported) : null;
            _lastImportedBytes = _lastImportedSession is null ? null : cursor!.LastImportedBytes;
            if (lowSpace && cursor is not null && cursor.SessionOrderVersion != SessionOrderVersion)
            {
                _lastManifestlessStem = null;
                _lastManifestlessBytes = null;
                _lastPressureRestartUtc = DateTimeOffset.UtcNow;
            }
        }
        var now = DateTimeOffset.UtcNow;
        if (ShouldRestartForPressure(_sessionPressure, lowSpace, _lastPressureRestartUtc, now))
        {
            _lastSession = null;
            _lastSessionPartial = null;
            _lastSessionBytes = null;
            _lastManifestlessStem = null;
            _lastManifestlessBytes = null;
            _lastPressureRestartUtc = now;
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
        _sessionPressure = lowSpace;
        var orderedSessions = OrderSessions(sessions, catalog);
        if (sessions.Length == 0) { _lastSession = null; return new(0, 0) { UnpinRequests = manifestlessUnpin, CloudDeletionRequests = manifestlessExpired, RetentionChecks = checks, RetentionCandidates = candidates, RetentionErrors = errors }; }
        var start = NextSession(orderedSessions, _lastSession, _lastSessionPartial, _lastSessionBytes);
        var count = Math.Min(maximumSessions == 16 ? lowSpace ? 128 : 64 : maximumSessions, orderedSessions.Length);
        var pruned = 0; long bytes = 0; var unpin = manifestlessUnpin; var expired = manifestlessExpired;
        var restored = 0;
        if (retentionConfig is not null && mayContinue())
        {
            if (ImportedCloudHydrationGate.Exists(root))
            {
                var recovery = await ImportedCloudHydrationRecovery.RecoverGlobalAsync(store, retentionConfig, mayContinue, cancellationToken);
                if (recovery == ImportedCloudHydrationRecovery.Outcome.Review) errors++;
                if (recovery is ImportedCloudHydrationRecovery.Outcome.Review or ImportedCloudHydrationRecovery.Outcome.Settled or ImportedCloudHydrationRecovery.Outcome.UserPinned)
                    cloudDecision?.Invoke("import-cloud-recovery-" + recovery.ToString().ToLowerInvariant());
            }
            var imports = OrderImportedSessions(sessions);
            if (imports.Length == 0) { _lastImportedSession = null; _lastImportedBytes = null; }
            else
            {
                var next = NextImported(imports, _lastImportedSession, _lastImportedBytes);
                var importBudget = Stopwatch.StartNew();
                for (var i = 0; i < Math.Min(2, imports.Length); i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!mayContinue() || i > 0 && importBudget.Elapsed >= TimeSpan.FromSeconds(10)) break;
                    var candidate = imports[(next + i) % imports.Length];
                    var importPhase = "local";
                    try
                    {
                        checks++;
                        importPhase = "snapshot-backup";
                        var backup = await UnverifiedImportSnapshotBackup.RunAsync(store,
                            Path.Combine(candidate.Path, "manifest.json"), retentionConfig, mayContinue, cancellationToken,
                            isCloud: unverifiedSnapshotCloud, workerRunning: externalWorkerRunning, freeBytes: availableFreeBytes);
                        if (backup == UnverifiedImportSnapshotBackup.Outcome.Created)
                            cloudDecision?.Invoke("import-unverified-snapshot-created");
                        importPhase = "local";
                        var reclaimed = await ImportedWorkRetentionCleanup.TryReclaimAsync(store,
                            Path.Combine(candidate.Path, "manifest.json"), retentionConfig, catalog, mayContinue, cancellationToken,
                            checkpoint: point => importPhase = "local-" + point, availableFreeBytes: availableFreeBytes);
                        if (reclaimed > 0) { pruned++; bytes += reclaimed; }
                        else if (mayContinue())
                        {
                            var manifestPath = Path.Combine(candidate.Path, "manifest.json");
                            try
                            {
                                importPhase = "cloud-admission";
                                var admitted = await ImportedCloudHydrationAdmission.TryBeginAsync(store, manifestPath, retentionConfig,
                                    catalog, mayContinue, cancellationToken, availableFreeBytes: availableFreeBytes,
                                    checkpoint: point => importPhase = "cloud-admission-" + point);
                                if (admitted == ImportedCloudHydrationAdmission.Outcome.Review)
                                {
                                    errors++;
                                    cloudDecision?.Invoke("import-cloud-admission-review-" + importPhase);
                                }
                                if (admitted == ImportedCloudHydrationAdmission.Outcome.Ready)
                                {
                                    importPhase = "cloud-execution";
                                    await using var execution = await ImportedCloudHydrationExecution.OpenAsync(retentionConfig,
                                        manifestPath, cancellationToken);
                                    if (execution is not null)
                                    {
                                        var stageBytes = await ImportedWorkRetentionCleanup.TryReclaimAsync(store, manifestPath,
                                            retentionConfig, catalog, mayContinue, cancellationToken,
                                            checkpoint: point => importPhase = "cloud-" + point,
                                            availableFreeBytes: availableFreeBytes, cloudExecution: execution);
                                        if (stageBytes > 0) cloudDecision?.Invoke("import-cloud-stage-reclaimed-pending-settlement");
                                    }
                                }
                            }
                            finally
                            {
                                // Admission can be interrupted after publishing a local intent but before
                                // its global gate. Revisit either state after releasing execution locks.
                                if (!cancellationToken.IsCancellationRequested && ImportedCloudHydrationIntent.Exists(candidate.Path))
                                {
                                    var settled = ImportedCloudHydrationGate.Exists(root)
                                        ? await ImportedCloudHydrationRecovery.RecoverGlobalAsync(store, retentionConfig, mayContinue, cancellationToken)
                                        : await ImportedCloudHydrationRecovery.RecoverOrphanAsync(store, retentionConfig, manifestPath, mayContinue, cancellationToken);
                                    if (settled == ImportedCloudHydrationRecovery.Outcome.Review) errors++;
                                    cloudDecision?.Invoke("import-cloud-recovery-" + settled.ToString().ToLowerInvariant());
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or
                        ArgumentException or FormatException or System.Text.Json.JsonException)
                    {
                        errors++;
                        cloudDecision?.Invoke(DescribeImportFailure(importPhase, error));
                    }
                    _lastImportedSession = candidate.Path;
                    _lastImportedBytes = candidate.Bytes;
                    SaveCursor(root);
                }
            }
        }
        var sessionBudget = Stopwatch.StartNew();
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!mayContinue() || i > 0 && sessionBudget.Elapsed >= TimeSpan.FromSeconds(10)) break;
            var orderedSession = orderedSessions[(start + i) % orderedSessions.Length];
            var session = orderedSession.Path;
            try
            {
                if ((File.GetAttributes(session) & FileAttributes.ReparsePoint) == 0)
                {
                    var manifestPath = Path.Combine(session, "manifest.json");
                    if (retentionConfig is not null)
                    {
                        checks++;
                        var partCleanup = await CapturePartOrphanMaintenance.RunAsync(store, root, manifestPath,
                            _lastPartOwner.GetValueOrDefault(session), mayContinue, cancellationToken);
                        if (partCleanup.Cursor is null) _lastPartOwner.Remove(session);
                        else _lastPartOwner[session] = partCleanup.Cursor;
                        if (partCleanup.Bytes > 0) { pruned++; bytes += partCleanup.Bytes; }
                        if (ImportedCloudHydrationIntent.Exists(session))
                        {
                            var cloudRecovery = await ImportedCloudHydrationRecovery.RecoverOrphanAsync(store, retentionConfig,
                                manifestPath, mayContinue, cancellationToken);
                            if (cloudRecovery == ImportedCloudHydrationRecovery.Outcome.Review) errors++;
                            if (cloudRecovery is ImportedCloudHydrationRecovery.Outcome.Review or ImportedCloudHydrationRecovery.Outcome.Settled or ImportedCloudHydrationRecovery.Outcome.UserPinned)
                                cloudDecision?.Invoke("import-cloud-recovery-" + cloudRecovery.ToString().ToLowerInvariant());
                        }
                        await ImportedWorkRestager.RestorePendingUnpinAsync(store, manifestPath, retentionConfig,
                            mayContinue, cancellationToken);
                        var recovery = await PublishedPartialRecoveryMaintenance.RunAsync(store, manifestPath,
                            retentionConfig, mayContinue, cancellationToken, externalWorkerRunning: externalWorkerRunning);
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
            _lastSessionPartial = orderedSession.IsPartial;
            _lastSessionBytes = orderedSession.PlaybackBytes;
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
            return cursor is not null && IsSimpleName(cursor.LastSession) && IsSimpleName(cursor.LastManifestlessStem) &&
                IsSimpleName(cursor.LastImportedSession) ? cursor : null;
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
                    SessionOrderVersion, ManifestlessOrderVersion, _lastManifestlessBytes, _lastSessionPartial, _lastSessionBytes,
                    ImportedOrderVersion, _lastImportedSession is null ? null : Path.GetFileName(_lastImportedSession), _lastImportedBytes,
                    _lastPressureRestartUtc)));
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
