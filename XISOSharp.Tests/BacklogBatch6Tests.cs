using System.Security.Cryptography;
using System.Text.Json;
using XISOSharp.Cli;
using XISOSharp.Models;
using XISOSharp.TestDataGenerator;

namespace XISOSharp.Tests;

/// <summary>
/// FMT-01 XRD metadata generation: XML/binary model, Redump/XGD detection,
/// certificates, file/directory tables, serialization and validation.
/// </summary>
[Collection("Sequential")]
public sealed class BacklogBatch6Tests : IDisposable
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

    private string CreateStandaloneXiso(Action<string> populate)
    {
        string work = CreateTempDir("xiso_xrd_src");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        populate(src);
        string iso = Path.Combine(work, "game.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(src, iso, fileTime: 0));
        return iso;
    }

    private string CreateSparseRedump(string xisoPath, int redumpTypeIndex, int xisoTypeIndex)
    {
        string work = CreateTempDir("xiso_xrd_redump");
        string redump = Path.Combine(work, $"game{redumpTypeIndex}.iso");
        byte[] xiso = File.ReadAllBytes(xisoPath);
        using FileStream fs = new(redump, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        fs.SetLength(XgdTables.RedumpIsoLength[redumpTypeIndex]);
        fs.Seek(XgdTables.XisoOffset[xisoTypeIndex], SeekOrigin.Begin);
        fs.Write(xiso);
        return redump;
    }

    [Fact]
    public void Xrd_StandaloneXiso_HasUnknownMarkersAndValidStructure()
    {
        string iso = CreateStandaloneXiso(src =>
        {
            File.WriteAllBytes(Path.Combine(src, "default.xbe"), SyntheticXbe.BuildWithImages());
            Directory.CreateDirectory(Path.Combine(src, "sub"));
            File.WriteAllText(Path.Combine(src, "sub", "data.txt"), "data");
        });

        XisoXrdDocument doc = XisoXrd.Build(iso);
        Assert.False(doc.IsRedumpDump);
        Assert.Equal(2, doc.Version);
        Assert.Equal((byte)0xFF, doc.XgdType);
        Assert.Equal((byte)0xFF, doc.XgdSubtype);
        Assert.Equal("Unknown", doc.XgdTypeName);
        Assert.Equal("MS00400?", doc.Ringcode);
        Assert.Null(doc.XboxCertificate);
        Assert.Null(doc.Xbox360Certificate);
        Assert.Contains(doc.Warnings, w => w.Contains("not a plain known-size Redump", StringComparison.Ordinal));
        Assert.Equal(2, doc.Files.Count);
        XisoXrdFileEntry xbe = doc.Files.Single(f =>
            string.Equals(f.Path, "/default.xbe", StringComparison.Ordinal));
        EntryInfo xbeEntry = XisoReader.GetEntryInfo(iso, "/default.xbe")!;
        Assert.Equal(xbeEntry.StartSector, xbe.Offset);
        Assert.Equal((ulong)new FileInfo(Path.Combine(Path.GetDirectoryName(iso)!, "src", "default.xbe")).Length,
            xbe.Size);
        Assert.Equal(40, xbe.Sha1.Length);
        Assert.Equal(2, doc.Directories.Count);
        Assert.Contains(doc.Directories, d => string.Equals(d.Path, "/", StringComparison.Ordinal));
        Assert.Contains(doc.Directories, d => string.Equals(d.Path, "/sub", StringComparison.Ordinal) &&
                                              d.Records.Any(r => string.Equals(r.Name, "data.txt",
                                                  StringComparison.Ordinal)));
        Assert.True(doc.VolumeDescriptor.AsSpan(0, 20).SequenceEqual("MICROSOFT*XBOX*MEDIA"u8));

        XisoImageHashResult full = XisoImageHash.Compute(iso);
        Assert.Equal(full.TotalBytes, doc.RawXiso.Size);
        Assert.Equal(full.Sha1, doc.RawXiso.Sha1);
        Assert.Equal(full.Md5, doc.RawXiso.Md5);
        Assert.Equal(full.Crc32, doc.RawXiso.Crc32);
        Assert.Equal(2048, doc.Filler.Size);

        byte[] bytes = XisoXrd.Generate(iso);
        Assert.True(bytes.AsSpan(0, 5).SequenceEqual(new byte[] { 0x58, 0x52, 0x44, 0xFF, 0x00 }));
        Assert.Equal(2, bytes[5]);
        Assert.Equal(0xFF, bytes[6]);
        Assert.Equal(0xFF, bytes[7]);
        XisoXrdValidationResult validation = XisoXrd.Validate(bytes);
        Assert.True(validation.IsValid, string.Join("; ", validation.Issues));

        byte[] corrupted = bytes.ToArray();
        corrupted[20] ^= 0x5A;
        Assert.False(XisoXrd.Validate(corrupted).IsValid);
    }

    [Fact]
    public void Xrd_Xgd1Redump_IncludesXbeCertificateAndVersion1()
    {
        string xiso = CreateStandaloneXiso(src =>
        {
            File.WriteAllBytes(Path.Combine(src, "default.xbe"),
                SyntheticXbe.BuildWithImages("XRD Xbox Game"));
        });
        string redump = CreateSparseRedump(xiso, redumpTypeIndex: 1, xisoTypeIndex: 0);

        XisoXrdDocument doc = XisoXrd.Build(redump, new XisoXrdOptions { ComputeImageHashes = false });
        Assert.True(doc.IsRedumpDump);
        Assert.Equal(1, doc.Version);
        Assert.Equal((byte)1, doc.XgdType);
        Assert.Equal((byte)1, doc.XgdSubtype);
        Assert.Equal("XGD1", doc.XgdTypeName);
        Assert.Equal("XGD1 Standard", doc.XgdSubtypeName);
        Assert.Null(doc.WipedVideoIso);
        Assert.NotNull(doc.XboxCertificate);
        Assert.Null(doc.Xbox360Certificate);
        XisoXrdXboxCertificate cert = doc.XboxCertificate!;
        Assert.Equal(0x1D0u, cert.SizeOfCertificate);
        Assert.Equal(0x4D530004u, cert.TitleId);
        Assert.Equal("XRD Xbox Game", cert.TitleName);
        Assert.Equal(0x07u, cert.GameRegion);
        Assert.Equal(0x00010000u, cert.Version);
        Assert.Equal("MS00400?", doc.Ringcode);
        Assert.Equal(16, doc.SecuritySectors.Count);
        Assert.Single(doc.Files);
        Assert.Equal("/default.xbe", doc.Files[0].Path);
        Assert.Contains(doc.Warnings, w => w.Contains("Full-image hashing disabled", StringComparison.Ordinal));

        byte[] bytes = XisoXrd.Generate(redump, new XisoXrdOptions { ComputeImageHashes = false });
        XisoXrdValidationResult validation = XisoXrd.Validate(bytes);
        Assert.True(validation.IsValid, string.Join("; ", validation.Issues));
    }

    [Fact]
    public void Xrd_Xgd2Redump_IncludesXexCertificateAndRingcode()
    {
        byte[] xex = SyntheticXex.BuildWithXdbf("XRD XEX Game");
        for (int i = 0; i < 16; i++)
            xex[0x300 + 0x140 + i] = (byte)i;
        string xiso = CreateStandaloneXiso(src =>
        {
            Directory.CreateDirectory(Path.Combine(src, "assets"));
            File.WriteAllBytes(Path.Combine(src, "default.xex"), xex);
            File.WriteAllText(Path.Combine(src, "assets", "a.txt"), "a");
        });
        string redump = CreateSparseRedump(xiso, redumpTypeIndex: 2, xisoTypeIndex: 1);

        XisoXrdDocument doc = XisoXrd.Build(redump, new XisoXrdOptions { ComputeImageHashes = false });
        Assert.True(doc.IsRedumpDump);
        Assert.Equal(1, doc.Version);
        Assert.Equal((byte)2, doc.XgdType);
        Assert.Equal((byte)0, doc.XgdSubtype);
        Assert.Equal("XGD2 Wave 0", doc.XgdSubtypeName);
        Assert.Equal("0C0D0E0F", doc.Ringcode);
        Assert.NotNull(doc.Xbox360Certificate);
        Assert.Null(doc.XboxCertificate);
        XisoXrdXbox360Certificate cert = doc.Xbox360Certificate!;
        Assert.Equal(0x1F3Cu, cert.Length);
        Assert.Equal(Enumerable.Range(0, 16).Select(static i => (byte)i).ToArray(), cert.MediaId);
        Assert.Equal(2, doc.SecuritySectors.Count);
        Assert.Contains(doc.Files, f => string.Equals(f.Path, "/default.xex", StringComparison.Ordinal));
        Assert.Contains(doc.Directories, d => string.Equals(d.Path, "/assets", StringComparison.Ordinal) &&
                                              d.Records.Any(r => string.Equals(r.Name, "a.txt",
                                                  StringComparison.Ordinal)));

        byte[] bytes = XisoXrd.Generate(redump, new XisoXrdOptions { ComputeImageHashes = false });
        Assert.True(XisoXrd.Validate(bytes).IsValid);
    }

    [Fact]
    public void Cli_Xrd_VerbAndFlagForm_WriteValidatedMetadata()
    {
        string iso = CreateStandaloneXiso(src =>
        {
            File.WriteAllBytes(Path.Combine(src, "default.xbe"), SyntheticXbe.BuildWithImages());
            File.WriteAllText(Path.Combine(src, "readme.txt"), "hello");
        });
        string work = CreateTempDir("xiso_xrd_cli");
        string outPath = Path.Combine(work, "game.xrd");
        string output;
        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["xrd", iso, "-o", outPath, "--validate", "--json"]));
            output = capture.Output;
        }

        Assert.True(File.Exists(outPath));
        using (JsonDocument document = JsonDocument.Parse(output.Trim()))
        {
            JsonElement root = document.RootElement;
            Assert.Equal("xrd", root.GetProperty("command").GetString());
            Assert.Equal(outPath, root.GetProperty("output").GetString());
            Assert.Equal(2, root.GetProperty("version").GetInt32());
            Assert.Equal(255, root.GetProperty("xgdType").GetInt32());
            Assert.Equal(255, root.GetProperty("xgdSubtype").GetInt32());
            Assert.True(root.GetProperty("validated").GetBoolean());
            Assert.Equal(2, root.GetProperty("fileCount").GetInt32());
            Assert.True(root.GetProperty("warnings").GetArrayLength() > 0);
        }

        Assert.True(XisoXrd.Validate(File.ReadAllBytes(outPath)).IsValid);

        string flagOut = Path.Combine(work, "flag.xrd");
        string text;
        using (Capture capture = new())
        {
            Assert.Equal(0, Program.Main(["--xrd", flagOut, iso, "-y"]));
            text = capture.Output;
        }

        Assert.True(File.Exists(flagOut));
        Assert.True(XisoXrd.Validate(File.ReadAllBytes(flagOut)).IsValid);
        Assert.Contains("Wrote XRD metadata", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Xrd_Serialization_EndsWithXrdSizeAndSha1()
    {
        string iso = CreateStandaloneXiso(src =>
        {
            File.WriteAllBytes(Path.Combine(src, "default.xbe"), SyntheticXbe.BuildWithImages());
            File.WriteAllText(Path.Combine(src, "readme.txt"), "hello");
        });
        byte[] bytes = XisoXrd.Generate(iso);
        Assert.True(bytes.Length > 24);
        uint xrdSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 24));
        Assert.Equal((uint)(bytes.Length - 24), xrdSize);
        byte[] expected = SHA1.HashData(bytes.AsSpan(0, bytes.Length - 24));
        Assert.Equal(expected, bytes.AsSpan(bytes.Length - 20).ToArray());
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
