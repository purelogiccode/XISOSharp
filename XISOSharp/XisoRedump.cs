using System.Text;
using XISOSharp.BlockDevice;
using XISOSharp.Interfaces;
using XISOSharp.Logging;
using XISOSharp.Models;
using ZArchiveSharp;

namespace XISOSharp;

/// <summary>
/// Redump rebuild and video-partition helpers ported from <c>References/XboxKit-0.7/LibXGD/XGD.cs</c>
/// and <c>References/XboxKit-0.7/XboxKit/RebuildISO.cs</c>.
/// </summary>
public static class XisoRedump
{
    private const long SectorSize = Constants.SectorSize;
    private static readonly byte[] FillerPattern = "ABCDABCDABCDABCD"u8.ToArray();

    // -----------------------------------------------------------------------
    // Helpers — stream copy
    // -----------------------------------------------------------------------

    private static bool WriteBytes(Stream inFs, Stream outFs, long offset, long length)
    {
        byte[] buf = new byte[64 * Constants.SectorSize];
        long copied = 0;
        if (offset >= 0) inFs.Seek(offset, SeekOrigin.Begin);
        while (copied < length)
        {
            int toRead = (int)Math.Min(buf.Length, length - copied);
            int n = inFs.Read(buf, 0, toRead);
            if (n == 0) break;
            outFs.Write(buf, 0, n);
            copied += n;
        }

        return copied == length;
    }

    private static void WriteZeroes(Stream outFs, long offset, long length)
    {
        byte[] buf = new byte[64 * Constants.SectorSize];
        Array.Clear(buf, 0, buf.Length);
        long written = 0;
        if (offset >= 0) outFs.Seek(offset, SeekOrigin.Begin);
        while (written < length)
        {
            int toWrite = (int)Math.Min(buf.Length, length - written);
            outFs.Write(buf, 0, toWrite);
            written += toWrite;
        }
    }

    private static bool TryReadAt(Stream fs, long offset, Span<byte> buf)
    {
        try
        {
            fs.Seek(offset, SeekOrigin.Begin);
        }
        catch
        {
            return false;
        }

        int total = 0;
        while (total < buf.Length)
        {
            int n = fs.Read(buf[total..]);
            if (n == 0) break;
            total += n;
        }

        return total == buf.Length;
    }

    // -----------------------------------------------------------------------
    // Video partition
    // -----------------------------------------------------------------------

    /// <summary>
    /// Extracts the video partition (L0 head + L1 tail) from a Redump ISO.
    /// Mirrors <c>XGD.ExtractVideo</c>. Returns false when <paramref name="redumpPath"/>
    /// does not exist, is not a known Redump size, or its wave cannot be determined.
    /// </summary>
    public static bool TryExtractVideo(string redumpPath, string? outputVideoPath, out string? outPath,
        bool quiet = false, CancellationToken cancellationToken = default, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        outPath = null;
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(redumpPath)) return false;
        long isoSize = new FileInfo(redumpPath).Length;
        int redumpIsoType = XgdTables.GetRedumpIsoTypeBySize(isoSize);
        if (redumpIsoType < 0)
        {
            if (!quiet) Logger.LogErr($"[ERROR] Unexpected Redump ISO size {isoSize}, cannot determine video type\n");
            return false;
        }

        using FileStream isoFs = new(redumpPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        int videoType = XgdTables.GetVideoType(isoFs, redumpIsoType);
        if (videoType < 0)
        {
            if (!quiet) Logger.LogErr("[ERROR] Cannot determine video type (wave PVD unknown)\n");
            return false;
        }

        long l0 = XgdTables.VideoL0Length[videoType];
        long l1 = XgdTables.VideoL1Length[videoType];

        string videoPath = outputVideoPath ?? DeriveVideoPath(redumpPath);
        outPath = videoPath;

        if (!quiet)
            Logger.Log($"[INFO] Writing video partition to {videoPath} (type {videoType}, L0 {l0} + L1 {l1})\n");

        using FileStream videoFs = new(videoPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        if (!WriteBytes(isoFs, videoFs, 0, l0)) return false;
        if (!WriteBytes(isoFs, videoFs, isoSize - l1, l1)) return false;
        return true;
    }

    /// <summary>
    /// Stream variant of <see cref="TryExtractVideo(string,string?,out string?,bool,CancellationToken, XisoLogOptions?)"/>:
    /// reads a Redump image from <paramref name="redumpStream"/> and writes the
    /// video partition to <paramref name="videoOutput"/>. Both streams remain open.
    /// </summary>
    public static bool TryExtractVideo(Stream redumpStream, Stream videoOutput,
        bool quiet = false, CancellationToken cancellationToken = default, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(redumpStream);
        ArgumentNullException.ThrowIfNull(videoOutput);
        if (!redumpStream.CanRead || !redumpStream.CanSeek)
            throw new ArgumentException("Redump input stream must be readable and seekable.", nameof(redumpStream));
        if (!videoOutput.CanWrite)
            throw new ArgumentException("Video output stream must be writable.", nameof(videoOutput));
        cancellationToken.ThrowIfCancellationRequested();

        long isoSize = redumpStream.Length;
        int redumpIsoType = XgdTables.GetRedumpIsoTypeBySize(isoSize);
        if (redumpIsoType < 0)
        {
            if (!quiet) Logger.LogErr($"[ERROR] Unexpected Redump ISO size {isoSize}, cannot determine video type\n");
            return false;
        }

        int videoType = XgdTables.GetVideoType(redumpStream, redumpIsoType);
        if (videoType < 0)
        {
            if (!quiet) Logger.LogErr("[ERROR] Cannot determine video type (wave PVD unknown)\n");
            return false;
        }

        long l0 = XgdTables.VideoL0Length[videoType];
        long l1 = XgdTables.VideoL1Length[videoType];
        if (videoOutput.CanSeek)
        {
            try { videoOutput.SetLength(0); } catch (NotSupportedException) { }
            videoOutput.Seek(0, SeekOrigin.Begin);
        }

        if (!quiet)
            Logger.Log($"[INFO] Writing video partition to output stream (type {videoType}, L0 {l0} + L1 {l1})\n");
        cancellationToken.ThrowIfCancellationRequested();
        if (!WriteBytes(redumpStream, videoOutput, 0, l0)) return false;
        if (!WriteBytes(redumpStream, videoOutput, isoSize - l1, l1)) return false;
        videoOutput.Flush();
        return true;
    }

    /// <summary>
    /// Device variant of
    /// <see cref="TryExtractVideo(Stream,Stream,bool,CancellationToken, XisoLogOptions?)"/>: reads
    /// a Redump image from an <see cref="IBlockDevice"/>. The device remains open.
    /// </summary>
    public static bool TryExtractVideo(IBlockDevice redumpDevice, Stream videoOutput,
        bool quiet = false, CancellationToken cancellationToken = default, XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(redumpDevice);
        using BlockDeviceStream input = new(redumpDevice, leaveOpen: true);
        return TryExtractVideo(input, videoOutput, quiet, cancellationToken, log);
    }

    /// <summary>
    /// Device-output variant of
    /// <see cref="TryExtractVideo(Stream,Stream,bool,CancellationToken, XisoLogOptions?)"/>: writes
    /// the video partition to an <see cref="IBlockDevice"/>. The device remains open.
    /// </summary>
    public static bool TryExtractVideo(Stream redumpStream, IBlockDevice videoOutputDevice,
        bool quiet = false, CancellationToken cancellationToken = default, XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(videoOutputDevice);
        using WritableBlockDeviceStream output = new(videoOutputDevice);
        return TryExtractVideo(redumpStream, output, quiet, cancellationToken, log);
    }

    private static string DeriveVideoPath(string redumpPath)
    {
        string dir = Path.GetDirectoryName(redumpPath) ?? "";
        string filename = Path.GetFileNameWithoutExtension(redumpPath);
        // Strip compound extensions like .redump
        string[] compounds = [".video.iso", ".redump.iso", ".skeleton.xiso", ".xiso"];
        string full = Path.GetFileName(redumpPath);
        foreach (string ext in compounds)
        {
            if (full.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                filename = full[..^ext.Length];
                break;
            }
        }

        return Path.Combine(dir, $"{filename}.video.iso");
    }

    // -----------------------------------------------------------------------
    // System update (XGD3) — heuristic filler-scan, ported from ExtractVideo.SUOffset
    // -----------------------------------------------------------------------

    private static long FindUpdateOffset(Stream videoFs)
    {
        long updateOffset = videoFs.Length;
        byte[] videoBuf = new byte[16];
        ReadOnlySpan<byte> filler = FillerPattern;
        while (updateOffset >= SectorSize)
        {
            videoFs.Seek(updateOffset - SectorSize, SeekOrigin.Begin);
            int total = 0;
            while (total < videoBuf.Length)
            {
                int n = videoFs.Read(videoBuf, total, videoBuf.Length - total);
                if (n == 0) break;
                total += n;
            }

            if (total < 16) break;
            if (filler.SequenceEqual(videoBuf))
                break;
            updateOffset -= SectorSize;
        }

        return updateOffset;
    }

    /// <summary>
    /// Extracts the XGD3 system-update file <c>su20076000_00000000</c> from a video partition.
    /// When <paramref name="wipe"/> is true, the update range inside <paramref name="videoPath"/> is zeroed.
    /// Mirrors <c>ExtractVideo.ExtractSU</c>. Returns false if the video file does not
    /// exist or its size is not XGD3.
    /// </summary>
    public static bool TryExtractUpdate(string videoPath, string? outputUpdatePath, bool wipe = true,
        bool quiet = false, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        if (!File.Exists(videoPath)) return false;
        long videoLen = new FileInfo(videoPath).Length;
        int videoType = XgdTables.GetVideoTypeBySize(videoLen);
        if (videoType != 16 && videoType != 17 && videoType != 18)
        {
            if (!quiet) Logger.Log($"[INFO] Cannot extract update - not an XGD3 video partition (size {videoLen})\n");
            return false;
        }

        string updatePath = outputUpdatePath ??
                            Path.Combine(Path.GetDirectoryName(videoPath) ?? "", "su20076000_00000000");
        using FileStream videoFs = new(videoPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536);
        using FileStream updateFs = new(updatePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        return TryExtractUpdateCore(videoFs, videoPath, updateFs, updatePath, wipe, quiet,
            CancellationToken.None);
    }

    /// <summary>
    /// <see cref="TryExtractUpdate(string,string?,bool,bool, XisoLogOptions?)"/> with cancellation
    /// support on the path overload.
    /// </summary>
    public static bool TryExtractUpdate(string videoPath, string? outputUpdatePath, bool wipe,
        bool quiet, CancellationToken cancellationToken, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(videoPath)) return false;
        long videoLen = new FileInfo(videoPath).Length;
        int videoType = XgdTables.GetVideoTypeBySize(videoLen);
        if (videoType != 16 && videoType != 17 && videoType != 18)
        {
            if (!quiet) Logger.Log($"[INFO] Cannot extract update - not an XGD3 video partition (size {videoLen})\n");
            return false;
        }

        string updatePath = outputUpdatePath ??
                            Path.Combine(Path.GetDirectoryName(videoPath) ?? "", "su20076000_00000000");
        using FileStream videoFs = new(videoPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536);
        using FileStream updateFs = new(updatePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        return TryExtractUpdateCore(videoFs, videoPath, updateFs, updatePath, wipe, quiet, cancellationToken);
    }

    /// <summary>
    /// Stream variant of <see cref="TryExtractUpdate(string,string?,bool,bool, XisoLogOptions?)"/>:
    /// reads from a writable, seekable XGD3 video stream, writes the update file
    /// to <paramref name="updateOutput"/> and optionally zeroes it in place.
    /// Both streams remain open.
    /// </summary>
    public static bool TryExtractUpdate(Stream videoStream, Stream updateOutput, bool wipe = true,
        bool quiet = false, CancellationToken cancellationToken = default, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentNullException.ThrowIfNull(videoStream);
        ArgumentNullException.ThrowIfNull(updateOutput);
        if (!videoStream.CanRead || !videoStream.CanSeek)
            throw new ArgumentException("Video input stream must be readable and seekable.", nameof(videoStream));
        if (wipe && !videoStream.CanWrite)
            throw new ArgumentException("Video input stream must be writable when wipe is enabled.", nameof(videoStream));
        if (!updateOutput.CanWrite)
            throw new ArgumentException("Update output stream must be writable.", nameof(updateOutput));
        return TryExtractUpdateCore(videoStream, "video stream", updateOutput, "update output stream", wipe, quiet,
            cancellationToken);
    }

    /// <summary>
    /// Device variant of
    /// <see cref="TryExtractUpdate(Stream,Stream,bool,bool,CancellationToken, XisoLogOptions?)"/>.
    /// The video device remains open; when <paramref name="wipe"/> is true it
    /// must be writable.
    /// </summary>
    public static bool TryExtractUpdate(IBlockDevice videoDevice, Stream updateOutput, bool wipe = true,
        bool quiet = false, CancellationToken cancellationToken = default, XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(videoDevice);
        using WritableBlockDeviceStream input = new(videoDevice);
        return TryExtractUpdate(input, updateOutput, wipe, quiet, cancellationToken, log);
    }

    private static bool TryExtractUpdateCore(Stream videoFs, string videoLabel, Stream updateFs,
        string updateLabel, bool wipe, bool quiet, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long videoLen = videoFs.Length;
        int videoType = XgdTables.GetVideoTypeBySize(videoLen);
        if (videoType != 16 && videoType != 17 && videoType != 18)
        {
            if (!quiet) Logger.Log($"[INFO] Cannot extract update - not an XGD3 video partition (size {videoLen})\n");
            return false;
        }

        long updateOffset = FindUpdateOffset(videoFs);
        long updateLength = videoFs.Length - updateOffset - SectorSize;
        if (updateLength <= 0)
        {
            if (!quiet) Logger.LogErr("[ERROR] No system update found in video partition\n");
            return false;
        }

        if (updateFs.CanSeek)
        {
            try { updateFs.SetLength(0); } catch (NotSupportedException) { }
            updateFs.Seek(0, SeekOrigin.Begin);
        }

        if (!quiet)
            Logger.Log($"[INFO] Writing system update to {updateLabel} ({updateLength} bytes at {updateOffset})\n");
        cancellationToken.ThrowIfCancellationRequested();
        if (!WriteBytes(videoFs, updateFs, updateOffset, updateLength))
            return false;
        updateFs.Flush();

        if (wipe)
        {
            if (!quiet) Logger.Log($"[INFO] Zeroing system update in {videoLabel}\n");
            cancellationToken.ThrowIfCancellationRequested();
            WriteZeroes(videoFs, updateOffset, updateLength);
            videoFs.Flush();
        }

        return true;
    }

    // Non-allocating helper for Rebuild: split L1 tail when update file exists.
    private static bool WriteSplitL1(Stream videoFs, Stream redumpFs, long l0Length, long l1Length,
        Stream? updateFs)
    {
        if (updateFs != null)
        {
            long suSize = updateFs.Length;
            long l1Trimmed = l1Length - suSize - SectorSize;
            if (!WriteBytes(videoFs, redumpFs, l0Length, l1Trimmed)) return false;
            if (!WriteBytes(updateFs, redumpFs, 0, suSize)) return false;
            videoFs.Seek(-SectorSize, SeekOrigin.End);
            if (!WriteBytes(videoFs, redumpFs, -1, SectorSize)) return false;
        }
        else
        {
            if (!WriteBytes(videoFs, redumpFs, l0Length, l1Length)) return false;
        }

        return true;
    }

    // -----------------------------------------------------------------------
    // Rebuild Redump — ported verbatim from XGD.RebuildRedump
    // -----------------------------------------------------------------------

    /// <summary>
    /// Rebuilds a Redump ISO from its components. Mirrors <c>XGD.RebuildRedump</c>.
    /// </summary>
    /// <param name="xisoPath">Game partition XISO, or a <c>.zar</c> sidecar standing in for it
    /// (a single embedded XISO image is used verbatim; otherwise the archived file tree is
    /// repacked into a temporary XISO — file data is exact, directory layout is regenerated).</param>
    /// <param name="videoPath">Video partition (from <see cref="TryExtractVideo(string,string?,out string?,bool,CancellationToken, XisoLogOptions?)"/>).</param>
    /// <param name="fillerOrSeedPath">Optional filler file or 4-byte seed file (XGD1 PRNG). Pass null if unavailable.</param>
    /// <param name="updatePath">Optional XGD3 system-update file (<c>su20076000_00000000</c>).</param>
    /// <param name="outputRedumpPath">Destination Redump ISO.</param>
    /// <param name="securitySectorsPath">Optional path to <c>sectors.txt</c>; required when rebuilding from seed.</param>
    /// <param name="quiet">Suppress info output.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static bool RebuildRedump(
        string xisoPath,
        string videoPath,
        string? fillerOrSeedPath,
        string? updatePath,
        string outputRedumpPath,
        string? securitySectorsPath = null,
        bool quiet = false,
        CancellationToken cancellationToken = default,
        XisoLogOptions? log = null) =>
        RebuildRedump(xisoPath, videoPath, fillerOrSeedPath, updatePath, outputRedumpPath,
            securitySectorsPath, quiet, cancellationToken, options: null, log: log);

    /// <summary>
    /// <see cref="RebuildRedump(string,string,string?,string?,string,string?,bool,CancellationToken, XisoLogOptions?)"/>
    /// with explicit options. Set <see cref="XisoRebuildOptions.AllowMissingFiller"/>
    /// (or use <c>RebuildPlayable</c>) for an explicitly lossy, playable
    /// rebuild that zero-fills missing filler/security-sector gaps and warns that
    /// the result is not Redump-matching.
    /// </summary>
    public static bool RebuildRedump(
        string xisoPath,
        string videoPath,
        string? fillerOrSeedPath,
        string? updatePath,
        string outputRedumpPath,
        string? securitySectorsPath,
        bool quiet,
        CancellationToken cancellationToken,
        XisoRebuildOptions? options,
        XisoLogOptions? log = null)
    {
        options ??= new XisoRebuildOptions();
        using IDisposable logScope = XisoLogScope.Begin(log ?? options.Log);
        // The output is written while the inputs are still being read: refuse
        // to clobber any of them (xdvdfs #36).
        foreach (string? input in new[] { xisoPath, videoPath, fillerOrSeedPath, updatePath, securitySectorsPath })
        {
            if (!string.IsNullOrWhiteSpace(input) && XisoPaths.AreSamePath(input, outputRedumpPath))
                throw new IOException($"Output '{outputRedumpPath}' must not overwrite its input '{input}'");
        }

        // A .zar sidecar may stand in for the <xiso> component (XboxKit roadmap
        // "ZArchive rebuild is coming soon!"): materialize it to a temp XISO first.
        if (xisoPath.EndsWith(".zar", StringComparison.OrdinalIgnoreCase))
        {
            string? materialized = MaterializeZarXiso(xisoPath, quiet, cancellationToken, out string? scratchDir);
            if (materialized == null) return false;
            try
            {
                return RebuildRedumpCore(materialized, videoPath, fillerOrSeedPath, updatePath,
                    outputRedumpPath, securitySectorsPath, quiet, cancellationToken, options);
            }
            finally
            {
                DeleteScratchDir(scratchDir, quiet);
            }
        }

        return RebuildRedumpCore(xisoPath, videoPath, fillerOrSeedPath, updatePath,
            outputRedumpPath, securitySectorsPath, quiet, cancellationToken, options);
    }

    /// <summary>
    /// Explicitly lossy/playable rebuild: zero-fills missing filler/security
    /// sectors and permits a missing video partition. Never claims Redump
    /// parity; use the strict overload for archival rebuilds.
    /// </summary>
    public static bool RebuildPlayable(
        string xisoPath,
        string? videoPath,
        string? fillerOrSeedPath,
        string? updatePath,
        string outputRedumpPath,
        string? securitySectorsPath = null,
        bool quiet = false,
        CancellationToken cancellationToken = default,
        XisoLogOptions? log = null) =>
        RebuildRedump(xisoPath, videoPath ?? string.Empty, fillerOrSeedPath, updatePath,
            outputRedumpPath, securitySectorsPath, quiet, cancellationToken, XisoRebuildOptions.Playable, log);

    /// <summary>Asynchronous wrapper over path TryExtractVideo.</summary>
    public static Task<(bool Success, string? OutPath)> TryExtractVideoAsync(string redumpPath,
        string? outputVideoPath, bool quiet = false, CancellationToken cancellationToken = default,
        XisoLogOptions? log = null) =>
        Task.Run(() =>
        {
            bool ok = TryExtractVideo(redumpPath, outputVideoPath, out string? outPath, quiet, cancellationToken,
                log);
            return (ok, outPath);
        }, cancellationToken);

    /// <summary>Asynchronous wrapper over path TryExtractUpdate.</summary>
    public static Task<bool> TryExtractUpdateAsync(string videoPath, string? outputUpdatePath, bool wipe = true,
        bool quiet = false, CancellationToken cancellationToken = default, XisoLogOptions? log = null) =>
        Task.Run(() => TryExtractUpdate(videoPath, outputUpdatePath, wipe, quiet, cancellationToken, log),
            cancellationToken);

    /// <summary>Asynchronous wrapper over path RebuildRedump.</summary>
    public static Task<bool> RebuildRedumpAsync(string xisoPath, string videoPath, string? fillerOrSeedPath,
        string? updatePath, string outputRedumpPath, string? securitySectorsPath = null, bool quiet = false,
        CancellationToken cancellationToken = default, XisoLogOptions? log = null) =>
        Task.Run(() => RebuildRedump(xisoPath, videoPath, fillerOrSeedPath, updatePath, outputRedumpPath,
            securitySectorsPath, quiet, cancellationToken, log: log), cancellationToken);

    /// <summary>Asynchronous wrapper over path RebuildPlayable.</summary>
    public static Task<bool> RebuildPlayableAsync(string xisoPath, string? videoPath, string? fillerOrSeedPath,
        string? updatePath, string outputRedumpPath, string? securitySectorsPath = null, bool quiet = false,
        CancellationToken cancellationToken = default, XisoLogOptions? log = null) =>
        Task.Run(() => RebuildPlayable(xisoPath, videoPath, fillerOrSeedPath, updatePath, outputRedumpPath,
            securitySectorsPath, quiet, cancellationToken, log), cancellationToken);

    /// <summary>
    /// Stream variant of
    /// <see cref="RebuildRedump(string,string,string?,string?,string,string?,bool,CancellationToken,XisoRebuildOptions?, XisoLogOptions?)"/>:
    /// rebuilds a Redump image from open streams without temporary component
    /// files. All streams remain open.
    /// </summary>
    /// <param name="xisoStream">Readable, seekable game-partition XISO stream.</param>
    /// <param name="videoStream">Readable, seekable video-partition stream, or <c>null</c> for a playable game-only rebuild.</param>
    /// <param name="fillerOrSeedStream">Optional 4-byte XGD1 seed stream or filler stream.</param>
    /// <param name="updateStream">Optional XGD3 update stream.</param>
    /// <param name="outputRedumpStream">Writable destination stream for the rebuilt Redump image.</param>
    /// <param name="securitySectorsPath">Optional <c>sectors.txt</c> or SS sidecar path.</param>
    /// <param name="quiet">Suppress informational logging.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="options">Optional rebuild policy options.</param>
    /// <returns><c>true</c> on success; otherwise <c>false</c>.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static bool RebuildRedump(
        Stream xisoStream,
        Stream? videoStream,
        Stream? fillerOrSeedStream,
        Stream? updateStream,
        Stream outputRedumpStream,
        string? securitySectorsPath = null,
        bool quiet = false,
        CancellationToken cancellationToken = default,
        XisoRebuildOptions? options = null,
        XisoLogOptions? log = null)
    {
        options ??= new XisoRebuildOptions();
        using IDisposable logScope = XisoLogScope.Begin(log ?? options.Log);
        ArgumentNullException.ThrowIfNull(xisoStream);
        ArgumentNullException.ThrowIfNull(outputRedumpStream);
        if (!xisoStream.CanRead || !xisoStream.CanSeek)
            throw new ArgumentException("XISO stream must be readable and seekable.", nameof(xisoStream));
        if (!outputRedumpStream.CanWrite)
            throw new ArgumentException("Output stream must be writable.", nameof(outputRedumpStream));
        if (ReferenceEquals(xisoStream, outputRedumpStream))
            throw new ArgumentException("XISO and output streams must be different.", nameof(outputRedumpStream));

        cancellationToken.ThrowIfCancellationRequested();
        bool playable = options.AllowMissingFiller;

        if (videoStream is null)
        {
            if (options.AllowMissingVideo && playable)
            {
                return WritePlayableGameOnly(xisoStream, outputRedumpStream, quiet, cancellationToken);
            }

            throw new FileNotFoundException("Video partition stream is missing.", nameof(videoStream));
        }

        if (!videoStream.CanRead || !videoStream.CanSeek)
            throw new ArgumentException("Video stream must be readable and seekable.", nameof(videoStream));
        long videoLen = videoStream.Length;
        int videoType = XgdTables.GetVideoTypeBySize(videoLen);
        if (videoType < 0)
        {
            if (!quiet) Logger.LogErr($"[ERROR] Unexpected video partition size {videoLen}\n");
            return false;
        }

        int xisoType = XgdTables.GetXisoTypeFromVideo(videoType);
        long xisoLength = XgdTables.XisoLength[xisoType];
        long redumpLength = XgdTables.GetRedumpLength(videoType);
        int xgdType = xisoType;

        Span<byte> magic = stackalloc byte[Constants.HeaderDataLength];
        bool standardHeader = TryReadAt(xisoStream, Constants.HeaderOffset, magic) &&
                              magic.SequenceEqual(Encoding.ASCII.GetBytes(Constants.HeaderData));
        if (!standardHeader)
        {
            bool sector0Header = TryReadAt(xisoStream, 0, magic) &&
                                 magic.SequenceEqual(Encoding.ASCII.GetBytes(Constants.HeaderData));
            if (!quiet)
            {
                Logger.LogErr(sector0Header
                    ? "[ERROR] Stream is a rebuilt sector-0 XISO and cannot be embedded into a Redump image; repack it to the standard sector-32 layout first\n"
                    : "[ERROR] Invalid XISO stream\n");
            }

            return false;
        }

        xisoStream.Seek(0, SeekOrigin.Begin);
        long isoSize = xisoStream.Length;

        Stream? fillerStream = null;
        XboxPrng? prng = null;
        int[] securitySectors = [];
        if (fillerOrSeedStream != null)
        {
            if (!fillerOrSeedStream.CanRead)
                throw new ArgumentException("Filler/seed stream must be readable.", nameof(fillerOrSeedStream));
            long fillerLen = fillerOrSeedStream.Length;
            if (fillerLen == 4 && xisoType == 0)
            {
                Span<byte> seedBuf = stackalloc byte[4];
                fillerOrSeedStream.Seek(0, SeekOrigin.Begin);
                ReadExactly(fillerOrSeedStream, seedBuf);
                uint seed = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(seedBuf);
                if (!quiet) Logger.Log($"[INFO] Using seed {seed:X8} from filler stream\n");
                prng = new XboxPrng(seed);
                string? secCandidate = !string.IsNullOrEmpty(securitySectorsPath)
                    ? securitySectorsPath
                    : FindDefaultSecuritySectorsFile(string.Empty, quiet);
                if (secCandidate != null)
                    securitySectors = ParseSecuritySectorsFile(secCandidate, redumpLength, xgdType, quiet);
                if (securitySectors.Length == 0)
                {
                    if (playable && options.AllowMissingSecuritySectors)
                    {
                        if (!quiet)
                            Logger.Log("[WARNING] Playable/lossy rebuild: seed requires security-sector ranges but sectors.txt is missing; zero-filling gaps\n");
                        prng = null;
                    }
                    else
                    {
                        Logger.LogErr("[ERROR] To rebuild from an initial seed, a list of security sector ranges is needed in sectors.txt\n");
                        return false;
                    }
                }
            }
            else if (fillerLen > 4)
            {
                if (!fillerOrSeedStream.CanSeek)
                    throw new ArgumentException("Filler stream must be seekable.", nameof(fillerOrSeedStream));
                fillerStream = fillerOrSeedStream;
                if (!quiet) Logger.Log($"[INFO] Using filler stream ({fillerLen} bytes)\n");
                long expectedFiller = GetExpectedFillerSize(xisoStream, xisoLength, quiet);
                xisoStream.Seek(0, SeekOrigin.Begin);
                if (fillerLen < expectedFiller)
                {
                    string? secPath = !string.IsNullOrEmpty(securitySectorsPath)
                        ? securitySectorsPath
                        : FindDefaultSecuritySectorsFile(string.Empty, quiet);
                    if (secPath != null)
                        securitySectors = ParseSecuritySectorsFile(secPath, redumpLength, xgdType, quiet);
                    if (securitySectors.Length == 0)
                    {
                        if (playable && options.AllowMissingSecuritySectors)
                        {
                            if (!quiet)
                                Logger.Log("[WARNING] Playable/lossy rebuild: trimmed filler needs security-sector ranges but sectors.txt is missing; zero-filling gaps\n");
                            fillerStream = null;
                        }
                        else
                        {
                            Logger.LogErr("[ERROR] Filler file excludes security sectors but sectors.txt missing\n");
                            return false;
                        }
                    }
                }
            }
        }
        else if (playable)
        {
            if (!quiet)
                Logger.Log("[WARNING] Playable/lossy rebuild: no filler/seed provided; zero-filling missing game-partition gaps (output will not match Redump hashes)\n");
        }
        else if (isoSize < xisoLength)
        {
            Logger.LogErr("[ERROR] Strict archival rebuild requires filler/seed for a trimmed XISO; use --allow-missing-filler/--rebuild-mode playable for a lossy playable image\n");
            return false;
        }
        else if (isoSize != xisoLength && !quiet)
        {
            Logger.Log("[INFO] No filler data provided, using XISO only (may not match Redump if gaps were filler)\n");
        }

        if (updateStream != null && !updateStream.CanRead)
            throw new ArgumentException("Update stream must be readable.", nameof(updateStream));

        try
        {
            outputRedumpStream.SetLength(0);
        }
        catch (NotSupportedException)
        {
            // Fixed-size seekable outputs overwrite from offset 0.
        }

        outputRedumpStream.Seek(0, SeekOrigin.Begin);
        if (playable)
        {
            if (outputRedumpStream is FileStream fileOutput)
            {
                SparseFile.TryEnable(fileOutput);
                SparseFile.Prepare(fileOutput, redumpLength);
            }
        }

        if (updateStream != null && !quiet && updateStream.CanSeek)
            Logger.Log($"[INFO] Using system update stream ({updateStream.Length} bytes)\n");

        return RebuildRedumpInternal(xisoStream, outputRedumpStream, videoStream, fillerStream, updateStream,
            prng, securitySectors, videoType, quiet, cancellationToken, playable);
    }

    /// <summary>
    /// Stream variant of path <c>RebuildPlayable</c>: rebuilds a playable
    /// Redump-shaped image from open streams, allowing a missing video stream.
    /// </summary>
    public static bool RebuildPlayable(
        Stream xisoStream,
        Stream? videoStream,
        Stream? fillerOrSeedStream,
        Stream? updateStream,
        Stream outputRedumpStream,
        string? securitySectorsPath = null,
        bool quiet = false,
        CancellationToken cancellationToken = default,
        XisoLogOptions? log = null) =>
        RebuildRedump(xisoStream, videoStream, fillerOrSeedStream, updateStream, outputRedumpStream,
            securitySectorsPath, quiet, cancellationToken, XisoRebuildOptions.Playable, log);

    /// <summary>
    /// Device variant of
    /// <see cref="RebuildRedump(Stream,Stream?,Stream?,Stream?,Stream,string?,bool,CancellationToken,XisoRebuildOptions?, XisoLogOptions?)"/>.
    /// Devices remain open.
    /// </summary>
    public static bool RebuildRedump(
        IBlockDevice xisoDevice,
        IBlockDevice? videoDevice,
        IBlockDevice? fillerOrSeedDevice,
        IBlockDevice? updateDevice,
        IBlockDevice outputDevice,
        string? securitySectorsPath = null,
        bool quiet = false,
        CancellationToken cancellationToken = default,
        XisoRebuildOptions? options = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(xisoDevice);
        ArgumentNullException.ThrowIfNull(outputDevice);
        using BlockDeviceStream xisoStream = new(xisoDevice, leaveOpen: true);
        using BlockDeviceStream? videoStream = videoDevice is null ? null : new BlockDeviceStream(videoDevice, leaveOpen: true);
        using BlockDeviceStream? fillerStream = fillerOrSeedDevice is null
            ? null
            : new BlockDeviceStream(fillerOrSeedDevice, leaveOpen: true);
        using BlockDeviceStream? updateStream = updateDevice is null ? null : new BlockDeviceStream(updateDevice, leaveOpen: true);
        using WritableBlockDeviceStream outputStream = new(outputDevice);
        return RebuildRedump(xisoStream, videoStream, fillerStream, updateStream, outputStream,
            securitySectorsPath, quiet, cancellationToken, options, log);
    }

    private static void ReadExactly(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer[total..]);
            if (read <= 0)
                throw new EndOfStreamException("Unexpected end of stream while reading the XGD1 seed.");
            total += read;
        }
    }

    private static bool RebuildRedumpCore(
        string xisoPath,
        string videoPath,
        string? fillerOrSeedPath,
        string? updatePath,
        string outputRedumpPath,
        string? securitySectorsPath,
        bool quiet,
        CancellationToken cancellationToken,
        XisoRebuildOptions options)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool playable = options.AllowMissingFiller;

        bool videoAvailable = !string.IsNullOrWhiteSpace(videoPath) && File.Exists(videoPath);
        if (!videoAvailable)
        {
            if (options.AllowMissingVideo && playable)
            {
                return WritePlayableGameOnly(xisoPath, outputRedumpPath, quiet, cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(videoPath))
                throw new FileNotFoundException("Video partition path is empty.", videoPath);
            // Preserve the historical missing-video failure path.
            long missingVideoLen = new FileInfo(videoPath).Length;
            _ = missingVideoLen;
        }

        long videoLen = new FileInfo(videoPath).Length;
        int videoType = XgdTables.GetVideoTypeBySize(videoLen);
        // If videoType unknown (-1), try PVD path via redump-type heuristic? Fall back to size-based video type using file length directly if it matches VIDEO_LENGTH
        if (videoType < 0)
        {
            if (!quiet) Logger.LogErr($"[ERROR] Unexpected video partition size {videoLen}\n");
            return false;
        }

        int xisoType = XgdTables.GetXisoTypeFromVideo(videoType);
        long xisoLength = XgdTables.XisoLength[xisoType];
        long redumpLength = XgdTables.GetRedumpLength(videoType);
        int
            xgdType = xisoType; // XisoType maps 1:1 to XGD type for security-sector validation (Hybrid maps to 2, which follows XGD2 rule of 1 sector range)

        // Open XISO and validate
        using FileStream isoFs = new(xisoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        // Validate magic via Verify-like check (optional but preserves XboxKit IsValidXISO)
        // We'll just check header at 0x10000

        {
            Span<byte> magic = stackalloc byte[Constants.HeaderDataLength];
            bool standardHeader = TryReadAt(isoFs, Constants.HeaderOffset, magic) &&
                                  magic.SequenceEqual(Encoding.ASCII.GetBytes(Constants.HeaderData));
            if (!standardHeader)
            {
                // A rebuilt sector-0 XISO cannot be embedded verbatim: the disc
                // layout expects the descriptor at partition sector 32, and
                // sector-0 images may pack data without the 32-sector pad.
                bool sector0Header = TryReadAt(isoFs, 0, magic) &&
                                     magic.SequenceEqual(Encoding.ASCII.GetBytes(Constants.HeaderData));
                if (!quiet)
                {
                    Logger.LogErr(sector0Header
                        ? $"[ERROR] {xisoPath} is a rebuilt sector-0 XISO and cannot be embedded into a Redump image; repack it to the standard sector-32 layout first\n"
                        : $"[ERROR] Invalid XISO file: {xisoPath}\n");
                }

                return false;
            }
        }
        isoFs.Seek(0, SeekOrigin.Begin);
        long isoSize = isoFs.Length;

        using FileStream videoFs = new(videoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);

        // Determine filler vs PRNG
        FileStream? fillerFs = null;
        XboxPrng? prng = null;
        int[] securitySectors = [];

        if (!string.IsNullOrEmpty(fillerOrSeedPath) && File.Exists(fillerOrSeedPath))
        {
            long fillerLen = new FileInfo(fillerOrSeedPath).Length;
            if (fillerLen == 4 && xisoType == 0)
            {
                // Treat as seed file
                using FileStream seedFs = new(fillerOrSeedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                Span<byte> seedBuf = stackalloc byte[4];
                seedFs.ReadExactly(seedBuf);
                uint seed = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(seedBuf);
                if (!quiet) Logger.Log($"[INFO] Using seed {seed:X8} from {fillerOrSeedPath}\n");
                prng = new XboxPrng(seed);
                // Need security sectors (text sectors.txt or an SS.bin sidecar)
                string? secCandidate = !string.IsNullOrEmpty(securitySectorsPath)
                    ? securitySectorsPath
                    : FindDefaultSecuritySectorsFile(xisoPath, quiet);
                if (secCandidate != null)
                {
                    securitySectors = ParseSecuritySectorsFile(secCandidate, redumpLength, xgdType, quiet);
                }

                if (securitySectors.Length == 0)
                {
                    if (playable && options.AllowMissingSecuritySectors)
                    {
                        if (!quiet)
                        {
                            Logger.Log(
                                "[WARNING] Playable/lossy rebuild: seed requires security-sector ranges but sectors.txt is missing; zero-filling gaps\n");
                        }

                        prng = null;
                    }
                    else
                    {
                        Logger.LogErr(
                            "[ERROR] To rebuild from an initial seed, a list of security sector ranges is needed in sectors.txt\n");
                        return false;
                    }
                }
            }
            else if (fillerLen > 4)
            {
                fillerFs = new FileStream(fillerOrSeedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                if (!quiet) Logger.Log($"[INFO] Using filler {fillerOrSeedPath} ({fillerLen} bytes)\n");
                // If filler is trimmed (excludes security sectors), need sectors.txt too
                long expectedFiller = GetExpectedFillerSize(isoFs, xisoLength, quiet);
                // Rewind isoFS after helper moved it
                isoFs.Seek(0, SeekOrigin.Begin);
                if (fillerLen < expectedFiller)
                {
                    string? secPath = !string.IsNullOrEmpty(securitySectorsPath)
                        ? securitySectorsPath
                        : FindDefaultSecuritySectorsFile(xisoPath, quiet);
                    if (secPath != null)
                        securitySectors = ParseSecuritySectorsFile(secPath, redumpLength, xgdType, quiet);
                    if (securitySectors.Length == 0)
                    {
                        if (playable && options.AllowMissingSecuritySectors)
                        {
                            if (!quiet)
                            {
                                Logger.Log(
                                    "[WARNING] Playable/lossy rebuild: trimmed filler needs security-sector ranges but sectors.txt is missing; zero-filling gaps\n");
                            }

                            fillerFs.Dispose();
                            fillerFs = null;
                        }
                        else
                        {
                            Logger.LogErr("[ERROR] Filler file excludes security sectors but sectors.txt missing\n");
                            fillerFs.Dispose();
                            return false;
                        }
                    }
                }
            }
        }
        else
        {
            if (playable)
            {
                if (!quiet)
                {
                    Logger.Log(
                        "[WARNING] Playable/lossy rebuild: no filler/seed provided; zero-filling missing game-partition gaps (output will not match Redump hashes)\n");
                }
            }
            else if (isoSize < xisoLength)
            {
                Logger.LogErr(
                    "[ERROR] Strict archival rebuild requires filler/seed for a trimmed XISO; use --allow-missing-filler/--rebuild-mode playable for a lossy playable image\n");
                return false;
            }
            else if (isoSize != xisoLength && !quiet)
            {
                Logger.Log(
                    "[INFO] No filler data provided, using XISO only (may not match Redump if gaps were filler)\n");
            }
        }

        FileStream? updateFs = null;
        if (!string.IsNullOrEmpty(updatePath) && File.Exists(updatePath))
        {
            updateFs = new FileStream(updatePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            if (!quiet) Logger.Log($"[INFO] Using system update {updatePath} ({updateFs.Length} bytes)\n");
        }

        using FileStream redumpFs = new(outputRedumpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        bool result;
        try
        {
            if (playable)
            {
                SparseFile.TryEnable(redumpFs);
                SparseFile.Prepare(redumpFs, redumpLength);
            }

            result = RebuildRedumpInternal(isoFs, redumpFs, videoFs, fillerFs, updateFs, prng, securitySectors,
                videoType, quiet, cancellationToken, playable);
        }
        finally
        {
            fillerFs?.Dispose();
            updateFs?.Dispose();
        }

        return result;
    }

    /// <summary>
    /// Finds the default security-sector sidecar for <paramref name="xisoPath"/>
    /// using <see cref="XisoSidecars"/>: sibling/working-directory
    /// <c>sectors.txt</c> first, then a validated sibling <c>SS.bin</c> /
    /// <c>SS_*.bin</c> / <c>*.ss</c> security-sector file. Ambiguous sibling
    /// sets are reported and left unselected so the caller asks for an explicit
    /// path instead of guessing.
    /// </summary>
    private static string? FindDefaultSecuritySectorsFile(string xisoPath, bool quiet)
    {
        XisoSidecarDiscovery discovery = XisoSidecars.Discover(xisoPath, includeCurrentDirectory: true);
        if (!quiet)
        {
            foreach (string warning in discovery.Warnings)
                Logger.LogErr($"[WARNING] {warning}\n");
            foreach (string ambiguity in discovery.Ambiguities)
                Logger.LogErr($"[WARNING] {ambiguity}\n");
        }

        return !string.IsNullOrEmpty(discovery.SectorsTxtPath)
            ? discovery.SectorsTxtPath
            : discovery.SecuritySectorPath;
    }

    /// <summary>
    /// Parses a <c>sectors.txt</c> sidecar or a 2048-byte SS security-sector file
    /// (<c>SS.bin</c>/<c>SS_*.bin</c>/<c>*.ss</c>), deriving <c>sectors.txt</c>
    /// ranges from the latter and validating them through <see cref="SecuritySectors"/>.
    /// </summary>
    private static int[] ParseSecuritySectorsFile(string path, long redumpLength, int xgdType, bool quiet)
    {
        if (File.Exists(path))
        {
            long length = new FileInfo(path).Length;
            string ext = Path.GetExtension(path);
            bool looksLikeSs = length >= Constants.SectorSize && length <= 4096 &&
                               (ext.Equals(".bin", StringComparison.OrdinalIgnoreCase) ||
                                ext.Equals(".ss", StringComparison.OrdinalIgnoreCase));
            if (looksLikeSs)
            {
                try
                {
                    SecuritySectorInfo info = XisoSecuritySector.ParseFile(path);
                    foreach (string warning in info.Warnings)
                        Logger.LogErr($"[WARNING] SS {Path.GetFileName(path)}: {warning}\n");
                    if (!info.IsValid)
                    {
                        Logger.LogErr(
                            $"[ERROR] Invalid SS sidecar {path}: not a recognized XGD1/XGD2/XGD3 security sector; " +
                            "pass a valid SS.bin/SS_*.bin or sectors.txt\n");
                        return [];
                    }

                    if (info.SecuritySectorRanges.Count == 0)
                    {
                        Logger.LogErr($"[ERROR] SS sidecar {path} contains no security-sector ranges\n");
                        return [];
                    }

                    string text = info.ToSectorsTxt();
                    int[]? ranges = SecuritySectors.ParseLines(
                        text.Split('\n', StringSplitOptions.RemoveEmptyEntries),
                        redumpLength, xgdType, quiet);
                    if (ranges is { Length: > 0 })
                    {
                        if (!quiet)
                        {
                            Logger.Log(
                                $"[INFO] Derived security sector ranges from SS sidecar {path}\n");
                        }

                        return ranges;
                    }

                    return [];
                }
                catch (InvalidDataException ex)
                {
                    Logger.LogErr($"[ERROR] Invalid SS sidecar {path}: {ex.Message}\n");
                    return [];
                }
                catch (IOException ex)
                {
                    Logger.LogErr($"[ERROR] Could not read SS sidecar {path}: {ex.Message}\n");
                    return [];
                }
            }
        }

        return SecuritySectors.ParseFile(path, redumpLength, xgdType, quiet) ?? [];
    }

    private static long GetExpectedFillerSize(Stream isoFs, long xisoLength, bool quiet)
    {
        (List<(uint Start, uint End)> sys, List<(uint Start, uint End)> file) =
            XisoRanges.GetXisoRanges(isoFs, 0, quiet);
        List<(uint Start, uint End)> all = XisoRanges.MergeRanges(sys, file);
        long validBytes = 0;
        foreach ((uint s, uint e) in all) validBytes += (e - s + 1) * SectorSize;
        return xisoLength - validBytes;
    }

    private static bool RebuildRedumpInternal(
        Stream isoFs, Stream redumpFs, Stream videoFs,
        Stream? fillerFs, Stream? updateFs, XboxPrng? prng,
        int[] securitySectors, int videoType, bool quiet, CancellationToken ct, bool playable)
    {
        ct.ThrowIfCancellationRequested();

        int xisoType = XgdTables.GetXisoTypeFromVideo(videoType);
        long xisoLength = XgdTables.XisoLength[xisoType];
        long xisoOffset = XgdTables.XisoOffset[xisoType];
        long redumpLength = XgdTables.GetRedumpLength(videoType);
        long l0Length = XgdTables.VideoL0Length[videoType];
        long l1Length = XgdTables.VideoL1Length[videoType];

        // Write L0
        if (!WriteBytes(videoFs, redumpFs, 0, l0Length)) return false;

        long l0Padding = xisoOffset - l0Length;
        if (l0Padding < 0) return false;
        if (playable)
            redumpFs.Seek(l0Padding, SeekOrigin.Current);
        else
            WriteZeroes(redumpFs, -1, l0Padding);

        // Game partition
        long isoSize = isoFs.Length;
        isoFs.Seek(0, SeekOrigin.Begin);
        bool writeFiller = fillerFs != null || prng != null;

        if (!writeFiller)
        {
            if (playable)
            {
                long copyBytes = Math.Min(isoSize, xisoLength);
                if (!WriteBytes(isoFs, redumpFs, -1, copyBytes)) return false;
                if (isoSize > xisoLength && !quiet)
                {
                    Logger.Log(
                        $"[WARNING] Playable rebuild: discarding {isoSize - xisoLength} extra XISO bytes beyond the game partition\n");
                }

                long missingBytes = xisoLength - copyBytes;
                if (missingBytes > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (redumpFs.Position + missingBytes > redumpFs.Length)
                        redumpFs.SetLength(redumpFs.Position + missingBytes);
                    redumpFs.Seek(missingBytes, SeekOrigin.Current);
                }
            }
            else
            {
                if (!quiet) Logger.Log("[INFO] No filler data provided, using XISO only\n");
                if (!WriteBytes(isoFs, redumpFs, -1, isoSize)) return false;
            }
        }
        else
        {
            (List<(uint Start, uint End)> sysRanges, List<(uint Start, uint End)> fileRanges) =
                XisoRanges.GetXisoRanges(isoFs, 0, quiet);
            List<(uint Start, uint End)> ranges = XisoRanges.MergeRanges(sysRanges, fileRanges);
            if (!quiet)
            {
                foreach ((uint start, uint end) in ranges)
                    Logger.Log($"[INFO] XISO File Extent: {start}-{end}\n");
            }

            long xisoOffsetSector = xisoOffset / SectorSize;
            long currentByte = 0;
            isoFs.Seek(0, SeekOrigin.Begin);
            while (currentByte < xisoLength)
            {
                ct.ThrowIfCancellationRequested();
                long currentSector = (currentByte + SectorSize - 1) / SectorSize;
                long xisoBytes = 0;
                long fillerBytes = 0;

                // Security sector wipe pass
                if (prng != null || fillerFs != null)
                {
                    bool wiped = false;
                    for (int i = 0; i < securitySectors.Length; i++)
                    {
                        if (currentSector + xisoOffsetSector == securitySectors[i])
                        {
                            if (!quiet)
                            {
                                Logger.Log(
                                    $"[INFO] Wiping security sectors {securitySectors[i]}-{securitySectors[i] + 4095}\n");
                            }

                            const long secBytes = 4096 * SectorSize;
                            WriteZeroes(redumpFs, -1, secBytes);
                            prng?.SimulateSectors(secBytes / SectorSize);
                            currentByte += secBytes;
                            isoFs.Seek(secBytes, SeekOrigin.Current);
                            wiped = true;
                            break;
                        }
                    }

                    if (wiped) continue;
                }

                if (ranges.Count > 0 && currentSector > ranges[^1].End)
                {
                    fillerBytes = xisoLength - currentByte;
                }
                else
                {
                    for (int i = 0; i < ranges.Count; i++)
                    {
                        if (currentSector >= ranges[i].Start && currentSector <= ranges[i].End)
                        {
                            xisoBytes = ((ranges[i].End + 1) * SectorSize) - currentByte;
                            break;
                        }
                        else if (currentSector < ranges[i].Start && (i == 0 || currentSector > ranges[i - 1].End))
                        {
                            fillerBytes = (ranges[i].Start * SectorSize) - currentByte;
                            break;
                        }
                    }
                }

                if (prng != null || fillerFs != null)
                {
                    for (int i = 0; i < securitySectors.Length; i++)
                    {
                        if (currentSector + xisoOffsetSector < securitySectors[i] + 4095)
                        {
                            if (currentSector + xisoOffsetSector + (fillerBytes / SectorSize) >= securitySectors[i])
                            {
                                fillerBytes = (securitySectors[i] - currentSector - xisoOffsetSector) * SectorSize;
                                break;
                            }
                            else if (currentSector + xisoOffsetSector + (xisoBytes / SectorSize) >= securitySectors[i])
                            {
                                xisoBytes = (securitySectors[i] - currentSector - xisoOffsetSector) * SectorSize;
                                break;
                            }
                        }
                    }
                }

                if (fillerBytes > 0)
                {
                    if (fillerBytes % SectorSize != 0) return false;
                    if (prng != null)
                        prng.WriteSectors(redumpFs, fillerBytes / SectorSize);
                    else if (fillerFs != null && !WriteBytes(fillerFs, redumpFs, -1, fillerBytes))
                        return false;
                    currentByte += fillerBytes;
                    isoFs.Seek(fillerBytes, SeekOrigin.Current);
                }
                else
                {
                    long bytesToWrite = xisoBytes > 0 ? xisoBytes : xisoLength - currentByte;
                    if (!WriteBytes(isoFs, redumpFs, -1, bytesToWrite)) return false;
                    currentByte += bytesToWrite;
                }
            }

            if (currentByte != xisoLength) return false;
        }

        // L1 padding
        long l1Padding = redumpLength - l1Length - (xisoOffset + xisoLength);
        if (playable)
            redumpFs.Seek(l1Padding, SeekOrigin.Current);
        else
            WriteZeroes(redumpFs, -1, l1Padding);

        // L1
        return WriteSplitL1(videoFs, redumpFs, l0Length, l1Length, updateFs);
    }

    private static bool WritePlayableGameOnly(string xisoPath, string outputRedumpPath, bool quiet,
        CancellationToken cancellationToken)
    {
        using FileStream isoFs = new(xisoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        using FileStream outFs = new(outputRedumpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        return WritePlayableGameOnly(isoFs, outFs, quiet, cancellationToken);
    }

    private static bool WritePlayableGameOnly(Stream isoFs, Stream outFs, bool quiet,
        CancellationToken cancellationToken)
    {
        if (!XisoReader.TryFindHeaderBase(isoFs, 0, out _))
        {
            if (!quiet) Logger.LogErr("[ERROR] Invalid XISO stream\n");
            return false;
        }

        if (!quiet)
        {
            Logger.Log(
                "[WARNING] Playable rebuild: no video partition; writing the game-partition XISO only (not a Redump-shaped image)\n");
        }

        isoFs.Seek(0, SeekOrigin.Begin);
        try
        {
            outFs.SetLength(0);
        }
        catch (NotSupportedException)
        {
            // Non-resizable destination writes from offset 0.
        }

        outFs.Seek(0, SeekOrigin.Begin);
        byte[] buffer = new byte[64 * Constants.SectorSize];
        long remaining = isoFs.Length;
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = isoFs.Read(buffer, 0, toRead);
            if (read <= 0) break;
            outFs.Write(buffer, 0, read);
            remaining -= read;
        }

        outFs.Flush();
        return remaining == 0;
    }

    // -----------------------------------------------------------------------
    // Rebuild from .zar sidecar — the archive stands in for the <xiso> component.
    // -----------------------------------------------------------------------

    /// <summary>
    /// Extracts a <c>.zar</c> sidecar to a scratch directory and returns a usable XISO path:
    /// a single embedded XISO image is used verbatim, otherwise the archived file tree is
    /// repacked via <c>XisoWriter.PackFromDirectory</c>. Returns null (already logged) when
    /// the archive is invalid, empty, or cannot be repacked. Throws
    /// <see cref="FileNotFoundException"/> for a missing path, like a missing XISO.
    /// </summary>
    /// <param name="zarPath">Path to the <c>.zar</c> sidecar.</param>
    /// <param name="quiet">Suppress info output.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="scratchDir">Scratch directory holding the materialized files; caller deletes it.</param>
    private static string? MaterializeZarXiso(string zarPath, bool quiet, CancellationToken cancellationToken,
        out string? scratchDir)
    {
        scratchDir = null;
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(zarPath))
            throw new FileNotFoundException($"XISO/ZAR input not found: {zarPath}", zarPath);

        using ZArchiveReader? reader = ZArchiveReader.TryOpen(zarPath);
        if (reader == null)
        {
            if (!quiet) Logger.LogErr($"[ERROR] Not a valid ZArchive: {zarPath}\n");
            return null;
        }

        scratchDir = Path.Combine(Path.GetTempPath(), $"XISOSharp_zar_{Guid.NewGuid():N}");
        string filesDir = Path.Combine(scratchDir, "files");
        Directory.CreateDirectory(filesDir);
        try
        {
            List<string> files = ExtractZarTree(reader, filesDir, cancellationToken);
            if (files.Count == 0)
            {
                if (!quiet) Logger.LogErr($"[ERROR] ZArchive contains no files: {zarPath}\n");
                return null;
            }

            // Single-file archives holding an XISO image are used verbatim,
            // so a byte-identical rebuild stays possible.
            if (files.Count == 1 && HasXisoMagic(Path.Combine(filesDir, files[0])))
            {
                if (!quiet) Logger.Log($"[INFO] Using XISO image '{files[0]}' from {zarPath}\n");
                return Path.Combine(filesDir, files[0]);
            }

            if (!quiet)
                Logger.Log($"[INFO] Repacking {files.Count} files from {zarPath} into a temporary XISO\n");
            string tempXiso = Path.Combine(scratchDir, "game.xiso");
            if (XisoWriter.PackFromDirectory(filesDir, tempXiso, cancellationToken: cancellationToken) != 0)
            {
                if (!quiet) Logger.LogErr($"[ERROR] Failed repacking ZArchive contents into an XISO: {zarPath}\n");
                return null;
            }

            return tempXiso;
        }
        catch
        {
            DeleteScratchDir(scratchDir, quiet: true);
            scratchDir = null;
            throw;
        }
    }

    private static List<string> ExtractZarTree(ZArchiveReader reader, string outputDir,
        CancellationToken cancellationToken) =>
        // Shared engine: same walk, same files, same errors as before.
        ZArchiveSharp.Pipeline.ZarPackEngine
            .ExtractOpen(reader, outputDir, outputDir, null, null, cancellationToken).ToList();

    private static bool HasXisoMagic(string path)
    {
        try
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
            // Accepts the standard sector-32 descriptor and the rebuilt sector-0 layout.
            return XisoReader.TryFindHeaderBase(fs, 0, out _);
        }
        catch
        {
            return false;
        }
    }

    private static void DeleteScratchDir(string? scratchDir, bool quiet)
    {
        if (string.IsNullOrEmpty(scratchDir)) return;
        try
        {
            if (Directory.Exists(scratchDir)) Directory.Delete(scratchDir, true);
        }
        catch (Exception ex)
        {
            if (!quiet) Logger.Log($"[INFO] Could not remove temp directory {scratchDir}: {ex.Message}\n");
        }
    }

    /// <summary>
    /// Tries to rebuild a Redump ISO by inferring video, filler, and update paths from additional files.
    /// </summary>
    /// <param name="additionalFiles">Candidate component files (video, filler, update).</param>
    /// <param name="xisoPath">Game partition XISO path, or a <c>.zar</c> sidecar (see <see cref="RebuildRedump(string,string,string?,string?,string,string?,bool,CancellationToken, XisoLogOptions?)"/>).</param>
    /// <param name="outputRedumpPath">Destination Redump ISO path.</param>
    /// <param name="quiet">When <c>true</c>, suppresses logging.</param>
    /// <returns><c>true</c> on success; otherwise <c>false</c>.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static bool TryRebuildFromArgs(string[] additionalFiles, string xisoPath, string outputRedumpPath,
        bool quiet = false, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        // Attempt to infer video/filler/seed/update among additionalFiles by size/extension
        string? video = null, filler = null, update = null;
        foreach (string f in additionalFiles)
        {
            if (!File.Exists(f)) continue;
            long sz = new FileInfo(f).Length;
            string name = Path.GetFileName(f);
            if (video == null && (f.EndsWith(".video.iso", StringComparison.OrdinalIgnoreCase) ||
                                  XgdTables.GetVideoTypeBySize(sz) >= 0))
            {
                video = f;
            }
            else if (update == null && name.StartsWith("su20076000_00000000", StringComparison.OrdinalIgnoreCase))
            {
                update = f;
            }
            else if (filler == null && (f.EndsWith(".filler", StringComparison.OrdinalIgnoreCase) ||
                                        f.EndsWith(".seed", StringComparison.OrdinalIgnoreCase) ||
                                        f.EndsWith(".rc4", StringComparison.OrdinalIgnoreCase) || sz == 4))
            {
                filler = f;
            }
        }

        if (video == null)
        {
            if (!quiet) Logger.LogErr("[ERROR] No video partition file provided for rebuild\n");
            return false;
        }

        return RebuildRedump(xisoPath, video, filler, update, outputRedumpPath, null, quiet, log: log);
    }
}
