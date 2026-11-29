using MeetingRecorder.Core.Domain;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MeetingRecorder.Core.Services;

public sealed class TranscriptRenderer
{
    public string RenderMarkdown(MeetingSessionManifest manifest, IReadOnlyList<TranscriptSegment> segments)
    {
        return RenderMarkdown(manifest, segments, speakerLabelResolver: null);
    }

    public string RenderMarkdown(
        MeetingSessionManifest manifest,
        IReadOnlyList<TranscriptSegment> segments,
        Func<TranscriptSegment, string>? speakerLabelResolver)
    {
        var speakerCatalog = BuildSpeakerCatalog(manifest.ProcessingMetadata?.Speakers);
        var canonicalBySpeakerId = SpeakerClusterMergeResolver.BuildCanonicalMap(manifest.ProcessingMetadata?.SpeakerClusterMerges);
        var metadataLines = new List<string>
        {
            $"- Session ID: {manifest.SessionId}",
            $"- Platform: {manifest.Platform}",
            $"- Started (UTC): {manifest.StartedAtUtc:O}",
        };

        if (!string.IsNullOrWhiteSpace(manifest.ProjectName))
        {
            metadataLines.Add($"- Project: {manifest.ProjectName}");
        }

        if (manifest.KeyAttendees.Count > 0)
        {
            metadataLines.Add($"- Key Attendees: {string.Join(", ", manifest.KeyAttendees)}");
        }

        if (manifest.DetectedAudioSource is not null)
        {
            metadataLines.Add($"- Detected audio source: {BuildDetectedAudioSourceMarkdown(manifest.DetectedAudioSource)}");
        }

        if (!string.IsNullOrWhiteSpace(manifest.TranscriptRecoveryNote))
            metadataLines.Add($"- Recovery note: {manifest.TranscriptRecoveryNote}");
        if (manifest.PartialAudioRecovery is { } partial)
        {
            foreach (var gap in partial.Gaps)
            {
                var start = gap.Start is { } from ? from.ToString(@"hh\:mm\:ss") : "unknown";
                var end = gap.End is { } to ? to.ToString(@"hh\:mm\:ss") : "unknown";
                metadataLines.Add($"- Missing {gap.Track} portion {gap.Index + 1}: start {start}, end {end}.");
            }
        }

        var lines = new List<string>
        {
            $"# {manifest.DetectedTitle}",
            string.Empty,
        };
        lines.AddRange(metadataLines);
        lines.Add(string.Empty);
        if (ShouldRenderSummary(manifest))
        {
            AddSummaryMarkdown(lines, manifest.Summary!);
            lines.Add(string.Empty);
        }

        lines.Add("## Transcript");
        lines.Add(string.Empty);

        if (segments.Any(segment => segment.RecoveryPart is not null))
        {
            foreach (var segment in segments)
            {
                var time = segment.RecoveryTimestampRelative
                    ? $"{segment.RecoveryPart} + {segment.Start:hh\\:mm\\:ss}"
                    : $"{segment.RecoveryPart} · {segment.Start:hh\\:mm\\:ss}";
                lines.Add($"[{time}] **{ResolveSpeakerLabel(segment, speakerCatalog, canonicalBySpeakerId)}:** {segment.Text}");
            }
            return string.Join(Environment.NewLine, lines);
        }

        var paragraphs = TranscriptParagraphBuilder.Build(
            segments,
            segment => speakerLabelResolver?.Invoke(segment) ?? ResolveSpeakerLabel(segment, speakerCatalog, canonicalBySpeakerId));
        foreach (var paragraph in paragraphs)
        {
            lines.Add($"[{paragraph.Start:hh\\:mm\\:ss} - {paragraph.End:hh\\:mm\\:ss}] **{paragraph.SpeakerLabel}:** {paragraph.Text}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    public string RenderJson(MeetingSessionManifest manifest, IReadOnlyList<TranscriptSegment> segments)
    {
        var speakerCatalog = BuildSpeakerCatalog(manifest.ProcessingMetadata?.Speakers);
        var canonicalBySpeakerId = SpeakerClusterMergeResolver.BuildCanonicalMap(manifest.ProcessingMetadata?.SpeakerClusterMerges);
        var payload = new TranscriptDocument(
            manifest.SessionId,
            manifest.Platform.ToString(),
            manifest.DetectedTitle,
            manifest.StartedAtUtc,
            manifest.EndedAtUtc,
            manifest.ProjectName,
            manifest.KeyAttendees,
            manifest.DetectedAudioSource,
            manifest.TranscriptionStatus,
            manifest.DiarizationStatus,
            manifest.SummarizationStatus,
            ShouldRenderSummary(manifest) ? BuildTranscriptSummary(manifest.Summary!) : null,
            manifest.PublishStatus,
            manifest.Attendees,
            manifest.ProcessingMetadata?.TranscriptionModelFileName,
            manifest.ProcessingMetadata?.HasSpeakerLabels ?? segments.Any(segment =>
                !string.IsNullOrWhiteSpace(segment.SpeakerId) ||
                !string.IsNullOrWhiteSpace(segment.SpeakerLabel)),
            manifest.ProcessingMetadata?.Speakers ?? Array.Empty<SpeakerIdentity>(),
            manifest.ProcessingMetadata?.SpeakerTurns ?? Array.Empty<SpeakerTurn>(),
            manifest.ProcessingMetadata?.DiarizationMetadata,
            manifest.ProcessingMetadata?.SpeakerClusterMerges ?? Array.Empty<SpeakerClusterMergeMetadata>(),
            manifest.TranscriptRecoveryNote,
            manifest.PartialAudioRecovery,
            segments.Select((segment, index) => new TranscriptDocumentSegment(
                segment.Start,
                segment.End,
                segment.SpeakerId,
                ResolveSpeakerLabel(segment, speakerCatalog, canonicalBySpeakerId),
                segment.SpeakerLabel,
                segment.Text,
                ResolveSegmentId(segment, index),
                segment.RecoveryPart,
                segment.RecoveryTimestampRelative)).ToArray());

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
        });
    }

    private sealed record TranscriptDocument(
        string SessionId,
        string Platform,
        string Title,
        DateTimeOffset StartedAtUtc,
        DateTimeOffset? EndedAtUtc,
        [property: JsonPropertyName("projectName")] string? ProjectName,
        [property: JsonPropertyName("keyAttendees")] IReadOnlyList<string> KeyAttendees,
        [property: JsonPropertyName("detectedAudioSource")] DetectedAudioSource? DetectedAudioSource,
        ProcessingStageStatus TranscriptionStatus,
        ProcessingStageStatus DiarizationStatus,
        [property: JsonPropertyName("summarizationStatus")] ProcessingStageStatus SummarizationStatus,
        [property: JsonPropertyName("summary")] TranscriptDocumentSummary? Summary,
        ProcessingStageStatus PublishStatus,
        [property: JsonPropertyName("attendees")] IReadOnlyList<MeetingAttendee> Attendees,
        [property: JsonPropertyName("transcriptionModelFileName")] string? TranscriptionModelFileName,
        [property: JsonPropertyName("hasSpeakerLabels")] bool HasSpeakerLabels,
        [property: JsonPropertyName("speakers")] IReadOnlyList<SpeakerIdentity> Speakers,
        [property: JsonPropertyName("speakerTurns")] IReadOnlyList<SpeakerTurn> SpeakerTurns,
        [property: JsonPropertyName("diarizationMetadata")] DiarizationMetadata? DiarizationMetadata,
        [property: JsonPropertyName("speakerClusterMerges")] IReadOnlyList<SpeakerClusterMergeMetadata> SpeakerClusterMerges,
        [property: JsonPropertyName("transcriptRecoveryNote")] string? TranscriptRecoveryNote,
        [property: JsonPropertyName("partialAudioRecovery")] PartialAudioRecoveryInfo? PartialAudioRecovery,
        [property: JsonPropertyName("segments")] IReadOnlyList<TranscriptDocumentSegment> Segments);

    private sealed record TranscriptDocumentSegment(
        [property: JsonPropertyName("start")] TimeSpan Start,
        [property: JsonPropertyName("end")] TimeSpan End,
        [property: JsonPropertyName("speakerId")] string? SpeakerId,
        [property: JsonPropertyName("speakerLabel")] string? SpeakerLabel,
        [property: JsonPropertyName("displaySpeakerLabel")] string? DisplaySpeakerLabel,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("segmentId")] string SegmentId,
        [property: JsonPropertyName("recoveryPart")] string? RecoveryPart,
        [property: JsonPropertyName("recoveryTimestampRelative")] bool RecoveryTimestampRelative);

    private static string ResolveSegmentId(TranscriptSegment segment, int index)
    {
        if (!string.IsNullOrWhiteSpace(segment.SegmentId))
        {
            return segment.SegmentId.Trim();
        }

        var identity = string.Join("\n", index, segment.Start.Ticks, segment.End.Ticks, segment.SpeakerId ?? string.Empty, segment.Text);
        return "seg_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16].ToLowerInvariant();
    }

    private sealed record TranscriptDocumentSummary(
        [property: JsonPropertyName("overview")] string Overview,
        [property: JsonPropertyName("keyPoints")] IReadOnlyList<string> KeyPoints,
        [property: JsonPropertyName("decisions")] IReadOnlyList<string> Decisions,
        [property: JsonPropertyName("actionItems")] IReadOnlyList<TranscriptDocumentSummaryActionItem> ActionItems,
        [property: JsonPropertyName("risksAndOpenQuestions")] IReadOnlyList<string> RisksAndOpenQuestions,
        [property: JsonPropertyName("provider")] TranscriptDocumentSummaryProvider Provider,
        [property: JsonPropertyName("generatedAtUtc")] DateTimeOffset GeneratedAtUtc,
        [property: JsonPropertyName("transcriptFingerprint")] string TranscriptFingerprint);

    private sealed record TranscriptDocumentSummaryActionItem(
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("owner")] string? Owner,
        [property: JsonPropertyName("dueDateText")] string? DueDateText);

    private sealed record TranscriptDocumentSummaryProvider(
        [property: JsonPropertyName("providerKind")] string ProviderKind,
        [property: JsonPropertyName("providerName")] string ProviderName,
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("fallbackUsed")] bool FallbackUsed,
        [property: JsonPropertyName("modelProxyRouting")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        TranscriptDocumentModelProxyRouting? ModelProxyRouting);

    private sealed record TranscriptDocumentModelProxyRouting(
        [property: JsonPropertyName("requestId")] string? RequestId,
        [property: JsonPropertyName("requestedBackend")] string? RequestedBackend,
        [property: JsonPropertyName("effectiveBackend")] string? EffectiveBackend,
        [property: JsonPropertyName("webSearchBackend")] string? WebSearchBackend,
        [property: JsonPropertyName("appServerWebSearchSupported")] bool? AppServerWebSearchSupported,
        [property: JsonPropertyName("fallbackReason")] string? FallbackReason);

    private static bool ShouldRenderSummary(MeetingSessionManifest manifest)
    {
        return manifest.SummarizationStatus.State == StageExecutionState.Succeeded &&
               manifest.Summary is not null;
    }

    private static void AddSummaryMarkdown(ICollection<string> lines, MeetingSummary summary)
    {
        lines.Add("## Summary");
        lines.Add(string.Empty);
        lines.Add(summary.Overview);
        lines.Add(string.Empty);

        AddBulletSection(lines, "Key Points", summary.KeyPoints);
        AddBulletSection(lines, "Decisions", summary.Decisions);
        if (summary.ActionItems.Count > 0)
        {
            lines.Add("### Action Items");
            foreach (var actionItem in summary.ActionItems)
            {
                lines.Add($"- {BuildActionItemMarkdown(actionItem)}");
            }

            lines.Add(string.Empty);
        }

        AddBulletSection(lines, "Risks And Open Questions", summary.RisksAndOpenQuestions);
        lines.Add($"- Provider: {summary.Provider.ProviderName} ({summary.Provider.Model})");
        if (summary.Provider.FallbackUsed)
        {
            lines.Add("- Fallback used: Yes");
        }
    }

    private static void AddBulletSection(
        ICollection<string> lines,
        string title,
        IReadOnlyList<string> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        lines.Add($"### {title}");
        foreach (var item in items)
        {
            lines.Add($"- {item}");
        }

        lines.Add(string.Empty);
    }

    private static string BuildActionItemMarkdown(MeetingSummaryActionItem actionItem)
    {
        var parts = new List<string> { actionItem.Text };
        if (!string.IsNullOrWhiteSpace(actionItem.Owner))
        {
            parts.Add($"Owner: {actionItem.Owner}.");
        }

        if (!string.IsNullOrWhiteSpace(actionItem.DueDateText))
        {
            parts.Add($"Due: {actionItem.DueDateText}.");
        }

        return string.Join(" ", parts);
    }

    private static TranscriptDocumentSummary BuildTranscriptSummary(MeetingSummary summary)
    {
        return new TranscriptDocumentSummary(
            summary.Overview,
            summary.KeyPoints,
            summary.Decisions,
            summary.ActionItems.Select(actionItem => new TranscriptDocumentSummaryActionItem(
                actionItem.Text,
                actionItem.Owner,
                actionItem.DueDateText)).ToArray(),
            summary.RisksAndOpenQuestions,
            new TranscriptDocumentSummaryProvider(
                summary.Provider.ProviderKind.ToString(),
                summary.Provider.ProviderName,
                summary.Provider.Model,
                summary.Provider.FallbackUsed,
                BuildTranscriptModelProxyRouting(summary.Provider.ModelProxyRouting)),
            summary.GeneratedAtUtc,
            summary.TranscriptFingerprint);
    }

    private static TranscriptDocumentModelProxyRouting? BuildTranscriptModelProxyRouting(
        ModelProxyRoutingInfo? routingInfo)
    {
        return routingInfo is null
            ? null
            : new TranscriptDocumentModelProxyRouting(
                routingInfo.RequestId,
                routingInfo.RequestedBackend,
                routingInfo.EffectiveBackend,
                routingInfo.WebSearchBackend,
                routingInfo.AppServerWebSearchSupported,
                routingInfo.FallbackReason);
    }

    private static IReadOnlyDictionary<string, string> BuildSpeakerCatalog(IReadOnlyList<SpeakerIdentity>? speakers)
    {
        return speakers is null || speakers.Count == 0
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : speakers
                .Where(speaker => !string.IsNullOrWhiteSpace(speaker.Id) && !string.IsNullOrWhiteSpace(speaker.DisplayName))
                .GroupBy(speaker => speaker.Id, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last().DisplayName, StringComparer.Ordinal);
    }

    private static string ResolveSpeakerLabel(
        TranscriptSegment segment,
        IReadOnlyDictionary<string, string> speakerCatalog,
        IReadOnlyDictionary<string, string> canonicalBySpeakerId)
    {
        if (!string.IsNullOrWhiteSpace(segment.SpeakerId))
        {
            var effectiveSpeakerId = canonicalBySpeakerId.TryGetValue(segment.SpeakerId, out var canonicalSpeakerId)
                ? canonicalSpeakerId
                : segment.SpeakerId;
            if (speakerCatalog.TryGetValue(effectiveSpeakerId, out var effectiveDisplayName) &&
                !string.IsNullOrWhiteSpace(effectiveDisplayName))
            {
                return effectiveDisplayName;
            }
        }

        if (!string.IsNullOrWhiteSpace(segment.SpeakerLabel))
        {
            return segment.SpeakerLabel;
        }

        if (!string.IsNullOrWhiteSpace(segment.SpeakerId) &&
            speakerCatalog.TryGetValue(segment.SpeakerId, out var displayName) &&
            !string.IsNullOrWhiteSpace(displayName))
        {
            return displayName;
        }

        return "Speaker";
    }

    private static string BuildDetectedAudioSourceMarkdown(DetectedAudioSource audioSource)
    {
        var title = !string.IsNullOrWhiteSpace(audioSource.BrowserTabTitle)
            ? audioSource.BrowserTabTitle.Trim()
            : !string.IsNullOrWhiteSpace(audioSource.WindowTitle)
                ? audioSource.WindowTitle.Trim()
                : null;

        return string.IsNullOrWhiteSpace(title)
            ? audioSource.AppName
            : $"{audioSource.AppName} from '{title}'";
    }
}
