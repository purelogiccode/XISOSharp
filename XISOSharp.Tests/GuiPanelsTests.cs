#if NET11_0_OR_GREATER
using System.Security.Cryptography;
using System.Text;
using XISOSharp.Cli;
using XISOSharp.Gui.Services;
using XISOSharp.Gui.ViewModels;
using XISOSharp.TestDataGenerator;

namespace XISOSharp.Tests;

/// <summary>
/// GUI-02/GUI-03 acceptance: the standalone Explorer tab uses
/// <see cref="XisoImageFactory"/> directly across ISO/ZAR/STFS, and the new
/// Split/Join, Copy-in, Verify hashes/DAT, Disc info and XEX/XBE panels emit
/// CLI argv that round-trips synthetic fixtures.
/// </summary>
[Collection("Sequential")]
public sealed class GuiPanelsTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        Logger.Quiet = false;
        Logger.RealQuiet = false;
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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

    private string CreateIso(string work, string name, Action<string>? populate = null)
    {
        string source = Path.Combine(work, "src_" + name);
        Directory.CreateDirectory(source);
        if (populate is null)
        {
            File.WriteAllText(Path.Combine(source, "readme.txt"), "hello explorer preview\n");
            Directory.CreateDirectory(Path.Combine(source, "sub"));
            byte[] payload = new byte[6000];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)((i * 17) + 3);
            }

            File.WriteAllBytes(Path.Combine(source, "sub", "nested.bin"), payload);
            File.WriteAllBytes(Path.Combine(source, "default.xbe"), SyntheticXbe.BuildWithImages());
        }
        else
        {
            populate(source);
        }

        string iso = Path.Combine(work, name);
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, iso, fileTime: 0));
        return iso;
    }

    [Fact]
    public async Task ExplorerViewModel_OpensIso_ShowsTreeMetadataPreviewHashesAndCopyOut()
    {
        string work = CreateTempDir("gui_explorer_iso");
        string iso = CreateIso(work, "game.iso");
        byte[] expectedNested = File.ReadAllBytes(Path.Combine(work, "src_game.iso", "sub", "nested.bin"));

        using ExplorerViewModel vm = new();
        vm.SourcePath = iso;
        Assert.True(await vm.OpenImageAsync());
        Assert.True(vm.IsImageOpen);
        Assert.False(vm.IsBusy);
        Assert.Contains("Opened Iso", vm.Status, StringComparison.Ordinal);

        Assert.Contains("Format: Iso", vm.MetadataText, StringComparison.Ordinal);
        Assert.Contains("Volume: valid=yes", vm.MetadataText, StringComparison.Ordinal);
        Assert.Contains("Title: Synthetic XBE", vm.MetadataText, StringComparison.Ordinal);
        Assert.NotEmpty(vm.Tree);

        ExplorerTreeNode? readme = vm.FindNode("/readme.txt");
        Assert.NotNull(readme);
        Assert.False(readme.IsDirectory);
        Assert.Equal("readme.txt", readme.DisplayName);
        Assert.NotEmpty(readme.SizeText);
        Assert.NotNull(vm.FindNode("/sub"));
        Assert.NotNull(vm.FindNode("/sub/nested.bin"));

        Assert.True(vm.SelectPath("/readme.txt"));
        Assert.Same(readme, vm.SelectedNode);
        Assert.Equal("/readme.txt", vm.SelectedPath);
        Assert.Contains("File: /readme.txt", vm.SelectedDetails, StringComparison.Ordinal);
        Assert.Contains("Size: 23 bytes", vm.SelectedDetails, StringComparison.Ordinal);
        Assert.Contains("Bounded preview: first 23 of 23 bytes", vm.PreviewText, StringComparison.Ordinal);
        Assert.Contains("hello explorer preview", vm.PreviewText, StringComparison.Ordinal);

        Assert.True(vm.SelectPath("/default.xbe"));
        Assert.Contains("XBE: title=", vm.PreviewText, StringComparison.Ordinal);

        Assert.True(vm.SelectPath("/sub/nested.bin"));
        Assert.Contains("Bounded preview: first 4,096 of 6,000 bytes", vm.PreviewText, StringComparison.Ordinal);
        Assert.Contains("(hex preview truncated at 1024 bytes)", vm.PreviewText, StringComparison.Ordinal);

        vm.HashAlgorithm = "SHA256";
        string hashResult = await vm.HashSelectedCoreAsync();
        string expectedHash = Convert.ToHexString(SHA256.HashData(expectedNested));
        Assert.Equal($"SHA256 /sub/nested.bin: {expectedHash}", hashResult);

        vm.CopyDestination = Path.Combine(work, "copied.bin");
        Assert.True(await vm.CopyOutCoreAsync());
        Assert.Equal(expectedNested, File.ReadAllBytes(vm.CopyDestination));
        Assert.Contains("Copied /sub/nested.bin", vm.Status, StringComparison.Ordinal);

        string validation = await vm.ValidateImageCoreAsync();
        Assert.Contains("Validation: PASS", validation, StringComparison.Ordinal);
        Assert.Contains("files=", validation, StringComparison.Ordinal);

        string imageHash = await vm.ComputeImageHashCoreAsync();
        Assert.Contains("SHA-256:", imageHash, StringComparison.Ordinal);
        Assert.Contains("CRC32:", imageHash, StringComparison.Ordinal);
        Assert.Contains("SHA3-256:", imageHash, StringComparison.Ordinal);
        Assert.Contains("Bytes:", imageHash, StringComparison.Ordinal);

        vm.CloseImage();
        Assert.False(vm.IsImageOpen);
        Assert.Empty(vm.Tree);
        Assert.Null(vm.SelectedNode);
    }

    [Fact]
    public async Task ExplorerViewModel_OpensZarAndStfs_ThroughTheSameFactoryPath()
    {
        string work = CreateTempDir("gui_explorer_formats");
        string iso = CreateIso(work, "game.iso", source =>
        {
            File.WriteAllText(Path.Combine(source, "readme.txt"), "archive preview\n");
        });
        string zar = Path.Combine(work, "game.zar");
        Assert.True(XisoZarchive.CreateZar(iso, zar, quiet: true));

        using (ExplorerViewModel zarVm = new())
        {
            zarVm.SourcePath = zar;
            Assert.True(await zarVm.OpenImageAsync());
            Assert.Contains("Format: Zar", zarVm.MetadataText, StringComparison.Ordinal);
            Assert.NotNull(zarVm.FindNode("/readme.txt"));
            Assert.True(zarVm.SelectPath("/readme.txt"));
            Assert.Contains("archive preview", zarVm.PreviewText, StringComparison.Ordinal);
            string imageHash = await zarVm.ComputeImageHashCoreAsync();
            Assert.Contains("SHA-256:", imageHash, StringComparison.Ordinal);
        }

        string stfs = Path.Combine(work, "xbla-package");
        SyntheticStfsPackage.Create(stfs, [
            new SyntheticStfsFile("readme.txt", Encoding.UTF8.GetBytes("stfs preview\n")),
            new SyntheticStfsFile("data/payload.bin", new byte[5000]),
        ], extraDirectories: ["empty"], titleName: "Explorer STFS");

        using ExplorerViewModel stfsVm = new();
        stfsVm.SourcePath = stfs;
        Assert.True(await stfsVm.OpenImageAsync());
        Assert.Contains("Format: Stfs", stfsVm.MetadataText, StringComparison.Ordinal);
        Assert.Contains("Volume: none", stfsVm.MetadataText, StringComparison.Ordinal);
        Assert.Contains("Title: Explorer STFS", stfsVm.MetadataText, StringComparison.Ordinal);
        Assert.NotNull(stfsVm.FindNode("/readme.txt"));
        Assert.NotNull(stfsVm.FindNode("/data/payload.bin"));
        Assert.NotNull(stfsVm.FindNode("/empty"));

        Assert.True(stfsVm.SelectPath("/readme.txt"));
        Assert.Contains("stfs preview", stfsVm.PreviewText, StringComparison.Ordinal);
        Assert.True(stfsVm.SelectPath("/data/payload.bin"));
        Assert.Contains("Bounded preview: first 4,096 of 5,000 bytes", stfsVm.PreviewText, StringComparison.Ordinal);

        string stfsImageHash = await stfsVm.ComputeImageHashCoreAsync();
        Assert.Contains("unavailable", stfsImageHash, StringComparison.Ordinal);
        string fileHash = await stfsVm.HashSelectedCoreAsync();
        Assert.Contains("SHA256 /data/payload.bin:", fileHash, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplorerViewModel_MissingOrInvalidPath_ReportsCleanFailure()
    {
        string work = CreateTempDir("gui_explorer_missing");
        using ExplorerViewModel vm = new();
        vm.SourcePath = Path.Combine(work, "missing.iso");
        Assert.False(await vm.OpenImageAsync());
        Assert.False(vm.IsImageOpen);
        Assert.Contains("Open failed", vm.Status, StringComparison.Ordinal);
        Assert.Empty(vm.Tree);

        string garbage = Path.Combine(work, "garbage.iso");
        File.WriteAllBytes(garbage, new byte[1024]);
        vm.SourcePath = garbage;
        Assert.False(await vm.OpenImageAsync());
        Assert.Contains("Open failed", vm.Status, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplorerViewModel_FormattingAndAlgorithmHelpers()
    {
        Assert.Equal("0 B", ExplorerTreeNode.FormatBytes(0));
        Assert.Equal("1 KiB", ExplorerTreeNode.FormatBytes(1024));
        Assert.Equal("1.5 KiB", ExplorerTreeNode.FormatBytes(1536));
        Assert.Equal("2 MiB", ExplorerTreeNode.FormatBytes(2 * 1024 * 1024));

        string text = ExplorerViewModel.FormatPreview("/a.txt", "hello"u8, 5);
        Assert.Contains("Bounded preview: first 5 of 5 bytes", text, StringComparison.Ordinal);
        Assert.Contains("hello", text, StringComparison.Ordinal);

        byte[] binary = [0x00, 0x01, 0x41, 0x42];
        string hex = ExplorerViewModel.FormatPreview("/a.bin", binary, 10);
        Assert.Contains("00000000", hex, StringComparison.Ordinal);
        Assert.Contains("00 01 41 42", hex, StringComparison.Ordinal);

        Assert.Equal(HashAlgorithmName.SHA256, ExplorerViewModel.ParseHashAlgorithm("sha256"));
        Assert.Equal(HashAlgorithmName.MD5, ExplorerViewModel.ParseHashAlgorithm("md5"));
        Assert.Equal(HashAlgorithmName.SHA512, ExplorerViewModel.ParseHashAlgorithm("SHA512"));
        Assert.Throws<InvalidOperationException>(() => ExplorerViewModel.ParseHashAlgorithm("bogus"));
    }

    [Fact]
    public void NewPanels_CliCommands_BuildExpectedArgv()
    {
        Assert.Equal(["split", "--size", "half", "-o", "out", "-y", "a.iso"],
            CliCommands.Split("a.iso", "out", "half", overwrite: true));
        Assert.Equal(["join", "-o", "joined.iso", "-n", "a.1.iso"],
            CliCommands.Join("a.1.iso", "joined.iso", overwrite: false));
        Assert.Equal(
            [
                "--no-backup", "--allow-grow", "--dry-run", "--name-policy", "sanitize",
                "--symlink-mode", "reject", "--copy-in", "a.iso", "mods", "/mods"
            ],
            CliCommands.CopyIn("a.iso", "mods", "/mods", noBackup: true, allowGrow: true, dryRun: true,
                namePolicy: "sanitize", symlinkMode: "reject"));
        Assert.Equal(["verify-hashes", "--ignore-extra", "a.iso", "a.hash"],
            CliCommands.VerifyHashesSingle("a.iso", "a.hash", ignoreExtra: true));
        Assert.Equal(
            [
                "verify-hashes", "--batch", "dir", "--batch-recursive", "--output-name", "{name}.hash",
                "--skip-existing", "--continue-on-error", "--jobs", "4"
            ],
            CliCommands.VerifyHashesBatch("dir", recursive: true, outputName: "{name}.hash",
                skipExisting: true, continueOnError: true, jobs: 4));
        Assert.Equal(["verify-dat", "--recursive", "--jobs", "2", "--continue-on-error", "a.dat", "x.iso"],
            CliCommands.VerifyDat("a.dat", ["x.iso"], recursive: true, jobs: 2, continueOnError: true));
        Assert.Equal(
            [
                "disc-info", "--json", "--sectors", "s.txt", "--dmi", "D.bin", "--ss", "S.bin",
                "--skip-sectors", "16", "--export-sectors", "out.txt", "--export-ss", "out.ss",
                "--export-dmi", "out.dmi", "--dry-run", "--no-backup", "-y", "a.iso"
            ],
            CliCommands.DiscInfo("a.iso", sectors: "s.txt", dmi: "D.bin", ss: "S.bin", skipSectors: 16,
                json: true, exportSectors: "out.txt", exportSs: "out.ss", exportDmi: "out.dmi",
                dryRun: true, noBackup: true, overwrite: true));
        Assert.Equal(["--xbe-info", "a.iso", "/default.xbe"],
            CliCommands.XbeInfo("a.iso", "/default.xbe"));
        Assert.Equal(["--json", "--xbe-info", "default.xbe"],
            CliCommands.XbeInfo("default.xbe", json: true));
        Assert.Equal(["--json", "--xex-info", "a.iso", "/default.xex"],
            CliCommands.XexInfo("a.iso", "/default.xex", json: true));
    }

    [Fact]
    public void GuiPanelCliCommands_RoundTripSyntheticFixtures()
    {
        string work = CreateTempDir("gui_panels_cli");
        string xbe = Path.Combine(work, "default.xbe");
        File.WriteAllBytes(xbe, SyntheticXbe.BuildWithImages());
        string xex = Path.Combine(work, "default.xex");
        File.WriteAllBytes(xex, SyntheticXex.BuildWithXdbf("GUI XEX", "Pub", "Dev", "Action", "Desc"));
        string iso = CreateIso(work, "game.iso", source =>
        {
            File.WriteAllText(Path.Combine(source, "readme.txt"), "panel cli test\n");
            File.Copy(xbe, Path.Combine(source, "default.xbe"));
            File.Copy(xex, Path.Combine(source, "default.xex"));
        });

        using LogCapture capture = new();

        // Split / Join.
        string splitBase = Path.Combine(work, "split", "game");
        Directory.CreateDirectory(Path.GetDirectoryName(splitBase)!);
        Assert.Equal(0, Program.Main(CliCommands.Split(iso, splitBase, "64K", overwrite: true)));
        string firstPart = XisoSplitter.PartPath(splitBase, 0);
        Assert.True(File.Exists(firstPart));
        string joined = Path.Combine(work, "joined.iso");
        Assert.Equal(0, Program.Main(CliCommands.Join(firstPart, joined, overwrite: true)));
        Assert.Equal(File.ReadAllBytes(iso), File.ReadAllBytes(joined));

        // Copy-in.
        string host = Path.Combine(work, "copied.txt");
        File.WriteAllText(host, "copied via gui panel\n");
        Assert.Equal(0, Program.Main(CliCommands.CopyIn(iso, host, "/copied.txt", noBackup: true)));
        using (XisoImage image = XisoImage.Open(iso))
        {
            Assert.Equal("copied via gui panel\n", Encoding.UTF8.GetString(image.ReadFile("/copied.txt")));
        }

        // Verify hashes (single + batch).
        string verifyDir = Path.Combine(work, "verify");
        Directory.CreateDirectory(verifyDir);
        string verifyIso = Path.Combine(verifyDir, "game.iso");
        File.Copy(iso, verifyIso);
        string hashFile = Path.Combine(verifyDir, "game.hash");
        Assert.Equal(0, Program.Main(CliCommands.FileHashes([verifyIso], algorithm: "sha256",
            output: hashFile)));
        Assert.Equal(0, Program.Main(CliCommands.VerifyHashesSingle(verifyIso, hashFile)));
        Assert.Equal(0, Program.Main(CliCommands.VerifyHashesSingle(verifyIso, hashFile,
            ignoreExtra: true)));
        Assert.Equal(0, Program.Main(CliCommands.VerifyHashesBatch(verifyDir, recursive: false)));

        // Verify DAT.
        XisoImageHashResult hash = XisoImageHash.Compute(iso);
        string dat = Path.Combine(work, "game.dat");
        File.WriteAllText(dat,
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <datafile>
              <game name="GUI Panel Game">
                <rom name="{Path.GetFileName(iso)}" size="{hash.TotalBytes}" md5="{hash.Md5}" sha1="{hash.Sha1}" crc="{hash.Crc32}"/>
              </game>
            </datafile>
            """, Encoding.UTF8);
        Assert.Equal(0, Program.Main(CliCommands.VerifyDat(dat, [iso], jobs: 2)));

        // Disc info (text + JSON).
        Assert.Equal(0, Program.Main(CliCommands.DiscInfo(iso)));
        capture.Clear();
        Assert.Equal(0, Program.Main(CliCommands.DiscInfo(iso, json: true)));
        Assert.Contains("\"command\":\"disc-info\"", capture.Output, StringComparison.Ordinal);

        // XBE/XEX info for image entries and loose files.
        capture.Clear();
        Assert.Equal(0, Program.Main(CliCommands.XbeInfo(iso, "/default.xbe")));
        Assert.Contains("XBE info: /default.xbe", capture.Output, StringComparison.Ordinal);
        Assert.Equal(0, Program.Main(CliCommands.XbeInfo(xbe, json: true)));
        Assert.Contains("\"command\":\"xbe-info\"", capture.Output, StringComparison.Ordinal);

        capture.Clear();
        Assert.Equal(0, Program.Main(CliCommands.XexInfo(iso, "/default.xex")));
        Assert.Contains("XEX info: /default.xex", capture.Output, StringComparison.Ordinal);
        Assert.Contains("GUI XEX", capture.Output, StringComparison.Ordinal);
        Assert.Equal(0, Program.Main(CliCommands.XexInfo(xex, json: true)));
        Assert.Contains("\"command\":\"xex-info\"", capture.Output, StringComparison.Ordinal);
    }

    private sealed class LogCapture : IDisposable
    {
        private readonly TextWriter _origOut = Logger.Out;
        private readonly TextWriter _origErr = Logger.Error;
        private readonly bool _origQuiet = Logger.Quiet;
        private readonly bool _origRealQuiet = Logger.RealQuiet;
        private readonly StringWriter _out = new();
        private readonly StringWriter _err = new();

        internal LogCapture()
        {
            Logger.Out = _out;
            Logger.Error = _err;
            Logger.Quiet = false;
            Logger.RealQuiet = false;
        }

        internal string Output => _out.ToString() + _err;

        internal void Clear()
        {
            _out.GetStringBuilder().Clear();
            _err.GetStringBuilder().Clear();
        }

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
#endif
