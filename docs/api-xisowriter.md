# XisoWriter API

`XisoWriter` (`XISOSharp` namespace) is a **static class** providing image creation and
rewriting — plus ordered **build-image remapping** (`RemapFilesystem` → `CreateFromRemapTree`) and the underlying writer for **CISO** (`CisoWriter`). It builds an AVL directory tree from a local file system (create mode), from an existing image (rewrite mode), or from remapped host→image rules (xdvdfs parity), then writes the image in
three passes.

- [CreateXiso](#createxiso)
- [CreateXisoAsync](#createxisoasync)
- [Explicit sector-layout packing](#explicit-sector-layout-packing)
- [Rewrite mode](#rewrite-mode)
- [Exclusion patterns](#exclusion-patterns)
- [Progress reporting](#progress-reporting)
- [SectorAllocator](#sectorallocator)
- [Deterministic output](#deterministic-output)

## CreateXiso / PackFromDirectory

```csharp
public static int PackFromDirectory(
    string sourceDirectory,
    string outputIsoPath,
    IReadOnlyList<string>? excludePatterns = null,
    ProgressCallback? progressCallback = null,
    CancellationToken cancellationToken = default,
    IProgress<ProgressInfo>? progress = null,
    ulong? fileTime = null,
    XisoLayoutSpec? layout = null,
    XisoLogOptions? log = null)

public static async Task<int> PackFromDirectoryAsync(
    string sourceDirectory,
    string outputIsoPath,
    IReadOnlyList<string>? excludePatterns = null,
    ProgressCallback? progressCallback = null,
    CancellationToken cancellationToken = default,
    IProgress<ProgressInfo>? progress = null,
    ulong? fileTime = null,
    XisoLayoutSpec? layout = null,
    XisoLogOptions? log = null)
```

`PackFromDirectory` is the convenience form of `CreateXiso` for packing a directory
into an ISO with a 1:1 mapping: it takes a single output ISO path (creating the
output directory as needed) instead of separate directory/name arguments. Repacking an
existing ISO is `XisoReader.Rewrite` (the CLI's `--pack <iso>` maps to it).

### Source filesystem overloads (1.8)

```csharp
public static int PackFromDirectory(
    ISourceFilesystem sourceFilesystem,
    string sourceRoot,
    string outputIsoPath,
    IReadOnlyList<string>? excludePatterns = null,
    ProgressCallback? progressCallback = null,
    CancellationToken cancellationToken = default,
    IProgress<ProgressInfo>? progress = null,
    ulong? fileTime = null,
    XisoLayoutSpec? layout = null,
    XisoLogOptions? log = null)

public static int CreateXiso(
    ISourceFilesystem sourceFilesystem,
    string sourceRoot,
    string? outputDirectory,
    out string? outIsoPath,
    string? inName,
    ProgressCallback? progressCallback = null,
    CancellationToken cancellationToken = default,
    IReadOnlyList<string>? excludePatterns = null,
    IProgress<ProgressInfo>? progress = null,
    ulong? fileTime = null,
    XisoLayoutSpec? layout = null,
    XisoLogOptions? log = null)
```

`sourceRoot` is root-relative (`""` for the store root); entries are enumerated
with `EnumerateEntries` and read with `OpenRead`, so no host source path is
required. `MemoryFilesystem` implements `ISourceFilesystem` directly. Async
variants (`PackFromDirectoryAsync`) accept the same arguments. Outputs are
byte-identical to packing an equivalent host directory. Every local, stream,
device and source-filesystem overload accepts an optional `XisoLogOptions? log`
for per-operation sinks and scoped policy overrides (`MediaEnable`,
`RemoveSystemUpdate`, `Quiet`, `RealQuiet`, `Warned`, `XboxDiscLseek`, writers
and forwarding hooks) without touching process-wide `Logger` state.

```csharp
public static int CreateXiso(
    string rootDirectory,
    string? outputDirectory,
    AvlNode? inRoot,
    Stream? sourceStream,
    out string? outIsoPath,
    string? inName,
    ProgressCallback? progressCallback,
    CancellationToken cancellationToken = default,
    int? prependSectors = null,
    IReadOnlyList<string>? excludePatterns = null,
    IProgress<ProgressInfo>? progress = null,
    ulong? fileTime = null,
    long sourceDiscLseek = 0,
    XisoLayoutSpec? layout = null)
```

| Parameter | Meaning |
|---|---|
| `rootDirectory` | Create mode: source directory. Rewrite mode: base name of the output ISO |
| `outputDirectory` | Directory for the output ISO; `null` = current directory |
| `inRoot` | Pre-built AVL tree root; `null` = build the tree from the file system |
| `sourceStream` | Source ISO stream for rewrite mode; `null` for create mode |
| `outIsoPath` | Receives the full path of the created ISO |
| `inName` | Output filename, used verbatim (rooted paths kept as-is); `null` = directory name + `.iso` |
| `progressCallback` | Optional `(currentBytes, totalBytes)` callback during file writes |
| `cancellationToken` | Cancellation support |
| `prependSectors` | Reserve `N` zero-filled sectors before the filesystem (Redump layouts) |
| `excludePatterns` | Glob patterns of files/directories to omit (create mode only) |
| `progress` | Structured progress channel — `IProgress<ProgressInfo>` events (counts, per-entry additions, completion). See [Progress reporting](#progress-reporting) |
| `fileTime` | Fixed FILETIME for the volume descriptor; `null` (default) = current time, or the preserved source timestamp in rewrite mode. See [Deterministic output](#deterministic-output) |
| `layout` | Optional explicit sector layout. Matching files/tables are written at their requested sectors; the rest are allocated first-fit around them. See [Explicit sector-layout packing](#explicit-sector-layout-packing) |

A companion overload with a final `SymlinkMode symlinkMode` parameter applies
the create-time link policy (`Follow` default, `Skip`, `Reject`). The
`PackFromDirectory` overloads have the same companion; `RemapFilesystem.BuildImage`
and `XisoSkeleton.Apply` accept the same mode. CLI: `--symlink-mode`.

Returns 0 on success, 1 on error (permission, I/O, or any exception while writing —
errors are logged and converted to the return code).

Concurrent calls are independent: the source is resolved to absolute host paths,
progress counters are per operation, and no process-wide lock is taken. Creating
never changes the process working directory. A caller-supplied `inRoot` without
`HostPath` is resolved once against the caller's CWD.

Throws: `ArgumentOutOfRangeException` for a negative `prependSectors`;
`XisoFileTooLargeException` when a source file exceeds ~4 GB;
`InvalidDataException` when a supplied layout has an overlap, an out-of-range or
too-small extent, a type mismatch, or (text form) a path missing from the source
tree.

**Symlinks (TODO #21):** directory reparse points (symlinks, junctions, mount
points) are skipped with a warning and never descended — XISO has no link
representation, and a cyclic link would otherwise recurse forever. Symlinks to
files are packed normally (target content under the link name). Upstream
`xdvdfs` rejects a symlink *pack root* outright; here the source root itself
is resolved once and may be a link.

## CreateXisoAsync

```csharp
public static async Task<(int Result, string? OutIsoPath)> CreateXisoAsync(
    string rootDirectory,
    string? outputDirectory,
    AvlNode? inRoot,
    Stream? sourceStream,
    string? inName,
    ProgressCallback? progressCallback,
    CancellationToken cancellationToken = default,
    int? prependSectors = null,
    IReadOnlyList<string>? excludePatterns = null,
    IProgress<ProgressInfo>? progress = null,
    ulong? fileTime = null,
    XisoLayoutSpec? layout = null)
```

Async wrapper returning the result code and the output path.

## Explicit sector-layout packing

Explicit layout packing for xdvdfs #49. `XisoLayoutSpec` (in `XISOSharp.Models`) describes
fixed sector extents. Build one from an existing image's layout, from the JSON emitted
by `--sector-layout --json`, or from a compact `path=sector` text file:

```csharp
// From an image's parsed layout (every extent fixed)
SectorLayout layout = XisoReader.GetSectorLayout("game.iso");
XisoLayoutSpec spec = XisoLayoutSpec.FromSectorLayout(layout);

// From --sector-layout --json, or a compact text spec
XisoLayoutSpec fromJson = XisoLayoutSpec.Load("layout.json");
XisoLayoutSpec fromText = XisoLayoutSpec.ParseText("""
    # comments and 0x hex are allowed
    total-sectors=512
    /readme.txt=400
    /sub/game.bin=0x190
    """);

XisoWriter.PackFromDirectory("game_dir", "game.iso", layout: spec);
```

- **Fixed entries** — a path present in both the layout and the source tree is written
  at the layout's `startSector`. A directory table may use a larger reserved extent;
  it fails with `InvalidDataException` when the source entry needs more sectors than
  the layout reserves.
- **Unplaced entries** — source files/tables not in the layout are allocated first-fit
  from `Constants.RootDirectorySector` (`0x108`) around the fixed extents.
- **JSON extra entries** — a non-strict JSON layout may name files the source tree no
  longer has. Their extents are reserved (and logged as a warning) so dynamic
  allocations cannot reuse them.
- **Text extra entries** — the compact form is strict: a declared path missing from
  the source tree is an error (almost always a typo).
- **Validation** — overlaps, extents in the reserved system area (`[0, 33)`), extents
  outside `TotalSectors`, and too-small extents fail before the output is written.
  `TotalSectors` (from `volume.totalSectors` or `total-sectors=`) is preserved; the
  writer still applies its final 64 KiB alignment padding.
- **Prepended partitions** — layout sectors are partition-relative; `prependSectors`
  shifts the physical byte positions without changing the stored sector numbers.
- **Build-image** — `RemapFilesystem.BuildImage(..., layout: spec)` and
  `build-image --layout <file>` apply the same placement to remapped trees.

The CLI exposes this as `--layout <file>` on `-c`, `--pack <dir>` and `build-image`.
See [CLI](cli.md#options) and the Phase 8 tests in `LayoutPackingTests`.

## Rewrite mode

Rewrite mode is normally driven through `XisoReader.Rewrite`, which calls
`CreateXiso` with a pre-built tree:

1. Read the source image and build the AVL tree (`ExtractMode.GenerateAvl`).
2. Call `CreateXiso(rootDirectory: isoName, inRoot: tree, sourceStream: source, …)`.
3. File data is copied from `sourceStream` at the entries' original sectors (plus the
   detected disc offset); the `.xbe` media-enable patch applies as usual.

Because `inRoot` is non-null, the file system is **not** walked and `excludePatterns`
is ignored.

Zero-size directory entries (seen in the wild, e.g. Marvel vs Capcom 2) map to
`AvlNode.EmptySubdirectory` instead of being written back as files — parity with
upstream `extract-xiso` build `202609111233`, which fixed `traverse_xiso()` leaving
`subdirectory` NULL for them.

## Exclusion patterns

`excludePatterns` accepts shell-style globs matched against paths relative to
`rootDirectory` — the same syntax as the CLI's `-X` flag (see
[CLI Reference](cli.md#exclude-patterns)). Matching is handled by
[`GlobMatcher`](api-utilities.md#globmatcher).

- Excluded directories are never recursed into.
- Exclusion is silent (no warnings).
- When `Logger.RemoveSystemUpdate` is `true`, the pattern `**/$SystemUpdate/**` is
  implicitly prepended — this is how the CLI's `-s` flag maps onto create mode.

```csharp
XisoWriter.CreateXiso(src, outDir, null, null, out _, "game.iso", null,
    excludePatterns: ["**/*.tmp", "**/node_modules/**"]);
```

## Progress reporting

The optional `progressCallback` receives cumulative written bytes. `Logger.TotalFiles`
and `Logger.TotalBytes` additionally track per-operation totals, and
`Logger.TotalFilesAllIsos` / `Logger.TotalBytesAllIsos` accumulate across operations.

### Structured progress (`IProgress<ProgressInfo>`)

For UI progress bars and tree views, pass an `IProgress<ProgressInfo>` channel. Events
are delivered synchronously in order:

| Event (`ProgressInfoType`) | Payload | When |
|---|---|---|
| `FileCount` / `DirCount` | `Count` (totals) | Before writing starts. `DirCount` counts directory entries only (the image root `/` itself is not counted) |
| `DirAdded` | `Path` (e.g. `"/subdir"`), `Sector` | When each directory's write begins (parent before children; includes the root `/`) |
| `FileAdded` | `Path`, `Sector`, `Size` (written bytes) | After each file's data is written |
| `FileProgress` | `Path`, `Sector`, `Size` (bytes copied so far), `Count` (total file bytes) | Per chunk while extracting (unpack/extract/copy-out); zero-byte files emit none |
| `FinishedPacking` | — | Last, on success only |

Paths use forward slashes (`"/"` = root). The channel is honored in create **and**
rewrite modes (`XisoReader.Rewrite` / `DecodeXiso` also accept it).

```csharp
var progress = new Progress<ProgressInfo>(info =>
{
    switch (info.Type)
    {
        case ProgressInfoType.FileCount:
            Console.WriteLine($"{info.Count} files to write");
            break;
        case ProgressInfoType.FileAdded:
            Console.WriteLine($"added {info.Path} ({info.Size} bytes)");
            break;
        case ProgressInfoType.FinishedPacking:
            Console.WriteLine("done");
            break;
    }
});

XisoWriter.CreateXiso(src, outDir, null, null, out _, "game.iso", null, progress: progress);
```

> [!TIP]
> The built-in `Progress<T>` posts callbacks asynchronously when no synchronization
> context is present. For strict in-order delivery, implement `IProgress<ProgressInfo>`
> directly (as the test suite does).

```csharp
XisoWriter.CreateXiso(src, outDir, null, null, out _, "game.iso",
    (current, total) => Console.WriteLine($"{current}/{total} bytes"));
```

## BuildImage (xdvdfs parity)

```csharp
public static int BuildImage(
    string sourceDir,
    string outputIsoPath,
    IReadOnlyList<RemapRule> rules,
    IProgress<ProgressInfo>? progress = null,
    CancellationToken ct = default,
    ulong? fileTime = null);

public static IReadOnlyList<(string HostPath, string ImagePath)> DryRunRemap(
    string sourceDirectory, IReadOnlyList<RemapRule> rules);
public static string GenerateSpecText(IEnumerable<RemapRule> rules, string? outputPath);
```

`RemapFilesystem` (wax `WaxGlob` engine: `*`/`**`/`?`/`[]`/`{a,b}` + `{0}` whole + `{1..n}` captures) evaluates rules ordered first-wins with `!negation` + suffix re-add, builds the AVL via `IsRemap` flag (skips CWD), then same `CalculateDirectoryRequirements`/`CalculateDirectoryOffsets`/`WriteTreeCallback` pipeline. `xdvdfs.toml` manual TOML parser (`[map_rules]` preserve-order). See [xdvdfs Compat — Build-Image](xdvdfs-compat.md#build-image) and [Archival — Build-Image](archival.md).

## SectorAllocator

```csharp
public sealed class SectorAllocator
{
    public SectorAllocator(uint firstFreeSector = Constants.RootDirectorySector, long? totalSectors = null);
    public uint FirstFreeSector { get; }
    public long? TotalSectors { get; }
    public uint NextFree { get; }
    public ulong AllocatedSectorCount { get; }
    public static uint RequiredSectors(ulong byteCount);
    public uint AllocateContiguous(uint sectorCount);
    public uint AllocateForBytes(ulong byteCount);
    public void MarkUsed(uint startSector, uint sectorCount);
    public bool IsFree(uint startSector, uint sectorCount);
    public IReadOnlyList<SectorRange> UsedRanges { get; }
    public IReadOnlyList<SectorRange> FreeRanges { get; }
    public static SectorAllocator FromLayout(SectorLayout layout);
}
```

Contiguous sector allocation with overlap prevention (xdvdfs #101, TODO #2).
All sectors are partition-relative, matching `EntryInfo.StartSector`:

- `AllocateContiguous` is first-fit at or above `FirstFreeSector`: gaps left by
  `MarkUsed`/seeded ranges are reused before extending past the end. A zero count
  returns the first free position without recording anything (mirrors the writer
  assigning a start sector to empty files without consuming space).
- `MarkUsed` records externally placed regions (volume header, seeded layout
  extents); overlaps throw `ArgumentException`, out-of-range throws
  `ArgumentOutOfRangeException`, adjacent ranges coalesce.
- Bounded images (`totalSectors` set) throw `InvalidOperationException` when full;
  unbounded images bump past the end (creation mode, starting at `0x108` like
  extract-xiso — unlike xdvdfs, which starts at 33).
- `RequiredSectors` is ceiling division with `0 → 0` (extract-xiso semantics;
  xdvdfs allocates 1 sector for empty files).
- `FromLayout(XisoReader.GetSectorLayout(iso))` seeds an allocator from an existing
  image — the reallocation primitive used by in-place patching (`XisoPatcher`).

The writer's offset pass (`CalculateDirectoryOffsets` /
`WriteDirStartAndFilePositions` via `OffsetCalcContext`) allocates through a
`SectorAllocator`, so creation-time numbering is overlap-checked by construction.

## DirectoryEntryTableWriter

```csharp
public static class DirectoryEntryTableWriter
{
    public sealed record DirectoryTableEntry(string Name, bool IsDirectory, uint StartSector, uint FileSize);
    public static AvlNode? BuildTable(IEnumerable<DirectoryTableEntry> entries);
    public static void PlaceEntry(AvlNode node, ref uint size);
    public static uint ComputeTableSize(AvlNode? tableRoot);
    public static byte[] EncodeEntry(AvlNode node);
    public static byte[] SerializeTable(AvlNode? tableRoot);
}
```

Single-table build + serialization primitive (TODO #3), shared by the
whole-image writer and the in-place patcher (`XisoPatcher`, TODO #5):

- `BuildTable` inserts entries (ordinal filename order, so the layout is
  deterministic) into a balanced AVL tree; duplicates (case-insensitive) and
  invalid names throw `InvalidOperationException`.
- `PlaceEntry` / `ComputeTableSize` assign `AvlNode.Offset` with the writer's
  DWORD-alignment and no-sector-straddle rules; empty tables size one sector.
- `EncodeEntry` emits one 14+N-byte record (child offsets in DWORDs,
  sector-rounded size + `0x10` for directories, exact size + `0x20` for files,
  Latin-1 name) — the same bytes the writer emits.
- `SerializeTable` returns the full sector-padded, `0xFF`-filled table
  (`0xFF` sector for empty directories).

`XisoWriter` itself encodes records and assigns offsets through this class, so
rewritten tables are byte-identical in format to created ones (proven by
`DirectoryEntryTableWriterTests`, which re-serializes every table of a built
image and compares bytes).

## Deterministic output

Identical input produces byte-identical output when the two nondeterminism
sources are pinned:

1. **Entry order** — host filesystem enumeration order is OS-dependent and AVL
   insertion order shapes the dirtab bytes, so `GenerateAvlTreeLocal` and the
   `RemapFilesystem` walks sort entries ordinally before inserting. Always on.
2. **Volume timestamp** — pass `fileTime: 0` (xdvdfs deterministic timestamp) to
   `CreateXiso` / `PackFromDirectory(All)` / `CreateXisoAsync` /
   `RemapFilesystem.BuildImage`; the default `null` keeps current-time (create)
   or source-preserved (rewrite) behavior. CLI: `--file-time <value>` on create
   (`-c`), `--pack`, `build-image`, directory `compress`, `decompress`, and
   `convert` ISO/CISO/CCI outputs (values: ISO-8601, decimal raw, `0x` hex,
   `'now'`, `'0'` - same syntax as `--set-filetime`); ZAR output accepts only
   `0` or an omitted value.

## CISO

```csharp
// XISOSharp/CisoWriter.cs + CisoReader.cs
public static int CompressToCso(string sourcePath, string outputCsoPath, int level = 9, long? splitBytes = null, IProgress<ProgressInfo>? progress = null, CancellationToken ct = default);
public static int DecompressToIso(string csoPath, string outputIsoPath, IProgress<ProgressInfo>? progress = null, CancellationToken ct = default);
```

Pure-managed v2 LZ4 (byte-exact `lz4_flex 0.11.3` port, fixed `align 2` — byte-identical to modern `xdvdfs compress`) + BCL `DeflateStream` v1 (`0x80000000` plain bit, dynamic `align` 0/1/2 per size, threshold `+12`), split output `.N.cso` via `CisoSplitOutput` (`ciso::split::SplitOutput` parity) + LZ4 v2 read via `CisoBlockDevice` single-sector cache + `IBlockDevice` stack (`File`/`Memory`/`Offset`/`Ciso`). CLI `compress|cso` / `decompress|uncso|decso` (`Program.cs:RunCompressMode`/`RunDecompressMode`). See [Compression](compression.md).

See also: [Library Overview](library.md) · [XisoReader API](api-xisoreader.md) ·
[Utilities & Types](api-utilities.md) · [xdvdfs Compat](xdvdfs-compat.md) · [Compression](compression.md)
