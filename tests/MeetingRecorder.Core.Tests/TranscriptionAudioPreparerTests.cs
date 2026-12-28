using MeetingRecorder.Core.Services;
using MeetingRecorder.ProcessingWorker;
using NAudio.Wave;

namespace MeetingRecorder.Core.Tests;

public sealed class TranscriptionAudioPreparerTests
{
    [Fact]
    public async Task InMemoryPcmPreparationMatchesExistingConversionForEverySampleValue()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source.wav");
            var output = Path.Combine(root, "output.wav");
            var samples = new byte[65536 * 2];
            for (var value = 0; value < 65536; value++)
            {
                samples[value * 2] = (byte)value;
                samples[value * 2 + 1] = (byte)(value >> 8);
            }
            using (var writer = new WaveFileWriter(source, new WaveFormat(16000, 16, 1))) writer.Write(samples, 0, samples.Length);
            var preparer = new TranscriptionAudioPreparer();
            await preparer.PrepareAsync(source, output);
            using var memory = preparer.PreparePcm16PartInMemory(source, 1024 * 1024, CancellationToken.None);
            using var reader = new WaveFileReader(output);
            var prepared = new byte[samples.Length];
            Assert.Equal(prepared.Length, reader.Read(prepared, 0, prepared.Length));
            Assert.NotEqual(samples, prepared); // Existing conversion changes some PCM values.
            Assert.Equal(await File.ReadAllBytesAsync(output), memory.ToArray());
            using var copy = new MemoryStream(memory.ToArray(), writable: false);
            Assert.Equal(WhisperNetTranscriptionProvider.AnalyzeAudioActivity(output),
                WhisperNetTranscriptionProvider.AnalyzeAudioActivity(copy));
            Assert.Equal(2, Directory.GetFiles(root).Length);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void InMemoryPcmPreparationRejectsUnboundedOrWrongFormatAudio()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var pcm = Path.Combine(root, "pcm.wav");
            var stereo = Path.Combine(root, "stereo.wav");
            using (var writer = new WaveFileWriter(pcm, new WaveFormat(16000, 16, 1))) writer.Write(new byte[8192], 0, 8192);
            CreateFloatStereoWave(stereo, TimeSpan.FromMilliseconds(100));
            var preparer = new TranscriptionAudioPreparer();
            Assert.Throws<InvalidDataException>(() => preparer.PreparePcm16PartInMemory(pcm, 8192, CancellationToken.None));
            Assert.Throws<InvalidDataException>(() => preparer.PreparePcm16PartInMemory(stereo, 1024 * 1024, CancellationToken.None));
            Assert.True(File.Exists(pcm) && File.Exists(stereo));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PrepareAsync_Converts_Float_Stereo_Audio_To_Whisper_Compatible_Pcm_Mono()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var sourcePath = Path.Combine(root, "input.wav");
        var outputPath = Path.Combine(root, "prepared.wav");
        CreateFloatStereoWave(sourcePath, TimeSpan.FromMilliseconds(500));

        var preparer = new TranscriptionAudioPreparer();

        await preparer.PrepareAsync(sourcePath, outputPath);

        using var reader = new WaveFileReader(outputPath);
        Assert.Equal(WaveFormatEncoding.Pcm, reader.WaveFormat.Encoding);
        Assert.Equal(16_000, reader.WaveFormat.SampleRate);
        Assert.Equal(1, reader.WaveFormat.Channels);
        Assert.Equal(16, reader.WaveFormat.BitsPerSample);
    }

    [Fact]
    public void AudioPreparationException_Exposes_Only_Fixed_Stage()
    {
        var exception = new AudioPreparationException("open_decoder", new ArgumentException("private input", "path"));

        Assert.Equal("open_decoder", exception.Stage);
        Assert.Equal("Audio preparation failed during open_decoder.", exception.Message);
        Assert.IsType<ArgumentException>(exception.InnerException);
    }

    private static void CreateFloatStereoWave(string path, TimeSpan duration)
    {
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2));
        var totalSamples = (int)(48_000 * duration.TotalSeconds * 2);
        var samples = Enumerable.Repeat(0.25f, totalSamples).ToArray();
        writer.WriteSamples(samples, 0, samples.Length);
    }
}
