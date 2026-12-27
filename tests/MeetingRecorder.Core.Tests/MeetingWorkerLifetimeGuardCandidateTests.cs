using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class MeetingWorkerLifetimeGuardCandidateTests
{
    [Fact]
    public void LeaseExcludesCompetingWorkersAndReleasesAfterDispose()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
            var manifest = Path.Combine(root, "work", "meeting", "manifest.json");
            Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
            File.WriteAllText(manifest, "{}");
            var otherManifest = Path.Combine(root, "other", "manifest.json");
            Directory.CreateDirectory(Path.GetDirectoryName(otherManifest)!);
            File.WriteAllText(otherManifest, "{}");
            using (var lease = MeetingWorkerLifetimeGuard.TryAcquire(manifest))
            {
                Assert.NotNull(lease);
                var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(manifest).ToUpperInvariant()))) + ".lock";
                Assert.Equal(expected, Path.GetFileName(Assert.Single(Directory.GetFiles(Path.Combine(root, "app", "worker-lifetime-locks")))));
                Assert.Null(MeetingWorkerLifetimeGuard.TryAcquire(manifest));
                Assert.Null(MeetingWorkerLifetimeGuard.TryAcquire(@"\\?\" + manifest));
                using var other = MeetingWorkerLifetimeGuard.TryAcquire(otherManifest);
                Assert.NotNull(other);
            }
            using var after = MeetingWorkerLifetimeGuard.TryAcquire(manifest);
            Assert.NotNull(after);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void UnexpectedLockContentsFailClosed()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
            var manifest = Path.Combine(root, "work", "meeting", "manifest.json");
            Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
            File.WriteAllText(manifest, "{}");
            using (var lease = MeetingWorkerLifetimeGuard.TryAcquire(manifest)) Assert.NotNull(lease);
            var lockFile = Assert.Single(Directory.GetFiles(Path.Combine(root, "app", "worker-lifetime-locks")));
            File.WriteAllText(lockFile, "unexpected");
            Assert.Null(MeetingWorkerLifetimeGuard.TryAcquire(manifest));
            Assert.Equal("unexpected", File.ReadAllText(lockFile));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task BusyWorkerWaitsForLeaseAndCancellationInterruptsWait()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
            var manifest = Path.Combine(root, "manifest.json");
            File.WriteAllText(manifest, "{}");
            using var first = MeetingWorkerLifetimeGuard.TryAcquire(manifest);
            Assert.NotNull(first);
            Assert.Null(MeetingWorkerLifetimeGuard.TryAcquire(manifest, out var reason));
            Assert.Equal(MeetingWorkerLifetimeGuard.Failure.Busy, reason);
            using var cancellation = new CancellationTokenSource();
            var waiting = MeetingWorkerLifetimeGuard.WaitAsync(manifest, cancellation.Token);
            Assert.False(waiting.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            first.Dispose();
            using var acquired = await MeetingWorkerLifetimeGuard.WaitAsync(manifest, CancellationToken.None);
            Assert.NotNull(acquired);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task RealWorkerWaitsUntilMeetingLeaseIsReleased()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
            var manifest = Path.Combine(root, "manifest.json");
            var config = Path.Combine(root, "invalid-config.json");
            File.WriteAllText(manifest, "{}");
            File.WriteAllText(config, "{");
            using var held = MeetingWorkerLifetimeGuard.TryAcquire(manifest);
            Assert.NotNull(held);

            var worker = MeetingRecorder.ProcessingWorker.Program.Main(["--manifest", manifest, "--config", config]);
            await Task.Delay(100);
            Assert.False(worker.IsCompleted);
            Assert.False(File.Exists(Path.Combine(root, "logs", "processing.log")));
            held.Dispose();
            Assert.Equal(2, await worker.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(File.Exists(Path.Combine(root, "logs", "processing.log")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void HardLinkedManifestIsRejectedWithoutChangingIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
            var manifest = Path.Combine(root, "manifest.json");
            var alias = Path.Combine(root, "alias.json");
            File.WriteAllText(manifest, "{}");
            Assert.True(CreateHardLink(alias, manifest, IntPtr.Zero));
            Assert.Null(MeetingWorkerLifetimeGuard.TryAcquire(manifest, out var failure));
            Assert.Equal(MeetingWorkerLifetimeGuard.Failure.Unavailable, failure);
            Assert.Equal("{}", File.ReadAllText(alias));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void SharedStageBudgetHasOnlyOneOwner()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using (var first = MeetingWorkerLifetimeGuard.TryAcquireBudget(root))
            {
                Assert.NotNull(first);
                Assert.Null(MeetingWorkerLifetimeGuard.TryAcquireBudget(root));
            }
            using var after = MeetingWorkerLifetimeGuard.TryAcquireBudget(root);
            Assert.NotNull(after);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newName, string existingName, IntPtr security);
}
