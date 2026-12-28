namespace MeetingRecorder.Core.Services;

// Receives a regenerated WAV without writing it to disk. WaveFileWriter first
// writes a provisional header and later rewrites it, so the prefix is compared
// only after finalization; the rest is compared as it is produced.
internal sealed class CapturePartComparisonStream(FileStream retained) : Stream
{
    private const int PrefixSize = 4096;
    private readonly byte[] _prefix = new byte[PrefixSize];
    private readonly bool[] _written = new bool[PrefixSize];
    private readonly byte[] _scratch = new byte[64 * 1024];
    private long _position;
    private long _length;

    public override bool CanRead => false;
    public override bool CanSeek => true;
    public override bool CanWrite => true;
    public override long Length => _length;
    public override long Position
    {
        get => _position;
        set { if (value < 0) throw new ArgumentOutOfRangeException(nameof(value)); _position = value; }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (_position > retained.Length || buffer.Length > retained.Length - _position)
            throw new InvalidDataException("Regenerated audio is longer than the retained part.");
        while (!buffer.IsEmpty)
        {
            if (_position < PrefixSize)
            {
                var count = (int)Math.Min(buffer.Length, PrefixSize - _position);
                buffer[..count].CopyTo(_prefix.AsSpan((int)_position, count));
                Array.Fill(_written, true, (int)_position, count);
                _position += count;
                buffer = buffer[count..];
            }
            else
            {
                var count = Math.Min(buffer.Length, _scratch.Length);
                ReadExactly(_scratch.AsSpan(0, count), _position);
                if (!buffer[..count].SequenceEqual(_scratch.AsSpan(0, count)))
                    throw new InvalidDataException("Regenerated audio differs from the retained part.");
                _position += count;
                buffer = buffer[count..];
            }
            _length = Math.Max(_length, _position);
        }
    }

    internal void Verify()
    {
        if (_length != retained.Length) throw new InvalidDataException("Regenerated audio length differs from the retained part.");
        var prefixLength = (int)Math.Min(_length, PrefixSize);
        if (_written.AsSpan(0, prefixLength).Contains(false)) throw new InvalidDataException("Regenerated audio has unwritten bytes.");
        ReadExactly(_scratch.AsSpan(0, prefixLength), 0);
        if (!_prefix.AsSpan(0, prefixLength).SequenceEqual(_scratch.AsSpan(0, prefixLength)))
            throw new InvalidDataException("Regenerated audio header differs from the retained part.");
    }

    private void ReadExactly(Span<byte> destination, long offset)
    {
        while (!destination.IsEmpty)
        {
            var count = RandomAccess.Read(retained.SafeFileHandle, destination, offset);
            if (count <= 0) throw new EndOfStreamException("Retained audio ended during comparison.");
            offset += count;
            destination = destination[count..];
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        return Position;
    }

    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
