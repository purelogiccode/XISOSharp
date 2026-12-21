using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XISOSharp.BlockDevice;
using XISOSharp.Interfaces;
using XISOSharp.Logging;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// Provides post-conversion validation comparing source and output trees.
/// Supports file count, path, size, and optional SHA-256 checksum verification.
/// Either side may be an image/container/archive or a host directory.
/// </summary>
public static class XisoValidator
{
    /// <summary>
    /// Validates a conversion by comparing the file trees of two images.
    /// Works for both Redump→XISO and rewrite (−r) conversions, and accepts a
    /// ZArchive (<c>.zar</c>) on either side so an ISO↔ZAR conversion can be
    /// verified without extracting first.
    /// </summary>
    /// <param name="sourcePath">Path to the source (ISO, CISO/CCI, split set, <c>.zar</c>, STFS, or directory).</param>
    /// <param name="outputPath">Path to the output (ISO, CISO/CCI, split set, <c>.zar</c>, STFS, or directory).</param>
    /// <param name="verifyChecksums">If <c>true</c>, also verify SHA-256 checksums for each file.</param>
    /// <returns>A <see cref="ValidationResult"/> describing the outcome.</returns>
    /// <remarks>
    /// When <see cref="Logger.MediaEnable"/> is <c>true</c>, an output <c>.xbe</c> whose only
    /// difference from the source is the library's deterministic media-enable patch is accepted.
    /// </remarks>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static ValidationResult ValidateConversion(
        string sourcePath,
        string outputPath,
        bool verifyChecksums = false,
        XisoLogOptions? log = null) =>
        ValidateConversion(sourcePath, outputPath,
            new XisoValidationOptions { VerifyChecksums = verifyChecksums, Log = log });

    /// <summary>
    /// Validates a conversion with explicit source-walking options.
    /// </summary>
    /// <param name="sourcePath">Path to the source (ISO, CISO/CCI, split set, <c>.zar</c>, STFS, or directory).</param>
    /// <param name="outputPath">Path to the output (ISO, CISO/CCI, split set, <c>.zar</c>, STFS, or directory).</param>
    /// <param name="options">Validation options (checksums, directory excludes, symlink policy, remap rules).</param>
    /// <returns>A <see cref="ValidationResult"/> describing the outcome.</returns>
    public static ValidationResult ValidateConversion(
        string sourcePath,
        string outputPath,
        XisoValidationOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        ArgumentNullException.ThrowIfNull(options);
        using IDisposable logScope = XisoLogScope.Begin(options.Log);

        ValidationSide sourceSide = ValidationSide.Open(sourcePath, options, isSource: true);
        ValidationSide outputSide = ValidationSide.Open(outputPath, options, isSource: false);
        return ValidateSides(sourceSide, outputSide, options);
    }

    /// <summary>
    /// Validates a conversion between two already-open logical image streams.
    /// Both streams must be readable and seekable and remain open.
    /// </summary>
    public static ValidationResult ValidateConversion(
        Stream sourceStream,
        string sourceName,
        Stream outputStream,
        string outputName,
        XisoValidationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(sourceStream);
        ArgumentNullException.ThrowIfNull(outputStream);
        ArgumentException.ThrowIfNullOrEmpty(sourceName);
        ArgumentException.ThrowIfNullOrEmpty(outputName);
        if (!sourceStream.CanRead || !sourceStream.CanSeek)
            throw new ArgumentException("Source stream must be readable and seekable.", nameof(sourceStream));
        if (!outputStream.CanRead || !outputStream.CanSeek)
            throw new ArgumentException("Output stream must be readable and seekable.", nameof(outputStream));
        if (ReferenceEquals(sourceStream, outputStream))
            throw new ArgumentException("Source and output streams must be different.", nameof(outputStream));

        options ??= new XisoValidationOptions();
        using IDisposable logScope = XisoLogScope.Begin(options.Log);
        ValidationSide sourceSide = ValidationSide.OpenStream(sourceStream, sourceName, options, options.SkipSectors);
        ValidationSide outputSide = ValidationSide.OpenStream(outputStream, outputName, options,
            options.OutputSkipSectors);
        return ValidateSides(sourceSide, outputSide, options);
    }

    /// <summary>
    /// Validates a conversion between two <see cref="IBlockDevice"/> image views.
    /// Devices remain open.
    /// </summary>
    public static ValidationResult ValidateConversion(
        IBlockDevice sourceDevice,
        string sourceName,
        IBlockDevice outputDevice,
        string outputName,
        XisoValidationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(sourceDevice);
        ArgumentNullException.ThrowIfNull(outputDevice);
        using BlockDeviceStream sourceStream = new(sourceDevice, leaveOpen: true);
        using BlockDeviceStream outputStream = new(outputDevice, leaveOpen: true);
        return ValidateConversion(sourceStream, sourceName, outputStream, outputName, options);
    }

    private static ValidationResult ValidateSides(ValidationSide sourceSide, ValidationSide outputSide,
        XisoValidationOptions options)
    {
        List<FileTreeEntry> sourceTree = sourceSide.Entries;
        List<FileTreeEntry> outputTree = outputSide.Entries;

        List<FileTreeEntry> sourceFiles = sourceTree.Where(static e => !e.IsDirectory).ToList();
        List<FileTreeEntry> outputFiles = outputTree.Where(static e => !e.IsDirectory).ToList();
        List<FileTreeEntry> sourceDirs = sourceTree.Where(static e => e.IsDirectory).ToList();
        List<FileTreeEntry> outputDirs = outputTree.Where(static e => e.IsDirectory).ToList();

        long sourceTotalBytes = sourceFiles.Sum(static e => e.Size);
        long outputTotalBytes = outputFiles.Sum(static e => e.Size);

        List<ValidationIssue> issues = new();

        // Build case-insensitive dictionaries for comparison
        Dictionary<string, FileTreeEntry> sourceDict = new(StringComparer.OrdinalIgnoreCase);
        foreach (FileTreeEntry entry in sourceFiles)
        {
            sourceDict[entry.Path] = entry;
        }

        Dictionary<string, FileTreeEntry> outputDict = new(StringComparer.OrdinalIgnoreCase);
        foreach (FileTreeEntry entry in outputFiles)
        {
            outputDict[entry.Path] = entry;
        }

        Dictionary<string, FileTreeEntry> sourceDirDict = new(StringComparer.OrdinalIgnoreCase);
        foreach (FileTreeEntry entry in sourceDirs)
        {
            sourceDirDict[entry.Path] = entry;
        }

        Dictionary<string, FileTreeEntry> outputDirDict = new(StringComparer.OrdinalIgnoreCase);
        foreach (FileTreeEntry entry in outputDirs)
        {
            outputDirDict[entry.Path] = entry;
        }

        // Check for missing files (in source but not in output)
        foreach ((string path, FileTreeEntry entry) in sourceDict)
        {
            if (!outputDict.ContainsKey(path))
            {
                issues.Add(new ValidationIssue(
                    ValidationIssueType.MissingInOutput,
                    path,
                    entry.Size,
                    0,
                    null,
                    null));
            }
        }

        // Check for extra files (in output but not in source)
        foreach ((string path, FileTreeEntry entry) in outputDict)
        {
            if (!sourceDict.ContainsKey(path))
            {
                issues.Add(new ValidationIssue(
                    ValidationIssueType.ExtraInOutput,
                    path,
                    0,
                    entry.Size,
                    null,
                    null));
            }
        }

        // Empty directories are part of the image tree too; compare them so a
        // conversion that drops or invents one cannot report a clean pass.
        foreach (string path in sourceDirDict.Keys)
        {
            if (!outputDirDict.ContainsKey(path))
            {
                issues.Add(new ValidationIssue(
                    ValidationIssueType.MissingInOutput,
                    path,
                    0,
                    0,
                    null,
                    null));
            }
        }

        foreach (string path in outputDirDict.Keys)
        {
            if (!sourceDirDict.ContainsKey(path))
            {
                issues.Add(new ValidationIssue(
                    ValidationIssueType.ExtraInOutput,
                    path,
                    0,
                    0,
                    null,
                    null));
            }
        }

        // Check file sizes and optionally checksums for files present in both
        foreach ((string path, FileTreeEntry srcEntry) in sourceDict)
        {
            if (!outputDict.TryGetValue(path, out FileTreeEntry? outEntry))
                continue;

            if (srcEntry.Size != outEntry.Size)
            {
                issues.Add(new ValidationIssue(
                    ValidationIssueType.SizeMismatch,
                    path,
                    srcEntry.Size,
                    outEntry.Size,
                    null,
                    null));
            }
            else if (options.VerifyChecksums && srcEntry.Size > 0)
            {
                byte[]? srcHash = sourceSide.ComputeHash(path);
                byte[]? outHash = outputSide.ComputeHash(path);

                if (srcHash != null && outHash != null && !srcHash.AsSpan().SequenceEqual(outHash) &&
                    !IsExpectedMediaEnablePatch(sourceSide, path, outHash))
                {
                    issues.Add(new ValidationIssue(
                        ValidationIssueType.ChecksumMismatch,
                        path,
                        srcEntry.Size,
                        outEntry.Size,
                        srcHash,
                        outHash));
                }
            }
        }

        AddPolicyIssues(sourceSide, outputSide, options, sourceDict, outputDict, sourceDirDict, outputDirDict,
            issues);

        bool passed = issues.Count == 0;
        return new ValidationResult(
            passed,
            sourceFiles.Count,
            outputFiles.Count,
            sourceDirs.Count,
            outputDirs.Count,
            sourceTotalBytes,
            outputTotalBytes,
            issues);
    }

    private static void AddPolicyIssues(
        ValidationSide sourceSide,
        ValidationSide outputSide,
        XisoValidationOptions options,
        Dictionary<string, FileTreeEntry> sourceFiles,
        Dictionary<string, FileTreeEntry> outputFiles,
        Dictionary<string, FileTreeEntry> sourceDirs,
        Dictionary<string, FileTreeEntry> outputDirs,
        List<ValidationIssue> issues)
    {
        if (options.VerifyAttributes)
        {
            foreach ((string path, FileTreeEntry srcEntry) in sourceFiles)
            {
                if (outputFiles.TryGetValue(path, out FileTreeEntry? outEntry))
                {
                    AddAttributeMismatch(issues, path, srcEntry, outEntry);
                }
            }

            foreach ((string path, FileTreeEntry srcEntry) in sourceDirs)
            {
                if (outputDirs.TryGetValue(path, out FileTreeEntry? outEntry))
                {
                    AddAttributeMismatch(issues, path, srcEntry, outEntry);
                }
            }
        }

        if (options.RequireDeterministicAttributes)
        {
            foreach (FileTreeEntry entry in outputSide.Entries)
            {
                byte expected = entry.IsDirectory ? Constants.AttributeDir : Constants.AttributeArc;
                byte actual = Constants.MaskAttributes(entry.Attributes);
                if (actual != expected)
                {
                    issues.Add(new ValidationIssue(
                        ValidationIssueType.NonDeterministicAttribute,
                        entry.Path,
                        entry.Size,
                        entry.Size,
                        null,
                        null)
                    {
                        Detail = $"expected 0x{expected:X2}, output 0x{actual:X2}",
                    });
                }
            }
        }

        if (options.VerifyVolumeTimestamp || options.ExpectedVolumeFileTime.HasValue)
        {
            VolumeInfo? sourceVolume = sourceSide.GetVolume();
            VolumeInfo? outputVolume = outputSide.GetVolume();
            if (options.VerifyVolumeTimestamp &&
                sourceVolume is { IsValid: true } &&
                outputVolume is { IsValid: true } &&
                sourceVolume.FileTimeRaw != outputVolume.FileTimeRaw)
            {
                issues.Add(new ValidationIssue(
                    ValidationIssueType.VolumeTimestampMismatch,
                    "/",
                    0,
                    0,
                    null,
                    null)
                {
                    Detail = $"source 0x{sourceVolume.FileTimeRaw:X16}, output 0x{outputVolume.FileTimeRaw:X16}",
                });
            }

            if (options.ExpectedVolumeFileTime is { } expected)
            {
                if (outputVolume is not { IsValid: true })
                {
                    issues.Add(new ValidationIssue(
                        ValidationIssueType.VolumeTimestampMismatch,
                        "/",
                        0,
                        0,
                        null,
                        null)
                    {
                        Detail = $"expected 0x{expected:X16}, output has no valid volume descriptor",
                    });
                }
                else if (outputVolume.FileTimeRaw != expected)
                {
                    issues.Add(new ValidationIssue(
                        ValidationIssueType.VolumeTimestampMismatch,
                        "/",
                        0,
                        0,
                        null,
                        null)
                    {
                        Detail = $"expected 0x{expected:X16}, output 0x{outputVolume.FileTimeRaw:X16}",
                    });
                }
            }
        }

        if (options.VerifySectorLayout)
        {
            AddSectorLayoutOverlapIssues(sourceSide, "source", issues);
            AddSectorLayoutOverlapIssues(outputSide, "output", issues);
        }

        if (options.VerifySectorGaps)
        {
            SectorLayout? sourceLayout = sourceSide.GetLayout();
            SectorLayout? outputLayout = outputSide.GetLayout();
            if (sourceLayout is not null && outputLayout is not null)
            {
                List<(long Start, long Count)> sourceGaps = GetInternalGaps(sourceLayout);
                List<(long Start, long Count)> outputGaps = GetInternalGaps(outputLayout);
                if (!sourceGaps.SequenceEqual(outputGaps))
                {
                    issues.Add(new ValidationIssue(
                        ValidationIssueType.SectorLayoutGapMismatch,
                        "/",
                        0,
                        0,
                        null,
                        null)
                    {
                        Detail = $"source gaps: {FormatGaps(sourceGaps)}; output gaps: {FormatGaps(outputGaps)}",
                    });
                }
            }
        }
    }

    private static void AddAttributeMismatch(
        List<ValidationIssue> issues, string path, FileTreeEntry sourceEntry, FileTreeEntry outputEntry)
    {
        byte sourceAttributes = Constants.MaskAttributes(sourceEntry.Attributes);
        byte outputAttributes = Constants.MaskAttributes(outputEntry.Attributes);
        if (sourceAttributes == outputAttributes)
        {
            return;
        }

        issues.Add(new ValidationIssue(
            ValidationIssueType.AttributeMismatch,
            path,
            sourceEntry.Size,
            outputEntry.Size,
            null,
            null)
        {
            Detail = $"source 0x{sourceAttributes:X2}, output 0x{outputAttributes:X2}",
        });
    }

    private static void AddSectorLayoutOverlapIssues(
        ValidationSide side, string sideLabel, List<ValidationIssue> issues)
    {
        SectorLayout? layout = side.GetLayout();
        if (layout is null)
        {
            return;
        }

        List<FileSectorExtent> extents = layout.Entries
            .Where(static extent => extent.SectorCount > 0)
            .OrderBy(static extent => extent.StartSector)
            .ThenBy(static extent => extent.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (extents.Count < 2)
        {
            return;
        }

        FileSectorExtent previous = extents[0];
        long previousEnd = (long)previous.StartSector + previous.SectorCount;
        for (int i = 1; i < extents.Count; i++)
        {
            FileSectorExtent current = extents[i];
            if (current.StartSector < previousEnd)
            {
                long currentEnd = (long)current.StartSector + current.SectorCount;
                issues.Add(new ValidationIssue(
                    ValidationIssueType.SectorLayoutOverlap,
                    current.Path,
                    0,
                    0,
                    null,
                    null)
                {
                    Detail =
                        $"{sideLabel} extent '{previous.Path}' ({previous.StartSector}..{previousEnd - 1}) " +
                        $"overlaps '{current.Path}' ({current.StartSector}..{currentEnd - 1})",
                });
            }

            long currentEndForPrevious = (long)current.StartSector + current.SectorCount;
            if (currentEndForPrevious > previousEnd)
            {
                previous = current;
                previousEnd = currentEndForPrevious;
            }
        }
    }

    private static List<(long Start, long Count)> GetInternalGaps(SectorLayout layout)
    {
        List<(long Start, long Count)> gaps = [];
        if (layout.UsedRanges.Count == 0 || layout.FreeRanges.Count == 0)
        {
            return gaps;
        }

        long firstUsed = layout.UsedRanges[0].StartSector;
        long lastUsed = (long)layout.UsedRanges[^1].StartSector + layout.UsedRanges[^1].SectorCount;
        foreach (SectorRange free in layout.FreeRanges)
        {
            long start = Math.Max(free.StartSector, firstUsed);
            long end = Math.Min((long)free.StartSector + free.SectorCount, lastUsed);
            if (end > start)
            {
                gaps.Add((start, end - start));
            }
        }

        return gaps;
    }

    private static string FormatGaps(IReadOnlyList<(long Start, long Count)> gaps) =>
        gaps.Count == 0
            ? "none"
            : string.Join(", ", gaps.Select(static gap =>
                $"{gap.Start.ToString(CultureInfo.InvariantCulture)}+{gap.Count.ToString(CultureInfo.InvariantCulture)}"));

    /// <summary>
    /// Returns true when the output hash matches the source file after applying the
    /// deterministic <c>.xbe</c> media-enable patch that writes use while
    /// <see cref="Logger.MediaEnable"/> is enabled.
    /// </summary>
    private static bool IsExpectedMediaEnablePatch(
        ValidationSide sourceSide, string internalPath, byte[] outputHash)
    {
        if (!Logger.MediaEnable ||
            !internalPath.EndsWith(".xbe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        byte[]? expectedHash = sourceSide.ComputePatchedHash(internalPath);
        return expectedHash != null && expectedHash.AsSpan().SequenceEqual(outputHash);
    }

    /// <summary>True for a <c>.zar</c> path (an archive, not a sector image).</summary>
    private static bool IsZarPath(string path) =>
        path.EndsWith(".zar", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Recursively collects entries from a directory within an XISO image.
    /// </summary>
    private static void CollectEntries(string isoPath, string currentPath, List<FileTreeEntry> entries,
        // Threaded recursion-depth bound (#16 hardening); kept explicit by design.
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
        int depth = 0, bool removeSystemUpdate = false)
    {
        // Hardening (#16): bound subdirectory descent - a corrupt subdir cycle
        // previously recursed until the stack overflowed.
        if (depth > Constants.MaxTocDepth)
        {
            throw new XisoFormatException(
                $"invalid TOC entry at '{currentPath}': maximum directory depth {Constants.MaxTocDepth} exceeded (possible directory cycle).");
        }

        IReadOnlyList<EntryInfo> dirEntries = XisoReader.ListDirectory(isoPath, currentPath);

        foreach (EntryInfo entry in dirEntries)
        {
            if (removeSystemUpdate && entry.IsDirectory &&
                string.Equals(entry.Name, "$SystemUpdate", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string fullPath = currentPath.TrimEnd('/') + "/" + entry.Name;

            if (entry.IsDirectory)
            {
                entries.Add(new FileTreeEntry(fullPath, 0, true, entry.Attributes));
                CollectEntries(isoPath, fullPath, entries, depth + 1, removeSystemUpdate);
            }
            else
            {
                entries.Add(new FileTreeEntry(fullPath, entry.FileSize, false, entry.Attributes));
            }
        }
    }

    // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
    private static void CollectEntries(Stream imageStream, string imageName, string currentPath,
        List<FileTreeEntry> entries, int? skipSectors = null, bool removeSystemUpdate = false, int depth = 0)
    {
        if (depth > Constants.MaxTocDepth)
        {
            throw new XisoFormatException(
                $"invalid TOC entry at '{currentPath}': maximum directory depth {Constants.MaxTocDepth} exceeded (possible directory cycle).");
        }

        IReadOnlyList<EntryInfo> dirEntries =
            XisoReader.ListDirectory(imageStream, imageName, currentPath, skipSectors);
        foreach (EntryInfo entry in dirEntries)
        {
            if (removeSystemUpdate && entry.IsDirectory &&
                string.Equals(entry.Name, "$SystemUpdate", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string fullPath = currentPath.TrimEnd('/') + "/" + entry.Name;
            if (entry.IsDirectory)
            {
                entries.Add(new FileTreeEntry(fullPath, 0, true, entry.Attributes));
                CollectEntries(imageStream, imageName, fullPath, entries, skipSectors, removeSystemUpdate, depth + 1);
            }
            else
            {
                entries.Add(new FileTreeEntry(fullPath, entry.FileSize, false, entry.Attributes));
            }
        }
    }

    private static byte[]? ComputeStreamFileHashWithMediaEnablePatch(Stream imageStream, string imageName,
        string internalPath, int? skipSectors = null)
    {
        EntryInfo? entry = XisoReader.GetEntryInfo(imageStream, imageName, internalPath, skipSectors);
        if (entry is null || entry.IsDirectory)
            return null;
        if (entry.FileSize == 0)
            return MediaEnableHasher.ComputeHash(HashAlgorithmName.SHA256, 0, static (_, _, _) => 0);

        VolumeInfo volume = XisoReader.GetVolumeInfo(imageStream, imageName, skipSectors);
        if (!volume.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {imageName}");
        imageStream.Seek(((long)entry.StartSector * Constants.SectorSize) + volume.DiscLseek, SeekOrigin.Begin);
        return MediaEnableHasher.ComputeHash(HashAlgorithmName.SHA256, entry.FileSize,
            (buffer, offset, count) => imageStream.Read(buffer, offset, count));
    }

    private static bool IsSystemUpdatePath(string path) =>
        path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Any(static segment => string.Equals(segment, "$SystemUpdate", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Logs the validation result to the console using the [VALIDATE] prefix.
    /// </summary>
    /// <param name="result">The validation result to display.</param>
    /// <param name="sourcePath">Path to the source (for display).</param>
    /// <param name="outputPath">Path to the output (for display).</param>
    /// <param name="checksumsVerified">
    /// Whether SHA-256 checksums were compared (the <c>verifyChecksums</c> argument
    /// of <see cref="ValidateConversion(string,string,bool,XisoLogOptions?)"/>). Without it a clean result reports
    /// <c>SKIPPED</c>, not <c>MATCH</c>.
    /// </param>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static void LogResult(
        ValidationResult result, string sourcePath, string outputPath, bool checksumsVerified = false,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        string sourceName = Path.GetFileName(sourcePath);
        string outputName = Path.GetFileName(outputPath);

        Logger.Log(
            $"[VALIDATE] Source: {sourceName} ({result.SourceFileCount} files, {result.SourceTotalBytes:N0} bytes)\n");
        Logger.Log(
            $"[VALIDATE] Output: {outputName} ({result.OutputFileCount} files, {result.OutputTotalBytes:N0} bytes)\n");

        // File count
        if (result.SourceFileCount == result.OutputFileCount)
        {
            Logger.Log("[VALIDATE] File count: MATCH\n");
        }
        else
        {
            Logger.Log(
                $"[VALIDATE] File count: MISMATCH — source: {result.SourceFileCount}, output: {result.OutputFileCount}\n");
        }

        // File paths
        List<ValidationIssue> pathIssues = result.Issues.Where(static i =>
            i.Type is ValidationIssueType.MissingInOutput or ValidationIssueType.ExtraInOutput).ToList();
        if (pathIssues.Count == 0)
            Logger.Log("[VALIDATE] File paths: MATCH\n");
        else
            Logger.Log($"[VALIDATE] File paths: MISMATCH — {pathIssues.Count} path difference(s)\n");

        // File sizes
        List<ValidationIssue> sizeIssues =
            result.Issues.Where(static i => i.Type == ValidationIssueType.SizeMismatch).ToList();
        if (sizeIssues.Count == 0)
            Logger.Log("[VALIDATE] File sizes: MATCH\n");
        else
            Logger.Log($"[VALIDATE] File sizes: MISMATCH — {sizeIssues.Count} size difference(s)\n");

        // Checksums
        List<ValidationIssue> checksumIssues =
            result.Issues.Where(static i => i.Type == ValidationIssueType.ChecksumMismatch).ToList();
        // Checksums are only compared for files present on both sides with equal
        // sizes; a missing/extra/size-mismatched file was never compared, so
        // reporting MATCH there is wrong (Todo #52).
        bool allFilesCompared = checksumsVerified &&
                                !result.Issues.Any(static i => i.Type is ValidationIssueType.MissingInOutput
                                    or ValidationIssueType.ExtraInOutput or ValidationIssueType.SizeMismatch);
        if (checksumIssues.Count > 0)
        {
            Logger.Log($"[VALIDATE] Checksums: FAIL — {checksumIssues.Count} checksum difference(s) (SHA-256)\n");
        }
        else if (!allFilesCompared || result.SourceFileCount == 0)
        {
            Logger.Log("[VALIDATE] Checksums: SKIPPED\n");
        }
        else
        {
            Logger.Log("[VALIDATE] Checksums: MATCH (SHA-256 verified)\n");
        }

        // Policy checks (only shown when a policy issue was found so the default
        // tree-only validation output stays unchanged).
        List<ValidationIssue> attributeIssues = result.Issues.Where(static i =>
            i.Type is ValidationIssueType.AttributeMismatch or ValidationIssueType.NonDeterministicAttribute).ToList();
        List<ValidationIssue> timestampIssues = result.Issues
            .Where(static i => i.Type == ValidationIssueType.VolumeTimestampMismatch).ToList();
        List<ValidationIssue> layoutIssues = result.Issues.Where(static i =>
            i.Type is ValidationIssueType.SectorLayoutOverlap or ValidationIssueType.SectorLayoutGapMismatch).ToList();
        if (attributeIssues.Count > 0)
            Logger.Log($"[VALIDATE] Attributes: MISMATCH — {attributeIssues.Count} difference(s)\n");
        if (timestampIssues.Count > 0)
            Logger.Log($"[VALIDATE] Volume timestamp: MISMATCH — {timestampIssues.Count} difference(s)\n");
        if (layoutIssues.Count > 0)
            Logger.Log($"[VALIDATE] Sector layout: MISMATCH — {layoutIssues.Count} issue(s)\n");

        // Detailed issues
        foreach (ValidationIssue issue in result.Issues)
        {
            switch (issue.Type)
            {
                case ValidationIssueType.MissingInOutput:
                    Logger.LogErr($"[VALIDATE] MISSING: {issue.Path} (expected {issue.SourceSize:N0} bytes)\n");
                    break;
                case ValidationIssueType.ExtraInOutput:
                    Logger.LogErr($"[VALIDATE] EXTRA: {issue.Path} ({issue.OutputSize:N0} bytes)\n");
                    break;
                case ValidationIssueType.SizeMismatch:
                    Logger.LogErr(
                        $"[VALIDATE] SIZE MISMATCH: {issue.Path} — source: {issue.SourceSize:N0}, output: {issue.OutputSize:N0}\n");
                    break;
                case ValidationIssueType.ChecksumMismatch:
                    string srcHex = issue.SourceHash != null
                        ? Convert.ToHexString(issue.SourceHash).ToLowerInvariant()
                        : "?";
                    string outHex = issue.OutputHash != null
                        ? Convert.ToHexString(issue.OutputHash).ToLowerInvariant()
                        : "?";
                    Logger.LogErr(
                        $"[VALIDATE] CHECKSUM FAIL: {issue.Path} — source: {srcHex}..., output: {outHex}...\n");
                    break;
                case ValidationIssueType.AttributeMismatch:
                    Logger.LogErr(
                        $"[VALIDATE] ATTRIBUTE MISMATCH: {issue.Path} — {issue.Detail ?? "attributes differ"}\n");
                    break;
                case ValidationIssueType.NonDeterministicAttribute:
                    Logger.LogErr(
                        $"[VALIDATE] NON-DETERMINISTIC ATTRIBUTE: {issue.Path} — {issue.Detail ?? "non-canonical attributes"}\n");
                    break;
                case ValidationIssueType.VolumeTimestampMismatch:
                    Logger.LogErr(
                        $"[VALIDATE] VOLUME TIMESTAMP MISMATCH: {issue.Path} — {issue.Detail ?? "timestamps differ"}\n");
                    break;
                case ValidationIssueType.SectorLayoutOverlap:
                    Logger.LogErr(
                        $"[VALIDATE] SECTOR LAYOUT OVERLAP: {issue.Path} — {issue.Detail ?? "overlapping extents"}\n");
                    break;
                case ValidationIssueType.SectorLayoutGapMismatch:
                    Logger.LogErr(
                        $"[VALIDATE] SECTOR LAYOUT GAPS: {issue.Path} — {issue.Detail ?? "gap layout differs"}\n");
                    break;
            }
        }

        // Final result
        if (result.Passed)
            Logger.Log("[VALIDATE] RESULT: PASS — All files validated successfully\n");
        else
            Logger.LogErr($"[VALIDATE] RESULT: FAIL — {result.Issues.Count} issue(s) found\n");
    }

    /// <summary>
    /// Writes a validation report to a file in JSON format.
    /// </summary>
    /// <param name="result">The validation result.</param>
    /// <param name="sourcePath">Path to the source.</param>
    /// <param name="outputPath">Path to the output.</param>
    /// <param name="reportPath">Path to write the JSON report.</param>
    public static void WriteReport(
        ValidationResult result,
        string sourcePath,
        string outputPath,
        string reportPath)
    {
        ValidationReport report = new(
            new ValidationReportSide(sourcePath, result.SourceFileCount, result.SourceDirCount,
                result.SourceTotalBytes),
            new ValidationReportSide(outputPath, result.OutputFileCount, result.OutputDirCount,
                result.OutputTotalBytes),
            result.Passed,
            result.Issues.Count,
            result.Issues.Select(static i => new ValidationReportIssue(
                i.Type.ToString(),
                i.Path,
                i.SourceSize,
                i.OutputSize,
                Hex(i.SourceHash),
                Hex(i.OutputHash),
                i.Detail)).ToList());

        ValidationReportJsonContext context = new(new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        });
        string json = JsonSerializer.Serialize(report, context.ValidationReport);
        File.WriteAllText(reportPath, json, Encoding.UTF8);
        return;

        static string? Hex(byte[]? hash)
        {
            return hash != null ? Convert.ToHexString(hash).ToLowerInvariant() : null;
        }
    }

    /// <summary>
    /// One comparable side of a validation: an image/container/archive/STFS tree or
    /// a host directory tree, with lazy SHA-256 hashing.
    /// </summary>
    private sealed class ValidationSide
    {
        private readonly Func<string, byte[]?> _computeHash;
        private readonly Func<string, byte[]?> _computePatchedHash;
        private readonly Func<VolumeInfo?>? _getVolume;
        private readonly Func<SectorLayout?>? _getLayout;
        private bool _volumeLoaded;
        private bool _layoutLoaded;
        private VolumeInfo? _volume;
        private SectorLayout? _layout;

        private ValidationSide(List<FileTreeEntry> entries,
            Func<string, byte[]?> computeHash,
            Func<string, byte[]?> computePatchedHash,
            Func<VolumeInfo?>? getVolume = null,
            Func<SectorLayout?>? getLayout = null)
        {
            Entries = entries;
            _computeHash = computeHash;
            _computePatchedHash = computePatchedHash;
            _getVolume = getVolume;
            _getLayout = getLayout;
        }

        internal List<FileTreeEntry> Entries { get; }

        internal byte[]? ComputeHash(string internalPath) => _computeHash(internalPath);

        internal byte[]? ComputePatchedHash(string internalPath) => _computePatchedHash(internalPath);

        internal VolumeInfo? GetVolume()
        {
            if (!_volumeLoaded)
            {
                _volumeLoaded = true;
                _volume = _getVolume?.Invoke();
            }

            return _volume;
        }

        internal SectorLayout? GetLayout()
        {
            if (!_layoutLoaded)
            {
                _layoutLoaded = true;
                _layout = _getLayout?.Invoke();
            }

            return _layout;
        }

        internal static ValidationSide OpenStream(Stream imageStream, string imageName,
            XisoValidationOptions options, int? skipSectors)
        {
            List<FileTreeEntry> entries = [];
            CollectEntries(imageStream, imageName, "/", entries, skipSectors, options.RemoveSystemUpdate);
            return new ValidationSide(
                entries,
                path => XisoReader.ComputeFileHash(imageStream, imageName, path, HashAlgorithmName.SHA256,
                    skipSectors),
                path => ComputeStreamFileHashWithMediaEnablePatch(imageStream, imageName, path, skipSectors),
                () => XisoReader.GetVolumeInfo(imageStream, imageName, skipSectors),
                () => XisoReader.GetSectorLayout(imageStream, imageName, skipSectors));
        }

        internal static ValidationSide Open(string path, XisoValidationOptions options, bool isSource)
        {
            int? skipSectors = isSource ? options.SkipSectors : options.OutputSkipSectors;
            if (Directory.Exists(path))
            {
                // A GOD .data directory is a container, not a host source folder.
                if (XisoImageSource.TryDetect(path, out XisoImageSourceInfo? info) &&
                    info is not null && info.Format == XisoImageFormat.God)
                {
                    return CreateImageSide(path, options, skipSectors);
                }

                return CreateDirectorySide(path, options, isSource);
            }

            if (StfsSharp.StfsPackage.IsStfsPackage(path))
            {
                return CreateStfsSide(path, options);
            }

            if (IsZarPath(path))
            {
                return CreateZarSide(path, options);
            }

            return CreateImageSide(path, options, skipSectors);
        }

        private static ValidationSide CreateImageSide(string isoPath, XisoValidationOptions options,
            int? skipSectors)
        {
            List<FileTreeEntry> entries = [];
            if (skipSectors.HasValue)
            {
                using (Stream stream = XisoImageSource.OpenRead(isoPath))
                {
                    CollectEntries(stream, isoPath, "/", entries, skipSectors, options.RemoveSystemUpdate);
                }

                return new ValidationSide(
                    entries,
                    path =>
                    {
                        using Stream stream = XisoImageSource.OpenRead(isoPath);
                        return XisoReader.ComputeFileHash(stream, isoPath, path, HashAlgorithmName.SHA256,
                            skipSectors);
                    },
                    path =>
                    {
                        using Stream stream = XisoImageSource.OpenRead(isoPath);
                        return ComputeStreamFileHashWithMediaEnablePatch(stream, isoPath, path, skipSectors);
                    },
                    () => XisoReader.GetVolumeInfo(isoPath, skipSectors),
                    () => XisoReader.GetSectorLayout(isoPath, skipSectors));
            }

            CollectEntries(isoPath, "/", entries, removeSystemUpdate: options.RemoveSystemUpdate);
            return new ValidationSide(
                entries,
                path => XisoReader.ComputeFileHash(isoPath, path, HashAlgorithmName.SHA256),
                path => XisoReader.ComputeFileHashWithMediaEnablePatch(isoPath, path, HashAlgorithmName.SHA256),
                () => XisoReader.GetVolumeInfo(isoPath),
                () => XisoReader.GetSectorLayout(isoPath));
        }

        private static ValidationSide CreateZarSide(string zarPath, XisoValidationOptions options)
        {
            List<FileTreeEntry> entries = [];
            foreach (ZarEntry entry in XisoZarchive.ListZar(zarPath))
            {
                if (options.RemoveSystemUpdate && IsSystemUpdatePath(entry.Path))
                    continue;
                entries.Add(new FileTreeEntry(entry.Path, (long)entry.Size, entry.IsDirectory,
                    entry.IsDirectory ? Constants.AttributeDir : Constants.AttributeArc));
            }

            return new ValidationSide(
                entries,
                path => XisoZarchive.ComputeFileHash(zarPath, path, HashAlgorithmName.SHA256),
                path => XisoZarchive.ComputeFileHashWithMediaEnablePatch(zarPath, path, HashAlgorithmName.SHA256));
        }

        private static ValidationSide CreateStfsSide(string packagePath, XisoValidationOptions options)
        {
            List<FileTreeEntry> entries = [];
            using (StfsSharp.StfsPackage package = StfsSharp.StfsFile.OpenPackage(packagePath))
            {
                foreach (StfsSharp.Models.StfsEntry entry in package.Entries)
                {
                    if (options.RemoveSystemUpdate && IsSystemUpdatePath(entry.Path))
                        continue;
                    string path = "/" + entry.Path.TrimStart('/');
                    entries.Add(new FileTreeEntry(path, entry.IsDirectory ? 0 : entry.Size, entry.IsDirectory,
                        entry.IsDirectory ? Constants.AttributeDir : Constants.AttributeArc));
                }
            }

            return new ValidationSide(
                entries,
                path => ComputeStfsFileHash(packagePath, path, patched: false),
                path => ComputeStfsFileHash(packagePath, path, patched: true));
        }

        private static ValidationSide CreateDirectorySide(
            string rootDirectory, XisoValidationOptions options, bool isSource)
        {
            if (isSource && options.RemapRules is not null)
            {
                return CreateRemappedDirectorySide(rootDirectory, options);
            }

            (List<FileTreeEntry> entries, Dictionary<string, string> hostPaths) = CollectDirectoryTree(
                rootDirectory, options.ExcludePatterns, options.RemoveSystemUpdate, options.SymlinkMode);

            return new ValidationSide(
                entries,
                path => hostPaths.TryGetValue(path, out string? hostPath) ? HashHostFile(hostPath) : null,
                path => hostPaths.TryGetValue(path, out string? hostPath)
                    ? HashHostFileWithMediaEnablePatch(hostPath)
                    : null);
        }

        private static ValidationSide CreateRemappedDirectorySide(
            string sourceDirectory, XisoValidationOptions options)
        {
            IReadOnlyList<(string HostPath, string ImagePath)> mappings =
                RemapFilesystem.DryRunRemap(sourceDirectory, options.RemapRules!, options.SymlinkMode);
            Dictionary<string, FileTreeEntry> entries = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> hostPaths = new(StringComparer.OrdinalIgnoreCase);

            foreach ((string hostVirtual, string imagePath) in mappings)
            {
                string imageFullPath = NormalizeValidatorPath(imagePath);
                if (imageFullPath.Length == 0)
                {
                    continue; // root itself is not an entry
                }

                string hostRelative = hostVirtual.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                string hostFullPath = Path.Combine(sourceDirectory, hostRelative);
                bool isDirectory = Directory.Exists(hostFullPath);
                bool isFile = !isDirectory && File.Exists(hostFullPath);
                if (!isDirectory && !isFile)
                {
                    continue;
                }

                EnsureParentDirectories(entries, imageFullPath);

                FileTreeEntry entry;
                if (isDirectory)
                {
                    entry = new FileTreeEntry(imageFullPath, 0, true, Constants.AttributeDir);
                }
                else
                {
                    long size = XisoWriter.PackedFileLength(new FileInfo(hostFullPath));
                    entry = new FileTreeEntry(imageFullPath, size, false, Constants.AttributeArc);
                }

                if (entries.TryGetValue(imageFullPath, out FileTreeEntry? existing))
                {
                    if (existing.IsDirectory && entry.IsDirectory)
                    {
                        continue;
                    }

                    throw new InvalidDataException(
                        $"Remapped image path '{imageFullPath}' conflicts with another entry.");
                }

                entries[imageFullPath] = entry;
                if (isFile)
                {
                    hostPaths[imageFullPath] = hostFullPath;
                }
            }

            List<FileTreeEntry> ordered = [.. entries.Values];
            ordered.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));
            return new ValidationSide(
                ordered,
                path => hostPaths.TryGetValue(path, out string? hostPath) ? HashHostFile(hostPath) : null,
                path => hostPaths.TryGetValue(path, out string? hostPath)
                    ? HashHostFileWithMediaEnablePatch(hostPath)
                    : null);
        }
    }

    private static string NormalizeValidatorPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        string trimmed = path.Replace('\\', '/').Trim('/');
        return trimmed.Length == 0 ? string.Empty : "/" + trimmed;
    }

    private static void EnsureParentDirectories(Dictionary<string, FileTreeEntry> entries, string imageFullPath)
    {
        int slash = imageFullPath.LastIndexOf('/');
        while (slash > 0)
        {
            string parent = imageFullPath[..slash];
            if (entries.TryGetValue(parent, out FileTreeEntry? existing))
            {
                if (!existing.IsDirectory)
                {
                    throw new InvalidDataException(
                        $"Remapped image path '{parent}' is both a file and a directory.");
                }
            }
            else
            {
                entries[parent] = new FileTreeEntry(parent, 0, true, Constants.AttributeDir);
            }

            slash = parent.LastIndexOf('/');
        }
    }

    private static (List<FileTreeEntry> Entries, Dictionary<string, string> HostPaths) CollectDirectoryTree(
        string rootDirectory,
        IReadOnlyList<string>? excludePatterns,
        bool removeSystemUpdate,
        SymlinkMode symlinkMode)
    {
        List<string>? effectivePatterns = BuildEffectiveExcludePatterns(excludePatterns, removeSystemUpdate);
        GlobMatcher? matcher = effectivePatterns is { Count: > 0 } ? new GlobMatcher(effectivePatterns) : null;
        Dictionary<string, FileTreeEntry> entries = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> hostPaths = new(StringComparer.OrdinalIgnoreCase);
        Walk(rootDirectory, string.Empty, string.Empty, matcher, symlinkMode, entries, hostPaths);

        List<FileTreeEntry> ordered = [.. entries.Values];
        ordered.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));
        return (ordered, hostPaths);

        static void Walk(
            string directoryPath,
            string relativeDirectory,
            string imageDirectory,
            GlobMatcher? matcher,
            SymlinkMode symlinkMode,
            Dictionary<string, FileTreeEntry> entries,
            Dictionary<string, string> hostPaths)
        {
            string[] children = Directory.GetFileSystemEntries(directoryPath);
            Array.Sort(children, StringComparer.Ordinal);

            foreach (string entryPath in children)
            {
                string name = Path.GetFileName(entryPath);
                if (name is "." or "..")
                {
                    continue;
                }

                string relativePath = relativeDirectory.Length == 0 ? name : relativeDirectory + "/" + name;
                if (matcher?.IsMatch(relativePath) == true)
                {
                    continue;
                }

                FileAttributes attributes = File.GetAttributes(entryPath);
                bool isDirectory = (attributes & FileAttributes.Directory) != FileAttributes.None;
                bool isLink = (attributes & FileAttributes.ReparsePoint) != FileAttributes.None;
                if (isDirectory && isLink)
                {
                    if (symlinkMode == SymlinkMode.Reject)
                    {
                        throw new InvalidDataException(
                            $"Cannot validate directory link '{relativePath}': symlink mode is reject.");
                    }

                    continue;
                }

                string imagePath = imageDirectory.Length == 0 ? "/" + name : imageDirectory + "/" + name;
                if (isDirectory)
                {
                    AddDirectoryEntry(entries, imagePath);
                    Walk(entryPath, relativePath, imagePath, matcher, symlinkMode, entries, hostPaths);
                    continue;
                }

                if (isLink)
                {
                    if (symlinkMode == SymlinkMode.Reject)
                    {
                        throw new InvalidDataException(
                            $"Cannot validate file link '{relativePath}': symlink mode is reject.");
                    }

                    if (symlinkMode == SymlinkMode.Skip)
                    {
                        continue;
                    }
                }

                long size = XisoWriter.PackedFileLength(new FileInfo(entryPath));
                if (!entries.TryAdd(imagePath,
                        new FileTreeEntry(imagePath, size, false, Constants.AttributeArc)))
                {
                    throw new InvalidDataException(
                        $"Cannot validate '{imagePath}': a case-insensitive duplicate entry already exists.");
                }

                hostPaths[imagePath] = entryPath;
            }
        }

        static void AddDirectoryEntry(Dictionary<string, FileTreeEntry> entries, string imagePath)
        {
            if (entries.TryGetValue(imagePath, out FileTreeEntry? existing))
            {
                if (!existing.IsDirectory)
                {
                    throw new InvalidDataException(
                        $"Cannot validate '{imagePath}': a file and directory share a case-insensitive name.");
                }

                return;
            }

            entries[imagePath] = new FileTreeEntry(imagePath, 0, true, Constants.AttributeDir);
        }
    }

    private static List<string>? BuildEffectiveExcludePatterns(
        IReadOnlyList<string>? excludePatterns, bool removeSystemUpdate)
    {
        if (removeSystemUpdate)
        {
            List<string> patterns = ["**/$SystemUpdate/**"];
            if (excludePatterns != null)
            {
                patterns.AddRange(excludePatterns);
            }

            return patterns;
        }

        return excludePatterns is { Count: > 0 } ? [.. excludePatterns] : null;
    }

    private static byte[] HashHostFile(string hostPath)
    {
        using FileStream stream = new(hostPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        return SHA256.HashData(stream);
    }

    private static byte[] HashHostFileWithMediaEnablePatch(string hostPath)
    {
        long length = XisoWriter.PackedFileLength(new FileInfo(hostPath));
        using FileStream stream = new(hostPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        // ReSharper disable once AccessToDisposedClosure — read runs synchronously inside ComputeHash.
        return MediaEnableHasher.ComputeHash(HashAlgorithmName.SHA256, length,
            (buffer, offset, count) => stream.Read(buffer, offset, count));
    }

    private static byte[]? ComputeStfsFileHash(string packagePath, string internalPath, bool patched)
    {
        using StfsSharp.StfsPackage package = StfsSharp.StfsFile.OpenPackage(packagePath);
        StfsSharp.Models.StfsEntry? entry = package.Find(internalPath);
        if (entry is null)
        {
            return null;
        }

        if (entry.IsDirectory)
        {
            throw new InvalidDataException($"Cannot hash a directory: {internalPath}");
        }

        if (!patched)
        {
            using SHA256 hasher = SHA256.Create();
            package.ReadFileChunks(entry, hasher,
                static (state, buffer, offset, count) => state.TransformBlock(buffer, offset, count, null, 0));
            hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return hasher.Hash ?? Array.Empty<byte>();
        }

        using MediaEnableHashStream sink = new(HashAlgorithmName.SHA256);
        package.CopyTo(entry, sink);
        return sink.Finish();
    }
}
