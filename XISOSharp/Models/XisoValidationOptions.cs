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
}
