using XISOSharp.BlockDevice;
using ZArchiveSharp;

namespace XISOSharp;

/// <summary>
/// Open ZArchive handle with random-access entry streams and a virtual XISO
/// sector-image view. Dispose it to release the archive file.
/// </summary>
public sealed class XisoZarArchive : IDisposable
{
    private readonly ZArchiveReader _reader;
    private readonly string _path;
    private bool _disposed;

    internal XisoZarArchive(string path, ZArchiveReader reader)
    {
        _path = path;
        _reader = reader;
    }

    /// <summary>Archive path as supplied to <see cref="XisoZarchive.Open"/>.</summary>
    public string Path => _path;

    /// <summary>
    /// Opens a seekable read-only stream over one file entry. The stream is
    /// valid until this archive is disposed.
    /// </summary>
    /// <param name="internalPath">Archive path (case-insensitive).</param>
    /// <exception cref="InvalidDataException">Path missing or is a directory.</exception>
    public Stream OpenEntryStream(string internalPath) =>
        OpenEntryStream(internalPath, removeUpdate: false);

    /// <summary>
    /// Opens a seekable read-only stream over one file entry, optionally
    /// filtering <c>$SystemUpdate</c> entries as not found.
    /// </summary>
    /// <param name="internalPath">Archive path (case-insensitive).</param>
    /// <param name="removeUpdate">Exclude <c>$SystemUpdate</c> entries.</param>
    public Stream OpenEntryStream(string internalPath, bool removeUpdate)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(internalPath);
        if (!XisoZarchive.TryResolveZarFile(_reader, internalPath, removeUpdate, out uint node, out _,
                out bool isDirectory))
            throw XisoPathErrors.NotFound(internalPath);
        if (isDirectory)
            throw new InvalidDataException($"Cannot open a directory as a file: {internalPath}");
        return _reader.OpenRead(node);
    }

    /// <summary>Reads a bounded range of a file entry into <paramref name="buffer"/>.</summary>
    /// <param name="internalPath">Archive file path.</param>
    /// <param name="fileOffset">Byte offset within the file.</param>
    /// <param name="buffer">Destination buffer.</param>
    /// <returns>Bytes actually read.</returns>
    public int ReadEntry(string internalPath, long fileOffset, Span<byte> buffer) =>
        ReadEntry(internalPath, fileOffset, buffer, removeUpdate: false);

    /// <summary>
    /// Reads a bounded range of a file entry, optionally filtering
    /// <c>$SystemUpdate</c> entries as not found.
    /// </summary>
    /// <param name="internalPath">Archive file path.</param>
    /// <param name="fileOffset">Byte offset within the file.</param>
    /// <param name="buffer">Destination buffer.</param>
    /// <param name="removeUpdate">Exclude <c>$SystemUpdate</c> entries.</param>
    /// <returns>Bytes actually read.</returns>
    public int ReadEntry(string internalPath, long fileOffset, Span<byte> buffer, bool removeUpdate)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(internalPath);
        ArgumentOutOfRangeException.ThrowIfNegative(fileOffset);
        if (!XisoZarchive.TryResolveZarFile(_reader, internalPath, removeUpdate, out uint node, out ulong size,
                out bool isDirectory))
            throw XisoPathErrors.NotFound(internalPath);
        if (isDirectory)
            throw new InvalidDataException($"Cannot read a directory as a file: {internalPath}");
        if (buffer.IsEmpty || (ulong)fileOffset >= size)
            return 0;
        int toRead = (int)Math.Min((ulong)buffer.Length, size - (ulong)fileOffset);
        ulong read = _reader.ReadFromFile(node, (ulong)fileOffset, buffer[..toRead]);
        return (int)read;
    }

    /// <summary>
    /// Creates an independent virtual XISO sector image over the same archive
    /// path. The returned device owns its own archive reader and can outlive this
    /// handle (each holds a shared <see cref="FileShare.Read"/> handle).
    /// </summary>
    public ZarBlockDevice OpenVirtualImage() => new(_path);

    /// <summary>
    /// Creates an independent virtual XISO sector image excluding
    /// <c>$SystemUpdate</c> directories and their subtrees when
    /// <paramref name="removeUpdate"/> is <c>true</c>.
    /// </summary>
    public ZarBlockDevice OpenVirtualImage(bool removeUpdate) => new(_path, FileShare.Read, removeUpdate);

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _reader.Dispose();
    }
}

/// <summary>Read-only delegating stream that disposes an owner handle on close.</summary>
internal sealed class OwnedZarStream(Stream inner, IDisposable owner) : Stream
{
    private bool _disposed;

    public override bool CanRead => !_disposed && inner.CanRead;

    public override bool CanSeek => !_disposed && inner.CanSeek;

    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return inner.Length;
        }
    }

    public override long Position
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return inner.Position;
        }
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            inner.Position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return inner.Read(buffer, offset, count);
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return inner.Read(buffer);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return inner.Seek(offset, origin);
    }

    public override void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        inner.Flush();
    }

    public override void SetLength(long value) =>
        throw new NotSupportedException("ZArchive entry streams are read-only.");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("ZArchive entry streams are read-only.");

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            inner.Dispose();
            owner.Dispose();
        }

        base.Dispose(disposing);
    }
}
