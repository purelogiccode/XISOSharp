using System.Buffers.Binary;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// Parser for the 2048-byte Xbox Disc Manufacturing Information (DMI) sector
/// (XGD1 and XGD2/XGD3 layouts). Derived from the published XGD DMI specs and
/// the behavior of the ParseXboxMetadata reference tools.
/// </summary>
public static class XisoDmi
{
    private const int SectorSize = 2048;
    private const int TrailerStart = 0x634;
    private const int PfiCrcOffset = 0x7DC;
    private const int XboxSignatureOffset = 0x7E4;
    private const int FinalChecksumOffset = 0x7F0;
    private static readonly ulong UnixEpochFileTime = 0x19DB1DED53E8000UL;
    private static readonly byte[] ExpectedXboxSignature =
        [0x00, 0x02, 0x00, 0x00, 0x58, 0x42, 0x4F, 0x58, 0x00, 0x00, 0x00, 0x00];

    private static readonly Dictionary<string, string> PfiCrcMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["F56BBBAF9A986A27"] = "8FC52135", // XGD1
        ["E771E4509B321F36"] = "E9B8ECFE", // Wave 0
        ["724EA8F848083A81"] = "739CEAB3", // Wave 1
        ["7F287181B884AC0E"] = "A4CFB59C", // Wave 2
        ["B92884797F24F5B8"] = "2A4CCBD3", // Wave 3
        ["313DE4782F5E9C87"] = "05C6C409", // Wave 4-7
        ["5075273CA9308344"] = "0441D6A5", // Wave 8-9
        ["6E719E5B66481ECA"] = "E18BC70B", // Wave 10-12
        ["008EDE9B6F8144F6"] = "40DCB18F", // Wave 13
        ["180DD029D791F116"] = "23A198FC", // Wave 14-15
        ["18EB8B92E60935F5"] = "AB25DB47", // Wave 16
        ["6F926559C10CD2DC"] = "169EF597", // Wave 17-18
        ["07E9C4770C916366"] = "032CCF37", // Wave 19
        ["0C0BA0C912F3C56D"] = "F48D24B8", // Wave 20
        ["6DD35C40F7D0DAE1"] = "D92C9096", // XGD3 Halo Reach Beta
        ["FA4BE3C4BDD34C19"] = "E1647069", // XGD3 Halo Reach Preview
        ["26FB858A0FC5ED02"] = "26AF4C58", // XGD3 Common
        ["CFE8ADB9B0D59CD1"] = "26675ADB", // XGD2 Hybrid
    };

    /// <summary>Parses a 2048-byte DMI sector.</summary>
    /// <param name="sector">Sector bytes (at least 2048).</param>
    /// <returns>The parsed DMI metadata with warnings for malformed fields.</returns>
    /// <exception cref="InvalidDataException">The input is shorter than 2048 bytes.</exception>
    public static DiscManufacturingInfo Parse(ReadOnlySpan<byte> sector)
    {
        if (sector.Length < SectorSize)
        {
            throw new InvalidDataException($"Not a valid DMI: expected {SectorSize} bytes, got {sector.Length}.");
        }

        byte[] data = sector[..SectorSize].ToArray();
        List<string> warnings = [];
        int system = data[0];
        if (system is not (0x01 or 0x02))
        {
            warnings.Add($"Not a valid Xbox DMI: first byte is 0x{system:X2} (expected 0x01 or 0x02).");
            return new DiscManufacturingInfo
            {
                IsValid = false,
                SystemByte = system,
                XgdGeneration = 0,
                Warnings = warnings.ToArray(),
            };
        }

        bool xgd1 = system == 0x01;
        ulong fileTimeRaw = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x10, 8));
        DateTimeOffset? fileTime = DecodeFileTime(fileTimeRaw, warnings, "DMI");

        string? xmid = null;
        int? xorKeyId = null;
        string? xorKeyName = null;
        string? mediaId = null;
        string? xeMid = null;
        if (xgd1)
        {
            xmid = ReadNullTerminated(data.AsSpan(0x08, 8));
            CheckZeroRanges(data, warnings, [(0x001, 0x008), (0x019, 0x634)]);
        }
        else
        {
            xorKeyId = data[0x18];
            xorKeyName = xorKeyId switch
            {
                1 => "Beta",
                2 => "Retail",
                _ => null,
            };
            if (xorKeyName is null)
            {
                warnings.Add($"Unexpected XOR key id: {xorKeyId}.");
            }

            mediaId = FormatMediaId(data.AsSpan(0x20, 16));
            xeMid = ReadNullTerminated(data.AsSpan(0x40, 16));
            if (string.Equals(mediaId, "000000000000000000000000-00000000", StringComparison.Ordinal))
            {
                warnings.Add("DMI Media ID is empty.");
            }

            if (xeMid.Length == 0)
            {
                warnings.Add("DMI XeMID is empty.");
            }
            else if (xeMid.Any(static c => c < 0x20 || c > 0x7E))
            {
                warnings.Add("DMI XeMID contains non-printable characters.");
            }

            CheckZeroRanges(data, warnings, [(0x001, 0x010), (0x019, 0x020), (0x030, 0x040), (0x050, 0x634)]);
        }

        bool hasTrailer = data.AsSpan(TrailerStart).IndexOfAnyExcept((byte)0) >= 0;
        string? pfiCrc = null;
        string? pfiCrcKey = null;
        bool? signatureValid = null;
        ulong? finalChecksum = null;
        if (hasTrailer || !xgd1)
        {
            byte[] crcBytes = data.AsSpan(PfiCrcOffset, 8).ToArray();
            pfiCrcKey = Convert.ToHexString(crcBytes);
            if (PfiCrcMap.TryGetValue(pfiCrcKey, out string? mapped))
            {
                pfiCrc = mapped;
            }
            else
            {
                warnings.Add($"Unknown PFI CRC key: {pfiCrcKey}.");
                if (!hasTrailer)
                {
                    warnings.Add("DMI trailer is empty (invalid Xbox signature).");
                }
            }

            signatureValid = data.AsSpan(XboxSignatureOffset, 12).SequenceEqual(ExpectedXboxSignature);
            if (!signatureValid.Value)
            {
                warnings.Add("Invalid Xbox signature in DMI trailer.");
            }

            finalChecksum = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(FinalChecksumOffset, 8));
        }

        return new DiscManufacturingInfo
        {
            IsValid = true,
            SystemByte = system,
            XgdGeneration = xgd1 ? 1 : 2,
            Xmid = xmid,
            FileTimeRaw = fileTimeRaw,
            FileTime = fileTime,
            XorKeyId = xorKeyId,
            XorKeyName = xorKeyName,
            MediaId = mediaId,
            XeMid = xeMid,
            HasTrailer = hasTrailer,
            PfiCrc = pfiCrc,
            PfiCrcKey = pfiCrcKey,
            XboxSignatureValid = signatureValid,
            FinalChecksum = finalChecksum,
            Warnings = warnings.ToArray(),
        };
    }

    /// <summary>Reads and parses a DMI sector file (for example <c>DMI.bin</c>).</summary>
    /// <param name="path">Path to the DMI file.</param>
    /// <returns>The parsed DMI metadata.</returns>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file is shorter than 2048 bytes.</exception>
    public static DiscManufacturingInfo ParseFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!File.Exists(path))
            throw new FileNotFoundException($"DMI file not found: {path}", path);

        byte[] data = File.ReadAllBytes(path);
        return Parse(data);
    }

    internal static string FormatMediaId(ReadOnlySpan<byte> bytes)
    {
        byte[] first = bytes[..12].ToArray();
        byte[] second = bytes[12..16].ToArray();
        return Convert.ToHexString(first) + "-" + Convert.ToHexString(second);
    }

    internal static string ReadNullTerminated(ReadOnlySpan<byte> bytes)
    {
        int length = bytes.IndexOf((byte)0);
        if (length < 0)
            length = bytes.Length;
        return Latin1Encoding.Instance.GetString(bytes[..length]);
    }

    internal static void CheckZeroRanges(byte[] data, List<string> warnings, (int Start, int End)[] ranges)
    {
        foreach ((int start, int end) in ranges)
        {
            if (data.AsSpan(start, end - start).IndexOfAnyExcept((byte)0) >= 0)
            {
                warnings.Add($"Unexpected data in reserved DMI/SS bytes 0x{start:X3}..0x{end:X3}.");
                return;
            }
        }
    }

    internal static DateTimeOffset? DecodeFileTime(ulong raw, List<string> warnings, string label)
    {
        if (raw < UnixEpochFileTime)
        {
            warnings.Add($"Invalid {label} FILETIME: 0x{raw:X16}.");
            return null;
        }

        try
        {
            DateTime utc = DateTime.FromFileTimeUtc((long)raw);
            return new DateTimeOffset(utc, TimeSpan.Zero);
        }
        catch (ArgumentOutOfRangeException)
        {
            warnings.Add($"Invalid {label} FILETIME: 0x{raw:X16}.");
            return null;
        }
    }

    internal static DateTimeOffset? DecodeUnixTime(uint seconds, List<string> warnings, string label)
    {
        if (seconds == 0)
            return null;

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            warnings.Add($"Invalid {label} timestamp: {seconds}.");
            return null;
        }
    }
}
