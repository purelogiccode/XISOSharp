using System.Buffers.Binary;
using System.Text;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// In-place repair of class-C volume issues (TODO #26, Phase 1; ARC-05).
/// Fixes what the <c>-V</c> auditor flags as safely patchable, byte for byte,
/// without changing the image size or touching any other bytes:
/// <list type="bullet">
/// <item>Reserved or empty attribute bits — the entry's attribute byte is
/// normalized with <see cref="Constants.MaskAttributes"/> (an empty <c>0x00</c>
/// file attribute is normalized to <see cref="Constants.AttributeArc"/>);
/// readers already mask reserved bits, so this is pure normalization that
/// keeps every valid RO/HID/SYS/NOR bit.</item>
/// <item>Missing optimized tag — the exact tag bytes <see cref="XisoWriter"/>
/// writes are stored at <see cref="Constants.OptimizedTagOffset"/>.</item>
/// <item>Path separators in filenames — length-preserving <c>_</c> substitution
/// (the name length byte is untouched, so the table layout cannot shift). When
/// two names would collide after substitution, the entry is left alone and the
/// re-audit reports it.</item>
/// <item>Malformed directory-table padding — unreachable gap/tail bytes that
/// are neither <c>0x00</c> nor <c>0xFF</c> are normalized to
/// <see cref="Constants.PadByte"/>.</item>
/// <item>Zero-length empty directory entries — when the declared table sector
/// holds the standard empty-directory sentinel (<c>0xFF</c> or all-zero
/// header), the entry's size field is normalized to one sector.</item>
/// </list>
/// Truncation, structural (depth/chain/cycle), duplicate/case-collision and
/// refused (bad magic/root) classes are never repaired in place — inventing
/// missing bytes or performing pointer surgery risks destroying readable data
/// (Phase 2 salvage rebuild). Every pass ends with a re-audit, so verification
/// and idempotency come free: repairing a clean image is a no-op that reports
/// success.
/// </summary>
public static class XisoRepairer
{
    /// <summary>
    /// Repair passes are bounded; real images settle in at most two (fixing a
    /// directory's attribute byte unlocks exactly one more level down).
    /// </summary>
    private const int MaxRepairPasses = 5;

    /// <summary>Size of the chunk used to normalize malformed padding.</summary>
    private const int PaddingChunkSize = 65536;

    /// <summary>
    /// Repairs the class-C issues of an XISO image in place.
    /// A <c>.old</c> backup of the pre-repair image is written first (an existing
    /// backup is kept, not overwritten) unless disabled — the copy-in precedent
    /// (#22).
    /// </summary>
    /// <param name="isoPath">Path to the XISO image (modified in place).</param>
    /// <param name="createBackup">Write a <c>.old</c> backup first (default true).</param>
    /// <param name="dryRun">Preview the fixes without changing anything (default false).</param>
    /// <param name="progress">Optional progress channel (a <see cref="ProgressInfoType.FileAdded"/> event per would-be/applied fix and a final <see cref="ProgressInfoType.FinishedPacking"/>).</param>
    /// <param name="cancellationToken">Cancels collection, patching and re-auditing.</param>
    /// <returns>
    /// The applied (or would-be) fixes plus the post-repair audit issues.
    /// <see cref="RepairResult.Success"/> is true when the image now passes.
    /// </returns>
    /// <exception cref="ArgumentException">The path is null or empty.</exception>
    /// <exception cref="FileNotFoundException">The image file does not exist.</exception>
    /// <exception cref="XisoFormatException">The image is not a valid XISO.</exception>
    /// <exception cref="InvalidDataException">
    /// The image is a CISO/CCI or GOD container (decompress first) or a split
    /// part (reassemble first); none is patch-stable in place.
    /// </exception>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    /// <exception cref="IOException">Thrown on read/write errors.</exception>
    public static RepairResult RepairInPlace(string isoPath, bool createBackup = true, bool dryRun = false,
        IProgress<ProgressInfo>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(isoPath);
        if (XisoImageSource.IsCompressedContainerPath(isoPath) || XisoImageSource.IsCompressedImage(isoPath))
        {
            throw new InvalidDataException(
                $"Cannot repair compressed CISO/CCI container '{isoPath}' in place (compressed bytes are not patch-stable); decompress it first.");
        }

        if (StfsSharp.StfsFile.IsContainer(isoPath))
        {
            if (StfsSharp.StfsPackage.IsStfsPackage(isoPath))
            {
                throw new InvalidDataException(
                    $"Cannot repair STFS package '{isoPath}' in place; extract it first.");
            }

            throw new InvalidDataException(
                $"Cannot repair GOD container '{isoPath}' in place; decompress it to ISO first.");
        }

        if (XisoSplitter.IsSplitPath(isoPath))
        {
            throw new InvalidDataException(
                $"Cannot repair split part '{isoPath}' in place; reassemble the image first.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        VolumeInfo volInfo = XisoReader.GetVolumeInfo(isoPath);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {isoPath}");

        AuditResult initial = AuditXiso(isoPath, cancellationToken);
        long fileLength = new FileInfo(isoPath).Length;
        if (volInfo is { RootDirSector: 0, RootDirSize: 0 })
        {
            // Empty volume: only the optimized-tag fix can apply.
            PendingFix? emptyTagFix = DecideTagFix(isoPath, fileLength, volInfo.DiscLseek);
            if (emptyTagFix is null)
            {
                progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
                return new RepairResult([], initial.Issues, null, dryRun);
            }

            RepairFix emptyFixRecord = ToRepairFix(emptyTagFix);
            if (dryRun)
            {
                progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
                    Count: 1, Path: emptyTagFix.Path, Size: 0));
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
                return new RepairResult([emptyTagFix.Message], initial.Issues, null, dryRun)
                {
                    Fixes = [emptyFixRecord],
                };
            }

            string emptyBackup = isoPath + ".old";
            if (createBackup && !File.Exists(emptyBackup))
                File.Copy(isoPath, emptyBackup);

            using (FileStream fs = new(isoPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536))
            {
                cancellationToken.ThrowIfCancellationRequested();
                emptyTagFix.Apply(fs);
            }

            progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
                Count: 1, Path: emptyTagFix.Path, Size: 0));
            cancellationToken.ThrowIfCancellationRequested();
            AuditResult reauditEmpty = AuditXiso(isoPath, cancellationToken);
            progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
            return new RepairResult([emptyTagFix.Message], reauditEmpty.Issues,
                createBackup ? emptyBackup : null, false)
            {
                Fixes = [emptyFixRecord],
            };
        }

        HashSet<long> trustedAttrs = new();
        HashSet<string> decidedKeys = new(StringComparer.Ordinal);
        List<string> fixedMessages = new();
        List<RepairFix> fixRecords = new();
        string? backupPath = null;
        bool appliedAny = false;

        // Converge: fixing a directory's attribute byte makes its table
        // trustworthy, which can reveal fixable entries one level down.
        // Decided fixes are trusted immediately, so dry-run previews converge
        // exactly like real runs.
        for (int pass = 0; pass < MaxRepairPasses; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<TableCoverage> tables = [];
            List<RawEntry> entries = CollectEntries(isoPath, volInfo, fileLength, trustedAttrs, tables,
                cancellationToken);
            List<PendingFix> fixes = DecideFixes(entries, trustedAttrs);
            fixes.AddRange(DecidePaddingFixes(isoPath, fileLength, tables, cancellationToken));

            // Missing optimized tag (the audit flags it; a too-short file
            // cannot hold one, so the fix is only offered when it fits).
            PendingFix? tagFix = DecideTagFix(isoPath, fileLength, volInfo.DiscLseek);
            if (tagFix != null)
                fixes.Add(tagFix);

            List<PendingFix> fresh = fixes.Where(f => decidedKeys.Add(f.Key)).ToList();
            if (fresh.Count == 0)
                break;

            if (!dryRun && createBackup && backupPath == null)
            {
                // Keep the first backup: overwriting a previous `.old` would
                // destroy the true pre-repair original (BUG-LIB-027).
                backupPath = isoPath + ".old";
                if (!File.Exists(backupPath))
                    File.Copy(isoPath, backupPath);
            }

            FileStream? fs = null;
            if (!dryRun)
            {
                fs = new FileStream(
                    isoPath,
                    new FileStreamOptions
                    {
                        Mode = FileMode.Open,
                        Access = FileAccess.ReadWrite,
                        Share = FileShare.None,
                        BufferSize = 65536
                    });
            }

            try
            {
                foreach (PendingFix fix in fresh)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    fixedMessages.Add(fix.Message);
                    fixRecords.Add(ToRepairFix(fix));
                    if (fs != null)
                        fix.Apply(fs);
                    appliedAny |= fs != null;
                    progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded,
                        Count: fixRecords.Count, Path: fix.Path, Size: fix.Offset ?? 0));
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            finally
            {
                fs?.Dispose();
            }
        }

        if (!appliedAny)
        {
            progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
            return new RepairResult(fixedMessages.ToArray(), initial.Issues, backupPath, dryRun)
            {
                Fixes = fixRecords,
            };
        }

        AuditResult reaudit = AuditXiso(isoPath, cancellationToken);
        progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
        return new RepairResult(fixedMessages.ToArray(), reaudit.Issues, backupPath, dryRun)
        {
            Fixes = fixRecords,
        };
    }

    private static AuditResult AuditXiso(string isoPath, CancellationToken cancellationToken) =>
        XisoReader.AuditXiso(isoPath, new XisoAuditOptions
        {
            CancellationToken = cancellationToken,
        });

    private static RepairFix ToRepairFix(PendingFix fix) =>
        new(fix.Kind, fix.Path, fix.Message, fix.Offset);

    /// <summary>A raw directory-table entry plus its on-disk patch offsets.</summary>
    /// <param name="EntryOffset">File offset of the entry header.</param>
    /// <param name="AttrOffset">File offset of the attribute byte (entry start + 12).</param>
    /// <param name="RawAttrs">Attribute byte as stored.</param>
    /// <param name="NameOffset">File offset of the name bytes (entry start + 14).</param>
    /// <param name="Name">Decoded filename.</param>
    /// <param name="TableStart">File offset of the containing table (collision scope).</param>
    /// <param name="DirPath">Image-internal directory path (<c>/</c>, <c>/sub/</c>, …).</param>
    /// <param name="StartSector">Partition-relative start sector of the entry data/table.</param>
    /// <param name="FileSize">Declared entry size in bytes.</param>
    /// <param name="EmptyDirectoryTable">
    /// True when a zero-length directory entry points at a sector holding the
    /// standard empty-directory sentinel and can be normalized to one sector.
    /// </param>
    private sealed record RawEntry(
        long EntryOffset,
        long AttrOffset,
        byte RawAttrs,
        long NameOffset,
        string Name,
        long TableStart,
        string DirPath,
        uint StartSector,
        uint FileSize,
        bool EmptyDirectoryTable);

    /// <summary>A length-preserving patch plus its identity key, structured report data and report line.</summary>
    private sealed record PendingFix(
        string Key,
        RepairFixKind Kind,
        string Path,
        string Message,
        long? Offset,
        Action<FileStream> Apply);

    /// <summary>Tracks one visited directory table and the record spans parsed from it.</summary>
    private sealed class TableCoverage(long tableStart, long tableSize, string path)
    {
        internal long TableStart { get; } = tableStart;

        internal long TableSize { get; } = tableSize;

        internal string Path { get; } = path;

        internal List<(long Start, long End)> Spans { get; } = [];

        internal bool Completed { get; set; }
    }

    private static List<RawEntry> CollectEntries(
        string isoPath,
        VolumeInfo volInfo,
        long fileLength,
        HashSet<long> trustedAttrs,
        List<TableCoverage> tables,
        CancellationToken cancellationToken)
    {
        List<RawEntry> entries = new();
        using FileStream fs = new(
            isoPath,
            new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                BufferSize = 65536
            });
        long rootDirStart = ((long)volInfo.RootDirSector * Constants.SectorSize) + volInfo.DiscLseek;
        if (rootDirStart < fileLength)
        {
            CollectWalk(fs, rootDirStart, rootDirStart, volInfo.RootDirSize, "/", fileLength, volInfo.DiscLseek,
                new HashSet<long>(), trustedAttrs, entries, tables, cancellationToken);
        }

        return entries;
    }

    /// <summary>
    /// Walks the directory tables exactly like the auditor (same sentinels and
    /// hardening bounds), collecting entries instead of issues. Any gate the
    /// auditor would trip simply ends that branch — the closing re-audit is the
    /// authority on what remains. Pointers from records with reserved attribute
    /// bits are not trusted (the record is corrupt; descending could wander
    /// into file data and invent phantom entries) unless this run already
    /// decided their attribute fix.
    /// </summary>
    private static void CollectWalk(
        FileStream fs,
        long dirStart,
        long tableStart,
        long tableSize,
        string path,
        long fileLength,
        long discLseek,
        HashSet<long> visited,
        HashSet<long> trustedAttrs,
        List<RawEntry> entries,
        List<TableCoverage> tables,
        CancellationToken cancellationToken,
        // Recursion-depth bound (#16 hardening); kept explicit by design.
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
        int depth = 0)
    {
        // Subdirectory nesting stays recursive and bounded; intra-table AVL
        // depth is walked with the explicit in-order stack below, so a
        // pathological left-skewed table is repaired instead of being cut off
        // at MaxTocDepth (Phase 4 follow-up).
        if (depth > Constants.MaxTocDepth)
            return;

        cancellationToken.ThrowIfCancellationRequested();
        TableCoverage coverage = new(tableStart, tableSize, path);
        tables.Add(coverage);
        bool completed = false;
        try
        {
            int entriesInTable = 0;
            Span<byte> shortBuf = stackalloc byte[2];
            Span<byte> intBuf = stackalloc byte[4];
            Span<byte> byteBuf = stackalloc byte[1];
            Span<byte> headerRest = stackalloc byte[12];

            List<CollectEntry> pending = [];
            long? next = dirStart;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (next is { } offset)
                {
                    next = null;
                    if (offset >= fileLength || offset >= tableStart + tableSize || !visited.Add(offset))
                        return;

                    if (++entriesInTable > Constants.MaxTocEntriesPerTable)
                        return;

                    try
                    {
                        fs.Seek(offset, SeekOrigin.Begin);
                        ReadExact(fs, shortBuf);
                        ushort lOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);

                        if (lOffset == Constants.PadShort && offset == tableStart)
                        {
                            completed = true;
                            return;
                        }

                        if (lOffset == Constants.EmptyDirectorySentinel && offset == tableStart)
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
                            {
                                completed = true;
                                return;
                            }
                        }

                        bool descendLeft = false;
                        long leftSeek = 0;
                        if (lOffset != 0 && lOffset != Constants.PadShort)
                        {
                            leftSeek = tableStart + ((long)lOffset * Constants.DwordSize);
                            descendLeft = leftSeek >= 0 && leftSeek < fileLength &&
                                          leftSeek < tableStart + tableSize;
                        }

                        fs.Seek(offset + 2, SeekOrigin.Begin);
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
                        coverage.Spans.Add((offset, offset + Constants.FilenameOffset + filenameLength));

                        CollectEntry entry = new(offset, rOffset, startSector, fileSize, rawAttributes, filename,
                            filename is "." or "..");

                        if (descendLeft)
                        {
                            // Collect the left subtree first (in-order); the entry is
                            // recorded when the descent unwinds.
                            pending.Add(entry);
                            if (pending.Count > Constants.MaxTocStackFrames)
                                return;

                            next = leftSeek;
                            continue;
                        }

                        CollectParsedEntry(fs, entry, tableStart, path, fileLength, discLseek, trustedAttrs,
                            entries, tables, depth, cancellationToken);

                        if (rOffset != 0 && rOffset != Constants.PadShort)
                        {
                            long rightSeek = tableStart + ((long)rOffset * Constants.DwordSize);
                            if (rightSeek < 0 || rightSeek >= fileLength || rightSeek >= tableStart + tableSize)
                                return;

                            next = rightSeek;
                            continue;
                        }
                    }
                    catch (IOException)
                    {
                        // Truncated entry header: class T, reported by the re-audit.
                        return;
                    }
                }

                bool resumed = false;
                while (pending.Count > 0)
                {
                    CollectEntry entry = pending[^1];
                    pending.RemoveAt(pending.Count - 1);
                    try
                    {
                        CollectParsedEntry(fs, entry, tableStart, path, fileLength, discLseek, trustedAttrs,
                            entries, tables, depth, cancellationToken);
                    }
                    catch (IOException)
                    {
                        return;
                    }

                    if (entry.Right != 0 && entry.Right != Constants.PadShort)
                    {
                        long rightSeek = tableStart + ((long)entry.Right * Constants.DwordSize);
                        if (rightSeek < 0 || rightSeek >= fileLength || rightSeek >= tableStart + tableSize)
                            return;

                        next = rightSeek;
                        resumed = true;
                        break;
                    }
                }

                if (!resumed)
                {
                    completed = true;
                    return;
                }
            }
        }
        finally
        {
            coverage.Completed = completed;
        }
    }

    /// <summary>
    /// Records one parsed directory entry (and, for a trusted subdirectory,
    /// walks its table recursively — bounded by <see cref="Constants.MaxTocDepth"/>).
    /// </summary>
    private static void CollectParsedEntry(
        FileStream fs,
        CollectEntry entry,
        long tableStart,
        string path,
        long fileLength,
        long discLseek,
        HashSet<long> trustedAttrs,
        List<RawEntry> entries,
        List<TableCoverage> tables,
        int depth,
        CancellationToken cancellationToken)
    {
        // Structural "." / ".." records are skipped (children still walked).
        if (entry.Structural)
            return;

        byte attributes = Constants.MaskAttributes(entry.RawAttributes);
        bool trusted = (entry.RawAttributes & Constants.AttributeReservedMask) == 0 ||
                       trustedAttrs.Contains(entry.Offset + 12);
        bool isDir = (attributes & Constants.AttributeDir) != 0;
        long sectorOffset = ((long)entry.StartSector * Constants.SectorSize) + discLseek;
        bool emptyDirectoryTable = false;
        if (trusted && isDir && entry.FileSize == 0 && entry.StartSector != 0 &&
            sectorOffset >= 0 && sectorOffset + Constants.SectorSize <= fileLength)
        {
            emptyDirectoryTable = IsEmptyDirectorySector(fs, sectorOffset);
        }

        entries.Add(new RawEntry(entry.Offset, entry.Offset + 12, entry.RawAttributes, entry.Offset + 14,
            entry.Filename, tableStart, path, entry.StartSector, entry.FileSize, emptyDirectoryTable));

        if (trusted && isDir && entry.FileSize > 0)
        {
            if (sectorOffset >= 0 && sectorOffset < fileLength)
            {
                CollectWalk(fs, sectorOffset, sectorOffset, entry.FileSize, path + entry.Filename + "/",
                    fileLength, discLseek, new HashSet<long>(), trustedAttrs, entries, tables,
                    cancellationToken, depth + 1);
            }
        }
    }

    private static bool IsEmptyDirectorySector(FileStream fs, long sectorOffset)
    {
        Span<byte> header = stackalloc byte[Constants.FilenameOffset];
        long saved = fs.Position;
        try
        {
            fs.Seek(sectorOffset, SeekOrigin.Begin);
            ReadExact(fs, header);
            return Constants.IsEmptyDirectoryHeader(header);
        }
        catch (IOException)
        {
            return false;
        }
        finally
        {
            fs.Seek(saved, SeekOrigin.Begin);
        }
    }

    /// <summary>One parsed table entry awaiting in-order collection.</summary>
    private readonly record struct CollectEntry(
        long Offset,
        ushort Right,
        uint StartSector,
        uint FileSize,
        byte RawAttributes,
        string Filename,
        bool Structural);

    private static void ReadExact(FileStream fs, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = fs.Read(buffer[offset..]);
            if (read <= 0)
                throw new IOException($"Read error: expected {buffer.Length} bytes, got {offset}");

            offset += read;
        }
    }

    private static List<PendingFix> DecideFixes(List<RawEntry> entries, HashSet<long> trustedAttrs)
    {
        List<PendingFix> fixes = new();

        // Collision scope is the containing table: group entries, seed each
        // table's name set with its current names, then apply renames in walk
        // order so two entries sanitizing to the same name collide safely.
        foreach (IGrouping<long, RawEntry> table in entries.GroupBy(static e => e.TableStart))
        {
            // XISO names are case-insensitive, so a rename collision check must
            // be too: `A/B` -> `A_B` collides with an existing `a_b`.
            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            foreach (RawEntry e in table)
                names.Add(e.Name);

            foreach (RawEntry e in table)
            {
                byte masked = Constants.MaskAttributes(e.RawAttrs);
                bool isDir = (masked & Constants.AttributeDir) != 0;
                byte normalized = masked == 0 && !isDir ? Constants.AttributeArc : masked;
                if (e.RawAttrs != normalized)
                {
                    long attrOffset = e.AttrOffset;
                    trustedAttrs.Add(attrOffset);
                    string message = (e.RawAttrs & Constants.AttributeReservedMask) != 0
                        ? $"'{e.DirPath}{e.Name}': cleared reserved attribute bits (0x{e.RawAttrs:X2} -> 0x{normalized:X2})"
                        : $"'{e.DirPath}{e.Name}': normalized empty attribute byte (0x{e.RawAttrs:X2} -> 0x{normalized:X2})";
                    fixes.Add(new PendingFix(
                        $"attr:{attrOffset}",
                        RepairFixKind.Attributes,
                        $"{e.DirPath}{e.Name}",
                        message,
                        attrOffset,
                        fs =>
                        {
                            fs.Seek(attrOffset, SeekOrigin.Begin);
                            fs.WriteByte(normalized);
                        }));
                }

                if (isDir && e.FileSize == 0 && e.EmptyDirectoryTable)
                {
                    long entryOffset = e.EntryOffset;
                    fixes.Add(new PendingFix(
                        $"dirsize:{entryOffset}",
                        RepairFixKind.DirectorySize,
                        $"{e.DirPath}{e.Name}/",
                        $"'{e.DirPath}{e.Name}': normalized empty directory size 0 -> {Constants.SectorSize} bytes " +
                        $"(empty table at sector {e.StartSector})",
                        entryOffset + 8,
                        fs =>
                        {
                            Span<byte> sizeBytes = stackalloc byte[4];
                            BinaryPrimitives.WriteUInt32LittleEndian(sizeBytes, Constants.SectorSize);
                            fs.Seek(entryOffset + 8, SeekOrigin.Begin);
                            fs.Write(sizeBytes);
                        }));
                }

                if (XisoEntryNames.IsInvalidEntryName(e.Name))
                {
                    string sanitized = XisoEntryNames.SanitizeEntryName(e.Name);
                    names.Remove(e.Name);
                    if (string.Equals(sanitized, e.Name, StringComparison.Ordinal))
                    {
                        // The sanitizer preserved the name: nothing to patch.
                        names.Add(e.Name);
                    }
                    else if (names.Add(sanitized))
                    {
                        byte[] nameBytes = Latin1Encoding.Instance.GetBytes(sanitized);
                        long nameOffset = e.NameOffset;
                        if (nameBytes.Length == Latin1Encoding.Instance.GetByteCount(e.Name))
                        {
                            string oldRef = $"{e.DirPath}{e.Name}";
                            fixes.Add(new PendingFix(
                                $"name:{nameOffset}",
                                RepairFixKind.Name,
                                $"{e.DirPath}{sanitized}",
                                $"'{oldRef}' renamed to '{sanitized}' (sanitized invalid character(s))",
                                nameOffset,
                                fs =>
                                {
                                    fs.Seek(nameOffset, SeekOrigin.Begin);
                                    fs.Write(nameBytes, 0, nameBytes.Length);
                                }));
                        }
                        else
                        {
                            // Encoding did not round-trip length-preserving: restore
                            // the set and leave the entry for the re-audit.
                            names.Remove(sanitized);
                            names.Add(e.Name);
                        }
                    }
                    else
                    {
                        // Collision: another entry already holds the sanitized
                        // name — leave it; the re-audit reports the separator.
                        names.Add(e.Name);
                    }
                }
            }
        }

        return fixes;
    }

    private static List<PendingFix> DecidePaddingFixes(string isoPath, long fileLength,
        List<TableCoverage> tables, CancellationToken cancellationToken)
    {
        List<PendingFix> fixes = new();
        if (tables.Count == 0)
            return fixes;

        using FileStream fs = new(
            isoPath,
            new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                BufferSize = 65536
            });
        byte[] buffer = new byte[PaddingChunkSize];
        foreach (TableCoverage table in tables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!table.Completed || table.Spans.Count == 0)
                continue;

            long available = Math.Min(table.TableSize, fileLength - table.TableStart);
            if (available <= 0)
                continue;

            long tableEnd = table.TableStart + available;
            List<(long Start, long End)> gaps = ComputePaddingGaps(
                table.TableStart, tableEnd, table.Spans, out long firstBad, buffer, fs, cancellationToken,
                out long badCount);
            if (badCount == 0)
                continue;

            long tableStart = table.TableStart;
            fixes.Add(new PendingFix(
                $"pad:{tableStart}",
                RepairFixKind.Padding,
                table.Path,
                $"Directory table at '{table.Path}' normalized {badCount} malformed padding byte(s) to 0xFF " +
                $"(first at offset {firstBad})",
                firstBad,
                outFs =>
                {
                    byte[] ones = new byte[PaddingChunkSize];
                    Array.Fill(ones, Constants.PadByte);
                    foreach ((long gapStart, long gapEnd) in gaps)
                    {
                        outFs.Seek(gapStart, SeekOrigin.Begin);
                        long remaining = gapEnd - gapStart;
                        while (remaining > 0)
                        {
                            int write = (int)Math.Min(ones.Length, remaining);
                            outFs.Write(ones, 0, write);
                            remaining -= write;
                        }
                    }
                }));
        }

        return fixes;
    }

    private static List<(long Start, long End)> ComputePaddingGaps(
        long tableStart,
        long tableEnd,
        List<(long Start, long End)> spans,
        out long firstBad,
        byte[] buffer,
        FileStream fs,
        CancellationToken cancellationToken,
        out long badCount)
    {
        firstBad = -1;
        badCount = 0;
        List<(long Start, long End)> gaps = [];
        List<(long Start, long End)> ordered = spans
            .Select(s => (Start: Math.Max(s.Start, tableStart), End: Math.Min(s.End, tableEnd)))
            .Where(static s => s.End > s.Start)
            .OrderBy(static s => s.Start)
            .ToList();
        long position = tableStart;
        foreach ((long start, long end) in ordered)
        {
            if (start > position)
            {
                gaps.Add((position, start));
                CountBadPadding(fs, position, start, buffer, ref firstBad, ref badCount, cancellationToken);
            }

            if (end > position)
                position = end;
        }

        if (position < tableEnd)
        {
            gaps.Add((position, tableEnd));
            CountBadPadding(fs, position, tableEnd, buffer, ref firstBad, ref badCount, cancellationToken);
        }

        return gaps;
    }

    private static void CountBadPadding(FileStream fs, long start, long end, byte[] buffer,
        ref long firstBad, ref long badCount, CancellationToken cancellationToken)
    {
        fs.Seek(start, SeekOrigin.Begin);
        long position = start;
        while (position < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int want = (int)Math.Min(buffer.Length, end - position);
            int read = fs.Read(buffer, 0, want);
            if (read <= 0)
                break;
            for (int i = 0; i < read; i++)
            {
                byte value = buffer[i];
                if (value != 0x00 && value != Constants.PadByte)
                {
                    if (firstBad < 0)
                        firstBad = position + i;
                    badCount++;
                }
            }

            position += read;
        }
    }

    private static PendingFix? DecideTagFix(string isoPath, long fileLength, long discLseek)
    {
        // The tag lives at partition offset 31337, so offset (Redump/XGD)
        // images carry it at discLseek + 31337 — the same location the audit
        // probes. Writing the absolute offset would corrupt unrelated bytes.
        long tagOffset = discLseek + Constants.OptimizedTagOffset;
        if (fileLength < tagOffset + Constants.OptimizedTagLength)
            return null;

        try
        {
            using FileStream fs = new(
                isoPath,
                new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read,
                    BufferSize = 256
                });
            fs.Seek(tagOffset, SeekOrigin.Begin);
            Span<byte> tagBuf = stackalloc byte[Constants.OptimizedTagLength];
            ReadExact(fs, tagBuf);
            string tag = Encoding.ASCII.GetString(tagBuf);
            if (tag.StartsWith(Constants.OptimizedTag[..Constants.OptimizedTagLengthMin], StringComparison.Ordinal))
                return null;
        }
        catch (IOException)
        {
            return null;
        }

        // Byte-identical to what XisoWriter stores at the same offset.
        byte[] tagBytes = Encoding.ASCII.GetBytes(Constants.OptimizedTag);
        return new PendingFix(
            "tag",
            RepairFixKind.OptimizedTag,
            "/",
            $"Wrote optimized tag at offset {tagOffset}.",
            tagOffset,
            fs =>
            {
                fs.Seek(tagOffset, SeekOrigin.Begin);
                fs.Write(tagBytes, 0, Constants.OptimizedTagLength);
            });
    }
}
