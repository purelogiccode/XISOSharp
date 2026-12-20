using XISOSharp.Logging;
using XISOSharp.Models;

namespace XISOSharp.Tests;

/// <summary>
/// FIX-02 completion: explicit XisoLogOptions support on remaining APIs and
/// concurrent isolation of media-enable, $SystemUpdate and quiet policies.
/// </summary>
[Collection("Sequential")]
public sealed class PerOperationOptionsTests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly TextWriter _savedOut;
    private readonly TextWriter _savedError;
    private readonly bool _savedQuiet;
    private readonly bool _savedRealQuiet;
    private readonly bool _savedRouteInfoToError;
    private readonly bool _savedWarned;
    private readonly bool _savedMediaEnable;
    private readonly bool _savedRemoveSystemUpdate;
    private readonly long _savedXboxDiscLseek;

    public PerOperationOptionsTests()
    {
        _savedOut = Logger.Out;
        _savedError = Logger.Error;
        _savedQuiet = Logger.Quiet;
        _savedRealQuiet = Logger.RealQuiet;
        _savedRouteInfoToError = Logger.RouteInfoToError;
        _savedWarned = Logger.Warned;
        _savedMediaEnable = Logger.MediaEnable;
        _savedRemoveSystemUpdate = Logger.RemoveSystemUpdate;
        _savedXboxDiscLseek = Logger.XboxDiscLseek;
    }

    public void Dispose()
    {
        Logger.Out = _savedOut;
        Logger.Error = _savedError;
        Logger.Quiet = _savedQuiet;
        Logger.RealQuiet = _savedRealQuiet;
        Logger.RouteInfoToError = _savedRouteInfoToError;
        Logger.Warned = _savedWarned;
        Logger.MediaEnable = _savedMediaEnable;
        Logger.RemoveSystemUpdate = _savedRemoveSystemUpdate;
        Logger.XboxDiscLseek = _savedXboxDiscLseek;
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
    public void LocalWriter_AcceptsLogOptions_AndHonorsQuietAndPolicies()
    {
        string work = CreateTempDir();
        string sourceDir = CreateSourceWithXbeAndUpdate(work, out byte[] originalXbe, out byte[] patchedXbe);
        StringWriter staticOut = new();
        Logger.Out = staticOut;
        Logger.Error = staticOut;
        Logger.Quiet = false;
        Logger.RealQuiet = false;
        Logger.MediaEnable = false;
        Logger.RemoveSystemUpdate = false;

        RecordingSink sourceSink = new();
        string sourceIso = Path.Combine(work, "source.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(sourceDir, sourceIso, fileTime: 0,
            log: new XisoLogOptions { Sink = sourceSink, MediaEnable = false }));
        Assert.NotEmpty(sourceSink.Info);
        Assert.Equal(originalXbe, ReadEntry(sourceIso, "/default.xbe"));
        Assert.Equal(string.Empty, staticOut.ToString());

        RecordingSink filteredSink = new();
        string filteredIso = Path.Combine(work, "filtered.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(sourceDir, filteredIso, fileTime: 0,
            log: new XisoLogOptions
            {
                Sink = filteredSink,
                MediaEnable = true,
                RemoveSystemUpdate = true,
            }));
        Assert.NotEmpty(filteredSink.Info);
        Assert.Equal(patchedXbe, ReadEntry(filteredIso, "/default.xbe"));
        Assert.DoesNotContain(XisoReader.ListDirectoryFlat(filteredIso),
            static path => path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
        Assert.False(Logger.MediaEnable);
        Assert.False(Logger.RemoveSystemUpdate);
        Assert.Equal(string.Empty, staticOut.ToString());

        RecordingSink quietSink = new();
        string quietIso = Path.Combine(work, "quiet.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(sourceDir, quietIso, fileTime: 0,
            log: new XisoLogOptions { Sink = quietSink, Quiet = true }));
        Assert.Empty(quietSink.Info);
        Assert.Equal(string.Empty, staticOut.ToString());
        Assert.False(Logger.Quiet);
    }

    [Fact]
    public async Task ConcurrentRewrite_IsolatesMediaEnableAndRemoveSystemUpdate()
    {
        string work = CreateTempDir();
        string sourceDir = CreateSourceWithXbeAndUpdate(work, out byte[] originalXbe, out byte[] patchedXbe);
        string sourceIso = Path.Combine(work, "source.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(sourceDir, sourceIso, fileTime: 0,
            log: new XisoLogOptions { MediaEnable = false, Quiet = true }));

        StringWriter staticOut = new();
        Logger.Out = staticOut;
        Logger.Error = staticOut;
        Logger.Quiet = false;
        Logger.RealQuiet = false;
        Logger.MediaEnable = false;
        Logger.RemoveSystemUpdate = false;

        string patchedDir = Path.Combine(work, "patched");
        string filteredDir = Path.Combine(work, "filtered");
        Directory.CreateDirectory(patchedDir);
        Directory.CreateDirectory(filteredDir);
        RecordingSink patchedSink = new();
        RecordingSink filteredSink = new();
        Task<(int Result, string? Path)> patchedTask = Task.Run(() =>
        {
            int rc = XisoReader.Rewrite(sourceIso, patchedDir, out string? output,
                log: new XisoLogOptions
                {
                    Sink = patchedSink,
                    MediaEnable = true,
                    RemoveSystemUpdate = false,
                });
            return (rc, output);
        });
        Task<(int Result, string? Path)> filteredTask = Task.Run(() =>
        {
            int rc = XisoReader.Rewrite(sourceIso, filteredDir, out string? output,
                log: new XisoLogOptions
                {
                    Sink = filteredSink,
                    MediaEnable = false,
                    RemoveSystemUpdate = true,
                });
            return (rc, output);
        });

        (int, string?)[] results = await Task.WhenAll(patchedTask, filteredTask);
        Assert.All(results, static result => Assert.Equal(0, result.Item1));
        Assert.NotNull(results[0].Item2);
        Assert.NotNull(results[1].Item2);

        Assert.Contains(XisoReader.ListDirectoryFlat(results[0].Item2!),
            static path => path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(patchedXbe, ReadEntry(results[0].Item2!, "/default.xbe"));

        Assert.DoesNotContain(XisoReader.ListDirectoryFlat(results[1].Item2!),
            static path => path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(originalXbe, ReadEntry(results[1].Item2!, "/default.xbe"));

        Assert.False(Logger.MediaEnable);
        Assert.False(Logger.RemoveSystemUpdate);
        Assert.Equal(string.Empty, staticOut.ToString());
    }

    [Fact]
    public void ValidatorLogOptions_IsolateMediaEnableAndLogResult()
    {
        string work = CreateTempDir();
        string sourceDir = CreateSourceWithXbeAndUpdate(work, out _, out _);
        string unpatchedIso = Path.Combine(work, "unpatched.iso");
        string patchedIso = Path.Combine(work, "patched.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(sourceDir, unpatchedIso, fileTime: 0,
            log: new XisoLogOptions { MediaEnable = false, Quiet = true }));
        Assert.Equal(0, XisoWriter.PackFromDirectory(sourceDir, patchedIso, fileTime: 0,
            log: new XisoLogOptions { MediaEnable = true, Quiet = true }));

        StringWriter staticOut = new();
        Logger.Out = staticOut;
        Logger.Error = staticOut;
        Logger.Quiet = false;
        Logger.RealQuiet = false;
        Logger.MediaEnable = false;

        ValidationResult accepted = XisoValidator.ValidateConversion(unpatchedIso, patchedIso,
            new XisoValidationOptions
            {
                VerifyChecksums = true,
                Log = new XisoLogOptions { MediaEnable = true },
            });
        Assert.True(accepted.Passed,
            string.Join("; ", accepted.Issues.Select(static issue => issue.Path)));

        ValidationResult rejected = XisoValidator.ValidateConversion(unpatchedIso, patchedIso,
            new XisoValidationOptions
            {
                VerifyChecksums = true,
                Log = new XisoLogOptions { MediaEnable = false },
            });
        Assert.False(rejected.Passed);
        Assert.False(Logger.MediaEnable);
        Assert.Equal(string.Empty, staticOut.ToString());

        RecordingSink resultSink = new();
        XisoValidator.LogResult(accepted, unpatchedIso, patchedIso, checksumsVerified: true,
            log: new XisoLogOptions { Sink = resultSink });
        Assert.Contains(resultSink.Info, static message => message.Contains("RESULT: PASS", StringComparison.Ordinal));
        Assert.Equal(string.Empty, staticOut.ToString());
    }

    [Fact]
    public void ContainerArchiveSkeletonAndRemap_RouteLogsToSinks()
    {
        string work = CreateTempDir();
        string sourceDir = CreateSourceWithXbeAndUpdate(work, out _, out _);
        string iso = Path.Combine(work, "source.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(sourceDir, iso, fileTime: 0,
            log: new XisoLogOptions { Quiet = true }));

        StringWriter staticOut = new();
        Logger.Out = staticOut;
        Logger.Error = staticOut;
        Logger.Quiet = false;
        Logger.RealQuiet = false;

        RecordingSink cisoSink = new();
        string cso = Path.Combine(work, "out.cso");
        Assert.Equal(0, CisoWriter.CompressToCso(iso, cso, log: new XisoLogOptions { Sink = cisoSink }));
        Assert.Contains(cisoSink.Info, static message => message.Contains("Compressed", StringComparison.Ordinal));
        string decompressedIso = Path.Combine(work, "decompressed.iso");
        Assert.Equal(0, CisoReader.DecompressToIso(cso, decompressedIso,
            log: new XisoLogOptions { Sink = cisoSink }));
        Assert.Contains(cisoSink.Info, static message => message.Contains("Decompressed", StringComparison.Ordinal));
        Assert.Equal(string.Empty, staticOut.ToString());

        RecordingSink zarSink = new();
        string zar = Path.Combine(work, "out.zar");
        Assert.True(XisoZarchive.CreateZar(iso, zar, quiet: false,
            log: new XisoLogOptions { Sink = zarSink }));
        Assert.Contains(zarSink.Info, static message => message.Contains("Writing ZArchive", StringComparison.Ordinal));
        Assert.Equal(string.Empty, staticOut.ToString());

        RecordingSink skeletonSink = new();
        string skeleton = Path.Combine(work, "out.skeleton.xiso");
        string hash = Path.Combine(work, "out.hash");
        Assert.True(XisoSkeleton.Petrify(iso, skeleton, hash, quiet: false,
            log: new XisoLogOptions { Sink = skeletonSink }));
        Assert.Contains(skeletonSink.Info,
            static message => message.Contains("Writing skeleton", StringComparison.Ordinal));
        Assert.Equal(string.Empty, staticOut.ToString());

        RecordingSink cciSink = new();
        string cci = Path.Combine(work, "out.cci");
        Assert.Equal(0, XisoCci.CompressToCci(iso, cci, splitBytes: 0, overwrite: true,
            log: new XisoLogOptions { Sink = cciSink }));
        Assert.True(File.Exists(cci));
        Assert.Equal(string.Empty, staticOut.ToString());

        RecordingSink remapSink = new();
        Assert.Equal(1, RemapFilesystem.BuildImage(Path.Combine(work, "missing"),
            Path.Combine(work, "remap.iso"), [new RemapRule { HostGlob = "**", ImagePath = "/" }],
            log: new XisoLogOptions { Sink = remapSink }));
        Assert.Contains(remapSink.Errors,
            static message => message.Contains("Source directory not found", StringComparison.Ordinal));
        Assert.Equal(string.Empty, staticOut.ToString());
    }

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"xiso_opts_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static string CreateSourceWithXbeAndUpdate(string work, out byte[] originalXbe, out byte[] patchedXbe)
    {
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(source, "$SystemUpdate"));
        File.WriteAllText(Path.Combine(source, "$SystemUpdate", "upd.bin"), "update");

        originalXbe = new byte[64];
        Array.Fill(originalXbe, (byte)0x41);
        "XBEH"u8.CopyTo(originalXbe);
        Constants.MediaEnable.CopyTo(originalXbe.AsSpan(20));
        patchedXbe = (byte[])originalXbe.Clone();
        patchedXbe[20 + Constants.MediaEnableBytePos] = Constants.MediaEnableByte;

        File.WriteAllBytes(Path.Combine(source, "default.xbe"), originalXbe);
        File.WriteAllText(Path.Combine(source, "data.txt"), "payload");
        return source;
    }

    private static byte[] ReadEntry(string isoPath, string internalPath)
    {
        byte[] buffer = new byte[256];
        int read = XisoReader.ReadFileBytes(isoPath, internalPath, buffer, 0);
        return buffer[..read];
    }

    private sealed class RecordingSink : IXisoLogger
    {
        internal List<string> Info { get; } = [];
        internal List<string> Errors { get; } = [];

        public void Log(string message) => Info.Add(message);

        public void LogWarning(string message)
        {
        }

        public void LogError(string message) => Errors.Add(message);

        public void LogDebug(string message)
        {
        }
    }
}
