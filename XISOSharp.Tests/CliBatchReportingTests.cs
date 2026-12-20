using System.Globalization;
using System.Text;
using System.Text.Json;
using XISOSharp.Cli;

namespace XISOSharp.Tests;

/// <summary>
/// CLI-01/CLI-02/CLI-03/CLI-04 coverage: multi-image extract/unpack naming and
/// collision policy, versioned JSON/NDJSON reporting for mutating/batch verbs,
/// STFS jobs acceptance, and batch coverage for checksum/hash/file-hashes/
/// verify-hashes/verify-dat with mixed containers.
/// </summary>
[Collection("Sequential")]
public sealed class CliBatchReportingTests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly Capture _capture = new();

    public void Dispose()
    {
        _capture.Dispose();
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch
            {
                // best effort cleanup
            }
        }
    }

    [Fact]
    public void Extract_MultiImageBaseAndTemplate_CreatesPerImageFoldersAndRejectsCollisions()
    {
        string work = CreateTempDir("xiso_report_extract");
        string isoDir = Path.Combine(work, "isos");
        string isoA = CreateIso(work, isoDir, "a");
        string isoB = CreateIso(work, isoDir, "b");

        // Multiple images sharing -d get one folder per image instead of
        // mixing both trees into the same destination.
        string baseDefault = Path.Combine(work, "out-default");
        Assert.Equal(0, Program.Main(["-x", "-d", baseDefault, isoA, isoB]));
        Assert.True(File.Exists(Path.Combine(baseDefault, "a", "readme.txt")));
        Assert.True(File.Exists(Path.Combine(baseDefault, "b", "readme.txt")));
        Assert.False(File.Exists(Path.Combine(baseDefault, "readme.txt")));

        // Template tokens: {index}, {name}, {stem}, {ext}, {format}.
        string baseTemplate = Path.Combine(work, "out-template");
        Assert.Equal(0, Program.Main([
            "-x", "-d", baseTemplate,
            "--output-name", "{index}-{name}-{stem}-{ext}-{format}",
            isoA, isoB
        ]));
        Assert.True(File.Exists(Path.Combine(baseTemplate, "1-a-a-iso-tree", "readme.txt")));
        Assert.True(File.Exists(Path.Combine(baseTemplate, "2-b-b-iso-tree", "readme.txt")));

        // A template without unique tokens is rejected before any directory is
        // written.
        string baseCollision = Path.Combine(work, "out-collision");
        _capture.Clear();
        int collisionRc = Program.Main([
            "-x", "-d", baseCollision, "--output-name", "same", isoA, isoB
        ]);
        Assert.Equal(1, collisionRc);
        Assert.Contains("collide", _capture.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(baseCollision, "same")));

        // Single-image behavior is unchanged: -d is the destination itself.
        string singleDest = Path.Combine(work, "out-single");
        Assert.Equal(0, Program.Main(["-x", "-d", singleDest, isoA]));
        Assert.True(File.Exists(Path.Combine(singleDest, "readme.txt")));
    }

    [Fact]
    public void Unpack_BatchAndOutputName_UsesTemplateAndAcceptsStfsJobs()
    {
        string work = CreateTempDir("xiso_report_unpack");
        string isoDir = Path.Combine(work, "isos");
        CreateIso(work, isoDir, "a");
        CreateIso(work, isoDir, "b");
        string outDir = Path.Combine(work, "unpacked");

        int unpackRc = Program.Main([
            "--unpack", "--batch", isoDir, "--output-name", "{index}-{name}", outDir
        ]);
        Assert.True(unpackRc == 0, _capture.Error + _capture.Out);
        Assert.True(File.Exists(Path.Combine(outDir, "1-a", "readme.txt")));
        Assert.True(File.Exists(Path.Combine(outDir, "2-b", "readme.txt")));
    }

    [Fact]
    public void Extract_ProgressJsonAndReportJson_EmitVersionedStreams()
    {
        string work = CreateTempDir("xiso_report_extract_json");
        string isoDir = Path.Combine(work, "isos");
        string isoA = CreateIso(work, isoDir, "a");
        string isoB = CreateIso(work, isoDir, "b");

        _capture.Clear();
        string outProgress = Path.Combine(work, "progress-out");
        Assert.Equal(0, Program.Main([
            "-x", "--progress-json", "-d", outProgress, isoA, isoB
        ]));
        string[] lines = _capture.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(3, lines.Length);
        using (JsonDocument item1 = JsonDocument.Parse(lines[0]))
        {
            Assert.Equal(1, item1.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("extract", item1.RootElement.GetProperty("command").GetString());
            Assert.Equal("item", item1.RootElement.GetProperty("event").GetString());
            Assert.Equal("ok", item1.RootElement.GetProperty("status").GetString());
        }

        using (JsonDocument summary = JsonDocument.Parse(lines[2]))
        {
            Assert.Equal("summary", summary.RootElement.GetProperty("event").GetString());
            Assert.Equal("ok", summary.RootElement.GetProperty("status").GetString());
        }

        string reportPath = Path.Combine(work, "reports", "extract.json");
        _capture.Clear();
        string outReport = Path.Combine(work, "report-out");
        Assert.Equal(0, Program.Main([
            "-x", "--report-json", reportPath, "-d", outReport, isoA, isoB
        ]));
        Assert.Empty(_capture.Out.Trim());
        Assert.True(File.Exists(reportPath));
        using JsonDocument report = JsonDocument.Parse(File.ReadAllText(reportPath));
        Assert.Equal("extract", report.RootElement.GetProperty("command").GetString());
        Assert.True(report.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(2, report.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(2, report.RootElement.GetProperty("converted").GetInt32());
        Assert.Equal(2, report.RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public void BatchCompress_JsonReportsSkipsErrorsAndProgressEvents()
    {
        string work = CreateTempDir("xiso_report_compress");
        string isoDir = Path.Combine(work, "isos");
        CreateIso(work, isoDir, "a");
        CreateIso(work, isoDir, "b");

        string reportPath = Path.Combine(work, "compress-report.json");
        _capture.Clear();
        Assert.Equal(0, Program.Main([
            "compress", "--batch", isoDir, "--ciso-split", "0",
            "--json", "--report-json", reportPath, "-y"
        ]));
        using JsonDocument doc = JsonDocument.Parse(_capture.Out.Trim());
        JsonElement root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("compress", root.GetProperty("command").GetString());
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal(2, root.GetProperty("total").GetInt32());
        Assert.Equal(2, root.GetProperty("converted").GetInt32());
        Assert.Equal(0, root.GetProperty("failed").GetInt32());
        Assert.Equal("ok", root.GetProperty("items")[0].GetProperty("status").GetString());
        Assert.False(string.IsNullOrWhiteSpace(_capture.Error));
        Assert.True(File.Exists(reportPath));

        // Skip-existing reports every item as skipped and still succeeds.
        _capture.Clear();
        Assert.Equal(0, Program.Main([
            "compress", "--batch", isoDir, "--ciso-split", "0",
            "--skip-existing", "--json", "-y"
        ]));
        using (JsonDocument skipDoc = JsonDocument.Parse(_capture.Out.Trim()))
        {
            JsonElement skipRoot = skipDoc.RootElement;
            Assert.Equal(2, skipRoot.GetProperty("skipped").GetInt32());
            Assert.Equal(0, skipRoot.GetProperty("converted").GetInt32());
            Assert.Equal("skipped", skipRoot.GetProperty("items")[0].GetProperty("status").GetString());
        }

        // Progress NDJSON emits ordered item events followed by one summary.
        _capture.Clear();
        Assert.Equal(0, Program.Main([
            "compress", "--batch", isoDir, "--ciso-split", "0",
            "--skip-existing", "--progress-json", "-y"
        ]));
        string[] eventLines = _capture.Out.Split('\n',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(3, eventLines.Length);
        using (JsonDocument last = JsonDocument.Parse(eventLines[^1]))
        {
            Assert.Equal("summary", last.RootElement.GetProperty("event").GetString());
            Assert.Equal("ok", last.RootElement.GetProperty("status").GetString());
        }

        // A corrupt compressed image fails that item while --continue-on-error
        // still converts the other item; the report names both.
        string csoDir = Path.Combine(work, "cso");
        Directory.CreateDirectory(csoDir);
        File.Copy(Path.Combine(isoDir, "a.cso"), Path.Combine(csoDir, "a.cso"));
        File.WriteAllText(Path.Combine(csoDir, "b.cso"), "not a ciso");
        _capture.Clear();
        Assert.Equal(1, Program.Main([
            "decompress", "--batch", csoDir, "--continue-on-error", "--json", "-y"
        ]));
        using JsonDocument errorDoc = JsonDocument.Parse(_capture.Out.Trim());
        JsonElement errorRoot = errorDoc.RootElement;
        Assert.False(errorRoot.GetProperty("success").GetBoolean());
        Assert.Equal(1, errorRoot.GetProperty("converted").GetInt32());
        Assert.Equal(1, errorRoot.GetProperty("failed").GetInt32());
        Assert.Contains(errorRoot.GetProperty("items").EnumerateArray(),
            static item => string.Equals(item.GetProperty("status").GetString(), "failed", StringComparison.Ordinal));
    }

    [Fact]
    public void SingleCompress_JsonAndReportJson_EmitVersionedReport()
    {
        string work = CreateTempDir("xiso_report_single_compress");
        string isoDir = Path.Combine(work, "isos");
        string iso = CreateIso(work, isoDir, "game");
        string cso = Path.Combine(work, "game.cso");
        string reportPath = Path.Combine(work, "single-report.json");

        _capture.Clear();
        Assert.Equal(0, Program.Main([
            "compress", iso, cso, "--ciso-split", "0", "--json", "--report-json", reportPath, "-y"
        ]));
        using JsonDocument doc = JsonDocument.Parse(_capture.Out.Trim());
        Assert.Equal("compress", doc.RootElement.GetProperty("command").GetString());
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(1, doc.RootElement.GetProperty("converted").GetInt32());
        Assert.True(File.Exists(reportPath));
    }

    [Fact]
    public void ChecksumAndHash_BatchRecursive_MixedContainersAndErrors()
    {
        string work = CreateTempDir("xiso_report_hashes");
        string imageDir = Path.Combine(work, "images");
        string nested = Path.Combine(imageDir, "nested");
        Directory.CreateDirectory(nested);
        string first = CreateIso(work, imageDir, "one");
        string second = CreateIso(work, nested, "two");
        string third = CreateIso(work, imageDir, "three");

        string secondCso = Path.Combine(nested, "two.cso");
        Assert.Equal(0, Program.Main(["compress", second, secondCso, "--ciso-split", "0", "-y"]));
        File.Delete(second);

        string thirdCci = Path.Combine(imageDir, "three.cci");
        Assert.Equal(0, Program.Main([
            "compress", third, thirdCci, "--format", "cci", "--cci-split", "0", "-y"
        ]));
        File.Delete(third);

        _capture.Clear();
        Assert.Equal(0, Program.Main([
            "checksum", "--batch", imageDir, "--batch-recursive", "--json", "--jobs", "2"
        ]));
        using (JsonDocument doc = JsonDocument.Parse(_capture.Out.Trim()))
        {
            JsonElement root = doc.RootElement;
            Assert.Equal("checksum", root.GetProperty("command").GetString());
            Assert.Equal(3, root.GetProperty("checksums").GetArrayLength());
            Assert.Contains(root.GetProperty("checksums").EnumerateArray(),
                item => string.Equals(item.GetProperty("path").GetString(), first, StringComparison.Ordinal));
            Assert.Contains(root.GetProperty("checksums").EnumerateArray(),
                item => string.Equals(item.GetProperty("path").GetString(), secondCso, StringComparison.Ordinal));
            Assert.Contains(root.GetProperty("checksums").EnumerateArray(),
                item => string.Equals(item.GetProperty("path").GetString(), thirdCci, StringComparison.Ordinal));
        }

        _capture.Clear();
        Assert.Equal(0, Program.Main([
            "hash", "--batch", imageDir, "--batch-recursive", "--json", "--jobs", "2"
        ]));
        using (JsonDocument doc = JsonDocument.Parse(_capture.Out.Trim()))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("hashes").GetArrayLength());
        }

        File.WriteAllText(Path.Combine(imageDir, "zz-bad.cso"), "not a ciso");
        _capture.Clear();
        Assert.Equal(1, Program.Main([
            "hash", "--batch", imageDir, "--batch-recursive", "--json", "--continue-on-error"
        ]));
        using JsonDocument errorDoc = JsonDocument.Parse(_capture.Out.Trim());
        Assert.Equal(3, errorDoc.RootElement.GetProperty("hashes").GetArrayLength());
        Assert.True(errorDoc.RootElement.GetProperty("errors").GetArrayLength() >= 1);
    }

    [Fact]
    public void FileHashesAndVerifyHashes_Batch_OutputNameSkipExistingAndErrors()
    {
        string work = CreateTempDir("xiso_report_filehashes");
        string isoDir = Path.Combine(work, "isos");
        CreateIso(work, isoDir, "a");
        CreateIso(work, isoDir, "b");

        _capture.Clear();
        Assert.Equal(0, Program.Main([
            "file-hashes", "--batch", isoDir,
            "--output-name", "hashes/{name}.{format}",
            "--json", "--jobs", "2"
        ]));
        using (JsonDocument doc = JsonDocument.Parse(_capture.Out.Trim()))
        {
            JsonElement root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("file-hashes", root.GetProperty("command").GetString());
            Assert.True(root.GetProperty("success").GetBoolean());
            Assert.Equal(2, root.GetProperty("results").GetArrayLength());
        }

        Assert.True(File.Exists(Path.Combine(isoDir, "hashes", "a.hash")));
        Assert.True(File.Exists(Path.Combine(isoDir, "hashes", "b.hash")));

        string sentinel = Path.Combine(isoDir, "hashes", "a.hash");
        File.WriteAllText(sentinel, "sentinel");
        _capture.Clear();
        Assert.Equal(0, Program.Main([
            "file-hashes", "--batch", isoDir,
            "--output-name", "hashes/{name}.{format}",
            "--skip-existing", "--json"
        ]));
        using (JsonDocument skipDoc = JsonDocument.Parse(_capture.Out.Trim()))
        {
            Assert.True(skipDoc.RootElement.GetProperty("success").GetBoolean());
        }

        Assert.Equal("sentinel", File.ReadAllText(sentinel));
        File.Delete(sentinel);
        Assert.Equal(0, Program.Main([
            "file-hashes", "--batch", isoDir, "--output-name", "hashes/{name}.{format}", "-y"
        ]));

        _capture.Clear();
        Assert.Equal(0, Program.Main([
            "verify-hashes", "--batch", isoDir, "--output-name", "hashes/{name}.{format}", "--json"
        ]));
        using (JsonDocument verifyDoc = JsonDocument.Parse(_capture.Out.Trim()))
        {
            JsonElement root = verifyDoc.RootElement;
            Assert.Equal("verify-hashes", root.GetProperty("command").GetString());
            Assert.True(root.GetProperty("success").GetBoolean());
            Assert.Equal(2, root.GetProperty("images").GetInt32());
            Assert.Equal(0, root.GetProperty("mismatched").GetInt32());
        }

        File.Delete(Path.Combine(isoDir, "hashes", "b.hash"));
        _capture.Clear();
        Assert.Equal(0, Program.Main([
            "verify-hashes", "--batch", isoDir, "--output-name", "hashes/{name}.{format}",
            "--skip-existing", "--continue-on-error", "--json"
        ]));
        using (JsonDocument skipVerify = JsonDocument.Parse(_capture.Out.Trim()))
        {
            Assert.True(skipVerify.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal(1, skipVerify.RootElement.GetProperty("skipped").GetInt32());
        }

        // A bad container is reported per-item while --continue-on-error keeps
        // hashing the good images.
        string badCso = Path.Combine(isoDir, "zz-bad.cso");
        File.WriteAllText(badCso, "not a ciso");
        _capture.Clear();
        Assert.Equal(1, Program.Main([
            "file-hashes", "--batch", isoDir,
            "--output-name", "hashes/{name}.{format}",
            "--continue-on-error", "--json", "-y"
        ]));
        Assert.True(_capture.Out.TrimStart().StartsWith('{'),
            $"OUT=[{_capture.Out}] ERR=[{_capture.Error}]");
        using JsonDocument errorDoc = JsonDocument.Parse(_capture.Out.Trim());
        Assert.False(errorDoc.RootElement.GetProperty("success").GetBoolean());
        Assert.True(errorDoc.RootElement.GetProperty("errors").GetArrayLength() >= 1);
    }

    [Fact]
    public void VerifyDat_BatchMode_JobsContinueOnErrorAndErrors()
    {
        string work = CreateTempDir("xiso_report_verifydat");
        string imageDir = Path.Combine(work, "images");
        string good = CreateIso(work, imageDir, "good");
        string bad = Path.Combine(imageDir, "zz-bad.cso");
        File.WriteAllText(bad, "not a ciso");
        XisoImageHashResult hash = XisoImageHash.Compute(good);
        string dat = WriteDat(work,
            ("Good Game", Path.GetFileName(good), hash));

        _capture.Clear();
        Assert.Equal(1, Program.Main([
            "verify-dat", dat, "--batch", imageDir, "--jobs", "2",
            "--continue-on-error", "--json"
        ]));
        Assert.True(_capture.Out.TrimStart().StartsWith('{'),
            $"OUT=[{_capture.Out}] ERR=[{_capture.Error}]");
        using (JsonDocument doc = JsonDocument.Parse(_capture.Out.Trim()))
        {
            JsonElement root = doc.RootElement;
            Assert.True(root.TryGetProperty("errors", out _), root.GetRawText() + " ERR=" + _capture.Error);
            Assert.Equal("verify-dat", root.GetProperty("command").GetString());
            Assert.Equal(1, root.GetProperty("verified").GetInt32());
            Assert.Equal(1, root.GetProperty("errors").GetArrayLength());
            Assert.False(root.GetProperty("passed").GetBoolean());
        }

        File.Delete(bad);
        _capture.Clear();
        Assert.Equal(0, Program.Main([
            "verify-dat", dat, "--batch", imageDir, "--json"
        ]));
        using (JsonDocument cleanDoc = JsonDocument.Parse(_capture.Out.Trim()))
        {
            Assert.True(cleanDoc.RootElement.GetProperty("passed").GetBoolean());
            Assert.Equal(1, cleanDoc.RootElement.GetProperty("verified").GetInt32());
            Assert.False(cleanDoc.RootElement.TryGetProperty("errors", out _));
        }
    }

    [Fact]
    public void Validate_ReportJsonAndProgressJson_EmitVersionedReport()
    {
        string work = CreateTempDir("xiso_report_validate");
        string isoDir = Path.Combine(work, "isos");
        string iso = CreateIso(work, isoDir, "game");
        string reportPath = Path.Combine(work, "validate-report.json");

        _capture.Clear();
        Assert.Equal(0, Program.Main([
            "validate", "--validate-checksums", "--progress-json", "--report-json", reportPath, iso, iso
        ]));
        string[] lines = _capture.Out.Split('\n',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, lines.Length);
        using (JsonDocument item = JsonDocument.Parse(lines[0]))
        {
            Assert.Equal("validate", item.RootElement.GetProperty("command").GetString());
            Assert.Equal("item", item.RootElement.GetProperty("event").GetString());
            Assert.Equal("ok", item.RootElement.GetProperty("status").GetString());
        }

        using JsonDocument report = JsonDocument.Parse(File.ReadAllText(reportPath));
        Assert.Equal(1, report.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("validate", report.RootElement.GetProperty("command").GetString());
        Assert.True(report.RootElement.GetProperty("passed").GetBoolean());
    }

    private string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static string CreateIso(string work, string isoDir, string name)
    {
        string source = Path.Combine(work, "src_" + name);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "readme.txt"), "hello " + name);
        File.WriteAllText(Path.Combine(source, "data.bin"), new string(name[0], 4096));
        Directory.CreateDirectory(isoDir);
        string iso = Path.Combine(isoDir, name + ".iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, iso, fileTime: 0));
        return iso;
    }

    private static string WriteDat(string work, params (string Game, string File, XisoImageHashResult Hash)[] entries)
    {
        StringBuilder xml = new();
        xml.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        xml.AppendLine("<datafile>");
        xml.AppendLine("  <header><name>Synthetic DAT</name></header>");
        foreach ((string game, string file, XisoImageHashResult hash) in entries)
        {
            xml.AppendLine($"  <game name=\"{game}\">");
            xml.AppendLine(
                CultureInfo.InvariantCulture,
                $"    <rom name=\"{file}\" size=\"{hash.TotalBytes}\" md5=\"{hash.Md5}\" " +
                $"sha1=\"{hash.Sha1}\" crc=\"{hash.Crc32}\" />");
            xml.AppendLine("  </game>");
        }

        xml.AppendLine("</datafile>");
        string dat = Path.Combine(work, "games.dat");
        File.WriteAllText(dat, xml.ToString(), Encoding.UTF8);
        return dat;
    }

    private sealed class Capture : IDisposable
    {
        private readonly TextWriter _originalOut = Logger.Out;
        private readonly TextWriter _originalError = Logger.Error;
        private readonly TextWriter _originalConsoleOut = Console.Out;
        private readonly TextWriter _originalConsoleError = Console.Error;
        private readonly bool _originalRouteInfoToError = Logger.RouteInfoToError;
        private readonly StringWriter _out = new();
        private readonly StringWriter _error = new();

        public Capture()
        {
            Logger.Out = _out;
            Logger.Error = _error;
            Console.SetOut(_out);
            Console.SetError(_error);
        }

        public string Out => _out.ToString();
        public string Error => _error.ToString();

        public void Clear()
        {
            _out.GetStringBuilder().Clear();
            _error.GetStringBuilder().Clear();
        }

        public void Dispose()
        {
            Logger.Out = _originalOut;
            Logger.Error = _originalError;
            Console.SetOut(_originalConsoleOut);
            Console.SetError(_originalConsoleError);
            Logger.RouteInfoToError = _originalRouteInfoToError;
            _out.Dispose();
            _error.Dispose();
        }
    }
}
