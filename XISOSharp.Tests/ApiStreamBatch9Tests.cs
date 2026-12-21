using System.Text;
using XISOSharp.BlockDevice;
using XISOSharp.Models;

namespace XISOSharp.Tests;

/// <summary>
/// API-01/API-02/API-03 stream, block-device and virtual-image overloads plus
/// INP-03 copy-in source/target completeness.
/// </summary>
[Collection("Sequential")]
public sealed class ApiStreamBatch9Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];
    private readonly bool _savedRemoveUpdate;

    public ApiStreamBatch9Tests()
    {
        _savedRemoveUpdate = Logger.RemoveSystemUpdate;
        Logger.Quiet = false;
        Logger.RealQuiet = false;
        Logger.Warned = false;
    }

    public void Dispose()
    {
        Logger.RemoveSystemUpdate = _savedRemoveUpdate;
        Logger.Quiet = false;
        Logger.RealQuiet = false;
        Logger.Warned = false;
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

    private string CreateSourceTree()
    {
        string source = CreateTempDir("xiso_stream_src");
        File.WriteAllText(Path.Combine(source, "hello.txt"), "hello world");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllBytes(Path.Combine(source, "sub", "data.bin"), Enumerable.Range(0, 5000).Select(static i => (byte)i).ToArray());
        Directory.CreateDirectory(Path.Combine(source, "empty"));
        return source;
    }

    private string CreateIso(string source, ulong? fileTime = 0)
    {
        string dir = CreateTempDir("xiso_stream_iso");
        string path = Path.Combine(dir, "game.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, path, fileTime: fileTime));
        return path;
    }

    private static MemoryFilesystem ToMemoryFilesystem(string sourceDirectory)
    {
        MemoryFilesystem result = new();
        foreach (string dir in Directory.GetDirectories(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sourceDirectory, dir).Replace('\\', '/');
            result.CreateDirectory(relative);
        }

        foreach (string file in Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sourceDirectory, file).Replace('\\', '/');
            using Stream output = result.CreateFile(relative, new FileInfo(file).Length);
            using FileStream input = File.OpenRead(file);
            input.CopyTo(output);
        }

        return result;
    }

    [Fact]
    public void VirtualXisoBlockDevice_RoundTripsTreeAndReadsUnaligned()
    {
        MemoryFilesystem source = new();
        using (Stream stream = source.CreateFile("a.txt")) stream.Write("hello"u8);
        source.CreateDirectory("empty");
        source.CreateDirectory("dir");
        byte[] payload = Enumerable.Range(0, 5000).Select(static i => (byte)(i * 7)).ToArray();
        using (Stream stream = source.CreateFile("dir/b.bin")) stream.Write(payload);
        source.CreateFile("zero.bin").Dispose();

        using VirtualXisoBlockDevice device = VirtualXisoBlockDevice.Create(source, fileTime: 0);
        Assert.True(device.Length > 0);
        Assert.Throws<NotSupportedException>(() => device.Write(0, [1]));

        using Stream view = device.OpenRead(leaveOpen: true);
        VolumeInfo volume = XisoReader.GetVolumeInfo(view, "virtual.iso");
        Assert.True(volume.IsValid);
        IReadOnlyList<EntryInfo> root = XisoReader.ListDirectory(view, "virtual.iso");
        Assert.Contains(root, static e => string.Equals(e.Name, "a.txt", StringComparison.Ordinal));
        Assert.Contains(root, static e => string.Equals(e.Name, "zero.bin", StringComparison.Ordinal));
        Assert.Contains(root, static e => string.Equals(e.Name, "empty", StringComparison.Ordinal) && e.IsDirectory);
        Assert.Contains(root, static e => string.Equals(e.Name, "dir", StringComparison.Ordinal) && e.IsDirectory);

        MemoryFilesystem extracted = new();
        view.Seek(0, SeekOrigin.Begin);
        Assert.Equal(0, XisoReader.UnpackImage(view, "virtual.iso", extracted));
        Assert.Equal("hello", Encoding.UTF8.GetString(extracted.ReadAllBytes("a.txt")));
        Assert.Equal(Array.Empty<byte>(), extracted.ReadAllBytes("zero.bin"));
        Assert.Equal(payload, extracted.ReadAllBytes("dir/b.bin"));
        Assert.Contains("empty", extracted.DirectoryNames, StringComparer.Ordinal);

        using MemoryStream materialized = new();
        device.WriteTo(materialized);
        byte[] imageBytes = materialized.ToArray();
        Assert.Equal(device.Length, imageBytes.Length);

        byte[] unaligned = new byte[17];
        int read = device.Read(1, unaligned);
        Assert.Equal(17, read);
        Assert.Equal(imageBytes.AsSpan(1, 17).ToArray(), unaligned);
        Span<byte> tail = new byte[8];
        Assert.Equal(1, device.Read(device.Length - 1, tail));
        Assert.Equal(0, device.Read(device.Length, tail));
        Span<byte> empty = [];
        Assert.Equal(0, device.Read(0, empty));

        string directorySource = CreateSourceTree();
        using VirtualXisoBlockDevice fromDir = VirtualXisoBlockDevice.FromDirectory(directorySource);
        using Stream dirView = fromDir.OpenRead();
        Assert.True(XisoReader.GetVolumeInfo(dirView, "dir.iso").IsValid);
    }

    [Fact]
    public void WriterStreamAndDeviceOutputs_MatchPathBytes()
    {
        string source = CreateSourceTree();
        string temp = CreateTempDir("xiso_stream_out");
        string pathIso = Path.Combine(temp, "vol.iso");
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, pathIso, fileTime: 0));
        byte[] pathBytes = File.ReadAllBytes(pathIso);

        using MemoryStream output = new();
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, output, "vol", fileTime: 0));
        Assert.True(output.CanRead);
        Assert.Equal(pathBytes, output.ToArray());

        using MemoryBlockDevice device = new();
        Assert.Equal(0, XisoWriter.PackFromDirectory(source, device, "vol", fileTime: 0));
        Assert.Equal(pathBytes, device.ToArray());

        MemoryFilesystem sourceFs = ToMemoryFilesystem(source);
        using MemoryStream fsStream = new();
        Assert.Equal(0, XisoWriter.PackFromDirectory(sourceFs, string.Empty, fsStream, "vol", fileTime: 0));
        Assert.Equal(pathBytes, fsStream.ToArray());

        using MemoryBlockDevice fsDevice = new();
        Assert.Equal(0, XisoWriter.PackFromDirectory(sourceFs, string.Empty, fsDevice, "vol", fileTime: 0));
        Assert.Equal(pathBytes, fsDevice.ToArray());

        using MemoryStream createStream = new();
        Assert.Equal(0, XisoWriter.CreateXiso(source, createStream, "vol", fileTime: 0));
        Assert.Equal(pathBytes, createStream.ToArray());
        using MemoryBlockDevice createDevice = new();
        Assert.Equal(0, XisoWriter.CreateXiso(source, createDevice, "vol", fileTime: 0));
        Assert.Equal(pathBytes, createDevice.ToArray());
    }

    [Fact]
    public void ReaderRewriteToStream_MatchesPathRewrite()
    {
        string source = CreateSourceTree();
        string isoPath = CreateIso(source);
        byte[] isoBytes = File.ReadAllBytes(isoPath);
        string expectedChecksum = XisoChecksum.ComputeImageChecksumHex(isoPath);

        using MemoryStream input = new(isoBytes, writable: false);
        using MemoryStream rewritten = new();
        Assert.Equal(0, XisoReader.Rewrite(input, "game.iso", rewritten, fileTime: 0));
        Assert.True(input.CanRead);
        Assert.Equal(expectedChecksum,
            XisoChecksum.ComputeImageChecksum(new MemoryBlockDevice(rewritten.ToArray()), "game.iso")
                .Aggregate(new StringBuilder(), static (sb, b) => sb.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)))
                .ToString());

        using MemoryStream input2 = new(isoBytes, writable: false);
        using MemoryStream rewritten2 = new();
        Assert.Equal(0, XisoReader.DecodeXiso(input2, "game.iso", rewritten2, ExtractMode.Rewrite,
            llCompat: true, fileTime: 0));
        Assert.Equal(rewritten.ToArray(), rewritten2.ToArray());

        string outDir = CreateTempDir("xiso_stream_rewrite");
        Assert.Equal(0, XisoReader.Rewrite(isoPath, outDir, out string? pathOut, cancellationToken: default,
            outputName: null, skipSectors: null, prependSectors: null, progress: null,
            preserveAttributes: false, fileTime: 0));
        Assert.NotNull(pathOut);
        Assert.Equal(File.ReadAllBytes(pathOut), rewritten.ToArray());
    }

    [Fact]
    public void SkeletonStreamApplyAndVerifyHashes_RoundTrip()
    {
        string source = CreateSourceTree();
        string isoPath = CreateIso(source);
        byte[] isoBytes = File.ReadAllBytes(isoPath);
        int fileCount = Directory.GetFiles(source, "*", SearchOption.AllDirectories).Length;

        using MemoryStream skeleton = new();
        using StringWriter hashWriter = new();
        using (FileStream input = File.OpenRead(isoPath))
        {
            Assert.True(XisoSkeleton.Petrify(input, skeleton, hashWriter, quiet: true));
        }

        string hashText = hashWriter.ToString();
        Assert.NotEmpty(hashText);

        MemoryFilesystem sourceFs = ToMemoryFilesystem(source);
        skeleton.Position = 0;
        using MemoryStream output = new();
        using StringReader hashReader = new(hashText);
        Assert.Equal(fileCount, XisoSkeleton.Apply(skeleton, sourceFs, output, hashReader));
        Assert.True(output.CanRead);
        Assert.Equal(isoBytes, output.ToArray());

        using MemoryBlockDevice skeletonDevice = new(skeleton.ToArray());
        using MemoryBlockDevice outputDevice = new();
        skeleton.Position = 0;
        using StringReader hashReader2 = new(hashText);
        Assert.Equal(fileCount, XisoSkeleton.Apply(skeletonDevice, sourceFs, outputDevice, hashReader2));
        Assert.Equal(isoBytes, outputDevice.ToArray());

        using MemoryBlockDevice imageDevice = new(isoBytes);
        using StringReader verifyReader = new(hashText);
        HashVerificationResult verification = XisoSkeleton.VerifyHashes(imageDevice, "game.iso", verifyReader);
        Assert.True(verification.Passed);
        Assert.Equal(fileCount, verification.Matched);

        using MemoryStream verifyStream = new(isoBytes, writable: false);
        using StringReader verifyReader2 = new(hashText);
        HashVerificationResult viaStream = XisoSkeleton.VerifyHashes(verifyStream, "game.iso", verifyReader2);
        Assert.True(viaStream.Passed);
    }

    [Fact]
    public void SplitterStreamAndDeviceJoin_RoundTrips()
    {
        string source = CreateSourceTree();
        string isoPath = CreateIso(source);
        byte[] isoBytes = File.ReadAllBytes(isoPath);

        List<MemoryStream> parts = [];
        using MemoryStream input = new(isoBytes, writable: false);
        int count = XisoSplitter.Split(input, 100_000, _ =>
        {
            MemoryStream part = new();
            parts.Add(part);
            return part;
        });
        Assert.True(count >= 2);
        using MemoryStream joined = new();
        long total = XisoSplitter.Join(parts.Cast<Stream>().ToList(), joined);
        Assert.Equal(isoBytes.Length, total);
        Assert.Equal(isoBytes, joined.ToArray());

        using MemoryBlockDevice inputDevice = new(isoBytes);
        List<MemoryStream> deviceParts = [];
        int deviceCount = XisoSplitter.Split(inputDevice, 100_000, _ =>
        {
            MemoryStream part = new();
            deviceParts.Add(part);
            return part;
        });
        Assert.Equal(count, deviceCount);
        List<MemoryBlockDevice> partDevices = deviceParts
            .Select(static p => new MemoryBlockDevice(p.ToArray()))
            .ToList();
        try
        {
            using MemoryBlockDevice joinedDevice = new();
            long deviceTotal = XisoSplitter.Join(partDevices, joinedDevice);
            Assert.Equal(isoBytes.Length, deviceTotal);
            Assert.Equal(isoBytes, joinedDevice.ToArray());
        }
        finally
        {
            foreach (MemoryBlockDevice partDevice in partDevices)
                partDevice.Dispose();
        }

        using MemoryBlockDevice halvesInput = new(isoBytes);
        List<MemoryStream> halves = [];
        int halfCount = XisoSplitter.SplitHalves(halvesInput, _ =>
        {
            MemoryStream part = new();
            halves.Add(part);
            return part;
        });
        Assert.Equal(halfCount, halves.Count);
        using MemoryStream joinedHalves = new();
        Assert.Equal(isoBytes.Length, XisoSplitter.Join(halves.Cast<Stream>().ToList(), joinedHalves));
        Assert.Equal(isoBytes, joinedHalves.ToArray());
        foreach (MemoryStream part in parts.Concat(deviceParts).Concat(halves))
            part.Dispose();
    }

    [Fact]
    public void Patcher_CopyInFromSourceFilesystemAndStreams()
    {
        string baseSource = CreateTempDir("xiso_stream_base");
        File.WriteAllText(Path.Combine(baseSource, "existing.txt"), "old");
        string isoPath = CreateIso(baseSource);

        MemoryFilesystem sourceFs = new();
        using (Stream stream = sourceFs.CreateFile("source.txt")) stream.Write("from source fs"u8);
        sourceFs.CreateDirectory("tree");
        using (Stream stream = sourceFs.CreateFile("tree/child.txt")) stream.Write("child"u8);

        XisoPatcher.CopyIntoImage(isoPath, sourceFs, "source.txt", "/source.txt",
            new XisoPatchOptions { CreateBackup = false });
        XisoPatcher.CopyIntoImage(isoPath, sourceFs, "", "/mapped",
            new XisoPatchOptions { CreateBackup = false });

        using MemoryStream sourceStream = new("from stream"u8.ToArray());
        XisoPatcher.CopyIntoImage(isoPath, sourceStream, "/stream.txt",
            new XisoPatchOptions { CreateBackup = false });

        Assert.Equal("from source fs", ReadEntry(isoPath, "/source.txt"));
        Assert.Equal("child", ReadEntry(isoPath, "/mapped/tree/child.txt"));
        Assert.Equal("from stream", ReadEntry(isoPath, "/stream.txt"));
        Assert.True(XisoReader.AuditXiso(isoPath, new XisoAuditOptions
        {
            RequireOptimizedTag = false,
            VerifyData = true,
        }).IsValid);
    }

    [Fact]
    public void Patcher_StreamAndDeviceTargets()
    {
        string baseSource = CreateTempDir("xiso_stream_target_base");
        File.WriteAllText(Path.Combine(baseSource, "existing.txt"), "old");
        string isoPath = CreateIso(baseSource);
        byte[] isoBytes = File.ReadAllBytes(isoPath);

        MemoryFilesystem sourceFs = new();
        using (Stream stream = sourceFs.CreateFile("added.txt")) stream.Write("added"u8);
        sourceFs.CreateDirectory("dir");
        using (Stream stream = sourceFs.CreateFile("dir/nested.txt")) stream.Write("nested"u8);

        using (MemoryStream targetStream = new())
        {
            targetStream.Write(isoBytes);
            targetStream.Position = 0;
            XisoPatcher.CopyIntoImage(targetStream, sourceFs, "", "/", new XisoPatchOptions
            {
                AllowGrow = true,
            });
            Assert.True(targetStream.CanRead);
            byte[] patched = targetStream.ToArray();
            string patchedPath = Path.Combine(CreateTempDir("xiso_stream_patched"), "patched.iso");
            File.WriteAllBytes(patchedPath, patched);
            Assert.Equal("added", ReadEntry(patchedPath, "/added.txt"));
            Assert.Equal("nested", ReadEntry(patchedPath, "/dir/nested.txt"));
            Assert.Equal("old", ReadEntry(patchedPath, "/existing.txt"));
        }

        using (MemoryBlockDevice targetDevice = new(isoBytes))
        {
            XisoPatcher.CopyIntoImage(targetDevice, sourceFs, "added.txt", "/device.txt",
                new XisoPatchOptions { AllowGrow = true });
            byte[] patched = targetDevice.ToArray();
            string patchedPath = Path.Combine(CreateTempDir("xiso_device_patched"), "device.iso");
            File.WriteAllBytes(patchedPath, patched);
            Assert.Equal("added", ReadEntry(patchedPath, "/device.txt"));
        }

        string hostFile = Path.Combine(CreateTempDir("xiso_host_target"), "host.txt");
        File.WriteAllText(hostFile, "host copy");
        using (MemoryStream targetStream = new())
        {
            targetStream.Write(isoBytes);
            targetStream.Position = 0;
            XisoPatcher.CopyIntoImage(targetStream, hostFile, "/host.txt", new XisoPatchOptions
            {
                AllowGrow = true,
            });
            using MemoryStream streamSource = new("demo"u8.ToArray());
            XisoPatcher.CopyIntoImage(targetStream, streamSource, "/stream.txt", new XisoPatchOptions
            {
                AllowGrow = true,
            });
            string patchedPath = Path.Combine(CreateTempDir("xiso_host_patched"), "host_patched.iso");
            File.WriteAllBytes(patchedPath, targetStream.ToArray());
            Assert.Equal("host copy", ReadEntry(patchedPath, "/host.txt"));
            Assert.Equal("demo", ReadEntry(patchedPath, "/stream.txt"));
        }
    }

    private static string ReadEntry(string iso, string path)
    {
        byte[] buffer = new byte[4096];
        int read = XisoReader.ReadFileBytes(iso, path, buffer, 0);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    [Fact]
    public void Patcher_CopyIntoNewImage_RepacksContainerAndSplitSources()
    {
        string source = CreateSourceTree();
        string isoPath = CreateIso(source);
        string hostDir = CreateTempDir("xiso_new_host");
        string hostFile = Path.Combine(hostDir, "added.txt");
        File.WriteAllText(hostFile, "new image content");

        string zarPath = Path.Combine(CreateTempDir("xiso_new_zar"), "game.zar");
        Assert.True(XisoZarchive.CreateZar(isoPath, zarPath, quiet: true));
        string outputIso = Path.Combine(CreateTempDir("xiso_new_out"), "repacked.iso");
        XisoPatcher.CopyIntoNewImage(zarPath, hostFile, "/added.txt", outputIso);
        Assert.Equal("new image content", ReadEntry(outputIso, "/added.txt"));
        Assert.Equal("hello world", ReadEntry(outputIso, "/hello.txt"));
        Assert.True(File.Exists(zarPath));

        string splitBase = Path.Combine(CreateTempDir("xiso_new_split"), "split");
        IReadOnlyList<string> parts = XisoSplitter.Split(isoPath, splitBase, 100_000);
        string streamOutput = Path.Combine(CreateTempDir("xiso_new_stream_out"), "from_split.iso");
        using (MemoryStream output = new())
        {
            XisoPatcher.CopyIntoNewImage(parts[0], hostFile, "/added.txt", output);
            File.WriteAllBytes(streamOutput, output.ToArray());
        }

        Assert.Equal("new image content", ReadEntry(streamOutput, "/added.txt"));
        Assert.Equal("hello world", ReadEntry(streamOutput, "/hello.txt"));

        using MemoryBlockDevice zarDevice = new(File.ReadAllBytes(zarPath));
        using MemoryBlockDevice hashDevice = new(File.ReadAllBytes(isoPath));
        Assert.Equal(XisoZarchive.ListZar(zarPath), XisoZarchive.ListZar(zarDevice));
        string deviceExtract = CreateTempDir("xiso_zar_device_extract");
        Assert.Equal(0, XisoZarchive.ExtractZar(zarDevice, deviceExtract));
        Assert.True(File.Exists(Path.Combine(deviceExtract, "hello.txt")));
        Assert.Equal(XisoImageHash.Compute(isoPath), XisoImageHash.Compute(hashDevice));
    }

    [Fact]
    public void XisoImageHash_NonSeekableStream_IsRejected()
    {
        using NonSeekableReadStream stream = new();

        ArgumentException error = Assert.Throws<ArgumentException>(() => XisoImageHash.Compute(stream));

        Assert.Contains("seekable", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HashDatDiscInfoValidator_DeviceAndStreamOverloads()
    {
        string source = CreateSourceTree();
        string isoPath = CreateIso(source);
        byte[] isoBytes = File.ReadAllBytes(isoPath);

        using MemoryStream imageStream = new(isoBytes, writable: false);
        using MemoryBlockDevice imageDevice = new(isoBytes);
        XisoImageHashResult streamHash = XisoImageHash.Compute(imageStream);
        XisoImageHashResult deviceHash = XisoImageHash.Compute(imageDevice);
        XisoImageHashResult pathHash = XisoImageHash.Compute(isoPath);
        Assert.Equal(pathHash, streamHash);
        Assert.Equal(pathHash, deviceHash);

        XisoDiscLayout pathInfo = XisoDiscInfo.Read(isoPath);
        imageStream.Position = 0;
        XisoDiscLayout streamInfo = XisoDiscInfo.Read(imageStream, isoPath);
        XisoDiscLayout deviceInfo = XisoDiscInfo.Read(imageDevice, isoPath);
        Assert.Equal(pathInfo.Format, streamInfo.Format);
        Assert.Equal(pathInfo.FileLength, streamInfo.FileLength);
        Assert.Equal(pathInfo.TotalSectors, streamInfo.TotalSectors);
        Assert.Equal(pathInfo.XgdType, streamInfo.XgdType);
        Assert.Equal(pathInfo.XgdType, deviceInfo.XgdType);
        Assert.Equal(pathInfo.Volume.IsValid, streamInfo.Volume.IsValid);

        DatRom rom = new("game", "game.iso", pathHash.TotalBytes, pathHash.Md5, pathHash.Sha1, pathHash.Crc32);
        DatVerificationResult deviceVerify = XisoDat.Verify([rom], "test.dat", imageDevice, "game.iso");
        Assert.True(deviceVerify.Passed);
        Assert.Equal(DatMatchStatus.Verified, deviceVerify.Images[0].Status);
        imageStream.Position = 0;
        DatVerificationResult streamVerify = XisoDat.Verify([rom], "test.dat", imageStream, "game.iso");
        Assert.True(streamVerify.Passed);

        using MemoryStream sourceStream = new(isoBytes, writable: false);
        using MemoryStream outputStream = new(isoBytes, writable: false);
        ValidationResult streamValidation = XisoValidator.ValidateConversion(
            sourceStream, "source.iso", outputStream, "output.iso",
            new XisoValidationOptions { VerifyChecksums = true });
        Assert.True(streamValidation.Passed);
        ValidationResult deviceValidation = XisoValidator.ValidateConversion(
            imageDevice, "source.iso", new MemoryBlockDevice(isoBytes), "output.iso",
            new XisoValidationOptions { VerifyChecksums = true });
        Assert.True(deviceValidation.Passed);

        using MemoryBlockDevice skeletonInput = new(isoBytes);
        using MemoryStream skeletonStream = new();
        Assert.True(XisoSkeleton.Petrify(skeletonInput, skeletonStream, null, quiet: true));
        Assert.True(skeletonStream.Length > 0);
    }

    [Fact]
    public void RedumpPlayableStream_RebuildsGamePartitionOnly()
    {
        string source = CreateSourceTree();
        string isoPath = CreateIso(source);
        byte[] isoBytes = File.ReadAllBytes(isoPath);
        using MemoryStream xisoStream = new(isoBytes, writable: false);
        using MemoryStream output = new();
        Assert.True(XisoRedump.RebuildPlayable(xisoStream, null, null, null, output, quiet: true));
        Assert.Equal(isoBytes, output.ToArray());

        using MemoryBlockDevice xisoDevice = new(isoBytes);
        using MemoryBlockDevice outputDevice = new();
        Assert.True(XisoRedump.RebuildRedump(xisoDevice, null, null, null, outputDevice,
            quiet: true, options: XisoRebuildOptions.Playable));
        Assert.Equal(isoBytes, outputDevice.ToArray());
    }

    private sealed class NonSeekableReadStream : Stream
    {
        public override bool CanRead => true;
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

        public override int Read(byte[] buffer, int offset, int count) => 0;

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
