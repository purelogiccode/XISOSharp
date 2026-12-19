using CCISharp;
using XISOSharp.BlockDevice;
using XISOSharp.Models;

namespace XISOSharp.Tests;

/// <summary>
/// INP-04 transactional patching/rollback/cancellation and FMT-06 CCI stream
/// APIs, encoding capability profiles and unified split-part validation.
/// </summary>
[Collection("Sequential")]
public sealed class BacklogBatch7Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        XisoPatcher.PatchPhaseHook = null;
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

    private string CreateIsoFromSource(string source)
    {
        string outDir = CreateTempDir("xiso_batch7_iso");
        Assert.Equal(0, XisoWriter.CreateXiso(source, outDir, null, null, out string? iso, "game.iso", null,
            fileTime: 0));
        Assert.NotNull(iso);
        return iso;
    }

    private (string Iso, string HostDir) CreateGrowPatchFixture()
    {
        string work = CreateTempDir("xiso_batch7_grow");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        for (int i = 0; i < 102; i++)
            File.WriteAllBytes(Path.Combine(src, $"f{i:D3}"), []);
        string iso = CreateIsoFromSource(src);
        SectorLayout layout = XisoReader.GetSectorLayout(iso);
        ulong free = 0;
        foreach (SectorRange range in layout.FreeRanges)
            free += range.SectorCount;

        string host = CreateTempDir("xiso_batch7_host");
        string longName = "added-" + new string('x', 120) + ".bin";
        int bytes = checked((int)((free + 8) * Constants.SectorSize));
        File.WriteAllBytes(Path.Combine(host, longName), new byte[bytes]);
        return (iso, host);
    }

    [Theory]
    [InlineData("data")]
    [InlineData("table")]
    [InlineData("header")]
    [InlineData("wipe")]
    [InlineData("descriptors")]
    public void Patch_DirectoryCopy_FailureAtPhase_RollsBackWithoutBackup(string failPhase)
    {
        (string iso, string host) = CreateGrowPatchFixture();
        byte[] original = File.ReadAllBytes(iso);
        XisoPatcher.PatchPhaseHook = phase =>
        {
            if (string.Equals(phase, failPhase, StringComparison.Ordinal))
                throw new IOException($"injected failure at {phase}");
        };

        IOException exception = Assert.Throws<IOException>(() =>
            XisoPatcher.CopyIntoImage(iso, host, "/", new XisoPatchOptions
            {
                CreateBackup = false,
                AllowGrow = true,
            }));

        Assert.Contains("injected failure", exception.Message, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllBytes(iso));
        Assert.False(File.Exists(iso + ".old"));
    }

    [Theory]
    [InlineData("preflight")]
    [InlineData("backup")]
    [InlineData("grow")]
    [InlineData("data")]
    [InlineData("table")]
    [InlineData("header")]
    [InlineData("wipe")]
    [InlineData("descriptors")]
    [InlineData("commit")]
    public void Patch_DirectoryCopy_CancelledAtPhase_RollsBackWithoutBackup(string cancelPhase)
    {
        (string iso, string host) = CreateGrowPatchFixture();
        byte[] original = File.ReadAllBytes(iso);
        using CancellationTokenSource cts = new();
        CancellationToken cancellationToken = cts.Token;
        XisoPatcher.PatchPhaseHook = phase =>
        {
            if (string.Equals(phase, cancelPhase, StringComparison.Ordinal))
                throw new OperationCanceledException(cancellationToken);
        };

        Assert.Throws<OperationCanceledException>(() =>
            XisoPatcher.CopyIntoImage(iso, host, "/", new XisoPatchOptions
            {
                CreateBackup = false,
                AllowGrow = true,
                CancellationToken = cancellationToken,
            }));

        Assert.Equal(original, File.ReadAllBytes(iso));
        Assert.False(File.Exists(iso + ".old"));
    }

    [Fact]
    public void Patch_SingleFile_FailureBetweenDataAndTable_RollsBackAndKeepsBackupOptional()
    {
        (string iso, string hostDir) = CreateGrowPatchFixture();
        string hostFile = Directory.GetFiles(hostDir).Single();
        byte[] original = File.ReadAllBytes(iso);
        long originalLength = original.Length;
        XisoPatcher.PatchPhaseHook = phase =>
        {
            if (string.Equals(phase, "table", StringComparison.Ordinal))
                throw new IOException("injected single-file table failure");
        };

        Assert.Throws<IOException>(() =>
            XisoPatcher.CopyIntoImage(iso, hostFile, "/new-large.bin", new XisoPatchOptions
            {
                CreateBackup = false,
                AllowGrow = true,
            }));

        Assert.Equal(originalLength, new FileInfo(iso).Length);
        Assert.Equal(original, File.ReadAllBytes(iso));
        Assert.False(File.Exists(iso + ".old"));
    }

    [Fact]
    public void Patch_Mutation_FailureAtHeader_RollsBackWithoutBackup()
    {
        string work = CreateTempDir("xiso_batch7_mut");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(src, "b.txt"), "bravo");
        string iso = CreateIsoFromSource(src);
        byte[] original = File.ReadAllBytes(iso);
        XisoPatcher.PatchPhaseHook = phase =>
        {
            if (string.Equals(phase, "header", StringComparison.Ordinal))
                throw new IOException("injected mutation header failure");
        };

        Assert.Throws<IOException>(() =>
            XisoPatcher.Remove(iso, "/a.txt", new XisoPatchOptions { CreateBackup = false }));

        Assert.Equal(original, File.ReadAllBytes(iso));
        Assert.Equal("alpha", ReadFile(iso, "/a.txt"));
        Assert.False(File.Exists(iso + ".old"));
    }

    [Fact]
    public void Patch_WithBackup_Failure_RestoresImageAndPreservesBackup()
    {
        string work = CreateTempDir("xiso_batch7_backup");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "alpha");
        string iso = CreateIsoFromSource(src);
        byte[] original = File.ReadAllBytes(iso);
        string host = Path.Combine(CreateTempDir("xiso_batch7_backup_host"), "new.bin");
        File.WriteAllBytes(host, new byte[5000]);
        XisoPatcher.PatchPhaseHook = phase =>
        {
            if (string.Equals(phase, "table", StringComparison.Ordinal))
                throw new IOException("injected failure with backup");
        };

        Assert.Throws<IOException>(() =>
            XisoPatcher.CopyIntoImage(iso, host, "/new.bin", new XisoPatchOptions
            {
                CreateBackup = true,
            }));

        Assert.Equal(original, File.ReadAllBytes(iso));
        Assert.Equal(original, File.ReadAllBytes(iso + ".old"));
    }

    [Fact]
    public void Patch_Progress_ReportsByteProgressFileAddedAndFinished()
    {
        string work = CreateTempDir("xiso_batch7_progress");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "alpha");
        string iso = CreateIsoFromSource(src);
        string hostDir = CreateTempDir("xiso_batch7_progress_host");
        byte[] payload = new byte[200_000];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)((i * 17) & 0xFF);
        File.WriteAllBytes(Path.Combine(hostDir, "big.bin"), payload);
        List<ProgressInfo> events = [];
        ProgressRecorder progress = new(events);

        XisoPatcher.CopyIntoImage(iso, hostDir, "/", new XisoPatchOptions
        {
            CreateBackup = false,
            Progress = progress,
        });

        Assert.Contains(events, static e => e.Type == ProgressInfoType.FileProgress);
        Assert.Contains(events, static e => e.Type == ProgressInfoType.FileAdded &&
                                             e.Path != null && e.Path.EndsWith("/big.bin", StringComparison.Ordinal));
        Assert.Equal(ProgressInfoType.FinishedPacking, events[^1].Type);

        string hostFile = Path.Combine(CreateTempDir("xiso_batch7_progress_file"), "single.bin");
        File.WriteAllBytes(hostFile, payload);
        List<ProgressInfo> singleEvents = [];
        XisoPatcher.CopyIntoImage(iso, hostFile, "/single.bin", new XisoPatchOptions
        {
            CreateBackup = false,
            Progress = new ProgressRecorder(singleEvents),
        });
        Assert.Contains(singleEvents, static e => e.Type == ProgressInfoType.FileProgress);
        Assert.Contains(singleEvents, static e => e.Type == ProgressInfoType.FileAdded &&
                                                  string.Equals(e.Path, "/single.bin", StringComparison.Ordinal));
        Assert.Equal(ProgressInfoType.FinishedPacking, singleEvents[^1].Type);
    }

    [Fact]
    public void Patch_CancelledDuringDataCopy_RollsBack()
    {
        string work = CreateTempDir("xiso_batch7_cancel_data");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "alpha");
        string iso = CreateIsoFromSource(src);
        byte[] original = File.ReadAllBytes(iso);
        string host = Path.Combine(CreateTempDir("xiso_batch7_cancel_host"), "big.bin");
        File.WriteAllBytes(host, new byte[300_000]);
        using CancellationTokenSource cts = new();
        CancellationToken cancellationToken = cts.Token;
        ProgressRecorder progress = new(events =>
        {
            if (events.Count > 0 && events[^1].Type == ProgressInfoType.FileProgress)
                throw new OperationCanceledException(cancellationToken);
        });

        Assert.Throws<OperationCanceledException>(() =>
            XisoPatcher.CopyIntoImage(iso, host, "/big.bin", new XisoPatchOptions
            {
                CreateBackup = false,
                AllowGrow = true,
                CancellationToken = cancellationToken,
                Progress = progress,
            }));

        Assert.Equal(original, File.ReadAllBytes(iso));
        Assert.False(File.Exists(iso + ".old"));
    }

    [Fact]
    public void Cci_EncodingProfiles_DescribeEveryLevel()
    {
        Assert.Equal(13, XisoCci.EncodingProfiles.Count);
        for (int level = 0; level <= 12; level++)
        {
            XisoCciEncodingProfile profile = XisoCci.GetEncodingProfile(level);
            Assert.Equal(level, profile.Level);
            if (level == 0)
            {
                Assert.Equal(XisoCciEncoder.Store, profile.Encoder);
                Assert.Equal(0, profile.Acceleration);
                Assert.Equal(XisoCciParity.Exact, profile.ReferenceParity);
            }
            else if (level <= 9)
            {
                Assert.Equal(XisoCciEncoder.FastLz4, profile.Encoder);
                Assert.Equal(Math.Clamp(10 - level, 1, 10), profile.Acceleration);
                Assert.Equal(XisoCciParity.BestEffort, profile.ReferenceParity);
            }
            else
            {
                Assert.Equal(XisoCciEncoder.HighCompressionLz4, profile.Encoder);
                Assert.Equal(0, profile.Acceleration);
                Assert.Equal(XisoCciParity.BestEffort, profile.ReferenceParity);
            }

            Assert.False(string.IsNullOrWhiteSpace(profile.Description));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => XisoCci.GetEncodingProfile(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => XisoCci.GetEncodingProfile(13));
    }

    [Fact]
    public void Cci_Stream_RoundTripsAndParallelIsByteIdentical()
    {
        byte[] raw = new byte[256 * 2048];
        for (int i = 0; i < raw.Length; i++)
            raw[i] = i % 211 == 0 ? (byte)(i / 211) : (byte)(i % 7 == 0 ? 0x5A : 0x00);

        using MemoryStream source = new(raw, writable: false);
        using MemoryStream sequential = new();
        List<ProgressInfo> progress = [];
        XisoCci.CompressStream(source, sequential, level: 9, jobs: 1,
            progress: new ProgressRecorder(progress));
        Assert.Equal((byte)'C', sequential.ToArray()[0]);
        Assert.Equal((byte)'C', sequential.ToArray()[1]);
        Assert.Equal((byte)'I', sequential.ToArray()[2]);
        Assert.Equal((byte)'M', sequential.ToArray()[3]);
        Assert.Equal(ProgressInfoType.FinishedPacking, progress[^1].Type);

        using MemoryStream parallel = new();
        XisoCci.CompressStream(source, parallel, level: 9, jobs: 4);
        Assert.Equal(sequential.ToArray(), parallel.ToArray());

        sequential.Seek(0, SeekOrigin.Begin);
        using MemoryStream decoded = new();
        decoded.WriteByte(0xEE);
        List<ProgressInfo> decompressProgress = [];
        XisoCci.DecompressStream(sequential, decoded, progress: new ProgressRecorder(decompressProgress));
        Assert.Equal(raw, decoded.ToArray());
        Assert.Contains(decompressProgress, static e => e.Type == ProgressInfoType.FileProgress);
        Assert.Equal(ProgressInfoType.FinishedPacking, decompressProgress[^1].Type);
    }

    [Fact]
    public void Cci_Stream_FileStreams_RoundTrip()
    {
        string work = CreateTempDir("xiso_batch7_cci_stream");
        byte[] raw = new byte[64 * 2048];
        for (int i = 0; i < raw.Length; i++)
            raw[i] = (byte)((i * 29) & 0xFF);
        string sourcePath = Path.Combine(work, "raw.iso");
        string cciPath = Path.Combine(work, "raw.cci");
        string decodedPath = Path.Combine(work, "decoded.iso");
        File.WriteAllBytes(sourcePath, raw);

        using (FileStream source = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (FileStream cci = new(cciPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            XisoCci.CompressStream(source, cci, level: 12, jobs: 2);
        }

        using (FileStream cci = new(cciPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (FileStream decoded = new(decodedPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            XisoCci.DecompressStream(cci, decoded);
        }

        Assert.Equal(raw, File.ReadAllBytes(decodedPath));
    }

    [Fact]
    public void Cci_Stream_InvalidArgumentsAndData_Throw()
    {
        using MemoryStream raw = new(new byte[4096], writable: false);
        using MemoryStream dest = new();
        Assert.Throws<ArgumentOutOfRangeException>(() => XisoCci.CompressStream(raw, dest, level: 13));
        Assert.Throws<ArgumentOutOfRangeException>(() => XisoCci.CompressStream(raw, dest, level: 9, jobs: 0));
        using CancellationTokenSource cts = new();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => XisoCci.CompressStream(raw, dest, ct: cts.Token));

        using MemoryStream garbage = new(new byte[64], writable: false);
        using MemoryStream decoded = new();
        Assert.Throws<InvalidDataException>(() => XisoCci.DecompressStream(garbage, decoded));
        Assert.Throws<OperationCanceledException>(() => XisoCci.DecompressStream(garbage, decoded, ct: cts.Token));
    }

    [Fact]
    public void Cci_MultiDigitPartGap_IsReportedByDetectionAndExtraction()
    {
        string work = CreateTempDir("xiso_batch7_cci_gap");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "hello");
        byte[] payload = new byte[200_000];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)((i * 31) + 7);
        File.WriteAllBytes(Path.Combine(src, "big.bin"), payload);
        string iso = CreateIsoFromSource(src);
        byte[] raw = File.ReadAllBytes(iso);
        int totalSectors = raw.Length / CciFormat.SectorSize;
        Assert.True(totalSectors >= 10);
        int baseSectors = totalSectors / 10;
        int remainder = totalSectors % 10;
        int startSector = 0;
        for (int part = 1; part <= 10; part++)
        {
            int sectorCount = baseSectors + (part <= remainder ? 1 : 0);
            string chunk = Path.Combine(work, $"chunk-{part}.iso");
            using (FileStream output = File.Create(chunk))
            {
                output.Write(raw, startSector * CciFormat.SectorSize, sectorCount * CciFormat.SectorSize);
            }

            Assert.Equal(0, XisoCci.CompressToCci(chunk, Path.Combine(work, $"game.{part}.cci"),
                level: 0, splitBytes: 0));
            startSector += sectorCount;
        }

        string part10 = Path.Combine(work, "game.10.cci");
        Assert.True(XisoImageSource.TryDetect(part10, out XisoImageSourceInfo? info));
        Assert.NotNull(info);
        Assert.Equal(10, info.Parts.Count);

        File.Delete(Path.Combine(work, "game.5.cci"));
        InvalidDataException detect = Assert.Throws<InvalidDataException>(() =>
            XisoImageSource.TryDetect(part10, out _));
        Assert.Contains("missing", detect.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("part 5", detect.Message, StringComparison.OrdinalIgnoreCase);

        InvalidDataException extract = Assert.Throws<InvalidDataException>(() =>
            XisoCci.DecompressToIso(part10, Path.Combine(work, "out.iso")));
        Assert.Contains("missing", extract.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Cci_MixedPartHeader_IsReportedConsistently()
    {
        string work = CreateTempDir("xiso_batch7_cci_mixed");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        byte[] payload = new byte[130_000];
        new Random(77).NextBytes(payload);
        File.WriteAllBytes(Path.Combine(src, "big.bin"), payload);
        string iso = CreateIsoFromSource(src);
        byte[] raw = File.ReadAllBytes(iso);
        int totalSectors = raw.Length / CciFormat.SectorSize;
        int firstSectors = totalSectors / 2;
        string chunk1 = Path.Combine(work, "chunk1.iso");
        string chunk2 = Path.Combine(work, "chunk2.iso");
        using (FileStream fs = File.Create(chunk1))
            fs.Write(raw, 0, firstSectors * CciFormat.SectorSize);
        using (FileStream fs = File.Create(chunk2))
            fs.Write(raw, firstSectors * CciFormat.SectorSize,
                (totalSectors - firstSectors) * CciFormat.SectorSize);
        string first = Path.Combine(work, "game.1.cci");
        string second = Path.Combine(work, "game.2.cci");
        Assert.Equal(0, XisoCci.CompressToCci(chunk1, first, level: 0, splitBytes: 0));
        Assert.Equal(0, XisoCci.CompressToCci(chunk2, second, level: 0, splitBytes: 0));

        using (FileStream corrupt = new(second, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            corrupt.Seek(0, SeekOrigin.Begin);
            corrupt.Write([0, 0, 0, 0]);
        }

        Assert.Throws<InvalidDataException>(() => XisoImageSource.TryDetect(first, out _));
        Assert.Throws<InvalidDataException>(() => XisoCci.DecompressToIso(first, Path.Combine(work, "out.iso")));
        Assert.Throws<InvalidDataException>(() => new CciBlockDevice(first));
    }

    [Fact]
    public void Ciso_MixedPartLengths_AreRejectedByDetection()
    {
        string work = CreateTempDir("xiso_batch7_ciso_mixed");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        byte[] payload = new byte[131_072];
        new Random(123).NextBytes(payload);
        File.WriteAllBytes(Path.Combine(src, "big.bin"), payload);
        string iso = CreateIsoFromSource(src);
        string cso = Path.Combine(work, "game.cso");
        Assert.Equal(0, CisoWriter.CompressToCso(iso, cso, level: 6, splitBytes: 32_768));
        string first = Path.Combine(work, "game.1.cso");
        string second = Path.Combine(work, "game.2.cso");
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));

        File.Copy(first, second, overwrite: true);
        InvalidDataException exception = Assert.Throws<InvalidDataException>(() =>
            XisoImageSource.TryDetect(first, out _));
        Assert.Contains("mixed", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void XisoSplitter_Join_MissingAndMixedParts_ReportClearErrors()
    {
        string work = CreateTempDir("xiso_batch7_split_join");
        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);
        byte[] payload = new byte[131_072];
        new Random(321).NextBytes(payload);
        File.WriteAllBytes(Path.Combine(src, "big.bin"), payload);
        string iso = CreateIsoFromSource(src);
        string basePath = Path.Combine(work, "game");
        IReadOnlyList<string> parts = XisoSplitter.Split(iso, basePath, 32 * 1024);
        Assert.True(parts.Count >= 3);

        string output = Path.Combine(work, "joined.iso");
        File.Delete(parts[1]);
        InvalidDataException gap = Assert.Throws<InvalidDataException>(() =>
            XisoSplitter.Join(parts[0], output));
        Assert.Contains("missing", gap.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(output));
        Assert.Throws<InvalidDataException>(() => XisoImageSource.TryDetect(parts[0], out _));

        string mixedBase = Path.Combine(work, "mixed");
        IReadOnlyList<string> mixedParts = XisoSplitter.Split(iso, mixedBase, 32 * 1024);
        long truncated = new FileInfo(mixedParts[0]).Length - 1;
        using (FileStream fs = new(mixedParts[0], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fs.SetLength(truncated);
        }

        InvalidDataException mixed = Assert.Throws<InvalidDataException>(() =>
            XisoSplitter.Join(mixedParts[0], output));
        Assert.Contains("sector-aligned", mixed.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(output));
    }

    private static string ReadFile(string iso, string path)
    {
        using XisoImage image = XisoImage.Open(iso);
        using Stream stream = image.OpenReadStream(path);
        using MemoryStream copy = new();
        stream.CopyTo(copy);
        return System.Text.Encoding.UTF8.GetString(copy.ToArray());
    }

    private sealed class ProgressRecorder(Action<List<ProgressInfo>>? onChange = null) : IProgress<ProgressInfo>
    {
        private readonly List<ProgressInfo> _events = [];

        public ProgressRecorder(List<ProgressInfo> sink, Action<ProgressInfo>? onReport = null)
            : this(events =>
            {
                sink.Add(events[^1]);
                onReport?.Invoke(events[^1]);
            })
        {
        }

        public void Report(ProgressInfo value)
        {
            _events.Add(value);
            onChange?.Invoke(_events);
        }
    }
}
