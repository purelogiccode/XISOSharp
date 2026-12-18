using System.Buffers.Binary;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// Salvage rebuild for class-T/S corruption (TODO #26, Phase 2).
/// A bounded walk reusing the <c>-V</c> auditor's hardening limits
/// (<see cref="Constants.MaxTocDepth"/>, per-table entry cap, cycle tracking)
/// copies every entry reachable without tripping a truncation or structural
/// gate into a staging directory, then repacks it through the
/// <c>XisoWriter.CreateXiso</c> pipeline into a fresh plain
/// <c>.iso</c>. The source image is only ever read — never written, so no
/// backup is needed and CISO/CCI input is allowed (reads go through the
/// decompressed view).
/// Class-C quirks do not block salvage: reserved attribute bits are masked
/// (readers already mask) and path separators in names are sanitized to
/// <c>_</c>, mirroring the in-place repair. Anything that cannot be carried
/// is reported in <see cref="SalvageResult.Skipped"/>: unreadable entries,
/// orphaned right-link tails, and separator-collision (or otherwise
/// host-unusable) names. The rebuilt image is re-audited; a salvage that
/// still fails is reported, not hidden.
/// </summary>
public static class XisoSalvager
{
    private const int CopyBufferSize = 65536;

    /// <summary>
    /// Derives the default salvage output path: the source's directory plus
    /// the source stem with a <c>.salvaged.iso</c> suffix
    /// (<c>game.iso</c>/<c>game.cso</c>/<c>game.2.cci</c> →
    /// <c>game.salvaged.iso</c>).
    /// </summary>
    /// <param name="sourcePath">Path of the image being salvaged.</param>
    /// <returns>The default output path (the file is not created).</returns>
    /// <exception cref="ArgumentException">The path is null or empty.</exception>
    public static string DefaultOutputPath(string sourcePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        string? dir = Path.GetDirectoryName(Path.GetFullPath(sourcePath));
        string file = Path.GetFileName(sourcePath);
        string stem = XisoImageSource.HasImageSuffix(file)
            ? XisoImageSource.StripImageSuffix(file)
            : Path.GetFileNameWithoutExtension(file);
        return Path.Combine(dir!, stem + ".salvaged.iso");
    }

    /// <summary>
    /// Rebuilds a readable image from a corrupt one: carries every entry the
    /// bounded walk can reach, repacks via <c>CreateXiso</c>, re-audits.
    /// An existing <paramref name="outputPath"/> is overwritten (callers
    /// surface the <c>OverwritePrompt</c> convention); the source is never
    /// modified.
    /// </summary>
    /// <param name="sourcePath">Path of the corrupt image (plain, CISO or CCI).</param>
    /// <param name="outputPath">
    /// Destination for the rebuilt plain <c>.iso</c>
    /// (<c>null</c> = <see cref="DefaultOutputPath"/>). A not-yet-existing
    /// parent directory is created.
    /// </param>
    /// <returns>Carried paths, dropped lines, output path, and re-audit issues.</returns>
    /// <exception cref="ArgumentException">A path is null or empty.</exception>
    /// <exception cref="FileNotFoundException">The source file does not exist.</exception>
    /// <exception cref="XisoFormatException">
    /// Not a valid XISO image, or the tree root itself is unreachable
    /// (class R: nothing to salvage with).
    /// </exception>
    /// <exception cref="IOException">Thrown on read/write errors.</exception>
    public static SalvageResult Salvage(string sourcePath, string? outputPath = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        if (outputPath != null)
            ArgumentException.ThrowIfNullOrEmpty(outputPath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException($"Input file not found: {sourcePath}");

        outputPath ??= DefaultOutputPath(sourcePath);
        string? outputDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(outputDir))
            Directory.CreateDirectory(outputDir);

        using Stream image = XisoReader.OpenImageStream(sourcePath);
        VolumeInfo volInfo = XisoReader.GetVolumeInfo(image, sourcePath);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {sourcePath}");

        string staging = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "xiso_salvage_" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            SalvageState state = new();
            if (volInfo is { RootDirSector: 0, RootDirSize: 0 })
            {
                // Empty volume: the audit passes by definition; repack the
                // empty staging so the output is a valid empty image.
            }
            else
            {
                long fileLength = image.Length;
                long rootDirStart = ((long)volInfo.RootDirSector * Constants.SectorSize) + volInfo.DiscLseek;
                if (rootDirStart < 0 || rootDirStart >= fileLength)
                {
                    throw new XisoFormatException(
                        $"Root directory sector {volInfo.RootDirSector} (offset {rootDirStart}) exceeds file length {fileLength}: no tree root to salvage from {sourcePath} (wrong file or decapitated image).");
                }

                SalvageWalk(image, rootDirStart, rootDirStart, volInfo.RootDirSize, "/", staging, fileLength,
                    volInfo.DiscLseek, new HashSet<long>(), state);
            }

            string isoName = Path.GetFileName(outputPath);
            int rc = XisoWriter.CreateXiso(staging, outputDir, null, null, out _, isoName, null);
            if (rc != 0)
                throw new IOException($"Repacking salvaged files into '{outputPath}' failed.");

            AuditResult reaudit = XisoReader.AuditXiso(outputPath);
            return new SalvageResult(state.Copied, state.Skipped, outputPath, reaudit.Issues);
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, true);
            }
            catch
            {
                // Best effort: a leftover staging dir never affects the result.
            }
        }
    }

    /// <summary>
    /// Mutable bookkeeping threaded through one salvage walk: the entries staged
    /// for the rebuilt image and the reasons other entries were dropped.
    /// </summary>
    private sealed class SalvageState
    {
        /// <summary>Image-root-relative paths staged so far (directories suffixed with <c>/</c>).</summary>
        internal List<string> Copied { get; } = [];

        /// <summary>Human-readable reasons entries were skipped during the walk.</summary>
        internal List<string> Skipped { get; } = [];

        /// <summary>Staged sanitized names per directory (sets compare case-insensitively).</summary>
        internal Dictionary<string, HashSet<string>> StagedNames { get; } = new(StringComparer.Ordinal);

        /// <summary>Original pre-sanitization names per directory, kept to classify separator collisions.</summary>
        internal Dictionary<string, HashSet<string>> StagedRawNames { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Walks the directory tables exactly like the auditor (same sentinels and
    /// hardening bounds), staging file bytes instead of recording issues. Any
    /// gate the auditor would trip ends that branch with a
    /// <see cref="SalvageState.Skipped"/> line — the closing re-audit of the
    /// rebuilt image is the authority on the output. Unlike the in-place
    /// repairer, pointers from records with reserved attribute bits ARE
    /// followed: reading through them speculatively cannot harm the
    /// read-only source, and every byte copied is bounds-checked first.
    /// </summary>
    private static void SalvageWalk(
        Stream image,
        long dirStart,
        long tableStart,
        long tableSize,
        string path,
        string stagingDir,
        long fileLength,
        long discLseek,
        HashSet<long> visited,
        SalvageState state,
        // Recursion-depth bound (#16 hardening); kept explicit by design.
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
        int depth = 0)
    {
        // Subdirectory nesting stays recursive and bounded; intra-table AVL
        // depth is walked with the explicit in-order stack below, so a
        // pathological left-skewed table is salvaged instead of being dropped
        // at MaxTocDepth (Phase 4 follow-up).
        if (depth > Constants.MaxTocDepth)
        {
            state.Skipped.Add(
                $"'{path}': maximum directory depth {Constants.MaxTocDepth} exceeded (subtree dropped).");
            return;
        }

        int entriesInTable = 0;
        Span<byte> shortBuf = stackalloc byte[2];
        Span<byte> intBuf = stackalloc byte[4];
        Span<byte> byteBuf = stackalloc byte[1];
        Span<byte> headerRest = stackalloc byte[12];

        List<SalvageEntry> pending = [];
        long? next = dirStart;

        while (true)
        {
            if (next is { } offset)
            {
                next = null;
                if (++entriesInTable > Constants.MaxTocEntriesPerTable)
                {
                    state.Skipped.Add(
                        $"'{path}': too many entries in one directory table (rest of table dropped).");
                    return;
                }

                if (offset < 0 || offset >= fileLength || offset >= tableStart + tableSize)
                {
                    state.Skipped.Add(
                        $"Directory offset {offset} ({path}) exceeds the directory table (table at {tableStart}, size {tableSize}) (dropped).");
                    return;
                }

                if (!visited.Add(offset))
                {
                    state.Skipped.Add(
                        $"Cycle detected: directory entry at offset {offset} ({path}) was already visited (branch dropped).");
                    return;
                }

                ushort lOffset;
                try
                {
                    image.Seek(offset, SeekOrigin.Begin);
                    ReadExact(image, shortBuf);
                    lOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);
                }
                catch (IOException)
                {
                    state.Skipped.Add($"'{path}': truncated entry header at offset {offset} (dropped).");
                    return;
                }

                if (lOffset == Constants.PadShort && offset == tableStart)
                    return;

                if (lOffset == Constants.EmptyDirectorySentinel && offset == tableStart)
                {
                    long peekPos = image.Position;
                    bool isAllZeros;
                    try
                    {
                        ReadExact(image, headerRest);
                        isAllZeros = true;
                        foreach (byte b in headerRest)
                        {
                            if (b != 0)
                            {
                                isAllZeros = false;
                                break;
                            }
                        }
                    }
                    catch (IOException)
                    {
                        isAllZeros = false;
                    }

                    image.Seek(peekPos, SeekOrigin.Begin);
                    if (isAllZeros)
                        return;
                }

                bool descendLeft = false;
                long leftSeek = 0;
                if (lOffset != 0 && lOffset != Constants.PadShort)
                {
                    leftSeek = tableStart + ((long)lOffset * Constants.DwordSize);
                    if (leftSeek < 0 || leftSeek >= fileLength || leftSeek >= tableStart + tableSize)
                    {
                        state.Skipped.Add(
                            $"Left child offset {lOffset} (seek {leftSeek}) exceeds the directory table in {path} (subtree dropped).");
                    }
                    else
                    {
                        descendLeft = true;
                    }
                }

                uint startSector;
                uint fileSize;
                string filename;
                byte rawAttributes;
                ushort rOffset;
                try
                {
                    image.Seek(offset + 2, SeekOrigin.Begin);
                    ReadExact(image, shortBuf);
                    rOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);

                    ReadExact(image, intBuf);
                    startSector = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);

                    ReadExact(image, intBuf);
                    fileSize = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);

                    ReadExact(image, byteBuf);
                    rawAttributes = byteBuf[0];

                    ReadExact(image, byteBuf);
                    byte filenameLength = byteBuf[0];

                    byte[] nameBuf = new byte[filenameLength];
                    ReadExact(image, nameBuf);
                    filename = Latin1Encoding.Instance.GetString(nameBuf);
                }
                catch (IOException)
                {
                    state.Skipped.Add($"'{path}': truncated entry header at offset {offset} (dropped).");
                    return;
                }

                SalvageEntry entry = new(rOffset, startSector, fileSize, rawAttributes, filename,
                    filename is "." or "..");

                if (descendLeft)
                {
                    // Stage the left subtree first (in-order); the entry itself is
                    // staged when the descent unwinds.
                    pending.Add(entry);
                    if (pending.Count > Constants.MaxTocStackFrames)
                    {
                        state.Skipped.Add(
                            $"'{path}': intra-table traversal stack exceeded {Constants.MaxTocStackFrames} frames (rest of table dropped).");
                        return;
                    }

                    next = leftSeek;
                    continue;
                }

                SalvageParsedEntry(image, entry, path, stagingDir, fileLength, discLseek, state, depth);

                if (rOffset != 0 && rOffset != Constants.PadShort)
                {
                    long rightSeek = tableStart + ((long)rOffset * Constants.DwordSize);
                    if (rightSeek < 0 || rightSeek >= fileLength || rightSeek >= tableStart + tableSize)
                    {
                        state.Skipped.Add(
                            $"Right child offset {rOffset} (seek {rightSeek}) exceeds the directory table in {path} (rest of table dropped).");
                        return;
                    }

                    next = rightSeek;
                    continue;
                }
            }

            bool resumed = false;
            while (pending.Count > 0)
            {
                SalvageEntry entry = pending[^1];
                pending.RemoveAt(pending.Count - 1);
                SalvageParsedEntry(image, entry, path, stagingDir, fileLength, discLseek, state, depth);
                if (entry.Right != 0 && entry.Right != Constants.PadShort)
                {
                    long rightSeek = tableStart + ((long)entry.Right * Constants.DwordSize);
                    if (rightSeek < 0 || rightSeek >= fileLength || rightSeek >= tableStart + tableSize)
                    {
                        state.Skipped.Add(
                            $"Right child offset {entry.Right} (seek {rightSeek}) exceeds the directory table in {path} (rest of table dropped).");
                        return;
                    }

                    next = rightSeek;
                    resumed = true;
                    break;
                }
            }

            if (!resumed) return;
        }
    }

    /// <summary>
    /// Stages one parsed directory entry (files copy their bytes; directories
    /// recurse into their table, bounded by <see cref="Constants.MaxTocDepth"/>).
    /// </summary>
    private static void SalvageParsedEntry(
        Stream image,
        SalvageEntry entry,
        string path,
        string stagingDir,
        long fileLength,
        long discLseek,
        SalvageState state,
        int depth)
    {
        // Structural "." / ".." records are skipped (children still traversed).
        if (entry.Structural)
            return;

        StageEntry(image, entry.Filename, entry.RawAttributes, entry.StartSector, entry.FileSize, path, stagingDir,
            fileLength, discLseek, state, depth);
    }

    /// <summary>One parsed table entry awaiting in-order salvage.</summary>
    private readonly record struct SalvageEntry(
        ushort Right,
        uint StartSector,
        uint FileSize,
        byte RawAttributes,
        string Filename,
        bool Structural);

    private static void StageEntry(
        Stream image,
        string filename,
        byte rawAttributes,
        uint startSector,
        uint fileSize,
        string path,
        string stagingDir,
        long fileLength,
        long discLseek,
        SalvageState state,
        int depth)
    {
        string stagedName = XisoEntryNames.SanitizeEntryName(filename);
        if (stagedName.Length == 0 || stagedName is "." or "..")
        {
            state.Skipped.Add($"'{path}{filename}': name is not usable on the host filesystem (dropped).");
            return;
        }

        byte attributes = Constants.MaskAttributes(rawAttributes);
        bool isDir = (attributes & Constants.AttributeDir) != 0;

        if (isDir && depth + 1 > Constants.MaxTocDepth)
        {
            // The descent this directory needs would trip the auditor's depth
            // gate in the rebuilt image, so the entry is dropped rather than
            // carried as a doomed subtree (files need no descent and are
            // unaffected).
            state.Skipped.Add(
                $"'{path}{stagedName}/': maximum directory depth {Constants.MaxTocDepth} exceeded (subtree dropped).");
            return;
        }

        if (!state.StagedNames.TryGetValue(stagingDir, out HashSet<string>? siblings))
        {
            siblings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            state.StagedNames[stagingDir] = siblings;
        }

        if (!state.StagedRawNames.TryGetValue(stagingDir, out HashSet<string>? rawSiblings))
        {
            rawSiblings = new HashSet<string>(StringComparer.Ordinal);
            state.StagedRawNames[stagingDir] = rawSiblings;
        }

        if (!siblings.Add(stagedName))
        {
            // Either side of the collision may carry the separators (walk
            // order decides who stages first), so a sanitized rival counts as
            // a separator collision too — only byte-identical rivals are
            // plain duplicates.
            bool sibSanitized = rawSiblings.Any(r =>
                !string.Equals(r, filename, StringComparison.Ordinal) &&
                XisoEntryNames.SanitizeEntryName(r).Equals(stagedName, StringComparison.OrdinalIgnoreCase));
            string why = filename.Contains('/') || filename.Contains('\\') || sibSanitized
                ? "separator-collision"
                : "duplicate";
            state.Skipped.Add($"'{path}{filename}': {why} name '{stagedName}' already staged (dropped).");
            return;
        }

        rawSiblings.Add(filename);
        string stagedPath = Path.Combine(stagingDir, stagedName);

        if (isDir)
        {
            try
            {
                Directory.CreateDirectory(stagedPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                siblings.Remove(stagedName);
                rawSiblings.Remove(filename);
                state.Skipped.Add($"'{path}{filename}': cannot stage directory ({ex.Message}) (dropped).");
                Logger.LogDebug($"Salvage: cannot stage directory '{path}{filename}': {ex.Message}");
                return;
            }

            state.Copied.Add($"{path}{stagedName}/");
            long sectorOffset = ((long)startSector * Constants.SectorSize) + discLseek;
            if (fileSize > 0)
            {
                if (sectorOffset < 0 || sectorOffset >= fileLength)
                {
                    state.Skipped.Add(
                        $"Sector {startSector} (offset {sectorOffset}) for '{path}{filename}' exceeds file length {fileLength} (contents dropped).");
                    return;
                }

                SalvageWalk(image, sectorOffset, sectorOffset, fileSize, $"{path}{stagedName}/", stagedPath,
                    fileLength, discLseek, new HashSet<long>(), state, depth + 1);
            }

            return;
        }

        long dataOffset = ((long)startSector * Constants.SectorSize) + discLseek;
        if (fileSize > 0)
        {
            if (dataOffset < 0 || dataOffset >= fileLength)
            {
                siblings.Remove(stagedName);
                rawSiblings.Remove(filename);
                state.Skipped.Add(
                    $"Sector {startSector} (offset {dataOffset}) for '{path}{filename}' exceeds file length {fileLength} (dropped).");
                return;
            }

            long endOffset = dataOffset + fileSize;
            if (endOffset > fileLength)
            {
                siblings.Remove(stagedName);
                rawSiblings.Remove(filename);
                state.Skipped.Add(
                    $"'{path}{filename}' size {fileSize} (ends at {endOffset}) exceeds file length {fileLength} (dropped).");
                return;
            }
        }

        try
        {
            if (fileSize > 0)
            {
                image.Seek(dataOffset, SeekOrigin.Begin);
            }

            using FileStream outFile = new(stagedPath, FileMode.Create, FileAccess.Write, FileShare.None,
                CopyBufferSize);
            long remaining = fileSize;
            byte[] buffer = new byte[CopyBufferSize];
            while (remaining > 0)
            {
                int want = (int)Math.Min(buffer.Length, remaining);
                ReadExact(image, buffer.AsSpan(0, want));
                outFile.Write(buffer, 0, want);
                remaining -= want;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            siblings.Remove(stagedName);
            rawSiblings.Remove(filename);
            try
            {
                if (File.Exists(stagedPath))
                    File.Delete(stagedPath);
            }
            catch
            {
                // Best effort: the staging dir is removed wholesale afterwards.
            }

            state.Skipped.Add($"'{path}{filename}': cannot stage file data ({ex.Message}) (dropped).");
            Logger.LogDebug($"Salvage: cannot stage file data '{path}{filename}': {ex.Message}");
            return;
        }

        state.Copied.Add($"{path}{stagedName}");
    }

    private static void ReadExact(Stream stream, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer[offset..]);
            if (read <= 0)
                throw new IOException($"Read error: expected {buffer.Length} bytes, got {offset}");

            offset += read;
        }
    }
}
