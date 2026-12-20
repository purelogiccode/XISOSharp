using XISOSharp.Cli;
using XISOSharp.TestDataGenerator;

namespace XISOSharp.Tests;

/// <summary>
/// CLI-06 timestamp/determinism parity: directory compression, CISO/CCI/GOD
/// containers, rewrite, ZArchive conversion, decompression and STFS-to-ISO
/// conversion preserve or explicitly set the volume FILETIME consistently.
/// </summary>
[Collection("Sequential")]
public sealed class CliConversionFileTimeTests : IDisposable
{
    private static readonly ulong KnownFileTime =
        FileTimeHelper.ToFileTimeRaw(new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero));

    private static readonly ulong OtherFileTime =
        FileTimeHelper.ToFileTimeRaw(new DateTimeOffset(2025, 6, 7, 8, 9, 10, TimeSpan.Zero));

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
    public void CompressImagesAndDecompress_PreserveOrOverrideFileTime()
    {
        string work = CreateTempDir("xiso_cli_filetime_ciso");
        string iso = CreateIso(work, KnownFileTime);
        string cso = Path.Combine(work, "game.cso");
        string cci = Path.Combine(work, "game.cci");

        Assert.Equal(0, Run("compress", iso, cso, "--ciso-split", "0", "-y").Exit);
        Assert.Equal(0, Run("compress", iso, cci, "--format", "cci", "--cci-split", "0", "-y").Exit);
        Assert.Equal(KnownFileTime, XisoReader.GetFileTimeRaw(cso));
        Assert.Equal(KnownFileTime, XisoReader.GetFileTimeRaw(cci));

        string fromCso = Path.Combine(work, "from-cso.iso");
        string fromCci = Path.Combine(work, "from-cci.iso");
        Assert.Equal(0, Run("decompress", cso, fromCso, "-y").Exit);
        Assert.Equal(0, Run("decompress", cci, fromCci, "-y").Exit);
        Assert.Equal(KnownFileTime, XisoReader.GetFileTimeRaw(fromCso));
        Assert.Equal(KnownFileTime, XisoReader.GetFileTimeRaw(fromCci));

        string overridden = Path.Combine(work, "overridden.iso");
        string deterministic = Path.Combine(work, "deterministic.iso");
        Assert.Equal(0, Run("decompress", cso, overridden, "--file-time", OtherFileTime.ToString(),
            "-y").Exit);
        Assert.Equal(0, Run("decompress", cci, deterministic, "--deterministic", "-y").Exit);
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(overridden));
        Assert.Equal(0UL, XisoReader.GetFileTimeRaw(deterministic));

        // Batch decompress applies the explicit override to every output.
        string batchDir = CreateTempDir("xiso_cli_filetime_batch_dec");
        File.Copy(cso, Path.Combine(batchDir, "a.cso"));
        File.Copy(cci, Path.Combine(batchDir, "b.cci"));
        (int batchExit, string batchOutput) = Run("decompress", "--batch", batchDir,
            "--file-time", OtherFileTime.ToString(), "-y");
        Assert.True(batchExit == 0, batchOutput);
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(Path.Combine(batchDir, "a.iso")));
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(Path.Combine(batchDir, "b.iso")));
    }

    [Fact]
    public void CompressDirectory_FileTime_AndBatchRejectsFlag()
    {
        string work = CreateTempDir("xiso_cli_filetime_compress_dir");
        string source = CreateSource(work);
        string cso = Path.Combine(work, "dir.cso");
        string cci = Path.Combine(work, "dir.cci");

        Assert.Equal(0, Run("compress", source, cso, "--ciso-split", "0", "--deterministic", "-y").Exit);
        Assert.Equal(0UL, XisoReader.GetFileTimeRaw(cso));

        Assert.Equal(0, Run("compress", source, cci, "--format", "cci", "--cci-split", "0",
            "--file-time", OtherFileTime.ToString(), "-y").Exit);
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(cci));

        (int batchExit, string batchOutput) = Run("compress", "--batch", work, "--ciso-split", "0",
            "--deterministic", "-y");
        Assert.Equal(1, batchExit);
        Assert.Contains("only applies when compress packs a directory source", batchOutput,
            StringComparison.Ordinal);

        // A GOD .data folder is a container, not a directory source to pack.
        string iso = CreateIso(work, KnownFileTime);
        string god = SyntheticGodContainer.CreateFromIso(iso, Path.Combine(work, "god_time"),
            titleName: "GOD Compress Time");
        (int godExit, string godOutput) = Run("compress", god + ".data", Path.Combine(work, "god.cso"),
            "--ciso-split", "0", "--deterministic", "-y");
        Assert.Equal(1, godExit);
        Assert.Contains("only applies when compress packs a directory source", godOutput,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ZarConversion_IsDeterministicByDefaultAndHonorsFileTimeOnIsoOutput()
    {
        string work = CreateTempDir("xiso_cli_filetime_zar");
        string iso = CreateIso(work, KnownFileTime);
        string zar = Path.Combine(work, "game.zar");

        Assert.Equal(0, Run("convert", iso, zar, "-y").Exit);
        Assert.True(File.Exists(zar));

        string defaultIso = Path.Combine(work, "default.iso");
        Assert.Equal(0, Run("convert", zar, defaultIso, "-y").Exit);
        Assert.Equal(0UL, XisoReader.GetFileTimeRaw(defaultIso));

        string fixedIso = Path.Combine(work, "fixed.iso");
        Assert.Equal(0, Run("convert", zar, fixedIso, "--file-time", OtherFileTime.ToString(), "-y").Exit);
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(fixedIso));

        (int rejectExit, string rejectOutput) = Run("convert", iso, Path.Combine(work, "bad.zar"),
            "--file-time", OtherFileTime.ToString(), "-y");
        Assert.Equal(1, rejectExit);
        Assert.Contains("ZArchive output does not store a volume FILETIME", rejectOutput, StringComparison.Ordinal);

        // Batch ZAR -> ISO applies --file-time to every converted ISO; batch
        // ISO -> ZAR accepts deterministic output (the archive is deterministic
        // by design) but rejects a non-zero FILETIME.
        string batchDir = CreateTempDir("xiso_cli_filetime_zar_batch");
        File.Copy(zar, Path.Combine(batchDir, "a.zar"));
        File.Copy(zar, Path.Combine(batchDir, "b.zar"));
        (int batchExit, string batchOutput) = Run("convert", "--batch", batchDir, "--format", "iso",
            "--file-time", OtherFileTime.ToString(), "-y");
        Assert.True(batchExit == 0, batchOutput);
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(Path.Combine(batchDir, "a.iso")));
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(Path.Combine(batchDir, "b.iso")));

        (int batchRejectExit, string batchRejectOutput) = Run("convert", "--batch", batchDir,
            "--format", "zar", "--file-time", OtherFileTime.ToString(), "-y");
        Assert.Equal(1, batchRejectExit);
        Assert.Contains("ZArchive output does not store a volume FILETIME", batchRejectOutput,
            StringComparison.Ordinal);

        (int deterministicBatchExit, string deterministicBatchOutput) = Run("convert", "--batch",
            batchDir, "--format", "zar", "--deterministic", "-y");
        Assert.True(deterministicBatchExit == 0, deterministicBatchOutput);
        Assert.True(File.Exists(Path.Combine(batchDir, "a.zar")));
    }

    [Fact]
    public void Rewrite_PreservesSourceFileTime_AndDeterministicZeros()
    {
        string work = CreateTempDir("xiso_cli_filetime_rewrite");
        string source = CreateIso(work, KnownFileTime);
        ClearOptimizedTag(source);

        string left = Path.Combine(work, "left.iso");
        string right = Path.Combine(work, "right.iso");
        File.Copy(source, left);
        File.Copy(source, right);
        string preserved = Path.Combine(work, "preserved.iso");
        string deterministic = Path.Combine(work, "deterministic.iso");

        (int leftExit, string leftOutput) = Run("-r", "-o", preserved, "-y", left);
        Assert.True(leftExit == 0, leftOutput);
        Assert.Equal(KnownFileTime, XisoReader.GetFileTimeRaw(preserved));

        (int rightExit, string rightOutput) = Run("-r", "-o", deterministic, "--deterministic", "-y", right);
        Assert.True(rightExit == 0, rightOutput);
        Assert.Equal(0UL, XisoReader.GetFileTimeRaw(deterministic));
    }

    [Fact]
    public void GodConversion_PreservesOrOverridesFileTime()
    {
        string work = CreateTempDir("xiso_cli_filetime_god");
        string iso = CreateIso(work, KnownFileTime);
        string god = SyntheticGodContainer.CreateFromIso(iso, Path.Combine(work, "4D5307E6"),
            titleName: "GOD Time");

        string preserved = Path.Combine(work, "god-preserved.iso");
        string overridden = Path.Combine(work, "god-overridden.iso");
        string deterministic = Path.Combine(work, "god-deterministic.iso");
        string cso = Path.Combine(work, "god.cso");
        string cci = Path.Combine(work, "god.cci");

        Assert.Equal(0, Run("convert", god, preserved, "-y").Exit);
        Assert.Equal(0, Run("convert", god, overridden, "--file-time", OtherFileTime.ToString(), "-y").Exit);
        Assert.Equal(0, Run("convert", god, deterministic, "--deterministic", "-y").Exit);
        Assert.Equal(0, Run("convert", god, cso, "-y").Exit);
        Assert.Equal(0, Run("convert", god, cci, "-y").Exit);

        Assert.Equal(KnownFileTime, XisoReader.GetFileTimeRaw(preserved));
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(overridden));
        Assert.Equal(0UL, XisoReader.GetFileTimeRaw(deterministic));
        Assert.Equal(KnownFileTime, XisoReader.GetFileTimeRaw(cso));
        Assert.Equal(KnownFileTime, XisoReader.GetFileTimeRaw(cci));

        string deterministicCci = Path.Combine(work, "god-deterministic.cci");
        string overriddenCso = Path.Combine(work, "god-overridden.cso");
        Assert.Equal(0, Run("convert", god, deterministicCci, "--deterministic", "-y").Exit);
        Assert.Equal(0, Run("convert", god, overriddenCso, "--file-time", OtherFileTime.ToString(), "-y").Exit);
        Assert.Equal(0UL, XisoReader.GetFileTimeRaw(deterministicCci));
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(overriddenCso));
    }

    [Fact]
    public void StfsConversion_SupportsFileTimeAndDeterministic()
    {
        string work = CreateTempDir("xiso_cli_filetime_stfs");
        string package = Path.Combine(work, "package");
        SyntheticStfsPackage.Create(package, [
            new SyntheticStfsFile("default.xex", [1, 2, 3]),
            new SyntheticStfsFile("data/payload.bin", Enumerable.Range(0, 4096).Select(static i => (byte)i).ToArray()),
        ], titleName: "STFS Time");

        string defaultIso = Path.Combine(work, "default.iso");
        string fixedIso = Path.Combine(work, "fixed.iso");
        string deterministicIso = Path.Combine(work, "deterministic.iso");

        Assert.Equal(0, Run("convert", package, defaultIso, "-y").Exit);
        Assert.Equal(0, Run("convert", package, fixedIso, "--file-time", OtherFileTime.ToString(), "-y").Exit);
        Assert.Equal(0, Run("convert", package, deterministicIso, "--deterministic", "-y").Exit);

        Assert.NotEqual(0UL, XisoReader.GetFileTimeRaw(defaultIso));
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(fixedIso));
        Assert.Equal(0UL, XisoReader.GetFileTimeRaw(deterministicIso));

        (int conflictExit, string conflictOutput) = Run("convert", package, Path.Combine(work, "conflict.iso"),
            "--deterministic", "--file-time", "now", "-y");
        Assert.Equal(1, conflictExit);
        Assert.Contains("--deterministic conflicts with an explicit non-zero --file-time", conflictOutput,
            StringComparison.Ordinal);

        (int invalidExit, string invalidOutput) = Run("convert", package, Path.Combine(work, "invalid.iso"),
            "--file-time", "not-a-time", "-y");
        Assert.Equal(1, invalidExit);
        Assert.Contains("--file-time requires a value", invalidOutput, StringComparison.Ordinal);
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
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "readme.txt"), "timestamp test\n");
        File.WriteAllBytes(Path.Combine(source, "sub", "data.bin"),
            Enumerable.Range(0, 5000).Select(static i => (byte)(i * 7)).ToArray());
        return source;
    }

    private static string CreateIso(string work, ulong fileTime)
    {
        string source = CreateSource(Path.Combine(work, "source_" + Guid.NewGuid().ToString("N")));
        string iso = Path.Combine(work, "game_" + Guid.NewGuid().ToString("N") + ".iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, iso, fileTime: fileTime));
        Assert.Equal(fileTime, XisoReader.GetFileTimeRaw(iso));
        return iso;
    }

    private static void ClearOptimizedTag(string iso)
    {
        using FileStream fs = new(iso, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        fs.Seek(Constants.OptimizedTagOffset, SeekOrigin.Begin);
        fs.Write(new byte[Constants.OptimizedTagLength]);
    }
}
