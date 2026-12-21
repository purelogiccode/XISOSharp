using System.Buffers.Binary;
using System.Security.Cryptography;
using XISOSharp.Models;

using XISOSharp.Logging;

namespace XISOSharp;

/// <summary>
/// Xbox security-sector (SS) parser and clean-room toolkit for XGD1/XGD2/XGD3
/// (including the XGD3 SSv2 layout): metadata inspection, fixed-angle cleaning,
/// challenge-table repair, and raw 2064-byte lead-out sector rebuilding.
/// </summary>
public static class XisoSecuritySector
{
    private const int SsSize = 2048;
    private const int RawSectorSize = 2064;
    private const int PsnBase = 196608;
    private const int ChallengeTableOffset = 0x304;
    private const int ResponseTableOffset = 0x730;
    private const int RangeTableOffset = 0x661;
    private const int RangeTableLength = 207;

    private static readonly byte[] ChallengeAesKey =
        [0xD1, 0xE3, 0xB3, 0x3A, 0x6C, 0x1E, 0xF7, 0x70, 0x5F, 0x6D, 0xE9, 0x3B, 0xB6, 0xC0, 0xDC, 0x71];

    private static readonly (int Start, int End)[] Xgd1ReservedRanges =
        [(0x011, 0x2D0), (0x2D4, 0x300), (0x3FF, 0x41F), (0x437, 0x43B), (0x44B, 0x49F),
            (0x4AB, 0x4BA), (0x7FF, 0x800)];

    private static readonly (int Start, int End)[] Xgd2ReservedRanges =
        [(0x011, 0x100), (0x11C, 0x200), (0x2CF, 0x2D0), (0x2D4, 0x300), (0x302, 0x304),
            (0x400, 0x460), (0x470, 0x49E), (0x4A7, 0x4BA), (0x5EB, 0x5FA), (0x7FF, 0x800)];

    private static readonly (int Start, int End)[] Xgd3ReservedRanges =
        [(0x011, 0x01B), (0x01C, 0x020), (0x0F5, 0x0FF), (0x302, 0x304), (0x400, 0x460),
            (0x470, 0x49E), (0x4A7, 0x4BA), (0x5EB, 0x5FA), (0x7FF, 0x800)];

    private static readonly (int Start, int End)[] Xgd2RawReservedRanges =
        [(0x01D, 0x10C), (0x128, 0x20C), (0x2DB, 0x2DC), (0x2E0, 0x30C), (0x30E, 0x310),
            (0x40C, 0x46C), (0x47C, 0x4AA), (0x4B3, 0x4C6), (0x5F7, 0x606)];

    private static readonly (int Start, int End)[] Xgd3RawReservedRanges =
        [(0x01D, 0x027), (0x028, 0x02C), (0x101, 0x10B), (0x30E, 0x310), (0x40C, 0x46C),
            (0x47C, 0x4AA), (0x4B3, 0x4C6), (0x5F7, 0x606)];

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    /// <summary>Parses a 2048-byte Xbox security sector.</summary>
    /// <param name="sector">Security-sector bytes (at least 2048).</param>
    /// <returns>The parsed metadata and validation warnings.</returns>
    /// <exception cref="InvalidDataException">The input is shorter than 2048 bytes.</exception>
    public static SecuritySectorInfo Parse(ReadOnlySpan<byte> sector)
    {
        if (sector.Length < SsSize)
        {
            throw new InvalidDataException($"Not a valid SS: expected {SsSize} bytes, got {sector.Length}.");
        }

        byte[] data = sector[..SsSize].ToArray();
        List<string> warnings = [];
        uint layerBreak = ReadUInt24BigEndian(data.AsSpan(13, 3));
        int xgd = layerBreak switch
        {
            0x2033AF => 1,
            0x20339F => 2,
            0x238E0F => 3,
            _ => 0,
        };
        if (xgd == 0)
        {
            warnings.Add($"Unexpected PSN Layer 0 End: 0x{layerBreak:X6}.");
        }

        byte marker4Ba = data[0x4BA];
        if (marker4Ba == 0x01)
        {
            if (xgd == 0)
            {
                xgd = 1;
            }
            else if (xgd != 1)
            {
                warnings.Add($"XGD{xgd} SS has unexpected value 0x01 at 0x4BA.");
            }
        }
        else if (marker4Ba == 0x02)
        {
            if (xgd == 0)
            {
                xgd = 2;
                warnings.Add("Malformed XGD2: layer break unknown but system marker is 0x02.");
            }
            else if (xgd is not (2 or 3))
            {
                warnings.Add($"XGD{xgd} SS has unexpected value 0x02 at 0x4BA.");
            }
        }
        else
        {
            warnings.Add($"Unexpected value at 0x4BA: 0x{marker4Ba:X2}.");
        }

        if (xgd == 0)
        {
            return new SecuritySectorInfo
            {
                IsValid = false,
                XgdType = 0,
                System = "Unknown",
                Profile = "Unknown",
                LayerBreakRaw = layerBreak,
                Marker4Ba = marker4Ba,
                SsCrc32 = Crc32Hex(data),
                Warnings = warnings.ToArray(),
            };
        }

        bool isSsv2 = false;
        int effective = xgd;
        bool xgd3TableNonZero = data.AsSpan(0x20, 72).IndexOfAnyExcept((byte)0) >= 0;
        if (xgd == 3)
        {
            if (xgd3TableNonZero)
            {
                effective = 4;
                isSsv2 = true;
            }
            else
            {
                warnings.Add("XGD3 with empty SS table.");
            }
        }
        else if (xgd3TableNonZero)
        {
            warnings.Add($"XGD{xgd} SS with non-zero data in XGD3 SS table.");
        }

        string system = xgd switch
        {
            1 => "Xbox (XGD1)",
            2 => "Xbox 360 (XGD2)",
            _ => "Xbox 360 (XGD3)",
        };

        SecuritySectorPfi pfi = ParsePfi(data, xgd, warnings);
        uint unknown1 = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0x100, 4));
        uint unknown2 = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0x104, 4));
        if (xgd == 2)
        {
            if (unknown1 != 0x00000030)
                warnings.Add($"Unexpected Unknown1 Value: 0x{unknown1:X8}.");
            if (unknown2 != 0x000006E0)
                warnings.Add($"Unexpected Unknown2 Value: 0x{unknown2:X8}.");
        }
        else if (effective > 2 && unknown2 != 0x00001880)
        {
            warnings.Add($"Unexpected Unknown2 Value: 0x{unknown2:X8}.");
        }

        byte[] cprMai = data.AsSpan(effective == 4 ? 0x0F0 : 0x2D0, 4).ToArray();
        int ccrtVersion = data[0x300];
        int ccrtCount = data[0x301];
        if ((xgd == 1 && ccrtVersion != 1) || (xgd > 1 && ccrtVersion != 2))
            warnings.Add($"Unexpected CCRT Version: 0x{ccrtVersion:X2}.");
        if ((xgd == 1 && ccrtCount != 23) || (xgd > 1 && ccrtCount != 21))
            warnings.Add($"Unexpected CCRT Count: 0x{ccrtCount:X2}.");

        int encryptedCount;
        List<Xgd1ChallengeEntry> xgd1Challenges = [];
        List<Xgd2ChallengeEntry> challenges = [];
        List<SecurityResponseEntry> responses = [];
        if (xgd == 1)
        {
            ParseXgd1Challenges(data, cprMai, warnings, out encryptedCount, xgd1Challenges);
        }
        else
        {
            ParseXgd2Challenges(data, effective, cprMai, warnings, out encryptedCount, challenges, responses);
            if (data[0x49E] != 0x04)
                warnings.Add($"Unexpected value at 0x49E: 0x{data[0x49E]:X2}.");
        }

        string? mediaId = effective > 1 ? XisoDmi.FormatMediaId(data.AsSpan(0x460, 16)) : null;
        if (xgd == 1 && data[0x49E] != 0)
        {
            // 0x49E is XGD2/3-only; no warning for XGD1 reserved layout.
        }

        ulong creationRaw = 0;
        DateTimeOffset? creationTime = null;
        if (xgd == 1)
        {
            creationRaw = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x41F, 8));
            creationTime = XisoDmi.DecodeFileTime(creationRaw, warnings, "Creation");
        }

        DateTimeOffset? certificateTime = null;
        if (xgd == 1)
        {
            uint certRaw = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x4A7, 4));
            certificateTime = XisoDmi.DecodeUnixTime(certRaw, warnings, "Certificate");
        }

        ulong authoringRaw = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x49F, 8));
        DateTimeOffset? authoringTime = XisoDmi.DecodeFileTime(authoringRaw, warnings, "Authoring");
        ulong masteringRaw = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x5DF, 8));
        DateTimeOffset? masteringTime = XisoDmi.DecodeFileTime(masteringRaw, warnings, "Mastering");
        DateTimeOffset? masteringMarkerTime = null;
        uint masteringMarker = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x5E7, 4));
        if (masteringMarker != 0)
        {
            masteringMarkerTime = XisoDmi.DecodeUnixTime(masteringMarker, warnings, "Mastering marker");
            warnings.Add($"Unexpected Mastering Timestamp: {masteringMarker}.");
        }

        if (xgd == 1 && data[0x5FA] != 0xFF)
        {
            if (data[0x5FA] != 0x02)
                warnings.Add($"Unexpected value at 0x5FA: 0x{data[0x5FA]:X2}.");
        }
        else if (xgd > 1 && data[0x5FA] != 0x02)
        {
            warnings.Add($"Unexpected value at 0x5FA: 0x{data[0x5FA]:X2}.");
        }

        if (xgd == 1 && data[0x65F] != 0x01)
        {
            if (data[0x65F] != 0x02)
                warnings.Add($"Unexpected value at 0x65F: 0x{data[0x65F]:X2}.");
        }
        else if (xgd > 1 && data[0x65F] != 0x02)
        {
            warnings.Add($"Unexpected value at 0x65F: 0x{data[0x65F]:X2}.");
        }

        CheckReserved(data, warnings, xgd == 1 ? Xgd1ReservedRanges : xgd == 2 ? Xgd2ReservedRanges : Xgd3ReservedRanges);

        long layer1Offset = ((long)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12, 4)) * 2) - PsnBase + 1;
        List<SecuritySectorRangeEntry> ranges = ParseRanges(data, RangeTableOffset, layer1Offset);
        List<SecuritySectorRangeEntry> duplicateRanges = ParseRanges(data, ResponseTableOffset, layer1Offset);
        bool duplicateMatch = data.AsSpan(RangeTableOffset, RangeTableLength)
            .SequenceEqual(data.AsSpan(ResponseTableOffset, RangeTableLength));
        if (!duplicateMatch)
        {
            warnings.Add("Duplicated SS range does not match.");
        }

        List<DiscSecuritySectorRange> physicalRanges = [];
        int rangeCount = data[0x660];
        int limit = rangeCount is >= 1 and <= 23 ? rangeCount : 23;
        for (int i = 0; i < limit && i < ranges.Count; i++)
        {
            SecuritySectorRangeEntry entry = ranges[i];
            if (entry.StartPsn == 0 && entry.EndPsn == 0)
                continue;
            physicalRanges.Add(new DiscSecuritySectorRange(entry.StartPsn, entry.EndPsn));
        }

        string crc32 = Crc32Hex(data);
        string? redumpCrc = null;
        string? fixedAnglesCrc = null;
        string? internalCrc = null;
        string? abgx = null;
        if (xgd == 1)
        {
            byte[] fixedSs = data.AsSpan().ToArray();
            Array.Clear(fixedSs, 0x200, 0x2CF - 0x200);
            Array.Clear(fixedSs, 0x5DF, 0x5E7 - 0x5DF);
            Array.Clear(fixedSs, 0x5FA, 0x65F - 0x5FA);
            internalCrc = Crc32Hex(fixedSs);
        }
        else if (TryClean(data, ssv2: false, fix: false, out byte[] cleaned))
        {
            redumpCrc = Crc32Hex(cleaned);
            if (xgd == 2 && TryClean(data, ssv2: true, fix: false, out byte[] fixedSsv2))
                fixedAnglesCrc = Crc32Hex(fixedSsv2);
        }

        if (xgd == 2 || effective == 4)
        {
            byte[] abgxData = data.AsSpan().ToArray();
            if (xgd == 2)
                abgxData.AsSpan(0x200, 0x100).Fill(0xFF);
            else
                abgxData.AsSpan(0x20, 0xF4 - 0x20).Fill(0xFF);
            string abgxCrc = Crc32Hex(abgxData);
            abgx = $"SS_{abgxCrc}.bin";
            if (abgxData.AsSpan().SequenceEqual(data))
                warnings.Add("SS matches abgx360 internal hash (bad angles).");
        }

        string profile = ClassifyProfile(data, xgd, effective);

        return new SecuritySectorInfo
        {
            IsValid = true,
            XgdType = xgd,
            IsXgd3Ssv2 = isSsv2,
            EffectiveLayout = effective,
            System = system,
            Profile = profile,
            LayerBreakRaw = layerBreak,
            RangeCount = rangeCount,
            Pfi = pfi,
            Unknown1 = unknown1,
            Unknown2 = unknown2,
            Sha1Unknown = data.AsSpan(0x108, 0x13).ToArray(),
            CprMai = cprMai,
            CcrtVersion = ccrtVersion,
            CcrtCount = ccrtCount,
            EncryptedChallengeCount = encryptedCount,
            Xgd1Challenges = xgd1Challenges,
            Challenges = challenges,
            ResponseEntries = responses,
            Ranges = ranges,
            DuplicateRanges = duplicateRanges,
            SecuritySectorRanges = physicalRanges,
            DuplicateRangesMatch = duplicateMatch,
            SsCrc32 = crc32,
            RedumpCrc32 = redumpCrc,
            FixedAnglesCrc32 = fixedAnglesCrc,
            InternalCrc32 = internalCrc,
            AbgxFilename = abgx,
            MediaId = mediaId,
            Marker49E = xgd > 1 ? data[0x49E] : null,
            Marker4Ba = marker4Ba,
            Marker5Fa = data[0x5FA],
            Marker65F = data[0x65F],
            CreationFileTimeRaw = creationRaw,
            CreationTime = creationTime,
            AuthoringFileTimeRaw = authoringRaw,
            AuthoringTime = authoringTime,
            CertificateTime = certificateTime,
            MasteringFileTimeRaw = masteringRaw,
            MasteringTime = masteringTime,
            MasteringMarkerTime = masteringMarkerTime,
            CertificateGuid = data.AsSpan(0x427, 16).ToArray(),
            AuthoringGuid = data.AsSpan(0x43B, 16).ToArray(),
            UnknownGuid = data.AsSpan(0x4BB, 16).ToArray(),
            SsSha1A = data.AsSpan(0x4CB, 0x14).ToArray(),
            SsSignatureA = data.AsSpan(0x4DF, 0x100).ToArray(),
            MasteringGuid = data.AsSpan(0x5FB, 16).ToArray(),
            SsSha1B = data.AsSpan(0x60B, 0x14).ToArray(),
            SsSignatureB = data.AsSpan(0x61F, 0x40).ToArray(),
            Warnings = warnings.ToArray(),
        };
    }

    /// <summary>Reads and parses a 2048-byte security-sector file (for example <c>SS.bin</c>).</summary>
    public static SecuritySectorInfo ParseFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Security sector file not found: {path}", path);
        return Parse(File.ReadAllBytes(path));
    }

    /// <summary>
    /// Returns a fixed-angle cleaned copy of a 2048-byte XGD1/XGD2/XGD3 security
    /// sector. XGD2 defaults to the Redump SSv1 profile; <paramref name="ssv2"/>
    /// selects fixed-angle SSv2 values. <paramref name="fix"/> zeroes stray
    /// challenge data in XGD1 sectors.
    /// </summary>
    /// <exception cref="InvalidDataException">Wrong size or unknown layer break.</exception>
    public static byte[] Clean(ReadOnlySpan<byte> sector, bool ssv2 = false, bool fix = false,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        if (sector.Length != SsSize)
        {
            throw new InvalidDataException($"Invalid SS: expected {SsSize} bytes, got {sector.Length}.");
        }

        if (!TryClean(sector, ssv2, fix, out byte[] result))
        {
            uint layerBreak = ReadUInt24BigEndian(sector[13..16]);
            throw new InvalidDataException(
                $"Invalid SS: unknown layer break 0x{layerBreak:X6}.");
        }

        return result;
    }

    /// <summary>
    /// Repairs a 2048-byte XGD2/XGD3 security sector using the decrypted
    /// challenge-response table and rewrites mismatched CD/response fields.
    /// XGD1, malformed/Kreon XGD3, reserved-byte contamination and unsupported
    /// layouts are rejected with <see cref="InvalidDataException"/>.
    /// </summary>
    public static byte[] Repair(ReadOnlySpan<byte> sector, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        if (sector.Length != SsSize)
        {
            throw new InvalidDataException($"Invalid SS: expected {SsSize} bytes, got {sector.Length}.");
        }

        byte[] data = sector.ToArray();
        uint layerBreak = ReadUInt24BigEndian(data.AsSpan(13, 3));
        int xgd = layerBreak switch
        {
            0x2033AF => throw new InvalidDataException("Cannot repair XGD1 SS."),
            0x20339F => 2,
            0x238E0F => 3,
            _ => throw new InvalidDataException($"Not a valid SS: bad layer break 0x{layerBreak:X6}."),
        };

        if (xgd == 3 && data.AsSpan(0x20, 72).IndexOfAnyExcept((byte)0) < 0)
        {
            throw new InvalidDataException("Cannot repair bad XGD3 SS (empty SSv2 table).");
        }

        CheckZeroReservedOrThrow(data, xgd == 2 ? Xgd2ReservedRanges : Xgd3ReservedRanges, xgd);
        return RepairCore(data, xgd, applyFixedAngles: false);
    }

    /// <summary>
    /// Rebuilds a 2048-byte Redump-style SS from a raw 2064-byte lead-out sector
    /// (12-byte prefix + 2048-byte SS): extracts <c>CPR_MAI</c>, descrambles the
    /// range indices, rebuilds both range tables, repairs the challenge table and
    /// applies fixed-angle cleaning.
    /// </summary>
    public static byte[] Rebuild(ReadOnlySpan<byte> rawSector, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        if (rawSector.Length < RawSectorSize)
        {
            throw new InvalidDataException(
                $"Not a valid raw SS: expected {RawSectorSize} bytes, got {rawSector.Length}.");
        }

        byte[] raw = rawSector[..RawSectorSize].ToArray();
        uint layerBreak = ReadUInt24BigEndian(raw.AsSpan(0x19, 3));
        int xgd = layerBreak switch
        {
            0x2033AF => 1,
            0x20339F => 2,
            0x238E0F => 3,
            _ => throw new InvalidDataException($"Not a valid SS: bad layer break 0x{layerBreak:X6}."),
        };

        if (xgd == 2)
            CheckZeroReservedOrThrow(raw, Xgd2RawReservedRanges, 2, "rebuild");
        else if (xgd == 3)
            CheckZeroReservedOrThrow(raw, Xgd3RawReservedRanges, 3, "rebuild");

        byte[] cprMai = raw.AsSpan(0x07, 4).ToArray();
        byte[] data = raw.AsSpan(0x0C, SsSize).ToArray();
        if (xgd == 3)
            cprMai.CopyTo(data, 0x0F0);
        else
            cprMai.CopyTo(data, 0x2D0);

        byte[] scramble = data.AsSpan(ResponseTableOffset, 0xD0).ToArray();
        for (int i = 0; i < scramble.Length; i++)
            scramble[i] ^= cprMai[i % 4];

        byte[] scrambledTable = data.AsSpan(RangeTableOffset, RangeTableLength).ToArray();
        byte[] ssRange = new byte[RangeTableLength];
        for (int i = 0; i < RangeTableLength; i++)
        {
            int index = scramble[i];
            if (index >= RangeTableLength)
            {
                throw new InvalidDataException(
                    $"Cannot rebuild SS: descrambled range index {index} is out of bounds.");
            }

            ssRange[i] = scrambledTable[index];
        }

        ssRange.CopyTo(data, RangeTableOffset);
        ssRange.CopyTo(data, ResponseTableOffset);

        if (xgd < 2)
            return data;

        if (data[0x300] != 2)
            throw new InvalidDataException($"Cannot safely repair with unexpected CCRT Version: 0x{data[0x300]:X2}.");
        if (data[0x301] != 21)
            throw new InvalidDataException($"Cannot safely repair with unexpected CCRT Count: 0x{data[0x301]:X2}.");
        if (data[0x65F] != 2)
            throw new InvalidDataException($"Cannot safely repair with unexpected value at 0x65F: 0x{data[0x65F]:X2}.");
        if (data[0x49E] != 4)
            throw new InvalidDataException($"Cannot safely repair with unexpected value at 0x49E: 0x{data[0x49E]:X2}.");
        if (!data.AsSpan(RangeTableOffset, RangeTableLength)
                .SequenceEqual(data.AsSpan(ResponseTableOffset, RangeTableLength)))
        {
            throw new InvalidDataException("Cannot safely repair when duplicated SS range does not match.");
        }

        byte[] repaired = RepairCore(data, xgd, applyFixedAngles: true);
        if (!TryClean(repaired, ssv2: true, fix: false, out byte[] cleaned))
        {
            throw new InvalidDataException("Cannot clean rebuilt SS.");
        }

        return cleaned;
    }

    /// <summary>Alias for <see cref="Rebuild(ReadOnlySpan{byte}, XisoLogOptions?)"/> making the raw input explicit.</summary>
    public static byte[] RebuildFromRaw(ReadOnlySpan<byte> rawSector, XisoLogOptions? log = null) =>
        Rebuild(rawSector, log);

    private static SecuritySectorPfi ParsePfi(byte[] data, int xgd, List<string> warnings)
    {
        int version = data[0] & 0xF;
        int bookType = (data[0] >> 4) & 0xF;
        int maximumRate = data[1] & 0xF;
        int discSize = (data[1] >> 4) & 0xF;
        int layerType = data[2] & 0xF;
        int path = (data[2] >> 4) & 1;
        int layerCount1 = (data[2] >> 5) & 1;
        int layerCount2 = (data[2] >> 6) & 1;
        int reserved = (data[2] >> 7) & 1;
        int trackDensity = data[3] & 0xF;
        int linearDensity = (data[3] >> 4) & 0xF;

        if (version != 0x1) warnings.Add($"Unexpected PFI version: 0x{version:X2}.");
        if ((xgd == 1 && bookType != 0xD) || (xgd != 1 && bookType != 0xE))
            warnings.Add($"Unexpected PFI book type: 0x{bookType:X2}.");
        if (maximumRate != 0xF) warnings.Add($"Unexpected PFI maximum rate: 0x{maximumRate:X2}.");
        if (discSize != 0x0) warnings.Add($"Unexpected PFI disc size: 0x{discSize:X2}.");
        if (layerType != 0x1) warnings.Add($"Unexpected PFI layer type: 0x{layerType:X2}.");
        if (path != 0x1) warnings.Add("Unexpected PFI path bit unset.");
        if (layerCount1 != 1 || layerCount2 != 0)
            warnings.Add($"Unexpected PFI layer count: 0b{layerCount2}{layerCount1}.");
        if (reserved != 0x0) warnings.Add("Unexpected PFI reserved bit set.");
        if (trackDensity != 0x0) warnings.Add($"Unexpected PFI track density: 0x{trackDensity:X2}.");
        if (linearDensity != 0x1) warnings.Add($"Unexpected PFI linear density: 0x{linearDensity:X2}.");

        uint dataStartRaw = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4, 4));
        uint dataFinalRaw = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8, 4));
        uint layer0EndRaw = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12, 4));
        long lbaStart = dataStartRaw - PsnBase;
        long lbaLayerBreak = layer0EndRaw - PsnBase;
        long layer1Complement = (~((long)layer0EndRaw + 1)) & 0xFFFFFF;
        long layer1Size = dataFinalRaw - layer1Complement;
        long lbaDataFinal = lbaLayerBreak + layer1Size;
        if (dataStartRaw < PsnBase)
            warnings.Add($"Unexpected PFI data start PSN: 0x{dataStartRaw:X}.");
        if (layer1Size <= 0)
            warnings.Add($"Unexpected PFI layer-1 size: {layer1Size}.");

        int bcaReserved = data[0x10] & 0x7F;
        int bca = (data[0x10] >> 7) & 1;
        if (bcaReserved != 0) warnings.Add($"Unexpected reserved byte set: 0x{bcaReserved:X2}.");
        if (bca != 0) warnings.Add("Unexpected BCA bit set.");

        return new SecuritySectorPfi
        {
            Version = version,
            BookType = bookType,
            MaximumRate = maximumRate,
            DiscSize = discSize,
            LayerType = layerType,
            Path = path,
            LayerCount = (layerCount2 << 1) | layerCount1,
            Reserved = reserved,
            TrackDensity = trackDensity,
            LinearDensity = linearDensity,
            BcaReserved = bcaReserved,
            Bca = bca,
            LbaDataStart = lbaStart,
            LbaLayerBreak = lbaLayerBreak,
            LbaDataFinal = lbaDataFinal,
        };
    }

    private static void ParseXgd1Challenges(byte[] data, byte[] cprMai, List<string> warnings,
        out int encryptedCount, List<Xgd1ChallengeEntry> entries)
    {
        encryptedCount = 0;
        for (int offset = 0x302; offset < 0x3FF; offset += 11)
        {
            if (data.AsSpan(offset, 11).IndexOfAnyExcept((byte)0) >= 0)
                encryptedCount++;
        }

        byte[] keySource = SHA1.HashData(data.AsSpan(1183, 44));
        byte[] key = keySource[..7];
        byte[] s = new byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte)i;
        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) % 256;
            (s[i], s[j]) = (s[j], s[i]);
        }

        byte[] output = new byte[253];
        int x = 0;
        int y = 0;
        for (int pos = 0; pos < output.Length; pos++)
        {
            x = (x + 1) % 256;
            y = (y + s[x]) % 256;
            (s[x], s[y]) = (s[y], s[x]);
            output[pos] = (byte)(data[770 + pos] ^ s[(s[x] + s[y]) % 256]);
        }

        bool validChallengeFound = false;
        byte[] firstChallengeValue = new byte[4];
        for (int i = 0; i < 253; i += 11)
        {
            byte type = output[i];
            uint value = BinaryPrimitives.ReadUInt32BigEndian(output.AsSpan(i + 2, 4));
            if (type == 0x01)
            {
                if (!validChallengeFound)
                {
                    output.AsSpan(i + 2, 4).CopyTo(firstChallengeValue);
                    validChallengeFound = true;
                }
                else if (!firstChallengeValue.AsSpan().SequenceEqual(cprMai))
                {
                    warnings.Add("Invalid Challenge Value.");
                }
            }
            else if (type != 0x02 && type != 0x03 && (type & 0xF0) != 0xF0)
            {
                warnings.Add($"Unexpected Challenge ID: 0x{type:X2}.");
            }

            entries.Add(new Xgd1ChallengeEntry(
                type,
                output[i + 1],
                value,
                output[i + 6],
                BinaryPrimitives.ReadUInt32BigEndian(output.AsSpan(i + 7, 4)),
                output.AsSpan(i, 11).ToArray()));
        }

        if (!validChallengeFound)
            warnings.Add("No valid challenge entries.");

        for (int i = 0; i < 23; i++)
        {
            int offset = RangeTableOffset + (i * 9);
            int matches = 0;
            for (int entry = 0; entry < entries.Count; entry++)
            {
                if (data[offset + 1] == entries[entry].ChallengeId)
                    matches++;
            }

            if (matches == 0) warnings.Add($"No matching response ID for range entry {i + 1}.");
            else if (matches > 1) warnings.Add($"More than one matching response ID for range entry {i + 1}.");

            if (i >= 16 && data[offset] != 0 && (data[offset] & 0xF0) != 0xF0)
                warnings.Add($"Unexpected Challenge ID in range table entry {i + 1}.");
        }
    }

    private static void ParseXgd2Challenges(byte[] data, int effective, byte[] cprMai, List<string> warnings,
        out int encryptedCount, List<Xgd2ChallengeEntry> challenges, List<SecurityResponseEntry> responses)
    {
        byte[] decrypted = DecryptChallengeTable(data);
        encryptedCount = 0;
        for (int offset = ChallengeTableOffset; offset < 0x400; offset += 12)
        {
            if (data.AsSpan(offset, 12).IndexOfAnyExcept((byte)0) >= 0)
                encryptedCount++;
        }

        if (encryptedCount != 21)
            warnings.Add($"Unexpected encrypted challenge count: {encryptedCount}.");

        bool ct01Conflict = false;
        int ct01Count = 0;
        uint ct01FirstCd = 0;
        for (int i = 0; i < encryptedCount; i++)
        {
            int offset = i * 12;
            if (offset + 12 > decrypted.Length) break;
            Xgd2ChallengeEntry entry = new(
                decrypted[offset],
                decrypted[offset + 1],
                decrypted[offset + 2],
                decrypted[offset + 3],
                BinaryPrimitives.ReadUInt32BigEndian(decrypted.AsSpan(offset + 4, 4)),
                BinaryPrimitives.ReadUInt32BigEndian(decrypted.AsSpan(offset + 8, 4)),
                (decrypted[offset + 10] << 8) | decrypted[offset + 11]);
            challenges.Add(entry);

            if (entry.ChallengeType == 0x01)
            {
                ct01Count++;
                if (ct01Count == 1)
                {
                    ct01FirstCd = entry.ChallengeData;
                }
                else if (entry.ChallengeData != ct01FirstCd)
                {
                    ct01Conflict = true;
                    warnings.Add("CT01 conflict.");
                }
            }
        }

        if (!ct01Conflict && ct01FirstCd != BinaryPrimitives.ReadUInt32BigEndian(cprMai))
        {
            warnings.Add($"CPR_MAI mismatch, CCRT contains: 0x{ct01FirstCd:X4}.");
        }

        int responseDataOffset = effective == 4 ? 0x20 : 0x200;
        int responseCount = 0;
        for (int i = 0; i < 23; i++)
        {
            int offset = ResponseTableOffset + (i * 9);
            if (data.AsSpan(offset, 9).IndexOfAnyExcept((byte)0) >= 0)
                responseCount++;
        }

        for (int i = 0; i < responseCount; i++)
        {
            int tableOffset = ResponseTableOffset + (i * 9);
            if ((data[tableOffset] & 0xF0) == 0xF0)
                continue;

            int dataOffset = responseDataOffset + (i * 9);
            byte[] cd = data.AsSpan(dataOffset, 4).ToArray();
            byte[] response = data.AsSpan(dataOffset + 4, 5).ToArray();
            responses.Add(new SecurityResponseEntry(
                i,
                data[tableOffset],
                data[tableOffset + 1],
                data[tableOffset + 2],
                data.AsSpan(tableOffset + 3, 6).ToArray(),
                BinaryPrimitives.ReadUInt32BigEndian(cd),
                response,
                (response[1] << 8) | response[0],
                (response[4] << 8) | response[3]));
        }

        const byte allowed1 = 0x01;
        const byte allowedE0 = 0xE0;
        const byte allowed14 = 0x14;
        const byte allowed15 = 0x15;
        const byte allowed24 = 0x24;
        const byte allowed25 = 0x25;
        foreach (Xgd2ChallengeEntry challenge in challenges)
        {
            if (challenge.ChallengeType is not (allowed1 or allowedE0 or allowed14 or allowed15 or allowed24 or allowed25) &&
                (challenge.ChallengeType & 0xF0) != 0xF0)
            {
                warnings.Add($"Unexpected CT {challenge.ChallengeType:X2}.");
            }
        }

        bool isKreonSs = effective == 3 ||
                         (data[555] == 0 && data[556] == 0 && data[564] == 0 && data[565] == 0 &&
                          data[573] == 0 && data[574] == 0 && data[582] == 0 && data[583] == 0);
        foreach (SecurityResponseEntry responseEntry in responses)
        {
            foreach (Xgd2ChallengeEntry challenge in challenges)
            {
                if (challenge.ChallengeId != responseEntry.ChallengeId)
                    continue;

                if ((challenge.ChallengeType == 0x15 && responseEntry.ResponseType != 0x01) ||
                    (challenge.ChallengeType == 0x14 && responseEntry.ResponseType != 0x03) ||
                    (challenge.ChallengeType == 0x25 && responseEntry.ResponseType != 0x05) ||
                    (challenge.ChallengeType == 0x24 && responseEntry.ResponseType != 0x07))
                {
                    warnings.Add("Mismatched CT/RT.");
                }

                if (challenge.ChallengeType is 0xE0 or 0x01)
                {
                    if (responseEntry.Response.AsSpan().IndexOfAnyExcept((byte)0) >= 0)
                        warnings.Add($"Unexpected non-zero data in challenge {challenge.ChallengeType:X2}.");
                }
                else if (challenge.ChallengeType is 0x24 or 0x25)
                {
                    bool zeroedAngles = false;
                    if (challenge.ChallengeData != responseEntry.ChallengeData)
                    {
                        warnings.Add($"Mismatched CD for CID {responseEntry.ChallengeId:X2}.");
                        if (responseEntry.ChallengeData == 0)
                            zeroedAngles = true;
                    }

                    if (challenge.Angle > 359)
                        warnings.Add("Invalid angle (>359deg) in challenge.");
                    if (effective != 3 && (responseEntry.Angle > 359 || responseEntry.Angle2 > 359))
                        warnings.Add("Invalid angle (>359deg) in response.");
                    int angleDiff = AngleDistance(responseEntry.Angle, challenge.Angle);
                    if (!zeroedAngles && angleDiff > 9)
                        warnings.Add($"Angle {responseEntry.Angle} varies significantly from expected {challenge.Angle}.");
                    int angle2Diff = AngleDistance(responseEntry.Angle2, challenge.Angle);
                    if (!zeroedAngles && effective != 3 && (effective != 2 || !isKreonSs) && angle2Diff > 9)
                        warnings.Add($"Angle2 {responseEntry.Angle2} varies significantly from expected {challenge.Angle}.");
                    if (responseEntry.Angle != responseEntry.Angle2 && responseEntry.Angle == 0 &&
                        responseEntry.Angle2 == 359)
                    {
                        warnings.Add("SS has been fixed by abgx for iXtreme 1.4 compatibility reasons.");
                    }
                    else if (effective != 3 && responseEntry.Angle != responseEntry.Angle2 && !isKreonSs)
                    {
                        warnings.Add(
                            $"Mismatched angles in response: {responseEntry.Angle} vs {responseEntry.Angle2}.");
                    }

                    break;
                }
                else
                {
                    byte[] challengeResponse = [(byte)(challenge.Response >> 24), (byte)(challenge.Response >> 16),
                        (byte)(challenge.Response >> 8), (byte)challenge.Response];
                    if (challenge.ChallengeData != responseEntry.ChallengeData &&
                        !challengeResponse.AsSpan().SequenceEqual(responseEntry.Response.AsSpan(0, 4)))
                    {
                        warnings.Add($"Mismatched CD and Response for CID {responseEntry.ChallengeId:X2}.");
                    }
                    else if (challenge.ChallengeData != responseEntry.ChallengeData)
                    {
                        warnings.Add($"Mismatched CD for CID {responseEntry.ChallengeId:X2}.");
                    }
                    else if (!challengeResponse.AsSpan().SequenceEqual(responseEntry.Response.AsSpan(0, 4)))
                    {
                        warnings.Add($"Mismatched Response for CID {responseEntry.ChallengeId:X2}.");
                    }

                    break;
                }
            }
        }
    }

    private static int AngleDistance(int responseAngle, int challengeAngle)
    {
        int delta = (responseAngle - challengeAngle) % 360;
        if (delta < 0)
            delta += 360;
        return delta > 180 ? 360 - delta : delta;
    }

    private static byte[] DecryptChallengeTable(byte[] data)
    {
        byte[] decrypted = new byte[252];
        byte[] iv = new byte[16];
        byte[] block = new byte[16];
        byte[] plain = new byte[16];
        using Aes aes = Aes.Create();
        aes.Key = ChallengeAesKey;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using ICryptoTransform decryptor = aes.CreateDecryptor();
        for (int i = 0; i < 15; i++)
        {
            data.AsSpan(ChallengeTableOffset + (i * 16), 16).CopyTo(block);
            decryptor.TransformBlock(block, 0, 16, plain, 0);
            for (int j = 0; j < 16; j++)
                plain[j] ^= iv[j];
            plain.CopyTo(decrypted, i * 16);
            block.CopyTo(iv, 0);
        }

        // The final 12 bytes are stored verbatim in the reference layout.
        data.AsSpan(ChallengeTableOffset + (15 * 16), 12).CopyTo(decrypted.AsSpan(240, 12));
        return decrypted;
    }

    private static List<SecuritySectorRangeEntry> ParseRanges(byte[] data, int baseOffset, long layer1Offset)
    {
        List<SecuritySectorRangeEntry> entries = new(23);
        for (int i = 0; i < 23; i++)
        {
            int offset = baseOffset + (i * 9);
            long start = ReadUInt24BigEndian(data.AsSpan(offset + 3, 3));
            long end = ReadUInt24BigEndian(data.AsSpan(offset + 6, 3));
            long layer1Start = layer1Offset - ((~start) & 0xFFFFFF);
            long layer1End = layer1Offset - ((~end) & 0xFFFFFF);
            entries.Add(new SecuritySectorRangeEntry(
                i + 1,
                start,
                end,
                start - PsnBase,
                end - PsnBase,
                layer1Start,
                layer1End));
        }

        return entries;
    }

    private static string ClassifyProfile(byte[] data, int xgd, int effective)
    {
        if (xgd == 1)
            return "XGD1";
        if (xgd == 2)
        {
            if (data[552] == 0x01 && data[553] == 0x00 && data[555] == 0x00 && data[556] == 0x00 &&
                data[561] == 0x5B && data[562] == 0x00 && data[564] == 0x00 && data[565] == 0x00 &&
                data[570] == 0xB5 && data[571] == 0x00 && data[573] == 0x00 && data[574] == 0x00 &&
                data[579] == 0x0F && data[580] == 0x01 && data[582] == 0x00 && data[583] == 0x00)
            {
                return "Cleaned Kreon-style SS (Redump hash)";
            }

            if (data[552] == 0x01 && data[553] == 0x00 && data[555] == 0x01 && data[556] == 0x00 &&
                data[561] == 0x5B && data[562] == 0x00 && data[564] == 0x5B && data[565] == 0x00 &&
                data[570] == 0xB5 && data[571] == 0x00 && data[573] == 0xB5 && data[574] == 0x00 &&
                data[579] == 0x0F && data[580] == 0x01 && data[582] == 0x0F && data[583] == 0x01)
            {
                return "Cleaned 0800-style SS (Fixed angles)";
            }

            bool isKreon = IsKreonProfile(data);
            if (isKreon && data[552] == 0x00 && data[553] == 0x00 && data[561] == 0x00 &&
                data[562] == 0x00 && data[570] == 0x00 && data[571] == 0x00 && data[579] == 0x00 &&
                data[580] == 0x00)
            {
                isKreon = false;
            }

            return isKreon ? "Raw Kreon-style SS (Raw SSv1)" : "Raw 0800-style SS (Raw SSv2)";
        }

        if (effective == 4)
        {
            if (data[72] == 0x01 && data[73] == 0x00 && data[75] == 0x01 && data[76] == 0x00 &&
                data[81] == 0x5B && data[82] == 0x00 && data[84] == 0x5B && data[85] == 0x00 &&
                data[90] == 0xB5 && data[91] == 0x00 && data[93] == 0xB5 && data[94] == 0x00 &&
                data[99] == 0x0F && data[100] == 0x01 && data[102] == 0x0F && data[103] == 0x01)
            {
                return "Cleaned SSv2 (Redump hash)";
            }

            bool isKreon = data[75] == 0 && data[76] == 0 && data[84] == 0 && data[85] == 0 &&
                           data[93] == 0 && data[94] == 0 && data[102] == 0 && data[103] == 0;
            if (isKreon && data[72] == 0 && data[73] == 0 && data[81] == 0 && data[82] == 0 &&
                data[90] == 0 && data[91] == 0 && data[99] == 0 && data[100] == 0)
            {
                isKreon = false;
            }

            return isKreon ? "Raw Kreon-style SS (SSv1)" : "Raw 0800-style SS (SSv2)";
        }

        if (data[552] == 0x01 && data[553] == 0x00 && data[561] == 0x5B && data[562] == 0x00 &&
            data[570] == 0xB5 && data[571] == 0x00 && data[579] == 0x0F && data[580] == 0x00)
        {
            return "Cleaned Kreon-style invalid SS (Bad Redump hash)";
        }

        return "Raw Kreon-style invalid SS";
    }

    private static bool IsKreonProfile(byte[] data) =>
        data[555] == 0 && data[556] == 0 && data[564] == 0 && data[565] == 0 &&
        data[573] == 0 && data[574] == 0 && data[582] == 0 && data[583] == 0;

    private static bool TryClean(ReadOnlySpan<byte> sector, bool ssv2, bool fix, out byte[] result)
    {
        byte[] data = sector.ToArray();
        uint layerBreak = ReadUInt24BigEndian(data.AsSpan(13, 3));
        switch (layerBreak)
        {
            case 0x2033AF:
                if (fix)
                    data.AsSpan(0x200, 0x2D0 - 0x200).Clear();
                result = data;
                return true;
            case 0x20339F:
                data[552] = 0x01;
                data[553] = 0x00;
                data[555] = ssv2 ? (byte)0x01 : (byte)0x00;
                data[556] = 0x00;
                data[561] = 0x5B;
                data[562] = 0x00;
                data[564] = ssv2 ? (byte)0x5B : (byte)0x00;
                data[565] = 0x00;
                data[570] = 0xB5;
                data[571] = 0x00;
                data[573] = ssv2 ? (byte)0xB5 : (byte)0x00;
                data[574] = 0x00;
                data[579] = 0x0F;
                data[580] = 0x01;
                data[582] = ssv2 ? (byte)0x0F : (byte)0x00;
                data[583] = ssv2 ? (byte)0x01 : (byte)0x00;
                result = data;
                return true;
            case 0x238E0F:
                if (data.AsSpan(0x20, 72).IndexOfAnyExcept((byte)0) >= 0)
                {
                    data[72] = 0x01;
                    data[73] = 0x00;
                    data[75] = 0x01;
                    data[76] = 0x00;
                    data[81] = 0x5B;
                    data[82] = 0x00;
                    data[84] = 0x5B;
                    data[85] = 0x00;
                    data[90] = 0xB5;
                    data[91] = 0x00;
                    data[93] = 0xB5;
                    data[94] = 0x00;
                    data[99] = 0x0F;
                    data[100] = 0x01;
                    data[102] = 0x0F;
                    data[103] = 0x01;
                }
                else
                {
                    data[552] = 0x01;
                    data[553] = 0x00;
                    data[561] = 0x5B;
                    data[562] = 0x00;
                    data[570] = 0xB5;
                    data[571] = 0x00;
                    data[579] = 0x0F;
                    data[580] = 0x01;
                }

                result = data;
                return true;
            default:
                result = [];
                return false;
        }
    }

    private static byte[] RepairCore(byte[] data, int xgd, bool applyFixedAngles)
    {
        if (data[0x300] != 2)
            throw new InvalidDataException($"Cannot safely repair with unexpected CCRT Version: 0x{data[0x300]:X2}.");
        if (data[0x301] != 21)
            throw new InvalidDataException($"Cannot safely repair with unexpected CCRT Count: 0x{data[0x301]:X2}.");
        if (data[0x65F] != 0x02)
            throw new InvalidDataException($"Cannot safely repair with unexpected value at 0x65F: 0x{data[0x65F]:X2}.");
        if (data[0x49E] != 0x04)
            throw new InvalidDataException($"Cannot safely repair with unexpected value at 0x49E: 0x{data[0x49E]:X2}.");
        if (!data.AsSpan(RangeTableOffset, RangeTableLength)
                .SequenceEqual(data.AsSpan(ResponseTableOffset, RangeTableLength)))
        {
            throw new InvalidDataException("Cannot safely repair when duplicated SS range does not match.");
        }

        byte[] cprMai = data.AsSpan(xgd == 3 ? 0x0F0 : 0x2D0, 4).ToArray();
        byte[] good = data.AsSpan().ToArray();
        int responseDataOffset = xgd == 3 ? 0x20 : 0x200;

        byte[] decrypted = DecryptChallengeTable(data);
        int encryptedCount = 0;
        for (int offset = ChallengeTableOffset; offset < 0x400; offset += 12)
        {
            if (data.AsSpan(offset, 12).IndexOfAnyExcept((byte)0) >= 0)
                encryptedCount++;
        }

        if (encryptedCount != 21)
        {
            throw new InvalidDataException(
                $"Cannot safely repair with unexpected encrypted challenge count: {encryptedCount}.");
        }

        List<Xgd2ChallengeEntry> challenges = [];
        int ct01Count = 0;
        uint ct01FirstCd = 0;
        for (int i = 0; i < encryptedCount; i++)
        {
            int offset = i * 12;
            Xgd2ChallengeEntry entry = new(
                decrypted[offset],
                decrypted[offset + 1],
                decrypted[offset + 2],
                decrypted[offset + 3],
                BinaryPrimitives.ReadUInt32BigEndian(decrypted.AsSpan(offset + 4, 4)),
                BinaryPrimitives.ReadUInt32BigEndian(decrypted.AsSpan(offset + 8, 4)),
                (decrypted[offset + 10] << 8) | decrypted[offset + 11]);
            challenges.Add(entry);
            if (entry.ChallengeType == 0x01)
            {
                ct01Count++;
                if (ct01Count == 1)
                {
                    ct01FirstCd = entry.ChallengeData;
                }
                else if (entry.ChallengeData != ct01FirstCd)
                {
                    throw new InvalidDataException("Cannot safely repair CT01 conflict.");
                }
            }
        }

        if (ct01FirstCd != BinaryPrimitives.ReadUInt32BigEndian(cprMai))
        {
            throw new InvalidDataException(
                $"Cannot safely repair: CCRT (0x{ct01FirstCd:X4}) does not match expected CPR_MAI (0x{BinaryPrimitives.ReadUInt32BigEndian(cprMai):X4}).");
        }

        const byte allowed1 = 0x01;
        const byte allowedE0 = 0xE0;
        const byte allowed14 = 0x14;
        const byte allowed15 = 0x15;
        const byte allowed24 = 0x24;
        const byte allowed25 = 0x25;
        foreach (Xgd2ChallengeEntry challenge in challenges)
        {
            if (challenge.ChallengeType is not (allowed1 or allowedE0 or allowed14 or allowed15 or allowed24 or allowed25) &&
                (challenge.ChallengeType & 0xF0) != 0xF0)
            {
                throw new InvalidDataException(
                    $"Cannot safely repair unexpected CT {challenge.ChallengeType:X2}.");
            }
        }

        int responseCount = 0;
        for (int i = 0; i < 23; i++)
        {
            int offset = ResponseTableOffset + (i * 9);
            if (data.AsSpan(offset, 9).IndexOfAnyExcept((byte)0) >= 0)
                responseCount++;
        }

        List<MutableResponse> responseEntries = [];
        for (int i = 0; i < responseCount; i++)
        {
            int tableOffset = ResponseTableOffset + (i * 9);
            if ((data[tableOffset] & 0xF0) == 0xF0)
                continue;
            int dataOffset = responseDataOffset + (i * 9);
            responseEntries.Add(new MutableResponse(
                i,
                data[tableOffset],
                data[tableOffset + 1],
                data.AsSpan(dataOffset, 4).ToArray(),
                data.AsSpan(dataOffset + 4, 5).ToArray()));
        }

        foreach (MutableResponse response in responseEntries)
        {
            foreach (Xgd2ChallengeEntry challenge in challenges)
            {
                if (challenge.ChallengeId != response.ChallengeId)
                    continue;

                if ((challenge.ChallengeType == 0x15 && response.ResponseType != 0x01) ||
                    (challenge.ChallengeType == 0x14 && response.ResponseType != 0x03) ||
                    (challenge.ChallengeType == 0x25 && response.ResponseType != 0x05) ||
                    (challenge.ChallengeType == 0x24 && response.ResponseType != 0x07))
                {
                    throw new InvalidDataException("Do not currently support repairing mismatched CT/RT.");
                }

                if (challenge.ChallengeType is 0xE0 or 0x01)
                    break;

                byte[] challengeCd = [(byte)(challenge.ChallengeData >> 24),
                    (byte)(challenge.ChallengeData >> 16), (byte)(challenge.ChallengeData >> 8),
                    (byte)challenge.ChallengeData];
                byte[] challengeResponse = [(byte)(challenge.Response >> 24),
                    (byte)(challenge.Response >> 16), (byte)(challenge.Response >> 8),
                    (byte)challenge.Response];

                if (challenge.ChallengeType is 0x24 or 0x25)
                {
                    if (challenge.Angle > 359)
                        throw new InvalidDataException("Cannot safely repair with invalid angle (>359deg) in challenge.");
                    int angle = (response.Response[1] << 8) | response.Response[0];
                    int angle2 = (response.Response[4] << 8) | response.Response[3];
                    if (angle > 359 || angle2 > 359)
                        throw new InvalidDataException("Cannot safely repair with invalid angle (>359deg) in response.");
                    if (!challengeCd.AsSpan().SequenceEqual(response.ChallengeData))
                    {
                        Logger.LogWarn($"warning: fixing mismatched CD for CID {response.ChallengeId:X2}.");
                        response.ChallengeData = challengeCd;
                        if (challengeCd.AsSpan().IndexOfAnyExcept((byte)0) < 0)
                            Logger.LogWarn("warning: SS contains zeroed angle; raw SS is useless.");
                    }

                    break;
                }

                bool cdMismatch = !challengeCd.AsSpan().SequenceEqual(response.ChallengeData);
                bool responseMismatch = !challengeResponse.AsSpan()
                    .SequenceEqual(response.Response.AsSpan(0, 4));
                if (cdMismatch && responseMismatch)
                {
                    Logger.LogWarn($"info: fixing mismatched CD and Response for CID {response.ChallengeId:X2}.");
                    response.ChallengeData = challengeCd;
                    challengeResponse.CopyTo(response.Response, 0);
                }
                else if (cdMismatch)
                {
                    Logger.LogWarn($"info: fixing mismatched CD for CID {response.ChallengeId:X2}.");
                    response.ChallengeData = challengeCd;
                }
                else if (responseMismatch)
                {
                    Logger.LogWarn($"info: fixing mismatched Response for CID {response.ChallengeId:X2}.");
                    challengeResponse.CopyTo(response.Response, 0);
                }

                break;
            }
        }

        foreach (MutableResponse response in responseEntries)
        {
            int dataOffset = responseDataOffset + (response.Index * 9);
            response.ChallengeData.CopyTo(good, dataOffset);
            response.Response.CopyTo(good, dataOffset + 4);
        }

        if (applyFixedAngles && !TryClean(good, ssv2: true, fix: false, out good))
        {
            throw new InvalidDataException("Cannot clean rebuilt SS.");
        }

        return good;
    }

    private static void CheckReserved(byte[] data, List<string> warnings, (int Start, int End)[] ranges)
    {
        foreach ((int start, int end) in ranges)
        {
            if (data.AsSpan(start, end - start).IndexOfAnyExcept((byte)0) >= 0)
            {
                warnings.Add("Unexpected data in reserved bytes.");
                return;
            }
        }
    }

    private static void CheckZeroReservedOrThrow(byte[] data, (int Start, int End)[] ranges, int xgd,
        string? action = null)
    {
        foreach ((int start, int end) in ranges)
        {
            if (data.AsSpan(start, end - start).IndexOfAnyExcept((byte)0) >= 0)
            {
                if (string.Equals(action, "rebuild", StringComparison.Ordinal))
                    throw new InvalidDataException($"Cannot safely rebuild unexpected XGD{xgd} SS.");
                throw new InvalidDataException($"Cannot safely repair unexpected XGD{xgd} SS.");
            }
        }
    }

    private static uint ReadUInt24BigEndian(ReadOnlySpan<byte> value) =>
        ((uint)value[0] << 16) | ((uint)value[1] << 8) | value[2];

    private static string Crc32Hex(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
            crc = (crc >> 8) ^ Crc32Table[(crc ^ b) & 0xFF];
        return (~crc).ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static uint[] BuildCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            table[i] = value;
        }

        return table;
    }

    private sealed class MutableResponse
    {
        internal MutableResponse(int index, byte responseType, byte challengeId, byte[] challengeData,
            byte[] response)
        {
            Index = index;
            ResponseType = responseType;
            ChallengeId = challengeId;
            ChallengeData = challengeData;
            Response = response;
        }

        internal int Index { get; }
        internal byte ResponseType { get; }
        internal byte ChallengeId { get; }
        internal byte[] ChallengeData { get; set; }
        internal byte[] Response { get; }
    }
}
