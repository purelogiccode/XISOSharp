using System.Buffers.Binary;
using XISOSharp.BlockDevice;
using XISOSharp.DataStructures;
using XISOSharp.Interfaces;
using XISOSharp.Logging;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// In-place patching of files into an existing XISO image (TODO #5, xdvdfs #165).
/// Unlike the whole-image writer (<see cref="XisoWriter"/>), which rebuilds the
/// image from scratch, the patcher modifies a single file's data plus the
/// directory table(s) that reference it, leaving every other byte untouched.
/// </summary>
/// <remarks>
/// Two cases, chosen automatically per file:
/// <list type="bullet">
/// <item>Replacement fits the existing allocation: data is overwritten in place
/// (with <c>0xFF</c> tail fill) and only the parent table's entry record
/// (start sector + file size, 8 bytes) is updated.</item>
/// <item>Replacement is larger, or the file is new: a free run is allocated via
/// <see cref="SectorAllocator"/> seeded from <see cref="XisoReader.GetSectorLayout(string)"/>,
/// and the parent table is re-serialized with <see cref="DirectoryEntryTableWriter"/>.
/// Value-only changes to ancestor tables (or the volume header, when the root
/// table moves) are applied as surgical 8-byte record patches — ancestor tables
/// never change size, so the move cascade is exactly one table deep.</item>
/// </list>
/// The image file size never changes unless <see cref="XisoPatchOptions.AllowGrow"/>
/// is requested: allocations come from free space inside the image, and a clean
/// <see cref="InvalidDataException"/> is thrown when nothing fits. A
/// <c>.old</c> backup of the pre-patch image is written first (an existing
/// backup is kept, not overwritten) unless disabled.
/// <para>
/// Every write phase runs inside an undo journal: if a host I/O error or
/// cancellation interrupts data, table, header, wipe or grow-descriptor writes,
/// the changed byte ranges are restored and appended growth is truncated, even
/// when no backup was requested. Structured progress reports byte-level
/// <see cref="ProgressInfoType.FileProgress"/> updates, <see cref="ProgressInfoType.FileAdded"/>
/// entries and a final <see cref="ProgressInfoType.FinishedPacking"/> event.
/// </para>
/// </remarks>
public static class XisoPatcher
{
    /// <summary>
    /// Internal phase hook used by tests to inject a failure or cancellation
    /// between write phases. Production callers leave this <c>null</c>.
    /// </summary>
    internal static Action<string>? PatchPhaseHook { get; set; }

    /// <summary>
    /// Copies a host file or directory into an XISO image: replaces the entry
    /// at <paramref name="internalPath"/> when it exists, or adds it as a new
    /// file/directory when only its parent directory exists. Host directories
    /// are merged recursively (existing subdirectories are merged, existing
    /// files replaced, new entries added).
    /// </summary>
    /// <param name="isoPath">Path to the XISO image (modified in place).</param>
    /// <param name="hostFile">Host file or directory whose contents become the new content.</param>
    /// <param name="internalPath">
    /// Destination path inside the image (e.g. <c>/dir/file.bin</c> or
    /// <c>/dir</c>); case-insensitive, <c>/</c>-separated, like the reader
    /// APIs. A host directory may target <c>/</c> to merge into the root.
    /// </param>
    /// <param name="createBackup">
    /// Write a <c>.old</c> backup of the pre-patch image first (default true).
    /// </param>
    /// <exception cref="FileNotFoundException">The host file/directory does not exist.</exception>
    /// <exception cref="XisoFormatException">The image is not a valid XISO.</exception>
    /// <exception cref="InvalidDataException">
    /// The internal path is malformed, a parent is missing, the target type
    /// conflicts (file versus directory), a host name collides or is invalid,
    /// the image is a compressed container, a GOD container or a split set,
    /// or the data/tables do not fit in free space.
    /// </exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static void CopyIntoImage(string isoPath, string hostFile, string internalPath,
        bool createBackup = true, XisoLogOptions? log = null) =>
        CopyIntoImage(isoPath, hostFile, internalPath,
            new XisoPatchOptions { CreateBackup = createBackup, Log = log });

    /// <summary>
    /// Copies a host file or directory into an XISO image with explicit patch
    /// options (backup policy, growable allocation, dry-run, symlink policy,
    /// cancellation, progress and per-operation logging).
    /// </summary>
    public static void CopyIntoImage(string isoPath, string hostFile, string internalPath,
        XisoPatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(isoPath);
        ArgumentException.ThrowIfNullOrEmpty(hostFile);
        ArgumentNullException.ThrowIfNull(internalPath);
        using PatchTarget target = PatchTarget.ForPath(isoPath);
        CopyHostPathIntoImage(target, hostFile, internalPath, options);
    }

    /// <summary>
    /// Copies a file or directory from an <see cref="ISourceFilesystem"/> into
    /// an XISO image path.
    /// </summary>
    public static void CopyIntoImage(string isoPath, ISourceFilesystem sourceFilesystem, string sourcePath,
        string internalPath, XisoPatchOptions? options = null, XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFilesystem);
        ArgumentException.ThrowIfNullOrEmpty(isoPath);
        ArgumentNullException.ThrowIfNull(sourcePath);
        ArgumentNullException.ThrowIfNull(internalPath);
        using PatchTarget target = PatchTarget.ForPath(isoPath);
        XisoPatchOptions effective = (options ?? new XisoPatchOptions()) with { Log = log ?? options?.Log };
        CopySourcePathIntoImage(target, sourceFilesystem, sourcePath, internalPath, effective);
    }

    /// <summary>
    /// Copies a single file from a caller-supplied stream into an XISO image path.
    /// The stream is read from its current position to the end and remains open.
    /// </summary>
    public static void CopyIntoImage(string isoPath, Stream sourceStream, string internalPath,
        XisoPatchOptions? options = null, XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(sourceStream);
        ArgumentException.ThrowIfNullOrEmpty(isoPath);
        ArgumentNullException.ThrowIfNull(internalPath);
        using PatchTarget target = PatchTarget.ForPath(isoPath);
        XisoPatchOptions effective = (options ?? new XisoPatchOptions()) with { Log = log ?? options?.Log };
        CopyStreamIntoImage(target, sourceStream, internalPath, effective);
    }

    /// <summary>
    /// Copies a host file or directory into a caller-owned writable seekable
    /// XISO stream. The stream is patched in place and remains open; stream
    /// targets do not create <c>.old</c> backups.
    /// </summary>
    public static void CopyIntoImage(Stream isoStream, string hostFile, string internalPath,
        XisoPatchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(isoStream);
        ArgumentException.ThrowIfNullOrEmpty(hostFile);
        ArgumentNullException.ThrowIfNull(internalPath);
        using PatchTarget target = PatchTarget.ForStream(isoStream);
        CopyHostPathIntoImage(target, hostFile, internalPath, StreamTargetOptions(options));
    }

    /// <summary>
    /// Copies a file or directory from an <see cref="ISourceFilesystem"/> into a
    /// caller-owned writable seekable XISO stream.
    /// </summary>
    public static void CopyIntoImage(Stream isoStream, ISourceFilesystem sourceFilesystem, string sourcePath,
        string internalPath, XisoPatchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(isoStream);
        ArgumentNullException.ThrowIfNull(sourceFilesystem);
        ArgumentNullException.ThrowIfNull(sourcePath);
        ArgumentNullException.ThrowIfNull(internalPath);
        using PatchTarget target = PatchTarget.ForStream(isoStream);
        CopySourcePathIntoImage(target, sourceFilesystem, sourcePath, internalPath,
            StreamTargetOptions(options));
    }

    /// <summary>
    /// Copies a single file from a stream source into a caller-owned writable
    /// seekable XISO stream.
    /// </summary>
    public static void CopyIntoImage(Stream isoStream, Stream sourceStream, string internalPath,
        XisoPatchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(isoStream);
        ArgumentNullException.ThrowIfNull(sourceStream);
        ArgumentNullException.ThrowIfNull(internalPath);
        using PatchTarget target = PatchTarget.ForStream(isoStream);
        CopyStreamIntoImage(target, sourceStream, internalPath, StreamTargetOptions(options));
    }

    /// <summary>
    /// Copies a host file or directory into an <see cref="IBlockDevice"/>-backed
    /// writable XISO image. The device remains open; device targets do not create
    /// <c>.old</c> backups.
    /// </summary>
    public static void CopyIntoImage(IBlockDevice isoDevice, string hostFile, string internalPath,
        XisoPatchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(isoDevice);
        ArgumentException.ThrowIfNullOrEmpty(hostFile);
        ArgumentNullException.ThrowIfNull(internalPath);
        using PatchTarget target = PatchTarget.ForDevice(isoDevice);
        CopyHostPathIntoImage(target, hostFile, internalPath, StreamTargetOptions(options));
    }

    /// <summary>
    /// Copies a file or directory from an <see cref="ISourceFilesystem"/> into
    /// an <see cref="IBlockDevice"/>-backed writable XISO image.
    /// </summary>
    public static void CopyIntoImage(IBlockDevice isoDevice, ISourceFilesystem sourceFilesystem,
        string sourcePath, string internalPath, XisoPatchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(isoDevice);
        ArgumentNullException.ThrowIfNull(sourceFilesystem);
        ArgumentNullException.ThrowIfNull(sourcePath);
        ArgumentNullException.ThrowIfNull(internalPath);
        using PatchTarget target = PatchTarget.ForDevice(isoDevice);
        CopySourcePathIntoImage(target, sourceFilesystem, sourcePath, internalPath,
            StreamTargetOptions(options));
    }

    /// <summary>
    /// Copies a single file from a stream source into an
    /// <see cref="IBlockDevice"/>-backed writable XISO image.
    /// </summary>
    public static void CopyIntoImage(IBlockDevice isoDevice, Stream sourceStream, string internalPath,
        XisoPatchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(isoDevice);
        ArgumentNullException.ThrowIfNull(sourceStream);
        ArgumentNullException.ThrowIfNull(internalPath);
        using PatchTarget target = PatchTarget.ForDevice(isoDevice);
        CopyStreamIntoImage(target, sourceStream, internalPath, StreamTargetOptions(options));
    }

    /// <summary>Asynchronous wrapper over <see cref="CopyIntoImage(string,string,string,XisoPatchOptions)"/>.</summary>
    public static Task CopyIntoImageAsync(string isoPath, string hostFile, string internalPath,
        XisoPatchOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => CopyIntoImage(isoPath, hostFile, internalPath, options ?? new XisoPatchOptions()),
            cancellationToken);

    /// <summary>Asynchronous wrapper over source-filesystem copy-in.</summary>
    public static Task CopyIntoImageAsync(string isoPath, ISourceFilesystem sourceFilesystem, string sourcePath,
        string internalPath, XisoPatchOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => CopyIntoImage(isoPath, sourceFilesystem, sourcePath, internalPath, options),
            cancellationToken);

    /// <summary>Asynchronous wrapper over stream-source copy-in.</summary>
    public static Task CopyIntoImageAsync(string isoPath, Stream sourceStream, string internalPath,
        XisoPatchOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => CopyIntoImage(isoPath, sourceStream, internalPath, options), cancellationToken);

    /// <summary>
    /// Copies a host file or directory into a new plain XISO image built from a
    /// container/split/GOD/STFS/ZAR source, without mutating the source. The
    /// source tree is extracted in memory, patched with copy-in merge semantics
    /// and repacked to <paramref name="outputIsoPath"/>.
    /// </summary>
    public static void CopyIntoNewImage(string sourceImagePath, string hostFile, string internalPath,
        string outputIsoPath, XisoPatchOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceImagePath);
        ArgumentException.ThrowIfNullOrEmpty(hostFile);
        ArgumentNullException.ThrowIfNull(internalPath);
        ArgumentException.ThrowIfNullOrEmpty(outputIsoPath);
        if (XisoPaths.AreSamePath(Path.GetFullPath(sourceImagePath), Path.GetFullPath(outputIsoPath)))
            throw new IOException("Output path must not overwrite the source image.");

        options ??= new XisoPatchOptions();
        using IDisposable logScope = XisoLogScope.Begin(options.Log);
        options.CancellationToken.ThrowIfCancellationRequested();
        MemoryFilesystem target = BuildPatchedMemoryTree(sourceImagePath, hostFile, internalPath, options);
        int result = XisoWriter.PackFromDirectory(target, string.Empty, outputIsoPath, CreateNamePolicy.Warn,
            cancellationToken: options.CancellationToken, log: options.Log);
        if (result != 0)
            throw new IOException($"Failed to repack patched image to '{outputIsoPath}'.");
    }

    /// <summary>
    /// Copies a host file or directory into a new plain XISO image written to a
    /// caller-owned stream, built from a container/split/GOD/STFS/ZAR source
    /// without mutating the source. The output stream remains open.
    /// </summary>
    public static void CopyIntoNewImage(string sourceImagePath, string hostFile, string internalPath,
        Stream outputIsoStream, XisoPatchOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceImagePath);
        ArgumentException.ThrowIfNullOrEmpty(hostFile);
        ArgumentNullException.ThrowIfNull(internalPath);
        ArgumentNullException.ThrowIfNull(outputIsoStream);
        if (!outputIsoStream.CanWrite || !outputIsoStream.CanSeek)
            throw new ArgumentException("Output stream must be writable and seekable.", nameof(outputIsoStream));
        options ??= new XisoPatchOptions();
        using IDisposable logScope = XisoLogScope.Begin(options.Log);
        options.CancellationToken.ThrowIfCancellationRequested();
        MemoryFilesystem target = BuildPatchedMemoryTree(sourceImagePath, hostFile, internalPath, options);
        int result = XisoWriter.PackFromDirectory(target, string.Empty, outputIsoStream, null,
            cancellationToken: options.CancellationToken, log: options.Log);
        if (result != 0)
            throw new IOException("Failed to repack patched image to the output stream.");
    }

    private static MemoryFilesystem BuildPatchedMemoryTree(string sourceImagePath, string hostFile,
        string internalPath, XisoPatchOptions options)
    {
        MemoryFilesystem target = new();
        if (StfsSharp.StfsPackage.IsStfsPackage(sourceImagePath))
        {
            using StfsSharp.StfsPackage package = StfsSharp.StfsFile.OpenPackage(sourceImagePath);
            foreach (StfsSharp.Models.StfsEntry entry in package.Entries)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                string path = entry.Path.Replace('\\', '/').Trim('/');
                if (path.Length == 0)
                    continue;
                if (entry.IsDirectory)
                {
                    target.CreateDirectory(path);
                    continue;
                }

                using Stream destination = target.CreateFile(path, entry.Size);
                package.CopyTo(entry, destination);
            }
        }
        else
        {
            int result = XisoReader.UnpackImage(sourceImagePath, target, options.CancellationToken);
            if (result != 0)
                throw new IOException($"Failed to read source image tree: '{sourceImagePath}'.");
        }

        string resolvedPath = ResolvePatchedInternalPath(internalPath, options.NamePolicy, options.NameCharset);
        if (Directory.Exists(hostFile))
        {
            string[] segments = SplitInternalPath(resolvedPath, allowRoot: true);
            string relative = string.Join('/', segments);
            EnsureOverlayDirectoryExists(target, relative, resolvedPath);
            OverlayHostDirectory(target, relative, hostFile, options);
        }
        else if (File.Exists(hostFile))
        {
            string[] segments = SplitInternalPath(resolvedPath);
            string relative = string.Join('/', segments);
            string parent = segments.Length <= 1 ? string.Empty : string.Join('/', segments[..^1]);
            if (!target.DirectoryExists(parent))
                throw XisoPathErrors.NotFound(internalPath, $"Path not found in XISO: {internalPath}");
            SourceEntry? existing = target.EnumerateEntries(parent).FirstOrDefault(e =>
                string.Equals(e.Name, segments[^1], StringComparison.OrdinalIgnoreCase));
            if (existing is { IsDirectory: true })
            {
                throw new InvalidDataException(
                    $"Cannot copy file into '{internalPath}': it is a directory in the image.");
            }

            CopyHostFileToOverlay(target, hostFile, relative, options);
        }
        else
        {
            throw new FileNotFoundException($"Host file not found: {hostFile}", hostFile);
        }

        return target;
    }

    private static void EnsureOverlayDirectoryExists(MemoryFilesystem target, string relativePath,
        string contextPath)
    {
        if (relativePath.Length == 0)
            return;
        string[] segments = relativePath.Split('/');
        string parent = segments.Length <= 1 ? string.Empty : string.Join('/', segments[..^1]);
        if (!target.DirectoryExists(parent) && target.DirectoryExists(relativePath))
            return;
        if (!target.DirectoryExists(parent))
            throw XisoPathErrors.NotFound(contextPath, $"Path not found in XISO: {contextPath}");
        SourceEntry? existing = target.EnumerateEntries(parent).FirstOrDefault(e =>
            string.Equals(e.Name, segments[^1], StringComparison.OrdinalIgnoreCase));
        if (existing is { IsDirectory: false })
        {
            throw new InvalidDataException(
                $"Cannot copy directory into '{contextPath}': it is a file in the image.");
        }

        if (existing is null)
            target.CreateDirectory(relativePath);
    }

    private static void OverlayHostDirectory(MemoryFilesystem target, string relativeDirectory,
        string hostDirectory, XisoPatchOptions options)
    {
        options.CancellationToken.ThrowIfCancellationRequested();
        Dictionary<string, SourceEntry> existing = target.EnumerateEntries(relativeDirectory)
            .ToDictionary(static e => e.Name, static e => e, StringComparer.OrdinalIgnoreCase);
        string[] hostEntries = Directory.GetFileSystemEntries(hostDirectory);
        Array.Sort(hostEntries, StringComparer.Ordinal);
        HashSet<string> usedNames = new(StringComparer.OrdinalIgnoreCase);

        foreach (string entryPath in hostEntries)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            string rawName = Path.GetFileName(entryPath);
            if (string.IsNullOrEmpty(rawName))
                continue;

            string name = ResolveOverlayEntryName(existing, rawName, entryPath, options.NamePolicy,
                options.NameCharset, usedNames);
            FileAttributes attributes = File.GetAttributes(entryPath);
            bool isDirectory = (attributes & FileAttributes.Directory) != FileAttributes.None;
            bool isLink = (attributes & FileAttributes.ReparsePoint) != FileAttributes.None;
            if (isLink && options.SymlinkMode == SymlinkMode.Reject)
            {
                throw new InvalidDataException(
                    $"Cannot copy link '{entryPath}': symlink mode is reject.");
            }

            if (isDirectory && isLink)
            {
                Logger.LogErr(options.SymlinkMode == SymlinkMode.Skip
                    ? $"warning: skipping directory link '{entryPath}' (symlink mode is skip).\n"
                    : $"warning: skipping directory link '{entryPath}' (links are not copied into images).\n");
                continue;
            }

            if (!isDirectory && isLink && options.SymlinkMode == SymlinkMode.Skip)
            {
                Logger.LogErr($"warning: skipping file link '{entryPath}' (symlink mode is skip).\n");
                continue;
            }

            string childRelative = relativeDirectory.Length == 0 ? name : relativeDirectory + "/" + name;
            bool hasExisting = existing.TryGetValue(name, out SourceEntry existingEntry);
            if (isDirectory)
            {
                if (hasExisting && !existingEntry.IsDirectory)
                {
                    throw new InvalidDataException(
                        $"Cannot copy directory '{entryPath}' over file '/{childRelative}' in the image.");
                }

                if (!hasExisting)
                    target.CreateDirectory(childRelative);
                OverlayHostDirectory(target, childRelative, entryPath, options);
            }
            else
            {
                if (hasExisting && existingEntry.IsDirectory)
                {
                    throw new InvalidDataException(
                        $"Cannot copy file '{entryPath}' over directory '/{childRelative}' in the image.");
                }

                CopyHostFileToOverlay(target, entryPath, childRelative, options);
                existing[name] = new SourceEntry(name, IsDirectory: false,
                    XisoWriter.PackedFileLength(new FileInfo(entryPath)));
            }
        }
    }

    private static string ResolveOverlayEntryName(Dictionary<string, SourceEntry> existing, string rawName,
        string contextPath, CreateNamePolicy policy, XisoNameCharset charset, HashSet<string> usedNames)
    {
        bool representable = XisoNameRules.TryEncodeHostComponent(rawName, charset, out string rawInternal);
        if (policy == CreateNamePolicy.Warn)
        {
            string? error = XisoNameRules.GetComponentError(rawName, charset);
            if (error != null)
            {
                bool onlyTooLong = rawName.Length > XisoNameRules.MaxComponentLength &&
                                   representable &&
                                   !rawName.Contains('/') && !rawName.Contains('\\');
                if (!onlyTooLong)
                    throw new InvalidDataException($"{error} Source path: '{contextPath}'.");
                Logger.LogErr($"warning: {error} Source path: '{contextPath}'.\n");
                Logger.Warned = true;
            }

            string effectiveName = representable ? rawInternal : rawName;
            if (!usedNames.Add(effectiveName))
            {
                throw new InvalidDataException(
                    $"Cannot copy directory: host/name collision - entries collide case-insensitively on '{rawName}' ({contextPath}).");
            }

            return effectiveName;
        }

        string sanitized = XisoNameRules.SanitizeCreateComponent(rawName, charset);
        string sanitizedDisplay = XisoNameRules.DecodeInternalName(sanitized, charset);
        string compare = representable ? rawInternal : rawName;
        if (policy == CreateNamePolicy.Sanitize)
        {
            if (!usedNames.Add(sanitized))
            {
                throw new InvalidDataException(
                    $"Cannot copy '{contextPath}': sanitized name '{sanitizedDisplay}' collides with another host entry " +
                    "in the same directory (rename the source or use --name-policy auto-rename).");
            }

            if (existing.ContainsKey(sanitized) &&
                !string.Equals(sanitized, compare, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Cannot copy '{contextPath}': sanitized name '{sanitizedDisplay}' collides with an existing image entry " +
                    "in the same directory (rename the source or use --name-policy auto-rename).");
            }
        }
        else
        {
            bool replacesSameExisting = string.Equals(sanitized, compare, StringComparison.OrdinalIgnoreCase) &&
                                        existing.ContainsKey(sanitized);
            if (usedNames.Contains(sanitized) || (!replacesSameExisting && existing.ContainsKey(sanitized)))
            {
                HashSet<string> taken = new(existing.Keys, StringComparer.OrdinalIgnoreCase);
                taken.UnionWith(usedNames);
                sanitized = XisoNameRules.MakeUniqueCreateComponent(sanitized, taken);
                sanitizedDisplay = XisoNameRules.DecodeInternalName(sanitized, charset);
            }

            usedNames.Add(sanitized);
        }

        if (!string.Equals(sanitized, compare, StringComparison.Ordinal))
        {
            Logger.LogErr($"warning: sanitized host name '{rawName}' to '{sanitizedDisplay}' ({contextPath}).\n");
            Logger.Warned = true;
        }

        return sanitized;
    }

    private static void CopyHostFileToOverlay(MemoryFilesystem target, string hostFile, string relativePath,
        XisoPatchOptions options)
    {
        options.CancellationToken.ThrowIfCancellationRequested();
        FileInfo info = new(hostFile);
        if (!info.Exists)
            throw new FileNotFoundException($"Host file not found: {hostFile}", hostFile);
        long length = XisoWriter.PackedFileLength(info);
        if (length > uint.MaxValue)
            throw new XisoFileTooLargeException(Path.GetFileName(relativePath), length);

        using FileStream input = new(hostFile, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.SequentialScan);
        if (Logger.MediaEnable &&
            string.Equals(Path.GetExtension(relativePath), ".xbe", StringComparison.OrdinalIgnoreCase))
        {
            using Stream output = target.CreateFile(relativePath, length);
            long written = CopyPatchedStream(input, hostFile, length, output,
                options.CancellationToken);
            if (written != length)
            {
                throw new IOException(
                    $"Host file '{hostFile}' ended early while copying into the image.");
            }

            return;
        }

        using (Stream destination = target.CreateFile(relativePath, length))
        {
            byte[] buffer = new byte[1 << 20];
            long copied = 0;
            while (copied < length)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(buffer.Length, length - copied);
                int read = input.Read(buffer, 0, toRead);
                if (read <= 0)
                    throw new IOException($"Host file '{hostFile}' ended early while copying into the image.");
                destination.Write(buffer, 0, read);
                copied += read;
            }
        }
    }

    private static XisoPatchOptions StreamTargetOptions(XisoPatchOptions? options) =>
        (options ?? new XisoPatchOptions()) with { CreateBackup = false };

    private static void CopyHostPathIntoImage(PatchTarget target, string hostFile, string internalPath,
        XisoPatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        using IDisposable logScope = XisoLogScope.Begin(options.Log);
        options.CancellationToken.ThrowIfCancellationRequested();
        internalPath = ResolvePatchedInternalPath(internalPath, options.NamePolicy, options.NameCharset);

        if (Directory.Exists(hostFile))
        {
            CopyDirectoryIntoImage(target, hostFile, sourceFilesystem: null, internalPath, options);
            return;
        }

        if (!File.Exists(hostFile))
            throw new FileNotFoundException($"Host file not found: {hostFile}", hostFile);

        string fileName = SplitInternalPath(internalPath)[^1];
        long length = XisoWriter.PackedFileLength(new FileInfo(hostFile));
        if (length > uint.MaxValue)
            throw new XisoFileTooLargeException(fileName, length);
        PatchFileSource source = PatchFileSource.FromHostFile(hostFile);
        source.ValidateLength(length);
        ApplySingleFilePatch(target, source, length, fileName, internalPath, options);
    }

    private static void CopySourcePathIntoImage(PatchTarget target, ISourceFilesystem sourceFilesystem,
        string sourcePath, string internalPath, XisoPatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        using IDisposable logScope = XisoLogScope.Begin(options.Log);
        options.CancellationToken.ThrowIfCancellationRequested();
        internalPath = ResolvePatchedInternalPath(internalPath, options.NamePolicy, options.NameCharset);

        (string storePath, bool isDirectory, long length) = ResolveSourceEntry(sourceFilesystem, sourcePath);
        if (isDirectory)
        {
            CopyDirectoryIntoImage(target, storePath, sourceFilesystem, internalPath, options);
            return;
        }

        string fileName = SplitInternalPath(internalPath)[^1];
        if (length < 0)
            throw new InvalidDataException($"Source filesystem reported a negative length for '{storePath}'.");
        if (length > uint.MaxValue)
            throw new XisoFileTooLargeException(fileName, length);
        PatchFileSource source = PatchFileSource.FromSourceFile(sourceFilesystem, storePath);
        ApplySingleFilePatch(target, source, length, fileName, internalPath, options);
    }

    private static void CopyStreamIntoImage(PatchTarget target, Stream sourceStream, string internalPath,
        XisoPatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sourceStream);
        using IDisposable logScope = XisoLogScope.Begin(options.Log);
        options.CancellationToken.ThrowIfCancellationRequested();
        internalPath = ResolvePatchedInternalPath(internalPath, options.NamePolicy, options.NameCharset);
        string fileName = SplitInternalPath(internalPath)[^1];

        if (sourceStream.CanSeek)
        {
            long start = sourceStream.Position;
            long remaining = sourceStream.Length - start;
            if (remaining < 0)
                remaining = 0;
            if (remaining > uint.MaxValue)
                throw new XisoFileTooLargeException(fileName, remaining);
            PatchFileSource seekable = PatchFileSource.FromSeekableStream(sourceStream, start, remaining,
                fileName);
            ApplySingleFilePatch(target, seekable, remaining, fileName, internalPath, options);
            return;
        }

        // Non-seekable streams have no length before reading; spool to a temp
        // file (bounded 64 KiB buffer) so planning can allocate sectors without
        // holding the whole file in memory.
        string tempPath = Path.Combine(Path.GetTempPath(), $"xiso-copyin-{Guid.NewGuid():N}.tmp");
        long length = 0;
        try
        {
            using (FileStream spool = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       65536, FileOptions.SequentialScan))
            {
                byte[] buffer = new byte[65536];
                while (true)
                {
                    options.CancellationToken.ThrowIfCancellationRequested();
                    int read = sourceStream.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                        break;
                    length += read;
                    if (length > uint.MaxValue)
                        throw new XisoFileTooLargeException(fileName, length);
                    spool.Write(buffer, 0, read);
                }
            }

            PatchFileSource spooled = PatchFileSource.FromHostFile(tempPath);
            ApplySingleFilePatch(target, spooled, length, fileName, internalPath, options);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static (string StorePath, bool IsDirectory, long Length) ResolveSourceEntry(
        ISourceFilesystem sourceFilesystem, string sourcePath)
    {
        string normalized = sourcePath.Replace('\\', '/').Trim('/');
        if (normalized is "." or "")
            normalized = string.Empty;
        if (sourceFilesystem.DirectoryExists(normalized))
            return (normalized, true, 0);

        int slash = normalized.LastIndexOf('/');
        string parent = slash < 0 ? string.Empty : normalized[..slash];
        string leaf = slash < 0 ? normalized : normalized[(slash + 1)..];
        if (!sourceFilesystem.DirectoryExists(parent))
            throw new FileNotFoundException($"Source path not found: {sourcePath}", sourcePath);
        foreach (SourceEntry entry in sourceFilesystem.EnumerateEntries(parent))
        {
            if (!string.Equals(entry.Name, leaf, StringComparison.OrdinalIgnoreCase))
                continue;
            string resolved = parent.Length == 0 ? entry.Name : parent + "/" + entry.Name;
            return (resolved, entry.IsDirectory, entry.IsDirectory ? 0 : entry.Length);
        }

        throw new FileNotFoundException($"Source path not found: {sourcePath}", sourcePath);
    }

    private static void ApplySingleFilePatch(PatchTarget target, PatchFileSource source, long newLength,
        string fileName, string internalPath, XisoPatchOptions options)
    {
        string[] segments = SplitInternalPath(internalPath);
        string progressPath = internalPath.Replace('\\', '/');

        using Stream planStream = target.OpenReadStream();
        VolumeInfo volInfo = XisoReader.GetVolumeInfo(planStream, target.Label);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {target.Label}");

        SectorLayout layout = XisoReader.GetSectorLayout(planStream, target.Label);
        string canonicalParent = ResolveCanonicalParentPath(planStream, target.Label, segments, internalPath);
        EntryInfo? existing = XisoReader.GetEntryInfo(planStream, target.Label, internalPath);
        if (existing?.IsDirectory == true)
        {
            throw new InvalidDataException(
                $"Cannot copy file into '{internalPath}': it is a directory in the image.");
        }

        List<DirectoryEntryTableWriter.DirectoryTableEntry>? siblings = null;
        if (existing == null)
            siblings = ReadSiblingEntries(planStream, target.Label, layout, canonicalParent);

        PatchSpace space = new(layout, options.AllowGrow, target.Label);
        long? finalLength;
        uint writtenSector;
        ReplaceFilePlan? replacePlan = null;
        AddFilePlan? addPlan = null;
        if (existing != null)
        {
            replacePlan = PlanReplaceFile(space, layout, volInfo.DiscLseek, canonicalParent,
                existing, newLength, internalPath);
            finalLength = ComputeGrownLength(space, volInfo);
            writtenSector = replacePlan.TargetSector;
        }
        else
        {
            addPlan = PlanAddFile(space, layout, volInfo.DiscLseek, canonicalParent, fileName, newLength,
                siblings!, internalPath);
            finalLength = ComputeGrownLength(space, volInfo);
            writtenSector = addPlan.DataSector;
        }

        if (options.DryRun)
            return;

        source.ValidateLength(newLength);

        // Close the planning view before opening a path target with Share.None.
        ClosePlanningStream(planStream);

        if (replacePlan is not null)
        {
            ReplaceFilePlan plan = replacePlan;
            ExecuteTransactionalPatch(target, options, finalLength, tx =>
            {
                ReplaceFile(tx, plan, source, newLength, canonicalParent, fileName, existing!, options,
                    progressPath);
                ApplyGrowDescriptors(tx, volInfo, finalLength, options);
            });
        }
        else
        {
            AddFilePlan plan = addPlan!;
            ExecuteTransactionalPatch(target, options, finalLength, tx =>
            {
                AddFile(tx, plan, source, newLength, options, progressPath);
                ApplyGrowDescriptors(tx, volInfo, finalLength, options);
            });
        }

        options.Progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
            Path: progressPath,
            Sector: writtenSector,
            Size: newLength));
        options.Progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
    }

    private static void ClosePlanningStream(Stream planStream)
    {
        // For NonClosingStream wrappers Dispose is a no-op; for a path target's
        // owned FileStream using-disposal at scope end would otherwise remain
        // open during the Share.None transactional open.
        planStream.Dispose();
    }

    /// <summary>
    /// Removes a file or empty directory from an XISO image in place. Removing a
    /// non-empty directory requires <see cref="Remove(string,string,bool,XisoPatchOptions?)"/>
    /// with <c>recursive: true</c>.
    /// </summary>
    /// <param name="isoPath">Image path (modified in place unless dry-run).</param>
    /// <param name="internalPath">File or directory path inside the image.</param>
    /// <param name="options">Patch options; <c>null</c> uses defaults.</param>
    public static void Remove(string isoPath, string internalPath, XisoPatchOptions? options = null) =>
        Remove(isoPath, internalPath, recursive: false, options);

    /// <summary>
    /// Removes a file or directory from an XISO image in place. Directories are
    /// rejected when non-empty unless <paramref name="recursive"/> is <c>true</c>;
    /// freed extents are wiped and reused by later patches.
    /// </summary>
    /// <param name="isoPath">Image path (modified in place unless dry-run).</param>
    /// <param name="internalPath">File or directory path inside the image.</param>
    /// <param name="recursive">Remove a non-empty directory and its entire subtree.</param>
    /// <param name="options">Patch options; <c>null</c> uses defaults.</param>
    public static void Remove(string isoPath, string internalPath, bool recursive,
        XisoPatchOptions? options = null)
    {
        options ??= new XisoPatchOptions();
        ArgumentNullException.ThrowIfNull(options);
        using IDisposable logScope = XisoLogScope.Begin(options.Log);
        options.CancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(isoPath);
        ArgumentException.ThrowIfNullOrEmpty(internalPath);

        string[] segments = SplitInternalPath(internalPath);
        MutationTree tree = LoadMutationTree(isoPath);
        PatchNode parent = LoadParentForMutation(tree, segments[..^1], internalPath);
        string leaf = segments[^1];
        if (!parent.Children.TryGetValue(leaf, out PatchNode? target))
            throw XisoPathErrors.NotFound(internalPath, $"Path not found in XISO: {internalPath}");

        if (target.IsDirectory)
        {
            LoadDirectoryChildren(tree.IsoPath, tree.DirExtents, target);
            if (target.Children.Count > 0 && !recursive)
            {
                throw new InvalidDataException(
                    $"Cannot remove directory '{internalPath}': it is not empty; pass recursive=true to remove its contents.");
            }
        }

        if (target.IsDirectory && recursive)
            LoadSubtree(tree, target);

        List<SectorRange> released = [];
        CollectRemovedExtents(target, tree, released);
        parent.Children.Remove(target.Name);
        parent.TableDirty = true;
        MarkAncestorsDirty(parent);
        CommitTreeMutation(tree, options, released);
    }

    /// <summary>
    /// Moves or renames a file or directory inside an XISO image. The
    /// destination parent must exist; destination collisions, root moves, and
    /// moving a directory into its own subtree are rejected before writing.
    /// </summary>
    /// <param name="isoPath">Image path (modified in place unless dry-run).</param>
    /// <param name="sourceInternalPath">Existing file or directory path.</param>
    /// <param name="destinationInternalPath">New file or directory path.</param>
    /// <param name="options">Patch options; <c>null</c> uses defaults.</param>
    public static void Move(string isoPath, string sourceInternalPath, string destinationInternalPath,
        XisoPatchOptions? options = null)
    {
        options ??= new XisoPatchOptions();
        ArgumentNullException.ThrowIfNull(options);
        using IDisposable logScope = XisoLogScope.Begin(options.Log);
        options.CancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(isoPath);
        ArgumentException.ThrowIfNullOrEmpty(sourceInternalPath);
        ArgumentException.ThrowIfNullOrEmpty(destinationInternalPath);

        string[] sourceSegments = SplitInternalPath(sourceInternalPath);
        string[] destinationSegments = SplitInternalPath(destinationInternalPath);
        MutationTree tree = LoadMutationTree(isoPath);
        PatchNode sourceParent = LoadParentForMutation(tree, sourceSegments[..^1], sourceInternalPath);
        string sourceName = sourceSegments[^1];
        if (!sourceParent.Children.TryGetValue(sourceName, out PatchNode? source))
            throw XisoPathErrors.NotFound(sourceInternalPath, $"Path not found in XISO: {sourceInternalPath}");

        string destinationName = destinationSegments[^1];
        ValidateDirectoryEntryName(destinationName, destinationInternalPath);
        PatchNode destinationParent = LoadParentForMutation(tree, destinationSegments[..^1],
            destinationInternalPath);

        if (source.IsDirectory && IsSelfOrDescendant(destinationParent, source))
        {
            throw new InvalidDataException(
                $"Cannot move directory '{sourceInternalPath}' into its own subtree '{destinationInternalPath}'.");
        }

        bool sameParent = ReferenceEquals(sourceParent, destinationParent);
        bool sameName = string.Equals(source.Name, destinationName, StringComparison.Ordinal);
        if (sameParent && sameName)
            return;

        if (destinationParent.Children.TryGetValue(destinationName, out PatchNode? collision) &&
            !ReferenceEquals(collision, source))
        {
            throw new InvalidDataException(
                $"Cannot move '{sourceInternalPath}' to '{destinationInternalPath}': destination already exists.");
        }

        sourceParent.Children.Remove(source.Name);
        source.Name = destinationName;
        source.Parent = destinationParent;
        UpdateCanonicalPaths(source, destinationParent.CanonicalPath);
        // The indexer handles both the normal add and the case-only rename where
        // the old key was removed above.
        destinationParent.Children[destinationName] = source;

        sourceParent.TableDirty = true;
        MarkAncestorsDirty(sourceParent);
        if (!sameParent)
        {
            destinationParent.TableDirty = true;
            MarkAncestorsDirty(destinationParent);
        }

        CommitTreeMutation(tree, options, []);
    }

    /// <summary>
    /// Creates an empty directory (serialized as the standard single
    /// <c>0xFF</c> sector) inside an XISO image. Existing directories are a
    /// no-op; conflicts with a file and missing parents are rejected.
    /// </summary>
    /// <param name="isoPath">Image path (modified in place unless dry-run).</param>
    /// <param name="internalPath">Directory path to create.</param>
    /// <param name="options">Patch options; <c>null</c> uses defaults.</param>
    public static void CreateDirectory(string isoPath, string internalPath, XisoPatchOptions? options = null)
    {
        options ??= new XisoPatchOptions();
        ArgumentNullException.ThrowIfNull(options);
        using IDisposable logScope = XisoLogScope.Begin(options.Log);
        options.CancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(isoPath);
        ArgumentException.ThrowIfNullOrEmpty(internalPath);

        string[] segments = SplitInternalPath(internalPath);
        string leaf = segments[^1];
        ValidateDirectoryEntryName(leaf, internalPath);
        MutationTree tree = LoadMutationTree(isoPath);
        PatchNode parent = LoadParentForMutation(tree, segments[..^1], internalPath);
        if (parent.Children.TryGetValue(leaf, out PatchNode? existing))
        {
            if (!existing.IsDirectory)
            {
                throw new InvalidDataException(
                    $"Cannot create directory '{internalPath}': a file with that name exists.");
            }

            return;
        }

        PatchNode created = new()
        {
            Name = leaf,
            IsDirectory = true,
            IsExisting = false,
            CanonicalPath = JoinPath(parent.CanonicalPath, leaf),
            Parent = parent,
            TableDirty = true,
            ChildrenLoaded = true,
        };
        parent.Children.Add(leaf, created);
        parent.TableDirty = true;
        MarkAncestorsDirty(parent);
        CommitTreeMutation(tree, options, []);
        options.Progress?.Report(new ProgressInfo(ProgressInfoType.DirAdded,
            Path: created.CanonicalPath,
            Sector: created.StartSector));
    }

    /// <summary>
    /// Replaces an entry's attribute byte (reserved bits <c>0x48</c> are masked,
    /// the directory bit is enforced to match the entry type).
    /// </summary>
    /// <param name="isoPath">Image path (modified in place unless dry-run).</param>
    /// <param name="internalPath">File or directory path.</param>
    /// <param name="attributes">Raw attribute byte (masked on write).</param>
    /// <param name="options">Patch options; <c>null</c> uses defaults.</param>
    public static void SetAttributes(string isoPath, string internalPath, byte attributes,
        XisoPatchOptions? options = null) =>
        SetAttributes(isoPath, internalPath, attributes, recursive: false, options);

    /// <summary>
    /// Replaces an entry's attribute byte; with <paramref name="recursive"/>
    /// every descendant of a directory is updated as well.
    /// </summary>
    /// <param name="isoPath">Image path (modified in place unless dry-run).</param>
    /// <param name="internalPath">File or directory path.</param>
    /// <param name="attributes">Raw attribute byte (reserved bits masked).</param>
    /// <param name="recursive">Apply to the whole subtree when the target is a directory.</param>
    /// <param name="options">Patch options; <c>null</c> uses defaults.</param>
    public static void SetAttributes(string isoPath, string internalPath, byte attributes, bool recursive,
        XisoPatchOptions? options = null)
    {
        options ??= new XisoPatchOptions();
        ArgumentNullException.ThrowIfNull(options);
        using IDisposable logScope = XisoLogScope.Begin(options.Log);
        options.CancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(isoPath);
        ArgumentException.ThrowIfNullOrEmpty(internalPath);

        string[] segments = SplitInternalPath(internalPath);
        MutationTree tree = LoadMutationTree(isoPath);
        PatchNode parent = LoadParentForMutation(tree, segments[..^1], internalPath);
        string leaf = segments[^1];
        if (!parent.Children.TryGetValue(leaf, out PatchNode? target))
            throw XisoPathErrors.NotFound(internalPath, $"Path not found in XISO: {internalPath}");

        bool applyChildren = recursive && target.IsDirectory;
        if (applyChildren)
            LoadSubtree(tree, target);

        byte normalized = NormalizeEntryAttributes(attributes, target.IsDirectory);
        bool selfChanged = target.Attributes != normalized;
        target.Attributes = normalized;
        bool descendantChanged = applyChildren && ApplyAttributesToChildren(target, attributes);
        if (descendantChanged)
            target.TableDirty = true;
        if (selfChanged)
        {
            parent.TableDirty = true;
            MarkAncestorsDirty(parent);
        }

        if (descendantChanged || selfChanged || target.TableDirty)
        {
            CommitTreeMutation(tree, options, []);
        }

        bool ApplyAttributesToChildren(PatchNode node, byte requested)
        {
            bool changed = false;
            if (!node.IsDirectory || !node.ChildrenLoaded)
                return false;
            foreach (PatchNode child in node.Children.Values)
            {
                byte childNormalized = NormalizeEntryAttributes(requested, child.IsDirectory);
                if (child.Attributes != childNormalized)
                {
                    child.Attributes = childNormalized;
                    changed = true;
                }

                if (child.IsDirectory)
                {
                    bool childDescendants = ApplyAttributesToChildren(child, requested);
                    if (childDescendants)
                        child.TableDirty = true;
                    if (childDescendants)
                        changed = true;
                }
            }

            return changed;
        }
    }

    private static void ValidatePatchableImage(string isoPath)
    {
        if (XisoImageSource.IsCompressedContainerPath(isoPath) || XisoImageSource.IsCompressedImage(isoPath))
        {
            throw new InvalidDataException(
                $"Cannot patch compressed container '{isoPath}' in place (compressed bytes are not patch-stable); decompress it first.");
        }

        if (StfsSharp.StfsFile.IsContainer(isoPath))
        {
            if (StfsSharp.StfsPackage.IsStfsPackage(isoPath))
            {
                throw new InvalidDataException(
                    $"Cannot patch STFS package '{isoPath}' in place; extract it first.");
            }

            throw new InvalidDataException(
                $"Cannot patch GOD container '{isoPath}' in place; decompress it to ISO first.");
        }

        if (XisoSplitter.IsSplitPath(isoPath) || SplitIsoFile.IsSplitPath(isoPath))
        {
            throw new InvalidDataException(
                $"Cannot patch split image '{isoPath}' in place; reassemble the image first.");
        }
    }

    private static void EnterPatchPhase(string phase, XisoPatchOptions options)
    {
        PatchPhaseHook?.Invoke(phase);
        options.CancellationToken.ThrowIfCancellationRequested();
    }

    private static void ExecuteTransactionalPatch(string isoPath, XisoPatchOptions options, long? finalLength,
        Action<PatchTransaction> apply)
    {
        using PatchTarget target = PatchTarget.ForPath(isoPath);
        ExecuteTransactionalPatch(target, options, finalLength, apply);
    }

    private static void ExecuteTransactionalPatch(PatchTarget target, XisoPatchOptions options, long? finalLength,
        Action<PatchTransaction> apply)
    {
        CancellationToken cancellationToken = options.CancellationToken;
        cancellationToken.ThrowIfCancellationRequested();
        EnterPatchPhase("preflight", options);
        if (target.Path is not null)
        {
            using (new FileStream(target.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 64))
            {
                // Preflight access before creating a backup or modifying the image.
            }
        }

        EnterPatchPhase("backup", options);
        if (options.CreateBackup)
        {
            if (target.Path is null)
            {
                throw new NotSupportedException(
                    "Backup (.old) is only supported for file-path targets; set CreateBackup=false for stream or device targets.");
            }

            PrepareBackup(target.Path, true, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();

        using Stream fs = target.OpenWriteStream();
        using PatchTransaction tx = new(fs, cancellationToken);
        try
        {
            EnterPatchPhase("grow", options);
            if (finalLength.HasValue)
                tx.EnsureLength(finalLength.Value);
            apply(tx);
            cancellationToken.ThrowIfCancellationRequested();
            EnterPatchPhase("commit", options);
            tx.Commit();
        }
        catch (Exception ex)
        {
            try
            {
                tx.Rollback();
            }
            catch (Exception rollbackEx)
            {
                throw new IOException(
                    $"Patching '{target.Label}' failed and rollback could not restore the image: {rollbackEx.Message}",
                    new AggregateException(ex, rollbackEx));
            }

            throw;
        }
    }

    private static void PrepareBackup(string isoPath, bool createBackup, CancellationToken cancellationToken)
    {
        if (!createBackup)
            return;

        // Keep the first backup: overwriting a previous `.old` would
        // destroy the true pre-patch original (BUG-LIB-027).
        string backupPath = isoPath + ".old";
        if (File.Exists(backupPath))
            return;

        cancellationToken.ThrowIfCancellationRequested();
        string tempBackup = backupPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (FileStream source = new(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                       FileOptions.SequentialScan))
            using (FileStream destination = new(tempBackup, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 65536, FileOptions.SequentialScan))
            {
                byte[] buffer = new byte[65536];
                long remaining = source.Length;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (read <= 0)
                        throw new EndOfStreamException("Unexpected end of image while writing the backup.");
                    destination.Write(buffer, 0, read);
                    remaining -= read;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(tempBackup, backupPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(backupPath))
            {
                // Another writer created the first backup concurrently; keep it.
                TryDeleteFile(tempBackup);
            }
        }
        catch
        {
            TryDeleteFile(tempBackup);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    private sealed class PatchFileSource
    {
        private readonly Func<Stream> _openRead;
        private readonly Action<long>? _validate;

        private PatchFileSource(string displayName, Func<Stream> openRead, Action<long>? validate)
        {
            DisplayName = displayName;
            _openRead = openRead;
            _validate = validate;
        }

        internal string DisplayName { get; }

        internal Stream OpenRead() => _openRead();

        internal void ValidateLength(long expected) => _validate?.Invoke(expected);

        internal static PatchFileSource FromHostFile(string hostPath)
        {
            return new PatchFileSource(hostPath,
                () => new FileStream(hostPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                    FileOptions.SequentialScan),
                expected =>
                {
                    FileInfo current = new(hostPath);
                    if (!current.Exists)
                        throw new FileNotFoundException($"Host file not found: {hostPath}", hostPath);
                    long currentLength = XisoWriter.PackedFileLength(current);
                    if (currentLength != expected)
                    {
                        throw new IOException(
                            $"Host file '{hostPath}' changed size while copying into the image " +
                            $"(expected {expected} bytes, now {currentLength}).");
                    }
                });
        }

        internal static PatchFileSource FromSourceFile(ISourceFilesystem sourceFilesystem, string storePath)
        {
            return new PatchFileSource(storePath, () => sourceFilesystem.OpenRead(storePath), validate: null);
        }

        internal static PatchFileSource FromSeekableStream(Stream stream, long start, long length,
            string displayName)
        {
            return new PatchFileSource(displayName,
                () => new BoundedSubStream(stream, start, length, ownsParent: false),
                expected =>
                {
                    if (stream.CanSeek && stream.Length - start != expected)
                    {
                        throw new IOException(
                            $"Source stream '{displayName}' changed size while copying into the image " +
                            $"(expected {expected} bytes, now {stream.Length - start}).");
                    }
                });
        }
    }

    private static FileStream OpenPatchStream(string isoPath) => new(
        isoPath,
        new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 65536,
        });

    private sealed class PatchTarget : IDisposable
    {
        private readonly Stream? _sharedStream;
        private readonly WritableBlockDeviceStream? _deviceStream;

        private PatchTarget(string label, string? path, Stream? sharedStream, WritableBlockDeviceStream? deviceStream)
        {
            Label = label;
            Path = path;
            _sharedStream = sharedStream;
            _deviceStream = deviceStream;
        }

        internal string Label { get; }

        internal string? Path { get; }

        internal static PatchTarget ForPath(string isoPath)
        {
            ValidatePatchableImage(isoPath);
            return new PatchTarget(isoPath, isoPath, null, null);
        }

        internal static PatchTarget ForStream(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanWrite || !stream.CanSeek)
            {
                throw new ArgumentException("Patch stream must be readable, writable and seekable.", nameof(stream));
            }

            return new PatchTarget("<stream>", null, stream, null);
        }

        internal static PatchTarget ForDevice(IBlockDevice device)
        {
            ArgumentNullException.ThrowIfNull(device);
            WritableBlockDeviceStream deviceStream = new(device);
            return new PatchTarget("<device>", null, null, deviceStream);
        }

        internal Stream OpenReadStream() => Path is not null
            ? new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536)
            : new NonClosingStream(_deviceStream ?? _sharedStream!);

        internal Stream OpenWriteStream() => Path is not null
            ? OpenPatchStream(Path)
            : new NonClosingStream(_deviceStream ?? _sharedStream!);

        public void Dispose() => _deviceStream?.Dispose();
    }

    private static List<DirectoryEntryTableWriter.DirectoryTableEntry> ReadSiblingEntries(
        Stream imageStream, string imageLabel, SectorLayout layout, string canonicalParent)
    {
        Dictionary<string, uint> dirSizes = layout.Entries.Where(static e => e.IsDirectory)
            .ToDictionary(static e => e.Path, static e => e.FileSize, StringComparer.Ordinal);

        List<DirectoryEntryTableWriter.DirectoryTableEntry> siblings = new();
        foreach (EntryInfo e in XisoReader.ListDirectory(imageStream, imageLabel, canonicalParent))
        {
            siblings.Add(new DirectoryEntryTableWriter.DirectoryTableEntry(
                e.Name,
                e.IsDirectory,
                e.StartSector,
                e.IsDirectory ? dirSizes[JoinPath(canonicalParent, e.Name)] : e.FileSize,
                // BUG-LIB-034: keep the source attribute bits so the rewritten
                // table preserves RO/HID/SYS instead of normalizing to Archive.
                e.Attributes));
        }

        return siblings;
    }

    private sealed record ReplaceFilePlan(
        long DiscLseek,
        FileSectorExtent Parent,
        uint OldSectors,
        uint TargetSector,
        uint WriteSpanSectors,
        bool Reallocated);

    private static ReplaceFilePlan PlanReplaceFile(PatchSpace space, SectorLayout layout, long discLseek,
        string canonicalParent, EntryInfo existing, long newLength, string internalPath)
    {
        FileSectorExtent parent = FindDirExtent(layout, canonicalParent, internalPath);
        uint oldSectors = SectorAllocator.RequiredSectors(existing.FileSize);
        uint need = SectorAllocator.RequiredSectors((ulong)newLength);
        if (need > oldSectors)
        {
            uint target = space.AllocateOrThrow(need, (ulong)newLength);
            return new ReplaceFilePlan(discLseek, parent, oldSectors, target, need, Reallocated: true);
        }

        // need == oldSectors == 0: the old StartSector dangles (writer convention
        // for empty files) - FileSize 0 is never dereferenced, so touch nothing.
        return new ReplaceFilePlan(discLseek, parent, oldSectors, existing.StartSector, oldSectors,
            Reallocated: false);
    }

    private static void ReplaceFile(PatchTransaction tx, ReplaceFilePlan plan, PatchFileSource source,
        long newLength, string canonicalParent, string fileName, EntryInfo existing, XisoPatchOptions options,
        string progressPath)
    {
        if (plan.WriteSpanSectors > 0)
        {
            EnterPatchPhase("data", options);
            WritePatchSourceToTransaction(tx, plan.DiscLseek, plan.TargetSector, plan.WriteSpanSectors,
                source, newLength, fileName, options.Progress, progressPath, options.CancellationToken);
        }

        EnterPatchPhase("table", options);
        PatchEntryRecord(tx, plan.DiscLseek, plan.Parent, fileName, plan.TargetSector,
            (uint)newLength, canonicalParent);

        if (plan.Reallocated && plan.OldSectors > 0)
        {
            EnterPatchPhase("wipe", options);
            WipeSectors(tx, plan.DiscLseek, existing.StartSector, plan.OldSectors);
        }
    }

    private sealed record AddFilePlan(
        long DiscLseek,
        FileSectorExtent Parent,
        uint DataSector,
        uint DataSectors,
        byte[] TableBytes,
        uint NewTableSize,
        uint TableTarget,
        bool TableMoved,
        long HeaderBase,
        FileSectorExtent? Grandparent,
        string? GrandparentPath,
        string? ParentEntryName,
        string FileName);

    private static AddFilePlan PlanAddFile(PatchSpace space, SectorLayout layout, long discLseek,
        string canonicalParent, string fileName, long newLength,
        List<DirectoryEntryTableWriter.DirectoryTableEntry> siblings, string internalPath)
    {
        FileSectorExtent parent = FindDirExtent(layout, canonicalParent, internalPath);
        List<DirectoryEntryTableWriter.DirectoryTableEntry> tableEntries = new(siblings);

        uint dataSectors = SectorAllocator.RequiredSectors((ulong)newLength);
        uint dataSector = space.AllocateOrThrow(dataSectors, (ulong)newLength);
        tableEntries.Add(new DirectoryEntryTableWriter.DirectoryTableEntry(
            fileName, false, dataSector, (uint)newLength));

        AvlNode? table;
        try
        {
            table = DirectoryEntryTableWriter.BuildTable(tableEntries);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException(
                $"Cannot copy into '{internalPath}': {ex.Message}", ex);
        }

        uint newTableSize = DirectoryEntryTableWriter.ComputeTableSize(table);
        byte[] tableBytes = DirectoryEntryTableWriter.SerializeTable(table);
        uint tableSectors = (uint)(tableBytes.Length / Constants.SectorSize);

        bool moved = tableSectors > parent.SectorCount;
        uint tableTarget = moved
            ? space.AllocateOrThrow(tableSectors, (ulong)tableBytes.Length)
            : parent.StartSector;

        long headerBase = -1;
        FileSectorExtent? grandparent = null;
        string? grandparentPath = null;
        string? parentEntryName = null;
        if (canonicalParent.Equals("/", StringComparison.Ordinal))
        {
            // Header base follows the layout: standard sector-32 images keep
            // HeaderOffset; rebuilt sector-0 images carry the header at offset 0.
            headerBase = layout.Volume.DiscLseek +
                         ((long)layout.Volume.DescriptorSector * Constants.SectorSize);
        }
        else
        {
            grandparentPath = canonicalParent[..canonicalParent.LastIndexOf('/')];
            if (grandparentPath.Length == 0)
                grandparentPath = "/";
            grandparent = FindDirExtent(layout, grandparentPath, internalPath);
            parentEntryName = canonicalParent[(canonicalParent.LastIndexOf('/') + 1)..];
        }

        return new AddFilePlan(discLseek, parent, dataSector, dataSectors, tableBytes, newTableSize,
            tableTarget, moved, headerBase, grandparent, grandparentPath, parentEntryName, fileName);
    }

    private static void AddFile(PatchTransaction tx, AddFilePlan plan, PatchFileSource source,
        long newLength, XisoPatchOptions options, string progressPath)
    {
        if (newLength > 0)
        {
            EnterPatchPhase("data", options);
            WritePatchSourceToTransaction(tx, plan.DiscLseek, plan.DataSector, plan.DataSectors,
                source, newLength, plan.FileName, options.Progress, progressPath, options.CancellationToken);
        }

        EnterPatchPhase("table", options);
        long tableAbs = plan.DiscLseek + ((long)plan.TableTarget * Constants.SectorSize);
        tx.Write(tableAbs, plan.TableBytes);
        if (!plan.TableMoved)
        {
            // Same allocation, possibly fewer bytes: 0xFF-fill the stale tail.
            tx.Wipe(tableAbs + plan.TableBytes.Length,
                ((long)plan.Parent.SectorCount * Constants.SectorSize) - plan.TableBytes.Length,
                Constants.PadByte);
        }

        EnterPatchPhase("header", options);
        // Record the new table size even when the table stayed in place: every
        // bounded walker trusts the recorded size, so a stale value would make
        // the appended entry unreachable.
        if (plan.HeaderBase >= 0)
        {
            PatchVolumeHeaderRoot(tx, plan.HeaderBase, plan.TableTarget, plan.NewTableSize);
        }
        else
        {
            uint rounded = plan.NewTableSize +
                           ((Constants.SectorSize - (plan.NewTableSize % Constants.SectorSize)) % Constants.SectorSize);
            PatchEntryRecord(tx, plan.DiscLseek, plan.Grandparent!, plan.ParentEntryName!,
                plan.TableTarget, rounded, plan.GrandparentPath!);
        }

        if (plan.TableMoved && plan.Parent.SectorCount > 0)
        {
            EnterPatchPhase("wipe", options);
            WipeSectors(tx, plan.DiscLseek, plan.Parent.StartSector, plan.Parent.SectorCount);
        }
    }

    /// <summary>
    /// Allocation tracker for one patch batch: starts from the image's used
    /// ranges, can release extents freed within the same batch for reuse, and
    /// optionally grows past the current partition end.
    /// </summary>
    private sealed class PatchSpace
    {
        private readonly List<(uint Start, uint Count)> _used = [];
        private readonly bool _allowGrow;
        private readonly long _initialTotalSectors;
        private readonly string _isoPath;
        private long _totalSectors;

        internal PatchSpace(SectorLayout layout, bool allowGrow, string isoPath)
        {
            _allowGrow = allowGrow;
            _isoPath = isoPath;
            _initialTotalSectors = layout.TotalSectors;
            _totalSectors = layout.TotalSectors;
            foreach (SectorRange range in layout.UsedRanges)
            {
                if (range.SectorCount > 0)
                    _used.Add((range.StartSector, range.SectorCount));
            }

            Normalize();
        }

        internal long TotalSectors => _totalSectors;

        internal bool Grew => _totalSectors > _initialTotalSectors;

        internal void Release(uint startSector, uint sectorCount)
        {
            if (sectorCount == 0)
                return;

            ulong releaseEnd = (ulong)startSector + sectorCount;
            List<(uint Start, uint Count)> remaining = new(_used.Count + 1);
            foreach ((uint start, uint count) in _used)
            {
                ulong end = (ulong)start + count;
                if (end <= startSector || start >= releaseEnd)
                {
                    remaining.Add((start, count));
                    continue;
                }

                if (start < startSector)
                    remaining.Add((start, startSector - start));
                if (end > releaseEnd)
                    remaining.Add(((uint)releaseEnd, (uint)(end - releaseEnd)));
            }

            _used.Clear();
            _used.AddRange(remaining);
            Normalize();
        }

        internal uint AllocateOrThrow(uint sectors, ulong bytes)
        {
            if (TryAllocate(sectors, out uint start))
                return start;

            ulong free = FreeSectorCount();
            throw new InvalidDataException(
                $"Not enough free space in '{_isoPath}': need {sectors} sectors " +
                $"({bytes} bytes) but only {free} sectors are free.", new InvalidOperationException());
        }

        private bool TryAllocate(uint sectors, out uint start)
        {
            if (sectors == 0)
            {
                start = Frontier();
                return true;
            }

            ulong cursor = 0;
            foreach ((uint usedStart, uint usedCount) in _used)
            {
                if (usedStart >= cursor + sectors)
                {
                    start = (uint)cursor;
                    Insert(start, sectors);
                    return true;
                }

                cursor = Math.Max(cursor, (ulong)usedStart + usedCount);
            }

            ulong end = cursor + sectors;
            if (!_allowGrow && end > (ulong)_totalSectors)
            {
                start = 0;
                return false;
            }

            if (end - 1 > uint.MaxValue)
            {
                throw new InvalidDataException(
                    $"Cannot patch '{_isoPath}': allocation exceeds the 32-bit sector address range.");
            }

            start = (uint)cursor;
            Insert(start, sectors);
            if ((long)end > _totalSectors)
                _totalSectors = (long)end;
            return true;
        }

        private uint Frontier()
        {
            ulong max = 0;
            foreach ((uint start, uint count) in _used)
                max = Math.Max(max, (ulong)start + count);
            return max > uint.MaxValue ? uint.MaxValue : (uint)max;
        }

        private ulong FreeSectorCount()
        {
            ulong used = 0;
            foreach ((uint _, uint count) in _used)
                used += count;
            ulong total = _totalSectors > 0 ? (ulong)_totalSectors : 0;
            return total > used ? total - used : 0;
        }

        private void Insert(uint start, uint count)
        {
            _used.Add((start, count));
            Normalize();
        }

        private void Normalize()
        {
            if (_used.Count <= 1)
                return;

            _used.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            List<(uint Start, uint Count)> merged = new(_used.Count);
            foreach ((uint start, uint count) in _used)
            {
                if (merged.Count > 0)
                {
                    (uint lastStart, uint lastCount) = merged[^1];
                    ulong lastEnd = (ulong)lastStart + lastCount;
                    if (start <= lastEnd)
                    {
                        ulong end = Math.Max(lastEnd, (ulong)start + count);
                        merged[^1] = (lastStart, (uint)(end - lastStart));
                        continue;
                    }
                }

                merged.Add((start, count));
            }

            _used.Clear();
            _used.AddRange(merged);
        }
    }

    private static long? ComputeGrownLength(PatchSpace space, VolumeInfo volInfo)
    {
        if (!space.Grew)
            return null;

        long discLseek = volInfo.DiscLseek;
        long partitionBytes = checked(space.TotalSectors * Constants.SectorSize);
        long absoluteBytes = checked(discLseek + partitionBytes);
        long aligned = checked(((absoluteBytes + Constants.FileModulus - 1) / Constants.FileModulus) *
                               Constants.FileModulus);
        long totalSectors = aligned / Constants.SectorSize;
        if (totalSectors > uint.MaxValue)
        {
            throw new InvalidDataException(
                $"Cannot grow image: {totalSectors} sectors exceeds the 32-bit volume descriptor limit.");
        }

        return aligned;
    }

    private static void ApplyGrowDescriptors(PatchTransaction tx, VolumeInfo volInfo, long? finalLength,
        XisoPatchOptions options)
    {
        if (finalLength is null)
            return;

        EnterPatchPhase("descriptors", options);
        UpdateVolumeDescriptorsForGrow(tx, volInfo, finalLength);
    }

    private static void UpdateVolumeDescriptorsForGrow(PatchTransaction tx, VolumeInfo volInfo, long? finalLength)
    {
        if (finalLength is null)
            return;

        uint totalSectors = checked((uint)(finalLength.Value / Constants.SectorSize));
        long pvdOffset = volInfo.DiscLseek + Constants.Ecma119DataAreaStart;
        if (pvdOffset < 0 || pvdOffset + 7 > tx.Length)
            return;

        Span<byte> magic = stackalloc byte[7];
        if (!tx.TryRead(pvdOffset, magic) ||
            magic[0] != 0x01 ||
            !magic[1..6].SequenceEqual("CD001"u8) ||
            magic[6] != 0x01)
        {
            return;
        }

        Span<byte> size = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(size[..4], totalSectors);
        BinaryPrimitives.WriteUInt32BigEndian(size[4..], totalSectors);
        tx.Write(pvdOffset + 80, size);
    }

    private static FileSectorExtent FindDirExtent(SectorLayout layout, string dirPath,
        string internalPath)
    {
        foreach (FileSectorExtent e in layout.Entries)
        {
            if (e.IsDirectory && e.Path.Equals(dirPath, StringComparison.Ordinal))
                return e;
        }

        throw XisoPathErrors.NotFound(internalPath, $"Path not found in XISO: {internalPath}");
    }

    private static string ResolveCanonicalParentPath(Stream imageStream, string imageLabel, string[] segments,
        string internalPath)
    {
        // Rebuild the parent path with on-disk casing so it matches SectorLayout
        // extent paths (which use disk case, unlike the case-insensitive lookup).
        if (segments.Length == 1)
            return "/";

        string current = "/";
        foreach (string seg in segments[..^1])
        {
            string? match = null;
            foreach (EntryInfo e in XisoReader.ListDirectory(imageStream, imageLabel, current))
            {
                if (e.IsDirectory && string.Equals(e.Name, seg, StringComparison.OrdinalIgnoreCase))
                {
                    match = e.Name;
                    break;
                }
            }

            if (match == null)
                throw XisoPathErrors.NotFound(internalPath, $"Path not found in XISO: {internalPath}");
            current = current.Equals("/", StringComparison.Ordinal) ? "/" + match : current + "/" + match;
        }

        return current;
    }

    private static string[] SplitInternalPath(string internalPath, bool allowRoot = false)
    {
        string[] segments = internalPath.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            if (allowRoot)
                return segments;

            throw new InvalidDataException(
                $"Invalid internal path '{internalPath}': must name a file inside the image " +
                "(e.g. /dir/file.bin).");
        }

        foreach (string seg in segments)
        {
            if (seg is "." or "..")
            {
                throw new InvalidDataException(
                    $"Invalid internal path '{internalPath}': '.' and '..' are not allowed.");
            }

            if (seg.Contains('\\'))
            {
                throw new InvalidDataException(
                    $"Invalid internal path '{internalPath}': entry name '{seg}' contains " +
                    "'\\', which is not allowed in XISO directory entries.");
            }

            if (seg.Length > Constants.FilenameMaxChars)
            {
                throw new InvalidDataException(
                    $"Invalid internal path '{internalPath}': entry name '{seg}' exceeds " +
                    $"{Constants.FilenameMaxChars} characters.");
            }

            foreach (char c in seg)
            {
                if (c > 0xFF)
                {
                    throw new InvalidDataException(
                        $"Invalid internal path '{internalPath}': entry name '{seg}' is not " +
                        "Latin-1 encodable.");
                }
            }
        }

        return segments;
    }

    private static void ApplyMediaEnablePatternToBuffer(byte[] buffer, int length)
    {
        ReadOnlySpan<byte> pattern = Constants.MediaEnable;
        Span<byte> span = buffer.AsSpan(0, length);
        int pos = 0;
        while (pos <= length - pattern.Length)
        {
            int found = span[pos..].IndexOf(pattern);
            if (found < 0)
                break;
            int index = pos + found;
            buffer[index + Constants.MediaEnableBytePos] = Constants.MediaEnableByte;
            pos = index + pattern.Length;
        }
    }

    private static void PatchEntryRecord(PatchTransaction tx, long discLseek, FileSectorExtent table,
        string entryName, uint newStartSector, uint newFileSize, string contextPath)
    {
        long tableAbs = discLseek + ((long)table.StartSector * Constants.SectorSize);
        long recordAbs = FindEntryRecordOffset(tx, tableAbs, entryName, contextPath);
        // StartSector field: record is lOffset(2) + rOffset(2) + StartSector(4) + FileSize(4) + ...
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(buf[..4], newStartSector);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[4..], newFileSize);
        tx.Write(recordAbs + 4, buf);
    }

    private static void PatchVolumeHeaderRoot(PatchTransaction tx, long headerBase, uint rootSector,
        uint rootSize)
    {
        // Same field offsets the reader uses (volume header + 20/+ 24).
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(buf[..4], rootSector);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[4..], rootSize);
        tx.Write(headerBase + Constants.HeaderDataLength, buf);
    }

    private static void WipeSectors(PatchTransaction tx, long discLseek, uint startSector, uint sectors) =>
        tx.Wipe(discLseek + ((long)startSector * Constants.SectorSize),
            (long)sectors * Constants.SectorSize, Constants.PadByte);

    private static long FindEntryRecordOffset(PatchTransaction tx, long tableAbs,
        string entryName, string contextPath)
    {
        // Preorder AVL walk identical to the reader's ReadDirectoryEntries
        // (right pushed before left; same sentinels and hardening), returning the
        // absolute offset of the first case-insensitive name match - the same
        // record GetEntryInfo resolves, so the patch hits the right entry.
        Stack<long> stack = new();
        stack.Push(0);
        HashSet<long> visited = new();

        Span<byte> shortBuf = stackalloc byte[2];
        Span<byte> intBuf = stackalloc byte[4];
        Span<byte> byteBuf = stackalloc byte[1];
        Span<byte> headerRest = stackalloc byte[12];

        while (stack.Count > 0)
        {
            long offset = stack.Pop();
            long absOffset = tableAbs + offset;
            if (absOffset < tableAbs || absOffset >= tx.Length)
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{contextPath}': child offset {offset} (seek {absOffset}) " +
                    $"points outside the image (table at {tableAbs}, length {tx.Length}).");
            }

            if (!visited.Add(absOffset))
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{contextPath}': directory cycle detected - entry at offset {absOffset} was already visited.");
            }

            if (visited.Count > Constants.MaxTocEntriesPerTable)
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{contextPath}': too many entries in one directory table " +
                    $"(>{Constants.MaxTocEntriesPerTable}, possible corrupt offset chain).");
            }

            tx.ReadExact(absOffset, shortBuf);
            ushort lOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);
            if (lOffset == Constants.PadShort && offset == 0)
                continue;

            if (lOffset == Constants.EmptyDirectorySentinel && offset == 0)
            {
                bool isAllZeros;
                try
                {
                    tx.ReadExact(absOffset + 2, headerRest);
                    isAllZeros = headerRest[0] == 0 && headerRest[1] == 0 && headerRest[2] == 0 &&
                                 headerRest[3] == 0 && headerRest[4] == 0 && headerRest[5] == 0 &&
                                 headerRest[6] == 0 && headerRest[7] == 0 && headerRest[8] == 0 &&
                                 headerRest[9] == 0 && headerRest[10] == 0 && headerRest[11] == 0;
                }
                catch
                {
                    isAllZeros = false;
                }

                if (isAllZeros)
                    continue;
            }

            tx.ReadExact(absOffset + 2, shortBuf);
            ushort rOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);
            tx.ReadExact(absOffset + 4, intBuf);
            tx.ReadExact(absOffset + 8, intBuf);
            tx.ReadExact(absOffset + 12, byteBuf);
            tx.ReadExact(absOffset + 13, byteBuf);
            byte filenameLength = byteBuf[0];

            byte[] nameBuf = new byte[filenameLength];
            tx.ReadExact(absOffset + 14, nameBuf);
            string filename = Latin1Encoding.Instance.GetString(nameBuf);

            if (!string.Equals(filename, ".", StringComparison.Ordinal) &&
                !string.Equals(filename, "..", StringComparison.Ordinal) &&
                string.Equals(filename, entryName, StringComparison.OrdinalIgnoreCase))
            {
                return absOffset;
            }

            if (rOffset != 0 && rOffset != Constants.PadShort)
                stack.Push((long)rOffset * Constants.DwordSize);
            if (lOffset != 0 && lOffset != Constants.PadShort)
                stack.Push((long)lOffset * Constants.DwordSize);
        }

        throw new InvalidDataException(
            $"Cannot patch '{contextPath}': entry '{entryName}' not found in its directory table.");
    }

    private sealed class PatchNode
    {
        public required string Name { get; set; }
        public bool IsDirectory { get; init; }
        public bool IsExisting { get; init; }
        public required string CanonicalPath { get; set; }
        public PatchNode? Parent { get; set; }
        public byte Attributes { get; set; }
        public uint StartSector { get; set; }
        public uint FileSize { get; set; }
        public uint OriginalStartSector { get; init; }
        public uint OriginalSectorCount { get; init; }
        public Dictionary<string, PatchNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool ChildrenLoaded { get; set; }
        public bool TableDirty { get; set; }
        public PatchFileSource? SourceFile { get; set; }
    }

    private sealed record MutationTree(
        string IsoPath,
        VolumeInfo Volume,
        SectorLayout Layout,
        Dictionary<string, FileSectorExtent> DirExtents,
        PatchNode Root);

    private static MutationTree LoadMutationTree(string isoPath)
    {
        ValidatePatchableImage(isoPath);
        VolumeInfo volume = XisoReader.GetVolumeInfo(isoPath);
        if (!volume.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {isoPath}");
        SectorLayout layout = XisoReader.GetSectorLayout(isoPath);
        Dictionary<string, FileSectorExtent> dirExtents = layout.Entries
            .Where(static e => e.IsDirectory)
            .ToDictionary(static e => e.Path, StringComparer.Ordinal);
        return new MutationTree(isoPath, volume, layout, dirExtents, LoadRootNode(layout));
    }

    private static PatchNode LoadParentForMutation(MutationTree tree, string[] parentSegments,
        string contextPath)
    {
        PatchNode current = tree.Root;
        LoadDirectoryChildren(tree.IsoPath, tree.DirExtents, current);
        foreach (string segment in parentSegments)
        {
            if (!current.Children.TryGetValue(segment, out PatchNode? next))
                throw XisoPathErrors.NotFound(contextPath, $"Path not found in XISO: {contextPath}");
            if (!next.IsDirectory)
            {
                throw XisoPathErrors.NotFound(contextPath,
                    $"Path not found in XISO: {contextPath} ('{next.CanonicalPath}' is not a directory).");
            }

            LoadDirectoryChildren(tree.IsoPath, tree.DirExtents, next);
            current = next;
        }

        return current;
    }

    private static void LoadSubtree(MutationTree tree, PatchNode node)
    {
        if (!node.IsDirectory || node.ChildrenLoaded)
            return;
        LoadDirectoryChildren(tree.IsoPath, tree.DirExtents, node);
        foreach (PatchNode child in node.Children.Values)
        {
            if (child.IsDirectory)
                LoadSubtree(tree, child);
        }
    }

    private static void CollectRemovedExtents(PatchNode node, MutationTree tree, List<SectorRange> released)
    {
        if (node.IsDirectory)
        {
            LoadSubtree(tree, node);
            foreach (PatchNode child in node.Children.Values)
                CollectRemovedExtents(child, tree, released);
        }

        if (node.IsExisting && node.OriginalSectorCount > 0)
            released.Add(new SectorRange(node.OriginalStartSector, node.OriginalSectorCount));
    }

    private static bool IsSelfOrDescendant(PatchNode candidate, PatchNode ancestor)
    {
        for (PatchNode? cursor = candidate; cursor is not null; cursor = cursor.Parent)
        {
            if (ReferenceEquals(cursor, ancestor))
                return true;
        }

        return false;
    }

    private static void UpdateCanonicalPaths(PatchNode node, string parentPath)
    {
        node.CanonicalPath = JoinPath(parentPath, node.Name);
        if (!node.ChildrenLoaded)
            return;
        foreach (PatchNode child in node.Children.Values)
        {
            child.Parent = node;
            UpdateCanonicalPaths(child, node.CanonicalPath);
        }
    }

    private static byte NormalizeEntryAttributes(byte requested, bool isDirectory)
    {
        byte masked = Constants.MaskAttributes(requested);
        if (isDirectory)
            return (byte)(masked | Constants.AttributeDir);
        masked = (byte)(masked & ~Constants.AttributeDir);
        return masked == 0 ? Constants.AttributeNor : masked;
    }

    private static bool HasDirtyTable(PatchNode node)
    {
        if (node.TableDirty)
            return true;
        if (!node.ChildrenLoaded)
            return false;
        foreach (PatchNode child in node.Children.Values)
        {
            if (child.IsDirectory && HasDirtyTable(child))
                return true;
        }

        return false;
    }

    private static void CommitTreeMutation(MutationTree tree, XisoPatchOptions options,
        IReadOnlyList<SectorRange> released)
    {
        options.CancellationToken.ThrowIfCancellationRequested();
        if (!HasDirtyTable(tree.Root))
            return;

        PatchSpace space = new(tree.Layout, options.AllowGrow, tree.IsoPath);
        foreach (SectorRange range in released)
        {
            if (range.SectorCount > 0)
                space.Release(range.StartSector, range.SectorCount);
        }

        List<TableWritePlan> tableWrites = [];
        List<SectorWipe> wipes = [];
        foreach (SectorRange range in released)
        {
            if (range.SectorCount > 0)
                wipes.Add(new SectorWipe(range.StartSector, range.SectorCount));
        }

        PlanDirectoryTables(tree.Root, space, tableWrites, wipes);
        long? finalLength = ComputeGrownLength(space, tree.Volume);
        if (options.DryRun)
            return;

        ExecuteTransactionalPatch(tree.IsoPath, options, finalLength, tx =>
        {
            long discLseek = tree.Layout.Volume.DiscLseek;
            if (tableWrites.Count > 0)
            {
                EnterPatchPhase("table", options);
                foreach (TableWritePlan table in tableWrites)
                    WriteTablePlan(tx, discLseek, table, options.CancellationToken);
            }

            if (tree.Root.TableDirty)
            {
                EnterPatchPhase("header", options);
                long headerBase = discLseek +
                                  ((long)tree.Layout.Volume.DescriptorSector * Constants.SectorSize);
                PatchVolumeHeaderRoot(tx, headerBase, tree.Root.StartSector, tree.Root.FileSize);
            }

            List<SectorRange> keptRanges = [];
            foreach (TableWritePlan table in tableWrites)
            {
                uint writtenSectors = (uint)(table.Bytes.Length / Constants.SectorSize);
                if (writtenSectors > 0)
                    keptRanges.Add(new SectorRange(table.TargetSector, writtenSectors));
            }

            if (wipes.Count > 0)
            {
                EnterPatchPhase("wipe", options);
                foreach (SectorWipe wipe in wipes)
                {
                    options.CancellationToken.ThrowIfCancellationRequested();
                    WipeExcluding(tx, discLseek, wipe, keptRanges);
                }
            }

            ApplyGrowDescriptors(tx, tree.Volume, finalLength, options);
        });
        options.Progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
    }

    private static void WriteTablePlan(PatchTransaction tx, long discLseek, TableWritePlan table,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long tableAbs = discLseek + ((long)table.TargetSector * Constants.SectorSize);
        tx.Write(tableAbs, table.Bytes);
        if (table.ReuseSpanSectors > 0)
        {
            tx.Wipe(tableAbs + table.Bytes.Length,
                ((long)table.ReuseSpanSectors * Constants.SectorSize) - table.Bytes.Length,
                Constants.PadByte);
        }
    }

    private sealed record FileWritePlan(PatchNode Node, PatchFileSource Source, uint TargetSector,
        uint SpanSectors);

    private sealed record TableWritePlan(byte[] Bytes, uint TargetSector, uint ReuseSpanSectors);

    private sealed record SectorWipe(uint StartSector, uint SectorCount);

    private static void CopyDirectoryIntoImage(PatchTarget target, string sourcePath,
        ISourceFilesystem? sourceFilesystem, string internalPath, XisoPatchOptions options)
    {
        CancellationToken cancellationToken = options.CancellationToken;
        cancellationToken.ThrowIfCancellationRequested();

        VolumeInfo volInfo;
        SectorLayout layout;
        PatchNode root;
        List<FileWritePlan> fileWrites = new();
        List<TableWritePlan> tableWrites = new();
        List<SectorWipe> wipes = new();
        long? finalLength;
        using (Stream planStream = target.OpenReadStream())
        {
            volInfo = XisoReader.GetVolumeInfo(planStream, target.Label);
            if (!volInfo.IsValid)
                throw new XisoFormatException($"Not a valid XISO: {target.Label}");

            string[] segments = SplitInternalPath(internalPath, allowRoot: true);
            layout = XisoReader.GetSectorLayout(planStream, target.Label);
            Dictionary<string, FileSectorExtent> dirExtents = layout.Entries
                .Where(static e => e.IsDirectory)
                .ToDictionary(static e => e.Path, StringComparer.Ordinal);

            root = LoadRootNode(layout);
            PatchNode destination;
            if (segments.Length == 0)
            {
                LoadDirectoryChildren(planStream, target.Label, dirExtents, root);
                destination = root;
            }
            else
            {
                PatchNode current = root;
                LoadDirectoryChildren(planStream, target.Label, dirExtents, current);
                foreach (string segment in segments[..^1])
                {
                    if (!current.Children.TryGetValue(segment, out PatchNode? next))
                        throw XisoPathErrors.NotFound(internalPath, $"Path not found in XISO: {internalPath}");
                    if (!next.IsDirectory)
                    {
                        throw XisoPathErrors.NotFound(internalPath,
                            $"Path not found in XISO: {internalPath} ('{next.CanonicalPath}' is not a directory).");
                    }
                    LoadDirectoryChildren(planStream, target.Label, dirExtents, next);
                    current = next;
                }

                string leaf = segments[^1];
                if (current.Children.TryGetValue(leaf, out PatchNode? existing))
                {
                    if (!existing.IsDirectory)
                        throw new InvalidDataException(
                            $"Cannot copy directory into '{internalPath}': it is a file in the image.");
                    LoadDirectoryChildren(planStream, target.Label, dirExtents, existing);
                    destination = existing;
                }
                else
                {
                    PatchNode created = new()
                    {
                        Name = leaf,
                        IsDirectory = true,
                        IsExisting = false,
                        CanonicalPath = JoinPath(current.CanonicalPath, leaf),
                        Parent = current,
                        TableDirty = true,
                        ChildrenLoaded = true,
                    };
                    _ = ProcessSourceDirectory(created, sourcePath, sourceFilesystem, planStream, target.Label,
                        dirExtents, options);
                    current.Children.Add(created.Name, created);
                    current.TableDirty = true;
                    MarkAncestorsDirty(current);
                    destination = created;
                }
            }

            // Existing targets may be unchanged (e.g. an empty source directory
            // merged into an existing directory); new targets were processed above.
            if (destination.IsExisting &&
                ProcessSourceDirectory(destination, sourcePath, sourceFilesystem, planStream, target.Label,
                    dirExtents, options))
            {
                destination.TableDirty = true;
                MarkAncestorsDirty(destination);
            }

            if (!root.TableDirty)
                return;

            cancellationToken.ThrowIfCancellationRequested();
            PatchSpace space = new(layout, options.AllowGrow, target.Label);
            PlanFileWrites(root, space, fileWrites, wipes);
            PlanDirectoryTables(root, space, tableWrites, wipes);

            foreach (FileWritePlan write in fileWrites)
            {
                cancellationToken.ThrowIfCancellationRequested();
                write.Source.ValidateLength(write.Node.FileSize);
            }

            finalLength = ComputeGrownLength(space, volInfo);
            if (options.DryRun)
                return;
        }

        ExecuteTransactionalPatch(target, options, finalLength, tx =>
        {
            long discLseek = layout.Volume.DiscLseek;
            if (fileWrites.Count > 0)
            {
                EnterPatchPhase("data", options);
                foreach (FileWritePlan write in fileWrites)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WriteSourceFile(tx, discLseek, write, cancellationToken, options.Progress);
                    options.Progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
                        Path: write.Node.CanonicalPath.Replace('\\', '/'),
                        Sector: write.TargetSector,
                        Size: write.Node.FileSize));
                }
            }

            if (tableWrites.Count > 0)
            {
                EnterPatchPhase("table", options);
                foreach (TableWritePlan table in tableWrites)
                    WriteTablePlan(tx, discLseek, table, cancellationToken);
            }

            if (root.TableDirty)
            {
                EnterPatchPhase("header", options);
                long headerBase = discLseek +
                                  ((long)layout.Volume.DescriptorSector * Constants.SectorSize);
                PatchVolumeHeaderRoot(tx, headerBase, root.StartSector, root.FileSize);
            }

            List<SectorRange> keptRanges = [];
            foreach (FileWritePlan write in fileWrites)
            {
                if (write.SpanSectors > 0)
                    keptRanges.Add(new SectorRange(write.TargetSector, write.SpanSectors));
            }

            foreach (TableWritePlan table in tableWrites)
            {
                uint writtenSectors = (uint)(table.Bytes.Length / Constants.SectorSize);
                if (writtenSectors > 0)
                    keptRanges.Add(new SectorRange(table.TargetSector, writtenSectors));
            }

            if (wipes.Count > 0)
            {
                EnterPatchPhase("wipe", options);
                foreach (SectorWipe wipe in wipes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WipeExcluding(tx, discLseek, wipe, keptRanges);
                }
            }

            ApplyGrowDescriptors(tx, volInfo, finalLength, options);
        });
        options.Progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
    }

    private static void WriteSourceFile(PatchTransaction tx, long discLseek, FileWritePlan write,
        CancellationToken cancellationToken, IProgress<ProgressInfo>? progress)
    {
        uint spanSectors = write.SpanSectors;
        long expected = write.Node.FileSize;
        long spanBytes = (long)spanSectors * Constants.SectorSize;
        if (expected == 0 && spanBytes == 0)
            return;

        string progressPath = write.Node.CanonicalPath.Replace('\\', '/');
        if (expected == 0)
        {
            tx.Wipe(discLseek + ((long)write.TargetSector * Constants.SectorSize), spanBytes, Constants.PadByte);
            return;
        }

        WritePatchSourceToTransaction(tx, discLseek, write.TargetSector, spanSectors, write.Source, expected,
            write.Node.Name, progress, progressPath, cancellationToken);
    }

    private static void WritePatchSourceToTransaction(
        PatchTransaction tx,
        long discLseek,
        uint targetSector,
        uint spanSectors,
        PatchFileSource source,
        long expected,
        string fileName,
        IProgress<ProgressInfo>? progress,
        string progressPath,
        CancellationToken cancellationToken)
    {
        long spanBytes = (long)spanSectors * Constants.SectorSize;
        if (expected > spanBytes)
            throw new IOException(
                $"Source file '{source.DisplayName}' does not fit the planned sector span ({expected} > {spanBytes} bytes).");

        bool isXbe = Logger.MediaEnable && fileName.Length >= 4 &&
                     string.Equals(fileName[^4..], ".xbe", StringComparison.OrdinalIgnoreCase);
        long targetOffset = discLseek + ((long)targetSector * Constants.SectorSize);
        long written = 0;
        using Stream input = source.OpenRead();
        if (input.CanSeek && input.Length != expected)
        {
            throw new IOException(
                $"Source file '{source.DisplayName}' changed size while copying into the image " +
                $"(expected {expected} bytes, now {input.Length}).");
        }

        ProcessPatchSource(input, source.DisplayName, expected, isXbe,
            (buffer, offset, count) =>
            {
                tx.Write(targetOffset + written, buffer.AsSpan(offset, count));
                written += count;
                progress?.Report(new ProgressInfo(
                    ProgressInfoType.FileProgress,
                    Count: expected,
                    Path: progressPath,
                    Sector: targetSector,
                    Size: written));
            },
            cancellationToken);

        if (written != expected)
        {
            throw new IOException(
                $"Source file '{source.DisplayName}' changed size while copying into the image " +
                $"(expected {expected} bytes, wrote {written}).");
        }

        if (spanBytes > expected)
            tx.Wipe(targetOffset + expected, spanBytes - expected, Constants.PadByte);
    }

    private static long CopyPatchedStream(Stream input, string displayName, long expected,
        Stream output, CancellationToken cancellationToken)
    {
        long written = 0;
        ProcessPatchSource(input, displayName, expected, patchMediaEnable: true,
            (buffer, offset, count) =>
            {
                output.Write(buffer, offset, count);
                written += count;
            },
            cancellationToken);
        return written;
    }

    private static void ProcessPatchSource(
        Stream input,
        string displayName,
        long expected,
        bool patchMediaEnable,
        Action<byte[], int, int> sink,
        CancellationToken cancellationToken)
    {
        if (!patchMediaEnable)
        {
            byte[] buffer = new byte[65536];
            long copied = 0;
            while (copied < expected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(buffer.Length, expected - copied);
                int read = input.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    throw new IOException(
                        $"Source file '{displayName}' changed size while copying into the image.");
                }

                sink(buffer, 0, read);
                copied += read;
            }

            if (input.ReadByte() != -1)
            {
                throw new IOException(
                    $"Source file '{displayName}' changed size while copying into the image.");
            }

            return;
        }

        // Bounded media-enable patch scan: keep the last 7 bytes between chunks
        // so the 8-byte pattern can straddle read boundaries without buffering
        // the whole file.
        byte[] work = new byte[65536 + Constants.MediaEnableLength - 1];
        int carry = 0;
        long consumed = 0;
        while (consumed < expected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(65536, expected - consumed);
            int read = input.Read(work, carry, toRead);
            if (read <= 0)
            {
                throw new IOException(
                    $"Source file '{displayName}' changed size while copying into the image.");
            }

            consumed += read;
            int total = carry + read;
            if (total >= Constants.MediaEnableLength)
            {
                ApplyMediaEnablePatternToBuffer(work, total);
                int emit = total - (Constants.MediaEnableLength - 1);
                sink(work, 0, emit);
                Buffer.BlockCopy(work, emit, work, 0, Constants.MediaEnableLength - 1);
                carry = Constants.MediaEnableLength - 1;
            }
            else
            {
                carry = total;
            }
        }

        if (carry > 0)
            sink(work, 0, carry);
        if (input.ReadByte() != -1)
        {
            throw new IOException(
                $"Source file '{displayName}' changed size while copying into the image.");
        }
    }

    private static void WipeExcluding(PatchTransaction tx, long discLseek, SectorWipe wipe,
        IReadOnlyList<SectorRange> keptRanges)
    {
        if (wipe.SectorCount == 0)
            return;

        ulong wipeStart = wipe.StartSector;
        ulong wipeEnd = wipeStart + wipe.SectorCount;
        List<(ulong Start, ulong End)> kept = [];
        foreach (SectorRange range in keptRanges)
        {
            ulong start = range.StartSector;
            ulong end = start + range.SectorCount;
            if (end <= wipeStart || start >= wipeEnd)
                continue;
            kept.Add((Math.Max(start, wipeStart), Math.Min(end, wipeEnd)));
        }

        if (kept.Count == 0)
        {
            WipeSectors(tx, discLseek, wipe.StartSector, wipe.SectorCount);
            return;
        }

        kept.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        ulong cursor = wipeStart;
        foreach ((ulong start, ulong end) in kept)
        {
            if (start > cursor)
                WipeSectors(tx, discLseek, (uint)cursor, (uint)(start - cursor));
            cursor = Math.Max(cursor, end);
        }

        if (cursor < wipeEnd)
            WipeSectors(tx, discLseek, (uint)cursor, (uint)(wipeEnd - cursor));
    }

    private static PatchNode LoadRootNode(SectorLayout layout)
    {
        FileSectorExtent? rootExtent = layout.Entries.FirstOrDefault(static e =>
            e.IsDirectory && e.Path.Equals("/", StringComparison.Ordinal));
        if (rootExtent is null)
            throw new XisoFormatException("Image layout has no root directory extent.");

        return new PatchNode
        {
            Name = string.Empty,
            IsDirectory = true,
            IsExisting = true,
            CanonicalPath = "/",
            StartSector = rootExtent.StartSector,
            FileSize = rootExtent.FileSize,
            OriginalStartSector = rootExtent.StartSector,
            OriginalSectorCount = rootExtent.SectorCount,
        };
    }

    private static void LoadDirectoryChildren(string isoPath,
        IReadOnlyDictionary<string, FileSectorExtent> dirExtents, PatchNode node)
    {
        using Stream imageStream = XisoReader.OpenImageStream(isoPath);
        LoadDirectoryChildren(imageStream, isoPath, dirExtents, node);
    }

    private static void LoadDirectoryChildren(Stream imageStream, string imageLabel,
        IReadOnlyDictionary<string, FileSectorExtent> dirExtents, PatchNode node)
    {
        if (node.ChildrenLoaded)
            return;

        foreach (EntryInfo entry in XisoReader.ListDirectory(imageStream, imageLabel, node.CanonicalPath))
        {
            string childPath = JoinPath(node.CanonicalPath, entry.Name);
            PatchNode child;
            if (entry.IsDirectory)
            {
                if (!dirExtents.TryGetValue(childPath, out FileSectorExtent? extent))
                {
                    extent = dirExtents.Values.FirstOrDefault(e =>
                        string.Equals(e.Path, childPath, StringComparison.OrdinalIgnoreCase));
                    if (extent is null)
                    {
                        throw new XisoFormatException(
                            $"Directory extent for '{childPath}' is missing from the image layout.");
                    }
                }

                child = new PatchNode
                {
                    Name = entry.Name,
                    IsDirectory = true,
                    IsExisting = true,
                    CanonicalPath = childPath,
                    Parent = node,
                    Attributes = entry.Attributes,
                    StartSector = extent.StartSector,
                    FileSize = extent.FileSize,
                    OriginalStartSector = extent.StartSector,
                    OriginalSectorCount = extent.SectorCount,
                };
            }
            else
            {
                uint sectors = entry.FileSize == 0
                    ? 0u
                    : (uint)(((ulong)entry.FileSize + Constants.SectorSize - 1) / Constants.SectorSize);
                child = new PatchNode
                {
                    Name = entry.Name,
                    IsDirectory = false,
                    IsExisting = true,
                    CanonicalPath = childPath,
                    Parent = node,
                    Attributes = entry.Attributes,
                    StartSector = entry.StartSector,
                    FileSize = entry.FileSize,
                    OriginalStartSector = entry.StartSector,
                    OriginalSectorCount = sectors,
                };
            }

            if (!node.Children.TryAdd(entry.Name, child))
            {
                throw new XisoFormatException(
                    $"Duplicate case-insensitive directory entry '{entry.Name}' under '{node.CanonicalPath}'.");
            }
        }

        node.ChildrenLoaded = true;
    }

    private static bool ProcessSourceDirectory(PatchNode node, string sourcePath,
        ISourceFilesystem? sourceFilesystem, Stream imageStream, string imageLabel,
        IReadOnlyDictionary<string, FileSectorExtent> dirExtents, XisoPatchOptions options)
    {
        return sourceFilesystem is null
            ? ProcessHostDirectory(node, sourcePath, imageStream, imageLabel, dirExtents, options)
            : ProcessSourceFilesystemDirectory(node, sourcePath, sourceFilesystem, imageStream, imageLabel,
                dirExtents, options);
    }

    private static bool ProcessHostDirectory(PatchNode node, string hostDirectory, Stream imageStream,
        string imageLabel, IReadOnlyDictionary<string, FileSectorExtent> dirExtents, XisoPatchOptions options)
    {
        options.CancellationToken.ThrowIfCancellationRequested();
        string[] hostEntries = Directory.GetFileSystemEntries(hostDirectory);
        Array.Sort(hostEntries, StringComparer.Ordinal);
        HashSet<string> usedNames = new(StringComparer.OrdinalIgnoreCase);
        bool changed = false;

        foreach (string entryPath in hostEntries)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            string rawName = Path.GetFileName(entryPath);
            if (string.IsNullOrEmpty(rawName))
                continue;

            string name = ResolveHostDirectoryEntryName(node, rawName, entryPath, options.NamePolicy,
                options.NameCharset, usedNames);
            string displayName = XisoNameRules.DecodeInternalName(name, options.NameCharset);
            if (displayName.Length > XisoNameRules.MaxComponentLength &&
                XisoNameRules.GetComponentError(displayName, options.NameCharset) is { } lengthError)
            {
                Logger.LogErr($"warning: {lengthError} Source path: '{entryPath}'.\n");
                Logger.Warned = true;
            }

            FileAttributes attributes = File.GetAttributes(entryPath);
            bool isDirectory = (attributes & FileAttributes.Directory) != FileAttributes.None;
            bool isLink = (attributes & FileAttributes.ReparsePoint) != FileAttributes.None;

            if (isLink && options.SymlinkMode == SymlinkMode.Reject)
            {
                throw new InvalidDataException(
                    $"Cannot copy link '{entryPath}': symlink mode is reject.");
            }

            if (isDirectory && isLink)
            {
                if (options.SymlinkMode == SymlinkMode.Skip)
                {
                    Logger.LogErr(
                        $"warning: skipping directory link '{entryPath}' (symlink mode is skip).\n");
                    continue;
                }

                Logger.LogErr(
                    $"warning: skipping directory link '{entryPath}' (links are not copied into images).\n");
                continue;
            }

            if (!isDirectory && isLink && options.SymlinkMode == SymlinkMode.Skip)
            {
                Logger.LogErr(
                    $"warning: skipping file link '{entryPath}' (symlink mode is skip).\n");
                continue;
            }

            if (isDirectory)
            {
                if (node.Children.TryGetValue(name, out PatchNode? existing))
                {
                    if (!existing.IsDirectory)
                    {
                        throw new InvalidDataException(
                            $"Cannot copy directory '{entryPath}' over file '{existing.CanonicalPath}' in the image.");
                    }

                    LoadDirectoryChildren(imageStream, imageLabel, dirExtents, existing);
                    if (ProcessHostDirectory(existing, entryPath, imageStream, imageLabel, dirExtents, options))
                    {
                        existing.TableDirty = true;
                        changed = true;
                    }
                }
                else
                {
                    PatchNode created = new()
                    {
                        Name = name,
                        IsDirectory = true,
                        IsExisting = false,
                        CanonicalPath = JoinPath(node.CanonicalPath, name),
                        Parent = node,
                        TableDirty = true,
                        ChildrenLoaded = true,
                    };
                    _ = ProcessHostDirectory(created, entryPath, imageStream, imageLabel, dirExtents, options);
                    node.Children.Add(created.Name, created);
                    changed = true;
                }
            }
            else
            {
                long length;
                using (FileStream probe = new(entryPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    length = probe.Length;
                }

                if (length > uint.MaxValue)
                    throw new XisoFileTooLargeException(name, length);

                PatchFileSource sourceFile = PatchFileSource.FromHostFile(entryPath);
                if (node.Children.TryGetValue(name, out PatchNode? existing))
                {
                    if (existing.IsDirectory)
                    {
                        throw new InvalidDataException(
                            $"Cannot copy file '{entryPath}' over directory '{existing.CanonicalPath}' in the image.");
                    }

                    existing.SourceFile = sourceFile;
                    existing.FileSize = (uint)length;
                    changed = true;
                }
                else
                {
                    PatchNode created = new()
                    {
                        Name = name,
                        IsDirectory = false,
                        IsExisting = false,
                        CanonicalPath = JoinPath(node.CanonicalPath, name),
                        Parent = node,
                        FileSize = (uint)length,
                        SourceFile = sourceFile,
                    };
                    node.Children.Add(created.Name, created);
                    changed = true;
                }
            }
        }

        if (changed)
            node.TableDirty = true;

        return changed;
    }

    private static bool ProcessSourceFilesystemDirectory(PatchNode node, string sourceDirectory,
        ISourceFilesystem sourceFilesystem, Stream imageStream, string imageLabel,
        IReadOnlyDictionary<string, FileSectorExtent> dirExtents, XisoPatchOptions options)
    {
        options.CancellationToken.ThrowIfCancellationRequested();
        SourceEntry[] ordered = [.. sourceFilesystem.EnumerateEntries(sourceDirectory)];
        Array.Sort(ordered, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        HashSet<string> usedNames = new(StringComparer.OrdinalIgnoreCase);
        bool changed = false;

        foreach (SourceEntry entry in ordered)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            string rawName = entry.Name;
            if (string.IsNullOrEmpty(rawName) || rawName is "." or ".." ||
                rawName.Contains('/') || rawName.Contains('\\'))
            {
                throw new InvalidDataException(
                    $"Source filesystem returned an invalid entry name '{rawName}' under '{sourceDirectory}'.");
            }

            string entryPath = sourceDirectory.Length == 0 ? rawName : sourceDirectory + "/" + rawName;
            string name = ResolveHostDirectoryEntryName(node, rawName, entryPath, options.NamePolicy,
                options.NameCharset, usedNames);
            string displayName = XisoNameRules.DecodeInternalName(name, options.NameCharset);
            if (displayName.Length > XisoNameRules.MaxComponentLength &&
                XisoNameRules.GetComponentError(displayName, options.NameCharset) is { } lengthError)
            {
                Logger.LogErr($"warning: {lengthError} Source path: '{entryPath}'.\n");
                Logger.Warned = true;
            }

            if (entry.IsDirectory)
            {
                if (node.Children.TryGetValue(name, out PatchNode? existing))
                {
                    if (!existing.IsDirectory)
                    {
                        throw new InvalidDataException(
                            $"Cannot copy directory '{entryPath}' over file '{existing.CanonicalPath}' in the image.");
                    }

                    LoadDirectoryChildren(imageStream, imageLabel, dirExtents, existing);
                    if (ProcessSourceFilesystemDirectory(existing, entryPath, sourceFilesystem, imageStream,
                            imageLabel, dirExtents, options))
                    {
                        existing.TableDirty = true;
                        changed = true;
                    }
                }
                else
                {
                    PatchNode created = new()
                    {
                        Name = name,
                        IsDirectory = true,
                        IsExisting = false,
                        CanonicalPath = JoinPath(node.CanonicalPath, name),
                        Parent = node,
                        TableDirty = true,
                        ChildrenLoaded = true,
                    };
                    _ = ProcessSourceFilesystemDirectory(created, entryPath, sourceFilesystem, imageStream,
                        imageLabel, dirExtents, options);
                    node.Children.Add(created.Name, created);
                    changed = true;
                }
            }
            else
            {
                if (entry.Length < 0)
                {
                    throw new InvalidDataException(
                        $"Source filesystem reported a negative length for '{entryPath}'.");
                }

                if (entry.Length > uint.MaxValue)
                    throw new XisoFileTooLargeException(name, entry.Length);

                PatchFileSource sourceFile = PatchFileSource.FromSourceFile(sourceFilesystem, entryPath);
                if (node.Children.TryGetValue(name, out PatchNode? existing))
                {
                    if (existing.IsDirectory)
                    {
                        throw new InvalidDataException(
                            $"Cannot copy file '{entryPath}' over directory '{existing.CanonicalPath}' in the image.");
                    }

                    existing.SourceFile = sourceFile;
                    existing.FileSize = (uint)entry.Length;
                    changed = true;
                }
                else
                {
                    PatchNode created = new()
                    {
                        Name = name,
                        IsDirectory = false,
                        IsExisting = false,
                        CanonicalPath = JoinPath(node.CanonicalPath, name),
                        Parent = node,
                        FileSize = (uint)entry.Length,
                        SourceFile = sourceFile,
                    };
                    node.Children.Add(created.Name, created);
                    changed = true;
                }
            }
        }

        if (changed)
            node.TableDirty = true;

        return changed;
    }

    private static void PlanFileWrites(PatchNode node, PatchSpace space,
        List<FileWritePlan> writes, List<SectorWipe> wipes)
    {
        if (node.IsDirectory)
        {
            if (!node.ChildrenLoaded)
                return;

            foreach (PatchNode child in node.Children.Values.OrderBy(static c => c.Name, StringComparer.Ordinal))
                PlanFileWrites(child, space, writes, wipes);
            return;
        }

        PatchFileSource? sourceFile = node.SourceFile;
        if (sourceFile is null)
            return;

        uint need = SectorAllocator.RequiredSectors(node.FileSize);
        if (!node.IsExisting)
        {
            uint target = space.AllocateOrThrow(need, node.FileSize);
            node.StartSector = target;
            writes.Add(new FileWritePlan(node, sourceFile, target, need));
            return;
        }

        uint oldSectors = node.OriginalSectorCount;
        if (need > oldSectors)
        {
            // Allocate before releasing the old extent so the replacement never
            // lands on top of its own source; later entries in the same batch
            // may reuse the freed extent.
            uint target = space.AllocateOrThrow(need, node.FileSize);
            node.StartSector = target;
            writes.Add(new FileWritePlan(node, sourceFile, target, need));
            if (oldSectors > 0)
            {
                space.Release(node.OriginalStartSector, oldSectors);
                wipes.Add(new SectorWipe(node.OriginalStartSector, oldSectors));
            }
        }
        else
        {
            node.StartSector = node.OriginalStartSector;
            writes.Add(new FileWritePlan(node, sourceFile, node.OriginalStartSector, oldSectors));
        }
    }

    private static void PlanDirectoryTables(PatchNode node, PatchSpace space,
        List<TableWritePlan> writes, List<SectorWipe> wipes)
    {
        if (!node.IsDirectory)
            return;

        if (node.ChildrenLoaded)
        {
            foreach (PatchNode child in node.Children.Values.OrderBy(static c => c.Name, StringComparer.Ordinal))
            {
                if (child.IsDirectory &&
                    (child.TableDirty || !child.IsExisting || HasDirtyTable(child)))
                {
                    PlanDirectoryTables(child, space, writes, wipes);
                }
            }
        }

        if (!node.TableDirty)
            return;

        List<DirectoryEntryTableWriter.DirectoryTableEntry> entries = new();
        if (node.ChildrenLoaded)
        {
            foreach (PatchNode child in node.Children.Values)
            {
                entries.Add(new DirectoryEntryTableWriter.DirectoryTableEntry(
                    child.Name, child.IsDirectory, child.StartSector, child.FileSize, child.Attributes));
            }
        }

        AvlNode? table;
        try
        {
            table = DirectoryEntryTableWriter.BuildTable(entries);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException(
                $"Cannot copy into '{node.CanonicalPath}': {ex.Message}", ex);
        }

        uint tableSize = DirectoryEntryTableWriter.ComputeTableSize(table);
        byte[] tableBytes = DirectoryEntryTableWriter.SerializeTable(table);
        uint sectors = (uint)(tableBytes.Length / Constants.SectorSize);
        uint target;
        uint reuseSpan = 0;
        if (node.IsExisting && sectors <= node.OriginalSectorCount)
        {
            target = node.OriginalStartSector;
            reuseSpan = node.OriginalSectorCount;
        }
        else
        {
            target = space.AllocateOrThrow(sectors, (ulong)tableBytes.Length);
            if (node.IsExisting && node.OriginalSectorCount > 0)
            {
                space.Release(node.OriginalStartSector, node.OriginalSectorCount);
                wipes.Add(new SectorWipe(node.OriginalStartSector, node.OriginalSectorCount));
            }
        }

        node.StartSector = target;
        node.FileSize = tableSize;
        writes.Add(new TableWritePlan(tableBytes, target, reuseSpan));
    }

    private static void MarkAncestorsDirty(PatchNode node)
    {
        for (PatchNode? cursor = node; cursor is not null; cursor = cursor.Parent)
            cursor.TableDirty = true;
    }

    private static string ResolvePatchedInternalPath(string internalPath, CreateNamePolicy policy,
        XisoNameCharset charset)
    {
        bool leadingSlash = internalPath.Length > 0 && internalPath[0] == '/';
        string[] segments = internalPath.Split('/');
        bool changed = false;
        for (int index = 0; index < segments.Length; index++)
        {
            string segment = segments[index];
            if (segment.Length == 0 || segment is "." or "..")
                continue;

            if (policy == CreateNamePolicy.Warn)
            {
                if (XisoNameRules.TryEncodeHostComponent(segment, charset, out string encoded))
                {
                    if (!string.Equals(encoded, segment, StringComparison.Ordinal))
                    {
                        segments[index] = encoded;
                        changed = true;
                    }
                }
                else if (charset != XisoNameCharset.Latin1)
                {
                    string? error = XisoNameRules.GetComponentError(segment, charset);
                    throw new InvalidDataException(
                        $"{error} Target path: '{internalPath}'.");
                }

                continue;
            }

            string sanitized = XisoNameRules.SanitizeCreateComponent(segment, charset);
            string sanitizedDisplay = XisoNameRules.DecodeInternalName(sanitized, charset);
            string compare = XisoNameRules.TryEncodeHostComponent(segment, charset, out string rawInternal)
                ? rawInternal
                : segment;
            if (!string.Equals(sanitized, compare, StringComparison.Ordinal))
            {
                Logger.LogErr(
                    $"warning: sanitized host name '{segment}' to '{sanitizedDisplay}' ({internalPath}).\n");
                Logger.Warned = true;
                segments[index] = sanitized;
                changed = true;
            }
        }

        if (!changed)
            return internalPath;

        string resolved = string.Join('/', segments);
        if (leadingSlash && !resolved.StartsWith('/'))
            resolved = "/" + resolved;
        return resolved;
    }

    private static string ResolveHostDirectoryEntryName(PatchNode node, string rawName, string contextPath,
        CreateNamePolicy policy, XisoNameCharset charset, HashSet<string> usedNames)
    {
        bool representable = XisoNameRules.TryEncodeHostComponent(rawName, charset, out string rawInternal);
        if (policy == CreateNamePolicy.Warn)
        {
            string effectiveName = representable ? rawInternal : rawName;
            if (!usedNames.Add(effectiveName))
            {
                throw new InvalidDataException(
                    $"Cannot copy directory: host/name collision - entries collide case-insensitively on '{rawName}' ({contextPath}).");
            }

            ValidateDirectoryEntryName(effectiveName, contextPath);
            return effectiveName;
        }

        string sanitized = XisoNameRules.SanitizeCreateComponent(rawName, charset);
        string sanitizedDisplay = XisoNameRules.DecodeInternalName(sanitized, charset);
        string compare = representable ? rawInternal : rawName;
        if (policy == CreateNamePolicy.Sanitize)
        {
            if (!usedNames.Add(sanitized))
            {
                throw new InvalidDataException(
                    $"Cannot copy '{contextPath}': sanitized name '{sanitizedDisplay}' collides with another host entry " +
                    "in the same directory (rename the source or use --name-policy auto-rename).");
            }

            if (node.Children.ContainsKey(sanitized) &&
                !string.Equals(sanitized, compare, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Cannot copy '{contextPath}': sanitized name '{sanitizedDisplay}' collides with an existing image entry " +
                    "in the same directory (rename the source or use --name-policy auto-rename).");
            }
        }
        else
        {
            bool replacesSameExisting = string.Equals(sanitized, compare, StringComparison.OrdinalIgnoreCase) &&
                                        node.Children.ContainsKey(sanitized);
            if (usedNames.Contains(sanitized) ||
                (!replacesSameExisting && node.Children.ContainsKey(sanitized)))
            {
                HashSet<string> taken = new(node.Children.Keys, StringComparer.OrdinalIgnoreCase);
                taken.UnionWith(usedNames);
                sanitized = XisoNameRules.MakeUniqueCreateComponent(sanitized, taken);
                sanitizedDisplay = XisoNameRules.DecodeInternalName(sanitized, charset);
            }

            usedNames.Add(sanitized);
        }

        if (!string.Equals(sanitized, compare, StringComparison.Ordinal))
        {
            Logger.LogErr($"warning: sanitized host name '{rawName}' to '{sanitizedDisplay}' ({contextPath}).\n");
            Logger.Warned = true;
        }

        ValidateDirectoryEntryName(sanitized, contextPath);
        return sanitized;
    }

    private static void ValidateDirectoryEntryName(string name, string contextPath)
    {
        if (name.Length is 0 or > Constants.FilenameMaxChars)
        {
            throw new InvalidDataException(
                $"Cannot copy '{contextPath}': directory entry name '{name}' must be " +
                $"1-{Constants.FilenameMaxChars} characters.");
        }

        if (name.Contains('/') || name.Contains('\\'))
        {
            throw new InvalidDataException(
                $"Cannot copy '{contextPath}': directory entry name '{name}' contains a path separator.");
        }

        foreach (char c in name)
        {
            if (c > 0xFF)
            {
                throw new InvalidDataException(
                    $"Cannot copy '{contextPath}': directory entry name '{name}' contains " +
                    $"U+{(int)c:X4}, which is outside the Latin-1/Windows-1252 range XDVDFS stores.");
            }
        }
    }

    private static string JoinPath(string dir, string name) =>
        dir.Equals("/", StringComparison.Ordinal) ? "/" + name : dir + "/" + name;
}
