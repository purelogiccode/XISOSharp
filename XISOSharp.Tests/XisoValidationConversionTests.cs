using System.Text;
using System.Text.Json;
using XISOSharp.Cli;
using XISOSharp.Models;
using XISOSharp.TestDataGenerator;

namespace XISOSharp.Tests;

/// <summary>
/// Validation coverage for directory/remap/STFS inputs and inline <c>--validate*</c>
/// flags on create, build-image, convert, compress, decompress and batch conversions.
/// </summary>
[Collection("Sequential")]
public sealed class XisoValidationConversionTests : IDisposable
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
                // best effort cleanup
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

    private string CreateIsoFromDir(Action<string> populate)
    {
        string work = CreateTempDir("xiso_val_src");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(source);
        populate(source);
        string outDir = CreateTempDir("xiso_val_out");
        int rc = XisoWriter.CreateXiso(source, outDir, null, null, out string? isoPath, null, null);
        Assert.Equal(0, rc);
        Assert.NotNull(isoPath);
        return isoPath;
    }

    private static byte[] CreateMediaEnableXbe()
    {
        byte[] pattern = [0xE8, 0xCA, 0xFD, 0xFF, 0xFF, 0x85, 0xC0, 0x7D];
        byte[] xbe = new byte[8192];
        "XBEH"u8.CopyTo(xbe);
        pattern.CopyTo(xbe, 0x100);
        return xbe;
    }

    // -----------------------------------------------------------------
    // Library: directory / remap / STFS validation
    // -----------------------------------------------------------------

    [Fact]
    public void ValidateConversion_DirectoryToIso_WithChecksums_Passes()
    {
        string work = CreateTempDir("xiso_val_dir");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        Directory.CreateDirectory(Path.Combine(source, "empty"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllBytes(Path.Combine(source, "sub", "b.bin"), [1, 2, 3, 4, 5]);

        string outDir = CreateTempDir("xiso_val_dir_out");
        Assert.Equal(0, XisoWriter.CreateXiso(source, outDir, null, null, out string? isoPath, null, null));
        Assert.NotNull(isoPath);

        ValidationResult result = XisoValidator.ValidateConversion(source, isoPath,
            new XisoValidationOptions { VerifyChecksums = true });

        Assert.True(result.Passed, $"Validation failed: {string.Join("; ", result.Issues)}");
        Assert.Equal(2, result.SourceFileCount);
        Assert.Equal(result.SourceFileCount, result.OutputFileCount);
        Assert.Equal(2, result.SourceDirCount);
        Assert.Equal(result.SourceDirCount, result.OutputDirCount);
    }

    [Fact]
    public void ValidateConversion_DirectoryToIso_DetectsChecksumMismatch()
    {
        string isoPath = CreateIsoFromDir(source =>
        {
            File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
            Directory.CreateDirectory(Path.Combine(source, "sub"));
            File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "bravo");
        });
        string matching = Path.Combine(CreateTempDir("xiso_val_match"), "src");
        Directory.CreateDirectory(Path.Combine(matching, "sub"));
        File.WriteAllText(Path.Combine(matching, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(matching, "sub", "b.txt"), "bravo");

        ValidationResult clean = XisoValidator.ValidateConversion(matching, isoPath,
            new XisoValidationOptions { VerifyChecksums = true });
        Assert.True(clean.Passed, string.Join("; ", clean.Issues));

        File.WriteAllText(Path.Combine(matching, "a.txt"), "ALPHA");
        ValidationResult changed = XisoValidator.ValidateConversion(matching, isoPath,
            new XisoValidationOptions { VerifyChecksums = true });
        Assert.False(changed.Passed);
        ValidationIssue issue = Assert.Single(changed.Issues);
        Assert.Equal(ValidationIssueType.ChecksumMismatch, issue.Type);
        Assert.Equal("/a.txt", issue.Path);
    }

    [Fact]
    public void ValidateConversion_DirectoryToIso_HonorsExcludesAndRemoveSystemUpdate()
    {
        string work = CreateTempDir("xiso_val_excl");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(source, "$SystemUpdate"));
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(source, "drop.tmp"), "drop");
        File.WriteAllText(Path.Combine(source, "$SystemUpdate", "update.bin"), "update");
        File.WriteAllText(Path.Combine(source, "sub", "keep2.txt"), "keep2");
        File.WriteAllText(Path.Combine(source, "sub", "drop2.tmp"), "drop2");

        bool savedRemoveSystemUpdate = Logger.RemoveSystemUpdate;
        try
        {
            Logger.RemoveSystemUpdate = true;
            string outDir = CreateTempDir("xiso_val_excl_out");
            Assert.Equal(0, XisoWriter.CreateXiso(source, outDir, null, null, out string? isoPath, null,
                null, cancellationToken: default, excludePatterns: ["**/*.tmp"]));
            Assert.NotNull(isoPath);

            XisoValidationOptions options = new()
            {
                VerifyChecksums = true,
                ExcludePatterns = ["**/*.tmp"],
                RemoveSystemUpdate = true,
            };
            ValidationResult result = XisoValidator.ValidateConversion(source, isoPath, options);
            Assert.True(result.Passed, $"Validation failed: {string.Join("; ", result.Issues)}");

            ValidationResult strict = XisoValidator.ValidateConversion(source, isoPath,
                new XisoValidationOptions { VerifyChecksums = true });
            Assert.False(strict.Passed);
            Assert.Contains(strict.Issues, static i => i.Type == ValidationIssueType.MissingInOutput &&
                                                       i.Path.EndsWith("drop.tmp", StringComparison.Ordinal));
        }
        finally
        {
            Logger.RemoveSystemUpdate = savedRemoveSystemUpdate;
        }
    }

    [Fact]
    public void ValidateConversion_DirectoryToIso_MediaEnablePatchDefaultOnAccepted()
    {
        string work = CreateTempDir("xiso_val_media");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, "default.xbe"), CreateMediaEnableXbe());
        string outDir = CreateTempDir("xiso_val_media_out");

        bool savedMediaEnable = Logger.MediaEnable;
        try
        {
            Logger.MediaEnable = true;
            Assert.Equal(0, XisoWriter.CreateXiso(source, outDir, null, null, out string? isoPath, null, null));
            Assert.NotNull(isoPath);

            ValidationResult accepted = XisoValidator.ValidateConversion(source, isoPath,
                new XisoValidationOptions { VerifyChecksums = true });
            Assert.True(accepted.Passed, $"Expected media-enable patch to validate: {string.Join("; ", accepted.Issues)}");

            Logger.MediaEnable = false;
            ValidationResult strict = XisoValidator.ValidateConversion(source, isoPath,
                new XisoValidationOptions { VerifyChecksums = true });
            Assert.False(strict.Passed);
            Assert.Contains(strict.Issues, static i => i.Type == ValidationIssueType.ChecksumMismatch &&
                                                       string.Equals(i.Path, "/default.xbe", StringComparison.Ordinal));
        }
        finally
        {
            Logger.MediaEnable = savedMediaEnable;
        }
    }

    [Fact]
    public void ValidateConversion_RemappedDirectoryToIso_WithChecksums_Passes()
    {
        string work = CreateTempDir("xiso_val_remap");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(source, "orig", "sub"));
        File.WriteAllText(Path.Combine(source, "orig", "a.txt"), "hello");
        File.WriteAllBytes(Path.Combine(source, "orig", "sub", "b.bin"), [9, 8, 7]);
        File.WriteAllBytes(Path.Combine(source, "orig", "default.xbe"), CreateMediaEnableXbe());
        File.WriteAllText(Path.Combine(source, "ignored.txt"), "ignored");

        Assert.True(RemapRule.TryParse("orig/**:new/{1}", out RemapRule? rule, out _));
        List<RemapRule> rules = [rule!];
        string isoPath = Path.Combine(CreateTempDir("xiso_val_remap_out"), "remap.iso");
        Assert.Equal(0, RemapFilesystem.BuildImage(source, isoPath, rules));

        ValidationResult result = XisoValidator.ValidateConversion(source, isoPath,
            new XisoValidationOptions { VerifyChecksums = true, RemapRules = rules });
        Assert.True(result.Passed, $"Validation failed: {string.Join("; ", result.Issues)}");
        Assert.Equal(3, result.SourceFileCount);
        Assert.Equal(result.SourceFileCount, result.OutputFileCount);
        Assert.Equal(result.SourceDirCount, result.OutputDirCount);

        // Without the remap rules the source tree does not match the remapped image.
        ValidationResult unremapped = XisoValidator.ValidateConversion(source, isoPath);
        Assert.False(unremapped.Passed);
    }

    [Fact]
    public void ValidateConversion_StfsToIso_WithChecksums_Passes()
    {
        string work = CreateTempDir("xiso_val_stfs");
        string packagePath = Path.Combine(work, "game");
        byte[] xbe = CreateMediaEnableXbe();
        byte[] payload = Enumerable.Range(0, 5000).Select(static i => (byte)(i * 7)).ToArray();
        SyntheticStfsPackage.Create(packagePath, [
            new SyntheticStfsFile("default.xbe", xbe),
            new SyntheticStfsFile("data/large.bin", payload),
            new SyntheticStfsFile("data/empty.bin", []),
            new SyntheticStfsFile("readme.txt", Encoding.UTF8.GetBytes("hi")),
        ], extraDirectories: ["empty-dir"]);

        string outDir = CreateTempDir("xiso_val_stfs_out");
        bool savedMediaEnable = Logger.MediaEnable;
        try
        {
            Logger.MediaEnable = true;
            Assert.Equal(0, XisoReader.Rewrite(packagePath, outDir, out string? isoPath));
            Assert.NotNull(isoPath);

            ValidationResult result = XisoValidator.ValidateConversion(packagePath, isoPath,
                new XisoValidationOptions { VerifyChecksums = true });
            Assert.True(result.Passed, $"Validation failed: {string.Join("; ", result.Issues)}");
            Assert.Equal(4, result.SourceFileCount);
            Assert.Equal(result.SourceFileCount, result.OutputFileCount);
        }
        finally
        {
            Logger.MediaEnable = savedMediaEnable;
        }
    }

    // -----------------------------------------------------------------
    // CLI: inline validation across conversion modes
    // -----------------------------------------------------------------

    [Fact]
    public void Cli_Create_ValidateChecksumsAndReport_Passes()
    {
        string work = CreateTempDir("xiso_cli_val_create");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(source, "empty"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        string isoPath = Path.Combine(work, "game.iso");
        string reportPath = Path.Combine(work, "report.json");

        using LogCapture capture = new();
        int rc = Program.Main(
            ["--validate-checksums", "--validate-report", reportPath, "-c", source, isoPath]);

        Assert.Equal(0, rc);
        Assert.True(File.Exists(isoPath), capture.Output);
        Assert.Contains("Checksums: MATCH (SHA-256 verified)", capture.Output, StringComparison.Ordinal);
        Assert.Contains("RESULT: PASS", capture.Output, StringComparison.Ordinal);
        using JsonDocument report = JsonDocument.Parse(File.ReadAllText(reportPath));
        Assert.True(report.RootElement.GetProperty("passed").GetBoolean());
    }

    [Fact]
    public void Cli_Create_ValidateChecksums_HonorsExcludesAndSystemUpdate()
    {
        string work = CreateTempDir("xiso_cli_val_excl");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(source, "$SystemUpdate"));
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "$SystemUpdate", "update.bin"), "update");
        File.WriteAllText(Path.Combine(source, "drop.tmp"), "drop");
        File.WriteAllText(Path.Combine(source, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(source, "sub", "keep2.txt"), "keep2");
        string isoPath = Path.Combine(work, "game.iso");

        using LogCapture capture = new();
        bool savedRemoveSystemUpdate = Logger.RemoveSystemUpdate;
        try
        {
            int rc = Program.Main(
                ["-s", "-X", "**/*.tmp", "--validate-checksums", "-c", source, isoPath]);

            Assert.Equal(0, rc);
            Assert.Contains("RESULT: PASS", capture.Output, StringComparison.Ordinal);
        }
        finally
        {
            Logger.RemoveSystemUpdate = savedRemoveSystemUpdate;
        }
    }

    [Fact]
    public void Cli_BuildImage_ValidateChecksums_Passes()
    {
        string work = CreateTempDir("xiso_cli_val_build");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "bravo");
        string isoPath = Path.Combine(work, "built.iso");

        using LogCapture capture = new();
        int rc = Program.Main(
            ["build-image", source, isoPath, "-m", "**:{0}", "--validate-checksums"]);

        Assert.Equal(0, rc);
        Assert.True(File.Exists(isoPath), capture.Output);
        Assert.Contains("RESULT: PASS", capture.Output, StringComparison.Ordinal);
        Assert.Contains("Checksums: MATCH (SHA-256 verified)", capture.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_Convert_ValidateChecksums_Passes()
    {
        string iso = CreateIsoFromDir(source => File.WriteAllText(Path.Combine(source, "a.txt"), "alpha"));
        string work = CreateTempDir("xiso_cli_val_convert");
        string zar = Path.Combine(work, "game.zar");

        using (LogCapture capture = new())
        {
            int rc = Program.Main(["convert", iso, zar, "--validate-checksums"]);
            Assert.Equal(0, rc);
            Assert.Contains("RESULT: PASS", capture.Output, StringComparison.Ordinal);
        }

        string isoOut = Path.Combine(work, "roundtrip.iso");
        using (LogCapture capture = new())
        {
            int rc = Program.Main(["convert", zar, isoOut, "--validate-checksums"]);
            Assert.Equal(0, rc);
            Assert.Contains("RESULT: PASS", capture.Output, StringComparison.Ordinal);
        }

        Assert.True(File.Exists(isoOut));
    }

    [Fact]
    public void Cli_ConvertBatch_ValidateChecksums_Passes()
    {
        string work = CreateTempDir("xiso_cli_val_cbatch");
        string isoDir = Path.Combine(work, "iso");
        Directory.CreateDirectory(isoDir);
        foreach (string name in new[] { "a", "b" })
        {
            string src = Path.Combine(work, $"src-{name}");
            Directory.CreateDirectory(src);
            File.WriteAllText(Path.Combine(src, $"{name}.txt"), name);
            Assert.Equal(0, XisoWriter.CreateXiso(src, isoDir, null, null, out _, $"{name}.iso", null));
        }

        using LogCapture capture = new();
        int rc = Program.Main(
            ["convert", "--batch", isoDir, "--format", "zar", "--validate-checksums", "-y"]);

        Assert.Equal(0, rc);
        Assert.Contains("2 converted", capture.Output, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(isoDir, "a.zar")));
        Assert.True(File.Exists(Path.Combine(isoDir, "b.zar")));
        Assert.Equal(2, CountOccurrences(capture.Output, "RESULT: PASS"));

        using LogCapture rejected = new();
        Assert.Equal(1, Program.Main(
            ["convert", "--batch", isoDir, "--format", "iso", "--validate-report",
                Path.Combine(work, "r.json")]));
        Assert.Contains("--validate-report cannot be combined with --batch", rejected.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_CompressAndDecompress_ValidateChecksums_Pass()
    {
        string iso = CreateIsoFromDir(source =>
        {
            File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
            File.WriteAllBytes(Path.Combine(source, "default.xbe"), CreateMediaEnableXbe());
        });
        string work = CreateTempDir("xiso_cli_val_compress");
        string cso = Path.Combine(work, "game.cso");
        string isoOut = Path.Combine(work, "roundtrip.iso");

        using (LogCapture capture = new())
        {
            int rc = Program.Main(
                ["compress", iso, cso, "--ciso-split", "0", "--validate-checksums"]);
            Assert.Equal(0, rc);
            Assert.Contains("RESULT: PASS", capture.Output, StringComparison.Ordinal);
        }

        using (LogCapture capture = new())
        {
            int rc = Program.Main(["decompress", cso, isoOut, "--validate-checksums"]);
            Assert.Equal(0, rc);
            Assert.Contains("RESULT: PASS", capture.Output, StringComparison.Ordinal);
        }

        Assert.Equal(File.ReadAllBytes(iso), File.ReadAllBytes(isoOut));

        using (LogCapture rejected = new())
        {
            Assert.Equal(1, Program.Main(
                ["compress", "--batch", work, "--validate-report", Path.Combine(work, "r.json")]));
            Assert.Contains("--validate-report cannot be combined with --batch", rejected.Output,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Cli_CompressBatchAndDecompressBatch_ValidateChecksums_Pass()
    {
        string work = CreateTempDir("xiso_cli_val_compbatch");
        string isoDir = Path.Combine(work, "iso");
        Directory.CreateDirectory(isoDir);
        foreach (string name in new[] { "a", "b" })
        {
            string src = Path.Combine(work, $"src-{name}");
            Directory.CreateDirectory(src);
            File.WriteAllText(Path.Combine(src, $"{name}.txt"), name);
            Assert.Equal(0, XisoWriter.CreateXiso(src, isoDir, null, null, out _, $"{name}.iso", null));
        }

        using (LogCapture capture = new())
        {
            int rc = Program.Main(
                ["compress", "--batch", isoDir, "--ciso-split", "0", "--validate-checksums", "-y"]);
            Assert.Equal(0, rc);
            Assert.Equal(2, CountOccurrences(capture.Output, "RESULT: PASS"));
        }

        File.Delete(Path.Combine(isoDir, "a.iso"));
        File.Delete(Path.Combine(isoDir, "b.iso"));
        using (LogCapture capture = new())
        {
            int rc = Program.Main(["decompress", "--batch", isoDir, "--validate-checksums", "-y"]);
            Assert.Equal(0, rc);
            Assert.Equal(2, CountOccurrences(capture.Output, "RESULT: PASS"));
        }
    }

    [Fact]
    public void Cli_StandaloneValidate_DirectoryVsIso_PassesAndReportsMismatch()
    {
        string work = CreateTempDir("xiso_cli_val_standalone");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        string isoPath = Path.Combine(work, "game.iso");
        Assert.Equal(0, Program.Main(["-c", source, isoPath]));

        using (LogCapture capture = new())
        {
            Assert.Equal(0, Program.Main(["validate", "--validate-checksums", source, isoPath]));
            Assert.Contains("RESULT: PASS", capture.Output, StringComparison.Ordinal);
        }

        File.WriteAllText(Path.Combine(source, "a.txt"), "ALPHA");
        using (LogCapture capture = new())
        {
            Assert.Equal(2, Program.Main(["validate", "--validate-checksums", source, isoPath]));
            Assert.Contains("CHECKSUM FAIL: /a.txt", capture.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Cli_RedumpModes_ValidateChecksums_PassForTrimAndZar()
    {
        string iso = CreateIsoFromDir(source =>
        {
            File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
            Directory.CreateDirectory(Path.Combine(source, "sub"));
            File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "bravo");
        });
        string dir = Path.GetDirectoryName(iso)!;
        string stem = Path.GetFileNameWithoutExtension(iso);

        using (LogCapture capture = new())
        {
            int rc = Program.Main(["--wipe", "--validate-checksums", iso]);
            Assert.Equal(0, rc);
            Assert.True(File.Exists(Path.Combine(dir, stem + ".wiped.xiso")), capture.Output);
            Assert.Contains("RESULT: PASS", capture.Output, StringComparison.Ordinal);
        }

        using (LogCapture capture = new())
        {
            int rc = Program.Main(["--trim", "--validate-checksums", iso]);
            Assert.Equal(0, rc);
            Assert.True(File.Exists(Path.Combine(dir, stem + ".trim.xiso")), capture.Output);
            Assert.Contains("RESULT: PASS", capture.Output, StringComparison.Ordinal);
        }

        using (LogCapture capture = new())
        {
            int rc = Program.Main(["--zar", "--validate-checksums", iso]);
            Assert.Equal(0, rc);
            Assert.True(File.Exists(Path.Combine(dir, stem + ".zar")), capture.Output);
            Assert.Contains("RESULT: PASS", capture.Output, StringComparison.Ordinal);
        }

        using (LogCapture rejected = new())
        {
            int rc = Program.Main(["--petrify", "--validate", iso]);
            Assert.Equal(1, rc);
            Assert.Contains("require validate mode", rejected.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Cli_Validation_StillRejectedForUnsupportedModes()
    {
        string iso = CreateIsoFromDir(source => File.WriteAllText(Path.Combine(source, "a.txt"), "alpha"));

        using LogCapture capture = new();
        int rc = Program.Main(["-l", "--validate", iso]);

        Assert.Equal(1, rc);
        Assert.Contains("require validate mode", capture.Output, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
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

        internal string Output => string.Concat(_out.ToString(), _err.ToString());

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
