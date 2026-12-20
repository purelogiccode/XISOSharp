namespace XISOSharp.Gui.Services;

/// <summary>
/// Typed description of a job the GUI can execute against the library
/// in-process. The matching CLI argv is still produced by
/// <see cref="CliCommands"/> for display and fallback.
/// </summary>
internal abstract record InProcessJob(string Title);

/// <summary>Compress an image, directory or GOD container to CISO or CCI.</summary>
/// <param name="Source">Source image, directory or GOD container.</param>
/// <param name="Output">Optional output path (derived when null).</param>
/// <param name="Cci">Whether to write CCI instead of CISO.</param>
/// <param name="Level">CISO level (0..9) or CCI level (0..12).</param>
/// <param name="CisoVersion">CISO payload version (1 or 2).</param>
/// <param name="Split">Optional split threshold text in bytes.</param>
/// <param name="Overwrite">Whether existing outputs may be overwritten.</param>
/// <param name="Jobs">Sector-compression worker count (1..64).</param>
/// <param name="Deterministic">Whether to force a zero volatile FILETIME.</param>
/// <param name="FileTime">Optional explicit volume FILETIME text.</param>
internal sealed record CompressJob(
    string Source,
    string? Output,
    bool Cci,
    int Level,
    byte CisoVersion,
    string? Split,
    bool Overwrite,
    int Jobs,
    bool Deterministic,
    string? FileTime) : InProcessJob("compress");

/// <summary>Decompress a CISO, CCI or GOD container to a plain ISO.</summary>
internal sealed record DecompressJob(
    string Source,
    string? Output,
    bool Overwrite) : InProcessJob("decompress");

/// <summary>Convert any supported source to the container implied by the output extension.</summary>
internal sealed record ConvertJob(
    string Source,
    string Output,
    bool Overwrite) : InProcessJob("convert");

/// <summary>Pack a plain image into a ZArchive with a collision policy.</summary>
internal sealed record ZarJob(
    string Source,
    string? Output,
    string? Policy) : InProcessJob("zar");

/// <summary>Split a plain ISO into FATX-friendly parts.</summary>
internal sealed record SplitJob(
    string Image,
    string? OutputBase,
    string? Size,
    bool Overwrite) : InProcessJob("split");

/// <summary>Join a split ISO part set back into one plain ISO.</summary>
internal sealed record JoinJob(
    string FirstPart,
    string? Output,
    bool Overwrite) : InProcessJob("join");

/// <summary>Create an XISO image from a source directory.</summary>
internal sealed record CreateJob(
    string Source,
    string? Name,
    IReadOnlyList<string> Excludes,
    bool SkipSystemUpdate,
    bool DisableXbePatch,
    bool StrictNames,
    bool Deterministic,
    string? SymlinkMode,
    string? Layout,
    string? FileTime,
    string? NamePolicy) : InProcessJob("create");

/// <summary>Rewrite one or more images to the optimized Redump layout.</summary>
internal sealed record RewriteJob(
    IReadOnlyList<string> Images,
    string? Output,
    string? WorkDir,
    bool DeleteOld,
    bool DisableXbePatch,
    bool Validate,
    bool ValidateChecksums,
    bool ValidateStrict,
    string? ValidateReport,
    bool Overwrite,
    bool Deterministic) : InProcessJob("rewrite");

/// <summary>Rebuild a Redump ISO from its game, video, filler/seed and update components.</summary>
internal sealed record RebuildJob(
    IReadOnlyList<string> Parts,
    string Output,
    string? SecuritySectors,
    bool Overwrite) : InProcessJob("rebuild");
