namespace XISOSharp.Models;

/// <summary>
/// Options for <see cref="XISOSharp.XisoValidator.ValidateConversion(string,string,XisoValidationOptions)"/>.
/// </summary>
public sealed record XisoValidationOptions
{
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
    /// When <c>true</c>, a source directory is expected to omit
    /// <c>**/$SystemUpdate/**</c> entries (matching the create-time <c>-s</c> flag).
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
