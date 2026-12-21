using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using XISOSharp.Cli;
using XISOSharp.Models;

namespace XISOSharp.Tests;

/// <summary>
/// CLI-07 compatibility aliases/charset policy and FMT-10 read-only ISO9660
/// descriptor inspector tests.
/// </summary>
[Collection("Sequential")]
public sealed class BacklogBatch10Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        Logger.Quiet = false;
        Logger.RealQuiet = false;
        Logger.Warned = false;
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                else if (File.Exists(dir)) File.Delete(dir);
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

    private static (int Exit, string Output, string Error) Run(params string[] args)
    {
        using Capture capture = new();
        int exit = Program.Main(args);
        return (exit, capture.Output, capture.Error);
    }

    [Fact]
    public void OffsetAlias_BehavesLikeSkipSectors_AndInvalidValueIsNamed()
    {
        string work = CreateTempDir("xiso_offset");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "readme.txt"), "hello");
        string iso = Path.Combine(work, "game.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, iso, fileTime: 0));

        byte[] isoBytes = File.ReadAllBytes(iso);
        string shifted = Path.Combine(work, "shifted.iso");
        using (FileStream fs = new(shifted, FileMode.CreateNew, FileAccess.Write))
        {
            fs.Write(new byte[4 * Constants.SectorSize]);
            fs.Write(isoBytes);
        }

        (int listExit, string listOutput, _) = Run("-l", "--offset", "4", shifted);
        Assert.Equal(0, listExit);
        Assert.Contains("readme.txt", listOutput, StringComparison.Ordinal);

        string dest = Path.Combine(work, "out");
        (int extractExit, _, string extractError) = Run("-x", "--offset", "4", "-d", dest, shifted);
        Assert.True(extractExit == 0, extractError);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(dest, "readme.txt")));

        (int badExit, _, string badError) = Run("-l", "--offset", "-1", shifted);
        Assert.Equal(1, badExit);
        Assert.Contains("--skip-sectors/--offset", badError, StringComparison.Ordinal);
    }

    [Fact]
    public void Charset_Cp1252_CreateExtractCopyInAndPolicies()
    {
        string work = CreateTempDir("xiso_cp1252");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(source);
        const string hostName = "caf\u00e9 \u20AC.txt";
        File.WriteAllText(Path.Combine(source, hostName), "content");

        string iso = Path.Combine(work, "game.iso");
        (int createExit, _, string createError) = Run("-c", source, iso, "--charset", "cp1252",
            "--strict-names", "--name-policy", "warn", "--file-time", "0");
        Assert.True(createExit == 0, createError);

        IReadOnlyList<string> names = XisoReader.ListDirectoryFlat(iso);
        string internalName = Assert.Single(names);
        Assert.Equal("caf\u00e9 \u0080.txt", internalName);

        string extracted = Path.Combine(work, "out");
        (int extractExit, _, string extractError) = Run("-x", "--charset", "windows-1252",
            "-d", extracted, iso);
        Assert.True(extractExit == 0, extractError);
        Assert.Equal("content", File.ReadAllText(Path.Combine(extracted, hostName)));

        string apiExtract = Path.Combine(work, "api-out");
        Assert.Equal(0, XisoReader.UnpackImage(iso, apiExtract, options: new UnpackOptions
        {
            NameCharset = XisoNameCharset.Cp1252,
        }));
        Assert.Equal("content", File.ReadAllText(Path.Combine(apiExtract, hostName)));

        string copyOut = Path.Combine(work, "copy-out");
        XisoReader.CopyOut(iso, "/", copyOut, new UnpackOptions { NameCharset = XisoNameCharset.Cp1252 });
        Assert.Equal("content", File.ReadAllText(Path.Combine(copyOut, hostName)));

        string baseSource = Path.Combine(work, "base");
        Directory.CreateDirectory(baseSource);
        File.WriteAllText(Path.Combine(baseSource, "keep.txt"), "base");
        string copyInIso = Path.Combine(work, "copy-in.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(baseSource, copyInIso, fileTime: 0));

        string host = Path.Combine(work, "host");
        Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "price \u20AC.txt"), "euro");
        (int copyInExit, _, string copyInError) = Run("--charset", "cp1252", "--name-policy", "warn",
            "--copy-in", copyInIso, host, "/");
        Assert.True(copyInExit == 0, copyInError);
        Assert.Contains("price \u0080.txt", XisoReader.ListDirectoryFlat(copyInIso), StringComparer.Ordinal);

        string sanitizeSource = Path.Combine(work, "sanitize");
        Directory.CreateDirectory(sanitizeSource);
        File.WriteAllText(Path.Combine(sanitizeSource, "x\u65E5.txt"), "jp");
        string sanitizedIso = Path.Combine(work, "sanitized.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(sanitizeSource, sanitizedIso, CreateNamePolicy.Sanitize,
            XisoNameCharset.Cp1252, fileTime: 0));
        Assert.Contains("x_.txt", XisoReader.ListDirectoryFlat(sanitizedIso), StringComparer.Ordinal);
    }

    [Fact]
    public void Charset_InvalidAndOutOfScopeValues_AreRejected()
    {
        string work = CreateTempDir("xiso_charset_errors");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "readme.txt"), "hello");
        string iso = Path.Combine(work, "game.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, iso, fileTime: 0));

        (int badExit, _, string badError) = Run("-l", "--charset", "utf-8", iso);
        Assert.Equal(1, badExit);
        Assert.Contains("--charset must be", badError, StringComparison.Ordinal);

        (int scopeExit, _, string scopeError) = Run("-l", "--charset", "cp1252", iso);
        Assert.Equal(1, scopeExit);
        Assert.Contains("--charset/--name-charset is only supported", scopeError, StringComparison.Ordinal);

        (int quietExit, string quietOutput, string quietError) = Run("--quiet", "-l", iso);
        Assert.Equal(0, quietExit);
        Assert.Equal(string.Empty, quietOutput);
        Assert.Equal(string.Empty, quietError);
    }

    private const uint RootSector = 22;
    private const uint PartitionStart = 24;
    private const uint PartitionSize = 16;

    private static string CreateSyntheticIso9660(string directory, string name = "generic.iso", int leadingSectors = 0)
    {
        string path = Path.Combine(directory, name);
        const int totalSectors = 40;
        byte[] image = new byte[totalSectors * Constants.SectorSize];
        if (leadingSectors > 0)
        {
            byte[] shifted = new byte[(totalSectors + leadingSectors) * Constants.SectorSize];
            image.CopyTo(shifted, leadingSectors * Constants.SectorSize);
            image = shifted;
        }

        long baseOffset = (long)leadingSectors * Constants.SectorSize;
        WriteDescriptor(image, baseOffset, 16, BuildBootRecord());
        WriteDescriptor(image, baseOffset, 17, BuildVolumeDescriptor(isSupplementary: false));
        WriteDescriptor(image, baseOffset, 18, BuildVolumeDescriptor(isSupplementary: true));
        WriteDescriptor(image, baseOffset, 19, BuildPartitionDescriptor());
        WriteDescriptor(image, baseOffset, 20, BuildTerminator());
        File.WriteAllBytes(path, image);
        return path;
    }

    private static void WriteDescriptor(byte[] image, long baseOffset, int sector, byte[] descriptor)
    {
        descriptor.CopyTo(image, (int)(baseOffset + (sector * Constants.SectorSize)));
    }

    private static byte[] BuildBootRecord()
    {
        byte[] sector = new byte[Constants.SectorSize];
        sector[0] = 0;
        "CD001"u8.CopyTo(sector.AsSpan(1));
        sector[6] = 1;
        WritePaddedText(sector.AsSpan(7, 32), "EL TORITO SPECIFICATION");
        WritePaddedText(sector.AsSpan(39, 32), "TESTBOOT");
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(71), 20);
        return sector;
    }

    private static byte[] BuildVolumeDescriptor(bool isSupplementary)
    {
        byte[] sector = new byte[Constants.SectorSize];
        sector[0] = isSupplementary ? (byte)2 : (byte)1;
        "CD001"u8.CopyTo(sector.AsSpan(1));
        sector[6] = 1;
        if (isSupplementary)
        {
            WritePaddedText(sector.AsSpan(88, 32), "%/@");
            WriteJolietText(sector.AsSpan(8, 32), "JOLIET_SYS");
            WriteJolietText(sector.AsSpan(40, 32), "JOLIET_VOL");
        }
        else
        {
            WritePaddedText(sector.AsSpan(8, 32), "XISO9860");
            WritePaddedText(sector.AsSpan(40, 32), "TEST_VOLUME");
        }

        WriteBothEndian32(sector, 80, 40);
        WriteBothEndian16(sector, 120, 1);
        WriteBothEndian16(sector, 124, 1);
        WriteBothEndian16(sector, 128, Constants.SectorSize);
        WriteBothEndian32(sector, 132, 10);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(140), 19);
        BinaryPrimitives.WriteUInt32BigEndian(sector.AsSpan(148), 19);

        byte[] root = BuildDirectoryRecord("\0", RootSector, 2048, isDirectory: true);
        root.CopyTo(sector, 156);
        WritePaddedText(sector.AsSpan(190, 128), "TEST_SET");
        WritePaddedText(sector.AsSpan(318, 128), "TEST_PUBLISHER");
        WritePaddedText(sector.AsSpan(446, 128), "TEST_PREPARER");
        WritePaddedText(sector.AsSpan(574, 128), "XISO9660TEST");
        WritePaddedText(sector.AsSpan(702, 37), "COPY.TXT;1");
        WritePaddedText(sector.AsSpan(739, 37), "ABSTRACT.TXT;1");
        WritePaddedText(sector.AsSpan(776, 37), "BIBLIO.TXT;1");
        WritePaddedText(sector.AsSpan(813, 17), "2024010203040500");
        WritePaddedText(sector.AsSpan(830, 17), "2024010203040600");
        sector[881] = 1;
        WritePaddedText(sector.AsSpan(883, 512), "APPUSE");
        return sector;
    }

    private static byte[] BuildPartitionDescriptor()
    {
        byte[] sector = new byte[Constants.SectorSize];
        sector[0] = 3;
        "CD001"u8.CopyTo(sector.AsSpan(1));
        sector[6] = 1;
        WritePaddedText(sector.AsSpan(8, 32), "PARTSYS");
        WritePaddedText(sector.AsSpan(40, 32), "PART1");
        WriteBothEndian32(sector, 72, PartitionStart);
        WriteBothEndian32(sector, 80, PartitionSize);
        return sector;
    }

    private static byte[] BuildTerminator()
    {
        byte[] sector = new byte[Constants.SectorSize];
        sector[0] = 255;
        "CD001"u8.CopyTo(sector.AsSpan(1));
        sector[6] = 1;
        return sector;
    }

    private static byte[] BuildDirectoryRecord(string name, uint extent, uint size, bool isDirectory)
    {
        byte[] nameBytes = Encoding.Latin1.GetBytes(name);
        int recordLength = 33 + nameBytes.Length;
        if ((recordLength & 1) != 0)
        {
            recordLength++;
        }

        byte[] record = new byte[recordLength];
        record[0] = (byte)recordLength;
        WriteBothEndian32(record, 2, extent);
        WriteBothEndian32(record, 10, size);
        record[18] = 124;
        record[19] = 1;
        record[20] = 1;
        record[25] = isDirectory ? (byte)0x02 : (byte)0x00;
        WriteBothEndian16(record, 28, 1);
        record[32] = (byte)nameBytes.Length;
        nameBytes.CopyTo(record, 33);
        return record;
    }

    private static void WritePaddedText(Span<byte> field, string value)
    {
        field.Fill((byte)' ');
        byte[] bytes = Encoding.ASCII.GetBytes(value);
        bytes.AsSpan(0, Math.Min(bytes.Length, field.Length)).CopyTo(field);
    }

    private static void WriteJolietText(Span<byte> field, string value)
    {
        field.Fill(0);
        for (int index = 0; index < value.Length && (index * 2) + 1 < field.Length; index++)
        {
            field[index * 2] = (byte)(value[index] >> 8);
            field[index * 2 + 1] = (byte)value[index];
        }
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
    public void Iso9660Info_ReadsSyntheticDescriptorsAndJoliet()
    {
        string work = CreateTempDir("xiso_iso9660");
        string iso = CreateSyntheticIso9660(work);

        Iso9660ImageInfo info = XisoIso9660.Read(iso);
        Assert.Equal(5, info.Descriptors.Count);
        Assert.True(info.HasTerminator);
        Assert.Equal(
            [
                Iso9660DescriptorKind.BootRecord, Iso9660DescriptorKind.PrimaryVolume,
                Iso9660DescriptorKind.SupplementaryVolume, Iso9660DescriptorKind.VolumePartition,
                Iso9660DescriptorKind.Terminator,
            ],
            info.Descriptors.Select(static descriptor => descriptor.Kind).ToArray());
        Assert.Empty(info.Warnings);

        Iso9660Descriptor primary = Assert.IsType<Iso9660Descriptor>(info.Primary);
        Iso9660VolumeDescriptor pvd = Assert.IsType<Iso9660VolumeDescriptor>(primary.Volume);
        Assert.Equal("XISO9860", pvd.SystemIdentifier);
        Assert.Equal("TEST_VOLUME", pvd.VolumeIdentifier);
        Assert.Equal(40, pvd.VolumeSpaceSize);
        Assert.Equal(1, pvd.VolumeSetSize);
        Assert.Equal(1, pvd.VolumeSequenceNumber);
        Assert.Equal(2048, pvd.LogicalBlockSize);
        Assert.Equal(10, pvd.PathTableSize);
        Assert.Equal(19, pvd.TypeLPathTableSector);
        Assert.Equal(19, pvd.TypeMPathTableSector);
        Assert.Equal("TEST_SET", pvd.VolumeSetIdentifier);
        Assert.Equal("TEST_PUBLISHER", pvd.PublisherIdentifier);
        Assert.Equal("TEST_PREPARER", pvd.DataPreparerIdentifier);
        Assert.Equal("XISO9660TEST", pvd.ApplicationIdentifier);
        Assert.Equal("COPY.TXT;1", pvd.CopyrightFileIdentifier);
        Assert.Equal("ABSTRACT.TXT;1", pvd.AbstractFileIdentifier);
        Assert.Equal("BIBLIO.TXT;1", pvd.BibliographicFileIdentifier);
        Assert.Equal("2024010203040500", pvd.CreationDate);
        Assert.Equal("APPUSE", pvd.ApplicationUse);
        Assert.Null(pvd.EscapeSequences);
        Assert.False(pvd.IsJoliet);
        Iso9660DirectoryRecord root = Assert.IsType<Iso9660DirectoryRecord>(pvd.RootDirectory);
        Assert.Equal(RootSector, root.ExtentSector);
        Assert.Equal(RootSector, root.DataStartSector);
        Assert.Equal(2048, root.DataLength);
        Assert.True(root.IsDirectory);
        Assert.Equal(".", root.Name);

        Iso9660Descriptor supplementary = Assert.IsType<Iso9660Descriptor>(info.Supplementary);
        Iso9660VolumeDescriptor svd = Assert.IsType<Iso9660VolumeDescriptor>(supplementary.Volume);
        Assert.Equal("%/@", svd.EscapeSequences);
        Assert.True(svd.IsJoliet);
        Assert.Equal("JOLIET_SYS", svd.SystemIdentifier);
        Assert.Equal("JOLIET_VOL", svd.VolumeIdentifier);

        Iso9660BootRecord boot = Assert.IsType<Iso9660BootRecord>(info.Descriptors[0].BootRecord);
        Assert.Equal("EL TORITO SPECIFICATION", boot.BootSystemIdentifier);
        Assert.Equal("TESTBOOT", boot.BootIdentifier);
        Assert.Equal(20, boot.BootCatalogSector);

        Iso9660VolumePartitionDescriptor partition =
            Assert.IsType<Iso9660VolumePartitionDescriptor>(info.Descriptors[3].Partition);
        Assert.Equal("PARTSYS", partition.SystemIdentifier);
        Assert.Equal("PART1", partition.VolumePartitionIdentifier);
        Assert.Equal(PartitionStart, partition.VolumePartitionStartSector);
        Assert.Equal(PartitionSize, partition.VolumePartitionSize);

        using MemoryStream stream = new(File.ReadAllBytes(iso));
        Iso9660ImageInfo fromStream = XisoIso9660.Read(stream, "memory.iso");
        Assert.Equal(info.Descriptors.Count, fromStream.Descriptors.Count);
        Assert.Equal("TEST_VOLUME", fromStream.Primary?.Volume?.VolumeIdentifier);
    }

    [Fact]
    public void Iso9660Info_BaseSectorAndCliTextJson()
    {
        string work = CreateTempDir("xiso_iso9660_cli");
        string shifted = CreateSyntheticIso9660(work, "shifted.iso", leadingSectors: 2);

        (int noBaseExit, _, _) = Run("iso9660-info", shifted);
        Assert.Equal(1, noBaseExit);

        (int textExit, string textOutput, _) = Run("iso9660-info", "--base-sector", "2", shifted);
        Assert.Equal(0, textExit);
        Assert.Contains("Boot Record", textOutput, StringComparison.Ordinal);
        Assert.Contains("Primary Volume Descriptor", textOutput, StringComparison.Ordinal);
        Assert.Contains("TEST_VOLUME", textOutput, StringComparison.Ordinal);
        Assert.Contains("JOLIET_VOL", textOutput, StringComparison.Ordinal);
        Assert.Contains("Volume Partition Descriptor", textOutput, StringComparison.Ordinal);
        Assert.Contains("Warnings:        none", textOutput, StringComparison.Ordinal);

        (int jsonExit, string jsonOutput, _) = Run("iso9660-info", "--json", "--base-sector", "2", shifted);
        Assert.Equal(0, jsonExit);
        using JsonDocument document = JsonDocument.Parse(jsonOutput.Trim());
        JsonElement root = document.RootElement;
        Assert.Equal("iso9660-info", root.GetProperty("command").GetString());
        Assert.Equal(2, root.GetProperty("baseSector").GetInt32());
        Assert.True(root.GetProperty("hasTerminator").GetBoolean());
        Assert.Equal(5, root.GetProperty("descriptors").GetArrayLength());
        JsonElement primary = root.GetProperty("descriptors")[1];
        Assert.Equal("PrimaryVolume", primary.GetProperty("kind").GetString());
        Assert.Equal("TEST_VOLUME", primary.GetProperty("volume").GetProperty("volumeIdentifier").GetString());
        Assert.Equal(RootSector,
            primary.GetProperty("volume").GetProperty("rootDirectory").GetProperty("extentSector").GetInt64());
        Assert.Equal("TESTBOOT",
            root.GetProperty("descriptors")[0].GetProperty("bootRecord").GetProperty("bootIdentifier").GetString());
    }

    [Fact]
    public void Iso9660Info_UnexpectedPrimaryAndSupplementaryVersions_Warn()
    {
        string work = CreateTempDir("xiso_iso9660_versions");
        string iso = CreateSyntheticIso9660(work, "versions.iso");
        byte[] image = File.ReadAllBytes(iso);
        image[(17 * Constants.SectorSize) + 6] = 2;
        image[(18 * Constants.SectorSize) + 6] = 3;
        File.WriteAllBytes(iso, image);

        Iso9660ImageInfo info = XisoIso9660.Read(iso);

        Assert.Equal(17, info.Primary?.Sector);
        Assert.Equal(18, info.Supplementary?.Sector);
        Assert.Contains(info.Warnings, w => w.Contains(
            "Primary volume descriptor at sector 17 has unexpected version 2", StringComparison.Ordinal));
        Assert.Contains(info.Warnings, w => w.Contains(
            "Supplementary volume descriptor at sector 18 has unexpected version 3", StringComparison.Ordinal));
    }

    [Fact]
    public void Iso9660Info_NoDescriptors_IsNamedError()
    {
        string work = CreateTempDir("xiso_iso9660_bad");
        string junk = Path.Combine(work, "junk.iso");
        File.WriteAllBytes(junk, new byte[64 * Constants.SectorSize]);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => XisoIso9660.Read(junk));
        Assert.Contains("No ISO9660 volume descriptor", ex.Message, StringComparison.Ordinal);

        (int exit, _, string error) = Run("iso9660-info", junk);
        Assert.Equal(1, exit);
        Assert.Contains("No ISO9660 volume descriptor", error, StringComparison.Ordinal);
    }

    private sealed class Capture : IDisposable
    {
        private readonly TextWriter _origOut = Logger.Out;
        private readonly TextWriter _origErr = Logger.Error;
        private readonly bool _origQuiet = Logger.Quiet;
        private readonly bool _origRealQuiet = Logger.RealQuiet;
        private readonly bool _origRouteInfo = Logger.RouteInfoToError;
        private readonly StringWriter _out = new();
        private readonly StringWriter _err = new();

        internal Capture()
        {
            Logger.Out = _out;
            Logger.Error = _err;
            Logger.Quiet = false;
            Logger.RealQuiet = false;
            Logger.RouteInfoToError = false;
        }

        internal string Output => _out.ToString();
        internal string Error => _err.ToString();

        public void Dispose()
        {
            Logger.Out = _origOut;
            Logger.Error = _origErr;
            Logger.Quiet = _origQuiet;
            Logger.RealQuiet = _origRealQuiet;
            Logger.RouteInfoToError = _origRouteInfo;
            _out.Dispose();
            _err.Dispose();
        }
    }
}
