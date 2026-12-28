using System.Diagnostics;
using System.Text.Json;

namespace MeetingRecorder.Core.Tests;

public sealed class ReleaseUploadPathTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task StaleAssetsNeverTriggerRebuildOverExistingFiles(bool? existingPackage)
    {
        var root = Path.Combine(Path.GetTempPath(), "release-guard-" + Guid.NewGuid().ToString("N"));
        var repo = Path.Combine(root, "fixture");
        var package = Path.Combine(root, "external-assets");
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        Directory.CreateDirectory(Path.Combine(repo, "src", "MeetingRecorder.Core", "Branding"));
        try
        {
            File.Copy(TestRepositoryPaths.FromRoot("scripts", "Upload-ReleaseAssets.ps1"), Path.Combine(repo, "scripts", "Upload-ReleaseAssets.ps1"));
            var marker = Path.Combine(root, "unexpected-rebuild");
            await File.WriteAllTextAsync(Path.Combine(repo, "scripts", "Build-Installer.ps1"),
                "Set-Content -LiteralPath '" + marker.Replace("'", "''") + "' -Value 'unexpected'\n");
            await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), ".artifacts/\n");
            await File.WriteAllTextAsync(Path.Combine(repo, "Directory.Build.props"), "<Project><PropertyGroup><Version>0.3</Version></PropertyGroup></Project>");
            await File.WriteAllTextAsync(Path.Combine(repo, "src", "MeetingRecorder.Core", "Branding", "AppBranding.cs"),
                "class AppBranding { const string GitHubRepositoryOwner = \"test\"; const string GitHubRepositoryName = \"fixture\"; }");
            await RunAsync("git", repo, "init", "-q");
            await RunAsync("git", repo, "add", ".");
            await RunAsync("git", repo, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-q", "-m", "fixture");
            string? sentinel = null;
            if (existingPackage is not null)
            {
                var protectedDirectory = existingPackage.Value ? package : Path.Combine(repo, ".artifacts", "publish", "win-x64", "MeetingRecorder");
                Directory.CreateDirectory(protectedDirectory);
                sentinel = Path.Combine(protectedDirectory, "user-file.txt");
                await File.WriteAllTextAsync(sentinel, "preserve");
            }
            var (exit, output) = await RunAsync("powershell.exe", repo, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(repo, "scripts", "Upload-ReleaseAssets.ps1"), "-PackageRoot", package, "-DryRun", requireSuccess: false);
            Assert.NotEqual(0, exit);
            if (sentinel is null)
                Assert.True(File.Exists(marker));
            else
            {
                Assert.Contains("existing", output, StringComparison.OrdinalIgnoreCase);
                Assert.False(File.Exists(marker));
                Assert.Equal("preserve", await File.ReadAllTextAsync(sentinel));
            }
        }
        finally { RemoveFixture(root); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CurrentAssetsDoNotTriggerRebuildForAbsoluteOrRelativePackagePath(bool absolute)
    {
        var root = Path.Combine(Path.GetTempPath(), "release-path-" + Guid.NewGuid().ToString("N"));
        var repo = Path.Combine(root, "fixture");
        var package = absolute ? Path.Combine(root, "external-assets") : Path.Combine(repo, "generated-assets");
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        Directory.CreateDirectory(Path.Combine(repo, "src", "MeetingRecorder.Core", "Branding"));
        Directory.CreateDirectory(package);
        try
        {
            File.Copy(TestRepositoryPaths.FromRoot("scripts", "Upload-ReleaseAssets.ps1"),
                Path.Combine(repo, "scripts", "Upload-ReleaseAssets.ps1"));
            var marker = Path.Combine(root, "unexpected-rebuild");
            await File.WriteAllTextAsync(Path.Combine(repo, "scripts", "Build-Installer.ps1"),
                "Set-Content -LiteralPath '" + marker.Replace("'", "''") + "' -Value 'unexpected'\n");
            await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), "generated-assets/\n");
            await File.WriteAllTextAsync(Path.Combine(repo, "Directory.Build.props"),
                "<Project><PropertyGroup><Version>0.3</Version></PropertyGroup></Project>");
            await File.WriteAllTextAsync(Path.Combine(repo, "src", "MeetingRecorder.Core", "Branding", "AppBranding.cs"),
                "class AppBranding { const string GitHubRepositoryOwner = \"test\"; const string GitHubRepositoryName = \"fixture\"; }");
            await RunAsync("git", repo, "init", "-q");
            await RunAsync("git", repo, "add", ".");
            await RunAsync("git", repo, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-q", "-m", "fixture");
            var (_, commit) = await RunAsync("git", repo, "rev-parse", "HEAD");
            await File.WriteAllTextAsync(Path.Combine(package, "release-source.json"), JsonSerializer.Serialize(new
                { gitCommit = commit.Trim(), isWorktreeDirty = false }));

            var (exit, output) = await RunAsync("powershell.exe", repo, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(repo, "scripts", "Upload-ReleaseAssets.ps1"), "-PackageRoot",
                absolute ? package : "generated-assets", "-DryRun", requireSuccess: false);
            Assert.NotEqual(0, exit);
            Assert.Contains("No installer assets were found", output, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(marker));
            Assert.True(File.Exists(Path.Combine(package, "release-source.json")));
        }
        finally { RemoveFixture(root); }
    }

    private static void RemoveFixture(string root)
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, true);
    }

    private static async Task<(int Exit, string Output)> RunAsync(string executable, string workingDirectory,
        params string[] args) => await RunAsync(executable, workingDirectory, args, true);

    private static async Task<(int Exit, string Output)> RunAsync(string executable, string workingDirectory,
        string arg0, string arg1, string arg2, string arg3, string arg4, string arg5, string arg6, string arg7,
        bool requireSuccess) => await RunAsync(executable, workingDirectory,
            [arg0, arg1, arg2, arg3, arg4, arg5, arg6, arg7], requireSuccess);

    private static async Task<(int Exit, string Output)> RunAsync(string executable, string workingDirectory,
        string[] args, bool requireSuccess)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = workingDirectory, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.Environment.Remove("GITHUB_TOKEN");
        start.Environment.Remove("GH_TOKEN");
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("GIT_CONFIG_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment.Remove("GIT_DIR");
        start.Environment.Remove("GIT_WORK_TREE");
        start.Environment.Remove("GIT_INDEX_FILE");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Fixture process did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var output = await stdout + await stderr;
        if (requireSuccess) Assert.True(process.ExitCode == 0, output);
        return (process.ExitCode, output);
    }
}
