namespace XISOSharp.Models;

/// <summary>
/// Kind of safe, length-preserving in-place repair applied by
/// <see cref="XISOSharp.XisoRepairer"/>.
/// </summary>
public enum RepairFixKind
{
    /// <summary>Reserved or empty attribute bits were normalized.</summary>
    Attributes,

    /// <summary>A path separator or other unsafe filename character was replaced.</summary>
    Name,

    /// <summary>The optimized tag was written at the partition-relative tag offset.</summary>
    OptimizedTag,

    /// <summary>Malformed directory-table padding bytes were normalized to 0xFF.</summary>
    Padding,

    /// <summary>A zero-length empty directory entry was given its sector-sized table size.</summary>
    DirectorySize,
}
