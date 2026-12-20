using System.Diagnostics.CodeAnalysis;
using XISOSharp.Logging;
using ZArchiveSharp;
using ZArchiveSharp.Pipeline;

namespace XISOSharp.Models;

/// <summary>
/// Options for direct conversion pipelines in <see cref="XisoConverter"/>.
/// </summary>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
    Justification = "Public options: callers initialize these properties; the converter reads them.")]
public sealed record XisoConversionOptions
{
    /// <summary>
    /// Optional number of 2048-byte source sectors before the XISO filesystem
    /// (Redump/XGD video partition). <c>null</c> keeps automatic header probing;
    /// a value validates/applies the explicit offset during rewrite.
    /// </summary>
    public int? SkipSectors { get; init; }

    /// <summary>
    /// Optional number of empty 2048-byte sectors to write before the output
    /// filesystem. Applies to plain ISO output and intermediate ISO bytes for
    /// CISO/CCI; ZArchive output cannot represent prepended sectors.
    /// </summary>
    public int? PrependSectors { get; init; }

    /// <summary>
    /// When <c>true</c>, exclude <c>$SystemUpdate</c> directories and their
    /// subtrees from the converted tree.
    /// </summary>
    public bool RemoveSystemUpdate { get; init; }

    /// <summary>
    /// Optional fixed volume-descriptor FILETIME written when the conversion
    /// repacks or rewrites the filesystem (<c>0</c> is deterministic).
    /// </summary>
    public ulong? FileTime { get; init; }

    /// <summary>
    /// When <c>true</c>, preserve source dirent attribute bits when a rewrite is
    /// required; otherwise rewrite uses the extract-xiso parity defaults.
    /// </summary>
    public bool PreserveAttributes { get; init; }

    /// <summary>CISO compression level (<c>0..9</c>, default <c>6</c>).</summary>
    public int CisoLevel { get; init; } = 6;

    /// <summary>
    /// CISO payload version: <see cref="CisoWriter.VersionLz4"/> (default) or
    /// <see cref="CisoWriter.VersionDeflate"/>.
    /// </summary>
    public byte CisoVersion { get; init; } = CisoWriter.VersionLz4;

    /// <summary>CCI compression level (<c>0..12</c>, default <c>9</c>).</summary>
    public int CciLevel { get; init; } = 9;

    /// <summary>CISO/CCI sector-compression worker count (<c>1..64</c>, default <c>1</c>).</summary>
    public int Jobs { get; init; } = 1;

    /// <summary>Optional zstd block compressor for ZArchive output.</summary>
    public IZarBlockCompressor? ZarCompressor { get; init; }

    /// <summary>When <c>true</c>, suppress informational conversion/pack logs.</summary>
    public bool Quiet { get; init; }

    /// <summary>Optional structured progress channel for rewrite/pack/compression stages.</summary>
    public IProgress<ProgressInfo>? Progress { get; init; }

    /// <summary>Optional ZArchive pack progress channel.</summary>
    public IProgress<ZarProgress>? ZarProgress { get; init; }

    /// <summary>Optional cancellation token checked throughout the pipeline.</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>Optional per-operation log scope (sink and policy overrides).</summary>
    public XisoLogOptions? Log { get; init; }
}
