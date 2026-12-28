using System.Text;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CaptureRecoveryTextWriterTests
{
    [Fact]
    public async Task CanWriteAPlaylistWithoutAByteOrderMark()
    {
        var root = NewRoot();
        try
        {
            var destination = Path.Combine(root, "playlist.m3u");
            await CaptureRecoveryTextWriter.WriteAsync(destination, "#EXTM3U\r\n", () => { }, CancellationToken.None, emitBom: false);
            Assert.Equal(Encoding.UTF8.GetBytes("#EXTM3U\r\n"), await File.ReadAllBytesAsync(destination));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task WritesAnEmptyTranscriptAtItsExactEncodedSize()
    {
        var root = NewRoot();
        try
        {
            var destination = Path.Combine(root, "transcript.md");
            await CaptureRecoveryTextWriter.WriteAsync(destination, "", () => { }, CancellationToken.None, 3);
            Assert.Equal("", await File.ReadAllTextAsync(destination));
            Assert.Equal(3, new FileInfo(destination).Length);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task RejectsInvalidUnicodeWithoutCreatingAFile()
    {
        var root = NewRoot();
        try
        {
            var destination = Path.Combine(root, "transcript.md");
            await Assert.ThrowsAsync<EncoderFallbackException>(() => CaptureRecoveryTextWriter.WriteAsync(
                destination, "\ud800", () => { }, CancellationToken.None));
            Assert.Empty(Directory.EnumerateFiles(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task WritesUtf8WithinExactByteLimitAcrossSurrogateBoundary()
    {
        var root = NewRoot();
        try
        {
            var destination = Path.Combine(root, "transcript.md");
            var content = new string('a', 32767) + "\U0001F642" + " synthetic";
            var encoding = new UTF8Encoding(true, true);
            var maximum = encoding.GetPreamble().Length + encoding.GetByteCount(content);
            await CaptureRecoveryTextWriter.WriteAsync(destination, content, () => { }, CancellationToken.None, maximum);
            Assert.Equal(content, await File.ReadAllTextAsync(destination));
            Assert.Equal(maximum, new FileInfo(destination).Length);
            Assert.Single(Directory.EnumerateFiles(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task RejectsEncodedSizeOverLimitBeforeCreatingAFile()
    {
        var root = NewRoot();
        try
        {
            var destination = Path.Combine(root, "transcript.md");
            await Assert.ThrowsAsync<InvalidDataException>(() => CaptureRecoveryTextWriter.WriteAsync(
                destination, "\u00e9", () => { }, CancellationToken.None, 4));
            Assert.Empty(Directory.EnumerateFiles(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ExistingTranscriptIsNeverReplaced()
    {
        var root = NewRoot();
        try
        {
            var destination = Path.Combine(root, "transcript.md");
            await File.WriteAllTextAsync(destination, "existing transcript");
            await Assert.ThrowsAsync<IOException>(() => CaptureRecoveryTextWriter.WriteAsync(
                destination, "new transcript", () => { }, CancellationToken.None));
            Assert.Equal("existing transcript", await File.ReadAllTextAsync(destination));
            Assert.Single(Directory.EnumerateFiles(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task StoragePressureRetiresOnlyOwnedTemporary()
    {
        var root = NewRoot();
        try
        {
            var destination = Path.Combine(root, "transcript.md");
            var unrelated = Path.Combine(root, "other.md");
            await File.WriteAllTextAsync(unrelated, "keep");
            var calls = 0;
            await Assert.ThrowsAsync<IOException>(() => CaptureRecoveryTextWriter.WriteAsync(
                destination, new string('x', 100000), () => { if (++calls == 3) throw new IOException("Synthetic disk pressure."); }, CancellationToken.None));
            Assert.False(File.Exists(destination));
            Assert.Equal("keep", await File.ReadAllTextAsync(unrelated));
            Assert.Single(Directory.EnumerateFiles(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}
