using XISOSharp.Cli;
using XISOSharp.Models;

namespace XISOSharp.Tests;

/// <summary>
/// ARC-01 playable rebuild, ARC-02 sectors.txt export, FMT-08 ZAR removeUpdate
/// filtering, and API-06 typed detection/Try-lookup diagnostics.
/// </summary>
[Collection("Sequential")]
public sealed class BacklogBatch3Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        Logger.RemoveSystemUpdate = false;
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

    [Fact]
    public void Rebuild_PlayableMissingVideo_CopiesGamePartitionAndWarns()
    {
        string work = CreateTempDir("xiso_playable");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "hello");
        string isoDir = Path.Combine(work, "iso");
        Directory.CreateDirectory(isoDir);
        Assert.Equal(0, XisoWriter.CreateXiso(src, isoDir, null, null, out string? iso, "game.iso", null,
            fileTime: 0));
        Assert.NotNull(iso);
        string outPath = Path.Combine(work, "playable.iso");

        string log;
        bool ok;
        using (Capture capture = new())
        {
            ok = XisoRedump.RebuildPlayable(iso, null, null, null, outPath);
            log = capture.Output;
        }

        Assert.True(ok);
        Assert.Equal(File.ReadAllBytes(iso), File.ReadAllBytes(outPath));
        Assert.Contains("not a Redump-shaped image", log, StringComparison.Ordinal);
    }

    [Fact]
    public void Rebuild_StrictMissingFiller_RefusesTrimmedXiso()
    {
        string work = CreateTempDir("xiso_strict_rebuild");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "hello");
        string isoDir = Path.Combine(work, "iso");
        Directory.CreateDirectory(isoDir);
        Assert.Equal(0, XisoWriter.CreateXiso(src, isoDir, null, null, out string? iso, "game.iso", null,
            fileTime: 0));
        Assert.NotNull(iso);
        // Smallest valid video partition size (XGD2 Wave 0) so the strict path
        // reaches the trimmed-XISO guard without fabricating a huge file.
        string video = Path.Combine(work, "game.video.iso");
        using (FileStream fs = new(video, FileMode.Create, FileAccess.Write, FileShare.None))
            fs.SetLength(XgdTables.VideoLength[2]);
        string outPath = Path.Combine(work, "out.iso");

        string log;
        bool ok;
        using (Capture capture = new())
        {
            ok = XisoRedump.RebuildRedump(iso, video, null, null, outPath, quiet: false);
            log = capture.Output;
        }

        Assert.False(ok);
        Assert.False(File.Exists(outPath));
        Assert.Contains("Strict archival rebuild requires filler", log, StringComparison.Ordinal);
    }

    [Fact]
    public void SecuritySector_ToSectorsTxt_ExportsRanges()
    {
        byte[] ss = CreateXgd2Ss();
        SecuritySectorInfo info = XisoSecuritySector.Parse(ss);
        string text = info.ToSectorsTxt();
        Assert.NotEmpty(text);
        foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split('-');
            Assert.Equal(2, parts.Length);
            Assert.Equal(4095, int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) -
                                int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void Zar_RemoveUpdate_FilterListExtractHashChecksumAndConvert()
    {
        string work = CreateTempDir("xiso_zar_filter");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(src, "$SystemUpdate"));
        Directory.CreateDirectory(Path.Combine(src, "sub"));
        File.WriteAllText(Path.Combine(src, "$SystemUpdate", "upd.bin"), "update");
        File.WriteAllText(Path.Combine(src, "sub", "keep.txt"), "keep");
        string isoDir = Path.Combine(work, "iso");
        Directory.CreateDirectory(isoDir);
        Assert.Equal(0, XisoWriter.CreateXiso(src, isoDir, null, null, out string? iso, "game.iso", null,
            fileTime: 0));
        Assert.NotNull(iso);
        string zar = Path.Combine(work, "game.zar");
        Assert.True(XisoZarchive.CreateZar(iso, zar, quiet: true));

        Assert.Contains(XisoZarchive.ListZar(zar),
            e => string.Equals(e.Path, "/$SystemUpdate", StringComparison.Ordinal));
        IReadOnlyList<ZarEntry> filtered = XisoZarchive.ListZar(zar, removeUpdate: true);
        Assert.DoesNotContain(filtered, e => e.Path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(filtered, e => string.Equals(e.Path, "/sub/keep.txt", StringComparison.Ordinal));

        Assert.NotNull(XisoZarchive.ComputeFileHash(zar, "/$SystemUpdate/upd.bin",
            System.Security.Cryptography.HashAlgorithmName.SHA256));
        Assert.Null(XisoZarchive.ComputeFileHash(zar, "/$SystemUpdate/upd.bin",
            System.Security.Cryptography.HashAlgorithmName.SHA256, removeUpdate: true));

        string extractDir = Path.Combine(work, "extract");
        Assert.Equal(0, XisoZarchive.ExtractZar(zar, extractDir, skipExisting: false, removeUpdate: true));
        Assert.False(Directory.Exists(Path.Combine(extractDir, "$SystemUpdate")));
        Assert.True(File.Exists(Path.Combine(extractDir, "sub", "keep.txt")));

        string converted = Path.Combine(work, "converted.iso");
        Assert.Equal(0, XisoZarchive.ConvertZarToIso(zar, converted, overwrite: false, removeUpdate: true));
        Assert.DoesNotContain(XisoReader.ListDirectoryFlat(converted),
            e => e.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));

        // Tree checksum with the filter must match an ISO created with the
        // same create-time exclusion.
        Logger.RemoveSystemUpdate = true;
        string filteredIsoDir = Path.Combine(work, "filtered-iso");
        Directory.CreateDirectory(filteredIsoDir);
        Assert.Equal(0, XisoWriter.CreateXiso(src, filteredIsoDir, null, null,
            out string? filteredIso, "game.iso", null, fileTime: 0));
        Logger.RemoveSystemUpdate = false;
        Assert.NotNull(filteredIso);
        Assert.Equal(
            XisoChecksum.ComputeImageChecksum(filteredIso),
            XisoChecksum.ComputeZarChecksum(zar, removeUpdate: true));
    }

    [Fact]
    public void Cli_PlayableRebuild_And_SsSectorsOut()
    {
        string work = CreateTempDir("xiso_cli_batch3");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "hello");
        string isoDir = Path.Combine(work, "iso");
        Directory.CreateDirectory(isoDir);
        Assert.Equal(0, XisoWriter.CreateXiso(src, isoDir, null, null, out string? iso, "game.iso", null,
            fileTime: 0));
        Assert.NotNull(iso);
        string outPath = Path.Combine(work, "playable.iso");

        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["rebuild", iso, "-o", outPath, "--playable", "-y"]));
            Assert.Contains("not Redump-verified", capture.Output, StringComparison.Ordinal);
        }

        Assert.True(File.Exists(outPath));

        string ssPath = Path.Combine(work, "SS.bin");
        File.WriteAllBytes(ssPath, CreateXgd2Ss());
        string sectorsOut = Path.Combine(work, "sectors.txt");
        Assert.Equal(0, Program.Main(["ss-info", ssPath, "--sectors-out", sectorsOut]));
        string text = File.ReadAllText(sectorsOut);
        Assert.Contains("305584-309679", text, StringComparison.Ordinal);
    }

    [Fact]
    public void DetectionDiagnostics_AndTryLookups_ReportTypedReasons()
    {
        string work = CreateTempDir("xiso_detect_diag");
        Assert.False(XisoImageSource.TryDetect("", out _, out XisoDetectionFailure empty));
        Assert.Equal(XisoDetectionFailure.EmptyPath, empty);

        string missing = Path.Combine(work, "missing.iso");
        Assert.False(XisoImageSource.TryDetect(missing, out _, out XisoDetectionFailure missingFailure));
        Assert.Equal(XisoDetectionFailure.MissingPath, missingFailure);
        XisoDetectionDiagnostic diagnostic = XisoImageSource.Detect(missing);
        Assert.False(diagnostic.Success);
        Assert.Equal(XisoDetectionFailure.MissingPath, diagnostic.Failure);

        string emptyCso = Path.Combine(work, "empty.cso");
        File.WriteAllBytes(emptyCso, []);
        Assert.False(XisoImageSource.TryDetect(emptyCso, out _, out XisoDetectionFailure emptyCsoFailure));
        Assert.Equal(XisoDetectionFailure.TruncatedHeader, emptyCsoFailure);

        string badCso = Path.Combine(work, "bad.cso");
        File.WriteAllBytes(badCso, new byte[64]);
        Assert.False(XisoImageSource.TryDetect(badCso, out _, out XisoDetectionFailure badCsoFailure));
        Assert.Equal(XisoDetectionFailure.InvalidMagic, badCsoFailure);

        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(src, "sub"));
        File.WriteAllText(Path.Combine(src, "a.txt"), "hello");
        string isoDir = Path.Combine(work, "iso");
        Directory.CreateDirectory(isoDir);
        Assert.Equal(0, XisoWriter.CreateXiso(src, isoDir, null, null, out string? iso, "game.iso", null,
            fileTime: 0));
        Assert.NotNull(iso);

        Assert.True(XisoReader.TryGetEntryInfo(iso, "/a.txt", out EntryInfo? entry));
        Assert.NotNull(entry);
        Assert.False(XisoReader.TryGetEntryInfo(iso, "/missing.txt", out EntryInfo? noneEntry));
        Assert.Null(noneEntry);

        using XisoImage image = XisoImage.Open(iso);
        Assert.True(image.TryGetNode("/a.txt", out ExplorerNode? node));
        Assert.NotNull(node);
        Assert.False(image.TryGetNode("/missing.txt", out ExplorerNode? missingNode));
        Assert.Null(missingNode);
        Assert.True(image.TryOpenReadStream("/a.txt", out Stream? stream));
        stream!.Dispose();
        Assert.False(image.TryOpenReadStream("/missing.txt", out Stream? noStream));
        Assert.Null(noStream);
        Assert.False(image.TryOpenReadStream("/sub", out Stream? dirStream));
        Assert.Null(dirStream);
    }

    private static byte[] CreateXgd2Ss()
    {
        // Minimal valid XGD2 SS with one 4096-sector range table entry.
        byte[] ss = new byte[2048];
        ss[13] = 0x20;
        ss[14] = 0x33;
        ss[15] = 0x9F;
        ss[0x660] = 1;
        // PSN range 305584..309679 (4096 sectors).
        ss[0x661 + 3] = 0x04;
        ss[0x661 + 4] = 0xA9;
        ss[0x661 + 5] = 0xB0;
        ss[0x661 + 6] = 0x04;
        ss[0x661 + 7] = 0xB9;
        ss[0x661 + 8] = 0xAF;
        ss.AsSpan(0x661, 0xCF).CopyTo(ss.AsSpan(0x730));
        return ss;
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
