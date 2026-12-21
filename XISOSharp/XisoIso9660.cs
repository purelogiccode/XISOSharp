using System.Buffers.Binary;
using XISOSharp.Logging;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// Read-only ECMA-119/ISO9660 volume-descriptor inspector. It parses the
/// descriptor sequence that starts at logical sector 16 (boot record, primary
/// and supplementary volume descriptors, volume partition descriptors and the
/// set terminator), including the primary/supplementary root directory record,
/// and reports structural warnings without modifying the image.
/// </summary>
/// <remarks>
/// This is deliberately a <em>descriptor</em> inspector, not a generic
/// ISO9660/UDF filesystem reader: path tables, directory trees, UDF and CD/DVD
/// track-TOC parsing are out of scope. XDVDFS-specific reading continues to go
/// through <see cref="XisoReader"/> and <see cref="XisoDiscInfo"/>.
/// </remarks>
public static class XisoIso9660
{
    /// <summary>Logical sector where an ECMA-119 volume descriptor sequence begins.</summary>
    public const int DescriptorStartSector = 16;

    /// <summary>Size of one volume descriptor in bytes.</summary>
    public const int DescriptorSize = Constants.SectorSize;

    /// <summary>Maximum number of descriptors scanned before reporting a missing terminator.</summary>
    public const int MaxDescriptors = 128;

    private static readonly byte[] StandardIdentifier = "CD001"u8.ToArray();

    /// <summary>
    /// Reads the ISO9660 volume descriptors of <paramref name="path"/>.
    /// </summary>
    /// <param name="path">
    /// Plain ISO/split ISO, CISO/CCI container or GOD container exposing a
    /// logical sector image. ZAR archives and STFS packages are not sector
    /// images and are rejected.
    /// </param>
    /// <param name="baseSector">
    /// Optional number of 2048-byte sectors before the ISO volume begins
    /// (default 0; the descriptor sequence starts at <c>baseSector + 16</c>).
    /// </param>
    /// <param name="quiet">Suppress informational logging.</param>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    /// <returns>The parsed descriptor sequence and warnings.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="baseSector"/> is negative.</exception>
    /// <exception cref="FileNotFoundException">The image does not exist.</exception>
    /// <exception cref="InvalidDataException">No ISO9660 volume descriptor was found.</exception>
    /// <exception cref="NotSupportedException">The path is a ZAR archive or STFS package.</exception>
    public static Iso9660ImageInfo Read(string path, int baseSector = 0, bool quiet = false,
        XisoLogOptions? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (baseSector < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(baseSector), baseSector, "Base sector must be non-negative.");
        }

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            throw new FileNotFoundException($"Image not found: {path}", path);
        }

        if (!XisoImageSource.TryDetect(path, out XisoImageSourceInfo? source) || source is null)
        {
            throw new InvalidDataException($"Unsupported or invalid image: {path}");
        }

        if (source.Format == XisoImageFormat.Zar)
        {
            throw new NotSupportedException(
                "ZArchive (.zar) files are not sector images; use the list/extract/checksum verbs instead.");
        }

        if (source.Format == XisoImageFormat.Stfs)
        {
            throw new NotSupportedException(
                "STFS packages are not sector images; convert or extract them before inspecting ISO9660 descriptors.");
        }

        using IDisposable logScope = XisoLogScope.Begin(log);
        using Stream stream = XisoImageSource.OpenRead(path);
        return ReadCore(stream, path, baseSector, quiet);
    }

    /// <summary>
    /// Reads the ISO9660 volume descriptors of an already-open logical sector
    /// image stream. The stream remains open.
    /// </summary>
    /// <param name="imageStream">Readable, seekable logical sector image.</param>
    /// <param name="imageName">Display name used in diagnostics and logging.</param>
    /// <param name="baseSector">Optional sectors before the ISO volume begins.</param>
    /// <param name="quiet">Suppress informational logging.</param>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static Iso9660ImageInfo Read(Stream imageStream, string imageName, int baseSector = 0,
        bool quiet = false, XisoLogOptions? log = null)
    {
        ArgumentNullException.ThrowIfNull(imageStream);
        ArgumentException.ThrowIfNullOrEmpty(imageName);
        if (baseSector < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(baseSector), baseSector, "Base sector must be non-negative.");
        }

        if (!imageStream.CanRead || !imageStream.CanSeek)
        {
            throw new ArgumentException("Image stream must be readable and seekable.", nameof(imageStream));
        }

        using IDisposable logScope = XisoLogScope.Begin(log);
        return ReadCore(imageStream, imageName, baseSector, quiet);
    }

    private static Iso9660ImageInfo ReadCore(Stream stream, string source, int baseSector, bool quiet)
    {
        long fileLength = stream.Length;
        long descriptorStartSector = (long)baseSector + DescriptorStartSector;
        long descriptorByteOffset = descriptorStartSector * DescriptorSize;
        List<string> warnings = [];
        List<Iso9660Descriptor> descriptors = [];
        Iso9660Descriptor? primary = null;
        Iso9660Descriptor? supplementary = null;
        byte[] sector = new byte[DescriptorSize];

        for (int index = 0; index < MaxDescriptors; index++)
        {
            long sectorNumber = descriptorStartSector + index;
            long offset = sectorNumber * DescriptorSize;
            if (offset < 0 || offset + DescriptorSize > fileLength)
            {
                if (index == 0)
                {
                    break;
                }

                warnings.Add(
                    $"Volume descriptor sequence is truncated at sector {sectorNumber} " +
                    $"(file length {fileLength} bytes).");
                break;
            }

            if (!TryReadAt(stream, offset, sector))
            {
                warnings.Add($"Could not read ISO9660 volume descriptor at sector {sectorNumber}.");
                break;
            }

            if (!sector.AsSpan(1, StandardIdentifier.Length).SequenceEqual(StandardIdentifier))
            {
                if (descriptors.Count == 0)
                {
                    throw new InvalidDataException(
                        $"No ISO9660 volume descriptor was found at sector {descriptorStartSector} in {source}.");
                }

                warnings.Add(
                    $"Unexpected ISO9660 standard identifier at sector {sectorNumber}; descriptor scan stopped.");
                break;
            }

            byte typeCode = sector[0];
            byte version = sector[6];
            Iso9660DescriptorKind kind = typeCode switch
            {
                0 => Iso9660DescriptorKind.BootRecord,
                1 => Iso9660DescriptorKind.PrimaryVolume,
                2 => Iso9660DescriptorKind.SupplementaryVolume,
                3 => Iso9660DescriptorKind.VolumePartition,
                255 => Iso9660DescriptorKind.Terminator,
                _ => Iso9660DescriptorKind.Unknown,
            };

            Iso9660BootRecord? boot = null;
            Iso9660VolumeDescriptor? volume = null;
            Iso9660VolumePartitionDescriptor? partition = null;
            bool addDescriptor = true;

            switch (kind)
            {
                case Iso9660DescriptorKind.BootRecord:
                    boot = ParseBootRecord(sector);
                    if (version != 1)
                    {
                        warnings.Add($"Boot record at sector {sectorNumber} has unexpected version {version}.");
                    }

                    break;

                case Iso9660DescriptorKind.PrimaryVolume:
                    volume = ParseVolumeDescriptor(sector, sectorNumber, isSupplementary: false, warnings);
                    if (version != 1)
                    {
                        warnings.Add($"Primary volume descriptor at sector {sectorNumber} has unexpected version {version}.");
                    }

                    if (primary is null)
                    {
                        primary = new Iso9660Descriptor(sectorNumber, offset, typeCode, kind,
                            DecodeStandardIdentifier(sector), version, BootRecord: boot, Volume: volume,
                            Partition: partition);
                    }
                    else
                    {
                        warnings.Add($"Duplicate primary volume descriptor at sector {sectorNumber} ignored.");
                        addDescriptor = false;
                    }

                    break;

                case Iso9660DescriptorKind.SupplementaryVolume:
                    volume = ParseVolumeDescriptor(sector, sectorNumber, isSupplementary: true, warnings);
                    if (version != 1)
                    {
                        warnings.Add($"Supplementary volume descriptor at sector {sectorNumber} has unexpected version {version}.");
                    }

                    if (supplementary is null)
                    {
                        supplementary = new Iso9660Descriptor(sectorNumber, offset, typeCode, kind,
                            DecodeStandardIdentifier(sector), version, BootRecord: boot, Volume: volume,
                            Partition: partition);
                    }
                    else
                    {
                        warnings.Add($"Duplicate supplementary volume descriptor at sector {sectorNumber} ignored.");
                        addDescriptor = false;
                    }

                    break;

                case Iso9660DescriptorKind.VolumePartition:
                    partition = ParsePartitionDescriptor(sector, sectorNumber, warnings);
                    if (version != 1)
                    {
                        warnings.Add($"Volume partition descriptor at sector {sectorNumber} has unexpected version {version}.");
                    }

                    break;

                case Iso9660DescriptorKind.Terminator:
                    if (version != 1)
                    {
                        warnings.Add($"Volume descriptor set terminator at sector {sectorNumber} has unexpected version {version}.");
                    }

                    break;

                default:
                    warnings.Add(
                        $"Unknown ISO9660 volume descriptor type 0x{typeCode:X2} at sector {sectorNumber}.");
                    break;
            }

            if (addDescriptor)
            {
                Iso9660Descriptor descriptor = kind switch
                {
                    Iso9660DescriptorKind.PrimaryVolume => primary!,
                    Iso9660DescriptorKind.SupplementaryVolume => supplementary!,
                    _ => new Iso9660Descriptor(sectorNumber, offset, typeCode, kind,
                        DecodeStandardIdentifier(sector), version, BootRecord: boot, Volume: volume,
                        Partition: partition),
                };
                descriptors.Add(descriptor);
            }

            if (kind == Iso9660DescriptorKind.Terminator)
            {
                break;
            }
        }

        if (descriptors.Count == 0)
        {
            throw new InvalidDataException(
                $"No ISO9660 volume descriptor was found at sector {descriptorStartSector} in {source}.");
        }

        if (primary is null)
        {
            warnings.Add("The ISO9660 descriptor sequence contains no primary volume descriptor.");
        }

        if (!descriptors.Any(static descriptor => descriptor.Kind == Iso9660DescriptorKind.Terminator))
        {
            warnings.Add(
                $"The ISO9660 descriptor sequence did not contain a set terminator within {MaxDescriptors} descriptors.");
        }

        Iso9660VolumeDescriptor? primaryVolume = primary?.Volume;
        if (primaryVolume is not null && primaryVolume.LogicalBlockSize != DescriptorSize)
        {
            warnings.Add(
                $"Primary volume descriptor logical block size is {primaryVolume.LogicalBlockSize} bytes " +
                $"(expected {DescriptorSize}); descriptor offsets remain 2048-byte sectors.");
        }

        if (primaryVolume is not null && primaryVolume.FileStructureVersion != 1)
        {
            warnings.Add(
                $"Primary volume descriptor file structure version is {primaryVolume.FileStructureVersion} (expected 1).");
        }

        if (!quiet)
        {
            Logger.Log($"[INFO] {source}: {descriptors.Count} ISO9660 volume descriptor(s)\n");
        }

        return new Iso9660ImageInfo(source, fileLength, baseSector, descriptorByteOffset, descriptors,
            primary, supplementary, warnings);
    }

    private static Iso9660BootRecord ParseBootRecord(byte[] sector)
    {
        string bootSystem = DecodeTextField(sector, 7, 32, joliet: false);
        string bootId = DecodeTextField(sector, 39, 32, joliet: false);
        long? catalog = null;
        if (bootSystem.Contains("EL TORITO SPECIFICATION", StringComparison.OrdinalIgnoreCase))
        {
            // Boot system use bytes 71..74 hold the El Torito boot catalog LBA.
            catalog = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(71));
        }

        return new Iso9660BootRecord(bootSystem, bootId, catalog);
    }

    private static Iso9660VolumeDescriptor ParseVolumeDescriptor(byte[] sector, long sectorNumber,
        bool isSupplementary, List<string> warnings)
    {
        string? escapeSequences = isSupplementary ? DecodeTextField(sector, 88, 32, joliet: false) : null;
        bool joliet = escapeSequences is not null && IsJolietEscape(escapeSequences);
        long volumeSpaceSize = ReadBothEndian32(sector, 80, "volume space size", sectorNumber, warnings);
        int volumeSetSize = ReadBothEndian16(sector, 120, "volume set size", sectorNumber, warnings);
        int volumeSequenceNumber = ReadBothEndian16(sector, 124, "volume sequence number", sectorNumber, warnings);
        int logicalBlockSize = ReadBothEndian16(sector, 128, "logical block size", sectorNumber, warnings);
        long pathTableSize = ReadBothEndian32(sector, 132, "path table size", sectorNumber, warnings);
        long typeL = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(140));
        long optionalTypeL = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(144));
        long typeM = BinaryPrimitives.ReadUInt32BigEndian(sector.AsSpan(148));
        long optionalTypeM = BinaryPrimitives.ReadUInt32BigEndian(sector.AsSpan(152));

        Iso9660DirectoryRecord? root = null;
        int rootRecordLength = sector[156];
        if (rootRecordLength < 34)
        {
            warnings.Add($"Volume descriptor at sector {sectorNumber} has no root directory record.");
        }
        else if (156 + rootRecordLength > sector.Length)
        {
            warnings.Add(
                $"Volume descriptor at sector {sectorNumber} has a root directory record extending past the sector.");
        }
        else
        {
            root = ParseDirectoryRecord(sector.AsSpan(156, rootRecordLength), joliet, sectorNumber,
                "root directory record", warnings);
            if (root is not null && !root.IsDirectory)
            {
                warnings.Add(
                    $"Volume descriptor at sector {sectorNumber} root directory record does not have the directory flag set.");
            }
        }

        if (logicalBlockSize <= 0)
        {
            warnings.Add($"Volume descriptor at sector {sectorNumber} reports a zero logical block size.");
        }
        else if (isSupplementary && logicalBlockSize != DescriptorSize)
        {
            warnings.Add(
                $"Supplementary volume descriptor at sector {sectorNumber} logical block size is " +
                $"{logicalBlockSize} bytes (expected {DescriptorSize}).");
        }

        if (volumeSpaceSize == 0)
        {
            warnings.Add($"Volume descriptor at sector {sectorNumber} reports a zero volume space size.");
        }

        return new Iso9660VolumeDescriptor(
            DecodeTextField(sector, 8, 32, joliet),
            DecodeTextField(sector, 40, 32, joliet),
            volumeSpaceSize,
            volumeSetSize,
            volumeSequenceNumber,
            logicalBlockSize,
            pathTableSize,
            typeL,
            optionalTypeL,
            typeM,
            optionalTypeM,
            root,
            DecodeTextField(sector, 190, 128, joliet),
            DecodeTextField(sector, 318, 128, joliet),
            DecodeTextField(sector, 446, 128, joliet),
            DecodeTextField(sector, 574, 128, joliet),
            DecodeTextField(sector, 702, 37, joliet),
            DecodeTextField(sector, 739, 37, joliet),
            DecodeTextField(sector, 776, 37, joliet),
            DecodeOptionalTextField(sector, 813, 17),
            DecodeOptionalTextField(sector, 830, 17),
            DecodeOptionalTextField(sector, 847, 17),
            DecodeOptionalTextField(sector, 864, 17),
            sector[881],
            DecodeTextField(sector, 883, 512, joliet: false),
            string.IsNullOrEmpty(escapeSequences) ? null : escapeSequences);
    }

    private static Iso9660VolumePartitionDescriptor ParsePartitionDescriptor(byte[] sector, long sectorNumber,
        List<string> warnings)
    {
        long location = ReadBothEndian32(sector, 72, "volume partition location", sectorNumber, warnings);
        long size = ReadBothEndian32(sector, 80, "volume partition size", sectorNumber, warnings);
        return new Iso9660VolumePartitionDescriptor(
            DecodeTextField(sector, 8, 32, joliet: false),
            DecodeTextField(sector, 40, 32, joliet: false),
            location,
            size);
    }

    private static Iso9660DirectoryRecord? ParseDirectoryRecord(ReadOnlySpan<byte> record, bool joliet,
        long descriptorSector, string context, List<string> warnings)
    {
        if (record.Length < 34)
        {
            warnings.Add($"ISO9660 {context} in descriptor at sector {descriptorSector} is shorter than 34 bytes.");
            return null;
        }

        int extendedAttributeSectors = record[1];
        long extent = ReadBothEndian32(record, 2, $"{context} extent", descriptorSector, warnings);
        long dataLength = ReadBothEndian32(record, 10, $"{context} data length", descriptorSector, warnings);
        byte flags = record[25];
        byte fileUnitSize = record[26];
        byte interleaveGap = record[27];
        int sequence = ReadBothEndian16(record, 28, $"{context} volume sequence number", descriptorSector,
            warnings);
        int nameLength = record[32];
        if (nameLength == 0 || 33 + nameLength > record.Length)
        {
            warnings.Add(
                $"ISO9660 {context} in descriptor at sector {descriptorSector} has an invalid identifier length {nameLength}.");
            return null;
        }

        ReadOnlySpan<byte> nameBytes = record.Slice(33, nameLength);
        string name;
        if (nameLength == 1 && nameBytes[0] is 0 or 1)
        {
            name = nameBytes[0] == 0 ? "." : "..";
        }
        else if (joliet)
        {
            name = DecodeJoliet(nameBytes);
        }
        else
        {
            name = DecodeLatin1(nameBytes);
            string trimmed = name.TrimEnd(' ');
            if (trimmed.Length == 0)
            {
                trimmed = name;
            }

            name = trimmed;
        }

        return new Iso9660DirectoryRecord(extent, extendedAttributeSectors, dataLength, flags, fileUnitSize,
            interleaveGap, sequence, name);
    }

    private static long ReadBothEndian32(ReadOnlySpan<byte> data, int offset, string field, long sector,
        List<string> warnings)
    {
        if (offset < 0 || offset + 8 > data.Length)
        {
            warnings.Add($"ISO9660 {field} at sector {sector} lies outside the descriptor; using 0.");
            return 0;
        }

        uint little = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
        uint big = BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 4)..]);
        if (little != big)
        {
            warnings.Add(
                $"ISO9660 {field} at sector {sector} has mismatched endian copies (LE {little}, BE {big}); using little-endian.");
        }

        return little;
    }

    private static int ReadBothEndian16(ReadOnlySpan<byte> data, int offset, string field, long sector,
        List<string> warnings)
    {
        if (offset < 0 || offset + 4 > data.Length)
        {
            warnings.Add($"ISO9660 {field} at sector {sector} lies outside the descriptor; using 0.");
            return 0;
        }

        ushort little = BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
        ushort big = BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 2)..]);
        if (little != big)
        {
            warnings.Add(
                $"ISO9660 {field} at sector {sector} has mismatched endian copies (LE {little}, BE {big}); using little-endian.");
        }

        return little;
    }

    private static string DecodeTextField(byte[] data, int offset, int length, bool joliet)
    {
        if (offset < 0 || length <= 0 || offset >= data.Length)
        {
            return string.Empty;
        }

        int available = Math.Min(length, data.Length - offset);
        return (joliet ? DecodeJoliet(data.AsSpan(offset, available)) : DecodeLatin1(data.AsSpan(offset, available)))
            .TrimEnd(' ', '\0');
    }

    private static string? DecodeOptionalTextField(byte[] data, int offset, int length)
    {
        string text = DecodeTextField(data, offset, length, joliet: false);
        return text.Length == 0 ? null : text;
    }

    private static string DecodeJoliet(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2)
        {
            return string.Empty;
        }

        int pairs = bytes.Length / 2;
        char[] chars = new char[pairs];
        int count = 0;
        for (int index = 0; index < pairs; index++)
        {
            int code = (bytes[index * 2] << 8) | bytes[index * 2 + 1];
            if (code == 0)
            {
                break;
            }

            chars[count++] = (char)code;
        }

        return count == 0 ? string.Empty : new string(chars, 0, count).TrimEnd(' ', '\0');
    }

    private static string DecodeLatin1(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        char[] chars = new char[bytes.Length];
        for (int index = 0; index < bytes.Length; index++)
        {
            chars[index] = (char)bytes[index];
        }

        return new string(chars);
    }

    private static string DecodeStandardIdentifier(byte[] sector) =>
        DecodeLatin1(sector.AsSpan(1, StandardIdentifier.Length));

    private static bool IsJolietEscape(string escapeSequences) =>
        escapeSequences.StartsWith("%/@", StringComparison.Ordinal) ||
        escapeSequences.StartsWith("%/C", StringComparison.Ordinal) ||
        escapeSequences.StartsWith("%/E", StringComparison.Ordinal);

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
                {
                    return false;
                }

                total += read;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException)
        {
            return false;
        }
    }
}
