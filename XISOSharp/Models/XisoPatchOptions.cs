using System.Diagnostics.CodeAnalysis;
using XISOSharp.Logging;

namespace XISOSharp.Models;

/// <summary>
/// Options for in-place XISO patching and copy-in operations
/// (<see cref="XisoPatcher.CopyIntoImage(string,string,string,XisoPatchOptions)"/>
/// and <see cref="XisoReader.CopyIn(string,string,string,XisoPatchOptions)"/>).
/// </summary>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
    Justification = "Public options: callers initialize these properties; the patcher reads them.")]
public sealed record XisoPatchOptions
{
    /// <summary>
    /// Write a <c>.old</c> backup of the pre-patch image first. Defaults to
    /// <c>true</c>; an existing backup is preserved, never overwritten.
    /// </summary>
    public bool CreateBackup { get; init; } = true;

    /// <summary>
    /// When <c>true</c>, append sectors to the image when the data or rebuilt
    /// directory tables do not fit the existing free ranges, and update the
    /// volume descriptor total-sector fields. Defaults to <c>false</c> (the
    /// historical fixed-size behavior).
    /// </summary>
    public bool AllowGrow { get; init; }

    /// <summary>
    /// Validate paths, conflicts, space requirements and table rebuilds without
    /// writing any bytes or creating a backup. Defaults to <c>false</c>.
    /// </summary>
    public bool DryRun { get; init; }

    /// <summary>
    /// How host component names copied into the image are resolved (warn,
    /// sanitize or auto-rename). Defaults to <see cref="CreateNamePolicy.Warn"/>.
    /// </summary>
    public CreateNamePolicy NamePolicy { get; init; } = CreateNamePolicy.Warn;

    /// <summary>
    /// How host component names and the host-supplied target path are encoded
    /// into XDVDFS bytes. Defaults to <see cref="XisoNameCharset.Latin1"/>;
    /// <see cref="XisoNameCharset.Cp1252"/> also accepts printable Windows-1252
    /// characters such as the euro sign and smart quotes.
    /// </summary>
    public XisoNameCharset NameCharset { get; init; } = XisoNameCharset.Latin1;

    /// <summary>
    /// How host filesystem links in a copied directory are treated. Defaults to
    /// <see cref="SymlinkMode.Follow"/> (file links are followed, directory links
    /// are skipped with a warning).
    /// </summary>
    public SymlinkMode SymlinkMode { get; init; } = SymlinkMode.Follow;

    /// <summary>Optional cancellation token checked during planning and writes.</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>Optional structured progress channel for copied files and completed patch.</summary>
    public IProgress<ProgressInfo>? Progress { get; init; }

    /// <summary>
    /// Optional per-operation log scope (sink and policy flags such as
    /// <see cref="XisoLogOptions.MediaEnable"/> or
    /// <see cref="XisoLogOptions.RemoveSystemUpdate"/>).
    /// </summary>
    public XisoLogOptions? Log { get; init; }
}
