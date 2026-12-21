using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using XISOSharp.Cli;
using XISOSharp.Models;

namespace XISOSharp.Tests;

/// <summary>
/// DISC-01/DISC-02/DISC-03: DMI and full security-sector parsing, cleaning,
/// challenge-table repair and raw 2064-byte sector rebuilding.
/// </summary>
public sealed class DiscMetadataTests
{
    private static readonly byte[] ExpectedXboxSignature =
        [0x00, 0x02, 0x00, 0x00, 0x58, 0x42, 0x4F, 0x58, 0x00, 0x00, 0x00, 0x00];

    private static readonly byte[] ChallengeKey =
        [0xD1, 0xE3, 0xB3, 0x3A, 0x6C, 0x1E, 0xF7, 0x70, 0x5F, 0x6D, 0xE9, 0x3B, 0xB6, 0xC0, 0xDC, 0x71];

    [Fact]
    public void Dmi_ParseXgd1_FieldsAndTrailer()
    {
        byte[] dmi = new byte[2048];
        dmi[0] = 0x01;
        "MS13302W"u8.CopyTo(dmi.AsSpan(0x08));
        BinaryPrimitives.WriteUInt64LittleEndian(dmi.AsSpan(0x10), 0x01D0A00000000000UL);
        Convert.FromHexString("E771E4509B321F36").CopyTo(dmi, 0x7DC);
        ExpectedXboxSignature.CopyTo(dmi, 0x7E4);
        BinaryPrimitives.WriteUInt64BigEndian(dmi.AsSpan(0x7F0), 0x1234567890ABCDEFUL);

        DiscManufacturingInfo info = XisoDmi.Parse(dmi);
        Assert.True(info.IsValid);
        Assert.Equal(1, info.XgdGeneration);
        Assert.Equal("MS13302W", info.Xmid);
        Assert.Equal(0x01D0A00000000000UL, info.FileTimeRaw);
        Assert.NotNull(info.FileTime);
        Assert.True(info.HasTrailer);
        Assert.Equal("E9B8ECFE", info.PfiCrc);
        Assert.True(info.XboxSignatureValid);
        Assert.Equal(0x1234567890ABCDEFUL, info.FinalChecksum);
        Assert.Empty(info.Warnings);
    }

    [Fact]
    public void Dmi_ParseXgd2_FieldsAndWarnings()
    {
        byte[] dmi = new byte[2048];
        dmi[0] = 0x02;
        BinaryPrimitives.WriteUInt64LittleEndian(dmi.AsSpan(0x10), 0x01D0A00000000000UL);
        dmi[0x18] = 0x02;
        byte[] media = Convert.FromHexString("4F24FBB52FD1F0B37DC7ACDE4CB283E9");
        media.CopyTo(dmi, 0x20);
        "MS232924W0AF11"u8.CopyTo(dmi.AsSpan(0x40));
        Convert.FromHexString("26FB858A0FC5ED02").CopyTo(dmi, 0x7DC);
        ExpectedXboxSignature.CopyTo(dmi, 0x7E4);

        DiscManufacturingInfo info = XisoDmi.Parse(dmi);
        Assert.True(info.IsValid);
        Assert.Equal(2, info.XgdGeneration);
        Assert.Equal(2, info.XorKeyId);
        Assert.Equal("Retail", info.XorKeyName);
        Assert.Equal("4F24FBB52FD1F0B37DC7ACDE-4CB283E9", info.MediaId);
        Assert.Equal("MS232924W0AF11", info.XeMid);
        Assert.Equal("26AF4C58", info.PfiCrc);
        Assert.True(info.XboxSignatureValid);
        Assert.Empty(info.Warnings);

        // Malformed system byte, reserved data, invalid signature/time and unknown CRC.
        byte[] bad = new byte[2048];
        bad[0] = 0x7F;
        DiscManufacturingInfo invalid = XisoDmi.Parse(bad);
        Assert.False(invalid.IsValid);
        Assert.NotEmpty(invalid.Warnings);

        byte[] noisy = (byte[])dmi.Clone();
        noisy[0x01] = 0xAA;
        noisy[0x7DC] = 0x00;
        noisy[0x7E4] = 0x01;
        BinaryPrimitives.WriteUInt64LittleEndian(noisy.AsSpan(0x10), 1UL);
        DiscManufacturingInfo warnings = XisoDmi.Parse(noisy);
        Assert.Contains(warnings.Warnings, w => w.Contains("reserved", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(warnings.Warnings, w => w.Contains("PFI CRC", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(warnings.Warnings, w => w.Contains("signature", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(warnings.Warnings, w => w.Contains("FILETIME", StringComparison.OrdinalIgnoreCase));
        Assert.Throws<InvalidDataException>(() => XisoDmi.Parse(new byte[100]));
    }

    [Fact]
    public void SecuritySector_Clean_ProfilesAndErrors()
    {
        byte[] xgd2 = new byte[2048];
        xgd2[13] = 0x20;
        xgd2[14] = 0x33;
        xgd2[15] = 0x9F;
        xgd2[0x200] = 0x42;

        byte[] redump = XisoSecuritySector.Clean(xgd2);
        Assert.Equal(0x01, redump[552]);
        Assert.Equal(0x00, redump[555]);
        Assert.Equal(0x00, redump[564]);
        Assert.Equal(0x00, redump[582]);
        Assert.Equal(0x01, redump[580]);

        byte[] ssv2 = XisoSecuritySector.Clean(xgd2, ssv2: true);
        Assert.Equal(0x01, ssv2[555]);
        Assert.Equal(0x5B, ssv2[564]);
        Assert.Equal(0xB5, ssv2[573]);
        Assert.Equal(0x0F, ssv2[582]);
        Assert.Equal(0x01, ssv2[583]);

        byte[] xgd1 = new byte[2048];
        xgd1[13] = 0x20;
        xgd1[14] = 0x33;
        xgd1[15] = 0xAF;
        xgd1[0x200] = 0x99;
        Assert.Equal(0x99, XisoSecuritySector.Clean(xgd1)[0x200]);
        Assert.Equal(0x00, XisoSecuritySector.Clean(xgd1, fix: true)[0x200]);
        Assert.Equal(0x00, XisoSecuritySector.Clean(xgd1, fix: true)[0x2CF]);

        byte[] xgd3 = new byte[2048];
        xgd3[13] = 0x23;
        xgd3[14] = 0x8E;
        xgd3[15] = 0x0F;
        xgd3[0x20] = 0x01;
        byte[] cleaned3 = XisoSecuritySector.Clean(xgd3);
        Assert.Equal(0x01, cleaned3[72]);
        Assert.Equal(0x0F, cleaned3[99]);
        Assert.Equal(0x01, cleaned3[103]);

        byte[] xgd3Blank = (byte[])xgd3.Clone();
        xgd3Blank[0x20] = 0x00;
        byte[] cleanedBlank = XisoSecuritySector.Clean(xgd3Blank);
        Assert.Equal(0x01, cleanedBlank[552]);
        Assert.Equal(0x0F, cleanedBlank[579]);

        Assert.Throws<InvalidDataException>(() => XisoSecuritySector.Clean(new byte[100]));
        Assert.Throws<InvalidDataException>(() => XisoSecuritySector.Clean(new byte[2048]));
    }

    [Fact]
    public void SecuritySector_Parse_ValidXgd2Structure()
    {
        byte[] ss = CreateXgd2SecuritySector();
        SecuritySectorInfo info = XisoSecuritySector.Parse(ss);
        Assert.True(info.IsValid);
        Assert.Equal(2, info.XgdType);
        Assert.Equal("Xbox 360 (XGD2)", info.System);
        Assert.Equal("4D567B55", info.CprMaiHex);
        Assert.Equal(2, info.CcrtVersion);
        Assert.Equal(21, info.CcrtCount);
        Assert.Equal(21, info.EncryptedChallengeCount);
        Assert.Equal(21, info.Challenges.Count);
        Assert.Equal(1, info.Challenges[0].ChallengeType);
        Assert.Equal(0x24, info.Challenges[1].ChallengeType);
        Assert.Equal(0x01020304u, info.Challenges[1].ChallengeData);
        Assert.Single(info.ResponseEntries);
        Assert.Equal("4D567B55", info.CprMaiHex);
        Assert.Equal("D2D2FEE254B8C0A173CA9FA4-44C47D22", info.MediaId);
        Assert.True(info.DuplicateRangesMatch);
        Assert.Equal(8, info.SsCrc32.Length);
        Assert.Equal("Cleaned Kreon-style SS (Redump hash)", XisoSecuritySector.Parse(
            XisoSecuritySector.Clean(ss)).Profile);
    }

    [Fact]
    public void SecuritySector_AngleDistance_WrapsAcrossZero()
    {
        // 359 deg -> 0 deg is a 1 deg difference; the old modulo expression produced 359 deg.
        byte[] wrapped = CreateXgd2SecuritySector(challengeAngle: 359, responseAngle: 0, responseAngle2: 0);
        SecuritySectorInfo info = XisoSecuritySector.Parse(wrapped);

        Assert.True(info.IsValid);
        Assert.DoesNotContain(info.Warnings, w => w.Contains("varies significantly", StringComparison.Ordinal));
        SecurityResponseEntry response = Assert.Single(info.ResponseEntries);
        Assert.Equal(0, response.Angle);
        Assert.Equal(359, info.Challenges[1].Angle);
    }

    [Fact]
    public void SecuritySector_Repair_FixesMismatchedResponseTable()
    {
        byte[] original = CreateXgd2SecuritySector();
        byte[] tampered = (byte[])original.Clone();
        // Corrupt the response CD in the response data table at 0x200.
        tampered[0x200] = 0xDE;
        tampered[0x201] = 0xAD;
        tampered[0x202] = 0xBE;
        tampered[0x203] = 0xEF;
        // Keep the decrypted response CD comparison mismatch, and make the
        // angle field valid for a 0x24 entry.
        byte[] repaired = XisoSecuritySector.Repair(tampered);
        Assert.Equal(0x01, repaired[0x200]);
        Assert.Equal(0x02, repaired[0x201]);
        Assert.Equal(0x03, repaired[0x202]);
        Assert.Equal(0x04, repaired[0x203]);
        Assert.Equal(original.AsSpan(0x204, 5).ToArray(), repaired.AsSpan(0x204, 5).ToArray());
        Assert.Throws<InvalidDataException>(() => XisoSecuritySector.Repair(new byte[100]));
    }

    [Fact]
    public void SecuritySector_Repair_RejectsXgd1AndBadMarkers()
    {
        byte[] xgd1 = new byte[2048];
        xgd1[13] = 0x20;
        xgd1[14] = 0x33;
        xgd1[15] = 0xAF;
        Assert.Throws<InvalidDataException>(() => XisoSecuritySector.Repair(xgd1));

        byte[] ss = CreateXgd2SecuritySector();
        byte[] badVersion = (byte[])ss.Clone();
        badVersion[0x300] = 3;
        Assert.Throws<InvalidDataException>(() => XisoSecuritySector.Repair(badVersion));

        byte[] contaminated = (byte[])ss.Clone();
        contaminated[0x11] = 1;
        Assert.Throws<InvalidDataException>(() => XisoSecuritySector.Repair(contaminated));
    }

    [Fact]
    public void SecuritySector_Rebuild_FromRaw2064Sector()
    {
        byte[] ss = CreateXgd2SecuritySector();
        byte[] raw = new byte[2064];
        byte[] cpr = [0x4D, 0x56, 0x7B, 0x55];
        cpr.CopyTo(raw, 0x07);
        ss.CopyTo(raw, 0x0C);
        // Scrambled index table = cpr repeated (XOR with cpr => all-zero indices),
        // and a zero source range table => rebuilt ranges are all zero.
        raw.AsSpan(0x0C + 0x661, 0xCF).Clear();
        for (int i = 0; i < 0xD0; i++)
            raw[0x0C + 0x730 + i] = cpr[i % 4];

        byte[] rebuilt = XisoSecuritySector.Rebuild(raw);
        Assert.Equal(2048, rebuilt.Length);
        SecuritySectorInfo info = XisoSecuritySector.Parse(rebuilt);
        Assert.True(info.IsValid);
        Assert.Equal(2, info.XgdType);
        Assert.True(info.DuplicateRangesMatch);
        Assert.Equal(XisoSecuritySector.Clean(rebuilt, ssv2: true), rebuilt);
        Assert.Throws<InvalidDataException>(() => XisoSecuritySector.Rebuild(new byte[10]));
    }

    [Fact]
    public void Cli_SsTransform_RejectsYesNoConflict_AndEmitsJsonOnlyAfterWrite()
    {
        string root = Path.Combine(Path.GetTempPath(), $"xiso_ss_transform_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string ssPath = Path.Combine(root, "SS.bin");
            File.WriteAllBytes(ssPath, CreateXgd2SecuritySector());

            using (LogCapture capture = new())
            {
                Assert.Equal(1, Program.Main(["clean-ss", ssPath, "-y", "-n"]));
                Assert.Contains("Cannot use both", capture.Output, StringComparison.Ordinal);
            }

            string outPath = Path.Combine(root, "out.bin");
            File.WriteAllBytes(outPath, [1, 2, 3]);
            using (LogCapture capture = new())
            {
                Assert.Equal(1, Program.Main(["repair-ss", ssPath, "-o", outPath, "-n", "--json"]));
                Assert.Equal(string.Empty, capture.OutOnly);
            }

            Assert.Equal([1, 2, 3], File.ReadAllBytes(outPath));

            using (LogCapture capture = new())
            {
                Assert.Equal(0, Program.Main(["repair-ss", ssPath, "-o", outPath, "-y", "--json"]));
                using JsonDocument doc = JsonDocument.Parse(capture.OutOnly);
                Assert.Equal("repair-ss", doc.RootElement.GetProperty("command").GetString());
                Assert.True(doc.RootElement.GetProperty("written").GetBoolean());
                Assert.Equal(outPath, doc.RootElement.GetProperty("output").GetString());
            }

            using (LogCapture capture = new())
            {
                Assert.Equal(0, Program.Main(["clean-ss", ssPath, "--dry-run", "--json"]));
                using JsonDocument doc = JsonDocument.Parse(capture.OutOnly);
                Assert.False(doc.RootElement.GetProperty("written").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("dryRun").GetBoolean());
                Assert.False(doc.RootElement.TryGetProperty("output", out _));
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort.
            }
        }
    }

    [Fact]
    public void ExecutableMetadata_ExtendedFields()
    {
        byte[] xbeBytes = XbeInfoTests.BuildXbe();
        BinaryPrimitives.WriteUInt32LittleEndian(xbeBytes.AsSpan(0x110), 0x400);
        BinaryPrimitives.WriteUInt32LittleEndian(xbeBytes.AsSpan(0x114), 0x3A2B1C00);
        XbeInfo? xbe = XisoReader.GetXbeInfo(xbeBytes, "default.xbe");
        Assert.NotNull(xbe);
        Assert.Equal(0x3A2B1C00u, xbe.XbeTimestamp);
        Assert.Equal(0x400u, xbe.HeaderSize);
        Assert.Equal(0x400u, xbe.CertificateOffset);
        Assert.True(xbe.CertificateOffsetMatchesHeaderSize);
        Assert.Equal("MS-004", xbe.TitleIdDisplay);

        byte[] xexBytes = XexInfoTests.BuildXex2();
        byte[] mediaId = Convert.FromHexString("77751590BCEFA203731B6A070E6FB1CE");
        mediaId.CopyTo(xexBytes, 0x300 + 0x140);
        XexInfo? xex = XisoReader.GetXexInfo(xexBytes, "default.xex");
        Assert.NotNull(xex);
        Assert.Equal("77751590BCEFA203731B6A07-0E6FB1CE", xex.CertificateMediaId);
        Assert.Equal("NTSC/J, Excluding China", xex.RegionNames);
        Assert.Equal(2u, xex.BaseVersion);
        Assert.Equal(0u, xex.SavegameId);
        Assert.Equal("Region Free", XexInfo.FormatRegionNames(0xFFFFFFFF));
    }

    [Fact]
    public void Cli_MetadataVerbs_AndDiscInfoSidecars()
    {
        string root = Path.Combine(Path.GetTempPath(), $"xiso_disc_meta_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            byte[] dmi = new byte[2048];
            dmi[0] = 0x02;
            BinaryPrimitives.WriteUInt64LittleEndian(dmi.AsSpan(0x10), 0x01D0A00000000000UL);
            dmi[0x18] = 2;
            Convert.FromHexString("4F24FBB52FD1F0B37DC7ACDE4CB283E9").CopyTo(dmi, 0x20);
            "MS232924W0AF11"u8.CopyTo(dmi.AsSpan(0x40));
            Convert.FromHexString("26FB858A0FC5ED02").CopyTo(dmi, 0x7DC);
            ExpectedXboxSignature.CopyTo(dmi, 0x7E4);
            string dmiPath = Path.Combine(root, "DMI.bin");
            File.WriteAllBytes(dmiPath, dmi);

            byte[] ss = CreateXgd2SecuritySector();
            string ssPath = Path.Combine(root, "SS.bin");
            File.WriteAllBytes(ssPath, ss);

            using (LogCapture capture = new())
            {
                Assert.Equal(0, Program.Main(["dmi-info", dmiPath]));
                Assert.Contains("Xbox 360", capture.Output, StringComparison.Ordinal);
                Assert.Contains("4F24FBB52FD1F0B37DC7ACDE-4CB283E9", capture.Output, StringComparison.Ordinal);
            }

            using (LogCapture capture = new())
            {
                Assert.Equal(0, Program.Main(["dmi-info", dmiPath, "--json"]));
                using JsonDocument doc = JsonDocument.Parse(capture.OutOnly);
                Assert.Equal("dmi-info", doc.RootElement.GetProperty("command").GetString());
                Assert.Equal("26AF4C58", doc.RootElement.GetProperty("pfiCrc").GetString());
            }

            using (LogCapture capture = new())
            {
                Assert.Equal(0, Program.Main(["ss-info", ssPath]));
                Assert.Contains("4D567B55", capture.Output, StringComparison.Ordinal);
                Assert.Contains("Xbox 360 (XGD2)", capture.Output, StringComparison.Ordinal);
            }

            using (LogCapture capture = new())
            {
                Assert.Equal(0, Program.Main(["ss-info", ssPath, "--json"]));
                using JsonDocument doc = JsonDocument.Parse(capture.OutOnly);
                Assert.Equal("ss-info", doc.RootElement.GetProperty("command").GetString());
                Assert.Equal("4D567B55", doc.RootElement.GetProperty("cprMai").GetString());
                Assert.True(doc.RootElement.GetProperty("duplicateRangesMatch").GetBoolean());
            }

            byte[] before = File.ReadAllBytes(ssPath);
            Assert.Equal(0, Program.Main(["clean-ss", ssPath, "--dry-run"]));
            Assert.Equal(before, File.ReadAllBytes(ssPath));
            Assert.Equal(0, Program.Main(["clean-ss", ssPath, "--ssv2", "--no-backup"]));
            Assert.False(File.Exists(ssPath + ".old"));
            Assert.Equal(0, Program.Main(["repair-ss", ssPath, "-o", Path.Combine(root, "repaired.bin")]));
            Assert.True(File.Exists(Path.Combine(root, "repaired.bin")));

            byte[] raw = new byte[2064];
            byte[] cpr = [0x4D, 0x56, 0x7B, 0x55];
            cpr.CopyTo(raw, 0x07);
            ss.CopyTo(raw, 0x0C);
            raw.AsSpan(0x0C + 0x661, 0xCF).Clear();
            for (int i = 0; i < 0xD0; i++)
                raw[0x0C + 0x730 + i] = cpr[i % 4];
            string rawPath = Path.Combine(root, "raw2064.bin");
            File.WriteAllBytes(rawPath, raw);
            string rebuiltPath = Path.Combine(root, "rebuilt-ss.bin");
            Assert.Equal(0, Program.Main(["rebuild-ss", rawPath, "-o", rebuiltPath]));
            Assert.Equal(2048, new FileInfo(rebuiltPath).Length);

            // disc-info discovers sibling DMI.bin/SS.bin sidecars and embeds them
            // in JSON output.
            string source = Path.Combine(root, "src");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "a.txt"), "hello");
            string isoDir = Path.Combine(root, "iso");
            Directory.CreateDirectory(isoDir);
            Assert.Equal(0, XisoWriter.CreateXiso(source, isoDir, null, null, out string? iso, "game.iso", null));
            Assert.NotNull(iso);
            string imageDir = Path.GetDirectoryName(iso)!;
            File.Copy(dmiPath, Path.Combine(imageDir, "DMI.bin"), overwrite: true);
            File.Copy(ssPath, Path.Combine(imageDir, "SS.bin"), overwrite: true);
            using (LogCapture capture = new())
            {
                Assert.Equal(0, Program.Main(["disc-info", iso, "--json"]));
                using JsonDocument doc = JsonDocument.Parse(capture.OutOnly);
                Assert.Equal("dmi-info", doc.RootElement.GetProperty("dmi").GetProperty("command").GetString());
                Assert.Equal("ss-info",
                    doc.RootElement.GetProperty("securitySector").GetProperty("command").GetString());
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort.
            }
        }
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

        internal string Output => string.Concat(_out, _err);
        internal string OutOnly => _out.ToString();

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

    private static byte[] CreateXgd2SecuritySector(int challengeAngle = 0x0010,
        int responseAngle = 0x0010, int responseAngle2 = 0x0010)
    {
        byte[] data = new byte[2048];
        data[13] = 0x20;
        data[14] = 0x33;
        data[15] = 0x9F;
        data[0x4BA] = 0x02;
        // PFI fields in SS: version 1, book 0xE, max rate 0xF, size 0,
        // layer type 1, path 1, layer count bits 01, densities 0/1.
        data[0] = 0xE1;
        data[1] = 0x0F;
        data[2] = 0x31;
        data[3] = 0x10;
        // PFI data area: game partition start .. game partition end - 1.
        const long gameStart = 0x0FD90000L / 2048;
        const long gameSectors = 0x1B3880000L / 2048;
        const long layer0EndRaw = 196608 + 1913759;
        long layer1Complement = (~(layer0EndRaw + 1)) & 0xFFFFFF;
        long layer1Size = (gameStart + gameSectors - 1) - (layer0EndRaw - 196608);
        long dataFinalRaw = layer1Complement + layer1Size;
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4, 4), (uint)(196608 + gameStart));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), (uint)dataFinalRaw);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12, 4), (uint)layer0EndRaw);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0x100, 4), 0x30);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0x104, 4), 0x6E0);

        byte[] cpr = [0x4D, 0x56, 0x7B, 0x55];
        cpr.CopyTo(data, 0x2D0);
        data[0x300] = 2;
        data[0x301] = 21;
        data[0x49E] = 4;
        data[0x460] = 0xD2;
        data[0x461] = 0xD2;
        data[0x462] = 0xFE;
        data[0x463] = 0xE2;
        data[0x464] = 0x54;
        data[0x465] = 0xB8;
        data[0x466] = 0xC0;
        data[0x467] = 0xA1;
        data[0x468] = 0x73;
        data[0x469] = 0xCA;
        data[0x46A] = 0x9F;
        data[0x46B] = 0xA4;
        data[0x46C] = 0x44;
        data[0x46D] = 0xC4;
        data[0x46E] = 0x7D;
        data[0x46F] = 0x22;
        data[0x5FA] = 2;
        data[0x65F] = 2;

        // Plaintext 252-byte challenge table: 21 entries (12 bytes each).
        byte[] dcrt = new byte[252];
        dcrt[0] = 0x01;
        dcrt[1] = 0x01;
        BinaryPrimitives.WriteUInt32BigEndian(dcrt.AsSpan(4, 4), 0x4D567B55);
        dcrt[12] = 0x24;
        dcrt[13] = 0x02;
        BinaryPrimitives.WriteUInt32BigEndian(dcrt.AsSpan(12 + 4, 4), 0x01020304);
        // Angle is stored in the final big-endian 2 bytes of the 12-byte record.
        dcrt[12 + 10] = (byte)(challengeAngle >> 8);
        dcrt[12 + 11] = (byte)challengeAngle;
        for (int i = 2; i < 21; i++)
        {
            int offset = i * 12;
            dcrt[offset] = 0xF0;
            dcrt[offset + 1] = (byte)(i + 1);
        }

        EncryptChallengeTable(dcrt, data);

        // Response table entry 0: RT 0x07 (matches CT 0x24), CID 0x02, data at 0x200.
        data[0x730] = 0x07;
        data[0x731] = 0x02;
        data[0x732] = 0x00;
        data[0x733] = 0x01;
        data[0x734] = 0x02;
        data[0x735] = 0x03;
        data[0x736] = 0x04;
        data[0x737] = 0x05;
        data[0x738] = 0x06;
        // Challenge-response data for entry 0: CD and response angles.
        data[0x200] = 0x01;
        data[0x201] = 0x02;
        data[0x202] = 0x03;
        data[0x203] = 0x04;
        data[0x204] = (byte)responseAngle;
        data[0x205] = (byte)(responseAngle >> 8);
        data[0x206] = 0x00;
        data[0x207] = (byte)responseAngle2;
        data[0x208] = (byte)(responseAngle2 >> 8);
        // Duplicate the range table at 0x661..0x730.
        data.AsSpan(0x730, 0xCF).CopyTo(data.AsSpan(0x661));

        // Ensure a clean range count byte / valid range entry.
        data[0x660] = 1;
        // Range entry 0 at 0x661: bytes 3..9 = PSN start/end with 4096 sectors.
        data[0x661 + 3] = 0x04;
        data[0x661 + 4] = 0xA8;
        data[0x661 + 5] = 0x50;
        data[0x661 + 6] = 0x04;
        data[0x661 + 7] = 0xA8;
        data[0x661 + 8] = 0x4F;
        // Copy the completed range table to the duplicate.
        data.AsSpan(0x661, 0xCF).CopyTo(data.AsSpan(0x730));
        // Re-apply the response table entry 0 fields (it is also range-table copy).
        // Keep the duplicate range table's first 9 bytes identical to the real table.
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
