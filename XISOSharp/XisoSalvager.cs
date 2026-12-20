using System.Buffers.Binary;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// Salvage rebuild for class-T/S corruption (TODO #26, Phase 2; ARC-05).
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
/// <c>_</c>, mirroring the in-place repair. Masked source attributes
/// (RO/HID/SYS/NOR) are carried onto the rebuilt entries. Anything that cannot
/// be carried is reported in <see cref="SalvageResult.Skipped"/> and in the
/// structured <see cref="SalvageResult.Manifest"/> with the readable partial
/// metadata (source path, sector, size, attributes, available bytes). The
/// rebuilt image is re-audited; a salvage that still fails is reported, not
/// hidden.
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
    /// <param name="progress">Optional structured progress channel (entry staging progress plus the repack completion event).</param>
    /// <param name="cancellationToken">Cancels walking, staging, repacking and re-auditing.</param>
    /// <returns>Carried paths, dropped lines, output path, re-audit issues and structured manifest.</returns>
    /// <exception cref="ArgumentException">A path is null or empty.</exception>
    /// <exception cref="FileNotFoundException">The source file does not exist.</exception>
    /// <exception cref="XisoFormatException">
    /// Not a valid XISO image, or the tree root itself is unreachable
    /// (class R: nothing to salvage with).
    /// </exception>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    /// <exception cref="IOException">Thrown on read/write errors.</exception>
    public static SalvageResult Salvage(string sourcePath, string? outputPath = null,
        IProgress<ProgressInfo>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        if (outputPath != null)
            ArgumentException.ThrowIfNullOrEmpty(outputPath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException($"Input file not found: {sourcePath}");
        cancellationToken.ThrowIfCancellationRequested();

        outputPath ??= DefaultOutputPath(sourcePath);
        string? outputDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));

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
                    volInfo.DiscLseek, new HashSet<long>(), state, progress, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(outputDir))
                Directory.CreateDirectory(outputDir);
            string isoName = Path.GetFileName(outputPath);
            int rc = XisoWriter.CreateXiso(staging, outputDir, null, null, out _, isoName, null,
                cancellationToken, progress: new RepackProgress(progress));
            if (rc != 0)
                throw new IOException($"Repacking salvaged files into '{outputPath}' failed.");

            if (state.CopiedAttributes.Count > 0)
            {
                PatchRebuiltAttributes(outputPath, state.CopiedAttributes, cancellationToken);
            }

            AuditResult reaudit = XisoReader.AuditXiso(outputPath, new XisoAuditOptions
            {
                CancellationToken = cancellationToken,
            });
            return new SalvageResult(state.Copied, state.Skipped, outputPath, reaudit.Issues)
            {
                Manifest = state.Manifest,
            };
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
    /// for the rebuilt image, their preserved attributes and the reasons other
    /// entries were dropped.
    /// </summary>
    private sealed class SalvageState
    {
        /// <summary>Image-root-relative paths staged so far (directories suffixed with <c>/</c>).</summary>
        internal List<string> Copied { get; } = [];

        /// <summary>Human-readable reasons entries were skipped during the walk.</summary>
        internal List<string> Skipped { get; } = [];

        /// <summary>Structured manifest entries mirroring <see cref="Skipped"/>.</summary>
        internal List<SalvageManifestEntry> Manifest { get; } = [];

        /// <summary>Masked source attributes keyed by staged image path (directories suffixed with <c>/</c>).</summary>
        internal Dictionary<string, byte> CopiedAttributes { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Staged sanitized names per directory (sets compare case-insensitively).</summary>
        internal Dictionary<string, HashSet<string>> StagedNames { get; } = new(StringComparer.Ordinal);

        /// <summary>Original pre-sanitization names per directory, kept to classify separator collisions.</summary>
        internal Dictionary<string, HashSet<string>> StagedRawNames { get; } = new(StringComparer.Ordinal);

        /// <summary>Records one dropped entry in both the human list and structured manifest.</summary>
        internal void RecordSkipped(string line, string path, SalvageIssueKind kind, long? sector = null,
            long? size = null, byte? attributes = null, long? availableBytes = null, long? offset = null)
        {
            Skipped.Add(line);
            Manifest.Add(new SalvageManifestEntry(path, kind, line, sector, size, attributes, availableBytes, offset));
        }
    }

    /// <summary>
    /// Walks the directory tables exactly like the auditor (same sentinels and
    /// hardening bounds), staging file bytes instead of recording issues. Any
    /// gate the auditor would trip ends that branch with a
    /// <see cref="SalvageState.Skipped"/> line and a structured manifest item —
    /// the closing re-audit of the rebuilt image is the authority on the output.
    /// Unlike the in-place repairer, pointers from records with reserved
    /// attribute bits ARE followed: reading through them speculatively cannot
    /// harm the read-only source, and every byte copied is bounds-checked first.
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
        IProgress<ProgressInfo>? progress,
        CancellationToken cancellationToken,
        // Recursion-depth bound (#16 hardening); kept explicit by design.
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
        int depth = 0)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Subdirectory nesting stays recursive and bounded; intra-table AVL
        // depth is walked with the explicit in-order stack below, so a
        // pathological left-skewed table is salvaged instead of being dropped
        // at MaxTocDepth (Phase 4 follow-up).
        if (depth > Constants.MaxTocDepth)
        {
            state.RecordSkipped(
                $"'{path}': maximum directory depth {Constants.MaxTocDepth} exceeded (subtree dropped).",
                path, SalvageIssueKind.DepthLimit);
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
            cancellationToken.ThrowIfCancellationRequested();
            if (next is { } offset)
            {
                next = null;
                if (++entriesInTable > Constants.MaxTocEntriesPerTable)
                {
                    state.RecordSkipped(
                        $"'{path}': too many entries in one directory table (rest of table dropped).",
                        path, SalvageIssueKind.EntryLimit, offset: offset);
                    return;
                }

                if (offset < 0 || offset >= fileLength || offset >= tableStart + tableSize)
                {
                    state.RecordSkipped(
                        $"Directory offset {offset} ({path}) exceeds the directory table (table at {tableStart}, size {tableSize}) (dropped).",
                        path, SalvageIssueKind.OutOfBounds, offset: offset);
                    return;
                }

                if (!visited.Add(offset))
                {
                    state.RecordSkipped(
                        $"Cycle detected: directory entry at offset {offset} ({path}) was already visited (branch dropped).",
                        path, SalvageIssueKind.Cycle, offset: offset);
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
                    state.RecordSkipped($"'{path}': truncated entry header at offset {offset} (dropped).",
                        path, SalvageIssueKind.Truncated, offset: offset);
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
                        state.RecordSkipped(
                            $"Left child offset {lOffset} (seek {leftSeek}) exceeds the directory table in {path} (subtree dropped).",
                            path, SalvageIssueKind.OutOfBounds, offset: leftSeek);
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
                    state.RecordSkipped($"'{path}': truncated entry header at offset {offset} (dropped).",
                        path, SalvageIssueKind.Truncated, offset: offset);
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
                        state.RecordSkipped(
                            $"'{path}': intra-table traversal stack exceeded {Constants.MaxTocStackFrames} frames (rest of table dropped).",
                            path, SalvageIssueKind.Structural, offset: offset);
                        return;
                    }

                    next = leftSeek;
                    continue;
                }

                SalvageParsedEntry(image, entry, path, stagingDir, fileLength, discLseek, state, progress,
                    cancellationToken, depth);

                if (rOffset != 0 && rOffset != Constants.PadShort)
                {
                    long rightSeek = tableStart + ((long)rOffset * Constants.DwordSize);
                    if (rightSeek < 0 || rightSeek >= fileLength || rightSeek >= tableStart + tableSize)
                    {
                        state.RecordSkipped(
                            $"Right child offset {rOffset} (seek {rightSeek}) exceeds the directory table in {path} (rest of table dropped).",
                            path, SalvageIssueKind.OutOfBounds, offset: rightSeek);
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
                SalvageParsedEntry(image, entry, path, stagingDir, fileLength, discLseek, state, progress,
                    cancellationToken, depth);
                if (entry.Right != 0 && entry.Right != Constants.PadShort)
                {
                    long rightSeek = tableStart + ((long)entry.Right * Constants.DwordSize);
                    if (rightSeek < 0 || rightSeek >= fileLength || rightSeek >= tableStart + tableSize)
                    {
                        state.RecordSkipped(
                            $"Right child offset {entry.Right} (seek {rightSeek}) exceeds the directory table in {path} (rest of table dropped).",
                            path, SalvageIssueKind.OutOfBounds, offset: rightSeek);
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
        IProgress<ProgressInfo>? progress,
        CancellationToken cancellationToken,
        int depth)
    {
        // Structural "." / ".." records are skipped (children still traversed).
        if (entry.Structural)
            return;

        StageEntry(image, entry.Filename, entry.RawAttributes, entry.StartSector, entry.FileSize, path, stagingDir,
            fileLength, discLseek, state, progress, cancellationToken, depth);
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
        IProgress<ProgressInfo>? progress,
        CancellationToken cancellationToken,
        int depth)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte attributes = Constants.MaskAttributes(rawAttributes);
        string stagedName = XisoEntryNames.SanitizeEntryName(filename);
        if (stagedName.Length == 0 || stagedName is "." or "..")
        {
            state.RecordSkipped(
                $"'{path}{filename}': name is not usable on the host filesystem (dropped).",
                $"{path}{filename}", SalvageIssueKind.InvalidName, startSector, fileSize, attributes);
            return;
        }

        bool isDir = (attributes & Constants.AttributeDir) != 0;

        if (isDir && depth + 1 > Constants.MaxTocDepth)
        {
            // The descent this directory needs would trip the auditor's depth
            // gate in the rebuilt image, so the entry is dropped rather than
            // carried as a doomed subtree (files need no descent and are
            // unaffected).
            state.RecordSkipped(
                $"'{path}{stagedName}/': maximum directory depth {Constants.MaxTocDepth} exceeded (subtree dropped).",
                $"{path}{stagedName}/", SalvageIssueKind.DepthLimit, startSector, fileSize, attributes);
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
            // Either side of the collision may carry host-unsafe characters
            // (walk order decides who stages first), so a sanitized rival counts
            // as a separator collision; case-only or byte-identical rivals are
            // plain duplicates.
            bool sibSanitized = rawSiblings.Any(r =>
            {
                if (string.Equals(r, filename, StringComparison.Ordinal))
                    return false;
                string sanitizedRival = XisoEntryNames.SanitizeEntryName(r);
                return !string.Equals(sanitizedRival, r, StringComparison.Ordinal) &&
                       string.Equals(sanitizedRival, stagedName, StringComparison.OrdinalIgnoreCase);
            });
            bool separatorCollision = filename.Contains('/') || filename.Contains('\\') || sibSanitized;
            string why = separatorCollision ? "separator-collision" : "duplicate";
            state.RecordSkipped(
                $"'{path}{filename}': {why} name '{stagedName}' already staged (dropped).",
                $"{path}{filename}",
                separatorCollision ? SalvageIssueKind.SeparatorCollision : SalvageIssueKind.DuplicateName,
                startSector, fileSize, attributes);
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
                state.RecordSkipped(
                    $"'{path}{filename}': cannot stage directory ({ex.Message}) (dropped).",
                    $"{path}{stagedName}/", SalvageIssueKind.IoError, startSector, fileSize, attributes);
                Logger.LogDebug($"Salvage: cannot stage directory '{path}{filename}': {ex.Message}");
                return;
            }

            string internalDir = $"{path}{stagedName}/";
            state.Copied.Add(internalDir);
            state.CopiedAttributes[internalDir] = attributes;
            progress?.Report(new ProgressInfo(ProgressInfoType.DirAdded,
                Path: ToProgressPath(internalDir), Sector: startSector));
            long sectorOffset = ((long)startSector * Constants.SectorSize) + discLseek;
            if (fileSize > 0)
            {
                if (sectorOffset < 0 || sectorOffset >= fileLength)
                {
                    state.RecordSkipped(
                        $"Sector {startSector} (offset {sectorOffset}) for '{path}{filename}' exceeds file length {fileLength} (contents dropped).",
                        internalDir, SalvageIssueKind.OutOfBounds, startSector, fileSize, attributes, 0);
                    return;
                }

                SalvageWalk(image, sectorOffset, sectorOffset, fileSize, internalDir, stagedPath,
                    fileLength, discLseek, new HashSet<long>(), state, progress, cancellationToken, depth + 1);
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
                state.RecordSkipped(
                    $"Sector {startSector} (offset {dataOffset}) for '{path}{filename}' exceeds file length {fileLength} (dropped).",
                    $"{path}{filename}", SalvageIssueKind.OutOfBounds, startSector, fileSize, attributes, 0);
                return;
            }

            long endOffset = dataOffset + fileSize;
            if (endOffset > fileLength)
            {
                siblings.Remove(stagedName);
                rawSiblings.Remove(filename);
                state.RecordSkipped(
                    $"'{path}{filename}' size {fileSize} (ends at {endOffset}) exceeds file length {fileLength} (dropped).",
                    $"{path}{filename}", SalvageIssueKind.Truncated, startSector, fileSize, attributes,
                    fileLength - dataOffset);
                return;
            }
        }

        string internalFile = $"{path}{stagedName}";
        try
        {
            if (fileSize > 0)
            {
                image.Seek(dataOffset, SeekOrigin.Begin);
            }

            using FileStream outFile = new(stagedPath, FileMode.Create, FileAccess.Write, FileShare.None,
                CopyBufferSize);
            long remaining = fileSize;
            long copied = 0;
            byte[] buffer = new byte[CopyBufferSize];
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int want = (int)Math.Min(buffer.Length, remaining);
                ReadExact(image, buffer.AsSpan(0, want));
                outFile.Write(buffer, 0, want);
                remaining -= want;
                copied += want;
                progress?.Report(new ProgressInfo(ProgressInfoType.FileProgress,
                    Count: fileSize, Path: ToProgressPath(internalFile), Sector: startSector, Size: copied));
            }

            cancellationToken.ThrowIfCancellationRequested();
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

            state.RecordSkipped(
                $"'{path}{filename}': cannot stage file data ({ex.Message}) (dropped).",
                $"{path}{filename}", SalvageIssueKind.IoError, startSector, fileSize, attributes);
            Logger.LogDebug($"Salvage: cannot stage file data '{path}{filename}': {ex.Message}");
            return;
        }

        state.Copied.Add(internalFile);
        state.CopiedAttributes[internalFile] =
            attributes == 0 ? Constants.AttributeArc : attributes;
        progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
            Path: ToProgressPath(internalFile), Sector: startSector, Size: fileSize));
    }

    private static string ToProgressPath(string internalPath)
    {
        string normalized = internalPath.Replace('\\', '/');
        if (normalized.Length > 1)
            normalized = normalized.TrimEnd('/');
        return normalized.Length == 0 ? "/" : normalized;
    }

    /// <summary>
    /// Re-applies the salvaged entries' masked source attributes onto the
    /// freshly packed output image (byte patches only, no layout changes).
    /// </summary>
    private static void PatchRebuiltAttributes(string outputPath, Dictionary<string, byte> attributes,
        CancellationToken cancellationToken)
    {
        VolumeInfo vol = XisoReader.GetVolumeInfo(outputPath);
        if (!vol.IsValid || vol is { RootDirSector: 0, RootDirSize: 0 })
            return;

        long rootStart = ((long)vol.RootDirSector * Constants.SectorSize) + vol.DiscLseek;
        using FileStream fs = new(outputPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536);
        if (rootStart < 0 || rootStart >= fs.Length)
            return;

        PatchAttributesWalk(fs, rootStart, vol.RootDirSize, "/", vol.DiscLseek, attributes, cancellationToken, 0);
    }

    private static void PatchAttributesWalk(FileStream fs, long dirStart, long tableSize, string path,
        long discLseek, Dictionary<string, byte> attributes, CancellationToken cancellationToken, int depth)
    {
        if (depth > Constants.MaxTocDepth)
            return;

        Stack<long> pending = new();
        pending.Push(0);
        HashSet<long> visited = new();
        Span<byte> shortBuf = stackalloc byte[2];
        Span<byte> headerRest = stackalloc byte[12];
        Span<byte> intBuf = stackalloc byte[4];
        Span<byte> byteBuf = stackalloc byte[1];

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long relativeOffset = pending.Pop();
            if (relativeOffset < 0 || relativeOffset >= tableSize || !visited.Add(relativeOffset))
                continue;
            long entryPos = dirStart + relativeOffset;
            if (entryPos < dirStart || entryPos >= fs.Length)
                continue;

            fs.Seek(entryPos, SeekOrigin.Begin);
            ReadExact(fs, shortBuf);
            ushort lOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);
            if (lOffset == Constants.PadShort && relativeOffset == 0)
                continue;

            if (lOffset == Constants.EmptyDirectorySentinel && relativeOffset == 0)
            {
                long peekPos = fs.Position;
                bool isAllZeros;
                try
                {
                    ReadExact(fs, headerRest);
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

                fs.Seek(peekPos, SeekOrigin.Begin);
                if (isAllZeros)
                    continue;
            }

            fs.Seek(entryPos + 2, SeekOrigin.Begin);
            ReadExact(fs, shortBuf);
            ushort rOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);
            ReadExact(fs, intBuf);
            uint startSector = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);
            ReadExact(fs, intBuf);
            uint fileSize = BinaryPrimitives.ReadUInt32LittleEndian(intBuf);
            ReadExact(fs, byteBuf);
            byte rawAttributes = byteBuf[0];
            ReadExact(fs, byteBuf);
            byte filenameLength = byteBuf[0];
            byte[] nameBuf = new byte[filenameLength];
            ReadExact(fs, nameBuf);
            string filename = Latin1Encoding.Instance.GetString(nameBuf);

            if (lOffset != 0 && lOffset != Constants.PadShort)
                pending.Push((long)lOffset * Constants.DwordSize);
            if (rOffset != 0 && rOffset != Constants.PadShort)
                pending.Push((long)rOffset * Constants.DwordSize);

            if (filename is "." or "..")
                continue;

            byte masked = Constants.MaskAttributes(rawAttributes);
            bool isDir = (masked & Constants.AttributeDir) != 0;
            string internalPath = path + filename;
            string key = isDir ? internalPath + "/" : internalPath;
            if (attributes.TryGetValue(key, out byte desired) && desired != rawAttributes)
            {
                fs.Seek(entryPos + 12, SeekOrigin.Begin);
                fs.WriteByte(desired);
            }

            if (isDir && fileSize > 0)
            {
                long sectorOffset = ((long)startSector * Constants.SectorSize) + discLseek;
                if (sectorOffset >= 0 && sectorOffset < fs.Length)
                {
                    PatchAttributesWalk(fs, sectorOffset, fileSize, internalPath + "/", discLseek, attributes,
                        cancellationToken, depth + 1);
                }
            }
        }
    }

    /// <summary>
    /// Forwards only the repack completion event so staging progress events are
    /// not duplicated by XisoWriter's DirAdded/FileAdded sequence.
    /// </summary>
    private sealed class RepackProgress(IProgress<ProgressInfo>? inner) : IProgress<ProgressInfo>
    {
        public void Report(ProgressInfo value)
        {
            if (value.Type == ProgressInfoType.FinishedPacking)
                inner?.Report(value);
        }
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
