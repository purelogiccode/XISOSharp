using System.Security.Cryptography;
using XISOSharp.BlockDevice;
using XISOSharp.Interfaces;
using XISOSharp.Models;
using StfsEntry = StfsSharp.Models.StfsEntry;
using StfsExtractNamePolicy = StfsSharp.Models.ExtractNamePolicy;
using StfsPackage = StfsSharp.StfsPackage;
using StfsProgress = StfsSharp.Models.StfsProgress;

namespace XISOSharp;

/// <summary>
/// Read-only <see cref="IXisoImage"/> adapter over a single-file XBLA/XBLIG
/// STFS package. Navigation, bounded reads, copy-out, title metadata, per-file
/// hashing and validation are exposed with the same contract as
/// <see cref="XisoImage"/>; the package has no sector image or volume
/// descriptor, so <see cref="Volume"/> and <see cref="ComputeImageHash"/> are
/// <c>null</c>.
/// </summary>
public sealed class StfsImage : IXisoImage
{
    private const int InMemoryStreamThreshold = 1 << 20;
    private readonly StfsPackage _package;
    private readonly Dictionary<string, ExplorerNode> _nodes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StfsEntry> _entries =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<ExplorerNode>> _children =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ExplorerNode> _flat = [];
    private bool _disposed;

    private StfsImage(string path, StfsPackage package)
    {
        SourcePath = path;
        _package = package;
        ExplorerNode root = new("/", "/", IsDirectory: true, Size: 0, StartSector: 0, Attributes: 0);
        _nodes["/"] = root;
        _children["/"] = [];

        foreach (StfsEntry entry in package.Entries)
        {
            string fullPath = Normalize(entry.Path);
            if (string.Equals(fullPath, "/", StringComparison.Ordinal))
            {
                continue;
            }

            EnsureParentDirectories(fullPath);
            ExplorerNode node = new(
                entry.Name,
                fullPath,
                entry.IsDirectory,
                entry.IsDirectory ? 0 : entry.Size,
                StartSector: 0,
                Attributes: entry.IsDirectory ? Constants.AttributeDir : Constants.AttributeArc);
            _nodes[fullPath] = node;
            _entries[fullPath] = entry;
            if (entry.IsDirectory && !_children.ContainsKey(fullPath))
            {
                _children[fullPath] = [];
            }

            string parent = ParentOf(fullPath);
            if (!_children.TryGetValue(parent, out List<ExplorerNode>? list))
            {
                list = [];
                _children[parent] = list;
            }

            if (!list.Any(existing => string.Equals(existing.FullPath, fullPath,
                    StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(node);
            }
        }

        foreach (List<ExplorerNode> list in _children.Values)
        {
            list.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        }

        _flat.AddRange(_nodes.Values
            .Where(static node => !string.Equals(node.FullPath, "/", StringComparison.Ordinal))
            .OrderBy(static node => node.FullPath, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Opens an STFS package through the unified image abstraction.</summary>
    /// <param name="path">Package file path.</param>
    /// <param name="options">Optional share mode.</param>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty.</exception>
    /// <exception cref="FileNotFoundException">The package does not exist.</exception>
    /// <exception cref="InvalidDataException">The package is invalid.</exception>
    public static StfsImage Open(string path, XisoImageOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        XisoImageOptions opts = options ?? new XisoImageOptions();
        StfsPackage package = StfsSharp.StfsFile.OpenPackage(path, opts.Share);
        try
        {
            return new StfsImage(path, package);
        }
        catch
        {
            package.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public string SourcePath { get; }

    /// <inheritdoc />
    public XisoImageFormat Format => XisoImageFormat.Stfs;

    /// <inheritdoc />
    public VolumeInfo? Volume => null;

    /// <inheritdoc />
    public long Length => _package.Info.PackageLength;

    /// <inheritdoc />
    public bool IsOptimized => false;

    /// <inheritdoc />
    public IReadOnlyList<ExplorerNode> List(string internalPath = "/") => ListChildren(internalPath);

    /// <inheritdoc />
    public IReadOnlyList<ExplorerNode> ListChildren(string internalPath)
    {
        ThrowIfDisposed();
        string path = Normalize(internalPath);
        if (!_nodes.TryGetValue(path, out ExplorerNode? node))
            throw new XisoPathNotFoundException(internalPath);
        if (!node.IsDirectory)
            throw new InvalidDataException($"Path is not a directory: {internalPath}");
        return _children.TryGetValue(path, out List<ExplorerNode>? list)
            ? list.ToArray()
            : [];
    }

    /// <inheritdoc />
    public IReadOnlyList<ExplorerNode> ListFlat(string internalPath = "/")
    {
        ThrowIfDisposed();
        string path = Normalize(internalPath);
        if (!_nodes.ContainsKey(path))
            throw new XisoPathNotFoundException(internalPath);
        if (string.Equals(path, "/", StringComparison.Ordinal))
            return _flat.ToArray();
        string prefix = path + "/";
        return _flat.Where(node => node.FullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    /// <inheritdoc />
    public ExplorerNode? GetNode(string internalPath)
    {
        ThrowIfDisposed();
        _nodes.TryGetValue(Normalize(internalPath), out ExplorerNode? node);
        return node;
    }

    /// <inheritdoc />
    public bool TryGetNode(string internalPath, out ExplorerNode? node)
    {
        node = GetNode(internalPath);
        return node is not null;
    }

    /// <inheritdoc />
    public Stream OpenReadStream(string internalPath)
    {
        ThrowIfDisposed();
        string path = Normalize(internalPath);
        if (!_nodes.TryGetValue(path, out ExplorerNode? node))
            throw new XisoPathNotFoundException(internalPath);
        if (node.IsDirectory)
            throw new InvalidDataException($"Cannot read a directory: {internalPath}");
        if (!_entries.TryGetValue(path, out StfsEntry? entry))
            throw new XisoPathNotFoundException(internalPath);

        if (entry.Size <= InMemoryStreamThreshold)
        {
            byte[] data = _package.ReadAllBytes(entry);
            return new MemoryStream(data, writable: false);
        }

        // Large entries spool through a delete-on-close temp file so the stream
        // stays seekable/bounded without buffering the whole file in memory.
        string tempPath = Path.Combine(Path.GetTempPath(), $"xiso-stfs-{Guid.NewGuid():N}.tmp");
        FileStream? file = null;
        try
        {
            file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                65536, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
            _package.CopyTo(entry, file);
            file.Position = 0;
            BoundedSubStream window = new(file, 0, entry.Size, ownsParent: true);
            file = null;
            return window;
        }
        catch
        {
            file?.Dispose();
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup.
            }

            throw;
        }
    }

    /// <inheritdoc />
    public bool TryOpenReadStream(string internalPath, out Stream? stream)
    {
        stream = null;
        ExplorerNode? node = GetNode(internalPath);
        if (node is null || node.IsDirectory)
            return false;
        stream = OpenReadStream(internalPath);
        return true;
    }

    /// <inheritdoc />
    public byte[] ReadFile(string internalPath)
    {
        ThrowIfDisposed();
        string path = Normalize(internalPath);
        if (!_nodes.TryGetValue(path, out ExplorerNode? node))
            throw new XisoPathNotFoundException(internalPath);
        if (node.IsDirectory)
            throw new InvalidDataException($"Cannot read a directory: {internalPath}");
        if (!_entries.TryGetValue(path, out StfsEntry? entry))
            throw new XisoPathNotFoundException(internalPath);
        if (entry.Size > int.MaxValue)
        {
            throw new IOException(
                $"File '{internalPath}' is too large to read into a byte array ({entry.Size} bytes).");
        }

        return _package.ReadAllBytes(entry);
    }

    /// <inheritdoc />
    public int ReadFile(string internalPath, Span<byte> buffer, long fileOffset)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegative(fileOffset);
        string path = Normalize(internalPath);
        if (!_nodes.TryGetValue(path, out ExplorerNode? node))
            throw new XisoPathNotFoundException(internalPath);
        if (node.IsDirectory)
            throw new InvalidDataException($"Cannot read a directory: {internalPath}");
        if (!_entries.TryGetValue(path, out StfsEntry? entry))
            throw new XisoPathNotFoundException(internalPath);
        if (buffer.IsEmpty || fileOffset >= entry.Size)
            return 0;

        // Streamed range read: stops after the requested window instead of
        // spooling/reading a large STFS file past the preview range.
        int requested = (int)Math.Min(buffer.Length, entry.Size - fileOffset);
        byte[] range = new byte[requested];
        RangeReadState state = new(range, fileOffset, requested);
        try
        {
            _package.ReadFileChunks(entry, state, static (s, chunk, offset, count) =>
            {
                long chunkStart = s.Position;
                long chunkEnd = chunkStart + count;
                long overlapStart = Math.Max(chunkStart, s.Offset);
                long overlapEnd = Math.Min(chunkEnd, s.Offset + s.Requested);
                if (overlapEnd > overlapStart)
                {
                    int source = (int)(overlapStart - chunkStart);
                    int destination = (int)(overlapStart - s.Offset);
                    int length = (int)(overlapEnd - overlapStart);
                    Buffer.BlockCopy(chunk, offset + source, s.Buffer, destination, length);
                    s.Total += length;
                }

                s.Position = chunkEnd;
                if (s.Total >= s.Requested)
                    throw new StopRangeReadException();
            });
        }
        catch (StopRangeReadException)
        {
            // Requested range is complete.
        }

        range.AsSpan(0, state.Total).CopyTo(buffer);
        return state.Total;
    }

    private sealed class RangeReadState(byte[] buffer, long offset, int requested)
    {
        internal byte[] Buffer { get; } = buffer;

        internal long Offset { get; } = offset;

        internal int Requested { get; } = requested;

        internal long Position { get; set; }

        internal int Total { get; set; }
    }

#pragma warning disable RCS1194 // Implement exception constructors — private control-flow sentinel
    private sealed class StopRangeReadException : Exception;
#pragma warning restore RCS1194

    /// <inheritdoc />
    public void CopyOut(string internalPath, string destinationPath, UnpackOptions? options = null,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrEmpty(destinationPath);
        ExplorerNode node = GetNode(internalPath)
                            ?? throw new XisoPathNotFoundException(internalPath);
        if (node.IsDirectory)
        {
            CopyDirectoryOut(node, destinationPath, options, cancellationToken, progress);
            return;
        }

        CopyFileOut(node, destinationPath, options, cancellationToken, progress);
    }

    /// <inheritdoc />
    public string? ComputeHashHex(string internalPath, HashAlgorithmName algorithm)
    {
        ThrowIfDisposed();
        string path = Normalize(internalPath);
        if (!_nodes.TryGetValue(path, out ExplorerNode? node))
            return null;
        if (node.IsDirectory)
            throw new InvalidDataException($"Cannot hash a directory: {internalPath}");
        if (!_entries.TryGetValue(path, out StfsEntry? entry))
            return null;

        using HashAlgorithm hasher = CreateHashAlgorithm(algorithm);
        _package.ReadFileChunks(entry, hasher,
            static (state, buffer, offset, count) => state.TransformBlock(buffer, offset, count, null, 0));
        hasher.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(hasher.Hash!);
    }

    /// <inheritdoc />
    public XbeInfo? GetXbeInfo(string internalPath)
    {
        ThrowIfDisposed();
        ExplorerNode? node = GetNode(internalPath);
        if (node is null || node.IsDirectory)
            return null;
        return XisoReader.GetXbeInfo(ReadFile(internalPath), node.FullPath);
    }

    /// <inheritdoc />
    public XexInfo? GetXexInfo(string internalPath)
    {
        ThrowIfDisposed();
        ExplorerNode? node = GetNode(internalPath);
        if (node is null || node.IsDirectory)
            return null;
        return XisoReader.GetXexInfo(ReadFile(internalPath), node.FullPath);
    }

    /// <inheritdoc />
    public TitleInfo? GetTitleInfo()
    {
        ThrowIfDisposed();
        XexTitleInfo? xex = TryReadEmbeddedXex();
        if (xex is not null)
        {
            TitleInfo title = TitleInfoFactory.CreateXex(xex.XexPath, xex);
            return title with
            {
                TitleName = string.IsNullOrEmpty(_package.Info.TitleName)
                    ? title.TitleName
                    : _package.Info.TitleName,
                TitleId = _package.Info.TitleId,
                TitleIdHex = _package.Info.TitleIdHex,
                DiskNumber = _package.Info.DiscNumber,
            };
        }

        if (string.IsNullOrEmpty(_package.Info.TitleName) && _package.Info.TitleId == 0)
            return null;

        return new TitleInfo(
            "/default.xex",
            _package.Info.TitleName,
            _package.Info.TitleId,
            _package.Info.TitleIdHex,
            GameRegion: 0,
            GameRegionName: "None",
            _package.Info.DiscNumber,
            Version: 0,
            Xbe: null)
        {
            Kind = TitleKind.Xex,
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Extraction maps StfsSharp's <see cref="StfsProgress"/> events
    /// synchronously onto <paramref name="progress"/>: <c>DirectoryAdded</c>
    /// becomes <see cref="ProgressInfoType.DirAdded"/> and <c>FileAdded</c>
    /// becomes <see cref="ProgressInfoType.FileAdded"/>, preserving the
    /// package-relative path, start block and size. StfsSharp emits no
    /// byte-level progress, so no <see cref="ProgressInfoType.FileProgress"/>
    /// events are produced.
    /// </para>
    /// <para>
    /// <see cref="UnpackOptions.SkipExisting"/> and
    /// <see cref="UnpackOptions.NamePolicy"/> are honored. StfsSharp's
    /// <c>ExtractTo</c> is whole-call and fail-fast, so
    /// <see cref="UnpackOptions.ContinueOnError"/> is rejected with
    /// <see cref="NotSupportedException"/> and
    /// <see cref="UnpackOptions.MaxDegreeOfParallelism"/> above 1 runs
    /// sequentially (no upstream parallel extraction API exists).
    /// </para>
    /// </remarks>
    public int Extract(string outputDirectory, UnpackOptions? options = null,
        IProgress<ProgressInfo>? progress = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrEmpty(outputDirectory);
        cancellationToken.ThrowIfCancellationRequested();
        if (options?.ContinueOnError == true)
        {
            throw new NotSupportedException(
                "STFS extraction is all-or-nothing in the upstream StfsSharp ExtractTo API; " +
                "ContinueOnError/per-entry recovery is not supported for STFS packages.");
        }

        StfsExtractNamePolicy policy = options?.NamePolicy switch
        {
            ExtractNamePolicy.Sanitize => StfsExtractNamePolicy.Sanitize,
            ExtractNamePolicy.Skip => StfsExtractNamePolicy.Skip,
            _ => StfsExtractNamePolicy.Reject,
        };
        IProgress<StfsProgress>? stfsProgress = progress is null
            ? null
            : new StfsProgressAdapter(progress);
        _package.ExtractTo(outputDirectory, policy, options?.SkipExisting ?? false, stfsProgress,
            warning: static message => Logger.LogErr(message), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return 0;
    }

    /// <summary>
    /// Synchronous bridge from StfsSharp progress events to XISOSharp's
    /// <see cref="ProgressInfo"/> shape. Reporting inline (unlike
    /// <see cref="Progress{T}"/>) keeps event order deterministic and lets
    /// callback exceptions/cancellation propagate through <c>ExtractTo</c>.
    /// </summary>
    private sealed class StfsProgressAdapter(IProgress<ProgressInfo> inner) : IProgress<StfsProgress>
    {
        public void Report(StfsProgress value) =>
            inner.Report(new ProgressInfo(
                value.Type == StfsSharp.Models.StfsProgressKind.DirectoryAdded
                    ? ProgressInfoType.DirAdded
                    : ProgressInfoType.FileAdded,
                Path: value.Path,
                Sector: value.Sector,
                Size: value.Size));
    }

    /// <inheritdoc />
    public XisoImageHashResult? ComputeImageHash(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    /// <inheritdoc />
    public AuditResult Validate()
    {
        ThrowIfDisposed();
        StfsSharp.Models.StfsValidationReport report = _package.Validate();
        List<string> issues = report.Issues
            .Select(static issue => $"{issue.Area}: {issue.Reason}")
            .ToList();
        return new AuditResult(report.IsValid, report.FilesChecked, _package.Info.DirectoryCount, issues)
        {
            DataVerified = true,
            BytesChecked = report.BytesChecked,
        };
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _package.Dispose();
    }

    private void CopyFileOut(ExplorerNode node, string destinationPath, UnpackOptions? options,
        CancellationToken cancellationToken, IProgress<ProgressInfo>? progress)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (options?.ShouldSkip(destinationPath, node.Size) == true)
            return;
        if (!_entries.TryGetValue(node.FullPath, out StfsEntry? entry))
            throw new XisoPathNotFoundException(node.FullPath);
        string? directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        CopyProgressState state = new(node, progress, cancellationToken);
        string tempPath = destinationPath + ".tmp-" + Guid.NewGuid().ToString("N");
        bool committed = false;
        try
        {
            using (FileStream output = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       65536, FileOptions.SequentialScan))
            {
                state.Output = output;
                _package.ReadFileChunks(entry, state, static (s, buffer, offset, count) =>
                {
                    s.CancellationToken.ThrowIfCancellationRequested();
                    s.Output!.Write(buffer, offset, count);
                    s.Written += count;
                    s.Progress?.Report(new ProgressInfo(
                        ProgressInfoType.FileProgress,
                        Count: s.Node.Size,
                        Path: s.Node.FullPath,
                        Size: s.Written));
                });
                output.Flush();
            }

            if (state.Written != node.Size)
            {
                throw new IOException(
                    $"STFS file '{node.FullPath}' changed size while copying out " +
                    $"(expected {node.Size} bytes, wrote {state.Written}).");
            }

            File.Move(tempPath, destinationPath, overwrite: true);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort cleanup of a failed copy.
                }
            }
        }

        progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded, Path: node.FullPath, Size: node.Size));
    }

    private sealed class CopyProgressState(ExplorerNode node, IProgress<ProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        internal ExplorerNode Node { get; } = node;

        internal IProgress<ProgressInfo>? Progress { get; } = progress;

        internal CancellationToken CancellationToken { get; } = cancellationToken;

        internal FileStream? Output { get; set; }

        internal long Written { get; set; }
    }

    private void CopyDirectoryOut(ExplorerNode directory, string destinationPath, UnpackOptions? options,
        CancellationToken cancellationToken, IProgress<ProgressInfo>? progress)
    {
        Stack<(ExplorerNode Node, string Destination)> pending = new();
        pending.Push((directory, destinationPath));
        while (pending.Count > 0)
        {
            (ExplorerNode current, string dest) = pending.Pop();
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(dest);
            progress?.Report(new ProgressInfo(ProgressInfoType.DirAdded, Path: current.FullPath));
            IReadOnlyList<ExplorerNode> children = ListChildren(current.FullPath);
            for (int index = children.Count - 1; index >= 0; index--)
            {
                ExplorerNode child = children[index];
                string childDestination = Path.Combine(dest, child.Name);
                if (child.IsDirectory)
                    pending.Push((child, childDestination));
                else
                    CopyFileOut(child, childDestination, options, cancellationToken, progress);
            }
        }
    }

    private XexTitleInfo? TryReadEmbeddedXex()
    {
        try
        {
            ExplorerNode? node = GetNode("/default.xex");
            if (node is null || node.IsDirectory)
                return null;
            return XisoReader.GetXexTitleInfo(ReadFile(node.FullPath), node.FullPath);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or
                                       NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private void EnsureParentDirectories(string fullPath)
    {
        Stack<string> missing = new();
        string parent = ParentOf(fullPath);
        while (!string.Equals(parent, "/", StringComparison.Ordinal) && !_nodes.ContainsKey(parent))
        {
            missing.Push(parent);
            if (missing.Count > Constants.MaxTocDepth)
            {
                throw new XisoFormatException(
                    $"invalid STFS entry at '{fullPath}': maximum directory depth {Constants.MaxTocDepth} exceeded.");
            }

            parent = ParentOf(parent);
        }

        while (missing.Count > 0)
        {
            string dir = missing.Pop();
            string name = dir[(dir.LastIndexOf('/') + 1)..];
            ExplorerNode directory = new(name, dir, IsDirectory: true, Size: 0, StartSector: 0,
                Attributes: Constants.AttributeDir);
            _nodes[dir] = directory;
            string grandParent = ParentOf(dir);
            if (!_children.TryGetValue(grandParent, out List<ExplorerNode>? siblings))
            {
                siblings = [];
                _children[grandParent] = siblings;
            }

            if (!siblings.Any(existing => string.Equals(existing.FullPath, dir,
                    StringComparison.OrdinalIgnoreCase)))
            {
                siblings.Add(directory);
            }

            if (!_children.ContainsKey(dir))
                _children[dir] = [];
        }
    }

    private static string Normalize(string path)
    {
        string normalized = path.Replace('\\', '/').Trim('/');
        return normalized.Length == 0 ? "/" : "/" + normalized;
    }

    private static string ParentOf(string fullPath)
    {
        int slash = fullPath.LastIndexOf('/');
        return slash <= 0 ? "/" : fullPath[..slash];
    }

    private static HashAlgorithm CreateHashAlgorithm(HashAlgorithmName algorithm)
    {
        if (algorithm == HashAlgorithmName.MD5)
            return MD5.Create();
        if (algorithm == HashAlgorithmName.SHA256)
            return SHA256.Create();
        if (algorithm == HashAlgorithmName.SHA1)
            return SHA1.Create();
        if (algorithm == HashAlgorithmName.SHA384)
            return SHA384.Create();
        if (algorithm == HashAlgorithmName.SHA512)
            return SHA512.Create();
        throw new NotSupportedException($"Hash algorithm '{algorithm.Name}' is not supported.");
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
