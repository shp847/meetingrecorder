using MeetingRecorder.Core.Services;
using NAudio.Wave;

namespace MeetingRecorder.Core.Tests;

public sealed class FilePublishServiceTests
{
    [Fact]
    public async Task AutomaticRecovery_DoesNotOverwriteAnExistingTranscriptOrMarker()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audio = Path.Combine(root, "audio");
        var transcripts = Path.Combine(root, "transcripts");
        var sidecars = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcripts);
        Directory.CreateDirectory(audio);
        Directory.CreateDirectory(sidecars);
        var existing = Path.Combine(transcripts, "meeting.md");
        var marker = Path.Combine(sidecars, "meeting.ready");
        await File.WriteAllTextAsync(existing, "user-edited transcript");
        await File.WriteAllTextAsync(marker, "original marker");
        var service = new FilePublishService();

        await Assert.ThrowsAsync<IOException>(() => service.PublishAsync("unused.wav", "unused.md", "unused.json",
            audio, transcripts, "meeting", protectExisting: true));
        Assert.Equal("user-edited transcript", await File.ReadAllTextAsync(existing));
        Assert.Equal("original marker", await File.ReadAllTextAsync(marker));
    }

    [Fact]
    public async Task AutomaticRecovery_DoesNotOverwriteExistingAudio()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var existing = Path.Combine(root, "meeting.wav");
        await File.WriteAllTextAsync(existing, "original audio");
        var result = await new FilePublishService().PublishAudioAsync("unrelated-source.wav", root, "meeting", protectExisting: true);
        Assert.Equal(existing, result);
        Assert.Equal("original audio", await File.ReadAllTextAsync(existing));
    }

    [Fact]
    public async Task PublishEnrichment_PreservesExistingSummaryInBothTranscriptFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        var jsonDir = ArtifactPathBuilder.BuildTranscriptSidecarRoot(transcriptDir);
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(jsonDir);
        await File.WriteAllTextAsync(Path.Combine(audioDir, "meeting.wav"), "audio");
        await File.WriteAllTextAsync(Path.Combine(transcriptDir, "meeting.md"), "# Meeting\n\n## Summary\n\nOriginal summary\n\n## Transcript\nold");
        await File.WriteAllTextAsync(Path.Combine(jsonDir, "meeting.json"), "{\"summary\":{\"overview\":\"Original summary\"},\"summarizationStatus\":{\"state\":\"Succeeded\"}}");
        await File.WriteAllTextAsync(Path.Combine(jsonDir, "meeting.ready"), "ready");
        var markdown = Path.Combine(root, "next.md");
        var json = Path.Combine(root, "next.json");
        await File.WriteAllTextAsync(markdown, "# Meeting\n\n## Transcript\nnew");
        await File.WriteAllTextAsync(json, "{\"summary\":null,\"segments\":[]}");

        await new FilePublishService().PublishEnrichmentAsync(markdown, json, audioDir, transcriptDir, "meeting");

        Assert.Contains("Original summary", await File.ReadAllTextAsync(Path.Combine(transcriptDir, "meeting.md")));
        Assert.Contains("Original summary", await File.ReadAllTextAsync(Path.Combine(jsonDir, "meeting.json")));
        Assert.Contains("new", await File.ReadAllTextAsync(Path.Combine(transcriptDir, "meeting.md")));
    }

    [Fact]
    public async Task PublishAudioAsync_Normalizes_Published_Wav_To_Speech_Optimized_Format()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(root, "source");
        var audioDir = Path.Combine(root, "audio");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(audioDir);

        var sourcePath = Path.Combine(sourceDir, "source.wav");
        CreateFloatWave(sourcePath, TimeSpan.FromSeconds(1), sampleRate: 48_000, channels: 2);

        var service = new FilePublishService();

        var publishedPath = await service.PublishAudioAsync(sourcePath, audioDir, "2026-03-16_004645_teams_test-call-3");

        Assert.True(File.Exists(publishedPath));
        Assert.Equal(".wav", Path.GetExtension(publishedPath));

        using var publishedReader = new WaveFileReader(publishedPath);
        Assert.Equal(WaveFormatEncoding.Pcm, publishedReader.WaveFormat.Encoding);
        Assert.Equal(16_000, publishedReader.WaveFormat.SampleRate);
        Assert.Equal(1, publishedReader.WaveFormat.Channels);
        Assert.Equal(16, publishedReader.WaveFormat.BitsPerSample);

        var sourceSize = new FileInfo(sourcePath).Length;
        var publishedSize = new FileInfo(publishedPath).Length;
        Assert.True(publishedSize < sourceSize, $"Expected published audio to be smaller than source. Source={sourceSize}, published={publishedSize}.");
    }

    [Fact]
    public async Task PublishAudioAsync_Returns_Existing_Path_When_Source_Already_Is_The_Destination()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audioDir = Path.Combine(root, "audio");
        Directory.CreateDirectory(audioDir);
        var audioPath = Path.Combine(audioDir, "2026-03-16_004645_teams_test-call-3.wav");
        await File.WriteAllTextAsync(audioPath, "audio");

        var service = new FilePublishService();

        var publishedPath = await service.PublishAudioAsync(audioPath, audioDir, "2026-03-16_004645_teams_test-call-3");

        Assert.Equal(audioPath, publishedPath);
        Assert.True(File.Exists(audioPath));
    }

    [Fact]
    public async Task PublishAsync_Publishes_Json_And_Ready_Into_Json_Subfolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(root, "source");
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);

        var sourceAudioPath = Path.Combine(sourceDir, "source.wav");
        var sourceMarkdownPath = Path.Combine(sourceDir, "source.md");
        var sourceJsonPath = Path.Combine(sourceDir, "source.json");
        CreateFloatWave(sourceAudioPath, TimeSpan.FromSeconds(1), sampleRate: 48_000, channels: 2);
        await File.WriteAllTextAsync(sourceMarkdownPath, "# Example");
        await File.WriteAllTextAsync(sourceJsonPath, "{ \"Title\": \"Example\" }");

        var service = new FilePublishService();

        var published = await service.PublishAsync(
            sourceAudioPath,
            sourceMarkdownPath,
            sourceJsonPath,
            audioDir,
            transcriptDir,
            "2026-03-19_143250_teams_example");

        Assert.Equal(Path.Combine(transcriptDir, "2026-03-19_143250_teams_example.md"), published.MarkdownPath);
        Assert.Equal(Path.Combine(transcriptDir, "json", "2026-03-19_143250_teams_example.json"), published.JsonPath);
        Assert.Equal(Path.Combine(transcriptDir, "json", "2026-03-19_143250_teams_example.ready"), published.ReadyMarkerPath);
        Assert.True(File.Exists(published.MarkdownPath));
        Assert.True(File.Exists(published.JsonPath));
        Assert.True(File.Exists(published.ReadyMarkerPath));
    }

    [Fact]
    public async Task PublishAsync_Removes_A_Prior_Ready_Marker_When_Replacement_Fails()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(root, "source");
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        Directory.CreateDirectory(sourceDir);
        var audioPath = Path.Combine(sourceDir, "source.wav");
        var jsonPath = Path.Combine(sourceDir, "source.json");
        CreateFloatWave(audioPath, TimeSpan.FromSeconds(1), 16_000, 1);
        await File.WriteAllTextAsync(jsonPath, "{}");
        const string stem = "2026-03-19_143250_teams_example";
        var readyPath = Path.Combine(transcriptDir, "json", $"{stem}.ready");
        Directory.CreateDirectory(Path.GetDirectoryName(readyPath)!);
        await File.WriteAllTextAsync(readyPath, "stale-ready");

        await Assert.ThrowsAsync<FileNotFoundException>(() => new FilePublishService().PublishAsync(
            audioPath,
            Path.Combine(sourceDir, "missing.md"),
            jsonPath,
            audioDir,
            transcriptDir,
            stem));

        Assert.False(File.Exists(readyPath));
    }

    [Fact]
    public async Task PublishEnrichmentAsync_Replaces_Only_Existing_Sidecars_And_Retains_The_Ready_Marker()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(root, "source");
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(audioDir);
        Directory.CreateDirectory(transcriptDir);
        var stem = "2026-03-19_143250_teams_example";
        var audioPath = Path.Combine(sourceDir, "source.wav");
        var initialMarkdownPath = Path.Combine(sourceDir, "initial.md");
        var initialJsonPath = Path.Combine(sourceDir, "initial.json");
        var enrichmentMarkdownPath = Path.Combine(sourceDir, "enrichment.md");
        var enrichmentJsonPath = Path.Combine(sourceDir, "enrichment.json");
        CreateFloatWave(audioPath, TimeSpan.FromSeconds(1), sampleRate: 48_000, channels: 2);
        await File.WriteAllTextAsync(initialMarkdownPath, "initial markdown");
        await File.WriteAllTextAsync(initialJsonPath, "{\"revision\":\"initial\"}");
        await File.WriteAllTextAsync(enrichmentMarkdownPath, "enriched markdown");
        await File.WriteAllTextAsync(enrichmentJsonPath, "{\"revision\":\"enriched\"}");
        var service = new FilePublishService();

        var initial = await service.PublishAsync(
            audioPath,
            initialMarkdownPath,
            initialJsonPath,
            audioDir,
            transcriptDir,
            stem);
        var readyBefore = await File.ReadAllTextAsync(initial.ReadyMarkerPath);
        var enriched = await service.PublishEnrichmentAsync(
            enrichmentMarkdownPath,
            enrichmentJsonPath,
            audioDir,
            transcriptDir,
            stem);

        Assert.Equal(initial.AudioPath, enriched.AudioPath);
        Assert.Equal(initial.ReadyMarkerPath, enriched.ReadyMarkerPath);
        Assert.Equal(readyBefore, await File.ReadAllTextAsync(enriched.ReadyMarkerPath));
        Assert.Equal("enriched markdown", await File.ReadAllTextAsync(enriched.MarkdownPath));
        Assert.Equal("{\"revision\":\"enriched\"}", await File.ReadAllTextAsync(enriched.JsonPath));
    }

    [Fact]
    public async Task PublishAsync_Retains_Previous_Paragraph_Override_As_NonApplying_Audit()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(root, "source");
        var audioDir = Path.Combine(root, "audio");
        var transcriptDir = Path.Combine(root, "transcripts");
        Directory.CreateDirectory(sourceDir);
        var audioPath = Path.Combine(sourceDir, "source.wav");
        var markdownPath = Path.Combine(sourceDir, "source.md");
        var jsonPath = Path.Combine(sourceDir, "source.json");
        CreateFloatWave(audioPath, TimeSpan.FromSeconds(1), 16_000, 1);
        await File.WriteAllTextAsync(markdownPath, "# First");
        await File.WriteAllTextAsync(jsonPath, """{ "segments":[], "speakerAttributionOverrides":[{"id":"override-1"}], "manualTranscriptSplits":[{"id":"split-1"}], "speakerSelectionCorrections":[{"id":"selection-1","splitIds":["split-1"],"overrideIds":["override-1"]}] }""");
        var service = new FilePublishService();
        var first = await service.PublishAsync(audioPath, markdownPath, jsonPath, audioDir, transcriptDir, "2026-03-19_143250_teams_example");

        await File.WriteAllTextAsync(markdownPath, "# Reprocessed");
        await File.WriteAllTextAsync(jsonPath, """{ "segments":[] }""");
        var reprocessed = await service.PublishAsync(audioPath, markdownPath, jsonPath, audioDir, transcriptDir, "2026-03-19_143250_teams_example");

        var publishedJson = await File.ReadAllTextAsync(reprocessed.JsonPath);
        Assert.Contains("priorSegmentAttributionOverrides", publishedJson, StringComparison.Ordinal);
        Assert.Contains("override-1", publishedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"speakerAttributionOverrides\"", publishedJson, StringComparison.Ordinal);
        Assert.Contains("priorTranscriptSplits", publishedJson, StringComparison.Ordinal);
        Assert.Contains("priorSpeakerSelectionCorrections", publishedJson, StringComparison.Ordinal);
        Assert.Contains("selection-1", publishedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"speakerSelectionCorrections\"", publishedJson, StringComparison.Ordinal);
        Assert.Equal(first.ReadyMarkerPath, reprocessed.ReadyMarkerPath);
    }

    private static void CreateFloatWave(string path, TimeSpan duration, int sampleRate, int channels)
    {
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels));
        var totalSamples = (int)(sampleRate * duration.TotalSeconds * channels);
        var samples = Enumerable.Repeat(0.1f, totalSamples).ToArray();
        writer.WriteSamples(samples, 0, samples.Length);
    }
}
