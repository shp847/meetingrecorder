using System.Diagnostics;

namespace MeetingRecorder.Core.Tests;

public sealed class TestAllRuntimeCleanupTests
{
    [Fact]
    public async Task TestRun_CleansOwnedRuntime_AndOnlyReclaimsAbandonedUnlockedDirectories()
    {
        var parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".meeting-recorder-test");
        Directory.CreateDirectory(parent);
        var stale = CreateFixture(parent, marked: true, old: true);
        var active = CreateFixture(parent, marked: true, old: true);
        var fresh = CreateFixture(parent, marked: true, old: false);
        var unmarked = CreateFixture(parent, marked: false, old: true);
        var harness = Path.Combine(Path.GetTempPath(), "test-all-script-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(harness);

        try
        {
            using (File.Open(Path.Combine(active, ".meeting-recorder-test-run"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var (exitCode, runRoots, output) = await RunScriptAsync(harness, fail: false);
                Assert.True(exitCode == 0, output);
                var runRoot = Assert.Single(runRoots.Distinct(StringComparer.OrdinalIgnoreCase));
                Assert.False(Directory.Exists(runRoot));
                Assert.StartsWith(parent + Path.DirectorySeparatorChar, runRoot, StringComparison.OrdinalIgnoreCase);
                Assert.False(runRoot.StartsWith(FindRepositoryRoot() + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
                Assert.False(runRoot.StartsWith(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeetingRecorder"), StringComparison.OrdinalIgnoreCase));
                Assert.False(Directory.Exists(stale));
                Assert.True(Directory.Exists(active));
                Assert.True(Directory.Exists(fresh));
                Assert.True(Directory.Exists(unmarked));
            }
        }
        finally
        {
            foreach (var path in new[] { stale, active, fresh, unmarked, harness })
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
        }
    }

    [Fact]
    public async Task FailedTestRun_CleansItsRuntime()
    {
        var harness = Path.Combine(Path.GetTempPath(), "test-all-failure-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(harness);
        try
        {
            var (exitCode, runRoots, output) = await RunScriptAsync(harness, fail: true);
            Assert.True(exitCode != 0, output);
            var runRoot = Assert.Single(runRoots.Distinct(StringComparer.OrdinalIgnoreCase));
            Assert.False(Directory.Exists(runRoot));
        }
        finally
        {
            if (Directory.Exists(harness)) Directory.Delete(harness, recursive: true);
        }
    }

    private static string CreateFixture(string parent, bool marked, bool old)
    {
        var path = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        if (marked)
        {
            var marker = Path.Combine(path, ".meeting-recorder-test-run");
            File.WriteAllText(marker, string.Empty);
            if (old) File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddDays(-2));
        }
        return path;
    }

    private static async Task<(int ExitCode, string[] RunRoots, string Output)> RunScriptAsync(string harness, bool fail)
    {
        var repoRoot = FindRepositoryRoot();
        var log = Path.Combine(harness, "dotnet.log");
        const string nestedDirectory = @"%TEMP%\MeetingRecorderWpfHarness\20261220-184435\0953629149694dc99c6d431ccbcf4914\documents\Meetings\Archive\Automatic Recovery\c8be724ce0354d909084a8ef05f63dfb";
        await File.WriteAllTextAsync(Path.Combine(harness, "dotnet.cmd"),
            "@echo off\r\n" +
            "echo %TEMP%>>\"%TEST_ALL_MOCK_LOG%\"\r\n" +
            $"if not exist \"{nestedDirectory}\" mkdir \"{nestedDirectory}\"\r\n" +
            $"echo synthetic>\"{nestedDirectory}\\recovery-receipt.json\"\r\n" +
            $"if not exist \"{nestedDirectory}\\recovery-receipt.json\" exit /b 19\r\n" +
            "if \"%TEST_ALL_MOCK_FAIL%\"==\"1\" exit /b 17\r\nexit /b 0\r\n");

        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(Path.Combine(repoRoot, "scripts", "Test-All.ps1"));
        start.Environment["PATH"] = harness + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        start.Environment["TEST_ALL_MOCK_LOG"] = log;
        start.Environment["TEST_ALL_MOCK_FAIL"] = fail ? "1" : "0";

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start PowerShell.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, File.Exists(log) ? await File.ReadAllLinesAsync(log) : [], await stdout + await stderr);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "scripts", "Test-All.ps1")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
