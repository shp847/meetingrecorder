using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace MeetingRecorder.Core.Tests;

public sealed class ManagedBuildRetentionTests
{
    [Fact]
    public async Task CleanupRequiresAnUnlockedOwnedRootAndRetainedZipCopy()
    {
        using var fixture = new Fixture();
        var candidate = fixture.AddBinary("duplicate.dll", "retained bytes", "retained bytes");
        var different = fixture.AddBinary("different.dll", "original bytes", "different data");
        var audio = Path.Combine(fixture.Bin, "audio.wav");
        await File.WriteAllTextAsync(audio, "audio evidence");
        fixture.WriteRelease();

        await using (var active = new FileStream(fixture.Lock, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(0, await fixture.Cleanup());
            Assert.True(File.Exists(candidate));
        }

        Assert.Equal(0, await fixture.Cleanup());
        Assert.False(File.Exists(candidate));
        Assert.Equal("different data", await File.ReadAllTextAsync(different));
        Assert.Equal("audio evidence", await File.ReadAllTextAsync(audio));
        Assert.Equal("retained bytes", await File.ReadAllTextAsync(Path.Combine(fixture.Bundle, "duplicate.dll")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupKeepsCandidateWhenZipContentOrMetadataDiffers(bool metadataMismatch)
    {
        using var fixture = new Fixture();
        var candidate = fixture.AddBinary("duplicate.dll", "retained bytes", "retained bytes");
        fixture.WriteRelease();
        var changed = metadataMismatch ? Path.Combine(fixture.Bundle, "release-source.json") : Path.Combine(fixture.Bundle, "duplicate.dll");
        var original = await File.ReadAllBytesAsync(changed);
        await File.WriteAllTextAsync(changed, "mismatched archive content");
        fixture.WriteZip();
        await File.WriteAllBytesAsync(changed, original);

        Assert.Equal(0, await fixture.Cleanup());
        Assert.Equal("retained bytes", await File.ReadAllTextAsync(candidate));
    }

    [Fact]
    public async Task CleanupRespectsPassLimitAndDoesNotAdoptUnmarkedRoots()
    {
        using var fixture = new Fixture();
        var first = fixture.AddBinary("first.dll", "bytes", "bytes");
        var second = fixture.AddBinary("second.dll", "bytes", "bytes");
        var unknown = Path.Combine(fixture.Managed, new string('0', 32), "bin", "first.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(unknown)!);
        await File.WriteAllTextAsync(unknown, "bytes");
        fixture.WriteRelease();

        Assert.Equal(0, await fixture.Cleanup(1));
        Assert.Equal(1, new[] { first, second }.Count(File.Exists));
        Assert.True(File.Exists(unknown));
        Assert.Equal(0, await fixture.Cleanup(1));
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.True(File.Exists(unknown));
    }

    [Fact]
    public async Task InvalidBundleIntegrityFailsClosed()
    {
        using var fixture = new Fixture();
        var candidate = fixture.AddBinary("duplicate.dll", "retained bytes", "retained bytes");
        fixture.WriteRelease();
        await File.WriteAllTextAsync(Path.Combine(fixture.Bundle, "duplicate.dll"), "changed bytes");

        Assert.NotEqual(0, await fixture.Cleanup(allowFailure: true));
        Assert.Equal("retained bytes", await File.ReadAllTextAsync(candidate));
    }

    [Fact]
    public async Task InterruptedCleanupLeavesSurvivorsAndZipIntactAndCanResume()
    {
        using var fixture = new Fixture();
        var content = new string('x', 65536);
        for (var index = 0; index < 300; index++)
            fixture.AddBinary($"{index:D4}.dll", content, content);
        fixture.WriteRelease();
        var zipHash = SHA256.HashData(await File.ReadAllBytesAsync(fixture.Zip));
        using var process = fixture.StartCleanup(2048);
        var timer = Stopwatch.StartNew();
        var remaining = 300;
        try
        {
            while (timer.Elapsed < TimeSpan.FromSeconds(40) && !process.HasExited)
            {
                remaining = Directory.GetFiles(fixture.Bin, "*.dll").Length;
                if (remaining is > 0 and < 300) break;
                await Task.Delay(20);
            }
            Assert.InRange(remaining, 1, 299);
            Assert.False(process.HasExited);
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }

        Assert.Equal(zipHash, SHA256.HashData(await File.ReadAllBytesAsync(fixture.Zip)));
        foreach (var path in Directory.GetFiles(fixture.Bin, "*.dll"))
            Assert.Equal(content, await File.ReadAllTextAsync(path));
        Assert.Equal(0, await fixture.Cleanup(2048));
        Assert.Empty(Directory.GetFiles(fixture.Bin, "*.dll"));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "managed-build-retention-" + Guid.NewGuid().ToString("N"));
        private readonly string _scratch;
        private readonly string _zip;
        public string Managed => Path.Combine(_root, ".artifacts", "managed-builds");
        public string Bundle => Path.Combine(_root, ".artifacts", "publish", "test", "MeetingRecorder");
        public string Bin => Path.Combine(_scratch, "bin");
        public string Lock => Path.Combine(_scratch, ".active.lock");
        public string Zip => _zip;

        public Fixture()
        {
            var id = Guid.NewGuid().ToString("N");
            _scratch = Path.Combine(Managed, id);
            _zip = Path.Combine(_root, ".artifacts", "installer", "test", "release.zip");
            Directory.CreateDirectory(Bin);
            Directory.CreateDirectory(Bundle);
            Directory.CreateDirectory(Path.GetDirectoryName(_zip)!);
            File.WriteAllText(Lock, "");
            File.WriteAllText(Path.Combine(_scratch, ".managed-build.json"), JsonSerializer.Serialize(new { version = 1, id, kind = "release-intermediate", repository = _root }));
        }

        public string AddBinary(string name, string retained, string candidate)
        {
            File.WriteAllText(Path.Combine(Bundle, name), retained);
            var path = Path.Combine(Bin, name);
            File.WriteAllText(path, candidate);
            return path;
        }

        public void WriteRelease()
        {
            var file = Directory.GetFiles(Bundle, "*.dll").OrderBy(path => path).First();
            var bytes = File.ReadAllBytes(file);
            File.WriteAllText(Path.Combine(Bundle, "bundle-integrity.json"), JsonSerializer.Serialize(new
            {
                formatVersion = 1,
                requiredFiles = new[] { new { relativePath = Path.GetFileName(file), lengthBytes = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)) } },
            }));
            File.WriteAllText(Path.Combine(Bundle, "release-source.json"), JsonSerializer.Serialize(new { gitCommit = new string('a', 40) }));
            WriteZip();
        }

        public void WriteZip()
        {
            if (File.Exists(_zip)) File.Delete(_zip);
            ZipFile.CreateFromDirectory(Bundle, _zip, CompressionLevel.NoCompression, includeBaseDirectory: true);
        }

        public async Task<int> Cleanup(int limit = 128, bool allowFailure = false)
        {
            using var process = StartCleanup(limit);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var output = await stdout + await stderr;
            if (!allowFailure) Assert.True(process.ExitCode == 0, output);
            return process.ExitCode;
        }

        public Process StartCleanup(int limit)
        {
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", TestRepositoryPaths.FromRoot("scripts", "Clear-VerifiedManagedBuilds.ps1"), "-RepositoryRoot", _root, "-BundleRoot", Bundle, "-ReleaseZip", _zip, "-MaximumFiles", limit.ToString() })
                start.ArgumentList.Add(arg);
            return Process.Start(start)!;
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
