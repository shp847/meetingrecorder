using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Processing;
using NAudio.Wave;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MeetingRecorder.Core.Services;

public sealed record SpeakerLabelInfo(
    string DisplayName,
    SpeakerNameSource NameSource,
    string? SuggestedDisplayName,
    double? Confidence,
    string? SpeakerId = null,
    string? ProfileId = null,
    SpeakerNameDecisionReason? DecisionReason = null);

public sealed record SpeakerIdentityTransactionResult(
    bool IsApplied,
    string? ConflictReason = null);

public sealed record SpeakerClusterMergeTransactionResult(
    bool IsApplied,
    string? ConflictReason = null);

public sealed record SegmentAttributionOverrideTransactionResult(bool IsApplied, string? ConflictReason = null);

public sealed class MeetingOutputCatalogService
{
    private const int MaxJsonTitlePreviewBytes = 64 * 1024;
    private const string CleanupSessionIdPrefix = "- Session ID: cleanup-";

    private static readonly Regex StemPattern = new(
        "^(?<date>\\d{4}-\\d{2}-\\d{2})_(?<time>\\d{6})_(?<platform>[a-z]+)_(?<slug>.+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex JsonTitlePattern = new(
        "\"(?<name>title|Title)\"\\s*:\\s*\"(?<value>(?:\\\\.|[^\"])*)\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex MarkdownSpeakerLinePattern = new(
        "(?m)(?<prefix>^\\[\\d{2}:\\d{2}:\\d{2}\\s-\\s\\d{2}:\\d{2}:\\d{2}\\]\\s\\*\\*)(?<label>.+?)(?<suffix>:\\*\\*\\s)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ArtifactPathBuilder _pathBuilder;

    public MeetingOutputCatalogService(ArtifactPathBuilder pathBuilder)
    {
        _pathBuilder = pathBuilder;
    }

    internal static string? GetLatestSelectionCorrectionId(MeetingOutputRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.JsonPath) || !File.Exists(record.JsonPath)) return null;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(record.JsonPath)) as JsonObject;
            var revision = GetSegmentAttributionRevision(record);
            return (root?["speakerSelectionCorrections"] as JsonArray)?.OfType<JsonObject>()
                .LastOrDefault(item => item["revertedAtUtc"] is null && item["artifactRevision"]?.GetValue<string>() == revision)?["id"]?.GetValue<string>();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return null; }
    }

    internal async Task<SegmentAttributionOverrideTransactionResult> ChangeSelectionCorrectionIfCurrentAsync(
        MeetingOutputRecord record, string expectedSnapshot, IReadOnlyList<TranscriptSelectionSlice> slices,
        string operationId, bool undo, SegmentAttributionOverrideTargetKind targetKind = SegmentAttributionOverrideTargetKind.Speaker,
        string targetValue = "", CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var artifactLock = await MeetingArtifactMutationLock.AcquireIfExistingAsync(record.ManifestPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(expectedSnapshot) || GetSpeakerArtifactRevision(record) != expectedSnapshot)
            return new(false, "Meeting data changed. Reload before correcting the selected text.");
        if (string.IsNullOrWhiteSpace(record.JsonPath) || !File.Exists(record.JsonPath) ||
            string.IsNullOrWhiteSpace(record.MarkdownPath) || !File.Exists(record.MarkdownPath) ||
            string.IsNullOrWhiteSpace(record.ManifestPath) || !File.Exists(record.ManifestPath))
            return new(false, "Published transcript data is unavailable.");

        var revision = GetSegmentAttributionRevision(record);
        var artifacts = new[] { record.JsonPath, record.MarkdownPath }.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new SpeakerArtifactTransactionFile(path, path + ".selection-" + Guid.NewGuid().ToString("N") + ".tmp",
                path + ".selection-" + Guid.NewGuid().ToString("N") + ".bak")).ToArray();
        var temporary = artifacts.ToDictionary(item => item.SourcePath, item => item.TempPath, StringComparer.OrdinalIgnoreCase);
        var preserveBackups = false;
        try
        {
            foreach (var artifact in artifacts) File.Copy(artifact.SourcePath, artifact.TempPath, overwrite: false);
            var jsonPath = temporary[record.JsonPath];
            var root = JsonNode.Parse(await File.ReadAllTextAsync(jsonPath, cancellationToken)) as JsonObject;
            var transcript = MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath: null);
            if (root is null || !transcript.HasStructuredJson || transcript.InvalidPassageSplitCount > 0 ||
                !MeetingTranscriptDocumentReader.TryReadUnsplitStructuredSegments(jsonPath, out var originalSegments))
                return new(false, "Saved transcript data needs review before editing.");
            var manifest = await new SessionManifestStore(_pathBuilder).LoadAsync(record.ManifestPath, cancellationToken);
            var speakers = (manifest.ProcessingMetadata?.Speakers ?? Array.Empty<SpeakerIdentity>())
                .Where(speaker => !string.IsNullOrWhiteSpace(speaker.Id))
                .GroupBy(speaker => speaker.Id.Trim(), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
            if (!undo && targetKind == SegmentAttributionOverrideTargetKind.Speaker && !speakers.ContainsKey(targetValue))
                return new(false, "That speaker is no longer available. Reload and choose again.");
            if (!undo && targetKind == SegmentAttributionOverrideTargetKind.DisplayName &&
                (string.IsNullOrWhiteSpace(targetValue) || targetValue.Trim().StartsWith("Speaker", StringComparison.OrdinalIgnoreCase)))
                return new(false, "Enter a speaker name.");
            if (!undo)
            {
                var canonical = SpeakerClusterMergeResolver.BuildCanonicalMap(manifest.ProcessingMetadata?.SpeakerClusterMerges);
                var projectedRows = SegmentAttributionOverrideProjectionService.Project(transcript.StructuredSegments,
                    revision, speakers, transcript.SafeAttributionOverrides, canonical).Rows;
                var rowsById = projectedRows.Where(item => !string.IsNullOrWhiteSpace(item.SegmentId))
                    .GroupBy(item => item.SegmentId!, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
                string? selectedSpeakerKey = null;
                foreach (var slice in slices)
                {
                    if (!rowsById.TryGetValue(slice.SegmentId, out var projectedRow) ||
                        projectedRow.AttributionState == EffectiveSegmentAttributionState.ReviewNeeded)
                        return new(false, "The selected speaker assignment needs review before changing it.");
                    if (slices.Count > 1 && (string.IsNullOrWhiteSpace(projectedRow.EffectiveSpeakerKey) ||
                        selectedSpeakerKey is not null && projectedRow.EffectiveSpeakerKey != selectedSpeakerKey))
                        return new(false, "Select text within a single speaker block.");
                    selectedSpeakerKey ??= projectedRow.EffectiveSpeakerKey;
                }
            }
            string? reason;
            var changed = undo
                ? TranscriptSelectionCorrectionService.TryRevert(root, operationId, revision, out reason)
                : TranscriptSelectionCorrectionService.TryApply(root, originalSegments, slices, operationId, revision, targetKind, targetValue, out reason);
            if (!changed) return new(false, reason ?? "The selected text could not be corrected.");
            await File.WriteAllTextAsync(jsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
            var updated = MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath: null);
            if (!updated.HasStructuredJson || updated.InvalidPassageSplitCount > 0)
                return new(false, "The updated transcript could not be validated.");
            await RenderTranscriptPreservingHeaderAsync(temporary[record.MarkdownPath], manifest, updated, revision, speakers, cancellationToken);
            if (GetSpeakerArtifactRevision(record) != expectedSnapshot || GetSegmentAttributionRevision(record) != revision)
                return new(false, "Meeting data changed. Reload before correcting the selected text.");
            var committed = new List<SpeakerArtifactTransactionFile>();
            try
            {
                foreach (var artifact in artifacts)
                {
                    File.Replace(artifact.TempPath, artifact.SourcePath, artifact.BackupPath, true);
                    committed.Add(artifact);
                }
            }
            catch
            {
                try
                {
                    foreach (var artifact in committed.AsEnumerable().Reverse())
                        if (File.Exists(artifact.BackupPath)) File.Copy(artifact.BackupPath, artifact.SourcePath, overwrite: true);
                }
                catch { preserveBackups = true; throw; }
                throw;
            }
            return new(true);
        }
        finally
        {
            foreach (var artifact in artifacts)
            {
                TryDeleteArtifactTransactionFile(artifact.TempPath);
                if (!preserveBackups) TryDeleteArtifactTransactionFile(artifact.BackupPath);
            }
        }
    }

    internal async Task<SegmentAttributionOverrideTransactionResult> ChangePassageSplitIfCurrentAsync(
        MeetingOutputRecord record, string expectedSnapshot, string segmentId, string expectedText,
        int offset, string operationId, bool undo, CancellationToken cancellationToken = default,
        string? expectedSpeakerId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var artifactLock = await MeetingArtifactMutationLock.AcquireIfExistingAsync(record.ManifestPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(expectedSnapshot) ||
            !string.Equals(GetSpeakerArtifactRevision(record), expectedSnapshot, StringComparison.Ordinal))
            return new(false, "Meeting data changed. Reload before editing this passage.");
        if (string.IsNullOrWhiteSpace(record.JsonPath) || !File.Exists(record.JsonPath) ||
            string.IsNullOrWhiteSpace(record.MarkdownPath) || !File.Exists(record.MarkdownPath) ||
            string.IsNullOrWhiteSpace(record.ManifestPath) || !File.Exists(record.ManifestPath))
            return new(false, "Published transcript data is unavailable.");

        var sourceRevision = GetSegmentAttributionRevision(record);
        var artifacts = new[] { record.JsonPath, record.MarkdownPath }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new SpeakerArtifactTransactionFile(path, path + ".passage-" + Guid.NewGuid().ToString("N") + ".tmp",
                path + ".passage-" + Guid.NewGuid().ToString("N") + ".bak"))
            .ToArray();
        var temporary = artifacts.ToDictionary(item => item.SourcePath, item => item.TempPath, StringComparer.OrdinalIgnoreCase);
        var preserveBackups = false;
        try
        {
            foreach (var artifact in artifacts) File.Copy(artifact.SourcePath, artifact.TempPath, overwrite: false);
            var jsonPath = temporary[record.JsonPath];
            var root = JsonNode.Parse(await File.ReadAllTextAsync(jsonPath, cancellationToken)) as JsonObject;
            var transcript = MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath: null);
            if (root is null || !transcript.HasStructuredJson) return new(false, "Published transcript data is unreadable.");
            if (transcript.InvalidPassageSplitCount > 0) return new(false, "Saved passage edits need review before changing this transcript.");
            var selected = transcript.StructuredSegments.FirstOrDefault(segment => string.Equals(segment.SegmentId, segmentId, StringComparison.Ordinal));
            if (selected is null || !string.Equals(selected.Text, expectedText, StringComparison.Ordinal) ||
                !string.Equals(selected.SpeakerId, expectedSpeakerId, StringComparison.Ordinal) ||
                undo && !string.Equals(selected.ManualSplitId, operationId, StringComparison.Ordinal))
                return new(false, "The passage changed. Reload before editing it.");
            if (!MeetingTranscriptDocumentReader.TryReadUnsplitStructuredSegments(jsonPath, out var originalSegments))
                return new(false, "Published transcript data is unreadable.");
            string? reason;
            var changed = undo
                ? TranscriptPassageSplitService.TryRevert(root, operationId, out reason)
                : TranscriptPassageSplitService.TryApply(root, originalSegments, segmentId, offset, operationId, sourceRevision, out reason);
            if (!changed) return new(false, reason ?? "The passage could not be changed.");
            await File.WriteAllTextAsync(jsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellationToken);

            var updated = MeetingTranscriptDocumentReader.Read(jsonPath, markdownPath: null);
            var manifest = await new SessionManifestStore(_pathBuilder).LoadAsync(record.ManifestPath, cancellationToken);
            var speakers = (manifest.ProcessingMetadata?.Speakers ?? Array.Empty<SpeakerIdentity>())
                .Where(speaker => !string.IsNullOrWhiteSpace(speaker.Id))
                .GroupBy(speaker => speaker.Id.Trim(), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
            await RenderTranscriptPreservingHeaderAsync(temporary[record.MarkdownPath], manifest, updated, sourceRevision, speakers, cancellationToken);

            if (!string.Equals(GetSpeakerArtifactRevision(record), expectedSnapshot, StringComparison.Ordinal))
                return new(false, "Meeting data changed. Reload before editing this passage.");
            var committed = new List<SpeakerArtifactTransactionFile>();
            try
            {
                foreach (var artifact in artifacts)
                {
                    File.Replace(artifact.TempPath, artifact.SourcePath, artifact.BackupPath, true);
                    committed.Add(artifact);
                }
            }
            catch
            {
                try
                {
                    foreach (var artifact in committed.AsEnumerable().Reverse())
                        if (File.Exists(artifact.BackupPath)) File.Copy(artifact.BackupPath, artifact.SourcePath, overwrite: true);
                }
                catch { preserveBackups = true; throw; }
                throw;
            }
            return new(true);
        }
        finally
        {
            foreach (var artifact in artifacts)
            {
                TryDeleteArtifactTransactionFile(artifact.TempPath);
                if (!preserveBackups) TryDeleteArtifactTransactionFile(artifact.BackupPath);
            }
        }
    }

    public async Task<SegmentAttributionOverrideTransactionResult> ApplySegmentAttributionOverrideIfCurrentAsync(
        MeetingOutputRecord record, string expectedRevision, SegmentAttributionOverride value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var artifactLock = await MeetingArtifactMutationLock.AcquireIfExistingAsync(record.ManifestPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(expectedRevision) || !string.Equals(GetSegmentAttributionRevision(record), expectedRevision, StringComparison.Ordinal))
            return new(false, "Meeting speaker data changed. Reload before correcting this paragraph.");
        if (!string.Equals(value.ArtifactRevision, expectedRevision, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(record.JsonPath) || !File.Exists(record.JsonPath) ||
            string.IsNullOrWhiteSpace(record.MarkdownPath) || !File.Exists(record.MarkdownPath) ||
            string.IsNullOrWhiteSpace(record.ManifestPath) || !File.Exists(record.ManifestPath))
            return new(false, "Published transcript data is unavailable.");

        var expectedSnapshot = GetSpeakerArtifactRevision(record);
        var artifacts = new[] { record.JsonPath, record.MarkdownPath }
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new SpeakerArtifactTransactionFile(
                path,
                path + ".segment-override-" + Guid.NewGuid().ToString("N") + ".tmp",
                path + ".segment-override-" + Guid.NewGuid().ToString("N") + ".bak"))
            .ToArray();
        var tempByPath = artifacts.ToDictionary(item => item.SourcePath, item => item.TempPath, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var artifact in artifacts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Copy(artifact.SourcePath, artifact.TempPath, overwrite: false);
            }

            var temporaryJsonPath = tempByPath[record.JsonPath];
            var temporaryMarkdownPath = tempByPath[record.MarkdownPath];
            var root = JsonNode.Parse(await File.ReadAllTextAsync(temporaryJsonPath, cancellationToken)) as JsonObject;
            if (root is null) return new(false, "Published transcript data is unreadable.");
            var currentTranscript = MeetingTranscriptDocumentReader.Read(temporaryJsonPath, markdownPath: null);
            if (currentTranscript.InvalidPassageSplitCount > 0) return new(false, "Saved passage edits need review before changing this transcript.");
            var currentSegments = currentTranscript.StructuredSegments;
            if (!SegmentAttributionOverrideDocumentMutator.TryApply(root, value, out var reason, currentSegments)) return new(false, reason ?? "Paragraph correction could not be applied.");
            await File.WriteAllTextAsync(temporaryJsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellationToken);

            var updatedTranscript = MeetingTranscriptDocumentReader.Read(temporaryJsonPath, markdownPath: null);
            if (!updatedTranscript.HasStructuredJson || updatedTranscript.StructuredSegments.Count == 0)
                return new(false, "Published transcript data is unreadable.");
            var manifest = await new SessionManifestStore(_pathBuilder).LoadAsync(record.ManifestPath, cancellationToken);
            var speakers = (manifest.ProcessingMetadata?.Speakers ?? Array.Empty<SpeakerIdentity>())
                .Where(speaker => !string.IsNullOrWhiteSpace(speaker.Id))
                .GroupBy(speaker => speaker.Id.Trim(), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
            await RenderTranscriptPreservingHeaderAsync(temporaryMarkdownPath, manifest, updatedTranscript, expectedRevision, speakers, cancellationToken);

            if (!string.Equals(GetSegmentAttributionRevision(record), expectedRevision, StringComparison.Ordinal) ||
                !string.Equals(GetSpeakerArtifactRevision(record), expectedSnapshot, StringComparison.Ordinal)) return new(false, "Meeting speaker data changed. Reload before correcting this paragraph.");

            var committed = new List<SpeakerArtifactTransactionFile>(artifacts.Length);
            try
            {
                foreach (var artifact in artifacts)
                {
                    File.Replace(artifact.TempPath, artifact.SourcePath, artifact.BackupPath, true);
                    committed.Add(artifact);
                }
            }
            catch
            {
                foreach (var artifact in committed.AsEnumerable().Reverse())
                {
                    if (File.Exists(artifact.BackupPath)) File.Copy(artifact.BackupPath, artifact.SourcePath, overwrite: true);
                }

                throw;
            }

            return new(true);
        }
        finally
        {
            foreach (var artifact in artifacts)
            {
                TryDeleteArtifactTransactionFile(artifact.TempPath);
                TryDeleteArtifactTransactionFile(artifact.BackupPath);
            }
        }
    }

    public async Task<SegmentAttributionOverrideTransactionResult> RevertSegmentAttributionOverrideIfCurrentAsync(
        MeetingOutputRecord record, string expectedRevision, string overrideId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var artifactLock = await MeetingArtifactMutationLock.AcquireIfExistingAsync(record.ManifestPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(expectedRevision) || !string.Equals(GetSegmentAttributionRevision(record), expectedRevision, StringComparison.Ordinal))
            return new(false, "Meeting speaker data changed. Reload before reverting this paragraph correction.");
        if (string.IsNullOrWhiteSpace(overrideId) || string.IsNullOrWhiteSpace(record.JsonPath) || !File.Exists(record.JsonPath) ||
            string.IsNullOrWhiteSpace(record.MarkdownPath) || !File.Exists(record.MarkdownPath) ||
            string.IsNullOrWhiteSpace(record.ManifestPath) || !File.Exists(record.ManifestPath))
            return new(false, "Published transcript data is unavailable.");

        var expectedSnapshot = GetSpeakerArtifactRevision(record);
        var artifacts = new[] { record.JsonPath, record.MarkdownPath }
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new SpeakerArtifactTransactionFile(
                path,
                path + ".segment-override-revert-" + Guid.NewGuid().ToString("N") + ".tmp",
                path + ".segment-override-revert-" + Guid.NewGuid().ToString("N") + ".bak"))
            .ToArray();
        var tempByPath = artifacts.ToDictionary(item => item.SourcePath, item => item.TempPath, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var artifact in artifacts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Copy(artifact.SourcePath, artifact.TempPath, overwrite: false);
            }

            var temporaryJsonPath = tempByPath[record.JsonPath];
            var temporaryMarkdownPath = tempByPath[record.MarkdownPath];
            var root = JsonNode.Parse(await File.ReadAllTextAsync(temporaryJsonPath, cancellationToken)) as JsonObject;
            if (root is null) return new(false, "Published transcript data is unreadable.");
            if (MeetingTranscriptDocumentReader.Read(temporaryJsonPath, markdownPath: null).InvalidPassageSplitCount > 0)
                return new(false, "Saved passage edits need review before changing this transcript.");
            if (!SegmentAttributionOverrideDocumentMutator.TryRevert(root, overrideId, expectedRevision, out var reason))
                return new(false, reason ?? "Paragraph correction could not be reverted.");
            await File.WriteAllTextAsync(temporaryJsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellationToken);

            var updatedTranscript = MeetingTranscriptDocumentReader.Read(temporaryJsonPath, markdownPath: null);
            if (!updatedTranscript.HasStructuredJson || updatedTranscript.StructuredSegments.Count == 0)
                return new(false, "Published transcript data is unreadable.");
            var manifest = await new SessionManifestStore(_pathBuilder).LoadAsync(record.ManifestPath, cancellationToken);
            var speakers = (manifest.ProcessingMetadata?.Speakers ?? Array.Empty<SpeakerIdentity>())
                .Where(speaker => !string.IsNullOrWhiteSpace(speaker.Id))
                .GroupBy(speaker => speaker.Id.Trim(), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
            await RenderTranscriptPreservingHeaderAsync(temporaryMarkdownPath, manifest, updatedTranscript, expectedRevision, speakers, cancellationToken);
            if (!string.Equals(GetSegmentAttributionRevision(record), expectedRevision, StringComparison.Ordinal) ||
                !string.Equals(GetSpeakerArtifactRevision(record), expectedSnapshot, StringComparison.Ordinal))
                return new(false, "Meeting speaker data changed. Reload before reverting this paragraph correction.");

            var committed = new List<SpeakerArtifactTransactionFile>(artifacts.Length);
            try
            {
                foreach (var artifact in artifacts)
                {
                    File.Replace(artifact.TempPath, artifact.SourcePath, artifact.BackupPath, true);
                    committed.Add(artifact);
                }
            }
            catch
            {
                foreach (var artifact in committed.AsEnumerable().Reverse())
                {
                    if (File.Exists(artifact.BackupPath)) File.Copy(artifact.BackupPath, artifact.SourcePath, overwrite: true);
                }

                throw;
            }

            return new(true);
        }
        finally
        {
            foreach (var artifact in artifacts)
            {
                TryDeleteArtifactTransactionFile(artifact.TempPath);
                TryDeleteArtifactTransactionFile(artifact.BackupPath);
            }
        }
    }

    public IReadOnlyList<MeetingOutputRecord> ListMeetings(string audioOutputDir, string transcriptOutputDir)
    {
        return ListMeetings(audioOutputDir, transcriptOutputDir, workDir: null);
    }

    public IReadOnlyList<MeetingOutputRecord> ListMeetings(string audioOutputDir, string transcriptOutputDir, string? workDir,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pathsByStem = new Dictionary<string, MeetingOutputMutableRecord>(StringComparer.OrdinalIgnoreCase);
        var manifestInfoByStem = LoadManifestInfoByStem(workDir, cancellationToken);
        var recoveredPortions = GetOwnedRecoveryPortions(audioOutputDir, transcriptOutputDir, manifestInfoByStem, cancellationToken,
            out var recoveryDirectoryStems);
        var fragmentOutputs = FindAccidentalFragmentOutputs(audioOutputDir, workDir, manifestInfoByStem, recoveredPortions, cancellationToken);
        AddArtifacts(pathsByStem, audioOutputDir, transcriptOutputDir, cancellationToken, recoveredPortions);
        AddArtifacts(pathsByStem, transcriptOutputDir, transcriptOutputDir, cancellationToken, recoveredPortions);
        AddManifestOnlyRecords(pathsByStem, manifestInfoByStem, cancellationToken);

        return pathsByStem.Values.Where(record => !fragmentOutputs.Contains(record.Stem))
            .Select(record =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return BuildRecord(record, manifestInfoByStem.TryGetValue(record.Stem, out var manifestInfo) ? manifestInfo : null,
                    audioOutputDir, transcriptOutputDir, workDir, recoveryDirectoryStems.Contains(record.Stem));
            })
            .OrderByDescending(record => record.StartedAtUtc)
            .ThenBy(record => record.Stem, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<MeetingOutputRecord> RenameMeetingAsync(
        string audioOutputDir,
        string transcriptOutputDir,
        string existingStem,
        string newTitle,
        CancellationToken cancellationToken = default)
    {
        return await RenameMeetingAsync(
            audioOutputDir,
            transcriptOutputDir,
            existingStem,
            newTitle,
            workDir: null,
            cancellationToken);
    }

    public async Task<MeetingOutputRecord> RenameMeetingAsync(
        string audioOutputDir,
        string transcriptOutputDir,
        string existingStem,
        string newTitle,
        string? workDir,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(newTitle))
        {
            throw new ArgumentException("A meeting title is required.", nameof(newTitle));
        }

        if (!TryParseStem(existingStem, out var stemInfo))
        {
            throw new InvalidOperationException($"The output stem '{existingStem}' does not match the expected format.");
        }

        var newStem = _pathBuilder.BuildFileStem(stemInfo.Platform, stemInfo.StartedAtUtc, newTitle);
        var meetings = ListMeetings(audioOutputDir, transcriptOutputDir, workDir);
        var existing = meetings.SingleOrDefault(record => string.Equals(record.Stem, existingStem, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException($"Unable to locate published artifacts for stem '{existingStem}'.");

        var renamePairs = BuildRenamePairs(existing, newStem);
        foreach (var pair in renamePairs)
        {
            if (!string.Equals(pair.SourcePath, pair.DestinationPath, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(pair.DestinationPath))
            {
                throw new IOException($"Cannot rename '{pair.SourcePath}' because '{pair.DestinationPath}' already exists.");
            }
        }

        foreach (var pair in renamePairs)
        {
            if (string.Equals(pair.SourcePath, pair.DestinationPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            File.Move(pair.SourcePath, pair.DestinationPath, overwrite: false);
        }

        if (!string.IsNullOrWhiteSpace(existing.MarkdownPath))
        {
            await UpdateMarkdownTitleAsync(GetRenamedArtifactPath(existing.MarkdownPath, newStem), newTitle, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(existing.JsonPath))
        {
            await UpdateJsonTitleAsync(GetRenamedArtifactPath(existing.JsonPath, newStem), newTitle, cancellationToken);
        }

        await UpdateManifestTitleAsync(workDir, existingStem, newTitle, cancellationToken);

        return ListMeetings(audioOutputDir, transcriptOutputDir, workDir)
            .Single(record => string.Equals(record.Stem, newStem, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<MeetingOutputRecord> UpdateMeetingProjectAsync(
        string audioOutputDir,
        string transcriptOutputDir,
        string existingStem,
        string? projectName,
        string? workDir,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedProjectName = NormalizeOptionalMetadataValue(projectName);
        var existing = ListMeetings(audioOutputDir, transcriptOutputDir, workDir)
            .SingleOrDefault(record => string.Equals(record.Stem, existingStem, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException($"Unable to locate published artifacts for stem '{existingStem}'.");

        if (!string.IsNullOrWhiteSpace(existing.MarkdownPath) && File.Exists(existing.MarkdownPath))
        {
            await UpdateMarkdownProjectAsync(existing.MarkdownPath, normalizedProjectName, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(existing.JsonPath) && File.Exists(existing.JsonPath))
        {
            await UpdateJsonProjectAsync(existing.JsonPath, normalizedProjectName, cancellationToken);
        }

        await UpdateManifestAsync(
            workDir,
            existingStem,
            manifest => manifest with
            {
                ProjectName = normalizedProjectName,
            },
            cancellationToken);

        return ListMeetings(audioOutputDir, transcriptOutputDir, workDir)
            .Single(record => string.Equals(record.Stem, existingStem, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<MeetingOutputRecord> MergeMeetingAttendeesAsync(
        string audioOutputDir,
        string transcriptOutputDir,
        string existingStem,
        IReadOnlyList<MeetingAttendee> attendees,
        string? workDir,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var existing = ListMeetings(audioOutputDir, transcriptOutputDir, workDir)
            .SingleOrDefault(record => string.Equals(record.Stem, existingStem, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException($"Unable to locate published artifacts for stem '{existingStem}'.");

        var mergedAttendees = NormalizeAttendees(existing.Attendees.Concat(attendees).ToArray());
        var mergedKeyAttendees = NormalizeKeyAttendees(
            (existing.KeyAttendees ?? Array.Empty<string>()).Concat(mergedAttendees.Select(attendee => attendee.Name)).ToArray());
        if (AreEquivalent(existing.Attendees, mergedAttendees) &&
            (existing.KeyAttendees ?? Array.Empty<string>()).SequenceEqual(mergedKeyAttendees, StringComparer.Ordinal))
        {
            return existing;
        }

        if (!string.IsNullOrWhiteSpace(existing.JsonPath) && File.Exists(existing.JsonPath))
        {
            await UpdateJsonAttendeesAsync(existing.JsonPath, mergedAttendees, cancellationToken);
            await UpdateJsonKeyAttendeesAsync(existing.JsonPath, mergedKeyAttendees, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(existing.MarkdownPath) && File.Exists(existing.MarkdownPath))
        {
            await UpdateMarkdownKeyAttendeesAsync(existing.MarkdownPath, mergedKeyAttendees, cancellationToken);
        }

        await UpdateManifestAsync(
            workDir,
            existingStem,
            manifest => manifest with
            {
                Attendees = mergedAttendees,
                KeyAttendees = mergedKeyAttendees,
            },
            cancellationToken);

        return ListMeetings(audioOutputDir, transcriptOutputDir, workDir)
            .Single(record => string.Equals(record.Stem, existingStem, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<string> ListSpeakerLabels(MeetingOutputRecord record)
    {
        return ListSpeakerLabelDetails(record)
            .Select(label => label.DisplayName)
            .ToArray();
    }

    public IReadOnlyList<SpeakerLabelInfo> ListSpeakerLabelDetails(MeetingOutputRecord record)
    {
        var labels = TryReadJsonSpeakerLabelDetails(record.JsonPath);
        if (labels.Count > 0)
        {
            return labels;
        }

        return TryReadMarkdownSpeakerLabels(record.MarkdownPath)
            .Select(label => new SpeakerLabelInfo(label, SpeakerNameSource.None, null, null))
            .ToArray();
    }

    public async Task RenameSpeakerLabelsAsync(
        MeetingOutputRecord record,
        IReadOnlyDictionary<string, string> speakerLabelMap,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedMap = speakerLabelMap
            .Where(entry =>
                !string.IsNullOrWhiteSpace(entry.Key) &&
                !string.IsNullOrWhiteSpace(entry.Value) &&
                !string.Equals(entry.Key.Trim(), entry.Value.Trim(), StringComparison.Ordinal))
            .ToDictionary(
                entry => entry.Key.Trim(),
                entry => entry.Value.Trim(),
                StringComparer.Ordinal);

        if (normalizedMap.Count == 0)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(record.JsonPath) && File.Exists(record.JsonPath))
        {
            await UpdateJsonSpeakerLabelsAsync(record.JsonPath, normalizedMap, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(record.MarkdownPath) && File.Exists(record.MarkdownPath))
        {
            await UpdateMarkdownSpeakerLabelsAsync(record.MarkdownPath, normalizedMap, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(record.ManifestPath) && File.Exists(record.ManifestPath))
        {
            await UpdateManifestSpeakerLabelsAsync(record.ManifestPath, normalizedMap, cancellationToken);
        }
    }

    public async Task UpdateSpeakerIdentitiesAsync(
        MeetingOutputRecord record,
        IReadOnlyList<SpeakerIdentity> updatedSpeakers,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (updatedSpeakers.Count == 0)
        {
            return;
        }

        var updatedById = updatedSpeakers
            .Where(speaker => !string.IsNullOrWhiteSpace(speaker.Id))
            .GroupBy(speaker => speaker.Id.Trim(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        if (updatedById.Count == 0)
        {
            return;
        }

        var labelMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(record.ManifestPath) && File.Exists(record.ManifestPath))
        {
            var manifestStore = new SessionManifestStore(new ArtifactPathBuilder());
            var manifest = await manifestStore.LoadAsync(record.ManifestPath, cancellationToken);
            if (manifest.ProcessingMetadata?.Speakers is { Count: > 0 } speakers)
            {
                var mergedSpeakers = speakers
                    .Select(speaker =>
                    {
                        if (!updatedById.TryGetValue(speaker.Id, out var updatedSpeaker))
                        {
                            return speaker;
                        }

                        if (!string.Equals(speaker.DisplayName, updatedSpeaker.DisplayName, StringComparison.Ordinal) &&
                            !string.IsNullOrWhiteSpace(speaker.DisplayName) &&
                            !string.IsNullOrWhiteSpace(updatedSpeaker.DisplayName))
                        {
                            labelMap[speaker.DisplayName] = updatedSpeaker.DisplayName;
                        }

                        return updatedSpeaker;
                    })
                    .ToArray();

                await manifestStore.SaveAsync(
                    manifest with
                    {
                        ProcessingMetadata = manifest.ProcessingMetadata with
                        {
                            Speakers = mergedSpeakers,
                        },
                    },
                    record.ManifestPath,
                    cancellationToken);
            }
        }

        if (!string.IsNullOrWhiteSpace(record.JsonPath) && File.Exists(record.JsonPath))
        {
            await UpdateJsonSpeakerIdentitiesAsync(record.JsonPath, updatedById, cancellationToken);
        }

        if (labelMap.Count > 0 &&
            !string.IsNullOrWhiteSpace(record.MarkdownPath) &&
            File.Exists(record.MarkdownPath))
        {
            await UpdateMarkdownSpeakerLabelsAsync(record.MarkdownPath, labelMap, cancellationToken);
        }
    }

    /// <summary>
    /// Builds an opaque revision from only the speaker-facing artifacts. It contains no transcript
    /// content and is suitable for optimistic concurrency checks in the UI.
    /// </summary>
    public static string GetSpeakerArtifactRevision(MeetingOutputRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in new[] { record.ManifestPath, record.JsonPath, record.MarkdownPath })
        {
            var normalizedPath = string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFullPath(path);
            var descriptor = string.IsNullOrWhiteSpace(normalizedPath)
                ? "missing-path"
                : File.Exists(normalizedPath)
                    ? $"{normalizedPath}\n{new FileInfo(normalizedPath).Length}\n{File.GetLastWriteTimeUtc(normalizedPath).Ticks}"
                    : $"{normalizedPath}\nmissing";
            hash.AppendData(Encoding.UTF8.GetBytes(descriptor));
            hash.AppendData([0]);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>
    /// Builds a stable source revision for one-off attribution corrections. It intentionally
    /// ignores the correction audit and derived effective label so saving a correction does not
    /// make that correction immediately stale.
    /// </summary>
    public static string GetSegmentAttributionRevision(MeetingOutputRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendSegmentAttributionSource(hash, record.ManifestPath, normalizeTranscriptJson: false);
        AppendSegmentAttributionSource(hash, record.JsonPath, normalizeTranscriptJson: true);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void AppendSegmentAttributionSource(IncrementalHash hash, string? path, bool normalizeTranscriptJson)
    {
        var normalizedPath = string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFullPath(path);
        if (string.IsNullOrWhiteSpace(normalizedPath) || !File.Exists(normalizedPath))
        {
            hash.AppendData(Encoding.UTF8.GetBytes($"{normalizedPath}\nmissing"));
            hash.AppendData([0]);
            return;
        }

        try
        {
            if (normalizeTranscriptJson && JsonNode.Parse(File.ReadAllText(normalizedPath)) is JsonObject root)
            {
                root.Remove("speakerAttributionOverrides");
                root.Remove("manualTranscriptSplits");
                root.Remove("speakerSelectionCorrections");
                var segments = root["segments"] as JsonArray ?? root["Segments"] as JsonArray;
                if (segments is not null)
                {
                    foreach (var segment in segments.OfType<JsonObject>())
                    {
                        var sourceLabel = segment["displaySpeakerLabel"] ?? segment["DisplaySpeakerLabel"];
                        if (sourceLabel is not null)
                        {
                            segment[segment.ContainsKey("speakerLabel") ? "speakerLabel" : "SpeakerLabel"] = sourceLabel.DeepClone();
                        }
                        if (segment["manualSourceLabelAdded"]?.GetValue<bool>() == true)
                        {
                            segment.Remove("displaySpeakerLabel");
                            segment.Remove("manualSourceLabelAdded");
                        }
                        if (segment["manualSpeakerLabelWasMissing"]?.GetValue<bool>() == true)
                        {
                            segment.Remove("speakerLabel");
                            segment.Remove("manualSpeakerLabelWasMissing");
                        }
                    }
                }

                hash.AppendData(Encoding.UTF8.GetBytes(root.ToJsonString()));
            }
            else
            {
                hash.AppendData(File.ReadAllBytes(normalizedPath));
            }
        }
        catch
        {
            hash.AppendData(Encoding.UTF8.GetBytes($"{normalizedPath}\nunreadable"));
        }

        hash.AppendData([0]);
    }

    private static async Task RenderTranscriptPreservingHeaderAsync(
        string markdownPath, MeetingSessionManifest manifest, MeetingTranscriptReaderResult transcript, string revision,
        IReadOnlyDictionary<string, SpeakerIdentity> speakers, CancellationToken cancellationToken)
    {
        var rendered = new TranscriptRenderer().RenderMarkdown(manifest, transcript.StructuredSegments,
            segment => SegmentAttributionOverrideResolver.Resolve(segment, revision, speakers, transcript.SafeAttributionOverrides,
                SpeakerClusterMergeResolver.BuildCanonicalMap(manifest.ProcessingMetadata?.SpeakerClusterMerges)).DisplayLabel);
        var original = await File.ReadAllTextAsync(markdownPath, cancellationToken);
        const string heading = "## Transcript";
        var originalStart = original.IndexOf(heading, StringComparison.Ordinal);
        var renderedStart = rendered.IndexOf(heading, StringComparison.Ordinal);
        if (originalStart >= 0 && renderedStart >= 0) rendered = original[..originalStart] + rendered[renderedStart..];
        await File.WriteAllTextAsync(markdownPath, rendered, cancellationToken);
    }

    private async Task RebasePassageCorrectionsAfterSpeakerChangeAsync(
        MeetingOutputRecord original, MeetingOutputRecord temporary, string previousRevision, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(temporary.JsonPath) || !File.Exists(temporary.JsonPath) ||
            string.IsNullOrWhiteSpace(temporary.MarkdownPath) || !File.Exists(temporary.MarkdownPath) ||
            string.IsNullOrWhiteSpace(temporary.ManifestPath) || !File.Exists(temporary.ManifestPath)) return;
        if (MeetingTranscriptDocumentReader.Read(original.JsonPath, markdownPath: null).InvalidPassageSplitCount > 0)
            throw new InvalidDataException("Saved passage edits need review before changing speaker labels.");
        var oldManifest = await new SessionManifestStore(_pathBuilder).LoadAsync(original.ManifestPath!, cancellationToken);
        var newManifest = await new SessionManifestStore(_pathBuilder).LoadAsync(temporary.ManifestPath, cancellationToken);
        var oldIds = (oldManifest.ProcessingMetadata?.Speakers ?? []).Select(speaker => speaker.Id).OrderBy(id => id, StringComparer.Ordinal);
        var newIds = (newManifest.ProcessingMetadata?.Speakers ?? []).Select(speaker => speaker.Id).OrderBy(id => id, StringComparer.Ordinal);
        if (!oldIds.SequenceEqual(newIds, StringComparer.Ordinal)) return;
        var nextRevision = GetSegmentAttributionRevision(temporary);
        var root = JsonNode.Parse(await File.ReadAllTextAsync(temporary.JsonPath, cancellationToken)) as JsonObject;
        if (root is null) throw new InvalidDataException("Published transcript data is unreadable.");
        if (root["speakerAttributionOverrides"] is JsonArray overrides)
        {
            foreach (var item in overrides.OfType<JsonObject>())
            {
                var key = item.ContainsKey("artifactRevision") ? "artifactRevision" : "ArtifactRevision";
                if (string.Equals(item[key]?.GetValue<string>(), previousRevision, StringComparison.Ordinal)) item[key] = nextRevision;
            }
            await File.WriteAllTextAsync(temporary.JsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
        }
        if (root["speakerSelectionCorrections"] is JsonArray selectionCorrections)
        {
            foreach (var item in selectionCorrections.OfType<JsonObject>())
                if (string.Equals(item["artifactRevision"]?.GetValue<string>(), previousRevision, StringComparison.Ordinal))
                    item["artifactRevision"] = nextRevision;
            await File.WriteAllTextAsync(temporary.JsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
        }
        var transcript = MeetingTranscriptDocumentReader.Read(temporary.JsonPath, markdownPath: null);
        if (!transcript.HasStructuredJson) return;
        var speakers = (newManifest.ProcessingMetadata?.Speakers ?? [])
            .Where(speaker => !string.IsNullOrWhiteSpace(speaker.Id))
            .GroupBy(speaker => speaker.Id.Trim(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        await RenderTranscriptPreservingHeaderAsync(temporary.MarkdownPath, newManifest, transcript, nextRevision, speakers, cancellationToken);
    }

    /// <summary>
    /// Applies speaker identity changes to manifest, JSON, and Markdown as one recoverable local
    /// transaction. The expected revision prevents a stale editor from writing over reprocessing.
    /// </summary>
    public async Task<SpeakerIdentityTransactionResult> UpdateSpeakerIdentitiesIfCurrentAsync(
        MeetingOutputRecord record,
        string expectedRevision,
        IReadOnlyList<SpeakerIdentity> updatedSpeakers,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var artifactLock = await MeetingArtifactMutationLock.AcquireIfExistingAsync(record.ManifestPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(expectedRevision))
        {
            return new SpeakerIdentityTransactionResult(false, "Meeting speaker data needs reload before changes can be applied.");
        }

        if (!string.Equals(GetSpeakerArtifactRevision(record), expectedRevision, StringComparison.Ordinal))
        {
            return new SpeakerIdentityTransactionResult(false, "Meeting speaker data changed. Reload before applying name changes.");
        }

        if (string.IsNullOrWhiteSpace(record.ManifestPath) || !File.Exists(record.ManifestPath))
        {
            return new SpeakerIdentityTransactionResult(false, "Meeting manifest is unavailable. Reload or reprocess this meeting before changing names.");
        }

        var previousAttributionRevision = GetSegmentAttributionRevision(record);
        var artifacts = new[]
            {
                record.ManifestPath,
                record.JsonPath,
                record.MarkdownPath,
            }
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new SpeakerArtifactTransactionFile(
                path,
                path + ".speaker-name-" + Guid.NewGuid().ToString("N") + ".tmp",
                path + ".speaker-name-" + Guid.NewGuid().ToString("N") + ".bak"))
            .ToArray();
        var tempByPath = artifacts.ToDictionary(item => item.SourcePath, item => item.TempPath, StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var artifact in artifacts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Copy(artifact.SourcePath, artifact.TempPath, overwrite: false);
            }

            var temporaryRecord = record with
            {
                ManifestPath = GetTemporaryPath(record.ManifestPath, tempByPath),
                JsonPath = GetTemporaryPath(record.JsonPath, tempByPath),
                MarkdownPath = GetTemporaryPath(record.MarkdownPath, tempByPath),
            };
            await UpdateSpeakerIdentitiesAsync(temporaryRecord, updatedSpeakers, cancellationToken);
            await RebasePassageCorrectionsAfterSpeakerChangeAsync(record, temporaryRecord, previousAttributionRevision, cancellationToken);

            if (!string.Equals(GetSpeakerArtifactRevision(record), expectedRevision, StringComparison.Ordinal))
            {
                return new SpeakerIdentityTransactionResult(false, "Meeting speaker data changed. Reload before applying name changes.");
            }

            var committed = new List<SpeakerArtifactTransactionFile>(artifacts.Length);
            try
            {
                foreach (var artifact in artifacts)
                {
                    File.Replace(artifact.TempPath, artifact.SourcePath, artifact.BackupPath, ignoreMetadataErrors: true);
                    committed.Add(artifact);
                }
            }
            catch
            {
                foreach (var artifact in committed.AsEnumerable().Reverse())
                {
                    if (File.Exists(artifact.BackupPath))
                    {
                        File.Copy(artifact.BackupPath, artifact.SourcePath, overwrite: true);
                    }
                }

                throw;
            }

            return new SpeakerIdentityTransactionResult(true);
        }
        finally
        {
            foreach (var artifact in artifacts)
            {
                TryDeleteArtifactTransactionFile(artifact.TempPath);
                TryDeleteArtifactTransactionFile(artifact.BackupPath);
            }
        }
    }

    /// <summary>
    /// Applies a user-confirmed canonical speaker mapping to the manifest and published
    /// transcript views as one revision-checked local transaction. Raw diarization ids,
    /// transcript text, timestamps, and voice-profile data remain unchanged.
    /// </summary>
    public async Task<SpeakerClusterMergeTransactionResult> AddSpeakerClusterMergeIfCurrentAsync(
        MeetingOutputRecord record,
        string expectedRevision,
        SpeakerClusterMergeMetadata merge,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var artifactLock = await MeetingArtifactMutationLock.AcquireIfExistingAsync(record.ManifestPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(expectedRevision) ||
            !string.Equals(GetSpeakerArtifactRevision(record), expectedRevision, StringComparison.Ordinal))
        {
            return new SpeakerClusterMergeTransactionResult(false, "Meeting speaker data changed. Reload before merging speakers.");
        }

        if (string.IsNullOrWhiteSpace(record.ManifestPath) || !File.Exists(record.ManifestPath))
        {
            return new SpeakerClusterMergeTransactionResult(false, "Meeting manifest is unavailable. Reload or reprocess this meeting before merging speakers.");
        }

        if (string.IsNullOrWhiteSpace(record.JsonPath) || !File.Exists(record.JsonPath) ||
            string.IsNullOrWhiteSpace(record.MarkdownPath) || !File.Exists(record.MarkdownPath))
        {
            return new SpeakerClusterMergeTransactionResult(false, "Published transcript artifacts are unavailable. Reload or reprocess this meeting before merging speakers.");
        }

        var manifestStore = new SessionManifestStore(_pathBuilder);
        var manifest = await manifestStore.LoadAsync(record.ManifestPath, cancellationToken);
        var existing = manifest.ProcessingMetadata?.SpeakerClusterMerges ?? Array.Empty<SpeakerClusterMergeMetadata>();
        if (existing.Any(item => string.Equals(item.OperationId, merge.OperationId, StringComparison.Ordinal)))
        {
            return new SpeakerClusterMergeTransactionResult(true);
        }

        if (!string.Equals(merge.ArtifactRevision, expectedRevision, StringComparison.Ordinal) ||
            manifest.ProcessingMetadata?.Speakers is not { Count: > 0 } speakers)
        {
            return new SpeakerClusterMergeTransactionResult(false, "Meeting speaker data changed. Reload before merging speakers.");
        }

        var currentSpeakerIds = speakers
            .Where(speaker => !string.IsNullOrWhiteSpace(speaker.Id))
            .Select(speaker => speaker.Id.Trim())
            .ToHashSet(StringComparer.Ordinal);
        if (merge.SourceSpeakerIds.Any(sourceId =>
                string.IsNullOrWhiteSpace(sourceId) || !currentSpeakerIds.Contains(sourceId.Trim())))
        {
            return new SpeakerClusterMergeTransactionResult(false, "Choose only current meeting speakers before merging.");
        }

        var mergeDecision = SpeakerClusterMergeResolver.Resolve(
            new SpeakerClusterMergeRecord(
                merge.OperationId,
                manifest.SessionId,
                merge.ArtifactRevision,
                merge.SourceSpeakerIds,
                merge.CanonicalSpeakerId,
                merge.EvidenceFingerprint,
                merge.ActorSource),
            SpeakerClusterMergeResolver.BuildCanonicalMap(existing));
        if (mergeDecision.Disposition == SpeakerClusterMergeDisposition.Redundant)
        {
            return new SpeakerClusterMergeTransactionResult(true);
        }

        if (mergeDecision.Disposition != SpeakerClusterMergeDisposition.Accepted)
        {
            return new SpeakerClusterMergeTransactionResult(false, mergeDecision.Explanation);
        }

        if (!string.Equals(GetSpeakerArtifactRevision(record), expectedRevision, StringComparison.Ordinal))
        {
            return new SpeakerClusterMergeTransactionResult(false, "Meeting speaker data changed. Reload before merging speakers.");
        }

        var previousAttributionRevision = GetSegmentAttributionRevision(record);
        var artifacts = new[]
            {
                record.ManifestPath,
                record.JsonPath,
                record.MarkdownPath,
            }
            .Select(path => path!)
            .Select(path => new SpeakerArtifactTransactionFile(
                path,
                path + ".speaker-merge-" + Guid.NewGuid().ToString("N") + ".tmp",
                path + ".speaker-merge-" + Guid.NewGuid().ToString("N") + ".bak"))
            .ToArray();
        var tempByPath = artifacts.ToDictionary(item => item.SourcePath, item => item.TempPath, StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var artifact in artifacts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Copy(artifact.SourcePath, artifact.TempPath, overwrite: false);
            }

            var temporaryRecord = record with
            {
                ManifestPath = GetTemporaryPath(record.ManifestPath, tempByPath),
                JsonPath = GetTemporaryPath(record.JsonPath, tempByPath),
                MarkdownPath = GetTemporaryPath(record.MarkdownPath, tempByPath),
            };
            await ApplySpeakerClusterMergeToTemporaryArtifactsAsync(
                temporaryRecord,
                existing.Append(merge).ToArray(),
                mergeDecision.CanonicalBySpeakerId,
                cancellationToken);
            await RebasePassageCorrectionsAfterSpeakerChangeAsync(record, temporaryRecord, previousAttributionRevision, cancellationToken);

            if (!string.Equals(GetSpeakerArtifactRevision(record), expectedRevision, StringComparison.Ordinal))
            {
                return new SpeakerClusterMergeTransactionResult(false, "Meeting speaker data changed. Reload before merging speakers.");
            }

            var committed = new List<SpeakerArtifactTransactionFile>(artifacts.Length);
            try
            {
                foreach (var artifact in artifacts)
                {
                    File.Replace(artifact.TempPath, artifact.SourcePath, artifact.BackupPath, ignoreMetadataErrors: true);
                    committed.Add(artifact);
                }
            }
            catch
            {
                foreach (var artifact in committed.AsEnumerable().Reverse())
                {
                    if (File.Exists(artifact.BackupPath))
                    {
                        File.Copy(artifact.BackupPath, artifact.SourcePath, overwrite: true);
                    }
                }

                throw;
            }

            return new SpeakerClusterMergeTransactionResult(true);
        }
        finally
        {
            foreach (var artifact in artifacts)
            {
                TryDeleteArtifactTransactionFile(artifact.TempPath);
                TryDeleteArtifactTransactionFile(artifact.BackupPath);
            }
        }
    }

    /// <summary>
    /// Reverses only the newest user-confirmed speaker merge as one revision-checked local
    /// transaction. It restores effective transcript labels from immutable source labels;
    /// raw diarization ids, text, timestamps, and voice-profile data remain unchanged.
    /// </summary>
    public async Task<SpeakerClusterMergeTransactionResult> ReverseSpeakerClusterMergeIfCurrentAsync(
        MeetingOutputRecord record,
        string expectedRevision,
        string operationId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var artifactLock = await MeetingArtifactMutationLock.AcquireIfExistingAsync(record.ManifestPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(expectedRevision) ||
            !string.Equals(GetSpeakerArtifactRevision(record), expectedRevision, StringComparison.Ordinal))
        {
            return new SpeakerClusterMergeTransactionResult(false, "Meeting speaker data changed. Reload before reversing a speaker merge.");
        }

        if (string.IsNullOrWhiteSpace(record.ManifestPath) || !File.Exists(record.ManifestPath) ||
            string.IsNullOrWhiteSpace(record.JsonPath) || !File.Exists(record.JsonPath) ||
            string.IsNullOrWhiteSpace(record.MarkdownPath) || !File.Exists(record.MarkdownPath))
        {
            return new SpeakerClusterMergeTransactionResult(false, "Published transcript artifacts are unavailable. Reload or reprocess this meeting before reversing a speaker merge.");
        }

        var manifestStore = new SessionManifestStore(_pathBuilder);
        var manifest = await manifestStore.LoadAsync(record.ManifestPath, cancellationToken);
        var existing = manifest.ProcessingMetadata?.SpeakerClusterMerges ?? Array.Empty<SpeakerClusterMergeMetadata>();
        var inverse = SpeakerClusterMergeInverseResolver.Resolve(
            new SpeakerClusterMergeInverseRequest(operationId, expectedRevision, existing));
        if (!inverse.CanReverse)
        {
            return new SpeakerClusterMergeTransactionResult(false, inverse.Explanation);
        }

        if (manifest.ProcessingMetadata?.Speakers is not { Count: > 0 })
        {
            return new SpeakerClusterMergeTransactionResult(false, "Meeting speaker data changed. Reload before reversing a speaker merge.");
        }

        var canonicalBySpeakerId = SpeakerClusterMergeResolver.BuildCanonicalMap(inverse.RemainingMerges);
        if (!string.Equals(GetSpeakerArtifactRevision(record), expectedRevision, StringComparison.Ordinal))
        {
            return new SpeakerClusterMergeTransactionResult(false, "Meeting speaker data changed. Reload before reversing a speaker merge.");
        }

        var previousAttributionRevision = GetSegmentAttributionRevision(record);
        var artifacts = new[] { record.ManifestPath, record.JsonPath, record.MarkdownPath }
            .Select(path => path!)
            .Select(path => new SpeakerArtifactTransactionFile(
                path,
                path + ".speaker-merge-undo-" + Guid.NewGuid().ToString("N") + ".tmp",
                path + ".speaker-merge-undo-" + Guid.NewGuid().ToString("N") + ".bak"))
            .ToArray();
        var tempByPath = artifacts.ToDictionary(item => item.SourcePath, item => item.TempPath, StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var artifact in artifacts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Copy(artifact.SourcePath, artifact.TempPath, overwrite: false);
            }

            var temporaryRecord = record with
            {
                ManifestPath = GetTemporaryPath(record.ManifestPath, tempByPath),
                JsonPath = GetTemporaryPath(record.JsonPath, tempByPath),
                MarkdownPath = GetTemporaryPath(record.MarkdownPath, tempByPath),
            };
            await ApplySpeakerClusterMergeToTemporaryArtifactsAsync(
                temporaryRecord,
                inverse.RemainingMerges,
                canonicalBySpeakerId,
                cancellationToken,
                regenerateMarkdownFromSource: true);
            await RebasePassageCorrectionsAfterSpeakerChangeAsync(record, temporaryRecord, previousAttributionRevision, cancellationToken);

            if (!string.Equals(GetSpeakerArtifactRevision(record), expectedRevision, StringComparison.Ordinal))
            {
                return new SpeakerClusterMergeTransactionResult(false, "Meeting speaker data changed. Reload before reversing a speaker merge.");
            }

            var committed = new List<SpeakerArtifactTransactionFile>(artifacts.Length);
            try
            {
                foreach (var artifact in artifacts)
                {
                    File.Replace(artifact.TempPath, artifact.SourcePath, artifact.BackupPath, ignoreMetadataErrors: true);
                    committed.Add(artifact);
                }
            }
            catch
            {
                foreach (var artifact in committed.AsEnumerable().Reverse())
                {
                    if (File.Exists(artifact.BackupPath))
                    {
                        File.Copy(artifact.BackupPath, artifact.SourcePath, overwrite: true);
                    }
                }

                throw;
            }

            return new SpeakerClusterMergeTransactionResult(true);
        }
        finally
        {
            foreach (var artifact in artifacts)
            {
                TryDeleteArtifactTransactionFile(artifact.TempPath);
                TryDeleteArtifactTransactionFile(artifact.BackupPath);
            }
        }
    }

    public async Task ClearSpeakerProfileSuggestionsAsync(
        MeetingOutputRecord record,
        IReadOnlyList<SpeakerNameRejectedMatch> rejectedMatches,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rejectedKeys = rejectedMatches
            .Where(match =>
                !string.IsNullOrWhiteSpace(match.ProfileId) &&
                !string.IsNullOrWhiteSpace(match.SpeakerId))
            .Select(match => $"{match.ProfileId.Trim()}\n{match.SpeakerId.Trim()}")
            .ToHashSet(StringComparer.Ordinal);
        if (rejectedKeys.Count == 0)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(record.ManifestPath) && File.Exists(record.ManifestPath))
        {
            var manifestStore = new SessionManifestStore(new ArtifactPathBuilder());
            var manifest = await manifestStore.LoadAsync(record.ManifestPath, cancellationToken);
            if (manifest.ProcessingMetadata?.Speakers is { Count: > 0 } speakers)
            {
                var updatedSpeakers = speakers
                    .Select(speaker => IsRejectedSpeaker(speaker, rejectedKeys)
                        ? speaker with
                        {
                            ProfileId = null,
                            NameSource = SpeakerNameSource.None,
                            Confidence = null,
                            SuggestedDisplayName = null,
                            DecisionReason = null,
                        }
                        : speaker)
                    .ToArray();

                await manifestStore.SaveAsync(
                    manifest with
                    {
                        ProcessingMetadata = manifest.ProcessingMetadata with
                        {
                            Speakers = updatedSpeakers,
                        },
                    },
                    record.ManifestPath,
                    cancellationToken);
            }
        }

        if (!string.IsNullOrWhiteSpace(record.JsonPath) && File.Exists(record.JsonPath))
        {
            await UpdateJsonAsync(
                record.JsonPath,
                node =>
                {
                    var speakers = GetSpeakersArray(node);
                    if (speakers is null)
                    {
                        return;
                    }

                    foreach (var speakerNode in speakers)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (speakerNode is not JsonObject speakerObject)
                        {
                            continue;
                        }

                        var speakerId = GetJsonString(speakerObject, "Id", "id");
                        var profileId = GetJsonString(speakerObject, "ProfileId", "profileId");
                        if (string.IsNullOrWhiteSpace(speakerId) ||
                            string.IsNullOrWhiteSpace(profileId) ||
                            !rejectedKeys.Contains($"{profileId.Trim()}\n{speakerId.Trim()}"))
                        {
                            continue;
                        }

                        speakerObject[speakerObject.ContainsKey("profileId") ? "profileId" : "ProfileId"] = null;
                        speakerObject[speakerObject.ContainsKey("nameSource") ? "nameSource" : "NameSource"] = SpeakerNameSource.None.ToString();
                        speakerObject[speakerObject.ContainsKey("confidence") ? "confidence" : "Confidence"] = null;
                        speakerObject[speakerObject.ContainsKey("suggestedDisplayName") ? "suggestedDisplayName" : "SuggestedDisplayName"] = null;
                        speakerObject[speakerObject.ContainsKey("decisionReason") ? "decisionReason" : "DecisionReason"] = null;
                    }
                },
                cancellationToken);
        }

        static bool IsRejectedSpeaker(SpeakerIdentity speaker, HashSet<string> rejectedKeys)
        {
            return !string.IsNullOrWhiteSpace(speaker.ProfileId) &&
                rejectedKeys.Contains($"{speaker.ProfileId.Trim()}\n{speaker.Id.Trim()}");
        }
    }

    public async Task<string> CreateSyntheticManifestForPublishedMeetingAsync(
        MeetingOutputRecord record,
        string workDir,
        CancellationToken cancellationToken = default,
        string? audioOutputDir = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(record.AudioPath) || !File.Exists(record.AudioPath))
        {
            throw new FileNotFoundException("A published audio file is required to synthesize a work manifest.", record.AudioPath);
        }

        if (string.IsNullOrWhiteSpace(workDir))
        {
            throw new ArgumentException("A work directory is required.", nameof(workDir));
        }

        // A stale catalog snapshot must not queue the app's own recovered portions as new meetings.
        var fragmentDirectory = Path.GetDirectoryName(Path.GetFullPath(record.AudioPath));
        var folderName = Path.GetFileName(fragmentDirectory);
        const string recoverySuffix = " recovered portions";
        if (!string.IsNullOrWhiteSpace(audioOutputDir) && folderName?.EndsWith(recoverySuffix, StringComparison.OrdinalIgnoreCase) == true &&
            string.Equals(Path.GetFullPath(fragmentDirectory!), Path.GetFullPath(Path.Combine(audioOutputDir, folderName)), StringComparison.OrdinalIgnoreCase))
        {
            var ownerStem = folderName[..^recoverySuffix.Length];
            var manifests = LoadManifestInfoByStem(workDir, cancellationToken);
            if (manifests.TryGetValue(ownerStem, out var owner) && owner.RecoveryParts.Any(part =>
                    string.Equals(part.FileName, Path.GetFileName(record.AudioPath), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Recovered audio portions belong to their original meeting.");
        }

        if (!string.IsNullOrWhiteSpace(record.ManifestPath) && File.Exists(record.ManifestPath))
        {
            return record.ManifestPath;
        }

        var now = DateTimeOffset.UtcNow;
        var manifestStore = new SessionManifestStore(_pathBuilder);
        var sessionId = $"imported-{now:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
        var sessionRoot = _pathBuilder.BuildSessionRoot(workDir, sessionId);

        Directory.CreateDirectory(sessionRoot);
        Directory.CreateDirectory(Path.Combine(sessionRoot, "raw"));
        Directory.CreateDirectory(Path.Combine(sessionRoot, "processing"));
        Directory.CreateDirectory(Path.Combine(sessionRoot, "logs"));

        var manifest = new MeetingSessionManifest
        {
            SessionId = sessionId,
            Platform = record.Platform,
            DetectedTitle = string.IsNullOrWhiteSpace(record.Title) ? record.Stem : record.Title,
            StartedAtUtc = record.StartedAtUtc == DateTimeOffset.MinValue ? now : record.StartedAtUtc,
            State = SessionState.Queued,
            DetectionEvidence = Array.Empty<DetectionSignal>(),
            RawChunkPaths = Array.Empty<string>(),
            MicrophoneChunkPaths = Array.Empty<string>(),
            MergedAudioPath = record.AudioPath,
            ProjectName = record.ProjectName,
            KeyAttendees = NormalizeKeyAttendees(record.KeyAttendees ?? Array.Empty<string>()),
            DetectedAudioSource = NormalizeDetectedAudioSource(record.DetectedAudioSource),
            Attendees = record.Attendees,
            CaptureTimeline = record.CaptureTimeline ?? Array.Empty<CaptureTimelineEntry>(),
            LoopbackCaptureSegments = record.LoopbackCaptureSegments ?? Array.Empty<LoopbackCaptureSegment>(),
            ProcessingMetadata = new MeetingProcessingMetadata(
                record.TranscriptionModelFileName,
                record.HasSpeakerLabels),
            TranscriptionStatus = new ProcessingStageStatus("transcription", StageExecutionState.Queued, now, "Queued from an existing published audio file."),
            DiarizationStatus = new ProcessingStageStatus("diarization", StageExecutionState.NotStarted, now, null),
            PublishStatus = new ProcessingStageStatus("publish", StageExecutionState.NotStarted, now, null),
        };

        var manifestPath = Path.Combine(sessionRoot, "manifest.json");
        await manifestStore.SaveAsync(manifest, manifestPath, cancellationToken);
        return manifestPath;
    }

    internal async Task<bool> TrySeedTranscriptionSnapshotForPublishedMeetingAsync(
        MeetingOutputRecord record,
        string manifestPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
        {
            return false;
        }

        if (!MeetingTranscriptDocumentReader.TryReadStructuredSegments(
                record.JsonPath,
                record.MarkdownPath,
                out var publishedSegments) ||
            publishedSegments.Count == 0)
        {
            return false;
        }

        var sessionRoot = Path.GetDirectoryName(manifestPath);
        if (string.IsNullOrWhiteSpace(sessionRoot))
        {
            return false;
        }

        var unlabelledSegments = publishedSegments
            .Select(static segment => new TranscriptSegment(
                segment.Start,
                segment.End,
                null,
                null,
                segment.Text))
            .ToArray();
        if (unlabelledSegments.Length == 0)
        {
            return false;
        }

        var processingRoot = Path.Combine(sessionRoot, "processing");
        var snapshotPath = SessionProcessor.GetPersistedTranscriptionSnapshotPath(processingRoot);
        await SessionProcessor.SavePersistedTranscriptionSnapshotAsync(
            snapshotPath,
            new TranscriptionResult(
                unlabelledSegments,
                "auto",
                "Loaded existing published transcript for speaker-label repair."),
            cancellationToken);
        return true;
    }

    public async Task<MergedMeetingResult> MergeMeetingsAsync(
        IReadOnlyList<MeetingOutputRecord> records,
        string mergedTitle,
        string workDir,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var record in records) MeetingCleanupExecutionService.EnsureSingleAudioArtifact(record);

        if (string.IsNullOrWhiteSpace(mergedTitle))
        {
            throw new ArgumentException("A merged meeting title is required.", nameof(mergedTitle));
        }

        if (string.IsNullOrWhiteSpace(workDir))
        {
            throw new ArgumentException("A work directory is required.", nameof(workDir));
        }

        var orderedRecords = records
            .Where(record => !string.IsNullOrWhiteSpace(record.Stem))
            .GroupBy(record => record.Stem, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(record => record.StartedAtUtc == DateTimeOffset.MinValue ? DateTimeOffset.MaxValue : record.StartedAtUtc)
            .ThenBy(record => record.Stem, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (orderedRecords.Length < 2)
        {
            throw new InvalidOperationException("Select at least two published meetings to merge them.");
        }

        var audioPaths = orderedRecords
            .Select(record => !string.IsNullOrWhiteSpace(record.AudioPath) && File.Exists(record.AudioPath)
                ? record.AudioPath
                : throw new FileNotFoundException($"Meeting '{record.Title}' is missing a published audio file.", record.AudioPath))
            .ToArray();

        var mergedPlatform = ResolveMergedPlatform(orderedRecords);
        var manifestStore = new SessionManifestStore(_pathBuilder);
        var mergedManifest = await manifestStore.CreateAsync(
            workDir,
            mergedPlatform,
            mergedTitle.Trim(),
            Array.Empty<DetectionSignal>(),
            cancellationToken);

        var startedAtUtc = orderedRecords
            .Select(record => record.StartedAtUtc)
            .Where(value => value != DateTimeOffset.MinValue)
            .DefaultIfEmpty(mergedManifest.StartedAtUtc)
            .Min();
        var projectName = GetMergedProjectName(orderedRecords);
        var keyAttendees = NormalizeKeyAttendees(orderedRecords.SelectMany(record => record.KeyAttendees ?? Array.Empty<string>()).ToArray());
        var sessionRoot = _pathBuilder.BuildSessionRoot(workDir, mergedManifest.SessionId);
        var manifestPath = Path.Combine(sessionRoot, "manifest.json");
        var mergedAudioPath = Path.Combine(sessionRoot, "processing", "merged.wav");

        await new WaveChunkMerger().MergePublishedAudioFilesAsync(audioPaths, mergedAudioPath, cancellationToken);

        mergedManifest = mergedManifest with
        {
            StartedAtUtc = startedAtUtc,
            MergedAudioPath = mergedAudioPath,
            ProjectName = projectName,
            KeyAttendees = keyAttendees,
            State = SessionState.Queued,
            EndedAtUtc = null,
            RawChunkPaths = Array.Empty<string>(),
            MicrophoneChunkPaths = Array.Empty<string>(),
        };
        await manifestStore.SaveAsync(mergedManifest, manifestPath, cancellationToken);

        return new MergedMeetingResult(
            manifestPath,
            _pathBuilder.BuildFileStem(mergedPlatform, startedAtUtc, mergedManifest.DetectedTitle),
            mergedManifest.DetectedTitle);
    }

    public async Task<SplitMeetingResult> SplitMeetingAsync(
        MeetingOutputRecord record,
        TimeSpan splitPoint,
        string workDir,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MeetingCleanupExecutionService.EnsureSingleAudioArtifact(record);

        if (string.IsNullOrWhiteSpace(workDir))
        {
            throw new ArgumentException("A work directory is required.", nameof(workDir));
        }

        if (string.IsNullOrWhiteSpace(record.AudioPath) || !File.Exists(record.AudioPath))
        {
            throw new FileNotFoundException("A published audio file is required to split a meeting.", record.AudioPath);
        }

        using var durationReader = new AudioFileReader(record.AudioPath);
        if (splitPoint <= TimeSpan.Zero || splitPoint >= durationReader.TotalTime)
        {
            throw new InvalidOperationException("The split point must fall inside the published meeting duration.");
        }

        var baseTitle = string.IsNullOrWhiteSpace(record.Title) ? record.Stem : record.Title.Trim();
        var firstTitle = $"{baseTitle} part 1";
        var secondTitle = $"{baseTitle} part 2";
        var startedAtUtc = record.StartedAtUtc == DateTimeOffset.MinValue
            ? DateTimeOffset.UtcNow
            : record.StartedAtUtc;
        var secondStartedAtUtc = startedAtUtc + splitPoint;
        var platform = record.Platform;
        var manifestStore = new SessionManifestStore(_pathBuilder);

        var firstManifest = await manifestStore.CreateAsync(
            workDir,
            platform,
            firstTitle,
            Array.Empty<DetectionSignal>(),
            cancellationToken);
        var secondManifest = await manifestStore.CreateAsync(
            workDir,
            platform,
            secondTitle,
            Array.Empty<DetectionSignal>(),
            cancellationToken);

        var firstSessionRoot = _pathBuilder.BuildSessionRoot(workDir, firstManifest.SessionId);
        var secondSessionRoot = _pathBuilder.BuildSessionRoot(workDir, secondManifest.SessionId);
        var firstManifestPath = Path.Combine(firstSessionRoot, "manifest.json");
        var secondManifestPath = Path.Combine(secondSessionRoot, "manifest.json");
        var firstAudioPath = Path.Combine(firstSessionRoot, "processing", "merged.wav");
        var secondAudioPath = Path.Combine(secondSessionRoot, "processing", "merged.wav");

        await new WaveChunkMerger().SplitPublishedAudioFileAsync(
            record.AudioPath,
            splitPoint,
            firstAudioPath,
            secondAudioPath,
            cancellationToken);

        firstManifest = firstManifest with
        {
            DetectedTitle = firstTitle,
            StartedAtUtc = startedAtUtc,
            MergedAudioPath = firstAudioPath,
            ProjectName = record.ProjectName,
            KeyAttendees = NormalizeKeyAttendees(record.KeyAttendees ?? Array.Empty<string>()),
            State = SessionState.Queued,
            EndedAtUtc = null,
            RawChunkPaths = Array.Empty<string>(),
            MicrophoneChunkPaths = Array.Empty<string>(),
        };
        secondManifest = secondManifest with
        {
            DetectedTitle = secondTitle,
            StartedAtUtc = secondStartedAtUtc,
            MergedAudioPath = secondAudioPath,
            ProjectName = record.ProjectName,
            KeyAttendees = NormalizeKeyAttendees(record.KeyAttendees ?? Array.Empty<string>()),
            State = SessionState.Queued,
            EndedAtUtc = null,
            RawChunkPaths = Array.Empty<string>(),
            MicrophoneChunkPaths = Array.Empty<string>(),
        };

        await manifestStore.SaveAsync(firstManifest, firstManifestPath, cancellationToken);
        await manifestStore.SaveAsync(secondManifest, secondManifestPath, cancellationToken);

        return new SplitMeetingResult(
            firstManifestPath,
            _pathBuilder.BuildFileStem(platform, firstManifest.StartedAtUtc, firstManifest.DetectedTitle),
            firstManifest.DetectedTitle,
            secondManifestPath,
            _pathBuilder.BuildFileStem(platform, secondManifest.StartedAtUtc, secondManifest.DetectedTitle),
            secondManifest.DetectedTitle,
            splitPoint);
    }

    private static HashSet<string> GetOwnedRecoveryPortions(string audioRoot, string transcriptRoot,
        IReadOnlyDictionary<string, ManifestInfo> manifests, CancellationToken cancellationToken,
        out HashSet<string> recoveryDirectoryStems)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        recoveryDirectoryStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (stem, manifest) in manifests)
        {
            if (Path.GetFileName(stem) != stem) continue;
            if (manifest.IsSegmentedCapture)
                result.Add(Path.GetFullPath(Path.Combine(audioRoot, stem + " recovered portions", "Play recording.m3u")));
            foreach (var part in manifest.RecoveryParts)
            {
                if (string.IsNullOrWhiteSpace(part.FileName) || Path.GetFileName(part.FileName) != part.FileName) continue;
                result.Add(Path.GetFullPath(Path.Combine(audioRoot, stem + " recovered portions", part.FileName)));
            }
        }
        // A published sidecar can retain ownership when its work manifest is gone.
        if (!Directory.Exists(audioRoot)) return result;
        foreach (var directory in Directory.EnumerateDirectories(audioRoot, "* recovered portions", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(directory);
            const string suffix = " recovered portions";
            if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            var stem = name[..^suffix.Length];
            recoveryDirectoryStems.Add(stem);
            var sidecar = Path.Combine(ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcriptRoot), stem + ".json");
            try
            {
                if (!CloudFileStorageOptimizer.IsLocalContentReadable(sidecar) ||
                    new FileInfo(sidecar).Length > 64L * 1024 * 1024) continue;
                using var document = JsonDocument.Parse(File.ReadAllText(sidecar));
                if (!TryGetUniqueProperty(document.RootElement, "partialAudioRecovery", out var partial) || partial.ValueKind != JsonValueKind.Object ||
                    !TryGetUniqueProperty(partial, "Parts", out var parts) || parts.ValueKind != JsonValueKind.Array) continue;
                if (TryGetUniqueProperty(partial, "IsSegmentedCapture", out var segmented) &&
                    segmented.ValueKind == JsonValueKind.True)
                    result.Add(Path.GetFullPath(Path.Combine(directory, "Play recording.m3u")));
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object ||
                        !TryGetUniqueProperty(part, "FileName", out var file) || file.ValueKind != JsonValueKind.String) continue;
                    var filename = file.GetString();
                    if (!string.IsNullOrWhiteSpace(filename) && Path.GetFileName(filename) == filename)
                        result.Add(Path.GetFullPath(Path.Combine(directory, filename)));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            { /* Missing or untrusted metadata cannot hide other recordings. */ }
        }
        return result;
    }

    private static bool TryGetUniqueProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;
        var found = false;
        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (found) { value = default; return false; }
            value = property.Value;
            found = true;
        }
        return found;
    }

    private static HashSet<string> FindAccidentalFragmentOutputs(string audioRoot, string? workRoot,
        IReadOnlyDictionary<string, ManifestInfo> manifests, IReadOnlySet<string> portions, CancellationToken cancellationToken)
    {
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (portions.Count == 0 || string.IsNullOrWhiteSpace(workRoot)) return ignored;
        var ledgerPath = Path.Combine(AppDataPaths.GetManagedAppRootForCurrentContext(), "cache", "meeting-cleanup-work-ledger-v1.json");
        try
        {
            if (!File.Exists(ledgerPath) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(ledgerPath)) return ignored;
            using var document = JsonDocument.Parse(File.ReadAllText(ledgerPath));
            if (!document.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array) return ignored;
            var ledger = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in entries.EnumerateArray())
            {
                if (!entry.TryGetProperty("fingerprint", out var fingerprint) || fingerprint.ValueKind != JsonValueKind.String ||
                    !entry.TryGetProperty("manifestPath", out var manifest) || manifest.ValueKind != JsonValueKind.String ||
                    !entry.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.Number ||
                    !action.TryGetInt32(out var actionValue) || actionValue != (int)MeetingCleanupAction.RegenerateTranscript ||
                    !entry.TryGetProperty("recoveryVerified", out var verified) || verified.ValueKind != JsonValueKind.True) continue;
                var key = fingerprint.GetString();
                var path = manifest.GetString();
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(path) &&
                    MeetingRecoverySourceInspector.InputsWithinRoots([path], [workRoot])) ledger[key] = Path.GetFullPath(path);
            }
            if (ledger.Count == 0) return ignored;
            var snapshots = new AutomaticMeetingRecoveryService().FindAsync(
                MeetingCleanupExecutionService.GetArchiveRoot(audioRoot), cancellationToken).GetAwaiter().GetResult();
            var byPath = manifests.ToLookup(item => Path.GetFullPath(item.Value.ManifestPath), StringComparer.OrdinalIgnoreCase);
            foreach (var snapshot in snapshots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (snapshot.Receipt.Action != nameof(MeetingCleanupAction.RegenerateTranscript) ||
                    !ledger.TryGetValue(snapshot.Receipt.Fingerprint, out var manifestPath)) continue;
                var names = snapshot.Receipt.Artifacts.Where(artifact => portions.Contains(artifact.OriginalPath))
                    .Select(artifact => Path.GetFileNameWithoutExtension(artifact.OriginalPath))
                    .Where(name => snapshot.Receipt.MeetingStems.Contains(name, StringComparer.OrdinalIgnoreCase))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (names.Count == 0) continue;
                foreach (var pair in byPath[manifestPath])
                {
                    var session = Path.GetFileName(Path.GetDirectoryName(pair.Value.ManifestPath));
                    if (!pair.Value.IsImportedSource && session?.StartsWith("imported-", StringComparison.OrdinalIgnoreCase) == true &&
                        names.Contains(pair.Value.Title)) ignored.Add(pair.Key);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        { /* Uncertain provenance remains visible; no files are changed. */ }
        return ignored;
    }

    private static void AddArtifacts(IDictionary<string, MeetingOutputMutableRecord> pathsByStem, string directory, string transcriptRoot, CancellationToken cancellationToken,
        IReadOnlySet<string> recoveredPortions)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (recoveredPortions.Contains(Path.GetFullPath(path))) continue;
            if (UnverifiedImportSnapshotBackup.IsBackupArtifact(path, transcriptRoot)) continue;
            var stem = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrWhiteSpace(stem))
            {
                continue;
            }

            if (!pathsByStem.TryGetValue(stem, out var record))
            {
                record = new MeetingOutputMutableRecord(stem);
                pathsByStem.Add(stem, record);
            }

            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".wav":
                case ".mp3":
                case ".m4a":
                    record.AudioPath = path;
                    break;
                case ".md":
                    record.MarkdownPath = path;
                    break;
                case ".json":
                    record.JsonPath = path;
                    break;
                case ".ready":
                    record.ReadyMarkerPath = path;
                    break;
            }
        }
    }

    private static MeetingOutputRecord BuildRecord(MeetingOutputMutableRecord record, ManifestInfo? manifestInfo,
        string audioOutputDir, string transcriptOutputDir, string? workDir, bool recoveryDirectoryPresent)
    {
        var jsonMetadata = TryReadJsonMetadata(record.JsonPath, recoveryDirectoryPresent);
        var manifestState = ResolveManifestState(record, manifestInfo);
        var recoverySource = ResolveRecoverySource(record, manifestInfo);
        var recoveryInputsWithinRoots = recoverySource is MeetingRecommendationAvailability.Available or MeetingRecommendationAvailability.Partial
            ? RecoveryInputsWithinRoots(record, manifestInfo, audioOutputDir, transcriptOutputDir, workDir) : (bool?)null;
        var hasSpeakerLabels = manifestInfo?.ProcessingMetadata?.HasSpeakerLabels ?? jsonMetadata?.HasSpeakerLabels ?? false;
        var hasSuspiciousSpeakerLabels = hasSpeakerLabels && (jsonMetadata?.HasSuspiciousSpeakerLabels ?? false);

        if (TryParseStem(record.Stem, out var stemInfo))
        {
            var storedTitle = manifestInfo?.Title ?? jsonMetadata?.Title ?? TryReadMarkdownTitle(record.MarkdownPath);
            var projectName = manifestInfo?.ProjectName ?? jsonMetadata?.ProjectName ?? TryReadMarkdownProject(record.MarkdownPath);
            var keyAttendees = manifestInfo?.KeyAttendees ?? jsonMetadata?.KeyAttendees ?? TryReadMarkdownKeyAttendees(record.MarkdownPath);
            return new MeetingOutputRecord(
                record.Stem,
                string.IsNullOrWhiteSpace(storedTitle) ? HumanizeSlug(stemInfo.TitleSlug) : storedTitle,
                stemInfo.StartedAtUtc,
                stemInfo.Platform,
                ResolveDuration(stemInfo.StartedAtUtc, record.AudioPath, record.MarkdownPath, manifestInfo),
                record.AudioPath,
                record.MarkdownPath,
                record.JsonPath,
                record.ReadyMarkerPath,
                manifestInfo?.ManifestPath,
                manifestState,
                manifestInfo?.Attendees ?? jsonMetadata?.Attendees ?? Array.Empty<MeetingAttendee>(),
                hasSpeakerLabels,
                manifestInfo?.ProcessingMetadata?.TranscriptionModelFileName ?? jsonMetadata?.TranscriptionModelFileName,
                projectName,
                manifestInfo?.DetectedAudioSource ?? jsonMetadata?.DetectedAudioSource,
                keyAttendees,
                manifestInfo?.CaptureTimeline,
                manifestInfo?.LoopbackCaptureSegments,
                hasSuspiciousSpeakerLabels,
                manifestInfo?.Origin,
                recoverySource,
                manifestInfo?.TranscriptionStage,
                jsonMetadata?.TranscriptWithoutAudio == true ? MeetingRecommendationAvailability.Available : ResolvePublishedTranscript(record, manifestInfo),
                recoveryInputsWithinRoots,
                manifestInfo?.IsPartialRecovery == true || jsonMetadata?.IsPartialRecovery == true,
                manifestInfo?.HasUsablePriorTranscript == true,
                jsonMetadata?.TranscriptWithoutAudio == true,
                jsonMetadata?.TranscriptRecoveryNote,
                manifestInfo?.IsSegmentedCapture == true || jsonMetadata?.IsSegmentedCapture == true);
        }

        var fallbackTimestamp = record.AudioPath is not null
            ? File.GetCreationTimeUtc(record.AudioPath)
            : DateTimeOffset.MinValue;
        return new MeetingOutputRecord(
            record.Stem,
            record.Stem,
            fallbackTimestamp,
            MeetingPlatform.Unknown,
            ResolveDuration(fallbackTimestamp, record.AudioPath, record.MarkdownPath, manifestInfo),
            record.AudioPath,
            record.MarkdownPath,
            record.JsonPath,
            record.ReadyMarkerPath,
            manifestInfo?.ManifestPath,
            manifestState,
            manifestInfo?.Attendees ?? jsonMetadata?.Attendees ?? Array.Empty<MeetingAttendee>(),
            hasSpeakerLabels,
            manifestInfo?.ProcessingMetadata?.TranscriptionModelFileName ?? jsonMetadata?.TranscriptionModelFileName,
            manifestInfo?.ProjectName ?? jsonMetadata?.ProjectName ?? TryReadMarkdownProject(record.MarkdownPath),
            manifestInfo?.DetectedAudioSource ?? jsonMetadata?.DetectedAudioSource,
            manifestInfo?.KeyAttendees ?? jsonMetadata?.KeyAttendees ?? TryReadMarkdownKeyAttendees(record.MarkdownPath),
            manifestInfo?.CaptureTimeline,
            manifestInfo?.LoopbackCaptureSegments,
            hasSuspiciousSpeakerLabels,
            manifestInfo?.Origin,
            recoverySource,
            manifestInfo?.TranscriptionStage,
            jsonMetadata?.TranscriptWithoutAudio == true ? MeetingRecommendationAvailability.Available : ResolvePublishedTranscript(record, manifestInfo),
            recoveryInputsWithinRoots,
            manifestInfo?.IsPartialRecovery == true || jsonMetadata?.IsPartialRecovery == true,
            manifestInfo?.HasUsablePriorTranscript == true,
            jsonMetadata?.TranscriptWithoutAudio == true,
            jsonMetadata?.TranscriptRecoveryNote,
            manifestInfo?.IsSegmentedCapture == true || jsonMetadata?.IsSegmentedCapture == true);
    }

    private static bool RecoveryInputsWithinRoots(MeetingOutputMutableRecord record, ManifestInfo? manifestInfo,
        string audioOutputDir, string transcriptOutputDir, string? workDir)
    {
        var paths = (manifestInfo?.ProcessorSourcePaths ?? [record.AudioPath]).Concat([record.AudioPath, manifestInfo?.ManifestPath]);
        return MeetingRecoverySourceInspector.InputsWithinRoots(paths, [audioOutputDir, transcriptOutputDir, workDir, CloudRecoveryCopyCache.GetDefaultRoot()]);
    }

    private static MeetingRecommendationAvailability ResolvePublishedTranscript(MeetingOutputMutableRecord record, ManifestInfo? manifestInfo) =>
        manifestInfo?.State == SessionState.Failed
            ? MeetingPublishedTranscriptInspector.Inspect(record.MarkdownPath, record.JsonPath, record.ReadyMarkerPath)
            : MeetingRecommendationAvailability.Unknown;

    private static MeetingRecommendationAvailability ResolveRecoverySource(MeetingOutputMutableRecord record, ManifestInfo? manifestInfo)
    {
        if (manifestInfo is not null)
        {
            if (manifestInfo.State == SessionState.Failed) return manifestInfo.RecoverySource;
            if (string.IsNullOrWhiteSpace(record.MarkdownPath) && string.IsNullOrWhiteSpace(record.JsonPath))
                return manifestInfo.IsImportedSource ? MeetingRecommendationAvailability.Unknown :
                    MeetingRecoverySourceInspector.InspectPaths(manifestInfo.ProcessorSourcePaths);
            return MeetingRecommendationAvailability.Unknown;
        }
        return string.IsNullOrWhiteSpace(record.MarkdownPath) && string.IsNullOrWhiteSpace(record.JsonPath)
            ? MeetingRecoverySourceInspector.Inspect(record.AudioPath, null)
            : MeetingRecommendationAvailability.Unknown;
    }

    private static SessionState? ResolveManifestState(MeetingOutputMutableRecord record, ManifestInfo? manifestInfo)
    {
        if (manifestInfo is null)
        {
            return null;
        }

        if (HasPublishedArtifacts(record) &&
            manifestInfo.IsImportedSource &&
            manifestInfo.State is SessionState.Queued or SessionState.Processing or SessionState.Finalizing or SessionState.Failed)
        {
            return null;
        }

        return manifestInfo.State;
    }

    private static void AddManifestOnlyRecords(
        IDictionary<string, MeetingOutputMutableRecord> pathsByStem,
        IDictionary<string, ManifestInfo> manifestInfoByStem,
        CancellationToken cancellationToken)
    {
        foreach (var pair in manifestInfoByStem)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pathsByStem.ContainsKey(pair.Key) ||
                !ShouldIncludeManifestOnlyRecord(pair.Value))
            {
                continue;
            }

            pathsByStem.Add(pair.Key, new MeetingOutputMutableRecord(pair.Key));
        }
    }

    private Dictionary<string, ManifestInfo> LoadManifestInfoByStem(string? workDir, CancellationToken cancellationToken)
    {
        var infoByStem = new Dictionary<string, ManifestInfo>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
        {
            return infoByStem;
        }

        var manifestStore = new SessionManifestStore(_pathBuilder);
        foreach (var manifestPath in Directory.EnumerateFiles(workDir, "manifest.json", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var manifest = manifestStore.LoadAsync(manifestPath, cancellationToken).GetAwaiter().GetResult();
                var title = string.IsNullOrWhiteSpace(manifest.DetectedTitle) ? manifest.SessionId : manifest.DetectedTitle;
                var stem = ResolveManifestStem(manifest, title);
                var candidate = new ManifestInfo(
                    title,
                    manifestPath,
                    manifest.State,
                    manifest.StartedAtUtc,
                    manifest.EndedAtUtc,
                    manifest.ProjectName,
                    NormalizeKeyAttendees(manifest.KeyAttendees),
                    NormalizeAttendees(manifest.Attendees),
                    manifest.ProcessingMetadata,
                    NormalizeDetectedAudioSource(manifest.DetectedAudioSource),
                    manifest.CaptureTimeline,
                    manifest.LoopbackCaptureSegments,
                    manifest.ImportedSourceAudio is not null,
                    MeetingOriginResolver.Resolve(manifest),
                    manifest.TranscriptionStatus.State,
                    manifest.State == SessionState.Failed
                        ? MeetingRecoverySourceInspector.Inspect(null, manifest, Path.GetDirectoryName(manifestPath))
                        : MeetingRecommendationAvailability.Unknown,
                    MeetingRecoverySourceInspector.GetProcessorSourcePaths(null, manifest),
                    manifest.PartialAudioRecovery is not null,
                    HasUsablePriorTranscript(manifest, manifestPath, stem, cancellationToken),
                    manifest.PartialAudioRecovery?.Parts ?? [],
                    manifest.PartialAudioRecovery?.IsSegmentedCapture == true);
                if (!infoByStem.TryGetValue(stem, out var existing) || ShouldReplaceManifestInfo(existing, candidate))
                {
                    infoByStem[stem] = candidate;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Ignore malformed or partially-written manifests when listing published outputs.
            }
        }

        return infoByStem;
    }

    private static bool HasUsablePriorTranscript(MeetingSessionManifest manifest, string manifestPath, string stem, CancellationToken cancellationToken)
    {
        if (manifest.State != SessionState.Failed || manifest.TranscriptionStatus.State != StageExecutionState.Succeeded ||
            manifest.ImportedSourceAudio is not null || string.IsNullOrWhiteSpace(manifest.MergedAudioPath)) return false;
        var root = Path.GetDirectoryName(manifestPath);
        if (root is null) return false;
        var audio = new CloudRecoveryCopyCache().ResolveInputs(manifest).MergedAudioPath;
        if (audio is null || !MeetingRecoverySourceInspector.InputsWithinRoots([audio], [root, CloudRecoveryCopyCache.GetDefaultRoot()]) ||
            MeetingRecoverySourceInspector.InspectPaths([audio]) != MeetingRecommendationAvailability.Available) return false;
        var staged = PriorStagedTranscript.FindAsync(root, stem, manifest.SessionId, audio, cancellationToken).GetAwaiter().GetResult();
        if (staged is not null) return true;
        var snapshot = Path.Combine(root, "processing", "transcription.snapshot.json");
        return SessionProcessor.TryLoadRecoverySnapshotAsync(snapshot, manifest.SessionId, audio, cancellationToken, root)
            .GetAwaiter().GetResult() is not null;
    }

    private string ResolveManifestStem(MeetingSessionManifest manifest, string title)
    {
        if (manifest.ImportedSourceAudio is { OutputStem: { Length: > 0 } outputStem })
        {
            return outputStem;
        }

        if (manifest.ImportedSourceAudio is { OriginalPath: { Length: > 0 } originalPath })
        {
            var sourceStem = Path.GetFileNameWithoutExtension(originalPath);
            if (!string.IsNullOrWhiteSpace(sourceStem))
            {
                return sourceStem;
            }
        }

        return _pathBuilder.BuildFileStem(manifest.Platform, manifest.StartedAtUtc, title);
    }

    private static bool ShouldReplaceManifestInfo(ManifestInfo existing, ManifestInfo candidate)
    {
        var existingPriority = GetManifestSelectionPriority(existing);
        var candidatePriority = GetManifestSelectionPriority(candidate);
        if (candidatePriority != existingPriority)
        {
            return candidatePriority < existingPriority;
        }

        if (candidate.State != existing.State)
        {
            if (candidate.State == SessionState.Published)
            {
                return true;
            }

            if (existing.State == SessionState.Published)
            {
                return false;
            }
        }

        return string.Compare(candidate.ManifestPath, existing.ManifestPath, StringComparison.OrdinalIgnoreCase) < 0;
    }

    private static int GetManifestSelectionPriority(ManifestInfo manifestInfo)
    {
        if (!manifestInfo.IsImportedSource && manifestInfo.State == SessionState.Published)
        {
            return 0;
        }

        if (!manifestInfo.IsImportedSource)
        {
            return 1;
        }

        if (manifestInfo.State == SessionState.Published)
        {
            return 2;
        }

        return 3;
    }

    private static bool HasPublishedArtifacts(MeetingOutputMutableRecord record)
    {
        var hasAudio = !string.IsNullOrWhiteSpace(record.AudioPath);
        var hasTranscript = !string.IsNullOrWhiteSpace(record.MarkdownPath) || !string.IsNullOrWhiteSpace(record.JsonPath);
        return !string.IsNullOrWhiteSpace(record.ReadyMarkerPath) || (hasAudio && hasTranscript);
    }

    private static bool ShouldIncludeManifestOnlyRecord(ManifestInfo manifestInfo)
    {
        return manifestInfo.State is SessionState.Finalizing or SessionState.Queued or SessionState.Processing or SessionState.Failed;
    }

    private static bool TryParseStem(string stem, out StemInfo stemInfo)
    {
        var match = StemPattern.Match(stem);
        if (!match.Success)
        {
            stemInfo = default;
            return false;
        }

        var timestampText = $"{match.Groups["date"].Value}_{match.Groups["time"].Value}";
        if (!DateTimeOffset.TryParseExact(
            timestampText,
            "yyyy-MM-dd_HHmmss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var startedAtUtc))
        {
            stemInfo = default;
            return false;
        }

        var platform = match.Groups["platform"].Value switch
        {
            "teams" => MeetingPlatform.Teams,
            "gmeet" => MeetingPlatform.GoogleMeet,
            "zoom" => MeetingPlatform.Zoom,
            "manual" => MeetingPlatform.Manual,
            _ => MeetingPlatform.Unknown,
        };

        stemInfo = new StemInfo(startedAtUtc, platform, match.Groups["slug"].Value);
        return true;
    }

    private static string HumanizeSlug(string slug)
    {
        var words = slug
            .Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..])
            .ToArray();
        return words.Length == 0 ? "Session" : string.Join(' ', words);
    }

    private static JsonTranscriptMetadata? TryReadJsonMetadata(string? jsonPath, bool recoveryDirectoryPresent)
    {
        if (string.IsNullOrWhiteSpace(jsonPath) || !File.Exists(jsonPath) ||
            (recoveryDirectoryPresent ? !CloudFileStorageOptimizer.IsLocalContentReadable(jsonPath) :
                CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(jsonPath)))
        {
            return null;
        }

        try
        {
            if (recoveryDirectoryPresent && new FileInfo(jsonPath).Length > 64L * 1024 * 1024) return null;
            var node = JsonNode.Parse(File.ReadAllText(jsonPath)) as JsonObject;
            if (node is null)
            {
                return null;
            }

            var hasSpeakerLabels = TryGetJsonBoolean(node, "HasSpeakerLabels", "hasSpeakerLabels")
                ?? TryInferHasSpeakerLabels(node);
            var hasSuspiciousSpeakerLabels = hasSpeakerLabels && HasSuspiciousSpeakerLabelDistribution(node);
            var recoveryFields = node.Where(property => string.Equals(property.Key, "partialAudioRecovery", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            var recovery = recoveryFields.Length == 1 ? recoveryFields[0].Value as JsonObject : null;
            var segmentedFields = recovery?.Where(property => string.Equals(property.Key, "IsSegmentedCapture", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            var isSegmented = segmentedFields is { Length: 1 } && segmentedFields[0].Value is JsonValue segmentedValue &&
                segmentedValue.TryGetValue<bool>(out var segmented) && segmented;

            return new JsonTranscriptMetadata(
                GetJsonString(node, "Title", "title"),
                NormalizeAttendees(TryReadJsonAttendees(node)),
                GetJsonString(node, "TranscriptionModelFileName", "transcriptionModelFileName"),
                NormalizeOptionalMetadataValue(GetJsonString(node, "ProjectName", "projectName")),
                NormalizeKeyAttendees(TryReadJsonKeyAttendees(node)),
                hasSpeakerLabels,
                hasSuspiciousSpeakerLabels,
                TryReadDetectedAudioSource(node),
                recovery is not null,
                isSegmented,
                TryGetJsonBoolean(node, "transcriptWithoutAudio") == true,
                GetJsonString(node, "transcriptRecoveryNote"));
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<string> TryReadJsonKeyAttendees(JsonObject node)
    {
        var keyAttendeesNode = node["KeyAttendees"] as JsonArray ?? node["keyAttendees"] as JsonArray;
        if (keyAttendeesNode is null)
        {
            return Array.Empty<string>();
        }

        var keyAttendees = new List<string>();
        foreach (var attendeeNode in keyAttendeesNode)
        {
            if (attendeeNode is JsonValue value &&
                value.TryGetValue<string>(out var attendeeName) &&
                !string.IsNullOrWhiteSpace(attendeeName))
            {
                keyAttendees.Add(attendeeName);
            }
        }

        return keyAttendees;
    }

    private static IReadOnlyList<MeetingAttendee> TryReadJsonAttendees(JsonObject node)
    {
        var attendeesNode = node["Attendees"] as JsonArray ?? node["attendees"] as JsonArray;
        if (attendeesNode is null)
        {
            return Array.Empty<MeetingAttendee>();
        }

        var attendees = new List<MeetingAttendee>();
        foreach (var attendeeNode in attendeesNode)
        {
            if (attendeeNode is not JsonObject attendeeObject)
            {
                continue;
            }

            var name = GetJsonString(attendeeObject, "Name", "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var sourcesNode = attendeeObject["Sources"] as JsonArray ?? attendeeObject["sources"] as JsonArray;
            var sources = new List<MeetingAttendeeSource>();
            if (sourcesNode is not null)
            {
                foreach (var sourceNode in sourcesNode)
                {
                    if (TryParseAttendeeSource(sourceNode, out var source))
                    {
                        sources.Add(source);
                    }
                }
            }

            attendees.Add(new MeetingAttendee(
                name.Trim(),
                sources.Count == 0 ? [MeetingAttendeeSource.Unknown] : sources.ToArray()));
        }

        return attendees;
    }

    private static bool TryParseAttendeeSource(JsonNode? sourceNode, out MeetingAttendeeSource source)
    {
        if (sourceNode is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text) &&
                Enum.TryParse<MeetingAttendeeSource>(text, ignoreCase: true, out source) &&
                Enum.IsDefined(source))
            {
                return true;
            }

            if (value.TryGetValue<int>(out var numericValue) &&
                Enum.IsDefined(typeof(MeetingAttendeeSource), numericValue))
            {
                source = (MeetingAttendeeSource)numericValue;
                return true;
            }
        }

        source = MeetingAttendeeSource.Unknown;
        return false;
    }

    private static bool TryInferHasSpeakerLabels(JsonObject node)
    {
        var speakers = GetSpeakersArray(node);
        if (speakers is { Count: > 0 })
        {
            return true;
        }

        var segments = GetSegmentsArray(node);
        if (segments is null)
        {
            return false;
        }

        foreach (var segmentNode in segments)
        {
            if (segmentNode is not JsonObject segmentObject)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(GetJsonString(segmentObject, "SpeakerLabel", "speakerLabel", "DisplaySpeakerLabel", "displaySpeakerLabel")) ||
                !string.IsNullOrWhiteSpace(GetJsonString(segmentObject, "SpeakerId", "speakerId")))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasSuspiciousSpeakerLabelDistribution(JsonObject node)
    {
        const int minimumSuspiciousSpeakerCount = 9;
        const int alwaysSuspiciousSpeakerCount = 13;
        const double minimumFragmentSpeakerRatio = 0.5d;

        var knownSpeakerKeys = ReadKnownSpeakerKeys(node);
        var segmentStats = ReadSegmentSpeakerStats(node);
        var turnStats = ReadSpeakerTurnStats(node);
        var observedSpeakerCount = new[]
            {
                knownSpeakerKeys.Count,
                segmentStats.Count,
                turnStats.Count,
            }
            .Max();

        if (observedSpeakerCount >= alwaysSuspiciousSpeakerCount)
        {
            return true;
        }

        if (observedSpeakerCount < minimumSuspiciousSpeakerCount)
        {
            return false;
        }

        var fragmentStats = segmentStats.Count > 0 ? segmentStats : turnStats;
        if (fragmentStats.Count == 0)
        {
            return false;
        }

        var fragmentSpeakerCount = fragmentStats.Values.Count(static stats => stats.IsFragment);
        return fragmentSpeakerCount >= Math.Ceiling(fragmentStats.Count * minimumFragmentSpeakerRatio);
    }

    private static HashSet<string> ReadKnownSpeakerKeys(JsonObject node)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var speakers = GetSpeakersArray(node);
        if (speakers is null)
        {
            return keys;
        }

        foreach (var speakerNode in speakers)
        {
            if (speakerNode is not JsonObject speakerObject)
            {
                continue;
            }

            AddIfPresent(
                keys,
                GetJsonString(speakerObject, "Id", "id") ??
                GetJsonString(speakerObject, "SpeakerId", "speakerId") ??
                GetJsonString(speakerObject, "DisplayName", "displayName"));
        }

        return keys;
    }

    private static Dictionary<string, SpeakerLabelDistributionStats> ReadSegmentSpeakerStats(JsonObject node)
    {
        var statsBySpeaker = new Dictionary<string, SpeakerLabelDistributionStats>(StringComparer.OrdinalIgnoreCase);
        var segments = GetSegmentsArray(node);
        if (segments is null)
        {
            return statsBySpeaker;
        }

        foreach (var segmentNode in segments)
        {
            if (segmentNode is not JsonObject segmentObject)
            {
                continue;
            }

            var speakerKey = GetJsonString(
                segmentObject,
                "speakerId",
                "SpeakerId",
                "speakerLabel",
                "SpeakerLabel",
                "displaySpeakerLabel",
                "DisplaySpeakerLabel");
            if (string.IsNullOrWhiteSpace(speakerKey))
            {
                continue;
            }

            var text = GetJsonString(segmentObject, "text", "Text") ?? string.Empty;
            var current = statsBySpeaker.TryGetValue(speakerKey, out var existing)
                ? existing
                : SpeakerLabelDistributionStats.Empty;
            statsBySpeaker[speakerKey] = current.AddSegment(CountWords(text));
        }

        return statsBySpeaker;
    }

    private static Dictionary<string, SpeakerLabelDistributionStats> ReadSpeakerTurnStats(JsonObject node)
    {
        var statsBySpeaker = new Dictionary<string, SpeakerLabelDistributionStats>(StringComparer.OrdinalIgnoreCase);
        var turns = node["speakerTurns"] as JsonArray ?? node["SpeakerTurns"] as JsonArray;
        if (turns is null)
        {
            return statsBySpeaker;
        }

        foreach (var turnNode in turns)
        {
            if (turnNode is not JsonObject turnObject)
            {
                continue;
            }

            var speakerKey = GetJsonString(turnObject, "speakerId", "SpeakerId");
            if (string.IsNullOrWhiteSpace(speakerKey))
            {
                continue;
            }

            var current = statsBySpeaker.TryGetValue(speakerKey, out var existing)
                ? existing
                : SpeakerLabelDistributionStats.Empty;
            statsBySpeaker[speakerKey] = current.AddSegment(0);
        }

        return statsBySpeaker;
    }

    private static void AddIfPresent(ISet<string> values, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            values.Add(value.Trim());
        }
    }

    private static int CountWords(string text)
    {
        return text
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Length;
    }

    private static bool? TryGetJsonBoolean(JsonObject node, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (node[propertyName] is JsonValue value &&
                value.TryGetValue<bool>(out var boolean))
            {
                return boolean;
            }
        }

        return null;
    }

    private static IReadOnlyList<string> TryReadJsonSpeakerLabels(string? jsonPath)
    {
        return TryReadJsonSpeakerLabelDetails(jsonPath)
            .Select(label => label.DisplayName)
            .ToArray();
    }

    private static IReadOnlyList<SpeakerLabelInfo> TryReadJsonSpeakerLabelDetails(string? jsonPath)
    {
        if (string.IsNullOrWhiteSpace(jsonPath) || !File.Exists(jsonPath) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(jsonPath))
        {
            return Array.Empty<SpeakerLabelInfo>();
        }

        try
        {
            var node = JsonNode.Parse(File.ReadAllText(jsonPath)) as JsonObject;
            var speakers = GetSpeakersArray(node);
            if (node is not null && speakers is { Count: > 0 })
            {
                var speakerLabels = new List<SpeakerLabelInfo>();
                var seenSpeakerLabels = new HashSet<string>(StringComparer.Ordinal);
                foreach (var speakerNode in speakers)
                {
                    if (speakerNode is not JsonObject speakerObject)
                    {
                        continue;
                    }

                    var displayName = GetJsonString(speakerObject, "DisplayName", "displayName");
                    if (string.IsNullOrWhiteSpace(displayName) || !seenSpeakerLabels.Add(displayName))
                    {
                        continue;
                    }

                    var nameSource = TryParseJsonEnum<SpeakerNameSource>(
                        speakerObject,
                        out var parsedNameSource,
                        "NameSource",
                        "nameSource")
                        ? parsedNameSource
                        : SpeakerNameSource.None;
                    var decisionReason = TryParseJsonEnum<SpeakerNameDecisionReason>(
                        speakerObject,
                        out var parsedDecisionReason,
                        "DecisionReason",
                        "decisionReason")
                        ? parsedDecisionReason
                        : (SpeakerNameDecisionReason?)null;
                    speakerLabels.Add(new SpeakerLabelInfo(
                        displayName,
                        nameSource,
                        GetJsonString(speakerObject, "SuggestedDisplayName", "suggestedDisplayName"),
                        TryGetJsonDouble(speakerObject, "Confidence", "confidence"),
                        GetJsonString(speakerObject, "Id", "id"),
                        GetJsonString(speakerObject, "ProfileId", "profileId"),
                        decisionReason));
                }

                if (speakerLabels.Count > 0)
                {
                    return ResolveEffectiveSpeakerLabels(node, speakerLabels);
                }
            }

            var segments = GetSegmentsArray(node);
            if (segments is null)
            {
                return Array.Empty<SpeakerLabelInfo>();
            }

            var labels = new List<SpeakerLabelInfo>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var segmentNode in segments)
            {
                if (segmentNode is not JsonObject segmentObject)
                {
                    continue;
                }

                var label = GetJsonString(segmentObject, "SpeakerLabel", "speakerLabel", "DisplaySpeakerLabel", "displaySpeakerLabel");
                if (string.IsNullOrWhiteSpace(label) || !seen.Add(label))
                {
                    continue;
                }

                labels.Add(new SpeakerLabelInfo(label, SpeakerNameSource.None, null, null));
            }

            return labels;
        }
        catch
        {
            return Array.Empty<SpeakerLabelInfo>();
        }
    }

    private static IReadOnlyList<SpeakerLabelInfo> ResolveEffectiveSpeakerLabels(
        JsonObject document,
        IReadOnlyList<SpeakerLabelInfo> sourceLabels)
    {
        if (document["speakerClusterMerges"] is not JsonArray mergesNode || mergesNode.Count == 0)
        {
            return sourceLabels;
        }

        try
        {
            var merges = JsonSerializer.Deserialize<IReadOnlyList<SpeakerClusterMergeMetadata>>(mergesNode.ToJsonString());
            var canonicalBySpeakerId = SpeakerClusterMergeResolver.BuildCanonicalMap(merges);
            if (canonicalBySpeakerId.Count == 0)
            {
                return sourceLabels;
            }

            var sourceById = sourceLabels
                .Where(label => !string.IsNullOrWhiteSpace(label.SpeakerId))
                .GroupBy(label => label.SpeakerId!.Trim(), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
            return sourceLabels
                .Select(label =>
                {
                    if (string.IsNullOrWhiteSpace(label.SpeakerId) ||
                        !canonicalBySpeakerId.TryGetValue(label.SpeakerId.Trim(), out var canonicalSpeakerId) ||
                        !sourceById.TryGetValue(canonicalSpeakerId, out var canonical))
                    {
                        return label;
                    }

                    return label with
                    {
                        DisplayName = canonical.DisplayName,
                        NameSource = canonical.NameSource,
                        SuggestedDisplayName = canonical.SuggestedDisplayName,
                        Confidence = canonical.Confidence,
                        ProfileId = canonical.ProfileId,
                        DecisionReason = canonical.DecisionReason,
                    };
                })
                .ToArray();
        }
        catch
        {
            return sourceLabels;
        }
    }

    private static IReadOnlyList<string> TryReadMarkdownSpeakerLabels(string? markdownPath)
    {
        if (string.IsNullOrWhiteSpace(markdownPath) || !File.Exists(markdownPath) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(markdownPath))
        {
            return Array.Empty<string>();
        }

        try
        {
            var content = File.ReadAllText(markdownPath);
            var labels = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in MarkdownSpeakerLinePattern.Matches(content))
            {
                var label = match.Groups["label"].Value.Trim();
                if (string.IsNullOrWhiteSpace(label) || !seen.Add(label))
                {
                    continue;
                }

                labels.Add(label);
            }

            return labels;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static TimeSpan? ResolveDuration(
        DateTimeOffset startedAtUtc,
        string? audioPath,
        string? markdownPath,
        ManifestInfo? manifestInfo)
    {
        if (IsRepairGeneratedPublishedArtifact(markdownPath))
        {
            var repairAudioDuration = TryReadAudioDuration(audioPath);
            if (repairAudioDuration is not null)
            {
                return repairAudioDuration;
            }
        }

        var durationStart = manifestInfo?.StartedAtUtc ?? startedAtUtc;
        if (manifestInfo?.EndedAtUtc is { } endedAtUtc &&
            durationStart != DateTimeOffset.MinValue &&
            endedAtUtc >= durationStart)
        {
            return endedAtUtc - durationStart;
        }

        return TryReadAudioDuration(audioPath);
    }

    private static bool IsRepairGeneratedPublishedArtifact(string? markdownPath)
    {
        if (string.IsNullOrWhiteSpace(markdownPath) || !File.Exists(markdownPath) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(markdownPath))
        {
            return false;
        }

        try
        {
            foreach (var line in File.ReadLines(markdownPath).Take(12))
            {
                if (line.StartsWith(CleanupSessionIdPrefix, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    internal static TimeSpan? TryReadAudioDuration(string? audioPath, Func<string, bool>? isOneDrive = null)
    {
        // A catalog refresh must not recall playback audio just to find its
        // duration. Cloud placeholder attributes can change during hydration.
        if (string.IsNullOrWhiteSpace(audioPath) ||
            (isOneDrive ?? OneDriveAudioRetention.IsUnderConfiguredRoot)(audioPath) || !File.Exists(audioPath))
        {
            return null;
        }

        try
        {
            if (CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(audioPath))
            {
                return null;
            }

            using var reader = new AudioFileReader(audioPath);
            return reader.TotalTime;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadJsonTitle(string? jsonPath)
    {
        if (string.IsNullOrWhiteSpace(jsonPath) || !File.Exists(jsonPath) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(jsonPath))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(jsonPath);
            var previewLength = (int)Math.Min(stream.Length, MaxJsonTitlePreviewBytes);
            if (previewLength <= 0)
            {
                return null;
            }

            var previewBuffer = new byte[previewLength];
            var bytesRead = stream.Read(previewBuffer, 0, previewBuffer.Length);
            if (bytesRead <= 0)
            {
                return null;
            }

            var previewText = System.Text.Encoding.UTF8.GetString(previewBuffer, 0, bytesRead);
            var match = JsonTitlePattern.Match(previewText);
            if (!match.Success)
            {
                return null;
            }

            return Regex.Unescape(match.Groups["value"].Value);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadMarkdownTitle(string? markdownPath)
    {
        if (string.IsNullOrWhiteSpace(markdownPath) || !File.Exists(markdownPath) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(markdownPath))
        {
            return null;
        }

        try
        {
            var firstLine = File.ReadLines(markdownPath).FirstOrDefault();
            return firstLine is not null && firstLine.StartsWith("# ", StringComparison.Ordinal)
                ? firstLine[2..].Trim()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadMarkdownProject(string? markdownPath)
    {
        if (string.IsNullOrWhiteSpace(markdownPath) || !File.Exists(markdownPath) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(markdownPath))
        {
            return null;
        }

        try
        {
            foreach (var line in File.ReadLines(markdownPath))
            {
                if (!line.StartsWith("- Project:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return NormalizeOptionalMetadataValue(line["- Project:".Length..]);
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<string> TryReadMarkdownKeyAttendees(string? markdownPath)
    {
        if (string.IsNullOrWhiteSpace(markdownPath) || !File.Exists(markdownPath) || CloudFileStorageOptimizer.IsCloudPlaceholderOrOffline(markdownPath))
        {
            return Array.Empty<string>();
        }

        try
        {
            foreach (var line in File.ReadLines(markdownPath))
            {
                if (!line.StartsWith("- Key Attendees:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return NormalizeKeyAttendees(
                    line["- Key Attendees:".Length..]
                        .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }

            return Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static IReadOnlyList<RenamePair> BuildRenamePairs(MeetingOutputRecord existing, string newStem)
    {
        var pairs = new List<RenamePair>();
        AddPairIfPresent(existing.AudioPath, newStem, pairs);
        AddPairIfPresent(existing.MarkdownPath, newStem, pairs);
        AddPairIfPresent(existing.JsonPath, newStem, pairs);
        AddPairIfPresent(existing.ReadyMarkerPath, newStem, pairs);
        return pairs;
    }

    private static void AddPairIfPresent(string? sourcePath, string newStem, ICollection<RenamePair> pairs)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return;
        }

        var directory = Path.GetDirectoryName(sourcePath)
            ?? throw new InvalidOperationException("Artifact path must include a directory.");
        pairs.Add(new RenamePair(sourcePath, Path.Combine(directory, $"{newStem}{Path.GetExtension(sourcePath)}")));
    }

    private static string GetRenamedArtifactPath(string existingPath, string newStem)
    {
        var directory = Path.GetDirectoryName(existingPath)
            ?? throw new InvalidOperationException("Artifact path must include a directory.");
        return Path.Combine(directory, $"{newStem}{Path.GetExtension(existingPath)}");
    }

    private static async Task UpdateMarkdownTitleAsync(string markdownPath, string newTitle, CancellationToken cancellationToken)
    {
        if (!File.Exists(markdownPath))
        {
            return;
        }

        var lines = await File.ReadAllLinesAsync(markdownPath, cancellationToken);
        if (lines.Length == 0)
        {
            lines = new[] { $"# {newTitle}" };
        }
        else
        {
            lines[0] = $"# {newTitle}";
        }

        await File.WriteAllLinesAsync(markdownPath, lines, cancellationToken);
    }

    private static async Task UpdateJsonTitleAsync(string jsonPath, string newTitle, CancellationToken cancellationToken)
    {
        if (!File.Exists(jsonPath))
        {
            return;
        }

        await UpdateJsonAsync(
            jsonPath,
            node =>
            {
                var propertyName = node.ContainsKey("title") ? "title" : "Title";
                node[propertyName] = newTitle;
            },
            cancellationToken);
    }

    private static async Task UpdateJsonProjectAsync(
        string jsonPath,
        string? projectName,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(jsonPath))
        {
            return;
        }

        await UpdateJsonAsync(
            jsonPath,
            node => SetJsonStringProperty(node, "projectName", "ProjectName", projectName),
            cancellationToken);
    }

    private static async Task UpdateJsonAttendeesAsync(
        string jsonPath,
        IReadOnlyList<MeetingAttendee> attendees,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(jsonPath))
        {
            return;
        }

        await UpdateJsonAsync(
            jsonPath,
            node => node["attendees"] = BuildAttendeesJsonArray(attendees),
            cancellationToken);
    }

    private static async Task UpdateJsonKeyAttendeesAsync(
        string jsonPath,
        IReadOnlyList<string> keyAttendees,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(jsonPath))
        {
            return;
        }

        await UpdateJsonAsync(
            jsonPath,
            node => node["keyAttendees"] = BuildKeyAttendeesJsonArray(keyAttendees),
            cancellationToken);
    }

    private static async Task UpdateJsonSpeakerLabelsAsync(
        string jsonPath,
        IReadOnlyDictionary<string, string> speakerLabelMap,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(jsonPath))
        {
            return;
        }

        await UpdateJsonAsync(
            jsonPath,
            node =>
            {
                var speakers = GetSpeakersArray(node);
                if (speakers is not null)
                {
                    foreach (var speakerNode in speakers)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (speakerNode is not JsonObject speakerObject)
                        {
                            continue;
                        }

                        var propertyName = speakerObject.ContainsKey("displayName") ? "displayName" : "DisplayName";
                        var label = GetJsonString(speakerObject, "DisplayName", "displayName");
                        if (string.IsNullOrWhiteSpace(label) || !speakerLabelMap.TryGetValue(label, out var updatedLabel))
                        {
                            continue;
                        }

                        speakerObject[propertyName] = updatedLabel;
                        speakerObject[speakerObject.ContainsKey("isUserEdited") ? "isUserEdited" : "IsUserEdited"] = true;
                        speakerObject[speakerObject.ContainsKey("nameSource") ? "nameSource" : "NameSource"] = SpeakerNameSource.UserEdited.ToString();
                        speakerObject[speakerObject.ContainsKey("confidence") ? "confidence" : "Confidence"] = null;
                        speakerObject[speakerObject.ContainsKey("suggestedDisplayName") ? "suggestedDisplayName" : "SuggestedDisplayName"] = null;
                        speakerObject[speakerObject.ContainsKey("profileId") ? "profileId" : "ProfileId"] = null;
                        speakerObject[speakerObject.ContainsKey("decisionReason") ? "decisionReason" : "DecisionReason"] = null;
                    }
                }

                var segments = GetSegmentsArray(node);
                if (segments is null)
                {
                    return;
                }

                foreach (var segmentNode in segments)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (segmentNode is not JsonObject segmentObject)
                    {
                        continue;
                    }

                    foreach (var propertyName in new[]
                             {
                                 segmentObject.ContainsKey("speakerLabel") ? "speakerLabel" : "SpeakerLabel",
                                 segmentObject.ContainsKey("displaySpeakerLabel") ? "displaySpeakerLabel" : "DisplaySpeakerLabel",
                             }.Distinct(StringComparer.Ordinal))
                    {
                        var label = GetJsonString(segmentObject, propertyName);
                        if (string.IsNullOrWhiteSpace(label) || !speakerLabelMap.TryGetValue(label, out var updatedLabel))
                        {
                            continue;
                        }

                        segmentObject[propertyName] = updatedLabel;
                    }
                }
            },
            cancellationToken);
    }

    private static async Task UpdateJsonSpeakerIdentitiesAsync(
        string jsonPath,
        IReadOnlyDictionary<string, SpeakerIdentity> updatedSpeakersById,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(jsonPath))
        {
            return;
        }

        await UpdateJsonAsync(
            jsonPath,
            node =>
            {
                var speakers = GetSpeakersArray(node);
                if (speakers is not null)
                {
                    foreach (var speakerNode in speakers)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (speakerNode is not JsonObject speakerObject)
                        {
                            continue;
                        }

                        var speakerId = GetJsonString(speakerObject, "Id", "id");
                        if (string.IsNullOrWhiteSpace(speakerId) ||
                            !updatedSpeakersById.TryGetValue(speakerId.Trim(), out var updatedSpeaker))
                        {
                            continue;
                        }

                        SetJsonSpeakerIdentity(speakerObject, updatedSpeaker);
                    }
                }

                var segments = GetSegmentsArray(node);
                if (segments is null)
                {
                    return;
                }

                foreach (var segmentNode in segments)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (segmentNode is not JsonObject segmentObject)
                    {
                        continue;
                    }

                    var speakerId = GetJsonString(segmentObject, "SpeakerId", "speakerId");
                    if (string.IsNullOrWhiteSpace(speakerId) ||
                        !updatedSpeakersById.TryGetValue(speakerId.Trim(), out var updatedSpeaker))
                    {
                        continue;
                    }

                    foreach (var propertyName in new[]
                             {
                                 segmentObject.ContainsKey("speakerLabel") ? "speakerLabel" : "SpeakerLabel",
                                 segmentObject.ContainsKey("displaySpeakerLabel") ? "displaySpeakerLabel" : "DisplaySpeakerLabel",
                             }.Distinct(StringComparer.Ordinal))
                    {
                        segmentObject[propertyName] = updatedSpeaker.DisplayName;
                    }
                }
            },
            cancellationToken);
    }

    private async Task ApplySpeakerClusterMergeToTemporaryArtifactsAsync(
        MeetingOutputRecord temporaryRecord,
        IReadOnlyList<SpeakerClusterMergeMetadata> allMerges,
        IReadOnlyDictionary<string, string> canonicalBySpeakerId,
        CancellationToken cancellationToken,
        bool regenerateMarkdownFromSource = false)
    {
        var manifestStore = new SessionManifestStore(_pathBuilder);
        var manifest = await manifestStore.LoadAsync(temporaryRecord.ManifestPath!, cancellationToken);
        var metadata = manifest.ProcessingMetadata ?? new MeetingProcessingMetadata(null, false);
        var speakers = metadata.Speakers ?? Array.Empty<SpeakerIdentity>();
        await manifestStore.SaveAsync(
            manifest with
            {
                ProcessingMetadata = metadata with
                {
                    SpeakerClusterMerges = allMerges,
                },
            },
            temporaryRecord.ManifestPath!,
            cancellationToken);

        await UpdateJsonSpeakerClusterMergesAsync(
            temporaryRecord.JsonPath!,
            allMerges,
            canonicalBySpeakerId,
            speakers,
            cancellationToken);
        if (regenerateMarkdownFromSource)
        {
            if (!MeetingTranscriptDocumentReader.TryReadSourceLabeledSegments(temporaryRecord.JsonPath, out var sourceSegments))
            {
                throw new InvalidOperationException("Transcript JSON does not contain source-labeled segments needed to reverse a speaker merge.");
            }

            var updatedManifest = await manifestStore.LoadAsync(temporaryRecord.ManifestPath!, cancellationToken);
            var originalMarkdown = await File.ReadAllTextAsync(temporaryRecord.MarkdownPath!, cancellationToken);
            var rendered = new TranscriptRenderer().RenderMarkdown(updatedManifest, sourceSegments);
            var originalStart = originalMarkdown.IndexOf("## Transcript", StringComparison.Ordinal);
            var renderedStart = rendered.IndexOf("## Transcript", StringComparison.Ordinal);
            if (originalStart >= 0 && renderedStart >= 0) rendered = originalMarkdown[..originalStart] + rendered[renderedStart..];
            await File.WriteAllTextAsync(temporaryRecord.MarkdownPath!, rendered, cancellationToken);
        }
        else
        {
            await UpdateMarkdownSpeakerLabelsAsync(
                temporaryRecord.MarkdownPath!,
                BuildCanonicalSpeakerLabelMap(canonicalBySpeakerId, speakers),
                cancellationToken);
        }
    }

    private static async Task UpdateJsonSpeakerClusterMergesAsync(
        string jsonPath,
        IReadOnlyList<SpeakerClusterMergeMetadata> merges,
        IReadOnlyDictionary<string, string> canonicalBySpeakerId,
        IReadOnlyList<SpeakerIdentity> speakers,
        CancellationToken cancellationToken)
    {
        var displayNameBySpeakerId = speakers
            .Where(speaker => !string.IsNullOrWhiteSpace(speaker.Id) && !string.IsNullOrWhiteSpace(speaker.DisplayName))
            .GroupBy(speaker => speaker.Id.Trim(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().DisplayName, StringComparer.Ordinal);

        await UpdateJsonAsync(
            jsonPath,
            node =>
            {
                node["speakerClusterMerges"] = JsonSerializer.SerializeToNode(merges);
                var segments = GetSegmentsArray(node);
                if (segments is null)
                {
                    return;
                }

                foreach (var segmentNode in segments)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (segmentNode is not JsonObject segmentObject)
                    {
                        continue;
                    }

                    var sourceSpeakerId = GetJsonString(segmentObject, "speakerId", "SpeakerId");
                    if (string.IsNullOrWhiteSpace(sourceSpeakerId))
                    {
                        continue;
                    }

                    var normalizedSourceSpeakerId = sourceSpeakerId.Trim();
                    var effectiveSpeakerId = canonicalBySpeakerId.TryGetValue(normalizedSourceSpeakerId, out var canonicalSpeakerId)
                        ? canonicalSpeakerId
                        : normalizedSourceSpeakerId;
                    if (!displayNameBySpeakerId.TryGetValue(effectiveSpeakerId, out var canonicalDisplayName))
                    {
                        continue;
                    }

                    var originalLabel = GetJsonString(
                        segmentObject,
                        "displaySpeakerLabel",
                        "DisplaySpeakerLabel",
                        "speakerLabel",
                        "SpeakerLabel");
                    if (!string.IsNullOrWhiteSpace(originalLabel) &&
                        !segmentObject.ContainsKey("displaySpeakerLabel") &&
                        !segmentObject.ContainsKey("DisplaySpeakerLabel"))
                    {
                        segmentObject["displaySpeakerLabel"] = originalLabel;
                    }

                    var effectiveLabelProperty = segmentObject.ContainsKey("speakerLabel")
                        ? "speakerLabel"
                        : segmentObject.ContainsKey("SpeakerLabel")
                            ? "SpeakerLabel"
                            : "speakerLabel";
                    segmentObject[effectiveLabelProperty] = canonicalDisplayName;
                }
            },
            cancellationToken);
    }

    private static IReadOnlyDictionary<string, string> BuildCanonicalSpeakerLabelMap(
        IReadOnlyDictionary<string, string> canonicalBySpeakerId,
        IReadOnlyList<SpeakerIdentity> speakers)
    {
        var displayNameBySpeakerId = speakers
            .Where(speaker => !string.IsNullOrWhiteSpace(speaker.Id) && !string.IsNullOrWhiteSpace(speaker.DisplayName))
            .GroupBy(speaker => speaker.Id.Trim(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().DisplayName, StringComparer.Ordinal);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in canonicalBySpeakerId)
        {
            if (displayNameBySpeakerId.TryGetValue(pair.Key, out var sourceLabel) &&
                displayNameBySpeakerId.TryGetValue(pair.Value, out var canonicalLabel) &&
                !string.Equals(sourceLabel, canonicalLabel, StringComparison.Ordinal))
            {
                labels[sourceLabel] = canonicalLabel;
            }
        }

        return labels;
    }

    private static void SetJsonSpeakerIdentity(JsonObject speakerObject, SpeakerIdentity speaker)
    {
        speakerObject[speakerObject.ContainsKey("id") ? "id" : "Id"] = speaker.Id;
        speakerObject[speakerObject.ContainsKey("displayName") ? "displayName" : "DisplayName"] = speaker.DisplayName;
        speakerObject[speakerObject.ContainsKey("isUserEdited") ? "isUserEdited" : "IsUserEdited"] = speaker.IsUserEdited;
        speakerObject[speakerObject.ContainsKey("profileId") ? "profileId" : "ProfileId"] = speaker.ProfileId;
        speakerObject[speakerObject.ContainsKey("nameSource") ? "nameSource" : "NameSource"] = speaker.NameSource.ToString();
        speakerObject[speakerObject.ContainsKey("confidence") ? "confidence" : "Confidence"] = speaker.Confidence;
        speakerObject[speakerObject.ContainsKey("suggestedDisplayName") ? "suggestedDisplayName" : "SuggestedDisplayName"] = speaker.SuggestedDisplayName;
        speakerObject[speakerObject.ContainsKey("decisionReason") ? "decisionReason" : "DecisionReason"] = speaker.DecisionReason?.ToString();
    }

    private static async Task UpdateManifestSpeakerLabelsAsync(
        string manifestPath,
        IReadOnlyDictionary<string, string> speakerLabelMap,
        CancellationToken cancellationToken)
    {
        var manifestStore = new SessionManifestStore(new ArtifactPathBuilder());
        var manifest = await manifestStore.LoadAsync(manifestPath, cancellationToken);
        if (manifest.ProcessingMetadata?.Speakers is not { Count: > 0 } speakers)
        {
            return;
        }

        var updatedSpeakers = speakers
            .Select(speaker =>
            {
                if (string.IsNullOrWhiteSpace(speaker.DisplayName) ||
                    !speakerLabelMap.TryGetValue(speaker.DisplayName.Trim(), out var updatedLabel))
                {
                    return speaker;
                }

                return speaker with
                {
                    DisplayName = updatedLabel,
                    IsUserEdited = true,
                    ProfileId = null,
                    NameSource = SpeakerNameSource.UserEdited,
                    Confidence = null,
                    SuggestedDisplayName = null,
                    DecisionReason = null,
                };
            })
            .ToArray();
        if (updatedSpeakers.SequenceEqual(speakers))
        {
            return;
        }

        await manifestStore.SaveAsync(
            manifest with
            {
                ProcessingMetadata = manifest.ProcessingMetadata with
                {
                    Speakers = updatedSpeakers,
                },
            },
            manifestPath,
            cancellationToken);
    }

    private static async Task UpdateMarkdownProjectAsync(
        string markdownPath,
        string? projectName,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(markdownPath))
        {
            return;
        }

        var lines = (await File.ReadAllLinesAsync(markdownPath, cancellationToken)).ToList();
        var existingProjectLineIndex = lines.FindIndex(line => line.StartsWith("- Project:", StringComparison.OrdinalIgnoreCase));
        var normalizedProjectName = NormalizeOptionalMetadataValue(projectName);

        if (string.IsNullOrWhiteSpace(normalizedProjectName))
        {
            if (existingProjectLineIndex >= 0)
            {
                lines.RemoveAt(existingProjectLineIndex);
            }
        }
        else
        {
            var projectLine = $"- Project: {normalizedProjectName}";
            if (existingProjectLineIndex >= 0)
            {
                lines[existingProjectLineIndex] = projectLine;
            }
            else
            {
                var insertAfterIndex = lines.FindLastIndex(line =>
                    line.StartsWith("- Started", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("- Platform:", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("- Session ID:", StringComparison.OrdinalIgnoreCase));
                if (insertAfterIndex < 0)
                {
                    insertAfterIndex = lines.FindIndex(line => line.StartsWith("# ", StringComparison.Ordinal));
                }

                var insertIndex = insertAfterIndex >= 0 ? insertAfterIndex + 1 : 0;
                lines.Insert(insertIndex, projectLine);
            }
        }

        await File.WriteAllLinesAsync(markdownPath, lines, cancellationToken);
    }

    private static async Task UpdateMarkdownKeyAttendeesAsync(
        string markdownPath,
        IReadOnlyList<string> keyAttendees,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(markdownPath))
        {
            return;
        }

        var lines = (await File.ReadAllLinesAsync(markdownPath, cancellationToken)).ToList();
        var existingKeyAttendeesLineIndex = lines.FindIndex(line => line.StartsWith("- Key Attendees:", StringComparison.OrdinalIgnoreCase));
        var normalizedKeyAttendees = NormalizeKeyAttendees(keyAttendees);

        if (normalizedKeyAttendees.Count == 0)
        {
            if (existingKeyAttendeesLineIndex >= 0)
            {
                lines.RemoveAt(existingKeyAttendeesLineIndex);
            }
        }
        else
        {
            var keyAttendeesLine = $"- Key Attendees: {string.Join(", ", normalizedKeyAttendees)}";
            if (existingKeyAttendeesLineIndex >= 0)
            {
                lines[existingKeyAttendeesLineIndex] = keyAttendeesLine;
            }
            else
            {
                var insertAfterIndex = lines.FindLastIndex(line =>
                    line.StartsWith("- Project:", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("- Started", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("- Platform:", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("- Session ID:", StringComparison.OrdinalIgnoreCase));
                if (insertAfterIndex < 0)
                {
                    insertAfterIndex = lines.FindIndex(line => line.StartsWith("# ", StringComparison.Ordinal));
                }

                var insertIndex = insertAfterIndex >= 0 ? insertAfterIndex + 1 : 0;
                lines.Insert(insertIndex, keyAttendeesLine);
            }
        }

        await File.WriteAllLinesAsync(markdownPath, lines, cancellationToken);
    }

    private static async Task UpdateJsonAsync(
        string jsonPath,
        Action<JsonObject> update,
        CancellationToken cancellationToken)
    {
        var json = await File.ReadAllTextAsync(jsonPath, cancellationToken);
        var node = JsonNode.Parse(json)?.AsObject()
            ?? throw new InvalidOperationException($"Unable to parse transcript JSON '{jsonPath}'.");
        update(node);
        await File.WriteAllTextAsync(
            jsonPath,
            node.ToJsonString(new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
            }),
            cancellationToken);
    }

    private static async Task UpdateMarkdownSpeakerLabelsAsync(
        string markdownPath,
        IReadOnlyDictionary<string, string> speakerLabelMap,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(markdownPath))
        {
            return;
        }

        var markdown = await File.ReadAllTextAsync(markdownPath, cancellationToken);
        var updated = MarkdownSpeakerLinePattern.Replace(
            markdown,
            match =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var label = match.Groups["label"].Value.Trim();
                if (!speakerLabelMap.TryGetValue(label, out var updatedLabel))
                {
                    return match.Value;
                }

                return $"{match.Groups["prefix"].Value}{updatedLabel}{match.Groups["suffix"].Value}";
            });

        await File.WriteAllTextAsync(markdownPath, updated, cancellationToken);
    }

    private static JsonArray? GetSegmentsArray(JsonObject? node)
    {
        if (node is null)
        {
            return null;
        }

        return node["Segments"] as JsonArray ?? node["segments"] as JsonArray;
    }

    private static JsonArray? GetSpeakersArray(JsonObject? node)
    {
        if (node is null)
        {
            return null;
        }

        return node["Speakers"] as JsonArray ?? node["speakers"] as JsonArray;
    }

    private static void SetJsonStringProperty(
        JsonObject node,
        string camelCasePropertyName,
        string pascalCasePropertyName,
        string? value)
    {
        var normalizedValue = NormalizeOptionalMetadataValue(value);
        if (string.IsNullOrWhiteSpace(normalizedValue))
        {
            node.Remove(camelCasePropertyName);
            node.Remove(pascalCasePropertyName);
            return;
        }

        var propertyName = node.ContainsKey(camelCasePropertyName)
            ? camelCasePropertyName
            : node.ContainsKey(pascalCasePropertyName)
                ? pascalCasePropertyName
                : camelCasePropertyName;
        node[propertyName] = normalizedValue;
    }

    private static JsonArray BuildAttendeesJsonArray(IReadOnlyList<MeetingAttendee> attendees)
    {
        return new JsonArray(
            NormalizeAttendees(attendees)
                .Select(attendee => (JsonNode)new JsonObject
                {
                    ["name"] = attendee.Name,
                    ["sources"] = new JsonArray(attendee.Sources.Select(source => JsonValue.Create(source.ToString())).ToArray()),
                })
                .ToArray());
    }

    private static DetectedAudioSource? TryReadDetectedAudioSource(JsonObject node)
    {
        var audioSourceNode = node["DetectedAudioSource"] as JsonObject ?? node["detectedAudioSource"] as JsonObject;
        if (audioSourceNode is null)
        {
            return null;
        }

        var appName = NormalizeOptionalMetadataValue(GetJsonString(audioSourceNode, "AppName", "appName"));
        if (string.IsNullOrWhiteSpace(appName))
        {
            return null;
        }

        if (!TryParseJsonEnum(audioSourceNode, out AudioSourceMatchKind matchKind, "MatchKind", "matchKind"))
        {
            matchKind = AudioSourceMatchKind.EndpointFallback;
        }

        if (!TryParseJsonEnum(audioSourceNode, out AudioSourceConfidence confidence, "Confidence", "confidence"))
        {
            confidence = AudioSourceConfidence.Low;
        }

        var observedAtUtc = TryGetJsonDateTimeOffset(audioSourceNode, "ObservedAtUtc", "observedAtUtc")
            ?? DateTimeOffset.MinValue;

        return NormalizeDetectedAudioSource(new DetectedAudioSource(
            appName,
            NormalizeOptionalMetadataValue(GetJsonString(audioSourceNode, "WindowTitle", "windowTitle")),
            NormalizeOptionalMetadataValue(GetJsonString(audioSourceNode, "BrowserTabTitle", "browserTabTitle")),
            matchKind,
            confidence,
            observedAtUtc));
    }

    private static string? GetJsonString(JsonObject node, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (node[propertyName] is JsonValue value &&
                value.TryGetValue<string>(out var text) &&
                !string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return null;
    }

    private static DateTimeOffset? TryGetJsonDateTimeOffset(JsonObject node, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (node[propertyName] is not JsonValue value)
            {
                continue;
            }

            if (value.TryGetValue<DateTimeOffset>(out var timestamp))
            {
                return timestamp;
            }

            if (value.TryGetValue<string>(out var text) &&
                DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out timestamp))
            {
                return timestamp;
            }
        }

        return null;
    }

    private static double? TryGetJsonDouble(JsonObject node, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (node[propertyName] is not JsonValue value)
            {
                continue;
            }

            if (value.TryGetValue<double>(out var number))
            {
                return number;
            }

            if (value.TryGetValue<string>(out var text) &&
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            {
                return number;
            }
        }

        return null;
    }

    private static bool TryParseJsonEnum<TEnum>(JsonObject node, out TEnum value, params string[] propertyNames)
        where TEnum : struct, Enum
    {
        foreach (var propertyName in propertyNames)
        {
            if (node[propertyName] is not JsonValue jsonValue)
            {
                continue;
            }

            if (jsonValue.TryGetValue<string>(out var text) &&
                Enum.TryParse<TEnum>(text, ignoreCase: true, out value))
            {
                return true;
            }

            if (jsonValue.TryGetValue<int>(out var numericValue) &&
                Enum.IsDefined(typeof(TEnum), numericValue))
            {
                value = (TEnum)Enum.ToObject(typeof(TEnum), numericValue);
                return true;
            }
        }

        value = default;
        return false;
    }

    private async Task UpdateManifestTitleAsync(
        string? workDir,
        string existingStem,
        string newTitle,
        CancellationToken cancellationToken)
    {
        await UpdateManifestAsync(
            workDir,
            existingStem,
            manifest => manifest with
            {
                DetectedTitle = newTitle,
            },
            cancellationToken);
    }

    private async Task UpdateManifestAsync(
        string? workDir,
        string existingStem,
        Func<MeetingSessionManifest, MeetingSessionManifest> update,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
        {
            return;
        }

        var manifestStore = new SessionManifestStore(_pathBuilder);
        foreach (var manifestPath in Directory.EnumerateFiles(workDir, "manifest.json", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();

            MeetingSessionManifest manifest;
            try
            {
                manifest = await manifestStore.LoadAsync(manifestPath, cancellationToken);
            }
            catch
            {
                continue;
            }

            var currentTitle = string.IsNullOrWhiteSpace(manifest.DetectedTitle) ? manifest.SessionId : manifest.DetectedTitle;
            var manifestStem = ResolveManifestStem(manifest, currentTitle);
            if (!string.Equals(manifestStem, existingStem, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var updatedManifest = update(manifest);
            if (ReferenceEquals(updatedManifest, manifest) || updatedManifest == manifest)
            {
                return;
            }

            await manifestStore.SaveAsync(updatedManifest, manifestPath, cancellationToken);
            return;
        }
    }

    private sealed class MeetingOutputMutableRecord
    {
        public MeetingOutputMutableRecord(string stem)
        {
            Stem = stem;
        }

        public string Stem { get; }

        public string? AudioPath { get; set; }

        public string? MarkdownPath { get; set; }

        public string? JsonPath { get; set; }

        public string? ReadyMarkerPath { get; set; }
    }

    private static IReadOnlyList<MeetingAttendee> NormalizeAttendees(IReadOnlyList<MeetingAttendee>? attendees)
    {
        if (attendees is null || attendees.Count == 0)
        {
            return Array.Empty<MeetingAttendee>();
        }

        var merged = new List<(string Name, List<MeetingAttendeeSource> Sources)>();
        foreach (var attendee in attendees)
        {
            if (string.IsNullOrWhiteSpace(attendee.Name))
            {
                continue;
            }

            var normalizedName = MeetingMetadataNameMatcher.NormalizeDisplayName(attendee.Name);
            var existingIndex = merged.FindIndex(existing =>
                MeetingMetadataNameMatcher.AreReasonableMatch(existing.Name, normalizedName));
            if (existingIndex < 0)
            {
                var newSources = attendee.Sources.Distinct().ToList();
                if (newSources.Count == 0)
                {
                    newSources.Add(MeetingAttendeeSource.Unknown);
                }

                merged.Add((normalizedName, newSources));
                continue;
            }

            var existing = merged[existingIndex];
            var preferredName = MeetingMetadataNameMatcher.ChoosePreferredDisplayName(existing.Name, normalizedName);
            var existingSources = existing.Sources;
            foreach (var source in attendee.Sources.Distinct())
            {
                if (!existingSources.Contains(source))
                {
                    existingSources.Add(source);
                }
            }

            if (existingSources.Count == 0)
            {
                existingSources.Add(MeetingAttendeeSource.Unknown);
            }

            merged[existingIndex] = (preferredName, existingSources);
        }

        return merged
            .Select(item => new MeetingAttendee(item.Name, item.Sources.ToArray()))
            .ToArray();
    }

    private static IReadOnlyList<string> NormalizeKeyAttendees(IReadOnlyList<string>? keyAttendees)
    {
        return MeetingMetadataNameMatcher.MergeNames(keyAttendees, Array.Empty<string>());
    }

    private static bool AreEquivalent(
        IReadOnlyList<MeetingAttendee> left,
        IReadOnlyList<MeetingAttendee> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            if (!string.Equals(left[index].Name, right[index].Name, StringComparison.Ordinal) ||
                !left[index].Sources.SequenceEqual(right[index].Sources))
            {
                return false;
            }
        }

        return true;
    }

    private static string? NormalizeOptionalMetadataValue(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? null
            : value.Trim();
    }

    private static JsonArray BuildKeyAttendeesJsonArray(IReadOnlyList<string> keyAttendees)
    {
        var array = new JsonArray();
        foreach (var attendee in NormalizeKeyAttendees(keyAttendees))
        {
            array.Add(attendee);
        }

        return array;
    }

    private static DetectedAudioSource? NormalizeDetectedAudioSource(DetectedAudioSource? audioSource)
    {
        if (audioSource is null)
        {
            return null;
        }

        var appName = NormalizeOptionalMetadataValue(audioSource.AppName);
        if (string.IsNullOrWhiteSpace(appName))
        {
            return null;
        }

        return audioSource with
        {
            AppName = appName,
            WindowTitle = NormalizeOptionalMetadataValue(audioSource.WindowTitle),
            BrowserTabTitle = NormalizeOptionalMetadataValue(audioSource.BrowserTabTitle),
        };
    }

    private sealed record ManifestInfo(
        string Title,
        string ManifestPath,
        SessionState State,
        DateTimeOffset StartedAtUtc,
        DateTimeOffset? EndedAtUtc,
        string? ProjectName,
        IReadOnlyList<string> KeyAttendees,
        IReadOnlyList<MeetingAttendee> Attendees,
        MeetingProcessingMetadata? ProcessingMetadata,
        DetectedAudioSource? DetectedAudioSource,
        IReadOnlyList<CaptureTimelineEntry> CaptureTimeline,
        IReadOnlyList<LoopbackCaptureSegment> LoopbackCaptureSegments,
        bool IsImportedSource,
        MeetingOrigin Origin,
        StageExecutionState TranscriptionStage,
        MeetingRecommendationAvailability RecoverySource,
        string?[] ProcessorSourcePaths,
        bool IsPartialRecovery,
        bool HasUsablePriorTranscript,
        IReadOnlyList<PartialAudioRecoveryPart> RecoveryParts,
        bool IsSegmentedCapture);

    private sealed record JsonTranscriptMetadata(
        string? Title,
        IReadOnlyList<MeetingAttendee> Attendees,
        string? TranscriptionModelFileName,
        string? ProjectName,
        IReadOnlyList<string> KeyAttendees,
        bool HasSpeakerLabels,
        bool HasSuspiciousSpeakerLabels,
        DetectedAudioSource? DetectedAudioSource,
        bool IsPartialRecovery,
        bool IsSegmentedCapture,
        bool TranscriptWithoutAudio,
        string? TranscriptRecoveryNote);

    private readonly record struct SpeakerLabelDistributionStats(int SegmentCount, int WordCount)
    {
        public static SpeakerLabelDistributionStats Empty { get; } = new(0, 0);

        public bool IsFragment => SegmentCount <= 2 || WordCount <= 20;

        public SpeakerLabelDistributionStats AddSegment(int wordCount)
        {
            return new SpeakerLabelDistributionStats(SegmentCount + 1, WordCount + Math.Max(0, wordCount));
        }
    }

    private readonly record struct StemInfo(DateTimeOffset StartedAtUtc, MeetingPlatform Platform, string TitleSlug);

    private readonly record struct RenamePair(string SourcePath, string DestinationPath);

    private static MeetingPlatform ResolveMergedPlatform(IReadOnlyList<MeetingOutputRecord> records)
    {
        var distinctPlatforms = records
            .Select(record => record.Platform)
            .Where(platform => platform != MeetingPlatform.Unknown)
            .Distinct()
            .ToArray();

        return distinctPlatforms.Length == 1
            ? distinctPlatforms[0]
            : MeetingPlatform.Manual;
    }

    private static string? GetMergedProjectName(IReadOnlyList<MeetingOutputRecord> records)
    {
        var distinctProjectNames = records
            .Select(record => NormalizeOptionalMetadataValue(record.ProjectName))
            .Where(projectName => !string.IsNullOrWhiteSpace(projectName))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return distinctProjectNames.Length == 1
            ? distinctProjectNames[0]
            : null;
    }

    private static string? GetTemporaryPath(
        string? sourcePath,
        IReadOnlyDictionary<string, string> temporaryPaths)
    {
        return !string.IsNullOrWhiteSpace(sourcePath) && temporaryPaths.TryGetValue(sourcePath, out var temporaryPath)
            ? temporaryPath
            : sourcePath;
    }

    private static void TryDeleteArtifactTransactionFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // A failed cleanup leaves a uniquely named local recovery artifact, never a partial target write.
        }
    }

    private sealed record SpeakerArtifactTransactionFile(
        string SourcePath,
        string TempPath,
        string BackupPath);
}

public sealed record MeetingOutputRecord(
    string Stem,
    string Title,
    DateTimeOffset StartedAtUtc,
    MeetingPlatform Platform,
    TimeSpan? Duration,
    string? AudioPath,
    string? MarkdownPath,
    string? JsonPath,
    string? ReadyMarkerPath,
    string? ManifestPath,
    SessionState? ManifestState,
    IReadOnlyList<MeetingAttendee> Attendees,
    bool HasSpeakerLabels,
    string? TranscriptionModelFileName,
    string? ProjectName = null,
    DetectedAudioSource? DetectedAudioSource = null,
    IReadOnlyList<string>? KeyAttendees = null,
    IReadOnlyList<CaptureTimelineEntry>? CaptureTimeline = null,
    IReadOnlyList<LoopbackCaptureSegment>? LoopbackCaptureSegments = null,
    bool HasSuspiciousSpeakerLabels = false,
    MeetingOrigin? Origin = null,
    MeetingRecommendationAvailability RecoverySource = MeetingRecommendationAvailability.Unknown,
    StageExecutionState? TranscriptionStage = null,
    MeetingRecommendationAvailability PublishedTranscript = MeetingRecommendationAvailability.Unknown,
    bool? RecoveryInputsWithinConfiguredFolders = null,
    bool IsPartialRecovery = false,
    bool HasUsablePriorTranscript = false,
    bool RecoveredTranscriptWithoutAudio = false,
    string? TranscriptRecoveryNote = null,
    bool IsSegmentedCapture = false);

public sealed record MergedMeetingResult(
    string ManifestPath,
    string ExpectedStem,
    string Title);

public sealed record SplitMeetingResult(
    string FirstManifestPath,
    string FirstExpectedStem,
    string FirstTitle,
    string SecondManifestPath,
    string SecondExpectedStem,
    string SecondTitle,
    TimeSpan SplitPoint);
