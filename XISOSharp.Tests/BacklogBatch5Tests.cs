using XISOSharp.Cli;
using XISOSharp.Models;

namespace XISOSharp.Tests;

/// <summary>
/// INP-02 in-place mutation operations: remove, move/rename, mkdir and
/// attribute changes on plain XISO images.
/// </summary>
[Collection("Sequential")]
public sealed class BacklogBatch5Tests : IDisposable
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

    private string CreateIso()
    {
        string work = CreateTempDir("xiso_mutation");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(src, "sub", "nested"));
        Directory.CreateDirectory(Path.Combine(src, "empty"));
        Directory.CreateDirectory(Path.Combine(src, "other"));
        File.WriteAllText(Path.Combine(src, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(src, "b.txt"), "bravo");
        File.WriteAllText(Path.Combine(src, "sub", "nested.txt"), "nested");
        File.WriteAllText(Path.Combine(src, "sub", "nested", "deep.txt"), "deep");
        File.WriteAllText(Path.Combine(src, "other", "move.txt"), "moving");
        string isoDir = Path.Combine(work, "iso");
        Directory.CreateDirectory(isoDir);
        Assert.Equal(0, XisoWriter.CreateXiso(src, isoDir, null, null, out string? iso, "game.iso", null,
            fileTime: 0));
        Assert.NotNull(iso);
        return iso;
    }

    private static string ReadFile(string iso, string path)
    {
        using XisoImage image = XisoImage.Open(iso);
        using Stream stream = image.OpenReadStream(path);
        using MemoryStream copy = new();
        stream.CopyTo(copy);
        return System.Text.Encoding.UTF8.GetString(copy.ToArray());
    }

    private static bool IsPath(FileSectorExtent extent, string path) =>
        string.Equals(extent.Path, path, StringComparison.Ordinal);

    [Fact]
    public void Remove_File_RemovesEntryAndWipesExtent()
    {
        string iso = CreateIso();
        EntryInfo before = XisoReader.GetEntryInfo(iso, "/a.txt")!;
        SectorLayout layoutBefore = XisoReader.GetSectorLayout(iso);
        FileSectorExtent extent = layoutBefore.Entries.Single(e => IsPath(e, "/a.txt"));

        XisoPatcher.Remove(iso, "/a.txt", new XisoPatchOptions { CreateBackup = false });

        Assert.Null(XisoReader.GetEntryInfo(iso, "/a.txt"));
        Assert.Equal("bravo", ReadFile(iso, "/b.txt"));
        AuditResult audit = XisoReader.AuditXiso(iso, new XisoAuditOptions
        {
            RequireOptimizedTag = false,
            VerifyData = true,
        });
        Assert.True(audit.IsValid, string.Join("; ", audit.Issues));
        SectorLayout layoutAfter = XisoReader.GetSectorLayout(iso);
        Assert.DoesNotContain(layoutAfter.Entries, e => IsPath(e, "/a.txt"));
        Assert.Contains(layoutAfter.FreeRanges, range =>
            extent.StartSector >= range.StartSector &&
            extent.StartSector < range.StartSector + range.SectorCount);
        _ = before;
    }

    [Fact]
    public void Remove_EmptyDirectory_Succeeds_NonEmptyNeedsRecursive()
    {
        string iso = CreateIso();

        XisoPatcher.Remove(iso, "/empty", new XisoPatchOptions { CreateBackup = false });
        Assert.Null(XisoReader.GetEntryInfo(iso, "/empty"));

        byte[] before = File.ReadAllBytes(iso);
        Assert.Throws<InvalidDataException>(() =>
            XisoPatcher.Remove(iso, "/sub", new XisoPatchOptions { CreateBackup = false }));
        Assert.Equal(before, File.ReadAllBytes(iso));

        XisoPatcher.Remove(iso, "/sub", recursive: true, new XisoPatchOptions { CreateBackup = false });
        Assert.Null(XisoReader.GetEntryInfo(iso, "/sub"));
        Assert.Null(XisoReader.GetEntryInfo(iso, "/sub/nested.txt"));
        AuditResult audit = XisoReader.AuditXiso(iso, new XisoAuditOptions
        {
            RequireOptimizedTag = false,
            VerifyData = true,
        });
        Assert.True(audit.IsValid, string.Join("; ", audit.Issues));
    }

    [Fact]
    public void Remove_ThenCopyIn_ReusesFreedSpace()
    {
        string iso = CreateIso();
        FileSectorExtent removed = XisoReader.GetSectorLayout(iso).Entries
            .Single(e => IsPath(e, "/b.txt"));
        XisoPatcher.Remove(iso, "/b.txt", new XisoPatchOptions { CreateBackup = false });

        SectorLayout afterRemove = XisoReader.GetSectorLayout(iso);
        Assert.Contains(afterRemove.FreeRanges, range =>
            removed.StartSector >= range.StartSector &&
            removed.StartSector < range.StartSector + range.SectorCount);

        string replacement = Path.Combine(CreateTempDir("xiso_mutation_reuse"), "replacement.txt");
        File.WriteAllText(replacement, new string('R', 100));
        XisoPatcher.CopyIntoImage(iso, replacement, "/replacement.txt", new XisoPatchOptions
        {
            CreateBackup = false,
        });

        Assert.Equal(new string('R', 100), ReadFile(iso, "/replacement.txt"));
        SectorLayout layoutAfter = XisoReader.GetSectorLayout(iso);
        FileSectorExtent added = layoutAfter.Entries
            .Single(e => IsPath(e, "/replacement.txt"));
        Assert.True(added.StartSector == 0 || !afterRemove.UsedRanges.Any(range =>
            added.StartSector >= range.StartSector &&
            added.StartSector < range.StartSector + range.SectorCount));
        AuditResult audit = XisoReader.AuditXiso(iso, new XisoAuditOptions
        {
            RequireOptimizedTag = false,
            VerifyData = true,
        });
        Assert.True(audit.IsValid, string.Join("; ", audit.Issues));
    }

    [Fact]
    public void Move_RenameAndCrossDirectory_UpdatesReferences()
    {
        string iso = CreateIso();

        XisoPatcher.Move(iso, "/a.txt", "/renamed.txt", new XisoPatchOptions { CreateBackup = false });
        Assert.Null(XisoReader.GetEntryInfo(iso, "/a.txt"));
        Assert.Equal("alpha", ReadFile(iso, "/renamed.txt"));

        XisoPatcher.Move(iso, "/other/move.txt", "/sub/nested/moved.txt",
            new XisoPatchOptions { CreateBackup = false });
        Assert.Null(XisoReader.GetEntryInfo(iso, "/other/move.txt"));
        Assert.Equal("moving", ReadFile(iso, "/sub/nested/moved.txt"));

        XisoPatcher.Move(iso, "/sub", "/other/moved-dir", new XisoPatchOptions { CreateBackup = false });
        Assert.Null(XisoReader.GetEntryInfo(iso, "/sub"));
        Assert.Equal("nested", ReadFile(iso, "/other/moved-dir/nested.txt"));
        Assert.Equal("deep", ReadFile(iso, "/other/moved-dir/nested/deep.txt"));
        Assert.Equal("moving", ReadFile(iso, "/other/moved-dir/nested/moved.txt"));

        AuditResult audit = XisoReader.AuditXiso(iso, new XisoAuditOptions
        {
            RequireOptimizedTag = false,
            VerifyData = true,
        });
        Assert.True(audit.IsValid, string.Join("; ", audit.Issues));
    }

    [Fact]
    public void Move_CollisionAndSelfSubtree_AreRejected()
    {
        string iso = CreateIso();
        byte[] before = File.ReadAllBytes(iso);

        Assert.Throws<InvalidDataException>(() =>
            XisoPatcher.Move(iso, "/a.txt", "/b.txt", new XisoPatchOptions { CreateBackup = false }));
        Assert.Throws<InvalidDataException>(() =>
            XisoPatcher.Move(iso, "/sub", "/sub/nested/sub2", new XisoPatchOptions { CreateBackup = false }));
        Assert.Throws<InvalidDataException>(() =>
            XisoPatcher.Move(iso, "/a.txt", "/missing/a.txt", new XisoPatchOptions { CreateBackup = false }));
        Assert.Equal(before, File.ReadAllBytes(iso));
    }

    [Fact]
    public void CreateDirectory_WritesEmptySentinelAndHandlesConflicts()
    {
        string iso = CreateIso();

        XisoPatcher.CreateDirectory(iso, "/newdir", new XisoPatchOptions { CreateBackup = false });
        XisoPatcher.CreateDirectory(iso, "/newdir", new XisoPatchOptions { CreateBackup = false });
        EntryInfo dir = XisoReader.GetEntryInfo(iso, "/newdir")!;
        Assert.True(dir.IsDirectory);
        Assert.Empty(XisoReader.ListDirectory(iso, "/newdir"));
        Assert.Throws<InvalidDataException>(() =>
            XisoPatcher.CreateDirectory(iso, "/a.txt", new XisoPatchOptions { CreateBackup = false }));

        FileSectorExtent extent = XisoReader.GetSectorLayout(iso).Entries
            .Single(e => e.IsDirectory && IsPath(e, "/newdir"));
        byte[] table = new byte[extent.FileSize];
        using (FileStream fs = new(iso, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            fs.Seek((long)extent.StartSector * Constants.SectorSize, SeekOrigin.Begin);
            fs.ReadExactly(table);
        }

        Assert.All(table, static b => Assert.Equal(Constants.PadByte, b));
        AuditResult audit = XisoReader.AuditXiso(iso, new XisoAuditOptions
        {
            RequireOptimizedTag = false,
            VerifyData = true,
        });
        Assert.True(audit.IsValid, string.Join("; ", audit.Issues));
    }

    [Fact]
    public void SetAttributes_SingleAndRecursive_MasksReservedAndKeepsDirBit()
    {
        string iso = CreateIso();
        byte requested = Constants.AttributeRo | Constants.AttributeHid | Constants.AttributeReservedMask;

        XisoPatcher.SetAttributes(iso, "/a.txt", requested, new XisoPatchOptions { CreateBackup = false });
        EntryInfo file = XisoReader.GetEntryInfo(iso, "/a.txt")!;
        Assert.Equal((byte)(Constants.AttributeRo | Constants.AttributeHid), file.Attributes);

        XisoPatcher.SetAttributes(iso, "/empty", Constants.AttributeRo,
            new XisoPatchOptions { CreateBackup = false });
        EntryInfo dir = XisoReader.GetEntryInfo(iso, "/empty")!;
        Assert.Equal((byte)(Constants.AttributeDir | Constants.AttributeRo), dir.Attributes);

        XisoPatcher.SetAttributes(iso, "/sub", Constants.AttributeSys, recursive: true,
            new XisoPatchOptions { CreateBackup = false });
        Assert.Equal((byte)(Constants.AttributeDir | Constants.AttributeSys),
            XisoReader.GetEntryInfo(iso, "/sub")!.Attributes);
        Assert.Equal(Constants.AttributeSys,
            XisoReader.GetEntryInfo(iso, "/sub/nested.txt")!.Attributes);
        Assert.Equal((byte)(Constants.AttributeDir | Constants.AttributeSys),
            XisoReader.GetEntryInfo(iso, "/sub/nested")!.Attributes);
        Assert.Equal(Constants.AttributeSys,
            XisoReader.GetEntryInfo(iso, "/sub/nested/deep.txt")!.Attributes);
        Assert.Equal((byte)(Constants.AttributeRo | Constants.AttributeHid),
            XisoReader.GetEntryInfo(iso, "/a.txt")!.Attributes);

        AuditResult audit = XisoReader.AuditXiso(iso, new XisoAuditOptions
        {
            RequireOptimizedTag = false,
            VerifyData = true,
        });
        Assert.True(audit.IsValid, string.Join("; ", audit.Issues));
    }

    [Fact]
    public void Mutations_DryRunAndBackup_BehaveConsistently()
    {
        string iso = CreateIso();
        byte[] before = File.ReadAllBytes(iso);
        string backup = iso + ".old";
        Assert.False(File.Exists(backup));

        XisoPatcher.Remove(iso, "/a.txt", new XisoPatchOptions { DryRun = true });
        XisoPatcher.Move(iso, "/a.txt", "/x.txt", new XisoPatchOptions { DryRun = true });
        XisoPatcher.CreateDirectory(iso, "/dry", new XisoPatchOptions { DryRun = true });
        XisoPatcher.SetAttributes(iso, "/a.txt", Constants.AttributeRo, new XisoPatchOptions { DryRun = true });
        Assert.Equal(before, File.ReadAllBytes(iso));
        Assert.False(File.Exists(backup));

        XisoPatcher.Remove(iso, "/a.txt", new XisoPatchOptions { CreateBackup = true });
        Assert.True(File.Exists(backup));
        Assert.Equal(before, File.ReadAllBytes(backup));
        Assert.NotEqual(before, File.ReadAllBytes(iso));
    }

    [Fact]
    public void Move_RootTableGrowth_RelocatesRootAndUpdatesHeader()
    {
        string work = CreateTempDir("xiso_mutation_rootgrow");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(src, "sub"));
        for (int i = 0; i < 84; i++)
        {
            File.WriteAllText(Path.Combine(src, $"f{i:D2}.txt"), "x");
        }

        File.WriteAllText(Path.Combine(src, "sub", "extra.txt"), "extra");
        string isoDir = Path.Combine(work, "iso");
        Directory.CreateDirectory(isoDir);
        Assert.Equal(0, XisoWriter.CreateXiso(src, isoDir, null, null, out string? iso, "game.iso", null,
            fileTime: 0));
        Assert.NotNull(iso);
        VolumeInfo before = XisoReader.GetVolumeInfo(iso);
        Assert.Equal(1u, (before.RootDirSize + Constants.SectorSize - 1) / Constants.SectorSize);

        XisoPatcher.Move(iso, "/sub/extra.txt", "/extra.txt", new XisoPatchOptions { CreateBackup = false });

        VolumeInfo after = XisoReader.GetVolumeInfo(iso);
        Assert.Equal(2u, (after.RootDirSize + Constants.SectorSize - 1) / Constants.SectorSize);
        Assert.NotEqual(before.RootDirSector, after.RootDirSector);
        Assert.Equal("extra", ReadFile(iso, "/extra.txt"));
        Assert.Null(XisoReader.GetEntryInfo(iso, "/sub/extra.txt"));
        AuditResult audit = XisoReader.AuditXiso(iso, new XisoAuditOptions
        {
            RequireOptimizedTag = false,
            VerifyData = true,
        });
        Assert.True(audit.IsValid, string.Join("; ", audit.Issues));
    }

    [Fact]
    public void Cli_MutationModes_ApplyOperations()
    {
        string iso = CreateIso();
        using Capture capture = new();

        Assert.Equal(0, Program.Main(["--mkdir", "--no-backup", iso, "/cli-dir"]));
        Assert.Equal(0, Program.Main(["--move", "--no-backup", iso, "/a.txt", "/cli-dir/a.txt"]));
        Assert.Equal(0, Program.Main(["--set-attrs", "--no-backup", iso, "/cli-dir/a.txt", "ro,hid"]));
        Assert.Equal(0, Program.Main(["--remove", "--no-backup", iso, "/b.txt"]));

        Assert.Equal("alpha", ReadFile(iso, "/cli-dir/a.txt"));
        Assert.Null(XisoReader.GetEntryInfo(iso, "/b.txt"));
        Assert.Equal((byte)(Constants.AttributeRo | Constants.AttributeHid),
            XisoReader.GetEntryInfo(iso, "/cli-dir/a.txt")!.Attributes);
        Assert.Contains("Removed", capture.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_CopyIn_DryRunNoBackupAndGrow()
    {
        string iso = CreateIso();
        byte[] before = File.ReadAllBytes(iso);
        string host = Path.Combine(CreateTempDir("xiso_cli_dry_host"), "new.txt");
        File.WriteAllText(host, "dry-run");

        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["--dry-run", "--no-backup", "--copy-in", iso, host, "/new.txt"]));
            Assert.Contains("Dry run", capture.Output, StringComparison.Ordinal);
        }

        Assert.Equal(before, File.ReadAllBytes(iso));
        Assert.False(File.Exists(iso + ".old"));
        Assert.Null(XisoReader.GetEntryInfo(iso, "/new.txt"));

        Assert.Equal(0, Program.Main(["--no-backup", "--copy-in", iso, host, "/new.txt"]));
        Assert.Equal("dry-run", ReadFile(iso, "/new.txt"));
        Assert.False(File.Exists(iso + ".old"));

        string big = Path.Combine(CreateTempDir("xiso_cli_grow_host"), "big.bin");
        byte[] payload = new byte[2 * 1024 * 1024];
        new Random(99).NextBytes(payload);
        File.WriteAllBytes(big, payload);
        long lengthBefore = new FileInfo(iso).Length;

        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["--grow", "--no-backup", "--copy-in", iso, big, "/big.bin"]));
            Assert.Contains("Copied", capture.Output, StringComparison.Ordinal);
        }

        Assert.True(new FileInfo(iso).Length > lengthBefore);
        EntryInfo added = XisoReader.GetEntryInfo(iso, "/big.bin")!;
        Assert.Equal((uint)payload.Length, added.FileSize);
        Assert.True(XisoReader.AuditXiso(iso).IsValid);
    }

    [RequiresSymlinkFact(SymlinkKind.FileLink)]
    public void Cli_CopyIn_SymlinkModeSkipAndReject()
    {
        string work = CreateTempDir("xiso_cli_symlink");
        string iso = CreateIso();
        string host = Path.Combine(work, "host");
        Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "real.txt"), "real");
        string link = Path.Combine(host, "alias.txt");
        File.CreateSymbolicLink(link, Path.Combine(host, "real.txt"));

        Assert.Equal(0, Program.Main(["--symlink-mode", "skip", "--no-backup", "--copy-in", iso, host, "/"]));
        Assert.Equal("real", ReadFile(iso, "/real.txt"));
        Assert.Null(XisoReader.GetEntryInfo(iso, "/alias.txt"));

        byte[] before = File.ReadAllBytes(iso);
        using (Capture capture = new())
        {
            Assert.Equal(1, Program.Main(
                ["--symlink-mode", "reject", "--no-backup", "--copy-in", iso, host, "/"]));
            Assert.Contains("alias.txt", capture.Output, StringComparison.Ordinal);
        }

        Assert.Equal(before, File.ReadAllBytes(iso));
    }

    [Fact]
    public void Cli_Mutations_DryRunChangesNothing_AndMalformedCommandsNameTheShape()
    {
        string iso = CreateIso();
        byte[] before = File.ReadAllBytes(iso);

        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["--mkdir", "--dry-run", "--no-backup", iso, "/dry"]));
            Assert.Equal(0, Program.Main(["--move", "--dry-run", "--no-backup", iso, "/a.txt", "/x.txt"]));
            Assert.Equal(0, Program.Main(
                ["--set-attrs", "--dry-run", "--no-backup", iso, "/a.txt", "ro"]));
            Assert.Equal(0, Program.Main(["--remove", "--dry-run", "--no-backup", iso, "/a.txt"]));
            Assert.Contains("Dry run", capture.Output, StringComparison.Ordinal);
        }

        Assert.Equal(before, File.ReadAllBytes(iso));
        Assert.False(File.Exists(iso + ".old"));

        using (Capture capture = new())
        {
            Assert.Equal(1, Program.Main(["--copy-in", iso]));
            Assert.Contains("--copy-in takes exactly", capture.Output, StringComparison.Ordinal);
        }

        using (Capture capture = new())
        {
            Assert.Equal(1, Program.Main(["--remove", iso]));
            Assert.Contains("--remove takes exactly 2 arguments", capture.Output, StringComparison.Ordinal);
        }

        using (Capture capture = new())
        {
            Assert.Equal(1, Program.Main(["--set-attrs", iso, "/a.txt", "bogus"]));
            Assert.Contains("invalid attribute list", capture.Output, StringComparison.Ordinal);
        }
    }

    private sealed class Capture : IDisposable
    {
        private readonly TextWriter _origOut = Logger.Out;
        private readonly TextWriter _origErr = Logger.Error;
        private readonly bool _origQuiet = Logger.Quiet;
        private readonly bool _origRealQuiet = Logger.RealQuiet;
        private readonly StringWriter _out = new();
        private readonly StringWriter _err = new();

        internal Capture()
        {
            Logger.Out = _out;
            Logger.Error = _err;
            Logger.Quiet = false;
            Logger.RealQuiet = false;
        }

        internal string Output => string.Concat(_out, _err);

        public void Dispose()
        {
            Logger.Out = _origOut;
            Logger.Error = _origErr;
            Logger.Quiet = _origQuiet;
            Logger.RealQuiet = _origRealQuiet;
            _out.Dispose();
            _err.Dispose();
        }
    }
}
