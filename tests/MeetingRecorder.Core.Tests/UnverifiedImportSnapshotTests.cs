using System.Security.Cryptography;
using System.Text;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class UnverifiedImportSnapshotTests
{
    [Fact]
    public void PreservesBytesAndRendersUntrustedTextAsCode()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"segments\":[{\"start\":\"00:00:00\",\"end\":\"00:00:01\",\"text\":\"<script>bad</script>\\n# title\"}],\"language\":\"en\"}");
        var result = UnverifiedImportSnapshot.Read(bytes, "session");
        Assert.NotNull(result);
        Assert.Equal(bytes, result!.Original);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), result.Hash);
        var markdown = Encoding.UTF8.GetString(result.Markdown);
        Assert.Contains("Unverified transcript snapshot", markdown);
        Assert.Contains("    <script>bad</script>\n    # title", markdown);
        bytes[0] = 0;
        Assert.NotEqual(bytes, result.Original);
    }

    [Theory]
    [InlineData("{\"segments\":[],\"language\":\"en\"}")]
    [InlineData("{\"segments\":[],\"Segments\":[],\"language\":\"en\"}")]
    [InlineData("{\"segments\":[{\"text\":\"x\"}],\"sessionId\":\"another\"}")]
    [InlineData("not json")]
    public void RejectsAmbiguousOrInvalidSnapshots(string json)
    {
        Assert.Null(UnverifiedImportSnapshot.Read(Encoding.UTF8.GetBytes(json), "session"));
    }
}
