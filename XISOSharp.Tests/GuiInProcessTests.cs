#if NET11_0_OR_GREATER
using XISOSharp.Gui.Services;
using XISOSharp.Gui.ViewModels;
using XISOSharp.Models;
using XISOSharp.TestDataGenerator;
using ZArchiveSharp.Pipeline;

namespace XISOSharp.Tests;

/// <summary>
/// GUI-04 acceptance: conversion verbs execute directly against the library
/// with typed progress/cancellation, honoring overwrite and collision rules
/// without needing a CLI process.
/// </summary>
[Collection("Sequential")]
public sealed class GuiInProcessTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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

    private static string CreateIso(string work, string name = "game.iso", int payloadSize = 6000)
    {
        string source = Path.Combine(work, "src_" + name);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "readme.txt"), "in-process gui conversion test\n");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        byte[] payload = new byte[payloadSize];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 31) + 7);
        }

        File.WriteAllBytes(Path.Combine(source, "sub", "payload.bin"), payload);
        string iso = Path.Combine(work, name);
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, iso, fileTime: 0));
        return iso;
    }

    [Theory]
    [InlineData(false, "game.cso")]
    [InlineData(true, "game.cci")]
    public void InProcessRunner_CompressAndDecompress_WithTypedProgress(bool cci, string outputName)
    {
        string work = CreateTempDir("gui_ip_compress");
        string iso = CreateIso(work);
        string compressed = Path.Combine(work, outputName);
        List<ProgressInfo> compressEvents = [];
        List<string> lines = [];

        int rc = InProcessRunner.Run(
            new CompressJob(iso, compressed, cci, 6, CisoWriter.VersionLz4, "0", Overwrite: false,
                Jobs: 2, Deterministic: false, FileTime: null),
            lines.Add, new SyncProgress<ProgressInfo>(compressEvents.Add));

        Assert.Equal(0, rc);
        Assert.True(File.Exists(compressed));
        Assert.NotEmpty(compressEvents);
        Assert.Contains(compressEvents, static e => e.Type == ProgressInfoType.FinishedPacking);
        Assert.Contains(lines, line => line.StartsWith("[progress]", StringComparison.Ordinal));

        // Without overwrite an existing output is refused and left untouched.
        byte[] compressedBefore = File.ReadAllBytes(compressed);
        Assert.Equal(1, InProcessRunner.Run(
            new CompressJob(iso, compressed, cci, 1, CisoWriter.VersionLz4, "0", Overwrite: false,
                Jobs: 1, Deterministic: false, FileTime: null), lines.Add));
        Assert.Equal(compressedBefore, File.ReadAllBytes(compressed));

        string decompressed = Path.Combine(work, "restored.iso");
        List<ProgressInfo> decompressEvents = [];
        Assert.Equal(0, InProcessRunner.Run(
            new DecompressJob(compressed, decompressed, Overwrite: false), lines.Add,
            new SyncProgress<ProgressInfo>(decompressEvents.Add)));
        Assert.Equal(File.ReadAllBytes(iso), File.ReadAllBytes(decompressed));
        Assert.NotEmpty(decompressEvents);
        Assert.Contains(decompressEvents, static e => e.Type == ProgressInfoType.FinishedPacking);
    }

    [Fact]
    public void InProcessRunner_CompressDirectoryAndDecompressGod()
    {
        string work = CreateTempDir("gui_ip_dir_god");
        string source = Path.Combine(work, "source dir");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "directory compress\n");
        string cso = Path.Combine(work, "dir.cso");

        Assert.Equal(0, InProcessRunner.Run(
            new CompressJob(source, cso, Cci: false, Level: 5, CisoWriter.VersionLz4, "0",
                Overwrite: false, Jobs: 1, Deterministic: true, FileTime: null)));
        Assert.True(File.Exists(cso));

        string iso = Path.Combine(work, "god.iso");
        Assert.Equal(0, InProcessRunner.Run(new DecompressJob(cso, iso, Overwrite: false)));
        Assert.True(XisoReader.GetVolumeInfo(iso).IsValid);

        string god = SyntheticGodContainer.CreateFromIso(iso, Path.Combine(work, "4D5307E6"),
            titleName: "GOD In Process", titleId: 0x4D5307E6);
        string godIso = Path.Combine(work, "from-god.iso");
        List<ProgressInfo> events = [];
        Assert.Equal(0, InProcessRunner.Run(new DecompressJob(god, godIso, Overwrite: false), null,
            new SyncProgress<ProgressInfo>(events.Add)));
        Assert.Equal(File.ReadAllBytes(iso), File.ReadAllBytes(godIso));
        Assert.NotEmpty(events);

        // A GOD container can also be compressed in-process.
        string godCso = Path.Combine(work, "god.cso");
        Assert.Equal(0, InProcessRunner.Run(
            new CompressJob(god, godCso, Cci: false, Level: 1, CisoWriter.VersionLz4, "0",
                Overwrite: false, Jobs: 1, Deterministic: false, FileTime: null)));
        Assert.True(File.Exists(godCso));
    }

    [Fact]
    public void InProcessRunner_ZarAndConvert_RoundTripWithProgressAndPolicies()
    {
        string work = CreateTempDir("gui_ip_zar");
        string iso = CreateIso(work);
        string zar = Path.Combine(work, "game.zar");
        List<ZarProgress> zarEvents = [];
        List<string> lines = [];

        Assert.Equal(0, InProcessRunner.Run(new ZarJob(iso, zar, "overwrite"), lines.Add,
            zarProgress: new SyncProgress<ZarProgress>(zarEvents.Add)));
        Assert.True(File.Exists(zar));
        Assert.NotEmpty(zarEvents);
        Assert.Contains(zarEvents, static e => e.FilesCompleted == e.FilesTotal);

        string restored = Path.Combine(work, "restored.iso");
        List<ProgressInfo> convertEvents = [];
        Assert.Equal(0, InProcessRunner.Run(new ConvertJob(zar, restored, Overwrite: false), lines.Add,
            new SyncProgress<ProgressInfo>(convertEvents.Add)));
        Assert.True(XisoReader.GetVolumeInfo(restored).IsValid);
        Assert.Equal(XisoChecksum.ComputeImageChecksumHex(iso), XisoChecksum.ComputeImageChecksumHex(restored));
        Assert.NotEmpty(convertEvents);

        // Skip policy leaves the existing archive alone.
        byte[] originalZar = File.ReadAllBytes(zar);
        List<string> skipLines = [];
        Assert.Equal(0, InProcessRunner.Run(new ZarJob(iso, zar, "skip"), skipLines.Add));
        Assert.Contains(skipLines, static l => l.Contains("Skipping", StringComparison.Ordinal));
        Assert.Equal(originalZar, File.ReadAllBytes(zar));

        // Auto-rename policy creates a new sibling archive.
        Assert.Equal(0, InProcessRunner.Run(new ZarJob(iso, zar, "auto-rename")));
        Assert.True(Directory.GetFiles(work, "game*.zar").Length >= 2);
        Assert.Equal(originalZar, File.ReadAllBytes(zar));

        // Convert refuses an existing output when overwrite is false.
        byte[] restoredBefore = File.ReadAllBytes(restored);
        Assert.Equal(1, InProcessRunner.Run(new ConvertJob(zar, restored, Overwrite: false)));
        Assert.Equal(restoredBefore, File.ReadAllBytes(restored));

        // Derived output path when null.
        string derivedDir = Path.Combine(work, "derived");
        Directory.CreateDirectory(derivedDir);
        string derivedIso = Path.Combine(derivedDir, "game.iso");
        File.Copy(iso, derivedIso);
        Assert.Equal(0, InProcessRunner.Run(new ZarJob(derivedIso, null, "overwrite")));
        Assert.True(File.Exists(Path.Combine(derivedDir, "game.zar")));
    }

    [Fact]
    public void InProcessRunner_SplitAndJoin_RoundTripAndHonorOverwrite()
    {
        string work = CreateTempDir("gui_ip_split");
        string iso = CreateIso(work, payloadSize: 80_000);
        string splitBase = Path.Combine(work, "sp", "game");
        Directory.CreateDirectory(Path.GetDirectoryName(splitBase)!);

        List<ProgressInfo> splitEvents = [];
        Assert.Equal(0, InProcessRunner.Run(
            new SplitJob(iso, splitBase, "64K", Overwrite: false), null,
            new SyncProgress<ProgressInfo>(splitEvents.Add)));
        string firstPart = XisoSplitter.PartPath(splitBase, 0);
        Assert.True(File.Exists(firstPart));
        Assert.NotEmpty(splitEvents);

        string joined = Path.Combine(work, "joined.iso");
        List<ProgressInfo> joinEvents = [];
        Assert.Equal(0, InProcessRunner.Run(
            new JoinJob(firstPart, joined, Overwrite: false), null,
            new SyncProgress<ProgressInfo>(joinEvents.Add)));
        Assert.Equal(File.ReadAllBytes(iso), File.ReadAllBytes(joined));
        Assert.NotEmpty(joinEvents);

        // Existing outputs require overwrite.
        Assert.Equal(1, InProcessRunner.Run(new JoinJob(firstPart, joined, Overwrite: false)));
        Assert.Equal(0, InProcessRunner.Run(new JoinJob(firstPart, joined, Overwrite: true)));
        Assert.Equal(1, InProcessRunner.Run(new SplitJob(iso, splitBase, "64K", Overwrite: false)));
        Assert.Equal(0, InProcessRunner.Run(new SplitJob(iso, splitBase, "64K", Overwrite: true)));

        string stalePart = Path.Combine(Path.GetDirectoryName(splitBase)!, "game.3.iso");
        File.WriteAllText(stalePart, "stale");
        Assert.Equal(0, InProcessRunner.Run(new SplitJob(iso, splitBase, "1G", Overwrite: true)));
        Assert.False(File.Exists(stalePart));
    }

    [Fact]
    public async Task InProcessRunner_Cancellation_CancelsAndRemovesPartialOutput()
    {
        string work = CreateTempDir("gui_ip_cancel");
        string iso = CreateIso(work, payloadSize: 2_000_000);
        string compressed = Path.Combine(work, "cancel.cso");
        CancellationTokenSource cts = new();
        List<ProgressInfo> events = [];

        Task<int> run = InProcessRunner.RunAsync(
            new CompressJob(iso, compressed, Cci: false, Level: 1, CisoWriter.VersionLz4, "0",
                Overwrite: false, Jobs: 1, Deterministic: false, FileTime: null),
            null, new SyncProgress<ProgressInfo>(value =>
            {
                events.Add(value);
                if (value.Type == ProgressInfoType.FileCount)
                {
                    cts.Cancel();
                }
            }), cancellationToken: cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.NotEmpty(events);
        Assert.False(File.Exists(compressed));
    }

    [Fact]
    public void InProcessRunner_CreateAndRewrite_WorkWithoutCli()
    {
        string work = CreateTempDir("gui_ip_create_rewrite");
        string source = Path.Combine(work, "source");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        Directory.CreateDirectory(Path.Combine(source, "$SystemUpdate"));
        File.WriteAllText(Path.Combine(source, "keep.txt"), "keep\n");
        File.WriteAllText(Path.Combine(source, "skip.tmp"), "skip\n");
        File.WriteAllText(Path.Combine(source, "$SystemUpdate", "update.bin"), "update\n");
        File.WriteAllText(Path.Combine(source, "sub", "nested.txt"), "nested\n");
        string created = Path.Combine(work, "created.iso");
        List<ProgressInfo> createEvents = [];

        Assert.Equal(0, InProcessRunner.Run(
            new CreateJob(source, created, ["*.tmp"], SkipSystemUpdate: true, DisableXbePatch: false,
                StrictNames: false, Deterministic: true, "Follow", Layout: null,
                FileTime: null, NamePolicy: "Warn"),
            null, new SyncProgress<ProgressInfo>(createEvents.Add)));
        Assert.True(File.Exists(created));
        Assert.NotEmpty(createEvents);
        using (XisoImage image = XisoImage.Open(created))
        {
            IReadOnlyList<ExplorerNode> entries = image.ListFlat();
            Assert.Contains(entries, static n => string.Equals(n.Name, "keep.txt", StringComparison.Ordinal));
            Assert.Contains(entries, static n => string.Equals(n.Name, "nested.txt", StringComparison.Ordinal));
            Assert.DoesNotContain(entries, static n => string.Equals(n.Name, "skip.tmp", StringComparison.Ordinal));
            Assert.DoesNotContain(entries, static n => string.Equals(n.Name, "$SystemUpdate", StringComparison.Ordinal));
        }

        // Make the image non-optimized so the rewrite actually runs.
        byte[] bytes = File.ReadAllBytes(created);
        byte[] tag = System.Text.Encoding.ASCII.GetBytes(Constants.OptimizedTag);
        Array.Clear(bytes, Constants.OptimizedTagOffset, tag.Length);
        File.WriteAllBytes(created, bytes);
        Assert.False(XisoReader.IsOptimizedImage(created));

        string report = Path.Combine(work, "validate.json");
        List<string> lines = [];
        List<ProgressInfo> rewriteEvents = [];
        Assert.Equal(0, InProcessRunner.Run(
            new RewriteJob([created], Output: null, WorkDir: work, DeleteOld: true, DisableXbePatch: false,
                Validate: true, ValidateChecksums: true, ValidateStrict: false, ValidateReport: report,
                Overwrite: true, Deterministic: true), lines.Add,
            new SyncProgress<ProgressInfo>(rewriteEvents.Add)));
        Assert.True(XisoReader.IsOptimizedImage(created));
        Assert.False(File.Exists(created + ".old"));
        Assert.True(File.Exists(report));
        Assert.NotEmpty(rewriteEvents);
        Assert.Contains(lines, static l => l.Contains("rewrite:", StringComparison.Ordinal));
    }

    [Fact]
    public void InProcessRunner_Rebuild_ReportsMissingComponentsWithoutCli()
    {
        string work = CreateTempDir("gui_ip_rebuild");
        string iso = CreateIso(work);
        string output = Path.Combine(work, "redump.iso");
        List<string> lines = [];

        Assert.Equal(1, InProcessRunner.Run(
            new RebuildJob([iso], output, SecuritySectors: null, Overwrite: false), lines.Add));
        Assert.Contains(lines, static l => l.Contains("no video partition found", StringComparison.Ordinal));
        Assert.False(File.Exists(output));

        // With a video path present, an existing output is refused before writing.
        string video = Path.Combine(work, "game.video.iso");
        File.WriteAllBytes(video, [0]);
        File.WriteAllBytes(output, [1, 2, 3]);
        Assert.Equal(1, InProcessRunner.Run(
            new RebuildJob([iso, video], output, SecuritySectors: null, Overwrite: false), lines.Add));
        Assert.Contains(lines, static l => l.Contains("Output already exists", StringComparison.Ordinal));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(output));
    }

    [Fact]
    public async Task MainViewModel_Compress_RunsInProcessWithoutCli()
    {
        string work = CreateTempDir("gui_ip_vm");
        string iso = CreateIso(work);
        string output = Path.Combine(work, "vm.cso");
        MainViewModel vm = new()
        {
            CliPath = Path.Combine(work, "does-not-exist", "XISOSharp.exe"),
            CpSource = iso,
            CpOutput = output,
            CpFormat = "CISO",
            CpLevel = 1,
            CpVersion = "2",
            CpSplit = "0",
            CpJobs = 2,
        };

        await vm.RunCompressCommand.ExecuteAsync(null);

        Assert.True(File.Exists(output));
    }

    [Fact]
    public async Task MainViewModel_ZarConvert_RunsInProcessWithoutCli()
    {
        string work = CreateTempDir("gui_ip_vm_zar");
        string iso = CreateIso(work);
        string zar = Path.Combine(work, "game.zar");
        Assert.True(XisoZarchive.CreateZar(iso, zar, quiet: true));

        MainViewModel vm = new()
        {
            CliPath = Path.Combine(work, "does-not-exist", "XISOSharp.exe"),
            ZaSource = zar,
            ZaOutput = Path.Combine(work, "from-zar.iso"),
        };

        await vm.RunZarCommand.ExecuteAsync(null);

        Assert.True(File.Exists(vm.ZaOutput));
        Assert.True(XisoReader.GetVolumeInfo(vm.ZaOutput).IsValid);
        Assert.Equal(XisoChecksum.ComputeImageChecksumHex(iso),
            XisoChecksum.ComputeImageChecksumHex(vm.ZaOutput));
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
#endif
