using System.Text;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CapturePartOwnerRecordTests
{
    private static CapturePartOwnerRecord.Owner ValidOwner() => new(1,
        Guid.Parse("639dcffa-b1d4-42a2-a98c-596f960e7832"), "20261215-aabbcc", 1,
        "part-0001.wav.246ed9bc5ebf49c4a824b7cfc8763691.tmp", "part-0001.wav", "A1234567:0011223344556677", "A1234567:1111223344556677", new string('A', 64));

    [Fact]
    public void RoundTripsStrictReceipt()
    {
        var owner = ValidOwner();
        var bytes = CapturePartOwnerRecord.Encode(owner);
        Assert.NotNull(bytes);
        Assert.Equal(owner, CapturePartOwnerRecord.Read(bytes));
    }

    [Fact]
    public void RejectsForeignNamesIdentitiesAndDuplicateFields()
    {
        var owner = ValidOwner();
        Assert.Null(CapturePartOwnerRecord.Encode(owner with { TemporaryName = "../outside.tmp" }));
        Assert.Null(CapturePartOwnerRecord.Encode(owner with { TemporaryName = "part-0001.wav.tmp" }));
        Assert.Null(CapturePartOwnerRecord.Encode(owner with { DestinationName = "part-0002.wav" }));
        Assert.Null(CapturePartOwnerRecord.Encode(owner with { SessionId = "../other" }));
        Assert.Null(CapturePartOwnerRecord.Encode(owner with { Generation = Guid.Empty }));
        Assert.Null(CapturePartOwnerRecord.Encode(owner with { Identity = "A1234567:0000000000000000" }));
        Assert.Null(CapturePartOwnerRecord.Encode(owner with { ReceiptIdentity = "invalid" }));
        Assert.Null(CapturePartOwnerRecord.Encode(owner with { InputRevision = "invalid" }));
        var valid = Encoding.UTF8.GetString(CapturePartOwnerRecord.Encode(owner)!);
        Assert.Null(CapturePartOwnerRecord.Read(Encoding.UTF8.GetBytes(valid.Insert(1, "\"version\":1,"))));
        Assert.Null(CapturePartOwnerRecord.Read(Encoding.UTF8.GetBytes(valid.Insert(1, "\"extra\":true,"))));
        Assert.Null(CapturePartOwnerRecord.Read(new byte[4097]));
    }
}
