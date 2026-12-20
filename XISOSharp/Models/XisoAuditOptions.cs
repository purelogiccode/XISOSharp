using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using XISOSharp.Logging;

namespace XISOSharp.Models;

/// <summary>
/// Options for <see cref="XisoReader.AuditXiso(string, XisoAuditOptions)"/> and
/// its block-device overload.
/// </summary>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
    Justification = "Public options: callers initialize and the reader consumes these properties.")]
public sealed record XisoAuditOptions
{
    /// <summary>
    /// Whether a missing optimized tag is an audit issue (default <c>true</c>).
    /// When <c>false</c>, raw/unconverted images audit as valid and
    /// <see cref="AuditResult.IsOptimized"/> reports the tag state.
    /// </summary>
    public bool RequireOptimizedTag { get; init; } = true;

    /// <summary>
    /// When <c>true</c>, reads every file extent end-to-end, reports short or
    /// unreadable extents, computes per-file hashes with
    /// <see cref="HashAlgorithm"/>, and checks file/directory sector extents for
    /// overlaps. Populates <see cref="AuditResult.DataVerified"/>,
    /// <see cref="AuditResult.BytesChecked"/> and <see cref="AuditResult.FileHashes"/>.
    /// </summary>
    public bool VerifyData { get; init; }

    /// <summary>
    /// Hash algorithm used when <see cref="VerifyData"/> is enabled. Supported
    /// values are <see cref="HashAlgorithmName.SHA1"/>,
    /// <see cref="HashAlgorithmName.SHA256"/> (default) and
    /// <see cref="HashAlgorithmName.MD5"/>.
    /// </summary>
    public HashAlgorithmName HashAlgorithm { get; init; } = HashAlgorithmName.SHA256;

    /// <summary>Optional progress channel for data verification.</summary>
    public IProgress<ProgressInfo>? Progress { get; init; }

    /// <summary>Cancellation token for the audit and data verification pass.</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>Optional per-operation log sink and policy overrides for the audit pass.</summary>
    public XisoLogOptions? Log { get; init; }
}
