using System.Text;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class CapturePartReclaimRecordTests
{
    private static CapturePartReclaimRecord.Intent ValidIntent()
    {
        var orphan = "part-0001.wav.246ed9bc5ebf49c4a824b7cfc8763691.tmp.owner";
        var candidate = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "candidate", "part-0001.wav.742a960862504c6d856f90502944fa23.tmp.owner"));
        return new(1, Guid.Parse("639dcffa-b1d4-42a2-a98c-596f960e7832"), "session-1", 1, new string('A', 64),
            orphan, "A1234567:0011223344556677", new string('B', 64), "A1234567:1011223344556677",
            candidate, "A1234567:2011223344556677", new string('C', 64), "A1234567:3011223344556677",
            new string('D', 64), 1234, "A1234567:4011223344556677");
    }

    [Fact]
    public void RoundTripsBoundedIntent()
    {
        var intent = ValidIntent();
        var bytes = CapturePartReclaimRecord.Encode(intent);
        Assert.NotNull(bytes);
        Assert.Equal(intent, CapturePartReclaimRecord.Read(bytes));
    }

    [Fact]
    public void RejectsForeignPathsInvalidIdentitiesAndEditedFields()
    {
        var intent = ValidIntent();
        Assert.Null(CapturePartReclaimRecord.Encode(intent with { OrphanOwnerName = "../outside.owner" }));
        Assert.Null(CapturePartReclaimRecord.Encode(intent with { CandidateOwnerPath = "relative.owner" }));
        Assert.Null(CapturePartReclaimRecord.Encode(intent with { OrphanLength = -1 }));
        Assert.Null(CapturePartReclaimRecord.Encode(intent with { JournalIdentity = "invalid" }));
        Assert.Null(CapturePartReclaimRecord.Encode(intent with { CandidateHash = "invalid" }));
        var valid = Encoding.UTF8.GetString(CapturePartReclaimRecord.Encode(intent)!);
        Assert.Null(CapturePartReclaimRecord.Read(Encoding.UTF8.GetBytes(valid.Insert(1, "\"version\":1,"))));
        Assert.Null(CapturePartReclaimRecord.Read(Encoding.UTF8.GetBytes(valid.Insert(1, "\"extra\":true,"))));
        Assert.Null(CapturePartReclaimRecord.Read(new byte[8193]));
    }
}
