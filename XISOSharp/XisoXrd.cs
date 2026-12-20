using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// Generates Xbox Rebuild/Recovery/Redump Data (<c>.xrd</c>) metadata compatible
/// with the SabreTools XRD binary format.
/// </summary>
public static class XisoXrd
{
    private static readonly byte[] Magic = [0x58, 0x52, 0x44, 0xFF, 0x00];
    private static readonly byte[] FillerPattern = "ABCDABCDABCDABCD"u8.ToArray();
    private static readonly byte[] LayoutToolSignature = "XBOX_DVD_LAYOUT_TOOL_SIG"u8.ToArray();
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    /// <summary>
    /// Builds the XRD metadata model from an Xbox or Xbox 360 image.
    /// </summary>
    /// <param name="imagePath">Plain ISO/XISO, Redump image or supported container.</param>
    /// <param name="options">Generation options; <c>null</c> uses defaults.</param>
    /// <returns>The populated <see cref="XisoXrdDocument"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="imagePath"/> is empty.</exception>
    /// <exception cref="FileNotFoundException">The image does not exist.</exception>
    /// <exception cref="InvalidDataException">The image is not a readable Xbox image.</exception>
    /// <exception cref="NotSupportedException">The source is an STFS package or unsupported archive.</exception>
    public static XisoXrdDocument Build(string imagePath, XisoXrdOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(imagePath);
        options ??= new XisoXrdOptions();
        CancellationToken ct = options.CancellationToken;
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(imagePath) && !Directory.Exists(imagePath))
            throw new FileNotFoundException($"Image not found: {imagePath}", imagePath);
        if (StfsSharp.StfsPackage.IsStfsPackage(imagePath))
            throw new NotSupportedException("STFS packages are not sector images; convert to ISO before generating XRD metadata.");
        if (imagePath.EndsWith(".zar", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("ZArchive (.zar) files are not sector images; convert to ISO before generating XRD metadata.");

        XisoDiscLayout layout = XisoDiscInfo.Read(imagePath, securitySectorsPath: null, skipSectors: null,
            quiet: true, dmiPath: null, ssPath: null);
        if (!layout.Volume.IsValid)
            throw new InvalidDataException($"Not a valid XISO image: {imagePath}");

        List<string> warnings = [];
        bool isRedumpDump = layout.Format == XisoImageFormat.Iso && layout.RedumpSizeMatch &&
                            layout.RedumpTypeIndex is >= 0;
        (byte xgdType, byte xgdSubtype) = ResolveXgd(layout, isRedumpDump);
        byte version = xgdType == 3 || xgdSubtype == 0xFF ? (byte)2 : (byte)1;

        if (!isRedumpDump)
        {
            warnings.Add(
                "Source is not a plain known-size Redump dump; XGD type/subtype marked unknown (0xFF) " +
                "and Redump/video metadata is lossy or zeroed.");
            if (layout.IsContainer)
            {
                warnings.Add(
                    $"Container input ({layout.Format}) exposes only the game-partition view; disc-level " +
                    "Redump/video fields are unavailable.");
            }
        }

        foreach (string warning in layout.Warnings)
            warnings.Add(warning);

        using Stream stream = XisoImageSource.OpenRead(imagePath);
        VolumeInfo volume = layout.Volume;
        long gameOffset = volume.DiscLseek;
        long fileLength = stream.Length;
        long availableGame = Math.Max(0, fileLength - gameOffset);
        long gameLength = ResolveGameLength(layout, availableGame);

        XisoXrdImageDigest redump = XisoXrdImageDigest.Empty;
        XisoXrdImageDigest rawXiso = XisoXrdImageDigest.Empty;
        XisoXrdImageDigest cookedXiso = XisoXrdImageDigest.Empty;
        XisoXrdImageDigest videoIso = XisoXrdImageDigest.Empty;
        XisoXrdImageDigest? wipedVideo = version == 2 ? XisoXrdImageDigest.Empty : null;
        XisoXrdImageDigest filler = XisoXrdImageDigest.Empty;

        if (options.ComputeImageHashes)
        {
            ct.ThrowIfCancellationRequested();
            if (isRedumpDump)
            {
                redump = HashSegments(stream, fileLength,
                    [(0, 0, fileLength)], ct);
            }
            else
            {
                warnings.Add("Redump ISO digest is zeroed because the source is not a known Redump-sized plain ISO.");
            }

            if (gameLength > 0)
            {
                rawXiso = HashSegments(stream, gameLength,
                    [(0, gameOffset, gameLength)], ct);
                cookedXiso = ComputeCookedDigest(stream, gameOffset, gameLength, warnings, ct);
            }
            else
            {
                warnings.Add("Game partition is empty or unavailable; raw/cooked XISO digests are zeroed.");
            }

            if (availableGame > 0)
            {
                long fillerLength = Math.Min(Constants.SectorSize, availableGame);
                filler = HashSegments(stream, Constants.SectorSize,
                    [(0, gameOffset, fillerLength)], ct);
            }
            else
            {
                filler = HashSegments(stream, Constants.SectorSize, [], ct);
                warnings.Add("Game partition is unavailable; filler digest hashes zero bytes.");
            }

            if (isRedumpDump && layout.VideoL0 is not null && layout.VideoL1 is not null &&
                layout.VideoL0.ByteLength > 0 && layout.VideoL1.ByteLength > 0 &&
                fileLength >= layout.VideoL0.ByteLength + layout.VideoL1.ByteLength)
            {
                long l0 = layout.VideoL0.ByteLength;
                long l1 = layout.VideoL1.ByteLength;
                long l1Start = fileLength - l1;
                videoIso = HashSegments(stream, l0 + l1,
                    [(0, 0, l0), (l0, l1Start, l1)], ct);
                if (version == 2)
                {
                    wipedVideo = ComputeWipedVideoDigest(stream, l0, l1, l1Start, layout, warnings, ct);
                }
            }
            else
            {
                warnings.Add("Video partition is unavailable; video ISO digest is zeroed.");
                if (version == 2)
                    wipedVideo = XisoXrdImageDigest.Empty;
            }
        }
        else
        {
            warnings.Add("Full-image hashing disabled; Redump/raw/cooked/video/filler blocks are zeroed unknown markers.");
        }

        // Parse the root executable certificate and ringcode.
        XisoXrdXboxCertificate? xbeCert = null;
        XisoXrdXbox360Certificate? xexCert = null;
        string ringcode = "00000000";
        if (xgdType == 1)
        {
            if (!TryReadXbeCertificate(stream, imagePath, volume, out xbeCert, out string? xbeError) ||
                xbeCert is null)
            {
                warnings.Add($"XBE certificate unavailable: {xbeError}");
                xbeCert = new XisoXrdXboxCertificate { SizeOfCertificate = 0x1D0 };
            }
            else
            {
                ringcode = BuildXboxRingcode(xbeCert);
            }
        }
        else if (xgdType is 2 or 3)
        {
            if (!TryReadXexCertificate(stream, imagePath, volume, out xexCert, out string? xexError) ||
                xexCert is null)
            {
                warnings.Add($"XEX certificate unavailable: {xexError}");
                xexCert = new XisoXrdXbox360Certificate { Length = 388 };
            }
            else
            {
                ringcode = BuildXbox360Ringcode(xexCert);
            }
        }
        else
        {
            // Unknown disc type: still try to derive a ringcode if a root executable exists,
            // but do not serialize a certificate for an unknown XGD type.
            if (TryReadXbeCertificate(stream, imagePath, volume, out XisoXrdXboxCertificate? unknownXbe, out _) &&
                unknownXbe is not null)
            {
                ringcode = BuildXboxRingcode(unknownXbe);
            }
            else if (TryReadXexCertificate(stream, imagePath, volume, out XisoXrdXbox360Certificate? unknownXex,
                         out _) && unknownXex is not null)
            {
                ringcode = BuildXbox360Ringcode(unknownXex);
            }
        }

        List<uint> securitySectors = BuildSecuritySectors(layout, xgdType, warnings);

        List<XisoXrdFileEntry> files = [];
        List<XisoXrdDirectoryEntry> directories = [];
        byte[] volumeDescriptor = new byte[Constants.SectorSize];
        byte[]? layoutDescriptor;
        try
        {
            ct.ThrowIfCancellationRequested();
            ReadSectorAt(stream, gameOffset + ((long)volume.DescriptorSector * Constants.SectorSize),
                volumeDescriptor);
            _ = TryReadLayoutDescriptor(stream, gameOffset, volume, out layoutDescriptor);

            IReadOnlyList<(string Path, long Offset, uint Size)> fileEntries =
                XisoRanges.GetFileEntries(stream, gameOffset);
            int fileIndex = 0;
            foreach ((string path, long offset, uint size) in fileEntries)
            {
                ct.ThrowIfCancellationRequested();
                string displayPath = path.StartsWith('/') ? path : "/" + path;
                string sha1;
                if (options.IncludeFileHashes)
                {
                    sha1 = HashFileSha1(stream, offset, size, displayPath, size, options.Progress, ct);
                }
                else
                {
                    sha1 = new string('0', 40);
                }

                uint sectorOffset = (uint)((offset - gameOffset) / Constants.SectorSize);
                files.Add(new XisoXrdFileEntry(displayPath, sectorOffset, size, sha1));
                fileIndex++;
                options.Progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
                    Count: fileIndex, Path: displayPath, Sector: sectorOffset, Size: size));
            }

            SectorLayout sectorLayout = XisoReader.GetSectorLayout(imagePath);
            foreach (FileSectorExtent extent in sectorLayout.Entries
                         .Where(static e => e.IsDirectory)
                         .OrderBy(static e => e.StartSector))
            {
                ct.ThrowIfCancellationRequested();
                long absolute = gameOffset + ((long)extent.StartSector * Constants.SectorSize);
                uint size = extent.FileSize;
                int rawLength = (int)Math.Max(Constants.SectorSize,
                    RoundUpToSector(size));
                if (absolute < 0 || absolute + rawLength > stream.Length)
                    throw new InvalidDataException(
                        $"Directory table '{extent.Path}' at sector {extent.StartSector} lies outside the image.");
                byte[] raw = new byte[rawLength];
                ReadExactAt(stream, absolute, raw);
                directories.Add(new XisoXrdDirectoryEntry(extent.Path, extent.StartSector, size,
                    ParseDirectoryRecords(raw))
                {
                    RawBytes = raw,
                });
            }
        }
        catch (XisoFormatException ex)
        {
            throw new InvalidDataException($"Cannot read XISO filesystem for XRD: {ex.Message}", ex);
        }

        List<XisoXrdFileEntry> videoFiles = [];
        if (version == 2)
        {
            bool videoAvailable = isRedumpDump &&
                                  layout.VideoL0 is { ByteLength: > 0, ByteOffset: 0 } &&
                                  layout.VideoL1 is { ByteLength: > 0 } &&
                                  layout.VideoL1.ByteOffset >= 0 &&
                                  layout.VideoL1.ByteOffset + layout.VideoL1.ByteLength <= fileLength &&
                                  layout.VideoL0.ByteLength + layout.VideoL1.ByteLength <= fileLength;
            if (!videoAvailable)
            {
                warnings.Add("Video ISO file table is empty (video partition filesystem not enumerated).");
            }
            else
            {
                try
                {
                    videoFiles = EnumerateVideoFiles(stream, layout.VideoL0!.ByteLength,
                        layout.VideoL1!.ByteLength, layout.VideoL1.ByteOffset, options, ct);
                    if (videoFiles.Count == 0)
                    {
                        warnings.Add(
                            "Video ISO file table is empty (video partition filesystem contains no files).");
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or XisoFormatException)
                {
                    warnings.Add(
                        $"Video ISO file table is empty (video partition filesystem could not be enumerated: {ex.Message})");
                }
            }
        }

        if (!options.IncludeFileHashes && (files.Count > 0 || videoFiles.Count > 0))
            warnings.Add("Per-file SHA-1 hashing disabled; file table hashes are zeroed.");

        return new XisoXrdDocument
        {
            SourcePath = imagePath,
            IsRedumpDump = isRedumpDump,
            Version = version,
            XgdType = xgdType,
            XgdSubtype = xgdSubtype,
            Ringcode = ringcode,
            Redump = redump,
            RawXiso = rawXiso,
            CookedXiso = cookedXiso,
            VideoIso = videoIso,
            WipedVideoIso = wipedVideo,
            Filler = filler,
            SecuritySectors = securitySectors,
            XboxCertificate = xbeCert,
            Xbox360Certificate = xexCert,
            Files = files,
            VolumeDescriptor = volumeDescriptor,
            LayoutDescriptor = layoutDescriptor,
            Directories = directories,
            VideoFiles = videoFiles,
            Warnings = warnings,
        };
    }

    /// <summary>
    /// Builds and serializes XRD metadata in one call.
    /// </summary>
    /// <param name="imagePath">Source image path.</param>
    /// <param name="options">Generation options; <c>null</c> uses defaults.</param>
    /// <returns>The complete XRD binary payload.</returns>
    public static byte[] Generate(string imagePath, XisoXrdOptions? options = null) =>
        Serialize(Build(imagePath, options));

    /// <summary>
    /// Serializes an <see cref="XisoXrdDocument"/> to the SabreTools XRD binary format.
    /// </summary>
    /// <param name="document">Metadata document to serialize.</param>
    /// <returns>The complete XRD binary payload.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
    /// <exception cref="InvalidDataException">The document has invalid field lengths or shape.</exception>
    public static byte[] Serialize(XisoXrdDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Version is not (1 or 2))
            throw new InvalidDataException($"Unsupported XRD version {document.Version}; expected 1 or 2.");
        if (document.XgdType is not (1 or 2 or 3 or 0xFF))
            throw new InvalidDataException($"Unsupported XGD type 0x{document.XgdType:X2}.");
        if (document.XgdType == 1 && document.XboxCertificate is null)
            throw new InvalidDataException("XGD1 XRD requires an Xbox certificate.");
        if (document.XgdType is 2 or 3 && document.Xbox360Certificate is null)
            throw new InvalidDataException("XGD2/XGD3 XRD requires an Xbox 360 certificate.");
        if (document.Version == 2 && document.WipedVideoIso is null)
            throw new InvalidDataException("XRD version 2 requires WipedVideoIso fields.");

        using MemoryStream ms = new();
        ms.Write(Magic);
        ms.WriteByte(document.Version);
        ms.WriteByte(document.XgdType);
        ms.WriteByte(document.XgdSubtype);
        ms.Write(EncodeRingcode(document.Ringcode));

        WriteDigest(ms, document.Redump);
        WriteDigest(ms, document.RawXiso);
        WriteDigest(ms, document.CookedXiso);
        WriteDigest(ms, document.VideoIso);
        if (document.Version == 2)
            WriteDigest(ms, document.WipedVideoIso!);
        WriteDigest(ms, document.Filler);

        int securitySectorCount = document.XgdType switch
        {
            1 => 16,
            2 or 3 => 2,
            _ => 0,
        };
        for (int i = 0; i < securitySectorCount; i++)
        {
            WriteUInt32(ms, i < document.SecuritySectors.Count ? document.SecuritySectors[i] : 0u);
        }

        if (document.XgdType == 1)
        {
            WriteXboxCertificate(ms, document.XboxCertificate!);
        }
        else if (document.XgdType is 2 or 3)
        {
            WriteXbox360Certificate(ms, document.Xbox360Certificate!);
        }

        WriteInt32(ms, document.Files.Count);
        foreach (XisoXrdFileEntry file in document.Files)
            WriteFileEntry(ms, file);

        WriteBlock(ms, document.VolumeDescriptor, Constants.SectorSize);
        if (document.LayoutDescriptor is not null)
            WriteBlock(ms, document.LayoutDescriptor, Constants.SectorSize);

        WriteInt32(ms, document.Directories.Count);
        foreach (XisoXrdDirectoryEntry directory in document.Directories)
        {
            WriteUInt32(ms, directory.Offset);
            WriteUInt32(ms, directory.Size);
            byte[] raw = directory.RawBytes.Length > 0
                ? directory.RawBytes
                : SerializeDirectoryRecords(directory);
            ms.Write(raw);
        }

        if (document.Version == 2)
        {
            WriteInt32(ms, document.VideoFiles.Count);
            foreach (XisoXrdFileEntry file in document.VideoFiles)
                WriteFileEntry(ms, file);
        }

        byte[] prefix = ms.ToArray();
        if ((ulong)prefix.Length > uint.MaxValue)
            throw new InvalidDataException("XRD payload exceeds the 32-bit XRDSize field.");
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)prefix.Length);
        ms.Write(size);
        ms.Write(SHA1.HashData(prefix));
        return ms.ToArray();
    }

    /// <summary>
    /// Performs structural validation of an XRD payload (magic, version,
    /// trailing XRDSize offset and XRDSHA1 digest).
    /// </summary>
    /// <param name="xrd">XRD bytes to validate.</param>
    /// <returns>A <see cref="XisoXrdValidationResult"/> with any issues.</returns>
    public static XisoXrdValidationResult Validate(ReadOnlySpan<byte> xrd)
    {
        List<string> issues = [];
        if (xrd.Length < Magic.Length + 3 + 24)
        {
            issues.Add("XRD payload is too short.");
            return new XisoXrdValidationResult(false, issues);
        }

        if (!xrd[..Magic.Length].SequenceEqual(Magic))
            issues.Add("XRD magic is invalid (expected 'XRD\\xFF\\x00').");
        byte version = xrd[5];
        if (version is not (1 or 2))
            issues.Add($"XRD version {version} is not supported (expected 1 or 2).");
        byte xgdType = xrd[6];
        if (xgdType is not (1 or 2 or 3 or 0xFF))
            issues.Add($"XRD XGD type 0x{xgdType:X2} is not recognized.");

        ReadOnlySpan<byte> tail = xrd[^24..];
        uint xrdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail);
        if (xrdSize != xrd.Length - 24)
        {
            issues.Add(
                $"XRDSize field is {xrdSize} but the file has {xrd.Length - 24} bytes before it.");
        }
        else
        {
            byte[] actual = SHA1.HashData(xrd[..(int)xrdSize]);
            if (!actual.AsSpan().SequenceEqual(tail[4..]))
                issues.Add("XRDSHA1 does not match the bytes prior to the XRDSize field.");
        }

        return new XisoXrdValidationResult(issues.Count == 0, issues);
    }

    private static (byte XgdType, byte Subtype) ResolveXgd(XisoDiscLayout layout, bool isRedumpDump)
    {
        if (!isRedumpDump || layout.RedumpTypeIndex is not { } redumpType)
            return (0xFF, 0xFF);

        int? wave = ParseWave(layout.Wave);
        return redumpType switch
        {
            0 => (1, 0),
            1 => (1, 1),
            2 => (2, 0),
            3 => (2, 1),
            4 => (2, 2),
            5 => (2, Xgd2WaveSubtype(wave)),
            6 => (2, 0x81),
            7 => (3, Xgd3BetaSubtype(wave)),
            8 => (3, 1),
            _ => (0xFF, 0xFF),
        };
    }

    private static byte Xgd3BetaSubtype(int? wave)
    {
        if (wave == 23)
            return 0x80;
        return 0;
    }

    private static byte Xgd2WaveSubtype(int? wave)
    {
        if (wave is >= 0 and <= 20)
            return (byte)wave.Value;
        return wave == 21 ? (byte)0x81 : (byte)0xFF;
    }

    private static int? ParseWave(string? wave)
    {
        if (string.IsNullOrEmpty(wave))
            return null;
        if (wave.Equals("XGD2 Hybrid", StringComparison.OrdinalIgnoreCase))
            return 21;
        if (wave.Equals("XGD3 Beta", StringComparison.OrdinalIgnoreCase))
            return 23;
        const string prefix = "XGD2 Wave ";
        if (wave.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(wave[prefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture,
                out int index))
        {
            return index;
        }

        return null;
    }

    private static long ResolveGameLength(XisoDiscLayout layout, long available)
    {
        if (available <= 0)
            return 0;
        if (!layout.IsContainer && layout.VideoTypeIndex is { } videoType && videoType >= 0)
        {
            int xisoType = XgdTables.GetXisoTypeFromVideo(videoType);
            long expected = XgdTables.XisoLength[xisoType];
            if (expected > 0)
                return Math.Min(expected, available);
        }

        return available;
    }

    private static XisoXrdImageDigest ComputeCookedDigest(Stream stream, long gameOffset, long gameLength,
        List<string> warnings, CancellationToken ct)
    {
        List<(uint Start, uint End)> ranges;
        try
        {
            (List<(uint Start, uint End)> sys, List<(uint Start, uint End)> file) =
                XisoRanges.GetXisoRanges(stream, gameOffset, quiet: true);
            ranges = XisoRanges.MergeRanges(sys, file);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XisoFormatException)
        {
            warnings.Add($"Could not enumerate XISO extents for CookedXISO digest: {ex.Message}");
            return XisoXrdImageDigest.Empty;
        }

        if (ranges.Count == 0)
        {
            warnings.Add("No XISO extents found; CookedXISO digest is zeroed.");
            return XisoXrdImageDigest.Empty;
        }

        long absoluteEnd = ((long)ranges[^1].End + 1) * Constants.SectorSize;
        long viewLength = Math.Clamp(absoluteEnd - gameOffset, 0, gameLength);
        if (viewLength <= 0)
            return XisoXrdImageDigest.Empty;

        List<(long ViewStart, long SourceOffset, long Length)> segments = [];
        foreach ((uint start, uint end) in ranges)
        {
            long viewStart = Math.Max(0, ((long)start * Constants.SectorSize) - gameOffset);
            long viewEnd = Math.Min(viewLength, ((long)(end + 1) * Constants.SectorSize) - gameOffset);
            if (viewEnd <= viewStart)
                continue;
            segments.Add((viewStart, gameOffset + viewStart, viewEnd - viewStart));
        }

        return HashSegments(stream, viewLength, segments, ct);
    }

    private static XisoXrdImageDigest ComputeWipedVideoDigest(Stream stream, long l0, long l1, long l1Start,
        XisoDiscLayout layout, List<string> warnings, CancellationToken ct)
    {
        long videoLength = l0 + l1;
        if (layout.VideoTypeIndex is not (16 or 17 or 18))
            return HashSegments(stream, videoLength, [(0, 0, l0), (l0, l1Start, l1)], ct);

        long? updateVideoOffset = FindUpdateOffsetInVideo(stream, l0, l1, l1Start, ct);
        if (updateVideoOffset is not { } updateOffset || updateOffset < l0 || updateOffset >= videoLength)
        {
            warnings.Add("No XGD3 system update region detected in the video partition; WipedVideoISO equals VideoISO.");
            return HashSegments(stream, videoLength, [(0, 0, l0), (l0, l1Start, l1)], ct);
        }

        long updateLength = Math.Max(0, videoLength - updateOffset - Constants.SectorSize);
        if (updateLength <= 0)
            return HashSegments(stream, videoLength, [(0, 0, l0), (l0, l1Start, l1)], ct);

        // Zero the update region within the joined L0+L1 video view.
        long updateViewStart = updateOffset;
        long updateViewEnd = Math.Min(videoLength, updateOffset + updateLength);
        List<(long ViewStart, long SourceOffset, long Length)> segments = [(0, 0, l0)];
        long l1ViewStart = l0;
        long relStart = updateViewStart - l1ViewStart;
        long relEnd = updateViewEnd - l1ViewStart;
        if (relStart > 0)
            segments.Add((l1ViewStart, l1Start, Math.Min(relStart, l1)));
        if (relEnd < l1)
            segments.Add((l1ViewStart + relEnd, l1Start + relEnd, l1 - relEnd));
        return HashSegments(stream, videoLength, segments, ct);
    }

    private static long? FindUpdateOffsetInVideo(Stream stream, long l0, long l1, long l1Start, CancellationToken ct)
    {
        long videoLength = l0 + l1;
        long updateOffset = videoLength;
        byte[] probe = new byte[FillerPattern.Length];
        while (updateOffset >= Constants.SectorSize)
        {
            ct.ThrowIfCancellationRequested();
            long sectorStart = updateOffset - Constants.SectorSize;
            if (sectorStart < l0)
                break;
            long source = l1Start + (sectorStart - l0);
            if (!TryReadAt(stream, source, probe))
                break;
            if (probe.AsSpan().SequenceEqual(FillerPattern))
                break;
            updateOffset -= Constants.SectorSize;
        }

        return updateOffset < videoLength ? updateOffset : null;
    }

    private static List<uint> BuildSecuritySectors(XisoDiscLayout layout, byte xgdType, List<string> warnings)
    {
        if (xgdType is not (1 or 2 or 3))
            return [];
        int expected = xgdType == 1 ? 16 : 2;
        List<uint> result = new(expected);
        IReadOnlyList<DiscSecuritySectorRange> ranges = layout.SecuritySectors;
        for (int i = 0; i < expected; i++)
        {
            if (i < ranges.Count && ranges[i].StartSector is >= 0 and <= uint.MaxValue)
                result.Add((uint)ranges[i].StartSector);
            else
                result.Add(0);
        }

        if (ranges.Count < expected)
        {
            warnings.Add(
                $"Security-sector range table has {ranges.Count} range(s); expected {expected} for " +
                $"{layout.XgdType}; missing entries are zero-filled.");
        }

        return result;
    }

    private static void WriteDigest(Stream stream, XisoXrdImageDigest digest)
    {
        Span<byte> size = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(size, unchecked((ulong)Math.Max(0, digest.Size)));
        stream.Write(size);
        stream.Write(DecodeHex(digest.Crc32, 4, "CRC32"));
        stream.Write(DecodeHex(digest.Md5, 16, "MD5"));
        stream.Write(DecodeHex(digest.Sha1, 20, "SHA-1"));
    }

    private static void WriteFileEntry(Stream stream, XisoXrdFileEntry entry)
    {
        WriteUInt32(stream, entry.Offset);
        Span<byte> size = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(size, entry.Size);
        stream.Write(size);
        stream.Write(DecodeHex(entry.Sha1, 20, "SHA-1"));
    }

    private static void WriteXboxCertificate(Stream stream, XisoXrdXboxCertificate cert)
    {
        WriteUInt32(stream, cert.SizeOfCertificate);
        WriteUInt32(stream, cert.TimeDate);
        WriteUInt32(stream, cert.TitleId);
        WriteBlock(stream, cert.TitleNameRaw, 0x50);
        for (int i = 0; i < 16; i++)
            WriteUInt32(stream, i < cert.AlternativeTitleIds.Length ? cert.AlternativeTitleIds[i] : 0);
        WriteUInt32(stream, cert.AllowedMedia);
        WriteUInt32(stream, cert.GameRegion);
        WriteUInt32(stream, cert.GameRatings);
        WriteUInt32(stream, cert.DiskNumber);
        WriteUInt32(stream, cert.Version);
        WriteBlock(stream, cert.LanKey, 16);
        WriteBlock(stream, cert.SignatureKey, 16);
        for (int i = 0; i < 16; i++)
            WriteBlock(stream, i < cert.AlternateSignatureKeys.Length
                ? cert.AlternateSignatureKeys[i]
                : new byte[16], 16);
        WriteUInt32(stream, cert.OriginalCertificateSize);
        WriteUInt32(stream, cert.OnlineService);
        WriteUInt32(stream, cert.SecurityFlags);
        WriteBlock(stream, cert.CodeEncKey, 16);
    }

    private static void WriteXbox360Certificate(Stream stream, XisoXrdXbox360Certificate cert)
    {
        WriteUInt32BigEndian(stream, cert.Length);
        WriteUInt32BigEndian(stream, cert.ImageSize);
        WriteBlock(stream, cert.Signature, 256);
        WriteUInt32BigEndian(stream, cert.BaseFileLoadAddress);
        WriteUInt32BigEndian(stream, cert.ImageFlags);
        WriteUInt32BigEndian(stream, cert.ImageBaseAddress);
        WriteBlock(stream, cert.UnknownHash1, 20);
        WriteUInt32BigEndian(stream, cert.Unknown0128);
        WriteBlock(stream, cert.UnknownHash2, 20);
        WriteBlock(stream, cert.MediaId, 16);
        WriteBlock(stream, cert.XexFileKey, 16);
        WriteUInt32BigEndian(stream, cert.Unknown0160);
        WriteBlock(stream, cert.UnknownHash3, 20);
        WriteUInt32BigEndian(stream, cert.RegionFlags);
        WriteUInt32BigEndian(stream, cert.AllowedMediaTypeFlags);
        WriteUInt32BigEndian(stream, (uint)cert.Table.Count);
        foreach (XisoXrdXbox360TableEntry entry in cert.Table)
        {
            WriteUInt32BigEndian(stream, entry.Id);
            WriteBlock(stream, entry.Data, 20);
        }
    }

    private static byte[] SerializeDirectoryRecords(XisoXrdDirectoryEntry directory)
    {
        using MemoryStream ms = new();
        Span<byte> header = stackalloc byte[14];
        foreach (XisoXrdDirectoryRecord record in directory.Records)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(header[..2], record.LeftChildOffset);
            BinaryPrimitives.WriteUInt16LittleEndian(header[2..4], record.RightChildOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], record.ExtentOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(header[8..12], record.ExtentSize);
            header[12] = record.Attributes;
            byte[] name = Latin1Encoding.Instance.GetBytes(record.Name);
            header[13] = checked((byte)name.Length);
            ms.Write(header);
            ms.Write(name);
            int pad = (4 - ((14 + name.Length) % 4)) % 4;
            for (int i = 0; i < pad; i++)
                ms.WriteByte(Constants.PadByte);
        }

        int minimum = (int)Math.Max(Constants.SectorSize, RoundUpToSector(directory.Size));
        while (ms.Length < minimum)
            ms.WriteByte(Constants.PadByte);
        return ms.ToArray();
    }

    private static byte[] EncodeRingcode(string ringcode)
    {
        byte[] result = new byte[8];
        Array.Fill(result, (byte)'0');
        if (string.IsNullOrEmpty(ringcode))
            return result;
        byte[] encoded = Latin1Encoding.Instance.GetBytes(ringcode);
        Array.Copy(encoded, result, Math.Min(8, encoded.Length));
        return result;
    }

    private static void WriteBlock(Stream stream, byte[]? data, int length)
    {
        if (data is null || data.Length == 0)
        {
            stream.Write(new byte[length]);
            return;
        }

        if (data.Length >= length)
        {
            stream.Write(data, 0, length);
            return;
        }

        stream.Write(data);
        stream.Write(new byte[length - data.Length]);
    }

    private static byte[] DecodeHex(string? hex, int expectedBytes, string name)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return new byte[expectedBytes];
        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(hex.Trim());
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException($"XRD {name} digest '{hex}' is not valid hexadecimal.", ex);
        }

        if (bytes.Length != expectedBytes)
            throw new InvalidDataException(
                $"XRD {name} digest must be {expectedBytes} bytes ({expectedBytes * 2} hex chars), got {bytes.Length}.");
        return bytes;
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteUInt32BigEndian(Stream stream, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        stream.Write(buf);
    }

    private static bool TryReadXbeCertificate(Stream stream, string imagePath, VolumeInfo volume,
        out XisoXrdXboxCertificate? certificate, out string? error)
    {
        certificate = null;
        error = null;
        EntryInfo? entry = FindRootExecutable(stream, imagePath, "/default.xbe", "/default_mp.xbe",
            out string? resolvedPath);
        if (entry is null)
        {
            error = "root default.xbe not found";
            return false;
        }

        long start = ((long)entry.StartSector * Constants.SectorSize) + volume.DiscLseek;
        byte[] header = new byte[0x12C];
        if (entry.FileSize < header.Length || !TryReadAt(stream, start, header))
        {
            error = $"{resolvedPath} header is truncated";
            return false;
        }

        if (header[0] != (byte)'X' || header[1] != (byte)'B' || header[2] != (byte)'E' || header[3] != (byte)'H')
        {
            error = $"{resolvedPath} is not an XBEH executable";
            return false;
        }

        uint baseAddress = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x104));
        uint certAddress = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x118));
        long certOffset = (long)certAddress - baseAddress;
        if (certOffset < 0 || certOffset >= entry.FileSize)
        {
            error = $"{resolvedPath} certificate address lies outside the file";
            return false;
        }

        long available = entry.FileSize - certOffset;
        int toRead = (int)Math.Min(492, available);
        if (toRead < 0x1D0)
        {
            error = $"{resolvedPath} certificate is truncated ({toRead} bytes)";
            return false;
        }

        byte[] cert = new byte[toRead];
        if (!TryReadAt(stream, start + certOffset, cert))
        {
            error = $"Could not read {resolvedPath} certificate";
            return false;
        }

        uint sizeOfCertificate = BinaryPrimitives.ReadUInt32LittleEndian(cert);
        byte[] titleNameRaw = new byte[0x50];
        Array.Copy(cert, 0x0C, titleNameRaw, 0, titleNameRaw.Length);
        string titleName = Encoding.Unicode.GetString(titleNameRaw);
        int nul = titleName.IndexOf('\0');
        if (nul >= 0)
            titleName = titleName[..nul];

        uint[] altIds = new uint[16];
        for (int i = 0; i < altIds.Length; i++)
            altIds[i] = BinaryPrimitives.ReadUInt32LittleEndian(cert.AsSpan(0x5C + (i * 4)));

        byte[][] altKeys = new byte[16][];
        for (int i = 0; i < altKeys.Length; i++)
        {
            altKeys[i] = new byte[16];
            Array.Copy(cert, 0xD0 + (i * 16), altKeys[i], 0, 16);
        }

        uint originalSize = 0, onlineService = 0, securityFlags = 0;
        byte[] codeEncKey = new byte[16];
        if (cert.Length >= 0x1EC)
        {
            originalSize = BinaryPrimitives.ReadUInt32LittleEndian(cert.AsSpan(0x1D0));
            onlineService = BinaryPrimitives.ReadUInt32LittleEndian(cert.AsSpan(0x1D4));
            securityFlags = BinaryPrimitives.ReadUInt32LittleEndian(cert.AsSpan(0x1D8));
            Array.Copy(cert, 0x1DC, codeEncKey, 0, 16);
        }

        certificate = new XisoXrdXboxCertificate
        {
            SizeOfCertificate = sizeOfCertificate,
            TimeDate = BinaryPrimitives.ReadUInt32LittleEndian(cert.AsSpan(0x04)),
            TitleId = BinaryPrimitives.ReadUInt32LittleEndian(cert.AsSpan(0x08)),
            TitleName = titleName,
            TitleNameRaw = titleNameRaw,
            AlternativeTitleIds = altIds,
            AllowedMedia = BinaryPrimitives.ReadUInt32LittleEndian(cert.AsSpan(0x9C)),
            GameRegion = BinaryPrimitives.ReadUInt32LittleEndian(cert.AsSpan(0xA0)),
            GameRatings = BinaryPrimitives.ReadUInt32LittleEndian(cert.AsSpan(0xA4)),
            DiskNumber = BinaryPrimitives.ReadUInt32LittleEndian(cert.AsSpan(0xA8)),
            Version = BinaryPrimitives.ReadUInt32LittleEndian(cert.AsSpan(0xAC)),
            LanKey = cert.AsSpan(0xB0, 16).ToArray(),
            SignatureKey = cert.AsSpan(0xC0, 16).ToArray(),
            AlternateSignatureKeys = altKeys,
            OriginalCertificateSize = originalSize,
            OnlineService = onlineService,
            SecurityFlags = securityFlags,
            CodeEncKey = codeEncKey,
        };
        return true;
    }

    private static bool TryReadXexCertificate(Stream stream, string imagePath, VolumeInfo volume,
        out XisoXrdXbox360Certificate? certificate, out string? error)
    {
        certificate = null;
        error = null;
        EntryInfo? entry = FindRootExecutable(stream, imagePath, "/default.xex", "/default_mp.xex",
            out string? resolvedPath);
        if (entry is null)
        {
            error = "root default.xex not found";
            return false;
        }

        long start = ((long)entry.StartSector * Constants.SectorSize) + volume.DiscLseek;
        byte[] header = new byte[0x18];
        if (entry.FileSize < header.Length || !TryReadAt(stream, start, header))
        {
            error = $"{resolvedPath} header is truncated";
            return false;
        }

        if (header[0] != (byte)'X' || header[1] != (byte)'E' || header[2] != (byte)'X' || header[3] != (byte)'2')
        {
            error = $"{resolvedPath} is not an XEX2 executable";
            return false;
        }

        uint securityOffset = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x10));
        if (securityOffset > entry.FileSize || entry.FileSize - securityOffset < 388)
        {
            error = $"{resolvedPath} certificate is truncated";
            return false;
        }

        byte[] cert = new byte[388];
        if (!TryReadAt(stream, start + securityOffset, cert))
        {
            error = $"Could not read {resolvedPath} certificate";
            return false;
        }

        uint tableCount = BinaryPrimitives.ReadUInt32BigEndian(cert.AsSpan(0x180));
        if (tableCount > 1024)
        {
            error = $"{resolvedPath} certificate table is implausible ({tableCount} entries)";
            return false;
        }

        long tableBytes = (long)tableCount * 24;
        if ((long)securityOffset + 388 + tableBytes > entry.FileSize)
        {
            error = $"{resolvedPath} certificate table is truncated";
            return false;
        }

        XisoXrdXbox360TableEntry[] table = new XisoXrdXbox360TableEntry[tableCount];
        if (tableCount > 0)
        {
            byte[] rawTable = new byte[tableBytes];
            if (!TryReadAt(stream, start + securityOffset + 388, rawTable))
            {
                error = $"Could not read {resolvedPath} certificate table";
                return false;
            }

            for (int i = 0; i < table.Length; i++)
            {
                int offset = i * 24;
                table[i] = new XisoXrdXbox360TableEntry(
                    BinaryPrimitives.ReadUInt32BigEndian(rawTable.AsSpan(offset)),
                    rawTable.AsSpan(offset + 4, 20).ToArray());
            }
        }

        certificate = new XisoXrdXbox360Certificate
        {
            Length = BinaryPrimitives.ReadUInt32BigEndian(cert.AsSpan(0x00)),
            ImageSize = BinaryPrimitives.ReadUInt32BigEndian(cert.AsSpan(0x04)),
            Signature = cert.AsSpan(0x08, 256).ToArray(),
            BaseFileLoadAddress = BinaryPrimitives.ReadUInt32BigEndian(cert.AsSpan(0x108)),
            ImageFlags = BinaryPrimitives.ReadUInt32BigEndian(cert.AsSpan(0x10C)),
            ImageBaseAddress = BinaryPrimitives.ReadUInt32BigEndian(cert.AsSpan(0x110)),
            UnknownHash1 = cert.AsSpan(0x114, 20).ToArray(),
            Unknown0128 = BinaryPrimitives.ReadUInt32BigEndian(cert.AsSpan(0x128)),
            UnknownHash2 = cert.AsSpan(0x12C, 20).ToArray(),
            MediaId = cert.AsSpan(0x140, 16).ToArray(),
            XexFileKey = cert.AsSpan(0x150, 16).ToArray(),
            Unknown0160 = BinaryPrimitives.ReadUInt32BigEndian(cert.AsSpan(0x160)),
            UnknownHash3 = cert.AsSpan(0x164, 20).ToArray(),
            RegionFlags = BinaryPrimitives.ReadUInt32BigEndian(cert.AsSpan(0x178)),
            AllowedMediaTypeFlags = BinaryPrimitives.ReadUInt32BigEndian(cert.AsSpan(0x17C)),
            Table = table,
        };
        return true;
    }

    private static EntryInfo? FindRootExecutable(Stream stream, string imagePath, string primary,
        string secondary, out string? resolvedPath)
    {
        resolvedPath = null;
        foreach (string path in new[] { primary, secondary })
        {
            EntryInfo? entry = XisoReader.GetEntryInfo(stream, imagePath, path);
            if (entry is null || entry.IsDirectory)
                continue;
            resolvedPath = path;
            return entry;
        }

        return null;
    }

    private const int Iso9660DirectoryFlag = 0x02;
    private const int Iso9660PvdSector = 16;
    private const int MaxVideoIsoDirectoryBytes = 64 * 1024 * 1024;
    private const int MaxVideoIsoEntries = 65536;

    private static List<XisoXrdFileEntry> EnumerateVideoFiles(Stream stream, long l0, long l1, long l1Start,
        XisoXrdOptions options, CancellationToken ct)
    {
        long videoLength = checked(l0 + l1);
        if (l0 <= 0 || l1 <= 0 || l1Start < 0 || l1Start + l1 > stream.Length)
            throw new InvalidDataException("Video partition ranges lie outside the source image.");

        byte[] pvd = new byte[Constants.SectorSize];
        if (!TryReadVideoAt(stream, (long)Iso9660PvdSector * Constants.SectorSize, pvd, l0, l1Start,
                videoLength) ||
            pvd[0] != 1 ||
            !pvd.AsSpan(1, 5).SequenceEqual("CD001"u8) ||
            pvd[6] != 1)
        {
            throw new InvalidDataException("No ISO9660 primary volume descriptor was found in the video partition.");
        }

        ushort logicalBlockSize = BinaryPrimitives.ReadUInt16LittleEndian(pvd.AsSpan(128));
        if (logicalBlockSize != Constants.SectorSize)
        {
            throw new InvalidDataException(
                $"Unsupported ISO9660 logical block size {logicalBlockSize} in the video partition.");
        }

        int rootRecordLength = pvd[156];
        if (rootRecordLength < 34)
            throw new InvalidDataException("ISO9660 primary volume descriptor has no root directory record.");
        int rootExtAttrLength = pvd[157];
        uint rootExtent = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(158));
        uint rootSize = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(166));
        byte rootFlags = pvd[156 + 25];
        if ((rootFlags & Iso9660DirectoryFlag) == 0 || rootSize == 0)
            throw new InvalidDataException("ISO9660 root directory record is invalid.");

        List<VideoFileCandidate> candidates = [];
        HashSet<(uint, uint)> visited = [];
        int entryCount = 0;
        WalkVideoDirectory(stream, rootExtent + (uint)rootExtAttrLength, rootSize, string.Empty, 0,
            l0, l1Start, videoLength, candidates, visited, ref entryCount, ct);

        List<VideoFileCandidate> ordered = candidates
            .OrderBy(static candidate => candidate.Extent)
            .ThenBy(static candidate => candidate.Path, StringComparer.Ordinal)
            .ToList();
        List<XisoXrdFileEntry> files = new(ordered.Count);
        foreach (VideoFileCandidate candidate in ordered)
        {
            ct.ThrowIfCancellationRequested();
            long offset = (long)candidate.Extent * Constants.SectorSize;
            if (offset < 0 || offset + candidate.Size > videoLength)
            {
                throw new InvalidDataException(
                    $"Video ISO file '{candidate.Path}' at sector {candidate.Extent} lies outside the video partition.");
            }

            string sha1 = options.IncludeFileHashes
                ? HashVideoFileSha1(stream, offset, candidate.Size, l0, l1Start, videoLength,
                    candidate.Path, options.Progress, ct)
                : new string('0', 40);
            files.Add(new XisoXrdFileEntry(candidate.Path, candidate.Extent, candidate.Size, sha1));
            options.Progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
                Count: files.Count, Path: candidate.Path, Sector: candidate.Extent, Size: candidate.Size));
        }

        return files;
    }

    private static void WalkVideoDirectory(Stream stream, uint extent, uint size, string parentPath,
        int depth, long l0, long l1Start, long videoLength, List<VideoFileCandidate> candidates,
        HashSet<(uint, uint)> visited, ref int entryCount, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > Constants.MaxTocDepth)
        {
            throw new InvalidDataException(
                $"Video ISO directory depth exceeds {Constants.MaxTocDepth} under '{parentPath}'.");
        }

        if (size == 0 || size > MaxVideoIsoDirectoryBytes || size > videoLength)
            throw new InvalidDataException($"Video ISO directory '{parentPath}' has an invalid size {size} bytes.");
        if (!visited.Add((extent, size)))
            throw new InvalidDataException($"Video ISO directory cycle detected under '{parentPath}'.");

        byte[] raw = new byte[(int)size];
        if (!TryReadVideoAt(stream, (long)extent * Constants.SectorSize, raw, l0, l1Start, videoLength))
        {
            throw new InvalidDataException(
                $"Video ISO directory '{parentPath}' at sector {extent} lies outside the video partition.");
        }

        int position = 0;
        while (position < raw.Length)
        {
            ct.ThrowIfCancellationRequested();
            int recordLength = raw[position];
            if (recordLength == 0)
            {
                int next = ((position / Constants.SectorSize) + 1) * Constants.SectorSize;
                if (next <= position)
                    break;
                position = next;
                continue;
            }

            if (recordLength < 34 || position + recordLength > raw.Length)
            {
                throw new InvalidDataException(
                    $"Video ISO directory '{parentPath}' has an invalid record at offset {position}.");
            }

            int extAttrLength = raw[position + 1];
            uint entryExtent = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(position + 2));
            uint entrySize = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(position + 10));
            byte flags = raw[position + 25];
            int nameLength = raw[position + 32];
            if (nameLength == 0 || 33 + nameLength > recordLength)
            {
                throw new InvalidDataException(
                    $"Video ISO directory '{parentPath}' has an invalid record name at offset {position}.");
            }

            byte firstByte = raw[position + 33];
            if (nameLength == 1 && (firstByte == 0 || firstByte == 1))
            {
                position += recordLength;
                continue;
            }

            if (++entryCount > MaxVideoIsoEntries)
            {
                throw new InvalidDataException(
                    $"Video ISO directory tree exceeds {MaxVideoIsoEntries} entries.");
            }

            string name = NormalizeIso9660Name(
                Latin1Encoding.Instance.GetString(raw, position + 33, nameLength));
            string path = parentPath.Length == 0 ? "/" + name : parentPath + "/" + name;
            long adjustedExtent = entryExtent + extAttrLength;
            if (adjustedExtent > uint.MaxValue)
                throw new InvalidDataException($"Video ISO entry '{path}' has an invalid extent.");

            if ((flags & Iso9660DirectoryFlag) != 0)
            {
                if (entrySize > 0)
                {
                    WalkVideoDirectory(stream, (uint)adjustedExtent, entrySize, path, depth + 1,
                        l0, l1Start, videoLength, candidates, visited, ref entryCount, ct);
                }
            }
            else
            {
                candidates.Add(new VideoFileCandidate(path, (uint)adjustedExtent, entrySize));
            }

            position += recordLength;
        }
    }

    private static string NormalizeIso9660Name(string name)
    {
        int semicolon = name.LastIndexOf(';');
        if (semicolon > 0 && semicolon + 1 < name.Length)
        {
            bool versionSuffix = true;
            for (int i = semicolon + 1; i < name.Length; i++)
            {
                if (name[i] is < '0' or > '9')
                {
                    versionSuffix = false;
                    break;
                }
            }

            if (versionSuffix)
                name = name[..semicolon];
        }

        name = name.TrimEnd('.');
        return name.Length == 0 ? "_" : name;
    }

    private static bool TryReadVideoAt(Stream stream, long videoOffset, Span<byte> buffer, long l0, long l1Start,
        long videoLength)
    {
        if (videoOffset < 0 || videoOffset + buffer.Length > videoLength)
            return false;

        long done = 0;
        while (done < buffer.Length)
        {
            long viewPosition = videoOffset + done;
            long sourceOffset = viewPosition < l0
                ? viewPosition
                : l1Start + (viewPosition - l0);
            long segmentEnd = viewPosition < l0 ? l0 : videoLength;
            int chunk = (int)Math.Min(buffer.Length - done, segmentEnd - viewPosition);
            if (chunk <= 0)
                return false;
            if (!TryReadAt(stream, sourceOffset, buffer.Slice((int)done, chunk)))
                return false;
            done += chunk;
        }

        return true;
    }

    private static string HashVideoFileSha1(Stream stream, long viewOffset, uint size, long l0, long l1Start,
        long videoLength, string path, IProgress<ProgressInfo>? progress, CancellationToken ct)
    {
        using IncrementalHash sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        if (size == 0)
            return Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant();
        if (!stream.CanSeek)
            throw new InvalidDataException("Stream must be seekable for XRD file hashing.");

        byte[] buffer = new byte[1 << 20];
        long remaining = size;
        long hashed = 0;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            long viewPosition = viewOffset + hashed;
            long sourceOffset = viewPosition < l0
                ? viewPosition
                : l1Start + (viewPosition - l0);
            long segmentEnd = viewPosition < l0 ? l0 : videoLength;
            int toRead = (int)Math.Min(buffer.Length, Math.Min(remaining, segmentEnd - viewPosition));
            if (toRead <= 0 || !TryReadAt(stream, sourceOffset, buffer.AsSpan(0, toRead)))
            {
                throw new InvalidDataException(
                    $"Video ISO file '{path}' ended before its declared size {size}.");
            }

            sha1.AppendData(buffer, 0, toRead);
            remaining -= toRead;
            hashed += toRead;
            progress?.Report(new ProgressInfo(ProgressInfoType.FileProgress,
                Count: size, Path: path, Size: hashed));
        }

        return Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant();
    }

    private sealed record VideoFileCandidate(string Path, uint Extent, uint Size);

    private static string HashFileSha1(Stream stream, long offset, uint size, string path, long totalSize,
        IProgress<ProgressInfo>? progress, CancellationToken ct)
    {
        using IncrementalHash sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        if (size == 0)
            return Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant();
        if (!stream.CanSeek)
            throw new InvalidDataException("Stream must be seekable for XRD file hashing.");
        stream.Seek(offset, SeekOrigin.Begin);
        byte[] buffer = new byte[1 << 20];
        long remaining = size;
        long hashed = 0;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = stream.Read(buffer, 0, toRead);
            if (read <= 0)
                throw new InvalidDataException($"File '{path}' ended before its declared size {size}.");
            sha1.AppendData(buffer, 0, read);
            remaining -= read;
            hashed += read;
            progress?.Report(new ProgressInfo(ProgressInfoType.FileProgress,
                Count: totalSize, Path: path, Size: hashed));
        }

        return Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant();
    }

    private static IReadOnlyList<XisoXrdDirectoryRecord> ParseDirectoryRecords(byte[] raw)
    {
        List<XisoXrdDirectoryRecord> records = [];
        int position = 0;
        while (position + 14 <= raw.Length)
        {
            if (raw[position] == 0xFF && raw[position + 1] == 0xFF &&
                raw[position + 2] == 0xFF && raw[position + 3] == 0xFF)
            {
                break;
            }

            ushort left = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(position));
            ushort right = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(position + 2));
            uint extentOffset = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(position + 4));
            uint extentSize = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(position + 8));
            byte attributes = raw[position + 12];
            int nameLength = raw[position + 13];
            if (nameLength == 0 || position + 14 + nameLength > raw.Length)
                break;
            string name = Latin1Encoding.Instance.GetString(raw, position + 14, nameLength);
            records.Add(new XisoXrdDirectoryRecord(left, right, extentOffset, extentSize, attributes, name));
            int next = position + 14 + nameLength;
            next += (4 - (next % 4)) % 4;
            if (next <= position)
                break;
            position = next;
        }

        return records;
    }

    private static string BuildXboxRingcode(XisoXrdXboxCertificate certificate)
    {
        byte[] ringcode = new byte[8];
        uint titleId = certificate.TitleId;
        ringcode[0] = (byte)(titleId >> 24);
        ringcode[1] = (byte)(titleId >> 16);
        ushort idNum = (ushort)(titleId & 0xFFFF);
        string idText = idNum.ToString("D3", CultureInfo.InvariantCulture);
        for (int i = 0; i < 3; i++)
            ringcode[2 + i] = i < idText.Length ? (byte)idText[i] : (byte)'0';
        string versionText = (certificate.Version & 0xFF).ToString("D2", CultureInfo.InvariantCulture);
        ringcode[5] = (byte)versionText[0];
        ringcode[6] = (byte)versionText[1];
        ringcode[7] = (certificate.GameRegion & 0xFF) switch
        {
            1 => (byte)'A',
            2 => (byte)'J',
            4 => (byte)'E',
            _ => (byte)'?',
        };
        return Latin1Encoding.Instance.GetString(ringcode);
    }

    private static string BuildXbox360Ringcode(XisoXrdXbox360Certificate certificate)
    {
        if (certificate.MediaId.Length < 16)
            return "00000000";
        return Convert.ToHexString(certificate.MediaId.AsSpan(12, 4));
    }

    private static bool TryReadLayoutDescriptor(Stream stream, long gameOffset, VolumeInfo volume,
        out byte[]? descriptor)
    {
        descriptor = null;
        long offset = gameOffset + (((long)volume.DescriptorSector + 1) * Constants.SectorSize);
        byte[] probe = new byte[LayoutToolSignature.Length];
        if (!TryReadAt(stream, offset, probe))
            return false;
        if (!probe.AsSpan().SequenceEqual(LayoutToolSignature))
            return false;
        byte[] full = new byte[Constants.SectorSize];
        if (!TryReadAt(stream, offset, full))
            return false;
        descriptor = full;
        return true;
    }

    private static void ReadSectorAt(Stream stream, long offset, byte[] destination)
    {
        if (!TryReadAt(stream, offset, destination))
            throw new InvalidDataException($"Could not read sector at offset 0x{offset:X}.");
    }

    private static bool TryReadAt(Stream stream, long offset, Span<byte> buffer)
    {
        try
        {
            stream.Seek(offset, SeekOrigin.Begin);
            int total = 0;
            while (total < buffer.Length)
            {
                int read = stream.Read(buffer[total..]);
                if (read == 0)
                    return false;
                total += read;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static void ReadExactAt(Stream stream, long offset, Span<byte> buffer)
    {
        if (!TryReadAt(stream, offset, buffer))
            throw new InvalidDataException($"Could not read {buffer.Length} bytes at offset 0x{offset:X}.");
    }

    private static uint RoundUpToSector(uint size) =>
        (uint)((((ulong)size + Constants.SectorSize - 1) / Constants.SectorSize) * Constants.SectorSize);

    private static XisoXrdImageDigest HashSegments(Stream stream, long viewLength,
        IReadOnlyList<(long ViewStart, long SourceOffset, long Length)> segments, CancellationToken ct)
    {
        using DigestAccumulator accumulator = new();
        List<(long ViewStart, long SourceOffset, long Length)> ordered = segments
            .Where(static s => s.Length > 0 && s.ViewStart >= 0)
            .OrderBy(static s => s.ViewStart)
            .ToList();
        long cursor = 0;
        foreach ((long viewStart, long sourceStart, long length) in ordered)
        {
            long start = viewStart;
            long sourceOffset = sourceStart;
            long len = length;
            if (start + len > viewLength)
                len = Math.Max(0, viewLength - start);
            if (len <= 0)
                continue;
            if (start < cursor)
            {
                long trim = cursor - start;
                start = cursor;
                sourceOffset += trim;
                len -= trim;
            }

            if (len <= 0)
                continue;
            if (start > cursor)
            {
                accumulator.AppendZeros(start - cursor);
                cursor = start;
            }

            accumulator.CopyFrom(stream, sourceOffset, len, ct);
            cursor += len;
        }

        if (cursor < viewLength)
            accumulator.AppendZeros(viewLength - cursor);
        return accumulator.Finish();
    }

    private sealed class DigestAccumulator : IDisposable
    {
        private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        private readonly IncrementalHash _sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        private readonly byte[] _zeros = new byte[64 * 1024];
        private uint _crc = 0xFFFFFFFFu;
        private long _total;

        internal void Append(ReadOnlySpan<byte> data)
        {
            _md5.AppendData(data);
            _sha1.AppendData(data);
            uint crc = _crc;
            foreach (byte value in data)
                crc = (crc >> 8) ^ Crc32Table[(crc ^ value) & 0xFF];
            _crc = crc;
            _total += data.Length;
        }

        internal void AppendZeros(long count)
        {
            while (count > 0)
            {
                int chunk = (int)Math.Min(_zeros.Length, count);
                Append(_zeros.AsSpan(0, chunk));
                count -= chunk;
            }
        }

        internal void CopyFrom(Stream stream, long offset, long length, CancellationToken ct)
        {
            stream.Seek(offset, SeekOrigin.Begin);
            byte[] buffer = new byte[1 << 20];
            long remaining = length;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = stream.Read(buffer, 0, toRead);
                if (read <= 0)
                    throw new InvalidDataException("Source ended while hashing an XRD view.");
                Append(buffer.AsSpan(0, read));
                remaining -= read;
            }
        }

        internal XisoXrdImageDigest Finish() =>
            new(_total,
                (~_crc).ToString("x8", CultureInfo.InvariantCulture),
                Convert.ToHexString(_md5.GetHashAndReset()).ToLowerInvariant(),
                Convert.ToHexString(_sha1.GetHashAndReset()).ToLowerInvariant());

        public void Dispose()
        {
            _md5.Dispose();
            _sha1.Dispose();
        }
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
}
