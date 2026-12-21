using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using XISOSharp.BlockDevice;
using XISOSharp.DataStructures;
using XISOSharp.Interfaces;
using XISOSharp.Logging;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// Provides methods for creating and rewriting XISO disc images from
/// a local file system or an existing AVL tree built from a source ISO.
/// </summary>
public static class XisoWriter
{
    // NOTE: no [ThreadStatic] scratch state (BUG-LIB-010). The XBE media-enable
    // searcher is a method local in WriteTreeFile below, so pooled-thread reuse
    // and Task.Run-based callers can never observe a stale instance.

    /// <summary>
    /// Byte length to pack for a host file. <see cref="FileInfo.Length"/>
    /// reports the link itself (0 on Windows) for a file symlink rather than
    /// its target, while the packer streams the target's bytes — resolve to
    /// the final target so size and content agree (BUG-LIB-026).
    /// </summary>
    internal static long PackedFileLength(FileInfo fi)
    {
        if ((fi.Attributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint &&
            fi.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
        {
            return target.Length;
        }

        return fi.Length;
    }

    /// <summary>
    /// Creates or rewrites an XISO image. When <paramref name="inRoot"/> is <c>null</c>,
    /// builds an AVL tree from the local file system and creates a new ISO.
    /// Otherwise, rewrites the ISO using the pre-built AVL tree and source stream.
    /// </summary>
    /// <param name="rootDirectory">
    /// Source directory for creation, or base name for rewrite mode.
    /// </param>
    /// <param name="outputDirectory">
    /// Directory where the output ISO file is written.
    /// When <c>null</c>, the current working directory is used.
    /// </param>
    /// <param name="inRoot">
    /// Pre-built AVL tree root. When <c>null</c>, the tree is generated from the file system.
    /// </param>
    /// <param name="sourceStream">
    /// Source ISO stream for reading file data in rewrite mode;
    /// <c>null</c> when creating from a file system.
    /// </param>
    /// <param name="outIsoPath">
    /// Receives the full path of the created output ISO file.
    /// </param>
    /// <param name="inName">
    /// Explicit output filename, used verbatim: relative names resolve against
    /// <paramref name="outputDirectory"/>, rooted paths are kept as-is. When
    /// <c>null</c>, the directory name plus <c>.iso</c> is used.
    /// </param>
    /// <param name="progressCallback">
    /// Optional callback invoked with (<c>currentBytes</c>, <c>totalBytes</c>) during write.
    /// </param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="prependSectors">
    /// Optional number of 2048-byte sectors to prepend to the output image before the
    /// XISO filesystem begins, leaving room for a video partition (e.g. for Redump-style
    /// reconstruction). Sector numbers stored in directory entries remain partition-relative;
    /// only the physical file positions shift by <c>prependSectors * SectorSize</c>.
    /// </param>
    /// <param name="excludePatterns">
    /// Optional glob patterns of files and directories to omit from the image when creating
    /// from a file system. Paths are matched relative to <paramref name="rootDirectory"/>
    /// using <c>/</c> separators (see <see cref="GlobMatcher"/> for the supported syntax).
    /// Excluded directories are not recursed into. Ignored in rewrite mode.
    /// When <see cref="Logger.RemoveSystemUpdate"/> is set, the pattern
    /// <c>**/$SystemUpdate/**</c> is implicitly added.
    /// </param>
    /// <param name="progress">
    /// Optional structured progress channel. Receives <see cref="ProgressInfo"/> events:
    /// <see cref="ProgressInfoType.FileCount"/> and <see cref="ProgressInfoType.DirCount"/>
    /// before writing starts, <see cref="ProgressInfoType.DirAdded"/> /
    /// <see cref="ProgressInfoType.FileAdded"/> as entries are written, and
    /// <see cref="ProgressInfoType.FinishedPacking"/> when the image is complete.
    /// </param>
    /// <param name="fileTime">
    /// Optional fixed FILETIME for the volume descriptor (deterministic output, TODO #2;
    /// <c>0</c> matches xdvdfs deterministic images). When <c>null</c> (default), the
    /// current time is written for new images, or the source timestamp is preserved
    /// in rewrite mode.
    /// </param>
    /// <param name="sourceDiscLseek">
    /// Disc lseek offset of <paramref name="sourceStream"/> (from
    /// <c>XisoReader.VerifyXiso</c>), used in rewrite mode to locate the source
    /// volume timestamp and file payloads. Passed explicitly — never read back
    /// from the <c>Logger.XboxDiscLseek</c> legacy mirror — so concurrent
    /// rewrites of images with different offsets cannot cross-read each other's
    /// value (BUG-LIB-013).
    /// </param>
    /// <param name="layout">
    /// Optional explicit sector layout (PlanToEnhance Phase 8). Matching files and
    /// directory tables are written at their requested sectors; entries not in the
    /// layout are allocated first-fit around them. <c>null</c> keeps the historical
    /// contiguous layout.
    /// </param>
    /// <returns>0 on success, 1 on error.</returns>
    /// <remarks>
    /// Concurrent calls from multiple threads are safe and independent: the
    /// source and caller-supplied tree paths are resolved to absolute host paths,
    /// per-operation progress counters are used and no process-wide lock is taken,
    /// so creating never reads or changes the process working directory.
    /// </remarks>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int CreateXiso(
        string rootDirectory,
        string? outputDirectory,
        AvlNode? inRoot,
        Stream? sourceStream,
        out string? outIsoPath,
        string? inName,
        ProgressCallback? progressCallback,
        CancellationToken cancellationToken = default,
        int? prependSectors = null,
        IReadOnlyList<string>? excludePatterns = null,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        long sourceDiscLseek = 0,
        XisoLayoutSpec? layout = null,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        return CreateXisoCore(rootDirectory, outputDirectory, inRoot, sourceStream,
            out outIsoPath, inName, progressCallback, cancellationToken, prependSectors,
            excludePatterns, progress, fileTime, sourceDiscLseek, layout);
    }

#pragma warning disable CS1573 // Overload is documented by the main CreateXiso method.
    /// <summary>
    /// <inheritdoc cref="CreateXiso(string,string?,AvlNode?,Stream?,out string?,string?,ProgressCallback?,CancellationToken,int?,IReadOnlyList{string}?,IProgress{ProgressInfo}?,ulong?,long,XisoLayoutSpec?, XisoLogOptions?)"/>
    /// </summary>
    /// <param name="symlinkMode">
    /// How file and directory links are treated while building the source tree.
    /// The default keeps the historical behavior: file links follow their target
    /// and directory reparse points are skipped.
    /// </param>
    public static int CreateXiso(
        string rootDirectory,
        string? outputDirectory,
        AvlNode? inRoot,
        Stream? sourceStream,
        out string? outIsoPath,
        string? inName,
        ProgressCallback? progressCallback,
        CancellationToken cancellationToken,
        int? prependSectors,
        IReadOnlyList<string>? excludePatterns,
        IProgress<ProgressInfo>? progress,
        ulong? fileTime,
        long sourceDiscLseek,
        XisoLayoutSpec? layout,
        SymlinkMode symlinkMode,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        return CreateXisoCore(rootDirectory, outputDirectory, inRoot, sourceStream,
            out outIsoPath, inName, progressCallback, cancellationToken, prependSectors,
            excludePatterns, progress, fileTime, sourceDiscLseek, layout, symlinkMode: symlinkMode);
    }
#pragma warning restore CS1573

    /// <summary>
    /// Creates or rewrites an XISO image with an explicit create-time host name
    /// policy (warn, sanitize or auto-rename collisions).
    /// </summary>
    /// <param name="rootDirectory">Source directory for creation, or base name for rewrite mode.</param>
    /// <param name="outputDirectory">Directory where the output ISO file is written.</param>
    /// <param name="inRoot">Pre-built AVL tree root for rewrite mode, or <c>null</c> for creation.</param>
    /// <param name="sourceStream">Source ISO stream for rewrite mode, or <c>null</c> for creation.</param>
    /// <param name="outIsoPath">Receives the written ISO path.</param>
    /// <param name="inName">Explicit output filename, or <c>null</c> to derive it.</param>
    /// <param name="namePolicy">How host/source component names are handled.</param>
    /// <param name="progressCallback">Optional byte-progress callback.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="prependSectors">Optional empty sectors prepended before the filesystem.</param>
    /// <param name="excludePatterns">Optional exclude globs for source walks.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="fileTime">Optional fixed volume-descriptor FILETIME.</param>
    /// <param name="sourceDiscLseek">Disc lseek offset for rewrite streams.</param>
    /// <param name="layout">Optional explicit sector layout.</param>
    /// <param name="symlinkMode">How file and directory links are treated during source walks.</param>
    /// <returns>0 on success, 1 on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int CreateXiso(
        string rootDirectory,
        string? outputDirectory,
        AvlNode? inRoot,
        Stream? sourceStream,
        out string? outIsoPath,
        string? inName,
        CreateNamePolicy namePolicy,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        int? prependSectors = null,
        IReadOnlyList<string>? excludePatterns = null,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        long sourceDiscLseek = 0,
        XisoLayoutSpec? layout = null,
        SymlinkMode symlinkMode = SymlinkMode.Follow,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        return CreateXisoCore(rootDirectory, outputDirectory, inRoot, sourceStream,
            out outIsoPath, inName, progressCallback, cancellationToken, prependSectors,
            excludePatterns, progress, fileTime, sourceDiscLseek, layout, symlinkMode: symlinkMode,
            namePolicy: namePolicy);
    }

    /// <summary>
    /// Creates or rewrites an XISO image with an explicit create-time host name
    /// policy and name-byte charset (Latin-1 default or Windows-1252).
    /// </summary>
    /// <param name="rootDirectory">Source directory for creation, or base name for rewrite mode.</param>
    /// <param name="outputDirectory">Directory where the output ISO file is written.</param>
    /// <param name="inRoot">Pre-built AVL tree root for rewrite mode, or <c>null</c> for creation.</param>
    /// <param name="sourceStream">Source ISO stream for rewrite mode, or <c>null</c> for creation.</param>
    /// <param name="outIsoPath">Receives the written ISO path.</param>
    /// <param name="inName">Explicit output filename, or <c>null</c> to derive it.</param>
    /// <param name="namePolicy">How host/source component names are handled.</param>
    /// <param name="nameCharset">How host component names map to XDVDFS bytes.</param>
    /// <param name="progressCallback">Optional byte-progress callback.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="prependSectors">Optional empty sectors prepended before the filesystem.</param>
    /// <param name="excludePatterns">Optional exclude globs for source walks.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="fileTime">Optional fixed volume-descriptor FILETIME.</param>
    /// <param name="sourceDiscLseek">Disc lseek offset for rewrite streams.</param>
    /// <param name="layout">Optional explicit sector layout.</param>
    /// <param name="symlinkMode">How file and directory links are treated during source walks.</param>
    /// <returns>0 on success, 1 on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int CreateXiso(
        string rootDirectory,
        string? outputDirectory,
        AvlNode? inRoot,
        Stream? sourceStream,
        out string? outIsoPath,
        string? inName,
        CreateNamePolicy namePolicy,
        XisoNameCharset nameCharset,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        int? prependSectors = null,
        IReadOnlyList<string>? excludePatterns = null,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        long sourceDiscLseek = 0,
        XisoLayoutSpec? layout = null,
        SymlinkMode symlinkMode = SymlinkMode.Follow,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        return CreateXisoCore(rootDirectory, outputDirectory, inRoot, sourceStream,
            out outIsoPath, inName, progressCallback, cancellationToken, prependSectors,
            excludePatterns, progress, fileTime, sourceDiscLseek, layout, symlinkMode: symlinkMode,
            namePolicy: namePolicy, nameCharset: nameCharset);
    }

    /// <summary>
    /// Creates an XISO image from a caller-supplied source filesystem with an
    /// explicit create-time host name policy.
    /// </summary>
    public static int CreateXiso(
        ISourceFilesystem sourceFilesystem,
        string sourceRoot,
        string? outputDirectory,
        out string? outIsoPath,
        string? inName,
        CreateNamePolicy namePolicy,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? excludePatterns = null,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFilesystem);
        ArgumentNullException.ThrowIfNull(sourceRoot);
        using IDisposable logScope = XisoLogScope.Begin(log);
        return CreateXisoCore(sourceRoot, outputDirectory, null, null,
            out outIsoPath, inName, progressCallback, cancellationToken,
            excludePatterns: excludePatterns, progress: progress, fileTime: fileTime,
            layout: layout, sourceFilesystem: sourceFilesystem, namePolicy: namePolicy);
    }

    /// <summary>
    /// Creates an XISO image from a caller-supplied source filesystem instead of
    /// a local directory. The tree is enumerated through
    /// <see cref="ISourceFilesystem"/> and file data is read through
    /// <see cref="ISourceFilesystem.OpenRead(string)"/>, so no host source path
    /// is required (PlanToEnhance LIB-01). Output remains a local host path.
    /// </summary>
    /// <param name="sourceFilesystem">Source store to pack.</param>
    /// <param name="sourceRoot">
    /// Root-relative directory to start from (empty or <c>"/"</c> for the whole
    /// store). Its leaf name becomes the volume name, matching a host directory.
    /// </param>
    /// <param name="outputDirectory">Host directory receiving the image, or <c>null</c> for the caller's CWD.</param>
    /// <param name="outIsoPath">Receives the written image path.</param>
    /// <param name="inName">Output file name (including extension); when <c>null</c>, derived from the source root plus <c>.iso</c>.</param>
    /// <param name="progressCallback">Optional byte-progress callback.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="excludePatterns">Optional glob patterns matched against source-root-relative paths.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="fileTime">Optional fixed FILETIME for deterministic output.</param>
    /// <param name="layout">Optional explicit sector layout.</param>
    /// <param name="log">Optional per-call log sink (LIB-02).</param>
    /// <returns>0 on success, 1 on error.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sourceFilesystem"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException"><paramref name="sourceRoot"/> is <c>null</c>.</exception>
    /// <exception cref="DirectoryNotFoundException">The source root does not exist.</exception>
    public static int CreateXiso(
        ISourceFilesystem sourceFilesystem,
        string sourceRoot,
        string? outputDirectory,
        out string? outIsoPath,
        string? inName,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? excludePatterns = null,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFilesystem);
        ArgumentNullException.ThrowIfNull(sourceRoot);
        using IDisposable logScope = XisoLogScope.Begin(log);
        return CreateXisoCore(sourceRoot, outputDirectory, null, null,
            out outIsoPath, inName, progressCallback, cancellationToken,
            excludePatterns: excludePatterns, progress: progress, fileTime: fileTime,
            layout: layout, sourceFilesystem: sourceFilesystem);
    }

    /// <summary>
    /// Creates an XISO image from a host directory directly onto a seekable
    /// writable stream without creating an intermediate host file. The caller's
    /// output stream remains open.
    /// </summary>
    /// <param name="rootDirectory">Source directory to pack.</param>
    /// <param name="output">Writable, seekable destination stream.</param>
    /// <param name="volumeName">Optional volume root name; derived from the source directory when <c>null</c>.</param>
    /// <param name="progressCallback">Optional byte-progress callback.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="prependSectors">Optional empty sectors prepended before the filesystem.</param>
    /// <param name="excludePatterns">Optional exclude glob patterns.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="fileTime">Optional fixed volume-descriptor FILETIME.</param>
    /// <param name="layout">Optional explicit sector layout.</param>
    /// <param name="symlinkMode">How file and directory links are treated.</param>
    /// <param name="namePolicy">How host component names are resolved.</param>
    /// <returns>0 on success, 1 on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int CreateXiso(
        string rootDirectory,
        Stream output,
        string? volumeName = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        int? prependSectors = null,
        IReadOnlyList<string>? excludePatterns = null,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        SymlinkMode symlinkMode = SymlinkMode.Follow,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        return CreateXisoCore(rootDirectory, null, null, null, out _, null, progressCallback, cancellationToken,
            prependSectors, excludePatterns, progress, fileTime, layout: layout, symlinkMode: symlinkMode,
            namePolicy: namePolicy, outputStream: output, volumeNameOverride: volumeName);
    }

    /// <summary>
    /// Creates an XISO image from a host directory directly onto an
    /// <see cref="IBlockDevice"/> destination without a temporary file.
    /// </summary>
    public static int CreateXiso(
        string rootDirectory,
        IBlockDevice outputDevice,
        string? volumeName = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        int? prependSectors = null,
        IReadOnlyList<string>? excludePatterns = null,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        SymlinkMode symlinkMode = SymlinkMode.Follow,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(outputDevice);
        using IDisposable logScope = XisoLogScope.Begin(log);
        using WritableBlockDeviceStream output = new(outputDevice);
        return CreateXisoCore(rootDirectory, null, null, null, out _, null, progressCallback, cancellationToken,
            prependSectors, excludePatterns, progress, fileTime, layout: layout, symlinkMode: symlinkMode,
            namePolicy: namePolicy, outputStream: output, volumeNameOverride: volumeName);
    }

    /// <summary>
    /// Creates or rewrites an XISO image directly onto a seekable writable stream.
    /// When <paramref name="inRoot"/> is <c>null</c>, the source directory is
    /// packed; otherwise the pre-built tree is rewritten from
    /// <paramref name="sourceStream"/>. The output stream remains open.
    /// </summary>
    public static int CreateXiso(
        string rootDirectory,
        AvlNode? inRoot,
        Stream? sourceStream,
        Stream output,
        string? volumeName = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        int? prependSectors = null,
        IReadOnlyList<string>? excludePatterns = null,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        long sourceDiscLseek = 0,
        XisoLayoutSpec? layout = null,
        SymlinkMode symlinkMode = SymlinkMode.Follow,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        return CreateXisoCore(rootDirectory, null, inRoot, sourceStream, out _, null, progressCallback, cancellationToken,
            prependSectors, excludePatterns, progress, fileTime, sourceDiscLseek, layout, symlinkMode: symlinkMode,
            namePolicy: namePolicy, outputStream: output, volumeNameOverride: volumeName);
    }

    /// <summary>
    /// Creates or rewrites an XISO image directly onto an <see cref="IBlockDevice"/>.
    /// </summary>
    public static int CreateXiso(
        string rootDirectory,
        AvlNode? inRoot,
        Stream? sourceStream,
        IBlockDevice outputDevice,
        string? volumeName = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        int? prependSectors = null,
        IReadOnlyList<string>? excludePatterns = null,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        long sourceDiscLseek = 0,
        XisoLayoutSpec? layout = null,
        SymlinkMode symlinkMode = SymlinkMode.Follow,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(outputDevice);
        using IDisposable logScope = XisoLogScope.Begin(log);
        using WritableBlockDeviceStream output = new(outputDevice);
        return CreateXisoCore(rootDirectory, null, inRoot, sourceStream, out _, null, progressCallback, cancellationToken,
            prependSectors, excludePatterns, progress, fileTime, sourceDiscLseek, layout, symlinkMode: symlinkMode,
            namePolicy: namePolicy, outputStream: output, volumeNameOverride: volumeName);
    }

    /// <summary>
    /// Creates an XISO image from an <see cref="ISourceFilesystem"/> directly
    /// onto a seekable writable stream. The output stream remains open.
    /// </summary>
    public static int CreateXiso(
        ISourceFilesystem sourceFilesystem,
        string sourceRoot,
        Stream output,
        string? volumeName = null,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        int? prependSectors = null,
        IReadOnlyList<string>? excludePatterns = null,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFilesystem);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(sourceRoot);
        using IDisposable logScope = XisoLogScope.Begin(log);
        return CreateXisoCore(sourceRoot, null, null, null, out _, null, progressCallback, cancellationToken,
            prependSectors, excludePatterns, progress, fileTime, layout: layout, sourceFilesystem: sourceFilesystem,
            namePolicy: namePolicy, outputStream: output, volumeNameOverride: volumeName);
    }

    /// <summary>
    /// Creates an XISO image from an <see cref="ISourceFilesystem"/> directly
    /// onto an <see cref="IBlockDevice"/> destination.
    /// </summary>
    public static int CreateXiso(
        ISourceFilesystem sourceFilesystem,
        string sourceRoot,
        IBlockDevice outputDevice,
        string? volumeName = null,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        int? prependSectors = null,
        IReadOnlyList<string>? excludePatterns = null,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFilesystem);
        ArgumentNullException.ThrowIfNull(outputDevice);
        ArgumentNullException.ThrowIfNull(sourceRoot);
        using IDisposable logScope = XisoLogScope.Begin(log);
        using WritableBlockDeviceStream output = new(outputDevice);
        return CreateXisoCore(sourceRoot, null, null, null, out _, null, progressCallback, cancellationToken,
            prependSectors, excludePatterns, progress, fileTime, layout: layout, sourceFilesystem: sourceFilesystem,
            namePolicy: namePolicy, outputStream: output, volumeNameOverride: volumeName);
    }

    /// <summary>
    /// Core <c>CreateXiso</c> implementation. Resolves every source path up front
    /// and uses only per-operation state, so concurrent calls never change the
    /// working directory and never share counters or a lock.
    /// </summary>
    private static int CreateXisoCore(
        string rootDirectory,
        string? outputDirectory,
        AvlNode? inRoot,
        Stream? sourceStream,
        out string? outIsoPath,
        string? inName,
        ProgressCallback? progressCallback,
        CancellationToken cancellationToken = default,
        int? prependSectors = null,
        IReadOnlyList<string>? excludePatterns = null,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        long sourceDiscLseek = 0,
        XisoLayoutSpec? layout = null,
        ISourceFilesystem? sourceFilesystem = null,
        bool strictNames = false,
        SymlinkMode symlinkMode = SymlinkMode.Follow,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        Stream? outputStream = null,
        string? volumeNameOverride = null,
        XisoNameCharset nameCharset = XisoNameCharset.Latin1)
    {
        cancellationToken.ThrowIfCancellationRequested();
        outIsoPath = null;
        bool streamOutput = outputStream != null;
        if (streamOutput)
        {
            if (!outputStream!.CanWrite || !outputStream.CanSeek)
            {
                throw new ArgumentException("Output stream must be writable and seekable.", nameof(outputStream));
            }

            if (ReferenceEquals(outputStream, sourceStream))
                throw new ArgumentException("Source and output streams must be different.", nameof(outputStream));
        }

        int err = 0;
        // Declared before any `goto cleanup` path so the cleanup helper can
        // always read it (Todo #53).
        string? partialOutput = null;

        if (inRoot == null && sourceFilesystem == null && string.IsNullOrEmpty(rootDirectory))
        {
            // The old chdir-based walk rejected an empty source with
            // ArgumentException; keep that contract now that paths are resolved.
            throw new ArgumentException("Source directory must not be empty.", nameof(rootDirectory));
        }

        if (prependSectors is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(prependSectors), prependSectors.Value,
                "Prepend sectors must be non-negative.");
        }

        long prependOffset = (long)(prependSectors ?? 0) * Constants.SectorSize;

        // Compatibility reset for the static Logger mirror; the writer's own
        // logic and progress callback use per-operation state below.
        Logger.TotalBytes = Logger.TotalFiles = 0;

        string cwd = Directory.GetCurrentDirectory();

        // Resolve the source once against the caller's CWD. The create path uses
        // absolute host paths throughout, so it never changes or re-reads the
        // process working directory (TODO #22).
        string? sourceRootPath = null;
        string? fullSourceForValidation = null;
        string virtualSourceRoot = string.Empty;
        if (sourceFilesystem != null)
        {
            // Virtual stores use root-relative paths, never host paths. Validate
            // the root up front so a missing path fails before any output exists.
            virtualSourceRoot = rootDirectory.Replace('\\', '/').Trim('/');
            if (!sourceFilesystem.DirectoryExists(virtualSourceRoot))
            {
                throw new DirectoryNotFoundException(
                    $"Source directory not found in the source filesystem: '{rootDirectory}'.");
            }
        }
        else if (inRoot == null)
        {
            try
            {
                sourceRootPath = Path.IsPathRooted(rootDirectory)
                    ? Path.GetFullPath(rootDirectory)
                    : Path.GetFullPath(Path.Combine(cwd, rootDirectory));
                fullSourceForValidation = Path.TrimEndingDirectorySeparator(sourceRootPath);
                if (fullSourceForValidation.Length == 0)
                    fullSourceForValidation = cwd;
            }
            catch
            {
                sourceRootPath = null;
                fullSourceForValidation = null;
            }
        }

        string isoName;
        string isoDir;
        // Default output for a cwd source (`-c .` / `-c ..`): the source's
        // parent, mirroring `-c <leaf>` run from that parent. Writing it into
        // the source itself would trip the #55 same-leaf collision guard below.
        string? defaultOutputDirectory = null;

        if (sourceFilesystem != null)
        {
            int slashPos = virtualSourceRoot.LastIndexOf('/') + 1;
            isoDir = virtualSourceRoot[slashPos..];
            if (isoDir.Length == 0 || isoDir is "." or "..")
            {
                isoDir = "root";
            }

            isoName = inName ?? isoDir;
        }
        else if (inRoot == null)
        {
            string dir = rootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            int slashPos = dir.LastIndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) + 1;
            isoDir = dir[slashPos..];

            bool isFilesystemRoot = false;
            try
            {
                string fullSource = Path.GetFullPath(rootDirectory);
                string? pathRoot = Path.GetPathRoot(fullSource);
                isFilesystemRoot = !string.IsNullOrEmpty(pathRoot) &&
                    string.Equals(XisoPaths.TrimTrailingSeparators(fullSource).TrimEnd(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        pathRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        XisoPaths.PathComparison);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                Logger.LogDebug($"Source root probe failed for '{rootDirectory}': {ex.Message}");
            }

            if (isoDir is "." or ".." || string.IsNullOrEmpty(isoDir) || isFilesystemRoot)
            {
                // A relative source such as `-c .` / `-c ..` or a filesystem root
                // has no usable last input component; use the resolved directory's
                // own name (falling back to "root") and default output to its parent.
                string resolvedSource = Path.TrimEndingDirectorySeparator(sourceRootPath ?? rootDirectory);
                isoDir = Path.GetFileName(resolvedSource);
                if (string.IsNullOrEmpty(isoDir))
                    isoDir = "root";

                try
                {
                    defaultOutputDirectory = Path.GetDirectoryName(resolvedSource);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    Logger.LogDebug($"Source parent resolve failed: {ex.Message}");
                }
            }

            isoName = inName ?? isoDir;
        }
        else
        {
            isoDir = rootDirectory;
            isoName = inName ?? rootDirectory;
        }

        if (string.IsNullOrEmpty(isoDir))
        {
            isoDir = Constants.PathCharStr;
        }

        string xisoPath;
        if (streamOutput)
        {
            if (!string.IsNullOrEmpty(volumeNameOverride))
            {
                isoDir = volumeNameOverride;
                isoName = volumeNameOverride;
            }

            if (string.IsNullOrEmpty(isoName))
                isoName = isoDir;
            if (string.IsNullOrEmpty(isoDir))
                isoDir = isoName;
            xisoPath = "<stream>";
            Logger.Log($"{(inRoot != null ? "rewriting" : "\ncreating")} {isoName}:\n\n");
        }
        else
        {
            // The parent fallback applies only to the derived default name: an
            // explicit name without a directory still means "the caller's CWD".
            outputDirectory ??= (inName == null ? defaultOutputDirectory : null) ?? cwd;

            // Never trim into a filesystem root: `-d C:\` (batch scripts love
            // trailing backslashes, upstream #61) must stay `C:\`, not become the
            // drive-relative `C:` that Path.Combine would then mis-resolve.
            outputDirectory = XisoPaths.TrimTrailingSeparators(outputDirectory);

            // A relative output directory resolves against the caller's CWD; the
            // collision check below uses the same resolved base.
            if (!Path.IsPathRooted(outputDirectory))
            {
                try
                {
                    outputDirectory = Path.GetFullPath(Path.Combine(cwd, outputDirectory));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    // Leave the relative form: the write phase surfaces the natural error.
                    Logger.LogDebug($"Output directory resolve failed for '{outputDirectory}': {ex.Message}");
                }
            }

            if (string.IsNullOrEmpty(isoName))
            {
                isoName = "root";
            }
            else if (OperatingSystem.IsWindows() && !Path.IsPathRooted(isoName) && isoName.Length > 1 && isoName[1] == ':')
            {
                // A custom -o name is used verbatim: rooted paths keep their drive
                // letter (Path.Combine already replaces the output directory), while
                // the historical drive-relative form is normalized as before.
                isoName = isoName[1..];
            }

            xisoPath = Path.Combine(outputDirectory, isoName + (inName != null ? "" : ".iso"));

            // #55 - Cannot generate ISO when output path equals input directory.
            if (inRoot == null && fullSourceForValidation != null)
            {
                string fullOutput = Path.IsPathRooted(xisoPath)
                    ? Path.GetFullPath(xisoPath)
                    : Path.GetFullPath(Path.Combine(cwd, xisoPath));
                ValidateOutputNotColliding(fullSourceForValidation, fullOutput);
            }

            Logger.Log($"{(inRoot != null ? "rewriting" : "\ncreating")} {isoName}{(inName != null ? "" : ".iso")}:\n\n");
        }

        AvlNode root = new() { Filename = isoDir, StartSector = Constants.RootDirectorySector };

        // Caller-supplied trees without a source stream are resolved once against
        // the caller's CWD (the legacy cwd-relative contract), so the write walk
        // never needs to change the process working directory.
        if (inRoot != null && sourceStream == null)
        {
            string hostRoot = Path.Combine(cwd, isoDir);
            if (!string.IsNullOrEmpty(rootDirectory))
            {
                try
                {
                    hostRoot = Path.IsPathRooted(rootDirectory)
                        ? Path.GetFullPath(rootDirectory)
                        : Path.GetFullPath(Path.Combine(cwd, rootDirectory));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    Logger.LogDebug($"Source root resolve failed for '{rootDirectory}': {ex.Message}");
                }
            }

            AssignHostPaths(inRoot, hostRoot);
        }

        long totalBytes = 0;

        if (inRoot != null)
        {
            root.Subdirectory = inRoot;
            TreeTotals totals = new();
            AvlTree.AvlTraverseDepthFirst(inRoot, CalculateTotalFilesAndBytes, totals,
                AvlTraversalMethod.Prefix, 0);
            totalBytes = totals.Bytes;
        }
        else
        {
            int n = 0;
            int filesSkipped = 0;
            Logger.Log("generating avl tree from filesystem: ");
            Logger.Flush();

            // The -s flag (skip $SystemUpdate) becomes an implicit exclude pattern.
            IReadOnlyList<string>? effectivePatterns = excludePatterns;
            if (Logger.RemoveSystemUpdate)
            {
                List<string> patterns = new() { "**/$SystemUpdate/**" };
                if (excludePatterns != null)
                {
                    patterns.AddRange(excludePatterns);
                }

                effectivePatterns = patterns;
            }

            err = sourceFilesystem != null
                ? GenerateAvlTreeSource(ref root.Subdirectory, ref n, ref filesSkipped,
                    sourceFilesystem, virtualSourceRoot, ref totalBytes, effectivePatterns, namePolicy, nameCharset)
                : GenerateAvlTreeLocal(ref root.Subdirectory, ref n, ref filesSkipped,
                    sourceRootPath ?? rootDirectory, ref totalBytes, effectivePatterns, symlinkMode: symlinkMode,
                    namePolicy: namePolicy, nameCharset: nameCharset);

            for (int i = 0; i < n; i++) Logger.Log("\b");
            for (int i = 0; i < n; i++) Logger.Log(" ");
            for (int i = 0; i < n; i++) Logger.Log("\b");

            Logger.Log($"{(err != 0 ? "failed!" : "[OK]")}\n\n");

            if (filesSkipped > 0)
            {
                Logger.LogErr(
                    $"warning: {filesSkipped.ToString(CultureInfo.InvariantCulture)} file(s)/director(y/ies) skipped due to access errors.\n");
            }
        }

        if (err != 0) goto cleanup;

        ValidateXboxNames(root.Subdirectory, string.Empty, strictNames, nameCharset);

        cancellationToken.ThrowIfCancellationRequested();

        if (progress != null)
        {
            (int fileCount, int dirCount) = CountTreeEntries(root.Subdirectory);
            progress.Report(new ProgressInfo(ProgressInfoType.FileCount, Count: fileCount));
            progress.Report(new ProgressInfo(ProgressInfoType.DirCount, Count: dirCount));
        }

        progressCallback?.Invoke(0, totalBytes);
        long finalTotal = totalBytes;

        uint startSector = root.StartSector;

        AvlTree.AvlTraverseDepthFirst(root, CalculateDirectoryRequirements, null,
            AvlTraversalMethod.Prefix, 0);

        OffsetCalcContext offsetCtx = CreateOffsetContext(root, startSector, prependOffset, layout);
        AvlTree.AvlTraverseDepthFirst(root, static (n, c, _) =>
        {
            CalculateDirectoryOffsets(n, (OffsetCalcContext)c!);
            return 0;
        }, offsetCtx, AvlTraversalMethod.Prefix, 0);

        // Every file and table extent is placed now, so the final image length is
        // known before the data phase: pre-size the output once instead of growing
        // it sector by sector (PlanToEnhance Phase 7).
        long preallocatedLength = PreallocatedImageLength(offsetCtx, prependOffset);

        int bufSize = Math.Max(Constants.ReadWriteBufferSize, Constants.HeaderOffset);
        byte[] buf = new byte[bufSize];

        try
        {
            using Stream? ownedOutput = streamOutput
                ? null
                : new FileStream(xisoPath,
                    new FileStreamOptions
                    {
                        Mode = FileMode.Create,
                        Access = FileAccess.ReadWrite,
                        Share = FileShare.None,
                        BufferSize = 65536,
                        Options = FileOptions.SequentialScan
                    });
            Stream xisoFs = streamOutput ? outputStream! : ownedOutput!;
            if (streamOutput)
            {
                PrepareExternalOutput(xisoFs, preallocatedLength);
            }
            else
            {
                outIsoPath = xisoPath;
                partialOutput = xisoPath;
                SparseFile.Prepare((FileStream)xisoFs, preallocatedLength);
            }

            if (prependOffset > 0)
            {
                // The filesystem starts after the video partition / header area.
                xisoFs.Seek(prependOffset, SeekOrigin.Begin);
            }

            Array.Clear(buf, 0, Constants.HeaderOffset);
            xisoFs.Write(buf, 0, Constants.HeaderOffset);

            byte[] magicBytes = Encoding.ASCII.GetBytes(Constants.HeaderData);
            xisoFs.Write(magicBytes, 0, Constants.HeaderDataLength);

            Span<byte> leBuf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(leBuf, root.StartSector);
            xisoFs.Write(leBuf);

            BinaryPrimitives.WriteUInt32LittleEndian(leBuf, root.FileSize);
            xisoFs.Write(leBuf);

            if (inRoot != null && sourceStream != null)
            {
                if (fileTime.HasValue)
                {
                    Span<byte> ftBuf = stackalloc byte[8];
                    FileTimeHelper.WriteFileTime(ftBuf, fileTime.Value);
                    xisoFs.Write(ftBuf);
                    ftBuf.Clear();
                }
                else
                {
                    long headerBase = XisoReader.TryFindHeaderBase(sourceStream, sourceDiscLseek,
                        out long detectedHeader)
                        ? detectedHeader
                        : sourceDiscLseek + Constants.HeaderOffset;
                    sourceStream.Seek(headerBase + Constants.HeaderDataLength +
                                      Constants.SectorOffsetSize + Constants.DirTableSize,
                        SeekOrigin.Begin);
                    Span<byte> ftBuf = stackalloc byte[8];
                    sourceStream.ReadExactly(ftBuf);
                    xisoFs.Write(ftBuf);
                    ftBuf.Clear();
                }
            }
            else
            {
                Span<byte> ftBuf = stackalloc byte[8];
                if (fileTime.HasValue)
                    FileTimeHelper.WriteFileTime(ftBuf, fileTime.Value);
                else
                    FileTimeHelper.WriteFileTimeNow(ftBuf);
                xisoFs.Write(ftBuf);
            }

            Span<byte> unused = stackalloc byte[Constants.UnusedSize];
            unused.Clear();
            xisoFs.Write(unused);

            xisoFs.Write(magicBytes, 0, Constants.HeaderDataLength);

            root.Filename = isoDir;

            xisoFs.Seek(prependOffset + ((long)root.StartSector * Constants.SectorSize), SeekOrigin.Begin);

            WriteTreeContext wtContext = new()
            {
                XisoStream = xisoFs,
                Path = null,
                SourceStream = sourceStream,
                SourceFilesystem = sourceFilesystem,
                ProgressCallback = progressCallback,
                StructuredProgress = progress,
                FinalBytes = finalTotal,
                CancellationToken = cancellationToken,
                PrependOffset = prependOffset,
                SourceDiscLseek = sourceDiscLseek
            };

            AvlTree.AvlTraverseDepthFirst(root, WriteTreeCallback, wtContext,
                AvlTraversalMethod.Prefix, 0);

            // Compatibility mirror for the static Logger counters (the writer's
            // own logic and progress callback use the per-operation values).
            Logger.TotalFiles = wtContext.FilesWritten;
            Logger.TotalBytes = wtContext.BytesWritten;

            long pos = xisoFs.Seek(0, SeekOrigin.End);
            long pad = ((Constants.FileModulus - (pos % Constants.FileModulus)) % Constants.FileModulus);
            if (pad > 0)
            {
                Array.Clear(buf, 0, (int)pad);
                xisoFs.Write(buf, 0, (int)pad);
            }

            long totalSectors = (pos + pad) / Constants.SectorSize;
            if (totalSectors > uint.MaxValue)
            {
                throw new XisoFileTooLargeException(isoName, pos + pad);
            }

            WriteVolumeDescriptors(xisoFs, (uint)totalSectors, prependOffset);

            xisoFs.Seek(prependOffset + Constants.OptimizedTagOffset, SeekOrigin.Begin);
            byte[] tagBytes = Encoding.ASCII.GetBytes(Constants.OptimizedTag);
            xisoFs.Write(tagBytes, 0, Constants.OptimizedTagLength);

            if (inRoot == null)
            {
                Logger.Log(
                    $"\nsucessfully created {isoName}{(inName != null ? "" : ".iso")} ({wtContext.FilesWritten.ToString(CultureInfo.InvariantCulture)} files totalling {wtContext.BytesWritten.ToString(CultureInfo.InvariantCulture)} bytes added)\n");
            }

            progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
        }
        catch (OperationCanceledException)
        {
            DeletePartialOutput();
            outIsoPath = null;
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            Logger.LogErr($"Error: permission denied: {xisoPath}\n{ex.Message}\n");
            err = 1;
        }
        catch (XisoFileTooLargeException)
        {
            // A >4 GB source file cannot be represented (32-bit size field):
            // fail loudly instead of returning success for a partial image.
            DeletePartialOutput();
            outIsoPath = null;
            throw;
        }
        catch (IOException ex)
        {
            Logger.LogErr($"Error: cannot write to {xisoPath}: {ex.Message}\n");
            err = 1;
        }
        catch (Exception ex)
        {
            Logger.LogErr($"{ex.Message}\n");
            err = 1;
        }

    cleanup:
        if (root.Subdirectory != null && !ReferenceEquals(root.Subdirectory, AvlNode.EmptySubdirectory))
        {
            AvlTree.FreeTree(root.Subdirectory);
        }

        if (err != 0)
        {
            DeletePartialOutput();
            outIsoPath = null;
        }

        return err;

        void DeletePartialOutput()
        {
            // A failed/cancelled create must not leave a truncated .iso that
            // looks like a finished artifact (Todo #53).
            if (streamOutput && outputStream != null)
            {
                try
                {
                    outputStream.SetLength(0);
                    outputStream.Seek(0, SeekOrigin.Begin);
                }
                catch (Exception ex) when (ex is IOException or NotSupportedException
                                               or ObjectDisposedException)
                {
                    // Best effort: never mask the original failure.
                }

                return;
            }

            if (partialOutput == null)
                return;

            try
            {
                File.Delete(partialOutput);
            }
            catch
            {
                // Best effort: never mask the original failure.
            }

            partialOutput = null;
        }
    }

    /// <summary>
    /// Prepares a caller-supplied output stream for a fresh image write:
    /// truncates when supported, rewinds to offset 0 and pre-sizes to the
    /// computed layout when the stream allows it.
    /// </summary>
    private static void PrepareExternalOutput(Stream output, long preallocatedLength)
    {
        try
        {
            if (output.Length > 0)
                output.SetLength(0);
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException)
        {
            // A fixed-size seekable stream keeps its backing bytes; the writer
            // overwrites the image from offset 0 and fills trailing padding.
        }

        output.Seek(0, SeekOrigin.Begin);
        if (preallocatedLength <= 0)
            return;

        try
        {
            if (output.Length < preallocatedLength)
                output.SetLength(preallocatedLength);
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException)
        {
            // Non-resizable seekable destinations grow through writes instead.
        }
    }

    /// <summary>
    /// Callback for writing directory table entries during the tree-write phase.
    /// Handles subdirectory recursion, file data writing, and directory record emission.
    /// </summary>
    private static int WriteTreeCallback(AvlNode avl, object? context, int depth)
    {
        WriteTreeContext ctx = (WriteTreeContext)context!;

        if (avl.Subdirectory != null)
        {
            WriteTreeContext subCtx = new()
            {
                XisoStream = ctx.XisoStream,
                SourceStream = ctx.SourceStream,
                SourceFilesystem = ctx.SourceFilesystem,
                ProgressCallback = ctx.ProgressCallback,
                StructuredProgress = ctx.StructuredProgress,
                FinalBytes = ctx.FinalBytes,
                CancellationToken = ctx.CancellationToken,
                Path = ctx.Path != null
                    ? ctx.Path + avl.Filename + Constants.PathCharStr
                    : Constants.PathCharStr,
                PrependOffset = ctx.PrependOffset,
                SourceDiscLseek = ctx.SourceDiscLseek,
                IsRemap = ctx.IsRemap,
                Progress = ctx.Progress
            };

            ctx.StructuredProgress?.Report(new ProgressInfo(
                ProgressInfoType.DirAdded,
                Path: ToInternalPath(subCtx.Path),
                Sector: avl.StartSector));

            Logger.Log($"adding {subCtx.Path} (0 bytes) [OK]\n");

            if (!ReferenceEquals(avl.Subdirectory, AvlNode.EmptySubdirectory))
            {
                AvlTree.AvlTraverseDepthFirst(avl.Subdirectory, WriteFileCallback, subCtx,
                    AvlTraversalMethod.Prefix, 0);

                AvlTree.AvlTraverseDepthFirst(avl.Subdirectory, WriteTreeCallback, subCtx,
                    AvlTraversalMethod.Prefix, 0);

                // Stream-typed on purpose: the output is usually a FileStream, but any
                // seekable writable Stream works here — never downcast to FileStream.
                Stream xisoFs = ctx.XisoStream;
                xisoFs.Seek(ctx.PrependOffset + ((long)avl.StartSector * Constants.SectorSize), SeekOrigin.Begin);
                AvlTree.AvlTraverseDepthFirst(avl.Subdirectory, WriteDirectoryCallback, xisoFs,
                    AvlTraversalMethod.Prefix, 0);

                long pos = xisoFs.Seek(0, SeekOrigin.Current);
                long pad = (Constants.SectorSize - (pos % Constants.SectorSize)) % Constants.SectorSize;
                if (pad > 0)
                {
                    Span<byte> padBuf = stackalloc byte[(int)pad];
                    padBuf.Fill(Constants.PadByte);
                    xisoFs.Write(padBuf);
                }
            }
            else
            {
                // Same as above: keep Stream-typed, not FileStream.
                Stream xisoFs = ctx.XisoStream;
                xisoFs.Seek(ctx.PrependOffset + ((long)avl.StartSector * Constants.SectorSize), SeekOrigin.Begin);
                Span<byte> emptySector = stackalloc byte[Constants.SectorSize];
                emptySector.Fill(Constants.PadByte);
                xisoFs.Write(emptySector);
            }

        }

        return 0;
    }

    /// <summary>
    /// Callback invoked during tree traversal to write file data for leaf nodes.
    /// </summary>
    private static int WriteFileCallback(AvlNode avl, object? context, int depth)
    {
        WriteTreeContext ctx = (WriteTreeContext)context!;
        if (avl.Subdirectory == null)
            WriteFileData(avl, ctx);
        return 0;
    }

    /// <summary>
    /// Callback invoked during tree traversal to write the on-disk directory entry
    /// for a single node (file or subdirectory).
    /// </summary>
    private static int WriteDirectoryCallback(AvlNode avl, object? context, int depth)
    {
        // The traversal threads WriteTreeContext.XisoStream through as context;
        // keep it Stream-typed (Seek/Write only), never FileStream.
        Stream fs = (Stream)context!;

        long pos = fs.Seek(0, SeekOrigin.Current);
        long targetPos = avl.Offset + avl.DirStart;
        long pad = targetPos - pos;
        if (pad > 0)
        {
            Span<byte> padBuf = stackalloc byte[(int)pad];
            padBuf.Fill(Constants.PadByte);
            fs.Write(padBuf);
        }

        // Shared record encoder (TODO #3): byte-identical to the previous inline version.
        byte[] record = DirectoryEntryTableWriter.EncodeEntry(avl);
        fs.Write(record, 0, record.Length);

        return 0;
    }

    /// <summary>
    /// Reads file data from the source stream or local file, optionally performing
    /// media-enable patching on <c>.xbe</c> files, and writes it to the output XISO stream.
    /// </summary>
    private static void WriteFileData(AvlNode avl, WriteTreeContext ctx)
    {
        // Stream-typed: this function only Seeks/Writes, so MemoryStream and
        // block-device-backed streams work as outputs, not just FileStream.
        Stream xisoFs = ctx.XisoStream;
        xisoFs.Seek(ctx.PrependOffset + ((long)avl.StartSector * Constants.SectorSize), SeekOrigin.Begin);

        int bufSize = Math.Max(Constants.SectorSize, Constants.ReadWriteBufferSize) + 1;
        byte[] buf = new byte[bufSize + 1];

        Stream srcStream;
        if (ctx.SourceStream != null)
        {
            srcStream = ctx.SourceStream;
            srcStream.Seek(((long)avl.OldStartSector * Constants.SectorSize) + ctx.SourceDiscLseek,
                SeekOrigin.Begin);
        }
        else if (ctx.SourceFilesystem != null)
        {
            // Virtual create: HostPath carries the root-relative key, not a host
            // path (LIB-01). The stream is owned by this method and disposed
            // below, exactly like the host FileStream branch.
            srcStream = ctx.SourceFilesystem.OpenRead(avl.HostPath ?? avl.Filename);
        }
        else
        {
            // Local create, caller-supplied and remap trees carry absolute host
            // paths; the bare-name fallback is only a safety net for a node
            // that arrived without one.
            string hostPath = avl.HostPath ?? avl.Filename;
            srcStream = new FileStream(hostPath,
                new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read,
                    BufferSize = 65536
                });
        }

        using (ctx.SourceStream == null ? srcStream : null)
        {
            Logger.Log(
                $"adding {ctx.Path}{avl.Filename} ({avl.FileSize.ToString(CultureInfo.InvariantCulture)} bytes) ");
            Logger.Flush();

            int written = 0;
            uint bytes = avl.FileSize;
            BoyerMoore? bm = null;

            while (bytes > 0)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(bytes, (uint)(bufSize - written));
                int n = srcStream.Read(buf, written, toRead);
                if (n <= 0) break;

                bytes -= (uint)n;

                if (Logger.MediaEnable &&
                    avl.Filename.Length >= 4 &&
                    string.Equals(avl.Filename[^4..], ".xbe", StringComparison.OrdinalIgnoreCase))
                {
                    bm ??= new BoyerMoore(Constants.MediaEnable);
                    bm.Init();

                    int available = written + n;
                    buf[available] = 0;
                    int searchPos = 0;
                    while (searchPos < available)
                    {
                        int found = bm.Search(buf, searchPos, available - searchPos);
                        if (found < 0) break;

                        buf[found + Constants.MediaEnableBytePos] = Constants.MediaEnableByte;
                        searchPos = found + Constants.MediaEnableLength;
                    }

                    if (bytes > 0)
                    {
                        const int overlap = Constants.MediaEnableLength - 1;
                        int emit = available - overlap;
                        if (emit > 0)
                        {
                            xisoFs.Write(buf, 0, emit);
                            Array.Copy(buf, emit, buf, 0, overlap);
                            written = overlap;
                        }
                        else
                        {
                            // A short first read (fewer than the 7 overlap bytes)
                            // stays buffered until more data arrives.
                            written = available;
                        }
                    }
                    else
                    {
                        xisoFs.Write(buf, 0, available);
                        written = 0;
                    }
                }
                else
                {
                    xisoFs.Write(buf, 0, written + n);
                    written = 0;
                }
            }

            // An early EOF while patching left the overlap tail buffered; emit
            // it so a truncated .xbe keeps its final bytes instead of trailing
            // padding. Non-.xbe writes always leave written == 0.
            if (written > 0)
            {
                xisoFs.Write(buf, 0, written);
            }

            uint originalSize = avl.FileSize;
            avl.FileSize -= bytes;

            uint padding = (Constants.SectorSize - (avl.FileSize % Constants.SectorSize)) % Constants.SectorSize;
            if (padding > 0)
            {
                Span<byte> padBuf = stackalloc byte[(int)padding];
                padBuf.Fill(Constants.PadByte);
                xisoFs.Write(padBuf);
            }

            Logger.Log("[OK]\n");

            if (originalSize != avl.FileSize)
            {
                Logger.LogErr(
                    $"WARNING: File {avl.Filename} is truncated. Reported size: {originalSize.ToString(CultureInfo.InvariantCulture)} bytes, wrote size: {avl.FileSize.ToString(CultureInfo.InvariantCulture)} bytes!\n");
            }

            ctx.FilesWritten++;
            ctx.BytesWritten += avl.FileSize;
            ctx.ProgressCallback?.Invoke(ctx.BytesWritten, ctx.FinalBytes);
            ctx.StructuredProgress?.Report(new ProgressInfo(
                ProgressInfoType.FileAdded,
                Path: ToInternalPath(ctx.Path + avl.Filename),
                Sector: avl.StartSector,
                Size: avl.FileSize));
        }
    }

    /// <summary>
    /// Recursively descends into <paramref name="directoryPath"/>, building an AVL
    /// tree of all files and subdirectories found. Updates the progress display as
    /// it goes. Inaccessible entries are skipped with a warning rather than aborting.
    /// Entries matching an exclude pattern are skipped silently.
    /// </summary>
    /// <param name="outRoot">Receives the root of the generated AVL tree.</param>
    /// <param name="ioN">Running count of filename characters for progress display.</param>
    /// <param name="filesSkipped">Running count of entries skipped due to access errors.</param>
    /// <param name="directoryPath">Absolute host directory to enumerate.</param>
    /// <param name="totalBytes">Receives the summed byte length of all packed files.</param>
    /// <param name="excludePatterns">
    /// Optional glob patterns of files and directories to omit. Paths are matched relative
    /// to the source root with <c>/</c> separators; matching directories are not recursed into.
    /// </param>
    /// <param name="relativePath">Relative path of the current directory within the source root.</param>
    /// <param name="symlinkMode">How file and directory links are treated.</param>
    /// <param name="namePolicy">How host component names are resolved.</param>
    /// <param name="nameCharset">How host component names map to XDVDFS bytes.</param>
    private static int GenerateAvlTreeLocal(
        ref AvlNode? outRoot,
        ref int ioN,
        ref int filesSkipped,
        string directoryPath,
        ref long totalBytes,
        IReadOnlyList<string>? excludePatterns = null,
        string relativePath = "",
        SymlinkMode symlinkMode = SymlinkMode.Follow,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        XisoNameCharset nameCharset = XisoNameCharset.Latin1)
    {
        GlobMatcher? matcher = excludePatterns is { Count: > 0 } ? new GlobMatcher(excludePatterns) : null;
        return GenerateAvlTreeLocalCore(ref outRoot, ref ioN, ref filesSkipped, directoryPath,
            ref totalBytes, matcher, relativePath, symlinkMode, namePolicy, nameCharset);
    }

    private static int GenerateAvlTreeLocalCore(
        ref AvlNode? outRoot,
        ref int ioN,
        ref int filesSkipped,
        string directoryPath,
        ref long totalBytes,
        GlobMatcher? matcher,
        string relativePath,
        SymlinkMode symlinkMode,
        CreateNamePolicy namePolicy,
        XisoNameCharset nameCharset)
    {
        string[] entries = Directory.GetFileSystemEntries(directoryPath);
        // Deterministic (TODO #2): filesystem enumeration order is OS-dependent and
        // insertion order shapes the AVL tree (hence the dirtab bytes), so sort
        // ordinally - identical input trees then always produce identical images.
        Array.Sort(entries, StringComparer.Ordinal);
        bool emptyDir = true;
        HashSet<string> usedNames = new(StringComparer.OrdinalIgnoreCase);

        foreach (string entryPath in entries)
        {
            string entryName = Path.GetFileName(entryPath);

            if (entryName is "." or "..")
                continue;

            string entryRelPath = relativePath.Length == 0 ? entryName : relativePath + "/" + entryName;

            if (matcher?.IsMatch(entryRelPath) == true)
            {
                continue;
            }

            try
            {
                string effectiveName = XisoNameRules.ResolveCreateComponent(
                    entryName, namePolicy, usedNames, entryRelPath, nameCharset, out string? nameWarning);
                if (nameWarning != null)
                {
                    Logger.LogErr($"warning: {nameWarning}");
                    Logger.Warned = true;
                }

                for (int i = ioN; i > 0; i--) Logger.Log("\b");
                Logger.Log(effectiveName);
                int nameLen = effectiveName.Length;
                for (int j = nameLen; j < ioN; j++) Logger.Log(" ");
                for (int j = nameLen; j < ioN; j++) Logger.Log("\b");
                ioN = nameLen;
                Logger.Flush();

                FileAttributes attr = File.GetAttributes(entryPath);
                if ((attr & FileAttributes.Directory) != FileAttributes.None &&
                    (attr & FileAttributes.ReparsePoint) != FileAttributes.None)
                {
                    // Directory reparse points (symlinks, junctions, mount
                    // points) have no XISO representation, and a cyclic link
                    // would recurse forever (TODO #21).
                    if (symlinkMode == SymlinkMode.Reject)
                    {
                        throw new InvalidDataException(
                            $"Cannot pack directory link '{entryRelPath}': --symlink-mode reject.");
                    }

                    Logger.LogErr(symlinkMode == SymlinkMode.Skip
                        ? $"symlink: skipping directory link {entryRelPath}.\n"
                        : $"warning: skipping reparse point (symlink/junction): {entryName}, not descending.\n");
                    filesSkipped++;
                    continue;
                }

                AvlNode avl = new() { Filename = effectiveName };

                if ((attr & FileAttributes.Directory) != FileAttributes.None)
                {
                    GenerateAvlTreeLocalCore(ref avl.Subdirectory, ref ioN, ref filesSkipped, entryPath,
                        ref totalBytes, matcher, entryRelPath, symlinkMode, namePolicy, nameCharset);
                }
                else
                {
                    bool isLink = (attr & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
                    if (isLink && symlinkMode != SymlinkMode.Follow)
                    {
                        if (symlinkMode == SymlinkMode.Reject)
                        {
                            throw new InvalidDataException(
                                $"Cannot pack file link '{entryRelPath}': --symlink-mode reject.");
                        }

                        Logger.LogErr($"symlink: skipping file link {entryRelPath}.\n");
                        filesSkipped++;
                        continue;
                    }

                    FileInfo fi = new(entryPath);
                    long packedLength = PackedFileLength(fi);
                    if (packedLength > uint.MaxValue)
                    {
                        throw new XisoFileTooLargeException(entryName, packedLength);
                    }

                    // XISO has no link representation: a file symlink packs its
                    // target's bytes under the link name — say so (BUG-LIB-026).
                    if (isLink)
                    {
                        Logger.LogErr(
                            $"warning: packing symlink as target content (links are not preserved): {entryRelPath}.\n");
                    }

                    avl.FileSize = (uint)packedLength;
                    // Absolute path so the write phase never depends on the
                    // process working directory (TODO #22).
                    avl.HostPath = entryPath;
                    totalBytes += avl.FileSize;
                }

                // XISO names are case-insensitive: a host directory holding
                // both cases (Linux) cannot round-trip, so fail the run naming
                // the collision instead of silently dropping one (BUG-LIB-023).
                // InvalidDataException (not IOException) so the per-entry
                // skip handler below lets it through to the err=1 path.
                if (AvlTree.AvlInsert(ref outRoot, avl) == AvlResult.AvlError)
                {
                    throw new InvalidDataException(
                        $"Cannot pack '{entryRelPath}': host/name collision - a case-insensitive duplicate of " +
                        $"'{avl.Filename}' is already in the image.");
                }

                emptyDir = false;
            }
            catch (UnauthorizedAccessException)
            {
                Logger.LogErr($"warning: permission denied: {entryName}, skipping.\n");
                filesSkipped++;
            }
            catch (PathTooLongException)
            {
                Logger.LogErr($"warning: path too long: {entryName}, skipping.\n");
                filesSkipped++;
            }
            catch (DirectoryNotFoundException)
            {
                Logger.LogErr($"warning: directory not found: {entryName}, skipping.\n");
                filesSkipped++;
            }
            catch (XisoFileTooLargeException)
            {
                // A >4 GB source file cannot be represented (32-bit size field):
                // fail the run instead of silently dropping the file (the
                // IOException catch below would otherwise skip it).
                throw;
            }
            catch (IOException ex)
            {
                Logger.LogErr($"warning: I/O error on {entryName}: {ex.Message}, skipping.\n");
                filesSkipped++;
            }
        }

        if (emptyDir)
        {
            outRoot = AvlNode.EmptySubdirectory;
        }

        return 0;
    }

    /// <summary>
    /// Builds an AVL tree from an <see cref="ISourceFilesystem"/> (LIB-01).
    /// </summary>
    private static int GenerateAvlTreeSource(
        ref AvlNode? outRoot,
        ref int ioN,
        ref int filesSkipped,
        ISourceFilesystem sourceFilesystem,
        string directoryPath,
        ref long totalBytes,
        IReadOnlyList<string>? excludePatterns,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        XisoNameCharset nameCharset = XisoNameCharset.Latin1)
    {
        GlobMatcher? matcher = excludePatterns is { Count: > 0 } ? new GlobMatcher(excludePatterns) : null;
        return GenerateAvlTreeSourceCore(ref outRoot, ref ioN, ref filesSkipped, sourceFilesystem,
            directoryPath, ref totalBytes, matcher, relativePath: "", namePolicy, nameCharset);
    }

    private static int GenerateAvlTreeSourceCore(
        ref AvlNode? outRoot,
        ref int ioN,
        ref int filesSkipped,
        ISourceFilesystem sourceFilesystem,
        string directoryPath,
        ref long totalBytes,
        GlobMatcher? matcher,
        string relativePath,
        CreateNamePolicy namePolicy,
        XisoNameCharset nameCharset)
    {
        IReadOnlyList<SourceEntry> entries;
        try
        {
            entries = sourceFilesystem.EnumerateEntries(directoryPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogErr($"warning: cannot read source directory '{directoryPath}': {ex.Message}, skipping.\n");
            filesSkipped++;
            outRoot = AvlNode.EmptySubdirectory;
            return 0;
        }

        // Deterministic output: the store may enumerate in any order, while
        // insertion order shapes the AVL tree and therefore the directory bytes.
        SourceEntry[] ordered = [.. entries];
        Array.Sort(ordered, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        bool emptyDir = true;
        HashSet<string> usedNames = new(StringComparer.OrdinalIgnoreCase);

        foreach (SourceEntry entry in ordered)
        {
            string entryName = entry.Name;
            if (string.IsNullOrEmpty(entryName) || entryName is "." or ".." ||
                (namePolicy == CreateNamePolicy.Warn &&
                 (entryName.Contains('/') || entryName.Contains('\\'))))
            {
                throw new InvalidDataException(
                    $"Source filesystem returned an invalid entry name '{entryName}' under '{directoryPath}'.");
            }

            string entryRelPath = relativePath.Length == 0 ? entryName : relativePath + "/" + entryName;
            if (matcher?.IsMatch(entryRelPath) == true)
            {
                continue;
            }

            try
            {
                string effectiveName = XisoNameRules.ResolveCreateComponent(
                    entryName, namePolicy, usedNames, entryRelPath, nameCharset, out string? nameWarning);
                if (nameWarning != null)
                {
                    Logger.LogErr($"warning: {nameWarning}");
                    Logger.Warned = true;
                }

                for (int i = ioN; i > 0; i--) Logger.Log("\b");
                Logger.Log(effectiveName);
                int nameLen = effectiveName.Length;
                for (int j = nameLen; j < ioN; j++) Logger.Log(" ");
                for (int j = nameLen; j < ioN; j++) Logger.Log("\b");
                ioN = nameLen;
                Logger.Flush();

                AvlNode avl = new() { Filename = effectiveName };

                if (entry.IsDirectory)
                {
                    string childDirectory = directoryPath.Length == 0
                        ? entryName
                        : directoryPath + "/" + entryName;
                    GenerateAvlTreeSourceCore(ref avl.Subdirectory, ref ioN, ref filesSkipped,
                        sourceFilesystem, childDirectory, ref totalBytes, matcher, entryRelPath, namePolicy,
                        nameCharset);
                    avl.Subdirectory ??= AvlNode.EmptySubdirectory;
                }
                else
                {
                    if (entry.Length < 0)
                    {
                        throw new InvalidDataException(
                            $"Source filesystem reported a negative length for '{entryRelPath}'.");
                    }

                    if (entry.Length > uint.MaxValue)
                    {
                        throw new XisoFileTooLargeException(entryName, entry.Length);
                    }

                    avl.FileSize = (uint)entry.Length;
                    // Store-relative key consumed by WriteFileData through OpenRead.
                    avl.HostPath = directoryPath.Length == 0
                        ? entryName
                        : directoryPath + "/" + entryName;
                    totalBytes += entry.Length;
                }

                if (AvlTree.AvlInsert(ref outRoot, avl) == AvlResult.AvlError)
                {
                    throw new InvalidDataException(
                        $"Cannot pack '{entryRelPath}': host/name collision - a case-insensitive duplicate of " +
                        $"'{avl.Filename}' is already in the image.");
                }

                emptyDir = false;
            }
            catch (XisoFileTooLargeException)
            {
                throw;
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.LogErr($"warning: I/O error on {entryName}: {ex.Message}, skipping.\n");
                filesSkipped++;
            }
        }

        if (emptyDir)
        {
            outRoot = AvlNode.EmptySubdirectory;
        }

        return 0;
    }

    /// <summary>
    /// Packs a local directory into an XISO image with a 1:1 mapping of all entries.
    /// Convenience wrapper around <c>CreateXiso</c> that takes a single output
    /// ISO path instead of separate directory/name arguments.
    /// </summary>
    /// <param name="sourceDirectory">Source directory whose contents are packed.</param>
    /// <param name="outputIsoPath">Full path of the ISO to create (may include a directory).</param>
    /// <param name="excludePatterns">
    /// Optional glob patterns of files/directories to omit (see <see cref="GlobMatcher"/>).
    /// </param>
    /// <param name="progressCallback">Optional byte-progress callback.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="progress">
    /// Optional structured progress channel (<see cref="ProgressInfo"/> events).
    /// </param>
    /// <param name="fileTime">
    /// Optional fixed FILETIME for the volume descriptor (deterministic output, TODO #2;
    /// <c>0</c> matches xdvdfs deterministic images). When <c>null</c> (default), the
    /// current time is written.
    /// </param>
    /// <param name="layout">
    /// Optional explicit sector layout (PlanToEnhance Phase 8). Matching entries are
    /// packed at their requested sectors; the rest are allocated first-fit around them.
    /// </param>
    /// <returns>0 on success, 1 on error.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="outputIsoPath"/> is null or empty.</exception>
    /// <exception cref="DirectoryNotFoundException">Thrown when the source directory does not exist.</exception>
    /// <exception cref="XisoFileTooLargeException">Thrown when a source file exceeds ~4 GB.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int PackFromDirectory(
        string sourceDirectory,
        string outputIsoPath,
        IReadOnlyList<string>? excludePatterns = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        XisoLogOptions? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(outputIsoPath);

        string fullOutput = Path.GetFullPath(outputIsoPath);
        string fullSource = XisoPaths.TrimTrailingSeparators(Path.GetFullPath(sourceDirectory));
        ValidateOutputNotColliding(fullSource, fullOutput);

        string outputDirectory = Path.GetDirectoryName(fullOutput) ?? Directory.GetCurrentDirectory();
        string inName = Path.GetFileName(fullOutput);

        Directory.CreateDirectory(outputDirectory);

        return CreateXiso(sourceDirectory, outputDirectory, null, null, out _, inName,
            progressCallback, cancellationToken, excludePatterns: excludePatterns, progress: progress,
            fileTime: fileTime, layout: layout, log: log);
    }

#pragma warning disable CS1573 // Overload is documented by the main PackFromDirectory method.
    /// <summary>
    /// <inheritdoc cref="PackFromDirectory(string,string,IReadOnlyList{string}?,ProgressCallback?,CancellationToken,IProgress{ProgressInfo}?,ulong?,XisoLayoutSpec?, XisoLogOptions?)"/>
    /// </summary>
    /// <param name="symlinkMode">How file and directory links are treated.</param>
    public static int PackFromDirectory(
        string sourceDirectory,
        string outputIsoPath,
        IReadOnlyList<string>? excludePatterns,
        ProgressCallback? progressCallback,
        CancellationToken cancellationToken,
        IProgress<ProgressInfo>? progress,
        ulong? fileTime,
        XisoLayoutSpec? layout,
        SymlinkMode symlinkMode,
        XisoLogOptions? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(outputIsoPath);

        string fullOutput = Path.GetFullPath(outputIsoPath);
        string fullSource = XisoPaths.TrimTrailingSeparators(Path.GetFullPath(sourceDirectory));
        ValidateOutputNotColliding(fullSource, fullOutput);

        string outputDirectory = Path.GetDirectoryName(fullOutput) ?? Directory.GetCurrentDirectory();
        string inName = Path.GetFileName(fullOutput);

        Directory.CreateDirectory(outputDirectory);

        return CreateXiso(sourceDirectory, outputDirectory, null, null, out _, inName,
            progressCallback, cancellationToken, null, excludePatterns, progress, fileTime, 0, layout,
            symlinkMode, log);
    }
#pragma warning restore CS1573

    /// <summary>
    /// Packs a local directory into an XISO image using an explicit create-time
    /// name policy (<see cref="CreateNamePolicy.Warn"/>,
    /// <see cref="CreateNamePolicy.Sanitize"/> or
    /// <see cref="CreateNamePolicy.AutoRename"/>).
    /// </summary>
    /// <param name="sourceDirectory">Source directory whose contents are packed.</param>
    /// <param name="outputIsoPath">Destination ISO path.</param>
    /// <param name="namePolicy">How host component names are resolved.</param>
    /// <param name="excludePatterns">Optional exclude glob patterns.</param>
    /// <param name="progressCallback">Optional byte-progress callback.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="fileTime">Optional fixed FILETIME for deterministic output.</param>
    /// <param name="layout">Optional explicit sector layout.</param>
    /// <param name="symlinkMode">How file and directory links are treated.</param>
    /// <returns>0 on success, 1 on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int PackFromDirectory(
        string sourceDirectory,
        string outputIsoPath,
        CreateNamePolicy namePolicy,
        IReadOnlyList<string>? excludePatterns = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        SymlinkMode symlinkMode = SymlinkMode.Follow,
        XisoLogOptions? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(outputIsoPath);

        string fullOutput = Path.GetFullPath(outputIsoPath);
        string fullSource = XisoPaths.TrimTrailingSeparators(Path.GetFullPath(sourceDirectory));
        ValidateOutputNotColliding(fullSource, fullOutput);

        string outputDirectory = Path.GetDirectoryName(fullOutput) ?? Directory.GetCurrentDirectory();
        string inName = Path.GetFileName(fullOutput);
        Directory.CreateDirectory(outputDirectory);

        return CreateXiso(sourceDirectory, outputDirectory, null, null, out _, inName,
            namePolicy, progressCallback, cancellationToken, excludePatterns: excludePatterns,
            progress: progress, fileTime: fileTime, layout: layout, symlinkMode: symlinkMode, log: log);
    }

    /// <summary>
    /// Packs a local directory into an XISO image using an explicit create-time
    /// name policy and name-byte charset (Latin-1 default or Windows-1252).
    /// </summary>
    /// <param name="sourceDirectory">Source directory whose contents are packed.</param>
    /// <param name="outputIsoPath">Destination ISO path.</param>
    /// <param name="namePolicy">How host component names are resolved.</param>
    /// <param name="nameCharset">How host component names map to XDVDFS bytes.</param>
    /// <param name="excludePatterns">Optional exclude glob patterns.</param>
    /// <param name="progressCallback">Optional byte-progress callback.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="fileTime">Optional fixed FILETIME for deterministic output.</param>
    /// <param name="layout">Optional explicit sector layout.</param>
    /// <param name="symlinkMode">How file and directory links are treated.</param>
    /// <returns>0 on success, 1 on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int PackFromDirectory(
        string sourceDirectory,
        string outputIsoPath,
        CreateNamePolicy namePolicy,
        XisoNameCharset nameCharset,
        IReadOnlyList<string>? excludePatterns = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        SymlinkMode symlinkMode = SymlinkMode.Follow,
        XisoLogOptions? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(outputIsoPath);

        string fullOutput = Path.GetFullPath(outputIsoPath);
        string fullSource = XisoPaths.TrimTrailingSeparators(Path.GetFullPath(sourceDirectory));
        ValidateOutputNotColliding(fullSource, fullOutput);

        string outputDirectory = Path.GetDirectoryName(fullOutput) ?? Directory.GetCurrentDirectory();
        string inName = Path.GetFileName(fullOutput);
        Directory.CreateDirectory(outputDirectory);

        return CreateXiso(sourceDirectory, outputDirectory, null, null, out _, inName,
            namePolicy, nameCharset, progressCallback, cancellationToken, excludePatterns: excludePatterns,
            progress: progress, fileTime: fileTime, layout: layout, symlinkMode: symlinkMode, log: log);
    }

    /// <summary>
    /// Packs a caller-supplied source filesystem into an XISO image with a 1:1
    /// mapping (LIB-01). The output remains a local host path; no host source
    /// path is required.
    /// </summary>
    /// <param name="sourceFilesystem">Source store to pack.</param>
    /// <param name="sourceRoot">Root-relative source directory (empty for the store root).</param>
    /// <param name="outputIsoPath">Full host path of the ISO to create.</param>
    /// <param name="excludePatterns">Optional glob patterns of files/directories to omit.</param>
    /// <param name="progressCallback">Optional byte-progress callback.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="fileTime">Optional fixed FILETIME for deterministic output.</param>
    /// <param name="layout">Optional explicit sector layout.</param>
    /// <param name="log">Optional per-call log sink (LIB-02).</param>
    /// <returns>0 on success, 1 on error.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sourceFilesystem"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException"><paramref name="outputIsoPath"/> is empty.</exception>
    /// <exception cref="DirectoryNotFoundException">The source root does not exist in the store.</exception>
    public static int PackFromDirectory(
        ISourceFilesystem sourceFilesystem,
        string sourceRoot,
        string outputIsoPath,
        IReadOnlyList<string>? excludePatterns = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFilesystem);
        ArgumentException.ThrowIfNullOrEmpty(outputIsoPath);

        string fullOutput = Path.GetFullPath(outputIsoPath);
        string outputDirectory = Path.GetDirectoryName(fullOutput) ?? Directory.GetCurrentDirectory();
        string inName = Path.GetFileName(fullOutput);
        Directory.CreateDirectory(outputDirectory);

        return CreateXiso(sourceFilesystem, sourceRoot, outputDirectory, out _, inName,
            progressCallback, cancellationToken, excludePatterns: excludePatterns, progress: progress,
            fileTime: fileTime, layout: layout, log: log);
    }

    /// <summary>
    /// Packs a caller-supplied source filesystem into an XISO image with an
    /// explicit create-time name policy.
    /// </summary>
    public static int PackFromDirectory(
        ISourceFilesystem sourceFilesystem,
        string sourceRoot,
        string outputIsoPath,
        CreateNamePolicy namePolicy,
        IReadOnlyList<string>? excludePatterns = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFilesystem);
        ArgumentException.ThrowIfNullOrEmpty(outputIsoPath);

        string fullOutput = Path.GetFullPath(outputIsoPath);
        string outputDirectory = Path.GetDirectoryName(fullOutput) ?? Directory.GetCurrentDirectory();
        string inName = Path.GetFileName(fullOutput);
        Directory.CreateDirectory(outputDirectory);

        return CreateXiso(sourceFilesystem, sourceRoot, outputDirectory, out _, inName,
            namePolicy, progressCallback, cancellationToken, excludePatterns: excludePatterns,
            progress: progress, fileTime: fileTime, layout: layout, log: log);
    }

    /// <summary>
    /// Packs a local directory directly onto a seekable writable stream without
    /// creating an intermediate host file. The output stream remains open.
    /// </summary>
    public static int PackFromDirectory(
        string sourceDirectory,
        Stream output,
        string? volumeName,
        IReadOnlyList<string>? excludePatterns = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        SymlinkMode symlinkMode = SymlinkMode.Follow,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        using IDisposable logScope = XisoLogScope.Begin(log);
        return CreateXisoCore(sourceDirectory, null, null, null, out _, null, progressCallback, cancellationToken,
            null, excludePatterns, progress, fileTime, layout: layout, symlinkMode: symlinkMode,
            namePolicy: namePolicy, outputStream: output, volumeNameOverride: volumeName);
    }

    /// <summary>
    /// Packs a local directory directly onto an <see cref="IBlockDevice"/>
    /// destination without a temporary file.
    /// </summary>
    public static int PackFromDirectory(
        string sourceDirectory,
        IBlockDevice outputDevice,
        string? volumeName,
        IReadOnlyList<string>? excludePatterns = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        SymlinkMode symlinkMode = SymlinkMode.Follow,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(outputDevice);
        using IDisposable logScope = XisoLogScope.Begin(log);
        using WritableBlockDeviceStream output = new(outputDevice);
        return CreateXisoCore(sourceDirectory, null, null, null, out _, null, progressCallback, cancellationToken,
            null, excludePatterns, progress, fileTime, layout: layout, symlinkMode: symlinkMode,
            namePolicy: namePolicy, outputStream: output, volumeNameOverride: volumeName);
    }

    /// <summary>
    /// Packs a caller-supplied <see cref="ISourceFilesystem"/> directly onto a
    /// seekable writable stream. The output stream remains open.
    /// </summary>
    public static int PackFromDirectory(
        ISourceFilesystem sourceFilesystem,
        string sourceRoot,
        Stream output,
        string? volumeName,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        IReadOnlyList<string>? excludePatterns = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFilesystem);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(sourceRoot);
        using IDisposable logScope = XisoLogScope.Begin(log);
        return CreateXisoCore(sourceRoot, null, null, null, out _, null, progressCallback, cancellationToken,
            null, excludePatterns, progress, fileTime, layout: layout, sourceFilesystem: sourceFilesystem,
            namePolicy: namePolicy, outputStream: output, volumeNameOverride: volumeName);
    }

    /// <summary>
    /// Packs a caller-supplied <see cref="ISourceFilesystem"/> directly onto an
    /// <see cref="IBlockDevice"/> destination.
    /// </summary>
    public static int PackFromDirectory(
        ISourceFilesystem sourceFilesystem,
        string sourceRoot,
        IBlockDevice outputDevice,
        string? volumeName,
        CreateNamePolicy namePolicy = CreateNamePolicy.Warn,
        IReadOnlyList<string>? excludePatterns = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFilesystem);
        ArgumentNullException.ThrowIfNull(outputDevice);
        ArgumentNullException.ThrowIfNull(sourceRoot);
        using IDisposable logScope = XisoLogScope.Begin(log);
        using WritableBlockDeviceStream output = new(outputDevice);
        return CreateXisoCore(sourceRoot, null, null, null, out _, null, progressCallback, cancellationToken,
            null, excludePatterns, progress, fileTime, layout: layout, sourceFilesystem: sourceFilesystem,
            namePolicy: namePolicy, outputStream: output, volumeNameOverride: volumeName);
    }

    /// <summary>
    /// Asynchronously packs a caller-supplied source filesystem into an XISO
    /// image (LIB-01).
    /// </summary>
    /// <param name="sourceFilesystem">Source store to pack.</param>
    /// <param name="sourceRoot">Root-relative source directory (empty for the store root).</param>
    /// <param name="outputIsoPath">Full host path of the ISO to create.</param>
    /// <param name="excludePatterns">Optional glob patterns of files/directories to omit.</param>
    /// <param name="progressCallback">Optional byte-progress callback.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="fileTime">Optional fixed FILETIME for deterministic output.</param>
    /// <param name="layout">Optional explicit sector layout.</param>
    /// <param name="log">Optional per-call log sink (LIB-02).</param>
    /// <returns>A task that completes with 0 on success, 1 on error.</returns>
    public static async Task<int> PackFromDirectoryAsync(
        ISourceFilesystem sourceFilesystem,
        string sourceRoot,
        string outputIsoPath,
        IReadOnlyList<string>? excludePatterns = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        XisoLogOptions? log = null) =>
        await Task.Run(() => PackFromDirectory(
                sourceFilesystem, sourceRoot, outputIsoPath, excludePatterns, progressCallback,
                cancellationToken, progress, fileTime, layout, log),
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Asynchronously packs a local directory into an XISO image with a 1:1 mapping.
    /// </summary>
    /// <param name="sourceDirectory">Source directory whose contents are packed.</param>
    /// <param name="outputIsoPath">Full path of the ISO to create (may include a directory).</param>
    /// <param name="excludePatterns">Optional glob patterns of files/directories to omit.</param>
    /// <param name="progressCallback">Optional byte-progress callback.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="fileTime">Optional fixed FILETIME for the volume descriptor (deterministic output).</param>
    /// <param name="layout">Optional explicit sector layout (PlanToEnhance Phase 8).</param>
    /// <returns>A task that completes with 0 on success, 1 on error.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static async Task<int> PackFromDirectoryAsync(
        string sourceDirectory,
        string outputIsoPath,
        IReadOnlyList<string>? excludePatterns = null,
        ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        XisoLogOptions? log = null) =>
        await Task.Run(() => PackFromDirectory(
                sourceDirectory, outputIsoPath, excludePatterns, progressCallback, cancellationToken, progress,
                fileTime, layout, log: log),
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Creates an XISO from a pre-built remap AVL tree (used by <c>build-image</c>).
    /// The tree is expected to have <see cref="AvlNode.HostPath"/> set for file nodes.
    /// </summary>
    /// <param name="remapRoot">Root of the pre-built remap AVL tree.</param>
    /// <param name="outputIsoPath">Full path of the ISO to create.</param>
    /// <param name="volumeName">Volume name for the image; derived from the output name when <c>null</c>.</param>
    /// <param name="progress">Optional structured progress channel.</param>
    /// <param name="progressCallback">Optional byte-progress callback.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="prependSectors">Optional 2048-byte sectors prepended before the filesystem.</param>
    /// <param name="fileTime">
    /// Optional fixed FILETIME for the volume descriptor (deterministic output, TODO #2).
    /// When <c>null</c> (default), the current time is written.
    /// </param>
    /// <param name="layout">Optional explicit sector layout (PlanToEnhance Phase 8).</param>
    /// <param name="strictNames">Fail before writing on a name-rule violation; warn by default.</param>
    internal static int CreateFromRemapTree(AvlNode? remapRoot, string outputIsoPath, string? volumeName = null,
        IProgress<ProgressInfo>? progress = null, ProgressCallback? progressCallback = null,
        CancellationToken cancellationToken = default, int? prependSectors = null, ulong? fileTime = null,
        XisoLayoutSpec? layout = null, bool strictNames = false) =>
        CreateFromRemapTreeCore(remapRoot, outputIsoPath, volumeName, progress, progressCallback,
            cancellationToken, prependSectors, fileTime, layout, strictNames);

    private static int CreateFromRemapTreeCore(AvlNode? remapRoot, string outputIsoPath, string? volumeName,
        IProgress<ProgressInfo>? progress, ProgressCallback? progressCallback,
        CancellationToken cancellationToken, int? prependSectors, ulong? fileTime, XisoLayoutSpec? layout,
        bool strictNames)
    {
        ArgumentException.ThrowIfNullOrEmpty(outputIsoPath);
        cancellationToken.ThrowIfCancellationRequested();

        string fullOutput = Path.GetFullPath(outputIsoPath);
        string outputDir = Path.GetDirectoryName(fullOutput) ?? Directory.GetCurrentDirectory();
        string outFileName = Path.GetFileName(fullOutput);
        Directory.CreateDirectory(outputDir);
        string xisoPath = Path.Combine(outputDir, outFileName);

        string isoName = volumeName ?? Path.GetFileNameWithoutExtension(outFileName);
        if (string.IsNullOrEmpty(isoName)) isoName = "IMAGE";
        string isoDir = isoName;

        string xisoSettingsName = isoName;
        // Build synthetic root
        AvlNode root = new()
        {
            Filename = isoDir,
            StartSector = Constants.RootDirectorySector,
            Subdirectory = remapRoot ?? AvlNode.EmptySubdirectory
        };

        ValidateXboxNames(root.Subdirectory, string.Empty, strictNames);

        // Compute totals from remap tree for progress
        long totalBytes = 0;
        int totalFiles = 0;

        // Compatibility reset for the static Logger mirror (per-operation state
        // drives progress below).
        Logger.TotalBytes = Logger.TotalFiles = 0;

        SumFiles(root.Subdirectory);

        if (progress != null)
        {
            (int fc, int dc) = CountTreeEntries(root.Subdirectory);
            progress.Report(new ProgressInfo(ProgressInfoType.FileCount, Count: fc));
            progress.Report(new ProgressInfo(ProgressInfoType.DirCount, Count: dc));
        }

        progressCallback?.Invoke(0, totalBytes);
        long finalTotal = totalBytes;

        long prependOffset = (long)(prependSectors ?? 0) * Constants.SectorSize;
        if (prependOffset < 0) throw new ArgumentOutOfRangeException(nameof(prependSectors));

        int err = 0;
        // A failed/cancelled remap create must not leave a truncated .iso that
        // looks like a finished artifact (Todo #53, remap path).
        string? partialOutput = null;
        try
        {
            // Directory layout
            AvlTree.AvlTraverseDepthFirst(root, CalculateDirectoryRequirements, null, AvlTraversalMethod.Prefix, 0);
            OffsetCalcContext offsetCtx = CreateOffsetContext(root, root.StartSector, prependOffset, layout);
            AvlTree.AvlTraverseDepthFirst(root, static (n, c, _) =>
            {
                CalculateDirectoryOffsets(n, (OffsetCalcContext)c!);
                return 0;
            }, offsetCtx, AvlTraversalMethod.Prefix, 0);

            int bufSize = Math.Max(Constants.ReadWriteBufferSize, Constants.HeaderOffset);
            byte[] buf = new byte[bufSize];

            long preallocatedLength = PreallocatedImageLength(offsetCtx, prependOffset);
            using FileStream xisoFs = new(xisoPath,
                new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                    BufferSize = 65536,
                    Options = FileOptions.SequentialScan
                });
            partialOutput = xisoPath;
            SparseFile.Prepare(xisoFs, preallocatedLength);
            if (prependOffset > 0)
            {
                xisoFs.Seek(prependOffset, SeekOrigin.Begin);
            }

            Array.Clear(buf, 0, Constants.HeaderOffset);
            xisoFs.Write(buf, 0, Constants.HeaderOffset);
            byte[] magicBytes = Encoding.ASCII.GetBytes(Constants.HeaderData);
            xisoFs.Write(magicBytes, 0, Constants.HeaderDataLength);
            Span<byte> leBuf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(leBuf, root.StartSector);
            xisoFs.Write(leBuf);
            BinaryPrimitives.WriteUInt32LittleEndian(leBuf, root.FileSize);
            xisoFs.Write(leBuf);
            Span<byte> ftBuf = stackalloc byte[8];
            if (fileTime.HasValue)
                FileTimeHelper.WriteFileTime(ftBuf, fileTime.Value);
            else
                FileTimeHelper.WriteFileTimeNow(ftBuf);
            xisoFs.Write(ftBuf);
            Span<byte> unused = stackalloc byte[Constants.UnusedSize];
            unused.Clear();
            xisoFs.Write(unused);
            xisoFs.Write(magicBytes, 0, Constants.HeaderDataLength);

            xisoFs.Seek(prependOffset + ((long)root.StartSector * Constants.SectorSize), SeekOrigin.Begin);

            WriteTreeContext wtContext = new()
            {
                XisoStream = xisoFs,
                Path = null,
                SourceStream = null,
                ProgressCallback = progressCallback,
                StructuredProgress = progress,
                FinalBytes = finalTotal,
                CancellationToken = cancellationToken,
                PrependOffset = prependOffset,
                IsRemap = true
            };

            AvlTree.AvlTraverseDepthFirst(root, WriteTreeCallback, wtContext, AvlTraversalMethod.Prefix, 0);

            // Compatibility mirror for the static Logger counters (the writer's
            // own logic and progress callback use the per-operation values).
            Logger.TotalFiles = wtContext.FilesWritten;
            Logger.TotalBytes = wtContext.BytesWritten;

            long pos = xisoFs.Seek(0, SeekOrigin.End);
            long pad = ((Constants.FileModulus - (pos % Constants.FileModulus)) % Constants.FileModulus);
            if (pad > 0)
            {
                Array.Clear(buf, 0, (int)pad);
                xisoFs.Write(buf, 0, (int)pad);
            }

            long totalSectors = (pos + pad) / Constants.SectorSize;
            if (totalSectors > uint.MaxValue) throw new XisoFileTooLargeException(xisoSettingsName, pos + pad);
            WriteVolumeDescriptors(xisoFs, (uint)totalSectors, prependOffset);
            xisoFs.Seek(prependOffset + Constants.OptimizedTagOffset, SeekOrigin.Begin);
            byte[] tagBytes = Encoding.ASCII.GetBytes(Constants.OptimizedTag);
            xisoFs.Write(tagBytes, 0, Constants.OptimizedTagLength);
            Logger.Log(
                $"\nsucessfully created {xisoSettingsName} ({totalFiles.ToString(CultureInfo.InvariantCulture)} files)\n");
            progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
        }
        catch (OperationCanceledException)
        {
            DeletePartialOutput();
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogErr($"{ex.Message}\n");
            err = 1;
        }
        finally
        {
            if (root.Subdirectory != null && !ReferenceEquals(root.Subdirectory, AvlNode.EmptySubdirectory))
                AvlTree.FreeTree(root.Subdirectory);
        }

        if (err != 0)
            DeletePartialOutput();

        return err;

        void DeletePartialOutput()
        {
            if (partialOutput == null)
                return;

            try
            {
                File.Delete(partialOutput);
            }
            catch
            {
                // Best effort: never mask the original failure.
            }

            partialOutput = null;
        }

        void SumFiles(AvlNode? n)
        {
            while (true)
            {
                if (n == null || ReferenceEquals(n, AvlNode.EmptySubdirectory)) return;
                if (n.Subdirectory == null)
                {
                    totalFiles++;
                    totalBytes += n.FileSize;
                }
                else if (!ReferenceEquals(n.Subdirectory, AvlNode.EmptySubdirectory))
                {
                    SumFiles(n.Subdirectory);
                }

                SumFiles(n.Left);
                n = n.Right;
            }
        }
    }

    /// <summary>
    /// Recursively counts the file and directory nodes in a generated AVL tree.
    /// The root node itself is not counted; the empty-directory sentinel contributes nothing
    /// (it represents the absence of entries, not an entry).
    /// </summary>
    /// <param name="root">Root of the tree to count (may be <c>null</c>).</param>
    /// <returns>The number of file nodes and directory nodes.</returns>
    private static (int Files, int Dirs) CountTreeEntries(AvlNode? root)
    {
        int files = 0;
        int dirs = 0;
        CountCore(root);
        return (files, dirs);

        void CountCore(AvlNode? node)
        {
            while (true)
            {
                // The sentinel represents "no entries" (e.g. an empty source directory);
                // it is not itself an entry.
                if (node == null || ReferenceEquals(node, AvlNode.EmptySubdirectory)) return;

                if (node.Subdirectory != null)
                {
                    dirs++;

                    if (!ReferenceEquals(node.Subdirectory, AvlNode.EmptySubdirectory))
                    {
                        CountCore(node.Subdirectory);
                    }
                }
                else
                {
                    files++;
                }

                CountCore(node.Left);
                node = node.Right;
            }
        }
    }

    /// <summary>
    /// Converts a platform-separator path (e.g. <c>"\\subdir\\"</c>) into the internal
    /// forward-slash form used by progress events (e.g. <c>"/subdir"</c>; the root is <c>"/"</c>).
    /// </summary>
    private static string ToInternalPath(string? path)
    {
        string p = (path ?? "").Replace(Constants.PathChar, '/');
        if (p.Length > 1 && p.EndsWith('/'))
        {
            p = p[..^1];
        }

        return p.Length == 0 ? "/" : p;
    }

    /// <summary>
    /// Checks every packed component against the Xbox 42-character limit and
    /// the Latin-1 storage contract. Warnings are non-fatal by default;
    /// <paramref name="strict"/> turns the first problem into a named error
    /// before any output file is created.
    /// </summary>
    private static void ValidateXboxNames(AvlNode? node, string parentPath, bool strict,
        XisoNameCharset nameCharset = XisoNameCharset.Latin1)
    {
        if (node is null || ReferenceEquals(node, AvlNode.EmptySubdirectory))
        {
            return;
        }

        ValidateXboxNames(node.Left, parentPath, strict, nameCharset);

        string displayName = XisoNameRules.DecodeInternalName(node.Filename, nameCharset);
        string fullPath = parentPath.Length == 0 ? displayName : parentPath + "/" + displayName;
        string? error = XisoNameRules.GetComponentError(displayName, nameCharset);
        if (error != null)
        {
            // Only the classic 42-character overrun is a warning; names that
            // cannot be encoded at all must fail before any output exists.
            bool onlyTooLong = displayName.Length > XisoNameRules.MaxComponentLength &&
                               XisoNameRules.TryEncodeHostComponent(displayName, nameCharset, out _) &&
                               !displayName.Contains('/') && !displayName.Contains('\\');
            if (strict || !onlyTooLong)
            {
                throw new XisoFormatException($"{error} Image path: '{fullPath}'.");
            }

            Logger.LogErr($"warning: {error} Image path: '{fullPath}'.\n");
            Logger.Warned = true;
        }

        if (node.Subdirectory is not null)
        {
            ValidateXboxNames(node.Subdirectory, fullPath, strict, nameCharset);
        }

        ValidateXboxNames(node.Right, parentPath, strict, nameCharset);
    }

    /// <summary>
    /// Resolves every file node's <see cref="AvlNode.HostPath"/> against
    /// <paramref name="directoryPath"/> for a caller-supplied tree that has no
    /// source stream. Relative paths (and existing relative host paths) keep the
    /// legacy cwd-relative meaning, but the writer no longer changes the CWD.
    /// </summary>
    /// <param name="node">Sibling root of the current directory level.</param>
    /// <param name="directoryPath">Absolute host directory for this level.</param>
    private static void AssignHostPaths(AvlNode? node, string directoryPath)
    {
        while (node != null)
        {
            if (node.Subdirectory == null)
            {
                string hostPath = string.IsNullOrEmpty(node.HostPath) ? node.Filename : node.HostPath;
                node.HostPath = Path.IsPathRooted(hostPath)
                    ? hostPath
                    : Path.Combine(directoryPath, hostPath);
            }
            else if (!ReferenceEquals(node.Subdirectory, AvlNode.EmptySubdirectory))
            {
                AssignHostPaths(node.Subdirectory, Path.Combine(directoryPath, node.Filename));
            }

            AssignHostPaths(node.Left, directoryPath);
            node = node.Right;
        }
    }

    /// <summary>
    /// Traversal callback that accumulates the total byte count from an AVL tree.
    /// Used to compute the final byte count before writing.
    /// </summary>
    /// <param name="avl">Current node being visited.</param>
    /// <param name="context">A <see cref="TreeTotals"/> accumulator.</param>
    /// <param name="depth">Not used.</param>
    /// <returns>Always 0.</returns>
    private static int CalculateTotalFilesAndBytes(AvlNode avl, object? context, int depth)
    {
        TreeTotals totals = (TreeTotals)context!;
        if (avl.Subdirectory != null && !ReferenceEquals(avl.Subdirectory, AvlNode.EmptySubdirectory))
        {
            AvlTree.AvlTraverseDepthFirst(avl.Subdirectory, CalculateTotalFilesAndBytes, totals,
                AvlTraversalMethod.Prefix, 0);
        }
        else if (avl.Subdirectory == null)
        {
            totals.Bytes += avl.FileSize;
        }

        return 0;
    }

    /// <summary>
    /// Traversal callback that calculates the directory table size requirements
    /// for each subdirectory node, recursively computing <see cref="AvlNode.FileSize"/>
    /// for directory nodes.
    /// </summary>
    /// <param name="avl">Current node being visited.</param>
    /// <param name="context">Not used.</param>
    /// <param name="depth">Not used.</param>
    /// <returns>Always 0.</returns>
    private static int CalculateDirectoryRequirements(AvlNode avl, object? context, int depth)
    {
        if (avl.Subdirectory != null)
        {
            if (!ReferenceEquals(avl.Subdirectory, AvlNode.EmptySubdirectory))
            {
                avl.FileSize = 0;
                AvlTree.AvlTraverseDepthFirst(avl.Subdirectory, (n, _, _) =>
                {
                    CalculateDirectorySize(n, ref avl.FileSize);
                    return 0;
                }, null, AvlTraversalMethod.Prefix, 0);

                AvlTree.AvlTraverseDepthFirst(avl.Subdirectory, CalculateDirectoryRequirements, null,
                    AvlTraversalMethod.Prefix, 0);
            }
            else
            {
                avl.FileSize = Constants.SectorSize;
            }
        }

        return 0;
    }

    /// <summary>
    /// Computes the on-disk size of an individual directory entry (file or subdirectory)
    /// and assigns its <see cref="AvlNode.Offset"/> within the directory table.
    /// </summary>
    /// <param name="avl">Node whose entry size is being calculated.</param>
    /// <param name="outSize">Running total size of the directory table; updated in place.</param>
    private static void CalculateDirectorySize(AvlNode avl, ref uint outSize) =>
        // Shared table-layout primitive (TODO #3): identical offsets to SerializeTable.
        DirectoryEntryTableWriter.PlaceEntry(avl, ref outSize);

    /// <summary>Local helper for sector count calculation (ceiling division).</summary>
    private static uint NumSectors(uint size) =>
        (size / Constants.SectorSize) + (size % Constants.SectorSize != 0 ? 1u : 0u);

    /// <summary>
    /// Builds the offset context for a create/rewrite pass. With a layout, the
    /// planner validates every fixed extent and seeds the allocator so unplaced
    /// entries fill the gaps first-fit; without one, the historical contiguous
    /// allocation from <paramref name="firstFreeSector"/> is unchanged.
    /// </summary>
    private static OffsetCalcContext CreateOffsetContext(AvlNode root, uint firstFreeSector,
        long prependOffset, XisoLayoutSpec? layout)
    {
        if (layout == null)
            return new OffsetCalcContext(firstFreeSector, prependOffset);

        LayoutPlanner planner = new(layout);
        planner.Plan(root);
        return new OffsetCalcContext(planner.Allocator, prependOffset, planner.FixedStarts,
            planner.TotalSectors);
    }

    /// <summary>
    /// Returns the exact image length implied by the finished sector layout:
    /// the end of the last allocated file/table sector plus any prepended
    /// partition. Used to pre-size the output before the data phase
    /// (PlanToEnhance Phase 7); the final 64 KiB alignment padding is added by
    /// the writer afterwards and is never truncated. A layout's declared
    /// partition size is preserved even when the last allocation is earlier.
    /// </summary>
    private static long PreallocatedImageLength(OffsetCalcContext ctx, long prependOffset)
    {
        ulong end = ctx.Allocator.NextFree;
        if (ctx.TotalSectors is { } total && (ulong)total > end)
            end = (ulong)total;

        return prependOffset + ((long)end * Constants.SectorSize);
    }

    /// <summary>
    /// Traversal callback that assigns sector positions to directory entries
    /// and delegates file position assignment to <see cref="WriteDirStartAndFilePositions"/>.
    /// </summary>
    /// <param name="avl">Current node being visited.</param>
    /// <param name="ctx">Context tracking the current sector counter.</param>
    private static void CalculateDirectoryOffsets(AvlNode avl, OffsetCalcContext ctx)
    {
        if (avl.Subdirectory != null)
        {
            if (ReferenceEquals(avl.Subdirectory, AvlNode.EmptySubdirectory))
            {
                avl.StartSector = FixedStart(ctx, avl) ?? ctx.Allocator.AllocateContiguous(1);
            }
            else
            {
                avl.StartSector = FixedStart(ctx, avl) ?? ctx.Allocator.AllocateContiguous(NumSectors(avl.FileSize));
                long dirStart = ctx.PrependOffset + ((long)avl.StartSector * Constants.SectorSize);

                WdsafpContext wdsafp = new()
                {
                    Allocator = ctx.Allocator,
                    DirStart = dirStart,
                    FixedStarts = ctx.FixedStarts,
                };

                AvlTree.AvlTraverseDepthFirst(avl.Subdirectory, static (n, c, _) =>
                {
                    WriteDirStartAndFilePositions(n, (WdsafpContext)c!);
                    return 0;
                }, wdsafp, AvlTraversalMethod.Prefix, 0);

                AvlTree.AvlTraverseDepthFirst(avl.Subdirectory, static (n, c, _) =>
                {
                    CalculateDirectoryOffsets(n, (OffsetCalcContext)c!);
                    return 0;
                }, ctx, AvlTraversalMethod.Prefix, 0);
            }
        }
    }

    /// <summary>
    /// Returns the layout-requested sector for <paramref name="node"/>, or
    /// <c>null</c> when the node is allocated dynamically.
    /// </summary>
    private static uint? FixedStart(OffsetCalcContext ctx, AvlNode node) =>
        ctx.FixedStarts != null && ctx.FixedStarts.TryGetValue(node, out uint start) ? start : null;

    /// <summary>
    /// Assigns the directory start offset and starting sector to each file node
    /// in preparation for writing.
    /// </summary>
    /// <param name="avl">Current node.</param>
    /// <param name="ctx">Context carrying the directory start and current sector.</param>
    private static void WriteDirStartAndFilePositions(AvlNode avl, WdsafpContext ctx)
    {
        avl.DirStart = ctx.DirStart;

        if (avl.Subdirectory == null)
        {
            avl.StartSector = ctx.FixedStarts != null && ctx.FixedStarts.TryGetValue(avl, out uint start)
                ? start
                : ctx.Allocator.AllocateContiguous(NumSectors(avl.FileSize));
        }
    }

    /// <summary>
    /// Writes the ECMA-119 primary volume descriptor set at the end of the XISO image.
    /// This includes the data area identifier, volume space size, volume set size,
    /// volume set identifier, and creation date fields.
    /// </summary>
    /// <param name="fs">File stream positioned at the data area start offset.</param>
    /// <param name="totalSectors">Total number of sectors in the image.</param>
    /// <param name="prependOffset">Byte offset prepended to all physical positions (skip/prepend support).</param>
    private static void WriteVolumeDescriptors(Stream fs, uint totalSectors, long prependOffset = 0)
    {
        fs.Seek(prependOffset + Constants.Ecma119DataAreaStart, SeekOrigin.Begin);
        fs.WriteByte(0x01);
        fs.Write("CD001"u8);
        fs.WriteByte(0x01);

        fs.Seek(prependOffset + Constants.Ecma119VolumeSpaceSize, SeekOrigin.Begin);
        Span<byte> leBuf = stackalloc byte[4];
        Span<byte> beBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(leBuf, totalSectors);
        fs.Write(leBuf);
        BinaryPrimitives.WriteUInt32BigEndian(beBuf, totalSectors);
        fs.Write(beBuf);

        fs.Seek(prependOffset + Constants.Ecma119VolumeSetSize, SeekOrigin.Begin);
        byte[] volumeSetSize = [0x01, 0x00, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x08, 0x08, 0x00];
        fs.Write(volumeSetSize, 0, 12);

        fs.Seek(prependOffset + Constants.Ecma119VolumeSetIdentifier, SeekOrigin.Begin);
        const int spacesSize = Constants.Ecma119VolumeCreationDate - Constants.Ecma119VolumeSetIdentifier;
        byte[] spaces = new byte[spacesSize];
        Array.Fill(spaces, (byte)0x20);
        fs.Write(spaces, 0, spacesSize);

        byte[] date = new byte[17];
        Array.Fill(date, (byte)'0');
        date[16] = 0;
        fs.Write(date, 0, 17);
        fs.Write(date, 0, 17);
        fs.Write(date, 0, 17);
        fs.Write(date, 0, 17);
        fs.WriteByte(0x01);

        fs.Seek(prependOffset + Constants.Ecma119DataAreaStart + Constants.SectorSize, SeekOrigin.Begin);
        fs.WriteByte(0xFF);
        fs.Write("CD001"u8);
        fs.WriteByte(0x01);
    }

    /// <summary>
    /// Asynchronously creates or rewrites an XISO image.
    /// When <paramref name="inRoot"/> is <c>null</c>,
    /// builds an AVL tree from the local file system and creates a new ISO.
    /// Otherwise, rewrites the ISO using the pre-built AVL tree and source stream.
    /// </summary>
    /// <param name="rootDirectory">Source directory for creation, or base name for rewrite mode.</param>
    /// <param name="outputDirectory">Directory where the output ISO file is written. When <c>null</c>, the current working directory is used.</param>
    /// <param name="inRoot">Pre-built AVL tree root. When <c>null</c>, the tree is generated from the file system.</param>
    /// <param name="sourceStream">Source ISO stream for reading file data in rewrite mode; <c>null</c> when creating from a file system.</param>
    /// <param name="inName">Explicit output filename. When <c>null</c>, the directory name plus <c>.iso</c> is used.</param>
    /// <param name="progressCallback">Optional callback invoked with (<c>currentBytes</c>, <c>totalBytes</c>) during write.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="prependSectors">
    /// Optional number of 2048-byte sectors to prepend to the output image before the
    /// XISO filesystem begins, leaving room for a video partition. Sector numbers stored
    /// in directory entries remain partition-relative; only physical file positions shift.
    /// </param>
    /// <param name="excludePatterns">
    /// Optional glob patterns of files and directories to omit from the image when creating
    /// from a file system (see <see cref="GlobMatcher"/> for the supported syntax).
    /// Ignored in rewrite mode.
    /// </param>
    /// <param name="progress">
    /// Optional structured progress channel; receives <see cref="ProgressInfo"/> events
    /// (counts, per-entry additions, completion) - see <c>CreateXiso</c>.
    /// </param>
    /// <param name="fileTime">
    /// Optional fixed FILETIME for the volume descriptor (deterministic output, TODO #2).
    /// When <c>null</c> (default), the current time is written, or the source timestamp
    /// is preserved in rewrite mode.
    /// </param>
    /// <param name="layout">Optional explicit sector layout (PlanToEnhance Phase 8).</param>
    /// <returns>A task that completes with 0 on success, 1 on error. The first tuple element is the result code; the second is the output ISO path.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static async Task<(int Result, string? OutIsoPath)> CreateXisoAsync(
        string rootDirectory,
        string? outputDirectory,
        AvlNode? inRoot,
        Stream? sourceStream,
        string? inName,
        ProgressCallback? progressCallback,
        CancellationToken cancellationToken = default,
        int? prependSectors = null,
        IReadOnlyList<string>? excludePatterns = null,
        IProgress<ProgressInfo>? progress = null,
        ulong? fileTime = null,
        XisoLayoutSpec? layout = null,
        XisoLogOptions? log = null) =>
        await Task.Run(() =>
        {
            int result = CreateXiso(rootDirectory, outputDirectory, inRoot, sourceStream,
                out string? outPath, inName, progressCallback, cancellationToken, prependSectors, excludePatterns,
                progress, fileTime, layout: layout, log: log);
            return (result, outPath);
        }, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Validates that the output ISO path does not collide with the source directory.
    /// Covers #55: <c>extract-xiso -c &lt;dir&gt;</c> creating <c>&lt;dir&gt;.iso</c> inside <c>&lt;dir&gt;</c>
    /// with the same leaf name collides on case-insensitive filesystems, and direct equality
    /// (<c>output == source</c>) which is a user error.
    /// </summary>
    /// <param name="fullSource">Full normalized source directory path (trimmed, no trailing separator).</param>
    /// <param name="fullOutput">Full normalized output file path.</param>
    /// <exception cref="ArgumentException">
    /// Thrown when the output path equals the source directory or is inside it with the same leaf name.
    /// </exception>
    private static void ValidateOutputNotColliding(string fullSource, string fullOutput)
    {
        string trimmedOutput = fullOutput.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // Direct equality (e.g. -c src -o src or --pack src src)
        if (string.Equals(fullSource, trimmedOutput, XisoPaths.PathComparison))
        {
            throw new ArgumentException(
                "Output ISO path must not be the same as source directory; use -o <file> or --pack <dir> <out.iso>");
        }

        // Inside with same leaf name (e.g. src/src.iso where src leaf is "src")
        if (trimmedOutput.Length > fullSource.Length &&
            trimmedOutput.StartsWith(fullSource, XisoPaths.PathComparison) &&
            (trimmedOutput[fullSource.Length] == Path.DirectorySeparatorChar ||
             trimmedOutput[fullSource.Length] == Path.AltDirectorySeparatorChar))
        {
            string sourceLeaf = Path.GetFileName(fullSource);
            if (!string.IsNullOrEmpty(sourceLeaf))
            {
                string outFileNameNoExt = Path.GetFileNameWithoutExtension(trimmedOutput);
                if (string.Equals(outFileNameNoExt, sourceLeaf, XisoPaths.PathComparison))
                {
                    throw new ArgumentException(
                        "Output ISO path must not be the same as source directory; use -o <file> or --pack <dir> <out.iso>");
                }
            }
        }
    }

    /// <summary>Per-operation byte accumulator for the pre-write tree walk.</summary>
    private sealed class TreeTotals
    {
        internal long Bytes;
    }
}

// OffsetCalcContext is defined in DataStructures/OffsetCalcContext.cs
