using System.Diagnostics.CodeAnalysis;

namespace XISOSharp.Models;

/// <summary>
/// Metadata parsed from the header and certificate of an original-Xbox
/// executable (XBEH format). All multi-byte fields are read little-endian
/// per the XBE specification (see <c>xbe.h</c> in Cxbx-Reloaded).
/// </summary>
/// <param name="BaseAddress">Image base address from the header (retail: <c>0x00010000</c>).</param>
/// <param name="EntryPoint">Entry point address from the header.</param>
/// <param name="SectionCount">Number of section headers.</param>
/// <param name="InitFlags">Init flags (e.g. <c>0x01</c> mount utility drive).</param>
/// <param name="CertSize">Certificate size in bytes (retail: 464, <c>0x1D0</c>).</param>
/// <param name="CertTimeDate">Certificate timestamp (raw DWORD).</param>
/// <param name="TitleId">Title ID from the certificate.</param>
/// <param name="TitleName">Title name from the certificate (UTF-16, up to 40 chars).</param>
/// <param name="AlternateTitleIds">Alternate title IDs (16 entries, usually zero).</param>
/// <param name="AllowedMedia">
/// Allowed-media bitmask: <c>0x01</c> hard disk, <c>0x02</c> DVD/CD,
/// <c>0x04</c> DVD-5 RO, <c>0x08</c> DVD-9 RO, <c>0x10</c> DVD-5 RW,
/// <c>0x20</c> DVD-9 RW, <c>0x40</c> dongle, <c>0x80</c> media board.
/// </param>
/// <param name="GameRegion">
/// Game-region bitmask: <c>0x01</c> North America, <c>0x02</c> Japan,
/// <c>0x04</c> rest of world (<c>0x07</c> = worldwide).
/// </param>
/// <param name="GameRatings">Game-ratings bitmask (ESRB etc., raw DWORD).</param>
/// <param name="DiskNumber">Disc number of a multi-disc title.</param>
/// <param name="Version">Game version from the certificate (raw DWORD).</param>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
    Justification = "Public metadata model: consumers and CLI/JSON read these fields.")]
public sealed record XbeInfo(
    uint BaseAddress,
    uint EntryPoint,
    uint SectionCount,
    uint InitFlags,
    uint CertSize,
    uint CertTimeDate,
    uint TitleId,
    string TitleName,
    uint[] AlternateTitleIds,
    uint AllowedMedia,
    uint GameRegion,
    uint GameRatings,
    uint DiskNumber,
    uint Version)
{
    /// <summary>Whether the image header points at a logo bitmap.</summary>
    public bool HasLogoBitmap { get; init; }

    /// <summary>Whether the executable has a <c>$$XTIMAGE</c> section.</summary>
    public bool HasTitleImage { get; init; }

    /// <summary>Whether the executable has a <c>$$XSIMAGE</c> section.</summary>
    public bool HasSaveImage { get; init; }

    /// <summary>XBE header timestamp (Unix seconds at header offset <c>0x114</c>).</summary>
    public uint XbeTimestamp { get; init; }

    /// <summary>XBE header size field (header offset <c>0x110</c>).</summary>
    public uint HeaderSize { get; init; }

    /// <summary>Certificate file offset derived from <c>certAddress - baseAddress</c>.</summary>
    public uint CertificateOffset { get; init; }

    /// <summary>Whether the certificate file offset equals the header size field.</summary>
    public bool CertificateOffsetMatchesHeaderSize { get; init; }

    /// <summary>
    /// Title ID rendered in the ParseXboxMetadata style (<c>MS-133</c>): the
    /// two high bytes as printable prefix characters and the low 16 bits as a
    /// decimal serial.
    /// </summary>
    public string TitleIdDisplay
    {
        get
        {
            byte b0 = (byte)(TitleId & 0xFF);
            byte b1 = (byte)((TitleId >> 8) & 0xFF);
            byte b2 = (byte)((TitleId >> 16) & 0xFF);
            byte b3 = (byte)((TitleId >> 24) & 0xFF);
            string prefix = $"{FormatTitleChar(b3)}{FormatTitleChar(b2)}";
            int serial = b0 | (b1 << 8);
            return $"{prefix}-{serial:D3}";
        }
    }

    private static string FormatTitleChar(byte value) =>
        value is >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9'
            ? ((char)value).ToString()
            : $"\\x{value:X2}";
}
