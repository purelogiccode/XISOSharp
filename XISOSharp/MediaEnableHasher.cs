using System.Buffers;
using System.Security.Cryptography;

namespace XISOSharp;

/// <summary>
/// Streams a file through the same deterministic <c>.xbe</c> media-enable patch that
/// <see cref="XisoWriter"/> applies during create/rewrite and hashes the resulting bytes.
/// Used by <see cref="XisoValidator"/> so post-conversion checksum verification accepts
/// the intentional patch instead of reporting a false checksum mismatch.
/// </summary>
internal static class MediaEnableHasher
{
    /// <summary>Overlap retained between chunks so a pattern spanning a boundary is patched.</summary>
    private const int Overlap = Constants.MediaEnableLength - 1;

    /// <summary>
    /// Computes the hash of <paramref name="length"/> bytes read through
    /// <paramref name="read"/> after applying the media-enable patch.
    /// </summary>
    /// <param name="algorithm">Hash algorithm to use.</param>
    /// <param name="length">Exact number of file bytes to consume.</param>
    /// <param name="read">Reads up to the requested count into the buffer at the given offset.</param>
    /// <returns>The hash of the patched file data.</returns>
    /// <exception cref="TruncatedCopyException">The source ended before <paramref name="length"/> bytes.</exception>
    internal static byte[] ComputeHash(HashAlgorithmName algorithm, long length,
        Func<byte[], int, int, int> read)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentNullException.ThrowIfNull(read);

        using HashAlgorithm hasher = CreateHashAlgorithm(algorithm);
        if (length == 0)
        {
            return hasher.ComputeHash(Array.Empty<byte>());
        }

        // Match XisoWriter.WriteFileData's chunking so the patched byte stream is identical.
        int bufSize = Math.Max(Constants.SectorSize, Constants.ReadWriteBufferSize) + 1;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufSize + 1);
        try
        {
            BoyerMoore matcher = new(Constants.MediaEnable);
            matcher.Init();
            long remaining = length;
            int written = 0;

            while (remaining > 0)
            {
                int toRead = (int)Math.Min(remaining, bufSize - written);
                int n = read(buffer, written, toRead);
                if (n <= 0)
                {
                    throw new TruncatedCopyException(length, length - remaining);
                }

                remaining -= n;
                int available = written + n;
                buffer[available] = 0;

                int searchPos = 0;
                while (searchPos < available)
                {
                    int found = matcher.Search(buffer, searchPos, available - searchPos);
                    if (found < 0) break;
                    buffer[found + Constants.MediaEnableBytePos] = Constants.MediaEnableByte;
                    searchPos = found + Constants.MediaEnableLength;
                }

                if (remaining > 0)
                {
                    int emit = available - Overlap;
                    if (emit > 0)
                    {
                        hasher.TransformBlock(buffer, 0, emit, null, 0);
                        Array.Copy(buffer, emit, buffer, 0, Overlap);
                        written = Overlap;
                    }
                    else
                    {
                        written = available;
                    }
                }
                else
                {
                    hasher.TransformBlock(buffer, 0, available, null, 0);
                    written = 0;
                }
            }

            hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return hasher.Hash ?? Array.Empty<byte>();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static HashAlgorithm CreateHashAlgorithm(HashAlgorithmName algorithm)
    {
        if (algorithm == HashAlgorithmName.MD5) return MD5.Create();
        if (algorithm == HashAlgorithmName.SHA256) return SHA256.Create();
        if (algorithm == HashAlgorithmName.SHA1) return SHA1.Create();
        if (algorithm == HashAlgorithmName.SHA384) return SHA384.Create();
        if (algorithm == HashAlgorithmName.SHA512) return SHA512.Create();

        throw new NotSupportedException($"Hash algorithm '{algorithm.Name}' is not supported.");
    }
}

/// <summary>
/// Write-only stream sink that applies the same deterministic <c>.xbe</c>
/// media-enable patch and hashes the result. Used for containers that only offer
/// a push-style file reader (STFS).
/// </summary>
internal sealed class MediaEnableHashStream : Stream
{
    private readonly HashAlgorithm _hasher;
    private readonly BoyerMoore _matcher;
    private readonly byte[] _buffer;
    private readonly int _bufferSize;
    private int _written;
    private bool _finished;

    /// <summary>Creates a sink for <paramref name="algorithm"/>.</summary>
    internal MediaEnableHashStream(HashAlgorithmName algorithm)
    {
        _hasher = MediaEnableHasher.CreateHashAlgorithm(algorithm);
        _matcher = new BoyerMoore(Constants.MediaEnable);
        _matcher.Init();
        _bufferSize = Math.Max(Constants.SectorSize, Constants.ReadWriteBufferSize) + 1;
        _buffer = new byte[_bufferSize + 1];
    }

    /// <inheritdoc />
    public override bool CanRead => false;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => true;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Flushes the retained window and returns the final hash.</summary>
    internal byte[] Finish()
    {
        if (_finished)
        {
            throw new InvalidOperationException("Hash stream already finished.");
        }

        Process(final: true);
        _hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        _finished = true;
        return _hasher.Hash ?? Array.Empty<byte>();
    }

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset > buffer.Length - count)
        {
            throw new ArgumentException("Offset and count exceed the buffer length.");
        }

        if (_finished)
        {
            throw new InvalidOperationException("Hash stream already finished.");
        }

        while (count > 0)
        {
            int space = _bufferSize - _written;
            int take = Math.Min(space, count);
            Buffer.BlockCopy(buffer, offset, _buffer, _written, take);
            _written += take;
            offset += take;
            count -= take;
            if (_written == _bufferSize)
            {
                Process(final: false);
            }
        }
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hasher.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Process(bool final)
    {
        int available = _written;
        if (available == 0)
        {
            return;
        }

        _buffer[available] = 0;
        int searchPos = 0;
        while (searchPos < available)
        {
            int found = _matcher.Search(_buffer, searchPos, available - searchPos);
            if (found < 0)
            {
                break;
            }

            _buffer[found + Constants.MediaEnableBytePos] = Constants.MediaEnableByte;
            searchPos = found + Constants.MediaEnableLength;
        }

        if (!final)
        {
            const int overlap = Constants.MediaEnableLength - 1;
            int emit = available - overlap;
            if (emit > 0)
            {
                _hasher.TransformBlock(_buffer, 0, emit, null, 0);
                Buffer.BlockCopy(_buffer, emit, _buffer, 0, overlap);
                _written = overlap;
            }
            else
            {
                _written = available;
            }
        }
        else
        {
            _hasher.TransformBlock(_buffer, 0, available, null, 0);
            _written = 0;
        }
    }
}
