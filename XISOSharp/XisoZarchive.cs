using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using XISOSharp.BlockDevice;
using XISOSharp.Logging;
using XISOSharp.Models;
using ZArchiveSharp;
using ZArchiveSharp.Pipeline;

namespace XISOSharp;

/// <summary>
/// XISO → ZArchive (<c>.zar</c>) conversion — the compressed single-file layout
/// Xenia canary loads for Xbox dumps. Mirrors the ZarManager pipeline
/// (<c>../CSharp_ZArchiveSharp/References/ZarManager-1.2.0/core.py</c>: extract ISO, pack the tree with
/// <c>zarchive.exe</c>), but streams file bytes straight from the image into
/// <see cref="ZArchiveSharp.ZArchiveWriter"/> with no intermediate directory.
/// Every 64 KiB block is compressed with the pure-C# zstd encoder (level 6 by
/// default); incompressible blocks are stored raw, which is valid per spec.
/// Output opens in <c>zarchive.exe</c> and vice versa.
/// </summary>
public static class XisoZarchive
{
    /// <summary>
    /// ZAR name-table tree node built from the XISO directory walk before streaming file data.
    /// </summary>
    private sealed class PathNode
    {
        /// <summary>Child nodes sorted case-insensitively by name.</summary>
        internal readonly List<PathNode> Subnodes = [];

        /// <summary>Whether this node is a file (<c>false</c> for directories).</summary>
        internal bool IsFile;

        /// <summary>Index into the shared ZAR name table.</summary>
        internal int NameIndex;

        /// <summary>Partition-relative byte offset of the file data within the image.</summary>
        internal long SourceOffset;

        /// <summary>File size in bytes.</summary>
        internal ulong FileSize;
    }

    private static int GetOrAddName(List<string> names, Dictionary<string, int> lookup, string name)
    {
        if (lookup.TryGetValue(name, out int idx)) return idx;
        idx = names.Count;
        names.Add(name);
        lookup[name] = idx;
        return idx;
    }

    private static int CompareNodeName(string n1, string n2)
    {
        int min = Math.Min(n1.Length, n2.Length);
        for (int i = 0; i < min; i++)
        {
            char c1 = n1[i], c2 = n2[i];
            if (c1 >= 'A' && c1 <= 'Z') c1 = (char)(c1 + 32);
            if (c2 >= 'A' && c2 <= 'Z') c2 = (char)(c2 + 32);
            if (c1 != c2) return (byte)c1 - (byte)c2;
        }

        return n1.Length.CompareTo(n2.Length);
    }

    private static ushort ReadUShort(Stream fs)
    {
        Span<byte> buf = stackalloc byte[2];
        int total = 0;
        while (total < 2)
        {
            int n = fs.Read(buf[total..]);
            if (n == 0) throw new EndOfStreamException();
            total += n;
        }

        return System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf);
    }

    private static uint ReadUInt(Stream fs)
    {
        Span<byte> buf = stackalloc byte[4];
        int total = 0;
        while (total < 4)
        {
            int n = fs.Read(buf[total..]);
            if (n == 0) throw new EndOfStreamException();
            total += n;
        }

        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    /// <summary>Creates a ZArchive from an XISO file.</summary>
    /// <param name="isoPath">Path to the source XISO file.</param>
    /// <param name="zarPath">Destination ZAR path, or <c>null</c> to derive from <paramref name="isoPath"/>.</param>
    /// <param name="isoOffset">Byte offset of the XISO partition.</param>
    /// <param name="quiet">When <c>true</c>, suppresses logging.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="compressor">
    /// Block compressor, or <c>null</c> for the default zstd level 6.
    /// Pass <c>new ZarRawCompressor()</c> to store blocks raw.
    /// </param>
    /// <param name="progress">Optional pack progress sink.</param>
    /// <returns><c>true</c> on success; otherwise <c>false</c>.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static bool CreateZar(string isoPath, string? zarPath = null, long isoOffset = 0, bool quiet = false,
        CancellationToken ct = default, IZarBlockCompressor? compressor = null,
        IProgress<ZarProgress>? progress = null, XisoLogOptions? log = null)
    {
        ct.ThrowIfCancellationRequested();
        string outZar = zarPath ?? DeriveZarPath(isoPath);
        if (XisoPaths.AreSamePath(isoPath, outZar))
            throw new IOException("Source and destination paths are the same");
        using FileStream isoFs = new(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        return CreateZar(isoFs, isoOffset, outZar, false, quiet, ct, compressor, progress, log);
    }

    /// <summary>
    /// Creates a ZArchive from an XISO file with explicit <c>$SystemUpdate</c>
    /// filtering.
    /// </summary>
    public static bool CreateZar(string isoPath, string? zarPath, bool removeUpdate, long isoOffset = 0,
        bool quiet = false, CancellationToken ct = default, IZarBlockCompressor? compressor = null,
        IProgress<ZarProgress>? progress = null, XisoLogOptions? log = null)
    {
        ct.ThrowIfCancellationRequested();
        string outZar = zarPath ?? DeriveZarPath(isoPath);
        if (XisoPaths.AreSamePath(isoPath, outZar))
            throw new IOException("Source and destination paths are the same");
        using FileStream isoFs = new(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        return CreateZar(isoFs, isoOffset, outZar, removeUpdate, quiet, ct, compressor, progress, log);
    }

    /// <summary>
    /// Creates a ZArchive from an <see cref="Interfaces.ISourceFilesystem"/>
    /// tree without an intermediate ISO or host directory.
    /// </summary>
    public static bool CreateZar(Interfaces.ISourceFilesystem sourceFilesystem, string sourceRoot, string zarPath,
        bool removeUpdate = false, bool quiet = true, CancellationToken ct = default,
        IZarBlockCompressor? compressor = null, IProgress<ZarProgress>? progress = null,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(sourceFilesystem);
        ArgumentNullException.ThrowIfNull(sourceRoot);
        ArgumentException.ThrowIfNullOrEmpty(zarPath);
        ct.ThrowIfCancellationRequested();

        string root = sourceRoot.Replace('\\', '/').Trim('/');
        if (!sourceFilesystem.DirectoryExists(root))
        {
            throw new DirectoryNotFoundException(
                $"Source directory not found in the source filesystem: '{sourceRoot}'.");
        }

        List<ZarPackEntry> entries = [];
        CollectZarSourceEntries(sourceFilesystem, root, string.Empty, removeUpdate, entries, ct, depth: 0);
        if (!quiet)
            Logger.Log($"[INFO] Writing ZArchive to {zarPath}\n");

        ZarPipelineOptions options = new()
        {
            Compressor = compressor,
            CollisionPolicy = ZarCollisionPolicy.Overwrite,
        };
        string? directory = Path.GetDirectoryName(Path.GetFullPath(zarPath));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        try
        {
            ZarPackEngine.PackEntries(entries, root.Length == 0 ? sourceRoot : root, zarPath, options,
                progress, ct, ZarCollisionPolicy.Overwrite);
            return true;
        }
        catch (XisoFormatException ex)
        {
            if (!quiet) Logger.LogErr($"[ERROR] {ex.Message}\n");
            return false;
        }
        catch (InvalidOperationException ex)
        {
            if (!quiet) Logger.LogErr($"[ERROR] {ex.Message}\n");
            return false;
        }
    }

    private static void CollectZarSourceEntries(Interfaces.ISourceFilesystem sourceFilesystem,
        string storeDirectory, string archiveParent, bool removeUpdate, List<ZarPackEntry> entries,
        CancellationToken ct, int depth)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > Constants.MaxTocDepth)
        {
            throw new InvalidDataException(
                $"Source filesystem directory depth exceeds {Constants.MaxTocDepth} at '{storeDirectory}'.");
        }

        Interfaces.SourceEntry[] ordered = [.. sourceFilesystem.EnumerateEntries(storeDirectory)];
        Array.Sort(ordered, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        foreach (Interfaces.SourceEntry entry in ordered)
        {
            ct.ThrowIfCancellationRequested();
            string name = entry.Name;
            if (string.IsNullOrEmpty(name) || name is "." or ".." ||
                name.Contains('/') || name.Contains('\\'))
            {
                throw new InvalidDataException(
                    $"Source filesystem returned an invalid entry name '{name}' under '{storeDirectory}'.");
            }

            if (removeUpdate && entry.IsDirectory &&
                string.Equals(name, "$SystemUpdate", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string archivePath = archiveParent.Length == 0 ? name : archiveParent + "/" + name;
            string storePath = storeDirectory.Length == 0 ? name : storeDirectory + "/" + name;
            if (entry.IsDirectory)
            {
                entries.Add(new ZarPackEntry { RelativePath = archivePath, IsDirectory = true });
                CollectZarSourceEntries(sourceFilesystem, storePath, archivePath, removeUpdate, entries, ct,
                    depth + 1);
            }
            else
            {
                if (entry.Length < 0)
                {
                    throw new InvalidDataException(
                        $"Source filesystem reported a negative length for '{storePath}'.");
                }

                entries.Add(new ZarPackEntry
                {
                    RelativePath = archivePath,
                    IsDirectory = false,
                    Length = entry.Length,
                    OpenRead = () => sourceFilesystem.OpenRead(storePath),
                });
            }
        }
    }

    private static string DeriveZarPath(string input)
    {
        string dir = Path.GetDirectoryName(input) ?? "";
        string full = Path.GetFileName(input);
        if (full.EndsWith(".redump.iso", StringComparison.OrdinalIgnoreCase)) full = full[..^".redump.iso".Length];
        else if (full.EndsWith(".video.iso", StringComparison.OrdinalIgnoreCase)) full = full[..^".video.iso".Length];
        else if (full.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) full = full[..^".iso".Length];
        else if (full.EndsWith(".xiso", StringComparison.OrdinalIgnoreCase)) full = full[..^".xiso".Length];
        return Path.Combine(dir, $"{full}.zar");
    }

    /// <summary>Creates a ZArchive from an open XISO stream.</summary>
    /// <param name="isoFs">Open ISO stream positioned at the start of the file.</param>
    /// <param name="xisoOffset">Byte offset of the XISO partition.</param>
    /// <param name="zarPath">Destination ZAR path.</param>
    /// <param name="removeUpdate">When <c>true</c>, excludes the $SystemUpdate directory.</param>
    /// <param name="quiet">When <c>true</c>, suppresses logging.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="compressor">
    /// Block compressor, or <c>null</c> for the default zstd level 6.
    /// Pass <c>new ZarRawCompressor()</c> to store blocks raw.
    /// </param>
    /// <param name="progress">Optional pack progress sink.</param>
    /// <returns><c>true</c> on success; otherwise <c>false</c>.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static bool CreateZar(FileStream isoFs, long xisoOffset, string zarPath, bool removeUpdate, bool quiet,
        CancellationToken ct = default, IZarBlockCompressor? compressor = null,
        IProgress<ZarProgress>? progress = null, XisoLogOptions? log = null) =>
        CreateZar((Stream)isoFs, xisoOffset, zarPath, removeUpdate, quiet, ct, compressor, progress, log);

    /// <summary>
    /// Creates a ZArchive from a seekable stream containing an XISO image.
    /// </summary>
    public static bool CreateZar(Stream isoFs, long xisoOffset, string zarPath, bool removeUpdate, bool quiet,
        CancellationToken ct = default, IZarBlockCompressor? compressor = null,
        IProgress<ZarProgress>? progress = null, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(isoFs);
        ArgumentException.ThrowIfNullOrEmpty(zarPath);
        ct.ThrowIfCancellationRequested();
        if (!isoFs.CanRead || !isoFs.CanSeek)
            throw new ArgumentException("XISO stream must be readable and seekable.", nameof(isoFs));
        if (isoFs is FileStream fileFs && !string.IsNullOrEmpty(fileFs.Name) &&
            XisoPaths.AreSamePath(fileFs.Name, zarPath))
        {
            throw new IOException("Source and destination paths are the same");
        }
        if (!quiet) Logger.Log($"[INFO] Writing ZArchive to {zarPath}\n");
        // Only a destination this call started writing may be deleted on
        // failure: a parse error before packing must leave an existing .zar
        // (which this call never touched) alone, and a pre-existing archive is
        // never deleted (mirrors CisoWriter's created-only cleanup).
        bool destinationExisted;
        try
        {
            destinationExisted = File.Exists(zarPath);
        }
        catch
        {
            destinationExisted = true;
        }

        bool packStarted = false;
        try
        {
            // Standard sector-32 descriptor, or the rebuilt sector-0 layout. Invalid
            // inputs keep the historical base so downstream reads fail as before.
            long headerOffset = XisoReader.TryFindHeaderBase(isoFs, xisoOffset, out long detectedHeader)
                ? detectedHeader
                : xisoOffset + Constants.HeaderOffset;
            isoFs.Seek(headerOffset + 20, SeekOrigin.Begin);
            uint rootOffset = ReadUInt(isoFs);
            uint rootSize = ReadUInt(isoFs);

            // Parsing stays inside the try: a corrupt table must map to the
            // documented false return, not escape as a format exception (Todo #57).
            ParseXdvdfs(isoFs, xisoOffset, (long)rootOffset * Constants.SectorSize, rootSize, removeUpdate,
                out PathNode rootNode, out List<string> names);

            // The XISO walk order is the pack order (directories before
            // children, siblings case-insensitively sorted); the shared
            // engine streams it exactly like WriteNode did.
            XisoPackSource source = new(isoFs, xisoOffset, rootNode, names, $"XISO:{xisoOffset}");
            ZarPipelineOptions options = new()
            {
                Compressor = compressor,
                // Historical behavior: the destination is truncated.
                CollisionPolicy = ZarCollisionPolicy.Overwrite,
                // XboxKit writes the name table in btree discovery order (its
                // names list), not pack order — seed the writer with our
                // discovery list so the archives match byte-for-byte.
                NameOrder = names,
            };
            packStarted = true;
            ZarPipeline.PackSource(source, zarPath, options, progress, ct);
            return true;
        }
        catch (XisoFormatException ex)
        {
            if (!quiet) Logger.LogErr($"[ERROR] {ex.Message}\n");
            DeleteIncomplete(zarPath);
            return false;
        }
        catch (EndOfStreamException)
        {
            if (!quiet) Logger.LogErr("[ERROR] truncated XISO: unexpected end of the image file.\n");
            DeleteIncomplete(zarPath);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            if (!quiet) Logger.LogErr($"[ERROR] {ex.Message}\n");
            DeleteIncomplete(zarPath);
            return false;
        }
        catch
        {
            DeleteIncomplete(zarPath);
            throw;
        }

        void DeleteIncomplete(string path)
        {
            if (!packStarted || destinationExisted)
                return;

            try
            {
                File.Delete(path);
            }
            catch
            {
                // best effort
            }
        }
    }

    /// <summary>
    /// Creates a ZArchive from a seekable XISO stream directly onto a writable
    /// destination stream. Both streams remain open; the destination is rewound
    /// when it is seekable.
    /// </summary>
    public static bool CreateZar(Stream isoFs, long xisoOffset, Stream destination, bool removeUpdate = false,
        bool quiet = true, CancellationToken ct = default, IZarBlockCompressor? compressor = null,
        IProgress<ZarProgress>? progress = null, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(isoFs);
        ArgumentNullException.ThrowIfNull(destination);
        ct.ThrowIfCancellationRequested();
        if (!isoFs.CanRead || !isoFs.CanSeek)
            throw new ArgumentException("XISO stream must be readable and seekable.", nameof(isoFs));
        if (!destination.CanWrite)
            throw new ArgumentException("Destination stream must be writable.", nameof(destination));
        if (ReferenceEquals(isoFs, destination))
            throw new IOException("Source and destination streams are the same.");

        if (destination.CanSeek)
        {
            destination.SetLength(0);
            destination.Seek(0, SeekOrigin.Begin);
        }

        string displayPath = $"XISO:{xisoOffset}";
        try
        {
            long headerOffset = XisoReader.TryFindHeaderBase(isoFs, xisoOffset, out long detectedHeader)
                ? detectedHeader
                : xisoOffset + Constants.HeaderOffset;
            isoFs.Seek(headerOffset + 20, SeekOrigin.Begin);
            uint rootOffset = ReadUInt(isoFs);
            uint rootSize = ReadUInt(isoFs);
            ParseXdvdfs(isoFs, xisoOffset, (long)rootOffset * Constants.SectorSize, rootSize, removeUpdate,
                out PathNode rootNode, out List<string> names);
            XisoPackSource source = new(isoFs, xisoOffset, rootNode, names, displayPath);
            IReadOnlyList<ZarPackEntry> entries = source.Collect(ct);
            long filesTotal = entries.LongCount(static e => !e.IsDirectory);
            long bytesTotal = 0;
            foreach (ZarPackEntry entry in entries)
            {
                if (!entry.IsDirectory) bytesTotal += Math.Max(0, entry.Length);
            }

            long filesDone = 0;
            long bytesDone = 0;
            byte[] buffer = new byte[1 << 20];
            using (ZArchiveWriter writer = new(destination, compressor, names))
            {
                foreach (ZarPackEntry entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.IsDirectory)
                    {
                        if (!writer.MakeDir(entry.RelativePath, recursive: false))
                            throw new InvalidOperationException($"Failed to create directory {entry.RelativePath}");
                        continue;
                    }

                    if (!writer.StartNewFile(entry.RelativePath))
                        throw new InvalidOperationException($"Failed to start archive file {entry.RelativePath}");
                    using (Stream input = entry.OpenRead!())
                    {
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            writer.AppendData(buffer.AsSpan(0, read));
                            bytesDone += read;
                        }
                    }

                    filesDone++;
                    progress?.Report(new ZarProgress(
                        ZarOperation.Pack, displayPath, "<stream>", entry.RelativePath,
                        filesDone, filesTotal, bytesDone, bytesTotal));
                }

                writer.Finalize();
            }

            progress?.Report(new ZarProgress(
                ZarOperation.Pack, displayPath, "<stream>", string.Empty,
                filesDone, filesTotal, bytesDone, bytesTotal));
            return true;
        }
        catch (XisoFormatException ex)
        {
            if (!quiet) Logger.LogErr($"[ERROR] {ex.Message}\n");
            return false;
        }
        catch (EndOfStreamException)
        {
            if (!quiet) Logger.LogErr("[ERROR] truncated XISO: unexpected end of the image file.\n");
            return false;
        }
        catch (InvalidOperationException ex)
        {
            if (!quiet) Logger.LogErr($"[ERROR] {ex.Message}\n");
            return false;
        }
    }

    /// <summary>
    /// Creates a ZArchive from an <see cref="Interfaces.IBlockDevice"/>-backed
    /// XISO image path destination. The device remains open.
    /// </summary>
    public static bool CreateZar(Interfaces.IBlockDevice isoDevice, long xisoOffset, string zarPath,
        bool removeUpdate, bool quiet, CancellationToken ct = default, IZarBlockCompressor? compressor = null,
        IProgress<ZarProgress>? progress = null, XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(isoDevice);
        using BlockDeviceStream stream = new(isoDevice, leaveOpen: true);
        return CreateZar(stream, xisoOffset, zarPath, removeUpdate, quiet, ct, compressor, progress, log);
    }

    /// <summary>
    /// Creates a ZArchive from an <see cref="Interfaces.IBlockDevice"/>-backed
    /// XISO image onto a writable destination stream. The device remains open.
    /// </summary>
    public static bool CreateZar(Interfaces.IBlockDevice isoDevice, long xisoOffset, Stream destination,
        bool removeUpdate = false, bool quiet = true, CancellationToken ct = default,
        IZarBlockCompressor? compressor = null, IProgress<ZarProgress>? progress = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(isoDevice);
        using BlockDeviceStream stream = new(isoDevice, leaveOpen: true);
        return CreateZar(stream, xisoOffset, destination, removeUpdate, quiet, ct, compressor, progress, log);
    }

    /// <summary>
    /// Lists every entry in a ZArchive (<c>.zar</c>) name tree, parents before
    /// children and siblings in stored order.
    /// </summary>
    /// <param name="zarPath">Path to the <c>.zar</c> archive.</param>
    /// <returns>Entries in archive order, with leading-<c>/</c> paths.</returns>
    /// <exception cref="ArgumentException"><paramref name="zarPath"/> is null or empty.</exception>
    /// <exception cref="FileNotFoundException">The archive does not exist.</exception>
    /// <exception cref="UnauthorizedAccessException">The archive cannot be read.</exception>
    /// <exception cref="InvalidDataException">The archive is malformed or contains an unsafe name.</exception>
    public static IReadOnlyList<ZarEntry> ListZar(string zarPath) => ListZar(zarPath, removeUpdate: false);

    /// <summary>
    /// Lists every entry in a ZArchive, optionally excluding
    /// <c>$SystemUpdate</c> directories and their subtrees (the same filter as
    /// <see cref="CreateZar(FileStream,long,string,bool,bool,CancellationToken,IZarBlockCompressor?,IProgress{ZarProgress}?, XisoLogOptions?)"/>).
    /// </summary>
    public static IReadOnlyList<ZarEntry> ListZar(string zarPath, bool removeUpdate)
    {
        ArgumentException.ThrowIfNullOrEmpty(zarPath);
        using ZArchiveReader reader = OpenZarOrThrow(zarPath);
        List<ZarEntry> entries = new();
        WalkZar(reader, ZArchiveReader.RootNode, string.Empty, entries, 0, removeUpdate);
        return entries;
    }

    /// <summary>
    /// Lists every entry in a ZArchive read from a seekable stream. The caller
    /// owns <paramref name="source"/>; it is left open.
    /// </summary>
    public static IReadOnlyList<ZarEntry> ListZar(Stream source, bool removeUpdate = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        using ZArchiveReader reader = OpenZarStreamOrThrow(source);
        List<ZarEntry> entries = new();
        WalkZar(reader, ZArchiveReader.RootNode, string.Empty, entries, 0, removeUpdate);
        return entries;
    }

    /// <summary>
    /// Lists every entry in a ZArchive read from an
    /// <see cref="Interfaces.IBlockDevice"/>. The device remains open.
    /// </summary>
    public static IReadOnlyList<ZarEntry> ListZar(Interfaces.IBlockDevice device, bool removeUpdate = false)
    {
        ArgumentNullException.ThrowIfNull(device);
        using BlockDeviceStream stream = new(device, leaveOpen: true);
        return ListZar(stream, removeUpdate);
    }

    /// <summary>
    /// Opens a ZArchive with a random-access cached reader. The returned
    /// <see cref="XisoZarArchive"/> can be used to open seekable entry streams
    /// and to synthesize a virtual XISO sector image
    /// (<c>XisoZarArchive.OpenVirtualImage</c> / <see cref="ZarBlockDevice"/>).
    /// </summary>
    /// <param name="zarPath">Path to the <c>.zar</c> archive.</param>
    /// <param name="share">File sharing mode for the archive.</param>
    /// <returns>An open archive; dispose it to release the underlying file.</returns>
    public static XisoZarArchive Open(string zarPath, FileShare share = FileShare.Read)
    {
        ArgumentException.ThrowIfNullOrEmpty(zarPath);
        return new XisoZarArchive(zarPath, OpenZarOrThrow(zarPath, share));
    }

    /// <summary>
    /// Opens a seekable, read-only stream over a single ZArchive file entry.
    /// Reads are served from <see cref="ZArchiveReader.ReadFromFile"/>'s
    /// decompressed block cache. Disposing the stream disposes the underlying
    /// archive reader.
    /// </summary>
    /// <param name="zarPath">Path to the <c>.zar</c> archive.</param>
    /// <param name="internalPath">Archive path (case-insensitive, <c>/</c> or <c>\</c> normalized).</param>
    /// <param name="share">File sharing mode for the archive.</param>
    /// <exception cref="InvalidDataException">The archive is malformed, the path is missing, or it names a directory.</exception>
    public static Stream OpenEntryStream(string zarPath, string internalPath, FileShare share = FileShare.Read) =>
        OpenEntryStream(zarPath, internalPath, share, removeUpdate: false);

    /// <summary>
    /// Opens a seekable entry stream, optionally returning not-found for
    /// entries excluded by the <c>$SystemUpdate</c> filter.
    /// </summary>
    /// <param name="zarPath">Path to the <c>.zar</c> archive.</param>
    /// <param name="internalPath">Archive file path.</param>
    /// <param name="removeUpdate">Exclude <c>$SystemUpdate</c> entries.</param>
    public static Stream OpenEntryStream(string zarPath, string internalPath, bool removeUpdate) =>
        OpenEntryStream(zarPath, internalPath, FileShare.Read, removeUpdate);

    /// <summary>
    /// Opens a seekable entry stream with a caller-chosen share mode and
    /// optional <c>$SystemUpdate</c> filtering.
    /// </summary>
    public static Stream OpenEntryStream(string zarPath, string internalPath, FileShare share, bool removeUpdate)
    {
        ArgumentException.ThrowIfNullOrEmpty(zarPath);
        ArgumentNullException.ThrowIfNull(internalPath);
        ZArchiveReader reader = OpenZarOrThrow(zarPath, share);
        try
        {
            if (!TryResolveZarFile(reader, internalPath, removeUpdate, out uint node, out _, out bool isDirectory))
                throw XisoPathErrors.NotFound(internalPath);
            if (isDirectory)
                throw new InvalidDataException($"Cannot open a directory as a file: {internalPath}");
            return new OwnedZarStream(reader.OpenRead(node), reader);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Computes the hash of a single file inside a ZArchive (<c>.zar</c>),
    /// mirroring <see cref="XisoReader.ComputeFileHash(string,string,HashAlgorithmName)"/>
    /// so an archive can be compared with the ISO it was packed from (for
    /// example through <see cref="XisoValidator.ValidateConversion(string,string,bool, XisoLogOptions?)"/>).
    /// </summary>
    /// <param name="zarPath">Path to the <c>.zar</c> archive.</param>
    /// <param name="internalPath">Archive path (e.g. <c>"/subdir/file.xbe"</c>; case-insensitive).</param>
    /// <param name="algorithm">Hash algorithm to use (<see cref="HashAlgorithmName.MD5"/> or <see cref="HashAlgorithmName.SHA256"/>).</param>
    /// <returns>Hash bytes, or <c>null</c> when the file does not exist.</returns>
    /// <exception cref="ArgumentException"><paramref name="zarPath"/> is null or empty.</exception>
    /// <exception cref="FileNotFoundException">The archive does not exist.</exception>
    /// <exception cref="UnauthorizedAccessException">The archive cannot be read.</exception>
    /// <exception cref="InvalidDataException">The archive is malformed, the path is a directory, or the entry is truncated.</exception>
    /// <exception cref="NotSupportedException">The hash algorithm is not supported.</exception>
    public static byte[]? ComputeFileHash(string zarPath, string internalPath, HashAlgorithmName algorithm) =>
        ComputeFileHash(zarPath, internalPath, algorithm, removeUpdate: false);

    /// <summary>
    /// <see cref="ComputeFileHash(string,string,HashAlgorithmName)"/> with the
    /// optional <c>$SystemUpdate</c> filter (returns <c>null</c> for an excluded
    /// path).
    /// </summary>
    public static byte[]? ComputeFileHash(string zarPath, string internalPath, HashAlgorithmName algorithm,
        bool removeUpdate)
    {
        ArgumentException.ThrowIfNullOrEmpty(zarPath);
        ArgumentNullException.ThrowIfNull(internalPath);

        using ZArchiveReader reader = OpenZarOrThrow(zarPath);
        if (!TryResolveZarFile(reader, internalPath, removeUpdate, out uint node, out ulong size,
                out bool isDirectory))
            return null;
        if (isDirectory)
            throw new InvalidDataException($"Cannot hash a directory: {internalPath}");

        using HashAlgorithm hasher = CreateHashAlgorithm(algorithm);
        if (size == 0) return hasher.ComputeHash(Array.Empty<byte>());

        byte[] buffer = ArrayPool<byte>.Shared.Rent(Constants.ReadWriteBufferSize);
        try
        {
            ulong consumed = 0;
            ulong remaining = size;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min((ulong)buffer.Length, remaining);
                ulong read = reader.ReadFromFile(node, consumed, buffer.AsSpan(0, toRead));
                if (read == 0)
                {
                    throw new InvalidDataException(
                        $"Truncated ZArchive file data for {internalPath}: expected {size}, remaining {remaining}.");
                }

                hasher.TransformBlock(buffer, 0, (int)read, null, 0);
                consumed += read;
                remaining -= read;
            }

            hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return hasher.Hash;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Computes the hash of a ZArchive entry after applying the <c>.xbe</c> media-enable
    /// patch, mirroring <see cref="XisoReader.ComputeFileHashWithMediaEnablePatch"/>.
    /// </summary>
    internal static byte[]? ComputeFileHashWithMediaEnablePatch(string zarPath, string internalPath,
        HashAlgorithmName algorithm)
    {
        ArgumentException.ThrowIfNullOrEmpty(zarPath);
        ArgumentNullException.ThrowIfNull(internalPath);

        using ZArchiveReader reader = OpenZarOrThrow(zarPath);
        if (!TryResolveZarFile(reader, internalPath, out uint node, out ulong size, out bool isDirectory))
            return null;
        if (isDirectory)
            throw new InvalidDataException($"Cannot hash a directory: {internalPath}");

        long length = (long)size;
        ulong consumed = 0;
        try
        {
            // ReSharper disable once AccessToDisposedClosure — read runs synchronously inside ComputeHash.
            return MediaEnableHasher.ComputeHash(algorithm, length, (buffer, offset, count) =>
            {
                ulong read = reader.ReadFromFile(node, consumed, buffer.AsSpan(offset, count));
                consumed += read;
                return (int)read;
            });
        }
        catch (TruncatedCopyException ex)
        {
            throw new InvalidDataException(
                $"Truncated ZArchive file data for {internalPath}: expected {size}, remaining {size - consumed}.", ex);
        }
    }

    private static HashAlgorithm CreateHashAlgorithm(HashAlgorithmName algorithm)
    {
        if (algorithm == HashAlgorithmName.MD5) return MD5.Create();
        if (algorithm == HashAlgorithmName.SHA256) return SHA256.Create();
        if (algorithm == HashAlgorithmName.SHA1) return SHA1.Create();
        if (algorithm == HashAlgorithmName.SHA384) return SHA384.Create();
        if (algorithm == HashAlgorithmName.SHA512) return SHA512.Create();

        throw new NotSupportedException($"Hash algorithm '{algorithm.Name}' is not supported.");
    }

    /// <summary>
    /// Resolves an archive path (<c>/a/b/c.txt</c>) to its name-tree node.
    /// Returns <c>false</c> when any segment is missing; reports whether the
    /// final match is a directory so callers can reject hashing it.
    /// </summary>
    internal static bool TryResolveZarFile(ZArchiveReader reader, string internalPath, out uint node, out ulong size,
        out bool isDirectory) =>
        TryResolveZarFile(reader, internalPath, removeUpdate: false, out node, out size, out isDirectory);

    internal static bool TryResolveZarFile(ZArchiveReader reader, string internalPath, bool removeUpdate,
        out uint node, out ulong size, out bool isDirectory)
    {
        node = 0;
        size = 0;
        isDirectory = false;

        string[] segments = internalPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;

        uint current = ZArchiveReader.RootNode;
        for (int s = 0; s < segments.Length; s++)
        {
            uint count = reader.GetDirEntryCount(current);
            bool found = false;
            for (uint index = 0; index < count; index++)
            {
                if (!reader.TryGetDirEntry(current, index, out uint child, out ZArchiveReader.DirEntry entry))
                {
                    throw new InvalidDataException($"Invalid ZArchive directory entry under '{internalPath}'.");
                }

                if (removeUpdate && IsSystemUpdateEntry(entry))
                    continue;
                if (!string.Equals(entry.Name, segments[s], StringComparison.OrdinalIgnoreCase)) continue;

                found = true;
                if (entry.IsDirectory)
                {
                    if (s == segments.Length - 1)
                    {
                        isDirectory = true;
                        return true;
                    }

                    current = child;
                    break;
                }

                // A file in the middle of the path cannot be descended into.
                if (s != segments.Length - 1) return false;

                node = child;
                size = entry.Size;
                return true;
            }

            if (!found) return false;
        }

        return false;
    }

    /// <summary>
    /// Extracts every file and directory from a ZArchive into
    /// <paramref name="outputDirectory"/>.
    /// </summary>
    /// <param name="zarPath">Path to the <c>.zar</c> archive.</param>
    /// <param name="outputDirectory">Destination directory (created when missing).</param>
    /// <param name="skipExisting">Skip files that already exist instead of overwriting.</param>
    /// <param name="progress">Optional progress channel (<see cref="ProgressInfoType.FileProgress"/> per chunk and <see cref="ProgressInfoType.FileAdded"/> per file).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="maxTotalBytes">Optional cap on the total bytes written; <c>null</c> means no cap.</param>
    /// <param name="maxEntries">Optional cap on the number of files and directories visited; <c>null</c> means no cap.</param>
    /// <returns><c>0</c> on success.</returns>
    /// <exception cref="ArgumentException">A path is null or empty.</exception>
    /// <exception cref="FileNotFoundException">The archive does not exist.</exception>
    /// <exception cref="UnauthorizedAccessException">The archive or an output path cannot be accessed.</exception>
    /// <exception cref="InvalidDataException">
    /// The archive is malformed, contains an unsafe entry name, nests directories deeper than
    /// <see cref="Constants.MaxTocDepth"/>, or declares an entry too large to extract.
    /// </exception>
    /// <exception cref="TruncatedCopyException">An entry's data ends before its declared size.</exception>
    /// <exception cref="IOException">An output file cannot be written.</exception>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int ExtractZar(string zarPath, string outputDirectory, bool skipExisting = false,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default,
        long? maxTotalBytes = null, int? maxEntries = null, XisoLogOptions? log = null) =>
        ExtractZar(zarPath, outputDirectory, ExtractNamePolicy.Reject, skipExisting, removeUpdate: false,
            progress, ct, maxTotalBytes, maxEntries, log);

    /// <summary>Asynchronous wrapper over <see cref="ExtractZar(string,string,bool,IProgress{ProgressInfo}?,CancellationToken,long?,int?, XisoLogOptions?)"/>.</summary>
    public static Task<int> ExtractZarAsync(string zarPath, string outputDirectory, bool skipExisting = false,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default,
        long? maxTotalBytes = null, int? maxEntries = null, XisoLogOptions? log = null) =>
        Task.Run(() => ExtractZar(zarPath, outputDirectory, skipExisting, progress, ct, maxTotalBytes, maxEntries,
            log), ct);

    /// <summary>
    /// Extracts a ZArchive while optionally excluding <c>$SystemUpdate</c>
    /// directories and their subtrees.
    /// </summary>
    public static int ExtractZar(string zarPath, string outputDirectory, bool skipExisting, bool removeUpdate,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default,
        long? maxTotalBytes = null, int? maxEntries = null, XisoLogOptions? log = null) =>
        ExtractZar(zarPath, outputDirectory, ExtractNamePolicy.Reject, skipExisting, removeUpdate,
            progress, ct, maxTotalBytes, maxEntries, log);

    /// <summary>
    /// Extracts every file and directory from a ZArchive into
    /// <paramref name="outputDirectory"/> using <paramref name="namePolicy"/>
    /// for entry names that are unsafe on the host.
    /// </summary>
    /// <param name="zarPath">Path to the <c>.zar</c> archive.</param>
    /// <param name="outputDirectory">Destination directory (created when missing).</param>
    /// <param name="namePolicy">
    /// <see cref="ExtractNamePolicy.Reject"/> (fail fast),
    /// <see cref="ExtractNamePolicy.Sanitize"/> (replace unsafe characters and
    /// disambiguate collisions) or <see cref="ExtractNamePolicy.Skip"/> (omit
    /// the entry and a skipped directory's subtree).
    /// </param>
    /// <param name="skipExisting">Skip files that already exist instead of overwriting.</param>
    /// <param name="progress">Optional progress channel (<see cref="ProgressInfoType.FileProgress"/> per chunk and <see cref="ProgressInfoType.FileAdded"/> per file).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="maxTotalBytes">Optional cap on the total bytes written; <c>null</c> means no cap.</param>
    /// <param name="maxEntries">Optional cap on the number of files and directories visited; <c>null</c> means no cap.</param>
    /// <returns><c>0</c> on success.</returns>
    /// <exception cref="ArgumentException">A path is null or empty.</exception>
    /// <exception cref="FileNotFoundException">The archive does not exist.</exception>
    /// <exception cref="UnauthorizedAccessException">The archive or an output path cannot be accessed.</exception>
    /// <exception cref="InvalidDataException">
    /// The archive is malformed, contains an unsafe entry name, nests directories deeper than
    /// <see cref="Constants.MaxTocDepth"/>, or declares an entry too large to extract.
    /// </exception>
    /// <exception cref="TruncatedCopyException">An entry's data ends before its declared size.</exception>
    /// <exception cref="IOException">An output file cannot be written.</exception>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int ExtractZar(string zarPath, string outputDirectory, ExtractNamePolicy namePolicy,
        bool skipExisting = false, IProgress<ProgressInfo>? progress = null, CancellationToken ct = default,
        long? maxTotalBytes = null, int? maxEntries = null, XisoLogOptions? log = null) =>
        ExtractZar(zarPath, outputDirectory, namePolicy, skipExisting, removeUpdate: false, progress, ct,
            maxTotalBytes, maxEntries, log);

    /// <summary>
    /// Extracts a ZArchive using <paramref name="namePolicy"/> and optional
    /// <c>$SystemUpdate</c> filtering.
    /// </summary>
    public static int ExtractZar(string zarPath, string outputDirectory, ExtractNamePolicy namePolicy,
        bool skipExisting, bool removeUpdate, IProgress<ProgressInfo>? progress = null,
        CancellationToken ct = default, long? maxTotalBytes = null, int? maxEntries = null,
        XisoLogOptions? log = null) =>
        ExtractZarPathCore(zarPath, outputDirectory, namePolicy, skipExisting, removeUpdate,
            progress, ct, maxTotalBytes, maxEntries, jobs: 1, log);

    /// <summary>
    /// Extracts a ZArchive to a host directory using a bounded worker pool for
    /// independent file copies. Output is byte-identical to <c>jobs: 1</c>.
    /// </summary>
    public static int ExtractZar(string zarPath, string outputDirectory, int jobs,
        bool skipExisting = false, bool removeUpdate = false,
        ExtractNamePolicy namePolicy = ExtractNamePolicy.Reject,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default,
        long? maxTotalBytes = null, int? maxEntries = null, XisoLogOptions? log = null) =>
        ExtractZarPathCore(zarPath, outputDirectory, namePolicy, skipExisting, removeUpdate,
            progress, ct, maxTotalBytes, maxEntries, jobs, log);

    /// <summary>
    /// Extracts a ZArchive with explicit name policy, <c>$SystemUpdate</c>
    /// filtering and parallel workers.
    /// </summary>
    public static int ExtractZar(string zarPath, string outputDirectory, ExtractNamePolicy namePolicy,
        bool skipExisting, bool removeUpdate, int jobs, IProgress<ProgressInfo>? progress = null,
        CancellationToken ct = default, long? maxTotalBytes = null, int? maxEntries = null,
        XisoLogOptions? log = null) =>
        ExtractZarPathCore(zarPath, outputDirectory, namePolicy, skipExisting, removeUpdate,
            progress, ct, maxTotalBytes, maxEntries, jobs, log);

    /// <summary>
    /// Extracts a ZArchive from a seekable stream to a host directory. The
    /// caller owns <paramref name="source"/>; it is left open.
    /// </summary>
    public static int ExtractZar(Stream source, string outputDirectory, bool skipExisting = false,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default,
        long? maxTotalBytes = null, int? maxEntries = null, bool removeUpdate = false, int jobs = 1,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(source);
        using ZArchiveReader reader = OpenZarStreamOrThrow(source);
        return ExtractZarReaderCore(reader, outputDirectory, ExtractNamePolicy.Reject, skipExisting, removeUpdate,
            progress, ct, maxTotalBytes, maxEntries, jobs);
    }

    /// <summary>
    /// Extracts a ZArchive from a seekable stream with an explicit host-safety
    /// name policy and <c>$SystemUpdate</c> filtering. The caller owns
    /// <paramref name="source"/>; it is left open.
    /// </summary>
    public static int ExtractZar(Stream source, string outputDirectory, ExtractNamePolicy namePolicy,
        bool skipExisting = false, bool removeUpdate = false, int jobs = 1,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default,
        long? maxTotalBytes = null, int? maxEntries = null, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(source);
        using ZArchiveReader reader = OpenZarStreamOrThrow(source);
        return ExtractZarReaderCore(reader, outputDirectory, namePolicy, skipExisting, removeUpdate,
            progress, ct, maxTotalBytes, maxEntries, jobs);
    }

    /// <summary>
    /// Extracts a ZArchive from an <see cref="Interfaces.IBlockDevice"/> to a
    /// host directory. The device remains open.
    /// </summary>
    public static int ExtractZar(Interfaces.IBlockDevice sourceDevice, string outputDirectory,
        bool skipExisting = false, IProgress<ProgressInfo>? progress = null, CancellationToken ct = default,
        long? maxTotalBytes = null, int? maxEntries = null, bool removeUpdate = false, int jobs = 1,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(sourceDevice);
        using BlockDeviceStream stream = new(sourceDevice, leaveOpen: true);
        return ExtractZar(stream, outputDirectory, skipExisting, progress, ct, maxTotalBytes, maxEntries,
            removeUpdate, jobs, log);
    }

    /// <summary>
    /// Extracts a ZArchive into an <see cref="Interfaces.IFilesystem"/>
    /// destination (for example <see cref="MemoryFilesystem"/>) without host
    /// paths. Implementations need not be thread-safe, so destination writes are
    /// sequential.
    /// </summary>
    public static int ExtractZar(string zarPath, Interfaces.IFilesystem destination,
        ExtractNamePolicy namePolicy = ExtractNamePolicy.Reject, bool skipExisting = false,
        bool removeUpdate = false, int jobs = 1, IProgress<ProgressInfo>? progress = null,
        CancellationToken ct = default, long? maxTotalBytes = null, int? maxEntries = null,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentException.ThrowIfNullOrEmpty(zarPath);
        ArgumentNullException.ThrowIfNull(destination);
        using ZArchiveReader reader = OpenZarOrThrow(zarPath);
        return ExtractZarToFilesystemCore(reader, destination, namePolicy, skipExisting, removeUpdate,
            progress, ct, maxTotalBytes, maxEntries, jobs);
    }

    /// <summary>
    /// Extracts a ZArchive stream into an <see cref="Interfaces.IFilesystem"/>
    /// destination. The caller owns <paramref name="source"/>; it is left open.
    /// </summary>
    public static int ExtractZar(Stream source, Interfaces.IFilesystem destination,
        ExtractNamePolicy namePolicy = ExtractNamePolicy.Reject, bool skipExisting = false,
        bool removeUpdate = false, int jobs = 1, IProgress<ProgressInfo>? progress = null,
        CancellationToken ct = default, long? maxTotalBytes = null, int? maxEntries = null,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        using ZArchiveReader reader = OpenZarStreamOrThrow(source);
        return ExtractZarToFilesystemCore(reader, destination, namePolicy, skipExisting, removeUpdate,
            progress, ct, maxTotalBytes, maxEntries, jobs);
    }

    private static int ExtractZarPathCore(string zarPath, string outputDirectory, ExtractNamePolicy namePolicy,
        bool skipExisting, bool removeUpdate, IProgress<ProgressInfo>? progress, CancellationToken ct,
        long? maxTotalBytes, int? maxEntries, int jobs, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentException.ThrowIfNullOrEmpty(zarPath);
        ArgumentException.ThrowIfNullOrEmpty(outputDirectory);
        ValidateExtractZarLimits(ct, maxTotalBytes, maxEntries, jobs);
        using ZArchiveReader reader = OpenZarOrThrow(zarPath);
        return ExtractZarReaderCore(reader, outputDirectory, namePolicy, skipExisting, removeUpdate,
            progress, ct, maxTotalBytes, maxEntries, jobs);
    }

    private static void ValidateExtractZarLimits(CancellationToken ct,
        long? maxTotalBytes, int? maxEntries, int jobs)
    {
        ct.ThrowIfCancellationRequested();
        if (maxTotalBytes is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTotalBytes), maxTotalBytes, "Must be non-negative.");
        }

        if (maxEntries is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), maxEntries, "Must be non-negative.");
        }

        if (jobs < 1 || jobs > UnpackOptions.MaxParallelism)
        {
            throw new ArgumentOutOfRangeException(nameof(jobs),
                $"ZArchive extraction jobs must be 1..{UnpackOptions.MaxParallelism}.");
        }
    }

    private static int ExtractZarReaderCore(ZArchiveReader reader, string outputDirectory,
        ExtractNamePolicy namePolicy, bool skipExisting, bool removeUpdate,
        IProgress<ProgressInfo>? progress, CancellationToken ct, long? maxTotalBytes, int? maxEntries, int jobs)
    {
        ArgumentException.ThrowIfNullOrEmpty(outputDirectory);
        ValidateExtractZarLimits(ct, maxTotalBytes, maxEntries, jobs);
        Directory.CreateDirectory(outputDirectory);
        List<string> directories = [];
        List<ZarExtractFile> files = [];
        HashSet<string> usedNames = new(NewNameComparer());
        int entriesVisited = 0;
        BuildZarExtractPlan(reader, ZArchiveReader.RootNode, string.Empty, namePolicy, removeUpdate,
            usedNames, ct, ref entriesVisited, maxEntries, directories, files, depth: 0);
        ExecuteZarLocalExtract(reader, outputDirectory, directories, files, skipExisting, progress, ct,
            maxTotalBytes, jobs);
        progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
        return 0;
    }

    private static int ExtractZarToFilesystemCore(ZArchiveReader reader, Interfaces.IFilesystem destination,
        ExtractNamePolicy namePolicy, bool skipExisting, bool removeUpdate,
        IProgress<ProgressInfo>? progress, CancellationToken ct, long? maxTotalBytes, int? maxEntries, int jobs)
    {
        ValidateExtractZarLimits(ct, maxTotalBytes, maxEntries, jobs);
        List<string> directories = [];
        List<ZarExtractFile> files = [];
        HashSet<string> usedNames = new(NewNameComparer());
        int entriesVisited = 0;
        BuildZarExtractPlan(reader, ZArchiveReader.RootNode, string.Empty, namePolicy, removeUpdate,
            usedNames, ct, ref entriesVisited, maxEntries, directories, files, depth: 0);
        ExecuteZarFilesystemExtract(reader, destination, directories, files, skipExisting, progress, ct,
            maxTotalBytes);
        progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
        return 0;
    }

    /// <summary>
    /// Converts a ZArchive to a plain ISO by streaming the synthesized
    /// <see cref="BlockDevice.ZarBlockDevice"/> virtual XISO view. The archive
    /// stores the file tree rather than a volume descriptor, so the resulting
    /// virtual image is deterministic (FILETIME <c>0</c>).
    /// </summary>
    /// <param name="zarPath">Path to the <c>.zar</c> archive.</param>
    /// <param name="isoPath">Destination ISO path; defaults to the archive name with <c>.iso</c>.</param>
    /// <param name="overwrite">Overwrite an existing ISO (default <c>false</c>).</param>
    /// <param name="progress">Optional progress channel.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>0</c> on success.</returns>
    /// <exception cref="ArgumentException">A path is null or empty.</exception>
    /// <exception cref="FileNotFoundException">The archive does not exist.</exception>
    /// <exception cref="IOException">The output exists and <paramref name="overwrite"/> is <c>false</c>, or an I/O error occurred.</exception>
    /// <exception cref="InvalidDataException">The archive is malformed.</exception>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int ConvertZarToIso(string zarPath, string? isoPath = null, bool overwrite = false,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default,
        XisoLogOptions? log = null) =>
        ConvertZarToIso(zarPath, isoPath, overwrite, removeUpdate: false, progress, ct, log);

    /// <summary>
    /// Converts a ZArchive to a plain ISO, optionally excluding
    /// <c>$SystemUpdate</c> from the synthesized virtual image.
    /// </summary>
    public static int ConvertZarToIso(string zarPath, string? isoPath, bool overwrite, bool removeUpdate,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentException.ThrowIfNullOrEmpty(zarPath);
        ct.ThrowIfCancellationRequested();
        string output = isoPath ?? DeriveIsoPath(zarPath);
        if (XisoPaths.AreSamePath(zarPath, output))
            throw new IOException("Source and destination paths are the same.");
        if (!overwrite && File.Exists(output))
        {
            throw new IOException($"Output already exists: {output}");
        }

        string temp = output + ".tmp";
        try
        {
            using (ZarBlockDevice device = new(zarPath, FileShare.Read, removeUpdate))
            using (FileStream destination = new(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                       1 << 20, FileOptions.SequentialScan))
            {
                long length = device.Length;
                bool sparse = SparseFile.TryEnable(destination);
                SparseFile.Prepare(destination, length);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
                try
                {
                    long copied = 0;
                    while (copied < length)
                    {
                        ct.ThrowIfCancellationRequested();
                        int want = (int)Math.Min(buffer.Length, length - copied);
                        int read = device.Read(copied, buffer.AsSpan(0, want));
                        if (read <= 0)
                        {
                            throw new InvalidDataException(
                                $"Truncated virtual ZArchive image at offset {copied}.");
                        }

                        SparseFile.WriteOrSeekZeros(destination, buffer.AsSpan(0, read), sparse);
                        copied += read;
                        progress?.Report(new ProgressInfo(ProgressInfoType.FileProgress,
                            Count: length, Path: output, Size: copied));
                    }

                    destination.SetLength(length);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            File.Move(temp, output, overwrite);
            progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded, Path: output));
            progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
            return 0;
        }
        catch
        {
            TryDeleteFile(temp);
            throw;
        }
    }

    /// <summary>
    /// Converts a ZArchive read from a seekable stream to an ISO file. The
    /// caller owns <paramref name="source"/>; it is left open.
    /// </summary>
    public static int ConvertZarToIso(Stream source, string isoPath, bool overwrite = false,
        bool removeUpdate = false, IProgress<ProgressInfo>? progress = null, CancellationToken ct = default,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrEmpty(isoPath);
        ct.ThrowIfCancellationRequested();
        if (!overwrite && File.Exists(isoPath))
            throw new IOException($"Output already exists: {isoPath}");

        string temp = isoPath + ".tmp";
        try
        {
            using (ZarBlockDevice device = new(source, leaveOpen: true, removeUpdate))
            using (FileStream destination = new(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                       1 << 20, FileOptions.SequentialScan))
            {
                CopyZarDeviceToStream(device, destination, isoPath, progress, ct);
            }

            File.Move(temp, isoPath, overwrite);
            progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded, Path: isoPath));
            progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
            return 0;
        }
        catch
        {
            TryDeleteFile(temp);
            throw;
        }
    }

    /// <summary>
    /// Converts a ZArchive read from a seekable stream into a seekable
    /// destination stream. Both streams are rewound; the destination is sized
    /// to the virtual image length. The caller owns both streams.
    /// </summary>
    public static int ConvertZarToIso(Stream source, Stream destination, bool removeUpdate = false,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ct.ThrowIfCancellationRequested();
        if (!destination.CanWrite)
            throw new ArgumentException("Destination stream must be writable.", nameof(destination));
        if (!destination.CanSeek)
            throw new ArgumentException("Destination stream must be seekable.", nameof(destination));

        using ZarBlockDevice device = new(source, leaveOpen: true, removeUpdate);
        CopyZarDeviceToStream(device, destination, progressPath: null, progress, ct);
        progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
        return 0;
    }

    private static void CopyZarDeviceToStream(ZarBlockDevice device, Stream destination, string? progressPath,
        IProgress<ProgressInfo>? progress, CancellationToken ct)
    {
        long length = device.Length;
        destination.Seek(0, SeekOrigin.Begin);
        bool sparse;
        if (destination is FileStream fileDestination)
        {
            sparse = SparseFile.TryEnable(fileDestination);
            SparseFile.Prepare(fileDestination, length);
        }
        else
        {
            sparse = false;
            destination.SetLength(length);
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            long copied = 0;
            while (copied < length)
            {
                ct.ThrowIfCancellationRequested();
                int want = (int)Math.Min(buffer.Length, length - copied);
                int read = device.Read(copied, buffer.AsSpan(0, want));
                if (read <= 0)
                {
                    throw new InvalidDataException(
                        $"Truncated virtual ZArchive image at offset {copied}.");
                }

                SparseFile.WriteOrSeekZeros(destination, buffer.AsSpan(0, read), sparse);
                copied += read;
                progress?.Report(new ProgressInfo(ProgressInfoType.FileProgress,
                    Count: length, Path: progressPath, Size: copied));
            }

            destination.SetLength(length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string DeriveIsoPath(string zarPath)
    {
        string directory = Path.GetDirectoryName(zarPath) ?? string.Empty;
        string file = Path.GetFileName(zarPath);
        string stem = file.EndsWith(".zar", StringComparison.OrdinalIgnoreCase)
            ? file[..^".zar".Length]
            : Path.GetFileNameWithoutExtension(file);
        return Path.Combine(directory, stem + ".iso");
    }

    internal static ZArchiveReader OpenZarOrThrow(string zarPath, FileShare share = FileShare.Read)
    {
        ZArchiveReader? reader = ZArchiveReader.TryOpen(
            zarPath,
            new ZArchiveReaderOptions { FileShare = share },
            out ZArchiveOpenFailure failure);
        if (reader is not null && failure == ZArchiveOpenFailure.None) return reader;

        throw failure switch
        {
            ZArchiveOpenFailure.FileNotFound => new FileNotFoundException(
                $"ZArchive not found: {zarPath}", zarPath),
            ZArchiveOpenFailure.AccessDenied => new UnauthorizedAccessException(
                $"Access denied reading ZArchive: {zarPath}"),
            _ => new InvalidDataException($"Invalid ZArchive '{zarPath}': {failure}."),
        };
    }

    private static ZArchiveReader OpenZarStreamOrThrow(Stream source)
    {
        if (!source.CanRead || !source.CanSeek)
            throw new ArgumentException("ZArchive stream must be readable and seekable.", nameof(source));

        ZArchiveReader? reader = ZArchiveReader.TryOpen(
            source,
            true,
            new ZArchiveReaderOptions(),
            out ZArchiveOpenFailure failure);
        if (reader is not null && failure == ZArchiveOpenFailure.None)
            return reader;

        throw failure switch
        {
            ZArchiveOpenFailure.InvalidStream or ZArchiveOpenFailure.InvalidPath =>
                new ArgumentException("ZArchive stream must be readable, seekable and non-empty.", nameof(source)),
            _ => new InvalidDataException($"Invalid ZArchive stream: {failure}."),
        };
    }



    internal static bool IsSystemUpdateEntry(in ZArchiveReader.DirEntry entry) =>
        entry.IsDirectory && string.Equals(entry.Name, "$SystemUpdate", StringComparison.OrdinalIgnoreCase);

    private static void WalkZar(ZArchiveReader reader, uint node, string parent, List<ZarEntry> entries,
        // Recursion-depth bound (#16 hardening); kept explicit by design.
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
        int depth, bool removeUpdate)
    {
        if (depth > Constants.MaxTocDepth)
        {
            throw new InvalidDataException(
                $"ZArchive directory depth exceeds {Constants.MaxTocDepth} at '{parent}'.");
        }

        uint count = reader.GetDirEntryCount(node);
        for (uint index = 0; index < count; index++)
        {
            if (!reader.TryGetDirEntry(node, index, out uint child, out ZArchiveReader.DirEntry entry))
            {
                throw new InvalidDataException($"Invalid ZArchive directory entry in '{parent}'.");
            }

            if (removeUpdate && IsSystemUpdateEntry(entry))
                continue;

            if (string.IsNullOrEmpty(entry.Name) || entry.Name is "." or ".." ||
                entry.Name.IndexOfAny(['/', '\\', '\0']) >= 0)
            {
                throw new InvalidDataException(
                    $"Unsafe ZArchive entry name '{entry.Name}' under '{parent}'.");
            }

            string path = parent + "/" + entry.Name;
            entries.Add(new ZarEntry(path, entry.IsDirectory, entry.Size));
            if (entry.IsDirectory)
            {
                WalkZar(reader, child, path, entries, depth + 1, removeUpdate);
            }
        }
    }

    private sealed record ZarExtractFile(uint Node, string RelativePath, long Length);

    private sealed class ZarExtractState
    {
        internal int Files;
    }

    private static StringComparer NewNameComparer() =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static void BuildZarExtractPlan(ZArchiveReader reader, uint node, string parent,
        ExtractNamePolicy namePolicy, bool removeUpdate, HashSet<string> usedNames,
        CancellationToken ct, ref int entriesVisited, int? maxEntries, List<string> directories,
        List<ZarExtractFile> files,
        // Recursion-depth bound (#16 hardening); kept explicit by design.
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
        int depth)
    {
        if (depth > Constants.MaxTocDepth)
        {
            throw new InvalidDataException(
                $"ZArchive directory depth exceeds {Constants.MaxTocDepth} at '{parent}'.");
        }

        uint count = reader.GetDirEntryCount(node);
        for (uint index = 0; index < count; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (!reader.TryGetDirEntry(node, index, out uint child, out ZArchiveReader.DirEntry entry))
            {
                throw new InvalidDataException($"Invalid ZArchive directory entry in '{parent}'.");
            }

            if (removeUpdate && IsSystemUpdateEntry(entry))
                continue;

            entriesVisited++;
            if (maxEntries is { } max && entriesVisited > max)
            {
                throw new InvalidDataException(
                    $"ZArchive extraction exceeds the {maxEntries} entry limit.");
            }

            string displayPath = parent.Length == 0 ? entry.Name : parent + "/" + entry.Name;
            bool accepted;
            string resolvedName;
            bool renamed;
            try
            {
                accepted = XisoEntryNames.TryResolveExtractionName(entry.Name, namePolicy, usedNames,
                    out resolvedName, out renamed);
            }
            catch (XisoFormatException ex)
            {
                // ZArchive callers have always seen InvalidDataException for an
                // unsafe entry name; keep that public contract.
                throw new InvalidDataException(ex.Message, ex);
            }

            if (!accepted)
            {
                Logger.Log($"skip: {displayPath} (unsafe entry name)\n");
                continue;
            }

            if (renamed)
            {
                Logger.LogErr($"warning: renamed unsafe ZArchive entry '{displayPath}' to '{resolvedName}'\n");
            }

            string relative = CombineZarPath(parent, resolvedName);
            if (entry.IsDirectory)
            {
                directories.Add(relative);
                HashSet<string> childNames = new(NewNameComparer());
                BuildZarExtractPlan(reader, child, relative, namePolicy, removeUpdate, childNames,
                    ct, ref entriesVisited, maxEntries, directories, files, depth + 1);
                continue;
            }

            if (entry.Size > long.MaxValue)
            {
                throw new InvalidDataException(
                    $"ZArchive entry '{relative}' is too large to extract ({entry.Size} bytes).");
            }

            files.Add(new ZarExtractFile(child, relative, (long)entry.Size));
        }
    }

    private static void ExecuteZarLocalExtract(ZArchiveReader reader, string outputDirectory,
        List<string> directories, List<ZarExtractFile> files, bool skipExisting,
        IProgress<ProgressInfo>? progress, CancellationToken ct, long? maxTotalBytes, int jobs)
    {
        foreach (string relativeDirectory in directories)
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.Combine(outputDirectory, relativeDirectory));
            progress?.Report(new ProgressInfo(
                ProgressInfoType.DirAdded,
                Count: 0,
                Path: "/" + relativeDirectory.Replace(Path.DirectorySeparatorChar, '/'),
                Sector: 0));
        }

        List<(ZarExtractFile File, string Destination)> toCopy = [];
        long plannedBytes = 0;
        foreach (ZarExtractFile file in files)
        {
            ct.ThrowIfCancellationRequested();
            string destination = Path.Combine(outputDirectory, file.RelativePath);
            if (skipExisting && IsCompleteExistingZarFile(destination, file.Length))
                continue;

            if (maxTotalBytes is { } maxBytes &&
                (plannedBytes > maxBytes || file.Length > maxBytes - plannedBytes))
            {
                throw new InvalidDataException(
                    $"ZArchive extraction exceeds the {maxTotalBytes} byte limit at '{file.RelativePath}'.");
            }

            plannedBytes += file.Length;
            string? directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            toCopy.Add((file, destination));
        }

        ZarExtractState state = new();
        if (jobs > 1 && toCopy.Count > 1)
        {
            try
            {
                Parallel.ForEach(toCopy,
                    new ParallelOptions { MaxDegreeOfParallelism = jobs, CancellationToken = ct },
                    item => CopyLocalZarFile(reader, item.File, item.Destination, state, progress, ct));
            }
            catch (AggregateException ex)
            {
                RethrowParallelFailure(ex, ct);
            }
        }
        else
        {
            foreach ((ZarExtractFile file, string destination) in toCopy)
            {
                ct.ThrowIfCancellationRequested();
                CopyLocalZarFile(reader, file, destination, state, progress, ct);
            }
        }
    }

    private static bool IsCompleteExistingZarFile(string path, long expectedLength)
    {
        try
        {
            FileInfo info = new(path);
            return info.Exists && info.Length == expectedLength;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static void CopyLocalZarFile(ZArchiveReader reader, ZarExtractFile file, string destination,
        ZarExtractState state, IProgress<ProgressInfo>? progress, CancellationToken ct)
    {
        try
        {
            using Stream source = reader.OpenRead(file.Node);
            using FileStream target = new(destination, FileMode.Create, FileAccess.Write, FileShare.None,
                1 << 20, FileOptions.SequentialScan);
            // Phase 7: the name tree carries the exact length, so size the
            // destination before the first write and copy exactly that many
            // bytes (a truncated archive fails instead of silently producing a
            // short file).
            bool sparse = SparseFile.TryEnable(target);
            SparseFile.Prepare(target, file.Length);
            CopyZarFile(source, target, destination, file.Length, sparse, progress, ct);
            ReportZarFileCompleted(state, destination, file.Length, progress);
        }
        catch
        {
            // A failed or canceled copy must not leave a partial destination
            // behind (same rule as XisoReader extraction). The using
            // declarations above close the handle before this handler runs,
            // so Windows can delete it.
            TryDeleteFile(destination);
            throw;
        }
    }

    private static void ExecuteZarFilesystemExtract(ZArchiveReader reader, Interfaces.IFilesystem destination,
        List<string> directories, List<ZarExtractFile> files, bool skipExisting,
        IProgress<ProgressInfo>? progress, CancellationToken ct, long? maxTotalBytes)
    {
        foreach (string relativeDirectory in directories)
        {
            ct.ThrowIfCancellationRequested();
            string normalizedDirectory = relativeDirectory.Replace('\\', '/');
            destination.CreateDirectory(normalizedDirectory);
            progress?.Report(new ProgressInfo(
                ProgressInfoType.DirAdded,
                Count: 0,
                Path: "/" + normalizedDirectory,
                Sector: 0));
        }

        List<(ZarExtractFile File, string Relative)> toCopy = [];
        long plannedBytes = 0;
        foreach (ZarExtractFile file in files)
        {
            ct.ThrowIfCancellationRequested();
            string relative = file.RelativePath.Replace('\\', '/');
            if (skipExisting && IsCompleteExistingZarFile(destination, relative, file.Length))
                continue;

            if (maxTotalBytes is { } maxBytes &&
                (plannedBytes > maxBytes || file.Length > maxBytes - plannedBytes))
            {
                throw new InvalidDataException(
                    $"ZArchive extraction exceeds the {maxTotalBytes} byte limit at '{file.RelativePath}'.");
            }

            plannedBytes += file.Length;
            int slash = relative.LastIndexOf('/');
            if (slash > 0)
                destination.CreateDirectory(relative[..slash]);
            toCopy.Add((file, relative));
        }

        ZarExtractState state = new();
        foreach ((ZarExtractFile file, string relative) in toCopy)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using Stream source = reader.OpenRead(file.Node);
                using Stream target = destination.CreateFile(relative, file.Length);
                CopyZarFile(source, target, relative, file.Length, sparse: false, progress, ct);
                ReportZarFileCompleted(state, relative, file.Length, progress);
            }
            catch
            {
                destination.DeleteFile(relative);
                throw;
            }
        }
    }

    private static bool IsCompleteExistingZarFile(Interfaces.IFilesystem destination, string relative,
        long expectedLength)
    {
        try
        {
            return destination.FileExists(relative) && destination.FileLength(relative) == expectedLength;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static void RethrowParallelFailure(AggregateException exception, CancellationToken ct)
    {
        IReadOnlyList<Exception> errors = exception.Flatten().InnerExceptions;
        if (errors.Any(static error => error is OperationCanceledException) && ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        if (errors.Count == 1)
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        throw new IOException(
            $"ZArchive extraction failed with {errors.Count} errors: {errors[0].Message}", exception);
    }

    private static void ReportZarFileCompleted(ZarExtractState state, string destinationPath, long size,
        IProgress<ProgressInfo>? progress)
    {
        int files = Interlocked.Increment(ref state.Files);
        progress?.Report(new ProgressInfo(
            ProgressInfoType.FileAdded,
            Count: files,
            Path: destinationPath,
            Sector: 0,
            Size: size));
    }

    private static void CopyZarFile(Stream source, Stream destination, string destinationPath, long size,
        bool sparse, IProgress<ProgressInfo>? progress, CancellationToken ct)
    {
        XisoFileCopier.CopyExact(
            source,
            size,
            (buffer, count) => SparseFile.WriteOrSeekZeros(destination, buffer.AsSpan(0, count), sparse),
            buffer: null,
            copied => progress?.Report(new ProgressInfo(
                ProgressInfoType.FileProgress,
                Count: size,
                Path: destinationPath,
                Sector: 0,
                Size: copied)),
            ct);
    }

    private static string CombineZarPath(string parent, string name)
    {
        if (string.IsNullOrEmpty(name) ||
            name is "." or ".." ||
            name.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '\0']) >= 0 ||
            Path.IsPathRooted(name) ||
            (OperatingSystem.IsWindows() && name.Contains(':')))
        {
            throw new InvalidDataException($"Unsafe ZArchive entry name: '{name}'.");
        }

        return parent.Length == 0 ? name : parent + Path.DirectorySeparatorChar + name;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // Best effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    private static void ParseXdvdfs(Stream isoFs, long isoOffset, long dirOffset, uint dirSize, bool removeUpdate,
        out PathNode rootNode, out List<string> names)
    {
        List<string> nameList = new();
        // XboxKit dedups names case-sensitively (default Dictionary); mirror it
        // so case-differing duplicates stay separate name-table entries.
        Dictionary<string, int> lookup = new(StringComparer.Ordinal);
        rootNode = new PathNode();
        ParseNode(isoFs, isoOffset, dirOffset, dirSize, 0, rootNode, nameList, lookup,
            removeUpdate: removeUpdate, isRoot: true);
        rootNode.Subnodes.Sort((a, b) => CompareNodeName(nameList[a.NameIndex], nameList[b.NameIndex]));
        names = nameList;
    }

    private static void ParseNode(Stream isoFs, long isoOffset, long dirOffset, uint dirSize, long childOffset,
        PathNode parent, List<string> names, Dictionary<string, int> lookup,
        HashSet<long>? visited = null,
        // Recursion-depth bound (#16 hardening); kept explicit by design.
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
        int depth = 0,
        bool isRoot = false,
        bool removeUpdate = false)
    {
        // Hardening (#16): bound subdirectory nesting - a corrupt subdir cycle
        // throws a named error instead of recursing until the stack overflows.
        // Intra-table AVL depth is bounded by the explicit in-order stack below,
        // so a pathological left-skewed table is packed instead of being cut off
        // at MaxTocDepth (Phase 4 follow-up).
        if (depth > Constants.MaxTocDepth)
        {
            throw new XisoFormatException(
                $"invalid TOC entry: maximum directory depth {Constants.MaxTocDepth} exceeded (possible directory cycle).");
        }

        if (dirSize == 0)
        {
            // A zero-size nested dirent is a real-world xdvdfs quirk (empty
            // directory, no table on disk) and parses as empty. A zero-size
            // root with a non-zero offset is corrupt and must not silently
            // emit an empty archive (Todo #24).
            if (isRoot && dirOffset != 0)
                throw new XisoFormatException("invalid XISO: root directory table size is zero.");
            return;
        }

        long tableStart = isoOffset + dirOffset;
        if (tableStart < 0 || tableStart >= isoFs.Length ||
            dirSize > (ulong)(isoFs.Length - tableStart))
        {
            throw new XisoFormatException(
                $"invalid TOC entry: directory table at offset {tableStart} (size {dirSize}) points outside the image (length {isoFs.Length}).");
        }

        if (childOffset >= dirSize) return;

        visited ??= [];
        List<ParseEntry> pending = [];
        long? next = childOffset;

        while (true)
        {
            if (next is { } offset)
            {
                next = null;
                if (offset < dirSize)
                {
                    if (offset < 0 || offset > (long)dirSize - Constants.FilenameOffset)
                    {
                        throw new XisoFormatException(
                            $"invalid TOC entry: entry header at offset {offset} exceeds directory table size {dirSize}.");
                    }

                    if (!visited.Add(offset))
                    {
                        throw new XisoFormatException(
                            $"invalid TOC entry: directory cycle detected - table offset {offset} was already visited.");
                    }

                    if (visited.Count > Constants.MaxTocEntriesPerTable)
                    {
                        throw new XisoFormatException(
                            "invalid TOC entry: too many entries in one directory table (possible corrupt offset chain).");
                    }

                    long pos = isoOffset + dirOffset + offset;
                    if (pos < 0 || pos > isoFs.Length - Constants.FilenameOffset)
                    {
                        throw new XisoFormatException(
                            $"invalid TOC entry: entry header at offset {offset} (seek {pos}) points outside the image (length {isoFs.Length}).");
                    }

                    isoFs.Seek(pos, SeekOrigin.Begin);
                    ushort left = ReadUShort(isoFs);
                    if (offset == 0 && IsEmptyTable(isoFs, left)) return;
                    ushort right = ReadUShort(isoFs);
                    uint entrySector = ReadUInt(isoFs);
                    uint entrySize = ReadUInt(isoFs);
                    byte attrs = (byte)isoFs.ReadByte();
                    byte nameLen = (byte)isoFs.ReadByte();
                    if (offset + Constants.FilenameOffset + nameLen > dirSize)
                    {
                        throw new XisoFormatException(
                            $"invalid TOC entry: name at offset {offset} exceeds directory table size {dirSize}.");
                    }

                    if (pos > isoFs.Length - Constants.FilenameOffset - nameLen)
                    {
                        throw new XisoFormatException(
                            $"invalid TOC entry: name at offset {offset} (length {nameLen}) points outside the image (length {isoFs.Length}).");
                    }

                    byte[] nameBytes = new byte[nameLen];
                    if (nameLen > 0)
                    {
                        int read = 0;
                        while (read < nameLen)
                        {
                            int n = isoFs.Read(nameBytes, read, nameLen - read);
                            if (n == 0)
                            {
                                // A truncated name used to return silently, dropping the
                                // entry and its right subtree while reporting success
                                // (Todo #58); CreateZar maps this to false.
                                throw new EndOfStreamException();
                            }

                            read += n;
                        }
                    }

                    // Xbox names are WINDOWS_1252 bytes; decode via Latin1 like every other
                    // reader path (ASCII would corrupt bytes >= 0x80 into '?').
                    string name = Latin1Encoding.Instance.GetString(nameBytes);
                    ParseEntry entry = new(right, (long)entrySector * Constants.SectorSize, entrySize,
                        (attrs & 0x10) != 0, name);

                    if (left != 0 && left != 0xFFFF)
                    {
                        // Parse the left subtree first (in-order); this node is
                        // added to its parent when the descent unwinds.
                        pending.Add(entry);
                        if (pending.Count > Constants.MaxTocStackFrames)
                        {
                            throw new XisoFormatException(
                                "invalid TOC entry: intra-table traversal stack exceeded " +
                                $"{Constants.MaxTocStackFrames} frames (possible corrupt offset chain).");
                        }

                        long leftOffset = (long)left * 4;
                        if (leftOffset >= dirSize)
                        {
                            throw new XisoFormatException(
                                $"invalid TOC entry: left child offset {leftOffset} points outside directory table size {dirSize}.");
                        }

                        next = leftOffset;
                        continue;
                    }

                    AddParseNode(isoFs, isoOffset, parent, names, lookup, entry, depth, removeUpdate);

                    if (right != 0 && right != 0xFFFF)
                    {
                        long rightOffset = (long)right * 4;
                        if (rightOffset >= dirSize)
                        {
                            throw new XisoFormatException(
                                $"invalid TOC entry: right child offset {rightOffset} points outside directory table size {dirSize}.");
                        }

                        next = rightOffset;
                        continue;
                    }
                }
            }

            bool resumed = false;
            while (pending.Count > 0)
            {
                ParseEntry entry = pending[^1];
                pending.RemoveAt(pending.Count - 1);
                AddParseNode(isoFs, isoOffset, parent, names, lookup, entry, depth, removeUpdate);
                if (entry.Right != 0 && entry.Right != 0xFFFF)
                {
                    long rightOffset = (long)entry.Right * 4;
                    if (rightOffset >= dirSize)
                    {
                        throw new XisoFormatException(
                            $"invalid TOC entry: right child offset {rightOffset} points outside directory table size {dirSize}.");
                    }

                    next = rightOffset;
                    resumed = true;
                    break;
                }
            }

            if (!resumed) return;
        }
    }

    /// <summary>
    /// Adds one parsed entry to the ZAR tree: registers its name, recurses into
    /// a subdirectory table (bounded by <see cref="Constants.MaxTocDepth"/>),
    /// and appends the node to its parent.
    /// </summary>
    private static void AddParseNode(Stream isoFs, long isoOffset, PathNode parent, List<string> names,
        Dictionary<string, int> lookup, ParseEntry entry, int depth, bool removeUpdate)
    {
        // FIX-01/FMT-08: remove $SystemUpdate directories (and their subtrees)
        // at every nesting depth, matching ListZar/ExtractZar/ZarBlockDevice.
        if (removeUpdate && entry.IsDirectory &&
            string.Equals(entry.Name, "$SystemUpdate", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        int nameIdx = GetOrAddName(names, lookup, entry.Name);
        PathNode node = new() { IsFile = !entry.IsDirectory, NameIndex = nameIdx };
        if (entry.IsDirectory)
        {
            if (entry.EntrySize > 0)
            {
                ValidateParseExtent(isoFs, isoOffset, entry.EntryOffset, entry.EntrySize, "directory table");
            }

            ParseNode(isoFs, isoOffset, entry.EntryOffset, entry.EntrySize, 0, node, names, lookup, null,
                depth + 1, removeUpdate: removeUpdate);
            node.Subnodes.Sort((a, b) => CompareNodeName(names[a.NameIndex], names[b.NameIndex]));
        }
        else
        {
            if (entry.EntrySize > 0)
            {
                ValidateParseExtent(isoFs, isoOffset, entry.EntryOffset, entry.EntrySize, "file extent");
            }

            node.SourceOffset = entry.EntryOffset;
            node.FileSize = entry.EntrySize;
        }

        parent.Subnodes.Add(node);
    }

    private static void ValidateParseExtent(Stream isoFs, long isoOffset, long entryOffset, uint entrySize,
        string what)
    {
        long absStart = isoOffset + entryOffset;
        if (absStart < 0 || absStart >= isoFs.Length || entrySize > (ulong)(isoFs.Length - absStart))
        {
            throw new XisoFormatException(
                $"invalid TOC entry: {what} at offset {absStart} (size {entrySize}) points outside the image (length {isoFs.Length}).");
        }
    }

    /// <summary>One parsed table entry awaiting in-order ZAR tree construction.</summary>
    private readonly record struct ParseEntry(
        ushort Right,
        long EntryOffset,
        uint EntrySize,
        bool IsDirectory,
        string Name);

    /// <summary>
    /// Empty directory tables are filled with 0xFF (or 0x00) — the first entry's
    /// left offset is the giveaway. Mirrors the <c>XisoReader</c> traversal guard:
    /// 0xFFFF at table start is empty; 0x0000 needs the following 12 bytes to be
    /// all zero to distinguish it from a valid entry with no left child.
    /// The stream is positioned just after <paramref name="left"/> on entry and exit.
    /// </summary>
    private static bool IsEmptyTable(Stream isoFs, ushort left)
    {
        if (left == Constants.PadShort) return true;
        if (left != Constants.EmptyDirectorySentinel) return false;
        Span<byte> peek = stackalloc byte[12];
        int total = 0;
        while (total < 12)
        {
            int n = isoFs.Read(peek[total..]);
            if (n == 0) break;
            total += n;
        }

        isoFs.Seek(-total, SeekOrigin.Current);
        return total == 12 && peek.IndexOfAnyExcept((byte)0) < 0;
    }

    /// <summary>
    /// <see cref="IZarPackSource"/> over the parsed XDVDFS walk: entries come
    /// out in the old <c>WriteNode</c> order (directories before children), so
    /// the shared engine emits the identical call sequence and identical bytes.
    /// </summary>
    private sealed class XisoPackSource(
        Stream isoFs,
        long xisoOffset,
        PathNode root,
        List<string> names,
        string displayPath) : IZarPackSource
    {
        private readonly PathNode _root = root;
        private readonly List<string> _names = names;
        private readonly long _xisoOffset = xisoOffset;
        private readonly Stream _isoFs = isoFs;

        /// <summary>Source image path shown in pack progress output.</summary>
        public string DisplayPath { get; } = displayPath;

        /// <summary>
        /// Enumerates the parsed XISO tree in <c>WriteNode</c> order (directories
        /// before children), opening each file as a bounded slice of the shared
        /// image stream.
        /// </summary>
        /// <param name="cancellationToken">Cancels the walk before the next entry is emitted.</param>
        /// <returns>The entries to pack, in emission order.</returns>
        public IReadOnlyList<ZarPackEntry> Collect(CancellationToken cancellationToken = default)
        {
            List<ZarPackEntry> entries = new();
            Walk(_root, string.Empty, entries, cancellationToken);
            return entries;
        }

        private void Walk(PathNode dir, string path, List<ZarPackEntry> entries, CancellationToken ct)
        {
            foreach (PathNode child in dir.Subnodes)
            {
                ct.ThrowIfCancellationRequested();
                string childPath = path.Length == 0 ? _names[child.NameIndex] : path + "/" + _names[child.NameIndex];
                if (!child.IsFile)
                {
                    entries.Add(new ZarPackEntry { RelativePath = childPath, IsDirectory = true });
                    Walk(child, childPath, entries, ct);
                    continue;
                }

                long offset = _xisoOffset + child.SourceOffset;
                long size = (long)child.FileSize;
                entries.Add(new ZarPackEntry
                {
                    RelativePath = childPath,
                    IsDirectory = false,
                    Length = size,
                    OpenRead = () => new XisoSliceStream(_isoFs, offset, size, childPath),
                });
            }
        }
    }

    /// <summary>
    /// Read-only slice of the open image stream. Seeks the shared base
    /// stream on every read (consumed sequentially) and never closes it.
    /// A short base stream surfaces as <see cref="InvalidOperationException"/>
    /// (the old <c>Truncated file data</c> failure); real I/O faults
    /// propagate like before.
    /// </summary>
    private sealed class XisoSliceStream(Stream baseStream, long offset, long length, string path) : Stream
    {
        private long _position;
        private readonly Stream _baseStream = baseStream;
        private readonly long _offset = offset;
        private readonly string _path = path;

        /// <inheritdoc/>
        public override bool CanRead => true;

        /// <inheritdoc/>
        public override bool CanSeek => true;

        /// <inheritdoc/>
        public override bool CanWrite => false;

        /// <inheritdoc/>
        public override long Length { get; } = length;

        /// <inheritdoc/>
        public override long Position
        {
            get => _position;
            set => _position = Math.Clamp(value, 0, Length);
        }

        /// <inheritdoc/>
        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        /// <inheritdoc/>
        public override int Read(Span<byte> buffer)
        {
            long remaining = Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            int toRead = (int)Math.Min(buffer.Length, remaining);
            int n;
            lock (_baseStream)
            {
                _baseStream.Seek(_offset + _position, SeekOrigin.Begin);
                n = _baseStream.Read(buffer[..toRead]);
            }

            if (n == 0)
            {
                throw new InvalidOperationException($"Truncated file data for {_path}");
            }

            _position += n;
            return n;
        }

        /// <inheritdoc/>
        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        /// <inheritdoc/>
        public override void Flush()
        {
        }

        /// <inheritdoc/>
        public override void SetLength(long value) => throw new NotSupportedException();

        /// <inheritdoc/>
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            // The image stream stays open; the owner disposes it.
        }
    }
}
