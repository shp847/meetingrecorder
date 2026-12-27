using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace MeetingRecorder.Core.Tests;

public sealed class PublishIntermediateCleanupTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleanupRequiresVerifiedBundleAndKeepsNonidenticalFiles(bool validBundle)
    {
        var root = Path.Combine(Path.GetTempPath(), "publish-cleanup-" + Guid.NewGuid().ToString("N"));
        var bundle = Path.Combine(root, "MeetingRecorder");
        var staging = Path.Combine(root, "app-temp");
        Directory.CreateDirectory(bundle);
        Directory.CreateDirectory(staging);
        try
        {
            var retained = Path.Combine(bundle, "shared.bin");
            var duplicate = Path.Combine(staging, "shared.bin");
            var unique = Path.Combine(staging, "unique.bin");
            var different = Path.Combine(staging, "different.bin");
            await File.WriteAllTextAsync(retained, "verified bytes");
            await File.WriteAllTextAsync(duplicate, "verified bytes");
            await File.WriteAllTextAsync(unique, "unmatched bytes");
            await File.WriteAllTextAsync(different, "version A");
            await File.WriteAllTextAsync(Path.Combine(bundle, "different.bin"), "version B");
            var bytes = await File.ReadAllBytesAsync(retained);
            var hash = validBundle ? Convert.ToHexString(SHA256.HashData(bytes)) : new string('0', 64);
            await File.WriteAllTextAsync(Path.Combine(bundle, "bundle-integrity.json"), JsonSerializer.Serialize(new
            {
                formatVersion = 1,
                requiredFiles = new[] { new { relativePath = "shared.bin", lengthBytes = bytes.Length, sha256 = hash } },
            }));
            await File.WriteAllTextAsync(Path.Combine(bundle, "release-source.json"), JsonSerializer.Serialize(new { gitCommit = new string('a', 40) }));

            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", TestRepositoryPaths.FromRoot("scripts", "Clear-VerifiedPublishIntermediates.ps1"), "-OutputRoot", root })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var diagnostic = await output + await error;

            Assert.True(validBundle ? process.ExitCode == 0 : process.ExitCode != 0, diagnostic);
            Assert.Equal(!validBundle, File.Exists(duplicate));
            Assert.True(File.Exists(unique));
            Assert.Equal("version A", await File.ReadAllTextAsync(different));
            Assert.Equal("verified bytes", await File.ReadAllTextAsync(retained));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
