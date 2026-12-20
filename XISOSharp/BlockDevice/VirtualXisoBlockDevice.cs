using System.Buffers.Binary;
using System.Text;
using XISOSharp.DataStructures;
using XISOSharp.Interfaces;
using XISOSharp.Logging;
using XISOSharp.Models;

namespace XISOSharp.BlockDevice;

/// <summary>
/// Read-only in-memory virtual XISO sector image synthesized from an
/// <see cref="ISourceFilesystem"/> (or a host directory via
/// <see cref="FromDirectory"/>). Directory tables, volume descriptors and the
/// optimized tag are materialized in memory; file data is served lazily from
/// the source store on demand without writing a temporary ISO to disk.
/// </summary>
/// <remarks>
/// The synthesized sector layout is deterministic: entries are sorted ordinally
/// and follow the same directory-table, sector-assignment and 64 KiB-alignment
/// rules as <see cref="ZarBlockDevice"/>. Empty files and empty directories are
/// preserved, unaligned and out-of-range reads follow the <see cref="IBlockDevice"/>
/// contract, and file-length padding is filled with <see cref="Constants.PadByte"/>.
/// <para>
/// Small seekable files are cached in memory after their first read; reads from
/// larger or non-seekable files stream through the source store under an
/// internal lock. Use <see cref="OpenRead"/> for a seekable
/// <see cref="Stream"/> over the image or <see cref="WriteTo"/> to materialize
/// it to a caller-owned destination.
/// </para>
/// </remarks>
public sealed class VirtualXisoBlockDevice : IBlockDevice
{
    private const int SmallFileCacheLimit = 1 << 20;
    private readonly ISourceFilesystem _source;
    private readonly Node _root;
    private readonly Segment[] _segments;
    private readonly long _length;
#pragma warning disable MA0158 // object lock is intentional for this small critical section
    private readonly object _sync = new();
#pragma warning restore MA0158
    private bool _disposed;

    private VirtualXisoBlockDevice(ISourceFilesystem source, Node root, Segment[] segments, long length)
    {
        _source = source;
        _root = root;
        _segments = segments;
        _length = length;
    }

    /// <summary>
    /// Builds a virtual XISO sector image from <paramref name="source"/>.
    /// </summary>
    /// <param name="source">Source file tree.</param>
    /// <param name="sourceRoot">
    /// Root-relative directory to expose as the image root (empty or <c>"/"</c>
    /// for the whole store).
    /// </param>
    /// <param name="namePolicy">How invalid or colliding component names are handled.</param>
    /// <param name="excludePatterns">
    /// Optional glob patterns matched against root-relative paths (see
    /// <see cref="GlobMatcher"/>); excluded directories are not descended into.
    /// </param>
    /// <param name="removeSystemUpdate">
    /// When <c>true</c>, omit <c>$SystemUpdate</c> directories and their subtrees
    /// at every nesting depth.
    /// </param>
    /// <param name="fileTime">
    /// Optional fixed FILETIME written into the volume header. When <c>null</c>
    /// the header timestamp is zero (deterministic output).
    /// </param>
    /// <param name="cancellationToken">Cancellation token checked while walking the source tree.</param>
    /// <returns>A read-only virtual sector image.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <c>null</c>.</exception>
    /// <exception cref="DirectoryNotFoundException">The source root does not exist.</exception>
    /// <exception cref="InvalidDataException">
    /// An entry name is invalid for the selected policy, duplicates collide, or
    /// the tree exceeds XDVDFS depth/size limits.
    /// </exception>
    /// <exception cref="XisoFileTooLargeException">A file exceeds the 32-bit size field.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static VirtualXisoBlockDevice Create(
        ISourceFilesystem source,
        string sourceRoot = "",
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        IReadOnlyList<string>? excludePatterns = null,
        bool removeSystemUpdate = false,
        ulong? fileTime = null,
        CancellationToken cancellationToken = default,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();

        string virtualRoot = NormalizeRoot(sourceRoot);
        if (!source.DirectoryExists(virtualRoot))
        {
            throw new DirectoryNotFoundException(
                $"Source directory not found in the source filesystem: '{sourceRoot}'.");
        }

        GlobMatcher? matcher = excludePatterns is { Count: > 0 } ? new GlobMatcher(excludePatterns) : null;
        Node root = new()
        {
            Name = string.Empty,
            Path = "/",
            IsDirectory = true,
            SourcePath = virtualRoot,
        };
        BuildTree(source, root, virtualRoot, string.Empty, namePolicy, matcher, removeSystemUpdate,
            cancellationToken, depth: 0);
        return BuildDevice(source, root, fileTime ?? 0);
    }

    /// <summary>
    /// Builds a virtual XISO sector image from a host directory using an
    /// internal directory-backed <see cref="ISourceFilesystem"/> adapter.
    /// </summary>
    /// <param name="sourceDirectory">Host directory to expose as the image root.</param>
    /// <param name="namePolicy">How invalid or colliding component names are handled.</param>
    /// <param name="excludePatterns">Optional glob patterns matched against root-relative paths.</param>
    /// <param name="removeSystemUpdate">Omit <c>$SystemUpdate</c> directories and their subtrees.</param>
    /// <param name="fileTime">Optional fixed FILETIME; zero when <c>null</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A read-only virtual sector image.</returns>
    /// <exception cref="ArgumentException"><paramref name="sourceDirectory"/> is empty.</exception>
    /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static VirtualXisoBlockDevice FromDirectory(
        string sourceDirectory,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        IReadOnlyList<string>? excludePatterns = null,
        bool removeSystemUpdate = false,
        ulong? fileTime = null,
        CancellationToken cancellationToken = default,
        XisoLogOptions? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceDirectory);
        string fullDirectory = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(fullDirectory))
        {
            throw new DirectoryNotFoundException($"Source directory not found: {sourceDirectory}");
        }

        return Create(new DirectorySourceFilesystem(fullDirectory), string.Empty, namePolicy, excludePatterns,
            removeSystemUpdate, fileTime, cancellationToken, log);
    }

    /// <summary>Length of the synthesized virtual XISO image in bytes.</summary>
    public long Length => _length;

    /// <summary>
    /// Opens a seekable read-only <see cref="Stream"/> over this virtual image.
    /// </summary>
    /// <param name="leaveOpen">
    /// Keep this device open when the returned stream is disposed (default
    /// <c>false</c>: the stream owns and disposes the device).
    /// </param>
    public Stream OpenRead(bool leaveOpen = false) => new BlockDeviceStream(this, leaveOpen);

    /// <summary>
    /// Writes the complete synthesized image sequentially to
    /// <paramref name="destination"/> from offset 0. When the destination is
    /// seekable it is truncated to the image length; the destination remains
    /// open.
    /// </summary>
    /// <param name="destination">Writable destination stream.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">
    /// Optional progress channel receiving <see cref="ProgressInfoType.FileProgress"/>
    /// events plus a final <see cref="ProgressInfoType.FinishedPacking"/> event.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="destination"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is not writable.</exception>
    public void WriteTo(Stream destination, CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite)
            throw new ArgumentException("Destination stream must be writable.", nameof(destination));

        if (destination.CanSeek)
        {
            destination.SetLength(0);
            destination.Seek(0, SeekOrigin.Begin);
        }

        byte[] buffer = new byte[1 << 20];
        long offset = 0;
        while (offset < _length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = (int)Math.Min(buffer.Length, _length - offset);
            int read = Read(offset, buffer.AsSpan(0, count));
            if (read <= 0)
            {
                throw new IOException(
                    $"Virtual XISO ended unexpectedly at {offset} of {_length} bytes.");
            }

            destination.Write(buffer, 0, read);
            offset += read;
            progress?.Report(new ProgressInfo(ProgressInfoType.FileProgress,
                Count: _length, Path: null, Size: offset));
        }

        if (destination.CanSeek && destination.Length > _length)
            destination.SetLength(_length);
        destination.Flush();
        progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking, Count: _length, Size: _length));
    }

    /// <inheritdoc/>
    public int Read(long offset, Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (buffer.IsEmpty || offset >= _length)
            return 0;

        int toRead = (int)Math.Min(buffer.Length, _length - offset);
        int written = 0;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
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

                Node file = segment.File!;
                if (inSegment >= (long)file.Size)
                {
                    buffer.Slice(written, available).Fill(Constants.PadByte);
                    written += available;
                    continue;
                }

                int fileBytes = (int)Math.Min(available, (long)file.Size - inSegment);
                ReadFileBytes(file, inSegment, buffer.Slice(written, fileBytes));
                written += fileBytes;
                int pad = available - fileBytes;
                if (pad > 0)
                {
                    buffer.Slice(written, pad).Fill(Constants.PadByte);
                    written += pad;
                }
            }
        }

        return written;
    }

    /// <inheritdoc/>
    public void Write(long offset, ReadOnlySpan<byte> buffer) =>
        throw new NotSupportedException("Virtual XISO images are read-only.");

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
            return;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            ClearCache(_root);
        }
    }

    private static void ClearCache(Node node)
    {
        node.CachedData = null;
        foreach (Node child in node.Children)
            ClearCache(child);
    }

    private void ReadFileBytes(Node file, long offset, Span<byte> destination)
    {
        if (file.CachedData is { } cached)
        {
            if (offset < 0 || offset + destination.Length > cached.Length)
            {
                throw new InvalidDataException(
                    $"Virtual XISO file '{file.Path}' is truncated: expected {file.Size} bytes, cached {cached.Length}.");
            }

            cached.AsSpan((int)offset, destination.Length).CopyTo(destination);
            return;
        }

        using Stream stream = _source.OpenRead(file.SourcePath!);
        long expected = checked((long)file.Size);
        if (expected <= int.MaxValue && (!stream.CanSeek || expected <= SmallFileCacheLimit))
        {
            // One-shot / small files are materialized once and reused for all
            // subsequent random-access reads (including padding/unaligned reads).
            byte[] data = new byte[checked((int)expected)];
            ReadExactly(stream, data, file.Path);
            file.CachedData = data;
            data.AsSpan((int)offset, destination.Length).CopyTo(destination);
            return;
        }

        if (!stream.CanSeek)
        {
            throw new NotSupportedException(
                $"Virtual XISO source file '{file.Path}' is too large to cache and its stream is not seekable.");
        }

        stream.Seek(offset, SeekOrigin.Begin);
        int total = 0;
        while (total < destination.Length)
        {
            int read = stream.Read(destination[total..]);
            if (read <= 0)
            {
                throw new InvalidDataException(
                    $"Virtual XISO file '{file.Path}' ended after {offset + total} of {file.Size} bytes.");
            }

            total += read;
        }
    }

    private static void ReadExactly(Stream stream, byte[] destination, string path)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = stream.Read(destination, total, destination.Length - total);
            if (read <= 0)
            {
                throw new InvalidDataException(
                    $"Virtual XISO source file '{path}' ended before its declared size {destination.Length} bytes.");
            }

            total += read;
        }
    }

    private static VirtualXisoBlockDevice BuildDevice(ISourceFilesystem source, Node root, ulong fileTime)
    {
        ComputeTableSizes(root);
        uint nextSector = Constants.RootDirectorySector;
        AssignDirectorySectors(root, ref nextSector);
        List<Segment> segments = [];
        List<FileExtent> files = [];
        AssignFileSectors(root, ref nextSector, files);
        if (nextSector < Constants.RootDirectorySector)
            throw new InvalidDataException("Virtual XISO layout overflowed the sector range.");

        long totalSectors = ((long)nextSector + 31) / 32 * 32;
        if (totalSectors > uint.MaxValue)
        {
            throw new InvalidDataException(
                "Source tree is too large to represent as a sector image (> 4 GiB sectors).");
        }

        SerializeTables(root, segments);
        AddSystemSegments(root, (uint)totalSectors, fileTime, segments);

        foreach (FileExtent file in files)
        {
            if (file.Node.Size == 0)
                continue;

            long start = (long)file.StartSector * Constants.SectorSize;
            long span = (long)SectorAllocator.RequiredSectors(file.Node.Size) * Constants.SectorSize;
            segments.Add(new Segment(start, span, null, file.Node));
        }

        segments.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return new VirtualXisoBlockDevice(source, root, segments.ToArray(), totalSectors * Constants.SectorSize);
    }

    private static void BuildTree(ISourceFilesystem source, Node node, string directoryPath,
        string relativePath, CreateNamePolicy namePolicy, GlobMatcher? matcher, bool removeSystemUpdate,
        CancellationToken cancellationToken, int depth)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > Constants.MaxTocDepth)
        {
            throw new InvalidDataException(
                $"Source directory depth exceeds {Constants.MaxTocDepth} at '{relativePath}'.");
        }

        IReadOnlyList<SourceEntry> entries = source.EnumerateEntries(directoryPath);
        SourceEntry[] ordered = [.. entries];
        Array.Sort(ordered, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        HashSet<string> usedNames = new(StringComparer.OrdinalIgnoreCase);

        foreach (SourceEntry entry in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string rawName = entry.Name;
            if (string.IsNullOrEmpty(rawName) || rawName is "." or "..")
            {
                throw new InvalidDataException(
                    $"Source filesystem returned an invalid entry name '{rawName}' under '{directoryPath}'.");
            }

            string entryRelPath = relativePath.Length == 0 ? rawName : relativePath + "/" + rawName;
            if (removeSystemUpdate &&
                string.Equals(rawName, "$SystemUpdate", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (matcher?.IsMatch(entryRelPath) == true)
                continue;

            string effectiveName = ResolveName(rawName, entryRelPath, namePolicy, usedNames);
            string childSourcePath = directoryPath.Length == 0
                ? rawName
                : directoryPath + "/" + rawName;
            string childPath = string.Equals(node.Path, "/", StringComparison.Ordinal)
                ? "/" + effectiveName
                : node.Path + "/" + effectiveName;

            if (entry.IsDirectory)
            {
                Node child = new()
                {
                    Name = effectiveName,
                    Path = childPath,
                    IsDirectory = true,
                    SourcePath = childSourcePath,
                };
                BuildTree(source, child, childSourcePath, entryRelPath, namePolicy, matcher,
                    removeSystemUpdate, cancellationToken, depth + 1);
                node.Children.Add(child);
            }
            else
            {
                if (entry.Length < 0)
                {
                    throw new InvalidDataException(
                        $"Source filesystem reported a negative length for '{entryRelPath}'.");
                }

                if (entry.Length > uint.MaxValue)
                    throw new XisoFileTooLargeException(effectiveName, entry.Length);

                node.Children.Add(new Node
                {
                    Name = effectiveName,
                    Path = childPath,
                    IsDirectory = false,
                    SourcePath = childSourcePath,
                    Size = (ulong)entry.Length,
                });
            }
        }

        node.Children.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
    }

    private static string ResolveName(string rawName, string contextPath,
        CreateNamePolicy policy, HashSet<string> usedNames)
    {
        if (policy == CreateNamePolicy.Warn)
        {
            string? error = XisoNameRules.GetComponentError(rawName);
            if (error != null)
            {
                bool onlyTooLong = rawName.Length > XisoNameRules.MaxComponentLength &&
                                   rawName.All(static c => c <= 0xFF) &&
                                   !rawName.Contains('/') && !rawName.Contains('\\');
                if (!onlyTooLong)
                    throw new InvalidDataException($"{error} Source path: '{contextPath}'.");

                Logger.LogErr($"warning: {error} Source path: '{contextPath}'.\n");
                Logger.Warned = true;
            }

            if (!usedNames.Add(rawName))
            {
                throw new InvalidDataException(
                    $"Cannot pack '{contextPath}': a case-insensitive duplicate of '{rawName}' already exists.");
            }

            return rawName;
        }

        string effective = XisoNameRules.ResolveCreateComponent(rawName, policy, usedNames, contextPath,
            out string? warning);
        if (warning != null)
        {
            Logger.LogErr($"warning: {warning}");
            Logger.Warned = true;
        }

        return effective;
    }

    private static string NormalizeRoot(string sourceRoot)
    {
        string normalized = sourceRoot.Replace('\\', '/').Trim('/');
        return string.Equals(normalized, ".", StringComparison.Ordinal) ? string.Empty : normalized;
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

        return -1 - lo;
    }

    private sealed class Node
    {
        internal string Name = string.Empty;
        internal string Path = "/";
        internal bool IsDirectory;
        internal string? SourcePath;
        internal ulong Size;
        internal uint TableSize;
        internal uint StartSector;
        internal uint SectorCount;
        internal byte[]? TableBytes;
        internal byte[]? CachedData;
        internal readonly List<Node> Children = [];
    }

    private sealed record FileExtent(Node Node, uint StartSector);

    private sealed record Segment(
        long Start,
        long Length,
        byte[]? Metadata,
        Node? File);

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
            node.TableBytes, null));
        foreach (Node child in node.Children)
        {
            if (child.IsDirectory)
                SerializeTables(child, segments);
        }
    }

    private static void AddSystemSegments(Node root, uint totalSectors, ulong fileTime, List<Segment> segments)
    {
        byte[] header = new byte[Constants.SectorSize];
        Encoding.ASCII.GetBytes(Constants.HeaderData, 0, Constants.HeaderDataLength, header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(Constants.HeaderDataLength, 4), root.StartSector);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(Constants.HeaderDataLength + 4, 4), root.TableSize);
        int fileTimeOffset = Constants.HeaderDataLength + 4 + 4;
        if (fileTime != 0)
            FileTimeHelper.WriteFileTime(header.AsSpan(fileTimeOffset, 8), fileTime);
        int trailingMagic = fileTimeOffset + Constants.FileTimeSize + Constants.UnusedSize;
        Encoding.ASCII.GetBytes(Constants.HeaderData, 0, Constants.HeaderDataLength, header, trailingMagic);
        segments.Add(new Segment(Constants.HeaderOffset, Constants.SectorSize, header, null));

        byte[] pvd = new byte[Constants.SectorSize];
        pvd[0] = 0x01;
        "CD001"u8.CopyTo(pvd.AsSpan(1));
        pvd[6] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(80, 4), totalSectors);
        BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(84, 4), totalSectors);
        segments.Add(new Segment(Constants.Ecma119DataAreaStart, Constants.SectorSize, pvd, null));

        byte[] terminator = new byte[Constants.SectorSize];
        terminator[0] = 0xFF;
        "CD001"u8.CopyTo(terminator.AsSpan(1));
        terminator[6] = 0x01;
        segments.Add(new Segment(Constants.Ecma119DataAreaStart + Constants.SectorSize, Constants.SectorSize,
            terminator, null));

        byte[] tag = new byte[Constants.SectorSize];
        Encoding.ASCII.GetBytes(Constants.OptimizedTag, 0, Constants.OptimizedTagLength, tag,
            Constants.OptimizedTagOffset - (Constants.OptimizedTagOffset / Constants.SectorSize * Constants.SectorSize));
        segments.Add(new Segment(Constants.OptimizedTagOffset / Constants.SectorSize * Constants.SectorSize,
            Constants.SectorSize, tag, null));
    }

    /// <summary>
    /// Minimal directory-backed <see cref="ISourceFilesystem"/> used by
    /// <see cref="FromDirectory"/>; root-relative forward-slash paths map onto
    /// the host directory with traversal checks.
    /// </summary>
    private sealed class DirectorySourceFilesystem(string root) : ISourceFilesystem
    {
        private string Resolve(string path)
        {
            string normalized = path.Replace('\\', '/').Trim('/');
            if (string.Equals(normalized, ".", StringComparison.Ordinal))
                normalized = string.Empty;
            string full = Path.GetFullPath(Path.Combine(root,
                normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!XisoPaths.AreSamePath(full, root) && !XisoPaths.IsWithinDirectory(full, root))
            {
                throw new UnauthorizedAccessException(
                    $"Source path '{path}' escapes the source root '{root}'.");
            }

            return full;
        }

        public bool DirectoryExists(string path)
        {
            try
            {
                return Directory.Exists(Resolve(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        public IReadOnlyList<SourceEntry> EnumerateEntries(string path)
        {
            string directory = Resolve(path);
            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException($"Source directory not found: {path}");

            List<SourceEntry> result = [];
            foreach (string entry in Directory.GetFileSystemEntries(directory))
            {
                FileAttributes attributes = File.GetAttributes(entry);
                string name = Path.GetFileName(entry);
                if ((attributes & FileAttributes.Directory) != FileAttributes.None)
                {
                    result.Add(new SourceEntry(name, IsDirectory: true, Length: 0));
                }
                else
                {
                    result.Add(new SourceEntry(name, IsDirectory: false, new FileInfo(entry).Length));
                }
            }

            return result;
        }

        public Stream OpenRead(string path) => new FileStream(Resolve(path), FileMode.Open, FileAccess.Read,
            FileShare.Read, 65536, FileOptions.SequentialScan);
    }
}
