using System.Diagnostics.CodeAnalysis;
using XISOSharp.Logging;

namespace XISOSharp.Models;

/// <summary>
/// Options for <see cref="XISOSharp.XisoRedump.RebuildRedump(string,string,string?,string?,string,string?,bool,CancellationToken,XisoRebuildOptions?, XisoLogOptions?)"/>.
/// The default (all false) preserves strict archival rebuild behavior.
/// </summary>
public sealed record XisoRebuildOptions
{
    /// <summary>
    /// Non-archival/playable mode: zero-fill missing filler and security-sector
    /// gaps when no filler/seed sidecar is available, pad trimmed XISOs to the
    /// full game partition, and emit explicit lossy warnings. The result is
    /// playable but must not be represented as Redump-matching.
    /// </summary>
    public bool AllowMissingFiller { get; init; }

    /// <summary>
    /// Playable mode may continue when a seed/filler needs security-sector
    /// ranges but <c>sectors.txt</c> or the range table is missing, falling back
    /// to zero-filled gaps with warnings.
    /// </summary>
    public bool AllowMissingSecuritySectors { get; init; }

    /// <summary>Playable mode may write the game partition without a video partition.</summary>
    public bool AllowMissingVideo { get; init; }

    /// <summary>Optional per-operation log sink and policy overrides for the rebuild pass.</summary>
    [SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
        Justification = "Public options: callers initialize this property; XisoRedump reads it.")]
    public XisoLogOptions? Log { get; init; }

    /// <summary>Canonical playable/lossy rebuild profile.</summary>
    public static XisoRebuildOptions Playable { get; } = new()
    {
        AllowMissingFiller = true,
        AllowMissingSecuritySectors = true,
        AllowMissingVideo = true,
    };
}
