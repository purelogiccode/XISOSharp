using System.Buffers.Binary;
using System.Security.Cryptography;
using XISOSharp.BlockDevice;
using XISOSharp.Models;
using XISOSharp.TestDataGenerator;

namespace XISOSharp.Tests;

/// <summary>
/// Tests for CisoWriter / CisoReader: compression, decompression, stream variants,
/// IsCso detection, random-access reads and error handling.
/// Mirrors IntegrationTests style with temp-directory isolation.
/// </summary>
[Collection("Sequential")]
public class CisoTests : IDisposable
{
    // Resolved via TestDataLocator (BUG-TEST-006): no fragile 4x ".." literal.
    private static readonly string TestDataRoot = TestDataLocator.GetTestDataRoot(AppContext.BaseDirectory);

    private static readonly string SourceDir = Path.Combine(TestDataRoot, "source");

    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        // BUG-TEST-008: delete each tracked dir once; distinguish expected
        // cleanup failures instead of swallowing everything in a bare catch.
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
            }
            catch (DirectoryNotFoundException)
            {
                // Already removed by the test itself.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort cleanup.
            }
            catch (IOException)
            {
                // Best-effort cleanup (locked file).
            }

            try
            {
                if (File.Exists(dir))
                {
                    File.Delete(dir);
                }
            }
            catch (DirectoryNotFoundException)
            {
                // Already removed.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort cleanup.
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "xiso_ciso_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private string CreateTempIso(string? sourceDir = null)
    {
        sourceDir ??= SourceDir;
        string outDir = CreateTempDir();
        int rc = XisoWriter.CreateXiso(sourceDir, outDir, null, null, out string? outPath, null, null);
        Assert.Equal(0, rc);
        Assert.NotNull(outPath);
        Assert.True(File.Exists(outPath));
        // BUG-TEST-008: outPath already lives under outDir (tracked above);
        // do not double-track its directory.
        return outPath;
    }

    private static byte[] ComputeSha256(string path) => SHA256.HashData(File.ReadAllBytes(path));

    private static byte[] ComputeSha256Bytes(byte[] data) => SHA256.HashData(data);

    /// <summary>Cancels the token after the Nth progress report (synchronous, deterministic).</summary>
    private sealed class CancelAfterReports : IProgress<ProgressInfo>
    {
        private readonly CancellationTokenSource _cts;
        private readonly int _after;
        private int _count;

        internal CancelAfterReports(CancellationTokenSource cts, int after)
        {
            _cts = cts;
            _after = after;
        }

        public void Report(ProgressInfo value)
        {
            if (++_count >= _after)
                _cts.Cancel();
        }
    }

    [Fact]
    public void CompressToCso_CancelledSplit_RemovesPartialParts()
    {
        // Cancels on the first per-sector report: part 1 exists and its handle
        // is open. Cleanup must close the parts before deleting them, or the
        // Windows FileShare.None lock leaves the partial part behind (Todo #54).
        string isoPath = CreateTempIso();
        string outDir = CreateTempDir();
        string output = Path.Combine(outDir, "game.cso");
        using CancellationTokenSource cts = new();

        Assert.Throws<OperationCanceledException>(() => CisoWriter.CompressToCso(isoPath, output,
            splitBytes: 1024 * 1024, progress: new CancelAfterReports(cts, after: 2), ct: cts.Token));

        Assert.Empty(Directory.GetFiles(outDir, "*.cso"));
    }

    [Fact]
    public void CompressToCso_FromIsoFile_ProducesCsoAndIsCsoTrue()
    {
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "out.cso");

        int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: 6);
        Assert.Equal(0, rc);
        Assert.True(File.Exists(csoPath));
        Assert.True(CisoReader.IsCso(csoPath));
        Assert.True(new FileInfo(csoPath).Length > 0);
        Assert.True(new FileInfo(csoPath).Length >= 24); // at least header
    }

    [Fact]
    public void CompressToCso_FromCisoSource_ReadsDecompressedView()
    {
        string isoPath = CreateTempIso();
        string work = CreateTempDir();
        string first = Path.Combine(work, "first.cso");
        string second = Path.Combine(work, "second.cso");
        string decompressed = Path.Combine(work, "second.iso");

        Assert.Equal(0, CisoWriter.CompressToCso(isoPath, first, level: 6));
        Assert.Equal(0, CisoWriter.CompressToCso(first, second, level: 6));
        Assert.Equal(0, CisoReader.DecompressToIso(second, decompressed));

        Assert.Equal(ComputeSha256(isoPath), ComputeSha256(decompressed));
    }

    [Fact]
    public void CompressToCso_FromDirectory_DirectlyProducesCso()
    {
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "dir.cso");

        int rc = CisoWriter.CompressToCso(SourceDir, csoPath, level: 6);
        Assert.Equal(0, rc);
        Assert.True(File.Exists(csoPath));
        Assert.True(CisoReader.IsCso(csoPath));
    }

    [Fact]
    public void DecompressToIso_RoundTrip_PreservesContentSha256()
    {
        string isoPath = CreateTempIso();
        byte[] origHash = ComputeSha256(isoPath);

        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "rt.cso");
        int cRc = CisoWriter.CompressToCso(isoPath, csoPath, level: 6);
        Assert.Equal(0, cRc);

        string decDir = CreateTempDir();
        string decPath = Path.Combine(decDir, "rt.iso");
        int dRc = CisoReader.DecompressToIso(csoPath, decPath);
        Assert.Equal(0, dRc);
        Assert.True(File.Exists(decPath));

        byte[] decHash = ComputeSha256(decPath);
        Assert.Equal(origHash, decHash);
    }

    [Fact]
    public void CompressStream_DecompressStream_MemoryStreams_RoundTrip()
    {
        string isoPath = CreateTempIso();
        byte[] isoBytes = File.ReadAllBytes(isoPath);

        using MemoryStream src = new(isoBytes, writable: false);
        using MemoryStream compressed = new();
        CisoWriter.CompressStream(src, compressed, level: 6);

        Assert.True(compressed.Length > 24);

        compressed.Seek(0, SeekOrigin.Begin);
        using MemoryStream decompressed = new();
        CisoReader.DecompressStream(compressed, decompressed);

        byte[] result = decompressed.ToArray();
        // decompressed length should equal original (may include padding trimmed to original size)
        Assert.Equal(isoBytes.Length, result.Length);
        Assert.Equal(ComputeSha256Bytes(isoBytes), ComputeSha256Bytes(result));
    }

    [Fact]
    public void DecompressStream_DestinationPositionNonZero_WritesFromStart()
    {
        string isoPath = CreateTempIso();
        byte[] isoBytes = File.ReadAllBytes(isoPath);
        using MemoryStream src = new(isoBytes, writable: false);
        using MemoryStream compressed = new();
        CisoWriter.CompressStream(src, compressed, level: 6);

        compressed.Seek(0, SeekOrigin.Begin);
        using MemoryStream decompressed = new();
        decompressed.WriteByte(0xEE);
        CisoReader.DecompressStream(compressed, decompressed);

        Assert.Equal(isoBytes, decompressed.ToArray());
    }

    [Fact]
    public void CompressToCso_WithLevelZero_StoresPlainAndRoundTrips()
    {
        string isoPath = CreateTempIso();
        byte[] origHash = ComputeSha256(isoPath);

        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "level0.cso");
        int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: 0);
        Assert.Equal(0, rc);
        Assert.True(CisoReader.IsCso(csoPath));

        string decDir = CreateTempDir();
        string decPath = Path.Combine(decDir, "level0.iso");
        int dRc = CisoReader.DecompressToIso(csoPath, decPath);
        Assert.Equal(0, dRc);
        Assert.Equal(origHash, ComputeSha256(decPath));
    }

    [Fact]
    public void CompressToCso_WithVariousLevels_RoundTrip()
    {
        string isoPath = CreateTempIso();
        byte[] origHash = ComputeSha256(isoPath);

        foreach (int level in new[] { 1, 6, 9 })
        {
            string csoDir = CreateTempDir();
            string csoPath = Path.Combine(csoDir, $"level{level}.cso");
            int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: level);
            Assert.Equal(0, rc);
            Assert.True(CisoReader.IsCso(csoPath));

            string decDir = CreateTempDir();
            string decPath = Path.Combine(decDir, $"level{level}.iso");
            int dRc = CisoReader.DecompressToIso(csoPath, decPath);
            Assert.Equal(0, dRc);
            Assert.Equal(origHash, ComputeSha256(decPath));
        }
    }

    [Fact]
    public void CompressToCso_WithJobs_IsByteIdenticalToSequential()
    {
        string isoPath = CreateTempIso();
        string dir = CreateTempDir();
        string sequential = Path.Combine(dir, "sequential.cso");
        string parallel = Path.Combine(dir, "parallel.cso");

        Assert.Equal(0, CisoWriter.CompressToCso(isoPath, sequential, level: 9));
        Assert.Equal(0, CisoWriter.CompressToCso(isoPath, parallel, level: 9,
            splitBytes: null, version: CisoWriter.VersionLz4, jobs: 4));

        Assert.Equal(File.ReadAllBytes(sequential), File.ReadAllBytes(parallel));
        Assert.True(CisoReader.IsCso(parallel));

        string decoded = Path.Combine(dir, "parallel.iso");
        Assert.Equal(0, CisoReader.DecompressToIso(parallel, decoded));
        Assert.Equal(ComputeSha256(isoPath), ComputeSha256(decoded));
    }

    [Fact]
    public void CompressToCso_WithJobs_V1Deflate_IsByteIdenticalToSequential()
    {
        string isoPath = CreateTempIso();
        string dir = CreateTempDir();
        string sequential = Path.Combine(dir, "sequential-v1.cso");
        string parallel = Path.Combine(dir, "parallel-v1.cso");

        Assert.Equal(0, CisoWriter.CompressToCso(isoPath, sequential, level: 6,
            version: CisoWriter.VersionDeflate));
        Assert.Equal(0, CisoWriter.CompressToCso(isoPath, parallel, level: 6,
            splitBytes: null, version: CisoWriter.VersionDeflate, jobs: 3));

        Assert.Equal(File.ReadAllBytes(sequential), File.ReadAllBytes(parallel));
        Assert.True(CisoReader.IsCso(parallel));
    }

    [Fact]
    public void CompressToCso_WithJobs_SplitOutput_IsByteIdenticalToSequential()
    {
        string isoPath = CreateTempIso();
        string dir = CreateTempDir();
        const long split = 1024 * 1024;

        Assert.Equal(0, CisoWriter.CompressToCso(isoPath, Path.Combine(dir, "seq.cso"), level: 9,
            splitBytes: split));
        Assert.Equal(0, CisoWriter.CompressToCso(isoPath, Path.Combine(dir, "par.cso"), level: 9,
            splitBytes: split, version: CisoWriter.VersionLz4, jobs: 3));

        string[] seqParts = Directory.GetFiles(dir, "seq.*.cso").OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
        string[] parParts = Directory.GetFiles(dir, "par.*.cso").OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(seqParts);
        Assert.Equal(seqParts.Length, parParts.Length);
        for (int i = 0; i < seqParts.Length; i++)
        {
            Assert.Equal(File.ReadAllBytes(seqParts[i]), File.ReadAllBytes(parParts[i]));
        }
    }

    [Fact]
    public void CompressStream_WithJobs_IsByteIdenticalToSequential_AndProgressIsOrdered()
    {
        string isoPath = CreateTempIso();
        byte[] isoBytes = File.ReadAllBytes(isoPath);

        using MemoryStream source = new(isoBytes, writable: false);
        using MemoryStream sequential = new();
        CisoWriter.CompressStream(source, sequential, level: 9);

        source.Seek(0, SeekOrigin.Begin);
        using MemoryStream parallel = new();
        SectorProgress progress = new();
        CisoWriter.CompressStream(source, parallel, level: 9, version: CisoWriter.VersionLz4, jobs: 4,
            progress: progress);

        Assert.Equal(sequential.ToArray(), parallel.ToArray());
        Assert.Equal(Enumerable.Range(0, (isoBytes.Length + 2047) / 2048).Select(i => $"/sector/{i}"),
            progress.Paths, StringComparer.Ordinal);
    }

    [Fact]
    public void CompressToCso_JobsOutOfRange_Throws()
    {
        string isoPath = CreateTempIso();
        string dir = CreateTempDir();
        string output = Path.Combine(dir, "bad.cso");

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CisoWriter.CompressToCso(isoPath, output, level: 6, splitBytes: null,
                version: CisoWriter.VersionLz4, jobs: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CisoWriter.CompressToCso(isoPath, output, level: 6, splitBytes: null,
                version: CisoWriter.VersionLz4, jobs: CisoWriter.MaxParallelism + 1));
        Assert.False(File.Exists(output));
    }

    /// <summary>Collects CISO per-sector progress paths synchronously, in report order.</summary>
    private sealed class SectorProgress : IProgress<ProgressInfo>
    {
        internal List<string> Paths { get; } = [];

        public void Report(ProgressInfo value)
        {
            if (value.Type == ProgressInfoType.FileAdded && value.Path != null)
                Paths.Add(value.Path);
        }
    }

    [Fact]
    public async Task CompressToCsoAsync_And_DecompressToIsoAsync_RoundTrip()
    {
        string isoPath = CreateTempIso();
        byte[] origHash = ComputeSha256(isoPath);

        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "async.cso");

        int cRc = await CisoWriter.CompressToCsoAsync(isoPath, csoPath, level: 6);
        Assert.Equal(0, cRc);
        Assert.True(CisoReader.IsCso(csoPath));

        string decDir = CreateTempDir();
        string decPath = Path.Combine(decDir, "async.iso");
        int dRc = await CisoReader.DecompressToIsoAsync(csoPath, decPath);
        Assert.Equal(0, dRc);
        Assert.Equal(origHash, ComputeSha256(decPath));
    }

    [Fact]
    public void CompressStream_And_DecompressStream_ViaFileStreams_RoundTrip()
    {
        string isoPath = CreateTempIso();
        byte[] origHash = ComputeSha256(isoPath);

        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "stream.cso");
        using (FileStream src = new(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
        using (FileStream dst = new(csoPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
        {
            CisoWriter.CompressStream(src, dst, level: 6);
        }

        Assert.True(CisoReader.IsCso(csoPath));

        string decDir = CreateTempDir();
        string decPath = Path.Combine(decDir, "stream.iso");
        using (FileStream src = new(csoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
        using (FileStream dst = new(decPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
        {
            CisoReader.DecompressStream(src, dst);
        }

        Assert.Equal(origHash, ComputeSha256(decPath));
    }

    [Fact]
    public void ReadFromCso_StringOverload_ReadsHeaderAtZero()
    {
        string isoPath = CreateTempIso();
        byte[] isoBytes = File.ReadAllBytes(isoPath);

        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "read.cso");
        int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: 6);
        Assert.Equal(0, rc);

        Span<byte> buf = stackalloc byte[512];
        CisoReader.ReadFromCso(csoPath, 0, buf);
        Assert.True(buf.SequenceEqual(isoBytes.AsSpan(0, 512)));
    }

    [Fact]
    public void ReadFromCso_FileStreamOverload_ReadsSectorZero()
    {
        string isoPath = CreateTempIso();
        byte[] isoBytes = File.ReadAllBytes(isoPath);

        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "read2.cso");
        int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: 6);
        Assert.Equal(0, rc);

        using FileStream fs = new(csoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        Span<byte> buf = stackalloc byte[512];
        CisoReader.ReadFromCso(fs, 0, buf);
        Assert.True(buf.SequenceEqual(isoBytes.AsSpan(0, 512)));
    }

    [Fact]
    public void ReadFromCso_RandomAccess_CrossSectorAndMidFile()
    {
        string isoPath = CreateTempIso();
        byte[] isoBytes = File.ReadAllBytes(isoPath);

        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "read3.cso");
        int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: 6);
        Assert.Equal(0, rc);

        // Read 3000 bytes starting at 1000 (crosses sector boundary at 2048)
        const long offset = 1000;
        int len = 3000;
        // Ensure we don't go past EOF
        if (offset + len > isoBytes.Length) len = isoBytes.Length - (int)offset;
        Assert.True(len > 2048);

        byte[] buf = new byte[len];
        CisoReader.ReadFromCso(csoPath, offset, buf.AsSpan());
        Assert.True(buf.AsSpan().SequenceEqual(isoBytes.AsSpan((int)offset, len)));

        // Same via FileStream overload at different offset
        using FileStream fs = new(csoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        const long offset2 = 2048;
        const int len2 = 2048;
        if (offset2 + len2 <= isoBytes.Length)
        {
            byte[] buf2 = new byte[len2];
            CisoReader.ReadFromCso(fs, offset2, buf2.AsSpan());
            Assert.True(buf2.AsSpan().SequenceEqual(isoBytes.AsSpan((int)offset2, len2)));
        }
    }

    [Fact]
    public void IsCso_ReturnsFalse_ForPlainIso()
    {
        string isoPath = CreateTempIso();
        Assert.False(CisoReader.IsCso(isoPath));
    }

    [Fact]
    public void IsCso_ReturnsFalse_ForTruncatedFile()
    {
        string tmpDir = CreateTempDir();
        string truncated = Path.Combine(tmpDir, "trunc.cso");
        File.WriteAllBytes(truncated, new byte[10]); // less than header size
        Assert.False(CisoReader.IsCso(truncated));
        Assert.False(CisoReader.IsCso(Path.Combine(tmpDir, "nonexistent.cso")));
    }

    [Fact]
    public void CompressToCso_MissingSource_ThrowsFileNotFoundException()
    {
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "out.cso");
        string missing = Path.Combine(csoDir, "does_not_exist.iso");
        Assert.Throws<FileNotFoundException>(() => CisoWriter.CompressToCso(missing, csoPath));
    }

    [Fact]
    public void CompressToCso_SameSourceAndDest_ThrowsIOException()
    {
        string isoPath = CreateTempIso();
        Assert.Throws<IOException>(() => CisoWriter.CompressToCso(isoPath, isoPath));
    }

    [Fact]
    public void DecompressToIso_MissingCso_ThrowsFileNotFoundException()
    {
        string tmpDir = CreateTempDir();
        string missing = Path.Combine(tmpDir, "missing.cso");
        string outIso = Path.Combine(tmpDir, "out.iso");
        Assert.Throws<FileNotFoundException>(() => CisoReader.DecompressToIso(missing, outIso));
    }

    [Fact]
    public void DecompressStream_TruncatedCso_ThrowsInvalidDataException()
    {
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "trunc2.cso");
        int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: 6);
        Assert.Equal(0, rc);

        byte[] bytes = File.ReadAllBytes(csoPath);
        // Truncate to header + partial index (corrupt)
        byte[] truncated = bytes[..((int)CisoWriter.HeaderSize + 4)]; // header + one index entry, not full

        using MemoryStream src = new(truncated, writable: false);
        using MemoryStream dst = new();
        Assert.Throws<InvalidDataException>(() => CisoReader.DecompressStream(src, dst));
    }

    [Fact]
    public void DecompressStream_TruncatedPayload_ThrowsInsteadOfZeroPadding()
    {
        // BUG-LIB-009: cutting the payload mid-stream must throw, never emit a
        // zero-tailed image sized to the (false) claimed length.
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "truncpay.cso");
        int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: 6);
        Assert.Equal(0, rc);

        byte[] bytes = File.ReadAllBytes(csoPath);
        ulong uncompressedSize = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8, 8));
        uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16, 4));
        ulong totalBlocks = (uncompressedSize + blockSize - 1) / blockSize;
        long payloadStart = 24 + (((long)totalBlocks + 1) * 4);
        Assert.True(bytes.Length > payloadStart + 2048, "test CSO too small to truncate mid-payload");

        byte[] cut = bytes[..(int)(payloadStart + 100)];
        using MemoryStream src = new(cut, writable: false);
        using MemoryStream dst = new();
        Assert.ThrowsAny<Exception>(() => CisoReader.DecompressStream(src, dst));
    }

    [Fact]
    public void DecompressToIso_TruncatedPayload_LeavesExistingOutputAndNoTemp()
    {
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "trunc-payload.cso");
        Assert.Equal(0, CisoWriter.CompressToCso(isoPath, csoPath, level: 6));

        byte[] bytes = File.ReadAllBytes(csoPath);
        ulong uncompressedSize = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8, 8));
        uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16, 4));
        ulong totalBlocks = (uncompressedSize + blockSize - 1) / blockSize;
        long payloadStart = 24 + (((long)totalBlocks + 1) * 4);
        string brokenCso = Path.Combine(csoDir, "broken.cso");
        File.WriteAllBytes(brokenCso, bytes[..(int)(payloadStart + 100)]);

        string output = Path.Combine(csoDir, "out.iso");
        File.WriteAllText(output, "sentinel");

        Assert.ThrowsAny<Exception>(() => CisoReader.DecompressToIso(brokenCso, output));

        Assert.Equal("sentinel", File.ReadAllText(output));
        Assert.Empty(Directory.GetFiles(csoDir, "*.tmp"));
    }

    [Fact]
    public void DecompressStream_InvalidMagic_ThrowsInvalidDataException()
    {
        MemoryStream bad = new();
        // Write header with bad magic
        bad.Write(new byte[24]); // all zeros -> magic 0
        // Also need index? DecompressStream will check magic first so index not needed
        bad.Seek(0, SeekOrigin.Begin);
        using MemoryStream dst = new();
        Assert.Throws<InvalidDataException>(() => CisoReader.DecompressStream(bad, dst));
    }

    [Fact]
    public void ReadFromCso_OutOfRange_ThrowsArgumentOutOfRangeException()
    {
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "oor.cso");
        int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: 6);
        Assert.Equal(0, rc);

        long isoLen = new FileInfo(isoPath).Length;
        byte[] buf = new byte[100];
        // offset beyond uncompressed size
        Assert.Throws<ArgumentOutOfRangeException>(() => CisoReader.ReadFromCso(csoPath, isoLen + 100, buf.AsSpan()));
    }

    [Fact]
    public void DecompressStream_InvalidIndexCorruption_ThrowsInvalidDataException()
    {
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "corrupt.cso");
        int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: 6);
        Assert.Equal(0, rc);

        byte[] bytes = File.ReadAllBytes(csoPath);
        // Parse header to get index length, corrupt index entry 1 to be before 0
        // Header: magic 4, headerSize 4, uncompressedSize 8, blockSize 4, version 1, align 1, unused 2
        if (bytes.Length > 32)
        {
            // Read total blocks to find index offset
            ulong uncompressedSize = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8, 8));
            uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16, 4));
            long totalBlocks = (long)((uncompressedSize + blockSize - 1) / blockSize);
            long indexLen = totalBlocks + 1;
            // index starts at 24
            // Make entry 1 < entry 0 by swapping bytes
            if (indexLen >= 2 && bytes.Length >= 24 + 8)
            {
                // Set second entry to 0x00000000 (plain bit clear, offset 0) while first is plain with high offset -> next < offset will trigger
                // Simpler: copy first entry's value minus 1 into second entry
                uint first = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24, 4));
                uint second = first - 1;
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), second);
            }
        }

        string corruptPath = Path.Combine(csoDir, "corrupt2.cso");
        File.WriteAllBytes(corruptPath, bytes);

        using FileStream src = new(corruptPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        using MemoryStream dst = new();
        Assert.Throws<InvalidDataException>(() => CisoReader.DecompressStream(src, dst));
    }

    // ---- LZ4 codec (lz4_flex byte-exact port) ----

    private static byte[] Filled(byte value, int len)
    {
        byte[] data = new byte[len];
        data.AsSpan().Fill(value);
        return data;
    }

    private static string CompressToHex(byte[] input)
    {
        byte[] dst = new byte[Lz4.MaxCompressedOutputSize(input.Length)];
        int n = Lz4.Compress(input, dst);
        Assert.True(n > 0);
        return Convert.ToHexString(dst.AsSpan(0, n));
    }

    [Fact]
    public void Lz4_Compress_MatchesLz4Flex_GoldenVectors()
    {
        // Hand-traced lz4_flex 0.11.3 outputs (the compressor behind ciso 0.2 / xdvdfs compress):
        // 13 x 'a': seed at 0, match at offset 1 (total length 4+2, clipped by END_OFFSET=6), 6 last literals.
        Assert.Equal("1261010060616161616161", CompressToHex(Filled(0x61, 13)));

        // 12 bytes < LZ4_MIN_LENGTH (13): literals only, token 0xC0.
        Assert.Equal("C0616161616161616161616161", CompressToHex(Filled(0x61, 12)));

        // 2048 zero bytes: match at offset 1, duplicate length 2037 (>= 0xF -> token 0x1F),
        // extended integer 2037-15=2022 = 7x0xFF + 0xED, 6 trailing literals.
        Assert.Equal("1F000100FFFFFFFFFFFFFFED60000000000000", CompressToHex(Filled(0x00, 2048)));
    }

    [Fact]
    public void Lz4_Compress_Decompress_RoundTrips_RandomAndStructuredData()
    {
        Random rng = new(1234);

        for (int t = 0; t < 100; t++)
        {
            int len = rng.Next(1, 4096);
            byte[] data = new byte[len];
            rng.NextBytes(data);
            RoundTripLz4(data);
        }

        // Low-entropy runs exercise match extension and overlapping copies.
        for (int t = 0; t < 100; t++)
        {
            int len = rng.Next(1, 4096);
            byte[] data = new byte[len];
            int pos = 0;
            while (pos < len)
            {
                int run = Math.Min(rng.Next(1, 40), len - pos);
                data.AsSpan(pos, run).Fill((byte)rng.Next(0, 4));
                pos += run;
            }

            RoundTripLz4(data);
        }
    }

    private static void RoundTripLz4(byte[] data)
    {
        byte[] dst = new byte[Lz4.MaxCompressedOutputSize(data.Length)];
        int n = Lz4.Compress(data, dst);
        byte[] back = new byte[data.Length];
        int m = Lz4.Decompress(dst.AsSpan(0, n), back);
        Assert.True(m == data.Length, $"decompressed {m} != {data.Length}");
        Assert.True(back.AsSpan().SequenceEqual(data));
    }

    [Fact]
    public void Lz4_Decompress_RejectsMalformedBlocks()
    {
        // Zero match offset is invalid.
        byte[] bad = new byte[] { 0x10, 0x41, 0x00, 0x00 }; // literal 'A', offset 0
        Assert.Throws<InvalidDataException>(() => Lz4.Decompress(bad, new byte[64]));

        // Literal length overruns the source.
        byte[] truncated = new byte[] { 0xF0, 0xFF, 0x00 };
        Assert.Throws<InvalidDataException>(() => Lz4.Decompress(truncated, new byte[64]));

        // Match overruns the destination.
        byte[] overrun = new byte[] { 0x1F, 0x41, 0x01, 0x00, 0xFF, 0xFF, 0x00 }; // lit 'A', offset 1, match len 529
        Assert.Throws<InvalidDataException>(() => Lz4.Decompress(overrun, new byte[8]));
    }

    // ---- CISO v2 (LZ4) writer ----

    private static (byte version, byte align, uint[] index) ParseCsoHeader(string path)
    {
        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        Span<byte> header = stackalloc byte[24];
        fs.ReadExactly(header);
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header[..4]);
        Assert.Equal(CisoReader.Magic, magic);
        ulong uncompressedSize = BinaryPrimitives.ReadUInt64LittleEndian(header[8..16]);
        long totalBlocks = (long)((uncompressedSize + CisoWriter.BlockSize - 1) / CisoWriter.BlockSize);
        uint[] index = new uint[totalBlocks + 1];
        Span<byte> le = stackalloc byte[4];
        for (int i = 0; i < index.Length; i++)
        {
            fs.ReadExactly(le);
            index[i] = BinaryPrimitives.ReadUInt32LittleEndian(le);
        }

        return (header[20], header[21], index);
    }

    [Fact]
    public void CompressToCso_DefaultVersion_WritesV2HeaderWithAlign2()
    {
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "v2.cso");

        int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: 9);
        Assert.Equal(0, rc);
        Assert.True(CisoReader.IsCso(csoPath));

        (byte version, byte align, _) = ParseCsoHeader(csoPath);
        Assert.Equal(CisoWriter.VersionLz4, version);
        Assert.Equal(2, align); // ciso 0.2 fixed alignment
    }

    [Fact]
    public void CompressToCso_Version2_RoundTrip_PreservesSha256()
    {
        string isoPath = CreateTempIso();
        byte[] origHash = ComputeSha256(isoPath);

        foreach (int level in new[] { 0, 1, 9 })
        {
            string csoDir = CreateTempDir();
            string csoPath = Path.Combine(csoDir, $"v2l{level}.cso");
            int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: level, version: CisoWriter.VersionLz4);
            Assert.Equal(0, rc);
            Assert.True(CisoReader.IsCso(csoPath));

            string decDir = CreateTempDir();
            string decPath = Path.Combine(decDir, $"v2l{level}.iso");
            Assert.Equal(0, CisoReader.DecompressToIso(csoPath, decPath));
            Assert.Equal(origHash, ComputeSha256(decPath));
        }
    }

    [Fact]
    public void CompressToCso_Version2_Level0_AllSectorsPlain()
    {
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "v2store.cso");

        int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: 0, version: CisoWriter.VersionLz4);
        Assert.Equal(0, rc);

        (_, _, uint[] index) = ParseCsoHeader(csoPath);
        // v2: high bit set = compressed; level 0 must flag every sector plain.
        for (int i = 0; i < index.Length - 1; i++)
            Assert.Equal(0u, index[i] & 0x80000000u);
    }

    [Fact]
    public void CompressToCso_Version2_Level9_CompressesSectors()
    {
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "v2best.cso");

        int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: 9, version: CisoWriter.VersionLz4);
        Assert.Equal(0, rc);

        (_, _, uint[] index) = ParseCsoHeader(csoPath);
        // The XISO has large 0xFF gap regions; at least one sector must store compressed.
        int compressed = index.Take(index.Length - 1).Count(e => (e & 0x80000000u) != 0);
        Assert.True(compressed > 0, "expected at least one compressed sector");
    }

    [Fact]
    public void CompressStream_Version2_DecompressStream_RoundTrip()
    {
        string isoPath = CreateTempIso();
        byte[] isoBytes = File.ReadAllBytes(isoPath);

        using MemoryStream src = new(isoBytes, writable: false);
        using MemoryStream compressed = new();
        CisoWriter.CompressStream(src, compressed, level: 9, version: CisoWriter.VersionLz4);

        compressed.Seek(0, SeekOrigin.Begin);
        using MemoryStream decompressed = new();
        CisoReader.DecompressStream(compressed, decompressed);

        Assert.Equal(isoBytes.Length, decompressed.Length);
        Assert.Equal(ComputeSha256Bytes(isoBytes), ComputeSha256Bytes(decompressed.ToArray()));
    }

    [Fact]
    public void DecompressStream_HandCraftedV2RawBlockFrame()
    {
        // Craft a v2 CSO whose single sector is stored as an in-frame uncompressed block:
        // payload = [u32 LE 0x80000800 (raw block, 2048 bytes)][2048 raw bytes].
        byte[] pattern = new byte[2048];
        for (int i = 0; i < pattern.Length; i++) pattern[i] = (byte)(i * 7);

        const int dataStart = 24 + (4 * 2); // header + 2 index entries
        MemoryStream cso = new();
        byte[] header = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), CisoReader.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), CisoReader.HeaderSize);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(8, 8), 2048ul);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), 2048u);
        header[20] = CisoWriter.VersionLz4;
        header[21] = 2;
        cso.Write(header);

        // Index: compressed-flagged entry pointing at the payload, final entry after it.
        byte[] index = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(
            index.AsSpan(0, 4), (dataStart >> 2) | 0x80000000u);
        BinaryPrimitives.WriteUInt32LittleEndian(
            index.AsSpan(4, 4), (dataStart + 4 + 2048) >> 2);
        cso.Write(index);

        byte[] payload = new byte[4 + 2048];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), 0x80000000u | 2048u);
        pattern.CopyTo(payload.AsSpan(4));
        cso.Write(payload);

        cso.Seek(0, SeekOrigin.Begin);
        using MemoryStream dest = new();
        CisoReader.DecompressStream(cso, dest);

        Assert.Equal(pattern, dest.ToArray());
    }

    [Fact]
    public void CompressToCso_InvalidVersion_ThrowsArgumentOutOfRange()
    {
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "bad.cso");
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CisoWriter.CompressToCso(isoPath, csoPath, level: 6, version: 3));
    }

    // ---- Split CSO output / input (ciso::split parity) ----

    private (string isoPath, string csoPath, string csoDir) CreateSplitCso(string? outputName = null,
        long splitBytes = 16384, int level = 9, byte version = CisoWriter.VersionLz4)
    {
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, outputName ?? "split.cso");
        int rc = CisoWriter.CompressToCso(isoPath, csoPath, level: level, splitBytes: splitBytes, version: version);
        Assert.Equal(0, rc);
        return (isoPath, csoPath, csoDir);
    }

    private static List<string> SplitParts(string csoPath)
    {
        List<string> parts = new();
        string baseName = csoPath[..^4]; // strip ".cso"
        for (int i = 1; ; i++)
        {
            string part = $"{baseName}.{i}.cso";
            if (!File.Exists(part)) break;
            parts.Add(part);
        }

        return parts;
    }

    [Fact]
    public void CompressToCso_WithSplit_ExistingPart_ThrowsIOException()
    {
        // BUG-LIB-027: split compress refuses existing parts like XisoSplitter
        // instead of silently clobbering them.
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "clash.cso");
        File.WriteAllText(Path.Combine(csoDir, "clash.1.cso"), "stale");

        Assert.Throws<IOException>(() =>
            CisoWriter.CompressToCso(isoPath, csoPath, level: 9, splitBytes: 16384));
        Assert.Equal("stale", File.ReadAllText(Path.Combine(csoDir, "clash.1.cso")));
    }

    [Fact]
    public void CompressToCso_WithSplit_WritesNumberedPartsAndRoundTrips()
    {
        (string isoPath, string csoPath, _) = CreateSplitCso(splitBytes: 16384);
        List<string> parts = SplitParts(csoPath);
        Assert.True(parts.Count >= 2, $"expected at least 2 parts, got {parts.Count}");

        // Part names are <base>.1.cso, <base>.2.cso, …
        Assert.EndsWith(".1.cso", parts[0], StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".2.cso", parts[1], StringComparison.OrdinalIgnoreCase);
        Assert.True(CisoReader.IsCso(parts[0]));

        byte[] origHash = ComputeSha256(isoPath);
        string decDir = CreateTempDir();
        string decPath = Path.Combine(decDir, "split.iso");
        Assert.Equal(0, CisoReader.DecompressToIso(parts[0], decPath));
        Assert.Equal(origHash, ComputeSha256(decPath));
    }

    [Fact]
    public void CompressToCso_WithSplit_LargerThanImage_ProducesSinglePart()
    {
        (_, string csoPath, _) = CreateSplitCso(splitBytes: 1 << 30);
        List<string> parts = SplitParts(csoPath);
        string singlePart = Assert.Single(parts);
        Assert.EndsWith(".1.cso", singlePart, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CompressToCso_WithSplit_OutputWithoutExtension_StillNumbered()
    {
        (_, _, string csoDir) = CreateSplitCso(outputName: "noext", splitBytes: 16384);
        Assert.True(File.Exists(Path.Combine(csoDir, "noext.1.cso")));
    }

    [Fact]
    public void ReadFromCso_SplitInput_RandomAccessAcrossParts()
    {
        (string isoPath, string csoPath, _) = CreateSplitCso(splitBytes: 8192);
        byte[] isoBytes = File.ReadAllBytes(isoPath);
        List<string> parts = SplitParts(csoPath);
        Assert.True(parts.Count >= 2);

        // Read the first 512 bytes and a window crossing the split boundary.
        Span<byte> buf = stackalloc byte[512];
        CisoReader.ReadFromCso(parts[0], 0, buf);
        Assert.True(buf.SequenceEqual(isoBytes.AsSpan(0, 512)));

        long boundary = new FileInfo(parts[0]).Length;
        if (boundary + 512 < isoBytes.Length)
        {
            byte[] cross = new byte[1024];
            CisoReader.ReadFromCso(parts[0], boundary - 512, cross);
            Assert.True(cross.AsSpan().SequenceEqual(isoBytes.AsSpan((int)boundary - 512, 1024)));
        }
    }

    [Fact]
    public void CisoBlockDevice_SplitInput_MatchesOriginalIso()
    {
        (string isoPath, string csoPath, _) = CreateSplitCso(splitBytes: 8192);
        byte[] isoBytes = File.ReadAllBytes(isoPath);
        List<string> parts = SplitParts(csoPath);
        Assert.True(parts.Count >= 2);

        using CisoBlockDevice dev = new(parts[0]);
        Assert.Equal(isoBytes.Length, dev.Length);

        byte[] buf = new byte[4096];
        for (int offset = 0; offset < isoBytes.Length; offset += buf.Length)
        {
            int n = dev.Read(offset, buf);
            int expected = Math.Min(buf.Length, isoBytes.Length - offset);
            Assert.Equal(expected, n);
            Assert.True(buf.AsSpan(0, expected).SequenceEqual(isoBytes.AsSpan(offset, expected)),
                $"block device mismatch at offset {offset}");
        }
    }

    [Fact]
    public void SplitCso_ExplorerWithReadWriteShare_CoexistsWithWriterHoldingPart()
    {
        // Report follow-up: the caller-chosen share mode must reach split part files
        // too. A writer (sync client, in-progress copy) keeps the first part open
        // for write and shares reads only; read/write sharing coexists with it,
        // while the previous hardcoded FileShare.Read failed with a sharing violation.
        (_, string csoPath, _) = CreateSplitCso(splitBytes: 16384);
        string firstPart = SplitParts(csoPath)[0];

        using (new FileStream(firstPart, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            using XisoExplorer explorer = new(firstPart,
                new XisoExplorerOptions { KeepOpen = true, Share = FileShare.ReadWrite });

            IReadOnlyList<ExplorerNode> root = explorer.ListChildren("/");
            Assert.Contains(root, static node => node is { Name: "file1.txt", IsDirectory: false });
        }
    }

    [Fact]
    public void CompressToCso_SplitVersion1_RoundTrips()
    {
        (string isoPath, string csoPath, _) =
            CreateSplitCso(splitBytes: 16384, level: 6, version: CisoWriter.VersionDeflate);
        List<string> parts = SplitParts(csoPath);
        Assert.True(parts.Count >= 2);

        (byte version, _, _) = ParseCsoHeader(parts[0]);
        Assert.Equal(CisoWriter.VersionDeflate, version);

        byte[] origHash = ComputeSha256(isoPath);
        string decDir = CreateTempDir();
        string decPath = Path.Combine(decDir, "splitv1.iso");
        Assert.Equal(0, CisoReader.DecompressToIso(parts[0], decPath));
        Assert.Equal(origHash, ComputeSha256(decPath));
    }

    [Fact]
    public void DecompressStream_TerabyteClaimInTinyFile_ThrowsBeforeAllocating()
    {
        string dir = CreateTempDir();
        string path = Path.Combine(dir, "liar.cso");
        Span<byte> hdr = stackalloc byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[..4], CisoReader.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], CisoReader.HeaderSize);
        BinaryPrimitives.WriteUInt64LittleEndian(hdr[8..16], 1UL << 40); // 1 TiB claim
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[16..20], CisoReader.BlockSize);
        hdr[20] = CisoWriter.VersionDeflate;
        File.WriteAllBytes(path, hdr.ToArray());

        using FileStream src = File.OpenRead(path);
        using MemoryStream dst = new();
        // 1 TiB / 2 KiB = 512M index entries (~2 GiB): the claim must be rejected
        // by the file-size guard before any such allocation happens.
        Assert.Throws<InvalidDataException>(() => CisoReader.DecompressStream(src, dst));
    }

    [Fact]
    public void MaxCompressedOutputSize_LargeInput_DoesNotOverflow()
    {
        // BUG-LIB-032: int math overflowed for ~20 MB+ inputs (negative size).
        Assert.Equal(27500020, Lz4.MaxCompressedOutputSize(25000000));
        Assert.Equal(20, Lz4.MaxCompressedOutputSize(0));
    }

    [Fact]
    public void MaxCompressedOutputSize_UnrepresentableOrNegative_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Lz4.MaxCompressedOutputSize(int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => Lz4.MaxCompressedOutputSize(-1));
    }

    [Fact]
    public void GetVolumeInfo_CsoPath_SeesDecompressedView()
    {
        // BUG-LIB-037: the string overload opened a plain FileStream, probing
        // the .cso container invalid while stream/list paths saw it valid.
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "vol.cso");
        Assert.Equal(0, CisoWriter.CompressToCso(isoPath, csoPath, level: 6));

        VolumeInfo vol = XisoReader.GetVolumeInfo(csoPath);

        Assert.True(vol.IsValid);
    }

    [Fact]
    public void GetSectorLayout_CsoPath_RoutesThroughDecompressedView()
    {
        // BUG-LIB-037: same gap in GetSectorLayout (threw XisoFormatException
        // on a valid .cso because the volume probe saw the container).
        string isoPath = CreateTempIso();
        string csoDir = CreateTempDir();
        string csoPath = Path.Combine(csoDir, "layout.cso");
        Assert.Equal(0, CisoWriter.CompressToCso(isoPath, csoPath, level: 6));

        SectorLayout layout = XisoReader.GetSectorLayout(csoPath);

        Assert.True(layout.Volume.IsValid);
        Assert.NotEmpty(layout.Entries);
    }

    [Fact]
    public void CisoBlockDevice_MutatedHeaderAlignment_ThrowsInvalidData()
    {
        string isoPath = CreateTempIso();
        string csoPath = Path.Combine(CreateTempDir(), "bad-align.cso");
        Assert.Equal(0, CisoWriter.CompressToCso(isoPath, csoPath, level: 6));

        byte[] bytes = File.ReadAllBytes(csoPath);
        bytes[21] = 99; // index alignment
        File.WriteAllBytes(csoPath, bytes);

        Assert.Throws<InvalidDataException>(() => new CisoBlockDevice(csoPath));
    }

    [Fact]
    public void CisoBlockDevice_NonMonotonicIndex_ThrowsInvalidData()
    {
        string isoPath = CreateTempIso();
        string csoPath = Path.Combine(CreateTempDir(), "bad-index.cso");
        Assert.Equal(0, CisoWriter.CompressToCso(isoPath, csoPath, level: 6));

        byte[] bytes = File.ReadAllBytes(csoPath);
        // Index entry 1 sits at header (24) + one u32; make it point backwards.
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24 + 4, 4), 0);
        File.WriteAllBytes(csoPath, bytes);

        using CisoBlockDevice device = new(csoPath);
        Assert.Throws<InvalidDataException>(() => device.Read(0, new byte[2048]));
    }
}
