using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using XISOSharp.Models;
using XISOSharp.TestDataGenerator;

namespace XISOSharp.Tests;

/// <summary>
/// FMT-01 residual: ISO9660 video-partition file-table enumeration, L0/L1
/// boundary hashing, XRD layout round-tripping and optional pressed-disc oracle
/// comparison.
/// </summary>
[Collection("Sequential")]
public sealed class XisoXrdVideoTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch
            {
                // Best effort.
            }
        }
    }

    private string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private string CreateStandaloneXiso(Action<string> populate)
    {
        string work = CreateTempDir("xiso_xrd_video_src");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        populate(src);
        string iso = Path.Combine(work, "game.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(src, iso, fileTime: 0));
        return iso;
    }

    private const uint RootSector = 20;
    private const uint VideoTsSector = 21;
    private const uint HelloSector = 30;
    private const uint VobSector = 40;
    private const uint EmptySector = 50;
    private const int VobSize = 3000;
    private const int CrossSize = 6000;

    private static readonly byte[] HelloData = "hello video"u8.ToArray();

    private static byte[] VobData { get; } = CreatePattern(VobSize, 17);

    private static byte[] CreatePattern(int length, int seed)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)((i * 37 + seed) & 0xFF);
        return data;
    }

    private static string Sha1Hex(byte[] data) =>
        Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();

    private string CreateXgd3Redump(bool withVideo, out byte[] crossData, out uint crossSector)
    {
        string xiso = CreateStandaloneXiso(src =>
        {
            File.WriteAllBytes(Path.Combine(src, "default.xex"),
                SyntheticXex.BuildWithXdbf("XRD Video Game"));
            File.WriteAllText(Path.Combine(src, "readme.txt"), "game data");
        });

        const int redumpType = 8;
        const int xisoType = 3;
        const int videoType = 18;
        string work = CreateTempDir("xiso_xrd_video_redump");
        string redump = Path.Combine(work, "game8.iso");
        byte[] xisoBytes = File.ReadAllBytes(xiso);
        using FileStream fs = new(redump, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        SparseFile.Prepare(fs, XgdTables.RedumpIsoLength[redumpType]);
        fs.Seek(XgdTables.XisoOffset[xisoType], SeekOrigin.Begin);
        fs.Write(xisoBytes);

        long l0 = XgdTables.VideoL0Length[videoType];
        long l1 = XgdTables.VideoL1Length[videoType];
        long l1Start = fs.Length - l1;
        crossSector = checked((uint)(l0 / Constants.SectorSize) - 2);
        crossData = CreatePattern(CrossSize, 91);
        if (withVideo)
            WriteSyntheticVideoIso(fs, l0, l1Start, crossSector, crossData);
        return redump;
    }

    private static void WriteSyntheticVideoIso(FileStream fs, long l0, long l1Start, uint crossSector,
        byte[] crossData)
    {
        byte[] root = BuildDirectoryBlock(
            ("\0", RootSector, 2048, true),
            ("\u0001", RootSector, 2048, true),
            ("HELLO.TXT;1", HelloSector, (uint)HelloData.Length, false),
            ("VIDEO_TS;1", VideoTsSector, 2048, true),
            ("CROSS.BIN;1", crossSector, (uint)crossData.Length, false),
            ("EMPTY.BIN;1", EmptySector, 0, false));
        byte[] videoTs = BuildDirectoryBlock(
            ("\0", VideoTsSector, 2048, true),
            ("\u0001", RootSector, 2048, true),
            ("VTS_01_1.VOB;1", VobSector, VobSize, false));

        byte[] pvd = new byte[Constants.SectorSize];
        pvd[0] = 1;
        "CD001"u8.CopyTo(pvd.AsSpan(1));
        pvd[6] = 1;
        uint totalSectors = checked((uint)((l0 + (fs.Length - l1Start)) / Constants.SectorSize));
        WriteBothEndian32(pvd, 80, totalSectors);
        WriteBothEndian16(pvd, 120, 1);
        WriteBothEndian16(pvd, 124, 1);
        WriteBothEndian16(pvd, 128, Constants.SectorSize);
        byte[] rootRecord = BuildDirectoryRecord("\0", RootSector, 2048, true);
        rootRecord.CopyTo(pvd, 156);

        WriteVideoAt(fs, l0, l1Start, (long)16 * Constants.SectorSize, pvd);
        WriteVideoAt(fs, l0, l1Start, (long)RootSector * Constants.SectorSize, root);
        WriteVideoAt(fs, l0, l1Start, (long)VideoTsSector * Constants.SectorSize, videoTs);
        WriteVideoAt(fs, l0, l1Start, (long)HelloSector * Constants.SectorSize, HelloData);
        WriteVideoAt(fs, l0, l1Start, (long)VobSector * Constants.SectorSize, VobData);
        WriteVideoAt(fs, l0, l1Start, (long)crossSector * Constants.SectorSize, crossData);
    }

    private static void WriteVideoAt(FileStream fs, long l0, long l1Start, long videoOffset, byte[] data)
    {
        int written = 0;
        while (written < data.Length)
        {
            long viewPosition = videoOffset + written;
            long sourceOffset = viewPosition < l0
                ? viewPosition
                : l1Start + (viewPosition - l0);
            int available = viewPosition < l0
                ? (int)Math.Min(data.Length - written, l0 - viewPosition)
                : data.Length - written;
            fs.Seek(sourceOffset, SeekOrigin.Begin);
            fs.Write(data, written, available);
            written += available;
        }
    }

    private static byte[] BuildDirectoryBlock(
        params (string Name, uint Extent, uint Size, bool IsDirectory)[] entries)
    {
        byte[] block = new byte[Constants.SectorSize];
        int position = 0;
        foreach ((string name, uint extent, uint size, bool isDirectory) in entries)
        {
            byte[] record = BuildDirectoryRecord(name, extent, size, isDirectory);
            Assert.True(position + record.Length <= block.Length,
                $"Directory block overflow at '{name}'.");
            record.CopyTo(block, position);
            position += record.Length;
        }

        return block;
    }

    private static byte[] BuildDirectoryRecord(string name, uint extent, uint size, bool isDirectory)
    {
        byte[] nameBytes = Encoding.Latin1.GetBytes(name);
        int recordLength = 33 + nameBytes.Length;
        if ((recordLength & 1) != 0)
            recordLength++;
        byte[] record = new byte[recordLength];
        record[0] = (byte)recordLength;
        record[1] = 0;
        WriteBothEndian32(record, 2, extent);
        WriteBothEndian32(record, 10, size);
        record[18] = 124; // 2024 - 1900
        record[19] = 1;
        record[20] = 1;
        record[25] = isDirectory ? (byte)0x02 : (byte)0x00;
        WriteBothEndian16(record, 28, 1);
        record[32] = (byte)nameBytes.Length;
        nameBytes.CopyTo(record, 33);
        return record;
    }

    private static void WriteBothEndian16(byte[] buffer, int offset, ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset), value);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(offset + 2), value);
    }

    private static void WriteBothEndian32(byte[] buffer, int offset, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), value);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(offset + 4), value);
    }

    [Fact]
    public void Xrd_Xgd3VideoPartition_EnumeratesIso9660FilesAndCrossLayerHashes()
    {
        string redump = CreateXgd3Redump(withVideo: true, out byte[] crossData, out uint crossSector);
        List<ProgressInfo> progress = [];
        XisoXrdDocument doc = XisoXrd.Build(redump, new XisoXrdOptions
        {
            ComputeImageHashes = false,
            Progress = new SynchronousProgress<ProgressInfo>(progress.Add),
        });

        Assert.True(doc.IsRedumpDump);
        Assert.Equal(2, doc.Version);
        Assert.Equal((byte)3, doc.XgdType);
        Assert.Equal((byte)1, doc.XgdSubtype);
        Assert.True(
            !doc.Warnings.Any(warning =>
                warning.Contains("Video ISO file table is empty", StringComparison.OrdinalIgnoreCase)),
            string.Join(" | ", doc.Warnings));
        Assert.Equal(4, doc.VideoFiles.Count);
        Assert.Equal(doc.VideoFiles.OrderBy(static file => file.Offset).Select(static file => file.Offset),
            doc.VideoFiles.Select(static file => file.Offset));

        XisoXrdFileEntry hello = Assert.Single(doc.VideoFiles,
            file => string.Equals(file.Path, "/HELLO.TXT", StringComparison.Ordinal));
        Assert.Equal(HelloSector, hello.Offset);
        Assert.Equal((ulong)HelloData.Length, hello.Size);
        Assert.Equal(Sha1Hex(HelloData), hello.Sha1);

        XisoXrdFileEntry vob = Assert.Single(doc.VideoFiles,
            file => string.Equals(file.Path, "/VIDEO_TS/VTS_01_1.VOB", StringComparison.Ordinal));
        Assert.Equal(VobSector, vob.Offset);
        Assert.Equal((ulong)VobSize, vob.Size);
        Assert.Equal(Sha1Hex(VobData), vob.Sha1);

        XisoXrdFileEntry empty = Assert.Single(doc.VideoFiles,
            file => string.Equals(file.Path, "/EMPTY.BIN", StringComparison.Ordinal));
        Assert.Equal(EmptySector, empty.Offset);
        Assert.Equal(0UL, empty.Size);
        Assert.Equal(Sha1Hex([]), empty.Sha1);

        XisoXrdFileEntry cross = Assert.Single(doc.VideoFiles,
            file => string.Equals(file.Path, "/CROSS.BIN", StringComparison.Ordinal));
        Assert.Equal(crossSector, cross.Offset);
        Assert.Equal((ulong)CrossSize, cross.Size);
        Assert.Equal(Sha1Hex(crossData), cross.Sha1);
        Assert.Contains(progress, item =>
            item.Type == ProgressInfoType.FileAdded &&
            string.Equals(item.Path, "/CROSS.BIN", StringComparison.Ordinal) &&
            item.Sector == crossSector);

        byte[] bytes = XisoXrd.Serialize(doc);
        XisoXrdValidationResult validation = XisoXrd.Validate(bytes);
        Assert.True(validation.IsValid, string.Join("; ", validation.Issues));

        ParsedXrd parsed = ParseXrd(bytes);
        Assert.Equal((byte)2, parsed.Version);
        Assert.Equal((byte)3, parsed.XgdType);
        Assert.Equal(doc.SecuritySectors, parsed.SecuritySectors);
        Assert.Equal(doc.Files.Count, parsed.Files.Count);
        Assert.Equal(doc.VideoFiles.Count, parsed.VideoFiles.Count);
        for (int i = 0; i < doc.VideoFiles.Count; i++)
        {
            Assert.Equal(doc.VideoFiles[i].Offset, parsed.VideoFiles[i].Offset);
            Assert.Equal(doc.VideoFiles[i].Size, parsed.VideoFiles[i].Size);
            Assert.Equal(doc.VideoFiles[i].Sha1, parsed.VideoFiles[i].Sha1);
        }
    }

    [Fact]
    public void Xrd_Xgd3VideoPartition_IncludeFileHashesFalse_ZeroesVideoHashes()
    {
        string redump = CreateXgd3Redump(withVideo: true, out _, out _);
        XisoXrdDocument doc = XisoXrd.Build(redump, new XisoXrdOptions
        {
            ComputeImageHashes = false,
            IncludeFileHashes = false,
        });

        Assert.True(doc.VideoFiles.Count == 4, string.Join(" | ", doc.Warnings));
        Assert.All(doc.VideoFiles, file => Assert.Equal(new string('0', 40), file.Sha1));
        Assert.Contains(doc.Files,
            file => string.Equals(file.Sha1, new string('0', 40), StringComparison.Ordinal));
        Assert.Contains(doc.Warnings,
            warning => warning.Contains("Per-file SHA-1 hashing disabled", StringComparison.Ordinal));

        byte[] bytes = XisoXrd.Serialize(doc);
        Assert.True(XisoXrd.Validate(bytes).IsValid);
        ParsedXrd parsed = ParseXrd(bytes);
        Assert.All(parsed.VideoFiles, file => Assert.Equal(new string('0', 40), file.Sha1));
    }

    [Fact]
    public void Xrd_Version2WithoutVideoFileSystem_KeepsExplicitWarning()
    {
        string redump = CreateXgd3Redump(withVideo: false, out _, out _);
        XisoXrdDocument doc = XisoXrd.Build(redump, new XisoXrdOptions { ComputeImageHashes = false });

        Assert.Equal(2, doc.Version);
        Assert.Empty(doc.VideoFiles);
        Assert.Contains(doc.Warnings,
            warning => warning.Contains("Video ISO file table is empty", StringComparison.Ordinal));
    }

    [RequiresXrdOracleFact]
    public void Xrd_RealPressedDiscOracle_MatchesReferenceXrd()
    {
        Assert.True(XrdOracleFixture.TryFind(out string? imagePath, out string? xrdPath));
        byte[] oracleBytes = File.ReadAllBytes(xrdPath!);
        ParsedXrd oracle = ParseXrd(oracleBytes);
        byte[] generatedBytes = XisoXrd.Generate(imagePath!);
        Assert.True(XisoXrd.Validate(generatedBytes).IsValid);
        ParsedXrd generated = ParseXrd(generatedBytes);

        Assert.Equal(oracle.Header, generated.Header);
        Assert.True(
            oracle.Digests.Select(Convert.ToHexString)
                .SequenceEqual(generated.Digests.Select(Convert.ToHexString), StringComparer.Ordinal),
            "XRD image digest blocks differ from the oracle.");
        Assert.Equal(oracle.SecuritySectors, generated.SecuritySectors);
        Assert.Equal(oracle.Files, generated.Files);
        Assert.Equal(oracle.VolumeDescriptor, generated.VolumeDescriptor);
        Assert.Equal(oracle.LayoutDescriptor, generated.LayoutDescriptor);
        Assert.Equal(oracle.DirectoryExtents, generated.DirectoryExtents);
        Assert.Equal(oracle.VideoFiles, generated.VideoFiles);
    }

    private sealed record ParsedFileEntry(uint Offset, ulong Size, string Sha1);

    private sealed class ParsedXrd
    {
        internal byte[] Header { get; init; } = [];
        internal List<byte[]> Digests { get; init; } = [];
        internal List<uint> SecuritySectors { get; init; } = [];
        internal List<ParsedFileEntry> Files { get; init; } = [];
        internal byte[] VolumeDescriptor { get; init; } = [];
        internal byte[]? LayoutDescriptor { get; init; }
        internal List<(uint Offset, uint Size)> DirectoryExtents { get; init; } = [];
        internal List<ParsedFileEntry> VideoFiles { get; init; } = [];
        internal byte Version { get; init; }
        internal byte XgdType { get; init; }
    }

    private static ParsedXrd ParseXrd(byte[] bytes)
    {
        Assert.True(bytes.Length >= 16 + 24);
        Assert.True(bytes.AsSpan(0, 5).SequenceEqual(new byte[] { 0x58, 0x52, 0x44, 0xFF, 0x00 }));
        int position = 0;
        byte[] header = bytes.AsSpan(position, 16).ToArray();
        position += 16;
        byte version = bytes[5];
        byte xgdType = bytes[6];

        int digestCount = version == 2 ? 6 : 5;
        List<byte[]> digests = [];
        for (int i = 0; i < digestCount; i++)
        {
            digests.Add(bytes.AsSpan(position, 48).ToArray());
            position += 48;
        }

        int securityCount = xgdType switch
        {
            1 => 16,
            2 or 3 => 2,
            _ => 0,
        };
        List<uint> securitySectors = [];
        for (int i = 0; i < securityCount; i++)
        {
            securitySectors.Add(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position)));
            position += 4;
        }

        if (xgdType == 1)
        {
            position += 492;
        }
        else if (xgdType is 2 or 3)
        {
            uint tableCountLe = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position + 384));
            uint tableCountBe = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(position + 384));
            uint tableCount = tableCountLe < 10000 ? tableCountLe : tableCountBe;
            Assert.True(tableCount < 10000, $"Invalid XRD Xbox 360 table count {tableCount}.");
            position += checked((int)(388 + (tableCount * 24)));
        }

        int fileCount = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(position));
        position += 4;
        List<ParsedFileEntry> files = [];
        for (int i = 0; i < fileCount; i++)
            files.Add(ReadFileEntry(bytes, ref position));

        byte[] volumeDescriptor = bytes.AsSpan(position, Constants.SectorSize).ToArray();
        position += Constants.SectorSize;
        byte[]? layoutDescriptor = null;
        if (position + Constants.SectorSize <= bytes.Length - 24 &&
            bytes.AsSpan(position, 24).SequenceEqual("XBOX_DVD_LAYOUT_TOOL_SIG"u8))
        {
            layoutDescriptor = bytes.AsSpan(position, Constants.SectorSize).ToArray();
            position += Constants.SectorSize;
        }

        int directoryCount = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(position));
        position += 4;
        List<(uint Offset, uint Size)> directories = [];
        for (int i = 0; i < directoryCount; i++)
        {
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position + 4));
            position += 8;
            int rawLength = checked((int)Math.Max(Constants.SectorSize,
                ((long)size + Constants.SectorSize - 1) / Constants.SectorSize * Constants.SectorSize));
            position += rawLength;
            directories.Add((offset, size));
        }

        List<ParsedFileEntry> videoFiles = [];
        if (version == 2)
        {
            int videoCount = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(position));
            position += 4;
            for (int i = 0; i < videoCount; i++)
                videoFiles.Add(ReadFileEntry(bytes, ref position));
        }

        uint xrdSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position));
        Assert.Equal((uint)(bytes.Length - 24), xrdSize);
        Assert.Equal(position + 24, bytes.Length);

        return new ParsedXrd
        {
            Header = header,
            Digests = digests,
            SecuritySectors = securitySectors,
            Files = files,
            VolumeDescriptor = volumeDescriptor,
            LayoutDescriptor = layoutDescriptor,
            DirectoryExtents = directories,
            VideoFiles = videoFiles,
            Version = version,
            XgdType = xgdType,
        };
    }

    private static ParsedFileEntry ReadFileEntry(byte[] bytes, ref int position)
    {
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position));
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(position + 4));
        string sha1 = Convert.ToHexString(bytes.AsSpan(position + 12, 20)).ToLowerInvariant();
        position += 32;
        return new ParsedFileEntry(offset, size, sha1);
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

internal static class XrdOracleFixture
{
    internal static bool TryFind(out string? imagePath, out string? xrdPath)
    {
        imagePath = null;
        xrdPath = null;
        string? explicitImage = Environment.GetEnvironmentVariable("XISO_XRD_ORACLE_ISO");
        string? explicitXrd = Environment.GetEnvironmentVariable("XISO_XRD_ORACLE_XRD");
        if (!string.IsNullOrWhiteSpace(explicitImage) && File.Exists(explicitImage) &&
            !string.IsNullOrWhiteSpace(explicitXrd) && File.Exists(explicitXrd))
        {
            imagePath = explicitImage;
            xrdPath = explicitXrd;
            return true;
        }

        string? directory = Environment.GetEnvironmentVariable("XISO_XRD_ORACLE_DIR");
        if (!string.IsNullOrWhiteSpace(directory) && TryFindInDirectory(directory, out imagePath, out xrdPath))
            return true;

        string? root = SkipConditions.SolutionRoot();
        if (root is null)
            return false;
        foreach (string subdirectory in new[]
                 {
                     Path.Combine(root, "TestData", "xrd"),
                     Path.Combine(root, "TestData", "xrd-oracle"),
                     Path.Combine(root, "References", "xrd"),
                     Path.Combine(root, "References", "XRD"),
                 })
        {
            if (Directory.Exists(subdirectory) &&
                TryFindInDirectory(subdirectory, out imagePath, out xrdPath))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryFindInDirectory(string directory, out string? imagePath, out string? xrdPath)
    {
        imagePath = null;
        xrdPath = null;
        if (!Directory.Exists(directory))
            return false;
        foreach (string candidateXrd in Directory.EnumerateFiles(directory, "*.xrd"))
        {
            string stem = Path.Combine(directory,
                Path.GetFileNameWithoutExtension(candidateXrd) + ".iso");
            if (File.Exists(stem))
            {
                imagePath = stem;
                xrdPath = candidateXrd;
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Skips at discovery unless a real pressed-disc image/XRD oracle pair is
/// supplied through <c>XISO_XRD_ORACLE_ISO</c>/<c>XISO_XRD_ORACLE_XRD</c> or
/// <c>XISO_XRD_ORACLE_DIR</c>.
/// </summary>
public sealed class RequiresXrdOracleFactAttribute : FactAttribute
{
    public RequiresXrdOracleFactAttribute()
    {
        if (!XrdOracleFixture.TryFind(out _, out _))
        {
            Skip = "Set XISO_XRD_ORACLE_ISO/XISO_XRD_ORACLE_XRD or XISO_XRD_ORACLE_DIR " +
                   "(matching .iso/.xrd pair from a real pressed disc) to run the XRD oracle comparison.";
        }
    }
}
