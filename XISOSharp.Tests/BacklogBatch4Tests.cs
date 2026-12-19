using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XISOSharp.Cli;
using XISOSharp.Models;
using XISOSharp.TestDataGenerator;

namespace XISOSharp.Tests;

/// <summary>
/// ARC-03 DAT breadth, ARC-06 skeleton hash algorithms/progress/stream,
/// ARC-04 deep audit, and STF-01 STFS/GOD layout inspection.
/// </summary>
[Collection("Sequential")]
public sealed class BacklogBatch4Tests : IDisposable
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

    private (string Iso, string Source) CreateIso(string prefix, Action<string>? populate = null)
    {
        string work = CreateTempDir(prefix);
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        if (populate is null)
        {
            File.WriteAllText(Path.Combine(src, "readme.txt"), "batch4 fixture\n");
            File.WriteAllBytes(Path.Combine(src, "data.bin"),
                Enumerable.Range(0, 5000).Select(static i => (byte)(i * 19)).ToArray());
            Directory.CreateDirectory(Path.Combine(src, "sub"));
            File.WriteAllText(Path.Combine(src, "sub", "nested.txt"), "nested\n");
        }
        else
        {
            populate(src);
        }

        string isoDir = Path.Combine(work, "iso");
        Directory.CreateDirectory(isoDir);
        Assert.Equal(0, XisoWriter.CreateXiso(src, isoDir, null, null, out string? iso, "game.iso", null,
            fileTime: 0));
        Assert.NotNull(iso);
        return (iso, src);
    }

    private static string DatXml(string fileName, string md5, string sha1, string crc, long size) =>
        $"""
        <?xml version="1.0" encoding="utf-8"?>
        <datafile>
          <header><name>Test DAT</name></header>
          <game name="Test Game &amp; Friends">
            <rom name="{fileName}" size="{size}" md5="{md5}" sha1="{sha1}" crc="{crc}"/>
          </game>
        </datafile>
        """;

    [Fact]
    public void Dat_ParseText_HandlesNamespacesDiskFileAndEntities()
    {
        string md5 = new('a', 32);
        string sha1 = new('b', 40);
        string crc = "1234abcd";
        string xml = "<?xml version=\"1.0\"?>\r\n" +
                     "<datafile xmlns=\"http://example.invalid/dat\">\r\n" +
                     "  <game name=\"Game &amp; Co\">\r\n" +
                     $"    <disk name=\"disc.iso\" size=\"123\" md5=\"{md5}\" sha1=\"{sha1}\" crc=\"{crc}\"/>\r\n" +
                     "  </game>\r\n" +
                     "  <machine name=\"Machine\">\r\n" +
                     $"    <file name=\"file.bin\" size=\"456\" sha-1=\"{sha1}\"/>\r\n" +
                     "  </machine>\r\n" +
                     "  <software name=\"Software\">\r\n" +
                     $"    <rom name=\"sw.bin\" size=\"789\" crc=\"{crc}\"/>\r\n" +
                     "  </software>\r\n" +
                     "</datafile>\r\n";

        IReadOnlyList<DatRom> roms = XisoDat.ParseText(xml);

        Assert.Equal(3, roms.Count);
        Assert.Equal("Game & Co", roms[0].GameName);
        Assert.Equal("disc.iso", roms[0].Name);
        Assert.Equal(123, roms[0].Size);
        Assert.Equal(md5, roms[0].Md5);
        Assert.Equal(sha1, roms[0].Sha1);
        Assert.Equal(crc, roms[0].Crc);
        Assert.Equal("file.bin", roms[1].Name);
        Assert.Equal(sha1, roms[1].Sha1);
        Assert.Equal("sw.bin", roms[2].Name);
        Assert.Equal(crc, roms[2].Crc);

        // Stream overload accepts the same text with CRLF/LF and entities.
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(xml));
        Assert.Equal(3, XisoDat.Parse(stream, "inline.dat").Count);
    }

    [Fact]
    public void Dat_GzipAndZip_CompressedParsingAndVerification()
    {
        (string iso, _) = CreateIso("xiso_dat_zip");
        XisoImageHashResult image = XisoImageHash.Compute(iso);
        string xml = DatXml(Path.GetFileName(iso), image.Md5, image.Sha1, image.Crc32, image.TotalBytes);
        string work = CreateTempDir("xiso_dat_compressed");

        string gzPath = Path.Combine(work, "test.dat.gz");
        using (FileStream file = new(gzPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (GZipStream gzip = new(file, CompressionLevel.SmallestSize))
        {
            byte[] bytes = Encoding.UTF8.GetBytes(xml);
            gzip.Write(bytes);
        }

        string zipPath = Path.Combine(work, "test.zip");
        using (FileStream file = new(zipPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (ZipArchive zip = new(file, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = zip.CreateEntry("test.dat");
            using Stream entryStream = entry.Open();
            byte[] bytes = Encoding.UTF8.GetBytes(xml);
            entryStream.Write(bytes);
        }

        Assert.Single(XisoDat.Parse(gzPath));
        Assert.Single(XisoDat.Parse(zipPath));

        DatVerificationResult gzResult = XisoDat.Verify(gzPath, [iso]);
        DatVerificationResult zipResult = XisoDat.Verify(zipPath, [iso]);
        DatVerificationResult textResult = XisoDat.VerifyText(xml, "<text>", [iso]);
        Assert.True(gzResult.Passed);
        Assert.True(zipResult.Passed);
        Assert.True(textResult.Passed);
        Assert.Equal(DatMatchStatus.Verified, gzResult.Images[0].Status);
        Assert.Equal(image.Sha1, gzResult.Images[0].Sha1);

        using MemoryStream stream = new(Encoding.UTF8.GetBytes(xml));
        Assert.True(XisoDat.Verify(stream, "stream.dat", [iso]).Passed);
        IReadOnlyList<DatRom> parsed = XisoDat.ParseText(xml);
        Assert.True(XisoDat.Verify(parsed, "parsed", [iso]).Passed);
    }

    [Fact]
    public void Dat_DtdAndEntityExpansion_IsRejected()
    {
        string xml = """
            <?xml version="1.0"?>
            <!DOCTYPE datafile [<!ENTITY boom "expanded">]>
            <datafile>
              <game name="&boom;">
                <rom name="a.iso" size="1" crc="1234abcd"/>
              </game>
            </datafile>
            """;

        Assert.Throws<InvalidDataException>(() => XisoDat.ParseText(xml));
    }

    [Fact]
    public void Dat_ExpandImageInputs_Recursive_IsDeterministic()
    {
        string work = CreateTempDir("xiso_dat_expand");
        string sub = Path.Combine(work, "b");
        Directory.CreateDirectory(sub);
        string first = Path.Combine(work, "a.iso");
        string second = Path.Combine(sub, "c.xiso");
        string ignored = Path.Combine(work, "notes.txt");
        File.WriteAllBytes(first, []);
        File.WriteAllBytes(second, []);
        File.WriteAllBytes(ignored, []);

        Assert.Throws<ArgumentException>(() => XisoDat.ExpandImageInputs([work], recursive: false));
        IReadOnlyList<string> expanded = XisoDat.ExpandImageInputs([work], recursive: true);
        Assert.Equal([first, second], expanded);
    }

    [Fact]
    public void Cli_VerifyDat_RecursiveDirectory_ReportsJson()
    {
        (string iso, _) = CreateIso("xiso_dat_cli");
        XisoImageHashResult image = XisoImageHash.Compute(iso);
        string work = CreateTempDir("xiso_dat_cli_work");
        string dir = Path.Combine(work, "images");
        Directory.CreateDirectory(Path.Combine(dir, "nested"));
        File.Copy(iso, Path.Combine(dir, "nested", "game.iso"));
        File.WriteAllText(Path.Combine(dir, "notes.txt"), "ignored");
        string dat = Path.Combine(work, "test.dat");
        File.WriteAllText(dat, DatXml("nested/game.iso", image.Md5, image.Sha1, image.Crc32,
            image.TotalBytes));

        string output;
        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["verify-dat", dat, dir, "--recursive", "--json"]));
            output = capture.Output;
        }

        using JsonDocument document = JsonDocument.Parse(output.Trim());
        JsonElement root = document.RootElement;
        Assert.True(root.GetProperty("passed").GetBoolean());
        Assert.Equal(1, root.GetProperty("verified").GetInt32());
        Assert.Equal(1, root.GetProperty("images").GetInt32());
        Assert.Equal(Path.Combine(dir, "nested", "game.iso"),
            root.GetProperty("results")[0].GetProperty("image").GetString());
    }

    [Theory]
    [InlineData("sha256", 64)]
    [InlineData("md5", 32)]
    public async Task Skeleton_PetrifyAlgorithm_VerifiesAndAppliesRoundTrip(string algorithmName, int digestLength)
    {
        (string iso, string source) = CreateIso("xiso_skel_alg");
        HashAlgorithmName algorithm = string.Equals(algorithmName, "md5", StringComparison.Ordinal)
            ? HashAlgorithmName.MD5
            : HashAlgorithmName.SHA256;
        string work = CreateTempDir("xiso_skel_alg_work");
        string skeleton = Path.Combine(work, "game.skeleton.xiso");
        string hash = Path.Combine(work, "game.hash");
        ListProgress progress = new();

        Assert.True(XisoSkeleton.Petrify(iso, skeleton, hash, 0, null, quiet: true, CancellationToken.None,
            algorithm, progress));
        Assert.NotEmpty(progress.Events);
        Assert.Contains(progress.Events, e => e.Type == ProgressInfoType.FileAdded);
        Assert.Equal(ProgressInfoType.FinishedPacking, progress.Events[^1].Type);

        string firstDigest = File.ReadLines(hash).First().Split(' ')[0];
        Assert.Equal(digestLength, firstDigest.Length);

        // VerifyHashes auto-detects the algorithm from the digest length.
        HashVerificationResult verified = XisoSkeleton.VerifyHashes(iso, hash, CancellationToken.None,
            new ListProgress());
        Assert.True(verified.Passed);

        // Apply verifies the non-SHA1 sidecar and reproduces the image.
        string applied = Path.Combine(work, "applied.iso");
        Assert.True(XisoSkeleton.Apply(skeleton, source, applied, hash, CancellationToken.None, false,
            SymlinkMode.Follow, new ListProgress()) > 0);
        Assert.Equal(File.ReadAllBytes(iso), File.ReadAllBytes(applied));

        // Async wrapper works too.
        string asyncSkeleton = Path.Combine(work, "async.skeleton.xiso");
        string asyncHash = Path.Combine(work, "async.hash");
        Assert.True(await XisoSkeleton.PetrifyAsync(iso, asyncSkeleton, asyncHash, quiet: true,
            hashAlgorithm: algorithm));
        Assert.Equal(File.ReadAllBytes(skeleton), File.ReadAllBytes(asyncSkeleton));
    }

    [Fact]
    public void Skeleton_StreamPetrify_MatchesPathOutput()
    {
        (string iso, _) = CreateIso("xiso_skel_stream");
        string work = CreateTempDir("xiso_skel_stream_work");
        string skeletonPath = Path.Combine(work, "path.skeleton.xiso");
        string hashPath = Path.Combine(work, "path.hash");
        Assert.True(XisoSkeleton.Petrify(iso, skeletonPath, hashPath, 0, null, true, CancellationToken.None,
            HashAlgorithmName.SHA256, progress: null));

        using FileStream input = new(iso, FileMode.Open, FileAccess.Read, FileShare.Read);
        using MemoryStream skeletonStream = new();
        using StringWriter hashWriter = new();
        ListProgress progress = new();
        Assert.True(XisoSkeleton.Petrify(input, skeletonStream, hashWriter, quiet: true,
            hashAlgorithm: HashAlgorithmName.SHA256, progress: progress));
        Assert.Equal(File.ReadAllBytes(skeletonPath), skeletonStream.ToArray());
        Assert.Equal(File.ReadAllText(hashPath), hashWriter.ToString());
        Assert.Contains(progress.Events, e => e.Type == ProgressInfoType.FileProgress);
    }

    [Fact]
    public void Cli_PetrifyAlgorithm_EmitsSelectedDigest()
    {
        (string iso, _) = CreateIso("xiso_cli_petrify_alg");
        string work = CreateTempDir("xiso_cli_petrify_work");
        string skeleton = Path.Combine(work, "cli.skeleton.xiso");
        string hash = Path.Combine(work, "cli.hash");

        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["--petrify", "--petrify-hash", "sha256", "-o", skeleton, "-y", iso]));
            _ = capture.Output;
        }

        Assert.True(File.Exists(skeleton));
        string expectedHash = Path.Combine(Path.GetDirectoryName(iso) ?? "", Path.GetFileNameWithoutExtension(iso) + ".hash");
        Assert.True(File.Exists(expectedHash));
        Assert.Equal(64, File.ReadLines(expectedHash).First().Split(' ')[0].Length);
        _ = hash;
    }

    [Fact]
    public void AuditDeep_VerifiesHashesProgressAndDetectsTruncation()
    {
        (string iso, string source) = CreateIso("xiso_audit_deep");
        ListProgress progress = new();
        AuditResult result = XisoReader.AuditXiso(iso, new XisoAuditOptions
        {
            RequireOptimizedTag = false,
            VerifyData = true,
            HashAlgorithm = HashAlgorithmName.SHA256,
            Progress = progress,
        });

        Assert.True(result.IsValid, string.Join("; ", result.Issues));
        Assert.True(result.DataVerified);
        long expectedBytes = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Sum(static f => new FileInfo(f).Length);
        Assert.Equal(expectedBytes, result.BytesChecked);
        Assert.NotNull(result.FileHashes);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(source, "readme.txt"))))
                .ToLowerInvariant(),
            result.FileHashes["/readme.txt"]);
        Assert.Contains(progress.Events, e => e.Type == ProgressInfoType.FileAdded);
        Assert.Equal(ProgressInfoType.FinishedPacking, progress.Events[^1].Type);

        // Cancellation is honored.
        using CancellationTokenSource cts = new();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => XisoReader.AuditXiso(iso, new XisoAuditOptions
        {
            RequireOptimizedTag = false,
            VerifyData = true,
            CancellationToken = cts.Token,
        }));

        // CLI deep audit prints data verification and hashes.
        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["-V", "--deep", iso]));
            Assert.Contains("Data verified:  yes", capture.Output, StringComparison.Ordinal);
            Assert.Contains("/readme.txt", capture.Output, StringComparison.Ordinal);
        }

        // Truncate the image partway through one file extent and verify the
        // deep pass reports the short read.
        SectorLayout layout = XisoReader.GetSectorLayout(iso);
        FileSectorExtent fileExtent = layout.Entries
            .Where(static e => !e.IsDirectory && e.FileSize > 100)
            .OrderByDescending(static e => e.StartSector)
            .First();
        string truncated = Path.Combine(CreateTempDir("xiso_audit_trunc"), "truncated.iso");
        File.Copy(iso, truncated);
        using (FileStream fs = new(truncated, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            long cut = ((long)fileExtent.StartSector * Constants.SectorSize) +
                       (layout.Volume.DiscLseek) + 16;
            fs.SetLength(cut);
        }

        AuditResult damaged = XisoReader.AuditXiso(truncated, new XisoAuditOptions
        {
            RequireOptimizedTag = false,
            VerifyData = true,
        });
        Assert.False(damaged.IsValid);
        Assert.Contains(damaged.Issues, static issue =>
            issue.Contains("truncated", StringComparison.OrdinalIgnoreCase) ||
            issue.Contains("exceeds file length", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void StfsInfo_AndGodInfo_ExposeLayoutAndValidation()
    {
        string work = CreateTempDir("xiso_stfs_god_info");
        string package = Path.Combine(work, "xblig-package");
        byte[] payload = Encoding.UTF8.GetBytes("payload for stfs-info");
        SyntheticStfsPackage.Create(package, [
            new SyntheticStfsFile("default.xex", SyntheticXex.BuildWithXdbf()),
            new SyntheticStfsFile("data/payload.bin", payload),
        ], xblig: true, titleName: "Batch4 Package");

        string output;
        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["stfs-info", package, "--validate", "--json"]));
            output = capture.Output;
        }

        using (JsonDocument document = JsonDocument.Parse(output.Trim()))
        {
            JsonElement root = document.RootElement;
            Assert.Equal("stfs-info", root.GetProperty("command").GetString());
            Assert.Equal("xblig", root.GetProperty("kind").GetString());
            Assert.Equal("Batch4 Package", root.GetProperty("titleName").GetString());
            Assert.Equal(2, root.GetProperty("fileCount").GetInt32());
            Assert.True(root.GetProperty("packageLength").GetInt64() > 0);
            Assert.True(root.GetProperty("validation").GetProperty("isValid").GetBoolean());
        }

        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["stfs-info", package]));
            Assert.Contains("STFS package:", capture.Output, StringComparison.Ordinal);
            Assert.Contains("Total file size:", capture.Output, StringComparison.Ordinal);
        }

        (string iso, _) = CreateIso("xiso_god_info");
        string god = Path.Combine(work, "4D5307E6");
        SyntheticGodContainer.CreateFromIso(iso, god, "Batch4 GOD");

        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["god-info", god, "--json"]));
            output = capture.Output;
        }

        using (JsonDocument document = JsonDocument.Parse(output.Trim()))
        {
            JsonElement root = document.RootElement;
            Assert.Equal("god-info", root.GetProperty("command").GetString());
            Assert.Equal(god, root.GetProperty("headerPath").GetString());
            Assert.True(root.GetProperty("dataFileCount").GetUInt32() > 0);
            Assert.True(root.GetProperty("parts").GetArrayLength() > 0);
            Assert.Equal("Batch4 GOD", root.GetProperty("title").GetProperty("titleName").GetString());
        }

        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["god-info", god]));
            Assert.Contains("GOD header:", capture.Output, StringComparison.Ordinal);
            Assert.Contains("Data directory:", capture.Output, StringComparison.Ordinal);
        }
    }

    private sealed class ListProgress : IProgress<ProgressInfo>
    {
        internal List<ProgressInfo> Events { get; } = [];

        public void Report(ProgressInfo value) => Events.Add(value);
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
