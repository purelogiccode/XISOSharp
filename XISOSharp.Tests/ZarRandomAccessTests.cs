using System.Buffers.Binary;
using System.Text;
using XISOSharp.BlockDevice;
using XISOSharp.Interfaces;
using XISOSharp.Models;

namespace XISOSharp.Tests;

/// <summary>
/// API-02/API-04: ZAR random-access entry streams and the virtual XISO sector
/// image exposed through the standard source/explorer/hash APIs.
/// </summary>
[Collection("Sequential")]
public sealed class ZarRandomAccessTests : IDisposable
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

    private (string Iso, string Zar, Dictionary<string, byte[]> Files) CreateArchive()
    {
        string work = CreateTempDir("xiso_zar_ra");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(src, "sub"));
        Directory.CreateDirectory(Path.Combine(src, "empty"));
        byte[] big = new byte[200_000];
        for (int i = 0; i < big.Length; i++) big[i] = (byte)((i * 37 + 11) & 0xFF);
        File.WriteAllText(Path.Combine(src, "a.txt"), "hello");
        File.WriteAllBytes(Path.Combine(src, "sub", "big.bin"), big);
        File.WriteAllBytes(Path.Combine(src, "empty.bin"), []);
        Dictionary<string, byte[]> files = new(StringComparer.OrdinalIgnoreCase)
        {
            ["a.txt"] = "hello"u8.ToArray(),
            ["sub/big.bin"] = big,
            ["empty.bin"] = [],
        };
        string isoDir = Path.Combine(work, "iso");
        Directory.CreateDirectory(isoDir);
        Assert.Equal(0, XisoWriter.CreateXiso(src, isoDir, null, null, out string? iso, "game.iso", null,
            fileTime: 0));
        Assert.NotNull(iso);
        string zar = Path.Combine(work, "game.zar");
        Assert.True(XisoZarchive.CreateZar(iso, zar, quiet: true));
        return (iso, zar, files);
    }

    [Fact]
    public void OpenEntryStream_SeekableUnalignedReadsMatchArchive()
    {
        (_, string zar, Dictionary<string, byte[]> files) = CreateArchive();
        byte[] expected = files["sub/big.bin"];
        using Stream stream = XisoZarchive.OpenEntryStream(zar, "/sub/big.bin");
        Assert.True(stream.CanSeek);
        Assert.Equal(expected.Length, stream.Length);
        stream.Seek(65530, SeekOrigin.Begin);
        byte[] window = new byte[20];
        stream.ReadExactly(window);
        Assert.Equal(expected.AsSpan(65530, 20).ToArray(), window);

        stream.Seek(199_990, SeekOrigin.Begin);
        byte[] tail = new byte[100];
        int read = stream.Read(tail, 0, tail.Length);
        Assert.Equal(10, read);
        Assert.Equal(expected.AsSpan(199_990, 10).ToArray(), tail.AsSpan(0, 10).ToArray());

        Assert.Throws<InvalidDataException>(() => XisoZarchive.OpenEntryStream(zar, "/missing.bin"));
        Assert.Throws<InvalidDataException>(() => XisoZarchive.OpenEntryStream(zar, "/sub"));
    }

    [Fact]
    public void XisoZarArchive_ReadEntryAndVirtualImage()
    {
        (_, string zar, Dictionary<string, byte[]> files) = CreateArchive();
        using XisoZarArchive archive = XisoZarchive.Open(zar);
        byte[] slice = new byte[64];
        Assert.Equal(64, archive.ReadEntry("/sub/big.bin", 1000, slice));
        Assert.Equal(files["sub/big.bin"].AsSpan(1000, 64).ToArray(), slice);
        using (Stream entry = archive.OpenEntryStream("/a.txt"))
        {
            byte[] hello = new byte[5];
            Assert.Equal(5, entry.Read(hello, 0, hello.Length));
            Assert.Equal("hello"u8.ToArray(), hello);
        }

        using ZarBlockDevice device = archive.OpenVirtualImage();
        using XisoImage image = XisoImage.Open(zar);
        Assert.Equal(device.Length, image.Length);
        Assert.Equal("hello"u8.ToArray(), image.ReadFile("/a.txt"));
        Assert.Equal(files["sub/big.bin"], image.ReadFile("/sub/big.bin"));
        Assert.Empty(image.ReadFile("/empty.bin"));
        Assert.Empty(image.List("/empty"));
        Assert.True(image.Validate().IsValid);
    }

    [Fact]
    public void VirtualImage_OpenReadAndBlockDevice_ExtractSameTree()
    {
        (string iso, string zar, Dictionary<string, byte[]> files) = CreateArchive();
        Assert.NotEmpty(files);
        string outDir = Path.Combine(CreateTempDir("xiso_zar_ra_out"), "out");
        Assert.Equal(0, XisoReader.Extract(zar, outDir, false));
        foreach ((string rel, byte[] content) in files)
            Assert.Equal(content, File.ReadAllBytes(Path.Combine(outDir, rel)));

        using IBlockDevice device = XisoImageSource.OpenBlockDevice(zar);
        using Stream stream = new BlockDeviceStream(device);
        Assert.Equal(0, XisoReader.Extract(stream, "game.zar", Path.Combine(outDir, "stream"), false));
        foreach ((string rel, byte[] content) in files)
            Assert.Equal(content, File.ReadAllBytes(Path.Combine(outDir, "stream", rel)));

        string converted = Path.Combine(CreateTempDir("xiso_zar_ra_conv"), "converted.iso");
        Assert.Equal(0, XisoZarchive.ConvertZarToIso(zar, converted));
        using Stream virt = XisoImageSource.OpenRead(zar);
        using FileStream conv = File.OpenRead(converted);
        Assert.Equal(conv.Length, virt.Length);
        byte[] bufA = new byte[4096];
        byte[] bufB = new byte[4096];
        virt.ReadExactly(bufA);
        conv.ReadExactly(bufB);
        Assert.Equal(bufB, bufA);

        XisoImageHashResult virtualHash = XisoImageHash.Compute(zar);
        XisoImageHashResult convertedHash = XisoImageHash.Compute(converted);
        Assert.Equal(convertedHash, virtualHash);
        Assert.Equal(
            XisoChecksum.ComputeZarChecksum(zar),
            XisoChecksum.ComputeImageChecksum(iso));
    }

    [Fact]
    public void ZarRemoveUpdate_VirtualReadsExplorerAndHashesFilterSystemUpdate()
    {
        string work = CreateTempDir("xiso_zar_remove_update");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(src, "$SystemUpdate"));
        Directory.CreateDirectory(Path.Combine(src, "sub"));
        File.WriteAllText(Path.Combine(src, "$SystemUpdate", "upd.bin"), new string('u', 100_000));
        File.WriteAllText(Path.Combine(src, "sub", "keep.txt"), "keep me");

        string isoDir = Path.Combine(work, "iso");
        Directory.CreateDirectory(isoDir);
        Assert.Equal(0, XisoWriter.CreateXiso(src, isoDir, null, null, out string? iso, "game.iso", null,
            fileTime: 0));
        Assert.NotNull(iso);
        string zar = Path.Combine(work, "game.zar");
        Assert.True(XisoZarchive.CreateZar(iso, zar, quiet: true));

        using ZarBlockDevice filteredDevice = new(zar, FileShare.Read, removeUpdate: true);
        using ZarBlockDevice fullDevice = new(zar);
        Assert.True(filteredDevice.Length < fullDevice.Length);

        using (Stream stream = XisoImageSource.OpenRead(zar, removeUpdate: true))
        {
            IReadOnlyList<EntryInfo> root = XisoReader.ListDirectory(stream, "game.zar");
            Assert.DoesNotContain(root, entry => string.Equals(entry.Name, "$SystemUpdate",
                StringComparison.OrdinalIgnoreCase));
            Assert.Contains(root, entry => string.Equals(entry.Name, "sub",
                StringComparison.OrdinalIgnoreCase));
        }

        using (IBlockDevice device = XisoImageSource.OpenBlockDevice(zar, removeUpdate: true))
        using (BlockDeviceStream stream = new(device))
        {
            IReadOnlyList<EntryInfo> root = XisoReader.ListDirectory(stream, "game.zar");
            Assert.DoesNotContain(root, entry => string.Equals(entry.Name, "$SystemUpdate",
                StringComparison.OrdinalIgnoreCase));
        }

        using XisoExplorer explorer = new(zar, new XisoExplorerOptions
        {
            KeepOpen = true,
            RemoveSystemUpdate = true,
        });
        Assert.DoesNotContain(explorer.ListFlat(),
            node => node.FullPath.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("keep me", Encoding.UTF8.GetString(explorer.ReadFile("/sub/keep.txt")));
        Assert.False(explorer.TryOpenReadStream("/$SystemUpdate/upd.bin", out _));

        string extracted = Path.Combine(work, "extracted");
        using XisoImage image = XisoImage.Open(zar, new XisoImageOptions { RemoveSystemUpdate = true });
        Assert.DoesNotContain(image.ListFlat(),
            node => node.FullPath.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("keep me", Encoding.UTF8.GetString(image.ReadFile("/sub/keep.txt")));
        Assert.Throws<InvalidDataException>(() => image.ReadFile("/$SystemUpdate/upd.bin"));
        Assert.Equal(0, image.Extract(extracted));
        Assert.False(Directory.Exists(Path.Combine(extracted, "$SystemUpdate")));
        Assert.True(File.Exists(Path.Combine(extracted, "sub", "keep.txt")));
        Assert.True(image.Validate().IsValid);

        string filteredIso = Path.Combine(work, "filtered.iso");
        Assert.Equal(0, XisoZarchive.ConvertZarToIso(zar, filteredIso, overwrite: false, removeUpdate: true));
        XisoImageHashResult expectedVirtualHash = XisoImageHash.Compute(filteredIso);
        Assert.Equal(expectedVirtualHash, XisoImageHash.Compute(zar, removeUpdate: true));
        Assert.Equal(expectedVirtualHash, image.ComputeImageHash());
        Assert.Equal(
            XisoChecksum.ComputeZarChecksum(zar, removeUpdate: true),
            XisoChecksum.ComputeImageChecksum(zar, removeUpdate: true));

        using XisoZarArchive archive = XisoZarchive.Open(zar);
        Assert.Throws<InvalidDataException>(() => archive.OpenEntryStream("/$SystemUpdate/upd.bin",
            removeUpdate: true));
        Assert.Throws<InvalidDataException>(() => archive.ReadEntry("/$SystemUpdate/upd.bin", 0,
            new byte[4], removeUpdate: true));
        Assert.Throws<InvalidDataException>(() => XisoZarchive.OpenEntryStream(zar,
            "/$SystemUpdate/upd.bin", removeUpdate: true));
    }

    [Fact]
    public void ZarBlockDevice_ReadAcrossFileAndMetadataBoundaries()
    {
        (_, string zar, _) = CreateArchive();
        using ZarBlockDevice device = new(zar);
        byte[] all = new byte[device.Length];
        Assert.Equal(all.Length, device.Read(0, all));
        Assert.Equal(0, device.Read(device.Length, all));

        // Header magic and PVD/terminator are present at standard offsets.
        Assert.Equal("MICROSOFT*XBOX*MEDIA"u8.ToArray(), all.AsSpan(Constants.HeaderOffset, 20).ToArray());
        uint totalSectors = checked((uint)(device.Length / Constants.SectorSize));
        Assert.Equal(totalSectors, BinaryPrimitives.ReadUInt32LittleEndian(all.AsSpan(0x8000 + 80, 4)));
        Assert.Equal(totalSectors, BinaryPrimitives.ReadUInt32BigEndian(all.AsSpan(0x8000 + 84, 4)));
        Assert.Equal(0xFF, all[0x8000 + Constants.SectorSize]);
        Assert.Equal(Constants.OptimizedTag, Encoding.ASCII.GetString(all,
            Constants.OptimizedTagOffset, Constants.OptimizedTagLength));

        // An unaligned read crossing a directory-table/file boundary returns the
        // same bytes as the whole-image read.
        byte[] slice = new byte[3000];
        long offset = (long)(Constants.RootDirectorySector * Constants.SectorSize) - 50;
        int read = device.Read(offset, slice);
        Assert.Equal(slice.Length, read);
        Assert.Equal(all.AsSpan((int)offset, slice.Length).ToArray(), slice);
    }
}
