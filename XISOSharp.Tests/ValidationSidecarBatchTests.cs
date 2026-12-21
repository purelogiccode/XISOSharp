using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XISOSharp.Cli;
using XISOSharp.Models;

namespace XISOSharp.Tests;

/// <summary>
/// ARC-02/ARC-04/DISC-04/DISC-06: validator policy checks, structured issue
/// details, PFI/DMI/SS cross-validation, sidecar discovery and atomic exports.
/// </summary>
[Collection("Sequential")]
public sealed class ValidationSidecarBatchTests : IDisposable
{
    private static readonly byte[] ExpectedXboxSignature =
        [0x00, 0x02, 0x00, 0x00, 0x58, 0x42, 0x4F, 0x58, 0x00, 0x00, 0x00, 0x00];

    private static readonly byte[] ChallengeKey =
        [0xD1, 0xE3, 0xB3, 0x3A, 0x6C, 0x1E, 0xF7, 0x70, 0x5F, 0x6D, 0xE9, 0x3B, 0xB6, 0xC0, 0xDC, 0x71];

    private readonly List<string> _tempPaths = [];
    private readonly TextWriter _savedOut = Logger.Out;
    private readonly TextWriter _savedErr = Logger.Error;
    private readonly bool _savedQuiet = Logger.Quiet;
    private readonly bool _savedRealQuiet = Logger.RealQuiet;
    private readonly StringWriter _logOut = new();
    private readonly StringWriter _logErr = new();

    public ValidationSidecarBatchTests()
    {
        Logger.Out = _logOut;
        Logger.Error = _logErr;
        Logger.Quiet = false;
        Logger.RealQuiet = false;
    }

    public void Dispose()
    {
        Logger.Out = _savedOut;
        Logger.Error = _savedErr;
        Logger.Quiet = _savedQuiet;
        Logger.RealQuiet = _savedRealQuiet;
        _logOut.Dispose();
        _logErr.Dispose();
        foreach (string path in _tempPaths)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
                else if (Directory.Exists(path))
                    Directory.Delete(path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // best effort
            }
        }
    }

    private string TempDir(string prefix = "xiso_sidecar")
    {
        string dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempPaths.Add(dir);
        return dir;
    }

    private string CreateIsoFromDir(string name, Action<string> populate, ulong? fileTime = null)
    {
        string work = TempDir("xiso_policy_src");
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(source);
        populate(source);
        string outDir = TempDir("xiso_policy_out");
        Assert.Equal(0, XisoWriter.CreateXiso(source, outDir, null, null, out string? isoPath, name, null,
            fileTime: fileTime));
        Assert.NotNull(isoPath);
        return isoPath;
    }

    private int RunCliExit(params string[] args)
    {
        _logOut.GetStringBuilder().Clear();
        _logErr.GetStringBuilder().Clear();
        return Program.Main(args);
    }

    private string CliOutOnly => _logOut.ToString();

    // ---------------------------------------------------------------------
    // ARC-04: validator policy checks
    // ---------------------------------------------------------------------

    [Fact]
    public void Validate_AttributeAndDeterministicPolicyChecks()
    {
        string iso = CreateIsoFromDir("game.iso", static src =>
        {
            File.WriteAllText(Path.Combine(src, "a.txt"), "alpha");
            Directory.CreateDirectory(Path.Combine(src, "empty"));
        });
        string modified = Path.Combine(TempDir("xiso_policy_mod"), "modified.iso");
        File.Copy(iso, modified);
        XisoPatcher.SetAttributes(modified, "/a.txt", Constants.AttributeArc | Constants.AttributeHid,
            new XisoPatchOptions { CreateBackup = false });

        // Default comparison ignores attributes (backward-compatible behavior).
        Assert.True(XisoValidator.ValidateConversion(iso, modified).Passed);

        ValidationResult attrs = XisoValidator.ValidateConversion(iso, modified,
            new XisoValidationOptions { VerifyAttributes = true });
        Assert.False(attrs.Passed);
        ValidationIssue attrIssue = Assert.Single(attrs.Issues);
        Assert.Equal(ValidationIssueType.AttributeMismatch, attrIssue.Type);
        Assert.Equal("/a.txt", attrIssue.Path);
        Assert.Contains("0x22", attrIssue.Detail, StringComparison.Ordinal);
        Assert.Contains("0x20", attrIssue.Detail, StringComparison.Ordinal);

        ValidationResult deterministic = XisoValidator.ValidateConversion(iso, modified,
            new XisoValidationOptions { RequireDeterministicAttributes = true });
        Assert.False(deterministic.Passed);
        ValidationIssue detIssue = Assert.Single(deterministic.Issues);
        Assert.Equal(ValidationIssueType.NonDeterministicAttribute, detIssue.Type);
        Assert.Contains("expected 0x20", detIssue.Detail, StringComparison.Ordinal);

        ValidationResult clean = XisoValidator.ValidateConversion(iso, iso,
            new XisoValidationOptions { VerifyAttributes = true, RequireDeterministicAttributes = true });
        Assert.True(clean.Passed, string.Join("; ", clean.Issues));

        // Directory attributes are compared too (including empty directories).
        string dirModified = Path.Combine(TempDir("xiso_policy_dirmod"), "modified.iso");
        File.Copy(iso, dirModified);
        XisoPatcher.SetAttributes(dirModified, "/empty", Constants.AttributeDir | Constants.AttributeHid,
            new XisoPatchOptions { CreateBackup = false });
        ValidationResult dirAttrs = XisoValidator.ValidateConversion(iso, dirModified,
            new XisoValidationOptions { VerifyAttributes = true });
        Assert.False(dirAttrs.Passed);
        ValidationIssue dirIssue = Assert.Single(dirAttrs.Issues);
        Assert.Equal("/empty", dirIssue.Path);
        Assert.Equal(ValidationIssueType.AttributeMismatch, dirIssue.Type);
        Assert.Contains("0x12", dirIssue.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_VolumeTimestampPolicyChecks()
    {
        string zero = CreateIsoFromDir("zero.iso", static src =>
            File.WriteAllText(Path.Combine(src, "a.txt"), "a"), fileTime: 0);
        string stamped = CreateIsoFromDir("stamped.iso", static src =>
            File.WriteAllText(Path.Combine(src, "a.txt"), "a"), fileTime: 0x01D0A00000000000UL);

        Assert.True(XisoValidator.ValidateConversion(zero, stamped).Passed);

        ValidationResult compare = XisoValidator.ValidateConversion(zero, stamped,
            new XisoValidationOptions { VerifyVolumeTimestamp = true });
        Assert.False(compare.Passed);
        ValidationIssue issue = Assert.Single(compare.Issues);
        Assert.Equal(ValidationIssueType.VolumeTimestampMismatch, issue.Type);
        Assert.Contains("0x0000000000000000", issue.Detail, StringComparison.Ordinal);

        ValidationResult expected = XisoValidator.ValidateConversion(zero, stamped,
            new XisoValidationOptions { ExpectedVolumeFileTime = 0 });
        Assert.False(expected.Passed);
        Assert.Equal(ValidationIssueType.VolumeTimestampMismatch, Assert.Single(expected.Issues).Type);

        string srcDir = TempDir("xiso_policy_ts_src");
        File.WriteAllText(Path.Combine(srcDir, "a.txt"), "a");
        string deterministicIso = Path.Combine(TempDir("xiso_policy_ts_out"), "det.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(srcDir, deterministicIso, fileTime: 0));
        ValidationResult directoryExpected = XisoValidator.ValidateConversion(srcDir, deterministicIso,
            new XisoValidationOptions { VerifyVolumeTimestamp = true, ExpectedVolumeFileTime = 0 });
        Assert.True(directoryExpected.Passed, string.Join("; ", directoryExpected.Issues));
    }

    [Fact]
    public void Validate_SectorLayoutOverlapAndGapPolicies()
    {
        string src = TempDir("xiso_policy_layout_src");
        File.WriteAllText(Path.Combine(src, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(src, "b.txt"), "bravo");
        string iso = Path.Combine(TempDir("xiso_policy_layout_out"), "game.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(src, iso, fileTime: 0));

        string gapIso = Path.Combine(TempDir("xiso_policy_gap"), "gap.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(src, gapIso,
            layout: XisoLayoutSpec.ParseText("/b.txt=200\ntotal-sectors=300")));

        Assert.True(XisoValidator.ValidateConversion(iso, gapIso).Passed);
        ValidationResult layoutOnly = XisoValidator.ValidateConversion(iso, gapIso,
            new XisoValidationOptions { VerifySectorLayout = true });
        Assert.True(layoutOnly.Passed, string.Join("; ", layoutOnly.Issues));

        ValidationResult gaps = XisoValidator.ValidateConversion(iso, gapIso,
            new XisoValidationOptions { VerifySectorLayout = true, VerifySectorGaps = true });
        Assert.False(gaps.Passed);
        ValidationIssue gapIssue = Assert.Single(gaps.Issues);
        Assert.Equal(ValidationIssueType.SectorLayoutGapMismatch, gapIssue.Type);
        Assert.Contains("source gaps:", gapIssue.Detail, StringComparison.Ordinal);

        // VerifySectorGaps is independent of VerifySectorLayout.
        ValidationResult gapsOnly = XisoValidator.ValidateConversion(iso, gapIso,
            new XisoValidationOptions { VerifySectorGaps = true });
        Assert.False(gapsOnly.Passed);
        Assert.Equal(ValidationIssueType.SectorLayoutGapMismatch, Assert.Single(gapsOnly.Issues).Type);

        string overlapIso = Path.Combine(TempDir("xiso_policy_overlap"), "overlap.iso");
        File.Copy(iso, overlapIso);
        EntryInfo a = XisoReader.GetEntryInfo(iso, "/a.txt")!;
        PatchEntryStartSector(overlapIso, "b.txt", a.StartSector);

        ValidationResult overlap = XisoValidator.ValidateConversion(iso, overlapIso,
            new XisoValidationOptions { VerifySectorLayout = true });
        Assert.False(overlap.Passed);
        ValidationIssue overlapIssue = Assert.Single(overlap.Issues);
        Assert.Equal(ValidationIssueType.SectorLayoutOverlap, overlapIssue.Type);
        Assert.Contains("overlaps", overlapIssue.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_ExpectedVolumeTimestamp_RequiresOutputVolume()
    {
        string sourceDir = TempDir("xiso_policy_ts_dir_src");
        File.WriteAllText(Path.Combine(sourceDir, "a.txt"), "a");
        string outputDir = TempDir("xiso_policy_ts_dir_out");
        File.WriteAllText(Path.Combine(outputDir, "a.txt"), "a");

        ValidationResult result = XisoValidator.ValidateConversion(sourceDir, outputDir,
            new XisoValidationOptions { ExpectedVolumeFileTime = 0 });

        Assert.False(result.Passed);
        ValidationIssue issue = Assert.Single(result.Issues);
        Assert.Equal(ValidationIssueType.VolumeTimestampMismatch, issue.Type);
        Assert.Contains("no valid volume descriptor", issue.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void SecuritySector_Xgd1_LittleEndianTimestampsAndMarkers()
    {
        byte[] ss = CreateXgd1SecuritySector([(0x100000, 0x100FFF)]);
        const ulong fileTime = 0x01D0A00000000000UL;
        const uint certificateUnix = 0x60000000u;
        const uint masteringMarkerUnix = 0x60000001u;
        BinaryPrimitives.WriteUInt64LittleEndian(ss.AsSpan(0x41F, 8), fileTime);
        BinaryPrimitives.WriteUInt64LittleEndian(ss.AsSpan(0x49F, 8), fileTime);
        BinaryPrimitives.WriteUInt64LittleEndian(ss.AsSpan(0x5DF, 8), fileTime);
        BinaryPrimitives.WriteUInt32LittleEndian(ss.AsSpan(0x4A7, 4), certificateUnix);
        BinaryPrimitives.WriteUInt32LittleEndian(ss.AsSpan(0x5E7, 4), masteringMarkerUnix);

        SecuritySectorInfo info = XisoSecuritySector.Parse(ss);

        Assert.True(info.IsValid);
        Assert.Equal(fileTime, info.CreationFileTimeRaw);
        Assert.Equal(fileTime, info.AuthoringFileTimeRaw);
        Assert.Equal(fileTime, info.MasteringFileTimeRaw);
        Assert.NotNull(info.CreationTime);
        Assert.NotNull(info.AuthoringTime);
        Assert.NotNull(info.MasteringTime);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(certificateUnix), info.CertificateTime);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(masteringMarkerUnix), info.MasteringMarkerTime);
        Assert.Contains(info.Warnings, w => w.Contains("Unexpected Mastering Timestamp", StringComparison.Ordinal));
    }

    [Fact]
    public void SecuritySector_Xgd1_RangeEntryMatchingUsesPerEntryOffsets()
    {
        byte[] ss = CreateXgd1SecuritySector([(0x100000, 0x100FFF)]);
        SecuritySectorInfo baseline = XisoSecuritySector.Parse(ss);
        byte challengeId = baseline.Xgd1Challenges
            .GroupBy(static entry => entry.ChallengeId)
            .First(static group => group.Count() == 1)
            .Key;

        for (int i = 0; i < 23; i++)
        {
            int offset = 0x661 + (i * 9);
            ss[offset + 1] = challengeId;
            if (i >= 16)
            {
                ss[offset] = 0;
            }
        }

        ss.AsSpan(0x661, 0xCF).CopyTo(ss.AsSpan(0x730));

        SecuritySectorInfo info = XisoSecuritySector.Parse(ss);

        Assert.DoesNotContain(info.Warnings, w => w.Contains("No matching response ID for range entry",
            StringComparison.Ordinal));
        Assert.DoesNotContain(info.Warnings, w => w.Contains("More than one matching response ID for range entry",
            StringComparison.Ordinal));
        Assert.DoesNotContain(info.Warnings, w => w.Contains("Unexpected Challenge ID in range table entry",
            StringComparison.Ordinal));
    }

    [Fact]
    public void Sidecars_DeriveBaseName_StripsSplitMarkersAndFindsCompanions()
    {
        Assert.Equal("game", XisoSidecars.DeriveBaseName(Path.Combine("dir", "game.1.iso")));
        Assert.Equal("game", XisoSidecars.DeriveBaseName(Path.Combine("dir", "game.1.cso")));
        Assert.Equal("game", XisoSidecars.DeriveBaseName(Path.Combine("dir", "game.2.cci")));
        Assert.Equal("game", XisoSidecars.DeriveBaseName(Path.Combine("dir", "game.10.cci")));
        Assert.Equal("game", XisoSidecars.DeriveBaseName(Path.Combine("dir", "game.redump.iso")));
        Assert.Equal("game.2024", XisoSidecars.DeriveBaseName(Path.Combine("dir", "game.2024.iso")));
        Assert.Equal("archive.1", XisoSidecars.DeriveBaseName(Path.Combine("dir", "archive.1.zar")));

        string dir = TempDir("xiso_discovery_split");
        string image = Path.Combine(dir, "game.1.iso");
        File.WriteAllBytes(image, [0]);
        string video = Path.Combine(dir, "game.video.iso");
        File.WriteAllBytes(video, [1]);
        XisoSidecarDiscovery discovered = XisoSidecars.Discover(image);
        Assert.Equal(video, discovered.VideoPath);
    }

    [Fact]
    public void Validate_ContainerAwarePolicyComparison_CsoAndZar()
    {
        string iso = CreateIsoFromDir("game.iso", static src =>
        {
            File.WriteAllText(Path.Combine(src, "a.txt"), "alpha");
            Directory.CreateDirectory(Path.Combine(src, "sub"));
            File.WriteAllText(Path.Combine(src, "sub", "b.txt"), "bravo");
        }, fileTime: 0);

        string cso = Path.Combine(TempDir("xiso_policy_cso"), "game.cso");
        Assert.Equal(0, CisoWriter.CompressToCso(iso, cso, level: 6));

        XisoValidationOptions options = new()
        {
            VerifyChecksums = true,
            VerifyAttributes = true,
            VerifySectorLayout = true,
            VerifySectorGaps = true,
            VerifyVolumeTimestamp = true,
        };
        ValidationResult csoResult = XisoValidator.ValidateConversion(iso, cso, options);
        Assert.True(csoResult.Passed, string.Join("; ", csoResult.Issues));

        string zar = Path.Combine(TempDir("xiso_policy_zar"), "game.zar");
        Assert.True(XisoZarchive.CreateZar(iso, zar, quiet: true));
        ValidationResult zarResult = XisoValidator.ValidateConversion(iso, zar, options);
        Assert.True(zarResult.Passed, string.Join("; ", zarResult.Issues));
    }

    [Fact]
    public void Cli_ValidatePolicyFlags_ReportStructuredDetailsInJsonAndReport()
    {
        string iso = CreateIsoFromDir("game.iso", static src =>
            File.WriteAllText(Path.Combine(src, "a.txt"), "alpha"));
        string modified = Path.Combine(TempDir("xiso_policy_cli"), "modified.iso");
        File.Copy(iso, modified);
        XisoPatcher.SetAttributes(modified, "/a.txt", Constants.AttributeArc | Constants.AttributeHid,
            new XisoPatchOptions { CreateBackup = false });
        string reportPath = Path.Combine(TempDir("xiso_policy_report"), "report.json");

        int rc = RunCliExit("validate", "--validate-attrs", "--validate-deterministic-attrs", "--json",
            "--validate-report", reportPath, iso, modified);

        Assert.Equal(2, rc);
        using JsonDocument doc = JsonDocument.Parse(CliOutOnly);
        JsonElement root = doc.RootElement;
        Assert.False(root.GetProperty("passed").GetBoolean());
        Assert.True(root.GetProperty("policy").GetProperty("attributes").GetBoolean());
        Assert.True(root.GetProperty("policy").GetProperty("deterministicAttributes").GetBoolean());
        JsonElement issue = root.GetProperty("issues")[0];
        Assert.Equal("AttributeMismatch", issue.GetProperty("type").GetString());
        Assert.Contains("0x22", issue.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.True(File.Exists(reportPath));
        using JsonDocument report = JsonDocument.Parse(File.ReadAllText(reportPath));
        Assert.Equal("AttributeMismatch",
            report.RootElement.GetProperty("issues")[0].GetProperty("type").GetString());
        Assert.Contains("0x22",
            report.RootElement.GetProperty("issues")[0].GetProperty("detail").GetString(),
            StringComparison.Ordinal);
    }

    private static void PatchEntryStartSector(string isoPath, string name, uint newStartSector)
    {
        VolumeInfo volume = XisoReader.GetVolumeInfo(isoPath);
        long tableStart = volume.DiscLseek + ((long)volume.RootDirSector * Constants.SectorSize);
        byte[] table = new byte[volume.RootDirSize];
        using (FileStream fs = new(isoPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fs.Seek(tableStart, SeekOrigin.Begin);
            fs.ReadExactly(table);
            byte[] nameBytes = Encoding.ASCII.GetBytes(name);
            int nameOffset = table.AsSpan().IndexOf(nameBytes);
            Assert.True(nameOffset >= 14, $"entry {name} not found in root table");
            int startField = nameOffset - 10;
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(startField, 4), newStartSector);
            fs.Seek(tableStart + startField, SeekOrigin.Begin);
            fs.Write(table, startField, 4);
        }
    }

    // ---------------------------------------------------------------------
    // ARC-02: sectors.txt export / validation
    // ---------------------------------------------------------------------

    [Fact]
    public void DiscInfo_ToSectorsTxt_ValidatesWithSecuritySectorsAndCliExport()
    {
        const long gameOffset = 0x0FD90000;
        long length = XgdTables.RedumpIsoLength[5];
        (long Start, long End)[] ranges = [(0x100000, 0x100FFF), (0x200000, 0x200FFF)];
        string image = CreateRedumpImage(5, 1, gameOffset, length, "2009011416000000", ranges);

        XisoDiscLayout info = XisoDiscInfo.Read(image);
        string text = info.ToSectorsTxt();
        Assert.Equal("1048576-1052671\n2097152-2101247\n", text.Replace("\r\n", "\n", StringComparison.Ordinal));
        int[]? parsed = SecuritySectors.ParseLines(
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries), length, 1);
        Assert.NotNull(parsed);
        Assert.Equal(0x100000, Assert.Single(parsed));

        string outPath = Path.Combine(TempDir("xiso_export_sectors"), "sectors.txt");
        Assert.Equal(0, RunCliExit("disc-info", image, "--export-sectors", outPath));
        Assert.True(File.Exists(outPath));
        int[]? fileParsed = SecuritySectors.ParseFile(outPath, length, 1, quiet: true);
        Assert.NotNull(fileParsed);
        Assert.Equal(0x100000, Assert.Single(fileParsed));

        // Dry-run does not create the output.
        string dryPath = Path.Combine(TempDir("xiso_export_dry"), "sectors.txt");
        Assert.Equal(0, RunCliExit("disc-info", image, "--export-sectors", dryPath, "--dry-run"));
        Assert.False(File.Exists(dryPath));

        // Overwrite protection: -n refuses, -y writes and keeps a .old backup.
        File.WriteAllText(outPath, "old\n");
        Assert.Equal(1, RunCliExit("disc-info", image, "--export-sectors", outPath, "-n"));
        Assert.Equal("old\n", File.ReadAllText(outPath));
        Assert.Equal(0, RunCliExit("disc-info", image, "--export-sectors", outPath, "-y"));
        Assert.True(File.Exists(outPath + ".old"));
        Assert.Equal("old\n", File.ReadAllText(outPath + ".old"));
        Assert.Contains("1048576-1052671", File.ReadAllText(outPath), StringComparison.Ordinal);
    }

    [Fact]
    public void DiscInfo_ExportSsAndDmi_AreAtomicAndValidated()
    {
        const long gameOffset = 0x0FD90000;
        long length = XgdTables.RedumpIsoLength[5];
        (long Start, long End)[] ranges = [(0x100000, 0x100FFF), (0x200000, 0x200FFF)];
        string image = CreateRedumpImage(5, 1, gameOffset, length, "2009011416000000", ranges);
        string dir = Path.GetDirectoryName(image)!;
        byte[] ss = CreateXgd2SecuritySector(ranges, length / 2048, Convert.FromHexString(
            "4F24FBB52FD1F0B37DC7ACDE4CB283E9"));
        byte[] dmi = CreateXgd2Dmi("4F24FBB52FD1F0B37DC7ACDE4CB283E9", "MS232924W0AF11", "B92884797F24F5B8");
        File.WriteAllBytes(Path.Combine(dir, "SS.bin"), ss);
        File.WriteAllBytes(Path.Combine(dir, "DMI.bin"), dmi);

        string outDir = TempDir("xiso_export_sidecars");
        string outSs = Path.Combine(outDir, "exported.ss");
        string outDmi = Path.Combine(outDir, "exported.dmi");
        Assert.Equal(0, RunCliExit("disc-info", image, "--export-ss", outSs, "--export-dmi", outDmi));
        Assert.Equal(ss, File.ReadAllBytes(outSs));
        Assert.Equal(dmi, File.ReadAllBytes(outDmi));

        // *.ss is discovered as an SS sidecar.
        File.Delete(Path.Combine(dir, "SS.bin"));
        string ssAlt = Path.Combine(dir, "game.ss");
        File.WriteAllBytes(ssAlt, ss);
        XisoDiscLayout layout = XisoDiscInfo.Read(image);
        Assert.Equal(ssAlt, layout.SecuritySectorSidecarPath);
        Assert.NotNull(layout.SecuritySector);
    }

    [Fact]
    public void SsInfo_SectorsOut_DryRunAndOverwriteProtection()
    {
        (long Start, long End)[] ranges = [(0x100000, 0x100FFF)];
        string dir = TempDir("xiso_ssinfo_export");
        string ssPath = Path.Combine(dir, "SS.bin");
        File.WriteAllBytes(ssPath, CreateXgd2SecuritySector(ranges, XgdTables.RedumpIsoLength[5] / 2048,
            Convert.FromHexString("4F24FBB52FD1F0B37DC7ACDE4CB283E9")));
        string outPath = Path.Combine(dir, "sectors.txt");

        Assert.Equal(0, RunCliExit("ss-info", ssPath, "--sectors-out", outPath, "--dry-run"));
        Assert.False(File.Exists(outPath));

        Assert.Equal(0, RunCliExit("ss-info", ssPath, "--sectors-out", outPath));
        string exported = File.ReadAllText(outPath);
        Assert.Contains("1048576-1052671", exported, StringComparison.Ordinal);

        File.WriteAllText(outPath, "reference\n");
        Assert.Equal(1, RunCliExit("ss-info", ssPath, "--sectors-out", outPath, "-n"));
        Assert.Equal("reference\n", File.ReadAllText(outPath));
        Assert.Equal(0, RunCliExit("ss-info", ssPath, "--sectors-out", outPath, "-y"));
        Assert.Equal("reference\n", File.ReadAllText(outPath + ".old"));
    }

    // ---------------------------------------------------------------------
    // DISC-04: PFI/DMI/SS cross-validation
    // ---------------------------------------------------------------------

    [Fact]
    public void DiscInfo_PfiGeometryWarnings_AndLayerBreakValidation()
    {
        const long gameOffset = 0x0FD90000;
        long length = XgdTables.RedumpIsoLength[5];
        string image = CreateRedumpImage(5, 1, gameOffset, length, "2009011416000000",
            (0x100000, 0x100FFF));
        long pfiOffset = gameOffset - 0x1800;
        using (FileStream fs = new(image, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            byte[] pfi = new byte[Constants.SectorSize];
            fs.Seek(pfiOffset, SeekOrigin.Begin);
            fs.ReadExactly(pfi);
            pfi[0] = 0x02; // part version 2, book type 0
            pfi[1] = 0xAB; // disc size A, max rate B
            pfi[2] = 0xC5; // reserved + layerCount2 + layerType 5, path unset
            pfi[3] = 0x23; // linear 2, track 3
            pfi[0x10] = 0x81; // BCA + reserved bits
            WriteUInt24BigEndian(pfi.AsSpan(13, 3), 0x2033AF); // wrong layer break for XGD2
            fs.Seek(pfiOffset, SeekOrigin.Begin);
            fs.Write(pfi);
        }

        XisoDiscLayout info = XisoDiscInfo.Read(image);
        string all = string.Join("\n", info.Warnings);
        Assert.Contains("part version", all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("book type", all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("maximum rate", all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("disc size", all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("layer type", all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path bit unset", all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("layer count", all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reserved bit", all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("track density", all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("linear density", all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("BCA bit", all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("layer break", all, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(info.Pfi);
        Assert.Equal(3, info.Pfi.TrackDensity);
        Assert.Equal(2, info.Pfi.LinearDensity);
        Assert.Equal(1, info.Pfi.Bca);
    }

    [Fact]
    public void DiscInfo_CrossValidatesDmiSsPfiAndFallsBackWhenInconclusive()
    {
        const long gameOffset = 0x0FD90000;
        long length = XgdTables.RedumpIsoLength[5];
        (long Start, long End)[] ranges = [(0x100000, 0x100FFF), (0x200000, 0x200FFF)];
        string image = CreateRedumpImage(5, 1, gameOffset, length, "2009011416000000", ranges);
        string dir = Path.GetDirectoryName(image)!;
        byte[] media = Convert.FromHexString("4F24FBB52FD1F0B37DC7ACDE4CB283E9");
        byte[] ss = CreateXgd2SecuritySector(ranges, length / 2048, media);
        byte[] dmi = CreateXgd2Dmi("4F24FBB52FD1F0B37DC7ACDE4CB283E9", "MS232924W0AF11",
            "B92884797F24F5B8"); // Wave 3
        File.WriteAllBytes(Path.Combine(dir, "SS.bin"), ss);
        File.WriteAllBytes(Path.Combine(dir, "DMI.bin"), dmi);

        XisoDiscLayout clean = XisoDiscInfo.Read(image);
        Assert.NotNull(clean.Dmi);
        Assert.NotNull(clean.SecuritySector);
        Assert.Equal(Path.Combine(dir, "SS.bin"), clean.SecuritySectorSidecarPath);
        Assert.Equal(Path.Combine(dir, "DMI.bin"), clean.DmiSidecarPath);
        Assert.DoesNotContain(clean.Warnings, w => w.Contains("PFI layer break", StringComparison.Ordinal));
        Assert.DoesNotContain(clean.Warnings, w => w.Contains("SS PFI data start LBA", StringComparison.Ordinal));
        Assert.DoesNotContain(clean.Warnings, w => w.Contains("SS PFI data final LBA", StringComparison.Ordinal));
        Assert.DoesNotContain(clean.Warnings, w => w.Contains("inconsistent with detected disc wave",
            StringComparison.Ordinal));
        Assert.DoesNotContain(clean.Warnings, w => w.Contains("does not match security-sector Media ID",
            StringComparison.Ordinal));

        // Wrong DMI PFI CRC (XGD3 common) against XGD2 Wave 3.
        byte[] wrongDmi = CreateXgd2Dmi("4F24FBB52FD1F0B37DC7ACDE4CB283E9", "MS232924W0AF11",
            "26FB858A0FC5ED02");
        File.WriteAllBytes(Path.Combine(dir, "DMI.bin"), wrongDmi);
        XisoDiscLayout wrongCrc = XisoDiscInfo.Read(image);
        Assert.Contains(wrongCrc.Warnings, w => w.Contains("inconsistent with detected disc wave",
            StringComparison.Ordinal));
        Assert.Contains(wrongCrc.Warnings, w => w.Contains("implies layer break", StringComparison.Ordinal));

        // Mismatched SS PFI data start/final and layer break.
        byte[] badSs = (byte[])ss.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(badSs.AsSpan(4, 4), 196608u + 12345u);
        BinaryPrimitives.WriteUInt32BigEndian(badSs.AsSpan(8, 4), 196608u + 1000u);
        File.WriteAllBytes(Path.Combine(dir, "SS.bin"), badSs);
        XisoDiscLayout badSsLayout = XisoDiscInfo.Read(image);
        Assert.Contains(badSsLayout.Warnings, w => w.Contains("SS PFI data start LBA", StringComparison.Ordinal));
        Assert.Contains(badSsLayout.Warnings, w => w.Contains("SS PFI data final LBA", StringComparison.Ordinal));

        // SS range duplicate and CPR_MAI mismatch warnings.
        byte[] corruptedSs = (byte[])ss.Clone();
        corruptedSs[0x730 + 3] ^= 0x01;
        corruptedSs[0x2D0] ^= 0xFF;
        SecuritySectorInfo corrupted = XisoSecuritySector.Parse(corruptedSs);
        Assert.Contains(corrupted.Warnings, w => w.Contains("Duplicated SS range does not match",
            StringComparison.Ordinal));
        Assert.Contains(corrupted.Warnings, w => w.Contains("CPR_MAI mismatch", StringComparison.Ordinal));

        // Fallback inference only when the image size/layout is inconclusive.
        string plain = CreateIsoFromDir("plain.iso", static src =>
            File.WriteAllText(Path.Combine(src, "a.txt"), "hello"));
        string plainDir = Path.GetDirectoryName(plain)!;
        File.WriteAllBytes(Path.Combine(plainDir, "DMI.bin"), dmi);
        XisoDiscLayout fallback = XisoDiscInfo.Read(plain);
        Assert.Equal("XGD2", fallback.XgdType);
        Assert.Equal("XGD2 Wave 3+", fallback.Wave);
        Assert.Contains(fallback.Warnings, w => w.Contains("inferred", StringComparison.Ordinal) &&
                                                w.Contains("lower confidence", StringComparison.Ordinal));
        Assert.NotNull(fallback.Dmi);
    }

    [Fact]
    public void Dmi_MediaIdAndXeMidConsistencyWarnings()
    {
        byte[] dmi = CreateXgd2Dmi("00000000000000000000000000000000", string.Empty,
            "B92884797F24F5B8");
        DiscManufacturingInfo info = XisoDmi.Parse(dmi);
        Assert.Contains(info.Warnings, w => w.Contains("Media ID is empty", StringComparison.Ordinal));
        Assert.Contains(info.Warnings, w => w.Contains("XeMID is empty", StringComparison.Ordinal));
    }

    [Fact]
    public void SyntheticXgd1AndXgd3SecuritySectors_ParseGeometry()
    {
        (long Start, long End)[] ranges1 = Enumerable.Range(0, 16)
            .Select(static i => ((long)(0x100000 + (i * 0x10000)), (long)(0x100000 + (i * 0x10000) + 0xFFF)))
            .ToArray();
        byte[] xgd1 = CreateXgd1SecuritySector(ranges1);
        SecuritySectorInfo info1 = XisoSecuritySector.Parse(xgd1);
        Assert.True(info1.IsValid);
        Assert.Equal(1, info1.XgdType);
        Assert.Equal(0x2033AFu, info1.LayerBreakRaw);
        Assert.Equal(16, info1.SecuritySectorRanges.Count);
        Assert.NotNull(info1.Pfi);
        Assert.Equal(0xD, info1.Pfi.BookType);
        Assert.Equal(XgdTables.XisoOffset[0] / 2048, info1.Pfi.LbaDataStart);
        Assert.Equal(XgdTables.XisoOffset[0] / 2048 + (XgdTables.XisoLength[0] / 2048) - 1,
            info1.Pfi.LbaDataFinal);

        byte[] xgd3 = CreateXgd3SecuritySector([(0x100000, 0x100FFF)]);
        SecuritySectorInfo info3 = XisoSecuritySector.Parse(xgd3);
        Assert.True(info3.IsValid);
        Assert.Equal(3, info3.XgdType);
        Assert.Equal(0x238E0Fu, info3.LayerBreakRaw);
        Assert.NotNull(info3.Pfi);
        Assert.Equal(0xE, info3.Pfi.BookType);
        Assert.Equal(XgdTables.XisoOffset[3] / 2048, info3.Pfi.LbaDataStart);
        Assert.Equal(XgdTables.XisoOffset[3] / 2048 + (XgdTables.XisoLength[3] / 2048) - 1,
            info3.Pfi.LbaDataFinal);
    }

    // ---------------------------------------------------------------------
    // DISC-06: sidecar discovery / ambiguity / companions
    // ---------------------------------------------------------------------

    [Fact]
    public void Sidecars_DiscoveryPrecedenceAmbiguityAndCompanions()
    {
        string dir = TempDir("xiso_discovery");
        string image = Path.Combine(dir, "game.xiso");
        File.WriteAllBytes(image, [0]);
        string dmi = Path.Combine(dir, "DMI.bin");
        File.WriteAllBytes(dmi, [1]);
        string ss = Path.Combine(dir, "SS.bin");
        File.WriteAllBytes(ss, [2]);
        string video = Path.Combine(dir, "game.video.iso");
        File.WriteAllBytes(video, [3]);
        string filler = Path.Combine(dir, "game.filler");
        File.WriteAllBytes(filler, [4]);
        string seed = Path.Combine(dir, "game.seed");
        File.WriteAllBytes(seed, [5]);
        string update = Path.Combine(dir, "su20076000_00000000");
        File.WriteAllBytes(update, [6]);

        XisoSidecarDiscovery discovered = XisoSidecars.Discover(image);
        Assert.Equal(dmi, discovered.DmiPath);
        Assert.Equal(ss, discovered.SecuritySectorPath);
        Assert.Equal(video, discovered.VideoPath);
        Assert.Equal(filler, discovered.FillerPath);
        Assert.Equal(seed, discovered.SeedPath);
        Assert.Equal(update, discovered.UpdatePath);
        Assert.Empty(discovered.Ambiguities);

        // Explicit option wins over discovered sibling.
        string explicitSs = Path.Combine(dir, "custom.ss");
        File.WriteAllBytes(explicitSs, [7]);
        XisoSidecarDiscovery explicitChoice = XisoSidecars.Resolve(image, securitySectorPath: explicitSs);
        Assert.Equal(explicitSs, explicitChoice.SecuritySectorPath);

        // Multiple patterned candidates are ambiguous and not selected.
        File.Delete(ss);
        string ssA = Path.Combine(dir, "SS_AAAAAAAA.bin");
        string ssB = Path.Combine(dir, "SS_BBBBBBBB.bin");
        File.WriteAllBytes(ssA, [8]);
        File.WriteAllBytes(ssB, [9]);
        XisoSidecarDiscovery ambiguous = XisoSidecars.Discover(image);
        Assert.Null(ambiguous.SecuritySectorPath);
        Assert.Contains(ambiguous.Ambiguities, a => a.Contains("Multiple security-sector sidecars",
            StringComparison.Ordinal));

        // Missing explicit sidecar produces an actionable warning.
        XisoSidecarDiscovery missing = XisoSidecars.Resolve(image,
            dmiPath: Path.Combine(dir, "missing-dmi.bin"));
        Assert.Null(missing.DmiPath);
        Assert.Contains(missing.Warnings, w => w.Contains("not found", StringComparison.Ordinal) &&
                                               w.Contains("missing-dmi.bin", StringComparison.Ordinal));
    }

    [Fact]
    public void DiscInfo_AmbiguousSidecarsAreReportedNotUsed()
    {
        string iso = CreateIsoFromDir("game.iso", static src =>
            File.WriteAllText(Path.Combine(src, "a.txt"), "hello"));
        string isoDir = Path.GetDirectoryName(iso)!;
        byte[] ssA = CreateXgd2SecuritySector([(0x100000, 0x100FFF)], XgdTables.RedumpIsoLength[5] / 2048,
            Convert.FromHexString("4F24FBB52FD1F0B37DC7ACDE4CB283E9"));
        byte[] ssB = (byte[])ssA.Clone();
        ssB[0x660] = 0;
        File.WriteAllBytes(Path.Combine(isoDir, "SS_AAAAAAAA.bin"), ssA);
        File.WriteAllBytes(Path.Combine(isoDir, "SS_BBBBBBBB.bin"), ssB);

        XisoDiscLayout ambiguous = XisoDiscInfo.Read(iso);
        Assert.Null(ambiguous.SecuritySectorSidecarPath);
        Assert.Null(ambiguous.SecuritySector);
        Assert.Contains(ambiguous.Warnings, w => w.Contains("Multiple security-sector sidecars",
            StringComparison.Ordinal));

        string explicitSs = Path.Combine(isoDir, "SS_AAAAAAAA.bin");
        XisoDiscLayout explicitChoice = XisoDiscInfo.Read(iso, securitySectorsPath: null,
            skipSectors: null, quiet: true, dmiPath: null, ssPath: explicitSs);
        Assert.Equal(explicitSs, explicitChoice.SecuritySectorSidecarPath);
        Assert.NotNull(explicitChoice.SecuritySector);
    }

    [Fact]
    public void Rebuild_SecuritySectors_AcceptsSsSidecar()
    {
        long redumpLength = XgdTables.RedumpIsoLength[5];
        (long Start, long End)[] ranges = [(0x100000, 0x100FFF), (0x200000, 0x200FFF)];
        string dir = TempDir("xiso_rebuild_ss");
        string ssPath = Path.Combine(dir, "SS.bin");
        File.WriteAllBytes(ssPath, CreateXgd2SecuritySector(ranges, redumpLength / 2048,
            Convert.FromHexString("4F24FBB52FD1F0B37DC7ACDE4CB283E9")));

        int[]? parsed = SecuritySectors.ParseFile(ssPath, redumpLength, 1, quiet: true);
        Assert.NotNull(parsed);
        Assert.Equal(0x100000, Assert.Single(parsed));

        // Invalid SS sidecar is rejected with an actionable error.
        string badSs = Path.Combine(dir, "bad.ss");
        File.WriteAllBytes(badSs, new byte[2048]);
        Assert.Null(SecuritySectors.ParseFile(badSs, redumpLength, 1, quiet: true));
    }

    // ---------------------------------------------------------------------
    // Synthetic fixture builders
    // ---------------------------------------------------------------------

    private static void WriteUInt24BigEndian(Span<byte> destination, long value)
    {
        destination[0] = (byte)(value >> 16);
        destination[1] = (byte)(value >> 8);
        destination[2] = (byte)value;
    }

    private static void WriteVolumeHeader(FileStream fs, long partitionOffset)
    {
        byte[] magic = Encoding.ASCII.GetBytes(Constants.HeaderData);
        fs.Seek(partitionOffset + Constants.HeaderOffset, SeekOrigin.Begin);
        fs.Write(magic);
        Span<byte> value = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(value, 0x108);
        fs.Write(value);
        BinaryPrimitives.WriteUInt32LittleEndian(value, 2048);
        fs.Write(value);
        fs.Seek(Constants.FileTimeSize + Constants.UnusedSize, SeekOrigin.Current);
        fs.Write(magic);
    }

    private static void WritePfiForImage(FileStream fs, long offset, long length, int xgdType)
    {
        byte[] sector = new byte[Constants.SectorSize];
        int bookType = xgdType == 0 ? 0xD : 0xE;
        sector[0] = (byte)((bookType << 4) | 0x01);
        sector[1] = 0x0F;
        sector[2] = 0x31;
        sector[3] = 0x10;
        long layer0End = xgdType switch
        {
            0 => 0x2033AF,
            3 => 0x238E0F,
            _ => 0x20339F,
        };
        long totalSectors = length / Constants.SectorSize;
        long gameStart = XgdTables.XisoOffset[xgdType] / Constants.SectorSize;
        long gameLength = XgdTables.XisoLength[xgdType] / Constants.SectorSize;
        long layer0Lba = layer0End - 0x30000;
        long layer1Complement = (~(layer0End + 1)) & 0xFFFFFF;
        long dataFinalLba = Math.Min(totalSectors - 1, gameStart + gameLength - 1);
        long dataEnd = layer1Complement + (dataFinalLba - layer0Lba);
        WriteUInt24BigEndian(sector.AsSpan(5, 3), 0x30000 + gameStart);
        WriteUInt24BigEndian(sector.AsSpan(9, 3), dataEnd);
        WriteUInt24BigEndian(sector.AsSpan(13, 3), layer0End);
        fs.Seek(offset, SeekOrigin.Begin);
        fs.Write(sector);
    }

    private static void WriteEmbeddedSecuritySector(FileStream fs, long offset,
        params (long Start, long End)[] ranges)
    {
        byte[] sector = new byte[Constants.SectorSize];
        sector[1632] = (byte)ranges.Length;
        for (int i = 0; i < ranges.Length; i++)
        {
            int record = 1633 + (i * 9);
            WriteUInt24BigEndian(sector.AsSpan(record + 3, 3), ranges[i].Start);
            WriteUInt24BigEndian(sector.AsSpan(record + 6, 3), ranges[i].End);
        }

        fs.Seek(offset, SeekOrigin.Begin);
        fs.Write(sector);
    }

    private string CreateRedumpImage(int redumpType, int xgdType, long gameOffset, long length,
        string? waveTimestamp, params (long Start, long End)[] ranges)
    {
        string path = Path.Combine(TempDir("xiso_redump"), $"game_{Guid.NewGuid():N}.iso");
        using FileStream fs = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        SparseFile.Prepare(fs, length);
        WriteVolumeHeader(fs, gameOffset);
        if (waveTimestamp != null)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(waveTimestamp);
            fs.Seek(0x832D, SeekOrigin.Begin);
            fs.Write(bytes);
        }

        WritePfiForImage(fs, gameOffset - (xgdType == 3 ? 0x9800 : 0x1800), length, xgdType);
        WriteEmbeddedSecuritySector(fs, gameOffset - (xgdType == 3 ? 0x8800 : 0x800), ranges);
        _ = redumpType;
        return path;
    }

    private static byte[] CreateXgd2Dmi(string mediaIdHex, string xeMid, string pfiCrcKeyHex)
    {
        byte[] dmi = new byte[2048];
        dmi[0] = 0x02;
        BinaryPrimitives.WriteUInt64LittleEndian(dmi.AsSpan(0x10), 0x01D0A00000000000UL);
        dmi[0x18] = 2;
        Convert.FromHexString(mediaIdHex).CopyTo(dmi, 0x20);
        Encoding.ASCII.GetBytes(xeMid).CopyTo(dmi, 0x40);
        Convert.FromHexString(pfiCrcKeyHex).CopyTo(dmi, 0x7DC);
        ExpectedXboxSignature.CopyTo(dmi, 0x7E4);
        BinaryPrimitives.WriteUInt64BigEndian(dmi.AsSpan(0x7F0), 0x1234567890ABCDEFUL);
        return dmi;
    }

    private static byte[] CreateXgd2SecuritySector((long Start, long End)[] ranges, long totalSectors,
        byte[] mediaId)
    {
        byte[] data = new byte[2048];
        data[13] = 0x20;
        data[14] = 0x33;
        data[15] = 0x9F;
        data[0x4BA] = 0x02;
        data[0] = 0xE1;
        data[1] = 0x0F;
        data[2] = 0x31;
        data[3] = 0x10;
        const long layer0EndRaw = 196608 + 1913759;
        long gameStart = XgdTables.XisoOffset[1] / 2048;
        long gameSectors = XgdTables.XisoLength[1] / 2048;
        long dataFinalLba = Math.Min(totalSectors - 1, gameStart + gameSectors - 1);
        long layer1Complement = (~(layer0EndRaw + 1)) & 0xFFFFFF;
        long layer1Size = dataFinalLba - (layer0EndRaw - 196608);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4, 4), (uint)(196608 + gameStart));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), (uint)(layer1Complement + layer1Size));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12, 4), (uint)layer0EndRaw);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0x100, 4), 0x30);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0x104, 4), 0x6E0);
        byte[] cpr = [0x4D, 0x56, 0x7B, 0x55];
        cpr.CopyTo(data, 0x2D0);
        data[0x300] = 2;
        data[0x301] = 21;
        data[0x49E] = 4;
        mediaId.CopyTo(data, 0x460);
        data[0x5FA] = 2;
        data[0x65F] = 2;

        byte[] dcrt = new byte[252];
        dcrt[0] = 0x01;
        dcrt[1] = 0x01;
        BinaryPrimitives.WriteUInt32BigEndian(dcrt.AsSpan(4, 4), 0x4D567B55);
        dcrt[12] = 0x24;
        dcrt[13] = 0x02;
        BinaryPrimitives.WriteUInt32BigEndian(dcrt.AsSpan(16, 4), 0x01020304);
        dcrt[22] = 0x00;
        dcrt[23] = 0x10;
        for (int i = 2; i < 21; i++)
        {
            int offset = i * 12;
            dcrt[offset] = 0xF0;
            dcrt[offset + 1] = (byte)(i + 1);
        }

        EncryptChallengeTable(dcrt, data);

        data[0x730] = 0x07;
        data[0x731] = 0x02;
        data[0x732] = 0x00;
        data[0x733] = 0x01;
        data[0x734] = 0x02;
        data[0x735] = 0x03;
        data[0x736] = 0x04;
        data[0x737] = 0x05;
        data[0x738] = 0x06;
        data[0x200] = 0x01;
        data[0x201] = 0x02;
        data[0x202] = 0x03;
        data[0x203] = 0x04;
        data[0x204] = 0x10;
        data[0x205] = 0x00;
        data[0x206] = 0x00;
        data[0x207] = 0x10;
        data[0x208] = 0x00;

        data[0x660] = (byte)ranges.Length;
        for (int i = 0; i < ranges.Length && i < 23; i++)
        {
            int offset = 0x661 + (i * 9);
            WriteUInt24BigEndian(data.AsSpan(offset + 3, 3), ranges[i].Start);
            WriteUInt24BigEndian(data.AsSpan(offset + 6, 3), ranges[i].End);
        }

        data.AsSpan(0x661, 0xCF).CopyTo(data.AsSpan(0x730));
        return data;
    }

    private static byte[] CreateXgd1SecuritySector((long Start, long End)[] ranges)
    {
        byte[] data = new byte[2048];
        data[13] = 0x20;
        data[14] = 0x33;
        data[15] = 0xAF;
        data[0x4BA] = 0x01;
        data[0] = 0xD1;
        data[1] = 0x0F;
        data[2] = 0x31;
        data[3] = 0x10;
        const long layer0EndRaw = 0x2033AF;
        long gameStart = XgdTables.XisoOffset[0] / 2048;
        long gameSectors = XgdTables.XisoLength[0] / 2048;
        long layer1Complement = (~(layer0EndRaw + 1)) & 0xFFFFFF;
        long layer1Size = (gameStart + gameSectors - 1) - (layer0EndRaw - 196608);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4, 4), (uint)(196608 + gameStart));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), (uint)(layer1Complement + layer1Size));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12, 4), (uint)layer0EndRaw);
        byte[] cpr = [0x11, 0x22, 0x33, 0x44];
        cpr.CopyTo(data, 0x2D0);
        data[0x300] = 1;
        data[0x301] = 23;
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x41F, 8), 0x01D0A00000000000UL);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x49F, 8), 0x01D0A00000000000UL);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x5DF, 8), 0x01D0A00000000000UL);
        data[0x5FA] = 0xFF;
        data[0x65F] = 0x01;
        data[0x660] = (byte)ranges.Length;
        for (int i = 0; i < ranges.Length && i < 23; i++)
        {
            int offset = 0x661 + (i * 9);
            WriteUInt24BigEndian(data.AsSpan(offset + 3, 3), ranges[i].Start);
            WriteUInt24BigEndian(data.AsSpan(offset + 6, 3), ranges[i].End);
        }

        data.AsSpan(0x661, 0xCF).CopyTo(data.AsSpan(0x730));
        return data;
    }

    private static byte[] CreateXgd3SecuritySector((long Start, long End)[] ranges)
    {
        byte[] data = new byte[2048];
        data[13] = 0x23;
        data[14] = 0x8E;
        data[15] = 0x0F;
        data[0x4BA] = 0x02;
        data[0x20] = 0x01;
        data[0] = 0xE1;
        data[1] = 0x0F;
        data[2] = 0x31;
        data[3] = 0x10;
        const long layer0EndRaw = 0x238E0F;
        long gameStart = XgdTables.XisoOffset[3] / 2048;
        long gameSectors = XgdTables.XisoLength[3] / 2048;
        long layer1Complement = (~(layer0EndRaw + 1)) & 0xFFFFFF;
        long layer1Size = (gameStart + gameSectors - 1) - (layer0EndRaw - 196608);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4, 4), (uint)(196608 + gameStart));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), (uint)(layer1Complement + layer1Size));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12, 4), (uint)layer0EndRaw);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0x104, 4), 0x1880);
        byte[] cpr = [0x4D, 0x56, 0x7B, 0x55];
        cpr.CopyTo(data, 0x0F0);
        data[0x300] = 2;
        data[0x301] = 21;
        data[0x49E] = 4;
        data[0x5FA] = 2;
        data[0x65F] = 2;
        byte[] media = Convert.FromHexString("4F24FBB52FD1F0B37DC7ACDE4CB283E9");
        media.CopyTo(data, 0x460);

        byte[] dcrt = new byte[252];
        dcrt[0] = 0x01;
        dcrt[1] = 0x01;
        BinaryPrimitives.WriteUInt32BigEndian(dcrt.AsSpan(4, 4), 0x4D567B55);
        for (int i = 1; i < 21; i++)
        {
            int offset = i * 12;
            dcrt[offset] = 0xF0;
            dcrt[offset + 1] = (byte)(i + 1);
        }

        EncryptChallengeTable(dcrt, data);
        data[0x660] = (byte)ranges.Length;
        for (int i = 0; i < ranges.Length && i < 23; i++)
        {
            int offset = 0x661 + (i * 9);
            WriteUInt24BigEndian(data.AsSpan(offset + 3, 3), ranges[i].Start);
            WriteUInt24BigEndian(data.AsSpan(offset + 6, 3), ranges[i].End);
        }

        data.AsSpan(0x661, 0xCF).CopyTo(data.AsSpan(0x730));
        return data;
    }

    private static void EncryptChallengeTable(byte[] dcrt, byte[] data)
    {
        byte[] iv = new byte[16];
        byte[] plain = new byte[16];
        byte[] cipher = new byte[16];
        using Aes aes = Aes.Create();
        aes.Key = ChallengeKey;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using ICryptoTransform encryptor = aes.CreateEncryptor();
        for (int i = 0; i < 15; i++)
        {
            dcrt.AsSpan(i * 16, 16).CopyTo(plain);
            for (int j = 0; j < 16; j++)
                plain[j] ^= iv[j];
            encryptor.TransformBlock(plain, 0, 16, cipher, 0);
            cipher.CopyTo(data, 0x304 + (i * 16));
            cipher.CopyTo(iv, 0);
        }

        dcrt.AsSpan(240, 12).CopyTo(data.AsSpan(0x304 + (15 * 16), 12));
    }
}
