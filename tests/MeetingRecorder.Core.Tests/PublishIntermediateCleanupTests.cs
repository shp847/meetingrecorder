using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace MeetingRecorder.Core.Tests;

public sealed class PublishIntermediateCleanupTests
{
    [Fact]
    public async Task ConcurrentPublishDoesNotTouchAnotherRunsStaging()
    {
        var root = Path.Combine(Path.GetTempPath(), "publish-lock-" + Guid.NewGuid().ToString("N"));
        var staging = Path.Combine(root, "app-temp");
        Directory.CreateDirectory(staging);
        try
        {
            var sentinel = Path.Combine(staging, "in-progress.bin");
            await File.WriteAllTextAsync(sentinel, "active work");
            await using var held = new FileStream(Path.Combine(root, ".publish.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", TestRepositoryPaths.FromRoot("scripts", "Publish-Portable.ps1"), "-OutputRoot", root })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var diagnostic = await output + await error;
            Assert.NotEqual(0, process.ExitCode);
            Assert.Contains("publish.lock", diagnostic, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("active work", await File.ReadAllTextAsync(sentinel));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task NextPublishKeepsUnverifiedIntermediatesAndPreviousBundle()
    {
        var root = Path.Combine(Path.GetTempPath(), "publish-preflight-" + Guid.NewGuid().ToString("N"));
        var bundle = Path.Combine(root, "MeetingRecorder");
        var staging = Path.Combine(root, "app-temp");
        Directory.CreateDirectory(bundle);
        Directory.CreateDirectory(staging);
        try
        {
            var retained = Path.Combine(bundle, "shared.bin");
            var unique = Path.Combine(staging, "unverified.bin");
            await File.WriteAllTextAsync(retained, "prior bundle");
            await File.WriteAllTextAsync(unique, "unverified work");
            var bytes = await File.ReadAllBytesAsync(retained);
            await File.WriteAllTextAsync(Path.Combine(bundle, "bundle-integrity.json"), JsonSerializer.Serialize(new
            {
                formatVersion = 1,
                requiredFiles = new[] { new { relativePath = "shared.bin", lengthBytes = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)) } },
            }));
            await File.WriteAllTextAsync(Path.Combine(bundle, "release-source.json"), JsonSerializer.Serialize(new { gitCommit = new string('a', 40) }));
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", TestRepositoryPaths.FromRoot("scripts", "Publish-Portable.ps1"), "-OutputRoot", root })
                start.ArgumentList.Add(argument);
            start.Environment["PATH"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var diagnostic = await output + await error;
            Assert.NotEqual(0, process.ExitCode);
            Assert.Contains("unverified files", diagnostic, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("unverified work", await File.ReadAllTextAsync(unique));
            Assert.Equal("prior bundle", await File.ReadAllTextAsync(retained));
            using var releasedLock = new FileStream(Path.Combine(root, ".publish.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleanupRequiresVerifiedBundleAndKeepsNonidenticalFiles(bool validBundle)
    {
        var root = Path.Combine(Path.GetTempPath(), "publish-cleanup-" + Guid.NewGuid().ToString("N"));
        var bundle = Path.Combine(root, "MeetingRecorder");
        var staging = Path.Combine(root, "app-temp");
        var dependencies = Path.Combine(root, "dependencies");
        Directory.CreateDirectory(bundle);
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(dependencies);
        try
        {
            var retained = Path.Combine(bundle, "shared.bin");
            var duplicate = Path.Combine(staging, "shared.bin");
            var unique = Path.Combine(staging, "unique.bin");
            var different = Path.Combine(staging, "different.bin");
            var stagedDependency = Path.Combine(staging, "dependency.dll");
            var stagingOnly = Path.Combine(staging, "staging-only.dll");
            await File.WriteAllTextAsync(retained, "verified bytes");
            await File.WriteAllTextAsync(duplicate, "verified bytes");
            await File.WriteAllTextAsync(unique, "unmatched bytes");
            await File.WriteAllTextAsync(different, "version A");
            await File.WriteAllTextAsync(Path.Combine(bundle, "different.bin"), "version B");
            await File.WriteAllTextAsync(stagedDependency, "dependency bytes");
            await File.WriteAllTextAsync(Path.Combine(dependencies, "dependency.dll"), "dependency bytes");
            await File.WriteAllTextAsync(stagingOnly, "no retained copy");
            var bytes = await File.ReadAllBytesAsync(retained);
            var hash = validBundle ? Convert.ToHexString(SHA256.HashData(bytes)) : new string('0', 64);
            await File.WriteAllTextAsync(Path.Combine(bundle, "bundle-integrity.json"), JsonSerializer.Serialize(new
            {
                formatVersion = 1,
                requiredFiles = new[] { new { relativePath = "shared.bin", lengthBytes = bytes.Length, sha256 = hash } },
            }));
            await File.WriteAllTextAsync(Path.Combine(bundle, "release-source.json"), JsonSerializer.Serialize(new { gitCommit = new string('a', 40) }));

            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", TestRepositoryPaths.FromRoot("scripts", "Clear-VerifiedPublishIntermediates.ps1"), "-OutputRoot", root, "-DependencyRoots", root })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var diagnostic = await output + await error;

            Assert.True(validBundle ? process.ExitCode == 0 : process.ExitCode != 0, diagnostic);
            Assert.Equal(!validBundle, File.Exists(duplicate));
            Assert.Equal(!validBundle, File.Exists(stagedDependency));
            Assert.True(File.Exists(stagingOnly));
            Assert.True(File.Exists(unique));
            Assert.Equal("version A", await File.ReadAllTextAsync(different));
            Assert.Equal("verified bytes", await File.ReadAllTextAsync(retained));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
