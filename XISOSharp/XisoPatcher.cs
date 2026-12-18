using System.Buffers.Binary;
using XISOSharp.DataStructures;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// In-place patching of files into an existing XISO image (TODO #5, xdvdfs #165).
/// Unlike the whole-image writer (<see cref="XisoWriter"/>), which rebuilds the
/// image from scratch, the patcher modifies a single file's data plus the
/// directory table(s) that reference it, leaving every other byte untouched.
/// </summary>
/// <remarks>
/// Two cases, chosen automatically per file:
/// <list type="bullet">
/// <item>Replacement fits the existing allocation: data is overwritten in place
/// (with <c>0xFF</c> tail fill) and only the parent table's entry record
/// (start sector + file size, 8 bytes) is updated.</item>
/// <item>Replacement is larger, or the file is new: a free run is allocated via
/// <see cref="SectorAllocator"/> seeded from <see cref="XisoReader.GetSectorLayout(string)"/>,
/// and the parent table is re-serialized with <see cref="DirectoryEntryTableWriter"/>.
/// Value-only changes to ancestor tables (or the volume header, when the root
/// table moves) are applied as surgical 8-byte record patches — ancestor tables
/// never change size, so the move cascade is exactly one table deep.</item>
/// </list>
/// The image file size never changes: allocations come from free space inside
/// the image, and a clean <see cref="InvalidDataException"/> is thrown when
/// nothing fits. A <c>.old</c> backup of the pre-patch image is written first
/// (an existing backup is kept, not overwritten) unless disabled.
/// </remarks>
public static class XisoPatcher
{
    /// <summary>
    /// Copies a host file or directory into an XISO image: replaces the entry
    /// at <paramref name="internalPath"/> when it exists, or adds it as a new
    /// file/directory when only its parent directory exists. Host directories
    /// are merged recursively (existing subdirectories are merged, existing
    /// files replaced, new entries added).
    /// </summary>
    /// <param name="isoPath">Path to the XISO image (modified in place).</param>
    /// <param name="hostFile">Host file or directory whose contents become the new content.</param>
    /// <param name="internalPath">
    /// Destination path inside the image (e.g. <c>/dir/file.bin</c> or
    /// <c>/dir</c>); case-insensitive, <c>/</c>-separated, like the reader
    /// APIs. A host directory may target <c>/</c> to merge into the root.
    /// </param>
    /// <param name="createBackup">
    /// Write a <c>.old</c> backup of the pre-patch image first (default true).
    /// </param>
    /// <exception cref="FileNotFoundException">The host file/directory does not exist.</exception>
    /// <exception cref="XisoFormatException">The image is not a valid XISO.</exception>
    /// <exception cref="InvalidDataException">
    /// The internal path is malformed, a parent is missing, the target type
    /// conflicts (file versus directory), a host name collides or is invalid,
    /// the image is a compressed container, a GOD container or a split set,
    /// or the data/tables do not fit in free space.
    /// </exception>
    public static void CopyIntoImage(string isoPath, string hostFile, string internalPath,
        bool createBackup = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(isoPath);
        ArgumentException.ThrowIfNullOrEmpty(hostFile);
        ArgumentNullException.ThrowIfNull(internalPath);

        if (XisoImageSource.IsCompressedContainerPath(isoPath) || XisoImageSource.IsCompressedImage(isoPath))
        {
            throw new InvalidDataException(
                $"Cannot patch compressed container '{isoPath}' in place (compressed bytes are not patch-stable); decompress it first.");
        }

        if (StfsSharp.GodHeader.IsGodContainer(isoPath))
        {
            throw new InvalidDataException(
                $"Cannot patch GOD container '{isoPath}' in place; decompress it to ISO first.");
        }

        if (StfsSharp.StfsPackage.IsStfsPackage(isoPath))
        {
            throw new InvalidDataException(
                $"Cannot patch STFS package '{isoPath}' in place; extract it first.");
        }

        if (XisoSplitter.IsSplitPath(isoPath) || SplitIsoFile.IsSplitPath(isoPath))
        {
            throw new InvalidDataException(
                $"Cannot patch split image '{isoPath}' in place; reassemble the image first.");
        }

        if (Directory.Exists(hostFile))
        {
            CopyDirectoryIntoImage(isoPath, hostFile, internalPath, createBackup);
            return;
        }

        if (!File.Exists(hostFile))
            throw new FileNotFoundException($"Host file not found: {hostFile}", hostFile);

        string[] segments = SplitInternalPath(internalPath);
        string fileName = segments[^1];

        VolumeInfo volInfo = XisoReader.GetVolumeInfo(isoPath);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {isoPath}");

        byte[] newData = File.ReadAllBytes(hostFile);
        ApplyXbeMediaPatch(fileName, newData);

        SectorLayout layout = XisoReader.GetSectorLayout(isoPath);
        string canonicalParent = ResolveCanonicalParentPath(isoPath, segments, internalPath);
        EntryInfo? existing = XisoReader.GetEntryInfo(isoPath, internalPath);
        if (existing?.IsDirectory == true)
        {
            throw new InvalidDataException(
                $"Cannot copy file into '{internalPath}': it is a directory in the image.");
        }

        // Sibling entries for the add-new path must be read before the
        // read-write stream below opens (it takes Share.None).
        List<DirectoryEntryTableWriter.DirectoryTableEntry>? siblings = null;
        if (existing == null)
            siblings = ReadSiblingEntries(isoPath, layout, canonicalParent);

        if (createBackup)
        {
            // Keep the first backup: overwriting a previous `.old` would
            // destroy the true pre-patch original (BUG-LIB-027).
            string backupPath = isoPath + ".old";
            if (!File.Exists(backupPath))
                File.Copy(isoPath, backupPath);
        }

        using FileStream fs = new(
            isoPath,
            new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                BufferSize = 65536,
            });

        if (existing != null)
        {
            ReplaceFile(fs, layout, volInfo.DiscLseek, canonicalParent, fileName, existing, newData,
                isoPath, internalPath);
        }
        else
        {
            AddFile(fs, isoPath, layout, volInfo.DiscLseek, canonicalParent, fileName, newData,
                siblings!, internalPath);
        }
    }

    private static List<DirectoryEntryTableWriter.DirectoryTableEntry> ReadSiblingEntries(
        string isoPath, SectorLayout layout, string canonicalParent)
    {
        Dictionary<string, uint> dirSizes = layout.Entries.Where(static e => e.IsDirectory)
            .ToDictionary(static e => e.Path, static e => e.FileSize, StringComparer.Ordinal);

        List<DirectoryEntryTableWriter.DirectoryTableEntry> siblings = new();
        foreach (EntryInfo e in XisoReader.ListDirectory(isoPath, canonicalParent))
        {
            siblings.Add(new DirectoryEntryTableWriter.DirectoryTableEntry(
                e.Name,
                e.IsDirectory,
                e.StartSector,
                e.IsDirectory ? dirSizes[JoinPath(canonicalParent, e.Name)] : e.FileSize,
                // BUG-LIB-034: keep the source attribute bits so the rewritten
                // table preserves RO/HID/SYS instead of normalizing to Archive.
                e.Attributes));
        }

        return siblings;
    }

    private static void ReplaceFile(FileStream fs, SectorLayout layout, long discLseek,
        string canonicalParent, string fileName, EntryInfo existing, byte[] newData,
        string isoPath, string internalPath)
    {
        FileSectorExtent parent = FindDirExtent(layout, canonicalParent, internalPath);
        uint oldSectors = existing.FileSize == 0
            ? 0u
            : (uint)(((ulong)existing.FileSize + Constants.SectorSize - 1) / Constants.SectorSize);
        uint need = SectorAllocator.RequiredSectors((ulong)newData.Length);
        SectorAllocator allocator = SectorAllocator.FromLayout(layout);

        uint target;
        if (need > oldSectors)
        {
            target = AllocateOrThrow(allocator, layout, need, (ulong)newData.Length, isoPath);
            WriteSectors(fs, discLseek, target, newData, need);
        }
        else
        {
            target = existing.StartSector;
            // need == oldSectors == 0: the old StartSector dangles (writer convention
            // for empty files) — FileSize 0 is never dereferenced, so touch nothing.
            if (oldSectors > 0)
                WriteSectors(fs, discLseek, target, newData, oldSectors);
        }

        PatchEntryRecord(fs, discLseek, parent, fileName, target, (uint)newData.Length,
            canonicalParent);

        if (need > oldSectors && oldSectors > 0)
            WipeSectors(fs, discLseek, existing.StartSector, oldSectors);
    }

    private static void AddFile(FileStream fs, string isoPath, SectorLayout layout, long discLseek,
        string canonicalParent, string fileName, byte[] newData,
        List<DirectoryEntryTableWriter.DirectoryTableEntry> siblings, string internalPath)
    {
        FileSectorExtent parent = FindDirExtent(layout, canonicalParent, internalPath);

        List<DirectoryEntryTableWriter.DirectoryTableEntry> tableEntries = new(siblings);

        SectorAllocator allocator = SectorAllocator.FromLayout(layout);
        uint dataSector = AllocateOrThrow(allocator, layout,
            SectorAllocator.RequiredSectors((ulong)newData.Length), (ulong)newData.Length, isoPath);
        tableEntries.Add(new DirectoryEntryTableWriter.DirectoryTableEntry(
            fileName, false, dataSector, (uint)newData.Length));

        AvlNode? table;
        try
        {
            table = DirectoryEntryTableWriter.BuildTable(tableEntries);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException(
                $"Cannot copy into '{internalPath}': {ex.Message}", ex);
        }

        uint newTableSize = DirectoryEntryTableWriter.ComputeTableSize(table);
        byte[] tableBytes = DirectoryEntryTableWriter.SerializeTable(table);
        uint tableSectors = (uint)(tableBytes.Length / Constants.SectorSize);

        bool moved = tableSectors > parent.SectorCount;
        uint tableTarget = moved
            ? AllocateOrThrow(allocator, layout, tableSectors, (ulong)tableBytes.Length, isoPath)
            : parent.StartSector;

        if (newData.Length > 0)
        {
            WriteSectors(fs, discLseek, dataSector, newData,
                SectorAllocator.RequiredSectors((ulong)newData.Length));
        }

        long tableAbs = discLseek + ((long)tableTarget * Constants.SectorSize);
        fs.Seek(tableAbs, SeekOrigin.Begin);
        fs.Write(tableBytes, 0, tableBytes.Length);
        if (!moved)
        {
            // Same allocation, possibly fewer bytes: 0xFF-fill the stale tail.
            WipeRange(fs, tableAbs + tableBytes.Length,
                ((long)parent.SectorCount * Constants.SectorSize) - tableBytes.Length);
        }

        // Record the new table size even when the table stayed in place: every
        // bounded walker trusts the recorded size, so a stale value would make
        // the appended entry unreachable.
        if (canonicalParent.Equals("/", StringComparison.Ordinal))
        {
            // Header base follows the layout: standard sector-32 images keep
            // HeaderOffset; rebuilt sector-0 images carry the header at offset 0.
            long headerBase = layout.Volume.DiscLseek +
                              ((long)layout.Volume.DescriptorSector * Constants.SectorSize);
            PatchVolumeHeaderRoot(fs, headerBase, tableTarget, newTableSize);
        }
        else
        {
            string grandparentPath = canonicalParent[..canonicalParent.LastIndexOf('/')];
            if (grandparentPath.Length == 0)
                grandparentPath = "/";
            FileSectorExtent grandparent = FindDirExtent(layout, grandparentPath, internalPath);
            string parentName = canonicalParent[(canonicalParent.LastIndexOf('/') + 1)..];
            uint rounded = newTableSize +
                           ((Constants.SectorSize - (newTableSize % Constants.SectorSize)) % Constants.SectorSize);
            PatchEntryRecord(fs, discLseek, grandparent, parentName, tableTarget, rounded,
                grandparentPath);
        }

        if (moved && parent.SectorCount > 0)
            WipeSectors(fs, discLseek, parent.StartSector, parent.SectorCount);
    }

    private static uint AllocateOrThrow(SectorAllocator allocator, SectorLayout layout,
        uint sectors, ulong bytes, string isoPath)
    {
        try
        {
            return allocator.AllocateContiguous(sectors);
        }
        catch (InvalidOperationException ex)
        {
            ulong free = 0;
            foreach (SectorRange range in layout.FreeRanges)
                free += range.SectorCount;
            throw new InvalidDataException(
                $"Not enough free space in '{isoPath}': need {sectors} sectors " +
                $"({bytes} bytes) but only {free} sectors are free.", ex);
        }
    }

    private static FileSectorExtent FindDirExtent(SectorLayout layout, string dirPath,
        string internalPath)
    {
        foreach (FileSectorExtent e in layout.Entries)
        {
            if (e.IsDirectory && e.Path.Equals(dirPath, StringComparison.Ordinal))
                return e;
        }

        throw new InvalidDataException($"Path not found in XISO: {internalPath}");
    }

    private static string ResolveCanonicalParentPath(string isoPath, string[] segments,
        string internalPath)
    {
        // Rebuild the parent path with on-disk casing so it matches SectorLayout
        // extent paths (which use disk case, unlike the case-insensitive lookup).
        if (segments.Length == 1)
            return "/";

        string current = "/";
        foreach (string seg in segments[..^1])
        {
            string? match = null;
            foreach (EntryInfo e in XisoReader.ListDirectory(isoPath, current))
            {
                if (e.IsDirectory && string.Equals(e.Name, seg, StringComparison.OrdinalIgnoreCase))
                {
                    match = e.Name;
                    break;
                }
            }

            if (match == null)
                throw new InvalidDataException($"Path not found in XISO: {internalPath}");
            current = current.Equals("/", StringComparison.Ordinal) ? "/" + match : current + "/" + match;
        }

        return current;
    }

    private static string[] SplitInternalPath(string internalPath, bool allowRoot = false)
    {
        string[] segments = internalPath.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            if (allowRoot)
                return segments;

            throw new InvalidDataException(
                $"Invalid internal path '{internalPath}': must name a file inside the image " +
                "(e.g. /dir/file.bin).");
        }

        foreach (string seg in segments)
        {
            if (seg is "." or "..")
            {
                throw new InvalidDataException(
                    $"Invalid internal path '{internalPath}': '.' and '..' are not allowed.");
            }

            if (seg.Contains('\\'))
            {
                throw new InvalidDataException(
                    $"Invalid internal path '{internalPath}': entry name '{seg}' contains " +
                    "'\\', which is not allowed in XISO directory entries.");
            }

            if (seg.Length > Constants.FilenameMaxChars)
            {
                throw new InvalidDataException(
                    $"Invalid internal path '{internalPath}': entry name '{seg}' exceeds " +
                    $"{Constants.FilenameMaxChars} characters.");
            }

            foreach (char c in seg)
            {
                if (c > 0xFF)
                {
                    throw new InvalidDataException(
                        $"Invalid internal path '{internalPath}': entry name '{seg}' is not " +
                        "Latin-1 encodable.");
                }
            }
        }

        return segments;
    }

    private static void ApplyXbeMediaPatch(string fileName, byte[] data)
    {
        // Same gate and byte edit as XisoWriter.WriteFileData: patch every occurrence
        // of the media-enable pattern so a copied-in .xbe boots like a packed one.
        if (!Logger.MediaEnable || fileName.Length < 4 ||
            !string.Equals(fileName[^4..], ".xbe", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        BoyerMoore bm = new(Constants.MediaEnable);
        bm.Init();
        int pos = 0;
        while (pos < data.Length)
        {
            int found = bm.Search(data, pos, data.Length - pos);
            if (found < 0)
                break;
            data[found + Constants.MediaEnableBytePos] = Constants.MediaEnableByte;
            pos = found + Constants.MediaEnableLength;
        }
    }

    private static void PatchEntryRecord(FileStream fs, long discLseek, FileSectorExtent table,
        string entryName, uint newStartSector, uint newFileSize, string contextPath)
    {
        long tableAbs = discLseek + ((long)table.StartSector * Constants.SectorSize);
        long recordAbs = FindEntryRecordOffset(fs, tableAbs, entryName, contextPath);
        // StartSector field: record is lOffset(2) + rOffset(2) + StartSector(4) + FileSize(4) + ...
        fs.Seek(recordAbs + 4, SeekOrigin.Begin);
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(buf[..4], newStartSector);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[4..], newFileSize);
        fs.Write(buf);
    }

    private static void PatchVolumeHeaderRoot(FileStream fs, long headerBase, uint rootSector,
        uint rootSize)
    {
        // Same field offsets the reader uses (volume header + 20/+ 24).
        fs.Seek(headerBase + Constants.HeaderDataLength, SeekOrigin.Begin);
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(buf[..4], rootSector);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[4..], rootSize);
        fs.Write(buf);
    }

    private static void WriteSectors(FileStream fs, long discLseek, uint startSector, byte[] data,
        uint spanSectors)
    {
        long spanBytes = (long)spanSectors * Constants.SectorSize;
        if (data.Length > spanBytes)
            throw new ArgumentException("Data does not fit the sector span.", nameof(data));
        fs.Seek(discLseek + ((long)startSector * Constants.SectorSize), SeekOrigin.Begin);
        if (data.Length > 0)
            fs.Write(data, 0, data.Length);
        WipeRange(fs, fs.Position, spanBytes - data.Length);
    }

    private static void WipeSectors(FileStream fs, long discLseek, uint startSector, uint sectors) =>
        WipeRange(fs, discLseek + ((long)startSector * Constants.SectorSize),
            (long)sectors * Constants.SectorSize);

    private static void WipeRange(FileStream fs, long absStart, long length)
    {
        if (length <= 0)
            return;
        fs.Seek(absStart, SeekOrigin.Begin);
        byte[] chunk = new byte[(int)Math.Min(length, 65536)];
        Array.Fill(chunk, Constants.PadByte);
        while (length > 0)
        {
            int n = (int)Math.Min(length, chunk.Length);
            fs.Write(chunk, 0, n);
            length -= n;
        }
    }

    private static long FindEntryRecordOffset(FileStream fs, long tableAbs,
        string entryName, string contextPath)
    {
        // Preorder AVL walk identical to the reader's ReadDirectoryEntries
        // (right pushed before left; same sentinels and hardening), returning the
        // absolute offset of the first case-insensitive name match — the same
        // record GetEntryInfo resolves, so the patch hits the right entry.
        Stack<long> stack = new();
        stack.Push(0);
        HashSet<long> visited = new();

        Span<byte> shortBuf = stackalloc byte[2];
        Span<byte> intBuf = stackalloc byte[4];
        Span<byte> byteBuf = stackalloc byte[1];
        Span<byte> headerRest = stackalloc byte[12];

        while (stack.Count > 0)
        {
            long offset = stack.Pop();
            long absOffset = tableAbs + offset;
            if (absOffset < tableAbs || absOffset >= fs.Length)
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{contextPath}': child offset {offset} (seek {absOffset}) " +
                    $"points outside the image (table at {tableAbs}, length {fs.Length}).");
            }

            if (!visited.Add(absOffset))
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{contextPath}': directory cycle detected — entry at offset {absOffset} was already visited.");
            }

            if (visited.Count > Constants.MaxTocEntriesPerTable)
            {
                throw new XisoFormatException(
                    $"invalid TOC entry at '{contextPath}': too many entries in one directory table " +
                    $"(>{Constants.MaxTocEntriesPerTable}, possible corrupt offset chain).");
            }

            fs.Seek(absOffset, SeekOrigin.Begin);
            ReadExact(fs, shortBuf);
            ushort lOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);
            if (lOffset == Constants.PadShort && offset == 0)
                continue;

            if (lOffset == Constants.EmptyDirectorySentinel && offset == 0)
            {
                long peekPos = fs.Position;
                bool isAllZeros;
                try
                {
                    ReadExact(fs, headerRest);
                    isAllZeros = headerRest[0] == 0 && headerRest[1] == 0 && headerRest[2] == 0 &&
                                 headerRest[3] == 0 && headerRest[4] == 0 && headerRest[5] == 0 &&
                                 headerRest[6] == 0 && headerRest[7] == 0 && headerRest[8] == 0 &&
                                 headerRest[9] == 0 && headerRest[10] == 0 && headerRest[11] == 0;
                }
                catch
                {
                    isAllZeros = false;
                }

                fs.Seek(peekPos, SeekOrigin.Begin);
                if (isAllZeros)
                    continue;
            }

            ReadExact(fs, shortBuf);
            ushort rOffset = BinaryPrimitives.ReadUInt16LittleEndian(shortBuf);
            ReadExact(fs, intBuf);
            ReadExact(fs, intBuf);
            ReadExact(fs, byteBuf);
            ReadExact(fs, byteBuf);
            byte filenameLength = byteBuf[0];

            byte[] nameBuf = new byte[filenameLength];
            ReadExact(fs, nameBuf);
            string filename = Latin1Encoding.Instance.GetString(nameBuf);

            if (!string.Equals(filename, ".", StringComparison.Ordinal) &&
                !string.Equals(filename, "..", StringComparison.Ordinal) &&
                string.Equals(filename, entryName, StringComparison.OrdinalIgnoreCase))
            {
                return absOffset;
            }

            if (rOffset != 0 && rOffset != Constants.PadShort)
                stack.Push((long)rOffset * Constants.DwordSize);
            if (lOffset != 0 && lOffset != Constants.PadShort)
                stack.Push((long)lOffset * Constants.DwordSize);
        }

        throw new InvalidDataException(
            $"Cannot patch '{contextPath}': entry '{entryName}' not found in its directory table.");
    }

    private static void ReadExact(FileStream fs, Span<byte> buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = fs.Read(buffer[read..]);
            if (n <= 0)
                throw new EndOfStreamException("Unexpected end of image while reading a directory table.");
            read += n;
        }
    }

    private sealed class PatchNode
    {
        public required string Name { get; init; }
        public bool IsDirectory { get; init; }
        public bool IsExisting { get; init; }
        public required string CanonicalPath { get; init; }
        public PatchNode? Parent { get; init; }
        public byte Attributes { get; init; }
        public uint StartSector { get; set; }
        public uint FileSize { get; set; }
        public uint OriginalStartSector { get; init; }
        public uint OriginalSectorCount { get; init; }
        public Dictionary<string, PatchNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool ChildrenLoaded { get; set; }
        public bool TableDirty { get; set; }
        public string? HostFile { get; set; }
    }

    private sealed record FileWritePlan(PatchNode Node, string HostFile, uint TargetSector, uint SpanSectors);

    private sealed record TableWritePlan(byte[] Bytes, uint TargetSector, uint ReuseSpanSectors);

    private sealed record SectorWipe(uint StartSector, uint SectorCount);

    private static void CopyDirectoryIntoImage(string isoPath, string hostDirectory,
        string internalPath, bool createBackup)
    {
        VolumeInfo volInfo = XisoReader.GetVolumeInfo(isoPath);
        if (!volInfo.IsValid)
            throw new XisoFormatException($"Not a valid XISO: {isoPath}");

        string[] segments = SplitInternalPath(internalPath, allowRoot: true);
        SectorLayout layout = XisoReader.GetSectorLayout(isoPath);
        Dictionary<string, FileSectorExtent> dirExtents = layout.Entries
            .Where(static e => e.IsDirectory)
            .ToDictionary(static e => e.Path, StringComparer.Ordinal);

        PatchNode root = LoadRootNode(layout);
        PatchNode target;
        if (segments.Length == 0)
        {
            LoadDirectoryChildren(isoPath, dirExtents, root);
            target = root;
        }
        else
        {
            PatchNode current = root;
            LoadDirectoryChildren(isoPath, dirExtents, current);
            foreach (string segment in segments[..^1])
            {
                if (!current.Children.TryGetValue(segment, out PatchNode? next))
                    throw new InvalidDataException($"Path not found in XISO: {internalPath}");
                if (!next.IsDirectory)
                    throw new InvalidDataException(
                        $"Path not found in XISO: {internalPath} ('{next.CanonicalPath}' is not a directory).");
                LoadDirectoryChildren(isoPath, dirExtents, next);
                current = next;
            }

            string leaf = segments[^1];
            if (current.Children.TryGetValue(leaf, out PatchNode? existing))
            {
                if (!existing.IsDirectory)
                    throw new InvalidDataException(
                        $"Cannot copy directory into '{internalPath}': it is a file in the image.");
                LoadDirectoryChildren(isoPath, dirExtents, existing);
                target = existing;
            }
            else
            {
                PatchNode created = new()
                {
                    Name = leaf,
                    IsDirectory = true,
                    IsExisting = false,
                    CanonicalPath = JoinPath(current.CanonicalPath, leaf),
                    Parent = current,
                    TableDirty = true,
                    ChildrenLoaded = true,
                };
                _ = ProcessHostDirectory(created, hostDirectory, isoPath, dirExtents);
                current.Children.Add(created.Name, created);
                current.TableDirty = true;
                MarkAncestorsDirty(current);
                target = created;
            }
        }

        // Existing targets may be unchanged (e.g. an empty host directory
        // merged into an existing directory); new targets were processed above.
        if (target.IsExisting && ProcessHostDirectory(target, hostDirectory, isoPath, dirExtents))
        {
            target.TableDirty = true;
            MarkAncestorsDirty(target);
        }

        if (!root.TableDirty)
            return;

        SectorAllocator allocator = SectorAllocator.FromLayout(layout);
        List<FileWritePlan> fileWrites = new();
        List<TableWritePlan> tableWrites = new();
        List<SectorWipe> wipes = new();
        PlanFileWrites(root, isoPath, layout, allocator, fileWrites, wipes);
        PlanDirectoryTables(root, isoPath, layout, allocator, tableWrites, wipes);

        foreach (FileWritePlan write in fileWrites)
        {
            FileInfo info = new(write.HostFile);
            if (!info.Exists)
                throw new FileNotFoundException($"Host file not found: {write.HostFile}", write.HostFile);
            if (info.Length != write.Node.FileSize)
            {
                throw new IOException(
                    $"Host file '{write.HostFile}' changed size while copying into the image " +
                    $"(expected {write.Node.FileSize} bytes, now {info.Length}).");
            }
        }

        if (createBackup)
        {
            string backupPath = isoPath + ".old";
            if (!File.Exists(backupPath))
                File.Copy(isoPath, backupPath);
        }

        long discLseek = layout.Volume.DiscLseek;
        using FileStream fs = new(
            isoPath,
            new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                BufferSize = 65536,
            });

        foreach (FileWritePlan write in fileWrites)
        {
            byte[] data = File.ReadAllBytes(write.HostFile);
            if (data.Length != write.Node.FileSize)
            {
                throw new IOException(
                    $"Host file '{write.HostFile}' changed size while copying into the image.");
            }

            ApplyXbeMediaPatch(write.Node.Name, data);
            if (data.Length > 0 || write.SpanSectors > 0)
                WriteSectors(fs, discLseek, write.TargetSector, data, write.SpanSectors);
        }

        foreach (TableWritePlan table in tableWrites)
        {
            long tableAbs = discLseek + ((long)table.TargetSector * Constants.SectorSize);
            fs.Seek(tableAbs, SeekOrigin.Begin);
            fs.Write(table.Bytes, 0, table.Bytes.Length);
            if (table.ReuseSpanSectors > 0)
            {
                WipeRange(fs, tableAbs + table.Bytes.Length,
                    ((long)table.ReuseSpanSectors * Constants.SectorSize) - table.Bytes.Length);
            }
        }

        if (root.TableDirty)
        {
            long headerBase = discLseek +
                              ((long)layout.Volume.DescriptorSector * Constants.SectorSize);
            PatchVolumeHeaderRoot(fs, headerBase, root.StartSector, root.FileSize);
        }

        foreach (SectorWipe wipe in wipes)
            WipeSectors(fs, discLseek, wipe.StartSector, wipe.SectorCount);
    }

    private static PatchNode LoadRootNode(SectorLayout layout)
    {
        FileSectorExtent? rootExtent = layout.Entries.FirstOrDefault(static e =>
            e.IsDirectory && e.Path.Equals("/", StringComparison.Ordinal));
        if (rootExtent is null)
            throw new XisoFormatException("Image layout has no root directory extent.");

        return new PatchNode
        {
            Name = string.Empty,
            IsDirectory = true,
            IsExisting = true,
            CanonicalPath = "/",
            StartSector = rootExtent.StartSector,
            FileSize = rootExtent.FileSize,
            OriginalStartSector = rootExtent.StartSector,
            OriginalSectorCount = rootExtent.SectorCount,
        };
    }

    private static void LoadDirectoryChildren(string isoPath,
        IReadOnlyDictionary<string, FileSectorExtent> dirExtents, PatchNode node)
    {
        if (node.ChildrenLoaded)
            return;

        foreach (EntryInfo entry in XisoReader.ListDirectory(isoPath, node.CanonicalPath))
        {
            string childPath = JoinPath(node.CanonicalPath, entry.Name);
            PatchNode child;
            if (entry.IsDirectory)
            {
                if (!dirExtents.TryGetValue(childPath, out FileSectorExtent? extent))
                {
                    extent = dirExtents.Values.FirstOrDefault(e =>
                        string.Equals(e.Path, childPath, StringComparison.OrdinalIgnoreCase));
                    if (extent is null)
                    {
                        throw new XisoFormatException(
                            $"Directory extent for '{childPath}' is missing from the image layout.");
                    }
                }

                child = new PatchNode
                {
                    Name = entry.Name,
                    IsDirectory = true,
                    IsExisting = true,
                    CanonicalPath = childPath,
                    Parent = node,
                    Attributes = entry.Attributes,
                    StartSector = extent.StartSector,
                    FileSize = extent.FileSize,
                    OriginalStartSector = extent.StartSector,
                    OriginalSectorCount = extent.SectorCount,
                };
            }
            else
            {
                uint sectors = entry.FileSize == 0
                    ? 0u
                    : (uint)(((ulong)entry.FileSize + Constants.SectorSize - 1) / Constants.SectorSize);
                child = new PatchNode
                {
                    Name = entry.Name,
                    IsDirectory = false,
                    IsExisting = true,
                    CanonicalPath = childPath,
                    Parent = node,
                    Attributes = entry.Attributes,
                    StartSector = entry.StartSector,
                    FileSize = entry.FileSize,
                    OriginalStartSector = entry.StartSector,
                    OriginalSectorCount = sectors,
                };
            }

            if (!node.Children.TryAdd(entry.Name, child))
            {
                throw new XisoFormatException(
                    $"Duplicate case-insensitive directory entry '{entry.Name}' under '{node.CanonicalPath}'.");
            }
        }

        node.ChildrenLoaded = true;
    }

    private static bool ProcessHostDirectory(PatchNode node, string hostDirectory, string isoPath,
        IReadOnlyDictionary<string, FileSectorExtent> dirExtents)
    {
        string[] hostEntries = Directory.GetFileSystemEntries(hostDirectory);
        Array.Sort(hostEntries, StringComparer.Ordinal);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        bool changed = false;

        foreach (string entryPath in hostEntries)
        {
            string name = Path.GetFileName(entryPath);
            if (string.IsNullOrEmpty(name))
                continue;

            if (!seen.Add(name))
            {
                throw new InvalidDataException(
                    $"Cannot copy directory '{hostDirectory}': entries collide case-insensitively on '{name}'.");
            }

            ValidateDirectoryEntryName(name, entryPath);
            FileAttributes attributes = File.GetAttributes(entryPath);
            bool isDirectory = (attributes & FileAttributes.Directory) != FileAttributes.None;
            bool isLink = (attributes & FileAttributes.ReparsePoint) != FileAttributes.None;

            if (isDirectory && isLink)
            {
                Logger.LogErr(
                    $"warning: skipping directory link '{entryPath}' (links are not copied into images).\n");
                continue;
            }

            if (isDirectory)
            {
                if (node.Children.TryGetValue(name, out PatchNode? existing))
                {
                    if (!existing.IsDirectory)
                    {
                        throw new InvalidDataException(
                            $"Cannot copy directory '{entryPath}' over file '{existing.CanonicalPath}' in the image.");
                    }

                    LoadDirectoryChildren(isoPath, dirExtents, existing);
                    if (ProcessHostDirectory(existing, entryPath, isoPath, dirExtents))
                    {
                        existing.TableDirty = true;
                        changed = true;
                    }
                }
                else
                {
                    PatchNode created = new()
                    {
                        Name = name,
                        IsDirectory = true,
                        IsExisting = false,
                        CanonicalPath = JoinPath(node.CanonicalPath, name),
                        Parent = node,
                        TableDirty = true,
                        ChildrenLoaded = true,
                    };
                    _ = ProcessHostDirectory(created, entryPath, isoPath, dirExtents);
                    node.Children.Add(created.Name, created);
                    changed = true;
                }
            }
            else
            {
                long length;
                using (FileStream probe = new(entryPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    length = probe.Length;
                }

                if (length > uint.MaxValue)
                    throw new XisoFileTooLargeException(name, length);

                if (node.Children.TryGetValue(name, out PatchNode? existing))
                {
                    if (existing.IsDirectory)
                    {
                        throw new InvalidDataException(
                            $"Cannot copy file '{entryPath}' over directory '{existing.CanonicalPath}' in the image.");
                    }

                    existing.HostFile = entryPath;
                    existing.FileSize = (uint)length;
                    changed = true;
                }
                else
                {
                    PatchNode created = new()
                    {
                        Name = name,
                        IsDirectory = false,
                        IsExisting = false,
                        CanonicalPath = JoinPath(node.CanonicalPath, name),
                        Parent = node,
                        FileSize = (uint)length,
                        HostFile = entryPath,
                    };
                    node.Children.Add(created.Name, created);
                    changed = true;
                }
            }
        }

        if (changed)
            node.TableDirty = true;

        return changed;
    }

    private static void PlanFileWrites(PatchNode node, string isoPath, SectorLayout layout,
        SectorAllocator allocator, List<FileWritePlan> writes, List<SectorWipe> wipes)
    {
        if (node.IsDirectory)
        {
            if (!node.ChildrenLoaded)
                return;

            foreach (PatchNode child in node.Children.Values.OrderBy(static c => c.Name, StringComparer.Ordinal))
                PlanFileWrites(child, isoPath, layout, allocator, writes, wipes);
            return;
        }

        if (node.HostFile is null)
            return;

        uint need = SectorAllocator.RequiredSectors(node.FileSize);
        if (!node.IsExisting)
        {
            uint target = AllocateOrThrow(allocator, layout, need, node.FileSize, isoPath);
            node.StartSector = target;
            writes.Add(new FileWritePlan(node, node.HostFile, target, need));
            return;
        }

        uint oldSectors = node.OriginalSectorCount;
        if (need > oldSectors)
        {
            uint target = AllocateOrThrow(allocator, layout, need, node.FileSize, isoPath);
            node.StartSector = target;
            writes.Add(new FileWritePlan(node, node.HostFile, target, need));
            if (oldSectors > 0)
                wipes.Add(new SectorWipe(node.OriginalStartSector, oldSectors));
        }
        else
        {
            node.StartSector = node.OriginalStartSector;
            writes.Add(new FileWritePlan(node, node.HostFile, node.OriginalStartSector, oldSectors));
        }
    }

    private static void PlanDirectoryTables(PatchNode node, string isoPath, SectorLayout layout,
        SectorAllocator allocator, List<TableWritePlan> writes, List<SectorWipe> wipes)
    {
        if (!node.IsDirectory)
            return;

        if (node.ChildrenLoaded)
        {
            foreach (PatchNode child in node.Children.Values.OrderBy(static c => c.Name, StringComparer.Ordinal))
            {
                if (child.IsDirectory && (child.TableDirty || !child.IsExisting))
                    PlanDirectoryTables(child, isoPath, layout, allocator, writes, wipes);
            }
        }

        if (!node.TableDirty)
            return;

        List<DirectoryEntryTableWriter.DirectoryTableEntry> entries = new();
        if (node.ChildrenLoaded)
        {
            foreach (PatchNode child in node.Children.Values)
            {
                entries.Add(new DirectoryEntryTableWriter.DirectoryTableEntry(
                    child.Name, child.IsDirectory, child.StartSector, child.FileSize, child.Attributes));
            }
        }

        AvlNode? table;
        try
        {
            table = DirectoryEntryTableWriter.BuildTable(entries);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException(
                $"Cannot copy into '{node.CanonicalPath}': {ex.Message}", ex);
        }

        uint tableSize = DirectoryEntryTableWriter.ComputeTableSize(table);
        byte[] tableBytes = DirectoryEntryTableWriter.SerializeTable(table);
        uint sectors = (uint)(tableBytes.Length / Constants.SectorSize);
        uint target;
        uint reuseSpan = 0;
        if (node.IsExisting && sectors <= node.OriginalSectorCount)
        {
            target = node.OriginalStartSector;
            reuseSpan = node.OriginalSectorCount;
        }
        else
        {
            target = AllocateOrThrow(allocator, layout, sectors, (ulong)tableBytes.Length, isoPath);
            if (node.IsExisting && node.OriginalSectorCount > 0)
                wipes.Add(new SectorWipe(node.OriginalStartSector, node.OriginalSectorCount));
        }

        node.StartSector = target;
        node.FileSize = tableSize;
        writes.Add(new TableWritePlan(tableBytes, target, reuseSpan));
    }

    private static void MarkAncestorsDirty(PatchNode node)
    {
        for (PatchNode? cursor = node; cursor is not null; cursor = cursor.Parent)
            cursor.TableDirty = true;
    }

    private static void ValidateDirectoryEntryName(string name, string contextPath)
    {
        if (name.Length is 0 or > Constants.FilenameMaxChars)
        {
            throw new InvalidDataException(
                $"Cannot copy '{contextPath}': directory entry name '{name}' must be " +
                $"1-{Constants.FilenameMaxChars} characters.");
        }

        if (name.Contains('/') || name.Contains('\\'))
        {
            throw new InvalidDataException(
                $"Cannot copy '{contextPath}': directory entry name '{name}' contains a path separator.");
        }

        foreach (char c in name)
        {
            if (c > 0xFF)
            {
                throw new InvalidDataException(
                    $"Cannot copy '{contextPath}': directory entry name '{name}' contains " +
                    $"U+{(int)c:X4}, which is outside the Latin-1/Windows-1252 range XDVDFS stores.");
            }
        }
    }

    private static string JoinPath(string dir, string name) =>
        dir.Equals("/", StringComparison.Ordinal) ? "/" + name : dir + "/" + name;
}
