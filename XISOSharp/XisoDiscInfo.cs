using System.Globalization;
using XISOSharp.BlockDevice;
using XISOSharp.Interfaces;
using XISOSharp.Models;

using XISOSharp.Logging;

namespace XISOSharp;

/// <summary>
/// Redump/XGD disc-layout inspector: reports the video and game partition
/// ranges, PFI/layer-break, embedded security-sector ranges and size
/// consistency for a plain XISO or Redump image. Container inputs (CISO, CCI,
/// split sets and GOD) report the game-partition view and mark video fields
/// unavailable.
/// </summary>
/// <remarks>
/// Only observed on-disk fields are reported. The geometry tables come from
/// <see cref="XgdTables"/> (ported from the permissively licensed
/// <c>XboxKit-0.7/LibXGD/XGD.cs</c>); PFI and security-sector parsing follows
/// the published field layout, not the GPL reference tool sources.
/// </remarks>
public static class XisoDiscInfo
{
    private const long SectorSize = Constants.SectorSize;

    /// <summary>Offset of the security-sector range count within a security sector.</summary>
    private const int SecurityRangeCountOffset = 1632;

    /// <summary>Offset of the first 9-byte security-sector range record.</summary>
    private const int SecurityRangeTableOffset = 1633;

    /// <summary>Maximum number of 9-byte range records a security sector can carry.</summary>
    private const int MaxSecurityRanges = 23;

    private static readonly string[] WaveLabels =
    [
        "XGD2 Wave 0", "XGD2 Wave 1", "XGD2 Wave 2", "XGD2 Wave 3", "XGD2 Wave 4",
        "XGD2 Wave 5", "XGD2 Wave 6", "XGD2 Wave 7", "XGD2 Wave 8", "XGD2 Wave 9",
        "XGD2 Wave 10", "XGD2 Wave 11", "XGD2 Wave 12", "XGD2 Wave 13", "XGD2 Wave 14",
        "XGD2 Wave 15", "XGD2 Wave 16", "XGD2 Wave 17", "XGD2 Wave 18", "XGD2 Wave 19",
        "XGD2 Wave 20", "XGD2 Hybrid", "XGD1", "XGD3 Beta",
    ];

    private static readonly Dictionary<string, PfiCrcDescriptor> PfiCrcInfo =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["8FC52135"] = new(0, "XGD1", 0x2033AF),
            ["E9B8ECFE"] = new(1, "XGD2 Wave 0", 0x20339F),
            ["739CEAB3"] = new(1, "XGD2 Wave 1", 0x20339F),
            ["A4CFB59C"] = new(1, "XGD2 Wave 2", 0x20339F),
            ["2A4CCBD3"] = new(1, "XGD2 Wave 3+", 0x20339F),
            ["05C6C409"] = new(1, "XGD2 Wave 4-7", 0x20339F),
            ["0441D6A5"] = new(1, "XGD2 Wave 8-9", 0x20339F),
            ["E18BC70B"] = new(1, "XGD2 Wave 10-12", 0x20339F),
            ["40DCB18F"] = new(1, "XGD2 Wave 13", 0x20339F),
            ["23A198FC"] = new(1, "XGD2 Wave 14-15", 0x20339F),
            ["AB25DB47"] = new(1, "XGD2 Wave 16", 0x20339F),
            ["169EF597"] = new(1, "XGD2 Wave 17-18", 0x20339F),
            ["032CCF37"] = new(1, "XGD2 Wave 19", 0x20339F),
            ["F48D24B8"] = new(1, "XGD2 Wave 20", 0x20339F),
            ["D92C9096"] = new(3, "XGD3 Beta", 0x238E0F),
            ["E1647069"] = new(3, "XGD3 Beta", 0x238E0F),
            ["26AF4C58"] = new(3, "XGD3", 0x238E0F),
            ["26675ADB"] = new(2, "XGD2 Hybrid", 0x20339F),
        };

    private sealed record PfiCrcDescriptor(int XgdType, string Wave, long LayerBreak);

    /// <summary>
    /// Reads the disc layout of <paramref name="path"/>.
    /// </summary>
    /// <param name="path">
    /// Plain ISO/XISO, split ISO, CISO/CCI container or GOD container (header
    /// file or its <c>.data</c> directory).
    /// </param>
    /// <param name="securitySectorsPath">
    /// Optional <c>sectors.txt</c> path used when the image carries no readable
    /// embedded security sector. When <c>null</c>, a sibling <c>sectors.txt</c>
    /// is used when present.
    /// </param>
    /// <param name="skipSectors">
    /// Optional explicit partition offset in 2048-byte sectors (Redump
    /// <c>--skip-sectors</c>); <c>null</c> probes the known layout offsets.
    /// </param>
    /// <param name="quiet">Suppress informational logging.</param>
    /// <returns>The inspected layout. Consistency problems are reported in
    /// <see cref="Models.XisoDiscLayout.Warnings"/> rather than thrown.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty.</exception>
    /// <exception cref="FileNotFoundException">The image does not exist.</exception>
    /// <exception cref="InvalidDataException">The path is not a supported Xbox image.</exception>
    /// <exception cref="NotSupportedException">The path is a ZArchive or an STFS package (not a sector image).</exception>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static XisoDiscLayout Read(string path, string? securitySectorsPath = null, int? skipSectors = null,
        bool quiet = false, XisoLogOptions? log = null) =>
        ReadCore(path, securitySectorsPath, skipSectors, quiet, dmiPath: null, ssPath: null, log);

    /// <summary>
    /// Reads the disc layout with explicit DMI and security-sector sidecar paths.
    /// When a sidecar path is <c>null</c>, a sibling <c>DMI.bin</c> / <c>SS.bin</c>
    /// (or <c>SS_*.bin</c>) is discovered when present.
    /// </summary>
    public static XisoDiscLayout Read(string path, string? securitySectorsPath, int? skipSectors, bool quiet,
        string? dmiPath, string? ssPath, XisoLogOptions? log = null) =>
        ReadCore(path, securitySectorsPath, skipSectors, quiet, dmiPath, ssPath, log);

    /// <summary>
    /// Reads disc layout information from an already-open logical image stream.
    /// The stream must be readable and seekable and remains open.
    /// </summary>
    /// <param name="imageStream">Open logical sector-image stream.</param>
    /// <param name="imageName">Display/path label used in diagnostics and optional sibling sidecar discovery.</param>
    /// <param name="securitySectorsPath">Optional <c>sectors.txt</c>/SS sidecar path.</param>
    /// <param name="skipSectors">Optional explicit partition offset in sectors.</param>
    /// <param name="quiet">Suppress informational logging.</param>
    /// <param name="dmiPath">Optional explicit DMI sidecar path.</param>
    /// <param name="ssPath">Optional explicit SS sidecar path.</param>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static XisoDiscLayout Read(Stream imageStream, string imageName, string? securitySectorsPath = null,
        int? skipSectors = null, bool quiet = false, string? dmiPath = null, string? ssPath = null,
        XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(imageStream);
        ArgumentException.ThrowIfNullOrEmpty(imageName);
        if (!imageStream.CanRead || !imageStream.CanSeek)
            throw new ArgumentException("Image stream must be readable and seekable.", nameof(imageStream));
        return ReadFromStream(imageStream, imageName, XisoImageFormat.Iso, isContainer: false,
            imageStream.Length, securitySectorsPath, skipSectors, quiet, dmiPath, ssPath, log);
    }

    /// <summary>
    /// Reads disc layout information from an <see cref="IBlockDevice"/>-backed
    /// sector image. The device remains open.
    /// </summary>
    public static XisoDiscLayout Read(IBlockDevice imageDevice, string imageName,
        string? securitySectorsPath = null, int? skipSectors = null, bool quiet = false,
        string? dmiPath = null, string? ssPath = null, XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(imageDevice);
        ArgumentException.ThrowIfNullOrEmpty(imageName);
        using BlockDeviceStream stream = new(imageDevice, leaveOpen: true);
        return ReadFromStream(stream, imageName, XisoImageFormat.Iso, isContainer: false,
            stream.Length, securitySectorsPath, skipSectors, quiet, dmiPath, ssPath, log);
    }

    private static XisoDiscLayout ReadCore(string path, string? securitySectorsPath, int? skipSectors,
        bool quiet, string? dmiPath, string? ssPath, XisoLogOptions? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            throw new FileNotFoundException($"Image not found: {path}", path);
        }

        if (!XisoImageSource.TryDetect(path, out XisoImageSourceInfo? source) || source is null)
        {
            throw new InvalidDataException($"Unsupported or invalid Xbox image: {path}");
        }

        if (source.Format == XisoImageFormat.Zar)
        {
            throw new NotSupportedException(
                "ZArchive (.zar) files are not sector images; use the list/extract/checksum verbs instead.");
        }

        bool isContainer = source.Format is not (XisoImageFormat.Iso or XisoImageFormat.SplitIso);
        using Stream stream = XisoImageSource.OpenRead(path);
        return ReadFromStream(stream, path, source.Format, isContainer, source.Length, securitySectorsPath,
            skipSectors, quiet, dmiPath, ssPath, log);
    }

    private static XisoDiscLayout ReadFromStream(Stream stream, string path, XisoImageFormat format,
        bool isContainer, long fileLength, string? securitySectorsPath, int? skipSectors,
        bool quiet, string? dmiPath, string? ssPath, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ArgumentException.ThrowIfNullOrEmpty(path);
        List<string> warnings = [];
        long totalSectors = fileLength / SectorSize;
        XisoSidecarDiscovery sidecars = XisoSidecars.Resolve(path, dmiPath, ssPath, securitySectorsPath,
            includeCurrentDirectory: false);
        foreach (string warning in sidecars.Warnings)
            warnings.Add($"Sidecar: {warning}");
        foreach (string ambiguity in sidecars.Ambiguities)
            warnings.Add($"Sidecar: {ambiguity}");

        VolumeInfo volume = XisoReader.GetVolumeInfo(stream, path, skipSectors);

        long discOffset = volume.IsValid
            ? volume.DiscLseek
            : skipSectors is >= 0
                ? skipSectors.Value * SectorSize
                : 0;

        int redumpType = XgdTables.GetRedumpIsoTypeBySize(fileLength);
        bool redumpSizeMatch = redumpType >= 0;
        string? redumpTypeName = redumpType >= 0 ? RedumpTypeName(redumpType) : null;

        int xgdType = redumpType >= 0
            ? XgdTables.GetXgdType(redumpType)
            : XgdTypeFromOffset(discOffset);
        string xgdTypeName = XgdTypeName(xgdType, redumpType, discOffset);

        int? videoType = null;
        string? videoTypeName = null;
        string? wave = null;
        if (!isContainer && redumpType >= 0)
        {
            int detectedVideoType = XgdTables.GetVideoType(stream, redumpType);
            if (detectedVideoType >= 0 && detectedVideoType < XgdTables.VideoL0Length.Length)
            {
                videoType = detectedVideoType;
                videoTypeName = VideoTypeName(detectedVideoType);
                int waveIndex = XgdTables.GetWave(stream, redumpType);
                if (waveIndex >= 0 && waveIndex < WaveLabels.Length)
                {
                    wave = WaveLabels[waveIndex];
                }
            }
            else
            {
                warnings.Add(
                    $"Video type could not be determined for Redump type {redumpType.ToString(CultureInfo.InvariantCulture)} " +
                    $"({redumpTypeName}); the PVD wave timestamp may be unknown.");
            }
        }

        DiscPartition? videoL0 = null;
        DiscPartition? videoL1 = null;
        if (videoType is { } vt)
        {
            long l0Length = XgdTables.VideoL0Length[vt];
            long l1Length = XgdTables.VideoL1Length[vt];
            bool l0Available = l0Length > 0 && l0Length <= fileLength;
            videoL0 = MakePartition("video L0", 0, l0Length, l0Available);
            if (!l0Available)
            {
                warnings.Add(
                    $"Image is truncated: video L0 ends at 0x{l0Length:X} but the file is only 0x{fileLength:X} bytes.");
            }

            long l1Start = fileLength - l1Length;
            bool l1Available = l1Length > 0 && l1Start >= 0 && l1Length <= fileLength;
            videoL1 = MakePartition("video L1", Math.Max(0, l1Start), l1Length, l1Available);
            if (!l1Available)
            {
                warnings.Add(
                    $"Image is truncated: video L1 needs 0x{l1Length:X} bytes at the end but the file is only " +
                    $"0x{fileLength:X} bytes.");
            }
        }

        DiscPartition? gamePartition = null;
        if (volume.IsValid)
        {
            long gameOffset = discOffset;
            long gameLength = fileLength > gameOffset ? fileLength - gameOffset : 0;
            if (redumpType >= 0)
            {
                long expectedLength = XgdTables.XisoLength[xgdType];
                long expectedEnd = gameOffset + expectedLength;
                if (expectedEnd > fileLength)
                {
                    warnings.Add(
                        $"Image is truncated: game partition ends at 0x{expectedEnd:X} but the file is only " +
                        $"0x{fileLength:X} bytes (missing 0x{expectedEnd - fileLength:X} bytes).");
                }
                // Bytes past the game partition are the layer-1 video tail;
                // that is expected for Redump images and reported separately.
                gameLength = Math.Min(expectedLength, Math.Max(0, fileLength - gameOffset));
            }

            gamePartition = MakePartition("game", gameOffset, gameLength,
                gameLength > 0 && gameOffset + gameLength <= fileLength);
        }
        else
        {
            warnings.Add("No XISO volume descriptor was found; game-partition fields are unavailable.");
        }

        string? detectedWave = wave;
        string? detectedVideoTypeName = videoTypeName;

        DiscPhysicalFormatInfo? pfi = null;
        if (!isContainer && redumpType >= 0)
        {
            long pfiOffset = PfiOffset(xgdType, discOffset);
            if (pfiOffset >= 0 && pfiOffset + SectorSize <= fileLength)
            {
                byte[] sector = new byte[SectorSize];
                if (TryReadAt(stream, pfiOffset, sector) &&
                    TryParsePfi(sector, pfiOffset, xgdType, out DiscPhysicalFormatInfo? parsedPfi) &&
                    parsedPfi is not null)
                {
                    pfi = parsedPfi;
                    foreach (string warning in pfi.Warnings)
                        warnings.Add($"PFI: {warning}");
                    if (pfi.Layer0EndSector == 0 || pfi.Layer0EndSector == 0xFFFFFF)
                    {
                        warnings.Add(
                            $"PFI at 0x{pfiOffset:X} has no usable layer-0 end sector (0x{pfi.Layer0EndSector:X}).");
                    }
                }
                else
                {
                    warnings.Add($"PFI sector at 0x{pfiOffset:X} is not readable or has an implausible layout.");
                }
            }
            else
            {
                warnings.Add(pfiOffset < 0
                    ? "PFI sector is unavailable because no partition offset was detected."
                    : $"PFI sector is outside the image (expected at 0x{pfiOffset:X}).");
            }
        }

        DiscManufacturingInfo? dmi = ReadDmiSidecar(sidecars.DmiPath, warnings);
        SecuritySectorInfo? ss = ReadSecuritySectorSidecar(sidecars.SecuritySectorPath, warnings);

        (string? securitySource, IReadOnlyList<DiscSecuritySectorRange> securityRanges, string? usedSectorsTxt) =
            ReadSecuritySectors(stream, isContainer, redumpType, xgdType, discOffset, fileLength,
                sidecars.SectorsTxtPath, ss, warnings);

        if (!isContainer && redumpType >= 0)
        {
            if (volume.IsValid && discOffset != XgdTables.XisoOffset[xgdType])
            {
                warnings.Add(
                    $"Volume offset 0x{discOffset:X} does not match the expected 0x" +
                    $"{XgdTables.XisoOffset[xgdType]:X} for {xgdTypeName}.");
            }

            if (securityRanges.Count == 0)
            {
                warnings.Add(
                    "No embedded security-sector ranges were found and no readable sectors.txt was present.");
            }
        }
        else if (!isContainer && redumpType < 0 && discOffset != 0)
        {
            warnings.Add(
                $"Image uses the {xgdTypeName} layout offset but its length 0x{fileLength:X} is not a known " +
                "Redump image size; video/PFI/security fields may be absent.");
        }

        if (securityRanges.Count > 0)
        {
            long maxSector = fileLength / SectorSize;
            foreach (DiscSecuritySectorRange range in securityRanges)
            {
                if (range.StartSector >= maxSector || range.EndSector >= maxSector)
                {
                    warnings.Add(
                        $"Security-sector range {range.StartSector}-{range.EndSector} lies outside the image " +
                        $"({maxSector} sectors).");
                }
            }
        }

        // Fallback inference from validated sidecars only when the image size /
        // PVD wave timestamp is inconclusive; always tagged lower-confidence.
        if (redumpType < 0 && (dmi is not null || ss is not null))
        {
            if (TryInferXgdType(ss, dmi, out int inferredXgd, out string? inferredFrom))
            {
                xgdType = inferredXgd;
                xgdTypeName = XgdTypeDisplayName(inferredXgd);
                warnings.Add(
                    $"XGD type inferred from {inferredFrom} sidecar as {xgdTypeName} " +
                    "(image size/layout is inconclusive; lower confidence).");
            }
        }

        if (string.IsNullOrEmpty(wave) && dmi is { IsValid: true, PfiCrc: { } pfiCrc } &&
            PfiCrcInfo.TryGetValue(pfiCrc, out PfiCrcDescriptor? crcInfo))
        {
            wave = crcInfo.Wave;
            warnings.Add(
                $"Wave inferred from DMI PFI CRC {pfiCrc} as {wave} " +
                "(PVD wave timestamp is inconclusive; lower confidence).");
        }

        if (!quiet)
        {
            Logger.Log(
                $"[INFO] {path}: {format}, {xgdTypeName}, {totalSectors} sectors\n");
        }

        CrossValidateDiscMetadata(pfi, dmi, ss, securityRanges, redumpType, xgdType, xgdTypeName,
            detectedWave, detectedVideoTypeName, totalSectors, gamePartition, warnings);

        return new XisoDiscLayout(
            path,
            format,
            isContainer,
            fileLength,
            totalSectors,
            volume,
            volume.IsValid ? volume.DiscFormat : "Unknown",
            xgdTypeName,
            redumpType >= 0 ? redumpType : null,
            redumpSizeMatch,
            redumpTypeName,
            videoType,
            videoTypeName,
            wave,
            videoL0,
            videoL1,
            gamePartition,
            pfi,
            securitySource,
            securityRanges,
            warnings)
        {
            Dmi = dmi,
            SecuritySector = ss,
            DmiSidecarPath = sidecars.DmiPath,
            SecuritySectorSidecarPath = sidecars.SecuritySectorPath,
            SectorsTxtPath = usedSectorsTxt,
            Sidecars = sidecars,
        };
    }

    private static DiscManufacturingInfo? ReadDmiSidecar(string? path, List<string> warnings)
    {
        if (path is null)
            return null;

        if (!File.Exists(path))
        {
            warnings.Add($"DMI sidecar not found: {path}");
            return null;
        }

        try
        {
            DiscManufacturingInfo info = XisoDmi.ParseFile(path);
            foreach (string warning in info.Warnings)
                warnings.Add($"DMI {Path.GetFileName(path)}: {warning}");
            if (!info.IsValid)
            {
                warnings.Add(
                    $"DMI sidecar {Path.GetFileName(path)} is not a valid Xbox DMI; ignoring it for cross-validation.");
            }

            return info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            warnings.Add($"Could not read DMI sidecar {path}: {ex.Message}");
            return null;
        }
    }

    private static SecuritySectorInfo? ReadSecuritySectorSidecar(string? path, List<string> warnings)
    {
        if (path is null)
            return null;

        if (!File.Exists(path))
        {
            warnings.Add($"Security-sector sidecar not found: {path}");
            return null;
        }

        try
        {
            SecuritySectorInfo info = XisoSecuritySector.ParseFile(path);
            foreach (string warning in info.Warnings)
                warnings.Add($"SS {Path.GetFileName(path)}: {warning}");
            if (!info.IsValid)
            {
                warnings.Add(
                    $"SS sidecar {Path.GetFileName(path)} is not a valid Xbox security sector; ignoring it for cross-validation.");
            }

            return info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            warnings.Add($"Could not read security-sector sidecar {path}: {ex.Message}");
            return null;
        }
    }

    private static void CrossValidateDiscMetadata(
        DiscPhysicalFormatInfo? pfi,
        DiscManufacturingInfo? dmi,
        SecuritySectorInfo? ss,
        IReadOnlyList<DiscSecuritySectorRange> imageRanges,
        int redumpType,
        int xgdType,
        string xgdTypeName,
        string? detectedWave,
        string? detectedVideoTypeName,
        long totalSectors,
        DiscPartition? gamePartition,
        List<string> warnings)
    {
        if (dmi is { IsValid: true } && ss is { IsValid: true })
        {
            if ((dmi.XgdGeneration == 1) != (ss.XgdType == 1))
            {
                warnings.Add(
                    $"DMI system ({dmi.SystemName}) disagrees with security-sector system ({ss.System}).");
            }

            if (!string.IsNullOrEmpty(dmi.MediaId) && !string.IsNullOrEmpty(ss.MediaId) &&
                !string.Equals(dmi.MediaId, ss.MediaId, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add(
                    $"DMI Media ID {dmi.MediaId} does not match security-sector Media ID {ss.MediaId}.");
            }
        }

        if (pfi is not null && ss is { IsValid: true })
        {
            if (pfi.Layer0EndSector != ss.LayerBreakRaw)
            {
                warnings.Add(
                    $"PFI layer break 0x{pfi.Layer0EndSector:X} does not match security-sector layer break " +
                    $"0x{ss.LayerBreakRaw:X}.");
            }

            if (ss.Pfi is { } ssPfi)
            {
                long pfiStartLba = pfi.DataStartSector - 196608;
                long pfiBreakLba = pfi.Layer0EndSector - 196608;
                long pfiComplement = (~(pfi.Layer0EndSector + 1)) & 0xFFFFFF;
                long pfiFinalLba = pfiBreakLba + (pfi.DataEndSector - pfiComplement);
                if (ssPfi.LbaDataStart != pfiStartLba)
                {
                    warnings.Add(
                        $"SS PFI data start LBA {ssPfi.LbaDataStart} does not match image PFI data start LBA " +
                        $"{pfiStartLba}.");
                }

                if (ssPfi.LbaLayerBreak != pfiBreakLba)
                {
                    warnings.Add(
                        $"SS PFI layer break LBA {ssPfi.LbaLayerBreak} does not match image PFI layer break LBA " +
                        $"{pfiBreakLba}.");
                }

                if (ssPfi.LbaDataFinal != pfiFinalLba)
                {
                    warnings.Add(
                        $"SS PFI data final LBA {ssPfi.LbaDataFinal} does not match image PFI data final LBA " +
                        $"{pfiFinalLba}.");
                }
            }
        }

        if (dmi is { IsValid: true })
        {
            if (redumpType >= 0)
            {
                int expectedGeneration = xgdType == 0 ? 1 : 2;
                if (dmi.XgdGeneration != expectedGeneration)
                {
                    warnings.Add(
                        $"DMI system ({dmi.SystemName}) does not match image layout ({xgdTypeName}).");
                }
            }

            if (dmi.PfiCrc is { } pfiCrc && PfiCrcInfo.TryGetValue(pfiCrc, out PfiCrcDescriptor? crcInfo))
            {
                if (pfi is not null && pfi.Layer0EndSector != crcInfo.LayerBreak)
                {
                    warnings.Add(
                        $"DMI PFI CRC {pfiCrc} implies layer break 0x{crcInfo.LayerBreak:X}, but the PFI sector " +
                        $"reports 0x{pfi.Layer0EndSector:X}.");
                }

                if (redumpType >= 0 && crcInfo.XgdType != xgdType)
                {
                    warnings.Add(
                        $"DMI PFI CRC {pfiCrc} indicates {XgdTypeDisplayName(crcInfo.XgdType)}, but the image " +
                        $"layout is {xgdTypeName}.");
                }

                string[] expectedCrcs = GetExpectedPfiCrcs(detectedWave, detectedVideoTypeName);
                if (expectedCrcs.Length > 0 &&
                    !expectedCrcs.Contains(pfiCrc, StringComparer.OrdinalIgnoreCase))
                {
                    string label = detectedWave ?? detectedVideoTypeName ?? "unknown";
                    warnings.Add(
                        $"DMI PFI CRC {pfiCrc} ({crcInfo.Wave}) is inconsistent with detected disc wave {label} " +
                        $"(expected {string.Join("/", expectedCrcs)}).");
                }
            }
        }

        if (ss is { IsValid: true })
        {
            if (redumpType >= 0)
            {
                int expectedSsXgd = xgdType switch
                {
                    0 => 1,
                    1 or 2 => 2,
                    3 => 3,
                    _ => 0,
                };
                if (expectedSsXgd != 0 && ss.XgdType != expectedSsXgd)
                {
                    warnings.Add(
                        $"Security-sector system ({ss.System}) does not match image layout ({xgdTypeName}).");
                }
            }

            if (ss.Pfi is { } ssPfi)
            {
                long expectedBreakLba = (long)ss.LayerBreakRaw - 196608;
                if (ssPfi.LbaLayerBreak != expectedBreakLba)
                {
                    warnings.Add(
                        $"SS PFI layer break LBA {ssPfi.LbaLayerBreak} does not match the security-sector layer " +
                        $"break LBA {expectedBreakLba}.");
                }

                long expectedStart = gamePartition?.StartSector ?? 0;
                if (ssPfi.LbaDataStart != expectedStart)
                {
                    warnings.Add(
                        $"SS PFI data start LBA {ssPfi.LbaDataStart} does not match the game-partition start " +
                        $"LBA {expectedStart}.");
                }

                long expectedFinal = gamePartition is { SectorCount: > 0 }
                    ? gamePartition.StartSector + gamePartition.SectorCount - 1
                    : totalSectors - 1;
                if (Math.Abs(ssPfi.LbaDataFinal - expectedFinal) > 1)
                {
                    warnings.Add(
                        $"SS PFI data final LBA {ssPfi.LbaDataFinal} does not match the game-partition end LBA " +
                        $"{expectedFinal}.");
                }
            }
        }

        if (ss is { IsValid: true } && imageRanges.Count > 0 && ss.SecuritySectorRanges.Count > 0)
        {
            if (ss.SecuritySectorRanges.Count != imageRanges.Count)
            {
                warnings.Add(
                    $"Security-sector range count from SS sidecar ({ss.SecuritySectorRanges.Count}) " +
                    $"does not match image ranges ({imageRanges.Count}).");
            }
            else
            {
                for (int i = 0; i < imageRanges.Count; i++)
                {
                    if (imageRanges[i] != ss.SecuritySectorRanges[i])
                    {
                        warnings.Add(
                            $"Security-sector range #{i + 1} from SS sidecar " +
                            $"({ss.SecuritySectorRanges[i].StartSector}-{ss.SecuritySectorRanges[i].EndSector}) " +
                            $"does not match image range ({imageRanges[i].StartSector}-{imageRanges[i].EndSector}).");
                        break;
                    }
                }
            }
        }
    }

    private static string[] GetExpectedPfiCrcs(string? wave, string? videoTypeName)
    {
        if (!string.IsNullOrEmpty(wave))
        {
            if (string.Equals(wave, "XGD1", StringComparison.OrdinalIgnoreCase))
                return ["8FC52135"];
            if (string.Equals(wave, "XGD2 Hybrid", StringComparison.OrdinalIgnoreCase))
                return ["26675ADB"];
            if (string.Equals(wave, "XGD3 Beta", StringComparison.OrdinalIgnoreCase))
                return ["D92C9096", "E1647069"];
            const string wavePrefix = "XGD2 Wave ";
            if (wave.StartsWith(wavePrefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(wave[wavePrefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out int waveNumber))
            {
                return waveNumber switch
                {
                    0 => ["E9B8ECFE"],
                    1 => ["739CEAB3"],
                    2 => ["A4CFB59C"],
                    3 => ["2A4CCBD3"],
                    >= 4 and <= 7 => ["05C6C409"],
                    >= 8 and <= 9 => ["0441D6A5"],
                    >= 10 and <= 12 => ["E18BC70B"],
                    13 => ["40DCB18F"],
                    >= 14 and <= 15 => ["23A198FC"],
                    16 => ["AB25DB47"],
                    >= 17 and <= 18 => ["169EF597"],
                    19 => ["032CCF37"],
                    20 => ["F48D24B8"],
                    _ => [],
                };
            }
        }

        if (!string.IsNullOrEmpty(videoTypeName))
        {
            if (videoTypeName.StartsWith("XGD1", StringComparison.OrdinalIgnoreCase))
                return ["8FC52135"];
            if (videoTypeName.StartsWith("XGD2 Hybrid", StringComparison.OrdinalIgnoreCase))
                return ["26675ADB"];
            if (videoTypeName.StartsWith("XGD3 Beta", StringComparison.OrdinalIgnoreCase))
                return ["D92C9096", "E1647069"];
            if (videoTypeName.StartsWith("XGD3", StringComparison.OrdinalIgnoreCase))
                return ["26AF4C58"];
        }

        return [];
    }

    private static bool TryInferXgdType(
        SecuritySectorInfo? ss, DiscManufacturingInfo? dmi, out int xgdType, out string? source)
    {
        if (ss is { IsValid: true })
        {
            int inferred = ss.XgdType switch
            {
                1 => 0,
                2 => 1,
                3 => 3,
                _ => -1,
            };
            if (inferred >= 0)
            {
                xgdType = inferred;
                source = "security-sector";
                return true;
            }
        }

        if (dmi is { IsValid: true })
        {
            if (dmi.PfiCrc is { } crc && PfiCrcInfo.TryGetValue(crc, out PfiCrcDescriptor? info))
            {
                xgdType = info.XgdType;
                source = "DMI";
                return true;
            }

            xgdType = dmi.XgdGeneration == 1 ? 0 : 1;
            source = "DMI";
            return true;
        }

        xgdType = -1;
        source = null;
        return false;
    }

    private static string XgdTypeDisplayName(int xgdType) => xgdType switch
    {
        0 => "XGD1",
        1 => "XGD2",
        2 => "XGD2 Hybrid",
        3 => "XGD3",
        _ => "Unknown",
    };

    /// <summary>
    /// Returns true when <paramref name="path"/> describes a Redump-sized image
    /// (a known <see cref="XgdTables.RedumpIsoLength"/> value).
    /// </summary>
    /// <param name="path">Image path.</param>
    public static bool IsKnownRedumpSize(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return File.Exists(path) && XgdTables.GetRedumpIsoTypeBySize(new FileInfo(path).Length) >= 0;
    }

    private static DiscPartition MakePartition(string name, long byteOffset, long byteLength, bool available) =>
        new(name, byteOffset, byteLength, byteOffset / SectorSize, byteLength / SectorSize, available);

    private static int XgdTypeFromOffset(long discOffset) => discOffset switch
    {
        0 => 0,
        Constants.GlobalLseekOffset => 1,
        Constants.Xgd2HybridLseekOffset => 2,
        Constants.Xgd3LseekOffset => 3,
        Constants.Xgd1LseekOffset => 0,
        _ => -1,
    };

    private static string XgdTypeName(int xgdType, int redumpType, long discOffset)
    {
        if (redumpType == 0)
        {
            return "XGD1 Beta";
        }

        if (xgdType >= 0 && xgdType <= 3 &&
            (redumpType >= 0 || discOffset is Constants.GlobalLseekOffset or Constants.Xgd2HybridLseekOffset
                or Constants.Xgd3LseekOffset or Constants.Xgd1LseekOffset))
        {
            return xgdType switch
            {
                0 => "XGD1",
                1 => "XGD2",
                2 => "XGD2 Hybrid",
                _ => "XGD3",
            };
        }

        return discOffset == 0 ? "RAW" : "Unknown";
    }

    private static string RedumpTypeName(int redumpType) => redumpType switch
    {
        0 => "XGD1 Beta",
        1 => "XGD1",
        2 => "XGD2 Wave 0",
        3 => "XGD2 Wave 1",
        4 => "XGD2 Wave 2",
        5 => "XGD2 Wave 3+",
        6 => "XGD2 Hybrid",
        7 => "XGD3 Beta/v0",
        8 => "XGD3",
        _ => "Unknown",
    };

    private static string VideoTypeName(int videoType) => videoType switch
    {
        0 => "XGD1 Beta",
        1 => "XGD1",
        2 => "XGD2 Wave 0",
        3 => "XGD2 Wave 1",
        4 => "XGD2 Wave 2",
        >= 5 and <= 14 => $"XGD2 Wave {videoType - 2}",
        15 => "XGD2 Hybrid",
        16 => "XGD3 Beta",
        17 => "XGD3 v0",
        18 => "XGD3",
        _ => $"Video type {videoType}",
    };

    private static long PfiOffset(int xgdType, long discOffset)
    {
        if (discOffset <= 0)
        {
            return -1;
        }

        return xgdType switch
        {
            2 => discOffset - 0x1800,
            3 => discOffset - 0x9800,
            _ => discOffset - 0x1800,
        };
    }

    private static long SecuritySectorOffset(int xgdType, long discOffset)
    {
        if (discOffset <= 0)
        {
            return -1;
        }

        return xgdType == 3 ? discOffset - 0x8800 : discOffset - 0x800;
    }

    private static bool TryParsePfi(
        ReadOnlySpan<byte> sector, long byteOffset, int xgdType, out DiscPhysicalFormatInfo? pfi)
    {
        pfi = null;
        if (sector.Length < 16)
        {
            return false;
        }

        int bookType = sector[0] >> 4;
        int partVersion = sector[0] & 0x0F;
        int discSize = sector[1] >> 4;
        int maximumRate = sector[1] & 0x0F;
        int layerType = sector[2] & 0x0F;
        int trackPath = (sector[2] >> 4) & 1;
        int layerCount1 = (sector[2] >> 5) & 1;
        int layerCount2 = (sector[2] >> 6) & 1;
        int reserved = (sector[2] >> 7) & 1;
        int layerCount = (layerCount2 << 1) | layerCount1;
        int trackDensity = sector[3] & 0x0F;
        int linearDensity = (sector[3] >> 4) & 0x0F;
        long dataStart = ReadUInt24BigEndian(sector[5..8]);
        long dataEnd = ReadUInt24BigEndian(sector[9..12]);
        long layer0End = ReadUInt24BigEndian(sector[13..16]);

        // A DVD PFI is 2048 bytes; reject only clearly non-PFI data so geometry
        // problems still surface as explicit warnings instead of being hidden as
        // "unreadable".
        if (dataStart == 0xFFFFFF ||
            dataEnd == 0 ||
            dataEnd <= dataStart ||
            layer0End == 0xFFFFFF ||
            layer0End <= dataStart)
        {
            return false;
        }

        List<string> warnings = [];
        if (partVersion != 0x1)
            warnings.Add($"Unexpected PFI part version: 0x{partVersion:X2}.");
        int expectedBookType = xgdType == 0 ? 0xD : 0xE;
        if (bookType != expectedBookType)
            warnings.Add($"Unexpected PFI book type: 0x{bookType:X2} (expected 0x{expectedBookType:X2}).");
        if (maximumRate != 0xF)
            warnings.Add($"Unexpected PFI maximum rate: 0x{maximumRate:X2}.");
        if (discSize != 0x0)
            warnings.Add($"Unexpected PFI disc size: 0x{discSize:X2}.");
        if (layerType != 0x1)
            warnings.Add($"Unexpected PFI layer type: 0x{layerType:X2}.");
        if (trackPath != 0x1)
            warnings.Add("Unexpected PFI path bit unset.");
        if (layerCount1 != 1 || layerCount2 != 0)
            warnings.Add($"Unexpected PFI layer count: 0b{layerCount2}{layerCount1}.");
        if (reserved != 0x0)
            warnings.Add("Unexpected PFI reserved bit set.");
        if (trackDensity != 0x0)
            warnings.Add($"Unexpected PFI track density: 0x{trackDensity:X2}.");
        if (linearDensity != 0x1)
            warnings.Add($"Unexpected PFI linear density: 0x{linearDensity:X2}.");

        int bcaReserved = sector[0x10] & 0x7F;
        int bca = (sector[0x10] >> 7) & 1;
        if (bcaReserved != 0)
            warnings.Add($"Unexpected reserved PFI byte set: 0x{bcaReserved:X2}.");
        if (bca != 0)
            warnings.Add("Unexpected PFI BCA bit set.");

        long expectedLayerBreak = xgdType switch
        {
            0 => 0x2033AF,
            3 => 0x238E0F,
            _ => 0x20339F,
        };
        if (layer0End != expectedLayerBreak)
        {
            warnings.Add(
                $"PFI layer break 0x{layer0End:X} does not match expected 0x{expectedLayerBreak:X} for " +
                $"{XgdTypeDisplayName(xgdType)}.");
        }

        if (dataStart < 196608)
        {
            warnings.Add($"PFI data start PSN 0x{dataStart:X} is below the PSN base 0x30000.");
        }

        long layer1Complement = (~(layer0End + 1)) & 0xFFFFFF;
        long layer1Size = dataEnd - layer1Complement;
        if (layer1Size <= 0)
        {
            warnings.Add(
                $"PFI layer-1 size is non-positive ({layer1Size}); data final 0x{dataEnd:X} and layer break " +
                $"0x{layer0End:X} use incompatible PSN/complement coordinates.");
        }

        pfi = new DiscPhysicalFormatInfo(
            byteOffset,
            bookType,
            partVersion,
            discSize,
            maximumRate,
            layerCount,
            trackPath,
            layerType,
            dataStart,
            dataEnd,
            layer0End)
        {
            Reserved = reserved,
            TrackDensity = trackDensity,
            LinearDensity = linearDensity,
            BcaReserved = bcaReserved,
            Bca = bca,
            Warnings = warnings,
        };
        return true;
    }

    private static (string? Source, IReadOnlyList<DiscSecuritySectorRange> Ranges, string? SectorsTxtPath)
        ReadSecuritySectors(Stream stream, bool isContainer, int redumpType, int xgdType, long discOffset,
            long fileLength, string? securitySectorsPath, SecuritySectorInfo? ss, List<string> warnings)
    {
        if (!isContainer && redumpType >= 0)
        {
            long offset = SecuritySectorOffset(xgdType, discOffset);
            if (offset >= 0 && offset + SectorSize <= fileLength)
            {
                byte[] sector = new byte[SectorSize];
                if (TryReadAt(stream, offset, sector) &&
                    TryParseEmbeddedSecuritySectors(sector, fileLength / SectorSize,
                        out IReadOnlyList<DiscSecuritySectorRange> embedded))
                {
                    return ("embedded", embedded, null);
                }

                warnings.Add($"Embedded security sector at 0x{offset:X} is not readable or is malformed.");
            }
            else
            {
                warnings.Add($"Embedded security sector is outside the image (expected at 0x{Math.Max(0, offset):X}).");
            }
        }

        string? path = securitySectorsPath;
        if (!string.IsNullOrEmpty(path))
        {
            if (!File.Exists(path))
            {
                warnings.Add($"Security-sector list not found: {path}");
                path = null;
            }
        }

        if (!string.IsNullOrEmpty(path))
        {
            try
            {
                List<DiscSecuritySectorRange> ranges = [];
                long maxSector = fileLength / SectorSize;
                int lineNumber = 0;
                foreach (string raw in File.ReadLines(path))
                {
                    lineNumber++;
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#')
                    {
                        continue;
                    }

                    string[] parts = line.Split('-');
                    if (parts.Length != 2 ||
                        !int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int start) ||
                        !int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int end))
                    {
                        warnings.Add($"Invalid security-sector line {lineNumber} in {path}: '{line}'.");
                        continue;
                    }

                    if (start < 0 || end < start || end - start != 4095)
                    {
                        warnings.Add(
                            $"Invalid security-sector range '{line}' on line {lineNumber} of {path}: ranges must span " +
                            "exactly 4096 sectors.");
                        continue;
                    }

                    if (start >= maxSector || end >= maxSector)
                    {
                        warnings.Add(
                            $"Security-sector range '{line}' on line {lineNumber} of {path} is outside the image.");
                    }

                    ranges.Add(new DiscSecuritySectorRange(start, end));
                }

                return ("sectors.txt", ranges, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Could not read security-sector list {path}: {ex.Message}");
                return (null, [], null);
            }
        }

        if (ss is { IsValid: true, SecuritySectorRanges.Count: > 0 })
        {
            warnings.Add(
                "Security-sector ranges taken from the SS sidecar because the image has no embedded ranges.");
            return ("SS sidecar", ss.SecuritySectorRanges, null);
        }

        return (null, [], null);
    }

    private static bool TryParseEmbeddedSecuritySectors(ReadOnlySpan<byte> sector, long totalSectors,
        out IReadOnlyList<DiscSecuritySectorRange> ranges)
    {
        ranges = [];
        if (sector.Length < SecurityRangeTableOffset)
        {
            return false;
        }

        int count = sector[SecurityRangeCountOffset];
        if (count is < 1 or > MaxSecurityRanges)
        {
            return false;
        }

        List<DiscSecuritySectorRange> parsed = new(count);
        for (int i = 0; i < count; i++)
        {
            int offset = SecurityRangeTableOffset + (i * 9);
            if (offset + 9 > sector.Length)
            {
                break;
            }

            long start = ReadUInt24BigEndian(sector[(offset + 3)..(offset + 6)]);
            long end = ReadUInt24BigEndian(sector[(offset + 6)..(offset + 9)]);
            if (start == 0 && end == 0)
            {
                continue;
            }

            if (start < 0 || end < start || end - start != 4095)
            {
                return false;
            }

            parsed.Add(new DiscSecuritySectorRange(start, end));
        }

        if (parsed.Count == 0)
        {
            return false;
        }

        _ = totalSectors;
        ranges = parsed;
        return true;
    }

    private static long ReadUInt24BigEndian(ReadOnlySpan<byte> value) =>
        ((long)value[0] << 16) | ((long)value[1] << 8) | value[2];

    private static bool TryReadAt(Stream stream, long offset, Span<byte> buffer)
    {
        try
        {
            stream.Seek(offset, SeekOrigin.Begin);
            int total = 0;
            while (total < buffer.Length)
            {
                int n = stream.Read(buffer[total..]);
                if (n == 0)
                {
                    return false;
                }

                total += n;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException)
        {
            return false;
        }
    }
}
