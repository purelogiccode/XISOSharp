using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using XISOSharp.Interfaces;
using XISOSharp.Logging;
using XISOSharp.Models;
using XISOSharp.TestDataGenerator;
using GodHeader = StfsSharp.GodHeader;
using StfsEntry = StfsSharp.Models.StfsEntry;
using StfsPackage = StfsSharp.StfsPackage;

namespace XISOSharp.Fuzz;

/// <summary>
/// Bounded, deterministic mutation fuzzer for the XISO/CISO/CCI/ZAR readers.
/// It starts from a synthetic valid image (no copyrighted game data), mutates
/// bytes/truncates it, then drives every read API and fails on any exception
/// outside the documented format/I/O contract. Run it locally or nightly:
/// <c>dotnet run --project XISOSharp.Fuzz -c Release -- --seconds 300</c>.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        int seconds = ReadInt(args, "--seconds", 30);
        int iterationsLimit = ReadInt(args, "--iterations", 0);
        int seed = ReadInt(args, "--seed", Environment.TickCount);
        Random random = new(seed);
        Console.WriteLine($"FUZZ: seed={seed} seconds={seconds} iterations={iterationsLimit}");

        string root = Path.Combine(Path.GetTempPath(), $"xiso_fuzz_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(root);
            string baseIso = CreateBaseIso(root);
            List<FuzzTarget> targets =
            [
                new("iso", baseIso),
                new("copyin", baseIso),
                new("ciso", CreateCiso(root, baseIso)),
                new("cci", CreateCci(root, baseIso)),
                new("zar", CreateZar(root, baseIso)),
                new("god", CreateGod(root, baseIso)),
                new("stfs", CreateStfs(root)),
                new("dat", CreateDat(root)),
                new("datgz", CreateDatGz(root)),
            ];

            Stopwatch clock = Stopwatch.StartNew();
            int iterations = 0;
            int failures = 0;
            while ((iterationsLimit <= 0 ? clock.Elapsed < TimeSpan.FromSeconds(seconds) : iterations < iterationsLimit))
            {
                iterations++;
                FuzzTarget target = targets[random.Next(targets.Count)];
                string mutated = Path.Combine(root, $"mutated_{iterations}{Path.GetExtension(target.Path)}");
                string? mutatedData = null;
                try
                {
                    Mutate(target.Path, mutated, random);
                    if (string.Equals(target.Format, "god", StringComparison.Ordinal))
                    {
                        // GOD needs the header's .data sibling; keep the base
                        // fragments while mutating the header fields.
                        mutatedData = mutated + ".data";
                        Directory.CreateDirectory(mutatedData);
                        File.Copy(
                            Path.Combine(target.Path + ".data", "Data0000"),
                            Path.Combine(mutatedData, "Data0000"),
                            overwrite: true);
                    }

                    RunChecks(target.Format, mutated, root);
                }
                catch (Exception ex) when (IsExpected(ex))
                {
                    // Expected: corrupt input is rejected by the documented contract.
                }
                catch (Exception ex)
                {
                    failures++;
                    Console.Error.WriteLine($"FUZZ FAILURE format={target.Format} iteration={iterations} seed={seed}");
                    Console.Error.WriteLine(ex);
                    if (failures >= 5)
                    {
                        break;
                    }
                }
                finally
                {
                    TryDelete(mutated);
                    if (mutatedData != null) TryDeleteDirectory(mutatedData);
                }
            }

            Console.WriteLine($"FUZZ: iterations={iterations} failures={failures} elapsed={clock.Elapsed.TotalSeconds:F1}s");
            return failures == 0 ? 0 : 1;
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static string CreateBaseIso(string root)
    {
        string source = Path.Combine(root, "src");
        string output = Path.Combine(root, "base");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "readme.txt"), "fuzz base\n");
        File.WriteAllBytes(Path.Combine(source, "sub", "payload.bin"), RandomNumberGenerator.GetBytes(8192));
        // Exercise the XBE/XEX header parsers with magic-bearing payloads.
        byte[] xbe = new byte[0x1000];
        "XBEH"u8.CopyTo(xbe);
        File.WriteAllBytes(Path.Combine(source, "default.xbe"), xbe);
        byte[] xex = new byte[0x1000];
        "XEX2"u8.CopyTo(xex);
        File.WriteAllBytes(Path.Combine(source, "default.xex"), xex);
        Directory.CreateDirectory(output);
        string iso = Path.Combine(output, "base.iso");
        int result = XisoWriter.PackFromDirectory(source, iso);
        if (result != 0)
        {
            throw new InvalidOperationException("Could not create the fuzz base ISO.");
        }

        return iso;
    }

    private static string CreateCiso(string root, string iso)
    {
        string path = Path.Combine(root, "base.cso");
        int result = CisoWriter.CompressToCso(iso, path, level: 9);
        if (result != 0)
        {
            throw new InvalidOperationException("Could not create the fuzz base CISO.");
        }

        return path;
    }

    private static string CreateCci(string root, string iso)
    {
        string path = Path.Combine(root, "base.cci");
        int result = XisoCci.CompressToCci(iso, path, level: 1);
        if (result != 0)
        {
            throw new InvalidOperationException("Could not create the fuzz base CCI.");
        }

        return path;
    }

    private static string CreateZar(string root, string iso)
    {
        string path = Path.Combine(root, "base.zar");
        if (!XisoZarchive.CreateZar(iso, path, quiet: true))
        {
            throw new InvalidOperationException("Could not create the fuzz base ZAR.");
        }

        return path;
    }

    private static string CreateStfs(string root)
    {
        string path = Path.Combine(root, "base.stfs");
        SyntheticStfsPackage.Create(path, [
            new SyntheticStfsFile("default.xex", Encoding.ASCII.GetBytes("XEX2fuzz")),
            new SyntheticStfsFile("data/payload.bin", RandomNumberGenerator.GetBytes(9000)),
            new SyntheticStfsFile("data/empty.bin", []),
        ], extraDirectories: ["empty-dir"]);
        return path;
    }

    private static string CreateDat(string root)
    {
        string path = Path.Combine(root, "base.dat");
        File.WriteAllText(path, DatXml(), Encoding.UTF8);
        return path;
    }

    private static string CreateDatGz(string root)
    {
        string path = Path.Combine(root, "base.dat.gz");
        using FileStream file = new(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using GZipStream gzip = new(file, CompressionLevel.SmallestSize);
        byte[] xml = Encoding.UTF8.GetBytes(DatXml());
        gzip.Write(xml);
        return path;
    }

    private static string DatXml() =>
        """
        <?xml version="1.0" encoding="utf-8"?>
        <datafile>
          <header><name>Fuzz DAT</name></header>
          <game name="Fuzz Game &amp; Friends">
            <rom name="game.iso" size="2048" md5="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" sha1="bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" crc="1234abcd"/>
            <disk name="disc.cso" size="4096" sha-1="cccccccccccccccccccccccccccccccccccccccc"/>
          </game>
          <machine name="Machine">
            <file name="file.bin" size="1" crc="deadbeef"/>
          </machine>
        </datafile>
        """;

    private static string CreateGod(string root, string iso)
    {
        string header = Path.Combine(root, "base.god");
        string dataDirectory = header + ".data";
        Directory.CreateDirectory(dataDirectory);

        byte[] isoBytes = File.ReadAllBytes(iso);
        int sectors = isoBytes.Length / Constants.SectorSize;
        uint dataBlocks = (uint)((sectors + 1) / 2);

        byte[] headerBytes = new byte[GodHeader.MinimumHeaderLength];
        BinaryPrimitives.WriteUInt32BigEndian(headerBytes.AsSpan(0), 0x4C495645); // LIVE
        BinaryPrimitives.WriteUInt32BigEndian(headerBytes.AsSpan(0x344), 0x7000); // GOD
        BinaryPrimitives.WriteUInt32BigEndian(headerBytes.AsSpan(GodHeader.TitleIdOffset), 0x4D5307E6);
        headerBytes[GodHeader.DiscNumberOffset] = 1;
        headerBytes[GodHeader.DiscCountOffset] = 1;
        byte[] title = Encoding.BigEndianUnicode.GetBytes("Fuzz GOD");
        title.AsSpan(0, Math.Min(title.Length, GodHeader.TitleNameLength))
            .CopyTo(headerBytes.AsSpan(GodHeader.TitleNameOffset));
        WriteUInt24LittleEndian(headerBytes, 0x392, dataBlocks);
        WriteUInt24LittleEndian(headerBytes, 0x395, 0);
        BinaryPrimitives.WriteUInt32BigEndian(headerBytes.AsSpan(0x39D), 1);
        BinaryPrimitives.WriteUInt32BigEndian(headerBytes.AsSpan(0x3A9), 1);
        File.WriteAllBytes(header, headerBytes);

        string dataPath = Path.Combine(dataDirectory, "Data0000");
        using FileStream data = new(
            dataPath, FileMode.Create, FileAccess.Write, FileShare.Read,
            1 << 16, FileOptions.RandomAccess);
        for (int block = 0; block * 0x198 < sectors; block++)
        {
            int startSector = block * 0x198;
            int count = Math.Min(0x198, sectors - startSector);
            data.Seek(0x2000 + block * 0xCD000L, SeekOrigin.Begin);
            data.Write(isoBytes, startSector * Constants.SectorSize, count * Constants.SectorSize);
        }

        return header;
    }

    private static void WriteUInt24LittleEndian(Span<byte> buffer, int offset, uint value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
    }

    private static void RunChecks(string format, string path, string root)
    {
        if (string.Equals(format, "dat", StringComparison.Ordinal) ||
            string.Equals(format, "datgz", StringComparison.Ordinal))
        {
            _ = XisoDat.Parse(path);
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            _ = XisoDat.Parse(stream, path);
            return;
        }

        if (string.Equals(format, "copyin", StringComparison.Ordinal))
        {
            RunCopyInChecks(path, root);
            return;
        }

        if (string.Equals(format, "zar", StringComparison.Ordinal))
        {
            IReadOnlyList<ZarEntry> entries = XisoZarchive.ListZar(path);
            _ = XisoChecksum.ComputeZarChecksum(path);
            using (XisoZarArchive archive = XisoZarchive.Open(path))
            {
                foreach (ZarEntry entry in entries.Take(32))
                {
                    if (entry.IsDirectory || entry.Size > 1_000_000)
                    {
                        continue;
                    }

                    using Stream stream = archive.OpenEntryStream(entry.Path);
                    byte[] buffer = new byte[256];
                    _ = stream.Read(buffer, 0, buffer.Length);
                    byte[] range = new byte[64];
                    _ = archive.ReadEntry(entry.Path, 0, range);
                }
            }

            // ZAR virtual image through the unified image/explorer adapters.
            using IXisoImage virtualImage = XisoImageFactory.Open(path);
            _ = virtualImage.Format;
            _ = virtualImage.Length;
            _ = virtualImage.List();
            IReadOnlyList<ExplorerNode> virtualFlat = virtualImage.ListFlat();
            ExplorerNode? zarFile = virtualFlat
                .FirstOrDefault(static node => !node.IsDirectory && node.Size is > 0 and < 1_000_000);
            if (zarFile is not null)
            {
                _ = virtualImage.ReadFile(zarFile.FullPath);
                _ = virtualImage.ComputeHashHex(zarFile.FullPath, HashAlgorithmName.SHA256);
            }

            // A mutated ZAR name tree can claim a huge virtual image length;
            // skip full-image hashing/auditing when that would stall the fuzzer.
            if (virtualImage.Length is > 0 and <= 64L * 1024 * 1024)
            {
                _ = virtualImage.Validate();
                _ = virtualImage.ComputeImageHash();
            }

            string extract = Path.Combine(root, "zar_extract");
            try
            {
                XisoZarchive.ExtractZar(path, extract, maxEntries: 4096, maxTotalBytes: 64L * 1024 * 1024);
            }
            finally
            {
                TryDeleteDirectory(extract);
            }

            return;
        }

        if (string.Equals(format, "stfs", StringComparison.Ordinal))
        {
            using StfsPackage package = StfsPackage.Open(path);
            _ = package.Validate();
            foreach (StfsEntry entry in package.Entries)
            {
                if (!entry.IsDirectory && entry.Size <= 1_000_000)
                {
                    _ = package.ReadAllBytes(entry);
                }
            }

            _ = XisoChecksum.ComputeStfsChecksum(path);
            string extract = Path.Combine(root, "stfs_extract");
            try
            {
                package.ExtractTo(extract);
            }
            finally
            {
                TryDeleteDirectory(extract);
            }

            // Unified adapter over the same package.
            using StfsImage stfsImage = StfsImage.Open(path);
            _ = stfsImage.Volume;
            _ = stfsImage.Length;
            _ = stfsImage.List();
            IReadOnlyList<ExplorerNode> stfsFlat = stfsImage.ListFlat();
            _ = stfsImage.GetTitleInfo();
            _ = stfsImage.GetXbeInfo("/default.xbe");
            _ = stfsImage.GetXexInfo("/default.xex");
            _ = stfsImage.Validate();
            ExplorerNode? stfsFile = stfsFlat
                .FirstOrDefault(static node => !node.IsDirectory && node.Size is > 0 and < 1_000_000);
            if (stfsFile is not null)
            {
                _ = stfsImage.GetNode(stfsFile.FullPath);
                _ = stfsImage.ReadFile(stfsFile.FullPath);
                byte[] range = new byte[64];
                _ = stfsImage.ReadFile(stfsFile.FullPath, range, 0);
                using Stream stream = stfsImage.OpenReadStream(stfsFile.FullPath);
                _ = stream.Read(range, 0, range.Length);
                _ = stfsImage.ComputeHashHex(stfsFile.FullPath, HashAlgorithmName.SHA256);
                string copyOut = Path.Combine(root, "stfs_copyout.bin");
                try
                {
                    stfsImage.CopyOut(stfsFile.FullPath, copyOut);
                }
                finally
                {
                    TryDelete(copyOut);
                }
            }

            return;
        }

        // All stream/device adapters for sector images and containers.
        using (Stream source = XisoImageSource.OpenRead(path))
        {
            byte[] header = new byte[2048];
            _ = source.Read(header, 0, header.Length);
        }

        using (IBlockDevice device = XisoImageSource.OpenBlockDevice(path))
        {
            byte[] sector = new byte[2048];
            _ = device.Read(0, sector);
        }

        using (XisoExplorer explorer = new(path, new XisoExplorerOptions { KeepOpen = true }))
        {
            _ = explorer.Format;
            _ = explorer.List();
            _ = explorer.ListFlat();
            ExplorerNode? explorerFile = explorer.ListFlat()
                .FirstOrDefault(static node => !node.IsDirectory && node.Size is > 0 and < 1_000_000);
            if (explorerFile is not null)
            {
                _ = explorer.ReadFile(explorerFile.FullPath);
                _ = explorer.ComputeHashHex(explorerFile.FullPath, HashAlgorithmName.SHA256);
            }
        }

        using (IXisoImage unified = XisoImageFactory.Open(path))
        {
            _ = unified.Format;
            _ = unified.List();
            _ = unified.ListFlat();
            ExplorerNode? unifiedFile = unified.ListFlat()
                .FirstOrDefault(static node => !node.IsDirectory && node.Size is > 0 and < 1_000_000);
            if (unifiedFile is not null)
            {
                _ = unified.ReadFile(unifiedFile.FullPath);
                byte[] range = new byte[64];
                _ = unified.ReadFile(unifiedFile.FullPath, range, 0);
                _ = unified.ComputeHashHex(unifiedFile.FullPath, HashAlgorithmName.SHA256);
                using Stream stream = unified.OpenReadStream(unifiedFile.FullPath);
                _ = stream.Read(range, 0, range.Length);
            }
        }

        using XisoImage image = XisoImage.Open(path);
        _ = image.Volume;
        _ = image.List();
        IReadOnlyList<ExplorerNode> flat = image.ListFlat();
        ExplorerNode? imageFile = flat.FirstOrDefault(static node => !node.IsDirectory && node.Size is > 0 and < 1_000_000);
        if (imageFile is not null)
        {
            _ = image.ReadFile(imageFile.FullPath);
        }

        // A mutated GOD header can claim a multi-terabyte logical length;
        // hashing it would stream the whole range and stall the fuzzer. The
        // other formats' base images are small and still exercise this path.
        if (!string.Equals(format, "god", StringComparison.Ordinal))
            _ = image.ComputeImageHash();

        _ = image.Validate();
        _ = image.GetTitleInfo();
        _ = image.GetXbeInfo("/default.xbe");
        _ = image.GetXexInfo("/default.xex");
        _ = XisoReader.AuditXiso(path, requireOptimizedTag: false);
    }

    private static void RunCopyInChecks(string path, string root)
    {
        string hostDir = Path.Combine(root, "copyin_host");
        string nested = Path.Combine(hostDir, "nested");
        Directory.CreateDirectory(nested);
        string hostFile = Path.Combine(hostDir, "fuzz.bin");
        if (!File.Exists(hostFile))
        {
            byte[] payload = new byte[7000];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)((i * 23) + 3);
            }

            File.WriteAllBytes(hostFile, payload);
        }

        if (!File.Exists(Path.Combine(nested, "child.xbe")))
        {
            byte[] xbe = new byte[1024];
            Constants.MediaEnable.AsSpan().CopyTo(xbe.AsSpan(500));
            File.WriteAllBytes(Path.Combine(nested, "child.xbe"), xbe);
        }

        XisoLogOptions quiet = new() { Quiet = true, RealQuiet = true };
        XisoPatchOptions planOptions = new()
        {
            CreateBackup = false,
            AllowGrow = true,
            DryRun = true,
            Log = quiet,
        };

        // Malformed/internal paths exercise name validation, case collisions
        // and the planner (table relocation / no-space) on mutated images.
        string[] probePaths =
        [
            "/../escape.bin",
            "/a\\b.bin",
            "/" + new string('x', 300),
            "/\u0100.bin",
            "/CON",
            "/trailing.",
            "",
            "/",
            "/missing/deep/target.bin",
            "/README.TXT",
            "/sub/payload.bin",
        ];
        foreach (string internalPath in probePaths)
        {
            try
            {
                XisoPatcher.CopyIntoImage(path, hostFile, internalPath, planOptions);
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                // Expected validation rejection.
            }
        }

        // Planner dry-run for directory copy, remove, move, create and attributes.
        try
        {
            XisoPatcher.CopyIntoImage(path, hostDir, "/", planOptions);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            // Expected on corrupt images.
        }

        XisoPatchOptions writeOptions = new()
        {
            CreateBackup = false,
            AllowGrow = true,
            DryRun = true,
            Log = quiet,
        };
        XisoPatcher.CopyIntoImage(path, hostFile, "/fuzz/new.bin", writeOptions);
        XisoPatcher.CopyIntoImage(path, hostDir, "/fuzz-dir", writeOptions);
        try
        {
            XisoPatcher.CreateDirectory(path, "/fuzz-dir/empty", writeOptions);
            XisoPatcher.SetAttributes(path, "/readme.txt", Constants.AttributeArc, writeOptions);
            XisoPatcher.Move(path, "/readme.txt", "/sub/moved.txt", planOptions);
            XisoPatcher.Remove(path, "/fuzz/new.bin", recursive: false, planOptions);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            // Expected on corrupt images or missing base paths.
        }
    }

    private static void Mutate(string source, string destination, Random random)
    {
        byte[] data = File.ReadAllBytes(source);
        int mode = random.Next(4);
        if (mode == 0 && data.Length > 64)
        {
            // Truncate to a random length.
            int length = random.Next(1, data.Length);
            File.WriteAllBytes(destination, data.AsSpan(0, length).ToArray());
            return;
        }

        int mutations = random.Next(1, 16);
        for (int i = 0; i < mutations; i++)
        {
            int position;
            if (mode == 1 && data.Length > 512)
            {
                // Bias header/index mutations.
                position = random.Next(2) == 0 ? random.Next(0, Math.Min(256, data.Length)) : random.Next(Math.Max(0, data.Length - 256), data.Length);
            }
            else
            {
                position = random.Next(data.Length);
            }

            data[position] = (byte)random.Next(256);
        }

        File.WriteAllBytes(destination, data);
    }

    private static bool IsExpected(Exception ex) =>
        ex is XisoFormatException
            or XisoEmptyException
            or XisoFileTooLargeException
            or ExtractErrorException
            or ExtractFileException
            or TruncatedCopyException
            or InvalidDataException
            or EndOfStreamException
            or IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or ArgumentException
            or OperationCanceledException;

    private static int ReadInt(string[] args, string name, int fallback)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int value))
            {
                return value;
            }
        }

        return fallback;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // best effort
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // best effort
        }
    }

    private sealed record FuzzTarget(string Format, string Path);
}
