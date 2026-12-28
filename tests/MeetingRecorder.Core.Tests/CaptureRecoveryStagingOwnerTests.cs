using System.Security.Cryptography;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CaptureRecoveryStagingOwnerTests
{
    [Theory]
    [InlineData("changed")]
    [InlineData("replaced")]
    [InlineData("bad-owner")]
    [InlineData("hold")]
    public async Task ReclaimsOnlyTheOwnedUnchangedPrefixAndRespectsHolds(string condition)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var session = Path.Combine(root, "session");
        var directory = Path.Combine(session, "processing", "stage");
        Directory.CreateDirectory(directory);
        try
        {
            var destination = Path.Combine(directory, "part.wav");
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var ownerPath = temporary + ".owner";
            var expected = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
            var generation = Guid.NewGuid();
            string temporaryIdentity;
            using (var output = ImportedOwnedRestage.CreatePinnedTemporary(temporary))
            {
                temporaryIdentity = ImportedOwnedRestage.GetIdentity(output.SafeFileHandle);
                output.Write(expected, 0, 50);
                output.Flush(true);
            }
            using (var owner = ImportedOwnedRestage.CreatePinnedTemporary(ownerPath))
            {
                var record = new CaptureRecoveryStagingOwner.Record(1, generation, "session", Path.GetFileName(destination),
                    Path.GetFileName(temporary), temporaryIdentity, ImportedOwnedRestage.GetIdentity(owner.SafeFileHandle),
                    expected.Length, Convert.ToHexString(SHA256.HashData(expected)));
                owner.Write(CaptureRecoveryStagingOwner.Encode(record));
                owner.Flush(true);
            }
            if (condition == "changed") await File.WriteAllBytesAsync(temporary, [255, 254]);
            if (condition == "replaced")
            {
                File.Move(temporary, temporary + ".preserved");
                await File.WriteAllBytesAsync(temporary, expected[..50]);
            }
            if (condition == "bad-owner") await File.WriteAllTextAsync(ownerPath, "user material");
            var hold = Path.Combine(session, "keep-audio");
            if (condition == "hold") await File.WriteAllTextAsync(hold, "");
            using (var input = new MemoryStream(expected))
            await using (await CaptureRecoveryBinaryWriter.OpenOrWriteMatchingAsync(session, destination, input,
                1024, generation, "session", () => { }, CancellationToken.None)) { }
            Assert.Equal(expected, await File.ReadAllBytesAsync(destination));
            Assert.True(File.Exists(temporary));
            Assert.True(File.Exists(ownerPath));
            if (condition == "bad-owner") Assert.Equal("user material", await File.ReadAllTextAsync(ownerPath));
            if (condition == "replaced") Assert.True(File.Exists(temporary + ".preserved"));
            if (condition == "hold")
            {
                File.Delete(hold); // Synthetic fixture simulates releasing the hold.
                using var input = new MemoryStream(expected);
                await using (await CaptureRecoveryBinaryWriter.OpenOrWriteMatchingAsync(session, destination, input,
                    1024, generation, "session", () => { }, CancellationToken.None)) { }
                Assert.False(File.Exists(temporary));
                Assert.False(File.Exists(ownerPath));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
