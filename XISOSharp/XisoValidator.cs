using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// Provides post-conversion validation comparing source and output XISO images.
/// Supports file count, path, size, and optional SHA-256 checksum verification.
/// </summary>
public static class XisoValidator
{
    /// <summary>
    /// Validates a conversion by comparing the file trees of two images.
    /// Works for both Redump→XISO and rewrite (−r) conversions, and accepts a
    /// ZArchive (<c>.zar</c>) on either side so an ISO↔ZAR conversion can be
    /// verified without extracting first.
    /// </summary>
    /// <param name="sourcePath">Path to the source image (ISO, CISO/CCI, split set, or <c>.zar</c>).</param>
    /// <param name="outputPath">Path to the output image (ISO, CISO/CCI, split set, or <c>.zar</c>).</param>
    /// <param name="verifyChecksums">If <c>true</c>, also verify SHA-256 checksums for each file.</param>
    /// <returns>A <see cref="ValidationResult"/> describing the outcome.</returns>
    /// <remarks>
    /// When <see cref="Logger.MediaEnable"/> is <c>true</c>, an output <c>.xbe</c> whose only
    /// difference from the source is the library's deterministic media-enable patch is accepted.
    /// </remarks>
    public static ValidationResult ValidateConversion(
        string sourcePath,
        string outputPath,
        bool verifyChecksums = false)
    {
        List<FileTreeEntry> sourceTree = CollectFileTree(sourcePath);
        List<FileTreeEntry> outputTree = CollectFileTree(outputPath);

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
            else if (verifyChecksums && srcEntry.Size > 0)
            {
                byte[]? srcHash = ComputeFileHash(sourcePath, path);
                byte[]? outHash = ComputeFileHash(outputPath, path);

                if (srcHash != null && outHash != null && !srcHash.AsSpan().SequenceEqual(outHash) &&
                    !IsExpectedMediaEnablePatch(sourcePath, path, outHash))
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

    /// <summary>
    /// Collects a flat list of all file and directory entries from an image
    /// (ISO, compressed container, split set, or ZArchive).
    /// </summary>
    /// <param name="isoPath">Path to the image.</param>
    /// <returns>List of <see cref="FileTreeEntry"/> for all entries in the image.</returns>
    private static List<FileTreeEntry> CollectFileTree(string isoPath)
    {
        if (IsZarPath(isoPath))
        {
            List<FileTreeEntry> zarEntries = new();
            foreach (ZarEntry entry in XisoZarchive.ListZar(isoPath))
            {
                zarEntries.Add(new FileTreeEntry(entry.Path, (long)entry.Size, entry.IsDirectory));
            }

            return zarEntries;
        }

        List<FileTreeEntry> entries = new();
        CollectEntries(isoPath, "/", entries);
        return entries;
    }

    /// <summary>True for a <c>.zar</c> path (an archive, not a sector image).</summary>
    private static bool IsZarPath(string path) =>
        path.EndsWith(".zar", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// SHA-256 of one file in an image, dispatching to the ZArchive reader for
    /// <c>.zar</c> sources and to <see cref="XisoReader.ComputeFileHash(string,string,HashAlgorithmName)"/>
    /// for sector images.
    /// </summary>
    private static byte[]? ComputeFileHash(string imagePath, string internalPath) =>
        IsZarPath(imagePath)
            ? XisoZarchive.ComputeFileHash(imagePath, internalPath, HashAlgorithmName.SHA256)
            : XisoReader.ComputeFileHash(imagePath, internalPath, HashAlgorithmName.SHA256);

    /// <summary>
    /// Returns true when the output hash matches the source file after applying the
    /// deterministic <c>.xbe</c> media-enable patch that writes use while
    /// <see cref="Logger.MediaEnable"/> is enabled.
    /// </summary>
    private static bool IsExpectedMediaEnablePatch(string sourcePath, string internalPath, byte[] outputHash)
    {
        if (!Logger.MediaEnable ||
            !internalPath.EndsWith(".xbe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        byte[]? expectedHash = IsZarPath(sourcePath)
            ? XisoZarchive.ComputeFileHashWithMediaEnablePatch(sourcePath, internalPath,
                HashAlgorithmName.SHA256)
            : XisoReader.ComputeFileHashWithMediaEnablePatch(sourcePath, internalPath,
                HashAlgorithmName.SHA256);
        return expectedHash != null && expectedHash.AsSpan().SequenceEqual(outputHash);
    }

    /// <summary>
    /// Recursively collects entries from a directory within an XISO image.
    /// </summary>
    private static void CollectEntries(string isoPath, string currentPath, List<FileTreeEntry> entries,
        // Threaded recursion-depth bound (#16 hardening); kept explicit by design.
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
        int depth = 0)
    {
        // Hardening (#16): bound subdirectory descent — a corrupt subdir cycle
        // previously recursed until the stack overflowed.
        if (depth > Constants.MaxTocDepth)
        {
            throw new XisoFormatException(
                $"invalid TOC entry at '{currentPath}': maximum directory depth {Constants.MaxTocDepth} exceeded (possible directory cycle).");
        }

        IReadOnlyList<EntryInfo> dirEntries = XisoReader.ListDirectory(isoPath, currentPath);

        foreach (EntryInfo entry in dirEntries)
        {
            string fullPath = currentPath.TrimEnd('/') + "/" + entry.Name;

            if (entry.IsDirectory)
            {
                entries.Add(new FileTreeEntry(fullPath, 0, true));
                CollectEntries(isoPath, fullPath, entries, depth + 1);
            }
            else
            {
                entries.Add(new FileTreeEntry(fullPath, entry.FileSize, false));
            }
        }
    }

    /// <summary>
    /// Logs the validation result to the console using the [VALIDATE] prefix.
    /// </summary>
    /// <param name="result">The validation result to display.</param>
    /// <param name="sourcePath">Path to the source ISO (for display).</param>
    /// <param name="outputPath">Path to the output ISO (for display).</param>
    /// <param name="checksumsVerified">
    /// Whether SHA-256 checksums were compared (the <c>verifyChecksums</c> argument
    /// of <see cref="ValidateConversion"/>). Without it a clean result reports
    /// <c>SKIPPED</c>, not <c>MATCH</c>.
    /// </param>
    public static void LogResult(
        ValidationResult result, string sourcePath, string outputPath, bool checksumsVerified = false)
    {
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
            Logger.Log("[VALIDATE] Checksums: MATCH\n");
        }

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
    /// <param name="sourcePath">Path to the source ISO.</param>
    /// <param name="outputPath">Path to the output ISO.</param>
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
                Hex(i.OutputHash))).ToList());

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
}
