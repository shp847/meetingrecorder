using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingRecorder.Core.Configuration;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

/// <summary>Tracks retention for published meetings whose work manifest is unavailable.</summary>
internal static class ManifestlessAudioRetention
{
    private sealed record State(string SessionId, string Stem, DateTimeOffset VerifiedAtUtc, bool ExpiryStarted,
        string? PlaybackSignature = null, IReadOnlyList<AudioRetentionFileVersion>? PlaybackVersions = null,
        DateTimeOffset? ExpiredAtUtc = null);

    internal static bool HasPendingExpiry(MeetingOutputRecord meeting, AppConfig config)
    {
        if (!string.IsNullOrWhiteSpace(meeting.AudioPath) || string.IsNullOrWhiteSpace(meeting.Stem) ||
            Path.GetFileName(meeting.Stem) != meeting.Stem) return false;
        try
        {
            var audio = Path.GetFullPath(Path.Combine(config.AudioOutputDir, meeting.Stem + ".wav"));
            var statePath = StatePath(config, audio);
            var file = new FileInfo(statePath);
            if (!file.Exists || file.Length > 16384 || !CloudFileStorageOptimizer.IsLocalContentReadable(statePath)) return false;
            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(statePath));
            return state is { ExpiryStarted: true, ExpiredAtUtc: null } && state.Stem == meeting.Stem;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        { return false; }
    }

    private static string StatePath(AppConfig config, string audio)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(audio).ToUpperInvariant())));
        return Path.Combine(config.WorkDir, ".audio-retention", key + ".json");
    }

    internal static async Task<PublishedSessionWorkCleanupResult> RunAsync(MeetingOutputRecord meeting, AppConfig config,
        Func<bool> mayContinue, CancellationToken token, Func<string, bool>? isOneDrive = null,
        Func<IReadOnlyList<string>, bool, Action, Func<Task>?, Task<int>>? applyCloud = null,
        Func<string, long>? availableFreeBytes = null, Action<string>? cloudDecision = null)
    {
        isOneDrive ??= OneDriveAudioRetention.IsUnderConfiguredRoot;
        applyCloud ??= (paths, delete, check, beforeDelete) => OneDriveAudioRetention.ApplyAsync(paths, delete, check, beforeDelete, cloudDecision);
        if (!string.IsNullOrWhiteSpace(meeting.ManifestPath) || string.IsNullOrWhiteSpace(meeting.Stem) ||
            string.IsNullOrWhiteSpace(meeting.MarkdownPath) || string.IsNullOrWhiteSpace(meeting.JsonPath) ||
            string.IsNullOrWhiteSpace(meeting.ReadyMarkerPath) ||
            Path.GetFileName(meeting.Stem) != meeting.Stem || !mayContinue()) return PublishedSessionWorkCleanupResult.Empty;

        var audio = Path.GetFullPath(Path.Combine(config.AudioOutputDir, meeting.Stem + ".wav"));
        var markdown = Path.GetFullPath(Path.Combine(config.TranscriptOutputDir, meeting.Stem + ".md"));
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(config.TranscriptOutputDir);
        var json = Path.GetFullPath(Path.Combine(sidecars, meeting.Stem + ".json"));
        var ready = Path.GetFullPath(Path.Combine(sidecars, meeting.Stem + ".ready"));
        var archive = MeetingCleanupExecutionService.GetArchiveRoot(AppDataPaths.GetManagedRecordingsRoot());
        if ((!string.IsNullOrWhiteSpace(meeting.AudioPath) &&
                !string.Equals(audio, Path.GetFullPath(meeting.AudioPath), StringComparison.OrdinalIgnoreCase)) ||
            !string.Equals(markdown, Path.GetFullPath(meeting.MarkdownPath), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(json, Path.GetFullPath(meeting.JsonPath), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(ready, Path.GetFullPath(meeting.ReadyMarkerPath), StringComparison.OrdinalIgnoreCase) ||
            !isOneDrive(audio) || MeetingRecoverySourceInspector.InputsWithinRoots([audio], [archive]) ||
            !new[] { audio, markdown, json, ready }.All(TranscriptFirstRetention.IsOwnedPath)) return PublishedSessionWorkCleanupResult.Empty;

        if (new[] { markdown, json, ready }.Any(path => !CloudFileStorageOptimizer.IsLocalContentReadable(path)) ||
            new FileInfo(json).Length > 64L * 1024 * 1024)
            return PublishedSessionWorkCleanupResult.Empty;
        await using var markdownLock = new FileStream(markdown, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var jsonLock = new FileStream(json, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var readyLock = new FileStream(ready, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(json, token));
        if (!(document.RootElement.TryGetProperty("SessionId", out var id) || document.RootElement.TryGetProperty("sessionId", out id)) ||
            id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString())) return PublishedSessionWorkCleanupResult.Empty;
        var sessionId = id.GetString()!;
        if (!await TranscriptFirstRetention.HasVerifiedTranscriptAsync(markdown, json, ready, sessionId, token))
            return PublishedSessionWorkCleanupResult.Empty;

        var playback = new List<string> { audio };
        var segmented = false;
        var coverageFields = document.RootElement.EnumerateObject().Where(property =>
            string.Equals(property.Name, "partialAudioRecovery", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (coverageFields.Length > 1) return PublishedSessionWorkCleanupResult.Empty;
        if (coverageFields.Length == 1 && coverageFields[0].Value.ValueKind != JsonValueKind.Null)
        {
            var coverageElement = coverageFields[0].Value;
            if (coverageElement.ValueKind != JsonValueKind.Object)
                return PublishedSessionWorkCleanupResult.Empty;
            var coverage = coverageElement.Deserialize<PartialAudioRecoveryInfo>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (coverage is not { IsSegmentedCapture: true, Parts.Count: > 0, Gaps.Count: 0 } ||
                coverage.Parts.Any(part => part is null || string.IsNullOrWhiteSpace(part.FileName) || Path.GetFileName(part.FileName) != part.FileName ||
                    !Path.GetExtension(part.FileName).Equals(".wav", StringComparison.OrdinalIgnoreCase)) ||
                coverage.Parts.Select(part => part.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != coverage.Parts.Count ||
                coverage.Parts.Select(part => part.Index).Distinct().Count() != coverage.Parts.Count)
                return PublishedSessionWorkCleanupResult.Empty;
            segmented = true;
            var directory = Path.Combine(config.AudioOutputDir, meeting.Stem + " recovered portions");
            playback.AddRange(coverage.Parts.Select(part => Path.GetFullPath(Path.Combine(directory, part.FileName))));
            playback.Add(Path.GetFullPath(Path.Combine(directory, "Play recording.m3u")));
            if (playback.Any(path => !isOneDrive(path) || !TranscriptFirstRetention.IsOwnedPath(path)))
                return PublishedSessionWorkCleanupResult.Empty;
        }
        else if (meeting.IsPartialRecovery || meeting.IsSegmentedCapture)
            return PublishedSessionWorkCleanupResult.Empty;
        var stateRoot = Path.Combine(config.WorkDir, ".audio-retention");
        Directory.CreateDirectory(stateRoot);
        if (!TranscriptFirstRetention.IsOwnedPath(Path.Combine(stateRoot, "state"))) return PublishedSessionWorkCleanupResult.Empty;
        var playbackSignature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join("\n", playback.Select(path => Path.GetFullPath(path).ToUpperInvariant())))));
        var statePath = StatePath(config, audio);
        await using var held = new FileStream(statePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        State? state = null;
        if (File.Exists(statePath))
        {
            if (!CloudFileStorageOptimizer.IsLocalContentReadable(statePath) || new FileInfo(statePath).Length > 16384)
                return PublishedSessionWorkCleanupResult.Empty;
            state = JsonSerializer.Deserialize<State>(await File.ReadAllTextAsync(statePath, token));
            if (state is null || state.SessionId != sessionId || state.Stem != meeting.Stem)
                return PublishedSessionWorkCleanupResult.Empty;
            if (string.IsNullOrWhiteSpace(meeting.AudioPath) && (!state.ExpiryStarted || state.ExpiredAtUtc is not null))
                return PublishedSessionWorkCleanupResult.Empty;
            if (state.ExpiredAtUtc is not null || !string.Equals(state.PlaybackSignature, playbackSignature, StringComparison.Ordinal) ||
                !MatchesPresentVersions(state.PlaybackVersions, playback))
            {
                // A changed parts list is a new retention decision. An already
                // started expiry needs review instead of adopting new paths.
                if (state.ExpiryStarted || !await HasCompletePlaybackAsync(playback, segmented, token))
                    return PublishedSessionWorkCleanupResult.Empty;
                state = new State(sessionId, meeting.Stem, DateTimeOffset.UtcNow, false, playbackSignature, ReadVersions(playback));
                await SaveAsync(statePath, state, token);
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(meeting.AudioPath)) return PublishedSessionWorkCleanupResult.Empty;
            if (!await HasCompletePlaybackAsync(playback, segmented, token))
                return PublishedSessionWorkCleanupResult.Empty;
            state = new State(sessionId, meeting.Stem, DateTimeOffset.UtcNow, false, playbackSignature, ReadVersions(playback));
            await SaveAsync(statePath, state, token);
        }

        var now = DateTimeOffset.UtcNow;
        var expire = TranscriptFirstRetention.HasExpired(state.VerifiedAtUtc, now, 120);
        var meetingEnd = meeting.Duration is { } duration && duration > TimeSpan.Zero
            ? meeting.StartedAtUtc + duration : meeting.StartedAtUtc;
        if (!expire && !TranscriptFirstRetention.HasExpired(state.VerifiedAtUtc, now, 30) &&
            !TranscriptFirstRetention.EligibleForPressureEviction(meetingEnd, now, playback,
                availableFreeBytes ?? (path => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace)))
            return PublishedSessionWorkCleanupResult.Empty;
        if (expire && new[] { markdown, json, ready }.Any(path => OneDriveAudioRetention.IsUnderConfiguredRoot(path) && !OneDriveAudioRetention.IsSynced(path)))
            return PublishedSessionWorkCleanupResult.Empty;
        void CheckAdmission()
        {
            token.ThrowIfCancellationRequested();
            if (!mayContinue()) throw new OperationCanceledException("Audio retention paused while the app is busy.");
        }
        var present = playback.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!TranscriptFirstRetention.CanProcessPlaybackParts(present.Length, playback.Count, expire, state.ExpiryStarted))
            return PublishedSessionWorkCleanupResult.Empty;
        if (expire && present.Length == 0 && state.ExpiryStarted)
        {
            await SaveAsync(statePath, state with { ExpiryStarted = false, ExpiredAtUtc = now }, CancellationToken.None);
            return PublishedSessionWorkCleanupResult.Empty;
        }
        var changed = await applyCloud(present, expire, CheckAdmission, expire ? async () =>
        {
            // Cloud retention holds the selected handles while this callback
            // runs, so a replacement during admission cannot inherit this clock.
            if (!MatchesPresentVersions(state.PlaybackVersions, playback))
                throw new IOException("The recording changed before expiry; audio was kept.");
            if (!state.ExpiryStarted)
                await SaveAsync(statePath, state with { ExpiryStarted = true }, token);
        } : null);
        if (expire && changed == present.Length && playback.All(path => !File.Exists(path)))
            await SaveAsync(statePath, state with { ExpiryStarted = false, ExpiredAtUtc = now }, CancellationToken.None);
        return PublishedSessionWorkCleanupResult.Empty with
        {
            RetentionCandidates = 1,
            UnpinRequests = expire ? 0 : changed,
            CloudDeletionRequests = expire ? changed : 0,
        };
    }

    internal static AudioRetentionFileVersion[] ReadVersions(IEnumerable<string> paths) => paths.Select(path =>
    {
        var file = new FileInfo(path);
        if (!OneDriveAudioRetention.TryGetFileIdentity(path, out var identity))
            throw new IOException("The recording identity could not be verified; audio was kept.");
        return new AudioRetentionFileVersion(Path.GetFullPath(path), file.Length, file.LastWriteTimeUtc.Ticks, identity);
    }).ToArray();

    internal static bool MatchesPresentVersions(IReadOnlyList<AudioRetentionFileVersion>? expected, IReadOnlyList<string> paths)
    {
        if (expected is null || expected.Count != paths.Count) return false;
        for (var i = 0; i < paths.Count; i++)
        {
            if (!string.Equals(expected[i].Path, Path.GetFullPath(paths[i]), StringComparison.OrdinalIgnoreCase)) return false;
            if (!File.Exists(paths[i])) continue;
            var file = new FileInfo(paths[i]);
            if (file.Length != expected[i].Length || file.LastWriteTimeUtc.Ticks != expected[i].LastWriteTimeUtcTicks ||
                string.IsNullOrWhiteSpace(expected[i].FileIdentity) ||
                !OneDriveAudioRetention.TryGetFileIdentity(paths[i], out var identity) ||
                !string.Equals(identity, expected[i].FileIdentity, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static async Task<bool> HasCompletePlaybackAsync(IReadOnlyList<string> playback, bool segmented, CancellationToken token)
    {
        if (playback.Any(path => !File.Exists(path))) return false;
        if (!segmented) return true;
        var playlist = playback[^1];
        if (!CloudFileStorageOptimizer.IsLocalContentReadable(playlist)) return false;
        var listed = (await File.ReadAllLinesAsync(playlist, token))
            .Where(line => !string.IsNullOrWhiteSpace(line) && !line.StartsWith('#'));
        return listed.SequenceEqual(playback.Skip(1).SkipLast(1).Select(Path.GetFileName), StringComparer.Ordinal);
    }

    private static async Task SaveAsync(string path, State state, CancellationToken token)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(state), token);
            await ReplaceFileWithRetryAsync(temp, path, token);
        }
        finally { File.Delete(temp); }
    }

    internal static async Task ReplaceFileWithRetryAsync(string temporary, string destination, CancellationToken token)
    {
        var delays = new[] { 50, 100, 250, 500, 1000 };
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                File.Move(temporary, destination, overwrite: true);
                return;
            }
            catch (Exception exception) when (attempt < delays.Length && exception is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(delays[attempt], token);
            }
        }
    }
}
