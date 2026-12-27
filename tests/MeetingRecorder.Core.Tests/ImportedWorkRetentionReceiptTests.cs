using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class ImportedWorkRetentionReceiptTests
{
    [Fact]
    public void ReceiptMustBindTheJobSessionsAndOwnedPaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work");
        var session = Path.Combine(work, "imported");
        var audio = Path.Combine(root, "audio");
        var source = Path.Combine(audio, "recording.wav");
        var stage = Path.Combine(session, "processing", "imported-source.wav");
        var job = Guid.NewGuid();
        var receipt = new ImportedWorkRetentionReceipt(1, Guid.NewGuid(), job, "import", "source",
            Path.Combine(work, "source", "manifest.json"), source, stage,
            "12345678:0123456789ABCDEF", new string('A', 64), 1024,
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks);
        bool Valid(ImportedWorkRetentionReceipt value) => value.IsValid(work, session, audio, job, "import", source, stage);
        Assert.True(Valid(receipt));
        Assert.False(Valid(receipt with { JobId = Guid.NewGuid() }));
        Assert.False(Valid(receipt with { SessionId = "other" }));
        Assert.False(Valid(receipt with { SourceSessionId = "import" }));
        Assert.False(Valid(receipt with { SourceManifest = Path.Combine(session, "manifest.json") }));
        Assert.False(Valid(receipt with { SourcePath = Path.Combine(root, "outside.wav") }));
        Assert.False(Valid(receipt with { StagePath = Path.Combine(root, "outside.wav") }));
        Assert.False(Valid(receipt with { SourceIdentity = "invalid" }));
        Assert.False(Valid(receipt with { Sha256 = new string('X', 64) }));
        Assert.False(Valid(receipt with { Length = 129L * 1024 * 1024 }));
        Assert.False(Valid(receipt with { LastWriteUtcTicks = 0 }));
        Assert.False(Valid(receipt with { SourceSha256 = new string('B', 64) }));
        var delta = receipt with { Version = 2, SourceSha256 = new string('B', 64), DeltaSha256 = new string('C', 64), DeltaLength = 256 };
        Assert.True(Valid(delta));
        Assert.False(Valid(delta with { SourceSha256 = null }));
        Assert.False(Valid(delta with { DeltaSha256 = new string('Z', 64) }));
        Assert.False(Valid(delta with { DeltaLength = delta.Length }));
    }
}
