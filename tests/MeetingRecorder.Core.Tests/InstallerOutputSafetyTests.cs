using System.Diagnostics;

namespace MeetingRecorder.Core.Tests;

public sealed class InstallerOutputSafetyTests
{
    [Theory]
    [InlineData(".local-recovery", "important-user-file.txt")]
    [InlineData(".artifacts/package/.local-recovery", "important-user-file.txt")]
    [InlineData("src", "important-user-file.txt")]
    [InlineData(".artifacts/package", "important-user-file.txt")]
    [InlineData(".artifacts/package", "msi-build/recording.wav")]
    [InlineData(".artifacts/package", "msi-build/notes.json")]
    [InlineData(".artifacts/package", "msi-build/evidence.bin")]
    public async Task UnexpectedOrProtectedPackageContentIsPreserved(string relativeRoot, string relativeEvidence)
    {
        var fixture = Path.Combine(Path.GetTempPath(), "installer-output-safety", Guid.NewGuid().ToString("N"));
        var scripts = Path.Combine(fixture, "scripts");
        var package = Path.Combine(fixture, relativeRoot.Replace('/', Path.DirectorySeparatorChar));
        var publish = Path.Combine(fixture, ".artifacts", "publish", "separate");
        Directory.CreateDirectory(scripts);
        Directory.CreateDirectory(package);
        try
        {
            var script = Path.Combine(scripts, "Build-Installer.ps1");
            File.Copy(TestRepositoryPaths.FromRoot("scripts", "Build-Installer.ps1"), script);
            await File.WriteAllTextAsync(Path.Combine(fixture, "Directory.Build.props"),
                "<Project><PropertyGroup><Version>0.3.0</Version><InformationalVersion>0.3.0</InformationalVersion></PropertyGroup></Project>");
            var evidence = Path.Combine(package, relativeEvidence.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(evidence)!);
            await File.WriteAllTextAsync(evidence, "preserve this synthetic evidence");
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                         "-PackageRoot", package, "-PublishOutputRoot", publish }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var diagnostic = await stdout + await stderr;
            Assert.NotEqual(0, process.ExitCode);
            Assert.True(File.Exists(evidence), diagnostic);
            Assert.Equal("preserve this synthetic evidence", await File.ReadAllTextAsync(evidence));
            Assert.False(Directory.Exists(publish));
        }
        finally { if (Directory.Exists(fixture)) Directory.Delete(fixture, true); }
    }

    [Fact]
    public async Task OverlappingPublishAndPackageRootsAreRejectedBeforeCleanup()
    {
        var fixture = Path.Combine(Path.GetTempPath(), "installer-overlap", Guid.NewGuid().ToString("N"));
        var scripts = Path.Combine(fixture, "scripts");
        var package = Path.Combine(fixture, ".artifacts", "package");
        Directory.CreateDirectory(scripts);
        Directory.CreateDirectory(package);
        try
        {
            var script = Path.Combine(scripts, "Build-Installer.ps1");
            File.Copy(TestRepositoryPaths.FromRoot("scripts", "Build-Installer.ps1"), script);
            await File.WriteAllTextAsync(Path.Combine(fixture, "Directory.Build.props"),
                "<Project><PropertyGroup><Version>0.3.0</Version><InformationalVersion>0.3.0</InformationalVersion></PropertyGroup></Project>");
            var evidence = Path.Combine(package, "MeetingRecorderInstaller.msi");
            await File.WriteAllTextAsync(evidence, "synthetic existing package");
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                         "-PackageRoot", package, "-PublishOutputRoot", Path.Combine(package, "publish") }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var diagnostic = await stdout + await stderr;
            Assert.NotEqual(0, process.ExitCode);
            Assert.True(File.Exists(evidence), diagnostic);
            Assert.Equal("synthetic existing package", await File.ReadAllTextAsync(evidence));
            Assert.False(Directory.Exists(Path.Combine(package, "publish")));
        }
        finally { if (Directory.Exists(fixture)) Directory.Delete(fixture, true); }
    }

    [Fact]
    public async Task RecognizedCompilerOutputCanReachThePublishStep()
    {
        var fixture = Path.Combine(Path.GetTempPath(), "installer-ordinary", Guid.NewGuid().ToString("N"));
        var scripts = Path.Combine(fixture, "scripts");
        var package = Path.Combine(fixture, ".artifacts", "package");
        var intermediate = Path.Combine(package, "msi-build");
        Directory.CreateDirectory(scripts);
        Directory.CreateDirectory(intermediate);
        try
        {
            var script = Path.Combine(scripts, "Build-Installer.ps1");
            File.Copy(TestRepositoryPaths.FromRoot("scripts", "Build-Installer.ps1"), script);
            await File.WriteAllTextAsync(Path.Combine(fixture, "Directory.Build.props"),
                "<Project><PropertyGroup><Version>0.3.0</Version><InformationalVersion>0.3.0</InformationalVersion></PropertyGroup></Project>");
            await File.WriteAllTextAsync(Path.Combine(intermediate, "AppPlatform.Abstractions.deps.json"), "{}");
            var marker = Path.Combine(fixture, "publish-entered.txt");
            await File.WriteAllTextAsync(Path.Combine(scripts, "Publish-Portable.ps1"),
                "param($Configuration,$Runtime,$OutputRoot,$StableAppHostPath,$StableDeploymentCliAppHostPath,$StableWorkerAppHostPath,$TrustedStableAppHostManifestPath,[switch]$FrameworkDependent)\n" +
                "[IO.File]::WriteAllText($env:INSTALLER_PREFLIGHT_TEST_MARKER,'entered')\nexit 7\n");
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["INSTALLER_PREFLIGHT_TEST_MARKER"] = marker;
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                         "-PackageRoot", package, "-PublishOutputRoot", Path.Combine(fixture, ".artifacts", "publish") }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var diagnostic = await stdout + await stderr;
            Assert.True(File.Exists(marker), diagnostic);
            Assert.NotEqual(0, process.ExitCode);
        }
        finally { if (Directory.Exists(fixture)) Directory.Delete(fixture, true); }
    }

    [Fact]
    public async Task ProtectedPublishRootIsRejectedBeforePublisherRuns()
    {
        var fixture = Path.Combine(Path.GetTempPath(), "installer-publish-safety", Guid.NewGuid().ToString("N"));
        var scripts = Path.Combine(fixture, "scripts");
        var publish = Path.Combine(fixture, ".local-recovery");
        Directory.CreateDirectory(scripts);
        Directory.CreateDirectory(publish);
        try
        {
            var script = Path.Combine(scripts, "Build-Installer.ps1");
            File.Copy(TestRepositoryPaths.FromRoot("scripts", "Build-Installer.ps1"), script);
            await File.WriteAllTextAsync(Path.Combine(fixture, "Directory.Build.props"),
                "<Project><PropertyGroup><Version>0.3.0</Version><InformationalVersion>0.3.0</InformationalVersion></PropertyGroup></Project>");
            var marker = Path.Combine(fixture, "publisher-entered.txt");
            await File.WriteAllTextAsync(Path.Combine(scripts, "Publish-Portable.ps1"),
                "param($Configuration,$Runtime,$OutputRoot,$StableAppHostPath,$StableDeploymentCliAppHostPath,$StableWorkerAppHostPath,$TrustedStableAppHostManifestPath,[switch]$FrameworkDependent)\n" +
                "[IO.File]::WriteAllText($env:INSTALLER_PREFLIGHT_TEST_MARKER,'entered')\nexit 7\n");
            var evidence = Path.Combine(publish, "important-user-file.txt");
            await File.WriteAllTextAsync(evidence, "preserve this synthetic evidence");
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["INSTALLER_PREFLIGHT_TEST_MARKER"] = marker;
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                         "-PackageRoot", Path.Combine(fixture, ".artifacts", "package"), "-PublishOutputRoot", publish }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var diagnostic = await stdout + await stderr;
            Assert.NotEqual(0, process.ExitCode);
            Assert.False(File.Exists(marker), diagnostic);
            Assert.Equal("preserve this synthetic evidence", await File.ReadAllTextAsync(evidence));
        }
        finally { if (Directory.Exists(fixture)) Directory.Delete(fixture, true); }
    }

    [Fact]
    public async Task WildcardCharactersCannotRedirectCleanupToSiblingDirectory()
    {
        var fixture = Path.Combine(Path.GetTempPath(), "installer-wildcard", Guid.NewGuid().ToString("N"));
        var scripts = Path.Combine(fixture, "scripts");
        var package = Path.Combine(fixture, ".artifacts", "package[1]");
        var sibling = Path.Combine(fixture, ".artifacts", "package1");
        Directory.CreateDirectory(scripts);
        Directory.CreateDirectory(package);
        Directory.CreateDirectory(sibling);
        try
        {
            var script = Path.Combine(scripts, "Build-Installer.ps1");
            File.Copy(TestRepositoryPaths.FromRoot("scripts", "Build-Installer.ps1"), script);
            await File.WriteAllTextAsync(Path.Combine(fixture, "Directory.Build.props"),
                "<Project><PropertyGroup><Version>0.3.0</Version><InformationalVersion>0.3.0</InformationalVersion></PropertyGroup></Project>");
            var evidence = Path.Combine(sibling, "important-user-file.txt");
            await File.WriteAllTextAsync(evidence, "preserve this synthetic evidence");
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                         "-PackageRoot", package, "-PublishOutputRoot", Path.Combine(fixture, ".artifacts", "publish") }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var diagnostic = await stdout + await stderr;
            Assert.NotEqual(0, process.ExitCode);
            Assert.Contains("wildcard characters", diagnostic, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("preserve this synthetic evidence", await File.ReadAllTextAsync(evidence));
            Assert.True(Directory.Exists(package));
        }
        finally { if (Directory.Exists(fixture)) Directory.Delete(fixture, true); }
    }
}
