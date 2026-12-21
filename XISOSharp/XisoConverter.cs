using System.Buffers;
using XISOSharp.Interfaces;
using XISOSharp.Logging;
using XISOSharp.Models;
using StfsEntry = StfsSharp.Models.StfsEntry;
using StfsPackage = StfsSharp.StfsPackage;

namespace XISOSharp;

/// <summary>
/// Direct source-to-container conversion pipelines. Sector sources (plain
/// ISO/Redump, split ISO, CISO, CCI, GOD/SVOD and ZAR's virtual view) are
/// streamed through <see cref="XisoImageSource.OpenRead(string, FileShare)"/>; STFS packages are
/// exposed as a lazy <see cref="ISourceFilesystem"/>. Plain ISO output is
/// byte-copied when no rewrite option is active, while rewrites, directory
/// packs, CISO/CCI compression and ZAR packing stream directly. A temporary
/// file is used only where a container writer needs a seekable logical ISO.
/// </summary>
public static class XisoConverter
{
    /// <summary>
    /// Infers the output container format from a path extension. Recognized
    /// extensions are <c>.iso</c>/<c>.xiso</c>/<c>.img</c>, <c>.cso</c>,
    /// <c>.cci</c> and <c>.zar</c>.
    /// </summary>
    /// <param name="outputPath">Output path whose extension selects the format.</param>
    /// <returns>The inferred output format.</returns>
    /// <exception cref="ArgumentException">The extension is missing or unsupported.</exception>
    public static XisoConversionFormat GetOutputFormat(string outputPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        string extension = Path.GetExtension(outputPath);
        return extension.ToLowerInvariant() switch
        {
            ".iso" or ".xiso" or ".img" => XisoConversionFormat.Iso,
            ".cso" => XisoConversionFormat.Ciso,
            ".cci" => XisoConversionFormat.Cci,
            ".zar" => XisoConversionFormat.Zar,
            _ => throw new ArgumentException(
                $"Unsupported conversion output extension '{extension}'; use .iso, .cso, .cci, or .zar.",
                nameof(outputPath)),
        };
    }

    /// <summary>
    /// Converts <paramref name="sourcePath"/> to <paramref name="outputPath"/>,
    /// inferring the output format from the destination extension.
    /// </summary>
    /// <param name="sourcePath">Plain ISO/Redump, split ISO/CISO/CCI, CISO, CCI, GOD, STFS or ZAR source.</param>
    /// <param name="outputPath">Destination <c>.iso</c>, <c>.cso</c>, <c>.cci</c> or <c>.zar</c> path.</param>
    /// <param name="options">Optional transform/compression options.</param>
    public static void Convert(string sourcePath, string outputPath, XisoConversionOptions? options = null) =>
        Convert(sourcePath, outputPath, GetOutputFormat(outputPath), options);

    /// <summary>
    /// Converts <paramref name="sourcePath"/> to an explicit output container.
    /// </summary>
    /// <param name="sourcePath">Plain ISO/Redump, split ISO/CISO/CCI, CISO, CCI, GOD, STFS or ZAR source.</param>
    /// <param name="outputPath">Destination path.</param>
    /// <param name="outputFormat">Output container format.</param>
    /// <param name="options">Optional transform/compression options.</param>
    /// <exception cref="ArgumentException">A path is empty or options are invalid.</exception>
    /// <exception cref="FileNotFoundException">The source does not exist.</exception>
    /// <exception cref="IOException">The output collides with an input part or conversion failed.</exception>
    /// <exception cref="InvalidDataException">The source or a rewrite result is invalid.</exception>
    /// <exception cref="NotSupportedException">An option cannot be represented in the requested output.</exception>
    public static void Convert(string sourcePath, string outputPath, XisoConversionFormat outputFormat,
        XisoConversionOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        options ??= new XisoConversionOptions();
        ValidateOptions(options);

        string fullSource = Path.GetFullPath(sourcePath);
        string fullOutput = Path.GetFullPath(outputPath);
        if (XisoPaths.AreSamePath(fullSource, fullOutput))
            throw new IOException("Output path must not overwrite the source image.");

        if (!File.Exists(fullSource) && !Directory.Exists(fullSource))
            throw new FileNotFoundException($"Source image not found: {sourcePath}", sourcePath);

        bool sourceStfs = File.Exists(fullSource) && StfsPackage.IsStfsPackage(fullSource);
        if (sourceStfs)
        {
            ValidateStfsOptions(options);
        }
        else
        {
            if (!XisoImageSource.TryDetect(fullSource, out XisoImageSourceInfo? info) || info is null)
                throw new InvalidDataException($"Unsupported or invalid Xbox image: {sourcePath}");

            foreach (string part in info.Parts)
            {
                if (XisoPaths.AreSamePath(part, fullOutput))
                    throw new IOException(
                        $"Output path '{outputPath}' is part of the source image container; choose another name.");
            }
        }

        ValidateOutputOptions(options, outputFormat);

        using IDisposable logScope = XisoLogScope.Begin(MergeLogOptions(options));

        string? outputDirectory = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrEmpty(outputDirectory))
            Directory.CreateDirectory(outputDirectory);
        string tempOutput = fullOutput + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            if (sourceStfs)
                ConvertStfs(fullSource, tempOutput, outputFormat, options);
            else
                ConvertSectorPath(fullSource, tempOutput, outputFormat, options);
            File.Move(tempOutput, fullOutput, overwrite: true);
        }
        catch
        {
            TryDelete(tempOutput);
            throw;
        }
    }

    /// <summary>Converts any supported source to a plain ISO.</summary>
    public static void ConvertToIso(string sourcePath, string outputPath, XisoConversionOptions? options = null) =>
        Convert(sourcePath, outputPath, XisoConversionFormat.Iso, options);

    /// <summary>Converts any supported source to a CISO (.cso).</summary>
    public static void ConvertToCso(string sourcePath, string outputCsoPath, XisoConversionOptions? options = null) =>
        Convert(sourcePath, outputCsoPath, XisoConversionFormat.Ciso, options);

    /// <summary>Converts any supported source to a CCI (.cci).</summary>
    public static void ConvertToCci(string sourcePath, string outputCciPath, XisoConversionOptions? options = null) =>
        Convert(sourcePath, outputCciPath, XisoConversionFormat.Cci, options);

    /// <summary>Converts any supported source to a ZArchive (.zar).</summary>
    public static void ConvertToZar(string sourcePath, string outputZarPath, XisoConversionOptions? options = null) =>
        Convert(sourcePath, outputZarPath, XisoConversionFormat.Zar, options);

    /// <summary>
    /// Converts an already-open, readable and seekable sector image stream to a
    /// chosen container. The source and output streams remain open and are
    /// left positioned after the written data.
    /// </summary>
    /// <param name="sourceImageStream">Seekable logical sector image stream (ISO, CISO, CCI, GOD, split or ZAR view).</param>
    /// <param name="sourceName">Display/source name used for validation errors and volume naming.</param>
    /// <param name="outputStream">Seekable writable destination stream.</param>
    /// <param name="outputFormat">Output container format.</param>
    /// <param name="options">Optional transform/compression options.</param>
    public static void Convert(Stream sourceImageStream, string sourceName, Stream outputStream,
        XisoConversionFormat outputFormat, XisoConversionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(sourceImageStream);
        ArgumentNullException.ThrowIfNull(outputStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        if (ReferenceEquals(sourceImageStream, outputStream))
            throw new ArgumentException("Source and output streams must be different.", nameof(outputStream));
        if (!sourceImageStream.CanRead || !sourceImageStream.CanSeek)
            throw new ArgumentException("Source stream must be readable and seekable.", nameof(sourceImageStream));
        if (!outputStream.CanWrite || !outputStream.CanSeek)
            throw new ArgumentException("Output stream must be writable and seekable.", nameof(outputStream));

        options ??= new XisoConversionOptions();
        ValidateOptions(options);
        ValidateOutputOptions(options, outputFormat);
        using IDisposable logScope = XisoLogScope.Begin(MergeLogOptions(options));
        ConvertSectorStream(sourceImageStream, sourceName, outputStream, outputFormat, options);
    }

    /// <summary>Converts an open sector image stream to a plain ISO stream.</summary>
    public static void ConvertToIso(Stream sourceImageStream, string sourceName, Stream outputIsoStream,
        XisoConversionOptions? options = null) =>
        Convert(sourceImageStream, sourceName, outputIsoStream, XisoConversionFormat.Iso, options);

    private static void ConvertSectorPath(string sourcePath, string tempOutputPath,
        XisoConversionFormat outputFormat, XisoConversionOptions options)
    {
        using Stream source = XisoImageSource.OpenRead(sourcePath);
        using FileStream output = new(tempOutputPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            65536, FileOptions.SequentialScan);
        ConvertSectorStream(source, sourcePath, output, outputFormat, options);
    }

    private static void ConvertSectorStream(Stream source, string sourceName, Stream output,
        XisoConversionFormat outputFormat, XisoConversionOptions options)
    {
        if (outputFormat == XisoConversionFormat.Iso)
        {
            if (NeedsRewrite(options))
                RewriteSectorStreamToIso(source, sourceName, output, options);
            else
                CopyLogicalImage(source, output, options);
            return;
        }

        if (outputFormat == XisoConversionFormat.Zar)
        {
            source.Seek(0, SeekOrigin.Begin);
            bool created = XisoZarchive.CreateZar(
                source,
                (long)(options.SkipSectors ?? 0) * Constants.SectorSize,
                output,
                removeUpdate: options.RemoveSystemUpdate,
                quiet: IsQuiet(options),
                ct: options.CancellationToken,
                compressor: options.ZarCompressor,
                progress: options.ZarProgress,
                log: MergeLogOptions(options));
            if (!created)
                throw new IOException($"Failed to create ZArchive output for '{sourceName}'.");
            output.Seek(0, SeekOrigin.End);
            return;
        }

        if (NeedsRewrite(options))
        {
            using TempIsoStream temp = TempIsoStream.Create();
            RewriteSectorStreamToIso(source, sourceName, temp.Stream, options);
            CompressLogicalStream(temp.Stream, output, outputFormat, options);
        }
        else
        {
            CompressLogicalStream(source, output, outputFormat, options);
        }
    }

    private static void ConvertStfs(string packagePath, string tempOutputPath,
        XisoConversionFormat outputFormat, XisoConversionOptions options)
    {
        using StfsPackage package = StfsSharp.StfsFile.OpenPackage(packagePath);
        StfsSourceFilesystem source = new(package);

        if (outputFormat == XisoConversionFormat.Zar)
        {
            bool created = XisoZarchive.CreateZar(
                source,
                string.Empty,
                tempOutputPath,
                removeUpdate: options.RemoveSystemUpdate,
                quiet: IsQuiet(options),
                ct: options.CancellationToken,
                compressor: options.ZarCompressor,
                progress: options.ZarProgress,
                log: MergeLogOptions(options));
            if (!created)
                throw new IOException($"Failed to create ZArchive output for '{packagePath}'.");
            return;
        }

        using FileStream output = new(tempOutputPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            65536, FileOptions.SequentialScan);
        if (outputFormat == XisoConversionFormat.Iso)
        {
            WriteStfsTreeToIso(source, package, output, options);
            return;
        }

        using TempIsoStream temp = TempIsoStream.Create();
        WriteStfsTreeToIso(source, package, temp.Stream, options);
        CompressLogicalStream(temp.Stream, output, outputFormat, options);
    }

    private static void RewriteSectorStreamToIso(Stream source, string sourceName, Stream output,
        XisoConversionOptions options)
    {
        output.Seek(0, SeekOrigin.Begin);
        output.SetLength(0);
        source.Seek(0, SeekOrigin.Begin);
        using IDisposable logScope = XisoLogScope.Begin(MergeLogOptions(options));
        int result = XisoReader.DecodeXiso(
            source,
            sourceName,
            output,
            ExtractMode.Rewrite,
            llCompat: true,
            cancellationToken: options.CancellationToken,
            skipSectors: options.SkipSectors,
            prependSectors: options.PrependSectors,
            progress: options.Progress,
            preserveAttributes: options.PreserveAttributes,
            fileTime: options.FileTime);
        if (result != 0)
            throw new IOException($"Failed to rewrite source image '{sourceName}'.");
        output.Flush();
        output.Seek(0, SeekOrigin.End);
    }

    private static void WriteStfsTreeToIso(StfsSourceFilesystem source, StfsPackage package, Stream output,
        XisoConversionOptions options)
    {
        output.Seek(0, SeekOrigin.Begin);
        output.SetLength(0);
        string volumeName = string.IsNullOrWhiteSpace(package.Info.TitleName)
            ? "STFS"
            : package.Info.TitleName;
        int result = XisoWriter.CreateXiso(
            source,
            string.Empty,
            output,
            volumeName: volumeName,
            namePolicy: CreateNamePolicy.Warn,
            progressCallback: null,
            cancellationToken: options.CancellationToken,
            prependSectors: options.PrependSectors,
            excludePatterns: null,
            progress: options.Progress,
            fileTime: options.FileTime,
            layout: null,
            log: MergeLogOptions(options));
        if (result != 0)
            throw new IOException("Failed to pack STFS package to an ISO image.");
        output.Flush();
        output.Seek(0, SeekOrigin.End);
    }

    private static void CompressLogicalStream(Stream source, Stream output,
        XisoConversionFormat format, XisoConversionOptions options)
    {
        source.Seek(0, SeekOrigin.Begin);
        output.Seek(0, SeekOrigin.Begin);
        output.SetLength(0);
        XisoLogOptions? log = MergeLogOptions(options);
        if (format == XisoConversionFormat.Ciso)
        {
            CisoWriter.CompressStream(
                source,
                output,
                options.CisoLevel,
                options.CisoVersion,
                options.Jobs,
                options.Progress,
                options.CancellationToken,
                log);
        }
        else if (format == XisoConversionFormat.Cci)
        {
            XisoCci.CompressStream(
                source,
                output,
                options.CciLevel,
                options.Jobs,
                options.Progress,
                options.CancellationToken,
                log);
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(format), format, "Expected CISO or CCI output.");
        }

        output.Flush();
        output.Seek(0, SeekOrigin.End);
    }

    private static void CopyLogicalImage(Stream source, Stream output, XisoConversionOptions options)
    {
        source.Seek(0, SeekOrigin.Begin);
        output.Seek(0, SeekOrigin.Begin);
        output.SetLength(0);
        long total = source.Length;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            long copied = 0;
            while (true)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                int read = source.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                    break;
                output.Write(buffer, 0, read);
                copied += read;
                options.Progress?.Report(new ProgressInfo(
                    ProgressInfoType.FileProgress, Count: total, Size: copied));
            }

            output.Flush();
            options.Progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool NeedsRewrite(XisoConversionOptions options) =>
        options.SkipSectors.HasValue ||
        options.PrependSectors is > 0 ||
        options.RemoveSystemUpdate ||
        options.FileTime.HasValue;

    private static XisoLogOptions? MergeLogOptions(XisoConversionOptions options)
    {
        if (!options.RemoveSystemUpdate)
            return options.Log;
        return (options.Log ?? new XisoLogOptions()) with { RemoveSystemUpdate = true };
    }

    private static bool IsQuiet(XisoConversionOptions options) =>
        options.Quiet || options.Log?.Quiet == true || Logger.Quiet;

    private static void ValidateOptions(XisoConversionOptions options)
    {
        if (options.SkipSectors is < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.SkipSectors,
                "SkipSectors must be non-negative.");
        if (options.PrependSectors is < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.PrependSectors,
                "PrependSectors must be non-negative.");
        if (options.CisoLevel < 0 || options.CisoLevel > 9)
            throw new ArgumentOutOfRangeException(nameof(options), options.CisoLevel,
                "CISO level must be 0..9.");
        if (options.CisoVersion is not (CisoWriter.VersionDeflate or CisoWriter.VersionLz4))
            throw new ArgumentOutOfRangeException(nameof(options), options.CisoVersion,
                "CISO version must be 1 (DEFLATE) or 2 (LZ4).");
        if (options.CciLevel < 0 || options.CciLevel > 12)
            throw new ArgumentOutOfRangeException(nameof(options), options.CciLevel,
                "CCI level must be 0..12.");
        if (options.Jobs < 1 || options.Jobs > CisoWriter.MaxParallelism)
            throw new ArgumentOutOfRangeException(nameof(options), options.Jobs,
                $"Jobs must be 1..{CisoWriter.MaxParallelism}.");
    }

    private static void ValidateStfsOptions(XisoConversionOptions options)
    {
        if (options.SkipSectors is > 0)
            throw new ArgumentException(
                "Skip sectors are not supported for STFS packages; the package has no disc-sector layout.",
                nameof(options));
    }

    private static void ValidateOutputOptions(XisoConversionOptions options, XisoConversionFormat format)
    {
        if (format != XisoConversionFormat.Zar)
            return;
        if (options.PrependSectors is > 0)
            throw new NotSupportedException(
                "ZArchive output cannot represent prepended sectors; omit PrependSectors or use an ISO/CISO/CCI target.");
        if (options.FileTime.HasValue && options.FileTime.Value != 0)
            throw new NotSupportedException(
                "ZArchive output does not store a volume FILETIME; omit FileTime or use 0/deterministic.");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of a failed temporary output.
        }
    }

    /// <summary>
    /// Temporary seekable ISO file used only when CISO/CCI compression needs a
    /// rewritten logical image stream.
    /// </summary>
    private sealed class TempIsoStream : IDisposable
    {
        private TempIsoStream(string path, FileStream stream)
        {
            Path = path;
            Stream = stream;
        }

        private string Path { get; }

        internal FileStream Stream { get; }

        internal static TempIsoStream Create()
        {
            string path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), $"xiso_convert_{Guid.NewGuid():N}.iso");
            FileStream stream = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                65536, FileOptions.SequentialScan);
            return new TempIsoStream(path, stream);
        }

        public void Dispose()
        {
            Stream.Dispose();
            TryDelete(Path);
        }
    }

    /// <summary>
    /// Lazy read-only <see cref="ISourceFilesystem"/> over an STFS package's
    /// file table, so packing to ISO/CISO/CCI or ZAR never extracts the tree to
    /// a host directory.
    /// </summary>
    private sealed class StfsSourceFilesystem : ISourceFilesystem
    {
        private readonly StfsPackage _package;
        private readonly Dictionary<string, StfsEntry> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _directories = new(StringComparer.OrdinalIgnoreCase) { string.Empty };

        internal StfsSourceFilesystem(StfsPackage package)
        {
            _package = package;
            foreach (StfsEntry entry in package.Entries)
            {
                string path = entry.Path.Replace('\\', '/').Trim('/');
                if (path.Length == 0)
                    continue;
                string[] segments = path.Split('/');
                foreach (string segment in segments)
                {
                    if (segment.Length == 0 || segment is "." or "..")
                        throw new InvalidDataException(
                            $"STFS entry path '{entry.Path}' contains an invalid component.");
                }

                string prefix = string.Empty;
                for (int index = 0; index < segments.Length - 1; index++)
                {
                    prefix = prefix.Length == 0 ? segments[index] : prefix + "/" + segments[index];
                    _directories.Add(prefix);
                }

                if (entry.IsDirectory)
                {
                    if (_files.ContainsKey(path))
                        throw new InvalidDataException(
                            $"STFS entry path '{entry.Path}' is both a file and a directory.");
                    _directories.Add(path);
                }
                else
                {
                    if (_directories.Contains(path))
                        throw new InvalidDataException(
                            $"STFS entry path '{entry.Path}' is both a file and a directory.");
                    _files[path] = entry;
                }
            }
        }

        public bool DirectoryExists(string path) => _directories.Contains(Normalize(path));

        public IReadOnlyList<SourceEntry> EnumerateEntries(string path)
        {
            string parent = Normalize(path);
            if (!_directories.Contains(parent))
                throw new DirectoryNotFoundException($"Source directory not found: {path}");

            Dictionary<string, SourceEntry> entries = new(StringComparer.OrdinalIgnoreCase);
            string prefix = parent.Length == 0 ? string.Empty : parent + "/";
            foreach ((string filePath, StfsEntry entry) in _files)
            {
                if (!filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                string remainder = filePath[prefix.Length..];
                if (remainder.Contains('/', StringComparison.Ordinal))
                    continue;
                entries[remainder] = new SourceEntry(remainder, IsDirectory: false, entry.Size);
            }

            foreach (string directory in _directories)
            {
                if (directory.Length == 0 || !directory.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                string remainder = directory[prefix.Length..];
                if (remainder.Length == 0 || remainder.Contains('/', StringComparison.Ordinal))
                    continue;
                entries[remainder] = new SourceEntry(remainder, IsDirectory: true, Length: 0);
            }

            return [.. entries.Values];
        }

        public Stream OpenRead(string path)
        {
            string key = Normalize(path);
            if (!_files.TryGetValue(key, out StfsEntry? entry))
                throw new FileNotFoundException($"Source file not found: {path}", path);
            MemoryStream stream = entry.Size is > 0 and <= int.MaxValue
                ? new MemoryStream((int)entry.Size)
                : new MemoryStream();
            _package.CopyTo(entry, stream);
            stream.Position = 0;
            return stream;
        }

        private static string Normalize(string path) => path.Replace('\\', '/').Trim('/');
    }
}
