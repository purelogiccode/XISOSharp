namespace XISOSharp.Models;

/// <summary>
/// Category of a skipped or corrupt entry recorded in
/// <see cref="SalvageResult.Manifest"/>.
/// </summary>
public enum SalvageIssueKind
{
    /// <summary>Truncated data, header, or declared size past end-of-image.</summary>
    Truncated,

    /// <summary>A sector or directory-table offset lies outside the image or table.</summary>
    OutOfBounds,

    /// <summary>A directory subtree exceeded <see cref="Constants.MaxTocDepth"/>.</summary>
    DepthLimit,

    /// <summary>A directory table exceeded <see cref="Constants.MaxTocEntriesPerTable"/>.</summary>
    EntryLimit,

    /// <summary>A directory-entry offset was revisited (cycle).</summary>
    Cycle,

    /// <summary>A sanitized name collided with another staged entry (separator collision).</summary>
    SeparatorCollision,

    /// <summary>Two entries had the same case-insensitive name.</summary>
    DuplicateName,

    /// <summary>The entry name is empty or unusable on the host filesystem.</summary>
    InvalidName,

    /// <summary>Reading or staging the entry failed with an I/O or access error.</summary>
    IoError,

    /// <summary>Structural corruption (for example an intra-table stack bound) dropped the branch.</summary>
    Structural,
}
