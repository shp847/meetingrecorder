using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;
using MeetingRecorder.App;

namespace MeetingRecorder.Core.Tests;

public sealed class SplitMeetingProtectionTests
{
    [Fact]
    public void SplitPlaybackUsesOrderedPlaylistEvenWhenItIsMissing()
    {
        var audioRoot = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var audio = Path.Combine(audioRoot, "meeting.wav");
        var meeting = new MeetingOutputRecord("meeting", "Meeting", DateTimeOffset.UtcNow, MeetingPlatform.Teams,
            TimeSpan.Zero, audio, null, null, null, null, null, Array.Empty<MeetingAttendee>(), false, null,
            IsSegmentedCapture: true);

        var playback = MainWindow.ResolveMeetingAudioPlaybackPath(meeting, audioRoot);

        Assert.Equal(Path.Combine(audioRoot, "meeting recovered portions", "Play recording.m3u"), playback);
        Assert.Equal(audio, MainWindow.ResolveMeetingAudioPlaybackPath(meeting with { IsSegmentedCapture = false }, audioRoot));
    }

    [Fact]
    public async Task SingleAudioActionsKeepEverySplitArtifact()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var audio = Path.Combine(root, "meeting.wav");
            var transcript = Path.Combine(root, "meeting.md");
            var part = Path.Combine(root, "part-0001.wav");
            await File.WriteAllTextAsync(audio, "playback");
            await File.WriteAllTextAsync(transcript, "transcript");
            await File.WriteAllTextAsync(part, "audio part");
            var meeting = new MeetingOutputRecord("meeting", "Meeting", DateTimeOffset.UtcNow, MeetingPlatform.Teams,
                TimeSpan.Zero, audio, transcript, null, null, null, null, Array.Empty<MeetingAttendee>(), false, null,
                IsSegmentedCapture: true);
            var builder = new ArtifactPathBuilder();
            var service = new MeetingCleanupExecutionService(builder, new MeetingOutputCatalogService(builder));

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await service.ArchiveMeetingAsync(meeting, root, "archive"));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await service.DeleteMeetingPermanentlyAsync(meeting));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.MergeMeetingsAsync(
                meeting, meeting, "Merged", root, root, Path.Combine(root, "archive")));

            Assert.Equal("playback", await File.ReadAllTextAsync(audio));
            Assert.Equal("transcript", await File.ReadAllTextAsync(transcript));
            Assert.Equal("audio part", await File.ReadAllTextAsync(part));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
