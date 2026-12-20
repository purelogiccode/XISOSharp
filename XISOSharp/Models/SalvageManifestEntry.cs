using System.Diagnostics.CodeAnalysis;

namespace XISOSharp.Models;

/// <summary>
/// One skipped or corrupt entry recorded by <see cref="XISOSharp.XisoSalvager"/>.
/// Carries the source metadata that was readable even when the entry's bytes
/// could not be carried into the rebuilt image.
/// </summary>
/// <param name="Path">Image-internal path of the entry or affected subtree.</param>
/// <param name="Kind">Structured issue category.</param>
/// <param name="Reason">Human-readable reason matching the corresponding <see cref="SalvageResult.Skipped"/> line.</param>
/// <param name="Sector">Source start sector when the entry header was readable.</param>
/// <param name="Size">Declared entry size in bytes when readable.</param>
/// <param name="Attributes">Masked source attribute byte when readable.</param>
/// <param name="AvailableBytes">Byte count actually present before end-of-image for a truncated entry, when known.</param>
/// <param name="Offset">Directory-table byte offset when the issue concerns a table entry.</param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public salvage manifest payload: consumers and CLI JSON render every field; the library only builds it.")]
public record SalvageManifestEntry(
    string Path,
    SalvageIssueKind Kind,
    string Reason,
    long? Sector = null,
    long? Size = null,
    byte? Attributes = null,
    long? AvailableBytes = null,
    long? Offset = null)
{
    /// <summary>Stable kebab-case category name for machine-readable reports.</summary>
    public string Category => Kind switch
    {
        SalvageIssueKind.Truncated => "truncated",
        SalvageIssueKind.OutOfBounds => "out-of-bounds",
        SalvageIssueKind.DepthLimit => "depth-limit",
        SalvageIssueKind.EntryLimit => "entry-limit",
        SalvageIssueKind.Cycle => "cycle",
        SalvageIssueKind.SeparatorCollision => "separator-collision",
        SalvageIssueKind.DuplicateName => "duplicate",
        SalvageIssueKind.InvalidName => "invalid-name",
        SalvageIssueKind.IoError => "io-error",
        _ => "structural",
    };

    /// <summary>Alias for <see cref="Reason"/> for consumers expecting a message field.</summary>
    public string Message => Reason;
}
