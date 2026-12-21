using XISOSharp.BlockDevice;
using XISOSharp.Interfaces;
using XISOSharp.Logging;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// Splits plain XISO images into FATX-friendly parts and reassembles them
/// (TODO #17, xdvdfs #97). The CSO compressor already splits its output
/// (<see cref="CisoWriter"/>, <c>ciso::split</c> parity); this is the
/// plain-<c>.iso</c> counterpart, a managed equivalent of <c>split</c>/<c>copy /b</c>
/// with XISO awareness: inputs are pre-validated, cut points are sector-aligned,
/// and parts follow the <c>&lt;base&gt;.1.iso</c>, <c>&lt;base&gt;.2.iso</c>, …
/// naming (mirroring <c>CisoSplitFile.PartPath</c>, which uses <c>.cso</c>).
/// </summary>
/// <remarks>
/// Splitting is a pure byte partition — every part holds a contiguous global
/// byte range, so concatenation restores the image bit-for-bit. Path
/// <c>Join</c> additionally probes the reassembled output with
/// <see cref="XisoReader.GetVolumeInfo(string)"/> and rejects it when the volume no
/// longer parses (truncated/corrupt part sets); byte-level integrity across
/// machines should still be confirmed with <c>checksum</c>/<c>validate</c>.
/// Instances are not needed (all static); every call opens and closes its
/// files, so concurrent splits/joins of different images are safe.
/// </remarks>
public static class XisoSplitter
{
    /// <summary>
    /// Default maximum part size: the conservative FATX file-size cap
    /// (<see cref="Constants.FatxMaxFileSize"/>, <c>0xFF000000</c> = 4 GiB −
    /// 16 MiB, already a multiple of the 2048-byte sector). A part of exactly
    /// 4 GiB is not representable by FATX, so the default stays below it.
    /// </summary>
    public const long DefaultPartSizeBytes = Constants.FatxMaxFileSize;

    /// <summary>
    /// Builds the path of split part <paramref name="partIndex"/> (0-based) for
    /// an output base path: <c>game</c> → <c>game.1.iso</c>,
    /// <c>game.iso</c> → <c>game.1.iso</c>, <c>a.b.iso</c> → <c>a.b.1.iso</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The base path is null or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The part index is negative.</exception>
    public static string PartPath(string outputBase, int partIndex)
    {
        if (string.IsNullOrEmpty(outputBase))
            throw new ArgumentException("Output base path must not be empty.", nameof(outputBase));
        if (partIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(partIndex), "Part index must not be negative.");
        string stem = outputBase.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)
            ? outputBase[..^4]
            : outputBase;
        return $"{stem}.{partIndex + 1}.iso";
    }

    /// <summary>
    /// Returns true when <paramref name="path"/> refers to the first part of a
    /// split image (<c>*.1.iso</c>, case-insensitive).
    /// </summary>
    public static bool IsSplitPath(string? path) =>
        path?.EndsWith(".1.iso", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Splits an XISO image into parts of at most
    /// <paramref name="partSizeBytes"/> bytes. The effective part size rounds
    /// down to a 2048-byte sector multiple so parts concatenate losslessly.
    /// An image that fits produces a single <c>.1.iso</c> part. Existing part
    /// paths are refused (no silent overwrites); parts created by a failed or
    /// cancelled call are removed again.
    /// </summary>
    /// <param name="isoPath">Path to the XISO image (plain <c>.iso</c>).</param>
    /// <param name="outputBase">Base path for the parts (see <see cref="PartPath"/>).</param>
    /// <param name="partSizeBytes">Maximum part size in bytes (≥ one sector).</param>
    /// <param name="cancellationToken">Cancels the copy (partial parts removed).</param>
    /// <param name="progress">
    /// Optional <see cref="ProgressInfoType.FileProgress"/> reports
    /// (<c>Count</c> = image bytes, <c>Size</c> = bytes written so far,
    /// <c>Path</c> = current part path).
    /// </param>
    /// <returns>Paths of the parts written, in join order.</returns>
    /// <exception cref="ArgumentException">A path is null or empty.</exception>
    /// <exception cref="FileNotFoundException">The image does not exist.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The part size is below one sector.</exception>
    /// <exception cref="XisoFormatException">The image is not a valid XISO.</exception>
    /// <exception cref="IOException">A part path already exists, or on read/write errors.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static IReadOnlyList<string> Split(string isoPath, string outputBase, long partSizeBytes,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        if (string.IsNullOrEmpty(outputBase))
            throw new ArgumentException("Output base path must not be empty.", nameof(outputBase));
        long length = ValidateImage(isoPath);
        if (partSizeBytes < Constants.SectorSize)
        {
            throw new ArgumentOutOfRangeException(nameof(partSizeBytes),
                $"Part size must be at least one sector ({Constants.SectorSize} bytes).");
        }

        long aligned = (partSizeBytes / Constants.SectorSize) * Constants.SectorSize;
        return SplitCore(isoPath, outputBase, aligned, length, cancellationToken, progress);
    }

    /// <summary>
    /// Splits an XISO image into two sector-aligned halves (first half rounds
    /// up). Degenerate inputs that admit no aligned cut produce a single
    /// <c>.1.iso</c> part. Same validation, overwrite, and cleanup rules as
    /// path <c>Split</c>.
    /// </summary>
    /// <param name="isoPath">Path to the XISO image (plain <c>.iso</c>).</param>
    /// <param name="outputBase">Base path for the parts (see <see cref="PartPath"/>).</param>
    /// <param name="cancellationToken">Cancels the copy (partial parts removed).</param>
    /// <param name="progress">
    /// Optional <see cref="ProgressInfoType.FileProgress"/> reports
    /// (<c>Count</c> = image bytes, <c>Size</c> = bytes written so far,
    /// <c>Path</c> = current part path).
    /// </param>
    /// <returns>Paths of the parts written, in join order.</returns>
    /// <exception cref="ArgumentException">A path is null or empty.</exception>
    /// <exception cref="FileNotFoundException">The image does not exist.</exception>
    /// <exception cref="XisoFormatException">The image is not a valid XISO.</exception>
    /// <exception cref="IOException">A part path already exists, or on read/write errors.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static IReadOnlyList<string> SplitHalves(string isoPath, string outputBase,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        if (string.IsNullOrEmpty(outputBase))
            throw new ArgumentException("Output base path must not be empty.", nameof(outputBase));
        long length = ValidateImage(isoPath);
        long cut = (((length + 1) / 2) + Constants.SectorSize - 1) / Constants.SectorSize * Constants.SectorSize;
        if (cut <= 0 || cut >= length)
            cut = length;
        return SplitCore(isoPath, outputBase, cut, length, cancellationToken, progress);
    }

    /// <summary>
    /// Splits an XISO image stream into sector-aligned parts supplied by
    /// <paramref name="openPart"/> (0-based part index). Each returned part
    /// stream is written from offset 0, flushed and left open for the caller.
    /// The input stream is left open and read from offset 0.
    /// </summary>
    /// <param name="input">Readable, seekable plain XISO stream.</param>
    /// <param name="partSizeBytes">Maximum part size (one sector minimum).</param>
    /// <param name="openPart">Factory returning a writable stream for part <c>n</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional progress channel.</param>
    /// <returns>Number of parts written.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static int Split(Stream input, long partSizeBytes, Func<int, Stream> openPart,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(openPart);
        long length = ValidateImageStream(input, "image stream");
        if (partSizeBytes < Constants.SectorSize)
        {
            throw new ArgumentOutOfRangeException(nameof(partSizeBytes),
                $"Part size must be at least one sector ({Constants.SectorSize} bytes).");
        }

        long aligned = (partSizeBytes / Constants.SectorSize) * Constants.SectorSize;
        return SplitStreamCore(input, length, aligned, openPart, cancellationToken, progress);
    }

    /// <summary>
    /// Splits an <see cref="IBlockDevice"/>-backed XISO image into sector-aligned
    /// stream parts. The device remains open.
    /// </summary>
    public static int Split(IBlockDevice input, long partSizeBytes, Func<int, Stream> openPart,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(openPart);
        using BlockDeviceStream stream = new(input, leaveOpen: true);
        return Split(stream, partSizeBytes, openPart, cancellationToken, progress, log);
    }

    /// <summary>
    /// Splits an XISO image stream into two sector-aligned halves using
    /// caller-supplied part streams. Streams remain open.
    /// </summary>
    public static int SplitHalves(Stream input, Func<int, Stream> openPart,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(openPart);
        long length = ValidateImageStream(input, "image stream");
        long cut = (((length + 1) / 2) + Constants.SectorSize - 1) / Constants.SectorSize * Constants.SectorSize;
        if (cut <= 0 || cut >= length)
            cut = length;
        return SplitStreamCore(input, length, cut, openPart, cancellationToken, progress);
    }

    /// <summary>
    /// Splits an <see cref="IBlockDevice"/>-backed image into two stream halves.
    /// The device remains open.
    /// </summary>
    public static int SplitHalves(IBlockDevice input, Func<int, Stream> openPart,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(openPart);
        using BlockDeviceStream stream = new(input, leaveOpen: true);
        return SplitHalves(stream, openPart, cancellationToken, progress, log);
    }

    /// <summary>
    /// Reassembles a split image from a list of part streams into
    /// <paramref name="output"/> without temporary files. Part streams are read
    /// from offset 0 (when seekable); all streams remain open.
    /// </summary>
    /// <param name="parts">Part streams in join order.</param>
    /// <param name="output">Writable destination stream.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional progress channel.</param>
    /// <returns>Total bytes written.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static long Join(IReadOnlyList<Stream> parts, Stream output,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(output);
        if (parts.Count == 0)
            throw new ArgumentException("At least one split part is required.", nameof(parts));
        if (!output.CanWrite)
            throw new ArgumentException("Output stream must be writable.", nameof(output));

        if (output.CanSeek)
        {
            try
            {
                output.SetLength(0);
            }
            catch (NotSupportedException)
            {
                // Fixed-size seekable output overwrites from offset 0.
            }

            output.Seek(0, SeekOrigin.Begin);
        }

        cancellationToken.ThrowIfCancellationRequested();
        byte[] buffer = new byte[65536];
        long total = 0;
        for (int partIndex = 0; partIndex < parts.Count; partIndex++)
        {
            Stream part = parts[partIndex] ?? throw new ArgumentException(
                $"Split part {partIndex} is null.", nameof(parts));
            if (!part.CanRead)
                throw new ArgumentException($"Split part {partIndex} is not readable.", nameof(parts));
            if (part.CanSeek)
                part.Seek(0, SeekOrigin.Begin);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = part.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                    break;
                output.Write(buffer, 0, read);
                total += read;
                progress?.Report(new ProgressInfo(ProgressInfoType.FileProgress,
                    Count: 0, Path: null, Sector: partIndex, Size: total));
            }
        }

        output.Flush();
        progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking, Count: total, Size: total));
        return total;
    }

    /// <summary>
    /// Reassembles split images from <see cref="IBlockDevice"/> parts into an
    /// <see cref="IBlockDevice"/> destination. Devices remain open.
    /// </summary>
    public static long Join(IReadOnlyList<IBlockDevice> parts, IBlockDevice output,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(output);
        if (parts.Count == 0)
            throw new ArgumentException("At least one split part is required.", nameof(parts));

        List<Stream> partStreams = new(parts.Count);
        try
        {
            foreach (IBlockDevice part in parts)
            {
                if (part is null)
                    throw new ArgumentException("Split part device is null.", nameof(parts));
                partStreams.Add(new BlockDeviceStream(part, leaveOpen: true));
            }

            using WritableBlockDeviceStream outputStream = new(output);
            return Join(partStreams, outputStream, cancellationToken, progress, log);
        }
        finally
        {
            foreach (Stream partStream in partStreams)
                partStream.Dispose();
        }
    }

    private static long ValidateImageStream(Stream input, string imageName)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanRead || !input.CanSeek)
            throw new ArgumentException("Image stream must be readable and seekable.", nameof(input));
        long length = input.Length;
        if (length <= 0)
            throw new XisoFormatException($"Not a valid XISO: {imageName}");
        VolumeInfo volume = XisoReader.GetVolumeInfo(input, imageName);
        if (!volume.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {imageName}");
        return length;
    }

    private static int SplitStreamCore(Stream input, long length, long alignedPartSize,
        Func<int, Stream> openPart, CancellationToken cancellationToken, IProgress<ProgressInfo>? progress)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long partCountLong = ((length - 1) / alignedPartSize) + 1;
        if (partCountLong > int.MaxValue)
        {
            throw new IOException(
                $"Split would produce {partCountLong:N0} parts: part size {alignedPartSize:N0} bytes is too small for a {length:N0}-byte image.");
        }

        int partCount = (int)partCountLong;
        input.Seek(0, SeekOrigin.Begin);
        long copied = 0;
        for (int i = 0; i < partCount; i++)
        {
            Stream part = openPart(i) ?? throw new InvalidOperationException($"Part factory returned null for part {i}.");
            if (!part.CanWrite)
                throw new ArgumentException($"Split part {i} is not writable.", nameof(openPart));
            if (part.CanSeek)
            {
                try
                {
                    part.SetLength(0);
                }
                catch (NotSupportedException)
                {
                    // Fixed-size bounded stream writes from offset 0.
                }

                part.Seek(0, SeekOrigin.Begin);
            }

            long remaining = Math.Min(alignedPartSize, length - copied);
            long baseCopied = copied;
            int partNumber = i;
            long progressBase = baseCopied;
            long justCopied = XisoFileCopier.CopyExact(input, remaining,
                (buf, count) => part.Write(buf, 0, count),
                buffer: null,
                done => progress?.Report(new ProgressInfo(ProgressInfoType.FileProgress,
                    Count: length, Path: null, Sector: partNumber, Size: progressBase + done)),
                cancellationToken);
            copied = baseCopied + justCopied;
            part.Flush();
        }

        progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking, Count: length, Size: length));
        return partCount;
    }

    /// <summary>Asynchronous wrapper over <see cref="Split(string,string,long,CancellationToken,IProgress{ProgressInfo}?, XisoLogOptions?)"/>.</summary>
    public static Task<IReadOnlyList<string>> SplitAsync(string isoPath, string outputBase, long partSizeBytes,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null) =>
        Task.Run(() => Split(isoPath, outputBase, partSizeBytes, cancellationToken, progress, log),
            cancellationToken);

    /// <summary>Asynchronous wrapper over <see cref="SplitHalves(string,string,CancellationToken,IProgress{ProgressInfo}?, XisoLogOptions?)"/>.</summary>
    public static Task<IReadOnlyList<string>> SplitHalvesAsync(string isoPath, string outputBase,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null) =>
        Task.Run(() => SplitHalves(isoPath, outputBase, cancellationToken, progress, log), cancellationToken);

    /// <summary>Asynchronous wrapper over <see cref="Join(string,string,CancellationToken,IProgress{ProgressInfo}?, XisoLogOptions?)"/>.</summary>
    public static Task<string> JoinAsync(string firstPartPath, string outputPath,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null) =>
        Task.Run(() => Join(firstPartPath, outputPath, cancellationToken, progress, log), cancellationToken);

    /// <summary>
    /// Reassembles a split image: concatenates <paramref name="firstPartPath"/>
    /// (<c>*.1.iso</c>) with every sequentially numbered sibling
    /// (<c>.2.iso</c>, <c>.3.iso</c>, …; the first gap ends the set) into
    /// <paramref name="outputPath"/>. The output must not exist and must not
    /// be one of the parts; after concatenation it must parse as an XISO.
    /// </summary>
    /// <param name="firstPartPath">Path of the first split part (<c>*.1.iso</c>).</param>
    /// <param name="outputPath">Destination for the reassembled image.</param>
    /// <param name="cancellationToken">Cancels the copy (partial output removed).</param>
    /// <param name="progress">
    /// Optional <see cref="ProgressInfoType.FileProgress"/> reports
    /// (<c>Count</c> = total part bytes, <c>Size</c> = bytes written so far,
    /// <c>Path</c> = <paramref name="outputPath"/>).
    /// </param>
    /// <returns><paramref name="outputPath"/>.</returns>
    /// <exception cref="ArgumentException">
    /// A path is null or empty, the first part is not a <c>*.1.iso</c> path,
    /// or the output is one of the parts.
    /// </exception>
    /// <exception cref="FileNotFoundException">The first part does not exist.</exception>
    /// <exception cref="IOException">The output already exists, or on read/write errors.</exception>
    /// <exception cref="XisoFormatException">The reassembled output is not a valid XISO.</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static string Join(string firstPartPath, string outputPath,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        if (string.IsNullOrEmpty(firstPartPath))
            throw new ArgumentException("First part path must not be empty.", nameof(firstPartPath));
        if (string.IsNullOrEmpty(outputPath))
            throw new ArgumentException("Output path must not be empty.", nameof(outputPath));
        if (!IsSplitPath(firstPartPath))
        {
            throw new ArgumentException(
                $"Join expects the first split part (*.1.iso): {firstPartPath}", nameof(firstPartPath));
        }

        if (!File.Exists(firstPartPath))
            throw new FileNotFoundException($"Split part not found: {firstPartPath}", firstPartPath);

        // Shared discovery reports a missing middle part (including multi-digit
        // part numbers) with the exact gap; ValidatePartSizes rejects empty or
        // non-sector-aligned non-final parts that indicate mixed/corrupt parts.
        List<string> parts = SplitIsoFile.DiscoverPartPaths(firstPartPath);
        if (parts.Count == 0)
            throw new FileNotFoundException($"Split part not found: {firstPartPath}", firstPartPath);
        SplitIsoFile.ValidatePartSizes(parts);

        string outputFull = Path.GetFullPath(outputPath);
        foreach (string part in parts)
        {
            if (string.Equals(Path.GetFullPath(part), outputFull, XisoPaths.PathComparison))
            {
                throw new ArgumentException($"Output must not be one of the parts: {outputPath}",
                    nameof(outputPath));
            }
        }

        if (File.Exists(outputPath))
            throw new IOException($"Output already exists: {outputPath}");

        cancellationToken.ThrowIfCancellationRequested();
        long total = parts.Sum(p => new FileInfo(p).Length);
        bool created = false;
        try
        {
            using (FileStream output = new(outputPath, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 65536))
            {
                created = true;
                long copied = 0;
                foreach (string part in parts)
                {
                    using FileStream input = new(part, FileMode.Open, FileAccess.Read,
                        FileShare.Read, 65536);
                    long bytesToCopy = input.Length;
                    long baseCopied = copied;
                    long justCopied = XisoFileCopier.CopyExact(input, bytesToCopy,
                        // ReSharper disable once AccessToDisposedClosure — sink runs synchronously inside CopyExact.
                        (buf, count) => output.Write(buf, 0, count),
                        buffer: null,
                        done => progress?.Report(new ProgressInfo(ProgressInfoType.FileProgress,
                            Count: total, Path: outputPath, Size: baseCopied + done)),
                        cancellationToken);
                    copied = baseCopied + justCopied;
                }
            }

            if (!XisoImageSource.TryDetect(outputPath, out XisoImageSourceInfo? joinedInfo) ||
                joinedInfo is null ||
                joinedInfo.Format != XisoImageFormat.Iso ||
                joinedInfo.IsSplit)
            {
                throw new XisoFormatException(
                    $"Joined output is not a plain XISO image (missing, mixed or corrupt parts?): {outputPath}");
            }

            VolumeInfo volume = XisoReader.GetVolumeInfo(outputPath);
            if (!volume.IsValid)
            {
                throw new XisoFormatException(
                    $"Joined output is not a valid XISO (missing, mixed or corrupt parts?): {outputPath}");
            }

            return outputPath;
        }
        catch
        {
            if (created)
            {
                try
                {
                    if (File.Exists(outputPath)) File.Delete(outputPath);
                }
                catch
                {
                    // Best-effort cleanup; the original error takes precedence.
                }
            }

            throw;
        }
    }

    /// <summary>
    /// Validates the image path shared by the split entries: path
    /// presence plus a <see cref="XisoReader.GetVolumeInfo(string)"/> probe. Returns
    /// the image length in bytes. Callers validate <c>outputBase</c> themselves.
    /// </summary>
    /// <exception cref="ArgumentException">The image path is null or empty.</exception>
    /// <exception cref="FileNotFoundException">The image does not exist.</exception>
    /// <exception cref="XisoFormatException">The image is not a valid XISO.</exception>
    private static long ValidateImage(string isoPath)
    {
        if (string.IsNullOrEmpty(isoPath))
            throw new ArgumentException("Image path must not be empty.", nameof(isoPath));
        if (!File.Exists(isoPath))
            throw new FileNotFoundException($"Image not found: {isoPath}", isoPath);
        if (StfsSharp.StfsFile.IsContainer(isoPath))
        {
            if (StfsSharp.StfsPackage.IsStfsPackage(isoPath))
            {
                throw new NotSupportedException(
                    $"Cannot split STFS package '{isoPath}' directly; extract it first.");
            }

            throw new NotSupportedException(
                $"Cannot split GOD container '{isoPath}' directly; decompress it to ISO first.");
        }

        if (!XisoImageSource.TryDetect(isoPath, out XisoImageSourceInfo? info) || info is null)
        {
            throw new XisoFormatException($"Not a valid XISO: {isoPath}");
        }

        if (info.Format != XisoImageFormat.Iso)
        {
            string message = info.Format == XisoImageFormat.SplitIso
                ? $"Cannot split split ISO part '{isoPath}' directly; join it first."
                : $"Cannot split {info.Format} container '{isoPath}' directly; decompress or convert it to a plain .iso first.";
            throw new NotSupportedException(message);
        }

        VolumeInfo volume = XisoReader.GetVolumeInfo(isoPath);
        if (!volume.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {isoPath}");
        return new FileInfo(isoPath).Length;
    }

    /// <summary>
    /// Copies <paramref name="length"/> image bytes into sector-aligned parts
    /// of at most <paramref name="alignedPartSize"/> bytes (already a sector
    /// multiple). Part paths are claimed up front so an existing part aborts
    /// before anything is written.
    /// </summary>
    private static IReadOnlyList<string> SplitCore(string isoPath, string outputBase, long alignedPartSize,
        long length, CancellationToken cancellationToken, IProgress<ProgressInfo>? progress)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Overflow-safe ceil(length / alignedPartSize); length is positive here
        // (ValidateImage rejects non-images, including empty files). A part
        // count past int range (tiny part size, huge image) is rejected with a
        // named IOException instead of wrapping negative into List<> (BUG-LIB-029).
        long partCountLong = ((length - 1) / alignedPartSize) + 1;
        if (partCountLong > int.MaxValue)
        {
            throw new IOException(
                $"Split would produce {partCountLong:N0} parts: part size {alignedPartSize:N0} bytes is too small for a {length:N0}-byte image.");
        }

        int partCount = (int)partCountLong;
        List<string> parts = new(partCount);
        for (int i = 0; i < partCount; i++)
        {
            string part = PartPath(outputBase, i);
            if (File.Exists(part))
                throw new IOException($"Split part already exists: {part}");
            parts.Add(part);
        }

        List<string> created = new(partCount);
        try
        {
            using FileStream input = new(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            long copied = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                string partPath = parts[i];
                using FileStream output = new(partPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 65536);
                created.Add(partPath);
                long remaining = Math.Min(alignedPartSize, length - input.Position);
                long baseCopied = copied;
                long justCopied = XisoFileCopier.CopyExact(input, remaining,
                    // ReSharper disable once AccessToDisposedClosure — sink runs synchronously inside CopyExact.
                    (buf, count) => output.Write(buf, 0, count),
                    buffer: null,
                    done => progress?.Report(new ProgressInfo(ProgressInfoType.FileProgress,
                        Count: length, Path: partPath, Size: baseCopied + done)),
                    cancellationToken);
                copied = baseCopied + justCopied;
            }

            return parts;
        }
        catch
        {
            foreach (string part in created)
            {
                try
                {
                    if (File.Exists(part)) File.Delete(part);
                }
                catch
                {
                    // Best-effort cleanup; the original error takes precedence.
                }
            }

            throw;
        }
    }
}
