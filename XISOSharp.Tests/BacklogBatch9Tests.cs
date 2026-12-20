using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using XISOSharp.Cli;
using XISOSharp.Interfaces;
using XISOSharp.Models;
using XISOSharp.TestDataGenerator;

namespace XISOSharp.Tests;

/// <summary>
/// ARC-05 repair/salvage coverage and STF-02 STFS/GOD extraction progress and
/// cancellation parity.
/// </summary>
[Collection("Sequential")]
public sealed class BacklogBatch9Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        Logger.Quiet = false;
        Logger.RealQuiet = false;
        Logger.RouteInfoToError = false;
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch
            {
                // Best effort cleanup.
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

    private string CreateIso(string prefix, Action<string> populate)
    {
        string src = CreateTempDir(prefix + "_src");
        populate(src);
        string outDir = CreateTempDir(prefix + "_iso");
        string isoPath = Path.Combine(outDir, "game.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(src, isoPath, fileTime: 0));
        return isoPath;
    }

    private static long FindEntryHeader(byte[] img, long tableAbs, uint tableSize, string name)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(name);
        long tableEnd = tableAbs + tableSize;
        for (long i = tableAbs; i + 14 + nameBytes.Length <= Math.Min(tableEnd, img.Length); i++)
        {
            bool match = true;
            for (int k = 0; k < nameBytes.Length; k++)
            {
                if (img[i + 14 + k] != nameBytes[k])
                {
                    match = false;
                    break;
                }
            }

            if (match && img[i + 13] == nameBytes.Length)
                return i;
        }

        Assert.Fail($"entry '{name}' not found in directory table at {tableAbs}");
        return -1;
    }

    private static (uint RootSize, long RootAbs) RootLayout(string isoPath)
    {
        VolumeInfo vol = XisoReader.GetVolumeInfo(isoPath);
        Assert.True(vol.IsValid, $"fixture ISO invalid: {isoPath}");
        return (vol.RootDirSize, ((long)vol.RootDirSector * Constants.SectorSize) + vol.DiscLseek);
    }

    private static long FindRootEntry(string isoPath, string name)
    {
        (uint rootSize, long rootAbs) = RootLayout(isoPath);
        return FindEntryHeader(File.ReadAllBytes(isoPath), rootAbs, rootSize, name);
    }

    private static void PatchBytes(string path, long offset, ReadOnlySpan<byte> bytes)
    {
        using FileStream fs = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        fs.Seek(offset, SeekOrigin.Begin);
        fs.Write(bytes);
    }

    private static List<ProgressInfo> CollectProgress(out ProgressRecorder recorder)
    {
        List<ProgressInfo> events = [];
        recorder = new ProgressRecorder(events);
        return events;
    }

    // ------------------------------------------------------------------
    // STF-02: STFS/GOD progress and cancellation
    // ------------------------------------------------------------------

    [Fact]
    public void StfsImage_Extract_ProgressIsSynchronousAndCancellationHonored()
    {
        string work = CreateTempDir("xiso_batch9_stfs_progress");
        string packagePath = Path.Combine(work, "game");
        SyntheticStfsPackage.Create(packagePath, [
            new SyntheticStfsFile("default.xex", [1, 2, 3]),
            new SyntheticStfsFile("data/payload.bin", new byte[9000]),
        ], extraDirectories: ["empty-dir"]);

        using StfsImage image = StfsImage.Open(packagePath);
        string destination = Path.Combine(work, "out");
        List<ProgressInfo> events = CollectProgress(out ProgressRecorder recorder);
        Assert.Equal(0, image.Extract(destination, progress: recorder));

        // The bridge reports synchronously, so every event is already present
        // when Extract returns (no Progress<T> async posting race).
        Assert.Contains(events, static e =>
            e.Type == ProgressInfoType.DirAdded && string.Equals(e.Path, "/data", StringComparison.Ordinal));
        Assert.Contains(events, static e =>
            e.Type == ProgressInfoType.FileAdded &&
            string.Equals(e.Path, "/data/payload.bin", StringComparison.Ordinal) && e.Size == 9000);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(destination, "default.xex")));

        // Upstream ExtractTo is whole-call: ContinueOnError cannot be faked.
        NotSupportedException ex = Assert.Throws<NotSupportedException>(() =>
            image.Extract(Path.Combine(work, "coe"), new UnpackOptions { ContinueOnError = true }));
        Assert.Contains("StfsSharp", ex.Message, StringComparison.Ordinal);

        using CancellationTokenSource preCancelled = new();
        preCancelled.Cancel();
        string cancelledDest = Path.Combine(work, "pre-cancelled");
        Assert.Throws<OperationCanceledException>(() =>
            image.Extract(cancelledDest, cancellationToken: preCancelled.Token));
        Assert.False(Directory.Exists(cancelledDest));

        using CancellationTokenSource mid = new();
        string midDest = Path.Combine(work, "mid-cancelled");
        Assert.Throws<OperationCanceledException>(() =>
            image.Extract(midDest, progress: new CancelOnFirstFileProgress(mid), cancellationToken: mid.Token));
        Assert.False(File.Exists(Path.Combine(midDest, "data", "payload.bin")));
    }

    [Fact]
    public void Cli_StfsExtraction_LogsProgressAndSummary()
    {
        string work = CreateTempDir("xiso_batch9_stfs_cli");
        string packagePath = Path.Combine(work, "game");
        SyntheticStfsPackage.Create(packagePath, [
            new SyntheticStfsFile("default.xex", [1, 2, 3]),
            new SyntheticStfsFile("data/payload.bin", new byte[4096]),
        ]);
        string destination = Path.Combine(work, "extract");
        using Capture capture = new();
        Assert.Equal(0, Program.Main(["-x", "-d", destination, packagePath]));
        Assert.Contains("extracting default.xex (3 bytes) [100%]", capture.Combined, StringComparison.Ordinal);
        Assert.Contains("extracting", capture.Combined, StringComparison.Ordinal);
        Assert.Contains("data", capture.Combined, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2 files in", capture.Combined, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(destination, "data", "payload.bin")));
    }

    [Fact]
    public void GodExtraction_ProgressAndCancellationParity()
    {
        string work = CreateTempDir("xiso_batch9_god");
        string iso = CreateIso("xiso_batch9_god", src =>
        {
            File.WriteAllText(Path.Combine(src, "default.xbe"), "xbe");
            Directory.CreateDirectory(Path.Combine(src, "sub"));
            File.WriteAllBytes(Path.Combine(src, "sub", "data.bin"), new byte[5000]);
        });
        string god = Path.Combine(work, "4D5307E6");
        SyntheticGodContainer.CreateFromIso(iso, god, "Batch9 GOD");

        using IXisoImage image = XisoImageFactory.Open(god);
        string destination = Path.Combine(work, "out");
        List<ProgressInfo> events = CollectProgress(out ProgressRecorder recorder);
        Assert.Equal(0, image.Extract(destination, progress: recorder));
        Assert.Contains(events, static e =>
            e.Type == ProgressInfoType.FileAdded &&
            e.Path != null && e.Path.EndsWith("/sub/data.bin", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(destination, "sub", "data.bin")));

        using CancellationTokenSource cts = new();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            image.Extract(Path.Combine(work, "cancelled"), cancellationToken: cts.Token));
    }

    // ------------------------------------------------------------------
    // ARC-05: repair expansion and structured reports
    // ------------------------------------------------------------------

    [Fact]
    public void Repair_NormalizesPaddingEmptyAttributesAndZeroLengthDirectory()
    {
        string isoPath = CreateIso("xiso_batch9_repair", src =>
        {
            File.WriteAllBytes(Path.Combine(src, "abcdefgh.bin"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(src, "readme.txt"), "hello"u8.ToArray());
            Directory.CreateDirectory(Path.Combine(src, "empty"));
        });

        long longHeader = FindRootEntry(isoPath, "abcdefgh.bin");
        // The 8-char name record is 22 bytes DWORD-aligned to 24: patch the two
        // padding bytes to a malformed value.
        long padOffset = longHeader + 14 + "abcdefgh.bin".Length;
        PatchBytes(isoPath, padOffset, [0x55, 0x55]);
        long readmeHeader = FindRootEntry(isoPath, "readme.txt");
        PatchBytes(isoPath, readmeHeader + 12, [0x00]);
        long emptyHeader = FindRootEntry(isoPath, "empty");
        PatchBytes(isoPath, emptyHeader + 8, [0, 0, 0, 0]);

        AuditResult initial = XisoReader.AuditXiso(isoPath);
        Assert.Contains(initial.Issues, static i =>
            i.Contains("malformed padding", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(initial.Issues, static i =>
            i.Contains("no valid attribute bits", StringComparison.OrdinalIgnoreCase));

        List<ProgressInfo> events = CollectProgress(out ProgressRecorder recorder);
        RepairResult result = XisoReader.Repair(isoPath, progress: recorder);

        Assert.True(result.Success, string.Join("; ", result.Remaining));
        Assert.Empty(result.Remaining);
        Assert.Contains(result.Fixes, static f => f.Kind == RepairFixKind.Padding);
        Assert.Contains(result.Fixes, static f => f.Kind == RepairFixKind.Attributes);
        Assert.Contains(result.Fixes, static f => f.Kind == RepairFixKind.DirectorySize);
        Assert.Contains(events, static e => e.Type == ProgressInfoType.FileAdded);
        Assert.Equal(ProgressInfoType.FinishedPacking, events[^1].Type);
        Assert.True(XisoReader.AuditXiso(isoPath).IsValid);

        byte[] repaired = File.ReadAllBytes(isoPath);
        Assert.Equal(Constants.PadByte, repaired[(int)padOffset]);
        Assert.Equal(Constants.PadByte, repaired[(int)padOffset + 1]);
        Assert.Equal(Constants.AttributeArc, repaired[(int)readmeHeader + 12]);
        Assert.Equal((uint)Constants.SectorSize,
            BinaryPrimitives.ReadUInt32LittleEndian(repaired.AsSpan((int)emptyHeader + 8)));
    }

    [Fact]
    public void Repair_CaseDuplicate_ReportedRemainingNotInvented()
    {
        string isoPath = CreateIso("xiso_batch9_dup", src =>
        {
            File.WriteAllText(Path.Combine(src, "a.txt"), "a");
            File.WriteAllText(Path.Combine(src, "b.txt"), "b");
        });
        long headerB = FindRootEntry(isoPath, "b.txt");
        PatchBytes(isoPath, headerB + 14, "A.TXT"u8);

        AuditResult audit = XisoReader.AuditXiso(isoPath);
        Assert.Contains(audit.Issues, static i =>
            i.Contains("Duplicate filename", StringComparison.OrdinalIgnoreCase));

        RepairResult result = XisoReader.Repair(isoPath, createBackup: false);
        Assert.False(result.Success);
        Assert.Empty(result.Fixed);
        Assert.Contains(result.Remaining, static i =>
            i.Contains("Duplicate filename", StringComparison.OrdinalIgnoreCase));
        Assert.Null(result.BackupPath);
    }

    [Fact]
    public void Repair_ProgressCancellation_LeavesImageUnchangedInDryRun()
    {
        string isoPath = CreateIso("xiso_batch9_repair_cancel", src =>
            File.WriteAllText(Path.Combine(src, "readme.txt"), "hello"));
        long header = FindRootEntry(isoPath, "readme.txt");
        using (FileStream fs = new(isoPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fs.Seek(header + 12, SeekOrigin.Begin);
            byte raw = (byte)fs.ReadByte();
            fs.Seek(header + 12, SeekOrigin.Begin);
            fs.WriteByte((byte)(raw | Constants.AttributeReservedMask));
        }

        byte[] before = File.ReadAllBytes(isoPath);
        using CancellationTokenSource preCancelled = new();
        preCancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            XisoReader.Repair(isoPath, dryRun: true, cancellationToken: preCancelled.Token));

        using CancellationTokenSource mid = new();
        Assert.Throws<OperationCanceledException>(() =>
            XisoReader.Repair(isoPath, dryRun: true,
                progress: new CancelOnFirstProgress(mid), cancellationToken: mid.Token));
        Assert.Equal(before, File.ReadAllBytes(isoPath));
        Assert.False(File.Exists(isoPath + ".old"));
    }

    [Fact]
    public void Cli_RepairJson_ReportsStructuredFixes()
    {
        string isoPath = CreateIso("xiso_batch9_repair_json", src =>
            File.WriteAllText(Path.Combine(src, "readme.txt"), "hello"));
        long header = FindRootEntry(isoPath, "readme.txt");
        using (FileStream fs = new(isoPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fs.Seek(header + 12, SeekOrigin.Begin);
            byte raw = (byte)fs.ReadByte();
            fs.Seek(header + 12, SeekOrigin.Begin);
            fs.WriteByte((byte)(raw | Constants.AttributeReservedMask));
        }

        using Capture capture = new();
        Assert.Equal(0, Program.Main(["--repair", "--json", isoPath]));
        using JsonDocument doc = JsonDocument.Parse(capture.Out.Trim());
        JsonElement root = doc.RootElement;
        Assert.Equal("repair", root.GetProperty("command").GetString());
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.False(root.GetProperty("dryRun").GetBoolean());
        Assert.EndsWith(".old", root.GetProperty("backupPath").GetString(), StringComparison.Ordinal);
        Assert.Equal("ok", root.GetProperty("items")[0].GetProperty("status").GetString());
        JsonElement fixedIssue = root.GetProperty("fixed")[0];
        Assert.Equal("attributes", fixedIssue.GetProperty("kind").GetString());
        Assert.Equal("/readme.txt", fixedIssue.GetProperty("path").GetString());
        Assert.Contains("reserved attribute bits", fixedIssue.GetProperty("message").GetString(),
            StringComparison.Ordinal);
        Assert.Equal(0, root.GetProperty("remaining").GetArrayLength());
    }

    // ------------------------------------------------------------------
    // ARC-05: salvage manifest, metadata preservation and cancellation
    // ------------------------------------------------------------------

    [Fact]
    public void Salvage_EmitsManifestPreservesPartialMetadataAndCarriedAttributes()
    {
        string isoPath = CreateIso("xiso_batch9_salvage", src =>
        {
            File.WriteAllText(Path.Combine(src, "good.txt"), "good");
            File.WriteAllText(Path.Combine(src, "huge.txt"), "small");
        });
        long goodHeader = FindRootEntry(isoPath, "good.txt");
        long hugeHeader = FindRootEntry(isoPath, "huge.txt");
        PatchBytes(isoPath, goodHeader + 12,
            [Constants.AttributeArc | Constants.AttributeRo | Constants.AttributeHid]);
        PatchBytes(isoPath, hugeHeader + 8, [0xFF, 0xFF, 0xFF, 0xFF]);

        string output = Path.Combine(CreateTempDir("xiso_batch9_salvage_out"), "out.iso");
        List<ProgressInfo> events = CollectProgress(out ProgressRecorder recorder);
        SalvageResult result = XisoReader.Salvage(isoPath, output, progress: recorder);

        Assert.True(result.Success);
        Assert.Equal(["/good.txt"], result.Copied);
        Assert.Single(result.Skipped);
        Assert.Contains("huge.txt", result.Skipped[0], StringComparison.Ordinal);
        Assert.Single(result.Manifest);
        SalvageManifestEntry manifest = result.Manifest[0];
        Assert.Equal("/huge.txt", manifest.Path);
        Assert.Equal(SalvageIssueKind.Truncated, manifest.Kind);
        Assert.Equal("truncated", manifest.Category);
        Assert.Equal(uint.MaxValue, manifest.Size);
        Assert.NotNull(manifest.Sector);
        Assert.Equal(Constants.AttributeArc, manifest.Attributes);
        Assert.Contains("truncated", manifest.Category, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(events, static e => e.Type == ProgressInfoType.FileProgress);
        Assert.Contains(events, static e => e.Type == ProgressInfoType.FileAdded);
        Assert.Equal(ProgressInfoType.FinishedPacking, events[^1].Type);

        EntryInfo? carried = XisoReader.GetEntryInfo(output, "/good.txt");
        Assert.NotNull(carried);
        Assert.Equal(
            (byte)(Constants.AttributeArc | Constants.AttributeRo | Constants.AttributeHid),
            carried.Attributes);
        Assert.True(XisoReader.AuditXiso(output).IsValid);
    }

    [Fact]
    public void Salvage_Cancellation_RemovesStagingAndLeavesNoOutput()
    {
        string isoPath = CreateIso("xiso_batch9_salvage_cancel", src =>
        {
            byte[] payload = new byte[150_000];
            new Random(11).NextBytes(payload);
            File.WriteAllBytes(Path.Combine(src, "big.bin"), payload);
        });
        string output = Path.Combine(CreateTempDir("xiso_batch9_salvage_cancel_out"), "out.iso");
        byte[] before = File.ReadAllBytes(isoPath);

        using CancellationTokenSource preCancelled = new();
        preCancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            XisoReader.Salvage(isoPath, output, cancellationToken: preCancelled.Token));

        using CancellationTokenSource mid = new();
        Assert.Throws<OperationCanceledException>(() =>
            XisoReader.Salvage(isoPath, output, progress: new CancelOnFirstFileProgress(mid),
                cancellationToken: mid.Token));
        Assert.False(File.Exists(output));
        Assert.Equal(before, File.ReadAllBytes(isoPath));
    }

    [Fact]
    public void Cli_SalvageJsonAndManifestFile_ReportSkippedEntries()
    {
        string isoPath = CreateIso("xiso_batch9_salvage_cli", src =>
        {
            File.WriteAllText(Path.Combine(src, "good.txt"), "good");
            File.WriteAllText(Path.Combine(src, "huge.txt"), "small");
        });
        long hugeHeader = FindRootEntry(isoPath, "huge.txt");
        PatchBytes(isoPath, hugeHeader + 8, [0xFF, 0xFF, 0xFF, 0xFF]);
        string work = CreateTempDir("xiso_batch9_salvage_cli_work");
        string output = Path.Combine(work, "out.iso");
        string manifestPath = Path.Combine(work, "reports", "manifest.json");

        using Capture capture = new();
        Assert.Equal(0, Program.Main([
            "--salvage", "--json", "--salvage-manifest", manifestPath, "--repair-out", output, isoPath
        ]));
        using JsonDocument report = JsonDocument.Parse(capture.Out.Trim());
        JsonElement root = report.RootElement;
        Assert.Equal("salvage", root.GetProperty("command").GetString());
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal(1, root.GetProperty("skipped").GetInt32());
        Assert.Equal(output, root.GetProperty("output").GetString());
        Assert.Equal(manifestPath, root.GetProperty("manifestPath").GetString());
        Assert.Contains(root.GetProperty("copied").EnumerateArray(),
            static item => string.Equals(item.GetString(), "/good.txt", StringComparison.Ordinal));
        JsonElement manifestItem = root.GetProperty("manifest")[0];
        Assert.Equal("/huge.txt", manifestItem.GetProperty("path").GetString());
        Assert.Equal("truncated", manifestItem.GetProperty("kind").GetString());
        Assert.True(manifestItem.TryGetProperty("size", out _));
        Assert.True(manifestItem.TryGetProperty("sector", out _));

        Assert.True(File.Exists(manifestPath));
        using JsonDocument manifestDoc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        JsonElement manifestRoot = manifestDoc.RootElement;
        Assert.Equal("salvage-manifest", manifestRoot.GetProperty("command").GetString());
        Assert.Equal(1, manifestRoot.GetProperty("manifest").GetArrayLength());
        Assert.Equal("/huge.txt", manifestRoot.GetProperty("manifest")[0].GetProperty("path").GetString());
    }

    [Fact]
    public void Salvage_ClassifiesDuplicateAndPreservesDirectoryAttributes()
    {
        string isoPath = CreateIso("xiso_batch9_salvage_dup", src =>
        {
            Directory.CreateDirectory(Path.Combine(src, "sub"));
            File.WriteAllText(Path.Combine(src, "sub", "nested.txt"), "nested");
            File.WriteAllText(Path.Combine(src, "a.txt"), "a");
            File.WriteAllText(Path.Combine(src, "b.txt"), "b");
        });
        long subHeader = FindRootEntry(isoPath, "sub");
        PatchBytes(isoPath, subHeader + 12, [Constants.AttributeDir | Constants.AttributeHid]);
        long headerB = FindRootEntry(isoPath, "b.txt");
        PatchBytes(isoPath, headerB + 14, "a.txt"u8);

        string output = Path.Combine(CreateTempDir("xiso_batch9_salvage_dup_out"), "out.iso");
        SalvageResult result = XisoReader.Salvage(isoPath, output);

        Assert.True(result.Success);
        Assert.Single(result.Skipped);
        Assert.Contains("duplicate", result.Skipped[0], StringComparison.Ordinal);
        Assert.Single(result.Manifest);
        Assert.Equal(SalvageIssueKind.DuplicateName, result.Manifest[0].Kind);
        Assert.Equal("duplicate", result.Manifest[0].Category);
        Assert.Equal("/a.txt", result.Manifest[0].Path);
        EntryInfo? sub = XisoReader.GetEntryInfo(output, "/sub");
        Assert.NotNull(sub);
        Assert.Equal((byte)(Constants.AttributeDir | Constants.AttributeHid), sub.Attributes);
    }

    [Fact]
    public void Cli_SalvageManifestWithoutSalvage_IsRejected()
    {
        string isoPath = CreateIso("xiso_batch9_manifest_guard", src =>
            File.WriteAllText(Path.Combine(src, "a.txt"), "a"));
        using Capture capture = new();
        Assert.Equal(1, Program.Main(["-x", "--salvage-manifest", "m.json", isoPath]));
        Assert.Contains("--salvage-manifest requires --salvage", capture.Combined, StringComparison.Ordinal);
    }

    private sealed class ProgressRecorder(List<ProgressInfo> events) : IProgress<ProgressInfo>
    {
        public void Report(ProgressInfo value) => events.Add(value);
    }

    private sealed class CancelOnFirstProgress(CancellationTokenSource cts) : IProgress<ProgressInfo>
    {
        private int _cancelled;

        public void Report(ProgressInfo value)
        {
            if (Interlocked.Exchange(ref _cancelled, 1) == 0)
                cts.Cancel();
        }
    }

    private sealed class CancelOnFirstFileProgress(CancellationTokenSource cts) : IProgress<ProgressInfo>
    {
        private int _cancelled;

        public void Report(ProgressInfo value)
        {
            if (value.Type is ProgressInfoType.FileAdded or ProgressInfoType.FileProgress &&
                Interlocked.Exchange(ref _cancelled, 1) == 0)
            {
                cts.Cancel();
            }
        }
    }

    private sealed class Capture : IDisposable
    {
        private readonly TextWriter _origOut = Logger.Out;
        private readonly TextWriter _origErr = Logger.Error;
        private readonly bool _origQuiet = Logger.Quiet;
        private readonly bool _origRealQuiet = Logger.RealQuiet;
        private readonly bool _origRoute = Logger.RouteInfoToError;
        private readonly StringWriter _out = new();
        private readonly StringWriter _err = new();

        internal Capture()
        {
            Logger.Out = _out;
            Logger.Error = _err;
            Logger.Quiet = false;
            Logger.RealQuiet = false;
            Logger.RouteInfoToError = false;
        }

        internal string Out => _out.ToString();
        internal string Combined => _out.ToString() + _err;

        public void Dispose()
        {
            Logger.Out = _origOut;
            Logger.Error = _origErr;
            Logger.Quiet = _origQuiet;
            Logger.RealQuiet = _origRealQuiet;
            Logger.RouteInfoToError = _origRoute;
            _out.Dispose();
            _err.Dispose();
        }
    }
}
