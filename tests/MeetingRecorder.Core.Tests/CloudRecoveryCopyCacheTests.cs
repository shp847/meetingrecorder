using MeetingRecorder.Core.Services;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Tests;

public sealed class CloudRecoveryCopyCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingRecorder.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task StagesOnlyOnUnmeteredNetworkAndValidatesTheLocalCopy()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "source.wav");
        await File.WriteAllBytesAsync(source, new byte[1024]);
        var initial = new FileInfo(source);
        RecoveryFileObservation Observe(string _) => new(RecoveryFileKind.OfflineCloud, initial.Length, initial.LastWriteTimeUtc);
        var cacheRoot = Path.Combine(_root, "cache");
        var blocked = new CloudRecoveryCopyCache(cacheRoot, Observe, () => false);
        Assert.False(await blocked.TryStageAsync("session", source, CancellationToken.None));
        Assert.False(Directory.Exists(cacheRoot));
        var cache = new CloudRecoveryCopyCache(cacheRoot, Observe, () => true);
        Assert.True(await cache.TryStageAsync("session", source, CancellationToken.None));
        var staged = Assert.IsType<string>(cache.Resolve("session", source));
        Assert.Equal(await File.ReadAllBytesAsync(source), await File.ReadAllBytesAsync(staged));
        var manifest = new MeetingSessionManifest { SessionId = "session", RawChunkPaths = [source] };
        Assert.Equal(staged, Assert.Single(cache.ResolveInputs(manifest).RawChunkPaths));
        Assert.Equal(source, Assert.Single(manifest.RawChunkPaths));
        await File.WriteAllTextAsync(staged, "changed");
        Assert.Null(cache.Resolve("session", source));
    }

    [Fact]
    public async Task RespectsReserveBeforeAndDuringCopyAndRetriesAfterSpaceRecovers()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "reserve.wav");
        await File.WriteAllBytesAsync(source, new byte[2 * 1024 * 1024]);
        var file = new FileInfo(source);
        var root = Path.Combine(_root, "reserve-cache");
        var available = TranscriptFirstRetention.PressureEvictionBytes + file.Length + 64 * 1024 - 1;
        var checks = 0;
        var interrupt = false;
        var cache = new CloudRecoveryCopyCache(root,
            _ => new(RecoveryFileKind.OfflineCloud, file.Length, file.LastWriteTimeUtc), () => true,
            _ => interrupt && ++checks >= 3 ? 0 : available);

        Assert.False(await cache.TryStageAsync("session", source, CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
        available++;
        interrupt = true;
        Assert.False(await cache.TryStageAsync("session", source, CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
        interrupt = false;
        Assert.True(await cache.TryStageAsync("session", source, CancellationToken.None));
        Assert.NotNull(cache.Resolve("session", source));
    }

    [Fact]
    public async Task RefusesLargeFilesAndStopsWhenNetworkCostChanges()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "source.wav");
        await File.WriteAllBytesAsync(source, new byte[2 * 1024 * 1024]);
        var file = new FileInfo(source);
        var calls = 0;
        var cacheRoot = Path.Combine(_root, "cache");
        var cache = new CloudRecoveryCopyCache(cacheRoot,
            _ => new(RecoveryFileKind.OfflineCloud, file.Length, file.LastWriteTimeUtc), () => ++calls < 3);
        Assert.False(await cache.TryStageAsync("session", source, CancellationToken.None));
        Assert.Null(cache.Resolve("session", source));
        Assert.Empty(Directory.EnumerateFiles(cacheRoot, "*", SearchOption.AllDirectories));
        var large = new CloudRecoveryCopyCache(Path.Combine(_root, "large"),
            _ => new(RecoveryFileKind.OfflineCloud, CloudRecoveryCopyCache.MaximumFileBytes + 1, file.LastWriteTimeUtc), () => true);
        Assert.False(await large.TryStageAsync("session", source, CancellationToken.None));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
