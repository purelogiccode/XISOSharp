using BenchmarkDotNet.Attributes;
using XISOSharp.Models;

namespace XISOSharp.Benchmarks;

/// <summary>
/// End-to-end benchmarks: pack a synthetic tree, open/list/extract it, hash it,
/// round-trip CISO and CCI, and read a larger image. These cover the I/O paths
/// the micro-benchmarks do not, so a regression in the writer/reader or
/// container codecs shows up as a trend. Run the whole set with
/// <c>--filter "*EndToEnd*"</c>.
/// </summary>
[MemoryDiagnoser]
[MinIterationCount(3)]
[MaxIterationCount(10)]
public class XisoEndToEndBenchmarks
{
    private string _root = string.Empty;
    private string _source = string.Empty;
    private string _iso = string.Empty;
    private string _cso = string.Empty;
    private string _cci = string.Empty;
    private string _largeIso = string.Empty;
    private string _copyInBaseIso = string.Empty;
    private string _copyInHostFile = string.Empty;
    private string _copyInHostDir = string.Empty;
    private int _extractCounter;
    private int _copyInCounter;

    /// <summary>Creates a synthetic source tree and the derived images once.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"xiso_bench_{Guid.NewGuid():N}");
        _source = Path.Combine(_root, "src");
        Directory.CreateDirectory(Path.Combine(_source, "sub"));
        Random random = new(42);
        for (int i = 0; i < 4; i++)
        {
            byte[] data = new byte[256 * 1024];
            random.NextBytes(data);
            File.WriteAllBytes(Path.Combine(_source, "sub", $"file{i}.bin"), data);
        }

        File.WriteAllText(Path.Combine(_source, "readme.txt"), "benchmark fixture\n");
        _iso = Path.Combine(_root, "bench.iso");
        _cso = Path.Combine(_root, "bench.cso");
        _cci = Path.Combine(_root, "bench.cci");
        int rc = XisoWriter.PackFromDirectory(_source, _iso);
        if (rc != 0)
        {
            throw new InvalidOperationException("Could not create the benchmark ISO.");
        }

        rc = CisoWriter.CompressToCso(_iso, _cso, level: 6);
        if (rc != 0)
        {
            throw new InvalidOperationException("Could not create the benchmark CISO.");
        }

        rc = XisoCci.CompressToCci(_iso, _cci, level: 9, splitBytes: 0, overwrite: true);
        if (rc != 0)
        {
            throw new InvalidOperationException("Could not create the benchmark CCI.");
        }

        // A larger image for sequential/random read throughput. The payload is
        // zero-heavy so setup stays fast and compression-friendly.
        string largeSource = Path.Combine(_root, "large-src");
        Directory.CreateDirectory(largeSource);
        using (FileStream large = new(Path.Combine(largeSource, "large.bin"),
                   FileMode.Create, FileAccess.Write, FileShare.None))
        {
            large.SetLength(64L * 1024 * 1024);
            large.Position = 0;
            large.Write([1, 2, 3, 4]);
        }

        File.WriteAllText(Path.Combine(largeSource, "readme.txt"), "large fixture\n");
        _largeIso = Path.Combine(_root, "large.iso");
        rc = XisoWriter.PackFromDirectory(largeSource, _largeIso);
        if (rc != 0)
        {
            throw new InvalidOperationException("Could not create the large benchmark ISO.");
        }

        // Copy-in fixtures: a small base image that is cloned per iteration and
        // a 16 MiB host file (single-file, stream and recursive-directory paths).
        _copyInBaseIso = Path.Combine(_root, "copyin-base.iso");
        rc = XisoWriter.PackFromDirectory(_source, _copyInBaseIso);
        if (rc != 0)
        {
            throw new InvalidOperationException("Could not create the copy-in benchmark ISO.");
        }

        _copyInHostFile = Path.Combine(_root, "copyin-large.bin");
        using (FileStream host = new(_copyInHostFile, FileMode.Create, FileAccess.Write, FileShare.None,
                   65536, FileOptions.SequentialScan))
        {
            byte[] chunk = new byte[65536];
            for (int i = 0; i < chunk.Length; i++)
            {
                chunk[i] = (byte)((i * 13) + 5);
            }

            for (int written = 0; written < 16 * 1024 * 1024; written += chunk.Length)
            {
                chunk[0] = (byte)(written / chunk.Length);
                host.Write(chunk, 0, chunk.Length);
            }
        }

        _copyInHostDir = Path.Combine(_root, "copyin-dir");
        Directory.CreateDirectory(Path.Combine(_copyInHostDir, "nested"));
        File.Copy(_copyInHostFile, Path.Combine(_copyInHostDir, "large.bin"));
        File.WriteAllText(Path.Combine(_copyInHostDir, "readme.txt"), "copy-in directory fixture\n");
        File.WriteAllText(Path.Combine(_copyInHostDir, "nested", "child.txt"), "nested\n");
    }

    /// <summary>Removes the temporary fixture.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best effort
        }
    }

    /// <summary>Packs the source tree into a fresh ISO.</summary>
    [Benchmark]
    public int Pack()
    {
        string output = Path.Combine(_root, "pack.iso");
        try
        {
            return XisoWriter.PackFromDirectory(_source, output);
        }
        finally
        {
            if (File.Exists(output)) File.Delete(output);
        }
    }

    /// <summary>Opens the ISO and walks the full tree.</summary>
    [Benchmark]
    public int OpenAndList()
    {
        using XisoImage image = XisoImage.Open(_iso);
        return image.ListFlat().Count;
    }

    /// <summary>Hashes the logical image (CRC32/MD5/SHA-1/SHA-256/SHA3-256).</summary>
    [Benchmark]
    public XisoImageHashResult Hash()
    {
        return XisoImageHash.Compute(_iso);
    }

    /// <summary>Compresses the ISO to CISO.</summary>
    [Benchmark]
    public int CisoCompress()
    {
        string output = Path.Combine(_root, "compress.cso");
        try
        {
            return CisoWriter.CompressToCso(_iso, output, level: 6);
        }
        finally
        {
            if (File.Exists(output)) File.Delete(output);
        }
    }

    /// <summary>Decompresses the CISO back to ISO.</summary>
    [Benchmark]
    public int CisoDecompress()
    {
        string output = Path.Combine(_root, "decompress.iso");
        try
        {
            return CisoReader.DecompressToIso(_cso, output);
        }
        finally
        {
            if (File.Exists(output)) File.Delete(output);
        }
    }

    /// <summary>Extracts the ISO tree to disk (sequential unpack path).</summary>
    [Benchmark]
    public int Extract()
    {
        string output = Path.Combine(_root, $"extract-{Interlocked.Increment(ref _extractCounter)}");
        try
        {
            return XisoReader.UnpackImage(_iso, output);
        }
        finally
        {
            try
            {
                if (Directory.Exists(output)) Directory.Delete(output, recursive: true);
            }
            catch
            {
                // best effort
            }
        }
    }

    /// <summary>Compresses the ISO to CCI at level 9 (single part).</summary>
    [Benchmark]
    public int CciCompress()
    {
        string output = Path.Combine(_root, "compress.cci");
        try
        {
            return XisoCci.CompressToCci(_iso, output, level: 9, splitBytes: 0, overwrite: true);
        }
        finally
        {
            if (File.Exists(output)) File.Delete(output);
        }
    }

    /// <summary>Decompresses the CCI back to ISO.</summary>
    [Benchmark]
    public int CciDecompress()
    {
        string output = Path.Combine(_root, "cci-decompress.iso");
        try
        {
            return XisoCci.DecompressToIso(_cci, output, overwrite: true);
        }
        finally
        {
            if (File.Exists(output)) File.Delete(output);
        }
    }

    /// <summary>
    /// Random 4 KiB reads from the 64 MiB image's large file, exercising the
    /// image facade and block-device read path.
    /// </summary>
    [Benchmark]
    public long LargeImageRandomRead()
    {
        using XisoImage image = XisoImage.Open(_largeIso);
        byte[] buffer = new byte[4096];
        Random random = new(1234);
        long total = 0;
        const long maxOffset = (64L * 1024 * 1024) - 4096;
        for (int i = 0; i < 512; i++)
        {
            total += image.ReadFile("/large.bin", buffer, random.NextInt64(0, maxOffset));
        }

        return total;
    }

    /// <summary>Streams a 16 MiB host file into a cloned ISO (single-file copy-in).</summary>
    [Benchmark]
    public void CopyInHostFile()
    {
        string output = NextCopyInOutput();
        try
        {
            File.Copy(_copyInBaseIso, output, overwrite: true);
            XisoPatcher.CopyIntoImage(output, _copyInHostFile, "/large.bin", new XisoPatchOptions
            {
                CreateBackup = false,
                AllowGrow = true,
            });
        }
        finally
        {
            TryDelete(output);
        }
    }

    /// <summary>Streams a 16 MiB seekable source stream into a cloned ISO.</summary>
    [Benchmark]
    public void CopyInSeekableStream()
    {
        string output = NextCopyInOutput();
        try
        {
            File.Copy(_copyInBaseIso, output, overwrite: true);
            using FileStream target = new(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using FileStream source = new(_copyInHostFile, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.SequentialScan);
            XisoPatcher.CopyIntoImage(target, source, "/large.bin", new XisoPatchOptions
            {
                AllowGrow = true,
            });
        }
        finally
        {
            TryDelete(output);
        }
    }

    /// <summary>Streams a 16 MiB non-seekable stream (temp-file spool) into a cloned ISO.</summary>
    [Benchmark]
    public void CopyInNonSeekableStream()
    {
        string output = NextCopyInOutput();
        try
        {
            File.Copy(_copyInBaseIso, output, overwrite: true);
            using FileStream target = new(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using FileStream source = new(_copyInHostFile, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.SequentialScan);
            using NonSeekableReadStream nonSeekable = new(source);
            XisoPatcher.CopyIntoImage(target, nonSeekable, "/large.bin", new XisoPatchOptions
            {
                AllowGrow = true,
            });
        }
        finally
        {
            TryDelete(output);
        }
    }

    /// <summary>Recursively copies a directory containing a 16 MiB file into a cloned ISO.</summary>
    [Benchmark]
    public void CopyInDirectory()
    {
        string output = NextCopyInOutput();
        try
        {
            File.Copy(_copyInBaseIso, output, overwrite: true);
            XisoPatcher.CopyIntoImage(output, _copyInHostDir, "/", new XisoPatchOptions
            {
                CreateBackup = false,
                AllowGrow = true,
            });
        }
        finally
        {
            TryDelete(output);
        }
    }

    private string NextCopyInOutput() =>
        Path.Combine(_root, $"copyin-{Interlocked.Increment(ref _copyInCounter)}.iso");

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    /// <summary>Forward-only wrapper proving the temp-spool stream path.</summary>
    private sealed class NonSeekableReadStream(Stream inner) : Stream
    {
        private readonly Stream _inner = inner;

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => _inner.Read(buffer);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
