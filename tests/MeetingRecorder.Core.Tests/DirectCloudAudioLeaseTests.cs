using System.Security.Cryptography;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class DirectCloudAudioLeaseTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
    private const long Reserve = 20L * 1024 * 1024 * 1024;

    [Fact]
    public async Task VerifiesCurrentBytesAndKeepsSourceLockedUntilCallerFinishes()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "audio.wav");
        await File.WriteAllTextAsync(path, "current audio");
        Assert.True(OneDriveAudioRetention.TryGetFileIdentity(path, out var identity));
        var guard = new Guard(identity, new FileInfo(path).Length);
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));
        await using (var lease = await DirectCloudAudioLease.AcquireCoreAsync(() => guard,
            () => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read), () => true,
            () => long.MaxValue, hash, () => { }, CancellationToken.None))
        {
            Assert.NotNull(lease);
            Assert.True(lease.IsStillValid());
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(path, "edit"));
            guard.Synced = false;
            Assert.False(lease.IsStillValid());
        }
        Assert.True(guard.Disposed);
    }

    [Fact]
    public async Task RejectsDifferentBytesInsufficientSpaceAndMeteredNetwork()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "audio.wav");
        await File.WriteAllTextAsync(path, "current audio");
        Assert.True(OneDriveAudioRetention.TryGetFileIdentity(path, out var identity));
        var length = new FileInfo(path).Length;
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));
        foreach (var (network, free, expected) in new[] { (true, long.MaxValue, new string('0', 64)),
            (true, Reserve + length - 1, hash), (false, long.MaxValue, hash) })
        {
            var guard = new Guard(identity, length);
            var opened = false;
            Assert.Null(await DirectCloudAudioLease.AcquireCoreAsync(() => guard,
                () => { opened = true; return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read); },
                () => network, () => free, expected, () => { }, CancellationToken.None));
            Assert.True(guard.Disposed);
            if (!network || free < Reserve + length) Assert.False(opened);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopsIfNetworkOrSpaceChangesDuringVerification(bool changeNetwork)
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "audio.wav");
        await File.WriteAllBytesAsync(path, new byte[1024]);
        Assert.True(OneDriveAudioRetention.TryGetFileIdentity(path, out var identity));
        var guard = new Guard(identity, 1024);
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));
        var network = true;
        var free = long.MaxValue;
        var checks = 0;
        Assert.Null(await DirectCloudAudioLease.AcquireCoreAsync(() => guard,
            () => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read), () => network, () => free,
            hash, () => { if (++checks >= 2) { if (changeNetwork) network = false; else free = Reserve - 1; } }, CancellationToken.None));
        Assert.True(guard.Disposed);
        Assert.Equal(1024, new FileInfo(path).Length);
        await File.WriteAllTextAsync(path, "available");
    }

    [Fact]
    public async Task DoesNotOpenPreviouslyUnpinnedCloudAudioWithoutDurableRestoreIntent()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "audio.wav");
        await File.WriteAllTextAsync(path, "audio");
        Assert.True(OneDriveAudioRetention.TryGetFileIdentity(path, out var identity));
        var guard = new Guard(identity, new FileInfo(path).Length) { WasUnpinned = true };
        var opened = false;
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));
        Assert.Null(await DirectCloudAudioLease.AcquireCoreAsync(() => guard,
            () => { opened = true; return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read); },
            () => true, () => long.MaxValue, hash, () => { }, CancellationToken.None));
        Assert.False(opened);
        Assert.True(guard.Disposed);
    }

    [Fact]
    public async Task PersistsRestoreIntentBeforeOpeningPreviouslyUnpinnedAudio()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "audio.wav");
        await File.WriteAllTextAsync(path, "audio");
        Assert.True(OneDriveAudioRetention.TryGetFileIdentity(path, out var identity));
        var guard = new Guard(identity, new FileInfo(path).Length) { WasUnpinned = true };
        var saved = false;
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));
        await using var lease = await DirectCloudAudioLease.AcquireCoreAsync(() => guard,
            () => { Assert.True(saved); return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read); },
            () => true, () => long.MaxValue, hash, () => { }, CancellationToken.None,
            (id, _) => { Assert.Equal(identity, id); saved = true; return Task.FromResult(true); });
        Assert.NotNull(lease);
    }

    private sealed class Guard(string identity, long length) : ICloudEvidenceGuard
    {
        public string Identity => identity;
        public long Length => length;
        public bool WasUnpinned { get; set; }
        public bool Synced { get; set; } = true;
        public bool Disposed { get; private set; }
        public bool IsStillSynced() => Synced && !Disposed;
        public void Dispose() => Disposed = true;
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
}
