using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CloudHydrationIntentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
    private string Session => Path.Combine(_root, "work", "session");
    private string AudioRoot => Path.Combine(_root, "audio");
    private string Audio => Path.Combine(AudioRoot, "recording.wav");
    private string Intent => Path.Combine(Session, "processing", "cloud-comparison-unpin.json");
    private const string Identity = "00000001:0000000000000001";
    private static readonly string Hash = new('A', 64);

    [Fact]
    public async Task IntentSurvivesInterruptedRestoreAndRetiresOnlyAfterVerifiedRestore()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Intent)!);
        Directory.CreateDirectory(AudioRoot);
        await File.WriteAllTextAsync(Audio, "audio");
        Assert.True(await CloudHydrationIntent.BeginAsync(Session, "session", AudioRoot, Audio, Identity, Hash, CancellationToken.None));
        Assert.True(File.Exists(Intent));
        var allowed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Audio] = Hash };
        Assert.Equal(CloudHydrationIntent.Result.Waiting, await CloudHydrationIntent.RestoreCoreAsync(Session, "session", AudioRoot,
            allowed, () => false, (_, _) => Task.FromResult(CloudHydrationIntent.RestoreDecision.Wait), CancellationToken.None));
        Assert.True(File.Exists(Intent));
        Assert.Equal(CloudHydrationIntent.Result.Restored, await CloudHydrationIntent.RestoreCoreAsync(Session, "session", AudioRoot,
            allowed, () => false, (_, _) => Task.FromResult(CloudHydrationIntent.RestoreDecision.Restored), CancellationToken.None));
        Assert.False(File.Exists(Intent));
        Assert.Equal("audio", await File.ReadAllTextAsync(Audio));
    }

    [Fact]
    public async Task HoldMismatchedReceiptOrChangedIntentNeverTriggersUnpin()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Intent)!);
        Directory.CreateDirectory(AudioRoot);
        await File.WriteAllTextAsync(Audio, "audio");
        Assert.True(await CloudHydrationIntent.BeginAsync(Session, "session", AudioRoot, Audio, Identity, Hash, CancellationToken.None));
        var invoked = false;
        Task<CloudHydrationIntent.RestoreDecision> Restore(CloudHydrationIntent.Record _, CancellationToken __)
        { invoked = true; return Task.FromResult(CloudHydrationIntent.RestoreDecision.Restored); }
        var allowed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Audio] = Hash };
        Assert.Equal(CloudHydrationIntent.Result.Waiting, await CloudHydrationIntent.RestoreCoreAsync(Session, "session", AudioRoot,
            allowed, () => true, Restore, CancellationToken.None));
        Assert.Equal(CloudHydrationIntent.Result.Waiting, await CloudHydrationIntent.RestoreCoreAsync(Session, "session", AudioRoot,
            new Dictionary<string, string>(), () => false, Restore, CancellationToken.None));
        Assert.False(invoked);
        Assert.True(File.Exists(Intent));
        await File.WriteAllTextAsync(Intent, "invalid");
        Assert.False(await CloudHydrationIntent.BeginAsync(Session, "session", AudioRoot, Audio, Identity, Hash, CancellationToken.None));
        Assert.Equal("invalid", await File.ReadAllTextAsync(Intent));
    }

    [Fact]
    public async Task BeginIsIdempotentButNeverOverwritesAnotherPendingIntent()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Intent)!);
        Directory.CreateDirectory(AudioRoot);
        await File.WriteAllTextAsync(Audio, "audio");
        Assert.True(await CloudHydrationIntent.BeginAsync(Session, "session", AudioRoot, Audio, Identity, Hash, CancellationToken.None));
        var before = await File.ReadAllBytesAsync(Intent);
        Assert.True(await CloudHydrationIntent.BeginAsync(Session, "session", AudioRoot, Audio, Identity, Hash, CancellationToken.None));
        Assert.False(await CloudHydrationIntent.BeginAsync(Session, "session", AudioRoot, Audio,
            "00000001:0000000000000002", Hash, CancellationToken.None));
        Assert.Equal(before, await File.ReadAllBytesAsync(Intent));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
}
