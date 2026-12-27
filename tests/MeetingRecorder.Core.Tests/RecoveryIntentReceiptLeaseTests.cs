using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class RecoveryIntentReceiptLeaseTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RetirementUsesTheProtectedReceiptHandle()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(_root, "processing");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "intent.json");
        await File.WriteAllTextAsync(path, "record");
        await using (var receipt = RecoveryIntentReceiptLease.Open(path, _root))
        {
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(path, "edited"));
            Assert.ThrowsAny<IOException>(() => File.Move(path, path + ".moved"));
            receipt.Retire();
        }
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void RejectsHardLinkedReceipt()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(_root, "processing");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "intent.json");
        File.WriteAllText(path, "record");
        Assert.True(CreateHardLink(Path.Combine(directory, "alias.json"), path, IntPtr.Zero));
        Assert.Throws<IOException>(() => RecoveryIntentReceiptLease.Open(path, _root));
        Assert.Equal("record", File.ReadAllText(path));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newName, string existingName, IntPtr security);

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
}
