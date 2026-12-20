using XISOSharp.Interfaces;

namespace XISOSharp.BlockDevice;

/// <summary>
/// Seekable writable <see cref="Stream"/> adapter over an <see cref="IBlockDevice"/>.
/// Used internally by stream-oriented writers and patchers so callers can
/// target memory, file-backed or virtual devices without temporary files.
/// </summary>
internal sealed class WritableBlockDeviceStream : Stream
{
    private readonly IBlockDevice _device;
    private long _position;
    private long _logicalLength;
    private bool _disposed;

    internal WritableBlockDeviceStream(IBlockDevice device)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _logicalLength = device.Length;
    }

    public override bool CanRead => !_disposed;

    public override bool CanSeek => !_disposed;

    public override bool CanWrite => !_disposed;

    public override long Length
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _logicalLength;
        }
    }

    public override long Position
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _position;
        }
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty || _position >= _logicalLength)
            return 0;

        int toRead = (int)Math.Min(buffer.Length, _logicalLength - _position);
        int read = _device.Read(_position, buffer[..toRead]);
        if (read < 0)
            read = 0;
        _position += read;
        return read;
    }

    public override void Write(byte[] buffer, int offset, int count) =>
        Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty)
            return;

        if (_position > _logicalLength)
            ZeroRange(_logicalLength, _position - _logicalLength);

        _device.Write(_position, buffer);
        _position += buffer.Length;
        if (_position > _logicalLength)
            _logicalLength = _position;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _logicalLength + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, "Invalid seek origin."),
        };
        if (target < 0)
            throw new IOException("An attempt was made to move the position before the beginning of the stream.");
        _position = target;
        return _position;
    }

    public override void SetLength(long value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        if (value < _logicalLength)
        {
            ZeroRange(value, _logicalLength - value);
            _logicalLength = value;
            return;
        }

        if (value > _logicalLength)
        {
            ZeroRange(_logicalLength, value - _logicalLength);
            _logicalLength = value;
        }
    }

    public override void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private void ZeroRange(long offset, long length)
    {
        if (length <= 0)
            return;
        byte[] zeros = new byte[(int)Math.Min(65536, length)];
        long remaining = length;
        long position = offset;
        while (remaining > 0)
        {
            int count = (int)Math.Min(zeros.Length, remaining);
            _device.Write(position, zeros.AsSpan(0, count));
            position += count;
            remaining -= count;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _disposed = true;
        base.Dispose(disposing);
    }
}
