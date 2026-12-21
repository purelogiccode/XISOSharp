using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace XISOSharp.Models;

#pragma warning disable MA0048 // Related disc metadata types are grouped intentionally.

/// <summary>
/// Parsed Disc Manufacturing Information (DMI) sector for original Xbox (XGD1)
/// and Xbox 360 (XGD2/XGD3).
/// </summary>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
    Justification = "Public inspection payload: consumers and CLI output read every field.")]
public sealed record DiscManufacturingInfo
{
    /// <summary>True when the first byte identifies a known Xbox DMI system.</summary>
    public bool IsValid { get; init; }

    /// <summary>Raw system byte at offset 0 (<c>0x01</c> XGD1, <c>0x02</c> XGD2/3).</summary>
    public int SystemByte { get; init; }

    /// <summary>Detected generation (<c>1</c> for XGD1, <c>2</c> for XGD2/3, <c>0</c> unknown).</summary>
    public int XgdGeneration { get; init; }

    /// <summary>Friendly system label.</summary>
    public string SystemName => XgdGeneration switch
    {
        1 => "Xbox (XGD1)",
        2 => "Xbox 360 (XGD2/3)",
        _ => $"Unknown (0x{SystemByte:X2})",
    };

    /// <summary>XGD1 XMID string (NUL-terminated at <c>0x008..0x010</c>), or <c>null</c>.</summary>
    public string? Xmid { get; init; }

    /// <summary>Raw little-endian FILETIME at <c>0x010..0x018</c>.</summary>
    public ulong FileTimeRaw { get; init; }

    /// <summary>Decoded DMI timestamp, or <c>null</c> when invalid/absent.</summary>
    public DateTimeOffset? FileTime { get; init; }

    /// <summary>XGD2/3 XOR key id at <c>0x018</c> (<c>1</c> beta, <c>2</c> retail).</summary>
    public int? XorKeyId { get; init; }

    /// <summary>XGD2/3 XOR key label (<c>Beta</c> / <c>Retail</c>), or <c>null</c>.</summary>
    public string? XorKeyName { get; init; }

    /// <summary>XGD2/3 Media ID (<c>0x020..0x030</c>) as 12-byte hex + <c>-</c> + 4-byte hex.</summary>
    public string? MediaId { get; init; }

    /// <summary>XGD2/3 XeMID string (NUL-terminated at <c>0x040..0x050</c>), or <c>null</c>.</summary>
    public string? XeMid { get; init; }

    /// <summary>True when the trailer region <c>0x634..0x800</c> contains non-zero bytes.</summary>
    public bool HasTrailer { get; init; }

    /// <summary>Mapped PFI CRC identifier from the trailer (<c>0x7DC..0x7E4</c>), or <c>null</c> when unknown.</summary>
    public string? PfiCrc { get; init; }

    /// <summary>Raw 8-byte PFI CRC key hex, or <c>null</c>.</summary>
    public string? PfiCrcKey { get; init; }

    /// <summary>Whether the Xbox signature at <c>0x7E4..0x7F0</c> matches the expected value.</summary>
    public bool? XboxSignatureValid { get; init; }

    /// <summary>Big-endian final checksum at <c>0x7F0..0x800</c>.</summary>
    public ulong? FinalChecksum { get; init; }

    /// <summary>Validation and consistency warnings.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>PFI block fields embedded inside a security-sector image (offsets <c>0x000..0x010</c>).</summary>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
    Justification = "Public inspection payload: consumers and CLI output read every field.")]
public sealed record SecuritySectorPfi
{
    /// <summary>PFI part version (low nibble of byte 0).</summary>
    public int Version { get; init; }

    /// <summary>PFI book type (high nibble of byte 0; <c>0xD</c> XGD1, <c>0xE</c> XGD2/3).</summary>
    public int BookType { get; init; }

    /// <summary>Maximum rate nibble (byte 1 high/low per reference).</summary>
    public int MaximumRate { get; init; }

    /// <summary>Disc size nibble.</summary>
    public int DiscSize { get; init; }

    /// <summary>Layer type nibble.</summary>
    public int LayerType { get; init; }

    /// <summary>Track path bit.</summary>
    public int Path { get; init; }

    /// <summary>Layer count bitmask/bits.</summary>
    public int LayerCount { get; init; }

    /// <summary>Reserved bit.</summary>
    public int Reserved { get; init; }

    /// <summary>Track density nibble.</summary>
    public int TrackDensity { get; init; }

    /// <summary>Linear density nibble.</summary>
    public int LinearDensity { get; init; }

    /// <summary>BCA reserved bits.</summary>
    public int BcaReserved { get; init; }

    /// <summary>BCA flag bit.</summary>
    public int Bca { get; init; }

    /// <summary>LBA data start (PSN - 196608).</summary>
    public long LbaDataStart { get; init; }

    /// <summary>LBA layer break (PSN - 196608).</summary>
    public long LbaLayerBreak { get; init; }

    /// <summary>LBA data final (layer0 end + layer1 size).</summary>
    public long LbaDataFinal { get; init; }
}

/// <summary>One decrypted original-Xbox (XGD1) challenge/response record.</summary>
/// <param name="Type">Record type byte (<c>0x01</c> valid challenge, <c>0x02</c>/<c>0x03</c>/<c>0xFx</c> markers).</param>
/// <param name="ChallengeId">Challenge ID byte.</param>
/// <param name="ChallengeValue">4-byte big-endian challenge value.</param>
/// <param name="ResponseModifier">Response modifier byte.</param>
/// <param name="Response">4-byte big-endian response.</param>
/// <param name="Raw">Raw 11-byte decrypted record.</param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public inspection payload: consumers render every field.")]
public sealed record Xgd1ChallengeEntry(
    byte Type,
    byte ChallengeId,
    uint ChallengeValue,
    byte ResponseModifier,
    uint Response,
    byte[] Raw);

/// <summary>One decrypted Xbox 360 (XGD2/XGD3) challenge-response table entry.</summary>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public inspection payload: consumers render every field.")]
public sealed record Xgd2ChallengeEntry(
    byte ChallengeType,
    byte ChallengeId,
    byte Tolerance,
    byte Type,
    uint ChallengeData,
    uint Response,
    int Angle);

/// <summary>One Xbox 360 response-table entry (duplicated range table at <c>0x730</c>).</summary>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public inspection payload: consumers render every field.")]
public sealed record SecurityResponseEntry(
    int Index,
    byte ResponseType,
    byte ChallengeId,
    byte Modifier,
    byte[] Data,
    uint ChallengeData,
    byte[] Response,
    int Angle,
    int Angle2);

/// <summary>One 9-byte security-sector range entry from the range table.</summary>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public inspection payload: consumers render every field.")]
public sealed record SecuritySectorRangeEntry(
    int Index,
    long StartPsn,
    long EndPsn,
    long StartLba,
    long EndLba,
    long Layer1StartLba,
    long Layer1EndLba);

/// <summary>
/// Full parsed 2048-byte Xbox security sector (SS) metadata for XGD1/XGD2/XGD3
/// (including the XGD3 SSv2 layout).
/// </summary>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
    Justification = "Public inspection payload: consumers and CLI output read every field.")]
public sealed record SecuritySectorInfo
{
    /// <summary>True when the sector was recognized as XGD1/XGD2/XGD3.</summary>
    public bool IsValid { get; init; }

    /// <summary>Detected XGD generation (<c>1</c>, <c>2</c>, <c>3</c>, or <c>0</c> unknown).</summary>
    public int XgdType { get; init; }

    /// <summary>True when an XGD3 sector uses the SSv2 range/response layout.</summary>
    public bool IsXgd3Ssv2 { get; init; }

    /// <summary>Effective layout id used by the reference parser (<c>4</c> = XGD3 SSv2).</summary>
    public int EffectiveLayout { get; init; }

    /// <summary>Friendly system label.</summary>
    public string System { get; init; } = "Unknown";

    /// <summary>Profile/cleaning classification label.</summary>
    public string Profile { get; init; } = "Unknown";

    /// <summary>Raw 3-byte layer-break value at <c>0x00D..0x010</c>.</summary>
    public uint LayerBreakRaw { get; init; }

    /// <summary>Security-sector range count byte at <c>0x660</c>.</summary>
    public int RangeCount { get; init; }

    /// <summary>Embedded PFI block metadata.</summary>
    public SecuritySectorPfi? Pfi { get; init; }

    /// <summary>Unknown1 big-endian value at <c>0x100</c>.</summary>
    public uint Unknown1 { get; init; }

    /// <summary>Unknown2 big-endian value at <c>0x104</c>.</summary>
    public uint Unknown2 { get; init; }

    /// <summary>Raw 19-byte SHA-1-like field at <c>0x108..0x11B</c>.</summary>
    public byte[] Sha1Unknown { get; init; } = [];

    /// <summary>CPR_MAI key bytes (4 bytes at <c>0x2D0</c>, or <c>0x0F0</c> for XGD3 SSv2).</summary>
    public byte[] CprMai { get; init; } = [];

    /// <summary>CPR_MAI key as 8 uppercase hex characters.</summary>
    public string CprMaiHex => Convert.ToHexString(CprMai);

    /// <summary>CCRT version byte at <c>0x300</c>.</summary>
    public int CcrtVersion { get; init; }

    /// <summary>CCRT count byte at <c>0x301</c>.</summary>
    public int CcrtCount { get; init; }

    /// <summary>Number of non-zero encrypted challenge records.</summary>
    public int EncryptedChallengeCount { get; init; }

    /// <summary>Decrypted XGD1 challenge records (<c>23</c> entries).</summary>
    public IReadOnlyList<Xgd1ChallengeEntry> Xgd1Challenges { get; init; } = [];

    /// <summary>Decrypted XGD2/XGD3 challenge records.</summary>
    public IReadOnlyList<Xgd2ChallengeEntry> Challenges { get; init; } = [];

    /// <summary>Response-table entries at <c>0x730</c> mapped to their data at the layout offset.</summary>
    public IReadOnlyList<SecurityResponseEntry> ResponseEntries { get; init; } = [];

    /// <summary>Range entries from <c>0x661..0x730</c>.</summary>
    public IReadOnlyList<SecuritySectorRangeEntry> Ranges { get; init; } = [];

    /// <summary>Range entries in the duplicated table <c>0x730..0x7FF</c>.</summary>
    public IReadOnlyList<SecuritySectorRangeEntry> DuplicateRanges { get; init; } = [];

    /// <summary>Non-empty security-sector ranges from the first table (count-limited where valid).</summary>
    public IReadOnlyList<DiscSecuritySectorRange> SecuritySectorRanges { get; init; } = [];

    /// <summary>True when the two range-table copies are byte-identical.</summary>
    public bool DuplicateRangesMatch { get; init; }

    /// <summary>CRC32 of the raw 2048-byte sector as 8 uppercase hex characters.</summary>
    public string SsCrc32 { get; init; } = string.Empty;

    /// <summary>CRC32 of the cleaned/reference sector (Redump hash), when applicable.</summary>
    public string? RedumpCrc32 { get; init; }

    /// <summary>CRC32 of the fixed-angle SSv2 sector, when applicable.</summary>
    public string? FixedAnglesCrc32 { get; init; }

    /// <summary>Internal XGD1 fixed-sector CRC32, when applicable.</summary>
    public string? InternalCrc32 { get; init; }

    /// <summary>abgx360-style filename (<c>SS_XXXXXXXX.bin</c>) when applicable.</summary>
    public string? AbgxFilename { get; init; }

    /// <summary>XGD2/3 Media ID (<c>0x460..0x470</c>) formatted as 12-byte hex + <c>-</c> + 4-byte hex.</summary>
    public string? MediaId { get; init; }

    /// <summary>Marker byte at <c>0x49E</c>.</summary>
    public int? Marker49E { get; init; }

    /// <summary>Marker byte at <c>0x4BA</c>.</summary>
    public int? Marker4Ba { get; init; }

    /// <summary>Marker byte at <c>0x5FA</c>.</summary>
    public int? Marker5Fa { get; init; }

    /// <summary>Marker byte at <c>0x65F</c>.</summary>
    public int? Marker65F { get; init; }

    /// <summary>Raw XGD1 creation FILETIME (little-endian at <c>0x41F..0x427</c>).</summary>
    public ulong CreationFileTimeRaw { get; init; }

    /// <summary>Decoded creation timestamp.</summary>
    public DateTimeOffset? CreationTime { get; init; }

    /// <summary>Raw authoring FILETIME (little-endian at <c>0x49F..0x4A7</c>).</summary>
    public ulong AuthoringFileTimeRaw { get; init; }

    /// <summary>Decoded authoring timestamp.</summary>
    public DateTimeOffset? AuthoringTime { get; init; }

    /// <summary>Decoded XGD1 certificate Unix timestamp (little-endian at <c>0x4A7..0x4AB</c>).</summary>
    public DateTimeOffset? CertificateTime { get; init; }

    /// <summary>Raw mastering FILETIME (little-endian at <c>0x5DF..0x5E7</c>).</summary>
    public ulong MasteringFileTimeRaw { get; init; }

    /// <summary>Decoded mastering timestamp.</summary>
    public DateTimeOffset? MasteringTime { get; init; }

    /// <summary>Decoded XGD1 mastering timestamp marker (little-endian Unix seconds at <c>0x5E7..0x5EB</c>), when non-zero.</summary>
    public DateTimeOffset? MasteringMarkerTime { get; init; }

    /// <summary>Certificate GUID bytes (<c>0x427..0x437</c>, XGD1).</summary>
    public byte[] CertificateGuid { get; init; } = [];

    /// <summary>Authoring GUID bytes (<c>0x43B..0x44B</c>, XGD1).</summary>
    public byte[] AuthoringGuid { get; init; } = [];

    /// <summary>Unknown GUID bytes (<c>0x4BB..0x4CB</c>).</summary>
    public byte[] UnknownGuid { get; init; } = [];

    /// <summary>SS SHA-1 A bytes (<c>0x4CB..0x4DF</c>).</summary>
    public byte[] SsSha1A { get; init; } = [];

    /// <summary>SS Signature A bytes (<c>0x4DF..0x5DF</c>).</summary>
    public byte[] SsSignatureA { get; init; } = [];

    /// <summary>Mastering GUID bytes (<c>0x5FB..0x60B</c>).</summary>
    public byte[] MasteringGuid { get; init; } = [];

    /// <summary>SS SHA-1 B bytes (<c>0x60B..0x61F</c>).</summary>
    public byte[] SsSha1B { get; init; } = [];

    /// <summary>SS Signature B bytes (<c>0x61F..0x65F</c>).</summary>
    public byte[] SsSignatureB { get; init; } = [];

    /// <summary>Validation and consistency warnings.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>
    /// Formats the embedded security-sector ranges as a <c>sectors.txt</c>
    /// sidecar (<c>start-end</c> lines) compatible with
    /// <see cref="SecuritySectors.ParseLines"/> and <c>rebuild --sectors</c>.
    /// </summary>
    public string ToSectorsTxt()
    {
        if (SecuritySectorRanges.Count == 0)
            return string.Empty;
        return string.Join("\n", SecuritySectorRanges
            .Select(static r => $"{r.StartSector.ToString(CultureInfo.InvariantCulture)}-" +
                                $"{r.EndSector.ToString(CultureInfo.InvariantCulture)}")) + "\n";
    }
}
