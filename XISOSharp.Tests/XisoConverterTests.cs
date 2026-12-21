using XISOSharp.Logging;
using XISOSharp.Models;
using XISOSharp.TestDataGenerator;

namespace XISOSharp.Tests;

/// <summary>
/// INP-05 direct transformation pipeline coverage: every sector/STFS source
/// converts to ISO/CISO/CCI/ZAR without a host directory, and skip/prepend/
/// filter/timestamp options are applied consistently.
/// </summary>
[Collection("Sequential")]
public sealed class XisoConverterTests : IDisposable
{
    private static readonly ulong KnownFileTime =
        FileTimeHelper.ToFileTimeRaw(new DateTimeOffset(2024, 2, 3, 4, 5, 6, TimeSpan.Zero));

    private static readonly ulong OtherFileTime =
        FileTimeHelper.ToFileTimeRaw(new DateTimeOffset(2025, 3, 4, 5, 6, 7, TimeSpan.Zero));

    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        Logger.Quiet = false;
        Logger.RealQuiet = false;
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
    public void Convert_SectorSources_ToEveryContainer()
    {
        string work = CreateTempDir("xiso_converter_matrix");
        string sourceDir = CreateSource(work);
        string iso = CreateIso(sourceDir, Path.Combine(work, "base.iso"));
        string splitDir = Path.Combine(work, "split");
        Directory.CreateDirectory(splitDir);
        IReadOnlyList<string> parts = XisoSplitter.Split(iso, Path.Combine(splitDir, "game"), 64 * 1024);
        Assert.True(parts.Count > 1, "matrix fixture should be a multi-part split set");
        string cso = Path.Combine(work, "base.cso");
        string cci = Path.Combine(work, "base.cci");
        Assert.Equal(0, CisoWriter.CompressToCso(iso, cso, level: 6));
        Assert.Equal(0, XisoCci.CompressToCci(iso, cci, level: 9, splitBytes: 0, overwrite: true));
        string god = SyntheticGodContainer.CreateFromIso(iso, Path.Combine(work, "4D5307E6"),
            titleName: "Converter GOD");
        string zar = Path.Combine(work, "base.zar");
        Assert.True(XisoZarchive.CreateZar(iso, zar, quiet: true));

        string[] sources = [iso, parts[0], cso, cci, god, zar];
        XisoConversionFormat[] formats =
            [XisoConversionFormat.Iso, XisoConversionFormat.Ciso, XisoConversionFormat.Cci, XisoConversionFormat.Zar];
        foreach (string source in sources)
        {
            foreach (XisoConversionFormat format in formats)
            {
                string output = Path.Combine(work, "out",
                    $"{Path.GetFileNameWithoutExtension(source)}-{Guid.NewGuid():N}.{FormatExtension(format)}");
                XisoConverter.Convert(source, output, format);
                Assert.True(File.Exists(output), $"missing output {output}");
                ValidationResult validation = XisoValidator.ValidateConversion(source, output,
                    new XisoValidationOptions { VerifyChecksums = true });
                Assert.True(validation.Passed,
                    $"{source} -> {format}: {string.Join("; ", validation.Issues.Select(static i => i.Path))}");
            }
        }
    }

    [Fact]
    public void Convert_StfsSource_ToEveryContainer_WithOptions()
    {
        string work = CreateTempDir("xiso_converter_stfs");
        string package = Path.Combine(work, "package");
        SyntheticStfsPackage.Create(package, [
            new SyntheticStfsFile("default.xex", [1, 2, 3, 4]),
            new SyntheticStfsFile("data/payload.bin", CreatePayload(9000)),
            new SyntheticStfsFile("$SystemUpdate/upd.bin", [9, 8, 7]),
        ], titleName: "STFS Converter");

        XisoConversionFormat[] formats =
            [XisoConversionFormat.Iso, XisoConversionFormat.Ciso, XisoConversionFormat.Cci, XisoConversionFormat.Zar];
        foreach (XisoConversionFormat format in formats)
        {
            string output = Path.Combine(work, "out", $"stfs.{FormatExtension(format)}");
            XisoConverter.Convert(package, output, format, new XisoConversionOptions
            {
                RemoveSystemUpdate = true,
                FileTime = 0,
            });
            Assert.True(File.Exists(output));
            ValidationResult validation = XisoValidator.ValidateConversion(package, output,
                new XisoValidationOptions
                {
                    VerifyChecksums = true,
                    RemoveSystemUpdate = true,
                });
            Assert.True(validation.Passed,
                $"{format}: {string.Join("; ", validation.Issues.Select(static i => i.Path))}");
            if (format != XisoConversionFormat.Zar)
                Assert.Equal(0UL, XisoReader.GetFileTimeRaw(output));
            if (format == XisoConversionFormat.Zar)
            {
                Assert.DoesNotContain(XisoZarchive.ListZar(output),
                    static entry => entry.Path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                Assert.DoesNotContain(XisoReader.ListDirectoryFlat(output),
                    static path => path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
            }
        }

        Assert.Throws<ArgumentException>(() => XisoConverter.Convert(package,
            Path.Combine(work, "skip.iso"), XisoConversionFormat.Iso,
            new XisoConversionOptions { SkipSectors = 1 }));
    }

    [Fact]
    public void Convert_AppliesSkipPrependFilterAndTimestamp_AndRejectsUnrepresentableOptions()
    {
        string work = CreateTempDir("xiso_converter_options");
        string sourceDir = CreateSource(work);
        string redumpDir = Path.Combine(work, "redump-out");
        Directory.CreateDirectory(redumpDir);
        Assert.Equal(0, XisoWriter.CreateXiso(sourceDir, redumpDir, null, null, out string? created,
            "redump.iso", null, prependSectors: 16, fileTime: KnownFileTime));
        Assert.NotNull(created);
        string redump = created;
        Assert.Equal(KnownFileTime, XisoReader.GetFileTimeRaw(redump, skipSectors: 16));

        string iso = Path.Combine(work, "converted.iso");
        XisoConverter.Convert(redump, iso, XisoConversionFormat.Iso, new XisoConversionOptions
        {
            SkipSectors = 16,
            PrependSectors = 4,
            RemoveSystemUpdate = true,
            FileTime = OtherFileTime,
        });
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(iso, skipSectors: 4));
        ValidationResult isoValidation = XisoValidator.ValidateConversion(redump, iso,
            new XisoValidationOptions
            {
                SkipSectors = 16,
                OutputSkipSectors = 4,
                RemoveSystemUpdate = true,
                VerifyChecksums = true,
            });
        Assert.True(isoValidation.Passed,
            string.Join("; ", isoValidation.Issues.Select(static i => i.Path)));

        string cso = Path.Combine(work, "converted.cso");
        XisoConverter.Convert(redump, cso, XisoConversionFormat.Ciso, new XisoConversionOptions
        {
            SkipSectors = 16,
            RemoveSystemUpdate = true,
            FileTime = 0,
        });
        Assert.Equal(0UL, XisoReader.GetFileTimeRaw(cso));
        Assert.True(XisoValidator.ValidateConversion(redump, cso,
            new XisoValidationOptions
            {
                SkipSectors = 16,
                RemoveSystemUpdate = true,
                VerifyChecksums = true,
            }).Passed);

        string cci = Path.Combine(work, "converted.cci");
        XisoConverter.Convert(redump, cci, XisoConversionFormat.Cci, new XisoConversionOptions
        {
            SkipSectors = 16,
            RemoveSystemUpdate = true,
            FileTime = OtherFileTime,
        });
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(cci));
        Assert.True(XisoValidator.ValidateConversion(redump, cci,
            new XisoValidationOptions
            {
                SkipSectors = 16,
                RemoveSystemUpdate = true,
                VerifyChecksums = true,
            }).Passed);

        string zar = Path.Combine(work, "converted.zar");
        XisoConverter.Convert(redump, zar, XisoConversionFormat.Zar, new XisoConversionOptions
        {
            SkipSectors = 16,
            RemoveSystemUpdate = true,
            FileTime = 0,
        });
        Assert.DoesNotContain(XisoZarchive.ListZar(zar),
            static entry => entry.Path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));
        Assert.True(XisoValidator.ValidateConversion(redump, zar,
            new XisoValidationOptions
            {
                SkipSectors = 16,
                RemoveSystemUpdate = true,
                VerifyChecksums = true,
            }).Passed);

        Assert.Throws<NotSupportedException>(() => XisoConverter.Convert(redump,
            Path.Combine(work, "prepend.zar"), XisoConversionFormat.Zar,
            new XisoConversionOptions { SkipSectors = 16, PrependSectors = 2 }));
        Assert.Throws<NotSupportedException>(() => XisoConverter.Convert(redump,
            Path.Combine(work, "time.zar"), XisoConversionFormat.Zar,
            new XisoConversionOptions { SkipSectors = 16, FileTime = KnownFileTime }));
    }

    [Fact]
    public void Convert_StreamApi_StreamsDirectly()
    {
        string work = CreateTempDir("xiso_converter_stream");
        string sourceDir = CreateSource(work);
        string iso = CreateIso(sourceDir, Path.Combine(work, "base.iso"));
        byte[] sourceBytes = File.ReadAllBytes(iso);

        using MemoryStream input = new(sourceBytes, writable: false);
        using MemoryStream directCopy = new();
        XisoConverter.ConvertToIso(input, "base.iso", directCopy);
        Assert.Equal(sourceBytes, directCopy.ToArray());
        Assert.Equal(directCopy.Length, directCopy.Position);

        using MemoryStream zarOutput = new();
        input.Position = 0;
        XisoConverter.Convert(input, "base.iso", zarOutput, XisoConversionFormat.Zar);
        Assert.Equal(zarOutput.Length, zarOutput.Position);
        string zarOutPath = Path.Combine(work, "stream.zar");
        File.WriteAllBytes(zarOutPath, zarOutput.ToArray());
        Assert.True(XisoValidator.ValidateConversion(iso, zarOutPath,
            new XisoValidationOptions { VerifyChecksums = true }).Passed);

        string redumpDir = Path.Combine(work, "redump-out");
        Directory.CreateDirectory(redumpDir);
        Assert.Equal(0, XisoWriter.CreateXiso(sourceDir, redumpDir, null, null, out string? created,
            "redump.iso", null, prependSectors: 16, fileTime: KnownFileTime));
        Assert.NotNull(created);
        string redump = created;
        using MemoryStream redumpStream = new(File.ReadAllBytes(redump), writable: false);
        using MemoryStream isoOutput = new();
        XisoConverter.ConvertToIso(redumpStream, "redump.iso", isoOutput, new XisoConversionOptions
        {
            SkipSectors = 16,
            RemoveSystemUpdate = true,
            FileTime = OtherFileTime,
        });
        Assert.Equal(isoOutput.Length, isoOutput.Position);
        string isoOutPath = Path.Combine(work, "stream.iso");
        File.WriteAllBytes(isoOutPath, isoOutput.ToArray());
        Assert.Equal(OtherFileTime, XisoReader.GetFileTimeRaw(isoOutPath));
        Assert.DoesNotContain(XisoReader.ListDirectoryFlat(isoOutPath),
            static path => path.Contains("$SystemUpdate", StringComparison.OrdinalIgnoreCase));

        using MemoryStream csoOutput = new();
        redumpStream.Position = 0;
        XisoConverter.Convert(redumpStream, "redump.iso", csoOutput, XisoConversionFormat.Ciso,
            new XisoConversionOptions
            {
                SkipSectors = 16,
                RemoveSystemUpdate = true,
                FileTime = 0,
            });
        Assert.Equal(csoOutput.Length, csoOutput.Position);
        string csoOutPath = Path.Combine(work, "stream.cso");
        File.WriteAllBytes(csoOutPath, csoOutput.ToArray());
        Assert.Equal(0UL, XisoReader.GetFileTimeRaw(csoOutPath));
        Assert.True(XisoValidator.ValidateConversion(redump, csoOutPath,
            new XisoValidationOptions
            {
                SkipSectors = 16,
                RemoveSystemUpdate = true,
                VerifyChecksums = true,
            }).Passed);
    }

    [Fact]
    public void Convert_LogOption_RoutesPackAndRewriteLogsWithoutStaticLeak()
    {
        string work = CreateTempDir("xiso_converter_log");
        string sourceDir = CreateSource(work);
        string iso = CreateIso(sourceDir, Path.Combine(work, "base.iso"));
        StringWriter staticOut = new();
        StringWriter staticErr = new();
        TextWriter savedOut = Logger.Out;
        TextWriter savedErr = Logger.Error;
        bool savedQuiet = Logger.Quiet;
        bool savedRealQuiet = Logger.RealQuiet;
        Logger.Out = staticOut;
        Logger.Error = staticErr;
        Logger.Quiet = false;
        Logger.RealQuiet = false;
        try
        {
            string packagePath = Path.Combine(work, "package");
            SyntheticStfsPackage.Create(packagePath, [
                new SyntheticStfsFile("default.xex", [1, 2, 3]),
                new SyntheticStfsFile("data/payload.bin", CreatePayload(30000)),
            ], titleName: "Sink STFS");

            RecordingSink zarSink = new();
            XisoConverter.Convert(packagePath, Path.Combine(work, "direct.zar"), XisoConversionFormat.Zar,
                new XisoConversionOptions
                {
                    Log = new XisoLogOptions { Sink = zarSink, Quiet = false },
                });
            Assert.Contains(zarSink.Info, static m => m.Contains("Writing ZArchive", StringComparison.Ordinal));

            RecordingSink rewriteSink = new();
            XisoConverter.Convert(iso, Path.Combine(work, "rewritten.iso"), XisoConversionFormat.Iso,
                new XisoConversionOptions
                {
                    FileTime = 0,
                    Log = new XisoLogOptions { Sink = rewriteSink, Quiet = false },
                });
            Assert.NotEmpty(rewriteSink.Info);

            RecordingSink csoSink = new();
            XisoConverter.Convert(iso, Path.Combine(work, "compressed.cso"), XisoConversionFormat.Ciso,
                new XisoConversionOptions
                {
                    Log = new XisoLogOptions { Sink = csoSink, Quiet = true },
                });
            Assert.Empty(csoSink.Info);

            Assert.Equal(string.Empty, staticOut.ToString());
            Assert.Equal(string.Empty, staticErr.ToString());
        }
        finally
        {
            Logger.Out = savedOut;
            Logger.Error = savedErr;
            Logger.Quiet = savedQuiet;
            Logger.RealQuiet = savedRealQuiet;
        }
    }

    private string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static string CreateSource(string work)
    {
        string source = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(source, "data"));
        Directory.CreateDirectory(Path.Combine(source, "$SystemUpdate"));
        Directory.CreateDirectory(Path.Combine(source, "empty"));
        File.WriteAllText(Path.Combine(source, "default.xbe"), "xbe-data");
        File.WriteAllBytes(Path.Combine(source, "data", "big.bin"), CreatePayload(200_000));
        File.WriteAllText(Path.Combine(source, "$SystemUpdate", "upd.bin"), "update-data");
        return source;
    }

    private static string CreateIso(string sourceDir, string isoPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(isoPath)!);
        Assert.Equal(0, XisoWriter.PackFromDirectory(sourceDir, isoPath, fileTime: KnownFileTime));
        Assert.Equal(KnownFileTime, XisoReader.GetFileTimeRaw(isoPath));
        return isoPath;
    }

    private static byte[] CreatePayload(int length)
    {
        byte[] data = new byte[length];
        for (int index = 0; index < length; index++)
        {
            data[index] = (byte)((index * 31) + 7);
        }

        return data;
    }

    private static string FormatExtension(XisoConversionFormat format) => format switch
    {
        XisoConversionFormat.Iso => "iso",
        XisoConversionFormat.Ciso => "cso",
        XisoConversionFormat.Cci => "cci",
        XisoConversionFormat.Zar => "zar",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    private sealed class RecordingSink : IXisoLogger
    {
        internal List<string> Info { get; } = [];

        public void Log(string message) => Info.Add(message);

        public void LogWarning(string message)
        {
        }

        public void LogError(string message)
        {
        }

        public void LogDebug(string message)
        {
        }
    }
}
