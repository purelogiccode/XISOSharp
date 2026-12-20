using System.Buffers.Binary;
using System.Text;
using XISOSharp.DataStructures;
using XISOSharp.Interfaces;
using ZArchiveSharp;

namespace XISOSharp.BlockDevice;

/// <summary>
/// Random-access virtual XISO view over a ZArchive (<c>.zar</c>). The archive
/// name tree is materialized into an in-memory XDVDFS layout (volume header,
/// ECMA-119 descriptors, directory tables) while file data is served lazily
/// from <see cref="ZArchiveReader.ReadFromFile"/> through its decompressed
/// block cache. The result is a normal sector image that every
/// <see cref="IBlockDevice"/>/stream-based reader API can consume without
/// extracting the archive to disk.
/// </summary>
public sealed class ZarBlockDevice : IBlockDevice
{
    private readonly ZArchiveReader _reader;
    private readonly Segment[] _segments;
    private readonly long _length;
    private bool _disposed;

    /// <summary>Opens <paramref name="zarPath"/> as a virtual XISO sector image.</summary>
    /// <param name="zarPath">Path to the <c>.zar</c> archive.</param>
    /// <param name="share">File sharing mode for the archive.</param>
    /// <exception cref="ArgumentException"><paramref name="zarPath"/> is empty.</exception>
    /// <exception cref="FileNotFoundException">The archive does not exist.</exception>
    /// <exception cref="InvalidDataException">The archive is invalid or has entries XISO cannot represent.</exception>
    public ZarBlockDevice(string zarPath, FileShare share = FileShare.Read) : this(zarPath, share, removeUpdate: false)
    {
    }

    /// <summary>
    /// Opens <paramref name="zarPath"/> as a virtual XISO sector image, optionally
    /// excluding <c>$SystemUpdate</c> directories and their subtrees.
    /// </summary>
    public ZarBlockDevice(string zarPath, FileShare share, bool removeUpdate)
        : this(OpenReaderOrThrow(zarPath, share), removeUpdate)
    {
    }

    /// <summary>
    /// Opens a seekable ZArchive stream as a virtual XISO sector image.
    /// </summary>
    /// <param name="zarStream">Seekable archive stream.</param>
    /// <param name="leaveOpen">
    /// Keep <paramref name="zarStream"/> open when the device is disposed
    /// (default <c>false</c>: the device owns the stream on success).
    /// </param>
    /// <param name="removeUpdate">Exclude <c>$SystemUpdate</c> directories and their subtrees.</param>
    /// <exception cref="ArgumentNullException"><paramref name="zarStream"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The stream is not readable or seekable.</exception>
    /// <exception cref="InvalidDataException">The archive is invalid.</exception>
    public ZarBlockDevice(Stream zarStream, bool leaveOpen = false, bool removeUpdate = false)
        : this(OpenStreamReaderOrThrow(zarStream, leaveOpen), removeUpdate)
    {
    }

    private static ZArchiveReader OpenReaderOrThrow(string zarPath, FileShare share)
    {
        ArgumentException.ThrowIfNullOrEmpty(zarPath);
        ZArchiveReader? reader = ZArchiveReader.TryOpen(
            zarPath,
            new ZArchiveReaderOptions { FileShare = share },
            out ZArchiveOpenFailure failure);
        if (reader is not null && failure == ZArchiveOpenFailure.None)
            return reader;

        throw failure switch
        {
            ZArchiveOpenFailure.FileNotFound => new FileNotFoundException($"ZArchive not found: {zarPath}", zarPath),
            ZArchiveOpenFailure.AccessDenied => new UnauthorizedAccessException(
                $"Access denied reading ZArchive: {zarPath}"),
            _ => new InvalidDataException($"Invalid ZArchive '{zarPath}': {failure}."),
        };
    }

    private static ZArchiveReader OpenStreamReaderOrThrow(Stream zarStream, bool leaveOpen)
    {
        ArgumentNullException.ThrowIfNull(zarStream);
        if (!zarStream.CanRead || !zarStream.CanSeek)
            throw new ArgumentException("ZArchive stream must be readable and seekable.", nameof(zarStream));

        ZArchiveReader? reader = ZArchiveReader.TryOpen(
            zarStream,
            leaveOpen,
            new ZArchiveReaderOptions(),
            out ZArchiveOpenFailure failure);
        if (reader is not null && failure == ZArchiveOpenFailure.None)
            return reader;

        throw failure switch
        {
            ZArchiveOpenFailure.InvalidStream or ZArchiveOpenFailure.InvalidPath =>
                new ArgumentException("ZArchive stream must be readable, seekable and non-empty.", nameof(zarStream)),
            _ => new InvalidDataException($"Invalid ZArchive stream: {failure}."),
        };
    }

    private ZarBlockDevice(ZArchiveReader reader, bool removeUpdate)
    {
        _reader = reader;
        try
        {
            Node root = BuildTree(reader, ZArchiveReader.RootNode, string.Empty, "/", 0, removeUpdate);
            ComputeTableSizes(root);
            uint nextSector = Constants.RootDirectorySector;
            AssignDirectorySectors(root, ref nextSector);
            List<Segment> segments = [];
            List<FileExtent> files = [];
            AssignFileSectors(root, ref nextSector, files);
            if (nextSector < Constants.RootDirectorySector)
            {
                throw new InvalidDataException("Virtual XISO layout overflowed the sector range.");
            }

            long totalSectors = ((long)nextSector + 31) / 32 * 32;
            if (totalSectors > uint.MaxValue)
            {
                throw new InvalidDataException(
                    "ZArchive is too large to represent as a sector image (> 4 GiB sectors).");
            }

            SerializeTables(root, segments);
            AddSystemSegments(root, (uint)totalSectors, segments);

            foreach (FileExtent file in files)
            {
                if (file.Node.Size == 0)
                    continue;

                long start = (long)file.StartSector * Constants.SectorSize;
                long span = (long)SectorAllocator.RequiredSectors(file.Node.Size) * Constants.SectorSize;
                segments.Add(new Segment(start, span, null, file.Node.ZarNode, file.Node.Size, file.Node.Path));
            }

            segments.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            _segments = segments.ToArray();
            _length = totalSectors * Constants.SectorSize;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    /// <summary>Length of the synthesized virtual XISO image in bytes.</summary>
    public long Length => _length;

    /// <inheritdoc/>
    public int Read(long offset, Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (buffer.IsEmpty || offset >= _length)
            return 0;

        int toRead = (int)Math.Min(buffer.Length, _length - offset);
        int written = 0;
        while (written < toRead)
        {
            long position = offset + written;
            int index = FindSegment(position);
            if (index < 0)
            {
                int next = ~index;
                long gapEnd = next < _segments.Length ? _segments[next].Start : _length;
                int gap = (int)Math.Min(toRead - written, gapEnd - position);
                if (gap <= 0)
                    gap = toRead - written;
                buffer.Slice(written, gap).Clear();
                written += gap;
                continue;
            }

            Segment segment = _segments[index];
            long inSegment = position - segment.Start;
            int available = (int)Math.Min(toRead - written, segment.Length - inSegment);
            if (available <= 0)
                break;

            if (segment.Metadata is { } metadata)
            {
                metadata.AsSpan((int)inSegment, available).CopyTo(buffer.Slice(written, available));
                written += available;
                continue;
            }

            if (inSegment >= (long)segment.FileSize)
            {
                buffer.Slice(written, available).Fill(Constants.PadByte);
                written += available;
                continue;
            }

            int fileBytes = (int)Math.Min(available, (long)segment.FileSize - inSegment);
            ulong read = _reader.ReadFromFile(segment.FileHandle, (ulong)inSegment,
                buffer.Slice(written, fileBytes));
            if (read != (ulong)fileBytes)
            {
                throw new InvalidDataException(
                    $"Truncated ZArchive file data for '{segment.Path}': expected {segment.FileSize} bytes.");
            }

            written += fileBytes;
            int pad = available - fileBytes;
            if (pad > 0)
            {
                buffer.Slice(written, pad).Fill(Constants.PadByte);
                written += pad;
            }
        }

        return written;
    }

    /// <inheritdoc/>
    public void Write(long offset, ReadOnlySpan<byte> buffer) =>
        throw new NotSupportedException("ZArchive virtual images are read-only.");

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _reader.Dispose();
    }

    private int FindSegment(long position)
    {
        int lo = 0;
        int hi = _segments.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            Segment segment = _segments[mid];
            if (position < segment.Start)
            {
                hi = mid - 1;
            }
            else if (position >= segment.Start + segment.Length)
            {
                lo = mid + 1;
            }
            else
            {
                return mid;
            }
        }

        // ~lo is the next segment start index; return -1 - lo (negative).
        return -1 - lo;
    }

    private sealed class Node
    {
        internal string Name = string.Empty;
        internal string Path = "/";
        internal bool IsDirectory;
        internal uint ZarNode;
        internal ulong Size;
        internal uint TableSize;
        internal uint StartSector;
        internal uint SectorCount;
        internal byte[]? TableBytes;
        internal readonly List<Node> Children = [];
    }

    private sealed record FileExtent(Node Node, uint StartSector);

    private sealed record Segment(
        long Start,
        long Length,
        byte[]? Metadata,
        uint FileHandle,
        ulong FileSize,
        string? Path);

    // Recursion-depth bound (#16 hardening); kept explicit by design.
    // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
    private static Node BuildTree(ZArchiveReader reader, uint sarRootNode, string name, string path, int depth,
        bool removeUpdate)
    {
        if (depth > Constants.MaxTocDepth)
        {
            throw new InvalidDataException($"ZArchive directory depth exceeds {Constants.MaxTocDepth}.");
        }

        Node node = new()
        {
            Name = name,
            IsDirectory = true,
            ZarNode = sarRootNode,
            Path = path,
        };
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        uint count = reader.GetDirEntryCount(sarRootNode);
        for (uint i = 0; i < count; i++)
        {
            if (!reader.TryGetDirEntry(sarRootNode, i, out uint child, out ZArchiveReader.DirEntry entry))
            {
                throw new InvalidDataException($"Invalid ZArchive directory entry in '{node.Path}'.");
            }

            if (removeUpdate && XisoZarchive.IsSystemUpdateEntry(entry))
                continue;

            ValidateXisoName(entry.Name, node.Path);
            if (!seen.Add(entry.Name))
            {
                throw new InvalidDataException(
                    $"Duplicate case-insensitive ZArchive entry '{entry.Name}' under '{node.Path}'.");
            }

            string childPath = string.Equals(node.Path, "/", StringComparison.Ordinal)
                ? "/" + entry.Name
                : node.Path + "/" + entry.Name;
            if (entry.IsDirectory)
            {
                node.Children.Add(BuildTree(reader, child, entry.Name, childPath, depth + 1, removeUpdate));
            }
            else
            {
                if (entry.Size > uint.MaxValue)
                {
                    throw new XisoFileTooLargeException(childPath, entry.Size > long.MaxValue ? long.MaxValue : (long)entry.Size);
                }

                node.Children.Add(new Node
                {
                    Name = entry.Name,
                    Path = childPath,
                    IsDirectory = false,
                    ZarNode = child,
                    Size = entry.Size,
                });
            }
        }

        node.Children.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return node;
    }

    private static void ValidateXisoName(string name, string parent)
    {
        if (name.Length == 0 || name.Length > Constants.FilenameMaxChars)
        {
            throw new InvalidDataException(
                $"ZArchive entry name '{name}' under '{parent}' cannot be represented in XISO (1-{Constants.FilenameMaxChars} characters).");
        }

        if (name.Contains('/') || name.Contains('\\') || name is "." or "..")
        {
            throw new InvalidDataException(
                $"ZArchive entry name '{name}' under '{parent}' is not a valid XISO filename.");
        }

        try
        {
            _ = Latin1Encoding.Instance.GetByteCount(name);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException(
                $"ZArchive entry name '{name}' under '{parent}' is outside the Latin-1 range.", ex);
        }
    }

    private static void ComputeTableSizes(Node node)
    {
        if (!node.IsDirectory)
            return;

        foreach (Node child in node.Children)
            ComputeTableSizes(child);
        node.TableSize = ComputeTableSize(node);
        node.SectorCount = SectorAllocator.RequiredSectors(node.TableSize);
        if (node.SectorCount == 0)
            node.SectorCount = 1;
    }

    private static uint ComputeTableSize(Node node)
    {
        List<DirectoryEntryTableWriter.DirectoryTableEntry> entries = [];
        foreach (Node child in node.Children)
        {
            entries.Add(new DirectoryEntryTableWriter.DirectoryTableEntry(
                child.Name,
                child.IsDirectory,
                child.StartSector,
                child.IsDirectory ? child.TableSize : (uint)child.Size));
        }

        try
        {
            AvlNode? table = DirectoryEntryTableWriter.BuildTable(entries);
            return DirectoryEntryTableWriter.ComputeTableSize(table);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException($"Cannot build XISO table for '{node.Path}': {ex.Message}", ex);
        }
    }

    private static void AssignDirectorySectors(Node node, ref uint nextSector)
    {
        if (!node.IsDirectory)
            return;

        node.StartSector = nextSector;
        if ((ulong)nextSector + node.SectorCount > uint.MaxValue)
            throw new InvalidDataException("Virtual XISO directory tables exceed the 32-bit sector range.");
        nextSector += node.SectorCount;
        foreach (Node child in node.Children)
        {
            if (child.IsDirectory)
                AssignDirectorySectors(child, ref nextSector);
        }
    }

    private static void AssignFileSectors(Node node, ref uint nextSector, List<FileExtent> files)
    {
        foreach (Node child in node.Children)
        {
            if (child.IsDirectory)
            {
                AssignFileSectors(child, ref nextSector, files);
                continue;
            }

            child.StartSector = nextSector;
            uint sectors = SectorAllocator.RequiredSectors(child.Size);
            child.SectorCount = sectors;
            if ((ulong)nextSector + sectors > uint.MaxValue)
                throw new InvalidDataException("Virtual XISO file data exceeds the 32-bit sector range.");
            files.Add(new FileExtent(child, nextSector));
            nextSector += sectors;
        }
    }

    private static void SerializeTables(Node node, List<Segment> segments)
    {
        if (!node.IsDirectory)
            return;

        List<DirectoryEntryTableWriter.DirectoryTableEntry> entries = [];
        foreach (Node child in node.Children)
        {
            entries.Add(new DirectoryEntryTableWriter.DirectoryTableEntry(
                child.Name,
                child.IsDirectory,
                child.StartSector,
                child.IsDirectory ? child.TableSize : (uint)child.Size));
        }

        AvlNode? table = DirectoryEntryTableWriter.BuildTable(entries);
        node.TableBytes = DirectoryEntryTableWriter.SerializeTable(table);
        if (node.TableBytes.Length != node.SectorCount * Constants.SectorSize)
        {
            throw new InvalidDataException(
                $"Virtual XISO table size mismatch for '{node.Path}' ({node.TableBytes.Length} bytes).");
        }

        segments.Add(new Segment((long)node.StartSector * Constants.SectorSize, node.TableBytes.Length,
            node.TableBytes, 0, 0, node.Path));
        foreach (Node child in node.Children)
        {
            if (child.IsDirectory)
                SerializeTables(child, segments);
        }
    }

    private static void AddSystemSegments(Node root, uint totalSectors, List<Segment> segments)
    {
        byte[] header = new byte[Constants.SectorSize];
        Encoding.ASCII.GetBytes(Constants.HeaderData, 0, Constants.HeaderDataLength, header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(Constants.HeaderDataLength, 4), root.StartSector);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(Constants.HeaderDataLength + 4, 4), root.TableSize);
        int trailingMagic = Constants.HeaderDataLength + 4 + 4 + Constants.FileTimeSize + Constants.UnusedSize;
        Encoding.ASCII.GetBytes(Constants.HeaderData, 0, Constants.HeaderDataLength, header, trailingMagic);
        segments.Add(new Segment(Constants.HeaderOffset, Constants.SectorSize, header, 0, 0, "<header>"));

        byte[] pvd = new byte[Constants.SectorSize];
        pvd[0] = 0x01;
        "CD001"u8.CopyTo(pvd.AsSpan(1));
        pvd[6] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(80, 4), totalSectors);
        BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(84, 4), totalSectors);
        segments.Add(new Segment(Constants.Ecma119DataAreaStart, Constants.SectorSize, pvd, 0, 0, "<pvd>"));

        byte[] terminator = new byte[Constants.SectorSize];
        terminator[0] = 0xFF;
        "CD001"u8.CopyTo(terminator.AsSpan(1));
        terminator[6] = 0x01;
        segments.Add(new Segment(Constants.Ecma119DataAreaStart + Constants.SectorSize, Constants.SectorSize,
            terminator, 0, 0, "<terminator>"));

        byte[] tag = new byte[Constants.SectorSize];
        Encoding.ASCII.GetBytes(Constants.OptimizedTag, 0, Constants.OptimizedTagLength, tag,
            Constants.OptimizedTagOffset - (Constants.OptimizedTagOffset / Constants.SectorSize * Constants.SectorSize));
        segments.Add(new Segment(Constants.OptimizedTagOffset / Constants.SectorSize * Constants.SectorSize,
            Constants.SectorSize, tag, 0, 0, "<optimized-tag>"));
    }
}
