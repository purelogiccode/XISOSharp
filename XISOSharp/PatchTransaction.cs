using System.Buffers;
using System.Runtime.InteropServices;

namespace XISOSharp;

/// <summary>
/// Transactional write helper for in-place image patching: snapshots the
/// original bytes of every range before it is overwritten into a temporary
/// undo journal so a failure or cancellation can restore the image exactly.
/// </summary>
/// <remarks>
/// The journal lives in the system temporary directory and is rewritten in
/// reverse order during <see cref="Rollback"/>, so overlapping phase writes
/// (for example a table rewrite followed by a header record patch) restore the
/// true pre-patch bytes. Appended data is removed by truncating back to the
/// length captured at construction. On success <see cref="Commit"/> flushes
/// the image and discards the journal.
/// </remarks>
internal sealed class PatchTransaction : IDisposable
{
    private const int ChunkSize = 64 * 1024;

    private readonly FileStream _stream;
    private readonly long _originalLength;
    private readonly CancellationToken _cancellationToken;
    private readonly List<UndoRecord> _records = [];
    private FileStream? _journal;
    private string? _journalPath;
    private long _journalWritePosition;
    private bool _committed;
    private bool _disposed;

    internal PatchTransaction(FileStream stream, CancellationToken cancellationToken)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _cancellationToken = cancellationToken;
        _originalLength = stream.Length;
    }

    /// <summary>Current image length (including any growth applied through <see cref="EnsureLength"/>).</summary>
    internal long Length => _stream.Length;

    /// <summary>
    /// Extends the image to <paramref name="length"/> when it is longer than the
    /// current length. Rollback truncates back to the original length.
    /// </summary>
    internal void EnsureLength(long length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length <= _stream.Length)
            return;

        _cancellationToken.ThrowIfCancellationRequested();
        _stream.SetLength(length);
    }

    /// <summary>
    /// Writes <paramref name="data"/> at an absolute image offset, snapshotting
    /// any overwritten bytes that existed before the transaction started.
    /// </summary>
    internal void Write(long offset, ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        int index = 0;
        while (index < data.Length)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(ChunkSize, data.Length - index);
            WriteChunk(offset + index, data.Slice(index, count));
            index += count;
        }
    }

    /// <summary>Writes a byte array at an absolute image offset.</summary>
    internal void Write(long offset, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        Write(offset, data.AsSpan());
    }

    /// <summary>Fills a range with <paramref name="fill"/> bytes transactionally.</summary>
    internal void Wipe(long offset, long length, byte fill)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (length <= 0)
            return;

        int chunkLength = (int)Math.Min(length, ChunkSize);
        byte[] chunk = new byte[chunkLength];
        Array.Fill(chunk, fill);
        long position = offset;
        long remaining = length;
        while (remaining > 0)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            int count = (int)Math.Min(chunk.Length, remaining);
            WriteChunk(position, chunk.AsSpan(0, count));
            position += count;
            remaining -= count;
        }
    }

    /// <summary>Reads up to <paramref name="buffer"/>.Length bytes at an offset.</summary>
    internal int ReadAt(long offset, Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (offset < 0 || offset >= _stream.Length)
            return 0;

        _stream.Seek(offset, SeekOrigin.Begin);
        int total = 0;
        while (total < buffer.Length)
        {
            int read = _stream.Read(buffer[total..]);
            if (read <= 0)
                break;
            total += read;
        }

        return total;
    }

    /// <summary>Reads exactly <paramref name="buffer"/>.Length bytes at an offset.</summary>
    internal void ReadExact(long offset, Span<byte> buffer)
    {
        int read = ReadAt(offset, buffer);
        if (read != buffer.Length)
            throw new EndOfStreamException("Unexpected end of image while reading a directory table.");
    }

    /// <summary>Attempts to read exactly <paramref name="buffer"/>.Length bytes from an offset.</summary>
    internal bool TryRead(long offset, Span<byte> buffer) =>
        ReadAt(offset, buffer) == buffer.Length;

    /// <summary>Flushes the image and marks the transaction as permanently applied.</summary>
    internal void Commit()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_committed)
            return;

        _cancellationToken.ThrowIfCancellationRequested();
        _stream.Flush();
        _committed = true;
        DisposeJournal();
    }

    /// <summary>
    /// Restores every journaled byte range in reverse order and truncates the
    /// image back to its original length. Safe to call after a failed write or
    /// cancellation, before the transaction is disposed.
    /// </summary>
    internal void Rollback()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_committed)
            throw new InvalidOperationException("Cannot roll back a committed patch transaction.");

        if (_journal is not null)
        {
            _journal.Flush();
            for (int index = _records.Count - 1; index >= 0; index--)
            {
                UndoRecord record = _records[index];
                byte[] buffer = ArrayPool<byte>.Shared.Rent(record.Length);
                try
                {
                    _journal.Seek(record.JournalOffset, SeekOrigin.Begin);
                    int read = 0;
                    while (read < record.Length)
                    {
                        int n = _journal.Read(buffer, read, record.Length - read);
                        if (n <= 0)
                            throw new IOException("Undo journal ended unexpectedly during rollback.");
                        read += n;
                    }

                    _stream.Seek(record.ImageOffset, SeekOrigin.Begin);
                    _stream.Write(buffer, 0, record.Length);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }

        _stream.Flush();
        if (_stream.Length != _originalLength)
            _stream.SetLength(_originalLength);
        _stream.Flush();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        DisposeJournal();
    }

    private void WriteChunk(long offset, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
            return;

        long writeEnd = checked(offset + data.Length);
        long snapshotStart = Math.Max(0, offset);
        long snapshotEnd = Math.Min(_originalLength, writeEnd);
        if (snapshotEnd > snapshotStart)
        {
            int snapshotLength = checked((int)(snapshotEnd - snapshotStart));
            byte[] original = ArrayPool<byte>.Shared.Rent(snapshotLength);
            try
            {
                _stream.Seek(snapshotStart, SeekOrigin.Begin);
                int read = 0;
                while (read < snapshotLength)
                {
                    int n = _stream.Read(original, read, snapshotLength - read);
                    if (n <= 0)
                        throw new EndOfStreamException("Unexpected end of image while recording undo data.");
                    read += n;
                }

                FileStream journal = EnsureJournal();
                long journalOffset = _journalWritePosition;
                journal.Seek(journalOffset, SeekOrigin.Begin);
                journal.Write(original, 0, snapshotLength);
                _journalWritePosition += snapshotLength;
                _records.Add(new UndoRecord(snapshotStart, journalOffset, snapshotLength));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(original);
            }
        }

        _stream.Seek(offset, SeekOrigin.Begin);
        _stream.Write(data);
    }

    private FileStream EnsureJournal()
    {
        if (_journal is not null)
            return _journal;

        _journalPath = Path.Combine(Path.GetTempPath(),
            $"xisosh-patch-undo-{Guid.NewGuid():N}.tmp");
        _journal = new FileStream(
            _journalPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            65536,
            FileOptions.DeleteOnClose);
        return _journal;
    }

    private void DisposeJournal()
    {
        if (_journal is null)
            return;

        _journal.Dispose();
        _journal = null;
        if (_journalPath is not null)
        {
            try
            {
                if (File.Exists(_journalPath))
                    File.Delete(_journalPath);
            }
            catch (IOException)
            {
                // Best effort; DeleteOnClose normally removed it already.
            }
            catch (UnauthorizedAccessException)
            {
                // Best effort cleanup.
            }

            _journalPath = null;
        }
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct UndoRecord(long ImageOffset, long JournalOffset, int Length);
}
