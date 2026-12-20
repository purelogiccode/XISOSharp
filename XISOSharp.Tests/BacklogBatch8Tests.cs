using System.Text;
using XISOSharp.Cli;
using XISOSharp.Models;

namespace XISOSharp.Tests;

/// <summary>
/// FMT-07 charset/create-time name policies and FMT-08 ZArchive polish.
/// </summary>
[Collection("Sequential")]
public sealed class BacklogBatch8Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly bool _savedRemoveUpdate;

    public BacklogBatch8Tests()
    {
        _savedRemoveUpdate = Logger.RemoveSystemUpdate;
        Logger.Quiet = false;
        Logger.RealQuiet = false;
        Logger.Warned = false;
    }

    public void Dispose()
    {
        Logger.RemoveSystemUpdate = _savedRemoveUpdate;
        Logger.Quiet = false;
        Logger.RealQuiet = false;
        Logger.Warned = false;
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

    private string CreateIso(string source, ulong? fileTime = 0)
    {
        string outDir = CreateTempDir("xiso_batch8_iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, Path.Combine(outDir, "game.iso"), fileTime: fileTime));
        return Path.Combine(outDir, "game.iso");
    }

    private static void AssertSameTree(string dirA, string dirB)
    {
        string[] filesA = Directory.GetFiles(dirA, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(dirA, p)).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        string[] filesB = Directory.GetFiles(dirB, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(dirB, p)).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        Assert.Equal(filesA, filesB);
        foreach (string rel in filesA)
            Assert.Equal(File.ReadAllBytes(Path.Combine(dirA, rel)), File.ReadAllBytes(Path.Combine(dirB, rel)));
    }

    [Fact]
    public void Cp1252AndLatin1_MappingCoversExtendedBytes()
    {
        byte[] raw = new byte[32];
        for (int i = 0; i < raw.Length; i++)
            raw[i] = (byte)(0x80 + i);

        string latin1 = XisoNameRules.DecodeLatin1(raw);
        Assert.Equal('\u0080', latin1[0]);
        Assert.Equal('\u009F', latin1[^1]);
        Assert.Equal(raw, XisoNameRules.EncodeLatin1(latin1));

        string cp1252 = XisoNameRules.DecodeCp1252(raw);
        Assert.Equal('\u20AC', cp1252[0]); // 0x80 euro
        Assert.Equal('\u201A', cp1252[2]); // 0x82 single low quote
        Assert.Equal('\u201C', cp1252[0x13]);
        Assert.Equal('\u201D', cp1252[0x14]);
        Assert.Equal('\u2122', cp1252[0x19]);
        Assert.Equal('\u0178', cp1252[0x1F]);
        Assert.Equal('\u0081', cp1252[1]); // undefined CP1252 slot preserved
        Assert.Equal(raw, XisoNameRules.EncodeCp1252(cp1252));

        Assert.Equal([0x80], XisoNameRules.EncodeCp1252("\u20AC"));
        Assert.Throws<ArgumentException>(() => XisoNameRules.EncodeCp1252("\u4E00"));
        Assert.Throws<ArgumentException>(() => XisoNameRules.EncodeLatin1("\u20AC"));
    }

    [Fact]
    public void Writer_NamePolicySanitizeAndAutoRename_HandleUnicodeLongAndCollisions()
    {
        string work = CreateTempDir("xiso_batch8_names");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "日本語.txt"), "unicode");
        string longName = new string('a', 60) + ".txt";
        File.WriteAllText(Path.Combine(source, longName), "long");
        File.WriteAllText(Path.Combine(source, "ok.txt"), "ok");

        string sanitizedIso = Path.Combine(work, "sanitized.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, sanitizedIso, CreateNamePolicy.Sanitize));
        IReadOnlyList<string> names = XisoReader.ListDirectoryFlat(sanitizedIso);
        Assert.Contains("___.txt", names, StringComparer.Ordinal);
        Assert.Contains(names, n => n.Length <= XisoNameRules.MaxComponentLength && n.EndsWith(".txt", StringComparison.Ordinal));
        Assert.Contains("ok.txt", names, StringComparer.Ordinal);

        string collisionSource = Path.Combine(work, "collision");
        Directory.CreateDirectory(collisionSource);
        string prefix = new string('x', 50);
        File.WriteAllText(Path.Combine(collisionSource, prefix + "A.txt"), "first");
        File.WriteAllText(Path.Combine(collisionSource, prefix + "B.txt"), "second");

        string collisionIso = Path.Combine(work, "collision.iso");
        InvalidDataException collision = Assert.Throws<InvalidDataException>(() =>
            XisoWriter.PackFromDirectory(collisionSource, collisionIso, CreateNamePolicy.Sanitize));
        Assert.Contains("collides", collision.Message, StringComparison.OrdinalIgnoreCase);

        string renamedIso = Path.Combine(work, "renamed.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(collisionSource, renamedIso, CreateNamePolicy.AutoRename));
        IReadOnlyList<string> renamed = XisoReader.ListDirectoryFlat(renamedIso);
        Assert.Equal(2, renamed.Count);
        Assert.All(renamed, name => Assert.True(name.Length <= XisoNameRules.MaxComponentLength));
        Assert.NotEqual(renamed[0], renamed[1], StringComparer.OrdinalIgnoreCase);

        string extracted = Path.Combine(work, "renamed_out");
        Assert.Equal(0, XisoReader.Extract(renamedIso, extracted, llCompat: false));
        string[] contents = Directory.GetFiles(extracted).Select(File.ReadAllText)
            .OrderBy(static s => s, StringComparer.Ordinal).ToArray();
        Assert.Equal(["first", "second"], contents);
    }

    [Fact]
    public void Cli_NamePolicy_CreatePackAndCopyIn_AreAcceptedAndStrictConflicts()
    {
        string work = CreateTempDir("xiso_batch8_cli");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "日本語.txt"), "hello");

        string cliIso = Path.Combine(work, "cli.iso");
        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["-c", source, cliIso, "--name-policy", "sanitize"]));
            Assert.Contains("sanitized", capture.Output, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("___.txt", XisoReader.ListDirectoryFlat(cliIso), StringComparer.Ordinal);

        string packIso = Path.Combine(work, "pack.iso");
        Assert.Equal(0, Program.Main(["--pack", source, packIso, "--name-policy", "auto-rename"]));
        Assert.Contains("___.txt", XisoReader.ListDirectoryFlat(packIso), StringComparer.Ordinal);

        using (Capture capture = new())
        {
            Assert.Equal(1, Program.Main(["-c", source, Path.Combine(work, "bad.iso"),
                "--strict-names", "--name-policy", "sanitize"]));
            Assert.Contains("cannot be combined", capture.Output, StringComparison.OrdinalIgnoreCase);
        }

        string hostDir = Path.Combine(work, "host");
        Directory.CreateDirectory(hostDir);
        File.WriteAllText(Path.Combine(hostDir, "ファイル.txt"), "copy");
        string copyIso = Path.Combine(work, "copy.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(CreateTempDir("xiso_batch8_empty"), copyIso, fileTime: 0));
        Assert.Equal(0, Program.Main(["--name-policy", "sanitize", "--copy-in", copyIso, hostDir, "/"]));
        Assert.Contains("____.txt", XisoReader.ListDirectoryFlat(copyIso), StringComparer.Ordinal);
    }

    [Fact]
    public void Patcher_NamePolicyAutoRename_AvoidsHostAndExistingCollisions()
    {
        string work = CreateTempDir("xiso_batch8_patch");
        string baseSource = Path.Combine(work, "base");
        Directory.CreateDirectory(baseSource);
        File.WriteAllText(Path.Combine(baseSource, "existing.txt"), "old");
        string iso = CreateIso(baseSource);

        string host = Path.Combine(work, "host");
        Directory.CreateDirectory(host);
        string longName = new string('z', 45) + ".txt";
        File.WriteAllText(Path.Combine(host, "日本語.txt"), "one");
        File.WriteAllText(Path.Combine(host, longName), "two");
        File.WriteAllText(Path.Combine(host, "existing.txt"), "replaced");

        XisoPatcher.CopyIntoImage(iso, host, "/", new XisoPatchOptions
        {
            CreateBackup = false,
            NamePolicy = CreateNamePolicy.AutoRename,
        });

        IReadOnlyList<string> names = XisoReader.ListDirectoryFlat(iso);
        Assert.Contains("existing.txt", names, StringComparer.Ordinal);
        Assert.Contains("___.txt", names, StringComparer.Ordinal);
        Assert.Contains(names, n => n.Length <= XisoNameRules.MaxComponentLength && n.EndsWith(".txt", StringComparison.Ordinal));
        Assert.Equal("replaced", ReadEntry(iso, "/existing.txt"));
        AuditResult audit = XisoReader.AuditXiso(iso, new XisoAuditOptions
        {
            RequireOptimizedTag = false,
            VerifyData = true,
        });
        Assert.True(audit.IsValid, string.Join("; ", audit.Issues));
    }

    private static string ReadEntry(string iso, string path)
    {
        byte[] buffer = new byte[1024];
        int read = XisoReader.ReadFileBytes(iso, path, buffer, 0);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    private string CreateNestedUpdateIso(string work)
    {
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(source, "$SystemUpdate"));
        Directory.CreateDirectory(Path.Combine(source, "sub", "$SystemUpdate"));
        File.WriteAllText(Path.Combine(source, "$SystemUpdate", "root-upd.bin"), "root update");
        File.WriteAllText(Path.Combine(source, "sub", "$SystemUpdate", "nested-upd.bin"), "nested update");
        File.WriteAllText(Path.Combine(source, "sub", "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(source, "root.txt"), "root");
        return CreateIso(source);
    }

    [Fact]
    public void Zar_RemoveUpdate_FiltersNestedSystemUpdateEverywhere()
    {
        string work = CreateTempDir("xiso_batch8_zar_update");
        string iso = CreateNestedUpdateIso(work);
        string zar = Path.Combine(work, "full.zar");
        Assert.True(XisoZarchive.CreateZar(iso, zar, quiet: true));
        Assert.Contains(XisoZarchive.ListZar(zar),
            e => e.Path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));

        IReadOnlyList<ZarEntry> entries = XisoZarchive.ListZar(zar, removeUpdate: true);
        Assert.DoesNotContain(entries, e => e.Path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => string.Equals(e.Path, "/sub/keep.txt", StringComparison.Ordinal));
        Assert.Contains(entries, e => string.Equals(e.Path, "/root.txt", StringComparison.Ordinal));

        Assert.Null(XisoZarchive.ComputeFileHash(zar, "/sub/$SystemUpdate/nested-upd.bin",
            System.Security.Cryptography.HashAlgorithmName.SHA256, removeUpdate: true));
        Assert.NotNull(XisoZarchive.ComputeFileHash(zar, "/sub/$SystemUpdate/nested-upd.bin",
            System.Security.Cryptography.HashAlgorithmName.SHA256));

        string extracted = Path.Combine(work, "extract");
        Assert.Equal(0, XisoZarchive.ExtractZar(zar, extracted, skipExisting: false, removeUpdate: true));
        Assert.True(File.Exists(Path.Combine(extracted, "sub", "keep.txt")));
        Assert.False(Directory.Exists(Path.Combine(extracted, "$SystemUpdate")));
        Assert.False(Directory.Exists(Path.Combine(extracted, "sub", "$SystemUpdate")));

        string converted = Path.Combine(work, "filtered.iso");
        Assert.Equal(0, XisoZarchive.ConvertZarToIso(zar, converted, overwrite: true, removeUpdate: true));
        Assert.DoesNotContain(XisoReader.ListDirectoryFlat(converted),
            p => p.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(XisoReader.ListDirectoryFlat(converted, "/sub"),
            static p => string.Equals(p, "keep.txt", StringComparison.Ordinal));
    }

    [Fact]
    public void Zar_CreateRemovesNestedSystemUpdate()
    {
        string work = CreateTempDir("xiso_batch8_zar_create_update");
        string iso = CreateNestedUpdateIso(work);
        string zar = Path.Combine(work, "filtered-create.zar");
        Assert.True(XisoZarchive.CreateZar(iso, zar, removeUpdate: true, quiet: true));
        IReadOnlyList<ZarEntry> entries = XisoZarchive.ListZar(zar);
        Assert.DoesNotContain(entries, e => e.Path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => string.Equals(e.Path, "/sub/keep.txt", StringComparison.Ordinal));
        Assert.Contains(entries, e => string.Equals(e.Path, "/root.txt", StringComparison.Ordinal));
    }

    [Fact]
    public void Zar_ExtractJobs_ProgressCancellationAndSkipExisting()
    {
        string work = CreateTempDir("xiso_batch8_zar_jobs");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        for (int i = 0; i < 6; i++)
            File.WriteAllBytes(Path.Combine(source, $"f{i}.bin"), Enumerable.Repeat((byte)i, 40_000 + i * 100).ToArray());
        File.WriteAllText(Path.Combine(source, "sub", "nested.txt"), "nested");
        string iso = CreateIso(source);
        string zar = Path.Combine(work, "game.zar");
        Assert.True(XisoZarchive.CreateZar(iso, zar, quiet: true));

        string sequential = Path.Combine(work, "seq");
        string parallel = Path.Combine(work, "par");
        List<ProgressInfo> events = [];
        ZProgress progress = new(events);
        Assert.Equal(0, XisoZarchive.ExtractZar(zar, sequential, progress: progress));
        Assert.Equal(0, XisoZarchive.ExtractZar(zar, parallel, jobs: 4));
        AssertSameTree(sequential, parallel);
        Assert.NotEmpty(events);
        Assert.Contains(events, static e => e.Type == ProgressInfoType.FileProgress);
        Assert.Contains(events, static e => e.Type == ProgressInfoType.FileAdded);

        // Skip-existing only skips complete same-size files; a torn file is rewritten.
        string torn = Path.Combine(parallel, "f0.bin");
        using (FileStream fs = new(torn, FileMode.Open, FileAccess.Write, FileShare.None))
            fs.SetLength(10);
        Assert.Equal(0, XisoZarchive.ExtractZar(zar, parallel, skipExisting: true, jobs: 2));
        Assert.Equal(new FileInfo(Path.Combine(sequential, "f0.bin")).Length, new FileInfo(torn).Length);

        using CancellationTokenSource cts = new();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            XisoZarchive.ExtractZar(zar, Path.Combine(work, "cancelled"), jobs: 2, ct: cts.Token));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            XisoZarchive.ExtractZar(zar, Path.Combine(work, "bad"), jobs: 0));
    }

    [Fact]
    public void Zar_StreamAndFilesystemExtraction_RoundTrip()
    {
        string work = CreateTempDir("xiso_batch8_zar_stream");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "hello");
        File.WriteAllBytes(Path.Combine(source, "sub", "b.bin"), Enumerable.Range(0, 5000).Select(static i => (byte)i).ToArray());
        string iso = CreateIso(source);
        string zar = Path.Combine(work, "game.zar");
        Assert.True(XisoZarchive.CreateZar(iso, zar, quiet: true));
        byte[] bytes = File.ReadAllBytes(zar);

        using MemoryStream stream = new(bytes, writable: false);
        Assert.Equal(XisoZarchive.ListZar(zar), XisoZarchive.ListZar(stream));
        Assert.True(stream.CanRead, "ListZar(Stream) must leave the caller's stream open.");

        string extracted = Path.Combine(work, "stream-out");
        stream.Position = 0;
        Assert.Equal(0, XisoZarchive.ExtractZar(stream, extracted, jobs: 2));
        AssertSameTree(source, extracted);
        Assert.True(stream.CanRead, "ExtractZar(Stream) must leave the caller's stream open.");

        MemoryFilesystem memory = new();
        stream.Position = 0;
        Assert.Equal(0, XisoZarchive.ExtractZar(stream, memory, ExtractNamePolicy.Sanitize));
        Assert.Equal("hello", Encoding.UTF8.GetString(memory.ReadAllBytes("a.txt")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(source, "sub", "b.bin")), memory.ReadAllBytes("sub/b.bin"));
    }

    [Fact]
    public void Zar_StreamConvertAndSourceFilesystemCreate_RoundTrip()
    {
        string work = CreateTempDir("xiso_batch8_zar_convert");
        MemoryFilesystem source = new();
        using (Stream s = source.CreateFile("dir/a.txt")) s.Write("hello"u8);
        using (Stream s = source.CreateFile("empty.bin")) s.Write([]);
        source.CreateDirectory("emptydir");

        string zar = Path.Combine(work, "memory.zar");
        Assert.True(XisoZarchive.CreateZar(source, string.Empty, zar, quiet: true));
        IReadOnlyList<ZarEntry> entries = XisoZarchive.ListZar(zar);
        Assert.Contains(entries, e => string.Equals(e.Path, "/dir/a.txt", StringComparison.Ordinal));
        Assert.Contains(entries, e => string.Equals(e.Path, "/empty.bin", StringComparison.Ordinal));
        Assert.Contains(entries, e => string.Equals(e.Path, "/emptydir", StringComparison.Ordinal) && e.IsDirectory);

        using MemoryStream zarStream = new(File.ReadAllBytes(zar), writable: false);
        using MemoryStream isoStream = new();
        Assert.Equal(0, XisoZarchive.ConvertZarToIso(zarStream, isoStream));
        Assert.True(isoStream.Length > 0);
        byte[] isoBytes = isoStream.ToArray();
        string convertedPath = Path.Combine(work, "converted.iso");
        File.WriteAllBytes(convertedPath, isoBytes);
        Assert.Contains(XisoReader.ListDirectoryFlat(convertedPath, "/dir"),
            static p => string.Equals(p, "a.txt", StringComparison.Ordinal));

        string streamIso = Path.Combine(work, "stream-converted.iso");
        zarStream.Position = 0;
        Assert.Equal(0, XisoZarchive.ConvertZarToIso(zarStream, streamIso, overwrite: true));
        Assert.Equal(isoBytes, File.ReadAllBytes(streamIso));
        Assert.True(zarStream.CanRead);
    }

    private sealed class ZProgress(List<ProgressInfo> events) : IProgress<ProgressInfo>
    {
        public void Report(ProgressInfo value) => events.Add(value);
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
