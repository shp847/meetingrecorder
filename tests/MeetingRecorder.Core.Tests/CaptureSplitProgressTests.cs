using System.Diagnostics;
using System.Text;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CaptureSplitProgressTests
{
    private static readonly Guid Generation = Guid.Parse("3524f3b5-2bd7-4c4f-8a95-a45d89eb663e");

    [Fact]
    public async Task MarkerBindsSessionGenerationAndItsOwnFileIdentity()
    {
        var root = NewRoot();
        try
        {
            var path = Path.Combine(root, "processing", CaptureSplitProgress.FileName);
            await using (var held = await CaptureSplitProgress.OpenOrCreateAsync(root, "session", Generation, true, CancellationToken.None))
                Assert.ThrowsAny<IOException>(() => File.WriteAllText(path, "changed"));
            var bytes = await File.ReadAllBytesAsync(path);
            await Assert.ThrowsAsync<InvalidDataException>(async () => await CaptureSplitProgress.OpenAsync(root, "other", Generation, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidDataException>(async () => await CaptureSplitProgress.OpenAsync(root, "session", Guid.NewGuid(), CancellationToken.None));
            await using (var reopened = await CaptureSplitProgress.OpenAsync(root, "session", Generation, CancellationToken.None))
                Assert.NotNull(reopened);
            File.Move(path, path + ".saved");
            await File.WriteAllBytesAsync(path, bytes);
            await Assert.ThrowsAsync<InvalidDataException>(async () => await CaptureSplitProgress.OpenAsync(root, "session", Generation, CancellationToken.None));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path + ".saved"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task MissingOrEditedMarkerNeverAdoptsAnExistingWorkspace()
    {
        var root = NewRoot();
        try
        {
            var stage = Path.Combine(root, "processing", "segmented-capture-stage");
            Directory.CreateDirectory(stage);
            var transcript = Path.Combine(stage, "user.md");
            await File.WriteAllTextAsync(transcript, "preserve");
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await CaptureSplitProgress.OpenOrCreateAsync(root, "session", Generation, false, CancellationToken.None));
            var path = Path.Combine(root, "processing", CaptureSplitProgress.FileName);
            await File.WriteAllTextAsync(path, "user data");
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(async () =>
                await CaptureSplitProgress.OpenOrCreateAsync(root, "session", Generation, true, CancellationToken.None));
            Assert.Equal("user data", await File.ReadAllTextAsync(path));
            Assert.Equal("preserve", await File.ReadAllTextAsync(transcript));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("marker-written")]
    [InlineData("marker-committed")]
    public async Task ProcessTerminationLeavesMarkerRecoverable(string point)
    {
        var root = NewRoot();
        Process? child = null;
        try
        {
            var original = Path.Combine(root, "original.md");
            await File.WriteAllTextAsync(original, "synthetic transcript");
            var ready = Path.Combine(root, "child-ready.txt");
            static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
            var directory = Quote(Path.GetDirectoryName(typeof(CaptureSplitProgressTests).Assembly.Location)!);
            var script = "$ErrorActionPreference='Stop'; $d=" + directory + "; " +
                "@('xunit.abstractions.dll','xunit.assert.dll','xunit.core.dll','NAudio.Core.dll','NAudio.dll','NAudio.Wasapi.dll','MeetingRecorder.Core.dll','MeetingRecorder.App.dll','MeetingRecorder.Core.Tests.dll') | " +
                "ForEach-Object { [void][Reflection.Assembly]::LoadFrom((Join-Path $d $_)) }; " +
                "$a=[Reflection.Assembly]::LoadFrom((Join-Path $d 'MeetingRecorder.Core.Tests.dll')); " +
                "$m=$a.GetType('MeetingRecorder.Core.Tests.CaptureSplitProgressTests').GetMethod('HoldMarker'," +
                "[Reflection.BindingFlags]'Static,NonPublic'); $m.Invoke($null,@(" + Quote(root) + "," + Quote(ready) + "," + Quote(point) + "))";
            var info = new ProcessStartInfo("pwsh.exe") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true };
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-EncodedCommand");
            info.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
            child = Process.Start(info) ?? throw new InvalidOperationException("Synthetic marker process could not start.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (!File.Exists(ready))
            {
                if (child.HasExited) throw new InvalidOperationException(await child.StandardError.ReadToEndAsync());
                await Task.Delay(50, timeout.Token);
            }
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            CaptureSplitProgress.Lease? resumedLease = null;
            for (var attempt = 0; resumedLease is null; attempt++)
            {
                try { resumedLease = await CaptureSplitProgress.OpenOrCreateAsync(root, "session", Generation, true, CancellationToken.None); }
                catch (IOException error) when (attempt < 20 && error.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 32 or 33 })
                { await Task.Delay(100); }
            }
            await using (var resumed = resumedLease)
                Assert.NotNull(resumed);
            Assert.Equal("synthetic transcript", await File.ReadAllTextAsync(original));
        }
        finally
        {
            if (child is not null) { if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(5000); } child.Dispose(); }
            for (var attempt = 0; Directory.Exists(root); attempt++)
            {
                try { Directory.Delete(root, recursive: true); }
                catch (IOException) when (attempt < 20) { await Task.Delay(100); }
            }
        }
    }

    [Fact]
    public async Task SplitLockRetriesSharingViolationsAndHonorsCancellation()
    {
        var root = NewRoot();
        try
        {
            var processing = Path.Combine(root, "processing");
            var path = Path.Combine(processing, "segmented-capture.lock");
            using (var otherWorker = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    PartialAudioRecoveryProcessor.OpenSplitLockAsync(processing, cancellation.Token));
            }
            using var acquired = await PartialAudioRecoveryProcessor.OpenSplitLockAsync(processing, CancellationToken.None);
            Assert.NotNull(acquired);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    internal static void HoldMarker(string root, string ready, string point)
    {
        CaptureSplitProgress.OpenOrCreateAsync(root, "session", Generation, true, CancellationToken.None, checkpoint =>
        {
            if (checkpoint != point) return;
            File.WriteAllText(ready, "ready");
            Thread.Sleep(Timeout.Infinite);
        }).GetAwaiter().GetResult();
    }

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "processing"));
        return root;
    }
}
