using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using XISOSharp.Interfaces;
using XISOSharp.Models;
using XISOSharp.TestDataGenerator;

namespace XISOSharp.Tests;

/// <summary>
/// Architecture &amp; hardening batch: unified <see cref="IXisoImage"/>/
/// <see cref="IXisoExplorer"/> adapters (ISO/split/CISO/CCI/GOD/ZAR/STFS),
/// typed path-miss diagnostics, bounded streaming copy-in, and XboxKit #4/#5
/// synthetic regression fixtures.
/// </summary>
[Collection("Sequential")]
public sealed class ArchitectureHardeningBatchTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public ArchitectureHardeningBatchTests()
    {
        Logger.Quiet = true;
        Logger.RealQuiet = true;
    }

    public void Dispose()
    {
        Logger.Quiet = false;
        Logger.RealQuiet = false;
        Logger.MediaEnable = false;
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

    private string CreateSimpleIso(string prefix, Action<string>? populate = null)
    {
        string work = CreateTempDir(prefix);
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(source);
        if (populate is null)
        {
            File.WriteAllText(Path.Combine(source, "readme.txt"), "hello unified image\n");
            Directory.CreateDirectory(Path.Combine(source, "sub"));
            File.WriteAllText(Path.Combine(source, "sub", "nested.txt"), "nested\n");
        }
        else
        {
            populate(source);
        }

        string iso = Path.Combine(work, "game.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, iso, fileTime: 0));
        return iso;
    }

    // ------------------------------------------------------------------
    // API-05: unified image/explorer abstraction
    // ------------------------------------------------------------------

    [Fact]
    public void Factory_OpensEveryFormatThroughUnifiedImageInterface()
    {
        string corpus = CreateTempDir("xiso_unified_corpus");
        PublicCorpusWriter.EnsureCorpus(corpus, force: true);

        (string Path, XisoImageFormat Format, string ReadmeText)[] cases =
        [
            (Path.Combine(corpus, "xiso", "basic.iso"), XisoImageFormat.Iso, "synthetic public corpus\n"),
            (Path.Combine(corpus, "split", "basic.1.iso"), XisoImageFormat.SplitIso, "synthetic public corpus\n"),
            (Path.Combine(corpus, "ciso", "basic.cso"), XisoImageFormat.Ciso, "synthetic public corpus\n"),
            (Path.Combine(corpus, "cci", "basic.cci"), XisoImageFormat.Cci, "synthetic public corpus\n"),
            (Path.Combine(corpus, "zar", "basic.zar"), XisoImageFormat.Zar, "synthetic public corpus\n"),
            (Path.Combine(corpus, "god", "4D5307E6"), XisoImageFormat.God, "synthetic public corpus\n"),
            (Path.Combine(corpus, "stfs", "xbla-package"), XisoImageFormat.Stfs, "synthetic XBLA corpus\n"),
            (Path.Combine(corpus, "stfs", "xblig-package"), XisoImageFormat.Stfs, "synthetic XBLIG corpus\n"),
        ];

        foreach ((string path, XisoImageFormat format, string readmeText) in cases)
        {
            using IXisoImage image = XisoImageFactory.Open(path);
            Assert.Equal(path, image.SourcePath);
            Assert.Equal(format, image.Format);
            Assert.True(image.Length > 0);
            if (format == XisoImageFormat.Stfs)
            {
                Assert.IsType<StfsImage>(image);
                Assert.Null(image.Volume);
            }
            else
            {
                Assert.IsType<XisoImage>(image);
                Assert.NotNull(image.Volume);
            }

            Assert.NotEmpty(image.List());
            Assert.NotEmpty(image.ListChildren("/"));
            IReadOnlyList<ExplorerNode> flat = image.ListFlat();
            Assert.Contains(flat, static node => string.Equals(node.FullPath, "/readme.txt", StringComparison.OrdinalIgnoreCase));
            ExplorerNode? root = image.GetNode("/");
            Assert.NotNull(root);
            Assert.True(root.IsDirectory);
            Assert.Null(image.GetNode("/missing.txt"));
            Assert.False(image.TryGetNode("/missing.txt", out _));
            Assert.False(image.TryOpenReadStream("/missing.txt", out Stream? missingStream));
            Assert.Null(missingStream);

            byte[] expected = Encoding.UTF8.GetBytes(readmeText);
            Assert.Equal(expected, image.ReadFile("/readme.txt"));
            byte[] range = new byte[5];
            int read = image.ReadFile("/readme.txt", range, 2);
            Assert.Equal(Math.Min(5, expected.Length - 2), read);
            Assert.Equal(expected.AsSpan(2, read).ToArray(), range.AsSpan(0, read).ToArray());

            using (Stream stream = image.OpenReadStream("/readme.txt"))
            {
                using MemoryStream copy = new();
                stream.CopyTo(copy);
                Assert.Equal(expected, copy.ToArray());
            }

            Assert.True(image.TryOpenReadStream("/readme.txt", out Stream? opened));
            using (opened)
            {
                Assert.NotNull(opened);
                Assert.True(opened.Length == expected.Length);
            }

            string? hash = image.ComputeHashHex("/readme.txt", HashAlgorithmName.SHA256);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(expected)), hash);
            Assert.Null(image.ComputeHashHex("/missing.txt", HashAlgorithmName.SHA256));

            string copied = Path.Combine(CreateTempDir("xiso_unified_copy"), "readme.txt");
            image.CopyOut("/readme.txt", copied);
            Assert.Equal(expected, File.ReadAllBytes(copied));

            AuditResult? audit = image.Validate();
            Assert.NotNull(audit);
            XisoImageHashResult? imageHash = image.ComputeImageHash();
            if (format == XisoImageFormat.Stfs)
            {
                Assert.Null(imageHash);
            }
            else
            {
                Assert.NotNull(imageHash);
                Assert.True(imageHash.TotalBytes > 0);
            }
        }

        // Title metadata and embedded executable parsing through the adapters.
        using (IXisoImage xbeImage = XisoImageFactory.Open(Path.Combine(corpus, "xiso", "xbe-assets.iso")))
        {
            TitleInfo? title = xbeImage.GetTitleInfo();
            Assert.NotNull(title);
            Assert.Equal("Synthetic XBE", title.TitleName);
            Assert.NotNull(xbeImage.GetXbeInfo("/default.xbe"));
            Assert.Null(xbeImage.GetXexInfo("/default.xbe"));
        }

        using (IXisoImage xexImage = XisoImageFactory.Open(Path.Combine(corpus, "xiso", "xex-title.iso")))
        {
            TitleInfo? title = xexImage.GetTitleInfo();
            Assert.NotNull(title);
            Assert.Equal(TitleKind.Xex, title.Kind);
            Assert.NotNull(xexImage.GetXexInfo("/default.xex"));
            Assert.Null(xexImage.GetXbeInfo("/default.xex"));
        }

        using (IXisoImage xbla = XisoImageFactory.Open(Path.Combine(corpus, "stfs", "xbla-package")))
        {
            TitleInfo? title = xbla.GetTitleInfo();
            Assert.NotNull(title);
            Assert.Equal("Synthetic XBLA", title.TitleName);
            Assert.NotNull(xbla.GetXbeInfo("/default.xbe"));
            Assert.Null(xbla.GetXexInfo("/default.xbe"));
        }

        using (IXisoImage xblig = XisoImageFactory.Open(Path.Combine(corpus, "stfs", "xblig-package")))
        {
            TitleInfo? title = xblig.GetTitleInfo();
            Assert.NotNull(title);
            Assert.Equal("Synthetic XBLIG", title.TitleName);
            Assert.NotNull(xblig.GetXexInfo("/default.xex"));
            Assert.Null(xblig.GetXbeInfo("/default.xex"));
        }
    }

    [Fact]
    public void Factory_ExtractAndCopyOut_WorkForIsoAndStfs()
    {
        string corpus = CreateTempDir("xiso_unified_extract_corpus");
        PublicCorpusWriter.EnsureCorpus(corpus, force: true);

        string isoOut = CreateTempDir("xiso_unified_extract_iso");
        using (IXisoImage iso = XisoImageFactory.Open(Path.Combine(corpus, "xiso", "basic.iso")))
        {
            Assert.Equal(0, iso.Extract(isoOut));
            Assert.True(File.Exists(Path.Combine(isoOut, "readme.txt")));
            Assert.True(File.Exists(Path.Combine(isoOut, "sub", "nested", "b.txt")));
        }

        string stfsOut = CreateTempDir("xiso_unified_extract_stfs");
        using (IXisoImage stfs = XisoImageFactory.Open(Path.Combine(corpus, "stfs", "xblig-package")))
        {
            Assert.Equal(0, stfs.Extract(stfsOut));
            Assert.Equal("synthetic XBLIG corpus\n", File.ReadAllText(Path.Combine(stfsOut, "readme.txt")));
            Assert.True(File.Exists(Path.Combine(stfsOut, "default.xex")));
        }
    }

    [Fact]
    public void Factory_TryOpen_HandlesValidAndInvalidInputs()
    {
        string corpus = CreateTempDir("xiso_unified_tryopen");
        PublicCorpusWriter.EnsureCorpus(corpus, force: true);
        string iso = Path.Combine(corpus, "xiso", "basic.iso");
        string stfs = Path.Combine(corpus, "stfs", "xbla-package");

        Assert.True(XisoImageFactory.TryOpen(iso, out IXisoImage? openedIso));
        using (openedIso)
        {
            Assert.IsType<XisoImage>(openedIso);
        }

        Assert.True(XisoImageFactory.TryOpen(stfs, out IXisoImage? openedStfs));
        using (openedStfs)
        {
            StfsImage stfsImage = Assert.IsType<StfsImage>(openedStfs);
            Assert.Equal(XisoImageFormat.Stfs, stfsImage.Format);
        }

        Assert.False(XisoImageFactory.TryOpen(Path.Combine(corpus, "missing.iso"), out IXisoImage? missing));
        Assert.Null(missing);
        Assert.False(XisoImageFactory.TryOpen(string.Empty, out _));
        Assert.False(XisoImageFactory.TryOpen(null!, out _));

        string garbage = Path.Combine(CreateTempDir("xiso_unified_garbage"), "garbage.iso");
        File.WriteAllBytes(garbage, new byte[4096]);
        Assert.False(XisoImageFactory.TryOpen(garbage, out _));

        using IXisoImage viaOpenAny = XisoImage.OpenAny(stfs);
        Assert.IsType<StfsImage>(viaOpenAny);
        Assert.Throws<NotSupportedException>(() => XisoImage.Open(stfs));
    }

    [Fact]
    public void Explorer_ImplementsUnifiedExplorerInterface()
    {
        string corpus = CreateTempDir("xiso_unified_explorer");
        PublicCorpusWriter.EnsureCorpus(corpus, force: true);
        string isoPath = Path.Combine(corpus, "xiso", "xbe-assets.iso");

        using IXisoExplorer explorer = new XisoExplorer(isoPath, new XisoExplorerOptions { KeepOpen = true });
        Assert.Equal(isoPath, explorer.SourcePath);
        Assert.Equal(XisoImageFormat.Iso, explorer.Format);
        Assert.NotNull(explorer.Volume);
        Assert.True(explorer.Length > 0);
        Assert.NotEmpty(explorer.List());
        Assert.NotEmpty(explorer.ListChildren("/"));
        Assert.Contains(explorer.ListFlat(), static node => string.Equals(node.FullPath, "/default.xbe", StringComparison.Ordinal));
        Assert.NotNull(explorer.GetNode("/default.xbe"));
        Assert.True(explorer.TryGetNode("/default.xbe", out ExplorerNode? node));
        Assert.NotNull(node);
        Assert.False(explorer.TryGetNode("/missing", out _));
        Assert.True(explorer.TryOpenReadStream("/default.xbe", out Stream? stream));
        using (stream)
        {
            Assert.NotNull(stream);
            Assert.True(stream.Length > 0);
        }

        Assert.False(explorer.TryOpenReadStream("/missing", out _));
        byte[] bytes = explorer.ReadFile("/default.xbe");
        Assert.True(bytes.Length > 0);
        byte[] range = new byte[4];
        Assert.Equal(4, explorer.ReadFile("/default.xbe", range, 0));
        Assert.Equal(bytes.AsSpan(0, 4).ToArray(), range);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)),
            explorer.ComputeHashHex("/default.xbe", HashAlgorithmName.SHA256));
        Assert.NotNull(explorer.GetXbeInfo("/default.xbe"));
        Assert.Null(explorer.GetXexInfo("/default.xbe"));

        string copied = Path.Combine(CreateTempDir("xiso_unified_explorer_copy"), "default.xbe");
        explorer.CopyOut("/default.xbe", copied);
        Assert.Equal(bytes, File.ReadAllBytes(copied));
    }

    // ------------------------------------------------------------------
    // API-06: typed path-miss diagnostics
    // ------------------------------------------------------------------

    [Fact]
    public void PathMiss_TypedClassification_WorksAcrossApis()
    {
        string iso = CreateSimpleIso("xiso_path_miss");
        string dest = Path.Combine(CreateTempDir("xiso_path_miss_dest"), "out.bin");

        // Legacy APIs preserve exact InvalidDataException + historical messages,
        // while carrying typed path metadata readable without message matching.
        using XisoExplorer explorer = new(iso);
        InvalidDataException explorerMiss = Assert.Throws<InvalidDataException>(
            () => explorer.ListChildren("/nope"));
        Assert.True(XisoPathErrors.IsPathNotFound(explorerMiss, out string? explorerPath));
        Assert.Equal("/nope", explorerPath);
        Assert.Equal("Path not found: /nope", explorerMiss.Message);

        using XisoImage image = XisoImage.Open(iso);
        InvalidDataException imageMiss = Assert.Throws<InvalidDataException>(
            () => image.ReadFile("/nope.txt"));
        Assert.True(XisoPathErrors.IsPathNotFound(imageMiss, out string? imagePath));
        Assert.Equal("/nope.txt", imagePath);

        InvalidDataException copyOutMiss = Assert.Throws<InvalidDataException>(
            () => XisoReader.CopyOut(iso, "/nope.txt", dest));
        Assert.True(XisoPathErrors.IsPathNotFound(copyOutMiss, out string? copyOutPath));
        Assert.Equal("/nope.txt", copyOutPath);
        Assert.Contains("Path not found in XISO", copyOutMiss.Message, StringComparison.Ordinal);

        InvalidDataException readRangeMiss = Assert.Throws<InvalidDataException>(
            () => XisoReader.ReadFileBytes(iso, "/nope.txt", new byte[4], 0));
        Assert.True(XisoPathErrors.IsPathNotFound(readRangeMiss, out string? rangePath));
        Assert.Equal("/nope.txt", rangePath);

        InvalidDataException patcherMiss = Assert.Throws<InvalidDataException>(
            () => XisoPatcher.Remove(iso, "/nope.txt", recursive: false,
                new XisoPatchOptions { DryRun = true }));
        Assert.True(XisoPathErrors.IsPathNotFound(patcherMiss, out string? patcherPath));
        Assert.Equal("/nope.txt", patcherPath);

        string zar = Path.Combine(CreateTempDir("xiso_path_miss_zar"), "game.zar");
        Assert.True(XisoZarchive.CreateZar(iso, zar, quiet: true));
        InvalidDataException zarMiss = Assert.Throws<InvalidDataException>(
            () => XisoZarchive.OpenEntryStream(zar, "/nope.txt"));
        Assert.True(XisoPathErrors.IsPathNotFound(zarMiss, out string? zarPath));
        Assert.Equal("/nope.txt", zarPath);

        // Message-only text is not classified: the metadata is authoritative.
        InvalidDataException plain = new("Path not found: /nope.txt");
        Assert.False(XisoPathErrors.IsPathNotFound(plain, out _));
        Assert.False(XisoPathErrors.IsPathNotFound(null, out _));

        // New adapter APIs throw the typed exception.
        string stfsPath = Path.Combine(CreateTempDir("xiso_path_miss_stfs"), "package");
        SyntheticStfsPackage.Create(stfsPath, [new SyntheticStfsFile("file.txt", [1, 2, 3])]);
        using StfsImage stfs = StfsImage.Open(stfsPath);
        XisoPathNotFoundException typed = Assert.Throws<XisoPathNotFoundException>(
            () => stfs.ListChildren("/nope"));
        Assert.Equal("/nope", typed.InternalPath);
        Assert.Equal("Path not found: /nope", typed.Message);
        Assert.True(XisoPathErrors.IsPathNotFound(typed, out string? typedPath));
        Assert.Equal("/nope", typedPath);
        Assert.Throws<XisoPathNotFoundException>(() => stfs.ReadFile("/nope"));
        Assert.Throws<XisoPathNotFoundException>(() => stfs.OpenReadStream("/nope"));
        Assert.Throws<XisoPathNotFoundException>(() => stfs.CopyOut("/nope", dest));
        Assert.Equal("/missing", new XisoPathNotFoundException("/missing").InternalPath);
        Assert.Equal("/", new XisoPathNotFoundException().InternalPath);
    }

    // ------------------------------------------------------------------
    // PERF-01: bounded streaming copy-in
    // ------------------------------------------------------------------

    [Fact]
    public void StfsImage_LargeEntry_UsesSeekableBoundedStream()
    {
        string work = CreateTempDir("xiso_stfs_large");
        string packagePath = Path.Combine(work, "package");
        byte[] payload = new byte[(1 << 20) + 12345];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 37) + 11);
        }

        SyntheticStfsPackage.Create(packagePath, [
            new SyntheticStfsFile("data/large.bin", payload),
            new SyntheticStfsFile("small.txt", Encoding.UTF8.GetBytes("small")),
        ], extraDirectories: ["empty"]);

        using StfsImage image = StfsImage.Open(packagePath);
        Assert.Equal(payload, image.ReadFile("/data/large.bin"));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)),
            image.ComputeHashHex("/data/large.bin", HashAlgorithmName.SHA256));
        Assert.Empty(image.ListFlat("/empty"));
        Assert.Empty(image.List("/empty"));
        ExplorerNode? emptyDir = image.GetNode("/empty");
        Assert.NotNull(emptyDir);
        Assert.True(emptyDir.IsDirectory);
        Assert.Contains(image.List(), static node =>
            string.Equals(node.Name, "empty", StringComparison.OrdinalIgnoreCase) && node.IsDirectory);

        using (Stream stream = image.OpenReadStream("/data/large.bin"))
        {
            Assert.True(stream.CanSeek);
            Assert.False(stream.CanWrite);
            Assert.Equal(payload.Length, stream.Length);
            stream.Seek(65536, SeekOrigin.Begin);
            byte[] slice = new byte[4096];
            stream.ReadExactly(slice);
            Assert.Equal(payload.AsSpan(65536, 4096).ToArray(), slice);
        }

        byte[] range = new byte[1024];
        Assert.Equal(1024, image.ReadFile("/data/large.bin", range, payload.Length - 2048));
        Assert.Equal(payload.AsSpan(payload.Length - 2048, 1024).ToArray(), range);

        string copied = Path.Combine(work, "large.bin");
        image.CopyOut("/data/large.bin", copied);
        Assert.Equal(payload, File.ReadAllBytes(copied));
    }

    [Fact]
    public void StfsImage_CopyOut_CancellationLeavesNoPartialOrTempFile()
    {
        string work = CreateTempDir("xiso_stfs_cancel_copy");
        string packagePath = Path.Combine(work, "package");
        byte[] payload = PatternStream.Generate((1024 * 1024) + 123);
        SyntheticStfsPackage.Create(packagePath, [
            new SyntheticStfsFile("data/large.bin", payload),
        ]);

        using StfsImage image = StfsImage.Open(packagePath);
        string destination = Path.Combine(work, "out.bin");
        using CancellationTokenSource cts = new();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            image.CopyOut("/data/large.bin", destination,
                progress: new CancelAfterFileProgress(cts), cancellationToken: cts.Token));

        Assert.False(File.Exists(destination));
        Assert.Empty(Directory.GetFiles(work, "out.bin*"));
    }

    [Fact]
    public void CopyIn_LargeHostFile_UsesBoundedAllocation()
    {
        string iso = CreateSimpleIso("xiso_copyin_alloc");
        string hostDir = CreateTempDir("xiso_copyin_alloc_host");
        string host = Path.Combine(hostDir, "large.bin");
        const int size = 16 * 1024 * 1024;
        using (FileStream file = new(host, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
        {
            byte[] chunk = new byte[65536];
            for (int i = 0; i < chunk.Length; i++) chunk[i] = (byte)((i * 13) + 5);
            for (int written = 0; written < size; written += chunk.Length)
            {
                chunk[0] = (byte)(written / chunk.Length);
                file.Write(chunk, 0, chunk.Length);
            }
        }

        // Warm up JIT and verify the baseline copy-in path before measuring.
        XisoPatcher.CopyIntoImage(iso, host, "/warmup.bin", new XisoPatchOptions
        {
            CreateBackup = false,
            AllowGrow = true,
        });

        long before = GC.GetAllocatedBytesForCurrentThread();
        XisoPatcher.CopyIntoImage(iso, host, "/large.bin", new XisoPatchOptions
        {
            CreateBackup = false,
            AllowGrow = true,
        });
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 4 * 1024 * 1024,
            $"Single-file copy-in allocated {allocated:N0} bytes for a {size:N0}-byte file; expected bounded streaming.");
        using XisoImage image = XisoImage.Open(iso);
        Assert.Equal(size, image.GetNode("/large.bin")!.Size);
        Assert.Equal(new FileInfo(host).Length, image.GetNode("/large.bin")!.Size);
        Assert.Equal(ComputeSha256(host), image.ComputeHashHex("/large.bin", HashAlgorithmName.SHA256));
    }

    [Fact]
    public void CopyIn_LargeStreams_SeekableAndNonSeekable_UseBoundedAllocation()
    {
        string iso = CreateSimpleIso("xiso_copyin_stream_alloc");
        const int size = 8 * 1024 * 1024;

        using (FileStream target = new(iso, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using PatternStream seekable = new(size, seekable: true);
            long before = GC.GetAllocatedBytesForCurrentThread();
            XisoPatcher.CopyIntoImage(target, seekable, "/seekable.bin", new XisoPatchOptions
            {
                AllowGrow = true,
            });
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < 2 * 1024 * 1024,
                $"Seekable stream copy-in allocated {allocated:N0} bytes for {size:N0} bytes.");
        }

        using (FileStream target = new(iso, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using PatternStream nonSeekable = new(size, seekable: false);
            long before = GC.GetAllocatedBytesForCurrentThread();
            XisoPatcher.CopyIntoImage(target, nonSeekable, "/nonseekable.bin", new XisoPatchOptions
            {
                AllowGrow = true,
            });
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < 2 * 1024 * 1024,
                $"Non-seekable stream copy-in allocated {allocated:N0} bytes for {size:N0} bytes.");
        }

        using XisoImage image = XisoImage.Open(iso);
        string expectedHash = Convert.ToHexString(SHA256.HashData(PatternStream.Generate(size)));
        Assert.Equal(expectedHash, image.ComputeHashHex("/seekable.bin", HashAlgorithmName.SHA256));
        Assert.Equal(expectedHash, image.ComputeHashHex("/nonseekable.bin", HashAlgorithmName.SHA256));
    }

    [Fact]
    public void CopyIn_XbeMediaPatch_StreamsAcrossChunkBoundary()
    {
        string iso = CreateSimpleIso("xiso_copyin_xbe");
        string hostDir = CreateTempDir("xiso_copyin_xbe_host");
        const int size = 200_000;
        byte[] data = new byte[size];
        byte[] pattern = Constants.MediaEnable;
        int[] offsets = [65530, 130_000, 130_008];
        foreach (int offset in offsets)
        {
            Buffer.BlockCopy(pattern, 0, data, offset, pattern.Length);
        }

        string host = Path.Combine(hostDir, "patch.xbe");
        File.WriteAllBytes(host, data);

        bool originalMedia = Logger.MediaEnable;
        try
        {
            Logger.MediaEnable = true;
            XisoPatcher.CopyIntoImage(iso, host, "/patch.xbe", new XisoPatchOptions
            {
                CreateBackup = false,
                AllowGrow = true,
            });

            // Also exercise the stream path with a non-seekable source and a
            // second .xbe entry.
            using PatternStream streamSource = new(size, seekable: false);
            XisoPatcher.CopyIntoImage(iso, streamSource, "/stream.xbe", new XisoPatchOptions
            {
                CreateBackup = false,
                AllowGrow = true,
            });
        }
        finally
        {
            Logger.MediaEnable = originalMedia;
        }

        using XisoImage image = XisoImage.Open(iso);
        byte[] patched = image.ReadFile("/patch.xbe");
        Assert.Equal(size, patched.Length);
        foreach (int offset in offsets)
        {
            Assert.Equal(Constants.MediaEnableByte, patched[offset + Constants.MediaEnableBytePos]);
            Assert.Equal(pattern.AsSpan(0, Constants.MediaEnableBytePos).ToArray(),
                patched.AsSpan(offset, Constants.MediaEnableBytePos).ToArray());
        }

        // Unrelated bytes around the patterns must survive unchanged.
        Assert.Equal(data.AsSpan(0, 65530).ToArray(), patched.AsSpan(0, 65530).ToArray());
        Assert.Equal(data.AsSpan(65538, 4096).ToArray(), patched.AsSpan(65538, 4096).ToArray());
    }

    // ------------------------------------------------------------------
    // SEC-01 / TEST-01: XboxKit #4/#5 synthetic regression fixtures
    // ------------------------------------------------------------------

    [Fact]
    public void XboxKit4_TruncatedDirectoryEntry_FailsWithNamedTocError()
    {
        // Synthesize XboxKit #4 ("Failed to read UShort" in CollectFileEntries):
        // a directory entry header that starts inside the table but runs past
        // the image boundary. Every reader must throw a named error, never read
        // adjacent data or surface an opaque binary-reader failure.
        string iso = CreateSimpleIso("xiso_xboxkit4", source =>
        {
            File.WriteAllText(Path.Combine(source, "a.txt"), "hello");
            File.WriteAllText(Path.Combine(source, "b.txt"), "world");
        });

        VolumeInfo vol = XisoReader.GetVolumeInfo(iso);
        long rootAbs = ((long)vol.RootDirSector * Constants.SectorSize) + vol.DiscLseek;
        byte[] image = File.ReadAllBytes(iso);
        long bHeader = FindEntryHeader(image, rootAbs, vol.RootDirSize, "b.txt");
        int aligned = image.Length - 6 - (int)(((image.Length - 6 - rootAbs) % 4 + 4) % 4);
        Assert.True(aligned > rootAbs && aligned + 2 <= image.Length && aligned + 14 > image.Length);
        ushort nearEnd = (ushort)((aligned - rootAbs) / 4);
        // Point b's right sibling at a dword-aligned offset near EOF whose
        // 14-byte header crosses the image boundary.
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan((int)bHeader + 2), nearEnd);
        // Stretch the root table bound so the offset itself is in range.
        BinaryPrimitives.WriteUInt32LittleEndian(
            image.AsSpan(Constants.HeaderOffset + 24), (uint)(image.Length - rootAbs));
        string bad = Path.Combine(CreateTempDir("xiso_xboxkit4_bad"), "truncated.iso");
        File.WriteAllBytes(bad, image);

        // ReadDirectoryEntries (list) preserves exact IOException contract but
        // names the truncated TOC entry.
        IOException listError = Assert.Throws<IOException>(() => XisoReader.ListDirectory(bad));
        Assert.Contains("invalid TOC entry", listError.Message, StringComparison.OrdinalIgnoreCase);

        XisoFormatException rangesError = Assert.Throws<XisoFormatException>(() =>
            XisoRanges.GetFileEntries(bad));
        Assert.Contains("invalid TOC entry", rangesError.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<XisoFormatException>(() => XisoRanges.GetXisoRanges(bad, quiet: true));

        string zar = Path.Combine(CreateTempDir("xiso_xboxkit4_zar"), "bad.zar");
        Assert.False(XisoZarchive.CreateZar(bad, zar, quiet: true));
        Assert.False(File.Exists(zar));
    }

    [Fact]
    public void XboxKit5_ExtentBoundaryDuringZarCompress_FailsCleanly()
    {
        // Synthesize XboxKit #5 ("Failed processing XISO" during ZAR compress):
        // a file extent that starts inside the image but extends past EOF.
        // Range/file walking must name the bad extent; ZAR creation must return
        // false cleanly and leave no partial archive behind.
        string iso = CreateSimpleIso("xiso_xboxkit5", source =>
        {
            File.WriteAllBytes(Path.Combine(source, "data.bin"), new byte[4096]);
        });

        VolumeInfo vol = XisoReader.GetVolumeInfo(iso);
        long rootAbs = ((long)vol.RootDirSector * Constants.SectorSize) + vol.DiscLseek;
        byte[] image = File.ReadAllBytes(iso);
        long header = FindEntryHeader(image, rootAbs, vol.RootDirSize, "data.bin");
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((int)header + 8), 0x100000u);
        string bad = Path.Combine(CreateTempDir("xiso_xboxkit5_bad"), "extent.iso");
        File.WriteAllBytes(bad, image);

        XisoFormatException rangesError = Assert.Throws<XisoFormatException>(() =>
            XisoRanges.GetFileEntries(bad));
        Assert.Contains("outside the image", rangesError.Message, StringComparison.OrdinalIgnoreCase);

        string zar = Path.Combine(CreateTempDir("xiso_xboxkit5_zar"), "bad.zar");
        Assert.False(XisoZarchive.CreateZar(bad, zar, quiet: true));
        Assert.False(File.Exists(zar));

        // Deep-TOC analogue: a directory cycle must also fail with a named error
        // instead of recursing until stack overflow.
        byte[] cycle = File.ReadAllBytes(iso);
        BinaryPrimitives.WriteUInt32LittleEndian(cycle.AsSpan((int)header + 8), 4096u);
        long subHeader = FindEntryHeader(cycle, rootAbs, vol.RootDirSize, "data.bin");
        // Turn data.bin into a directory pointing at the root table, which
        // contains itself: a cycle one level down.
        cycle[subHeader + 12] = Constants.AttributeDir;
        BinaryPrimitives.WriteUInt32LittleEndian(cycle.AsSpan((int)subHeader + 4), vol.RootDirSector);
        BinaryPrimitives.WriteUInt32LittleEndian(cycle.AsSpan((int)subHeader + 8), vol.RootDirSize);
        string cycleIso = Path.Combine(CreateTempDir("xiso_xboxkit5_cycle"), "cycle.iso");
        File.WriteAllBytes(cycleIso, cycle);
        Assert.Throws<XisoFormatException>(() => XisoRanges.GetFileEntries(cycleIso));
    }

    private static long FindEntryHeader(byte[] image, long tableAbs, uint tableSize, string name)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(name);
        long tableEnd = tableAbs + tableSize;
        for (long i = tableAbs; i + Constants.FilenameOffset + nameBytes.Length <= Math.Min(tableEnd, image.Length); i++)
        {
            if (image[i + 13] != nameBytes.Length)
                continue;
            bool match = true;
            for (int k = 0; k < nameBytes.Length; k++)
            {
                if (image[i + Constants.FilenameOffset + k] != nameBytes[k])
                {
                    match = false;
                    break;
                }
            }

            if (match)
                return i;
        }

        Assert.Fail($"entry '{name}' not found in directory table at {tableAbs}");
        return -1;
    }

    private static string ComputeSha256(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>
    /// Allocation-free synthetic stream (seekable or forward-only) used to prove
    /// stream copy-in does not buffer the whole source in memory.
    /// </summary>
    private sealed class CancelAfterFileProgress(CancellationTokenSource cts) : IProgress<ProgressInfo>
    {
        public void Report(ProgressInfo value)
        {
            if (value.Type == ProgressInfoType.FileProgress)
                cts.Cancel();
        }
    }

    private sealed class PatternStream(int length, bool seekable) : Stream
    {
        private long _position;
        private bool _disposed;

        public static byte[] Generate(int size)
        {
            byte[] data = new byte[size];
            for (int i = 0; i < size; i++)
                data[i] = (byte)((i * 31) + 7);
            return data;
        }

        public override bool CanRead => !_disposed;

        public override bool CanSeek => seekable && !_disposed;

        public override bool CanWrite => false;

        public override long Length => seekable ? length : throw new NotSupportedException();

        public override long Position
        {
            get => _position;
            set
            {
                if (!seekable) throw new NotSupportedException();
                _position = Math.Clamp(value, 0, length);
            }
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long remaining = length - _position;
            if (remaining <= 0 || buffer.IsEmpty)
                return 0;
            int toRead = (int)Math.Min(buffer.Length, remaining);
            for (int i = 0; i < toRead; i++)
            {
                long index = _position + i;
                buffer[i] = (byte)((index * 31) + 7);
            }

            _position += toRead;
            return toRead;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!seekable) throw new NotSupportedException();
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            if (target < 0)
                throw new IOException("Cannot seek before the start of the stream.");
            _position = target;
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }
}
