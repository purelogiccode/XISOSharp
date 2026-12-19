using System.Buffers.Binary;
using XISOSharp.Cli;
using XISOSharp.Logging;
using XISOSharp.Models;

namespace XISOSharp.Tests;

/// <summary>
/// FIX-01 (rewrite prunes $SystemUpdate), FIX-02 (scoped logger policies) and
/// INP-01/INP-03 (growable patching, dry-run and copy-in options).
/// </summary>
[Collection("Sequential")]
public sealed class XisoPatchOptionsTests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly bool _savedRemoveSystemUpdate;
    private readonly bool _savedMediaEnable;

    public XisoPatchOptionsTests()
    {
        _savedRemoveSystemUpdate = Logger.RemoveSystemUpdate;
        _savedMediaEnable = Logger.MediaEnable;
        Logger.Quiet = false;
        Logger.RealQuiet = false;
    }

    public void Dispose()
    {
        Logger.RemoveSystemUpdate = _savedRemoveSystemUpdate;
        Logger.MediaEnable = _savedMediaEnable;
        Logger.Quiet = false;
        Logger.RealQuiet = false;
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

    private static void Populate(string dir)
    {
        File.WriteAllText(Path.Combine(dir, "file1.txt"), "hello");
        byte[] bin = new byte[5000];
        new Random(42).NextBytes(bin);
        File.WriteAllBytes(Path.Combine(dir, "file2.txt"), bin);
        Directory.CreateDirectory(Path.Combine(dir, "subdir"));
        File.WriteAllText(Path.Combine(dir, "subdir", "nested.txt"), "nested");
    }

    private string CreateIso(string srcDir)
    {
        string outDir = CreateTempDir("xiso_patch_opt_out");
        Assert.Equal(0, XisoWriter.CreateXiso(srcDir, outDir, null, null, out string? isoPath, null, null,
            fileTime: 0));
        Assert.NotNull(isoPath);
        return isoPath;
    }

    private string CreateIsoWithUpdate(string srcDir)
    {
        Directory.CreateDirectory(Path.Combine(srcDir, "$SystemUpdate"));
        File.WriteAllText(Path.Combine(srcDir, "$SystemUpdate", "upd.bin"), "update");
        Directory.CreateDirectory(Path.Combine(srcDir, "sub", "$SystemUpdate"));
        File.WriteAllText(Path.Combine(srcDir, "sub", "$SystemUpdate", "nested.bin"), "nested update");
        File.WriteAllText(Path.Combine(srcDir, "sub", "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(srcDir, "root.txt"), "root");
        return CreateIso(srcDir);
    }

    [Fact]
    public void Rewrite_RemoveSystemUpdate_DropsFolderAndContents()
    {
        string root = CreateTempDir("xiso_rewrite_s");
        string src = Path.Combine(root, "src");
        Directory.CreateDirectory(src);
        string iso = CreateIsoWithUpdate(src);
        Assert.Contains("$SystemUpdate", XisoReader.ListDirectoryFlat(iso), StringComparer.OrdinalIgnoreCase);

        string outDir = CreateTempDir("xiso_rewrite_s_out");
        Logger.RemoveSystemUpdate = false;
        string? rewritten;
        using (XisoLogScope.Begin(new XisoLogOptions { RemoveSystemUpdate = true }))
        {
            Assert.True(Logger.RemoveSystemUpdate);
            Assert.Equal(0, XisoReader.Rewrite(iso, outDir, out rewritten));
            Assert.NotNull(rewritten);
            IReadOnlyList<EntryInfo> rootEntries = XisoReader.ListDirectory(rewritten);
            Assert.DoesNotContain(rootEntries, e => e.Name.Equals("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(rootEntries, e => e.Name.Equals("root.txt", StringComparison.OrdinalIgnoreCase));
            IReadOnlyList<EntryInfo> subEntries = XisoReader.ListDirectory(rewritten, "/sub");
            Assert.DoesNotContain(subEntries, e => e.Name.Equals("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(subEntries, e => e.Name.Equals("keep.txt", StringComparison.OrdinalIgnoreCase));
            Assert.True(XisoReader.AuditXiso(rewritten).IsValid);
        }

        Assert.False(Logger.RemoveSystemUpdate,
            "scoped RemoveSystemUpdate must not leak to the static Logger");
    }

    [Fact]
    public async Task ScopedPolicies_AreIsolatedBetweenConcurrentCreates()
    {
        string work = CreateTempDir("xiso_scope_iso");
        MemoryFilesystem sourceA = new();
        MemoryFilesystem sourceB = new();
        byte[] pattern = [0xE8, 0xCA, 0xFD, 0xFF, 0xFF, 0x85, 0xC0, 0x7D];
        byte[] xbe = new byte[256];
        Buffer.BlockCopy(pattern, 0, xbe, 100, pattern.Length);
        using (Stream s = sourceA.CreateFile("a/default.xbe")) s.Write(xbe);
        using (Stream s = sourceA.CreateFile("a/$SystemUpdate/upd.bin")) s.Write("update"u8);
        using (Stream s = sourceB.CreateFile("b/default.xbe")) s.Write(xbe);
        using (Stream s = sourceB.CreateFile("b/$SystemUpdate/upd.bin")) s.Write("update"u8);

        Task<int> first = XisoWriter.PackFromDirectoryAsync(sourceA, "a", Path.Combine(work, "a.iso"),
            fileTime: 0, log: new XisoLogOptions
            {
                MediaEnable = false,
                RemoveSystemUpdate = true,
            });
        Task<int> second = XisoWriter.PackFromDirectoryAsync(sourceB, "b", Path.Combine(work, "b.iso"),
            fileTime: 0, log: new XisoLogOptions
            {
                MediaEnable = true,
                RemoveSystemUpdate = false,
            });

        int[] results = await Task.WhenAll(first, second);
        Assert.Equal([0, 0], results);

        string isoA = Path.Combine(work, "a.iso");
        string isoB = Path.Combine(work, "b.iso");
        Assert.DoesNotContain(XisoReader.ListDirectoryFlat(isoA), e => e.Contains("$SystemUpdate", StringComparison.Ordinal));
        Assert.Contains(XisoReader.ListDirectoryFlat(isoB), e => e.Contains("$SystemUpdate", StringComparison.Ordinal));

        EntryInfo xbeA = XisoReader.GetEntryInfo(isoA, "/default.xbe")!;
        EntryInfo xbeB = XisoReader.GetEntryInfo(isoB, "/default.xbe")!;
        byte[] bytesA = ReadEntryBytes(isoA, xbeA);
        byte[] bytesB = ReadEntryBytes(isoB, xbeB);
        Assert.Equal(0x7D, bytesA[107]);
        Assert.Equal(0xEB, bytesB[107]);
        Assert.False(Logger.RemoveSystemUpdate);
        Assert.True(Logger.MediaEnable);
    }

    private static byte[] ReadEntryBytes(string iso, EntryInfo entry)
    {
        string dest = Path.Combine(Path.GetTempPath(), $"xiso_entry_{Guid.NewGuid():N}.bin");
        try
        {
            XisoReader.CopyOut(iso, "/" + entry.Name, dest);
            return File.ReadAllBytes(dest);
        }
        finally
        {
            try
            {
                if (File.Exists(dest)) File.Delete(dest);
            }
            catch
            {
                // Best effort.
            }
        }
    }

    [Fact]
    public void Cli_CompressDirectory_Deterministic_WritesZeroFileTime()
    {
        string src = CreateTempDir("xiso_compress_det_src");
        Populate(src);
        string work = CreateTempDir("xiso_compress_det_out");
        string cso = Path.Combine(work, "game.cso");
        Assert.Equal(0, Program.Main(["compress", src, cso, "--ciso-split", "0", "--deterministic"]));
        Assert.True(File.Exists(cso));
        string iso = Path.Combine(work, "game.iso");
        Assert.Equal(0, CisoReader.DecompressToIso(cso, iso));
        Assert.Equal(0UL, XisoReader.GetFileTimeRaw(iso));

        string cci = Path.Combine(work, "game.cci");
        Assert.Equal(0, Program.Main(
            ["compress", src, cci, "--format", "cci", "--cci-split", "0", "--file-time", "0"]));
        Assert.True(File.Exists(cci));
        string cciIso = Path.Combine(work, "game-cci.iso");
        Assert.Equal(0, XisoCci.DecompressToIso(cci, cciIso, overwrite: true));
        Assert.Equal(0UL, XisoReader.GetFileTimeRaw(cciIso));
    }

    [Fact]
    public void CopyIn_AllowGrow_ExpandsImageAndUpdatesVolumeDescriptors()
    {
        string src = CreateTempDir("xiso_grow_src");
        Populate(src);
        string iso = CreateIso(src);
        long lengthBefore = new FileInfo(iso).Length;
        SectorLayout layout = XisoReader.GetSectorLayout(iso);
        ulong free = 0;
        foreach (SectorRange range in layout.FreeRanges)
            free += range.SectorCount;

        int sectors = checked((int)free + 8);
        byte[] payload = new byte[checked(sectors * Constants.SectorSize)];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)((i * 13) & 0xFF);
        string host = Path.Combine(CreateTempDir("xiso_grow_host"), "big.bin");
        File.WriteAllBytes(host, payload);

        XisoPatcher.CopyIntoImage(iso, host, "/big.bin", new XisoPatchOptions
        {
            CreateBackup = false,
            AllowGrow = true,
        });

        long lengthAfter = new FileInfo(iso).Length;
        Assert.True(lengthAfter > lengthBefore);
        Assert.Equal(0, lengthAfter % Constants.FileModulus);
        EntryInfo added = XisoReader.GetEntryInfo(iso, "/big.bin")!;
        Assert.Equal((uint)payload.Length, added.FileSize);
        Assert.Equal(payload, ReadBytesAt(iso, added.StartSector, payload.Length));

        uint totalSectors = checked((uint)(lengthAfter / Constants.SectorSize));
        using (FileStream fs = File.OpenRead(iso))
        {
            byte[] sizeBuf = new byte[8];
            fs.Seek(Constants.Ecma119VolumeSpaceSize, SeekOrigin.Begin);
            fs.ReadExactly(sizeBuf);
            Assert.Equal(totalSectors, BinaryPrimitives.ReadUInt32LittleEndian(sizeBuf.AsSpan(0, 4)));
            Assert.Equal(totalSectors, BinaryPrimitives.ReadUInt32BigEndian(sizeBuf.AsSpan(4, 4)));
        }

        SectorLayout after = XisoReader.GetSectorLayout(iso);
        Assert.Equal(lengthAfter / Constants.SectorSize, after.TotalSectors);
        Assert.True(XisoReader.AuditXiso(iso).IsValid);
        byte[] hello = new byte[5];
        Assert.Equal(5, XisoReader.ReadFileBytes(iso, "/file1.txt", hello, 0));
        Assert.Equal("hello"u8.ToArray(), hello);
    }

    [Fact]
    public void CopyIn_DryRun_LeavesImageByteIdenticalAndNoBackup()
    {
        string src = CreateTempDir("xiso_dry_src");
        Populate(src);
        string iso = CreateIso(src);
        byte[] before = File.ReadAllBytes(iso);

        string hostDir = CreateTempDir("xiso_dry_host");
        string sub = Path.Combine(hostDir, "newdir");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "new.txt"), "new");
        File.WriteAllBytes(Path.Combine(hostDir, "big.bin"), new byte[5000]);

        XisoPatcher.CopyIntoImage(iso, hostDir, "/", new XisoPatchOptions
        {
            CreateBackup = true,
            AllowGrow = true,
            DryRun = true,
        });

        Assert.Equal(before, File.ReadAllBytes(iso));
        Assert.False(File.Exists(iso + ".old"));
    }

    [Fact]
    public void CopyIn_AllowGrow_NestedTableMoveAndSector0HeaderUpdate()
    {
        string root = CreateTempDir("xiso_grow_nested");
        string src = Path.Combine(root, "src");
        string sub = Path.Combine(src, "subdir");
        Directory.CreateDirectory(sub);
        for (int i = 0; i < 102; i++)
            File.WriteAllBytes(Path.Combine(sub, $"f{i:D3}"), []);
        File.WriteAllText(Path.Combine(src, "root.txt"), "root");
        string iso = CreateIso(src);

        // Derive a rebuilt sector-0 layout (header at offset 0).
        string rebuilt = Path.Combine(root, "rebuilt.iso");
        File.Copy(iso, rebuilt);
        using (FileStream fs = new(rebuilt, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            byte[] header = new byte[Constants.SectorSize];
            fs.Seek(Constants.HeaderOffset, SeekOrigin.Begin);
            fs.ReadExactly(header);
            fs.Seek(0, SeekOrigin.Begin);
            fs.Write(header);
            Array.Clear(header);
            fs.Seek(Constants.HeaderOffset, SeekOrigin.Begin);
            fs.Write(header);
        }

        SectorLayout beforeLayout = XisoReader.GetSectorLayout(rebuilt);
        Assert.Equal(0, beforeLayout.Volume.DescriptorSector);
        ulong free = 0;
        foreach (SectorRange range in beforeLayout.FreeRanges)
            free += range.SectorCount;
        int fillerSectors = checked((int)free + 16);
        string host = CreateTempDir("xiso_grow_nested_host");
        File.WriteAllBytes(Path.Combine(host, "zz-filler.bin"),
            new byte[checked(fillerSectors * Constants.SectorSize)]);
        string hostSub = Path.Combine(host, "subdir");
        Directory.CreateDirectory(hostSub);
        for (int i = 0; i < 120; i++)
            File.WriteAllText(Path.Combine(hostSub, $"new-file-with-a-long-name-{i:D3}-padding-padding.txt"), "x");

        XisoPatcher.CopyIntoImage(rebuilt, host, "/", new XisoPatchOptions
        {
            CreateBackup = false,
            AllowGrow = true,
        });

        Assert.True(new FileInfo(rebuilt).Length > beforeLayout.Volume.FileLength);
        VolumeInfo vol = XisoReader.GetVolumeInfo(rebuilt);
        Assert.True(vol.IsValid);
        Assert.Equal(0, vol.DescriptorSector);
        IReadOnlyList<EntryInfo> subEntries = XisoReader.ListDirectory(rebuilt, "/subdir");
        Assert.Equal(222, subEntries.Count);
        Assert.Equal(120, subEntries.Count(e => e.Name.StartsWith("new-file", StringComparison.Ordinal)));
        Assert.True(XisoReader.AuditXiso(rebuilt).IsValid);
    }

    private static byte[] ReadBytesAt(string iso, uint startSector, int length)
    {
        using FileStream fs = new(iso, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] data = new byte[length];
        fs.Seek((long)startSector * Constants.SectorSize, SeekOrigin.Begin);
        fs.ReadExactly(data);
        return data;
    }
}
