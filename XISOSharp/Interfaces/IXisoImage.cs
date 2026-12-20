using System.Security.Cryptography;
using XISOSharp.Models;

namespace XISOSharp.Interfaces;

/// <summary>
/// Unified read-only navigation and file-access contract across XISO sector
/// images, containers (CISO/CCI/split/GOD), ZArchive trees and STFS packages.
/// </summary>
public interface IXisoExplorer : IDisposable
{
    /// <summary>Source path or label supplied when the image was opened.</summary>
    string SourcePath { get; }

    /// <summary>Detected source format.</summary>
    XisoImageFormat Format { get; }

    /// <summary>
    /// Probed XISO volume descriptor, or <c>null</c> for formats without one
    /// (STFS packages).
    /// </summary>
    VolumeInfo? Volume { get; }

    /// <summary>Logical length in bytes (or package length for STFS).</summary>
    long Length { get; }

    /// <summary>Lists the direct children of a directory (root when omitted).</summary>
    IReadOnlyList<ExplorerNode> List(string internalPath = "/");

    /// <summary>Lists the direct children of a directory (alias for <see cref="List"/>).</summary>
    IReadOnlyList<ExplorerNode> ListChildren(string internalPath);

    /// <summary>Lists every descendant recursively, sorted by path.</summary>
    IReadOnlyList<ExplorerNode> ListFlat(string internalPath = "/");

    /// <summary>Returns the node for an exact path, or <c>null</c> when missing.</summary>
    ExplorerNode? GetNode(string internalPath);

    /// <summary>Non-throwing path lookup variant of <see cref="GetNode"/>.</summary>
    bool TryGetNode(string internalPath, out ExplorerNode? node);

    /// <summary>Opens a bounded read-only stream over a file.</summary>
    Stream OpenReadStream(string internalPath);

    /// <summary>Non-throwing file-stream lookup; <c>false</c> for missing paths or directories.</summary>
    bool TryOpenReadStream(string internalPath, out Stream? stream);

    /// <summary>Reads an entire file into memory.</summary>
    byte[] ReadFile(string internalPath);

    /// <summary>Reads a bounded byte range of a file into a caller buffer.</summary>
    int ReadFile(string internalPath, Span<byte> buffer, long fileOffset);

    /// <summary>Copies a file or directory out of the image.</summary>
    void CopyOut(string internalPath, string destinationPath, UnpackOptions? options = null,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null);

    /// <summary>Computes a single-file digest as uppercase hex, or <c>null</c> when missing.</summary>
    string? ComputeHashHex(string internalPath, HashAlgorithmName algorithm);

    /// <summary>Parses an XBE executable, or <c>null</c> when absent/not XBE.</summary>
    XbeInfo? GetXbeInfo(string internalPath);

    /// <summary>Parses an XEX2 executable, or <c>null</c> when absent/not XEX2.</summary>
    XexInfo? GetXexInfo(string internalPath);
}

/// <summary>
/// Open-once image facade contract: an <see cref="IXisoExplorer"/> plus title
/// metadata, extraction, validation and full-image hashing where applicable.
/// </summary>
public interface IXisoImage : IXisoExplorer
{
    /// <summary>Whether the image carries the extract-xiso optimized tag.</summary>
    bool IsOptimized { get; }

    /// <summary>Resolves title metadata, or <c>null</c> when no supported executable is present.</summary>
    TitleInfo? GetTitleInfo();

    /// <summary>Extracts the whole image/tree to a host directory; returns 0 on success.</summary>
    int Extract(string outputDirectory, UnpackOptions? options = null,
        IProgress<ProgressInfo>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Computes full logical-image hashes for sector images/containers/ZAR, or
    /// <c>null</c> for formats that are not sector images (STFS packages).
    /// </summary>
    XisoImageHashResult? ComputeImageHash(CancellationToken cancellationToken = default);

    /// <summary>Performs the format's integrity audit.</summary>
    AuditResult? Validate();
}
