using XISOSharp.Cli;
using XISOSharp.Models;
using XISOSharp.TestDataGenerator;

namespace XISOSharp.Tests;

/// <summary>
/// Tests for <see cref="XisoValidator.ValidateConversion(string,string,bool,XISOSharp.Logging.XisoLogOptions?)"/>, verifying post-conversion
/// validation comparing source and output XISO images.
/// </summary>
[Collection("Sequential")]
public class XisoValidatorTests : IDisposable
{
    // Resolved via TestDataLocator (BUG-TEST-006): no fragile 4x ".." literal.
    private static readonly string TestDataRoot = TestDataLocator.GetTestDataRoot(AppContext.BaseDirectory);

    private static readonly string SourceDir = Path.Combine(TestDataRoot, "source");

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
                /* best effort cleanup */
            }
        }
    }

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"xiso_val_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private string CreateIsoFromSource()
    {
        string outputDir = CreateTempDir();
        XisoWriter.CreateXiso(SourceDir, outputDir, null, null, out string? isoPath, null, null);
        Assert.NotNull(isoPath);
        return isoPath;
    }

    [Fact]
    public void ValidateConversion_SameIso_Passes()
    {
        string isoPath = CreateIsoFromSource();

        ValidationResult result = XisoValidator.ValidateConversion(isoPath, isoPath);

        Assert.True(result.Passed, $"Validation failed: {string.Join("; ", result.Issues)}");
        Assert.Equal(result.SourceFileCount, result.OutputFileCount);
        Assert.Equal(result.SourceTotalBytes, result.OutputTotalBytes);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public void ValidateConversion_SameIso_Checksums_Passes()
    {
        string isoPath = CreateIsoFromSource();

        ValidationResult result = XisoValidator.ValidateConversion(isoPath, isoPath, true);

        Assert.True(result.Passed, $"Validation with checksums failed: {string.Join("; ", result.Issues)}");
        Assert.Empty(result.Issues);
    }

    [Fact]
    public void ValidateConversion_CreateThenRewrite_Passes()
    {
        string createDir = CreateTempDir();
        string rewriteDir = CreateTempDir();

        XisoWriter.CreateXiso(SourceDir, createDir, null, null, out string? isoPath, null, null);
        Assert.NotNull(isoPath);

        XisoReader.Rewrite(isoPath, rewriteDir, out string? rewrittenPath);
        Assert.NotNull(rewrittenPath);

        ValidationResult result = XisoValidator.ValidateConversion(isoPath, rewrittenPath);

        Assert.True(result.Passed,
            $"Validation of rewrite failed: {string.Join("; ", result.Issues.Select(static i => $"{i.Type}: {i.Path}"))}");
        Assert.Equal(result.SourceFileCount, result.OutputFileCount);
    }

    [Fact]
    public void ValidateConversion_CreateThenRewrite_Checksums_Passes()
    {
        string createDir = CreateTempDir();
        string rewriteDir = CreateTempDir();

        XisoWriter.CreateXiso(SourceDir, createDir, null, null, out string? isoPath, null, null);
        Assert.NotNull(isoPath);

        XisoReader.Rewrite(isoPath, rewriteDir, out string? rewrittenPath);
        Assert.NotNull(rewrittenPath);

        ValidationResult result = XisoValidator.ValidateConversion(isoPath, rewrittenPath, true);

        Assert.True(result.Passed,
            $"Validation of rewrite with checksums failed: {string.Join("; ", result.Issues.Select(static i => $"{i.Type}: {i.Path}"))}");
        Assert.Empty(result.Issues);
    }

    [Fact]
    public void ValidateConversion_CreateThenRewrite_Checksums_AcceptsMediaEnablePatch()
    {
        string work = CreateTempDir();
        string sourceDir = Path.Combine(work, "src");
        Directory.CreateDirectory(sourceDir);
        File.WriteAllBytes(Path.Combine(sourceDir, "default.xbe"), CreateMediaEnableXbe());

        string sourceIsoDir = CreateTempDir();
        string rewriteDir = CreateTempDir();
        bool savedMediaEnable = Logger.MediaEnable;
        try
        {
            // Create the source without the patch so it matches a Redump image.
            Logger.MediaEnable = false;
            Assert.Equal(0, XisoWriter.CreateXiso(sourceDir, sourceIsoDir, null, null,
                out string? sourceIso, null, null));
            Assert.NotNull(sourceIso);

            // The default rewrite applies the deterministic media-enable patch.
            Logger.MediaEnable = true;
            Assert.Equal(0, XisoReader.Rewrite(sourceIso, rewriteDir, out string? outputIso));
            Assert.NotNull(outputIso);

            Assert.Equal(0x7D, ReadFileByte(sourceIso, "/default.xbe", 0x107));
            Assert.Equal(0xEB, ReadFileByte(outputIso, "/default.xbe", 0x107));

            ValidationResult result = XisoValidator.ValidateConversion(sourceIso, outputIso, verifyChecksums: true);

            Assert.True(result.Passed,
                $"Expected media-enable patch to validate: {string.Join("; ", result.Issues)}");
            Assert.Empty(result.Issues);
        }
        finally
        {
            Logger.MediaEnable = savedMediaEnable;
        }
    }

    [Fact]
    public void ValidateConversion_CreateThenRewrite_Checksums_MediaEnablePatchAcrossChunkBoundary()
    {
        int chunk = Math.Max(Constants.SectorSize, Constants.ReadWriteBufferSize) + 1;
        int size = chunk + (1024 * 1024);
        byte[] xbe = new byte[size];
        Array.Fill(xbe, (byte)0x11);
        "XBEH"u8.CopyTo(xbe);
        byte[] pattern = [0xE8, 0xCA, 0xFD, 0xFF, 0xFF, 0x85, 0xC0, 0x7D];
        int[] offsets = [0x100, chunk - 16, chunk - 7, chunk + 8, size - 8];
        foreach (int offset in offsets)
        {
            pattern.CopyTo(xbe, offset);
        }

        string work = CreateTempDir();
        string sourceDir = Path.Combine(work, "src");
        Directory.CreateDirectory(sourceDir);
        File.WriteAllBytes(Path.Combine(sourceDir, "default.xbe"), xbe);

        string sourceIsoDir = CreateTempDir();
        string rewriteDir = CreateTempDir();
        bool savedMediaEnable = Logger.MediaEnable;
        try
        {
            Logger.MediaEnable = false;
            Assert.Equal(0, XisoWriter.CreateXiso(sourceDir, sourceIsoDir, null, null,
                out string? sourceIso, null, null));
            Assert.NotNull(sourceIso);

            Logger.MediaEnable = true;
            Assert.Equal(0, XisoReader.Rewrite(sourceIso, rewriteDir, out string? outputIso));
            Assert.NotNull(outputIso);

            ValidationResult result = XisoValidator.ValidateConversion(sourceIso, outputIso, verifyChecksums: true);
            Assert.True(result.Passed,
                $"Expected chunk-boundary media-enable patches to validate: {string.Join("; ", result.Issues)}");
            Assert.Empty(result.Issues);

            byte[] outputBytes = new byte[size];
            Assert.Equal(size, XisoReader.ReadFileBytes(outputIso, "/default.xbe", outputBytes, 0));
            foreach (int offset in offsets)
            {
                Assert.Equal(Constants.MediaEnableByte, outputBytes[offset + Constants.MediaEnableBytePos]);
            }
        }
        finally
        {
            Logger.MediaEnable = savedMediaEnable;
        }
    }

    [Fact]
    public void ValidateConversion_CreateThenRewrite_Checksums_DetectsOtherXbeChanges()
    {
        string work = CreateTempDir();
        string sourceDir = Path.Combine(work, "src");
        Directory.CreateDirectory(sourceDir);
        File.WriteAllBytes(Path.Combine(sourceDir, "default.xbe"), CreateMediaEnableXbe());

        string alteredDir = Path.Combine(work, "altered");
        Directory.CreateDirectory(alteredDir);
        byte[] altered = CreateMediaEnableXbe();
        altered[0x200] = 0xAA;
        File.WriteAllBytes(Path.Combine(alteredDir, "default.xbe"), altered);

        string sourceIsoDir = CreateTempDir();
        string alteredIsoDir = CreateTempDir();
        bool savedMediaEnable = Logger.MediaEnable;
        try
        {
            Logger.MediaEnable = false;
            Assert.Equal(0, XisoWriter.CreateXiso(sourceDir, sourceIsoDir, null, null,
                out string? sourceIso, null, null));
            Assert.NotNull(sourceIso);

            // The output gets both the expected patch and an unrelated changed byte.
            Logger.MediaEnable = true;
            Assert.Equal(0, XisoWriter.CreateXiso(alteredDir, alteredIsoDir, null, null,
                out string? alteredIso, null, null));
            Assert.NotNull(alteredIso);

            ValidationResult result =
                XisoValidator.ValidateConversion(sourceIso, alteredIso, verifyChecksums: true);

            Assert.False(result.Passed);
            ValidationIssue issue = Assert.Single(result.Issues);
            Assert.Equal(ValidationIssueType.ChecksumMismatch, issue.Type);
            Assert.Equal("/default.xbe", issue.Path);
        }
        finally
        {
            Logger.MediaEnable = savedMediaEnable;
        }
    }

    [Fact]
    public void ValidateConversion_MediaEnableDisabled_ReportsMediaEnablePatch()
    {
        string work = CreateTempDir();
        string sourceDir = Path.Combine(work, "src");
        Directory.CreateDirectory(sourceDir);
        File.WriteAllBytes(Path.Combine(sourceDir, "default.xbe"), CreateMediaEnableXbe());

        string sourceIsoDir = CreateTempDir();
        string rewriteDir = CreateTempDir();
        bool savedMediaEnable = Logger.MediaEnable;
        try
        {
            Logger.MediaEnable = false;
            Assert.Equal(0, XisoWriter.CreateXiso(sourceDir, sourceIsoDir, null, null,
                out string? sourceIso, null, null));
            Assert.NotNull(sourceIso);

            Logger.MediaEnable = true;
            Assert.Equal(0, XisoReader.Rewrite(sourceIso, rewriteDir, out string? outputIso));
            Assert.NotNull(outputIso);

            // With the patch disabled, validation is strict byte-for-byte.
            Logger.MediaEnable = false;
            ValidationResult result = XisoValidator.ValidateConversion(sourceIso, outputIso,
                verifyChecksums: true);

            Assert.False(result.Passed);
            ValidationIssue issue = Assert.Single(result.Issues);
            Assert.Equal(ValidationIssueType.ChecksumMismatch, issue.Type);
            Assert.Equal("/default.xbe", issue.Path);
        }
        finally
        {
            Logger.MediaEnable = savedMediaEnable;
        }
    }

    [Fact]
    public void ValidateConversion_DifferentIsos_DetectsDifferences()
    {
        string iso1 = CreateIsoFromSource();

        // Create a second ISO with fewer files
        string partialDir = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(partialDir, "partial"));
        File.WriteAllText(Path.Combine(partialDir, "partial", "only_file.txt"), "hello");
        string partialIsoDir = CreateTempDir();
        XisoWriter.CreateXiso(Path.Combine(partialDir, "partial"), partialIsoDir, null, null, out string? iso2, null,
            null);
        Assert.NotNull(iso2);

        ValidationResult result = XisoValidator.ValidateConversion(iso1, iso2);

        Assert.False(result.Passed);
        Assert.NotEmpty(result.Issues);
        Assert.Contains(result.Issues, static i => i.Type == ValidationIssueType.MissingInOutput);
    }

    [Fact]
    public void ValidateConversion_EmptyDirectoryDifferences_AreReported()
    {
        string sourceDir = Path.Combine(CreateTempDir(), "src");
        Directory.CreateDirectory(Path.Combine(sourceDir, "empty"));
        File.WriteAllText(Path.Combine(sourceDir, "file.txt"), "data");

        string plainDir = Path.Combine(CreateTempDir(), "plain");
        Directory.CreateDirectory(plainDir);
        File.WriteAllText(Path.Combine(plainDir, "file.txt"), "data");

        XisoWriter.CreateXiso(sourceDir, CreateTempDir(), null, null, out string? withEmpty, null, null);
        Assert.NotNull(withEmpty);
        XisoWriter.CreateXiso(plainDir, CreateTempDir(), null, null, out string? withoutEmpty, null, null);
        Assert.NotNull(withoutEmpty);

        ValidationResult missingDir = XisoValidator.ValidateConversion(withEmpty, withoutEmpty);
        Assert.False(missingDir.Passed);
        ValidationIssue missing = Assert.Single(missingDir.Issues);
        Assert.Equal(ValidationIssueType.MissingInOutput, missing.Type);
        Assert.Equal("/empty", missing.Path);

        ValidationResult extraDir = XisoValidator.ValidateConversion(withoutEmpty, withEmpty);
        Assert.False(extraDir.Passed);
        ValidationIssue extra = Assert.Single(extraDir.Issues);
        Assert.Equal(ValidationIssueType.ExtraInOutput, extra.Type);
        Assert.Equal("/empty", extra.Path);
    }

    [Fact]
    public void ValidateConversion_FileCounts_AreCorrect()
    {
        string isoPath = CreateIsoFromSource();

        ValidationResult result = XisoValidator.ValidateConversion(isoPath, isoPath);

        // Test source has: file1.txt, file2.txt, binary.bin, test.xbe, subdir/subfile.txt, subdir/nested/deep.txt
        Assert.True(result.SourceFileCount >= 5, $"Expected at least 5 files, got {result.SourceFileCount}");
        Assert.True(result.SourceDirCount >= 2, $"Expected at least 2 dirs, got {result.SourceDirCount}");
    }

    [Fact]
    public void ValidateConversion_TotalBytes_AreCorrect()
    {
        string isoPath = CreateIsoFromSource();

        ValidationResult result = XisoValidator.ValidateConversion(isoPath, isoPath);

        Assert.True(result.SourceTotalBytes > 0, "Total bytes should be positive");
        Assert.Equal(result.SourceTotalBytes, result.OutputTotalBytes);
    }

    [Fact]
    public void ValidateConversion_InvalidOutput_ThrowsException()
    {
        string isoPath = CreateIsoFromSource();
        string tempFile = Path.Combine(CreateTempDir(), "not_an_iso.bin");
        File.WriteAllBytes(tempFile, new byte[1024]);

        Assert.ThrowsAny<Exception>(() => XisoValidator.ValidateConversion(isoPath, tempFile));
    }

    [Fact]
    public void ValidateConversion_NonExistentSource_ThrowsException()
    {
        string isoPath = CreateIsoFromSource();
        string nonExistent = Path.Combine(CreateTempDir(), "no_such_file.iso");

        Assert.ThrowsAny<Exception>(() => XisoValidator.ValidateConversion(nonExistent, isoPath));
    }

    private static byte[] CreateMediaEnableXbe()
    {
        byte[] pattern = [0xE8, 0xCA, 0xFD, 0xFF, 0xFF, 0x85, 0xC0, 0x7D];
        byte[] xbe = new byte[8192];
        "XBEH"u8.CopyTo(xbe);
        pattern.CopyTo(xbe, 0x100);
        return xbe;
    }

    private static byte ReadFileByte(string imagePath, string internalPath, int offset)
    {
        byte[] buffer = new byte[8192];
        int read = XisoReader.ReadFileBytes(imagePath, internalPath, buffer, 0);
        Assert.True(read > offset);
        return buffer[offset];
    }

    [Fact]
    public void LogResult_Passed_OutputsPassMessage()
    {
        string isoPath = CreateIsoFromSource();
        ValidationResult result = XisoValidator.ValidateConversion(isoPath, isoPath);

        // Should not throw
        XisoValidator.LogResult(result, isoPath, isoPath);
    }

    [Fact]
    public void LogResult_ChecksumsVerified_LogsMatch()
    {
        // BUG-LIB-018: a verified-clean result must say MATCH, not stay silent.
        string isoPath = CreateIsoFromSource();
        ValidationResult result = XisoValidator.ValidateConversion(isoPath, isoPath, verifyChecksums: true);

        StringWriter capture = new();
        TextWriter saved = Logger.Out;
        Logger.Out = capture;
        try
        {
            XisoValidator.LogResult(result, isoPath, isoPath, checksumsVerified: true);
        }
        finally
        {
            Logger.Out = saved;
        }

        Assert.Contains("Checksums: MATCH (SHA-256 verified)", capture.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void LogResult_ChecksumsVerifiedButPathsDiffer_LogsSkipped()
    {
        // Regression (Todo #52): a missing/extra/size-mismatched file is never
        // checksum-compared, so reporting MATCH was wrong.
        ValidationResult result = new(
            Passed: false,
            SourceFileCount: 2,
            OutputFileCount: 1,
            SourceDirCount: 0,
            OutputDirCount: 0,
            SourceTotalBytes: 10,
            OutputTotalBytes: 5,
            Issues: [new ValidationIssue(ValidationIssueType.MissingInOutput, "/gone.bin", 5, 0, null, null)]);

        StringWriter capture = new();
        TextWriter saved = Logger.Out;
        Logger.Out = capture;
        try
        {
            XisoValidator.LogResult(result, "a.iso", "b.iso", checksumsVerified: true);
        }
        finally
        {
            Logger.Out = saved;
        }

        Assert.Contains("Checksums: SKIPPED", capture.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Checksums: MATCH", capture.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void LogResult_ChecksumsNotVerified_LogsSkipped()
    {
        string isoPath = CreateIsoFromSource();
        ValidationResult result = XisoValidator.ValidateConversion(isoPath, isoPath);

        StringWriter capture = new();
        TextWriter saved = Logger.Out;
        Logger.Out = capture;
        try
        {
            XisoValidator.LogResult(result, isoPath, isoPath);
        }
        finally
        {
            Logger.Out = saved;
        }

        Assert.Contains("Checksums: SKIPPED", capture.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void WriteReport_CreatesValidJson()
    {
        string isoPath = CreateIsoFromSource();
        ValidationResult result = XisoValidator.ValidateConversion(isoPath, isoPath);
        string reportPath = Path.Combine(CreateTempDir(), "report.json");

        XisoValidator.WriteReport(result, isoPath, isoPath, reportPath);

        Assert.True(File.Exists(reportPath), "Report file should exist");
        string json = File.ReadAllText(reportPath);
        Assert.Contains("\"passed\": true", json, StringComparison.Ordinal);
        Assert.Contains("\"fileCount\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteReport_WithIssues_IncludesIssueDetails()
    {
        string iso1 = CreateIsoFromSource();

        string partialDir = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(partialDir, "partial"));
        File.WriteAllText(Path.Combine(partialDir, "partial", "only_file.txt"), "hello");
        string partialIsoDir = CreateTempDir();
        XisoWriter.CreateXiso(Path.Combine(partialDir, "partial"), partialIsoDir, null, null, out string? iso2, null,
            null);
        Assert.NotNull(iso2);

        ValidationResult result = XisoValidator.ValidateConversion(iso1, iso2);
        string reportPath = Path.Combine(CreateTempDir(), "report_issues.json");

        XisoValidator.WriteReport(result, iso1, iso2, reportPath);

        string json = File.ReadAllText(reportPath);
        Assert.Contains("\"passed\": false", json, StringComparison.Ordinal);
        Assert.Contains("MissingInOutput", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateConversion_ExitCode_Passed_ReturnsZero()
    {
        string isoPath = CreateIsoFromSource();
        ValidationResult result = XisoValidator.ValidateConversion(isoPath, isoPath);

        Assert.Equal(0, result.Passed ? 0 : 2);
    }

    [Fact]
    public void ValidateConversion_ExitCode_Failed_ReturnsTwo()
    {
        string iso1 = CreateIsoFromSource();

        string partialDir = CreateTempDir();
        Directory.CreateDirectory(Path.Combine(partialDir, "partial"));
        File.WriteAllText(Path.Combine(partialDir, "partial", "only_file.txt"), "hello");
        string partialIsoDir = CreateTempDir();
        XisoWriter.CreateXiso(Path.Combine(partialDir, "partial"), partialIsoDir, null, null, out string? iso2, null,
            null);
        Assert.NotNull(iso2);

        ValidationResult result = XisoValidator.ValidateConversion(iso1, iso2);

        Assert.False(result.Passed);
        Assert.Equal(2, result.Passed ? 0 : 2);
    }

    [Fact]
    public void Cli_Validate_WithSkipSectors_ReturnsOne()
    {
        // Sector-offset combos are deliberately rejected (TODO #22): the
        // validator reads both images at detected offsets, and one value
        // could not serve a Redump source + plain output anyway.
        string iso = CreateIsoFromSource();
        Assert.Equal(1, Program.Main(["validate", iso, iso, "--skip-sectors", "1"]));
    }

    [Fact]
    public void Cli_RewriteValidate_WithPrependSectors_ReturnsOne()
    {
        string iso = CreateIsoFromSource();
        Assert.Equal(1, Program.Main(["-r", "--validate", "--prepend-sectors", "1", iso]));
    }

    [Fact]
    public void Cli_Create_WithSkipSectors_ReturnsOne() =>
        Assert.Equal(1, Program.Main(["-c", SourceDir, "--skip-sectors", "1"]));
}
