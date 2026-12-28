using System.Security.Cryptography;
using System.Text;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CapturePendingMutationGuardTests
{
    [Fact]
    public void MatchingDeletionReceiptBlocksCleanupWithoutChangingEvidence()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        try
        {
            var manifest = Path.Combine(root, "work", "session", "manifest.json");
            Assert.False(PublishedPartialRecoveryMaintenance.HasPendingMutation(manifest));
            var tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(manifest).ToUpperInvariant())));
            var transactions = Path.Combine(root, "app", "deletion-transactions");
            var unrelated = Path.Combine(transactions, "m-" + new string('A', 64) + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(unrelated);
            File.WriteAllText(Path.Combine(unrelated, "transaction.json"), "unrelated");
            Assert.False(PublishedPartialRecoveryMaintenance.HasPendingMutation(manifest));
            var matching = Path.Combine(transactions, "m-" + tag + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(matching);
            var receipt = Path.Combine(matching, "transaction.json");
            File.WriteAllText(receipt, "keep");
            Assert.True(PublishedPartialRecoveryMaintenance.HasPendingMutation(manifest));
            Assert.Equal("keep", File.ReadAllText(receipt));
            Assert.Equal("unrelated", File.ReadAllText(Path.Combine(unrelated, "transaction.json")));
            File.Delete(receipt);
            var rename = Path.Combine(root, "app", "rename-transactions", "m-" + tag + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(rename);
            var renameReceipt = Path.Combine(rename, "transaction.json");
            File.WriteAllText(renameReceipt, "pending rename");
            Assert.True(PublishedPartialRecoveryMaintenance.HasPendingMutation(manifest));
            Assert.Equal("pending rename", File.ReadAllText(renameReceipt));
        }
        finally { Directory.Delete(root, true); }
    }
}
