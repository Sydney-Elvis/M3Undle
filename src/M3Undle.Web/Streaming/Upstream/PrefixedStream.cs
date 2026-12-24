namespace M3Undle.Web.Streaming.Upstream;

// Replays bytes already read from a stream, then continues with the stream itself.
internal sealed class PrefixedStream(ReadOnlyMemory<byte> prefix, Stream inner) : Stream
{
    private ReadOnlyMemory<byte> _prefix = prefix;
    private readonly Stream _inner = inner;
    private int _prefixOffset;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        if (buffer.Length - offset < count)
            throw new ArgumentException("Offset and count must refer to a valid range in the buffer.");

        if (_prefixOffset < _prefix.Length)
        {
            var bytesToCopy = Math.Min(count, _prefix.Length - _prefixOffset);
            _prefix.Span.Slice(_prefixOffset, bytesToCopy).CopyTo(buffer.AsSpan(offset, bytesToCopy));
            _prefixOffset += bytesToCopy;
            return bytesToCopy;
        }

        return _inner.Read(buffer, offset, count);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        if (buffer.Length - offset < count)
            throw new ArgumentException("Offset and count must refer to a valid range in the buffer.");

        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_prefixOffset < _prefix.Length)
        {
            var bytesToCopy = Math.Min(buffer.Length, _prefix.Length - _prefixOffset);
            _prefix.Span.Slice(_prefixOffset, bytesToCopy).CopyTo(buffer.Span[..bytesToCopy]);
            _prefixOffset += bytesToCopy;
            return ValueTask.FromResult(bytesToCopy);
        }

        return _inner.ReadAsync(buffer, cancellationToken);
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override ValueTask DisposeAsync() => _inner.DisposeAsync();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _inner.Dispose();

        base.Dispose(disposing);
    }
}
