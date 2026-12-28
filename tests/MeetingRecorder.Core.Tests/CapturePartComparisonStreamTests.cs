using MeetingRecorder.Core.Services;
using NAudio.Wave;

namespace MeetingRecorder.Core.Tests;

public sealed class CapturePartComparisonStreamTests
{
    [Theory]
    [InlineData("same", true)]
    [InlineData("header", false)]
    [InlineData("payload", false)]
    [InlineData("shorter", false)]
    [InlineData("longer", false)]
    public void ComparesRegeneratedAudioWithoutWritingAnotherCopy(string change, bool equal)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "retained.wav");
            var samples = Enumerable.Range(0, 16000).Select(index => (float)Math.Sin(index / 50d) * .1f).ToArray();
            using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1)))
                writer.WriteSamples(samples, 0, samples.Length);
            var bytes = File.ReadAllBytes(path);
            if (change == "header") bytes[10] ^= 1;
            if (change == "payload") bytes[5000] ^= 1;
            if (change == "shorter") Array.Resize(ref bytes, bytes.Length - 1);
            if (change == "longer") Array.Resize(ref bytes, bytes.Length + 1);
            File.WriteAllBytes(path, bytes);
            using var retained = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var comparison = new CapturePartComparisonStream(retained);
            void Regenerate()
            {
                using (var writer = new WaveFileWriter(comparison, new WaveFormat(16000, 16, 1)))
                    writer.WriteSamples(samples, 0, samples.Length);
                comparison.Verify();
            }
            if (equal) Regenerate();
            else Assert.Throws<InvalidDataException>(Regenerate);
            Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.Single(Directory.EnumerateFiles(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
