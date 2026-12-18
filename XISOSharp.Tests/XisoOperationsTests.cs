namespace XISOSharp.Tests;

/// <summary>
/// Tests for <see cref="XisoOperations"/>: filler extract, seed, wipe, trim.
/// </summary>
[Collection("Sequential")]
public class XisoOperationsTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch
            {
                // ignored
            }
        }
    }

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"xiso_ops_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private string CreateSourceDir(Action<string> populate)
    {
        string src = Path.Combine(Path.GetTempPath(), $"xiso_ops_src_{Guid.NewGuid():N}");
        Directory.CreateDirectory(src);
        _tempDirs.Add(src);
        populate(src);
        return src;
    }

    private string CreateIso(string srcDir, int? prependSectors = null)
    {
        string outDir = CreateTempDir();
        int result = XisoWriter.CreateXiso(srcDir, outDir, null, null, out string? isoPath, null, null,
            prependSectors: prependSectors);
        Assert.Equal(0, result);
        Assert.NotNull(isoPath);
        Assert.True(File.Exists(isoPath));
        return isoPath;
    }

    private static void PopulateSimple(string dir)
    {
        File.WriteAllText(Path.Combine(dir, "a.txt"), "hello");
        File.WriteAllText(Path.Combine(dir, "b.txt"), new string('x', 5000));
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllText(Path.Combine(dir, "sub", "c.txt"), "nested content");
        Random rnd = new(42);
        byte[] data = new byte[7000];
        rnd.NextBytes(data);
        File.WriteAllBytes(Path.Combine(dir, "data.bin"), data);
    }

    // -----------------------------------------------------------------------
    // ExtractFiller
    // -----------------------------------------------------------------------

    [Fact]
    public void ExtractFiller_CreatesFillerFile_QuietTrue()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string fillerPath = Path.Combine(outDir, "out.filler");

        bool ok = XisoOperations.ExtractFiller(iso, fillerPath, quiet: true);

        Assert.True(ok);
        Assert.True(File.Exists(fillerPath));
        // Filler is gaps between file extents; should be non-empty for a populated ISO
        Assert.True(new FileInfo(fillerPath).Length > 0);
    }

    [Fact]
    public void ExtractFiller_CreatesFillerFile_QuietFalse()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string fillerPath = Path.Combine(outDir, "out.filler");

        bool ok = XisoOperations.ExtractFiller(iso, fillerPath);

        Assert.True(ok);
        Assert.True(File.Exists(fillerPath));
        Assert.True(new FileInfo(fillerPath).Length > 0);
    }

    [Fact]
    public void ExtractFiller_FileStreamOverload_Succeeds()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string fillerPath = Path.Combine(outDir, "stream.filler");

        using FileStream fs = new(iso, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        bool ok = XisoOperations.ExtractFiller(fs, 0, fs.Length, fillerPath, quiet: true);

        Assert.True(ok);
        Assert.True(File.Exists(fillerPath));
        Assert.True(new FileInfo(fillerPath).Length > 0);
    }

    [Fact]
    public void ExtractFiller_WithXisoLengthOverride_Succeeds()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string fillerPath = Path.Combine(outDir, "override.filler");
        long isoLen = new FileInfo(iso).Length;

        bool ok = XisoOperations.ExtractFiller(iso, fillerPath, xisoLengthOverride: isoLen, quiet: true);

        Assert.True(ok);
        Assert.True(File.Exists(fillerPath));
    }

    [Fact]
    public void ExtractFiller_WithIsoOffset_PrependedIso_Succeeds()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src, prependSectors: 16);
        string outDir = CreateTempDir();
        string fillerPath = Path.Combine(outDir, "prepend.filler");
        const long offset = 16L * Constants.SectorSize;

        bool ok = XisoOperations.ExtractFiller(iso, fillerPath, offset, quiet: true);

        Assert.True(ok);
        Assert.True(File.Exists(fillerPath));
    }

    [Fact]
    public void ExtractFiller_FillerSizeMatchesExpected()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string fillerPath = Path.Combine(outDir, "size.filler");

        bool ok = XisoOperations.ExtractFiller(iso, fillerPath, quiet: true);
        Assert.True(ok);

        // Compute expected filler size via XisoRanges
        using FileStream fs = new(iso, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        (List<(uint Start, uint End)> sys, List<(uint Start, uint End)> files) = XisoRanges.GetXisoRanges(fs, 0, true);
        List<(uint Start, uint End)> merged = XisoRanges.MergeRanges(sys, files);
        long validBytes = 0;
        foreach ((uint s, uint e) in merged) validBytes += (e - s + 1L) * Constants.SectorSize;
        long expectedFiller = fs.Length - validBytes;

        Assert.Equal(expectedFiller, new FileInfo(fillerPath).Length);
    }

    [Fact]
    public void ExtractFiller_MissingFile_ThrowsFileNotFoundException()
    {
        string outDir = CreateTempDir();
        string missing = Path.Combine(outDir, "nonexistent.iso");
        string filler = Path.Combine(outDir, "out.filler");

        Assert.Throws<FileNotFoundException>(() => XisoOperations.ExtractFiller(missing, filler, 0, null, true));
    }

    [Fact]
    public void ExtractFiller_InvalidIso_ThrowsEndOfStreamException()
    {
        string outDir = CreateTempDir();
        string bad = Path.Combine(outDir, "bad.iso");
        File.WriteAllBytes(bad, new byte[100]);
        string filler = Path.Combine(outDir, "out.filler");

        Assert.Throws<EndOfStreamException>(() => XisoOperations.ExtractFiller(bad, filler, 0, null, true));
    }

    [Fact]
    public void ExtractFiller_Cancellation_ThrowsOperationCanceledException()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string filler = Path.Combine(outDir, "cancel.filler");
        using CancellationTokenSource cts = new();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            XisoOperations.ExtractFiller(iso, filler, 0, null, true, cts.Token));
    }

    // -----------------------------------------------------------------------
    // Seed extraction (XGD1 only)
    // -----------------------------------------------------------------------

    [Fact]
    public void ExtractSeed_NonXgd1_ReturnsNull()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);

        uint? seed = XisoOperations.ExtractSeed(iso, quiet: true);

        Assert.Null(seed);
    }

    [Fact]
    public void TryExtractSeed_NonXgd1_ReturnsFalseAndDoesNotCreateFile()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string seedPath = Path.Combine(outDir, "seed.bin");
        if (File.Exists(seedPath)) File.Delete(seedPath);

        bool ok = XisoOperations.TryExtractSeed(iso, seedPath, quiet: true);

        Assert.False(ok);
        Assert.False(File.Exists(seedPath));
    }

    [Fact]
    public void TryExtractSeed_MissingFile_ThrowsFileNotFoundException()
    {
        string outDir = CreateTempDir();
        string missing = Path.Combine(outDir, "nonexistent.iso");
        string seedPath = Path.Combine(outDir, "seed.bin");

        Assert.Throws<FileNotFoundException>(() => XisoOperations.TryExtractSeed(missing, seedPath, 0, true));
    }

    [Fact]
    public void ExtractSeed_WithIsoOffset_PrependedIso_ReturnsNullForNonXgd1()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src, prependSectors: 16);
        const long offset = 16L * Constants.SectorSize;

        uint? seed = XisoOperations.ExtractSeed(iso, offset, quiet: true);

        Assert.Null(seed);
        string outDir = CreateTempDir();
        string seedPath = Path.Combine(outDir, "seed2.bin");
        bool ok = XisoOperations.TryExtractSeed(iso, seedPath, offset, quiet: true);
        Assert.False(ok);
    }

    // -----------------------------------------------------------------------
    // WipeFiller
    // -----------------------------------------------------------------------

    [Fact]
    public void WipeFiller_CreatesOutputSameSizeAndExtractable()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string wiped = Path.Combine(outDir, "wiped.iso");

        bool ok = XisoOperations.WipeFiller(iso, wiped, quiet: true);

        Assert.True(ok);
        Assert.True(File.Exists(wiped));
        Assert.Equal(new FileInfo(iso).Length, new FileInfo(wiped).Length);

        // Wiped ISO should still be extractable and preserve file content
        string extractDir = CreateTempDir();
        int res = XisoReader.Extract(wiped, extractDir, false);
        Assert.Equal(0, res);
        Assert.True(File.Exists(Path.Combine(extractDir, "a.txt")));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(extractDir, "a.txt")));
        Assert.True(File.Exists(Path.Combine(extractDir, "sub", "c.txt")));
    }

    [Fact]
    public void WipeFiller_MissingFile_ThrowsFileNotFoundException()
    {
        string outDir = CreateTempDir();
        string missing = Path.Combine(outDir, "nonexistent.iso");
        string wiped = Path.Combine(outDir, "wiped.iso");

        Assert.Throws<FileNotFoundException>(() => XisoOperations.WipeFiller(missing, wiped, 0, true));
    }

    [Fact]
    public void WipeFiller_InvalidIso_ThrowsEndOfStreamException()
    {
        string outDir = CreateTempDir();
        string bad = Path.Combine(outDir, "bad.iso");
        File.WriteAllBytes(bad, new byte[100]);
        string wiped = Path.Combine(outDir, "wiped.iso");

        Assert.Throws<EndOfStreamException>(() => XisoOperations.WipeFiller(bad, wiped, 0, true));
    }

    [Fact]
    public void WipeFiller_Cancellation_ThrowsOperationCanceledException()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string wiped = Path.Combine(outDir, "wiped.iso");
        using CancellationTokenSource cts = new();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => XisoOperations.WipeFiller(iso, wiped, 0, true, cts.Token));
    }

    // -----------------------------------------------------------------------
    // TrimXiso
    // -----------------------------------------------------------------------

    [Fact]
    public void TrimXiso_WithOutput_ReducesOrEqualsSizeAndRemainsValid()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string trimmed = Path.Combine(outDir, "trimmed.iso");
        long origLen = new FileInfo(iso).Length;

        bool ok = XisoOperations.TrimXiso(iso, trimmed, quiet: true);

        Assert.True(ok);
        Assert.True(File.Exists(trimmed));
        long trimmedLen = new FileInfo(trimmed).Length;
        Assert.True(trimmedLen <= origLen, $"Trimmed length {trimmedLen} should be <= original {origLen}");
        Assert.Equal(0, trimmedLen % Constants.SectorSize);

        // Trimmed ISO should still be auditable / extractable
        string extractDir = CreateTempDir();
        int res = XisoReader.Extract(trimmed, extractDir, false);
        Assert.Equal(0, res);
        Assert.True(File.Exists(Path.Combine(extractDir, "a.txt")));
    }

    [Fact]
    public void TrimXiso_PrependedIso_TrimsWithPrefixAndRemainsValid()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src, prependSectors: 16);
        const long offset = 16L * Constants.SectorSize;
        string outDir = CreateTempDir();
        string trimmed = Path.Combine(outDir, "trimmed-prepended.iso");
        long originalLength = new FileInfo(iso).Length;

        bool ok = XisoOperations.TrimXiso(iso, trimmed, offset, quiet: true);

        Assert.True(ok);
        Assert.True(File.Exists(trimmed));
        Assert.True(new FileInfo(trimmed).Length <= originalLength);
        Assert.True(XisoReader.GetVolumeInfo(trimmed, 16).IsValid);
        string extract = CreateTempDir();
        Assert.Equal(0, XisoReader.Extract(trimmed, extract, llCompat: false, skipSectors: 16));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(extract, "a.txt")));
    }

    [Fact]
    public void TrimXiso_InPlace_TrimsFileAndRemainsValid()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string inPlace = Path.Combine(outDir, "inplace.iso");
        File.Copy(iso, inPlace, true);
        long before = new FileInfo(inPlace).Length;

        bool ok = XisoOperations.TrimXiso(inPlace, null, quiet: true);

        Assert.True(ok);
        long after = new FileInfo(inPlace).Length;
        Assert.True(after <= before);
        Assert.Equal(0, after % Constants.SectorSize);

        string extractDir = CreateTempDir();
        int res = XisoReader.Extract(inPlace, extractDir, false);
        Assert.Equal(0, res);
        Assert.True(File.Exists(Path.Combine(extractDir, "b.txt")));
    }

    [Fact]
    public void TrimXiso_InPlace_WithExplicitSamePath_TrimsFile()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string copy = Path.Combine(outDir, "copy.iso");
        File.Copy(iso, copy, true);
        long before = new FileInfo(copy).Length;

        // Passing the same path as output should trigger in-place logic
        bool ok = XisoOperations.TrimXiso(copy, copy, quiet: true);

        Assert.True(ok);
        Assert.True(new FileInfo(copy).Length <= before);
    }

    [Fact]
    public void TrimXiso_MissingFile_ThrowsFileNotFoundException()
    {
        string outDir = CreateTempDir();
        string missing = Path.Combine(outDir, "nonexistent.iso");
        string trimmed = Path.Combine(outDir, "trimmed.iso");

        Assert.Throws<FileNotFoundException>(() => XisoOperations.TrimXiso(missing, trimmed, 0, true));
    }

    [Fact]
    public void TrimXiso_InvalidIso_ThrowsEndOfStreamException()
    {
        string outDir = CreateTempDir();
        string bad = Path.Combine(outDir, "bad.iso");
        File.WriteAllBytes(bad, new byte[100]);
        string trimmed = Path.Combine(outDir, "trimmed.iso");

        Assert.Throws<EndOfStreamException>(() => XisoOperations.TrimXiso(bad, trimmed, 0, true));
    }

    [Fact]
    public void TrimXiso_Cancellation_ThrowsOperationCanceledException()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string trimmed = Path.Combine(outDir, "trimmed.iso");
        using CancellationTokenSource cts = new();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => XisoOperations.TrimXiso(iso, trimmed, 0, true, cts.Token));
    }

    // -----------------------------------------------------------------------
    // WipeAndTrim
    // -----------------------------------------------------------------------

    [Fact]
    public void WipeAndTrim_CreatesSmallerOutputAndRemainsValid()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string wipeTrimmed = Path.Combine(outDir, "wipetrim.iso");
        long origLen = new FileInfo(iso).Length;

        bool ok = XisoOperations.WipeAndTrim(iso, wipeTrimmed, quiet: true);

        Assert.True(ok);
        Assert.True(File.Exists(wipeTrimmed));
        long newLen = new FileInfo(wipeTrimmed).Length;
        Assert.True(newLen <= origLen);
        Assert.Equal(0, newLen % Constants.SectorSize);

        // Output should be at most as large as TrimXiso output (wipe+trim is <= trim+wipe order)
        string trimmed = Path.Combine(outDir, "trimmed.iso");
        XisoOperations.TrimXiso(iso, trimmed, 0, true);
        Assert.True(newLen <= new FileInfo(trimmed).Length);

        // Verify extractable
        string extractDir = CreateTempDir();
        int res = XisoReader.Extract(wipeTrimmed, extractDir, false);
        Assert.Equal(0, res);
        Assert.True(File.Exists(Path.Combine(extractDir, "a.txt")));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(extractDir, "a.txt")));
    }

    [Fact]
    public void WipeAndTrim_MissingFile_ThrowsFileNotFoundException()
    {
        string outDir = CreateTempDir();
        string missing = Path.Combine(outDir, "nonexistent.iso");
        string outPath = Path.Combine(outDir, "wipetrim.iso");

        Assert.Throws<FileNotFoundException>(() => XisoOperations.WipeAndTrim(missing, outPath, 0, true));
    }

    [Fact]
    public void WipeAndTrim_InvalidIso_ThrowsEndOfStreamException()
    {
        string outDir = CreateTempDir();
        string bad = Path.Combine(outDir, "bad.iso");
        File.WriteAllBytes(bad, new byte[100]);
        string outPath = Path.Combine(outDir, "wipetrim.iso");

        Assert.Throws<EndOfStreamException>(() => XisoOperations.WipeAndTrim(bad, outPath, 0, true));
    }

    [Fact]
    public void WipeAndTrim_Cancellation_ThrowsOperationCanceledException()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string outPath = Path.Combine(outDir, "wipetrim.iso");
        using CancellationTokenSource cts = new();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => XisoOperations.WipeAndTrim(iso, outPath, 0, true, cts.Token));
    }

    [Fact]
    public void ExtractFiller_AndWipeFiller_FillerAndWipedAreConsistent()
    {
        string src = CreateSourceDir(PopulateSimple);
        string iso = CreateIso(src);
        string outDir = CreateTempDir();
        string filler = Path.Combine(outDir, "filler.bin");
        string wiped = Path.Combine(outDir, "wiped.iso");

        Assert.True(XisoOperations.ExtractFiller(iso, filler, 0, null, true));
        Assert.True(XisoOperations.WipeFiller(iso, wiped, 0, true));

        long fillerLen = new FileInfo(filler).Length;
        long isoLen = new FileInfo(iso).Length;
        long wipedLen = new FileInfo(wiped).Length;

        // Wiped should be same size as original, filler + valid data == iso size
        Assert.Equal(isoLen, wipedLen);
        using FileStream fs = new(iso, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        (List<(uint Start, uint End)> sys, List<(uint Start, uint End)> files) = XisoRanges.GetXisoRanges(fs, 0, true);
        List<(uint Start, uint End)> merged = XisoRanges.MergeRanges(sys, files);
        long validBytes = 0;
        foreach ((uint s, uint e) in merged) validBytes += (e - s + 1L) * Constants.SectorSize;
        Assert.Equal(validBytes + fillerLen, isoLen);
    }
}
