using XISOSharp.Cli;
using ZArchiveSharp.Pipeline;

namespace XISOSharp.Tests;

/// <summary>
/// Step 5 pipeline coverage on the XISO side: <see cref="XisoZarchive.CreateZar(string, string?, long, bool, CancellationToken, ZArchiveSharp.IZarBlockCompressor?, IProgress{ZArchiveSharp.Pipeline.ZarProgress}?, XISOSharp.Logging.XisoLogOptions?)"/>
/// progress reporting through the shared engine, and the CLI <c>--zar</c>
/// <c>--jobs</c> / <c>--policy</c> batch flags end to end via
/// <see cref="Program.Main"/>.
/// </summary>
[Collection("Sequential")]
public sealed class XisoZarPipelineTests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly StringWriter _outCapture = new();
    private readonly StringWriter _errCapture = new();
    private readonly TextWriter _savedOut;
    private readonly TextWriter _savedErr;
    private readonly TextWriter _savedLoggerOut;
    private readonly TextWriter _savedLoggerError;
    private readonly bool _savedQuiet;
    private readonly bool _savedRealQuiet;

    public XisoZarPipelineTests()
    {
        _savedOut = Console.Out;
        _savedErr = Console.Error;
        _savedLoggerOut = Logger.Out;
        _savedLoggerError = Logger.Error;
        _savedQuiet = Logger.Quiet;
        _savedRealQuiet = Logger.RealQuiet;
        Console.SetOut(_outCapture);
        Console.SetError(_errCapture);
        Logger.Out = _outCapture;
        Logger.Error = _errCapture;
        Logger.Quiet = false;
        Logger.RealQuiet = false;

        // BUG-TEST-011: no process-CWD mutation here. All helpers take absolute
        // paths, so there is no CWD to leak when the ctor throws and Dispose
        // never runs. (Prior code did SetCurrentDirectory in the ctor.)
    }

    public void Dispose()
    {
        Console.SetOut(_savedOut);
        Console.SetError(_savedErr);
        Logger.Out = _savedLoggerOut;
        Logger.Error = _savedLoggerError;
        Logger.Quiet = _savedQuiet;
        Logger.RealQuiet = _savedRealQuiet;
        _outCapture.Dispose();
        _errCapture.Dispose();

        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
            }
            catch
            {
                // ignored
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

    private string CreateIso(string name, int fileCount)
    {
        string src = CreateTempDir("xiso_zp_src");
        for (int i = 0; i < fileCount; i++)
        {
            File.WriteAllText(Path.Combine(src, $"{name}{i}.txt"), $"payload {name} {i} " + new string('x', 5000));
        }

        string outDir = CreateTempDir("xiso_zp_iso");
        int result = XisoWriter.CreateXiso(src, outDir, null, null, out string? isoPath, null, null);
        Assert.Equal(0, result);
        Assert.NotNull(isoPath);
        return isoPath;
    }

    /// <summary>Collects ZAR progress events in order.</summary>
    private sealed class Collector : IProgress<ZarProgress>
    {
#if NET9_0_OR_GREATER
        private readonly Lock _gate = new();
#else
        private readonly object _gate = new();
#endif
        internal readonly List<ZarProgress> Events = [];

        public void Report(ZarProgress value)
        {
            lock (_gate)
            {
                Events.Add(value);
            }
        }
    }

    [Fact]
    public void CreateZar_ReportsProgress_ToCompletion()
    {
        string iso = CreateIso("prog", 3);
        string zar = Path.Combine(CreateTempDir("xiso_zp_zar"), "prog.zar");

        Collector collector = new();
        Assert.True(XisoZarchive.CreateZar(iso, zar, quiet: true, progress: collector));

        Assert.NotEmpty(collector.Events);
        ZarProgress last = collector.Events[^1];
        Assert.Equal(3, last.FilesTotal);
        Assert.Equal(3, last.FilesCompleted);
        Assert.Equal(1.0, last.Ratio);
        Assert.All(collector.Events, e => Assert.Equal(ZarOperation.Pack, e.Operation));
        HashSet<string> seen = collector.Events.Select(e => e.CurrentFile)
            .Where(s => s.Length != 0).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(3, seen.Count);
    }

    [Fact]
    public void Cli_Zar_PolicySkip_SecondRunSkips()
    {
        string iso = CreateIso("skip", 2);
        string zar = Path.Combine(CreateTempDir("xiso_zp_skip"), "skip.zar");

        Assert.Equal(0, Program.Main(["--zar", "-o", zar, iso]));
        byte[] before = File.ReadAllBytes(zar);

        _outCapture.GetStringBuilder().Clear();
        Assert.Equal(0, Program.Main(["--zar", "--policy", "skip", "-o", zar, iso]));
        Assert.Equal(before, File.ReadAllBytes(zar));
        Assert.Contains("Skipping", _outCapture.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_Zar_PolicyOverwrite_Repacks()
    {
        string iso = CreateIso("over", 2);
        string zar = Path.Combine(CreateTempDir("xiso_zp_over"), "over.zar");

        Assert.Equal(0, Program.Main(["--zar", "-o", zar, iso]));
        _outCapture.GetStringBuilder().Clear();
        Assert.Equal(0, Program.Main(["--zar", "--policy", "overwrite", "-o", zar, iso]));
        Assert.Contains("ZAR written to", _outCapture.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Cli_Zar_JobsParallel_PacksAllInputs()
    {
        string isoA = CreateIso("jobA", 2);
        string isoB = CreateIso("jobB", 2);

        Assert.Equal(0, Program.Main(["--zar", "--jobs", "2", "--policy", "overwrite", isoA, isoB]));
        Assert.True(File.Exists(Path.ChangeExtension(isoA, ".zar")));
        Assert.True(File.Exists(Path.ChangeExtension(isoB, ".zar")));
    }

    [Fact]
    public void Cli_Zar_BadPolicy_ReturnsOne()
    {
        string iso = CreateIso("badpol", 1);
        Assert.Equal(1, Program.Main(["--zar", "--policy", "bogus", iso]));
    }

    [Fact]
    public void Cli_Zar_BadJobs_ReturnsOne()
    {
        string iso = CreateIso("badjobs", 1);
        Assert.Equal(1, Program.Main(["--zar", "--jobs", "0", iso]));
    }
}
