namespace Jalium.Works.Output;

/// <summary>Feeds the tail a byte at a time so the decoder controls how much of it to consume.</summary>
internal sealed class NativePdfDeflatePayload(ReadOnlyMemory<byte> bytes) : Stream
{
    private int _position;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => bytes.Length;
    public override long Position { get => _position; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        if (_position == bytes.Length) throw NativePdfStructure.Invalid();
        // Avoid reader look-ahead across a possible trailer. Requesting more bytes at EOF means
        // the inflater has not found the end of the deflate payload.
        int beforeTrailer = bytes.Length - 4 - _position;
        int count = beforeTrailer > 0 ? Math.Min(beforeTrailer, buffer.Length) : 1;
        bytes.Span.Slice(_position, count).CopyTo(buffer);
        _position += count;
        return count;
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
