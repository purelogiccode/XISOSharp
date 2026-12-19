using System.Diagnostics.CodeAnalysis;

namespace XISOSharp.Models;

#pragma warning disable MA0048 // Related XRD metadata types are grouped intentionally.

/// <summary>
/// Options for <see cref="XISOSharp.XisoXrd.Build"/> and
/// <see cref="XISOSharp.XisoXrd.Generate"/>.
/// </summary>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
    Justification = "Public options: callers initialize these properties; the generator reads them.")]
public sealed record XisoXrdOptions
{
    /// <summary>
    /// Compute the full-image Redump/raw/cooked/video/filler CRC32/MD5/SHA-1
    /// digests. When <c>false</c>, those blocks are emitted as zeroed unknown
    /// markers and a warning is recorded. Defaults to <c>true</c>.
    /// </summary>
    public bool ComputeImageHashes { get; init; } = true;

    /// <summary>
    /// Compute per-file SHA-1 hashes in the XRD file table. Defaults to <c>true</c>.
    /// </summary>
    public bool IncludeFileHashes { get; init; } = true;

    /// <summary>Optional progress channel for per-file hashing/extraction.</summary>
    public IProgress<ProgressInfo>? Progress { get; init; }

    /// <summary>Cancellation token checked during hashing and construction.</summary>
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// One XRD image digest block: byte size plus lowercase CRC32, MD5 and SHA-1.
/// </summary>
/// <param name="Size">Logical image length in bytes.</param>
/// <param name="Crc32">8-character lowercase CRC32 hex.</param>
/// <param name="Md5">32-character lowercase MD5 hex.</param>
/// <param name="Sha1">40-character lowercase SHA-1 hex.</param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public XRD digest payload: consumers and JSON output render every field.")]
public sealed record XisoXrdImageDigest(long Size, string Crc32, string Md5, string Sha1)
{
    /// <summary>Zeroed digest used as an explicit unknown/unavailable marker.</summary>
    public static XisoXrdImageDigest Empty { get; } = new(
        0,
        new string('0', 8),
        new string('0', 32),
        new string('0', 40));
}

/// <summary>
/// One game-partition file entry in the XRD file table.
/// </summary>
/// <param name="Path">Image-internal path (diagnostic/JSON only; not stored in XRD).</param>
/// <param name="Offset">Sector offset within the XDVDFS filesystem.</param>
/// <param name="Size">File size in bytes.</param>
/// <param name="Sha1">Lowercase SHA-1 hex (or 40 zeros when hashes are disabled).</param>
public sealed record XisoXrdFileEntry(
    string Path,
    uint Offset,
    ulong Size,
    string Sha1);

/// <summary>
/// One decoded XDVDFS directory record embedded in an XRD directory descriptor.
/// </summary>
/// <param name="LeftChildOffset">Left child offset in DWORD units.</param>
/// <param name="RightChildOffset">Right child offset in DWORD units.</param>
/// <param name="ExtentOffset">Sector offset of the file/directory extent.</param>
/// <param name="ExtentSize">Extent size in bytes.</param>
/// <param name="Attributes">Raw attribute byte.</param>
/// <param name="Name">Latin-1 entry name.</param>
public sealed record XisoXrdDirectoryRecord(
    ushort LeftChildOffset,
    ushort RightChildOffset,
    uint ExtentOffset,
    uint ExtentSize,
    byte Attributes,
    string Name);

/// <summary>
/// One directory descriptor entry in the XRD metadata.
/// </summary>
/// <param name="Path">Image-internal directory path (diagnostic/JSON only).</param>
/// <param name="Offset">Sector offset of the directory table within the XDVDFS filesystem.</param>
/// <param name="Size">Directory descriptor size in bytes.</param>
/// <param name="Records">Decoded directory records.</param>
public sealed record XisoXrdDirectoryEntry(
    string Path,
    uint Offset,
    uint Size,
    IReadOnlyList<XisoXrdDirectoryRecord> Records)
{
    /// <summary>Raw, sector-padded directory table bytes written into the XRD descriptor.</summary>
    internal byte[] RawBytes { get; init; } = [];
}

/// <summary>
/// Original-Xbox XBE certificate fields stored in an XGD1 XRD file.
/// </summary>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
    Justification = "Public inspection payload: consumers and serializers read every field.")]
public sealed record XisoXrdXboxCertificate
{
    /// <summary>Certificate size field (raw).</summary>
    public uint SizeOfCertificate { get; init; }

    /// <summary>Certificate creation timestamp (raw FAT date/time DWORD).</summary>
    public uint TimeDate { get; init; }

    /// <summary>Title ID from the certificate.</summary>
    public uint TitleId { get; init; }

    /// <summary>Title name (decoded UTF-16LE).</summary>
    public string TitleName { get; init; } = string.Empty;

    /// <summary>Raw title-name field bytes (80 bytes, zero-padded).</summary>
    public byte[] TitleNameRaw { get; init; } = new byte[0x50];

    /// <summary>Alternate title IDs (16 entries).</summary>
    public uint[] AlternativeTitleIds { get; init; } = new uint[16];

    /// <summary>Allowed media bitmask.</summary>
    public uint AllowedMedia { get; init; }

    /// <summary>Game-region bitmask.</summary>
    public uint GameRegion { get; init; }

    /// <summary>Game-ratings bitmask.</summary>
    public uint GameRatings { get; init; }

    /// <summary>Disc number.</summary>
    public uint DiskNumber { get; init; }

    /// <summary>Certificate version.</summary>
    public uint Version { get; init; }

    /// <summary>LAN key (16 bytes).</summary>
    public byte[] LanKey { get; init; } = new byte[16];

    /// <summary>Signature key (16 bytes).</summary>
    public byte[] SignatureKey { get; init; } = new byte[16];

    /// <summary>Alternate signature keys (16 × 16 bytes).</summary>
    public byte[][] AlternateSignatureKeys { get; init; } = CreateKeys(16);

    /// <summary>Extended original-certificate size (0 when absent).</summary>
    public uint OriginalCertificateSize { get; init; }

    /// <summary>Extended online-service id (0 when absent).</summary>
    public uint OnlineService { get; init; }

    /// <summary>Extended security flags (0 when absent).</summary>
    public uint SecurityFlags { get; init; }

    /// <summary>Extended code-encryption key (16 bytes, zero when absent).</summary>
    public byte[] CodeEncKey { get; init; } = new byte[16];

    private static byte[][] CreateKeys(int count)
    {
        byte[][] keys = new byte[count][];
        for (int i = 0; i < count; i++)
            keys[i] = new byte[16];
        return keys;
    }
}

/// <summary>One file-hash table entry in an Xbox 360 XEX certificate.</summary>
/// <param name="Id">Table entry identifier.</param>
/// <param name="Data">20-byte SHA-1 digest/data.</param>
public sealed record XisoXrdXbox360TableEntry(uint Id, byte[] Data);

/// <summary>
/// Xbox 360 XEX certificate fields stored in an XGD2/XGD3 XRD file.
/// All numeric fields are big-endian on disk.
/// </summary>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
    Justification = "Public inspection payload: consumers and serializers read every field.")]
public sealed record XisoXrdXbox360Certificate
{
    /// <summary>Certificate length in bytes.</summary>
    public uint Length { get; init; }

    /// <summary>Uncompressed image size.</summary>
    public uint ImageSize { get; init; }

    /// <summary>RSA signature (256 bytes).</summary>
    public byte[] Signature { get; init; } = new byte[256];

    /// <summary>Base file load address.</summary>
    public uint BaseFileLoadAddress { get; init; }

    /// <summary>Image flags.</summary>
    public uint ImageFlags { get; init; }

    /// <summary>Image base address.</summary>
    public uint ImageBaseAddress { get; init; }

    /// <summary>Unknown SHA-1 hash 1.</summary>
    public byte[] UnknownHash1 { get; init; } = new byte[20];

    /// <summary>Unknown field at <c>0x128</c>.</summary>
    public uint Unknown0128 { get; init; }

    /// <summary>Unknown SHA-1 hash 2.</summary>
    public byte[] UnknownHash2 { get; init; } = new byte[20];

    /// <summary>16-byte certificate Media ID.</summary>
    public byte[] MediaId { get; init; } = new byte[16];

    /// <summary>XEX file key (16 bytes).</summary>
    public byte[] XexFileKey { get; init; } = new byte[16];

    /// <summary>Unknown field at <c>0x160</c>.</summary>
    public uint Unknown0160 { get; init; }

    /// <summary>Unknown SHA-1 hash 3.</summary>
    public byte[] UnknownHash3 { get; init; } = new byte[20];

    /// <summary>Region flags.</summary>
    public uint RegionFlags { get; init; }

    /// <summary>Allowed media type flags.</summary>
    public uint AllowedMediaTypeFlags { get; init; }

    /// <summary>Certificate table entries.</summary>
    public IReadOnlyList<XisoXrdXbox360TableEntry> Table { get; init; } = [];
}

/// <summary>
/// Complete XRD metadata document generated from an Xbox/Xbox 360 image.
/// </summary>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
    Justification = "Public metadata payload: consumers and CLI JSON output read all fields.")]
public sealed record XisoXrdDocument
{
    /// <summary>Source image path.</summary>
    public required string SourcePath { get; init; }

    /// <summary>Whether the source is a plain, known-size Redump dump.</summary>
    public bool IsRedumpDump { get; init; }

    /// <summary>XRD format version (1 or 2).</summary>
    public byte Version { get; init; }

    /// <summary>XGD type byte (1 XGD1, 2 XGD2, 3 XGD3, 0xFF unknown).</summary>
    public byte XgdType { get; init; }

    /// <summary>XGD subtype byte (wave/variant or 0xFF unknown).</summary>
    public byte XgdSubtype { get; init; }

    /// <summary>8-character ringcode derived from the XBE/XEX certificate, or zeros.</summary>
    public string Ringcode { get; init; } = "00000000";

    /// <summary>Full Redump ISO digest (zeroed when not a Redump dump).</summary>
    public XisoXrdImageDigest Redump { get; init; } = XisoXrdImageDigest.Empty;

    /// <summary>Raw game-partition XISO digest.</summary>
    public XisoXrdImageDigest RawXiso { get; init; } = XisoXrdImageDigest.Empty;

    /// <summary>Wiped+trimmed game-partition XISO digest.</summary>
    public XisoXrdImageDigest CookedXiso { get; init; } = XisoXrdImageDigest.Empty;

    /// <summary>Video-partition digest (zeroed when unavailable).</summary>
    public XisoXrdImageDigest VideoIso { get; init; } = XisoXrdImageDigest.Empty;

    /// <summary>Wiped video-partition digest (version 2 only; <c>null</c> for version 1).</summary>
    public XisoXrdImageDigest? WipedVideoIso { get; init; }

    /// <summary>First XDVDFS filler sector digest (size 2048).</summary>
    public XisoXrdImageDigest Filler { get; init; } = XisoXrdImageDigest.Empty;

    /// <summary>Security-sector range start sectors (16 for XGD1, 2 for XGD2/3).</summary>
    public IReadOnlyList<uint> SecuritySectors { get; init; } = [];

    /// <summary>XBE certificate for XGD1 images.</summary>
    public XisoXrdXboxCertificate? XboxCertificate { get; init; }

    /// <summary>XEX certificate for XGD2/XGD3 images.</summary>
    public XisoXrdXbox360Certificate? Xbox360Certificate { get; init; }

    /// <summary>Game-partition file entries (sector offset, size, SHA-1).</summary>
    public IReadOnlyList<XisoXrdFileEntry> Files { get; init; } = [];

    /// <summary>Raw 2048-byte XDVDFS volume descriptor.</summary>
    public byte[] VolumeDescriptor { get; init; } = new byte[Constants.SectorSize];

    /// <summary>Optional raw 2048-byte layout descriptor (present for XGD1/XGD2).</summary>
    public byte[]? LayoutDescriptor { get; init; }

    /// <summary>Game-partition directory descriptors.</summary>
    public IReadOnlyList<XisoXrdDirectoryEntry> Directories { get; init; } = [];

    /// <summary>Video ISO file entries (version 2; currently empty when unavailable).</summary>
    public IReadOnlyList<XisoXrdFileEntry> VideoFiles { get; init; } = [];

    /// <summary>Explicit lossy/unknown/loss-of-fidelity markers for this source.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Friendly XGD type label.</summary>
    public string XgdTypeName => XgdType switch
    {
        1 => "XGD1",
        2 => "XGD2",
        3 => "XGD3",
        _ => "Unknown",
    };

    /// <summary>Friendly XGD subtype label.</summary>
    public string XgdSubtypeName
    {
        get
        {
            if (XgdType == 1)
            {
                return XgdSubtype switch
                {
                    0 => "XGD1 Beta",
                    1 => "XGD1 Standard",
                    _ => $"Unknown (0x{XgdSubtype:X2})",
                };
            }

            if (XgdType == 2)
            {
                if (XgdSubtype <= 20)
                    return $"XGD2 Wave {XgdSubtype}";
                if (XgdSubtype == 0x81)
                    return "XGD2 Hybrid / DVD-Video";
                return $"Unknown (0x{XgdSubtype:X2})";
            }

            if (XgdType == 3)
            {
                return XgdSubtype switch
                {
                    0 => "XGD3 Beta/v0",
                    1 => "XGD3 Standard",
                    0x80 => "HCXGD2 Internal Beta",
                    _ => $"Unknown (0x{XgdSubtype:X2})",
                };
            }

            return $"Unknown (0x{XgdSubtype:X2})";
        }
    }
}

/// <summary>Result of structural validation of an XRD byte buffer.</summary>
/// <param name="IsValid">Whether the XRD passed structural checks.</param>
/// <param name="Issues">Validation issues (empty when valid).</param>
public sealed record XisoXrdValidationResult(bool IsValid, IReadOnlyList<string> Issues);
