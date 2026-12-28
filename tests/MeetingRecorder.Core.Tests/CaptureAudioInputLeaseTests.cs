using System.ComponentModel;
using System.Runtime.InteropServices;
using MeetingRecorder.Core.Services;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Tests;

public sealed class CaptureAudioInputLeaseTests
{
    [Fact]
    public void HoldsInputsAgainstWritesAndRenamesUntilDisposed()
    {
        var root = NewRoot();
        try
        {
            var first = Path.Combine(root, "raw", "a.wav");
            var second = Path.Combine(root, "raw", "b.wav");
            File.WriteAllText(first, "synthetic first");
            File.WriteAllText(second, "synthetic second");
            using (var lease = CaptureAudioInputLease.Open(root, [first, second], () => { }, CancellationToken.None))
            {
                Assert.Equal(2, lease.Count);
                Assert.True(lease.IsCurrent());
                Assert.True(lease.TryGetSnapshot(first, out var snapshot));
                Assert.Equal(new FileInfo(first).Length, snapshot!.Length);
                Assert.ThrowsAny<IOException>(() => File.WriteAllText(first, "changed"));
                Assert.ThrowsAny<IOException>(() => File.Move(second, second + ".renamed"));
                Assert.Equal("synthetic first", File.ReadAllText(first));
            }
            File.WriteAllText(first, "after release");
            Assert.Equal("after release", File.ReadAllText(first));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void BusyOrCancelledAdmissionReleasesPreviouslyOpenedFiles()
    {
        var root = NewRoot();
        try
        {
            var first = Path.Combine(root, "raw", "a.wav");
            var second = Path.Combine(root, "raw", "b.wav");
            File.WriteAllText(first, "first");
            File.WriteAllText(second, "second");
            using (var writer = new FileStream(second, FileMode.Open, FileAccess.Write, FileShare.Read))
                Assert.ThrowsAny<IOException>(() => CaptureAudioInputLease.Open(root, [first, second], () => { }, CancellationToken.None));
            File.WriteAllText(first, "after busy");
            var checks = 0;
            Assert.Throws<OperationCanceledException>(() => CaptureAudioInputLease.Open(root, [first, second], () =>
            {
                if (++checks == 2) throw new OperationCanceledException();
            }, CancellationToken.None));
            File.WriteAllText(first, "after cancellation");
            Assert.Equal("after cancellation", File.ReadAllText(first));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void RejectsHardLinksAndPathsOutsideRawFolder()
    {
        var root = NewRoot();
        try
        {
            var original = Path.Combine(root, "raw", "original.wav");
            var linked = Path.Combine(root, "raw", "linked.wav");
            var outside = Path.Combine(root, "outside.wav");
            File.WriteAllText(original, "preserve");
            File.WriteAllText(outside, "outside");
            if (!CreateHardLink(linked, original, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
            Assert.ThrowsAny<IOException>(() => CaptureAudioInputLease.Open(root, [original], () => { }, CancellationToken.None));
            Assert.ThrowsAny<IOException>(() => CaptureAudioInputLease.Open(root, [outside], () => { }, CancellationToken.None));
            Assert.ThrowsAny<IOException>(() => CaptureAudioInputLease.Open(root, ["relative.wav"], () => { }, CancellationToken.None));
            Assert.Equal("preserve", File.ReadAllText(original));
            Assert.Equal("outside", File.ReadAllText(outside));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void RevisionBindsTimelineAndHeldFileMetadata()
    {
        var root = NewRoot();
        try
        {
            var first = Path.Combine(root, "raw", "a.wav");
            var second = Path.Combine(root, "raw", "b.wav");
            File.WriteAllText(first, "first");
            File.WriteAllText(second, "second");
            var start = DateTimeOffset.UtcNow.AddMinutes(-10);
            var manifest = new MeetingSessionManifest { SessionId = "synthetic", StartedAtUtc = start,
                EndedAtUtc = start.AddMinutes(2), RawChunkPaths = [first, second] };
            using var lease = CaptureAudioInputLease.Open(root, [first, second], () => { }, CancellationToken.None);
            var revision = lease.ComputeRevision(manifest);
            Assert.Equal(64, revision.Length);
            Assert.Equal(revision, lease.ComputeRevision(manifest));
            Assert.NotEqual(revision, lease.ComputeRevision(manifest with { EndedAtUtc = start.AddMinutes(3) }));
            File.SetLastWriteTimeUtc(first, File.GetLastWriteTimeUtc(first).AddSeconds(-1));
            Assert.Throws<IOException>(() => lease.ComputeRevision(manifest));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ContentRevisionDetectsChangedBytesEvenWhenLengthAndTimestampAreRestored()
    {
        var root = NewRoot();
        try
        {
            var source = Path.Combine(root, "raw", "capture.wav");
            File.WriteAllText(source, "first");
            var lastWrite = File.GetLastWriteTimeUtc(source);
            var start = DateTimeOffset.UtcNow.AddMinutes(-1);
            var manifest = new MeetingSessionManifest { SessionId = "synthetic", StartedAtUtc = start,
                EndedAtUtc = start.AddSeconds(1), RawChunkPaths = [source] };
            string metadata, content;
            using (var lease = CaptureAudioInputLease.Open(root, [source], () => { }, CancellationToken.None))
            {
                metadata = lease.ComputeRevision(manifest);
                content = lease.ComputeContentRevision(manifest, () => { }, CancellationToken.None);
                Assert.Equal(content, lease.ComputeContentRevision(manifest, () => { }, CancellationToken.None));
            }
            File.WriteAllText(source, "other");
            File.SetLastWriteTimeUtc(source, lastWrite);
            using var changed = CaptureAudioInputLease.Open(root, [source], () => { }, CancellationToken.None);
            Assert.Equal(metadata, changed.ComputeRevision(manifest));
            Assert.NotEqual(content, changed.ComputeContentRevision(manifest, () => { }, CancellationToken.None));
            Assert.Equal("other", File.ReadAllText(source));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ContentVerificationChecksAdmissionDuringLargeFilesAndCanResume()
    {
        var root = NewRoot();
        try
        {
            var source = Path.Combine(root, "raw", "capture.wav");
            var original = Enumerable.Range(0, 800000).Select(index => (byte)(index % 251)).ToArray();
            File.WriteAllBytes(source, original);
            var start = DateTimeOffset.UtcNow.AddMinutes(-1);
            var manifest = new MeetingSessionManifest { SessionId = "synthetic", StartedAtUtc = start,
                EndedAtUtc = start.AddSeconds(1), RawChunkPaths = [source] };
            using var lease = CaptureAudioInputLease.Open(root, [source], () => { }, CancellationToken.None);
            var checks = 0;
            Assert.Throws<OperationCanceledException>(() => lease.ComputeContentRevision(manifest, () =>
            {
                if (++checks == 4) throw new OperationCanceledException();
            }, CancellationToken.None));
            Assert.True(lease.IsCurrent());
            Assert.Equal(64, lease.ComputeContentRevision(manifest, () => { }, CancellationToken.None).Length);
            Assert.Equal(original, File.ReadAllBytes(source));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ContentVerificationChecksAdmissionBetweenEmptyFiles()
    {
        var root = NewRoot();
        try
        {
            var paths = Enumerable.Range(0, 10).Select(index => Path.Combine(root, "raw", $"{index:D2}.wav")).ToArray();
            foreach (var path in paths) using (File.Create(path)) { }
            var start = DateTimeOffset.UtcNow.AddMinutes(-1);
            var manifest = new MeetingSessionManifest { SessionId = "synthetic", StartedAtUtc = start,
                EndedAtUtc = start.AddSeconds(1), RawChunkPaths = paths };
            using var lease = CaptureAudioInputLease.Open(root, paths, () => { }, CancellationToken.None);
            var checks = 0;
            Assert.Throws<OperationCanceledException>(() => lease.ComputeContentRevision(manifest, () =>
            {
                if (++checks == 4) throw new OperationCanceledException();
            }, CancellationToken.None));
            Assert.True(lease.IsCurrent());
            Assert.All(paths, path => Assert.Equal(0, new FileInfo(path).Length));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void HoldsMoreThanFourThousandLocalChunks()
    {
        var root = NewRoot();
        try
        {
            var paths = Enumerable.Range(0, 4097).Select(index => Path.Combine(root, "raw", $"{index:D5}.wav")).ToArray();
            foreach (var path in paths) using (File.Create(path)) { }
            using var lease = CaptureAudioInputLease.Open(root, paths, () => { }, CancellationToken.None);
            Assert.Equal(paths.Length, lease.Count);
            var start = DateTimeOffset.UtcNow.AddMinutes(-1);
            var manifest = new MeetingSessionManifest { SessionId = "synthetic", StartedAtUtc = start,
                EndedAtUtc = start.AddSeconds(1), RawChunkPaths = paths };
            Assert.Equal(64, lease.ComputeContentRevision(manifest, () => { }, CancellationToken.None).Length);
            Assert.ThrowsAny<IOException>(() => File.Delete(paths[^1]));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "raw"));
        return root;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);
}
