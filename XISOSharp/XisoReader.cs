using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using XISOSharp.BlockDevice;
using XISOSharp.DataStructures;
using XISOSharp.Interfaces;
using XISOSharp.Logging;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// Provides methods for reading, verifying, and traversing XISO disc images.
/// Supports extracting, listing, and generating AVL trees from the on-disk
/// directory structure.
/// </summary>
public static class XisoReader
{
    /// <summary>
    /// Rents a scratch copy buffer. Rented per operation from
    /// <see cref="ArrayPool{T}.Shared"/> (and returned cleared) instead of a
    /// <c>[ThreadStatic]</c> slot, so pooled-thread reuse and
    /// <c>Task.Run</c>-based callers never pin a 2 MB buffer per thread
    /// (BUG-LIB-010). Chunking stays identical, so progress sequences are unchanged.
    /// </summary>
    private static byte[] RentCopyBuffer() => ArrayPool<byte>.Shared.Rent(Constants.ReadWriteBufferSize);

    private static void ReturnCopyBuffer(byte[] buffer) =>
        ArrayPool<byte>.Shared.Return(buffer, clearArray: true);

    private static readonly byte[] HeaderDataBytes = Encoding.ASCII.GetBytes(Constants.HeaderData);

    /// <summary>
    /// Opens an image for reading. Plain ISO files are opened directly; CISO,
    /// CCI and split part sets are routed through <see cref="XisoImageSource"/>
    /// so every reader verb sees the decompressed, concatenated view.
    /// Detection is extension-led with a magic sniff fallback, so renamed
    /// containers — notably the CLI rewrite flow, which appends <c>.old</c> —
    /// still resolve to the decompressed view.
    /// The caller owns the returned stream.
    /// </summary>
    public static Stream OpenImageStream(string path) =>
        OpenImageStream(path, FileShare.Read, removeUpdate: false);

    /// <summary>
    /// Opens an image for reading with a caller-chosen share mode. Plain ISO
    /// files pass <paramref name="share"/> straight to the <see cref="FileStream"/>,
    /// so a host process that coexists with writers (AV scanners, sync clients)
    /// can request <see cref="FileShare.ReadWrite"/>. Compressed and split
    /// inputs thread the share mode through to the underlying part files.
    /// The caller owns the returned stream.
    /// </summary>
    /// <param name="path">Path to an image (plain <c>.iso</c>, CISO, CCI or a split part).</param>
    /// <param name="share">File sharing mode for the underlying file(s).</param>
    public static Stream OpenImageStream(string path, FileShare share) =>
        OpenImageStream(path, share, removeUpdate: false);

    /// <summary>
    /// Opens an image for reading; for a ZArchive source, optionally excludes
    /// <c>$SystemUpdate</c> directories and their subtrees from the virtual
    /// XISO view. The option is ignored for other formats.
    /// </summary>
    /// <param name="path">Image path.</param>
    /// <param name="removeUpdate">Exclude <c>$SystemUpdate</c> from ZAR virtual reads.</param>
    public static Stream OpenImageStream(string path, bool removeUpdate) =>
        OpenImageStream(path, FileShare.Read, removeUpdate);

    /// <summary>
    /// Opens an image for reading with a caller-chosen share mode and optional
    /// ZAR <c>$SystemUpdate</c> filtering. The caller owns the returned stream.
    /// </summary>
    /// <param name="path">Path to an image.</param>
    /// <param name="share">File sharing mode for the underlying file(s).</param>
    /// <param name="removeUpdate">Exclude <c>$SystemUpdate</c> from ZAR virtual reads; ignored for other formats.</param>
    public static Stream OpenImageStream(string path, FileShare share, bool removeUpdate) =>
        XisoImageSource.OpenRead(path, share, removeUpdate);

    /// <summary>
    /// Strips the rewrite backup suffix (legacy: last 4 chars, i.e. <c>.old</c>)
    /// plus any image container suffix and split-part marker, so a rewrite names
    /// its output after the game, not the container.
    /// </summary>
    private static string StripRewriteSuffix(string filename)
    {
        if (filename.EndsWith(".old", StringComparison.OrdinalIgnoreCase))
        {
            filename = filename[..^".old".Length];
        }
        else if (!XisoImageSource.HasImageSuffix(filename) && filename.Length > 4)
        {
            // Legacy last-4 strip; a shorter name is returned as-is instead of
            // throwing (Todo #49). Known container suffixes skip this so
            // `game.1.cci` keeps its part marker for the split-aware strip below.
            filename = filename[..^4];
        }

        return XisoImageSource.StripImageSuffix(filename);
    }

    /// <summary>
    /// Verifies that the given stream is a valid XISO image by checking the header
    /// magic at all known disc offsets. Returns root directory metadata and the
    /// disc lseek offset used.
    /// </summary>
    /// <param name="fs">Open image stream positioned anywhere (plain file or CISO-backed).</param>
    /// <param name="isoName">Display name of the ISO (used in error messages).</param>
    /// <param name="skipSectors">
    /// Optional number of 2048-byte sectors to skip from the start of the file before
    /// the XISO filesystem begins. When provided, the header magic is verified at
    /// <c>skipSectors * SectorSize + HeaderOffset</c> and offset probing is skipped.
    /// Use for Redump-style images where a video partition precedes the game partition.
    /// </param>
    /// <returns>
    /// Tuple containing the root directory sector index, root directory size in bytes,
    /// and the detected disc lseek offset (which includes the skip offset when provided).
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="skipSectors"/> is negative.
    /// </exception>
    /// <exception cref="XisoFormatException">
    /// Thrown when no valid XISO header is found at any known offset,
    /// or when the trailing magic byte does not match.
    /// </exception>
    /// <exception cref="IOException">
    /// Thrown when the file is too short to contain the expected header data
    /// at all possible offsets.
    /// </exception>
    /// <exception cref="XisoEmptyException">
    /// Thrown when the root directory sector and size are both zero (empty ISO).
    /// </exception>
    public static (uint rootDirSector, uint rootDirSize, long discLseek) VerifyXiso(
        Stream fs, string isoName, int? skipSectors = null)
    {
        Span<byte> buffer = stackalloc byte[Constants.HeaderDataLength];
        long discLseek = 0;

        if (skipSectors.HasValue)
        {
            if (skipSectors.Value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(skipSectors), skipSectors.Value,
                    "Skip sectors must be non-negative.");
            }

            discLseek = (long)skipSectors.Value * Constants.SectorSize;
            fs.Seek(Constants.HeaderOffset + discLseek, SeekOrigin.Begin);
            ReadExact(fs, buffer);

            if (!buffer.SequenceEqual(HeaderDataBytes.AsSpan()))
            {
                Logger.LogErr(
                    $"{isoName} does not appear to be a valid xbox iso image at skip offset {discLseek} (sector {skipSectors.Value})\n");
                throw new XisoFormatException(
                    $"Invalid XISO: {isoName} — no XISO header found at sector {skipSectors.Value} (byte offset {discLseek}).");
            }
        }
        else
        {
            // Rebuilt XISO first: the descriptor sits at the very start of the
            // image (no 32-sector pad). Standard images keep offset 0 zeroed, so
            // this candidate never shadows them, and out-of-range probes below
            // keep their previous (IOException) failure behavior.
            bool found = false;
            if (fs.Length >= Constants.HeaderDataLength)
            {
                fs.Seek(0, SeekOrigin.Begin);
                ReadExact(fs, buffer);
                if (buffer.SequenceEqual(HeaderDataBytes.AsSpan()))
                {
                    discLseek = 0;
                    found = true;
                }
            }

            if (!found)
            {
                long[] probes =
                [
                    0, Constants.GlobalLseekOffset, Constants.Xgd3LseekOffset, Constants.Xgd2HybridLseekOffset,
                    Constants.Xgd1LseekOffset
                ];
                foreach (long probe in probes)
                {
                    fs.Seek(Constants.HeaderOffset + probe, SeekOrigin.Begin);
                    ReadExact(fs, buffer);

                    if (buffer.SequenceEqual(HeaderDataBytes.AsSpan()))
                    {
                        discLseek = probe;
                        found = true;
                        break;
                    }
                }
            }

            if (!found)
            {
                Logger.LogErr($"{isoName} does not appear to be a valid xbox iso image\n");
                throw new XisoFormatException($"Invalid XISO: {isoName}");
            }
        }

        Span<byte> intBuf = stackalloc byte[4];
        ReadExact(fs, intBuf);
        uint rootDirSector = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);

        ReadExact(fs, intBuf);
        uint rootDirSize = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);

        fs.Seek(Constants.FileTimeSize + Constants.UnusedSize, SeekOrigin.Current);
        ReadExact(fs, buffer);
        if (!buffer.SequenceEqual(HeaderDataBytes))
        {
            Logger.LogErr($"{isoName} appears to be corrupt\n");
            throw new XisoFormatException($"Corrupt XISO: {isoName}");
        }

        if (rootDirSector == 0 && rootDirSize == 0)
        {
            Logger.Log($"xbox image {isoName} contains no files.\n");
            throw new XisoEmptyException($"xbox image {isoName} contains no files.");
        }

        long fileLength = fs.Length;
        long totalSectors = fileLength / Constants.SectorSize;

        // rootDirSector is partition-relative, so the partition shift must be
        // added before comparing against the file length: an offset image whose
        // root table starts past EOF must fail here, not pass a whole-file
        // sector count.
        long rootDirStart = ((long)rootDirSector * Constants.SectorSize) + discLseek;
        if (rootDirSector >= totalSectors || rootDirStart >= fileLength)
        {
            Logger.LogErr($"{isoName}: root directory sector {rootDirSector} exceeds total sectors {totalSectors}\n");
            throw new XisoFormatException(
                $"Corrupt XISO: {isoName} — root directory sector {rootDirSector} is beyond end of image ({totalSectors} sectors).");
        }

        if (rootDirSize == 0)
        {
            Logger.LogErr($"{isoName}: root directory size is zero but sector is non-zero\n");
            throw new XisoFormatException(
                $"Corrupt XISO: {isoName} — root directory size is zero with non-zero sector pointer.");
        }

        long availableBytes = fileLength - rootDirStart;
        if (rootDirSize > availableBytes)
        {
            Logger.LogErr($"{isoName}: root directory size {rootDirSize} exceeds available space {availableBytes}\n");
            throw new XisoFormatException(
                $"Corrupt XISO: {isoName} — root directory size {rootDirSize} bytes exceeds available space ({availableBytes} bytes from sector {rootDirSector}).");
        }

        fs.Seek(((long)rootDirSector * Constants.SectorSize) + discLseek, SeekOrigin.Begin);

        return (rootDirSector, rootDirSize, discLseek);
    }

    /// <summary>
    /// Verifies a block-device image (memory, offset-wrapped, or CISO) by probing
    /// header magic at known disc offsets. Mirrors <c>xdvdfs-core/src/blockdev.rs::OffsetWrapper::new</c>.
    /// </summary>
    /// <param name="dev">Block device to probe.</param>
    /// <param name="isoName">Display name for error messages.</param>
    /// <param name="skipSectors">Optional skip override (in 2048-byte sectors).</param>
    /// <returns>Root sector/size and disc lseek (including skip offset when provided).</returns>
    public static (uint rootDirSector, uint rootDirSize, long discLseek) VerifyXiso(
        IBlockDevice dev, string isoName, int? skipSectors = null)
    {
        Span<byte> buffer = stackalloc byte[Constants.HeaderDataLength];
        Span<byte> intBuf = stackalloc byte[4];
        long discLseek;
        long headerBase;

        if (skipSectors.HasValue)
        {
            if (skipSectors.Value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(skipSectors), skipSectors.Value,
                    "Skip sectors must be non-negative.");
            }

            discLseek = (long)skipSectors.Value * Constants.SectorSize;
            headerBase = Constants.HeaderOffset + discLseek;
            if (dev.Read(Constants.HeaderOffset + discLseek, buffer) != buffer.Length)
                throw new IOException("Failed to read header");
            if (!buffer.SequenceEqual(HeaderDataBytes.AsSpan()))
                throw new XisoFormatException($"Invalid XISO: {isoName} — no header at sector {skipSectors.Value}");
        }
        else
        {
            (long DiscLseek, long HeaderBase)? header = FindDeviceHeader(dev);
            if (header is null)
                throw new XisoFormatException($"Invalid XISO: {isoName}");

            discLseek = header.Value.DiscLseek;
            headerBase = header.Value.HeaderBase;
        }

        if (dev.Read(headerBase + Constants.HeaderDataLength, intBuf) != 4)
            throw new IOException("Failed to read root sector");
        uint rootDirSector = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);
        if (dev.Read(headerBase + Constants.HeaderDataLength + 4, intBuf) != 4)
            throw new IOException("Failed to read root size");
        uint rootDirSize = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);

        // skip filetime + unused (8 + 0x7C8)
        Span<byte> tail = stackalloc byte[Constants.HeaderDataLength];
        if (dev.Read(
                headerBase + Constants.HeaderDataLength + 4 + 4 + Constants.FileTimeSize +
                Constants.UnusedSize, tail) != tail.Length)
        {
            throw new IOException("Failed to read trailing magic");
        }

        if (!tail.SequenceEqual(HeaderDataBytes.AsSpan()))
            throw new XisoFormatException($"Corrupt XISO: {isoName}");

        if (rootDirSector == 0 && rootDirSize == 0)
            throw new XisoEmptyException($"xbox image {isoName} contains no files.");

        long totalSectors = dev.Length / Constants.SectorSize;
        long rootDirStart = ((long)rootDirSector * Constants.SectorSize) + discLseek;
        if (rootDirSector >= totalSectors || rootDirStart >= dev.Length)
        {
            throw new XisoFormatException(
                $"Corrupt XISO: {isoName} — root sector {rootDirSector} beyond end ({totalSectors} sectors).");
        }

        // BUG-LIB-037: parity with the Stream overload above — a zero root size
        // with a non-zero sector, or a root table running past end of image,
        // must fail here too instead of probing invalid later.
        if (rootDirSize == 0)
        {
            throw new XisoFormatException(
                $"Corrupt XISO: {isoName} — root directory size is zero with non-zero sector pointer.");
        }

        long availableBytes = dev.Length - rootDirStart;
        if (rootDirSize > availableBytes)
        {
            throw new XisoFormatException(
                $"Corrupt XISO: {isoName} — root directory size {rootDirSize} bytes exceeds available space ({availableBytes} bytes from sector {rootDirSector}).");
        }

        return (rootDirSector, rootDirSize, discLseek);
    }

    /// <summary>
    /// Probes a block device for the XISO header at the known disc offsets
    /// (RAW, GLOBAL/XGD2, XGD3, hybrid, XGD1) and the rebuilt sector-0 layout.
    /// Returns the partition shift and header base, or <c>null</c> when no
    /// header is found.
    /// </summary>
    private static (long DiscLseek, long HeaderBase)? FindDeviceHeader(IBlockDevice dev)
    {
        Span<byte> buffer = stackalloc byte[Constants.HeaderDataLength];
        long[] probes =
        [
            0, Constants.GlobalLseekOffset, Constants.Xgd3LseekOffset, Constants.Xgd2HybridLseekOffset,
            Constants.Xgd1LseekOffset
        ];
        foreach (long probe in probes)
        {
            if (dev.Read(Constants.HeaderOffset + probe, buffer) != buffer.Length)
                continue;
            if (buffer.SequenceEqual(HeaderDataBytes.AsSpan()))
                return (probe, Constants.HeaderOffset + probe);
        }

        // Rebuilt XISO: descriptor at the very start of the device.
        if (dev.Read(0, buffer) == buffer.Length && buffer.SequenceEqual(HeaderDataBytes.AsSpan()))
            return (0, 0);

        return null;
    }

    /// <summary>
    /// Audits a block-device image (memory, CISO, or offset-wrapped) with the same
    /// deep walk as <see cref="AuditXiso(string)"/>: header, optimized tag, full
    /// directory-tree traversal, sector bounds, cycles, and filenames. Never throws
    /// for corrupt content — failures surface as an invalid <see cref="AuditResult"/>.
    /// </summary>
    /// <param name="dev">Block device to audit. Left open.</param>
    /// <param name="isoName">Display name for error messages.</param>
    public static AuditResult AuditXiso(IBlockDevice dev, string isoName = "memory")
    {
        return AuditXiso(dev, isoName, requireOptimizedTag: true);
    }

    /// <summary>
    /// Block-device overload of <see cref="AuditXiso(string, bool)"/>. When
    /// <paramref name="requireOptimizedTag"/> is <c>false</c> the audit checks
    /// filesystem integrity only: a missing optimized tag is reported through
    /// <see cref="AuditResult.IsOptimized"/> instead of failing the audit, so
    /// raw (unconverted) images audit as valid.
    /// </summary>
    /// <param name="dev">Block device to audit. Left open.</param>
    /// <param name="isoName">Display name for error messages.</param>
    /// <param name="requireOptimizedTag">
    /// Whether a missing optimized tag is an audit issue (default <c>true</c>).
    /// </param>
    public static AuditResult AuditXiso(IBlockDevice dev, string isoName, bool requireOptimizedTag) =>
        AuditXiso(dev, isoName, new XisoAuditOptions { RequireOptimizedTag = requireOptimizedTag });

    /// <summary>
    /// Block-device overload of <see cref="AuditXiso(string, XisoAuditOptions)"/>.
    /// </summary>
    public static AuditResult AuditXiso(IBlockDevice dev, string isoName, XisoAuditOptions options)
    {
        ArgumentNullException.ThrowIfNull(dev);
        ArgumentNullException.ThrowIfNull(options);
        using IDisposable logScope = XisoLogScope.Begin(options.Log);
        ValidateAuditOptions(options);
        options.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            (uint rootDirSector, uint rootDirSize, long discLseek) = VerifyXiso(dev, isoName);
            using BlockDeviceStream stream = new(dev, leaveOpen: true);
            return AuditStream(stream, stream.Length, rootDirSector, rootDirSize, discLseek, options);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (XisoEmptyException)
        {
            // Parity with AuditXiso(string): an empty (header-only, no files)
            // image is valid with nothing checked; the tag is still reported.
            // VerifyXiso consumed the disc lseek while throwing, so re-probe
            // the header to report IsOptimized at the right offset.
            using BlockDeviceStream stream = new(dev, leaveOpen: true);
            long discLseek = FindDeviceHeader(dev)?.DiscLseek ?? 0;
            return AuditEmptyVolume(stream, discLseek, options);
        }
        catch (Exception ex)
        {
            Logger.LogDebug($"Audit failed for '{isoName}': {ex.Message}");
            return new AuditResult(false, 0, 0, [ex.Message]);
        }
    }

    /// <summary>
    /// Traverses one directory table of an XISO image, building an AVL index and
    /// optionally extracting files or listing entries. The on-disk AVL tree is
    /// walked in order (left subtree, entry, right subtree) with an explicit
    /// stack instead of recursion, so a left-skewed table of up to
    /// <see cref="Constants.MaxTocEntriesPerTable"/> entries cannot overflow the
    /// process stack. Subdirectory descent remains recursive but is bounded by
    /// <see cref="Constants.MaxTocDepth"/>.
    /// </summary>
    /// <param name="fs">Image stream; the walk seeks absolutely for every entry.</param>
    /// <param name="dirStart">Byte offset of the current directory table.</param>
    /// <param name="path">Path prefix for logging and extraction.</param>
    /// <param name="mode">Operating mode (extract, list, or generate AVL tree).</param>
    /// <param name="avlRoot">Reference to the AVL root being built.</param>
    /// <param name="llCompat">If <c>true</c>, uses backwards-compatible right-offset calculation.</param>
    /// <param name="discLseek">Disc lseek offset for sector address calculation.</param>
    /// <param name="unpackOptions">
    /// Optional resume options for extract mode (skip-existing), and the
    /// <c>ContinueOnError</c> collector: per-file I/O failures are recorded
    /// and skipped instead of aborting (TODO #9, xdvdfs #187).
    /// </param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="progress">Optional channel receiving <c>FileAdded</c> per written file in extract mode.</param>
    /// <param name="tableSize">
    /// Byte size of the directory table being walked (root: volume root size;
    /// subdirectory: the entry's reported size), mirroring
    /// <c>xdvdfs-core/src/layout.rs::DiskRegion::offset</c>: child offsets at or
    /// beyond it are corruption, not data. <c>long.MaxValue</c> disables the check.
    /// </param>
    /// <param name="depth">
    /// Subdirectory nesting depth. Genuine images stay far below
    /// <see cref="Constants.MaxTocDepth"/>; deeper means a malicious subdir cycle
    /// and throws instead of overflowing the stack. Intra-table AVL depth is not
    /// counted here: the explicit stack bounds it by the table entry cap.
    /// </param>
    /// <param name="filesystem">
    /// Optional destination filesystem (TODO #7). When set (extract mode), directories
    /// are created through <see cref="IFilesystem.CreateDirectory"/> at the
    /// destination-root-relative path and no process working-directory changes happen;
    /// path prefixes chain with <c>/</c>.
    /// </param>
    /// <param name="fsPath">
    /// Destination-root-relative path prefix (always <c>/</c>-separated) used for
    /// filesystem calls. <c>null</c> for list/tree/rewrite modes. Disk extraction
    /// passes the display prefix in <paramref name="path"/> and a separate
    /// <c>/</c>-rooted prefix here, so log lines keep their historical
    /// host-separator form while no directory ever becomes the process CWD.
    /// </param>
    /// <param name="pathSeparator">
    /// Separator appended to display path prefixes (<paramref name="path"/>):
    /// the host separator for disk output, <c>/</c> for an
    /// <see cref="IFilesystem"/> destination.
    /// </param>
    /// <param name="preserveAttributes">
    /// Rewrite-mode (GenerateAvl) only. When <c>false</c> (default), the source
    /// dirent attribute byte is dropped so entries re-encode with the DIR/ARC
    /// defaults, matching extract-xiso byte-for-byte; when <c>true</c>, source
    /// RO/HID/SYS/NOR bits are re-encoded into the rewritten image.
    /// </param>
    /// <param name="pendingFiles">
    /// Optional parallel-extraction collector. When set in extract mode, file
    /// entries are recorded here instead of being written during the walk;
    /// directories are still created on this thread, and the caller copies the
    /// collected files after the walk with <see cref="ExtractFilesParallel"/>.
    /// </param>
    /// <exception cref="XisoFormatException">
    /// Thrown naming the offending path and offset when the table is
    /// structurally corrupt. Under <c>UnpackOptions.ContinueOnError</c> in
    /// extract mode the caller skips the bad subtree and records the failure
    /// instead of aborting (TODO #16 over #9).
    /// </exception>
    private static void TraverseXiso(
        Stream fs,
        long dirStart,
        string? path,
        string? fsPath,
        char pathSeparator,
        ExtractMode mode,
        ref AvlNode? avlRoot,
        bool llCompat,
        long discLseek,
        UnpackOptions? unpackOptions = null,
        CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null,
        long tableSize = long.MaxValue,
        int depth = 0,
        IFilesystem? filesystem = null,
        bool preserveAttributes = false,
        List<ExtractJob>? pendingFiles = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > Constants.MaxTocDepth)
        {
            throw new XisoFormatException(
                $"invalid TOC entry at '{path}': maximum directory depth {Constants.MaxTocDepth} exceeded (possible directory cycle).");
        }

        HashSet<long> visited = [];
        HashSet<string> usedNames = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        List<TocEntry> stack = [];
        long readPos = dirStart;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TocEntry? read;
            TocEntry node;

            try
            {
                read = ReadTocEntry(fs, dirStart, ref readPos, visited, tableSize, path, mode,
                    ref avlRoot, preserveAttributes);
            }
            catch (Exception ex) when (IsTocCatchable(ex, mode, unpackOptions))
            {
                if (stack.Count == 0) throw;
                node = PopToc(stack);
                RecordTocFailure(unpackOptions, path, node.Filename, ex);
                goto ProcessNode;
            }

            if (read is null)
            {
                return;
            }

            if (read.LeftOffset != 0 && read.LeftOffset != Constants.PadShort)
            {
                long leftSeek;
                try
                {
                    leftSeek = dirStart + (read.LeftOffset * Constants.DwordSize);
                    if (leftSeek < dirStart || leftSeek >= fs.Length ||
                        (tableSize != long.MaxValue && leftSeek >= dirStart + tableSize))
                    {
                        throw new XisoFormatException(
                            $"invalid TOC entry at '{path}{read.Filename}': left child offset {read.LeftOffset} (seek {leftSeek}) " +
                            $"points outside the directory table (table at {dirStart}, size {tableSize}, image length {fs.Length}).");
                    }
                }
                catch (Exception ex) when (IsTocCatchable(ex, mode, unpackOptions))
                {
                    if (stack.Count == 0) throw;
                    node = PopToc(stack);
                    RecordTocFailure(unpackOptions, path, node.Filename, ex);
                    goto ProcessNode;
                }

                llCompat = false;
                stack.Add(read);
                if (stack.Count > Constants.MaxTocStackFrames)
                {
                    throw new XisoFormatException(
                        $"invalid TOC entry at '{path}': intra-table traversal stack exceeded " +
                        $"{Constants.MaxTocStackFrames} frames (possible corrupt offset chain).");
                }

                readPos = leftSeek;
                continue;
            }

            node = read;

        ProcessNode:
            // `node` is not on the stack: its left subtree (if any) is complete.
            while (true)
            {
                try
                {
                    ProcessTocEntry(fs, node, path, fsPath, pathSeparator, mode, discLseek, unpackOptions,
                        cancellationToken, progress, filesystem, depth, llCompat, pendingFiles, usedNames);
                }
                catch (Exception ex) when (IsTocCatchable(ex, mode, unpackOptions))
                {
                    if (stack.Count == 0) throw;
                    TocEntry parent = PopToc(stack);
                    RecordTocFailure(unpackOptions, path, parent.Filename, ex);
                    node = parent;
                    continue;
                }

                if (node.ROffset != 0 && node.ROffset != Constants.PadShort)
                {
                    ushort rOffset = node.ROffset;
                    if (llCompat)
                    {
                        long sector = (node.EndPosition - dirStart) / Constants.SectorSize;
                        if ((long)rOffset * Constants.DwordSize / Constants.SectorSize > sector)
                        {
                            rOffset = (ushort)((sector * (Constants.SectorSize / Constants.DwordSize)) +
                                               (Constants.SectorSize / Constants.DwordSize));
                        }
                    }

                    long rightSeek = dirStart + ((long)rOffset * Constants.DwordSize);
                    if (rightSeek < dirStart || rightSeek >= fs.Length ||
                        (tableSize != long.MaxValue && rightSeek >= dirStart + tableSize))
                    {
                        Exception error = new XisoFormatException(
                            $"invalid TOC entry at '{path}': right child offset {rOffset} (seek {rightSeek}) " +
                            $"points outside the directory table (table at {dirStart}, size {tableSize}, image length {fs.Length}).");

                        if (!IsTocCatchable(error, mode, unpackOptions)) throw error;
                        if (stack.Count == 0) throw error;
                        TocEntry parent = PopToc(stack);
                        RecordTocFailure(unpackOptions, path, parent.Filename, error);
                        node = parent;
                        continue;
                    }

                    readPos = rightSeek;
                    break;
                }

                if (stack.Count == 0)
                {
                    return;
                }

                node = PopToc(stack);
            }
        }
    }

    /// <summary>Parsed directory entry plus the in-order walk bookkeeping.</summary>
    private sealed class TocEntry
    {
        /// <summary>Absolute stream offset immediately after the filename.</summary>
        internal long EndPosition;

        /// <summary>Left-child offset in DWORDs; 0 means no left child.</summary>
        internal long LeftOffset;

        /// <summary>Right-child offset in DWORDs; 0 means no right sibling.</summary>
        internal ushort ROffset;

        /// <summary>Start sector of the file data or subdirectory table.</summary>
        internal uint StartSector;

        /// <summary>File size, or subdirectory table size for directories.</summary>
        internal uint FileSize;

        /// <summary>Masked attribute byte.</summary>
        internal byte Attributes;

        /// <summary>Entry name (Latin-1 decoded).</summary>
        internal string Filename = "";

        /// <summary>AVL node created for rewrite mode; <c>null</c> otherwise.</summary>
        internal AvlNode? Avl;

        /// <summary>True for the structural "." / ".." records.</summary>
        internal bool Structural;

        /// <summary>
        /// True when the entry is excluded from a rewrite by the
        /// <see cref="Logger.RemoveSystemUpdate"/> filter. The walk still visits
        /// the surrounding AVL links, but the entry is not inserted into the
        /// rewrite tree and its subtree is not descended.
        /// </summary>
        internal bool Filtered;
    }

    /// <summary>
    /// Reads one directory entry at <paramref name="readPos"/>, skipping sector
    /// padding. Returns <c>null</c> at the end of an empty table; updates
    /// <paramref name="readPos"/> past any padding encountered.
    /// </summary>
    private static TocEntry? ReadTocEntry(
        Stream fs,
        long dirStart,
        ref long readPos,
        HashSet<long> visited,
        long tableSize,
        string? path,
        ExtractMode mode,
        ref AvlNode? avlRoot,
        bool preserveAttributes)
    {
        Span<byte> shortBuf = stackalloc byte[2];
        Span<byte> headerRest = stackalloc byte[12];

        while (true)
        {
            long entryPos = readPos;
            if (entryPos < dirStart || entryPos >= fs.Length ||
                (tableSize != long.MaxValue && entryPos >= dirStart + tableSize))
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{path}': entry offset {entryPos} lies outside the directory table " +
                    $"(table at {dirStart}, size {tableSize}, image length {fs.Length}).");
            }

            if (!visited.Add(entryPos))
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{path}': directory cycle detected — entry at offset {entryPos} was already visited.");
            }

            if (visited.Count > Constants.MaxTocEntriesPerTable)
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{path}': too many entries in one directory table " +
                    $"(>{Constants.MaxTocEntriesPerTable}, possible corrupt offset chain).");
            }

            fs.Seek(entryPos, SeekOrigin.Begin);
            ReadExact(fs, shortBuf);
            ushort leftOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);

            bool isPad = false;
            if (leftOffset == Constants.PadShort)
            {
                if (entryPos == dirStart)
                {
                    // 0xFF-filled empty directory table sentinel.
                    isPad = true;
                }
                else
                {
                    // A deeper 0xFFFF is "no left child", not padding: the
                    // entry itself must still be parsed (mirrors the other
                    // table walkers).
                    leftOffset = Constants.EmptyDirectorySentinel;
                    ReadExact(fs, headerRest);
                }
            }
            else if (leftOffset == Constants.EmptyDirectorySentinel)
            {
                // 0x0000 may be a valid left child offset (no left child) for a real
                // entry, or the xdvdfs empty-directory sentinel (14 bytes all zeros).
                ReadExact(fs, headerRest);
                isPad = headerRest[0] == 0 && headerRest[1] == 0 && headerRest[2] == 0 &&
                        headerRest[3] == 0 && headerRest[4] == 0 && headerRest[5] == 0 &&
                        headerRest[6] == 0 && headerRest[7] == 0 && headerRest[8] == 0 &&
                        headerRest[9] == 0 && headerRest[10] == 0 && headerRest[11] == 0;
            }
            else
            {
                ReadExact(fs, headerRest);
            }

            if (isPad)
            {
                if (entryPos == dirStart)
                {
                    if (mode == ExtractMode.GenerateAvl)
                    {
                        AvlTree.AvlInsert(ref avlRoot, AvlNode.EmptySubdirectory);
                    }

                    return null;
                }

                // Sector-pad rounding in full precision (BUG-LIB-028): bounds-check
                // before seeking so a corrupt offset fails here with its own name
                // instead of wrapping (old (ushort) cast) into a mis-walk.
                long relative = entryPos - dirStart;
                long padded = relative + (Constants.SectorSize - (relative % Constants.SectorSize));
                long padSeek = dirStart + padded;
                if (padSeek < dirStart || padSeek >= fs.Length ||
                    (tableSize != long.MaxValue && padSeek >= dirStart + tableSize))
                {
                    throw new XisoFormatException(
                        $"invalid TOC entry at '{path}': padded table offset {padded} points outside the directory table " +
                        $"(table at {dirStart}, size {tableSize}, image length {fs.Length}).");
                }

                readPos = padSeek;
                continue;
            }

            ushort rOffset = BinaryPrimitives.ReadUInt16LittleEndian(headerRest);
            uint startSector = BinaryPrimitives.ReadUInt32LittleEndian(headerRest[2..]);
            uint fileSize = BinaryPrimitives.ReadUInt32LittleEndian(headerRest[6..]);
            byte attributes = Constants.MaskAttributes(headerRest[10]);
            byte filenameLength = headerRest[11];

            byte[] nameBuf = new byte[filenameLength];
            ReadExact(fs, nameBuf);
            string filename = Latin1Encoding.Instance.GetString(nameBuf);

            // Extraction resolves names under UnpackOptions.NamePolicy in
            // ProcessTocEntry, so a sanitize/skip run can handle hostile names.
            // List/Tree/GenerateAvl only read or serialize the tree, so they
            // follow the reference tool and accept every structurally valid
            // name on every host.
            if (mode != ExtractMode.Extract && XisoEntryNames.IsStructurallyInvalidEntryName(filename))
            {
                Logger.LogErr($"filename '{filename}' contains invalid character(s), aborting.\n");
                throw new XisoFormatException($"Filename '{filename}' contains invalid character(s).");
            }

            // Structural "." / ".." records are skipped (parity with
            // ReadDirectoryEntries/ReadRawEntries); their left/right children
            // are still traversed by the caller.
            bool structuralEntry = filename is "." or "..";

            // FIX-01: prune $SystemUpdate entries before they are inserted into
            // the rewrite AVL tree. Filtering only in ProcessTocEntry left the
            // directory node behind in the parent table (serialized as an empty
            // directory) and never filtered regular files.
            bool filtered = mode == ExtractMode.GenerateAvl && Logger.RemoveSystemUpdate &&
                            string.Equals(filename, "$SystemUpdate", StringComparison.OrdinalIgnoreCase);

            AvlNode? avl = null;
            if (!structuralEntry && !filtered && mode == ExtractMode.GenerateAvl)
            {
                // Attribute policy (BUG-LIB-034 revisited): extract-xiso discards the
                // source attribute byte and re-encodes DIR/ARC defaults unconditionally
                // (extract-xiso.c:2252), so byte parity with the oracle requires the
                // same normalization. `preserveAttributes: true` restores the richer
                // behavior and re-encodes RO/HID/SYS/NOR from the source image.
                avl = new AvlNode
                {
                    Filename = filename,
                    FileSize = fileSize,
                    OldStartSector = startSector,
                    Attributes = preserveAttributes ? attributes : (byte)0
                };

                // XISO names are case-insensitive: a tree holding both cases
                // cannot round-trip, so fail loudly instead of dropping one
                // (BUG-LIB-023). The shared empty-directory sentinel inserts
                // above stay best-effort by design (idempotent re-insert).
                if (AvlTree.AvlInsert(ref avlRoot, avl) == AvlResult.AvlError)
                {
                    throw new XisoFormatException(
                        $"invalid TOC entry at '{path}': duplicate filename '{filename}' (names are case-insensitive).");
                }
            }

            return new TocEntry
            {
                EndPosition = fs.Position,
                LeftOffset = leftOffset,
                ROffset = rOffset,
                StartSector = startSector,
                FileSize = fileSize,
                Attributes = attributes,
                Filename = filename,
                Avl = avl,
                Structural = structuralEntry,
                Filtered = filtered,
            };
        }
    }

    /// <summary>
    /// Emits or extracts one parsed directory entry. Directories descend into
    /// their own table (bounded by <see cref="Constants.MaxTocDepth"/>); files
    /// are written in extract mode or logged otherwise.
    /// </summary>
    private static void ProcessTocEntry(
        Stream fs,
        TocEntry entry,
        string? path,
        string? fsPath,
        char pathSeparator,
        ExtractMode mode,
        long discLseek,
        UnpackOptions? unpackOptions,
        CancellationToken cancellationToken,
        IProgress<ProgressInfo>? progress,
        IFilesystem? filesystem,
        int depth,
        bool llCompat,
        List<ExtractJob>? pendingFiles = null,
        HashSet<string>? usedNames = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (entry.Structural || entry.Filtered)
        {
            return;
        }

        string filename = entry.Filename;
        if (mode == ExtractMode.Extract)
        {
            XisoNameCharset nameCharset = unpackOptions?.NameCharset ?? XisoNameCharset.Latin1;
            if (nameCharset != XisoNameCharset.Latin1)
            {
                filename = XisoNameRules.DecodeInternalName(filename, nameCharset);
            }

            HashSet<string> names = usedNames ?? new(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (!XisoEntryNames.TryResolveExtractionName(filename,
                    unpackOptions?.NamePolicy ?? ExtractNamePolicy.Reject,
                    names, out string resolvedName, out bool renamed))
            {
                Logger.Log($"skip: {path}{filename} (unsafe entry name)\n");
                Logger.Flush();
                return;
            }

            if (renamed)
            {
                Logger.LogErr($"warning: renamed unsafe entry '{filename}' to '{resolvedName}'\n");
            }

            filename = resolvedName;
        }

        if ((entry.Attributes & Constants.AttributeDir) != 0)
        {
            string sep = pathSeparator.ToString();
            string? subPath = path is null ? null : path + filename + sep;
            string? subFsPath = fsPath is null ? null : fsPath + filename + "/";

            if (!Logger.RemoveSystemUpdate || !filename.Contains("$SystemUpdate", StringComparison.Ordinal))
            {
                // Under continue-on-error an uncreatable directory records a
                // named failure and skips its whole subtree (xdvdfs #187);
                // otherwise the error aborts the run as before.
                bool dirOk = true;
                if (mode == ExtractMode.Extract)
                {
                    try
                    {
                        // Extraction always has a destination filesystem: a custom
                        // store, or a LocalFilesystem rooted at the output directory
                        // (the legacy path no longer changes the process CWD).
                        filesystem!.CreateDirectory(string.Concat(fsPath, filename));
                    }
                    catch (Exception ex) when (unpackOptions?.ContinueOnError == true &&
                                               ex is not OperationCanceledException)
                    {
                        ExtractFileException failure = ex as ExtractFileException
                                                       ?? ExtractFileException.ForDirectory(
                                                           string.Concat(path, filename),
                                                           string.Concat(fsPath, filename),
                                                           ex);
                        unpackOptions.RecordFailure(failure);
                        Logger.LogErr($"Error: {failure.Message}\n");
                        dirOk = false;
                    }
                }

                if (dirOk)
                {
                    if (mode != ExtractMode.GenerateAvl)
                    {
                        Logger.Log(
                            $"{mode switch { ExtractMode.Extract => "creating ", _ => "" }}{path}{filename}{sep} (0 bytes){mode switch { ExtractMode.Extract => " [OK]", _ => "" }}\n");
                        Logger.Flush();
                    }

                    if (entry.FileSize > 0)
                    {
                        // Hardening (#16): validate the subdirectory pointer before
                        // descending: a corrupt start sector/size previously
                        // sent the walk into garbage (or past EOF) and hung
                        // or overflowed the stack on cycles (Burnout PAL).
                        long subStart = ((long)entry.StartSector * Constants.SectorSize) + discLseek;
                        if (subStart < 0 || subStart >= fs.Length)
                        {
                            throw new XisoFormatException(
                                $"invalid TOC entry at '{subPath}': directory start sector {entry.StartSector} " +
                                $"(seek {subStart}) points outside the image (length {fs.Length}).");
                        }

                        if (entry.FileSize > (ulong)(fs.Length - subStart))
                        {
                            throw new XisoFormatException(
                                $"invalid TOC entry at '{subPath}': directory size {entry.FileSize} " +
                                $"(ends at {subStart + entry.FileSize}) exceeds image length {fs.Length}).");
                        }

                        fs.Seek(subStart, SeekOrigin.Begin);

                        // A corrupt subdirectory skips just that subtree
                        // under continue-on-error while siblings continue
                        // (sibling seeks are absolute, so recovery is
                        // position-safe); otherwise the named error aborts.
                        try
                        {
                            if (mode == ExtractMode.GenerateAvl)
                            {
                                TraverseXiso(
                                    fs, subStart, subPath, subFsPath, pathSeparator, mode,
                                    ref entry.Avl!.Subdirectory,
                                    llCompat, discLseek, unpackOptions, cancellationToken, progress,
                                    tableSize: entry.FileSize, depth: depth + 1, filesystem: filesystem,
                                    pendingFiles: pendingFiles);
                            }
                            else
                            {
                                AvlNode? unusedAvl = null;
                                TraverseXiso(
                                    fs, subStart, subPath, subFsPath, pathSeparator, mode,
                                    ref unusedAvl,
                                    llCompat, discLseek, unpackOptions, cancellationToken, progress,
                                    tableSize: entry.FileSize, depth: depth + 1, filesystem: filesystem,
                                    pendingFiles: pendingFiles);
                            }
                        }
                        catch (Exception ex) when (unpackOptions?.ContinueOnError == true &&
                                                   mode == ExtractMode.Extract &&
                                                   ex is not OperationCanceledException)
                        {
                            ExtractFileException failure = ex as ExtractFileException
                                                           ?? ExtractFileException.ForToc(subPath!, filename,
                                                               entry.StartSector,
                                                               entry.FileSize, ex);
                            unpackOptions.RecordFailure(failure);
                            Logger.LogErr($"Error: {failure.Message}\n");
                        }
                    }
                    else if (mode == ExtractMode.GenerateAvl && entry.Avl != null)
                    {
                        // Parity with extract-xiso build-202609111233: a zero-size
                        // directory is an empty directory, not a file. Without this,
                        // Subdirectory stays null and the rewrite writer emits the
                        // entry as a file (ARC + file data) instead of a directory.
                        entry.Avl.Subdirectory = AvlNode.EmptySubdirectory;
                    }
                }
            }
        }
        else if (mode != ExtractMode.GenerateAvl)
        {
            if (!Logger.RemoveSystemUpdate || !(path?.Contains("$SystemUpdate", StringComparison.Ordinal) ?? false))
            {
                if (mode == ExtractMode.Extract && pendingFiles != null)
                {
                    // Parallel unpack: the tree walk only creates directories and
                    // records file work; ExtractFilesParallel copies the data
                    // after the walk, when every destination directory exists.
                    string internalPath = string.Concat(path, filename);
                    pendingFiles.Add(new ExtractJob(
                        Filename: filename,
                        InternalPath: internalPath,
                        ProgressPath: internalPath.Replace('\\', '/'),
                        Destination: string.Concat(fsPath, filename),
                        StartSector: entry.StartSector,
                        FileSize: entry.FileSize));
                }
                else
                {
                    // A failed file still advances the sibling chain: every entry
                    // seeks explicitly (ExtractFile seeks to its sector, siblings
                    // seek from the saved position), so recording and carrying on
                    // is position-safe. Failed files are excluded from the totals.
                    bool fileOk = true;
                    if (mode == ExtractMode.Extract)
                    {
                        bool written;
                        try
                        {
                            written = ExtractFile(fs, filename, entry.StartSector, entry.FileSize, path, fsPath,
                                discLseek, unpackOptions, cancellationToken, progress, filesystem);
                        }
                        catch (Exception ex) when (unpackOptions?.ContinueOnError == true &&
                                                   ex is not OperationCanceledException)
                        {
                            ExtractFileException failure = ex as ExtractFileException
                                                           ?? ExtractFileException.ForWrite(
                                                               string.Concat(path, filename), filename,
                                                               entry.StartSector, entry.FileSize, -1, ex);
                            unpackOptions.RecordFailure(failure);
                            Logger.LogErr($"Error: {failure.Message}\n");
                            written = false;
                            fileOk = false;
                        }

                        if (written)
                        {
                            progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
                                Path: string.Concat(path, filename).Replace('\\', '/'),
                                Sector: entry.StartSector, Size: entry.FileSize));
                        }
                    }
                    else
                    {
                        Logger.Log($"{path!}{filename} ({entry.FileSize} bytes)\n");
                        Logger.Flush();
                    }

                    if (fileOk)
                    {
                        Logger.RecordIsoFileWritten(entry.FileSize);
                    }
                }
            }
        }
    }

    /// <summary>Pops the top frame of the explicit intra-table traversal stack.</summary>
    private static TocEntry PopToc(List<TocEntry> stack)
    {
        TocEntry entry = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return entry;
    }

    /// <summary>
    /// True when a structural walk failure should skip the current subtree and be
    /// recorded instead of aborting (extract mode with continue-on-error).
    /// </summary>
    private static bool IsTocCatchable(Exception ex, ExtractMode mode, UnpackOptions? unpackOptions) =>
        unpackOptions?.ContinueOnError == true &&
        mode == ExtractMode.Extract &&
        ex is not OperationCanceledException;

    /// <summary>Records a skipped corrupt subtree against the nearest entry.</summary>
    private static void RecordTocFailure(UnpackOptions? unpackOptions, string? path, string filename, Exception ex)
    {
        ExtractFileException failure = ex as ExtractFileException
                                       ?? ExtractFileException.ForToc(string.Concat(path, filename), filename, 0, 0, ex);
        unpackOptions!.RecordFailure(failure);
        Logger.LogErr($"Error: {failure.Message}\n");
    }

    /// <summary>
    /// Extracts a single file from the XISO stream to the destination filesystem,
    /// reporting progress via the logger.
    /// </summary>
    /// <param name="fs">File stream positioned at the file's starting sector.</param>
    /// <param name="filename">Name of the file to create.</param>
    /// <param name="startSector">Sector index where the file data begins.</param>
    /// <param name="fileSize">Reported size of the file in bytes.</param>
    /// <param name="path">Display path prefix for log lines.</param>
    /// <param name="fsPath">Destination-root-relative path prefix (<c>/</c>-separated) for filesystem calls.</param>
    /// <param name="discLseek">Disc lseek offset for sector address calculation.</param>
    /// <param name="unpackOptions">
    /// Optional resume options; when <see cref="UnpackOptions.SkipExisting"/> is set and
    /// the file already exists with the same size, it is left untouched and logged as
    /// <c>skip: &lt;path&gt;</c> (TODO #13, xdvdfs #190).
    /// </param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="progress">
    /// Optional structured progress channel; receives a per-chunk
    /// <see cref="ProgressInfoType.FileProgress"/> event while the file copies.
    /// </param>
    /// <param name="filesystem">
    /// Destination filesystem (TODO #7): the file is created through
    /// <see cref="IFilesystem.CreateFile(string)"/> at <paramref name="fsPath"/> +
    /// <paramref name="filename"/> and the skip/post-write checks probe the same
    /// filesystem. Extraction always supplies one (custom store or rooted
    /// <see cref="LocalFilesystem"/>), so the process CWD never changes.
    /// </param>
    /// <returns><c>true</c> when the file was written, <c>false</c> when it was skipped or excluded.</returns>
    /// <exception cref="ExtractFileException">
    /// Thrown naming the entry, its sector, and expected vs actual bytes when the
    /// destination cannot be created, the image data ends early (TODO #9, xdvdfs #187),
    /// or a write fails — replacing the old truncate-and-warn path, which also
    /// spun forever on a 0-byte read at end of image.
    /// </exception>
    private static bool ExtractFile(
        Stream fs,
        string filename,
        uint startSector,
        uint fileSize,
        string? path,
        string? fsPath,
        long discLseek,
        UnpackOptions? unpackOptions = null,
        CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null,
        IFilesystem? filesystem = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Logger.RemoveSystemUpdate && path?.Contains("$SystemUpdate", StringComparison.Ordinal) == true)
        {
            fs.Seek(((long)startSector * Constants.SectorSize) + discLseek, SeekOrigin.Begin);
            return false;
        }

        string internalPath = string.Concat(path, filename);

        // Destination in the destination filesystem's own path form
        // ("/sub/file.bin"): the display prefix above keeps the historical
        // host-separator log text, while this prefix is always '/'-rooted.
        string dest = string.Concat(fsPath, filename);

        return ExtractFileCore(
            new ImageReader(fs),
            ((long)startSector * Constants.SectorSize) + discLseek,
            filename,
            internalPath,
            internalPath.Replace('\\', '/'),
            dest,
            startSector,
            fileSize,
            unpackOptions,
            cancellationToken,
            progress,
            filesystem,
            logProgress: true,
            sync: null);
    }

    /// <summary>One queued file for the parallel unpack pass.</summary>
    /// <param name="Filename">Bare entry name (for error messages).</param>
    /// <param name="InternalPath">Image path with the host separator (for log lines).</param>
    /// <param name="ProgressPath">Image path with <c>/</c> separators (for progress events).</param>
    /// <param name="Destination">
    /// Destination-root-relative path (<c>/</c>-separated) for the destination
    /// <see cref="IFilesystem"/>.
    /// </param>
    /// <param name="StartSector">Partition-relative start sector.</param>
    /// <param name="FileSize">Declared byte size.</param>
    private sealed record ExtractJob(
        string Filename,
        string InternalPath,
        string ProgressPath,
        string Destination,
        uint StartSector,
        uint FileSize);

    /// <summary>
    /// Positional, thread-safe image reader for parallel extraction. A plain
    /// <see cref="FileStream"/> is read through <see cref="RandomAccess"/> so
    /// workers never share a seek position; every other stream (CISO/CCI/GOD
    /// block-device views, split streams, in-memory images) is serialized
    /// behind a lock.
    /// </summary>
    private sealed class ImageReader
    {
        private readonly Stream _stream;
        private readonly SafeFileHandle? _handle;
#pragma warning disable MA0158 // object lock is intentional for this small critical section
        private readonly object _gate = new();
#pragma warning restore MA0158

        internal ImageReader(Stream stream)
        {
            _stream = stream;
            if (stream is FileStream { CanSeek: true } fileStream)
            {
                try
                {
                    _handle = fileStream.SafeFileHandle;
                }
                catch (ObjectDisposedException)
                {
                    // Fall back to the locked path; the read reports the natural error.
                }
            }
        }

        internal long Length
        {
            get
            {
                lock (_gate)
                {
                    return _stream.Length;
                }
            }
        }

        /// <summary>Reads up to <paramref name="buffer"/>.Length bytes at an absolute offset.</summary>
        internal int Read(long offset, Span<byte> buffer)
        {
            if (_handle is not null)
            {
                int total = 0;
                while (total < buffer.Length)
                {
                    int read = RandomAccess.Read(_handle, buffer[total..], offset + total);
                    if (read <= 0) break;
                    total += read;
                }

                return total;
            }

            lock (_gate)
            {
                _stream.Seek(offset, SeekOrigin.Begin);
                int total = 0;
                while (total < buffer.Length)
                {
                    int read = _stream.Read(buffer[total..]);
                    if (read <= 0) break;
                    total += read;
                }

                return total;
            }
        }
    }

    /// <summary>
    /// Read-only stream over a fixed byte range of an <see cref="ImageReader"/>,
    /// so <see cref="XisoFileCopier.CopyExact"/> can copy one file without
    /// touching the shared image stream position.
    /// </summary>
    private sealed class PositionalReadStream(ImageReader reader, long start, long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            long remaining = length - _position;
            if (remaining <= 0 || buffer.Length == 0) return 0;

            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = reader.Read(start + _position, buffer[..toRead]);
            _position += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Copies the queued files with up to <paramref name="maxParallel"/> workers
    /// and reports progress in traversal order. Directory creation already
    /// happened during the sequential walk, so every destination parent exists.
    /// </summary>
    private static void ExtractFilesParallel(
        Stream fs,
        List<ExtractJob> jobs,
        long discLseek,
        UnpackOptions? unpackOptions,
        CancellationToken cancellationToken,
        IProgress<ProgressInfo>? progress,
        IFilesystem? filesystem,
        int maxParallel)
    {
        int count = jobs.Count;
        byte[] states = new byte[count]; // 0 pending, 1 written, 2 skipped, 3 failed
        ExtractFileException?[] failures = new ExtractFileException?[count];
#pragma warning disable MA0158 // object lock is intentional for this small critical section
        object stateGate = new();
        object ioGate = new();
#pragma warning restore MA0158
        int nextToReport = 0;
        ExtractFileException? firstFailure = null;
        ImageReader reader = new(fs);

        Parallel.For(0, count,
            new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = cancellationToken },
            index =>
            {
                ExtractJob job = jobs[index];
                byte state;
                ExtractFileException? failure = null;
                try
                {
                    bool written = ExtractFileCore(
                        reader,
                        ((long)job.StartSector * Constants.SectorSize) + discLseek,
                        job.Filename,
                        job.InternalPath,
                        job.ProgressPath,
                        job.Destination,
                        job.StartSector,
                        job.FileSize,
                        unpackOptions,
                        cancellationToken,
                        progress,
                        filesystem,
                        logProgress: false,
                        sync: ioGate);
                    state = written ? (byte)1 : (byte)2;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failure = ex as ExtractFileException
                              ?? ExtractFileException.ForWrite(job.InternalPath, job.Filename,
                                  job.StartSector, job.FileSize, -1, ex);
                    state = 3;
                }

                lock (stateGate)
                {
                    states[index] = state;
                    failures[index] = failure;

                    // Emit completion in entry order so FileAdded events and log
                    // lines match a sequential run even when a later file wins
                    // the race.
                    while (nextToReport < count && states[nextToReport] != 0)
                    {
                        int doneIndex = nextToReport++;
                        ExtractJob done = jobs[doneIndex];
                        switch (states[doneIndex])
                        {
                            case 1:
                                Logger.Log($"extracting {done.InternalPath} ({done.FileSize} bytes) [100%]\n");
                                Logger.Flush();
                                Logger.RecordIsoFileWritten(done.FileSize);
                                progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
                                    Path: done.ProgressPath, Sector: done.StartSector, Size: done.FileSize));
                                break;
                            case 2:
                                Logger.Log($"skip: {done.InternalPath} ({done.FileSize} bytes)\n");
                                Logger.Flush();
                                break;
                            case 3:
                                firstFailure ??= failures[doneIndex];
                                if (unpackOptions?.ContinueOnError == true)
                                {
                                    unpackOptions.RecordFailure(failures[doneIndex]!);
                                    Logger.LogErr($"Error: {failures[doneIndex]!.Message}\n");
                                }

                                break;
                        }
                    }
                }
            });

        // Fail-fast parity: a sequential unpack stops at the first bad file.
        // Parallel workers already finished their in-flight copies, but the
        // caller still sees the original named exception.
        if (firstFailure is not null && unpackOptions?.ContinueOnError != true)
        {
            ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    /// <summary>
    /// Shared extraction core for the sequential and parallel paths: skip check,
    /// bounds pre-check, destination creation, exact copy, post-write size check
    /// and partial-file cleanup. When <paramref name="logProgress"/> is false the
    /// caller owns the completion log line (the parallel pass emits it in order).
    /// </summary>
    private static bool ExtractFileCore(
        ImageReader reader,
        long dataOffset,
        string filename,
        string internalPath,
        string progressPath,
        string dest,
        uint startSector,
        uint fileSize,
        UnpackOptions? unpackOptions,
        CancellationToken cancellationToken,
        IProgress<ProgressInfo>? progress,
        IFilesystem? filesystem,
        bool logProgress,
        object? sync)
    {
        cancellationToken.ThrowIfCancellationRequested();

        bool skip;
        if (sync is null)
        {
            skip = unpackOptions?.ShouldSkip(dest, fileSize, filesystem ?? LocalFilesystem.Instance) == true;
        }
        else
        {
            lock (sync)
            {
                skip = unpackOptions?.ShouldSkip(dest, fileSize, filesystem ?? LocalFilesystem.Instance) == true;
            }
        }

        if (skip)
        {
            if (logProgress)
            {
                Logger.Log($"skip: {internalPath} ({fileSize} bytes)\n");
                Logger.Flush();
            }

            return false;
        }

        // Integrity pre-check: the entry's data range must lie inside the image.
        // Catches torn images and entries pointing past the end before an empty
        // destination file is created for them. A length that cannot be resolved
        // (write-only view) skips the pre-check; the copy loop still validates.
        if (fileSize > 0)
        {
            try
            {
                long imageLength = reader.Length;
                long dataEnd = dataOffset + fileSize;
                if (dataEnd > imageLength)
                {
                    long available = Math.Max(0, imageLength - dataOffset);
                    throw ExtractFileException.ForTruncated(internalPath, filename, startSector, fileSize,
                        available, new TruncatedCopyException(fileSize, available));
                }
            }
            catch (ExtractFileException)
            {
                throw;
            }
            catch (Exception ex) when (ex is NotSupportedException or IOException or ObjectDisposedException)
            {
                // Length unresolvable: fall through to the copy-loop check below.
            }
        }

        Stream outFile;
        try
        {
            if (filesystem != null)
            {
                outFile = sync is null
                    ? filesystem.CreateFile(dest, fileSize)
                    : Locked(sync, () => filesystem.CreateFile(dest, fileSize));
            }
            else
            {
                FileStream direct = new(
                    dest,
                    new FileStreamOptions
                    {
                        Mode = FileMode.Create,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        BufferSize = 65536,
                        Options = FileOptions.SequentialScan
                    });

                // The entry's size is known up front: size the destination before
                // copying (PlanToEnhance Phase 7). A zero-length entry stays empty.
                try
                {
                    if (fileSize > 0)
                    {
                        SparseFile.Prepare(direct, fileSize);
                    }
                }
                catch
                {
                    direct.Dispose();
                    throw;
                }

                outFile = direct;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ExtractFileException.ForCreate(internalPath, dest, startSector, fileSize, ex);
        }

        uint totalSize = 0;
        bool succeeded = false;
        try
        {
            try
            {
                if (fileSize == 0)
                {
                    if (logProgress)
                    {
                        Logger.Log(
                            $"extracting {internalPath} (0 bytes) [100%]{(Logger.Out == Console.Out && Console.IsOutputRedirected ? "\n" : "\r")}");
                        Logger.Flush();
                    }
                }
                else
                {
                    // Scenario-tuned copy (#8): small files finish in one chunk,
                    // large files stream per chunk with byte-level progress. The
                    // rented pooled buffer keeps chunking (and therefore
                    // the percent log sequence) identical to the old inline loop.
                    byte[] copyBuffer = RentCopyBuffer();
                    try
                    {
                        XisoFileCopier.CopyExact(
                            new PositionalReadStream(reader, dataOffset, fileSize),
                            fileSize,
                            // ReSharper disable once AccessToDisposedClosure — sink runs synchronously inside CopyExact.
                            (buffer, chunkCount) =>
                            {
                                // Write-then-count matches the old inline loop, so
                                // ForWrite/ForTruncated carry identical byte counts.
                                outFile.Write(buffer, 0, chunkCount);
                                totalSize += (uint)chunkCount;
                            },
                            copyBuffer,
                            copied =>
                            {
                                if (logProgress)
                                {
                                    uint percent = (uint)(copied * 100.0 / fileSize);
                                    Logger.Log(
                                        $"extracting {internalPath} ({fileSize} bytes) [{percent}%]{(Logger.Out == Console.Out && Console.IsOutputRedirected ? "\n" : "\r")}");
                                    Logger.Flush();
                                }

                                ProgressInfo info = new(ProgressInfoType.FileProgress,
                                    Count: fileSize, Path: progressPath, Sector: startSector, Size: copied);
                                if (sync is null)
                                {
                                    progress?.Report(info);
                                }
                                else
                                {
                                    lock (sync)
                                    {
                                        progress?.Report(info);
                                    }
                                }
                            },
                            cancellationToken);
                    }
                    catch (TruncatedCopyException ex)
                    {
                        throw ExtractFileException.ForTruncated(internalPath, filename, startSector, fileSize,
                            totalSize, ex);
                    }
                    finally
                    {
                        ReturnCopyBuffer(copyBuffer);
                    }
                }
            }
            finally
            {
                // Custom stores may publish bytes on dispose (MemoryFilesystem);
                // serializing it keeps non-thread-safe stores correct.
                if (sync is null)
                {
                    outFile.Dispose();
                }
                else
                {
                    lock (sync)
                    {
                        outFile.Dispose();
                    }
                }
            }

            // Post-write integrity: the bytes written must equal the reported size.
            // Catches torn writes and anything that truncated the file behind us.
            long writtenLength;
            if (filesystem != null)
            {
                writtenLength = sync is null ? filesystem.FileLength(dest) : Locked(sync, () => filesystem.FileLength(dest));
            }
            else
            {
                writtenLength = new FileInfo(dest).Length;
            }

            if (writtenLength != fileSize)
            {
                throw ExtractFileException.ForTruncated(internalPath, dest, startSector, fileSize, totalSize,
                    new TruncatedCopyException(fileSize, writtenLength));
            }

            succeeded = true;
        }
        catch (ExtractFileException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ExtractFileException.ForWrite(internalPath, filename, startSector, fileSize, totalSize, ex);
        }
        finally
        {
            // A failed or canceled copy must not leave a partial destination behind:
            // callers cannot distinguish it from a complete file. Custom stores get
            // the same chance through IFilesystem.DeleteFile.
            if (!succeeded) TryDeletePartialFile(filesystem, dest, sync);
        }

        if (logProgress) Logger.Log("\n");
        return true;
    }

    /// <summary>Runs a filesystem call under the parallel pass's shared I/O lock.</summary>
    private static T Locked<T>(object sync, Func<T> action)
    {
        lock (sync)
        {
            return action();
        }
    }


    /// <summary>
    /// Removes a partially written destination after a failed extraction. Best-effort:
    /// the cleanup failure is swallowed so it never masks the extraction error.
    /// </summary>
    /// <param name="filesystem">Destination filesystem, or <c>null</c> for the local disk.</param>
    /// <param name="path">Destination path (host path when no filesystem is supplied).</param>
    /// <param name="sync">Optional parallel-pass lock serializing filesystem calls.</param>
    private static void TryDeletePartialFile(IFilesystem? filesystem, string path, object? sync = null)
    {
        try
        {
            if (filesystem != null)
            {
                if (sync is null)
                {
                    filesystem.DeleteFile(path);
                }
                else
                {
                    lock (sync)
                    {
                        filesystem.DeleteFile(path);
                    }
                }
            }
            else
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ArgumentException)
        {
            // Leaving the file for the caller's own cleanup is preferable to hiding
            // the extraction failure with a cleanup exception.
        }
    }

    /// <summary>
    /// Rewrites (optimizes) an XISO image. The source ISO is renamed to <c>.old</c>
    /// and a new optimized ISO is created in its place.
    /// Always uses <c>llCompat=true</c> to handle linked-list-style directory entries.
    /// A single-file XBLA/XBLIG STFS package is converted to a new optimized ISO
    /// instead (extract + repack); the package itself is not renamed or modified.
    /// </summary>
    /// <param name="xisoPath">Path to the XISO file to rewrite, or a <c>.cso</c> image (auto-detected).</param>
    /// <param name="outputPath">Output directory for the rewritten ISO, or <c>null</c> for the current directory.</param>
    /// <param name="outIsoPath">Receives the path to the output ISO file.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="outputName">
    /// Custom output filename, used verbatim (relative names resolve against
    /// <paramref name="outputPath"/>; rooted paths are kept as-is). When <c>null</c>,
    /// the original filename with <c>.iso</c> extension is used.
    /// </param>
    /// <param name="skipSectors">
    /// Optional number of 2048-byte sectors to skip in the source file before the XISO
    /// filesystem begins (for Redump-style images with a video partition).
    /// </param>
    /// <param name="prependSectors">
    /// Optional number of 2048-byte sectors to prepend to the output image, leaving room
    /// for a video partition. Sector numbers inside the image remain partition-relative.
    /// </param>
    /// <param name="progress">
    /// Optional structured progress channel; receives <see cref="ProgressInfo"/> events
    /// during the rewrite write phase.
    /// </param>
    /// <param name="preserveAttributes">
    /// When <c>true</c>, dirent attribute bits from the source image (RO/HID/SYS/NOR)
    /// are re-encoded into the output. The default (<c>false</c>) matches extract-xiso,
    /// which re-encodes every entry with the DIR/ARC defaults
    /// (<c>dir=0x10, file=0x20</c>) for byte-identical rewrite output.
    /// </param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int Rewrite(
        string xisoPath,
        string? outputPath,
        out string? outIsoPath,
        CancellationToken cancellationToken = default,
        string? outputName = null,
        int? skipSectors = null,
        int? prependSectors = null,
        IProgress<ProgressInfo>? progress = null,
        bool preserveAttributes = false,
        XisoLogOptions? log = null) =>
        DecodeXiso(xisoPath, outputPath, ExtractMode.Rewrite, out outIsoPath, true, cancellationToken,
            outputName, skipSectors, prependSectors, progress, preserveAttributes: preserveAttributes, log: log);

    /// <summary>
    /// <see cref="Rewrite(string,string?,out string?,CancellationToken,string?,int?,int?,IProgress{ProgressInfo}?,bool, XisoLogOptions?)"/>
    /// with an explicit FILETIME for deterministic output.
    /// </summary>
    /// <param name="xisoPath">Path to the XISO file to rewrite.</param>
    /// <param name="outputPath">Output directory for the rewritten ISO.</param>
    /// <param name="outIsoPath">Receives the output ISO path.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="outputName">Custom output filename used verbatim.</param>
    /// <param name="skipSectors">Optional source partition offset in sectors.</param>
    /// <param name="prependSectors">Optional sectors reserved before the filesystem.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="preserveAttributes">Preserve source dirent attribute bits.</param>
    /// <param name="fileTime">Fixed FILETIME to write; <c>0</c> is deterministic.</param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int Rewrite(
        string xisoPath,
        string? outputPath,
        out string? outIsoPath,
        CancellationToken cancellationToken,
        string? outputName,
        int? skipSectors,
        int? prependSectors,
        IProgress<ProgressInfo>? progress,
        bool preserveAttributes,
        ulong fileTime,
        XisoLogOptions? log = null) =>
        DecodeXiso(xisoPath, outputPath, ExtractMode.Rewrite, out outIsoPath, true, cancellationToken,
            outputName, skipSectors, prependSectors, progress, unpackOptions: null,
            preserveAttributes: preserveAttributes, fileTime: fileTime, log: log);

    /// <summary>
    /// Rewrites an already-open XISO stream directly onto a caller-supplied
    /// output stream without creating a temporary host file. Both streams remain
    /// open. Rewrite uses the backward-compatible traversal mode, matching
    /// <see cref="Rewrite(string,string?,out string?,CancellationToken,string?,int?,int?,IProgress{ProgressInfo}?,bool, XisoLogOptions?)"/>.
    /// </summary>
    /// <param name="imageStream">Readable, seekable source image stream.</param>
    /// <param name="imageName">Display/name source for volume naming and errors.</param>
    /// <param name="outputStream">Writable, seekable destination image stream.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="skipSectors">Optional source partition offset in sectors.</param>
    /// <param name="prependSectors">Optional sectors reserved before the filesystem.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="preserveAttributes">Preserve source dirent attribute bits.</param>
    /// <param name="fileTime">Optional fixed FILETIME for deterministic output.</param>
    /// <param name="volumeName">Optional volume root name override.</param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int Rewrite(
        Stream imageStream,
        string imageName,
        Stream outputStream,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        int? prependSectors = null,
        IProgress<ProgressInfo>? progress = null,
        bool preserveAttributes = false,
        ulong? fileTime = null,
        string? volumeName = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(imageStream);
        ArgumentNullException.ThrowIfNull(outputStream);
        if (!imageStream.CanRead || !imageStream.CanSeek)
            throw new ArgumentException("Image stream must be readable and seekable.", nameof(imageStream));
        if (!outputStream.CanWrite || !outputStream.CanSeek)
            throw new ArgumentException("Output stream must be writable and seekable.", nameof(outputStream));
        if (ReferenceEquals(imageStream, outputStream))
            throw new ArgumentException("Source and output streams must be different.", nameof(outputStream));

        return DecodeXisoCore(imageStream, imageName, null, ExtractMode.Rewrite, out _, true, cancellationToken,
            outputName: null, skipSectors, prependSectors, progress, unpackOptions: null,
            preserveAttributes: preserveAttributes, fileTime: fileTime, rewriteOutputStream: outputStream,
            volumeName: volumeName, log: log);
    }

    /// <summary>
    /// Rewrites an XISO path directly onto a caller-supplied output stream.
    /// </summary>
    public static int Rewrite(
        string xisoPath,
        Stream outputStream,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        int? prependSectors = null,
        IProgress<ProgressInfo>? progress = null,
        bool preserveAttributes = false,
        ulong? fileTime = null,
        string? volumeName = null,
        XisoLogOptions? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(xisoPath);
        ArgumentNullException.ThrowIfNull(outputStream);
        using Stream fs = OpenImageStream(xisoPath);
        return Rewrite(fs, xisoPath, outputStream, cancellationToken, skipSectors, prependSectors, progress,
            preserveAttributes, fileTime, volumeName, log);
    }

    /// <summary>
    /// Converts a single-file XBLA/XBLIG STFS package to an optimized XISO by
    /// extracting the package file table to a temporary directory and packing
    /// that tree with <c>XisoWriter.CreateXiso</c>. The package itself is
    /// only read; the output is a new ISO named after the package (or
    /// <paramref name="outputName"/>). In-place rewrite is not supported because
    /// an STFS package is not a sector image.
    /// </summary>
    private static int RewriteStfsPackage(
        string packagePath,
        string? outputPath,
        out string? outIsoPath,
        CancellationToken cancellationToken,
        string? outputName,
        int? skipSectors,
        int? prependSectors,
        IProgress<ProgressInfo>? progress,
        ulong? fileTime,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        cancellationToken.ThrowIfCancellationRequested();
        outIsoPath = null;

        if (outputPath?.Length == 0)
            throw new ArgumentException("Output path must not be empty.", nameof(outputPath));

        if (skipSectors is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(skipSectors), skipSectors.Value,
                "Skip sectors must be non-negative.");
        }

        if (skipSectors is > 0)
        {
            throw new ArgumentException(
                "Skip sectors are not supported for STFS packages; the package has no disc-sector layout.",
                nameof(skipSectors));
        }

        string fullPackage = Path.GetFullPath(packagePath);
        string outputDirectory = string.IsNullOrWhiteSpace(outputPath)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(outputPath);

        string packageName = Path.GetFileName(packagePath);
        string packageStem = Path.GetFileNameWithoutExtension(packageName);
        if (string.IsNullOrEmpty(packageStem)) packageStem = packageName;
        string defaultName = packageStem + ".iso";
        string requestedName = string.IsNullOrWhiteSpace(outputName) ? defaultName : outputName;
        string fullOutput = Path.IsPathRooted(requestedName)
            ? Path.GetFullPath(requestedName)
            : Path.GetFullPath(Path.Combine(outputDirectory, requestedName));

        if (XisoPaths.AreSamePath(fullPackage, fullOutput))
        {
            throw new IOException(
                $"Cannot rewrite STFS package '{packagePath}' onto itself; choose a different output folder or name.");
        }

        string tempDirectory = Path.Combine(Path.GetTempPath(), $"xiso_stfs_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDirectory);
            using (StfsSharp.StfsPackage package = StfsSharp.StfsFile.OpenPackage(packagePath, FileShare.ReadWrite))
            {
                // Sanitize keeps hostile package names from escaping the temp
                // directory; the writer then validates the XISO name rules.
                package.ExtractTo(tempDirectory, StfsSharp.Models.ExtractNamePolicy.Sanitize,
                    skipExisting: false, progress: null, warning: null, ct: cancellationToken);
            }

            string finalDirectory = Path.GetDirectoryName(fullOutput) ?? outputDirectory;
            Directory.CreateDirectory(finalDirectory);
            return XisoWriter.CreateXiso(tempDirectory, finalDirectory, null, null, out outIsoPath,
                Path.GetFileName(fullOutput), null, cancellationToken, prependSectors, null, progress,
                fileTime, log: log);
        }
        finally
        {
            TryDeleteTempDirectory(tempDirectory);
        }
    }

    private static void TryDeleteTempDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogDebug($"Could not remove temporary STFS conversion directory '{path}': {ex.Message}");
        }
    }

    /// <summary>
    /// Extracts files from an XISO image to a directory.
    /// </summary>
    /// <param name="xisoPath">Path to the XISO file, or a <c>.cso</c> image (auto-detected).</param>
    /// <param name="outputPath">Output directory, or <c>null</c> to extract to an ISO-named subdirectory.</param>
    /// <param name="llCompat">
    /// If <c>true</c>, use backwards-compatible (non-optimized) right-offset calculation.
    /// Pass <c>false</c> for already-optimized ISOs.
    /// </param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="skipSectors">
    /// Optional number of 2048-byte sectors to skip in the source file before the XISO
    /// filesystem begins (for Redump-style images with a video partition).
    /// </param>
    /// <param name="options">
    /// Optional resume options; when <see cref="UnpackOptions.SkipExisting"/> is set,
    /// files already on disk with the same size are skipped (TODO #13, xdvdfs #190).
    /// Set <see cref="UnpackOptions.MaxDegreeOfParallelism"/> above 1 to copy
    /// independent files concurrently.
    /// </param>
    /// <param name="progress">
    /// Optional structured progress channel; receives a <see cref="ProgressInfoType.FileAdded"/>
    /// event for each file actually written.
    /// </param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int Extract(
        string xisoPath,
        string? outputPath,
        bool llCompat,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        UnpackOptions? options = null,
        IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null) =>
        DecodeXiso(xisoPath, outputPath, ExtractMode.Extract, out _, llCompat, cancellationToken,
            skipSectors: skipSectors, progress: progress, unpackOptions: options, log: log);

    /// <summary>
    /// Stream-based <c>Extract</c>: extracts an already-open image
    /// without taking the input path. The stream must be readable + seekable
    /// and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name for output naming and messages.</param>
    /// <param name="outputPath">Destination directory (<c>null</c> = derive from <paramref name="imageName"/>).</param>
    /// <param name="llCompat">Backwards-compatible right-offset calculation.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="skipSectors">Optional skip before the XISO filesystem begins.</param>
    /// <param name="options">Optional resume options (<see cref="UnpackOptions.SkipExisting"/>).</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int Extract(
        Stream imageStream,
        string imageName,
        string? outputPath,
        bool llCompat,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        UnpackOptions? options = null,
        IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null) =>
        DecodeXiso(imageStream, imageName, outputPath, ExtractMode.Extract, out _, llCompat,
            cancellationToken, skipSectors: skipSectors, progress: progress, unpackOptions: options, log: log);

    /// <summary>Asynchronous wrapper over <see cref="Extract(string,string?,bool,CancellationToken,int?,UnpackOptions?,IProgress{ProgressInfo}?, XisoLogOptions?)"/>.</summary>
    public static Task<int> ExtractAsync(
        string xisoPath,
        string? outputPath,
        bool llCompat,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        UnpackOptions? options = null,
        IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null) =>
        Task.Run(() => Extract(xisoPath, outputPath, llCompat, cancellationToken, skipSectors, options, progress,
            log), cancellationToken);

    /// <summary>Asynchronous wrapper over <see cref="Extract(Stream,string,string?,bool,CancellationToken,int?,UnpackOptions?,IProgress{ProgressInfo}?, XisoLogOptions?)"/>.</summary>
    public static Task<int> ExtractAsync(
        Stream imageStream,
        string imageName,
        string? outputPath,
        bool llCompat,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        UnpackOptions? options = null,
        IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null) =>
        Task.Run(() => Extract(imageStream, imageName, outputPath, llCompat, cancellationToken, skipSectors, options,
            progress, log), cancellationToken);

    /// <summary>
    /// Unpacks an entire XISO image to a directory.
    /// The optimized-tag marker is probed automatically, so callers do not need to know
    /// the image layout (unlike <c>Extract</c>, which takes <c>llCompat</c>).
    /// </summary>
    /// <param name="isoPath">Path to the XISO file, or a <c>.cso</c> image (auto-detected).</param>
    /// <param name="outputPath">
    /// Destination directory. When <c>null</c>, a directory named after the ISO file
    /// (without the <c>.iso</c> extension) is created in the current directory.
    /// </param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="skipSectors">
    /// Optional number of 2048-byte sectors to skip in the source file before the XISO
    /// filesystem begins (for Redump-style images with a video partition).
    /// </param>
    /// <param name="options">
    /// Optional resume options; when <see cref="UnpackOptions.SkipExisting"/> is set,
    /// files already on disk with the same size are skipped, so an interrupted unpack
    /// resumes instead of redoing completed files (TODO #13, xdvdfs #190). Set
    /// <see cref="UnpackOptions.MaxDegreeOfParallelism"/> above 1 to copy independent
    /// files concurrently (output and <c>FileAdded</c> order are unchanged).
    /// </param>
    /// <param name="progress">
    /// Optional structured progress channel; receives a <see cref="ProgressInfoType.FileAdded"/>
    /// event for each file actually written.
    /// </param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <exception cref="XisoFormatException">
    /// Thrown when the file is not a valid XISO image.
    /// </exception>
    /// <exception cref="XisoEmptyException">
    /// Thrown when the XISO image contains no files.
    /// </exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the input file does not exist.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int UnpackImage(
        string isoPath,
        string? outputPath = null,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        UnpackOptions? options = null,
        IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null)
    {
        if (skipSectors < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(skipSectors), skipSectors.Value,
                "Skip sectors must be non-negative.");
        }

        return Extract(isoPath, outputPath, !IsOptimized(isoPath, skipSectors), cancellationToken, skipSectors,
            options, progress, log);
    }

    /// <summary>
    /// Stream-based <see cref="UnpackImage(string, string?, CancellationToken, int?, UnpackOptions?, IProgress{ProgressInfo}?, XisoLogOptions?)"/>:
    /// unpacks an already-open image, probing the optimized tag from the stream.
    /// The stream must be readable + seekable and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name for output naming and messages.</param>
    /// <param name="outputPath">Destination directory (<c>null</c> = derive from <paramref name="imageName"/>).</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="skipSectors">Optional skip before the XISO filesystem begins.</param>
    /// <param name="options">Optional resume options (<see cref="UnpackOptions.SkipExisting"/>).</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int UnpackImage(
        Stream imageStream,
        string imageName,
        string? outputPath = null,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        UnpackOptions? options = null,
        IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null)
    {
        if (skipSectors < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(skipSectors), skipSectors.Value,
                "Skip sectors must be non-negative.");
        }

        return Extract(imageStream, imageName, outputPath, !IsOptimizedImage(imageStream, skipSectors),
            cancellationToken, skipSectors, options, progress, log);
    }

    /// <summary>
    /// Filesystem-based <see cref="UnpackImage(string, string?, CancellationToken, int?, UnpackOptions?, IProgress{ProgressInfo}?, XisoLogOptions?)"/>:
    /// unpacks into any <see cref="IFilesystem"/> destination — <see cref="LocalFilesystem"/>
    /// for disk, <see cref="MemoryFilesystem"/> for in-memory, or a custom store
    /// (zip archive, network upload, GUI preview; TODO #7, xdvdfs #166).
    /// Files land at the filesystem root: no ISO-named subdirectory is created and
    /// the process working directory never changes. The optimized-tag marker is
    /// probed automatically.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file, or a <c>.cso</c> image (auto-detected).</param>
    /// <param name="filesystem">Destination filesystem receiving the unpacked tree.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="skipSectors">
    /// Optional number of 2048-byte sectors to skip in the source file before the XISO
    /// filesystem begins (for Redump-style images with a video partition).
    /// </param>
    /// <param name="options">
    /// Optional resume options; when <see cref="UnpackOptions.SkipExisting"/> is set,
    /// files already present in <paramref name="filesystem"/> with the same size are
    /// skipped, so an interrupted unpack resumes instead of redoing completed files.
    /// Set <see cref="UnpackOptions.MaxDegreeOfParallelism"/> above 1 to copy
    /// independent files concurrently; filesystem calls are serialized so a
    /// non-thread-safe store stays correct.
    /// </param>
    /// <param name="progress">
    /// Optional structured progress channel; receives a <see cref="ProgressInfoType.FileAdded"/>
    /// event for each file actually written plus per-chunk <see cref="ProgressInfoType.FileProgress"/>
    /// while each file copies.
    /// </param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="filesystem"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="skipSectors"/> is negative.</exception>
    /// <exception cref="XisoFormatException">
    /// Thrown when the file is not a valid XISO image.
    /// </exception>
    /// <exception cref="XisoEmptyException">
    /// Thrown when the XISO image contains no files.
    /// </exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the input file does not exist.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int UnpackImage(
        string isoPath,
        IFilesystem filesystem,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        UnpackOptions? options = null,
        IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(filesystem);
        if (skipSectors < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(skipSectors), skipSectors.Value,
                "Skip sectors must be non-negative.");
        }

        using Stream fs = OpenImageStream(isoPath);
        return DecodeXisoCore(fs, isoPath, null, ExtractMode.Extract, out _,
            !IsOptimizedImage(fs, skipSectors), cancellationToken, null, skipSectors, null, progress, options,
            filesystem, log: log);
    }

    /// <summary>
    /// Stream+filesystem <see cref="UnpackImage(Stream, string, string?, CancellationToken, int?, UnpackOptions?, IProgress{ProgressInfo}?, XisoLogOptions?)"/>:
    /// unpacks an already-open image into any <see cref="IFilesystem"/> destination
    /// (TODO #7). The stream must be readable + seekable and is left open; files land
    /// at the filesystem root.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name for messages.</param>
    /// <param name="filesystem">Destination filesystem receiving the unpacked tree.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="skipSectors">Optional skip before the XISO filesystem begins.</param>
    /// <param name="options">Optional resume options (<see cref="UnpackOptions.SkipExisting"/>).</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="filesystem"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="imageStream"/> is not readable + seekable.
    /// </exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int UnpackImage(
        Stream imageStream,
        string imageName,
        IFilesystem filesystem,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        UnpackOptions? options = null,
        IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(filesystem);
        if (skipSectors < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(skipSectors), skipSectors.Value,
                "Skip sectors must be non-negative.");
        }

        return DecodeXisoCore(imageStream, imageName, null, ExtractMode.Extract, out _,
            !IsOptimizedImage(imageStream, skipSectors), cancellationToken, null, skipSectors, null, progress,
            options, filesystem, log: log);
    }

    /// <summary>
    /// Returns <c>true</c> when the image carries the extract-xiso optimized tag
    /// at byte offset 31337 (shifted by the skip offset when reading offset images),
    /// meaning it uses the optimized directory layout. <c>.cso</c> paths are probed
    /// through the decompressed view.
    /// </summary>
    public static bool IsOptimizedImage(string isoPath, int? skipSectors = null)
    {
        using Stream fs = OpenImageStream(isoPath);
        return IsOptimizedImage(fs, skipSectors);
    }

    /// <summary>
    /// Stream-based <see cref="IsOptimizedImage(string, int?)"/>: probes the
    /// optimized tag on an already-open stream and restores its position.
    /// </summary>
    /// <param name="imageStream">Open image stream; must be readable and seekable.</param>
    /// <param name="skipSectors">Optional skip applied before the tag offset.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="imageStream"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="imageStream"/> is not readable + seekable.
    /// </exception>
    public static bool IsOptimizedImage(Stream imageStream, int? skipSectors = null)
    {
        ArgumentNullException.ThrowIfNull(imageStream);
        if (!imageStream.CanRead || !imageStream.CanSeek)
            throw new ArgumentException("Image stream must be readable and seekable.", nameof(imageStream));

        long pos = imageStream.Position;
        try
        {
            long discLseek = 0;
            if (skipSectors.HasValue)
            {
                discLseek = (long)skipSectors.Value * Constants.SectorSize;
            }
            else
            {
                VolumeInfo info = GetVolumeInfo(imageStream, "memory", null);
                if (info.IsValid)
                {
                    discLseek = info.DiscLseek;
                }
            }

            imageStream.Seek(discLseek + Constants.OptimizedTagOffset, SeekOrigin.Begin);
            Span<byte> tagBuf = stackalloc byte[Constants.OptimizedTagLength];
            // Fill the tag like the sibling probes (ReadExact): a legitimate
            // short read must not report "not optimized" (Todo #48).
            int read = 0;
            while (read < tagBuf.Length)
            {
                int n = imageStream.Read(tagBuf[read..]);
                if (n == 0) break;
                read += n;
            }

            if (read < Constants.OptimizedTagLength)
            {
                return false;
            }

            string tag = Encoding.ASCII.GetString(tagBuf);
            return tag.StartsWith(Constants.OptimizedTag[..Constants.OptimizedTagLengthMin],
                StringComparison.Ordinal);
        }
        finally
        {
            imageStream.Seek(pos, SeekOrigin.Begin);
        }
    }

    /// <summary>
    /// Returns <c>true</c> when the image carries the extract-xiso optimized tag
    /// at byte offset 31337 (shifted by the skip offset when reading offset images),
    /// meaning it uses the optimized directory layout.
    /// </summary>
    private static bool IsOptimized(string isoPath, int? skipSectors = null) => IsOptimizedImage(isoPath, skipSectors);

    /// <summary>
    /// Lists files in an XISO image without extracting.
    /// </summary>
    /// <param name="xisoPath">Path to the XISO file, or a <c>.cso</c> image (auto-detected).</param>
    /// <param name="llCompat">
    /// If <c>true</c>, use backwards-compatible (non-optimized) right-offset calculation.
    /// Pass <c>false</c> for already-optimized ISOs.
    /// </param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="skipSectors">
    /// Optional number of 2048-byte sectors to skip in the source file before the XISO
    /// filesystem begins (for Redump-style images with a video partition).
    /// </param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int List(
        string xisoPath,
        bool llCompat,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        XisoLogOptions? log = null) =>
        DecodeXiso(xisoPath, null, ExtractMode.List, out _, llCompat, cancellationToken,
            skipSectors: skipSectors, log: log);

    /// <summary>
    /// Stream-based <c>List</c>: lists files of an already-open image.
    /// The stream must be readable + seekable and is left open.
    /// </summary>
    public static int List(
        Stream imageStream,
        string imageName,
        bool llCompat,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        XisoLogOptions? log = null) =>
        DecodeXiso(imageStream, imageName, null, ExtractMode.List, out _, llCompat,
            cancellationToken, skipSectors: skipSectors, log: log);

    /// <summary>
    /// Recursively lists all files in an XISO image in a tree format,
    /// showing full paths and sizes for each entry.
    /// </summary>
    /// <param name="xisoPath">Path to the XISO file, or a <c>.cso</c> image (auto-detected).</param>
    /// <param name="llCompat">
    /// If <c>true</c>, use backwards-compatible (non-optimized) right-offset calculation.
    /// Pass <c>false</c> for already-optimized ISOs.
    /// </param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="skipSectors">
    /// Optional number of 2048-byte sectors to skip in the source file before the XISO
    /// filesystem begins (for Redump-style images with a video partition).
    /// </param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int Tree(
        string xisoPath,
        bool llCompat,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        XisoLogOptions? log = null) =>
        DecodeXiso(xisoPath, null, ExtractMode.Tree, out _, llCompat, cancellationToken,
            skipSectors: skipSectors, log: log);

    /// <summary>
    /// Stream-based <c>Tree</c>: tree-lists an already-open image.
    /// The stream must be readable + seekable and is left open.
    /// </summary>
    public static int Tree(
        Stream imageStream,
        string imageName,
        bool llCompat,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        XisoLogOptions? log = null) =>
        DecodeXiso(imageStream, imageName, null, ExtractMode.Tree, out _, llCompat,
            cancellationToken, skipSectors: skipSectors, log: log);

    /// <summary>
    /// Main entry point for processing an XISO image. Verifies the image, then
    /// performs extraction, listing, or rewriting based on the specified mode.
    /// Prefer using <c>Rewrite</c>, <c>Extract</c>, or <c>List</c>
    /// for mode-specific operations.
    /// </summary>
    /// <param name="xisoPath">Path to the XISO file (or <c>.old</c> file for rewrite mode),
    /// or a <c>.cso</c> image (auto-detected).</param>
    /// <param name="outputPath">
    /// Output directory for extraction or rewrite output.
    /// When <c>null</c> in extract mode, a directory named after the ISO is created.
    /// </param>
    /// <param name="mode">Operating mode: extract, list, or rewrite.</param>
    /// <param name="outIsoPath">
    /// Receives the path to the output ISO file when in rewrite mode.
    /// </param>
    /// <param name="llCompat">
    /// If <c>true</c>, use backwards-compatible (non-optimized) right-offset calculation.
    /// </param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="outputName">
    /// Custom output filename for rewrite mode. When <c>null</c>, the original filename with <c>.iso</c> extension is used.
    /// Ignored in non-rewrite modes.
    /// </param>
    /// <param name="skipSectors">
    /// Optional number of 2048-byte sectors to skip in the source file before the XISO
    /// filesystem begins (for Redump-style images with a video partition).
    /// </param>
    /// <param name="prependSectors">
    /// Optional number of 2048-byte sectors to prepend to the output image in rewrite mode,
    /// leaving room for a video partition. Sector numbers inside the image remain
    /// partition-relative. Ignored in non-rewrite modes.
    /// </param>
    /// <param name="progress">
    /// Optional structured progress channel; receives <see cref="ProgressInfo"/> events
    /// during the rewrite write phase, and <see cref="ProgressInfoType.FileAdded"/> for
    /// each file actually written in extract mode. Ignored in list/tree modes.
    /// </param>
    /// <param name="unpackOptions">
    /// Optional resume options for extract mode; when <see cref="UnpackOptions.SkipExisting"/>
    /// is set, files already on disk with the same size are skipped (TODO #13, xdvdfs #190).
    /// Ignored in non-extract modes.
    /// </param>
    /// <param name="preserveAttributes">
    /// Rewrite mode only. When <c>false</c> (default), dirent attribute bits are
    /// re-encoded with the DIR/ARC defaults (extract-xiso byte parity); when
    /// <c>true</c>, source RO/HID/SYS/NOR bits are preserved into the output.
    /// Ignored in non-rewrite modes.
    /// </param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <exception cref="XisoFormatException">
    /// Thrown when the file is not a valid XISO image.
    /// </exception>
    /// <exception cref="XisoEmptyException">
    /// Thrown when the XISO image contains no files.
    /// </exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the input file does not exist.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int DecodeXiso(
        string xisoPath,
        string? outputPath,
        ExtractMode mode,
        out string? outIsoPath,
        bool llCompat,
        CancellationToken cancellationToken = default,
        string? outputName = null,
        int? skipSectors = null,
        int? prependSectors = null,
        IProgress<ProgressInfo>? progress = null,
        UnpackOptions? unpackOptions = null,
        bool preserveAttributes = false,
        XisoLogOptions? log = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (mode == ExtractMode.Rewrite && StfsSharp.StfsFile.IsContainer(xisoPath))
        {
            if (StfsSharp.StfsPackage.IsStfsPackage(xisoPath))
            {
                return RewriteStfsPackage(xisoPath, outputPath, out outIsoPath, cancellationToken,
                    outputName, skipSectors, prependSectors, progress, fileTime: null, log);
            }

            throw new NotSupportedException(
                $"Cannot rewrite GOD container '{xisoPath}' in place; decompress it to ISO first.");
        }

        using Stream fs = OpenImageStream(xisoPath);
        return DecodeXisoCore(fs, xisoPath, outputPath, mode, out outIsoPath, llCompat,
            cancellationToken, outputName, skipSectors, prependSectors, progress, unpackOptions,
            preserveAttributes: preserveAttributes, log: log);
    }

    /// <summary>
    /// <see cref="DecodeXiso(string,string?,ExtractMode,out string?,bool,CancellationToken,string?,int?,int?,IProgress{ProgressInfo}?,UnpackOptions?,bool, XisoLogOptions?)"/>
    /// with an explicit FILETIME for rewrite mode.
    /// </summary>
    /// <param name="xisoPath">Path to the image.</param>
    /// <param name="outputPath">Output directory for extraction or rewrite output.</param>
    /// <param name="mode">Operating mode.</param>
    /// <param name="outIsoPath">Receives the rewritten ISO path.</param>
    /// <param name="llCompat">Use the legacy linked-list right-offset calculation.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="outputName">Custom output filename for rewrite mode.</param>
    /// <param name="skipSectors">Optional source partition offset in sectors.</param>
    /// <param name="prependSectors">Optional sectors reserved before the filesystem.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="unpackOptions">Optional extract resume/parallelism options.</param>
    /// <param name="preserveAttributes">Preserve source dirent attribute bits on rewrite.</param>
    /// <param name="fileTime">Fixed FILETIME for the rewritten descriptor; <c>0</c> is deterministic.</param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int DecodeXiso(
        string xisoPath,
        string? outputPath,
        ExtractMode mode,
        out string? outIsoPath,
        bool llCompat,
        CancellationToken cancellationToken,
        string? outputName,
        int? skipSectors,
        int? prependSectors,
        IProgress<ProgressInfo>? progress,
        UnpackOptions? unpackOptions,
        bool preserveAttributes,
        ulong fileTime,
        XisoLogOptions? log = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (mode == ExtractMode.Rewrite && StfsSharp.StfsFile.IsContainer(xisoPath))
        {
            if (StfsSharp.StfsPackage.IsStfsPackage(xisoPath))
            {
                return RewriteStfsPackage(xisoPath, outputPath, out outIsoPath, cancellationToken,
                    outputName, skipSectors, prependSectors, progress, fileTime, log);
            }

            throw new NotSupportedException(
                $"Cannot rewrite GOD container '{xisoPath}' in place; decompress it to ISO first.");
        }

        using Stream fs = OpenImageStream(xisoPath);
        return DecodeXisoCore(fs, xisoPath, outputPath, mode, out outIsoPath, llCompat,
            cancellationToken, outputName, skipSectors, prependSectors, progress, unpackOptions,
            preserveAttributes: preserveAttributes, fileTime: fileTime, log: log);
    }

    /// <summary>
    /// Stream-based <c>DecodeXiso</c>: processes an already-open image
    /// (file, memory, or any readable + seekable stream) without taking the
    /// input path. The caller's stream is left open and positioned wherever
    /// the read phase ends. Rewrite mode is intentionally unavailable here —
    /// it is file-identity based (the <c>.old</c> dance).
    /// </summary>
    /// <param name="imageStream">Open image stream; must be readable and seekable.</param>
    /// <param name="imageName">
    /// Display name for output naming and messages (typically the file name,
    /// e.g. <c>game.iso</c>); extract-to-default-directory derives from it.
    /// </param>
    /// <param name="outputPath">
    /// Output directory for extraction.
    /// When <c>null</c> in extract mode, a directory named after
    /// <paramref name="imageName"/> is created.
    /// </param>
    /// <param name="mode">Operating mode: extract or list (rewrite is refused).</param>
    /// <param name="outIsoPath">Always <c>null</c> (rewrite is refused).</param>
    /// <param name="llCompat">
    /// If <c>true</c>, use backwards-compatible (non-optimized) right-offset calculation.
    /// </param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="outputName">Ignored (rewrite is refused).</param>
    /// <param name="skipSectors">
    /// Optional number of 2048-byte sectors to skip in the stream before the XISO
    /// filesystem begins.
    /// </param>
    /// <param name="prependSectors">Ignored (rewrite is refused).</param>
    /// <param name="progress">
    /// Optional structured progress channel; receives <see cref="ProgressInfoType.FileAdded"/>
    /// for each file actually written in extract mode. Ignored in list/tree modes.
    /// </param>
    /// <param name="unpackOptions">
    /// Optional resume options for extract mode; when <see cref="UnpackOptions.SkipExisting"/>
    /// is set, files already on disk with the same size are skipped (TODO #13, xdvdfs #190).
    /// Ignored in non-extract modes.
    /// </param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="imageStream"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="imageStream"/> is not readable + seekable,
    /// when <paramref name="mode"/> is rewrite, or when <paramref name="outputPath"/> is empty.
    /// </exception>
    /// <exception cref="XisoFormatException">
    /// Thrown when the stream is not a valid XISO image.
    /// </exception>
    /// <exception cref="XisoEmptyException">
    /// Thrown when the XISO image contains no files.
    /// </exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int DecodeXiso(
        Stream imageStream,
        string imageName,
        string? outputPath,
        ExtractMode mode,
        out string? outIsoPath,
        bool llCompat,
        CancellationToken cancellationToken = default,
        string? outputName = null,
        int? skipSectors = null,
        int? prependSectors = null,
        IProgress<ProgressInfo>? progress = null,
        UnpackOptions? unpackOptions = null,
        XisoLogOptions? log = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(imageStream);
        if (!imageStream.CanRead || !imageStream.CanSeek)
            throw new ArgumentException("Image stream must be readable and seekable.", nameof(imageStream));
        if (mode == ExtractMode.Rewrite)
        {
            throw new ArgumentException("Rewrite mode requires a file path; use DecodeXiso(string, ...).",
                nameof(mode));
        }

        return DecodeXisoCore(imageStream, imageName, outputPath, mode, out outIsoPath, llCompat,
            cancellationToken, outputName, skipSectors, prependSectors, progress, unpackOptions, log: log);
    }

    /// <summary>
    /// Stream rewrite overload: processes an already-open XISO image and
    /// writes the rewritten image directly to <paramref name="outputStream"/>
    /// instead of a host directory. Both streams remain open. Rewrite is the
    /// only supported mode for this overload.
    /// </summary>
    /// <param name="imageStream">Readable, seekable source image stream.</param>
    /// <param name="imageName">Display/name source for the volume and diagnostics.</param>
    /// <param name="outputStream">Writable, seekable destination image stream.</param>
    /// <param name="mode">Must be <see cref="ExtractMode.Rewrite"/>.</param>
    /// <param name="llCompat">Backwards-compatible right-offset calculation.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="skipSectors">Optional source partition offset in sectors.</param>
    /// <param name="prependSectors">Optional sectors reserved before the filesystem.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="preserveAttributes">Preserve source dirent attribute bits.</param>
    /// <param name="fileTime">Optional fixed FILETIME for deterministic output.</param>
    /// <param name="volumeName">Optional volume root name override.</param>
    /// <returns>0 on success, non-zero on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int DecodeXiso(
        Stream imageStream,
        string imageName,
        Stream outputStream,
        ExtractMode mode,
        bool llCompat = false,
        CancellationToken cancellationToken = default,
        int? skipSectors = null,
        int? prependSectors = null,
        IProgress<ProgressInfo>? progress = null,
        bool preserveAttributes = false,
        ulong? fileTime = null,
        string? volumeName = null,
        XisoLogOptions? log = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(imageStream);
        ArgumentNullException.ThrowIfNull(outputStream);
        if (!imageStream.CanRead || !imageStream.CanSeek)
            throw new ArgumentException("Image stream must be readable and seekable.", nameof(imageStream));
        if (!outputStream.CanWrite || !outputStream.CanSeek)
            throw new ArgumentException("Output stream must be writable and seekable.", nameof(outputStream));
        if (ReferenceEquals(imageStream, outputStream))
            throw new ArgumentException("Source and output streams must be different.", nameof(outputStream));
        if (mode != ExtractMode.Rewrite)
            throw new ArgumentException("A stream output is only supported with rewrite mode.", nameof(mode));

        return DecodeXisoCore(imageStream, imageName, null, mode, out _, llCompat, cancellationToken,
            outputName: null, skipSectors, prependSectors, progress, unpackOptions: null,
            preserveAttributes: preserveAttributes, fileTime: fileTime, rewriteOutputStream: outputStream,
            volumeName: volumeName, log: log);
    }

    /// <summary>
    /// Shared engine behind both <c>DecodeXiso</c> overloads. The path overload
    /// opens (and owns) the stream; the public stream overload validates it.
    /// The trailing <c>filesystem</c> parameter (extract mode) redirects the whole
    /// unpack into an <see cref="IFilesystem"/> destination — files land at its root
    /// via <see cref="IFilesystem.CreateFile(string)"/>/<see cref="IFilesystem.CreateDirectory"/>.
    /// When <c>null</c>, a <see cref="LocalFilesystem"/> rooted at the output
    /// directory is used, so extraction never changes the process working directory.
    /// </summary>
    private static int DecodeXisoCore(
        Stream imageStream,
        string imageName,
        string? outputPath,
        ExtractMode mode,
        out string? outIsoPath,
        bool llCompat,
        CancellationToken cancellationToken = default,
        string? outputName = null,
        int? skipSectors = null,
        int? prependSectors = null,
        IProgress<ProgressInfo>? progress = null,
        UnpackOptions? unpackOptions = null,
        IFilesystem? filesystem = null,
        bool preserveAttributes = false,
        ulong? fileTime = null,
        Stream? rewriteOutputStream = null,
        string? volumeName = null,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log ?? unpackOptions?.Log);
        outIsoPath = null;

        // Batch scripts can pass an empty -d (`-d "%UNSET_VAR%"`): fail fast
        // with a named error instead of an IndexOutOfRangeException deep in
        // path-prefix building or a BCL ArgumentException from CreateDirectory.
        if (outputPath?.Length == 0)
            throw new ArgumentException("Output path must not be empty.", nameof(outputPath));

        string filename = imageName;

        if (mode == ExtractMode.Rewrite)
        {
            filename = StripRewriteSuffix(filename);
        }

        // Both separators count: a Windows-style `C:/games/game.iso` input must
        // yield `game`, not the whole path.
        int nameStart = filename.LastIndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) + 1;
        string name = filename[nameStart..];
        int len = name.Length;

        string? shortName = null;
        if (len == 0)
        {
            Logger.LogErr($"invalid xiso image name: {imageName}\n");
            return 1;
        }

        // GOD headers are content-hash file names (or a `.data` directory), so
        // the header's title is a far better output name than the hash.
        if (XisoImageSource.TryDetect(imageName, out XisoImageSourceInfo? godSource) &&
            godSource is not null &&
            godSource.Format == XisoImageFormat.God)
        {
            name = godSource.DisplayName;
            shortName = godSource.DisplayName;
        }

        // Container inputs (plain ISO, CISO, CCI and split parts) name their
        // outputs after the game, not the container.
        if (shortName is null && XisoImageSource.HasImageSuffix(name))
        {
            shortName = XisoImageSource.StripImageSuffix(name);
        }

        // The caller's stream stays open; ownership never transfers.
        Stream fs = imageStream;

        (uint rootDirSect, uint rootDirSize, long discLseek) = VerifyXiso(fs, name, skipSectors);

        string isoName = shortName ?? name;

        // Extraction always runs against a destination filesystem: a custom store,
        // or a LocalFilesystem rooted at the output directory. The process working
        // directory is never changed (TODO #22), so concurrent extracts cannot race
        // and an interrupted run needs no restore.
        bool customFilesystem = filesystem != null;
        if (mode == ExtractMode.Extract)
        {
            if (filesystem != null)
            {
                filesystem.CreateDirectory("/");
            }
            else
            {
                string destination = outputPath ?? isoName;
                string root;
                try
                {
                    // Resolve once: the rooted filesystem below must not follow a
                    // concurrent caller's later CWD change.
                    root = Path.GetFullPath(destination);
                    Directory.CreateDirectory(root);
                }
                catch (UnauthorizedAccessException ex)
                {
                    Logger.LogErr($"Error: permission denied: {destination}\n");
                    throw new IOException($"Permission denied: {destination}", ex);
                }
                catch (IOException ex)
                {
                    Logger.LogErr(
                        $"Error: cannot {(outputPath != null ? "access output" : "create output")} directory: {destination}: {ex.Message}\n");
                    throw;
                }

                filesystem = new LocalFilesystem(root);
            }
        }

        if (mode != ExtractMode.Rewrite)
        {
            Logger.Log($"{(mode == ExtractMode.Extract ? "extracting" : "listing")} {name}:\n\n");
        }

        if (rootDirSize != 0)
        {
            string buf = string.Concat(
                outputPath ?? "",
                mode != ExtractMode.List && outputPath == null ? isoName : "",
                Constants.PathCharStr);

            if (mode == ExtractMode.Rewrite)
            {
                fs.Seek(((long)rootDirSect * Constants.SectorSize) + discLseek, SeekOrigin.Begin);
                AvlNode? avlRoot = null;
                TraverseXiso(fs, ((long)rootDirSect * Constants.SectorSize) + discLseek,
                    buf, null, Constants.PathChar, ExtractMode.GenerateAvl, ref avlRoot, llCompat, discLseek,
                    cancellationToken: cancellationToken, tableSize: rootDirSize,
                    preserveAttributes: preserveAttributes);

                int rewriteResult;
                if (rewriteOutputStream != null)
                {
                    rewriteResult = XisoWriter.CreateXiso(isoName, avlRoot, fs, rewriteOutputStream,
                        volumeName: volumeName ?? isoName, progressCallback: null, cancellationToken: cancellationToken,
                        prependSectors: prependSectors, progress: progress, fileTime: fileTime,
                        sourceDiscLseek: discLseek);
                }
                else
                {
                    rewriteResult = XisoWriter.CreateXiso(isoName, outputPath, avlRoot, fs, out outIsoPath,
                        outputName, null, cancellationToken, prependSectors: prependSectors, progress: progress,
                        fileTime: fileTime, sourceDiscLseek: discLseek);
                }

                // Surface write failures: callers (CLI, Rewrite) promise a
                // non-zero result and must not report success for a rewrite
                // that produced no file.
                if (rewriteResult != 0)
                {
                    return rewriteResult;
                }
            }
            else
            {
                // Disk extraction keeps its historical host-separator display
                // prefix in logs; a custom filesystem uses '/'-rooted image
                // paths for both display and destination.
                string displayRoot = customFilesystem ? "/" : buf;
                char pathSeparator = customFilesystem ? '/' : Constants.PathChar;
                string? fsRoot = filesystem != null ? "/" : null;

                fs.Seek(((long)rootDirSect * Constants.SectorSize) + discLseek, SeekOrigin.Begin);
                AvlNode? avlRoot = null;
                int maxParallel = unpackOptions?.MaxDegreeOfParallelism ?? 1;
                List<ExtractJob>? pendingFiles = mode == ExtractMode.Extract && maxParallel > 1 ? [] : null;
                try
                {
                    TraverseXiso(fs, ((long)rootDirSect * Constants.SectorSize) + discLseek,
                        displayRoot, fsRoot, pathSeparator, mode, ref avlRoot, llCompat, discLseek,
                        unpackOptions, cancellationToken, progress,
                        tableSize: rootDirSize, filesystem: filesystem, pendingFiles: pendingFiles);
                }
                catch (Exception ex) when (unpackOptions?.ContinueOnError == true &&
                                           mode == ExtractMode.Extract &&
                                           ex is not OperationCanceledException)
                {
                    // A corrupt root table still yields the end-of-run
                    // summary (TODO #16 over #9) instead of an unhandled
                    // structural failure.
                    ExtractFileException failure = ex as ExtractFileException
                                                   ?? ExtractFileException.ForToc("/", outputPath ?? isoName,
                                                       rootDirSect,
                                                       rootDirSize, ex);
                    unpackOptions.RecordFailure(failure);
                    Logger.LogErr($"Error: {failure.Message}\n");
                }

                // The walk only created directories and queued file work;
                // copy the queued files now that every parent exists.
                if (pendingFiles is { Count: > 0 })
                {
                    ExtractFilesParallel(fs, pendingFiles, discLseek, unpackOptions, cancellationToken,
                        progress, filesystem, maxParallel);
                }

                // A continued run that hit per-file failures still fails the
                // run: the summary names every file (xdvdfs "Failed to unpack
                // image"), so callers and the CLI exit code see it.
                if (mode == ExtractMode.Extract)
                    unpackOptions?.ThrowIfFailed(name);
            }
        }

        return 0;
    }

    /// <summary>
    /// Asynchronously processes an XISO image. Verifies the image, then
    /// performs extraction, listing, or rewriting based on the specified mode.
    /// </summary>
    /// <param name="xisoPath">Path to the XISO file (or <c>.old</c> file for rewrite mode),
    /// or a <c>.cso</c> image (auto-detected).</param>
    /// <param name="outputPath">Output directory for extraction or rewrite output. When <c>null</c> in extract mode, a directory named after the ISO is created.</param>
    /// <param name="mode">Operating mode: extract, list, or rewrite.</param>
    /// <param name="llCompat">If <c>true</c>, use backwards-compatible (non-optimized) right-offset calculation.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="outputName">Custom output filename for rewrite mode. When <c>null</c>, the original filename with <c>.iso</c> extension is used.</param>
    /// <param name="skipSectors">
    /// Optional number of 2048-byte sectors to skip in the source file before the XISO
    /// filesystem begins (for Redump-style images with a video partition).
    /// </param>
    /// <param name="prependSectors">
    /// Optional number of 2048-byte sectors to prepend to the output image in rewrite mode,
    /// leaving room for a video partition. Sector numbers inside the image remain
    /// partition-relative.
    /// </param>
    /// <param name="progress">
    /// Optional structured progress channel; receives <see cref="ProgressInfo"/> events
    /// during the rewrite write phase, and <see cref="ProgressInfoType.FileAdded"/> for
    /// each file actually written in extract mode.
    /// </param>
    /// <param name="unpackOptions">
    /// Optional resume options for extract mode (TODO #13, xdvdfs #190).
    /// Ignored in non-extract modes.
    /// </param>
    /// <param name="preserveAttributes">
    /// Rewrite mode only. When <c>false</c> (default), dirent attribute bits are
    /// re-encoded with the DIR/ARC defaults (extract-xiso byte parity); when
    /// <c>true</c>, source RO/HID/SYS/NOR bits are preserved into the output.
    /// Ignored in non-rewrite modes.
    /// </param>
    /// <returns>A task that completes with the result code (0 on success, non-zero on error) and the output ISO path when in rewrite mode.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static async Task<(int Result, string? OutIsoPath)> DecodeXisoAsync(
        string xisoPath,
        string? outputPath,
        ExtractMode mode,
        bool llCompat = false,
        CancellationToken cancellationToken = default,
        string? outputName = null,
        int? skipSectors = null,
        int? prependSectors = null,
        IProgress<ProgressInfo>? progress = null,
        UnpackOptions? unpackOptions = null,
        bool preserveAttributes = false,
        XisoLogOptions? log = null) =>
        await Task.Run(() =>
        {
            int result = DecodeXiso(xisoPath, outputPath, mode, out string? outPath, llCompat, cancellationToken,
                outputName, skipSectors, prependSectors, progress, unpackOptions, preserveAttributes, log);
            return (result, outPath);
        }, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// <see cref="DecodeXisoAsync(string,string?,ExtractMode,bool,CancellationToken,string?,int?,int?,IProgress{ProgressInfo}?,UnpackOptions?,bool, XisoLogOptions?)"/>
    /// with an explicit FILETIME for deterministic rewrites.
    /// </summary>
    /// <param name="xisoPath">Path to the image.</param>
    /// <param name="outputPath">Output directory for extraction or rewrite output.</param>
    /// <param name="mode">Operating mode.</param>
    /// <param name="llCompat">Use the legacy linked-list right-offset calculation.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="outputName">Custom output filename for rewrite mode.</param>
    /// <param name="skipSectors">Optional source partition offset in sectors.</param>
    /// <param name="prependSectors">Optional sectors reserved before the filesystem.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="unpackOptions">Optional extract resume/parallelism options.</param>
    /// <param name="preserveAttributes">Preserve source dirent attribute bits on rewrite.</param>
    /// <param name="fileTime">Fixed FILETIME for the rewritten descriptor; <c>0</c> is deterministic.</param>
    /// <returns>A task that completes with the result code and output ISO path.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static async Task<(int Result, string? OutIsoPath)> DecodeXisoAsync(
        string xisoPath,
        string? outputPath,
        ExtractMode mode,
        bool llCompat,
        CancellationToken cancellationToken,
        string? outputName,
        int? skipSectors,
        int? prependSectors,
        IProgress<ProgressInfo>? progress,
        UnpackOptions? unpackOptions,
        bool preserveAttributes,
        ulong fileTime,
        XisoLogOptions? log = null) =>
        await Task.Run(() =>
        {
            int result = DecodeXiso(xisoPath, outputPath, mode, out string? outPath, llCompat, cancellationToken,
                outputName, skipSectors, prependSectors, progress, unpackOptions, preserveAttributes, fileTime, log);
            return (result, outPath);
        }, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Stream-based <c>DecodeXisoAsync</c>: runs the stream
    /// <see cref="DecodeXiso(Stream, string, string?, ExtractMode, out string?, bool, CancellationToken, string?, int?, int?, IProgress{ProgressInfo}?, UnpackOptions?, XisoLogOptions?)"/>
    /// overload on a thread-pool thread. The stream must be readable +
    /// seekable and is left open. Rewrite mode is refused.
    /// </summary>
    public static async Task<(int Result, string? OutIsoPath)> DecodeXisoAsync(
        Stream imageStream,
        string imageName,
        string? outputPath,
        ExtractMode mode,
        bool llCompat = false,
        CancellationToken cancellationToken = default,
        string? outputName = null,
        int? skipSectors = null,
        int? prependSectors = null,
        IProgress<ProgressInfo>? progress = null,
        UnpackOptions? unpackOptions = null,
        XisoLogOptions? log = null) =>
        await Task.Run(() =>
        {
            int result = DecodeXiso(imageStream, imageName, outputPath, mode, out string? outPath, llCompat,
                cancellationToken, outputName, skipSectors, prependSectors, progress, unpackOptions, log);
            return (result, outPath);
        }, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Reads the XISO volume descriptor and returns metadata about the image
    /// without throwing on validation errors.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <returns>Volume information including root directory location and disc format.</returns>
    /// <exception cref="FileNotFoundException">Thrown when the file does not exist.</exception>
    public static VolumeInfo GetVolumeInfo(string isoPath)
    {
        // BUG-LIB-037: route through the CISO-aware opener like every other
        // string overload — a plain FileStream probed a .cso invalid here while
        // ListDirectory/CopyOut/ComputeFileHash saw it valid.
        using Stream fs = OpenImageStream(isoPath);

        return GetVolumeInfo(fs, isoPath);
    }

    /// <summary>
    /// Reads the XISO volume descriptor at an explicit partition offset.
    /// Equivalent to <see cref="GetVolumeInfo(string)"/>, but when
    /// <paramref name="skipSectors"/> is set the header is probed only at that
    /// sector (Redump-style images with a video partition) instead of every
    /// known layout offset.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <param name="skipSectors">Sectors to skip before the XISO filesystem, or <c>null</c> to probe.</param>
    /// <returns>Volume information including root directory location and disc format.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="skipSectors"/> is negative.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the file does not exist.</exception>
    public static VolumeInfo GetVolumeInfo(string isoPath, int? skipSectors)
    {
        using Stream fs = OpenImageStream(isoPath);
        return GetVolumeInfo(fs, isoPath, skipSectors);
    }

    /// <summary>
    /// Stream overload of <see cref="GetVolumeInfo(string)"/>: probes an already-open
    /// image (plain or CISO-backed) without throwing on validation errors. The stream
    /// must be readable + seekable and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name of the image (unused; kept for symmetry).</param>
    /// <returns>Volume information including root directory location and disc format.</returns>
    public static VolumeInfo GetVolumeInfo(Stream imageStream, string imageName = "memory") =>
        GetVolumeInfo(imageStream, imageName, null);

    /// <summary>
    /// Stream overload of <see cref="GetVolumeInfo(string, int?)"/>: probes an
    /// already-open image at an optional explicit partition offset. The stream
    /// must be readable + seekable and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name of the image (unused; kept for symmetry).</param>
    /// <param name="skipSectors">Sectors to skip before the XISO filesystem, or <c>null</c> to probe.</param>
    /// <returns>Volume information including root directory location and disc format.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="skipSectors"/> is negative.</exception>
    public static VolumeInfo GetVolumeInfo(Stream imageStream, string imageName, int? skipSectors)
    {
        _ = imageName;
        if (skipSectors is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(skipSectors), skipSectors.Value,
                "Skip sectors must be non-negative.");
        }

        Stream fs = imageStream;
        long fileLength = fs.Length;
        long totalSectors = fileLength / Constants.SectorSize;

        if (fileLength < Constants.HeaderDataLength)
            return new VolumeInfo(false, 0, 0, 0, fileLength, totalSectors);

        Span<byte> buffer = stackalloc byte[Constants.HeaderDataLength];
        long discLseek = 0;
        long headerBase = 0;
        bool isValid = false;

        try
        {
            if (skipSectors.HasValue)
            {
                // Explicit partition offset: only that candidate is valid (same
                // contract as VerifyXiso), so a stray descriptor elsewhere cannot
                // silently win.
                long skip = (long)skipSectors.Value * Constants.SectorSize;
                long probeOffset = Constants.HeaderOffset + skip;
                if (probeOffset + Constants.HeaderDataLength <= fileLength)
                {
                    fs.Seek(probeOffset, SeekOrigin.Begin);
                    ReadExact(fs, buffer);
                    if (buffer.SequenceEqual(HeaderDataBytes.AsSpan()))
                    {
                        discLseek = skip;
                        headerBase = probeOffset;
                        isValid = true;
                    }
                }
            }
            else
            {
                // Same candidate order as FindHeaderBaseForFileTime. Probes past EOF
                // are skipped instead of aborting the search, so a later candidate
                // can still match (e.g. a trimmed XGD3 image whose file is smaller
                // than the XGD2/global candidate offset).
                ReadOnlySpan<long> probes =
                [
                    0, Constants.GlobalLseekOffset, Constants.Xgd3LseekOffset, Constants.Xgd2HybridLseekOffset,
                    Constants.Xgd1LseekOffset
                ];
                foreach (long probe in probes)
                {
                    long probeOffset = Constants.HeaderOffset + probe;
                    if (probeOffset + Constants.HeaderDataLength > fileLength)
                        continue;

                    fs.Seek(probeOffset, SeekOrigin.Begin);
                    try
                    {
                        ReadExact(fs, buffer);
                    }
                    catch
                    {
                        continue;
                    }

                    if (buffer.SequenceEqual(HeaderDataBytes.AsSpan()))
                    {
                        discLseek = probe;
                        headerBase = probeOffset;
                        isValid = true;
                        break;
                    }
                }

                // Rebuilt XISO: descriptor at the very start of the image.
                if (!isValid)
                {
                    fs.Seek(0, SeekOrigin.Begin);
                    try
                    {
                        ReadExact(fs, buffer);
                        if (buffer.SequenceEqual(HeaderDataBytes.AsSpan()))
                        {
                            discLseek = 0;
                            headerBase = 0;
                            isValid = true;
                        }
                    }
                    catch
                    {
                        // No descriptor at offset 0; the image is invalid below.
                    }
                }
            }

            if (!isValid)
                return new VolumeInfo(false, 0, 0, 0, fileLength, totalSectors);

            Span<byte> intBuf = stackalloc byte[4];
            ReadExact(fs, intBuf);
            uint rootDirSector = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);

            ReadExact(fs, intBuf);
            uint rootDirSize = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);

            // The probe already positioned us right after the root fields, so the
            // descriptor FILETIME comes straight off the same read (2.3) — no
            // second open/probe like GetFileTime needs.
            ulong fileTimeRaw = 0;
            try
            {
                Span<byte> timeBuf = stackalloc byte[8];
                ReadExact(fs, timeBuf);
                fileTimeRaw = BinaryPrimitives.ReadUInt64LittleEndian(timeBuf);
            }
            catch (IOException)
            {
                // Truncated descriptor tail: leave the raw value at 0.
            }

            return new VolumeInfo(true, rootDirSector, rootDirSize, discLseek, fileLength, totalSectors)
            {
                CreationTime = FileTimeHelper.FromFileTimeRaw(fileTimeRaw),
                FileTimeRaw = fileTimeRaw,
                // Partition-relative, matching SimpleXisoDrive's VolumeDescriptor.Sector:
                // 32 for every standard layout (the partition shift is reported
                // separately by DiscLseek) and 0 for rebuilt sector-0 images.
                DescriptorSector = (int)((headerBase - discLseek) / Constants.SectorSize),
            };
        }
        catch (IOException)
        {
            return new VolumeInfo(false, 0, 0, 0, fileLength, totalSectors);
        }
    }

    /// <summary>
    /// Reads the raw 64-bit Windows FILETIME stored in an XISO image header.
    /// The FILETIME is at <c>HeaderOffset+20+4+4 (+ discLseek)</c> (8 bytes LE) and counts
    /// 100ns intervals since 1601-01-01 UTC. xdvdfs generates 0; extract-xiso writes
    /// the current time via <see cref="FileTimeHelper.WriteFileTimeNow"/>.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <param name="skipSectors">
    /// Optional number of 2048-byte sectors to skip before the XISO filesystem
    /// (for Redump-style images with a video partition).
    /// </param>
    /// <returns>Raw FILETIME value (little-endian on disk).</returns>
    /// <exception cref="FileNotFoundException">Thrown when the file does not exist.</exception>
    /// <exception cref="XisoFormatException">Thrown when the file is not a valid XISO image.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static ulong GetFileTimeRaw(string isoPath, int? skipSectors = null)
    {
        // OpenImageStream: .cso/.1.cso inputs decompress transparently, matching
        // the sibling GetVolumeInfo/ListDirectory APIs (Todo #47).
        using Stream fs = OpenImageStream(isoPath);
        long headerBase = FindHeaderBaseForFileTime(fs, isoPath, skipSectors);
        Span<byte> buf = stackalloc byte[8];
        fs.Seek(headerBase + Constants.HeaderDataLength + 4 + 4, SeekOrigin.Begin);
        ReadExact(fs, buf);
        return BinaryPrimitives.ReadUInt64LittleEndian(buf);
    }

    /// <summary>
    /// Reads the XISO FILETIME as a <see cref="DateTimeOffset"/> (UTC).
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <param name="skipSectors">Optional skip sectors for Redump images.</param>
    /// <returns>UTC time; raw 0 maps to 1601-01-01.</returns>
    /// <exception cref="FileNotFoundException">Thrown when the file does not exist.</exception>
    /// <exception cref="XisoFormatException">Thrown when the file is not a valid XISO image.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static DateTimeOffset GetFileTime(string isoPath, int? skipSectors = null)
    {
        ulong raw = GetFileTimeRaw(isoPath, skipSectors);
        return FileTimeHelper.FromFileTimeRaw(raw);
    }

    /// <summary>
    /// Block-device overload of <see cref="GetFileTimeRaw(string,int?)"/>.
    /// </summary>
    /// <param name="dev">Block device containing the XISO.</param>
    /// <param name="isoName">Display name for error messages.</param>
    /// <param name="skipSectors">Optional skip sectors.</param>
    /// <returns>Raw FILETIME.</returns>
    public static ulong GetFileTimeRaw(IBlockDevice dev, string isoName = "memory", int? skipSectors = null)
    {
        long headerBase = FindHeaderBaseForFileTime(dev, isoName, skipSectors);
        Span<byte> buf = stackalloc byte[8];
        long off = headerBase + Constants.HeaderDataLength + 4 + 4;
        if (dev.Read(off, buf) != 8)
            throw new IOException("Failed to read FILETIME");
        return BinaryPrimitives.ReadUInt64LittleEndian(buf);
    }

    /// <summary>
    /// Block-device overload of <see cref="GetFileTime(string,int?)"/>.
    /// </summary>
    public static DateTimeOffset GetFileTime(IBlockDevice dev, string isoName = "memory",
        int? skipSectors = null) =>
        FileTimeHelper.FromFileTimeRaw(GetFileTimeRaw(dev, isoName, skipSectors));

    /// <summary>
    /// Overwrites the 8-byte FILETIME header field in an existing XISO image.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file (opened read-write).</param>
    /// <param name="fileTime">Raw FILETIME to write (LE on disk).</param>
    /// <param name="skipSectors">Optional skip sectors for Redump images.</param>
    /// <exception cref="FileNotFoundException">Thrown when the file does not exist.</exception>
    /// <exception cref="XisoFormatException">Thrown when the file is not a valid XISO image.</exception>
    /// <exception cref="IOException">Thrown on I/O errors.</exception>
    public static void SetFileTime(string isoPath, ulong fileTime, int? skipSectors = null)
    {
        // The descriptor field cannot be patched through a compressed container:
        // name the restriction instead of probing compressed bytes for a header
        // (Todo #47). CCI joins CISO here.
        if (XisoImageSource.IsCompressedContainerPath(isoPath) || XisoImageSource.IsCompressedImage(isoPath))
        {
            throw new IOException(
                $"Cannot set the FILETIME of a compressed image: {isoPath}; decompress it first");
        }

        if (StfsSharp.StfsFile.IsContainer(isoPath))
        {
            if (StfsSharp.StfsPackage.IsStfsPackage(isoPath))
            {
                throw new IOException(
                    $"Cannot set the FILETIME of an STFS package in place: {isoPath}; extract it first");
            }

            throw new IOException(
                $"Cannot set the FILETIME of a GOD container in place: {isoPath}; decompress it to ISO first");
        }

        using FileStream fs = new(
            isoPath,
            new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                BufferSize = 256
            });
        long headerBase = FindHeaderBaseForFileTime(fs, isoPath, skipSectors);
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, fileTime);
        fs.Seek(headerBase + Constants.HeaderDataLength + 4 + 4, SeekOrigin.Begin);
        fs.Write(buf);
        fs.Flush();
    }

    /// <summary>
    /// Overwrites the 8-byte FILETIME header field with a <see cref="DateTimeOffset"/> (UTC).
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <param name="dateTime">UTC time to write (offset normalized).</param>
    /// <param name="skipSectors">Optional skip sectors for Redump images.</param>
    public static void SetFileTime(string isoPath, DateTimeOffset dateTime, int? skipSectors = null) =>
        SetFileTime(isoPath, FileTimeHelper.ToFileTimeRaw(dateTime), skipSectors);

    /// <summary>
    /// Probes the header magic at known disc offsets (or the skip offset when provided)
    /// and returns the detected header base (the absolute byte offset of the volume
    /// descriptor), throwing if no valid header is found. Includes the rebuilt
    /// sector-0 layout (descriptor at file offset 0).
    /// Shared by <see cref="GetFileTimeRaw(string,int?)"/> and <see cref="SetFileTime(string,ulong,int?)"/>.
    /// </summary>
    private static long FindHeaderBaseForFileTime(Stream fs, string isoName, int? skipSectors)
    {
        Span<byte> buf = stackalloc byte[Constants.HeaderDataLength];
        if (skipSectors.HasValue)
        {
            if (skipSectors.Value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(skipSectors), skipSectors.Value,
                    "Skip sectors must be non-negative.");
            }

            long discLseek = (long)skipSectors.Value * Constants.SectorSize;
            fs.Seek(Constants.HeaderOffset + discLseek, SeekOrigin.Begin);
            ReadExact(fs, buf);
            if (!buf.SequenceEqual(HeaderDataBytes.AsSpan()))
                throw new XisoFormatException($"Invalid XISO: {isoName} — no header at sector {skipSectors.Value}");
            return Constants.HeaderOffset + discLseek;
        }

        long[] probes =
        [
            0, Constants.GlobalLseekOffset, Constants.Xgd3LseekOffset, Constants.Xgd2HybridLseekOffset,
            Constants.Xgd1LseekOffset
        ];
        foreach (long probe in probes)
        {
            fs.Seek(Constants.HeaderOffset + probe, SeekOrigin.Begin);
            try
            {
                ReadExact(fs, buf);
            }
            catch
            {
                continue;
            }

            if (buf.SequenceEqual(HeaderDataBytes.AsSpan()))
                return Constants.HeaderOffset + probe;
        }

        // Rebuilt XISO: descriptor at the very start of the image.
        if (fs.Length >= Constants.HeaderDataLength)
        {
            fs.Seek(0, SeekOrigin.Begin);
            try
            {
                ReadExact(fs, buf);
                if (buf.SequenceEqual(HeaderDataBytes.AsSpan()))
                    return 0;
            }
            catch
            {
                // Fall through to the invalid-image error.
            }
        }

        throw new XisoFormatException($"Invalid XISO: {isoName}");
    }

    private static long FindHeaderBaseForFileTime(IBlockDevice dev, string isoName, int? skipSectors)
    {
        Span<byte> buf = stackalloc byte[Constants.HeaderDataLength];
        if (skipSectors.HasValue)
        {
            if (skipSectors.Value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(skipSectors), skipSectors.Value,
                    "Skip sectors must be non-negative.");
            }

            long discLseek = (long)skipSectors.Value * Constants.SectorSize;
            if (dev.Read(Constants.HeaderOffset + discLseek, buf) != buf.Length ||
                !buf.SequenceEqual(HeaderDataBytes.AsSpan()))
            {
                throw new XisoFormatException($"Invalid XISO: {isoName} — no header at sector {skipSectors.Value}");
            }

            return Constants.HeaderOffset + discLseek;
        }

        long[] probes =
        [
            0, Constants.GlobalLseekOffset, Constants.Xgd3LseekOffset, Constants.Xgd2HybridLseekOffset,
            Constants.Xgd1LseekOffset
        ];
        foreach (long probe in probes)
        {
            if (dev.Read(Constants.HeaderOffset + probe, buf) != buf.Length) continue;
            if (buf.SequenceEqual(HeaderDataBytes.AsSpan()))
                return Constants.HeaderOffset + probe;
        }

        // Rebuilt XISO: descriptor at the very start of the device.
        if (dev.Read(0, buf) == buf.Length && buf.SequenceEqual(HeaderDataBytes.AsSpan()))
            return 0;

        throw new XisoFormatException($"Invalid XISO: {isoName}");
    }

    /// <summary>
    /// Resolves the absolute byte offset of the volume descriptor for an image
    /// whose partition starts at <paramref name="partitionOffset"/>: the standard
    /// <c>partitionOffset + HeaderOffset</c> candidate (partition sector 32)
    /// first, then the rebuilt sector-0 layout (<paramref name="partitionOffset"/>
    /// itself). Returns <c>false</c> with <paramref name="headerBase"/> set to
    /// <c>-1</c> when neither carries the header magic.
    /// </summary>
    internal static bool TryFindHeaderBase(Stream fs, long partitionOffset, out long headerBase)
    {
        Span<byte> buf = stackalloc byte[Constants.HeaderDataLength];
        long standard = partitionOffset + Constants.HeaderOffset;
        if (standard >= 0 && standard + Constants.HeaderDataLength <= fs.Length)
        {
            fs.Seek(standard, SeekOrigin.Begin);
            ReadExact(fs, buf);
            if (buf.SequenceEqual(HeaderDataBytes.AsSpan()))
            {
                headerBase = standard;
                return true;
            }
        }

        if (partitionOffset >= 0 &&
            partitionOffset + Constants.HeaderDataLength <= fs.Length)
        {
            fs.Seek(partitionOffset, SeekOrigin.Begin);
            ReadExact(fs, buf);
            if (buf.SequenceEqual(HeaderDataBytes.AsSpan()))
            {
                headerBase = partitionOffset;
                return true;
            }
        }

        headerBase = -1;
        return false;
    }

    /// <summary>
    /// Performs a deep integrity audit of an XISO image. Validates the header,
    /// walks the entire directory tree, checks sector bounds, detects cycles,
    /// validates filenames and attributes, and verifies the optimized tag.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file to audit.</param>
    /// <returns>An <see cref="AuditResult"/> describing the outcome.</returns>
    /// <exception cref="FileNotFoundException">Thrown when the file does not exist.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static AuditResult AuditXiso(string isoPath)
    {
        return AuditXiso(isoPath, requireOptimizedTag: true);
    }

    /// <summary>
    /// Performs a deep audit of an XISO image with control over the optimized-tag
    /// requirement. When <paramref name="requireOptimizedTag"/> is <c>false</c> the
    /// audit checks filesystem integrity only: a missing optimized tag is reported
    /// through <see cref="AuditResult.IsOptimized"/> instead of failing the audit,
    /// so raw (unconverted) images audit as valid.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file to audit (plain or <c>.cso</c>).</param>
    /// <param name="requireOptimizedTag">
    /// Whether a missing optimized tag is an audit issue (default <c>true</c>).
    /// </param>
    /// <returns>An <see cref="AuditResult"/> describing the outcome.</returns>
    /// <exception cref="FileNotFoundException">Thrown when the file does not exist.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static AuditResult AuditXiso(string isoPath, bool requireOptimizedTag) =>
        AuditXiso(isoPath, new XisoAuditOptions { RequireOptimizedTag = requireOptimizedTag });

    /// <summary>
    /// Performs a deep audit of an XISO image with explicit
    /// <see cref="XisoAuditOptions"/>. In addition to the structural walk,
    /// setting <see cref="XisoAuditOptions.VerifyData"/> reads every file extent,
    /// reports short/unreadable data, detects sector-extent overlaps and
    /// computes per-file hashes.
    /// </summary>
    public static AuditResult AuditXiso(string isoPath, XisoAuditOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        using IDisposable logScope = XisoLogScope.Begin(options.Log);
        ValidateAuditOptions(options);
        options.CancellationToken.ThrowIfCancellationRequested();
        VolumeInfo volInfo = GetVolumeInfo(isoPath);
        if (!volInfo.IsValid)
        {
            return new AuditResult(false, 0, 0, ["Header magic not found at any known disc offset."]);
        }

        // CISO-aware opener, matching GetVolumeInfo: a plain FileStream would audit
        // compressed bytes as if they were sectors.
        using Stream fs = OpenImageStream(isoPath);

        // Parity with VerifyXiso (extraction) and the block-device audit below:
        // a descriptor whose trailing magic does not match is corrupt even when
        // the leading fields parse, so the path audit must not report it valid.
        if (!HasTrailingHeaderMagic(fs, volInfo))
        {
            return new AuditResult(false, 0, 0, ["Corrupt XISO: trailing header magic not found."]);
        }

        if (volInfo is { RootDirSector: 0, RootDirSize: 0 })
        {
            return AuditEmptyVolume(fs, volInfo.DiscLseek, options);
        }

        return AuditStream(fs, fs.Length, volInfo.RootDirSector, volInfo.RootDirSize, volInfo.DiscLseek,
            options);
    }

    private static void ValidateAuditOptions(XisoAuditOptions options)
    {
        if (!options.VerifyData)
            return;
        HashAlgorithmName algorithm = options.HashAlgorithm;
        if (algorithm != HashAlgorithmName.SHA1 &&
            algorithm != HashAlgorithmName.SHA256 &&
            algorithm != HashAlgorithmName.MD5)
        {
            throw new ArgumentException($"Unsupported audit hash algorithm: {algorithm.Name}",
                nameof(options));
        }
    }

    private static AuditResult AuditEmptyVolume(Stream stream, long discLseek, XisoAuditOptions options)
    {
        bool isOptimized = ProbeOptimizedTag(stream, discLseek, out bool tagReadFailed);
        if (!isOptimized && options.RequireOptimizedTag)
        {
            string issue = tagReadFailed
                ? "Could not read optimized tag (file too short)."
                : "Optimized tag not found at offset 31337.";
            return new AuditResult(false, 0, 0, [issue]) { IsOptimized = false };
        }

        return new AuditResult(true, 0, 0, [])
        {
            IsOptimized = isOptimized,
            DataVerified = options.VerifyData,
            FileHashes = options.VerifyData
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : null,
        };
    }

    /// <summary>
    /// Checks the descriptor's trailing header magic (the second copy of the
    /// header bytes at the end of the 2048-byte volume descriptor). Mirrors the
    /// check inside <see cref="VerifyXiso(Stream,string,int?)"/> so the path
    /// audit rejects the same images extraction does.
    /// </summary>
    private static bool HasTrailingHeaderMagic(Stream fs, VolumeInfo volInfo)
    {
        try
        {
            long headerBase = volInfo.DiscLseek + ((long)volInfo.DescriptorSector * Constants.SectorSize);
            long tailOffset = headerBase + Constants.HeaderDataLength + Constants.SectorOffsetSize +
                              Constants.DirTableSize + Constants.FileTimeSize + Constants.UnusedSize;
            fs.Seek(tailOffset, SeekOrigin.Begin);
            Span<byte> tail = stackalloc byte[Constants.HeaderDataLength];
            ReadExact(fs, tail);
            return tail.SequenceEqual(HeaderDataBytes.AsSpan());
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Probes the optimized tag at offset 31337 (shifted by
    /// <paramref name="discLseek"/> for prepended/offset images) without
    /// affecting audit validity. Returns <c>false</c> when the tag is absent;
    /// <paramref name="readFailed"/> additionally reports a too-short image
    /// (the caller decides whether either is an audit issue).
    /// </summary>
    private static bool ProbeOptimizedTag(Stream stream, long discLseek, out bool readFailed)
    {
        readFailed = false;
        try
        {
            stream.Seek(discLseek + Constants.OptimizedTagOffset, SeekOrigin.Begin);
            Span<byte> tagBuf = stackalloc byte[Constants.OptimizedTagLength];
            ReadExact(stream, tagBuf);
            string tag = Encoding.ASCII.GetString(tagBuf);
            return tag.StartsWith(Constants.OptimizedTag[..Constants.OptimizedTagLengthMin],
                StringComparison.Ordinal);
        }
        catch (IOException)
        {
            readFailed = true;
            return false;
        }
    }

    /// <summary>
    /// Shared deep-audit core: optimized-tag probe, root-bounds check, then the
    /// full <see cref="AuditWalk"/> tree traversal. Callers supply any seekable
    /// read stream (file or <see cref="BlockDeviceStream"/>).
    /// </summary>
    private static AuditResult AuditStream(
        Stream stream, long length, uint rootDirSector, uint rootDirSize, long discLseek, XisoAuditOptions options)
    {
        List<string> issues = new();
        int filesChecked = 0;
        int dirsChecked = 0;
        bool isOptimized = ProbeOptimizedTag(stream, discLseek, out bool tagReadFailed);
        if (!isOptimized && options.RequireOptimizedTag)
        {
            issues.Add(tagReadFailed
                ? "Could not read optimized tag (file too short)."
                : "Optimized tag not found at offset 31337.");
        }

        long rootDirStart = ((long)rootDirSector * Constants.SectorSize) + discLseek;

        if (rootDirStart >= length)
        {
            issues.Add(
                $"Root directory sector {rootDirSector} (offset {rootDirStart}) exceeds file length {length}.");
            return new AuditResult(false, 0, 0, issues) { IsOptimized = isOptimized };
        }

        // Parity with VerifyXiso/extraction: an oversized root table is
        // invalid even when the entries inside it stay readable. Keep walking
        // so a genuinely truncated file still surfaces its bounded I/O error
        // (the documented IOException contract) instead of an invalid result.
        if (rootDirSize > length - rootDirStart)
        {
            issues.Add(
                $"Root directory size {rootDirSize} at offset {rootDirStart} exceeds available space {length - rootDirStart}.");
        }

        HashSet<long> visited = new();
        List<AuditFileExtent> fileExtents = [];
        List<AuditExtent> occupied = [];
        if (rootDirSize > 0)
        {
            occupied.Add(new AuditExtent("/", rootDirSector,
                ((long)rootDirSize + Constants.SectorSize - 1) / Constants.SectorSize));
        }

        AuditWalk(stream, rootDirStart, rootDirStart, rootDirSize, "/", length, discLseek, issues, visited,
            ref filesChecked, ref dirsChecked, options, fileExtents, occupied);

        long bytesChecked = 0;
        Dictionary<string, string>? fileHashes = null;
        if (options.VerifyData)
        {
            fileHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            AuditExtentOverlaps(occupied, issues);
            bytesChecked = AuditVerifyData(stream, fileExtents, options, issues, fileHashes);
        }

        return new AuditResult(issues.Count == 0, filesChecked, dirsChecked, issues)
        {
            IsOptimized = isOptimized,
            DataVerified = options.VerifyData,
            BytesChecked = bytesChecked,
            FileHashes = fileHashes,
        };
    }

    private static void AuditExtentOverlaps(List<AuditExtent> occupied, List<string> issues)
    {
        if (occupied.Count < 2)
        {
            return;
        }

        List<AuditExtent> sorted = occupied
            .OrderBy(static extent => extent.StartSector)
            .ThenBy(static extent => extent.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        AuditExtent previous = sorted[0];
        for (int i = 1; i < sorted.Count; i++)
        {
            AuditExtent current = sorted[i];
            long previousEnd = previous.StartSector + previous.SectorCount;
            if (current.StartSector < previousEnd)
            {
                issues.Add(
                    $"Sector extent overlap: '{previous.Path}' ({previous.StartSector}..{previousEnd - 1}) " +
                    $"overlaps '{current.Path}' ({current.StartSector}..{current.StartSector + current.SectorCount - 1}).");
            }

            if (current.StartSector + current.SectorCount > previousEnd)
            {
                previous = current;
            }
        }
    }

    private static long AuditVerifyData(Stream stream, List<AuditFileExtent> fileExtents, XisoAuditOptions options,
        List<string> issues, Dictionary<string, string> fileHashes)
    {
        options.CancellationToken.ThrowIfCancellationRequested();
        options.Progress?.Report(new ProgressInfo(ProgressInfoType.FileCount, Count: fileExtents.Count));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        long bytesChecked = 0;
        int filesDone = 0;
        try
        {
            foreach (AuditFileExtent extent in fileExtents)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                using IncrementalHash hasher = IncrementalHash.CreateHash(options.HashAlgorithm);
                long remaining = extent.Size;
                long reported = 0;
                bool complete = true;
                if (remaining > 0)
                {
                    try
                    {
                        stream.Seek(extent.ByteOffset, SeekOrigin.Begin);
                        while (remaining > 0)
                        {
                            options.CancellationToken.ThrowIfCancellationRequested();
                            int toRead = (int)Math.Min(buffer.Length, remaining);
                            int read = stream.Read(buffer, 0, toRead);
                            if (read <= 0)
                            {
                                complete = false;
                                issues.Add(
                                    $"File '{extent.Path}' is truncated: expected {extent.Size} bytes, " +
                                    $"read {reported} bytes.");
                                break;
                            }

                            hasher.AppendData(buffer, 0, read);
                            remaining -= read;
                            reported += read;
                            bytesChecked += read;
                            options.Progress?.Report(new ProgressInfo(ProgressInfoType.FileProgress,
                                Count: extent.Size, Path: extent.Path, Size: reported));
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        complete = false;
                        issues.Add($"File '{extent.Path}' could not be read: {ex.Message}");
                    }
                }

                if (complete)
                {
                    byte[] digest = hasher.GetHashAndReset();
                    fileHashes[extent.Path] = Convert.ToHexString(digest).ToLowerInvariant();
                }

                filesDone++;
                options.Progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
                    Count: filesDone, Path: extent.Path, Size: extent.Size));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        options.Progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
        return bytesChecked;
    }

    private static void AuditWalk(
        Stream fs,
        long dirStart,
        long tableStart,
        long tableSize,
        string path,
        long fileLength,
        long discLseek,
        List<string> issues,
        HashSet<long> visited,
        ref int filesChecked,
        ref int dirsChecked,
        XisoAuditOptions options,
        List<AuditFileExtent> fileExtents,
        List<AuditExtent> occupied,
        // Recursion-depth bound (#16 hardening); kept explicit by design.
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
        int depth = 0)
    {
        // Hardening (#16): bound subdirectory nesting — a corrupt subdir cycle
        // reports instead of overflowing the stack. Intra-table AVL depth is
        // bounded by the explicit in-order stack below, so a pathological
        // left-skewed table is audited instead of being rejected as nesting.
        if (depth > Constants.MaxTocDepth)
        {
            issues.Add($"Invalid TOC entry at '{path}': maximum directory depth {Constants.MaxTocDepth} exceeded.");
            return;
        }

        int entriesInTable = 0;
        Span<byte> shortBuf = stackalloc byte[2];
        Span<byte> intBuf = stackalloc byte[4];
        Span<byte> byteBuf = stackalloc byte[1];
        Span<byte> headerRest = stackalloc byte[12];

        List<AuditEntry> pending = [];
        HashSet<string> seenNames = new(StringComparer.OrdinalIgnoreCase);
        List<(long Start, long End)> spans = [];
        long? next = dirStart;

        void FinishTable()
        {
            // Empty-table sentinels (0xFF/0x00 at the table start) are valid
            // regardless of leftover bytes after the sentinel header.
            if (spans.Count > 0)
                AuditTablePadding(fs, tableStart, tableSize, fileLength, path, spans, issues);
        }

        while (true)
        {
            if (next is { } offset)
            {
                next = null;
                if (++entriesInTable > Constants.MaxTocEntriesPerTable)
                {
                    issues.Add(
                        $"Invalid TOC entry at '{path}': too many entries in one directory table (possible corrupt offset chain).");
                    return;
                }

                if (offset >= fileLength || offset >= tableStart + tableSize)
                {
                    issues.Add(
                        $"Directory offset {offset} ({path}) exceeds the directory table (table at {tableStart}, size {tableSize}, image length {fileLength}).");
                    return;
                }

                if (!visited.Add(offset))
                {
                    issues.Add(
                        $"Cycle detected: directory entry at offset {offset} ({path}) was already visited on this path.");
                    return;
                }

                options.CancellationToken.ThrowIfCancellationRequested();
                fs.Seek(offset, SeekOrigin.Begin);

                ReadExact(fs, shortBuf);
                ushort lOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);

                // xdvdfs semantics (mirrors GetFileEntries): 0xFFFF and the all-zero 0x0000
                // sentinel mark an empty directory table only at the table start. Deeper nodes
                // use them as "no left child" markers and must still be processed.
                if (lOffset == Constants.PadShort && offset == tableStart)
                {
                    FinishTable();
                    return;
                }

                if (lOffset == Constants.EmptyDirectorySentinel && offset == tableStart)
                {
                    long peekPos = fs.Position;
                    bool isAllZeros;
                    try
                    {
                        ReadExact(fs, headerRest);
                        isAllZeros = headerRest[0] == 0 && headerRest[1] == 0 && headerRest[2] == 0 &&
                                     headerRest[3] == 0 && headerRest[4] == 0 && headerRest[5] == 0 &&
                                     headerRest[6] == 0 && headerRest[7] == 0 && headerRest[8] == 0 &&
                                     headerRest[9] == 0 && headerRest[10] == 0 && headerRest[11] == 0;
                    }
                    catch
                    {
                        isAllZeros = false;
                    }

                    fs.Seek(peekPos, SeekOrigin.Begin);

                    if (isAllZeros)
                    {
                        FinishTable();
                        return;
                    }
                }

                bool descendLeft = lOffset != 0 && lOffset != Constants.PadShort;
                long leftSeek = 0;
                if (descendLeft)
                {
                    leftSeek = tableStart + ((long)lOffset * Constants.DwordSize);
                    if (leftSeek >= fileLength || leftSeek >= tableStart + tableSize)
                    {
                        issues.Add(
                            $"Left child offset {lOffset} (seek {leftSeek}) exceeds the directory table in {path} (table at {tableStart}, size {tableSize}).");
                        descendLeft = false;
                    }
                }

                fs.Seek(offset + 2, SeekOrigin.Begin);
                ReadExact(fs, shortBuf);
                ushort rOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);

                ReadExact(fs, intBuf);
                uint startSector = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);

                ReadExact(fs, intBuf);
                uint fileSize = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);

                ReadExact(fs, byteBuf);
                byte rawAttributes = byteBuf[0];

                ReadExact(fs, byteBuf);
                byte filenameLength = byteBuf[0];

                byte[] nameBuf = new byte[filenameLength];
                ReadExact(fs, nameBuf);
                string filename = Latin1Encoding.Instance.GetString(nameBuf);
                spans.Add((offset, offset + Constants.FilenameOffset + filenameLength));

                AuditEntry entry = new(rOffset, startSector, fileSize, rawAttributes, filename,
                    filename is "." or "..");

                if (descendLeft)
                {
                    // Audit the left subtree first (in-order); the entry itself is
                    // processed when the descent unwinds.
                    pending.Add(entry);
                    if (pending.Count > Constants.MaxTocStackFrames)
                    {
                        issues.Add(
                            $"Invalid TOC entry at '{path}': intra-table traversal stack exceeded {Constants.MaxTocStackFrames} frames (possible corrupt offset chain).");
                        return;
                    }

                    next = leftSeek;
                    continue;
                }

                AuditParsedEntry(fs, entry, path, fileLength, discLseek, issues, ref filesChecked, ref dirsChecked,
                    depth, options, fileExtents, occupied, seenNames);

                if (rOffset != 0 && rOffset != Constants.PadShort)
                {
                    long rightSeek = tableStart + ((long)rOffset * Constants.DwordSize);
                    if (rightSeek >= fileLength || rightSeek >= tableStart + tableSize)
                    {
                        issues.Add(
                            $"Right child offset {rOffset} (seek {rightSeek}) exceeds the directory table in {path} (table at {tableStart}, size {tableSize}).");
                        return;
                    }

                    next = rightSeek;
                    continue;
                }
            }

            // No new node: process the nearest ancestor whose left subtree is
            // complete, then continue into its right subtree when it has one.
            bool resumed = false;
            while (pending.Count > 0)
            {
                AuditEntry entry = pending[^1];
                pending.RemoveAt(pending.Count - 1);
                AuditParsedEntry(fs, entry, path, fileLength, discLseek, issues, ref filesChecked, ref dirsChecked,
                    depth, options, fileExtents, occupied, seenNames);
                if (entry.Right != 0 && entry.Right != Constants.PadShort)
                {
                    long rightSeek = tableStart + ((long)entry.Right * Constants.DwordSize);
                    if (rightSeek >= fileLength || rightSeek >= tableStart + tableSize)
                    {
                        issues.Add(
                            $"Right child offset {entry.Right} (seek {rightSeek}) exceeds the directory table in {path} (table at {tableStart}, size {tableSize}).");
                        return;
                    }

                    next = rightSeek;
                    resumed = true;
                    break;
                }
            }

            if (!resumed)
            {
                FinishTable();
                return;
            }
        }
    }

    /// <summary>
    /// Reports unreachable directory-table gap/tail bytes that are neither
    /// <c>0x00</c> nor <c>0xFF</c> (the two padding values xdvdfs readers
    /// understand). Only called for tables whose walk completed normally.
    /// </summary>
    private static void AuditTablePadding(Stream fs, long tableStart, long tableSize, long fileLength,
        string path, List<(long Start, long End)> spans, List<string> issues)
    {
        long available = Math.Min(tableSize, fileLength - tableStart);
        if (available <= 0)
            return;

        long tableEnd = tableStart + available;
        List<(long Start, long End)> ordered = spans
            .Select(s => (Start: Math.Max(s.Start, tableStart), End: Math.Min(s.End, tableEnd)))
            .Where(static s => s.End > s.Start)
            .OrderBy(static s => s.Start)
            .ToList();
        long position = tableStart;
        long firstBad = -1;
        long badCount = 0;
        byte[] buffer = new byte[65536];

        void CheckGap(long start, long end)
        {
            if (start >= end)
                return;

            fs.Seek(start, SeekOrigin.Begin);
            long cursor = start;
            while (cursor < end)
            {
                int want = (int)Math.Min(buffer.Length, end - cursor);
                int read = fs.Read(buffer, 0, want);
                if (read <= 0)
                    break;
                for (int i = 0; i < read; i++)
                {
                    if (buffer[i] is not (0x00 or Constants.PadByte))
                    {
                        if (firstBad < 0)
                            firstBad = cursor + i;
                        badCount++;
                    }
                }

                cursor += read;
            }
        }

        foreach ((long start, long end) in ordered)
        {
            if (start > position)
                CheckGap(position, start);
            if (end > position)
                position = end;
        }

        if (position < tableEnd)
            CheckGap(position, tableEnd);

        if (badCount > 0)
        {
            issues.Add(
                $"Directory table at '{path}' has malformed padding: {badCount} byte(s) are not 0x00/0xFF " +
                $"(first at offset {firstBad}).");
        }
    }

    /// <summary>
    /// Applies one parsed directory entry to the audit: reports naming/attribute/
    /// bounds issues, counts files and directories, and audits a subdirectory
    /// table recursively (bounded by <see cref="Constants.MaxTocDepth"/>).
    /// </summary>
    private static void AuditParsedEntry(
        Stream fs,
        AuditEntry entry,
        string path,
        long fileLength,
        long discLseek,
        List<string> issues,
        ref int filesChecked,
        ref int dirsChecked,
        int depth,
        XisoAuditOptions options,
        List<AuditFileExtent> fileExtents,
        List<AuditExtent> occupied,
        HashSet<string> seenNames)
    {
        // Structural "." / ".." records are skipped by every walker (their
        // children are still traversed); real entries with host-unsafe
        // names are reported so repair can sanitize them.
        if (entry.Structural)
        {
            return;
        }

        if (!seenNames.Add(entry.Filename))
        {
            issues.Add($"Duplicate filename '{entry.Filename}' in {path} (names are case-insensitive).");
        }

        if (entry.Filename.Contains('/') || entry.Filename.Contains('\\'))
        {
            issues.Add($"Filename '{entry.Filename}' contains path separator in {path}.");
        }
        else if (XisoEntryNames.IsInvalidEntryName(entry.Filename))
        {
            issues.Add($"Filename '{entry.Filename}' contains invalid character(s) in {path}.");
        }

        long sectorOffset = ((long)entry.StartSector * Constants.SectorSize) + discLseek;
        bool badStart = entry.FileSize > 0 && (sectorOffset < 0 || sectorOffset >= fileLength);
        if (badStart)
        {
            issues.Add(
                $"Sector {entry.StartSector} (offset {sectorOffset}) for '{path}{entry.Filename}' exceeds file length {fileLength}.");
        }

        if ((entry.RawAttributes & Constants.AttributeReservedMask) != 0)
        {
            issues.Add($"Reserved attribute bits set in '{path}{entry.Filename}': 0x{entry.RawAttributes:X2}.");
        }

        byte attributes = Constants.MaskAttributes(entry.RawAttributes);
        if (attributes == 0 && (entry.RawAttributes & Constants.AttributeReservedMask) == 0)
        {
            issues.Add($"Entry '{path}{entry.Filename}' has no valid attribute bits set (0x00).");
        }

        bool isDir = (attributes & Constants.AttributeDir) != 0;

        if (isDir)
        {
            dirsChecked++;

            if (entry.FileSize > 0 && !badStart)
            {
                long endOffset = sectorOffset + entry.FileSize;
                if (endOffset > fileLength)
                {
                    issues.Add(
                        $"Directory '{path}{entry.Filename}' size {entry.FileSize} (ends at {endOffset}) exceeds file length {fileLength}.");
                }

                occupied.Add(new AuditExtent(path + entry.Filename + "/", entry.StartSector,
                    ((long)entry.FileSize + Constants.SectorSize - 1) / Constants.SectorSize));
                AuditWalk(fs, sectorOffset, sectorOffset, entry.FileSize, path + entry.Filename + "/", fileLength,
                    discLseek, issues, new HashSet<long>(), ref filesChecked, ref dirsChecked,
                    options, fileExtents, occupied, depth + 1);
            }
        }
        else
        {
            filesChecked++;
            if (entry.FileSize > 0 && !badStart)
            {
                long endOffset = sectorOffset + entry.FileSize;
                if (endOffset > fileLength)
                {
                    issues.Add(
                        $"File '{path}{entry.Filename}' size {entry.FileSize} (ends at {endOffset}) exceeds file length {fileLength}.");
                }

                string filePath = path + entry.Filename;
                fileExtents.Add(new AuditFileExtent(filePath, sectorOffset, entry.FileSize));
                occupied.Add(new AuditExtent(filePath, entry.StartSector,
                    ((long)entry.FileSize + Constants.SectorSize - 1) / Constants.SectorSize));
            }
        }
    }

    /// <summary>One parsed table entry awaiting in-order audit processing.</summary>
    private readonly record struct AuditEntry(
        ushort Right,
        uint StartSector,
        uint FileSize,
        byte RawAttributes,
        string Filename,
        bool Structural);

    /// <summary>A file extent collected during the audit walk.</summary>
    private sealed record AuditFileExtent(string Path, long ByteOffset, uint Size);

    /// <summary>A sector span used for overlap detection in deep audits.</summary>
    private sealed record AuditExtent(string Path, long StartSector, long SectorCount);

    /// <summary>
    /// Returns the names of all entries in the specified directory within an XISO image,
    /// without recursing into subdirectories.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <param name="internalPath">
    /// Path within the ISO to list (e.g. <c>"/"</c> for root, <c>"/subdir"</c> for a subdirectory).
    /// Use forward slashes as separators.
    /// </param>
    /// <returns>The entry names, or an empty list if the directory is empty.</returns>
    /// <exception cref="FileNotFoundException">Thrown when the file does not exist.</exception>
    /// <exception cref="XisoFormatException">Thrown when the ISO is not a valid XISO image.</exception>
    /// <exception cref="InvalidDataException">Thrown when the path does not exist in the ISO.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static IReadOnlyList<string> ListDirectoryFlat(string isoPath, string internalPath = "/") =>
        ListDirectory(isoPath, internalPath).Select(static e => e.Name).ToArray();

    /// <summary>
    /// Returns metadata about all entries in the specified directory within an XISO image.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <param name="internalPath">
    /// Path within the ISO to list (e.g. <c>"/"</c> for root, <c>"/subdir"</c> for a subdirectory).
    /// Use forward slashes as separators.
    /// </param>
    /// <returns>List of directory entries, or empty if the directory is empty.</returns>
    /// <exception cref="FileNotFoundException">Thrown when the file does not exist.</exception>
    /// <exception cref="XisoFormatException">Thrown when the ISO is not a valid XISO image.</exception>
    /// <exception cref="InvalidDataException">Thrown when the path does not exist in the ISO.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static IReadOnlyList<EntryInfo> ListDirectory(string isoPath, string internalPath = "/") =>
        ListDirectory(isoPath, internalPath, null);

    /// <summary>
    /// Lists a directory at an explicit partition offset (Redump/XGD images
    /// whose XISO filesystem starts after a video partition).
    /// </summary>
    /// <param name="isoPath">Path to the XISO file (plain or container-backed).</param>
    /// <param name="internalPath">Path within the image (<c>"/"</c> for the root).</param>
    /// <param name="skipSectors">Sectors to skip before the XISO filesystem, or <c>null</c> to probe.</param>
    /// <returns>List of directory entries, or empty if the directory is empty.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="skipSectors"/> is negative.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the file does not exist.</exception>
    /// <exception cref="XisoFormatException">Thrown when the ISO is not a valid XISO image.</exception>
    /// <exception cref="InvalidDataException">Thrown when the path does not exist in the ISO.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static IReadOnlyList<EntryInfo> ListDirectory(string isoPath, string internalPath, int? skipSectors)
    {
        using Stream fs = OpenImageStream(isoPath);
        return ListDirectory(fs, isoPath, internalPath, skipSectors);
    }

    /// <summary>
    /// Stream overload of <see cref="ListDirectory(string, string)"/> over an
    /// already-open image (plain or CISO-backed). The stream must be readable +
    /// seekable and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name of the image (used in error messages).</param>
    /// <param name="internalPath">
    /// Path within the ISO to list (e.g. <c>"/"</c> for root, <c>"/subdir"</c> for a subdirectory).
    /// Use forward slashes as separators.
    /// </param>
    /// <returns>List of directory entries, or empty if the directory is empty.</returns>
    /// <exception cref="XisoFormatException">Thrown when the image is not a valid XISO image.</exception>
    /// <exception cref="InvalidDataException">Thrown when the path does not exist in the image.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static IReadOnlyList<EntryInfo> ListDirectory(Stream imageStream, string imageName,
        string internalPath = "/") =>
        ListDirectory(imageStream, imageName, internalPath, null);

    /// <summary>
    /// Stream overload of <see cref="ListDirectory(string, string, int?)"/>: lists
    /// a directory at an explicit partition offset over an already-open image.
    /// The stream must be readable + seekable and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name of the image (used in error messages).</param>
    /// <param name="internalPath">Path within the image (<c>"/"</c> for the root).</param>
    /// <param name="skipSectors">Sectors to skip before the XISO filesystem, or <c>null</c> to probe.</param>
    /// <returns>List of directory entries, or empty if the directory is empty.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="skipSectors"/> is negative.</exception>
    /// <exception cref="XisoFormatException">Thrown when the image is not a valid XISO image.</exception>
    /// <exception cref="InvalidDataException">Thrown when the path does not exist in the image.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static IReadOnlyList<EntryInfo> ListDirectory(Stream imageStream, string imageName,
        string internalPath, int? skipSectors)
    {
        Stream fs = imageStream;
        string isoPath = imageName;
        VolumeInfo volInfo = GetVolumeInfo(fs, imageName, skipSectors);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {isoPath}");

        if (volInfo is { RootDirSector: 0, RootDirSize: 0 })
            return Array.Empty<EntryInfo>();

        long dirStart = ((long)volInfo.RootDirSector * Constants.SectorSize) + volInfo.DiscLseek;
        long tableSize = volInfo.RootDirSize;

        // Navigate to the target directory if not root. Raw entries carry the
        // directory table size (the public EntryInfo zeroes it out), so each
        // descent keeps a table bound for the next listing walk.
        if (!string.Equals(internalPath, "/", StringComparison.Ordinal))
        {
            string[] segments = internalPath.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach (string segment in segments)
            {
                (string Name, bool IsDir, uint Sector, uint Size) match =
                    ReadRawEntries(fs, dirStart, tableSize, internalPath).FirstOrDefault(e =>
                        e.IsDir && string.Equals(e.Name, segment, StringComparison.OrdinalIgnoreCase));

                if (match.Name == null)
                    throw XisoPathErrors.NotFound(internalPath);

                dirStart = ((long)match.Sector * Constants.SectorSize) + volInfo.DiscLseek;
                tableSize = match.Size;
            }
        }

        return ReadDirectoryEntries(fs, dirStart, tableSize, internalPath);
    }

    /// <summary>
    /// Returns metadata about a specific file or directory entry within an XISO image.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <param name="internalPath">Path within the ISO (e.g. <c>"/subdir/file.xbe"</c>).</param>
    /// <returns>Entry information, or <c>null</c> if the path does not exist.</returns>
    /// <exception cref="FileNotFoundException">Thrown when the file does not exist.</exception>
    /// <exception cref="InvalidDataException">Thrown when the ISO is invalid.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static EntryInfo? GetEntryInfo(string isoPath, string internalPath)
    {
        using Stream fs = OpenImageStream(isoPath);
        return GetEntryInfo(fs, isoPath, internalPath);
    }

    /// <summary>
    /// Non-throwing path lookup variant of <see cref="GetEntryInfo(string, string)"/>:
    /// returns <c>true</c> when the internal path exists and places its metadata in
    /// <paramref name="entry"/>; a missing path returns <c>false</c> with
    /// <paramref name="entry"/> <c>null</c>.
    /// </summary>
    public static bool TryGetEntryInfo(string isoPath, string internalPath, out EntryInfo? entry)
    {
        entry = GetEntryInfo(isoPath, internalPath);
        return entry is not null;
    }

    /// <summary>Stream overload of <see cref="TryGetEntryInfo(string, string, out EntryInfo?)"/>.</summary>
    public static bool TryGetEntryInfo(Stream imageStream, string imageName, string internalPath,
        out EntryInfo? entry)
    {
        entry = GetEntryInfo(imageStream, imageName, internalPath);
        return entry is not null;
    }

    /// <summary>
    /// Stream overload of <see cref="GetEntryInfo(string, string)"/> over an
    /// already-open image (plain or CISO-backed). The stream must be readable +
    /// seekable and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name of the image (used in error messages).</param>
    /// <param name="internalPath">Path within the image (e.g. <c>"/subdir/file.xbe"</c>).</param>
    /// <returns>Entry information, or <c>null</c> if the path does not exist.</returns>
    /// <exception cref="InvalidDataException">Thrown when the image is invalid.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static EntryInfo? GetEntryInfo(Stream imageStream, string imageName, string internalPath) =>
        GetEntryInfo(imageStream, imageName, internalPath, null);

    internal static EntryInfo? GetEntryInfo(Stream imageStream, string imageName, string internalPath,
        int? skipSectors)
    {
        if (string.IsNullOrEmpty(internalPath) || string.Equals(internalPath, "/", StringComparison.Ordinal))
            return null;

        string[] segments = internalPath.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return null;

        string dirPath = segments.Length > 1
            ? "/" + string.Join("/", segments[..^1])
            : "/";

        string entryName = segments[^1];

        IReadOnlyList<EntryInfo> entries;
        try
        {
            entries = ListDirectory(imageStream, imageName, dirPath, skipSectors);
        }
        catch (InvalidDataException)
        {
            // An intermediate component is missing or is a file; the documented
            // contract for GetEntryInfo is a null result, not a throw.
            return null;
        }

        return entries.FirstOrDefault(e =>
            string.Equals(e.Name, entryName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Returns the explicit sector layout of an XISO image (xdvdfs #49): every file
    /// and directory table mapped to its sector range, plus merged allocated ranges
    /// and the free gaps between them. All sectors are partition-relative (the same
    /// numbering as <see cref="EntryInfo.StartSector"/>); the free ranges are the
    /// allocator input for in-place patching (TODO #5).
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <returns>
    /// A <see cref="SectorLayout"/> with per-file/table extents sorted by start
    /// sector, merged used ranges (volume header + tables + file data), free gaps
    /// tiling <c>[0, TotalSectors)</c>, and the partition sector count.
    /// </returns>
    /// <exception cref="FileNotFoundException">Thrown when the file does not exist.</exception>
    /// <exception cref="XisoFormatException">
    /// Thrown when the ISO is not a valid XISO image, or when an entry's extent
    /// points outside the image or the tables form a cycle (TODO #16 hardening).
    /// </exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static SectorLayout GetSectorLayout(string isoPath) => GetSectorLayout(isoPath, null);

    /// <summary>
    /// Returns the explicit sector layout at an explicit partition offset
    /// (Redump/XGD images whose XISO filesystem starts after a video partition).
    /// </summary>
    /// <param name="isoPath">Path to the XISO file (plain or container-backed).</param>
    /// <param name="skipSectors">Sectors to skip before the XISO filesystem, or <c>null</c> to probe.</param>
    /// <returns>The image's per-entry and free/used sector layout.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="skipSectors"/> is negative.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the file does not exist.</exception>
    /// <exception cref="XisoFormatException">
    /// Thrown when the ISO is not a valid XISO image, or when an entry's extent
    /// points outside the image or the tables form a cycle.
    /// </exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static SectorLayout GetSectorLayout(string isoPath, int? skipSectors)
    {
        // BUG-LIB-037: same CISO-aware routing as GetVolumeInfo above.
        using Stream fs = OpenImageStream(isoPath);
        return GetSectorLayoutCore(fs, isoPath, skipSectors);
    }

    /// <summary>
    /// Returns the sector layout for an already-open image stream. The stream
    /// must be readable and seekable and remains open.
    /// </summary>
    /// <param name="imageStream">Open logical image stream.</param>
    /// <param name="imageName">Display name used in validation errors.</param>
    /// <param name="skipSectors">Sectors to skip before the XISO filesystem, or <c>null</c> to probe.</param>
    /// <returns>The image's per-entry and free/used sector layout.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="imageStream"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException"><paramref name="imageStream"/> is not readable and seekable.</exception>
    public static SectorLayout GetSectorLayout(Stream imageStream, string imageName, int? skipSectors = null)
    {
        ArgumentNullException.ThrowIfNull(imageStream);
        if (!imageStream.CanRead || !imageStream.CanSeek)
            throw new ArgumentException("Image stream must be readable and seekable.", nameof(imageStream));
        return GetSectorLayoutCore(imageStream, imageName, skipSectors);
    }

    /// <summary>
    /// Returns the sector layout for an <see cref="IBlockDevice"/>-backed image.
    /// The device remains open.
    /// </summary>
    /// <param name="device">Readable block device.</param>
    /// <param name="imageName">Display name used in validation errors.</param>
    /// <param name="skipSectors">Sectors to skip before the XISO filesystem, or <c>null</c> to probe.</param>
    /// <returns>The image's per-entry and free/used sector layout.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="device"/> is <c>null</c>.</exception>
    public static SectorLayout GetSectorLayout(IBlockDevice device, string imageName, int? skipSectors = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        using BlockDeviceStream stream = new(device, leaveOpen: true);
        return GetSectorLayoutCore(stream, imageName, skipSectors);
    }

    private static SectorLayout GetSectorLayoutCore(Stream fs, string isoName, int? skipSectors)
    {
        VolumeInfo volInfo = GetVolumeInfo(fs, isoName, skipSectors);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {isoName}");

        long fileLength = fs.Length;
        long discLseek = volInfo.DiscLseek;
        long totalSectors = (fileLength - discLseek) / Constants.SectorSize;

        // Partition-relative sector of the volume descriptor: 32 for standard
        // layouts, 0 for rebuilt sector-0 images. (DescriptorSector is only -1
        // when the image is invalid, which was rejected above.)
        uint headerSector = (uint)volInfo.DescriptorSector;
        List<SectorRange> used = new() { new SectorRange(headerSector, 1) };
        List<FileSectorExtent> entries = new();

        // In-place patching must never allocate over the format's fixed system
        // areas: the optimized tag at partition sector 15 and the ISO9660
        // descriptor pair at sectors 16-17 (mirroring the sectors
        // XisoRanges.GetXisoRanges preserves for the rewrite path).
        used.Add(new SectorRange(Constants.OptimizedTagOffset / Constants.SectorSize, 1));
        used.Add(new SectorRange(16, 2));

        // The second descriptor sector carries the layout-tool signature in
        // some patched images; preserve it too when present.
        long secondDescriptor = discLseek + (((long)headerSector + 1) * Constants.SectorSize);
        if (headerSector != uint.MaxValue && secondDescriptor + 24 <= fileLength)
        {
            try
            {
                fs.Seek(secondDescriptor, SeekOrigin.Begin);
                Span<byte> magic = stackalloc byte[24];
                ReadExact(fs, magic);
                if (magic.SequenceEqual("XBOX_DVD_LAYOUT_TOOL_SIG"u8))
                    used.Add(new SectorRange(headerSector + 1, 1));
            }
            catch (IOException)
            {
                // Unreadable second sector: nothing extra to reserve.
            }
        }

        // Header-only (no files) volume: the system-area reservations above
        // still apply, so the free ranges stay safe for in-place patching.
        if (volInfo is { RootDirSector: 0, RootDirSize: 0 })
        {
            IReadOnlyList<SectorRange> merged = MergeSectorRanges(used, totalSectors);
            return new SectorLayout(volInfo, Array.Empty<FileSectorExtent>(), merged,
                ComplementSectorRanges(merged, totalSectors), totalSectors);
        }

        // Iterative preorder walk over directory tables. ReadDirectoryEntries is
        // cycle-safe within one table (TODO #16); the visited set + depth cap here
        // bound the cross-table walk (a corrupt subdir pointing back at an ancestor).
        HashSet<long> visitedTables = new();
        Stack<(long TableStart, uint TableSize, string DirPath, int Depth)> stack = new();
        stack.Push((((long)volInfo.RootDirSector * Constants.SectorSize) + discLseek,
            volInfo.RootDirSize, "/", 0));

        while (stack.Count > 0)
        {
            (long tableStart, uint tableSize, string dirPath, int depth) = stack.Pop();
            if (depth > Constants.MaxTocDepth)
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{dirPath}': maximum directory depth {Constants.MaxTocDepth} " +
                    "exceeded (possible directory cycle).");
            }

            if (!visitedTables.Add(tableStart))
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{dirPath}': directory cycle detected — table at offset " +
                    $"{tableStart} was already visited.");
            }

            CheckTableBounds(fs, fileLength, tableStart, tableSize, dirPath);

            uint tableSector = (uint)((tableStart - discLseek) / Constants.SectorSize);
            // ulong math: uint addition wraps for a table/extent near 4 GiB and
            // would silently drop the range from the allocation map.
            uint tableSectorCount = (uint)(((ulong)tableSize + Constants.SectorSize - 1) / Constants.SectorSize);
            entries.Add(new FileSectorExtent(dirPath, true, tableSector, tableSectorCount, tableSize));
            if (tableSectorCount > 0)
                used.Add(new SectorRange(tableSector, tableSectorCount));

            if (tableSize == 0)
                continue;

            foreach ((string name, bool isDir, uint sector, uint size) in
                     ReadRawEntries(fs, tableStart, tableSize, dirPath))
            {
                string entryPath = dirPath.Equals("/", StringComparison.Ordinal)
                    ? "/" + name
                    : dirPath + "/" + name;
                if (isDir)
                {
                    long subStart = ((long)sector * Constants.SectorSize) + discLseek;
                    CheckTableBounds(fs, fileLength, subStart, size, entryPath);
                    stack.Push((subStart, size, entryPath, depth + 1));
                }
                else
                {
                    EntryInfo entry = new(name, false, sector, size, 0, 0, 0);
                    CheckFileBounds(fs, fileLength, discLseek, entry, entryPath);
                    uint sectorCount = size == 0
                        ? 0u
                        : (uint)(((ulong)size + Constants.SectorSize - 1) / Constants.SectorSize);
                    entries.Add(new FileSectorExtent(entryPath, false, sector, sectorCount, size));
                    if (sectorCount > 0)
                        used.Add(new SectorRange(sector, sectorCount));
                }
            }
        }

        entries.Sort(static (a, b) =>
        {
            int c = a.StartSector.CompareTo(b.StartSector);
            return c != 0 ? c : string.CompareOrdinal(a.Path, b.Path);
        });

        IReadOnlyList<SectorRange> usedRanges = MergeSectorRanges(used, totalSectors);
        IReadOnlyList<SectorRange> freeRanges = ComplementSectorRanges(usedRanges, totalSectors);
        return new SectorLayout(volInfo, entries, usedRanges, freeRanges, totalSectors);
    }

    /// <summary>
    /// Reads one directory table's raw entries — like <see cref="ReadDirectoryEntries"/>
    /// but keeping the on-disk data size for directories (which <c>EntryInfo</c>
    /// zeroes out). Same traversal, sentinel, and hardening rules; keep in sync.
    /// </summary>
    private static List<(string Name, bool IsDir, uint Sector, uint Size)> ReadRawEntries(
        Stream fs, long dirStart, long tableSize, string contextPath)
    {
        List<(string Name, bool IsDir, uint Sector, uint Size)> raw = new();
        // A zero-size directory entry is a real-world xdvdfs quirk (an empty
        // directory with no table on disk); it lists as empty rather than
        // failing the bound check below.
        if (tableSize <= 0)
            return raw;

        Stack<long> stack = new();
        stack.Push(0);

        // Hardening (#16): same bounds as ReadDirectoryEntries — visited set plus
        // per-table entry cap so a corrupt cycle fails fast with a named error.
        HashSet<long> visited = new();

        Span<byte> shortBuf = stackalloc byte[2];
        Span<byte> intBuf = stackalloc byte[4];
        Span<byte> byteBuf = stackalloc byte[1];
        Span<byte> headerRest = stackalloc byte[12];

        while (stack.Count > 0)
        {
            long offset = stack.Pop();
            long absOffset = dirStart + offset;
            if (absOffset < dirStart || absOffset >= fs.Length || absOffset >= dirStart + tableSize)
            {
                string where = absOffset < 0 || absOffset >= fs.Length
                    ? "outside the image"
                    : "outside the directory table";
                throw new XisoFormatException(
                    $"invalid TOC entry at '{contextPath}': child offset {offset} (seek {absOffset}) " +
                    $"points {where} (table at {dirStart}, size {tableSize}, image length {fs.Length}).");
            }

            if (!visited.Add(absOffset))
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{contextPath}': directory cycle detected — entry at offset {absOffset} was already visited.");
            }

            if (visited.Count > Constants.MaxTocEntriesPerTable)
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{contextPath}': too many entries in one directory table " +
                    $"(>{Constants.MaxTocEntriesPerTable}, possible corrupt offset chain).");
            }

            fs.Seek(absOffset, SeekOrigin.Begin);

            // SEC-01/TEST-01 (XboxKit #4 analogue): the entry header and name must
            // fit inside both the directory table and the image. A truncated table
            // must fail with a named TOC error instead of reading adjacent file
            // data or surfacing a bare end-of-stream from the ushort reader.
            if (offset > tableSize - Constants.FilenameOffset)
            {
                throw new IOException(
                    $"invalid TOC entry at '{contextPath}': entry header at offset {offset} exceeds directory table size {tableSize}.");
            }

            if (absOffset > fs.Length - Constants.FilenameOffset)
            {
                throw new IOException(
                    $"invalid TOC entry at '{contextPath}': entry header at offset {offset} (seek {absOffset}) points outside the image (length {fs.Length}).");
            }

            ReadExact(fs, shortBuf);
            ushort lOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);

            // Empty-directory sentinels (0xFF- or 0x00-filled table), as in ReadDirectoryEntries.
            if (lOffset == Constants.PadShort && offset == 0)
                continue;

            if (lOffset == Constants.EmptyDirectorySentinel && offset == 0)
            {
                long peekPos = fs.Position;
                bool isAllZeros;
                try
                {
                    ReadExact(fs, headerRest);
                    isAllZeros = headerRest[0] == 0 && headerRest[1] == 0 && headerRest[2] == 0 &&
                                 headerRest[3] == 0 && headerRest[4] == 0 && headerRest[5] == 0 &&
                                 headerRest[6] == 0 && headerRest[7] == 0 && headerRest[8] == 0 &&
                                 headerRest[9] == 0 && headerRest[10] == 0 && headerRest[11] == 0;
                }
                catch
                {
                    isAllZeros = false;
                }

                fs.Seek(peekPos, SeekOrigin.Begin);

                if (isAllZeros)
                    continue;
            }

            ReadExact(fs, shortBuf);
            ushort rOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);

            ReadExact(fs, intBuf);
            uint startSector = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);

            ReadExact(fs, intBuf);
            uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);

            ReadExact(fs, byteBuf);
            byte attributes = Constants.MaskAttributes(byteBuf[0]);

            ReadExact(fs, byteBuf);
            byte filenameLength = byteBuf[0];

            if (offset > tableSize - Constants.FilenameOffset - filenameLength)
            {
                throw new IOException(
                    $"invalid TOC entry at '{contextPath}': filename at offset {offset} (length {filenameLength}) exceeds directory table size {tableSize}.");
            }

            if (absOffset > fs.Length - Constants.FilenameOffset - filenameLength)
            {
                throw new IOException(
                    $"invalid TOC entry at '{contextPath}': filename at offset {offset} (length {filenameLength}) points outside the image (length {fs.Length}).");
            }

            byte[] nameBuf = new byte[filenameLength];
            ReadExact(fs, nameBuf);
            string filename = Latin1Encoding.Instance.GetString(nameBuf);

            if (string.Equals(filename, ".", StringComparison.Ordinal) ||
                string.Equals(filename, "..", StringComparison.Ordinal))
            {
                if (rOffset != 0 && rOffset != Constants.PadShort)
                    stack.Push((long)rOffset * Constants.DwordSize);
                if (lOffset != 0 && lOffset != Constants.PadShort)
                    stack.Push((long)lOffset * Constants.DwordSize);
                continue;
            }

            raw.Add((filename, (attributes & Constants.AttributeDir) != 0, startSector, dataSize));

            if (rOffset != 0 && rOffset != Constants.PadShort)
                stack.Push((long)rOffset * Constants.DwordSize);

            if (lOffset != 0 && lOffset != Constants.PadShort)
                stack.Push((long)lOffset * Constants.DwordSize);
        }

        return raw;
    }

    private static void CheckTableBounds(Stream fs, long fileLength, long tableStart, uint tableSize,
        string dirPath)
    {
        _ = fs;
        if (tableStart < 0 || tableStart >= fileLength ||
            tableSize > (ulong)fileLength || tableStart > fileLength - tableSize)
        {
            throw new XisoFormatException(
                $"invalid TOC entry at '{dirPath}': directory table at offset {tableStart} " +
                $"(size {tableSize}) points outside the image (length {fileLength}).");
        }
    }

    private static void CheckFileBounds(Stream fs, long fileLength, long discLseek, EntryInfo entry,
        string entryPath)
    {
        _ = fs;
        if (entry.FileSize == 0)
            return;
        long dataStart = discLseek + ((long)entry.StartSector * Constants.SectorSize);
        long dataEnd = dataStart + entry.FileSize;
        if (dataStart < 0 || dataEnd > fileLength)
        {
            throw new XisoFormatException(
                $"invalid TOC entry at '{entryPath}': file extent at sector {entry.StartSector} " +
                $"(size {entry.FileSize}) points outside the image (length {fileLength}).");
        }
    }

    private static IReadOnlyList<SectorRange> MergeSectorRanges(List<SectorRange> used, long totalSectors)
    {
        List<SectorRange> clamped = new(used.Count);
        foreach (SectorRange r in used)
        {
            if (r.SectorCount == 0 || r.StartSector >= totalSectors)
                continue;
            long count = Math.Min(r.SectorCount, totalSectors - r.StartSector);
            clamped.Add(r with { SectorCount = (uint)count });
        }

        clamped.Sort(static (a, b) => a.StartSector.CompareTo(b.StartSector));
        List<SectorRange> merged = new(clamped.Count);
        foreach (SectorRange r in clamped)
        {
            if (merged.Count > 0)
            {
                SectorRange last = merged[^1];
                long lastEnd = (long)last.StartSector + last.SectorCount;
                if (r.StartSector <= lastEnd)
                {
                    long end = Math.Max(lastEnd, (long)r.StartSector + r.SectorCount);
                    merged[^1] = last with { SectorCount = (uint)(end - last.StartSector) };
                    continue;
                }
            }

            merged.Add(r);
        }

        return merged;
    }

    private static IReadOnlyList<SectorRange> ComplementSectorRanges(IReadOnlyList<SectorRange> used,
        long totalSectors)
    {
        List<SectorRange> free = new();
        long cursor = 0;
        foreach (SectorRange r in used)
        {
            if (r.StartSector > cursor)
                free.Add(new SectorRange((uint)cursor, (uint)(r.StartSector - cursor)));
            cursor = Math.Max(cursor, (long)r.StartSector + r.SectorCount);
        }

        if (cursor < totalSectors)
            free.Add(new SectorRange((uint)cursor, (uint)(totalSectors - cursor)));
        return free;
    }

    /// <summary>
    /// Copies a single file or directory from an XISO image to the local filesystem.
    /// If the path points to a file, it is extracted to <paramref name="destPath"/>.
    /// If the path points to a directory, all its contents are recursively extracted.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <param name="internalPath">Path within the ISO (e.g. <c>"/subdir/file.xbe"</c>).</param>
    /// <param name="destPath">Destination path on the local filesystem.</param>
    /// <param name="options">
    /// Optional resume options; when <see cref="UnpackOptions.SkipExisting"/> is set,
    /// destinations already holding a same-size file are left untouched and logged as
    /// <c>skip: &lt;path&gt;</c> (TODO #13, xdvdfs #190).
    /// </param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="progress">
    /// Optional structured progress channel; receives a per-chunk
    /// <see cref="ProgressInfoType.FileProgress"/> event for each file copied.
    /// </param>
    /// <exception cref="FileNotFoundException">Thrown when the ISO file does not exist.</exception>
    /// <exception cref="InvalidDataException">Thrown when the internal path does not exist.</exception>
    /// <exception cref="ExtractFileException">
    /// Thrown naming the entry, its sector, and expected vs actual bytes on
    /// destination or data failures (TODO #9, xdvdfs #187); under
    /// <see cref="UnpackOptions.ContinueOnError"/> a directory copy collects
    /// per-file failures and throws the <see cref="ExtractError.ErrExtractFailed"/>
    /// summary instead.
    /// </exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static void CopyOut(string isoPath, string internalPath, string destPath,
        UnpackOptions? options = null, CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null, XisoLogOptions? log = null)
    {
        using Stream fs = OpenImageStream(isoPath);
        CopyOut(fs, isoPath, internalPath, destPath, options, cancellationToken, progress, log);
    }

    /// <summary>
    /// Stream overload of
    /// <see cref="CopyOut(string, string, string, UnpackOptions?, CancellationToken, IProgress{ProgressInfo}?, XisoLogOptions?)"/>
    /// over an already-open image (plain or CISO-backed). The stream must be
    /// readable + seekable and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name of the image (used in error messages).</param>
    /// <param name="internalPath">Source path within the image.</param>
    /// <param name="destPath">Destination path on the local filesystem.</param>
    /// <param name="options">Optional resume options (see <see cref="UnpackOptions"/>).</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <exception cref="InvalidDataException">Thrown when the internal path does not exist.</exception>
    /// <exception cref="ExtractFileException">
    /// Thrown naming the entry, its sector, and expected vs actual bytes on
    /// destination or data failures.
    /// </exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static void CopyOut(Stream imageStream, string imageName, string internalPath, string destPath,
        UnpackOptions? options = null, CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log ?? options?.Log);
        cancellationToken.ThrowIfCancellationRequested();
        string isoPath = imageName;
        Stream fs = imageStream;
        VolumeInfo volInfo = GetVolumeInfo(fs);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {isoPath}");

        if (string.Equals(internalPath, "/", StringComparison.Ordinal))
        {
            CopyOutDirectory(fs, isoPath, "/", destPath, volInfo, options, cancellationToken, progress: progress);
            options?.ThrowIfFailed(isoPath);
            return;
        }

        EntryInfo? entry = GetEntryInfo(fs, isoPath, internalPath);
        if (entry == null)
            throw XisoPathErrors.NotFound(internalPath, $"Path not found in XISO: {internalPath}");

        if (entry.IsDirectory)
        {
            CopyOutDirectory(fs, isoPath, internalPath, destPath, volInfo, options, cancellationToken,
                progress: progress);
            options?.ThrowIfFailed(isoPath);
        }
        else
        {
            CopyOutFile(fs, entry, internalPath, destPath, volInfo, options, cancellationToken,
                progress: progress);
        }
    }

    /// <summary>
    /// Copies a host file or directory into an XISO image: replaces the entry
    /// at <paramref name="internalPath"/> when it exists, or adds it as a new
    /// file/directory when only its parent directory exists (TODO #5, xdvdfs
    /// #165). Host directories are merged recursively (existing files replaced,
    /// new files and directories added). The image is modified in place; a
    /// <c>.old</c> backup of the pre-patch image is written first unless
    /// <paramref name="createBackup"/> is false.
    /// </summary>
    /// <param name="isoPath">Path to the XISO image (modified in place).</param>
    /// <param name="hostFile">Host file or directory whose contents become the new content.</param>
    /// <param name="internalPath">
    /// Destination path inside the image (e.g. <c>/dir/file.bin</c> or
    /// <c>/dir</c>); case-insensitive, <c>/</c>-separated.
    /// </param>
    /// <param name="createBackup">Write a <c>.old</c> backup first (default true).</param>
    /// <exception cref="FileNotFoundException">The host path does not exist.</exception>
    /// <exception cref="XisoFormatException">The image is not a valid XISO.</exception>
    /// <exception cref="InvalidDataException">
    /// The internal path is malformed, a parent is missing, a target type
    /// conflicts, a host name is invalid/colliding, or the data/tables do not
    /// fit in free space.
    /// </exception>
    /// <exception cref="IOException">Thrown on read/write errors.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static void CopyIn(string isoPath, string hostFile, string internalPath,
        bool createBackup = true, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        XisoPatcher.CopyIntoImage(isoPath, hostFile, internalPath, createBackup);
    }

    /// <summary>
    /// Copies a host file or directory into an XISO image with explicit patch
    /// options (backup, grow, dry-run, symlink policy, cancellation, progress,
    /// per-operation logging). See
    /// <see cref="XisoPatcher.CopyIntoImage(string,string,string,XisoPatchOptions)"/>.
    /// </summary>
    public static void CopyIn(string isoPath, string hostFile, string internalPath,
        XisoPatchOptions options) =>
        XisoPatcher.CopyIntoImage(isoPath, hostFile, internalPath, options);

    /// <summary>
    /// Copies a file or directory from an <see cref="ISourceFilesystem"/> into
    /// an XISO image path.
    /// </summary>
    public static void CopyIn(string isoPath, ISourceFilesystem sourceFilesystem, string sourcePath,
        string internalPath, XisoPatchOptions? options = null) =>
        XisoPatcher.CopyIntoImage(isoPath, sourceFilesystem, sourcePath, internalPath, options);

    /// <summary>
    /// Copies a single file from a caller-supplied stream into an XISO image path.
    /// </summary>
    public static void CopyIn(string isoPath, Stream sourceStream, string internalPath,
        XisoPatchOptions? options = null) =>
        XisoPatcher.CopyIntoImage(isoPath, sourceStream, internalPath, options);

    /// <summary>
    /// Repairs the class-C issues of an XISO image in place (TODO #26, Phase 1;
    /// facade over <see cref="XisoRepairer.RepairInPlace"/>): reserved attribute
    /// bits, a missing optimized tag, and path separators in filenames.
    /// The image is modified in place; a <c>.old</c> backup of the pre-repair
    /// image is written first unless <paramref name="createBackup"/> is false.
    /// Truncation, structural, and refused classes are reported, never patched.
    /// </summary>
    /// <param name="isoPath">Path to the XISO image (modified in place).</param>
    /// <param name="createBackup">Write a <c>.old</c> backup first (default true).</param>
    /// <param name="dryRun">Preview the fixes without changing anything (default false).</param>
    /// <returns>
    /// The applied (or would-be) fixes plus the post-repair audit issues.
    /// </returns>
    /// <exception cref="FileNotFoundException">The image file does not exist.</exception>
    /// <exception cref="XisoFormatException">The image is not a valid XISO.</exception>
    /// <exception cref="InvalidDataException">
    /// The image is a CISO/CCI container or a split part; neither is patch-stable.
    /// </exception>
    /// <exception cref="IOException">Thrown on read/write errors.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    /// <param name="progress">Optional structured progress channel for applied/previewed fixes.</param>
    /// <param name="cancellationToken">Cancels collection, patching and re-auditing.</param>
    public static RepairResult Repair(string isoPath, bool createBackup = true, bool dryRun = false,
        XisoLogOptions? log = null, IProgress<ProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        return XisoRepairer.RepairInPlace(isoPath, createBackup, dryRun, progress, cancellationToken);
    }

    /// <summary>
    /// Rebuilds a readable image from a corrupt one (TODO #26, Phase 2;
    /// facade over <see cref="XisoSalvager.Salvage"/>): carries every entry
    /// reachable without tripping a truncation or structural gate and repacks
    /// them through the <c>CreateXiso</c> pipeline into a fresh plain
    /// <c>.iso</c>. The source is only read, never modified; CISO/CCI input is
    /// allowed (reads go through the decompressed view).
    /// </summary>
    /// <param name="sourcePath">Path of the corrupt image (plain, CISO or CCI).</param>
    /// <param name="outputPath">
    /// Destination for the rebuilt image (<c>null</c> = same directory,
    /// source stem plus <c>.salvaged.iso</c>). An existing file is
    /// overwritten; a missing parent directory is created.
    /// </param>
    /// <returns>Carried paths, dropped lines, output path, and re-audit issues.</returns>
    /// <exception cref="FileNotFoundException">The source file does not exist.</exception>
    /// <exception cref="XisoFormatException">
    /// Not a valid XISO image, or the tree root itself is unreachable.
    /// </exception>
    /// <exception cref="IOException">Thrown on read/write errors.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    /// <param name="progress">Optional structured progress channel for salvage and repack operations.</param>
    /// <param name="cancellationToken">Cancels walking, staging, repacking and re-auditing.</param>
    public static SalvageResult Salvage(string sourcePath, string? outputPath = null,
        XisoLogOptions? log = null, IProgress<ProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        return XisoSalvager.Salvage(sourcePath, outputPath, progress, cancellationToken);
    }

    /// <summary>
    /// Splits an XISO image into sector-aligned parts of at most
    /// <paramref name="partSizeBytes"/> bytes (TODO #17, xdvdfs #97; facade
    /// over <see cref="XisoSplitter.Split(string,string,long,CancellationToken,IProgress{ProgressInfo}?, XisoLogOptions?)"/>).
    /// </summary>
    /// <param name="isoPath">Path to the XISO image (plain <c>.iso</c>).</param>
    /// <param name="outputBase">Base path for the parts (<c>game</c> → <c>game.1.iso</c>, …).</param>
    /// <param name="partSizeBytes">Maximum part size in bytes (≥ one sector).</param>
    /// <param name="cancellationToken">Cancels the copy (partial parts removed).</param>
    /// <param name="progress">Optional <see cref="ProgressInfoType.FileProgress"/> reports.</param>
    /// <returns>Paths of the parts written, in join order.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static IReadOnlyList<string> SplitXiso(string isoPath, string outputBase, long partSizeBytes,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null) =>
        XisoSplitter.Split(isoPath, outputBase, partSizeBytes, cancellationToken, progress, log);

    /// <summary>
    /// Splits an XISO image into two sector-aligned halves (TODO #17, xdvdfs
    /// #97; facade over <see cref="XisoSplitter.SplitHalves(string,string,CancellationToken,IProgress{ProgressInfo}?, XisoLogOptions?)"/>).
    /// </summary>
    /// <param name="isoPath">Path to the XISO image (plain <c>.iso</c>).</param>
    /// <param name="outputBase">Base path for the parts (<c>game</c> → <c>game.1.iso</c>, …).</param>
    /// <param name="cancellationToken">Cancels the copy (partial parts removed).</param>
    /// <param name="progress">Optional <see cref="ProgressInfoType.FileProgress"/> reports.</param>
    /// <returns>Paths of the parts written, in join order.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static IReadOnlyList<string> SplitXisoHalves(string isoPath, string outputBase,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null) =>
        XisoSplitter.SplitHalves(isoPath, outputBase, cancellationToken, progress, log);

    /// <summary>
    /// Reassembles a split image into <paramref name="outputPath"/> (TODO #17,
    /// xdvdfs #97; facade over <see cref="XisoSplitter.Join(string,string,CancellationToken,IProgress{ProgressInfo}?, XisoLogOptions?)"/>).
    /// </summary>
    /// <param name="firstPartPath">Path of the first split part (<c>*.1.iso</c>).</param>
    /// <param name="outputPath">Destination for the reassembled image.</param>
    /// <param name="cancellationToken">Cancels the copy (partial output removed).</param>
    /// <param name="progress">Optional <see cref="ProgressInfoType.FileProgress"/> reports.</param>
    /// <returns><paramref name="outputPath"/>.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static string JoinSplitXiso(string firstPartPath, string outputPath,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null) =>
        XisoSplitter.Join(firstPartPath, outputPath, cancellationToken, progress, log);

    private static void CopyOutFile(Stream fs, EntryInfo entry, string internalPath, string destPath,
        VolumeInfo volInfo, UnpackOptions? options = null, CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (options?.ShouldSkip(destPath, entry.FileSize) == true)
        {
            Logger.Log($"skip: {destPath} ({entry.FileSize} bytes)\n");
            Logger.Flush();
            return;
        }

        // Integrity pre-check, matching the unpack path: an entry whose data
        // range lies past the end of the image is a truncated/torn image, not
        // an empty output file. Failing before the destination is created also
        // keeps drag-and-drop preparation from seeing a partial file.
        if (entry.FileSize > 0)
        {
            try
            {
                long imageLength = fs.Length;
                long dataOffset = ((long)entry.StartSector * Constants.SectorSize) + volInfo.DiscLseek;
                long dataEnd = dataOffset + entry.FileSize;
                if (dataEnd > imageLength)
                {
                    long available = Math.Max(0, imageLength - dataOffset);
                    throw ExtractFileException.ForTruncated(internalPath, destPath, entry.StartSector,
                        entry.FileSize, available, new TruncatedCopyException(entry.FileSize, available));
                }
            }
            catch (ExtractFileException)
            {
                throw;
            }
            catch (Exception ex) when (ex is NotSupportedException or IOException or ObjectDisposedException)
            {
                // Length unresolvable: fall through to the copy-loop check below.
            }
        }

        string? destDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(destDir))
            Directory.CreateDirectory(destDir);

        FileStream outFile;
        try
        {
            FileStream direct = new(
                destPath,
                new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = 65536,
                    Options = FileOptions.SequentialScan
                });

            // Entry size is known: pre-size the destination (PlanToEnhance Phase 7).
            try
            {
                if (entry.FileSize > 0)
                {
                    SparseFile.Prepare(direct, entry.FileSize);
                }
            }
            catch
            {
                direct.Dispose();
                throw;
            }

            outFile = direct;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ExtractFileException.ForCreate(internalPath, destPath, entry.StartSector, entry.FileSize, ex);
        }

        bool succeeded = false;
        try
        {
            using (outFile)
            {
                fs.Seek(((long)entry.StartSector * Constants.SectorSize) + volInfo.DiscLseek, SeekOrigin.Begin);

                // Shared copier (#8): rents a pooled buffer instead of
                // allocating 2 MB per file, and reports byte-level progress.
                long totalRead = 0L;
                byte[] copyBuffer = RentCopyBuffer();
                try
                {
                    XisoFileCopier.CopyExact(
                        fs,
                        entry.FileSize,
                        // ReSharper disable once AccessToDisposedClosure — sink runs synchronously inside CopyExact.
                        (buffer, count) =>
                        {
                            outFile.Write(buffer, 0, count);
                            totalRead += count;
                        },
                        copyBuffer,
                        copied => progress?.Report(new ProgressInfo(ProgressInfoType.FileProgress,
                            Count: entry.FileSize,
                            Path: internalPath.Replace('\\', '/'),
                            Sector: entry.StartSector, Size: copied)),
                        cancellationToken);
                }
                catch (TruncatedCopyException ex)
                {
                    throw ExtractFileException.ForTruncated(internalPath, destPath, entry.StartSector,
                        entry.FileSize, totalRead, ex);
                }
                finally
                {
                    ReturnCopyBuffer(copyBuffer);
                }
            }

            long writtenLength = new FileInfo(destPath).Length;
            if (writtenLength != entry.FileSize)
            {
                throw ExtractFileException.ForTruncated(internalPath, destPath, entry.StartSector,
                    entry.FileSize, writtenLength, new TruncatedCopyException(entry.FileSize, writtenLength));
            }

            succeeded = true;
        }
        catch (ExtractFileException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ExtractFileException.ForWrite(internalPath, destPath, entry.StartSector, entry.FileSize, -1, ex);
        }
        finally
        {
            // Never leave a truncated destination behind after a failed copy: callers
            // (drag-and-drop preparation, batch extraction, resume runs) cannot tell a
            // partial file from a complete one. Cancellation lands here too.
            if (!succeeded) TryDeletePartialFile(null, destPath);
        }
    }

    private static void CopyOutDirectory(Stream fs, string imageName, string internalPath, string destPath,
        VolumeInfo volInfo, UnpackOptions? options = null, CancellationToken cancellationToken = default,
        // Recursion-depth bound (#16 hardening); kept explicit by design.
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
        int depth = 0, IProgress<ProgressInfo>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Hardening (#16): a subdirectory cycle (table pointing back at an ancestor)
        // would otherwise recurse until the stack overflows.
        if (depth > Constants.MaxTocDepth)
        {
            throw new XisoFormatException(
                $"invalid TOC entry at '{internalPath}': maximum directory depth {Constants.MaxTocDepth} exceeded (possible directory cycle).");
        }

        Directory.CreateDirectory(destPath);

        IReadOnlyList<EntryInfo> entries = ListDirectory(fs, imageName, internalPath);

        foreach (EntryInfo entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string outputName = XisoNameRules.DecodeInternalName(entry.Name,
                options?.NameCharset ?? XisoNameCharset.Latin1);
            string entryDestPath = Path.Combine(destPath, outputName);

            // Belt over ReadDirectoryEntries' separator rejection (BUG-LIB-021):
            // a hostile name must never resolve outside the destination, even
            // if a future reader relaxes the check above.
            string entryDestFull = Path.GetFullPath(entryDestPath);
            string destFull = Path.GetFullPath(destPath);
            if (!XisoPaths.AreSamePath(entryDestFull, destFull) &&
                !XisoPaths.IsWithinDirectory(entryDestFull, destFull))
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{internalPath}': entry '{outputName}' escapes the destination directory.");
            }

            string entryInternalPath = internalPath.TrimEnd('/') + "/" + entry.Name;

            try
            {
                if (entry.IsDirectory)
                {
                    CopyOutDirectory(fs, imageName, entryInternalPath, entryDestPath, volInfo, options,
                        cancellationToken, depth + 1, progress);
                }
                else
                {
                    CopyOutFile(fs, entry, entryInternalPath, entryDestPath, volInfo, options, cancellationToken,
                        progress);
                }
            }
            catch (Exception ex) when (options?.ContinueOnError == true && ex is not OperationCanceledException)
            {
                ExtractFileException failure = ex as ExtractFileException
                                               ?? ExtractFileException.ForWrite(entryInternalPath, entryDestPath,
                                                   entry.StartSector,
                                                   entry.FileSize, -1, ex);
                options.RecordFailure(failure);
                Logger.LogErr($"Error: {failure.Message}\n");
            }
        }
    }

    /// <summary>
    /// Computes a per-file hash sidecar for any supported image or container:
    /// plain/split ISO, CISO, CCI, GOD/SVOD, STFS and ZAR. The default SHA-1
    /// format matches <c>XisoSkeleton.Petrify</c>'s <c>.hash</c> and is
    /// consumed by <c>XisoSkeleton.VerifyHashes</c>.
    /// </summary>
    /// <param name="imagePath">Image or archive path.</param>
    /// <param name="algorithm">
    /// Hash algorithm (<see cref="HashAlgorithmName.SHA1"/> by default;
    /// SHA-256 and MD5 are also supported).
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>One entry per regular file, in the container's natural order.</returns>
    /// <exception cref="ArgumentException"><paramref name="imagePath"/> is empty.</exception>
    /// <exception cref="FileNotFoundException">The image does not exist.</exception>
    /// <exception cref="NotSupportedException">The algorithm or container is unsupported.</exception>
    /// <exception cref="IOException">The image cannot be read.</exception>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    public static IReadOnlyList<FileHashEntry> ComputeFileHashSidecar(string imagePath,
        HashAlgorithmName? algorithm = null, CancellationToken cancellationToken = default) =>
        ComputeFileHashSidecar(imagePath, algorithm, cancellationToken, progress: null);

    /// <summary>
    /// <see cref="ComputeFileHashSidecar(string, HashAlgorithmName?, CancellationToken)"/>
    /// with a structured progress channel emitting <see cref="ProgressInfoType.FileAdded"/>
    /// after each file's digest is computed.
    /// </summary>
    public static IReadOnlyList<FileHashEntry> ComputeFileHashSidecar(string imagePath,
        HashAlgorithmName? algorithm, CancellationToken cancellationToken, IProgress<ProgressInfo>? progress)
    {
        ArgumentException.ThrowIfNullOrEmpty(imagePath);
        HashAlgorithmName hashAlgorithm = algorithm ?? HashAlgorithmName.SHA1;
        string algorithmName = HashAlgorithmNameText(hashAlgorithm);
        List<FileHashEntry> entries = [];

        if (StfsSharp.StfsPackage.IsStfsPackage(imagePath))
        {
            using StfsSharp.StfsPackage package = StfsSharp.StfsFile.OpenPackage(imagePath);
            foreach (StfsSharp.Models.StfsEntry entry in package.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.IsDirectory)
                {
                    continue;
                }

                using HashAlgorithm hasher = CreateHashAlgorithm(hashAlgorithm);
                package.ReadFileChunks(entry, hasher,
                    static (state, buffer, offset, count) =>
                        state.TransformBlock(buffer, offset, count, null, 0));
                hasher.TransformFinalBlock([], 0, 0);
                entries.Add(new FileHashEntry(entry.Path, entry.Size, algorithmName,
                    Convert.ToHexString(hasher.Hash!).ToLowerInvariant()));
                progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
                    Count: entries.Count, Path: entry.Path, Size: entry.Size));
            }

            return entries;
        }

        if (imagePath.EndsWith(".zar", StringComparison.OrdinalIgnoreCase))
        {
            foreach (ZarEntry entry in XisoZarchive.ListZar(imagePath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.IsDirectory)
                {
                    continue;
                }

                byte[]? digest = XisoZarchive.ComputeFileHash(imagePath, entry.Path, hashAlgorithm);
                if (digest is null)
                {
                    continue;
                }

                entries.Add(new FileHashEntry(entry.Path, checked((long)entry.Size), algorithmName,
                    Convert.ToHexString(digest).ToLowerInvariant()));
                progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
                    Count: entries.Count, Path: entry.Path, Size: checked((long)entry.Size)));
            }

            return entries;
        }

        using XisoImage image = XisoImage.Open(imagePath);
        foreach ((string path, _, uint size) in XisoRanges.GetFileEntries(imagePath, image.Volume.DiscLseek))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? digest = image.ComputeHashHex(path, hashAlgorithm);
            if (digest is null)
            {
                continue;
            }

            entries.Add(new FileHashEntry(path, size, algorithmName, digest.ToLowerInvariant()));
            progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
                Count: entries.Count, Path: path, Size: size));
        }

        return entries;
    }

    /// <summary>
    /// Computes a per-file hash sidecar for an already-open logical image stream
    /// (plain ISO or any decompressed container view). The stream must be
    /// readable and seekable and remains open.
    /// </summary>
    /// <param name="imageStream">Open logical image stream.</param>
    /// <param name="imageName">Display name used in errors/progress.</param>
    /// <param name="algorithm">Hash algorithm; SHA-1 by default.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <returns>One entry per regular file.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="imageStream"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException"><paramref name="imageStream"/> is not readable and seekable.</exception>
    public static IReadOnlyList<FileHashEntry> ComputeFileHashSidecar(Stream imageStream, string imageName,
        HashAlgorithmName? algorithm = null, CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(imageStream);
        if (!imageStream.CanRead || !imageStream.CanSeek)
            throw new ArgumentException("Image stream must be readable and seekable.", nameof(imageStream));

        HashAlgorithmName hashAlgorithm = algorithm ?? HashAlgorithmName.SHA1;
        string algorithmName = HashAlgorithmNameText(hashAlgorithm);
        VolumeInfo volume = GetVolumeInfo(imageStream, imageName);
        if (!volume.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {imageName}");

        List<(string Path, long Offset, uint Size)> files =
            XisoRanges.GetFileEntries(imageStream, volume.DiscLseek);
        List<FileHashEntry> entries = new(files.Count);
        byte[] buffer = new byte[Constants.ReadWriteBufferSize];
        foreach ((string path, long offset, uint size) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using IncrementalHash hasher = IncrementalHash.CreateHash(hashAlgorithm);
            imageStream.Seek(offset, SeekOrigin.Begin);
            long remaining = size;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = imageStream.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    throw new IOException(
                        $"Truncated file data for '{path}': expected {size} bytes, remaining {remaining}.");
                }

                hasher.AppendData(buffer, 0, read);
                remaining -= read;
            }

            string digest = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            entries.Add(new FileHashEntry(path, size, algorithmName, digest));
            progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
                Count: entries.Count, Path: path, Size: size));
        }

        return entries;
    }

    /// <summary>
    /// Computes a per-file hash sidecar for an <see cref="IBlockDevice"/>-backed
    /// sector image (plain ISO, memory or container device). The device remains
    /// open.
    /// </summary>
    /// <param name="device">Readable block device.</param>
    /// <param name="imageName">Display name used in errors/progress.</param>
    /// <param name="algorithm">Hash algorithm; SHA-1 by default.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <returns>One entry per regular file.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="device"/> is <c>null</c>.</exception>
    public static IReadOnlyList<FileHashEntry> ComputeFileHashSidecar(IBlockDevice device, string imageName,
        HashAlgorithmName? algorithm = null, CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        using BlockDeviceStream stream = new(device, leaveOpen: true);
        return ComputeFileHashSidecar(stream, imageName, algorithm, cancellationToken, progress);
    }

    /// <summary>Lower-case CLI name for a supported hash algorithm.</summary>
    private static string HashAlgorithmNameText(HashAlgorithmName algorithm)
    {
        if (algorithm == HashAlgorithmName.MD5) return "md5";
        if (algorithm == HashAlgorithmName.SHA256) return "sha256";
        if (algorithm == HashAlgorithmName.SHA1) return "sha1";
        throw new NotSupportedException($"Unsupported hash algorithm: {algorithm.Name}");
    }

    /// <summary>
    /// Computes the hash of a single file within an XISO image.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <param name="internalPath">Path within the ISO (e.g. <c>"/subdir/file.xbe"</c>).</param>
    /// <param name="algorithm">Hash algorithm to use (<see cref="HashAlgorithmName.MD5"/> or <see cref="HashAlgorithmName.SHA256"/>).</param>
    /// <returns>Hash bytes, or <c>null</c> if the file does not exist.</returns>
    /// <exception cref="FileNotFoundException">Thrown when the ISO file does not exist.</exception>
    /// <exception cref="InvalidDataException">Thrown when the ISO is invalid or path is a directory.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static byte[]? ComputeFileHash(string isoPath, string internalPath, HashAlgorithmName algorithm)
    {
        using Stream fs = OpenImageStream(isoPath);
        return ComputeFileHash(fs, isoPath, internalPath, algorithm);
    }

    /// <summary>
    /// Computes the hash of a file inside an image after applying the <c>.xbe</c>
    /// media-enable patch, for validation of outputs produced with
    /// <see cref="Logger.MediaEnable"/> enabled.
    /// </summary>
    /// <param name="isoPath">Path to the image.</param>
    /// <param name="internalPath">Path within the image.</param>
    /// <param name="algorithm">Hash algorithm to use.</param>
    /// <returns>Hash of the patched file data, or <c>null</c> if the file does not exist.</returns>
    internal static byte[]? ComputeFileHashWithMediaEnablePatch(string isoPath, string internalPath,
        HashAlgorithmName algorithm)
    {
        using Stream fs = OpenImageStream(isoPath);
        EntryInfo? entry = GetEntryInfo(fs, isoPath, internalPath);
        if (entry == null)
            return null;

        if (entry.IsDirectory)
            throw new InvalidDataException($"Cannot hash a directory: {internalPath}");

        if (entry.FileSize == 0)
            return MediaEnableHasher.ComputeHash(algorithm, 0, static (_, _, _) => 0);

        VolumeInfo volInfo = GetVolumeInfo(fs);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {isoPath}");

        fs.Seek(((long)entry.StartSector * Constants.SectorSize) + volInfo.DiscLseek, SeekOrigin.Begin);

        try
        {
            // ReSharper disable once AccessToDisposedClosure — read runs synchronously inside ComputeHash.
            return MediaEnableHasher.ComputeHash(algorithm, entry.FileSize,
                (buffer, offset, count) => fs.Read(buffer, offset, count));
        }
        catch (TruncatedCopyException ex)
        {
            throw new IOException($"Unexpected end of file data at sector {entry.StartSector}", ex);
        }
    }

    /// <summary>
    /// Stream overload of <see cref="ComputeFileHash(string, string, HashAlgorithmName)"/>
    /// over an already-open image (plain or CISO-backed). The stream must be
    /// readable + seekable and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name of the image (used in error messages).</param>
    /// <param name="internalPath">File path within the image.</param>
    /// <param name="algorithm">Hash algorithm to use.</param>
    /// <returns>Hash bytes, or <c>null</c> if the file does not exist.</returns>
    /// <exception cref="InvalidDataException">Thrown when the image is invalid or path is a directory.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static byte[]? ComputeFileHash(Stream imageStream, string imageName, string internalPath,
        HashAlgorithmName algorithm) =>
        ComputeFileHash(imageStream, imageName, internalPath, algorithm, null);

    internal static byte[]? ComputeFileHash(Stream imageStream, string imageName, string internalPath,
        HashAlgorithmName algorithm, int? skipSectors)
    {
        string isoPath = imageName;
        Stream fs = imageStream;
        EntryInfo? entry = GetEntryInfo(fs, isoPath, internalPath, skipSectors);
        if (entry == null)
            return null;

        if (entry.IsDirectory)
            throw new InvalidDataException($"Cannot hash a directory: {internalPath}");

        using HashAlgorithm hasher = CreateHashAlgorithm(algorithm);

        if (entry.FileSize == 0)
        {
            return hasher.ComputeHash(Array.Empty<byte>());
        }

        VolumeInfo volInfo = GetVolumeInfo(fs, isoPath, skipSectors);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {isoPath}");

        fs.Seek(((long)entry.StartSector * Constants.SectorSize) + volInfo.DiscLseek, SeekOrigin.Begin);

        // Shared copier (#8): same bytes, same truncation error, no per-call buffer.
        byte[] hashBuffer = RentCopyBuffer();
        try
        {
            XisoFileCopier.CopyExact(
                fs,
                entry.FileSize,
                // ReSharper disable once AccessToDisposedClosure — sink runs synchronously inside CopyExact.
                (buffer, count) => hasher.TransformBlock(buffer, 0, count, buffer, 0),
                hashBuffer);
        }
        catch (TruncatedCopyException ex)
        {
            throw new IOException($"Unexpected end of file data at sector {entry.StartSector}", ex);
        }
        finally
        {
            ReturnCopyBuffer(hashBuffer);
        }

        hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return hasher.Hash;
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

    /// <summary>
    /// Reads up to <paramref name="buffer"/>.Length bytes of a file's data
    /// starting at <paramref name="fileOffset"/>; returns the bytes actually read
    /// (0 when <paramref name="fileOffset"/> is at/after the file end). The read
    /// is clamped to the entry's own <c>FileSize</c>, never the image length, so
    /// a corrupt TOC cannot leak the next file's sectors. No extraction to disk:
    /// the image is opened with <see cref="FileShare.Read"/> for the call.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file (plain <c>.iso</c> or <c>.cso</c>).</param>
    /// <param name="internalPath">File path within the ISO (e.g. <c>"/sub/file.bin"</c>).</param>
    /// <param name="buffer">Destination buffer.</param>
    /// <param name="fileOffset">Byte offset within the file's data extent.</param>
    /// <returns>
    /// Bytes actually read (0 at or past the file end, or when the buffer is
    /// empty — the path is validated either way).
    /// </returns>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="fileOffset"/> is negative.
    /// </exception>
    /// <exception cref="InvalidDataException">
    /// Thrown when the path does not exist or names a directory.
    /// </exception>
    /// <exception cref="XisoFormatException">Thrown when the ISO is not a valid XISO image.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static int ReadFileBytes(string isoPath, string internalPath, Span<byte> buffer, long fileOffset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fileOffset);
        using Stream fs = OpenImageStream(isoPath);
        return ReadFileBytes(fs, isoPath, internalPath, buffer, fileOffset);
    }

    /// <summary>
    /// Stream overload of <see cref="ReadFileBytes(string, string, Span{byte}, long)"/>
    /// over an already-open image (plain or CISO-backed). The stream must be
    /// readable + seekable and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name of the image (used in error messages).</param>
    /// <param name="internalPath">File path within the image.</param>
    /// <param name="buffer">Destination buffer.</param>
    /// <param name="fileOffset">Byte offset within the file's data extent.</param>
    /// <returns>
    /// Bytes actually read (0 at or past the file end, or when the buffer is
    /// empty — the path is validated either way).
    /// </returns>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="fileOffset"/> is negative.
    /// </exception>
    /// <exception cref="InvalidDataException">
    /// Thrown when the path does not exist or names a directory.
    /// </exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static int ReadFileBytes(
        Stream imageStream, string imageName, string internalPath, Span<byte> buffer, long fileOffset)
    {
        ArgumentNullException.ThrowIfNull(imageStream);
        ArgumentOutOfRangeException.ThrowIfNegative(fileOffset);

        EntryInfo entry = GetEntryInfo(imageStream, imageName, internalPath)
                          ?? throw XisoPathErrors.NotFound(internalPath);
        if (entry.IsDirectory)
            throw new InvalidDataException($"Cannot read a directory: {internalPath}");
        if (buffer.IsEmpty || fileOffset >= entry.FileSize)
            return 0;

        VolumeInfo volInfo = GetVolumeInfo(imageStream);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {imageName}");

        int toRead = (int)Math.Min(buffer.Length, entry.FileSize - fileOffset);
        imageStream.Seek(((long)entry.StartSector * Constants.SectorSize) + volInfo.DiscLseek + fileOffset,
            SeekOrigin.Begin);

        int total = 0;
        while (total < toRead)
        {
            int read = imageStream.Read(buffer[total..toRead]);
            if (read <= 0)
                break;
            total += read;
        }

        return total;
    }

    /// <summary>
    /// Computes hashes for all files in a directory (or the entire image) within an XISO.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <param name="internalPath">Path within the ISO (e.g. <c>"/"</c> for root, <c>"/subdir"</c> for a subdirectory).</param>
    /// <param name="algorithm">Hash algorithm to use.</param>
    /// <returns>List of (path, hash) tuples for all files.</returns>
    public static IReadOnlyList<(string Path, byte[] Hash)> ComputeDirectoryHashes(
        string isoPath, string internalPath, HashAlgorithmName algorithm)
    {
        List<(string Path, byte[] Hash)> results = new();
        VolumeInfo volInfo = GetVolumeInfo(isoPath);
        if (!volInfo.IsValid || volInfo is { RootDirSector: 0, RootDirSize: 0 })
            return results;

        CollectHashes(isoPath, internalPath, algorithm, results);
        return results;
    }

    // XEX2 optional-header keys (see xenia's xex2_info.h).
    private const uint XexKeyFileFormatInfo = 0x000003FF;
    private const uint XexKeyEntryPoint = 0x00010100;
    private const uint XexKeyImageBaseAddress = 0x00010201;
    private const uint XexKeyExecutionInfo = 0x00040006;

    /// <summary>Maximum number of XEX optional-header entries accepted.</summary>
    private const uint XexMaxHeaderCount = 64;

    /// <summary>Maximum number of header bytes read from the executable (retail headers are 0x4000).</summary>
    private const int XexHeaderReadLimit = 0x8000;

    /// <summary>
    /// Parses the Xbox 360 XEX2 header of an executable file inside an XISO image.
    /// All fields are read big-endian per the XEX2 specification.
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <param name="internalPath">
    /// Path of the <c>.xex</c> file within the ISO (e.g. <c>"/default.xex"</c>).
    /// Use forward slashes as separators.
    /// </param>
    /// <returns>
    /// The parsed <see cref="XexInfo"/>, or <c>null</c> when the path does not exist,
    /// points to a directory, or the file is not an XEX2 executable.
    /// </returns>
    /// <exception cref="FileNotFoundException">Thrown when the ISO file does not exist.</exception>
    /// <exception cref="XisoFormatException">Thrown when the ISO is not a valid XISO image.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static XexInfo? GetXexInfo(string isoPath, string internalPath)
    {
        using Stream fs = OpenImageStream(isoPath);
        return GetXexInfo(fs, isoPath, internalPath);
    }

    /// <summary>
    /// Stream overload of <see cref="GetXexInfo(string, string)"/> over an
    /// already-open image (plain or CISO-backed). The stream must be readable +
    /// seekable and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name of the image (used in error messages).</param>
    /// <param name="internalPath">Path of the <c>.xex</c> file within the image.</param>
    /// <returns>
    /// The parsed <see cref="XexInfo"/>, or <c>null</c> when the path does not exist,
    /// points to a directory, or the file is not an XEX2 executable.
    /// </returns>
    /// <exception cref="XisoFormatException">Thrown when the image is not a valid XISO image.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static XexInfo? GetXexInfo(Stream imageStream, string imageName, string internalPath)
    {
        string isoPath = imageName;
        Stream fs = imageStream;
        EntryInfo? entry = GetEntryInfo(fs, isoPath, internalPath);
        if (entry?.IsDirectory != false || entry.FileSize < 0x18)
            return null;

        VolumeInfo volInfo = GetVolumeInfo(fs);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {isoPath}");

        fs.Seek(((long)entry.StartSector * Constants.SectorSize) + volInfo.DiscLseek, SeekOrigin.Begin);

        byte[] header = new byte[Math.Min(entry.FileSize, XexHeaderReadLimit)];
        fs.ReadExactly(header);

        return ParseXexHeader(header);
    }

    /// <summary>
    /// Parses a standalone <c>.xex</c> file. The file is opened directly, so no
    /// image or internal path is required.
    /// </summary>
    /// <param name="executablePath">Path to the <c>.xex</c> file.</param>
    /// <returns>The parsed header, or <c>null</c> when the file is not an XEX2 executable.</returns>
    /// <exception cref="ArgumentException"><paramref name="executablePath"/> is empty.</exception>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public static XexInfo? GetLooseXexInfo(string executablePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(executablePath);
        using FileStream fs = new(executablePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        return GetXexInfo(fs, executablePath);
    }

    /// <summary>
    /// Parses an in-memory XEX2 executable. Useful for STFS packages and other
    /// containers that expose the executable as a byte array.
    /// </summary>
    /// <param name="executableData">Executable bytes.</param>
    /// <param name="executableName">Display name used in diagnostics.</param>
    /// <returns>The parsed header, or <c>null</c> when the data is not an XEX2 executable.</returns>
    public static XexInfo? GetXexInfo(byte[] executableData, string executableName)
    {
        ArgumentNullException.ThrowIfNull(executableData);
        if (executableData.Length < 0x18)
            return null;

        int length = Math.Min(executableData.Length, XexHeaderReadLimit);
        return ParseXexHeader(executableData.AsSpan(0, length).ToArray());
    }

    private static XexInfo? GetXexInfo(Stream fs, string executableName)
    {
        _ = executableName;
        int length = (int)Math.Min(fs.Length, XexHeaderReadLimit);
        if (length < 0x18)
            return null;

        byte[] header = new byte[length];
        fs.Seek(0, SeekOrigin.Begin);
        fs.ReadExactly(header);
        return ParseXexHeader(header);
    }

    /// <summary>
    /// Reads the plaintext XDBF/XSRC title metadata from a standalone <c>.xex</c>
    /// file.
    /// </summary>
    /// <param name="executablePath">Path to the <c>.xex</c> file.</param>
    /// <returns>Title metadata, or <c>null</c> when the file is not an XEX2 executable.</returns>
    public static XexTitleInfo? GetLooseXexTitleInfo(string executablePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(executablePath);
        using FileStream fs = new(executablePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        return GetXexTitleInfo(fs, executablePath);
    }

    /// <summary>
    /// Reads the plaintext XDBF/XSRC title metadata from an in-memory XEX2
    /// executable (for example the <c>default.xex</c> inside an STFS package).
    /// </summary>
    /// <param name="executableData">Executable bytes.</param>
    /// <param name="executableName">Display name used in diagnostics and the result path.</param>
    /// <returns>Title metadata, or <c>null</c> when the data is not an XEX2 executable.</returns>
    public static XexTitleInfo? GetXexTitleInfo(byte[] executableData, string executableName)
    {
        ArgumentNullException.ThrowIfNull(executableData);
        using MemoryStream fs = new(executableData, writable: false);
        return GetXexTitleInfo(fs, executableName);
    }

    private static XexTitleInfo? GetXexTitleInfo(Stream fs, string executableName)
    {
        XexInfo? xex = GetXexInfo(fs, executableName);
        if (xex is null)
            return null;

        fs.Seek(0, SeekOrigin.Begin);
        return XexDbdf.TryReadTitle(fs, 0, fs.Length, executableName, xex, out XexTitleInfo? title)
            ? title
            : new XexTitleInfo(executableName, string.Empty, null, null, null, null, null, xex);
    }

    /// <summary>
    /// Parses a standalone <c>.xbe</c> file.
    /// </summary>
    /// <param name="executablePath">Path to the <c>.xbe</c> file.</param>
    /// <returns>The parsed header, or <c>null</c> when the file is not an XBEH executable.</returns>
    /// <exception cref="ArgumentException"><paramref name="executablePath"/> is empty.</exception>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public static XbeInfo? GetLooseXbeInfo(string executablePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(executablePath);
        using FileStream fs = new(executablePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        int length = (int)Math.Min(fs.Length, XbeHeaderReadLimit);
        if (length < 0x12C)
            return null;

        byte[] header = new byte[length];
        fs.ReadExactly(header);
        return ParseXbeHeader(header);
    }

    /// <summary>
    /// Parses an in-memory XBE executable (for example the <c>default.xbe</c>
    /// inside an STFS package).
    /// </summary>
    /// <param name="executableData">Executable bytes.</param>
    /// <param name="executableName">Display name used in diagnostics.</param>
    /// <returns>The parsed header, or <c>null</c> when the data is not an XBEH executable.</returns>
    public static XbeInfo? GetXbeInfo(byte[] executableData, string executableName)
    {
        ArgumentNullException.ThrowIfNull(executableData);
        _ = executableName;
        if (executableData.Length < 0x12C)
            return null;

        int length = Math.Min(executableData.Length, XbeHeaderReadLimit);
        return ParseXbeHeader(executableData.AsSpan(0, length).ToArray());
    }

    /// <summary>
    /// Reads the plaintext XDBF/XSRC title metadata carried in an Xbox 360 XEX2
    /// header section. The XDBF resource is not encrypted, so no keys or image
    /// decompression are required.
    /// </summary>
    /// <param name="isoPath">Path to the image.</param>
    /// <param name="internalPath">Path of the <c>.xex</c> file within the image.</param>
    /// <returns>
    /// Title metadata (possibly with empty strings when the executable carries
    /// no readable XDBF resource), or <c>null</c> when the path is not an XEX2
    /// executable.
    /// </returns>
    /// <exception cref="FileNotFoundException">Thrown when the image file does not exist.</exception>
    /// <exception cref="XisoFormatException">Thrown when the image is not a valid XISO image.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static XexTitleInfo? GetXexTitleInfo(string isoPath, string internalPath)
    {
        using Stream fs = OpenImageStream(isoPath);
        return GetXexTitleInfo(fs, isoPath, internalPath);
    }

    /// <summary>
    /// Stream overload of <see cref="GetXexTitleInfo(string, string)"/> over an
    /// already-open image. The stream must be readable and seekable and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name of the image (used in error messages).</param>
    /// <param name="internalPath">Path of the <c>.xex</c> file within the image.</param>
    /// <returns>
    /// Title metadata (possibly with empty strings when the executable carries
    /// no readable XDBF resource), or <c>null</c> when the path is not an XEX2
    /// executable.
    /// </returns>
    public static XexTitleInfo? GetXexTitleInfo(Stream imageStream, string imageName, string internalPath)
    {
        ArgumentNullException.ThrowIfNull(imageStream);

        XexInfo? xex = GetXexInfo(imageStream, imageName, internalPath);
        if (xex is null)
            return null;

        EntryInfo? entry = GetEntryInfo(imageStream, imageName, internalPath);
        if (entry?.IsDirectory != false)
            return null;

        VolumeInfo volInfo = GetVolumeInfo(imageStream);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {imageName}");

        long start = ((long)entry.StartSector * Constants.SectorSize) + volInfo.DiscLseek;
        return XexDbdf.TryReadTitle(imageStream, start, entry.FileSize, internalPath, xex,
            out XexTitleInfo? title)
            ? title
            : new XexTitleInfo(internalPath, string.Empty, null, null, null, null, null, xex);
    }

    private static XexInfo? ParseXexHeader(byte[] header)
    {
        // Magic: 'XEX2'
        if (header.Length < 0x18 ||
            header[0] != (byte)'X' || header[1] != (byte)'E' || header[2] != (byte)'X' || header[3] != (byte)'2')
        {
            return null;
        }

        uint moduleFlags = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x04));
        uint headerSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x08));
        uint securityOffset = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x10));
        uint headerCount = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x14));

        if (headerCount > XexMaxHeaderCount || 0x18 + (headerCount * 8) > header.Length)
            return null;

        uint entryPoint = 0;
        uint imageBaseAddress = 0;
        uint executionOffset = 0;
        uint formatOffset = 0;

        for (int i = 0; i < headerCount; i++)
        {
            int offset = 0x18 + (i * 8);
            uint key = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(offset));
            uint value = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(offset + 4));

            switch (key)
            {
                case XexKeyEntryPoint:
                    entryPoint = value;
                    break;
                case XexKeyImageBaseAddress:
                    imageBaseAddress = value;
                    break;
                case XexKeyExecutionInfo:
                    executionOffset = value;
                    break;
                case XexKeyFileFormatInfo:
                    formatOffset = value;
                    break;
            }
        }

        // Security info: image size @+4, load address @+0x110, region @+0x178, media types @+0x17C.
        // Long arithmetic keeps the bounds check overflow-safe for malformed headers.
        uint imageSize = 0;
        uint loadAddress = 0;
        uint region = 0;
        uint allowedMediaTypes = 0;
        string? certificateMediaId = null;
        if ((long)securityOffset + 0x180 <= header.Length)
        {
            imageSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan((int)securityOffset + 4));
            loadAddress = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan((int)securityOffset + 0x110));
            certificateMediaId = XisoDmi.FormatMediaId(
                header.AsSpan((int)securityOffset + 0x140, 16));
            region = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan((int)securityOffset + 0x178));
            allowedMediaTypes = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan((int)securityOffset + 0x17C));
        }

        // Execution info (0x18 bytes): media id, version, base version, title id,
        // platform, executable table, disc number, disc count, savegame id.
        uint mediaId = 0;
        uint titleId = 0;
        uint version = 0;
        uint baseVersion = 0;
        uint savegameId = 0;
        byte platform = 0;
        byte discNumber = 0;
        byte discCount = 0;
        if (executionOffset != 0 && (long)executionOffset + 0x18 <= header.Length)
        {
            mediaId = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan((int)executionOffset));
            version = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan((int)executionOffset + 4));
            baseVersion = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan((int)executionOffset + 8));
            titleId = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan((int)executionOffset + 0x0C));
            platform = header[(int)executionOffset + 0x10];
            discNumber = header[(int)executionOffset + 0x12];
            discCount = header[(int)executionOffset + 0x13];
            savegameId = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan((int)executionOffset + 0x14));
        }

        // File format info: info size @0, encryption type (u16) @+4, compression type (u16) @+6.
        ushort encryptionType = 0;
        ushort compressionType = 0;
        if (formatOffset != 0 && (long)formatOffset + 8 <= header.Length)
        {
            encryptionType = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan((int)formatOffset + 4));
            compressionType = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan((int)formatOffset + 6));
        }

        return new XexInfo(
            moduleFlags,
            headerSize,
            entryPoint,
            imageBaseAddress,
            imageSize,
            loadAddress,
            region,
            allowedMediaTypes,
            mediaId,
            titleId,
            version,
            platform,
            discNumber,
            discCount,
            encryptionType,
            compressionType)
        {
            BaseVersion = baseVersion,
            SavegameId = savegameId,
            CertificateMediaId = certificateMediaId,
        };
    }

    /// <summary>Certificate size in bytes (retail XBE certificates are always 464).</summary>
    private const uint XbeCertSize = 0x1D0;

    /// <summary>Maximum number of header bytes read from the executable.</summary>
    private const int XbeHeaderReadLimit = 0x8000;

    /// <summary>
    /// Parses the original-Xbox XBEH header + certificate of an executable file
    /// inside an XISO image. All fields are read little-endian per the XBE
    /// specification (see <c>xbe.h</c> in Cxbx-Reloaded).
    /// </summary>
    /// <param name="isoPath">Path to the XISO file.</param>
    /// <param name="internalPath">
    /// Path of the <c>.xbe</c> file within the ISO (e.g. <c>"/default.xbe"</c>).
    /// Use forward slashes as separators.
    /// </param>
    /// <returns>
    /// The parsed <see cref="XbeInfo"/>, or <c>null</c> when the path does not exist,
    /// points to a directory, or the file is not an XBEH executable.
    /// </returns>
    /// <exception cref="FileNotFoundException">Thrown when the ISO file does not exist.</exception>
    /// <exception cref="XisoFormatException">Thrown when the ISO is not a valid XISO image.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static XbeInfo? GetXbeInfo(string isoPath, string internalPath)
    {
        using Stream fs = OpenImageStream(isoPath);
        return GetXbeInfo(fs, isoPath, internalPath);
    }

    /// <summary>
    /// Stream overload of <see cref="GetXbeInfo(string, string)"/> over an
    /// already-open image (plain or CISO-backed). The stream must be readable +
    /// seekable and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name of the image (used in error messages).</param>
    /// <param name="internalPath">Path of the <c>.xbe</c> file within the image.</param>
    /// <returns>
    /// The parsed <see cref="XbeInfo"/>, or <c>null</c> when the path does not exist,
    /// points to a directory, or the file is not an XBEH executable.
    /// </returns>
    /// <exception cref="XisoFormatException">Thrown when the image is not a valid XISO image.</exception>
    /// <exception cref="IOException">Thrown on read errors.</exception>
    public static XbeInfo? GetXbeInfo(Stream imageStream, string imageName, string internalPath)
    {
        string isoPath = imageName;
        Stream fs = imageStream;
        EntryInfo? entry = GetEntryInfo(fs, isoPath, internalPath);
        if (entry?.IsDirectory != false || entry.FileSize < 0x12C)
            return null;

        VolumeInfo volInfo = GetVolumeInfo(fs);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {isoPath}");

        fs.Seek(((long)entry.StartSector * Constants.SectorSize) + volInfo.DiscLseek, SeekOrigin.Begin);

        byte[] header = new byte[Math.Min(entry.FileSize, XbeHeaderReadLimit)];
        fs.ReadExactly(header);

        return ParseXbeHeader(header);
    }

    /// <summary>
    /// Resolves the root executable of an image and returns game title metadata.
    /// The lookup order is <c>default.xbe</c> (original Xbox), then
    /// <c>default.xex</c> (Xbox 360), then <c>default_mp.xbe</c>. Plain ISO,
    /// split ISO, CISO and CCI inputs are accepted.
    /// </summary>
    /// <param name="isoPath">Image path.</param>
    /// <returns>Title metadata, or <c>null</c> when no supported root executable is present.</returns>
    /// <exception cref="XisoFormatException">The image is not a valid XISO.</exception>
    /// <exception cref="IOException">The image cannot be read.</exception>
    public static TitleInfo? GetTitleInfo(string isoPath)
    {
        using Stream fs = OpenImageStream(isoPath);
        return GetTitleInfo(fs, isoPath);
    }

    /// <summary>
    /// Stream overload of <see cref="GetTitleInfo(string)"/> over an already-open
    /// image. The stream must be readable and seekable and is left open.
    /// </summary>
    /// <param name="imageStream">Open image stream.</param>
    /// <param name="imageName">Display name for error messages.</param>
    /// <returns>Title metadata, or <c>null</c> when no supported root executable is present.</returns>
    public static TitleInfo? GetTitleInfo(Stream imageStream, string imageName)
    {
        ArgumentNullException.ThrowIfNull(imageStream);

        IReadOnlyList<EntryInfo> root = ListDirectory(imageStream, imageName);
        ReadOnlySpan<string> executables = ["default.xbe", "default.xex", "default_mp.xbe"];
        foreach (string executable in executables)
        {
            EntryInfo? entry = root.FirstOrDefault(candidate =>
                !candidate.IsDirectory &&
                string.Equals(candidate.Name, executable, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
                continue;

            string path = "/" + entry.Name;
            if (string.Equals(executable, "default.xex", StringComparison.OrdinalIgnoreCase))
            {
                XexTitleInfo? xex = GetXexTitleInfo(imageStream, imageName, path);
                if (xex is not null)
                    return TitleInfoFactory.CreateXex(path, xex);
            }
            else
            {
                XbeInfo? info = GetXbeInfo(imageStream, imageName, path);
                if (info is not null)
                    return TitleInfoFactory.Create(path, info);
            }
        }

        return null;
    }

    private static XbeInfo? ParseXbeHeader(byte[] header)
    {
        // Magic: 'XBEH'
        if (header.Length < 0x12C ||
            header[0] != (byte)'X' || header[1] != (byte)'B' || header[2] != (byte)'E' || header[3] != (byte)'H')
        {
            return null;
        }

        uint baseAddress = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x104));
        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x110));
        uint xbeTimestamp = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x114));
        uint certAddress = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x118));
        uint sectionCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x11C));
        uint sectionHeadersAddress = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x120));
        uint initFlags = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x124));
        uint entryPoint = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x128));
        uint logoAddress = header.Length >= 0x178
            ? BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x170))
            : 0;
        uint logoSize = header.Length >= 0x178
            ? BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x174))
            : 0;

        // The certificate address is a load pointer: file offset = address - base.
        // Long arithmetic keeps the bounds check overflow-safe for malformed headers.
        long certOffset = (long)certAddress - baseAddress;
        if (certOffset < 0 || certOffset + XbeCertSize > header.Length)
            return null;

        Span<byte> cert = header.AsSpan((int)certOffset);
        uint certSize = BinaryPrimitives.ReadUInt32LittleEndian(cert);
        if (certSize != XbeCertSize)
            return null;

        uint certTimeDate = BinaryPrimitives.ReadUInt32LittleEndian(cert[4..]);
        uint titleId = BinaryPrimitives.ReadUInt32LittleEndian(cert[8..]);
        string titleName = Encoding.Unicode.GetString(cert.Slice(0x0C, 80));
        int nul = titleName.IndexOf('\0');
        if (nul >= 0)
            titleName = titleName[..nul];

        uint[] alternateTitleIds = new uint[16];
        for (int i = 0; i < 16; i++)
            alternateTitleIds[i] = BinaryPrimitives.ReadUInt32LittleEndian(cert.Slice(0x5C + (i * 4)));

        uint allowedMedia = BinaryPrimitives.ReadUInt32LittleEndian(cert[0x9C..]);
        uint gameRegion = BinaryPrimitives.ReadUInt32LittleEndian(cert[0xA0..]);
        uint gameRatings = BinaryPrimitives.ReadUInt32LittleEndian(cert[0xA4..]);
        uint diskNumber = BinaryPrimitives.ReadUInt32LittleEndian(cert[0xA8..]);
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(cert[0xAC..]);

        (bool hasTitleImage, bool hasSaveImage) = FindXbeImageSections(
            header, baseAddress, sectionCount, sectionHeadersAddress);

        bool hasLogoBitmap = logoAddress != 0 && logoSize > 0 &&
                             (long)logoAddress - baseAddress >= 0 &&
                             (long)logoAddress - baseAddress + logoSize <= header.Length;

        return new XbeInfo(
            baseAddress,
            entryPoint,
            sectionCount,
            initFlags,
            certSize,
            certTimeDate,
            titleId,
            titleName,
            alternateTitleIds,
            allowedMedia,
            gameRegion,
            gameRatings,
            diskNumber,
            version)
        {
            HasLogoBitmap = hasLogoBitmap,
            HasTitleImage = hasTitleImage,
            HasSaveImage = hasSaveImage,
            XbeTimestamp = xbeTimestamp,
            HeaderSize = headerSize,
            CertificateOffset = (uint)certOffset,
            CertificateOffsetMatchesHeaderSize = (ulong)certOffset == headerSize,
        };
    }

    /// <summary>
    /// Walks the bounded XBE section table and reports whether the executable
    /// carries the title and save image sections. Section headers and names
    /// outside the already-read header block are ignored rather than guessed.
    /// </summary>
    private static (bool HasTitleImage, bool HasSaveImage) FindXbeImageSections(
        byte[] header, uint baseAddress, uint sectionCount, uint sectionHeadersAddress)
    {
        const int sectionHeaderSize = 0x38;
        const uint maxSections = 256;

        if (sectionCount == 0 || sectionCount > maxSections)
            return (false, false);

        long tableOffset = (long)sectionHeadersAddress - baseAddress;
        if (tableOffset < 0 || tableOffset + ((long)sectionCount * sectionHeaderSize) > header.Length)
            return (false, false);

        bool hasTitleImage = false;
        bool hasSaveImage = false;
        for (uint i = 0; i < sectionCount; i++)
        {
            int section = (int)(tableOffset + (i * sectionHeaderSize));
            uint nameAddress = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(section + 0x14));
            if (nameAddress == 0)
                continue;

            long nameOffset = (long)nameAddress - baseAddress;
            if (nameOffset < 0 || nameOffset + 20 > header.Length)
                continue;

            string name = Encoding.ASCII.GetString(header, (int)nameOffset, 20);
            int nul = name.IndexOf('\0');
            if (nul >= 0)
                name = name[..nul];

            if (string.Equals(name, "$$XTIMAGE", StringComparison.Ordinal))
                hasTitleImage = true;
            else if (string.Equals(name, "$$XSIMAGE", StringComparison.Ordinal))
                hasSaveImage = true;
        }

        return (hasTitleImage, hasSaveImage);
    }

    private static void CollectHashes(
        string isoPath,
        string currentPath,
        HashAlgorithmName algorithm,
        List<(string Path, byte[] Hash)> results,
        // Recursion-depth bound (#16 hardening); kept explicit by design.
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
        int depth = 0)
    {
        // Hardening (#16): bound subdirectory descent like CopyOutDirectory above.
        if (depth > Constants.MaxTocDepth)
        {
            throw new XisoFormatException(
                $"invalid TOC entry at '{currentPath}': maximum directory depth {Constants.MaxTocDepth} exceeded (possible directory cycle).");
        }

        IReadOnlyList<EntryInfo> entries = ListDirectory(isoPath, currentPath);

        foreach (EntryInfo entry in entries)
        {
            string fullPath = currentPath.TrimEnd('/') + "/" + entry.Name;

            if (entry.IsDirectory)
            {
                CollectHashes(isoPath, fullPath, algorithm, results, depth + 1);
            }
            else
            {
                byte[]? hash = ComputeFileHash(isoPath, fullPath, algorithm);
                if (hash != null)
                    results.Add((fullPath, hash));
            }
        }
    }

    /// <summary>
    /// Reads all directory entries from a directory table at the given offset
    /// by performing an iterative preorder traversal of the AVL tree.
    /// </summary>
    /// <param name="fs">Open image stream.</param>
    /// <param name="dirStart">Absolute byte offset of the directory table.</param>
    /// <param name="tableSize">Size in bytes of the directory table (child offsets are bounded by it).</param>
    /// <param name="contextPath">Image-internal path being listed, for error messages.</param>
    /// <exception cref="XisoFormatException">
    /// Thrown naming <paramref name="contextPath"/> and the offending offset
    /// when the table is structurally corrupt (TODO #16): a cycle, a child
    /// offset outside the table, or an absurd entry count — previously an
    /// infinite loop growing <c>entries</c> until OOM.
    /// </exception>
    private static List<EntryInfo> ReadDirectoryEntries(Stream fs, long dirStart, long tableSize,
        string contextPath)
    {
        List<EntryInfo> entries = new();
        // A zero-size directory entry is a real-world xdvdfs quirk (an empty
        // directory with no table on disk); it lists as empty rather than
        // failing the bound check below.
        if (tableSize <= 0)
            return entries;

        Stack<long> stack = new();
        stack.Push(0); // Start at offset 0

        // Hardening (#16): every pushed offset is visited at most once — a corrupt
        // cycle (or DAG-shaped offsets fanning out exponentially) fails fast
        // with a named error instead of looping until OOM.
        HashSet<long> visited = new();

        Span<byte> shortBuf = stackalloc byte[2];
        Span<byte> intBuf = stackalloc byte[4];
        Span<byte> byteBuf = stackalloc byte[1];
        Span<byte> headerRest = stackalloc byte[12];

        while (stack.Count > 0)
        {
            long offset = stack.Pop();
            long absOffset = dirStart + offset;
            if (absOffset < dirStart || absOffset >= fs.Length || absOffset >= dirStart + tableSize)
            {
                string where = absOffset < 0 || absOffset >= fs.Length
                    ? "outside the image"
                    : "outside the directory table";
                throw new XisoFormatException(
                    $"invalid TOC entry at '{contextPath}': child offset {offset} (seek {absOffset}) " +
                    $"points {where} (table at {dirStart}, size {tableSize}, image length {fs.Length}).");
            }

            if (!visited.Add(absOffset))
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{contextPath}': directory cycle detected — entry at offset {absOffset} was already visited.");
            }

            if (visited.Count > Constants.MaxTocEntriesPerTable)
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{contextPath}': too many entries in one directory table " +
                    $"(>{Constants.MaxTocEntriesPerTable}, possible corrupt offset chain).");
            }

            fs.Seek(absOffset, SeekOrigin.Begin);

            // SEC-01/TEST-01 (XboxKit #4 analogue): the entry header and name must
            // fit inside both the directory table and the image. A truncated table
            // must fail with a named TOC error instead of reading adjacent file
            // data or surfacing a bare end-of-stream from the ushort reader.
            if (offset > tableSize - Constants.FilenameOffset)
            {
                throw new IOException(
                    $"invalid TOC entry at '{contextPath}': entry header at offset {offset} exceeds directory table size {tableSize}.");
            }

            if (absOffset > fs.Length - Constants.FilenameOffset)
            {
                throw new IOException(
                    $"invalid TOC entry at '{contextPath}': entry header at offset {offset} (seek {absOffset}) points outside the image (length {fs.Length}).");
            }

            ReadExact(fs, shortBuf);
            ushort lOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);

            // Empty directory — xdvdfs fills with 0xFF or 0x00 (14 bytes all same). Original
            // code only handled 0xFFFF; 0x0000 needs a 14-byte check to distinguish a valid
            // entry whose left child offset is 0 (no left child) from a truly empty table.
            if (lOffset == Constants.PadShort && offset == 0)
                continue;

            if (lOffset == Constants.EmptyDirectorySentinel && offset == 0)
            {
                long peekPos = fs.Position;
                bool isAllZeros;
                try
                {
                    ReadExact(fs, headerRest);
                    isAllZeros = headerRest[0] == 0 && headerRest[1] == 0 && headerRest[2] == 0 &&
                                 headerRest[3] == 0 && headerRest[4] == 0 && headerRest[5] == 0 &&
                                 headerRest[6] == 0 && headerRest[7] == 0 && headerRest[8] == 0 &&
                                 headerRest[9] == 0 && headerRest[10] == 0 && headerRest[11] == 0;
                }
                catch
                {
                    isAllZeros = false;
                }

                fs.Seek(peekPos, SeekOrigin.Begin);

                if (isAllZeros)
                    continue;
            }

            // Read right offset
            ReadExact(fs, shortBuf);
            ushort rOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);

            ReadExact(fs, intBuf);
            uint startSector = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);

            ReadExact(fs, intBuf);
            uint fileSize = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);

            ReadExact(fs, byteBuf);
            byte attributes = Constants.MaskAttributes(byteBuf[0]);

            ReadExact(fs, byteBuf);
            byte filenameLength = byteBuf[0];

            if (offset > tableSize - Constants.FilenameOffset - filenameLength)
            {
                throw new IOException(
                    $"invalid TOC entry at '{contextPath}': filename at offset {offset} (length {filenameLength}) exceeds directory table size {tableSize}.");
            }

            if (absOffset > fs.Length - Constants.FilenameOffset - filenameLength)
            {
                throw new IOException(
                    $"invalid TOC entry at '{contextPath}': filename at offset {offset} (length {filenameLength}) points outside the image (length {fs.Length}).");
            }

            byte[] nameBuf = new byte[filenameLength];
            ReadExact(fs, nameBuf);
            string filename = Latin1Encoding.Instance.GetString(nameBuf);

            // Parity with TraverseXiso (BUG-LIB-021): separator-bearing names
            // abort the walk instead of flowing into Path.Combine, where they
            // would escape the destination. Only the structural rule applies
            // here — listing/entry lookups never create host paths, so a
            // colon or trailing dot stays listable on Windows like the
            // reference tool.
            if (XisoEntryNames.IsStructurallyInvalidEntryName(filename))
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{contextPath}': filename '{filename}' is empty or contains a path separator.");
            }

            // Skip "." and ".." entries
            if (string.Equals(filename, ".", StringComparison.Ordinal) ||
                string.Equals(filename, "..", StringComparison.Ordinal))
            {
                // Still need to traverse children
                if (rOffset != 0 && rOffset != Constants.PadShort)
                    stack.Push((long)rOffset * Constants.DwordSize);
                if (lOffset != 0 && lOffset != Constants.PadShort)
                    stack.Push((long)lOffset * Constants.DwordSize);
                continue;
            }

            bool isDir = (attributes & Constants.AttributeDir) != 0;

            entries.Add(new EntryInfo(
                filename,
                isDir,
                startSector,
                isDir ? 0u : fileSize,
                attributes,
                lOffset,
                rOffset));

            // Push children onto stack (right first so left is processed first - preorder)
            if (rOffset != 0 && rOffset != Constants.PadShort)
                stack.Push((long)rOffset * Constants.DwordSize);

            if (lOffset != 0 && lOffset != Constants.PadShort)
                stack.Push((long)lOffset * Constants.DwordSize);
        }

        return entries;
    }

    /// <summary>
    /// Reads exactly <paramref name="buffer"/>.Length bytes from the stream,
    /// retrying until the buffer is full or EOF is reached.
    /// </summary>
    /// <exception cref="IOException">
    /// Thrown when EOF is reached before the buffer is fully populated.
    /// </exception>
    private static void ReadExact(Stream fs, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = fs.Read(buffer[offset..]);
            if (read <= 0)
                throw new IOException($"Read error: expected {buffer.Length} bytes, got {offset}");

            offset += read;
        }
    }
}

// ExtractErrorException is defined in ExtractErrorException.cs
