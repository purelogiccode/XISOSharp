using XISOSharp.Cli;
using XISOSharp.Models;
using XISOSharp.TestDataGenerator;

namespace XISOSharp.Tests;

/// <summary>
/// INP-05 CLI conversion pipeline coverage: direct source-to-container
/// conversions with skip/prepend/remove-update/timestamp options and inline
/// validation, plus unified collision guards.
/// </summary>
[Collection("Sequential")]
public sealed class CliConvertPipelineTests : IDisposable
{
    private static readonly ulong KnownFileTime =
        FileTimeHelper.ToFileTimeRaw(new DateTimeOffset(2024, 4, 5, 6, 7, 8, TimeSpan.Zero));

    private static readonly ulong OtherFileTime =
        FileTimeHelper.ToFileTimeRaw(new DateTimeOffset(2025, 5, 6, 7, 8, 9, TimeSpan.Zero));

    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        Logger.Out = Console.Out;
        Logger.Error = Console.Error;
        Logger.Quiet = false;
        Logger.RealQuiet = false;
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

    [Fact]
    public void Cli_Convert_AppliesTransformOptionsAndValidation()
    {
        string work = CreateTempDir("xiso_cli_convert_pipeline");
        string sourceDir = CreateSource(work);
        string redumpDir = Path.Combine(work, "redump-out");
        Directory.CreateDirectory(redumpDir);
        Assert.Equal(0, XisoWriter.CreateXiso(sourceDir, redumpDir, null, null, out string? created,
            "redump.iso", null, prependSectors: 16, fileTime: KnownFileTime));
        Assert.NotNull(created);
        string redump = created;

        string cci = Path.Combine(work, "out.cci");
        (int cciExit, string cciOutput) = Run("convert", "--skip-sectors", "16", "--remove-update",
            "--deterministic", "--validate-checksums", redump, cci, "-y");
        Assert.True(cciExit == 0, cciOutput);
        Assert.Equal(0UL, XisoReader.GetFileTimeRaw(cci));
        Assert.DoesNotContain(XisoReader.ListDirectoryFlat(cci),
            static path => path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));

        string cso = Path.Combine(work, "out.cso");
        (int csoExit, string csoOutput) = Run("convert", "--skip-sectors", "16", "--remove-update",
            "--validate", redump, cso, "-y");
        Assert.True(csoExit == 0, csoOutput);
        Assert.Equal(KnownFileTime, XisoReader.GetFileTimeRaw(cso));

        string iso = Path.Combine(work, "out.iso");
        (int isoExit, string isoOutput) = Run("convert", "--skip-sectors", "16", "--prepend-sectors", "4",
            "--remove-update", "--file-time", OtherFileTime.ToString(), "--validate-checksums",
            redump, iso, "-y");
        Assert.True(isoExit == 0, isoOutput);
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(iso, skipSectors: 4));
        Assert.DoesNotContain(XisoReader.ListDirectory(iso, "/", 4),
            static entry => entry.Name.Equals("$SystemUpdate", StringComparison.OrdinalIgnoreCase));

        string zar = Path.Combine(work, "out.zar");
        (int zarExit, string zarOutput) = Run("convert", "--skip-sectors", "16", "--remove-update",
            "--deterministic", "--validate-checksums", redump, zar, "-y");
        Assert.True(zarExit == 0, zarOutput);
        Assert.DoesNotContain(XisoZarchive.ListZar(zar),
            static entry => entry.Path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));

        (int prependReject, string prependRejectOutput) = Run("convert", "--skip-sectors", "16",
            "--prepend-sectors", "2", redump, Path.Combine(work, "bad-prepend.zar"), "-y");
        Assert.Equal(1, prependReject);
        Assert.Contains("cannot represent prepended sectors", prependRejectOutput, StringComparison.Ordinal);

        (int timeReject, string timeRejectOutput) = Run("convert", "--skip-sectors", "16",
            "--file-time", OtherFileTime.ToString(), redump, Path.Combine(work, "bad-time.zar"), "-y");
        Assert.Equal(1, timeReject);
        Assert.Contains("does not store a volume FILETIME", timeRejectOutput, StringComparison.Ordinal);

        string package = Path.Combine(work, "package");
        SyntheticStfsPackage.Create(package, [
            new SyntheticStfsFile("default.xex", [1, 2, 3]),
        ], titleName: "CLI STFS");
        (int stfsSkipReject, string stfsSkipOutput) = Run("convert", "--skip-sectors", "1", package,
            Path.Combine(work, "stfs-skip.iso"), "-y");
        Assert.Equal(1, stfsSkipReject);
        Assert.Contains("not supported for STFS packages", stfsSkipOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_Convert_StfsAndContainerMatrix()
    {
        string work = CreateTempDir("xiso_cli_convert_matrix");
        string package = Path.Combine(work, "package");
        SyntheticStfsPackage.Create(package, [
            new SyntheticStfsFile("default.xex", [1, 2, 3, 4]),
            new SyntheticStfsFile("data/payload.bin", CreatePayload(6000)),
            new SyntheticStfsFile("$SystemUpdate/upd.bin", [9, 8, 7]),
        ], titleName: "CLI Matrix");

        string[] outputs =
        [
            Path.Combine(work, "stfs.iso"),
            Path.Combine(work, "stfs.cso"),
            Path.Combine(work, "stfs.cci"),
            Path.Combine(work, "stfs.zar"),
        ];
        foreach (string output in outputs)
        {
            (int exit, string text) = Run("convert", "--remove-update", "--deterministic", package, output, "-y");
            Assert.True(exit == 0, $"{output}: {text}");
            Assert.True(File.Exists(output));
            if (output.EndsWith(".zar", StringComparison.OrdinalIgnoreCase))
            {
                Assert.DoesNotContain(XisoZarchive.ListZar(output),
                    static entry => entry.Path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                Assert.Equal(0UL, XisoReader.GetFileTimeRaw(output));
                Assert.DoesNotContain(XisoReader.ListDirectoryFlat(output),
                    static path => path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
            }
        }

        string sourceDir = CreateSource(work);
        string iso = Path.Combine(work, "base.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(sourceDir, iso, fileTime: KnownFileTime));
        string splitDir = Path.Combine(work, "split");
        Directory.CreateDirectory(splitDir);
        IReadOnlyList<string> parts = XisoSplitter.Split(iso, Path.Combine(splitDir, "game"), 64 * 1024);
        Assert.True(parts.Count > 1);
        string splitCso = Path.Combine(work, "split.cso");
        (int splitCsoExit, string splitCsoOutput) = Run("convert", parts[0], splitCso, "-y");
        Assert.True(splitCsoExit == 0, splitCsoOutput);
        Assert.Equal(KnownFileTime, XisoReader.GetFileTimeRaw(splitCso));

        string cci = Path.Combine(work, "from-cso.cci");
        (int cciExit, string cciOutput) = Run("convert", splitCso, cci, "-y");
        Assert.True(cciExit == 0, cciOutput);
        Assert.True(XisoValidator.ValidateConversion(iso, cci,
            new XisoValidationOptions { VerifyChecksums = true }).Passed);

        string zar = Path.Combine(work, "from-cci.zar");
        (int zarExit, string zarOutput) = Run("convert", cci, zar, "-y");
        Assert.True(zarExit == 0, zarOutput);
        Assert.True(XisoValidator.ValidateConversion(iso, zar,
            new XisoValidationOptions { VerifyChecksums = true }).Passed);

        string sliceIso = Path.Combine(work, "from-zar.iso");
        (int isoExit, string isoOutput) = Run("convert", zar, sliceIso, "-y");
        Assert.True(isoExit == 0, isoOutput);
        Assert.True(XisoValidator.ValidateConversion(iso, sliceIso,
            new XisoValidationOptions { VerifyChecksums = true }).Passed);
    }

    [Fact]
    public void Cli_Convert_RefusesPartCollisionsAndUnsupportedOutput()
    {
        string work = CreateTempDir("xiso_cli_convert_guard");
        string sourceDir = CreateSource(work);
        string iso = Path.Combine(work, "base.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(sourceDir, iso, fileTime: KnownFileTime));
        string splitDir = Path.Combine(work, "split");
        Directory.CreateDirectory(splitDir);
        IReadOnlyList<string> parts = XisoSplitter.Split(iso, Path.Combine(splitDir, "game"), 64 * 1024);
        Assert.True(parts.Count > 1);

        (int collisionExit, string collisionOutput) = Run("convert", parts[0], parts[1], "-y");
        Assert.Equal(1, collisionExit);
        Assert.Contains("part of the input", collisionOutput, StringComparison.Ordinal);

        (int extExit, string extOutput) = Run("convert", iso, Path.Combine(work, "out.bin"), "-y");
        Assert.Equal(1, extExit);
        Assert.Contains("Unsupported conversion output extension", extOutput, StringComparison.Ordinal);
    }

    private static (int Exit, string Output) Run(params string[] args)
    {
        StringWriter output = new();
        StringWriter error = new();
        TextWriter savedOut = Logger.Out;
        TextWriter savedError = Logger.Error;
        bool savedQuiet = Logger.Quiet;
        bool savedRealQuiet = Logger.RealQuiet;
        try
        {
            Logger.Out = output;
            Logger.Error = error;
            Logger.Quiet = false;
            Logger.RealQuiet = false;
            int exit = Program.Main(args);
            return (exit, output + error.ToString());
        }
        finally
        {
            Logger.Out = savedOut;
            Logger.Error = savedError;
            Logger.Quiet = savedQuiet;
            Logger.RealQuiet = savedRealQuiet;
        }
    }

    private string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static string CreateSource(string work)
    {
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(source, "data"));
        Directory.CreateDirectory(Path.Combine(source, "$SystemUpdate"));
        File.WriteAllText(Path.Combine(source, "default.xbe"), "xbe-data");
        File.WriteAllBytes(Path.Combine(source, "data", "big.bin"), CreatePayload(200_000));
        File.WriteAllText(Path.Combine(source, "$SystemUpdate", "upd.bin"), "update-data");
        return source;
    }

    private static byte[] CreatePayload(int length)
    {
        byte[] data = new byte[length];
        for (int index = 0; index < length; index++)
        {
            data[index] = (byte)((index * 31) + 7);
        }

        return data;
    }
}
