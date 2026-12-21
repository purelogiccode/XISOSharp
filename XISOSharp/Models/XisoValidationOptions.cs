using XISOSharp.Logging;

namespace XISOSharp.Models;

/// <summary>
/// Options for <see cref="XISOSharp.XisoValidator.ValidateConversion(string,string,XisoValidationOptions)"/>.
/// </summary>
public sealed record XisoValidationOptions
{
    /// <summary>
    /// Optional per-operation log sink and policy overrides (including
    /// <see cref="XisoLogOptions.MediaEnable"/>) for the validation pass.
    /// </summary>
    public XisoLogOptions? Log { get; init; }

    /// <summary>
    /// When <c>true</c>, also compare per-file SHA-256 checksums. Without it only
    /// file counts, paths and sizes are compared.
    /// </summary>
    public bool VerifyChecksums { get; init; }

    /// <summary>
    /// Optional glob patterns applied to a source directory (relative paths with
    /// <c>/</c> separators, matching the create-time <c>-X</c> patterns).
    /// </summary>
    public IReadOnlyList<string>? ExcludePatterns { get; init; }

    /// <summary>
    /// Optional number of 2048-byte sectors skipped before the source image's
    /// XISO filesystem (Redump/XGD video partition). <c>null</c> keeps automatic
    /// header probing.
    /// </summary>
    public int? SkipSectors { get; init; }

    /// <summary>
    /// Optional number of 2048-byte sectors skipped before the output image's
    /// XISO filesystem (for outputs produced with <c>--prepend-sectors</c>).
    /// <c>null</c> keeps automatic header probing.
    /// </summary>
    public int? OutputSkipSectors { get; init; }

    /// <summary>
    /// When <c>true</c>, a source directory or image is expected to omit
    /// <c>**/$SystemUpdate/**</c> entries (matching the create-time <c>-s</c> /
    /// <c>--remove-update</c> flag).
    /// </summary>
    public bool RemoveSystemUpdate { get; init; }

    /// <summary>
    /// Host-symlink policy applied when walking a source directory. Matches the
    /// create-time <see cref="SymlinkMode"/> behavior.
    /// </summary>
    public SymlinkMode SymlinkMode { get; init; } = SymlinkMode.Follow;

    /// <summary>
    /// Optional ordered remap rules (as used by <see cref="RemapFilesystem"/>'s
    /// <c>BuildImage</c>). When non-null, the source must be a directory and its
    /// expected image tree is derived from the remap dry-run instead of the 1:1
    /// directory tree.
    /// </summary>
    public IReadOnlyList<RemapRule>? RemapRules { get; init; }

    /// <summary>
    /// When <c>true</c>, compare entry attribute bytes (reserved bits masked) for
    /// every file and directory present on both sides. A host directory side uses
    /// the canonical writer defaults (directory <c>0x10</c>, file <c>0x20</c>).
    /// </summary>
    public bool VerifyAttributes { get; init; }

    /// <summary>
    /// When <c>true</c>, every output entry must carry the canonical deterministic
    /// XDVDFS attributes (directory <c>0x10</c>, file <c>0x20</c>) with no
    /// read-only/hidden/system/normal bits.
    /// </summary>
    public bool RequireDeterministicAttributes { get; init; }

    /// <summary>
    /// When <c>true</c>, compare the volume-descriptor FILETIME between the source
    /// and output images. Sides without a volume descriptor (host directories,
    /// ZAR, STFS) are skipped; use <see cref="ExpectedVolumeFileTime"/> to assert
    /// a specific timestamp against a single image side.
    /// </summary>
    public bool VerifyVolumeTimestamp { get; init; }

    /// <summary>
    /// Optional expected output volume-descriptor FILETIME (raw Windows FILETIME;
    /// <c>0</c> is the deterministic xdvdfs timestamp). When set, the output image
    /// must expose a valid volume descriptor with this exact raw value.
    /// </summary>
    public ulong? ExpectedVolumeFileTime { get; init; }

    /// <summary>
    /// When <c>true</c>, inspect the sector layout of each image side for
    /// overlapping file/directory-table extents.
    /// </summary>
    public bool VerifySectorLayout { get; init; }

    /// <summary>
    /// When <c>true</c>, compare the internal free-sector gaps between the
    /// source and output image sides; may be set independently of
    /// <see cref="VerifySectorLayout"/>. Leading/trailing free space outside
    /// the first/last allocated sector is ignored so a Redump image and its
    /// extracted game-partition XISO compare equal when their internal packing
    /// matches.
    /// </summary>
    public bool VerifySectorGaps { get; init; }
}
