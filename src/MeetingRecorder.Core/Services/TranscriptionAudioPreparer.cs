using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MeetingRecorder.Core.Services;

public sealed class TranscriptionAudioPreparer
{
    public const int WhisperSampleRate = 16_000;
    public const int WhisperChannelCount = 1;
    public const int WhisperBitsPerSample = 16;

    private readonly WavInputInspector _wavInputInspector;

    public TranscriptionAudioPreparer(WavInputInspector? wavInputInspector = null)
    {
        _wavInputInspector = wavInputInspector ?? new WavInputInspector();
    }

    public async Task<string> PrepareAsync(
        string sourceAudioPath,
        string preparedAudioPath,
        CancellationToken cancellationToken = default)
    {
        var result = await PrepareWithInspectionAsync(sourceAudioPath, preparedAudioPath, cancellationToken);
        return result.PreparedAudioPath;
    }

    // Split capture parts are already 16 kHz mono PCM. Preserve the existing
    // PCM-to-float-to-PCM conversion without writing a second WAV to disk.
    // The caller must keep the source stable for the lifetime of this call.
    internal MemoryStream PreparePcm16PartInMemory(string sourceAudioPath, int maximumBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maximumBytes <= 4096) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        var inspection = _wavInputInspector.Inspect(sourceAudioPath);
        if (inspection.Disposition != WavInputDisposition.Valid)
            throw new WavInputManualReviewException("The recording part needs review before transcription.");
        using var wave = new WaveFileReader(sourceAudioPath);
        if (wave.WaveFormat.Encoding != WaveFormatEncoding.Pcm || wave.WaveFormat.SampleRate != WhisperSampleRate ||
            wave.WaveFormat.Channels != WhisperChannelCount || wave.WaveFormat.BitsPerSample != WhisperBitsPerSample ||
            wave.Length <= 0 || wave.Length > maximumBytes - 4096L)
            throw new InvalidDataException("The recording part is not bounded speech PCM.");
        var output = new BoundedMemoryStream(checked((int)wave.Length + 4096), maximumBytes);
        try
        {
            using var reader = new AudioFileReader(sourceAudioPath);
            using (var writer = new WaveFileWriter(new LeaveOpenStream(output),
                       new WaveFormat(WhisperSampleRate, WhisperBitsPerSample, WhisperChannelCount)))
            {
                var buffer = new float[8192];
                int read;
                while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteSamples(buffer, 0, read);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            output.Position = 0;
            return output;
        }
        catch { output.Dispose(); throw; }
    }

    public async Task<PreparedAudioResult> PrepareWithInspectionAsync(
        string sourceAudioPath,
        string preparedAudioPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(sourceAudioPath))
        {
            throw new ArgumentException("A source audio path is required.", nameof(sourceAudioPath));
        }

        if (!File.Exists(sourceAudioPath))
        {
            throw new FileNotFoundException("The source audio file does not exist.", sourceAudioPath);
        }

        var preparationStage = "prepare_output";
        WavInputInspection inspection;
        var normalizedSourcePath = string.Empty;
        var decoderSourcePath = sourceAudioPath;
        try
        {
            var outputDirectory = Path.GetDirectoryName(preparedAudioPath)
                ?? throw new InvalidOperationException("Prepared audio path must include a directory.");
            Directory.CreateDirectory(outputDirectory);
            normalizedSourcePath = preparedAudioPath + ".normalized-source.wav";

            preparationStage = "inspect";
            inspection = _wavInputInspector.Inspect(sourceAudioPath);
            preparationStage = "normalize_input";
            decoderSourcePath = await _wavInputInspector.CreateNormalizedTemporaryCopyAsync(
                sourceAudioPath,
                normalizedSourcePath,
                inspection,
                cancellationToken);

            preparationStage = "open_decoder";
            using var reader = new AudioFileReader(decoderSourcePath);
            ISampleProvider sampleProvider = reader;

            preparationStage = "convert";
            sampleProvider = MatchChannelCount(sampleProvider, WhisperChannelCount);
            if (sampleProvider.WaveFormat.SampleRate != WhisperSampleRate)
            {
                sampleProvider = new WdlResamplingSampleProvider(sampleProvider, WhisperSampleRate);
            }

            using var writer = new WaveFileWriter(
                preparedAudioPath,
                new WaveFormat(WhisperSampleRate, WhisperBitsPerSample, WhisperChannelCount));

            var buffer = new float[8192];
            int samplesRead;
            while ((samplesRead = sampleProvider.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteSamples(buffer, 0, samplesRead);
            }

            return new PreparedAudioResult(preparedAudioPath, inspection);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not WavInputManualReviewException)
        {
            throw new AudioPreparationException(preparationStage, exception);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(normalizedSourcePath) &&
                !string.Equals(decoderSourcePath, sourceAudioPath, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(normalizedSourcePath))
            {
                File.Delete(normalizedSourcePath);
            }
        }
    }

    private static ISampleProvider MatchChannelCount(ISampleProvider provider, int targetChannelCount)
    {
        if (provider.WaveFormat.Channels == targetChannelCount)
        {
            return provider;
        }

        if (provider.WaveFormat.Channels == 2 && targetChannelCount == 1)
        {
            return new StereoToMonoSampleProvider(provider);
        }

        if (provider.WaveFormat.Channels == 1 && targetChannelCount == 2)
        {
            return new MonoToStereoSampleProvider(provider);
        }

        throw new InvalidOperationException(
            $"Unable to convert audio from {provider.WaveFormat.Channels} channels to {targetChannelCount} channels.");
    }

    private sealed class BoundedMemoryStream(int capacity, int maximumBytes) : MemoryStream(capacity)
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
        public override void SetLength(long value)
        {
            if (value > maximumBytes) throw new IOException("Prepared recording part exceeds its memory limit.");
            base.SetLength(value);
        }
        private void Check(int count)
        {
            if (Position > maximumBytes - (long)count) throw new IOException("Prepared recording part exceeds its memory limit.");
        }
    }

    private sealed class LeaveOpenStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
    }
}

public sealed class AudioPreparationException : IOException
{
    public AudioPreparationException(string stage, Exception innerException)
        : base($"Audio preparation failed during {stage}.", innerException)
    {
        Stage = stage;
    }

    public string Stage { get; }
}

public sealed record PreparedAudioResult(string PreparedAudioPath, WavInputInspection InputInspection);
