# Missing Features, Fixes & Possible Enhancements

**Baseline:** XISOSharp `2.2.1` plus post-release `master` work through `659ae8f`
(`670251f` update download redirect, `659ae8f` recursive directory `--copy-in`).

**Scope:** XISOSharp library, CLI, and bundled Avalonia GUI. Companion projects
[SimpleXisoDrive](https://github.com/purelogiccode/SimpleXisoDrive) (Dokan/FUSE
mounting) and [XISOStudio](https://github.com/purelogiccode/XISOStudio)
(desktop converter/explorer) are treated as consumers and ecosystem boundaries:
they already implement mounting, archive extraction (ZIP/7z/RAR), CHD and rich
GUI workflows. Items below are shared primitives or XISOSharp-specific gaps,
not requests to duplicate those applications.

**Additional reference sources reviewed (2026-12-18):**

- `References/ParseXboxMetadata-main/` — Python reference scripts and
  XGD1/XGD2/XGD3 documentation PDFs covering **XBE**, **XEX**, **DMI** and
  **Security Sector (SS)** metadata, plus `CleanSS.py`, `RepairSS.py` and
  `RebuildSS.py` (SS cleaning/repair/rebuild) and example XEX vectors.
  No license file is present in that local copy: treat it as a format/behavior
  reference (scripts + PDFs), not code to copy verbatim.
- `D:\repo\CSharp_STFSSharp` — standalone **StfsSharp** source (read-only
  XBLA/XBLIG/Community STFS packages and GOD/SVOD containers); XISOSharp already
  consumes `StfsSharp` 1.0.0. See [STFSSharp integration](#stfssharp-integration).

## Priority and status legend

| Label | Meaning |
|---|---|
| **P1** | High impact: correctness defect, blocks advanced workflows, or repeatedly forces consumer workarounds |
| **P2** | Valuable feature/enhancement with clear users or upstream parity value |
| **P3** | Nice-to-have, research, or optional extension |
| **Fix** | Concrete defect or regression to correct |
| **Missing** | Capability not present in XISOSharp today |
| **Partial** | Partially implemented; known limitation or awkward API boundary |
| **Enhancement** | Existing capability that could be broadened or made safer/faster |
| **Out of scope** | Deliberately owned by another library/project or explicitly excluded |

## Executive summary — highest-value next work

1. **`FIX-01` — `-s` / `RemoveSystemUpdate` rewrite leaves the `$SystemUpdate`
   directory entry behind.** XISOStudio works around this by extracting and
   repacking. The rewrite tree builder inserts the AVL node before the directory
   filter skips its children, so the folder is emitted empty instead of omitted.
2. **`FIX-02` — replace process-wide mutable `Logger` settings with per-operation
   options.** `Logger.MediaEnable`, `Logger.RemoveSystemUpdate`, quiet flags,
   counters, forwarding hooks, and `XboxDiscLseek` force sibling applications to
   serialize operations behind a semaphore (see XISOStudio's
   `XisoLibraryScope`). Extend the existing `AsyncLocal` `XisoLogScope` with all
   operation policy flags.
3. **`INP-01` — growable in-place patching.** `XisoPatcher` can only allocate
   inside existing free sectors and never changes image length. Larger files or
   directory merges fail on tightly packed images; add an explicit grow mode
   (append sectors, update volume/PVD total-sector fields and headers) and
   reusable-extent planning within one batch.
4. **`INP-03` / `API-01` — stream, `IBlockDevice`, and virtual-image APIs.**
   Writers, skeleton/redump/split/ZAR operations are mostly file-path-only.
   SimpleXisoDrive already had to hand-synthesize a virtual ISO from
   `XisoWriter` layout primitives. Add supported stream/block-device outputs and
   a reusable virtual XISO source.
5. **`API-04` — first-class ZAR random-access support.** `XisoImageSource`
   detects `.zar` but `XisoImage.Open`, `OpenRead`, and `OpenBlockDevice` reject
   it; SimpleXisoDrive implements its own ZAR→ISO synthesis. Add random-access
   ZAR entry streams / a decompressed virtual image view and/or explicit ZAR
   explorer support.
6. **`FMT-01` — XRD metadata generation.** The only deferred XboxKit feature.
   XboxKit 0.7's own XRD writer is a stub (zeroed hashes, TODO certificates), so
   a complete, verified implementation would make XISOSharp the reference.
7. **`DISC-01`–`DISC-03` — full DMI/SS disc metadata and security-sector
   toolkit.** ParseXboxMetadata supplies concrete layouts and reference behavior
   for DMI sectors, XGD1/XGD2/XGD3 security sectors, SS cleaning, challenge-table
   repair and raw-2064-sector SS rebuilding. XISOSharp currently reads PFI and
   only the embedded SS range table; it cannot parse/validate/repair or rebuild
   SS/DMI metadata. This is a strong preservation/Redump differentiator.
8. **`ARC-01` / `INP-05` — lossy playable rebuild and direct container
   pipelines.** Rebuild from a trimmed/wiped XISO without filler (XboxKit TODO),
   and convert STFS/GOD/compressed/split inputs directly to CISO/CCI/ZAR without
   temporary ISO directories. StfsSharp already provides the read-only STFS/GOD
   primitives needed for the latter (no duplicate STFS reader work required).

---

## 1. In-place writing and image mutation

| ID | Item | Type | Priority |
|---|---|---|---|
| `INP-01` | Growable images for `XisoPatcher` / in-place space compaction | Implemented | P1 |
| `INP-02` | Delete, rename/move, mkdir and attribute mutation in images | Implemented | P2 |
| `INP-03` | Copy-in from streams, `ISourceFilesystem`, `IBlockDevice`; container outputs; copy-in options | Implemented | P1 |
| `INP-04` | Transactional safety and progress/cancellation for patching | Implemented | P2 |
| `INP-05` | Direct transform pipelines (STFS/GOD/compressed/split → ISO/CISO/CCI/ZAR) without temp ISO/tree | Implemented | P2 |
| `INP-06` | Timestamp/determinism parity for directory-based `compress`/`convert` | Implemented | P2 |
| `FIX-01` | Rewrite `-s` removes `$SystemUpdate` contents but leaves the folder entry | Fixed | P1 |

### `INP-01` — Growable in-place patching

- **Status (2026-12-19): Implemented.** `XisoPatchOptions.AllowGrow` +
  `XisoPatcher.CopyIntoImage(..., XisoPatchOptions)` / `XisoReader.CopyIn(...)`
  append sectors, align the image to 64 KiB, update PVD volume-space size, and
  reuse extents freed within the same directory-copy batch. CLI:
  `--allow-grow` / `--grow`. Fixed-size remains the default.
- **Current behavior:** `XisoPatcher.CopyIntoImage` documents that the image
  length never changes: replacements/data/tables must fit in `SectorLayout`
  free ranges, and a clean `InvalidDataException` is thrown when they do not.
  Optimized XISOs are typically packed tightly with only the 64 KiB alignment
  tail free, so adding files or replacing a file with a larger one often fails.
- **Proposed work:**
  - Add an opt-in `allowGrow`/`PatchOptions` mode that appends sectors to the
    image and updates the standard sector-32 volume descriptors, PVD/terminator
    total sectors, and rebuilt root/ancestor tables (and the sector-0 header for
    rebuilt images).
  - Keep the existing fixed-size behavior as the default for compatibility.
  - Reuse extents freed by moved/replaced files *within the same batch* rather
    than reserving them until the next call (the new recursive directory copy
    planner currently allocates from the initial layout only).
  - Handle the 4 GiB per-file limit and 32-bit sector fields with explicit
    typed failures before writing.
- **Tests:** grow from a packed image with zero free space; grow root/nested
  tables; verify `GetSectorLayout`, byte-level old-sector wipe, sector-0 header
  update, cancellation rollback, and volume descriptor bounds.
- **Consumers:** SimpleXisoDrive only reads today; XISOStudio and CLI users get
  reliable copy-in on real tightly packed images.

### `INP-02` — Delete, rename/move, mkdir, attributes

- **Status (2026-12-19): Implemented.** `XisoPatcher.Remove` (non-empty directory
  guard + recursive subtree), `Move`/rename (collision and self-subtree guards),
  `CreateDirectory` (empty `0xFF` table), and `SetAttributes` (reserved-bit
  masking, directory-bit enforcement, recursive subtree) share
  `XisoPatchOptions` backup/grow/dry-run/progress/log policies; removed extents
  are wiped/released and parent/ancestor tables rebuild with root relocation.
  CLI: `--remove <iso> <path> [--recursive]`, `--move`/`--rename <iso> <src>
  <dst>`, `--mkdir <iso> <path>`, `--set-attrs <iso> <path> <attrs>
  [--recursive]`.
- **Missing operations:** There is no way to remove a file or directory,
  rename/move an entry, create an empty directory without a host directory
  source, or change entry attributes in an existing image. `--copy-in` only
  adds/replaces/merges.
- **Proposed work:** Extend `XisoPatcher` and CLI with `--remove`, `--move` /
  `--rename`, `--mkdir`, and `--set-attrs` (including recursive variants), with
  pre-write validation of AVL/reference integrity, empty-directory `0xFF`
  written conventions, and attribute preservation/masking rules. Directory
  removal should reject or recursively handle non-empty subtrees explicitly.
- **Tests:** removing root/nested files and empty/non-empty directories;
  moving between directories; name collision/type conflict; sector reuse after
  delete; root-table relocation cascade.

### `INP-03` - Copy-in API completeness

- **Status (2026-12-19): Implemented.** Earlier pass added `XisoPatchOptions`
  (backup, grow, dry-run, symlink mode, cancellation, structured progress,
  per-operation log scope), `--dry-run`/`--symlink-mode` support for
  `--copy-in`, streaming file writes, preflight validation, and the
  delete/move/mkdir/set-attrs mutations (`INP-02`). This pass adds
  `ISourceFilesystem` and file-`Stream` sources plus writable `Stream` and
  `IBlockDevice` targets to `XisoPatcher.CopyIntoImage` (path, stream and
  device overload matrix; transaction/rollback generalized off `FileStream`),
  stream-target options default `CreateBackup=false`, async wrappers, and
  `XisoReader.CopyIn` source-store/stream facades. `CopyIntoNewImage` extracts
  a container/split/GOD/STFS/ZAR source tree in memory, overlays the host
  copy-in with merge/name-policy semantics and repacks a new plain ISO
  (path or stream output) without mutating the source.
- **Current behavior:** `XisoPatcher.CopyIntoImage`/`XisoReader.CopyIn` accept a
  host file or directory path; directory merging was added in `659ae8f`.
  Limitations:
  - host filesystem paths only (no `Stream`, `ISourceFilesystem`, or
    `IBlockDevice` source);
  - uncompressed, non-split, non-GOD, non-STFS targets only;
  - no output-to-new-file overlay mode for containers/split sets;
  - no `--dry-run`, structured progress, or cancellation;
  - directory copy follows file symlinks and skips directory links with a
    warning, without a selectable `SymlinkMode`.
- **Proposed work:**
  - Add `XisoPatcher.PatchOptions` carrying create-backup, allow-grow,
    symlink mode, log/progress, cancellation, and path/source policy.
  - Accept `ISourceFilesystem`/stream inputs and expose progress/cancel across
    file and directory copies.
  - Add a repack path for containers/STFS/GOD/split inputs that produces a new
    output image without mutating the container.
  - Add `--dry-run` and `--symlink-mode follow|skip|reject` support to
    `--copy-in`.
- **Tests:** stream/source-store copy, cancellation before/after planning,
  symlink policies, dry-run byte-identity, container output naming and guards.

### `INP-04` - Transactional patching and preflight

- **Status (2026-12-19): Implemented.** `XisoPatcher` runs every write batch
  (`CopyIntoImage` single-file/directory and the `Remove`/`Move`/`CreateDirectory`/
  `SetAttributes` mutations) inside `PatchTransaction`: original bytes are
  journaled to a temporary undo file and restored in reverse on host-I/O failure
  or cancellation, with grown images truncated back to their pre-patch length.
  The `.old` backup is written to a temp sibling and renamed without
  overwriting an existing backup; single-file copy preflights host readability/
  size stability and image writability before writing. Structured progress
  reports byte-level `FileProgress`, per-file `FileAdded` and final
  `FinishedPacking`; cancellation is checked at preflight, backup, grow, data,
  table, header, wipe, grow-descriptor and commit phase boundaries plus inside
  copy/wipe chunks. Tests inject failures and cancellation at every phase.
- The new directory planner validates paths, names, conflicts, host lengths and
  free space before writing, but a disk-full/host-I/O failure during the write
  phase can still leave a partially modified image when `--no-backup` is used.
  Single-file copy-in also preflights less aggressively than directory copy.
- **Proposed work:** either write to a temporary copy and atomically replace
  the target when growing/repacking, or maintain a small undo journal of
  changed sector ranges/header fields for rollback. Add a progress channel and
  cancellation checks between write phases.
- **Tests:** injected failure between data/table/header writes, no-backup
  rollback, cancellation at every stage.

### `INP-05` - Direct transformation pipelines

- **Status (2026-12-20): Implemented.** Added `XisoConverter` /
  `XisoConversionOptions` / `XisoConversionFormat` and routed CLI `convert`
  (single and batch) through the direct matrix: plain/Redump/split ISO, CISO,
  CCI, GOD/SVOD, ZAR virtual views and STFS packages convert to `.iso`/`.cso`/
  `.cci`/`.zar` without extracting a host directory. STFS uses a lazy
  `ISourceFilesystem` over `StfsPackage.CopyTo`; sector views stream through
  `XisoImageSource.OpenRead`; rewrites apply `SkipSectors`, `PrependSectors`,
  `RemoveSystemUpdate` and deterministic FILETIME; plain output byte-copies
  when no transform is active; a bounded temp ISO is used only where CISO/CCI
  need a seekable rewritten stream. `convert` also accepts `--skip-sectors`,
  `--prepend-sectors`, `--remove-update`, `--file-time`/`--deterministic` and
  inline `--validate*` (validation options gained source/output skip offsets
  and image `RemoveSystemUpdate` filtering), with unified input-part/output
  collision guards. Covered by `XisoConverterTests` and
  `CliConvertPipelineTests`.
- **Workarounds observed:**
  - XISOStudio extracts STFS to a temporary ISO before compressing to CISO/CCI
    and repacks with `RepackWithoutSystemUpdate` for filtered conversions.
  - XISOStudio rewrites non-optimized/Redump images to a temporary XISO before
    CISO/CCI compression when an offset or filter is involved.
- **Proposed work:**
  - Add direct stream/transcode paths for `STFS/GOD/CISO/CCI/split/Redump`
    sources into `ISO`, `CISO`, `CCI`, and `ZAR` while applying `SkipSectors`,
    `PrependSectors`, `RemoveSystemUpdate`, deterministic file time, and
    optional validation in one pass (or with bounded temp files only when the
    container format requires random access).
  - Ensure conversion guards and output naming stay unified across CLI/GUI.

### `INP-06` — Timestamp/determinism parity for directory compression

- **Status (2026-12-19): Implemented.** `compress`/`cso`/`cci` accept
  `--file-time <value>` and `--deterministic` (single and batch parsers);
  `CisoWriter.CompressToCso` and `XisoCci.CompressToCci` gained overloads with
  an optional `fileTime` threaded into the directory pack stage.
- xdvdfs PR #155 adds timestamp flags to `pack` and `compress`; XISOSharp
  supports `--file-time`/`--deterministic` on create, `--pack`, rewrite and
  `build-image`, but `compress` from a directory currently has no
  `--file-time`/`--deterministic` option.
- Add the options to `compress` (single and batch), thread the timestamp into
  the temporary/direct pack stage, and document existing `--set-filetime` as
  the post-hoc alternative.

### `FIX-01` — Rewrite leaves an empty `$SystemUpdate` directory

- **Status (2026-12-19): Fixed.** `ReadTocEntry` prunes `$SystemUpdate` entries
  before AVL insertion during rewrite (`GenerateAvl`) and skips descending into
  the filtered subtree; tests cover top-level and nested directories.
- **Root cause:** In `XisoReader.ReadTocEntry`, `mode == GenerateAvl` inserts the
  `AvlNode` into the rewrite tree before `ProcessTocEntry` checks
  `Logger.RemoveSystemUpdate`. The filter skips descending/writing children but
  the already-inserted directory node remains and is serialized as an empty
  directory.
- **Proposed fix:** prune filtered entries before AVL insertion (or remove the
  node when filtered) for directory and file entries, including nested
  `$SystemUpdate` names, with the exact `-s` semantics used by create/extract.
  Make behavior consistent for rewrite, ZAR creation, STFS conversion and any
  future filter pipeline.
- **Tests:** rewrite image with top-level and nested `$SystemUpdate`, verify
  neither the folder nor its contents appear; verify `--validate` passes and
  `RepackWithoutSystemUpdate` is no longer needed in XISOStudio.
- **Upstream:** xdvdfs/extract-xiso parity; removes XISOStudio workaround.

---

## 2. Streaming, virtual images, and API coverage

| ID | Item | Type | Priority |
|---|---|---|---|
| `API-01` | Stream / `IBlockDevice` output and input overloads for writers, skeleton, splitter, ZAR, CCI, redump | Implemented | P1 |
| `API-02` | Reusable virtual/in-memory XISO image source and writer-to-stream | Implemented | P1 |
| `API-03` | Complete `IBlockDevice`/`Stream` + async/progress overload matrix | Implemented | P2 |
| `API-04` | First-class ZAR random-access reader, virtual image/block device, and `IBlockDevice` path | Implemented | P1 |
| `API-05` | Unified image/explorer abstraction across ISO/split/CISO/CCI/GOD/STFS/ZAR | Implemented | P2 |
| `API-06` | Typed lookup/detection failures and probe diagnostics | Implemented | P2 |

### `API-01` - Stream / block-device I/O overload matrix

- **Status (2026-12-19): Implemented (core).** Added direct `Stream` and
  `IBlockDevice` output overloads for `XisoWriter.CreateXiso`/`PackFromDirectory`
  (local, `ISourceFilesystem` and rewrite modes) and stream-rewrite overloads on
  `XisoReader.Rewrite`/`DecodeXiso`; `XisoSkeleton` path/stream/device
  `Petrify`/`Apply`/`VerifyHashes`; stream/generator and `IBlockDevice`
  variants for `XisoSplitter.Split`/`SplitHalves`/`Join`; stream/device
  `XisoRedump.TryExtractVideo`/`TryExtractUpdate`/`RebuildRedump`/
  `RebuildPlayable` (plus path `TryExtractUpdate` cancellation); `IBlockDevice`
  ZAR create/list/extract overloads; `XisoPatcher` stream/device targets and
  stream/`ISourceFilesystem` sources; `XisoImageHash.Compute(IBlockDevice)` and
  device/stream `XisoDat.Verify`/`XisoDiscInfo.Read`/`XisoValidator.ValidateConversion`/
  `XisoReader.GetSectorLayout`/`ComputeFileHashSidecar`; and async wrappers
  across extract/split/skeleton/redump/copy-in/ZAR extraction. CCI stream
  compression/decompression was completed in the prior pass.

| API | Current state | Proposed overload(s) |
|---|---|---|
| `XisoWriter.CreateXiso` / `PackFromDirectory` | Output directory/path only | `Stream` / `IBlockDevice` output; `ISourceFilesystem` already exists for input |
| `XisoSkeleton.Petrify` / `Apply` / `VerifyHashes` | File paths, `FileStream` internals | Stream/device inputs and outputs, progress, cancellation |
| `XisoSplitter.Split` / `Join` | File paths | Stream/part-list input, stream/part output |
| `XisoRedump.TryExtractVideo` / `TryExtractUpdate` / `RebuildRedump` | File paths / `FileStream` | Stream/device overloads where random access is possible |
| `XisoZarchive.CreateZar` / `ExtractZar` / `ListZar` | `FileStream`/path; output path | Generic `Stream` source/destination, `IBlockDevice`, `ISourceFilesystem` |
| `XisoCci.CompressToCci` / `DecompressToIso` | Paths only; `CisoWriter` already has `CompressStream`/`CisoReader.DecompressStream` | CCI stream compression/decompression and `Stream` output |
| `XisoPatcher.CopyIntoImage` | Path image + host path | `IBlockDevice`/stream target and `ISourceFilesystem` source (see `INP-03`) |
| `XisoReader.DecodeXiso(Stream)` | Stream overload rejects `ExtractMode.Rewrite` and has no stream output | Allow stream rewrite to caller-provided output stream |
| `XisoImageHash` / `XisoChecksum` | `XisoImageHash` path/stream but no `IBlockDevice`; `XisoChecksum` has device | Add device overload and document tree-vs-stored hash semantics |

Add `CancellationToken` and structured `ProgressInfo` consistently to every new
heavy path.

### `API-02` - Virtual/in-memory XISO source

- **Status (2026-12-19): Implemented.** Added public
  `VirtualXisoBlockDevice` (`XISOSharp.BlockDevice`) creating a read-only
  in-memory XDVDFS sector image from an `ISourceFilesystem` or `FromDirectory`
  via an internal directory-backed source adapter. Directory tables,
  descriptors, optimized tag and deterministic sector layout are materialized
  without host temp files; file extents are served lazily under an internal
  lock (small seekable files cached, larger files streamed via seek, empty
  files/directories preserved, pad bytes and unaligned/out-of-range reads
  handled per `IBlockDevice`). Exposes `OpenRead(leaveOpen)` for a seekable
  stream view and `WriteTo(Stream, ct, progress)` for materialization; tested
  against reader extraction/hashing and existing `ZarBlockDevice` conventions.
archive tree in memory by writing directory tables and extents with XISOSharp
layout primitives. Promote this pattern into the library:

- a public virtual XISO builder/`ISourceFilesystem` bridge that materializes
  sector/directory metadata without host temp files,
- random-access read-only `IBlockDevice`/stream view over virtual file extents
  and directory tables,
- optional cached directory metadata for large trees,
- stable behavior for empty files/directories, sector-crossing files,
  unaligned reads and out-of-range reads,
- docs/sample for mounting servers/emulators that only accept `image.iso`.

This also supports in-memory test fixtures and network/cloud streaming targets.

### `API-03` - Complete device/stream + async overload matrix

- **Status (2026-12-19): Implemented (core).** Added `IBlockDevice`/`Stream`
  overloads for `XisoReader.GetSectorLayout`/`ComputeFileHashSidecar`,
  `XisoImageHash.Compute` + async, `XisoDiscInfo.Read`, `XisoDat.Verify`,
  `XisoValidator.ValidateConversion`, `XisoSplitter` and `XisoSkeleton`, with
  path overloads routing through the same stream-based implementation. Added
  `ExtractAsync`, splitter async methods, `VerifyHashesAsync`, Redump async
  methods, `CopyIntoImageAsync` and `ExtractZarAsync` wrappers; existing
  operations already carry cancellation/progress. Remaining niche overloads
  (e.g. every permission-helper/validator helper over `IBlockDevice`) can be
  added opportunistically without changing core paths.
- Several reader APIs currently have path/stream overloads but no
  `IBlockDevice` overload (for example `GetSectorLayout`,
  `ComputeFileHashSidecar`, `XisoImageHash.Compute`, `XisoDiscInfo.Read`,
  `XisoDat.Verify`, `XisoValidator.ValidateConversion`, `XisoSplitter`, and
  parts of `XisoSkeleton`). Add consistent `IBlockDevice` and `Stream`
  overloads where meaningful; keep single implementation paths to avoid
  semantic drift.
- Add `*Async`/cancellation parity where missing (`XisoReader.Extract`,
  `XisoSplitter`, `XisoSkeleton`, `XisoRedump`, `XisoPatcher`, ZAR extraction).
- Ensure all overloads share error types and output naming/detection behavior.

### `API-04` — First-class ZAR support

- **Status (2026-12-20): Implemented.** `ZarBlockDevice` presents a ZAR tree as
  a virtual XISO sector image with lazy cached reads; `XisoZarchive.Open` /
  `XisoZarArchive` and `XisoZarchive.OpenEntryStream` provide random-access entry
  streams; `XisoImageSource.OpenRead`/`OpenBlockDevice`, `XisoImage.Open`,
  `XisoExplorer` and `XisoImageHash.Compute` accept `.zar`; and
  `ConvertZarToIso` streams the virtual image byte-identically. Optional
  `removeUpdate` filtering now flows through `ZarBlockDevice`,
  `XisoImageSource.OpenRead`/`OpenBlockDevice`, `XisoReader.OpenImageStream`,
  `XisoImageOptions.RemoveSystemUpdate`/`XisoExplorerOptions.RemoveSystemUpdate`
  (list/read/copy/extract/validate/hash), `XisoImageHash.Compute`/`ComputeAsync`,
  `XisoChecksum.ComputeImageChecksum` and `XisoZarArchive`/`XisoZarchive`
  entry-stream overloads; CLI `checksum`/`hash` honor `Logger.RemoveSystemUpdate`
  for ZAR sources.
- **Proposed work:**
  - Add `XisoZarchive.Open`/`OpenEntryStream` with random-access cached zstd
    block reads and a `ZarBlockDevice` or `IBlockDevice`-compatible virtual
    sector image (using the existing ZAR tree parser and optional virtual-image
    builder from `API-02`).
  - Let `XisoImage`/`XisoExplorer` browse ZAR trees directly, or document and
    expose a unified `IXisoExplorer` abstraction for ZAR/STFS alongside sector
    images.
  - Add `XisoImageHash.Compute` semantics for ZAR (stored bytes vs tree hash)
    and CLI `hash` parity; expose both values explicitly so they are not
    confused with ISO hashes.
  - Add optional `removeUpdate` filtering through list/extract/hash paths.
- **Tests:** random-access ZAR entry reads, unaligned/large-entry reads, hash
  parity with `ExtractZar`/`XisoChecksum.ComputeZarChecksum`, virtual `image.iso`
  synthesis byte identity, multi-part/large archives.

### `API-05` - Unified explorer/image abstraction

- **Status (2026-12-20): Implemented.** Added
  `IXisoImage`/`IXisoExplorer` in `XISOSharp.Interfaces` covering source/format/
  length/volume metadata, `List`/`ListChildren`/`ListFlat`, node lookup
  (`GetNode`/`TryGetNode`), bounded streams (`OpenReadStream`/
  `TryOpenReadStream`), whole-file and range `ReadFile`, `CopyOut`,
  `ComputeHashHex`, `GetXbeInfo`/`GetXexInfo`, plus `IsOptimized`,
  `GetTitleInfo`, `Extract`, `ComputeImageHash` and `Validate` on `IXisoImage`.
  `XisoImage` (ISO/split/CISO/CCI/GOD/ZAR virtual view) and `XisoExplorer`
  implement the contracts directly; new `StfsImage` adapts XBLA/XBLIG packages
  with bounded large-entry streams; new `XisoImageFactory.Open`/`TryOpen` and
  `XisoImage.OpenAny` route STFS to `StfsImage` and everything else to
  `XisoImage`. `XisoImage.Open` keeps its documented STFS refusal. Tests:
  `ArchitectureHardeningBatchTests` exercises every corpus format through the
  factory and verifies `XisoExplorer`'s interface surface.
- Original gap: XISOSharp exposes `XisoImage`/`XisoExplorer` for sector images,
  while SimpleXisoDrive and XISOStudio have separate adapters for STFS, ZAR, CHD
  and archives. The shared interfaces give CHD/archive adapters a stable contract.

### `API-06` - Typed failures and diagnostics

- **Status (2026-12-20): Implemented.** Added
  `XisoDetectionFailure`/`XisoDetectionDiagnostic`,
  `XisoImageSource.TryDetect(..., out failure)`/`Detect`, non-throwing
  `XisoReader.TryGetEntryInfo`, `XisoExplorer.TryGetNode`/`TryOpenReadStream`,
  `XisoImage.TryGetNode`/`TryOpenReadStream`, and typed path-miss diagnostics:
  `XisoPathNotFoundException` (`IOException`, `InternalPath`; thrown by new
  `StfsImage` APIs) and `XisoPathErrors.NotFound`/`IsPathNotFound` (legacy
  `XisoReader`/`XisoExplorer`/`XisoImage`/`XisoZarchive`/`XisoPatcher` APIs keep
  exact `InvalidDataException` types/messages and attach path metadata in
  `Exception.Data`, so consumers classify misses without matching message text).
  `ArchitectureHardeningBatchTests` covers both legacy and typed forms.

---

## 3. Formats, containers, metadata and archive boundaries

| ID | Item | Type | Priority |
|---|---|---|---|
| `FMT-01` | XRD Redump metadata generation | Implemented | P2 (high differentiation) |
| `FMT-02` | Optional CHD input adapter path | Out of scope / adapter | P3 |
| `FMT-03` | ZIP/7z/RAR archive bridge as `ISourceFilesystem` helper | Out of scope / adapter | P3 |
| `FMT-04` | STFS write/rebuild/re-sign, CON/LIVE/PIRS, saves/profiles/DLC | Out of scope | — |
| `FMT-05` | XEX decryption/section decompression and XBE editing/signing | Out of scope | — |
| `FMT-06` | CCI HC exact parity, CCI stream APIs, split-set recovery validation | Implemented | P2 |
| `FMT-07` | Charset/name policy for create/pack/copy-in (CP1252/Latin-1, sanitize/auto-rename) | Implemented | P2 |
| `FMT-08` | ZArchive write/extract options and filter completeness | Implemented | P2 |
| `FMT-09` | GOD/SVOD writer/repack (read-only currently) | Out of scope / research | P3 |
| `FMT-10` | Broader ISO9660/ECMA-119 track/TOC and descriptor parsing | Implemented | P3 |

### `FMT-01` — XRD metadata generation

- **Status (2026-12-20): Implemented.** `XisoXrd.Build`/`Generate`/`Serialize`/
  `Validate` and `XisoXrdDocument`/certificate/file/directory models write the
  SabreTools binary XRD format (`XRD\xFF\x00`): XGD type/subtype/wave detection,
  XBE/XEX certificate parsing and ringcodes, Redump/raw/cooked/video/wiped-video/
  filler CRC32/MD5/SHA-1 digests, security-sector starts (serialized before the
  certificate), per-file SHA-1 table, raw volume/layout descriptors and
  directory records, plus explicit unknown markers/warnings for non-Redump,
  trimmed and container inputs. Version-2 (`XGD3`/unknown) inputs now enumerate
  the ISO9660 video-partition file table from the joined video L0/L1 view,
  including nested directories and files crossing the layer boundary, with
  per-file SHA-1 entries (zeroed when `IncludeFileHashes = false`); unavailable
  video filesystems retain the explicit empty-table warning. CLI
  `xrd`/`--xrd <out.xrd> <image>` with `--json`/`--validate`. Tests cover
  synthetic XGD3 video trees, layer-boundary hashing, binary round-trip and an
  environment-gated real pressed-disc XRD oracle comparison
  (`XISO_XRD_ORACLE_ISO`/`XISO_XRD_ORACLE_XRD` or `XISO_XRD_ORACLE_DIR`).
- XboxKit 0.7 historically had XML/stub TODOs for XBE/XEX certificates,
  ringcodes and all file hashes.
- **Scope of a complete implementation:**
  - XRD XML model/serializer compatible with SabreTools XRD schema;
  - XGD type/subtype/wave/ringcode detection (including hybrid/internal beta
    and XGD3 cases);
  - Redump ISO, raw/cooked/video/wiped-video/filler sizes + CRC32/MD5/SHA-1,
    security-sector ranges and certificate metadata;
  - XBE certificate fields (title ID/name, region, version, ratings, disk
    number) and XEX certificate/virtual-title metadata;
  - directory/file entries with extents and per-file hashes;
  - `volumeDescriptor`/`layoutDescriptor` data and XGD layout metadata;
  - CLI `xrd` / `--xrd <out.xrd>` and library `XisoXrd.Generate`; optional
    validation of generated metadata; explicit lossy/unknown markers when the
    source is a container/trimmed image rather than a Redump dump.
- **Tests:** fixture-based golden XML where possible; schema validation; round
  trip fields for XGD1/XGD2/XGD2 Hybrid/XGD3; deterministic output.
- **Why it matters:** only remaining XboxKit roadmap feature; XISOStudio and
  preservation tooling can consume it; strongly differentiates XISOSharp from
  all three reference tools.

### `FMT-02` — CHD adapter boundary

CHD is deliberately not a core dependency (XISOStudio and SimpleXisoDrive link
CHDSharp). Keep it optional, but document/provide a tiny adapter contract:
`ChdBlockDevice` already fits `IBlockDevice`, and `IBlockDevice` overloads from
`API-03`/`API-05` would let XISOSharp use CHD decompressed streams without a
core CHD dependency. Do not add CHDSharp to `XISOSharp` core unless the owner
chooses to accept the dependency/licensing tradeoff.

### `FMT-03` — Archive bridge

ZIP/7z/RAR extraction belongs to XISOStudio's SharpCompress/7-Zip pipeline.
Possible shared helper: convert an extracted/virtual archive tree to an
`ISourceFilesystem`/`XisoImageSource` so pack/checksum/verify workflows can run
without materializing every file. Keep this optional; do not add archive
libraries to core.

### `FMT-04` / `FMT-05` — STFS and XEX/XBE non-goals

Document again rather than silently expanding scope:

- No STFS/CON/LIVE/PIRS writing, package rebuild, re-signing, save/profile/DLC
  packages, or signature verification (owner decision; structural hash-tree
  validation only).
- No XEX decryption/decompression, XBE section rebuild/signing, or XBE editing.
- Read-only GOD/SVOD, STFS file tables, XBE/XEX header/XDBF/XSRC metadata and
  XBE/XEX image assets remain the supported surface.

### `FMT-06` - CCI/CISO compression polish

- **Status (2026-12-19): Implemented (core).** Added `XisoCci.CompressStream`
  and `XisoCci.DecompressStream` (single-container, levels `0..12`, `jobs`
  `1..64`, progress/cancellation) mirroring the CISO stream APIs, plus the
  explicit level capability table `XisoCci.EncodingProfiles` /
  `GetEncodingProfile` (`XisoCciEncodingProfile`, `XisoCciEncoder`,
  `XisoCciParity`, acceleration and reference-parity notes). Split-set
  completeness and mixed/malformed parts are validated through the shared
  `SplitPartDiscovery`/header checks in `XisoImageSource`, `XisoSplitter.Join`,
  `CciBlockDevice`, `XisoCci.DecompressToIso` and CISO/ISO set validation,
  including multi-digit CCI parts. Random access already uses single-sector
  caching in `CisoBlockDevice`/`CciBlockDevice` and CCISharp's `CciStream`;
  exact liblz4 HC parity remains intentionally out of scope (managed
  best-effort, matching CCISharp's interop report).
- CCI levels 10-12 use CCISharp's managed LZ4-HC; byte parity with
  libCCI/Repackinator is best-effort. Investigate deterministic parity or expose
  an explicit encoding profile/level capability table.
- Add CCI stream APIs (`CompressStream`/`DecompressStream`) matching CISO, and
  consider random-access read caching/performance benchmarks for CCI/CISO.
- Validate split-set completeness and report missing/mixed parts consistently
  in `XisoImageSource` and `XisoSplitter` (including multi-digit CCI parts).

### `FMT-07` - Charset and create-time name policies

- **Status (2026-12-19): Implemented.** `XisoNameRules` now exposes explicit
  `DecodeLatin1`/`EncodeLatin1` and `DecodeCp1252`/`EncodeCp1252` helpers with
  lossless mapping for Windows-1252 bytes `0x80..0x9F` (including euro, smart
  quotes, trademark and undefined-slot preservation) while readers stay on the
  default byte-preserving Latin-1 representation. Added `CreateNamePolicy`
  (`Warn`, `Sanitize`, `AutoRename`) and wired it through
  `XisoWriter.CreateXiso`/`PackFromDirectory` (local and `ISourceFilesystem`),
  `XisoPatchOptions.NamePolicy` for `CopyIntoImage`/`--copy-in`, and CLI
  `--name-policy warn|sanitize|auto-rename` for create/pack/copy-in. Sanitize
  replaces separators/control/non-Latin-1 characters with `_`, truncates to 42
  preserving a short extension, and rejects collisions; AutoRename adds `~N`
  suffixes within 42 characters; host/image collision diagnostics are shared and
  `--strict-names` conflicts with non-`warn` create policies.
- XDVDFS names are Latin-1/Windows-1252; extract-xiso issue #81 discusses
  best-fit conversions and configurable charset behavior. XISOSharp currently
  uses Latin-1 internally and has `--name-policy reject|sanitize|skip` on
  extraction and `--strict-names` on create/patch/apply.
- Add optional CP1252/Latin-1 mapping documentation/tests (especially bytes
  `0x80–0x9F`), a create/pack/copy-in `--name-policy sanitize|auto-rename|warn`
  mode (rather than only `--strict-names`), and consistent host/name collision
  diagnostics.

### `FMT-08` - ZArchive polish

- **Status (2026-12-19): Implemented (ZArchive core).** `CreateZar` now filters
  nested `$SystemUpdate` directories at every depth (aligning with `FIX-01` and
  `-s`/`--zar`), and `ListZar`/`ExtractZar`/`ComputeFileHash`/`ComputeZarChecksum`/
  `ConvertZarToIso`/`ZarBlockDevice`/`XisoZarArchive.OpenVirtualImage` share the
  same nested directory filter. `ExtractZar` gains size-aware `skipExisting`
  (torn files rewritten), `jobs` 1..64 bounded parallel file copies for host
  directories, structured progress including `FinishedPacking`, cancellation,
  and stream/`IFilesystem` source/destination overloads. Added `ListZar(Stream)`,
  `ExtractZar(Stream, ...)`, `ConvertZarToIso(Stream source, string|Stream
  destination, ...)`, `ZarBlockDevice(Stream, leaveOpen, removeUpdate)`,
  `CreateZar(Stream XISO source...)`/stream output and
  `CreateZar(ISourceFilesystem, ...)`. CLI ZAR extraction honors `--jobs`;
  `convert`/`--zar` honor `-s`/`--remove-update`. Cross-cutting API-01
  stream/device overloads for non-ZAR writers remain tracked separately.
- **Status (2026-12-19): Partially implemented (earlier pass).** Added `removeUpdate` overloads
  for `ListZar`, `ExtractZar`, `ComputeFileHash`, `ComputeZarChecksum`,
  `ConvertZarToIso`, `ZarBlockDevice` and `XisoZarArchive.OpenVirtualImage`; CLI
  list/extract/`--unpack`/convert honor it (`convert --remove-update`), and CLI
  ZAR extraction no longer rejects `--jobs`.
- Audit `removeUpdate` filtering in all ZAR operations (list/extract/hash/
  convert) and add tests for nested `$SystemUpdate`; align with `FIX-01`.
- Add `--jobs`/progress/cancellation to `ExtractZar` and CLI ZAR extraction
  (currently CLI rejects `--jobs` for ZArchive extraction).
- Support skip-existing/name policy consistently in list/extract/convert and
  expose stream/`ISourceFilesystem` inputs/outputs (`API-01`/`API-04`).

### `FMT-09` — GOD/SVOD writer

Read-only GOD/SVOD is deliberate; converting from ISO to GOD would involve
package metadata, hash-tree layout, fragment naming/parent resolution and
signing/header semantics. Treat as research/P3, not part of current read-only
support.

### `FMT-10` — Standard ISO9660/ECMA-119/track parsing

- **Status (2026-12-20): Implemented (read-only descriptor inspector + explicit
  boundary).** `XisoIso9660.Read` (path/stream, optional leading-sector base)
  and the CLI `iso9660-info`/`--iso9660-info` verb parse the ECMA-119 descriptor
  sequence from logical sector 16: boot record (including the El Torito boot
  catalog LBA), primary/supplementary volume descriptors (identifiers,
  volume/path-table geometry, root directory record, dates, application use,
  Joliet escape sequences), volume partition descriptors, set terminator,
  both-endian mismatch and malformed-record warnings, with `--json` output.
  Tests cover synthetic ISO9660 images (Joliet, El Torito, partition
  descriptors, base-sector offset, JSON/text output and no-descriptor errors) in
  `BacklogBatch10Tests`. **Boundary:** this is deliberately descriptor-only;
  generic ISO9660 directory/path-table extraction, UDF and CD/DVD track-TOC
  parsing remain out of scope, and `XisoDiscInfo`/`XisoReader` XDVDFS behavior is
  unchanged. The boundary is documented in `docs/known-limitations.md`,
  `docs/cli.md`, `docs/xiso-format.md` and the man page.
- Original item: XISOSharp's `XisoDiscInfo` handles XGD PFI/SS/partition/security
  ranges and volume descriptors well, but full generic ISO9660/UDF/track-TOC
  parsing is not a goal. If desired, add a read-only ISO9660 descriptor
  inspector or clarify the boundary in docs; do not replace XDVDFS-specific
  behavior.

---

## 3a. Xbox disc metadata, DMI and Security-Sector toolkit

Derived from `References/ParseXboxMetadata-main` (`ParseDMI.py`, `ParseSS.py`,
`CleanSS.py`, `RepairSS.py`, `RebuildSS.py`, the XGD1/XGD2/XGD3
`Structure of ... SS and DMI.pdf` specifications, and the XBE/XEX parsers).

| ID | Item | Type | Priority |
|---|---|---|---|
| `DISC-01` | DMI sector parser, model, inspection and validation | Implemented | P2 |
| `DISC-02` | Full SS sector parser/model (`SS.bin`/raw sector) and `sectors.txt` bridge | Implemented | P1 |
| `DISC-03` | SS cleaning, challenge-table repair, and raw-2064-sector SS rebuild | Implemented | P1/P2 |
| `DISC-04` | PFI/DMI/SS cross-validation and Redump rebuild integration | Implemented | P2 |
| `DISC-05` | Extended XBE/XEX certificate metadata from ParseXBE/ParseXEX | Implemented | P2 |
| `DISC-06` | Disc-sidecar automation (`DMI.bin`/`SS.bin`/`sectors.txt` discovery/naming) | Implemented | P2 |

### `DISC-01` — DMI sector metadata

- **Status (2026-12-19): Implemented.** `XisoDmi.Parse`/`ParseFile` +
  `DiscManufacturingInfo` parse XGD1/XGD2-3 fields, trailers, PFI CRC map,
  signature/checksum and warnings; `disc-info` accepts `--dmi` and auto-discovers
  sibling `DMI.bin`; `dmi-info`/`--json` exposes the model.
- ParseXboxMetadata's `ParseDMI.py` reads the 2048-byte Disc Manufacturing
Information sector and its reserved/trailer layout:

- **XGD1:** system byte `0x01` (`0x000`), XMID (`0x008..0x010`, NUL-terminated),
  DMI FILETIME (`0x010..0x018`), reserved ranges `0x001..0x008` and
  `0x019..0x634`, trailer at `0x634..0x800` when non-zero, PFI CRC map
  (`0x7DC..0x7E4`), Xbox signature (`0x7E4..0x7F0`, expected
  `0002000058424F5800000000`) and big-endian final checksum (`0x7F0..0x800`).
- **XGD2/XGD3:** system byte `0x02` (`0x000`), DMI FILETIME (`0x010..0x018`),
  XOR key id (`0x018`: `1` = beta, `2` = retail), Media ID (`0x020..0x030`,
  shown as 12-byte hex + `-` + 4-byte hex), XeMID (`0x040..0x050`,
  NUL-terminated), reserved ranges `0x001..0x010`, `0x019..0x020`,
  `0x030..0x040` and `0x050..0x634`, same PFI CRC trailer and checksum.
- The PFI CRC lookup table covers XGD1, XGD2 Waves 0–20, XGD3 Beta/Common and
  the XGD2 Hybrid disc. `XisoDiscInfo` already parses PFI geometry and detects
  waves from the PVD timestamp, but has no DMI parser, FILETIME decoding or
  PFI-CRC map.

**Proposed work:** add a DMI model/parser (`XisoDmi`/`DiscManufacturingInfo`)
with warnings for malformed system bytes, non-zero reserved ranges, unknown
PFI CRC, invalid Xbox signature/trailer and bad timestamps/checksum; expose it
in `XisoDiscInfo`/`disc-info --json` when supplied a `DMI.bin` sidecar or
explicit path (probe embedded DMI positions only after confirming them on a
verified fixture); add synthetic XGD1/XGD2/XGD3 tests plus optional local
ParseXboxMetadata fixture checks. Use the PFI-CRC mapping as a wave/layout
fallback in `DISC-04`.

### `DISC-02` — Full security-sector parser/model

- **Status (2026-12-19): Implemented (core).** `XisoSecuritySector.Parse`/
  `ParseFile` + `SecuritySectorInfo` cover XGD1/XGD2/XGD3 (+SSv2) layout
  detection, embedded PFI/LBA fields, CPR_MAI, CCRT/challenge/response tables
  (AES/RC4 decryption), timestamps/GUIDs/markers, duplicated range tables,
  CRC32/Redump/fixed-angle/internal/abgx hashes, warnings, and `ss-info`/JSON;
  `disc-info` accepts `--ss` and auto-discovers `SS.bin`/`SS_*.bin` with range
  cross-validation.
- XISOSharp currently reads only the embedded SS range count at `0x660` and the
first range table at `0x661` (`XisoDiscInfo`), plus `sectors.txt` through
`SecuritySectors` (which returns only start sectors and keeps only the first
range for XGD2/3). It does not expose the rest of the 2048-byte SS sector.
Missing from the ParseXboxMetadata reference behavior:

- **Layout/type detection:** layer-break bytes `0x00D..0x010` (`0x2033AF` =
  XGD1, `0x20339F` = XGD2, `0x238E0F` = XGD3), system marker at `0x4BA` and
  malformed-XGD2 / XGD3-SSv2 (non-zero table at `0x020..0x068`) handling.
- **PFI block inside the SS:** version/book type/max rate/disc size/layer
  type/path/layer count/reserved/track density/linear density/BCA flags and
  PSN data-start/layer-break/data-final calculations with warnings for
  unexpected values (reconcile offsets/coordinates with the existing
  `XisoDiscInfo` PFI fixtures before changing validation).
- **SS header/fields:** `Unknown1`/`Unknown2` values (`0x100..0x108`), SHA-1
  at `0x108..0x11B`, `CPR_MAI` key (`0x2D0..0x2D4`, or `0x0F0..0x0F4` for
  XGD3 SSv2 layout), CCRT version/count (`0x300`/`0x301`), XGD1 obfuscated
  challenge-response entries (`0x302..0x3FF`), XGD2/XGD3 chained-AES challenge
  table metadata (`0x304..0x400`), creation/authoring/certificate/mastering
  timestamps, certificate/authoring/mastering GUIDs, SS SHA-1/signature A/B,
  Media ID (`0x460..0x470`), markers at `0x49E`, `0x4BA`, `0x5FA`, `0x65F`,
  and both duplicated range tables (`0x661..0x730` and `0x730..0x7FF`).
- **Challenge/response and range validation:** decrypted CT/CID/tolerance/type/
  CD/response/angles, CT/RT mapping, angle limits and Kreon/0800/SSv1/SSv2
  profile warnings; PSN range display including layer-1 complement mapping;
  SS CRC32, Redump/fixed-angle CRC32 hashes and `abgx360` `SS_XXXXXXXX.bin`
  filename derivation.
- **Inputs/integration:** 2048-byte `.bin`/`SS_*.bin`/`*.ss` sidecar or raw
  sector input, conversion/validation against `sectors.txt` ranges (see also
  `ARC-02`), and `XisoDiscInfo`/`disc-info --ss` + `ss-info`/JSON output.

### `DISC-03` — SS cleaning, repair and rebuild

- **Status (2026-12-19): Implemented.** `XisoSecuritySector.Clean` (XGD1
  `--fix`, XGD2 SSv1/SSv2, XGD3 SSv2/Kreon layouts), `.Repair` (AES challenge
  table decrypt/validate/rewrite, unsafe-layout rejection) and
  `.Rebuild`/`.RebuildFromRaw` (raw 2064-byte sector descramble/repair/clean);
  CLI `clean-ss`, `repair-ss`, `rebuild-ss` support `-o`, `--dry-run`, atomic
  writes and `.old` backups.
- Port the behavior/specification of the three Python tools as clean-room C#
library APIs and CLI verbs. The reference scripts rewrite inputs in place;
XISOSharp should keep explicit dry-run, atomic replace/backup and structured
warnings/errors instead:

- **`CleanSS`** (`XisoSecuritySector.Clean`): fixed-angle cleaning for XGD2
  (SSv1 and `--ssv2` profiles) and XGD3 (both the `0x020` table /
  `0x048`-based SSv2 layout and the `0x200` table / `0x228`-based Kreon-style
  layout); `--fix` zeroes stray `0x200..0x2D0`
  challenge data in XGD1; reject wrong-size/unknown layer-break inputs.
  Document that the `--ssv2` fixed-angle profile does not match the Redump
  hash (use the XGD2 Redump profile for archival hashes).
- **`RepairSS`** (`RepairSS`): decrypt the 252-byte XGD2/XGD3 challenge table
  with the reference AES-ECB primitive + chained previous-ciphertext XOR;
  enforce CCRT version `2`, count `21`, marker `0x65F == 0x02`,
  `0x49E == 0x04`, matching duplicated range tables, `CPR_MAI`/CT01 match,
  encrypted-entry count 21 and supported CT/RT/angle ranges; reconstruct
  mismatched CD/response fields or refuse unsafe inputs; explicitly reject
  XGD1, bad/Kreon XGD3, reserved-byte contamination, CT01 conflicts and
  unsupported layouts. Keep angle cleaning separate (`CleanSS`) to match the
  reference behavior.
- **`RebuildSS`** (`RebuildSS`): accept a raw 2064-byte lead-out sector
  (12-byte prefix + 2048-byte SS), extract its `CPR_MAI`, descramble range
  indices by XOR with repeated `CPR_MAI`, rebuild the range tables at
  `0x661..0x730` and duplicated `0x730..0x7FF`, copy `CPR_MAI` to `0x2D0`
  (or `0x0F0` for XGD3), repair the challenge table and apply fixed-angle
  cleaning; handle the XGD1 range-only path and reject malformed/reserved
  XGD2/XGD3 raw sectors. Document the resulting SSv1/SSv2 profile/hash.
- Expose deterministic results, warnings/errors, progress/cancellation and
  round-trip tests; cross-check hashes/filenames against ParseXboxMetadata
  where fixtures are available.
- **Licensing guardrail:** reference scripts have no license file in the local
  copy; derive implementation from the format PDFs/spec and behavior tests, do
  not copy Python code verbatim. Do not commit third-party example files.

### `DISC-04` - PFI/DMI/SS cross-validation and archival integration

- **Status (2026-12-20): Implemented.** `XisoDiscInfo.Read` discovers
  explicit/sibling DMI/SS sidecars, embeds them in `disc-info --json` and
  validates PFI geometry (version/book type/max rate/disc size/layer type/path/
  layer counts/reserved/track/linear density/BCA flags and layer break), PFI
  layer break vs SS layer break, DMI PFI CRC vs PVD wave/PFI metadata, SS PSN
  data-start/final (PSN base + layer-1 complement coordinates) vs image ranges,
  SS range-table duplicates/CPR_MAI vs CT01, and DMI Media ID/XeMID consistency.
  DMI/SS are used as lower-confidence XGD type/wave fallback only when Redump
  size/PVD wave is inconclusive. `disc-info` adds atomic
  `--export-ss`/`--export-dmi`/`--export-sectors`; `rebuild` accepts validated
  `SS.bin`/`SS_*.bin`/`*.ss` or `sectors.txt` sidecars; synthetic XGD1/XGD2/XGD3
  tests cover the geometry, cross-checks and fallback paths.
- Extend `XisoDiscInfo`/`disc-info --json` with DMI/SS records and warnings:
  PFI geometry validation (version/book type/max rate/disc size/layer type/
  path/layer counts/reserved/track/linear density/BCA flags), PFI layer break
  vs SS layer break, DMI PFI CRC vs PVD wave/PFI metadata, SS PSN data-start/
  final (converted from `PSN - 196608` and layer-1 complement coordinates) vs
  Redump image ranges, both range-table copies (`0x661..0x730` vs
  `0x730..0x7FF`), `CPR_MAI` vs CCRT CT01 challenge data, and DMI Media ID/
  XeMID consistency. Use DMI/SS as XGD type/wave fallback only when Redump
  size/PVD wave is inconclusive, with lower-confidence warnings.
- Let `rebuild` accept an `SS.bin` (derive ranges and optionally source SS
  sectors) or SS-derived `sectors.txt`, and add `--export-ss`/`--export-dmi`
  or a sidecar-extraction command for archival workflows.
- Add tests with synthetic XGD1/XGD2/XGD3 sectors and optional local
  ParseXboxMetadata examples (never bundle third-party fixtures); ensure
  lossy/playable rebuild (`ARC-01`) never claims Redump parity without valid
  layout/SS evidence.

### `DISC-05` — Extended XBE/XEX certificate metadata

- **Status (2026-12-19): Implemented.** `XbeInfo` adds `XbeTimestamp`,
  `HeaderSize`, `CertificateOffset`, `CertificateOffsetMatchesHeaderSize` and
  `TitleIdDisplay`; `XexInfo` adds certificate 16-byte Media ID
  (`CertificateMediaId`), `RegionNames`/`FormatRegionNames` full expansion,
  `BaseVersion` and `SavegameId`; `xbe-info`/`xex-info` text and JSON expose them.
- ParseXboxMetadata exposes some fields not yet surfaced by XISOSharp models.
Several proposed fields already exist, so keep the delta precise:

- **`XbeInfo`:** already covers certificate size/timestamp, title ID/name,
  alternate title IDs, allowed media, game region, ratings, disc number and
  certificate version (`Version` at cert `+0xAC`). Add the XBE header
  `XbeTimestamp` (`0x114`), optional `HeaderSize`/certificate-offset
  consistency diagnostics, and a `decode_title_id`-style display helper if
  useful. Note the reference `ParseXBE.py` warns on a 492-byte certificate
  while the standard XBE certificate is 464 (`0x1D0`) bytes and XISOSharp
  currently rejects anything else; treat 492 as a reference discrepancy and
  only relax/add diagnostics if a verified fixture proves a real variant.
  Expose new fields in `--xbe-info --json`.
- **`XexInfo`:** already covers execution-info `MediaId` uint, title ID,
  version, platform, disc number/count, region bitmask and allowed media types
  from security info. Add the XEX certificate 16-byte **Media ID** (offset
  `security + 0x140`, displayed as 12-byte hex + `-` + 4-byte hex), full
  ParseXEX-style region bitmask expansion (Region Free, NTSC/U, NTSC/J,
  NTSC/J excluding China, Other Asia, China, Japan, PAL/Europe, Oceania), and
  execution-info `BaseVersion`/`SavegameId` if useful. Verify the reference's
  TODO list (ratings/timestamps) against the XEX2 layout/SabreTools before
  modeling—it may not map to real XEX fields. Expose in `xex-info`/
  `title-info --json` and keep the existing region formatter compatible or
  additive.
- Add `ParseXboxMetadata-main/examples/xex/` as an optional local vector set
  for parser parity (do not commit third-party XEX files into release
  artifacts).

### `DISC-06` - Sidecar discovery and automation

- **Status (2026-12-20): Implemented.** `XisoSidecars.Discover`/`Resolve`
  centralizes discovery for `DMI.bin`/`DMI*.bin`, `SS.bin`/`SS_*.bin`/`*.ss`,
  `sectors.txt`, `.video.iso`, `.filler`, `.seed` and `su20076000_00000000`
  companions across `disc-info`, `rebuild` and metadata verbs: explicit options
  always win, canonical names beat patterned candidates, ambiguous patterned
  sets are reported and left unselected, and missing explicit paths produce
  actionable warnings. SS/DMI are validated before cross-validation/rebuild
  use; `disc-info --export-*`, `ss-info --sectors-out` and SS transform `-o`
  writes are atomic with `--dry-run`, overwrite prompts, `.old` backups unless
  `--no-backup`, and never silently overwrite existing reference sidecars.
- ParseDMI/ParseSS/CleanSS/RepairSS/RebuildSS accept single files or directories
(recursive `-r`, `DMI*`/`SS*` `.bin` filters, in-place mutation). Give
XISOSharp consistent discovery rules for `DMI.bin`, `SS.bin`/`*.ss`,
`sectors.txt` and `.video.iso`/`.filler`/`.seed`/`--update` companions:
prefer explicit option over discovered sibling, detect ambiguous/mismatched
sidecars, validate SS/DMI before use, report actionable messages, and support
dry-run/backup/atomic writes for batch archival workflows (`disc-info`,
`validate`, `rebuild`, extraction/export). Do not silently overwrite reference
sidecars with transformed versions.

### STFSSharp integration

`D:\repo\CSharp_STFSSharp` confirms the standalone read-only **StfsSharp**
surface (`StfsFile`, `StfsPackage`, `GodHeader`, `GodVolume`,
`GodVolumeStream`, `StfsPackage.ReadFileChunks`, `StfsPackage.CopyTo`,
`StfsPackage.ExtractTo`, `StfsPackage.Validate`, `StfsPackageInfo`,
`GodVolumeInfo`, `StfsTitleInfo`, `GodTitleInfo`, `StfsValidationReport`,
`StfsProgress`/`StfsProgressKind` and `ExtractNamePolicy`) and its explicit
non-goals (no STFS writes/rebuild/re-signing/signature verification, no
CON/LIVE/PIRS, no saves/profiles/DLC). XISOSharp references NuGet
`StfsSharp` 1.0.0 and already uses it for GOD/SVOD input, STFS package
listing/extraction/validation, title metadata, per-file checksums/hashes via
`ReadFileChunks`, and STFS-to-ISO conversion, so **no duplicate reader
implementation is needed**.

| ID | Item | Type | Priority |
|---|---|---|---|
| `STF-01` | Expose `StfsPackageInfo`/`GodVolumeInfo` layout and `Validate` reports in CLI/JSON | Implemented | P2 |
| `STF-02` | STFS/GOD progress/cancellation and extraction option parity | Implemented | P2 |
| `STF-03` | Direct STFS/GOD streaming pipelines to ISO/CISO/CCI/ZAR (`INP-05`: implemented) | Implemented | P2 |
| `STF-04` | Detection/factory/adapter reuse and public GOD adapter docs | Implemented | P3 |
| `STF-05` | Sibling integration-doc drift and XISOSharp contract docs | Implemented | P3 |

- **`STF-01`:** **Status (2026-12-19): Implemented.** Added `stfs-info` (with
  `--validate` and `--json`, exposing `StfsPackageInfo` fields and structured
  `StfsValidationReport`) and `god-info` (`--json`, `GodVolumeInfo` layout,
  fragments and optional `GodTitleInfo`).
- **`STF-01` detail (historical):** `title-info --json` currently reports only title/ID/disc count/
  content type plus embedded XEX metadata; `title-info` text does not print
  package/volume layout. `validate` prints `StfsValidationReport` text
  (`FilesChecked`, `BlocksChecked`, `HashTablesChecked`, issues) but has no
  machine-readable STFS report. Add a dedicated `stfs-info`/`god-info` command
  or `--layout`/`--json` fields covering `StfsPackageInfo` (`PackageLength`,
  `HeaderSize`, `FirstBlockOffset`, `TotalBlockCount`, `FreeBlockCount`,
  `FileTableBlockCount`, `FileTableBlockNumber`, `IsReadOnlyFormat`,
  `FileCount`, `DirectoryCount`, `TotalFileSize`, `Kind`, `ContentType`) and
  `GodVolumeInfo` (`HeaderPath`, `DataDirectory`, `DataFileCount`,
  `StartingBlock`, `DataBlockCount`, `EnhancedGdf`, `Length`, `Parts`), plus
  structured `StfsValidationReport` and title info.
- **`STF-02`:** **Status (2026-12-20): Implemented.** `StfsImage.Extract` now bridges `StfsProgress` synchronously into `IProgress<ProgressInfo>` (`DirectoryAdded` -> `DirAdded`, `FileAdded` -> `FileAdded`, path/sector/size preserved), checks cancellation before and after `ExtractTo`, and rejects `UnpackOptions.ContinueOnError` with `NotSupportedException` (whole-call upstream limit). CLI `-x`/`--unpack` STFS extraction shares the progress bridge, logs per-file progress and updates scoped `Logger` totals; `--skip-existing`/`--name-policy` parity is retained, `--jobs` runs sequentially, and GOD extraction continues through the sector-image extractor with full progress/cancellation option parity. Cancellation is verified for STFS and GOD extraction; per-entry recovery or parallel STFS extraction still requires upstream `StfsSharp.StfsPackage.ExtractTo` support (not faked in XISOSharp).
- **`STF-02` detail (historical):** CLI STFS extraction passed `progress: null` to
  `ExtractTo` and rejected `--continue-on-error`; wire `StfsProgress` into
  `IProgress<ProgressInfo>`, verify cancellation throughout `ExtractTo` and
  document or close `--continue-on-error`/`--jobs` gaps (`CLI-03`: `--jobs` is
  now accepted by CLI extract/unpack and runs sequentially; `--continue-on-error`
  remains rejected). Note
  `ExtractTo` is whole-call and throws on the first unsafe/truncated entry;
  per-entry recovery or parallel extraction would require upstream StfsSharp
  support (do not fake it in XISOSharp).
- **`STF-03`:** **Status (2026-12-20): Implemented via `INP-05`.**
  `XisoConverter` exposes STFS as a lazy `ISourceFilesystem` over
  `StfsPackage.CopyTo` and packs it directly to ISO/CISO/CCI/ZAR (with a bounded
  temp ISO only for CISO/CCI), sharing `--remove-update`, deterministic FILETIME
  and validation policy with the sector/GOD/ZAR pipelines; GOD streams directly
  through `XisoImageSource.OpenRead`. The older
  `XisoReader.RewriteStfsPackage` temp-directory path remains for compatibility.
- **`STF-03` detail (historical):** `XisoReader.RewriteStfsPackage` extracts an
  STFS package to a temporary directory and repacks it; direct STFS/GOD streaming
  pipelines should consume `StfsPackage.CopyTo`/`ReadFileChunks` and
  `GodVolumeStream`/`GodVolume` into ISO/CISO/CCI/ZAR without a temp tree
  (keeping bounded temp files only where the target format needs random
  access). Share naming, deterministic file time, skip-sectors and validation
  policy with `INP-05`.
- **`STF-04`:** **Status (2026-12-20): Implemented.** `XISOSharp.BlockDevice.GodVolumeBlockDevice`
  is now a public read-only `IBlockDevice` adapter with path/`FileShare` and
  `GodVolume` constructors, `FromVolume`, metadata properties and
  `XisoImageSource.OpenGodBlockDevice`/`OpenBlockDevice(GodVolume)` factories;
  docs cover those paths plus `GodVolume.OpenStream()` for consumers such as
  SimpleXisoDrive/XISOStudio. XISOSharp, CLI, GUI and tests now open GOD/STFS
  through `StfsSharp.StfsFile.IsContainer`/`OpenGodVolume`/`OpenPackage`, and
  the paired `GodHeader.IsGodContainer` + `StfsPackage.IsStfsPackage` guards in
  reader/patcher/repairer/splitter/CLI/GUI use the shared container helper.
  Public API baseline, README/library/API/testing docs and tests updated.
- **`STF-04` detail (historical):** `GodVolumeBlockDevice` is internal, while
  `XisoImageSource.OpenBlockDevice` already returns an `IBlockDevice` over GOD
  and `GodVolume.OpenStream()` provides a seekable `Stream`. Document those
  public paths for consumers (SimpleXisoDrive/XISOStudio) or expose a direct
  `GodVolume` → `IBlockDevice` factory. Reuse `StfsFile.IsContainer`/factory
  helpers to reduce scattered `GodHeader.IsGodContainer` +
  `StfsPackage.IsStfsPackage` checks in CLI/reader/patcher/repairer.
- **`STF-05`:** **Status (2026-12-20): Implemented.** Rewrote sibling
  `docs/interop.md` to describe direct `StfsSharp` 1.0.0 consumption, the
  public `GodVolumeBlockDevice`/`XisoImageSource.OpenGodBlockDevice` adapter
  and `StfsImage`, and the removed 1.x facades (no facades are scheduled for
  reintroduction/removal). Aligned `docs/known-limitations.md`,
  `docs/api-xisoreader.md`, `docs/library.md` and READMEs with the independent
  MIT clean-room read-only dependency and its non-goals: no STFS/CON/LIVE/PIRS
  writing/rebuild/re-signing, no saves/profiles/DLC, SHA-1 hash-tree validation
  only (no RSA signatures), no FATX parsing inside GOD/SVOD, and
  `InvalidDataException` for truncated marketplace GOD stubs.

---

## 4. Archival, validation, repair and metadata workflows

| ID | Item | Type | Priority |
|---|---|---|---|
| `ARC-01` | Rebuild from trimmed/wiped XISO without filler (playable/lossy mode) | Implemented | P2 |
| `ARC-02` | `sectors.txt` export/generation and security-range tooling | Implemented | P2 |
| `ARC-03` | DAT parser/verifier breadth (schemas, streams, compressed DATs, batch) | Implemented | P2 |
| `ARC-04` | Deep data/layout audit and richer conversion validation | Implemented | P2 |
| `ARC-05` | Broader safe repair/salvage and recovery reporting | Implemented | P2 |
| `ARC-06` | Skeleton/hash sidecar algorithms and streaming | Implemented | P2 |

### `ARC-01` — Lossy/trimmed rebuild

- **Status (2026-12-19): Implemented.** `XisoRebuildOptions` + `RebuildRedump`
  overload and `RebuildPlayable` zero-fill missing filler/security gaps, pad
  trimmed game partitions, optionally omit video (`AllowMissingVideo`), and emit
  explicit non-Redump warnings; strict mode refuses trimmed XISOs without
  filler. CLI: `--rebuild-mode strict|playable`, `--allow-missing-filler`,
  `--allow-missing-security-sectors`, `--allow-missing-video`, `--playable`.
- XboxKit's `RebuildISO.cs` TODO asks to allow rebuilding from a trimmed XISO
without filler, even if hashes do not match Redump. Add an explicit non-archival
mode (`rebuild --allow-missing-filler` or `--rebuild-mode playable`) that
zero-fills/approximates missing gaps with clear warnings and refuses to label
output as Redump-matching; keep strict archival rebuild unchanged. Include
options for missing security sectors, video partition requirements and
recomputed sizes. Tests should prove lossless mode still requires sidecars,
while playable mode produces a structured image with warnings.

### `ARC-02` - Security-sector tooling

- **Status (2026-12-20): Implemented.** `SecuritySectorInfo.ToSectorsTxt()`
  and `XisoDiscLayout.ToSectorsTxt()` generate `sectors.txt` from detected
  Redump layout or SS metadata; `SecuritySectors.ParseFile` accepts both text
  and validated 2048-byte `SS.bin`/`SS_*.bin`/`*.ss` sidecars; `disc-info
  --export-sectors/--export-ss/--export-dmi` and `ss-info --sectors-out`
  export atomically with dry-run/backup/overwrite protection; exported files
  validate against `rebuild --security-sectors`; JSON schema examples are
  documented in `docs/cli.md` and `docs/archival.md`.
- `SecuritySectors.Parse` and `XisoDiscInfo` read security ranges; add generation/
export of a `sectors.txt` sidecar from detected Redump layout or a
DAT/disc descriptor, validation against `rebuild --security-sectors`, and JSON
schema examples. This helps archival users repair missing/malformed sidecars.

### `ARC-03` — DAT verification breadth

- **Status (2026-12-19): Implemented.** `XisoDat` accepts plain/`.gz`/`.zip`
  DATs and path/stream/text overloads (`Parse`, `ParseText`, `Verify`), handles
  namespaces and `game`/`machine`/`software` + `rom`/`disk`/`file` entries,
  rejects DTD/entity expansion, deduplicates, and adds deterministic recursive
  input expansion (`ExpandImageInputs`); `verify-dat` accepts
  `--recursive`/`--batch` directory inputs.
- Support common Redump/No-Intro/Logiqx XML variations (namespaces, `disk`/
  `file` elements, optional attributes, entity/CRLF handling), gzip/zip-compressed
  DAT files, stream/DAT text overloads, and recursive/batch directory matching.
- Add `verify-dat --batch`/`--recursive` and clearer unmatched/missing reports;
  define deterministic ordering for mixed archive/container inputs.
- Harden XML parsing with DTD/entity-expansion regression tests.

### `ARC-04` - Deep audit and validation

- **Status (2026-12-20): Implemented.** Added `XisoAuditOptions` and
  `XisoReader.AuditXiso(string|IBlockDevice, XisoAuditOptions)` with
  `VerifyData` (end-to-end file extent reads, truncation/unreadable reporting,
  sector overlap detection, per-file MD5/SHA-1/SHA-256 hashes, progress and
  cancellation) surfaced as CLI `-V --deep`/`--verify-data`. `XisoValidator`
  adds opt-in policy checks (`VerifyAttributes`, `RequireDeterministicAttributes`,
  `VerifyVolumeTimestamp`/`ExpectedVolumeFileTime`, `VerifySectorLayout`/
  `VerifySectorGaps`) across container-aware image views (CISO/CCI/split/GOD/
  STFS/ZAR/directories) with structured `Detail` issue data in logs, JSON
  reports and `validate --json`; CLI `--validate-attrs`,
  `--validate-deterministic-attrs`, `--validate-layout` and
  `--validate-timestamp` mirror them while checksums remain opt-in.
- Add optional **data-integrity audit** (verify file extents/readability and
  per-file hash tree, optional sample/full hashing) beyond the current
  structural `AuditXiso` checks; expose `--deep`/`--verify-data`.
- Extend `XisoValidator.ValidateConversion` with policy checks for directory
  attributes/empty directories, sector layout overlaps/gaps, volume timestamp
  and deterministic attributes; keep checksum comparison as an opt-in mode.
- Allow comparing CISO/CCI/split/GOD/STFS/ZAR inputs consistently (using
  container-aware tree views) and return structured issue details for GUI/JSON
  consumers.

### `ARC-05` - Repair/salvage coverage

- **Status (2026-12-20): Implemented.** `XisoRepairer` now additionally normalizes malformed directory-table padding gaps/tails to `0xFF`, normalizes empty `0x00` file attributes to `Arc` without clobbering valid RO/HID/SYS/NOR bits, and normalizes zero-length empty-directory entries whose sector holds the standard empty-table sentinel to one sector; duplicate/case-colliding names and malformed zero-length pointers are reported as unfixable audit issues rather than invented. `AuditXiso` reports duplicate case-insensitive names, empty attribute bytes and malformed table padding. `RepairResult.Fixes` and `SalvageResult.Manifest`/`SkippedEntries` add structured detail; `RepairInPlace`/`Salvage` accept progress and cancellation; salvage preserves masked source attributes on carried entries, records skipped/corrupt entries with path/category/reason/sector/size/attributes/available-bytes, and cancellation cleans staging/partial output. CLI `--repair`/`--salvage` emit detailed JSON reports (`fixed`/`remaining`, `copied`/`manifest`/`outputIssues`) and `--salvage-manifest <file>` (`--manifest` alias) writes a standalone manifest. Unrecoverable/truncated classes remain explicitly reported, never silently invented.
- Original scope: Expand `XisoRepairer` beyond class-C fixes where safe (e.g., name/path
  separator normalization already covered; evaluate duplicate/case collisions,
  malformed padding/zero-length directory edge cases, and non-destructive
  attribute normalization).
- Add progress/cancellation and detailed machine-readable reports; allow
  salvaging readable entries while preserving partial metadata and emitting a
  manifest of skipped/corrupt entries. Keep unrecoverable/truncated classes
  explicitly reported, never silently invented.

### `ARC-06` — Skeleton and hash sidecars

- **Status (2026-12-19): Implemented.** `XisoSkeleton.Petrify` supports
  MD5/SHA-1/SHA-256 sidecars (`HashAlgorithmName` overload, CLI
  `--petrify-hash`/`--petrify-algorithm`), stream and async overloads
  (`Petrify(Stream, Stream, TextWriter?, ...)`, `PetrifyAsync`), and progress;
  `Apply`/`ApplyAsync` and `VerifyHashes` accept progress and detect the
  sidecar algorithm by digest length. `ComputeFileHashSidecar` gained a
  progress overload and already verifies containers/ZAR/STFS through
  `VerifyHashes`/`verify-hashes`.
- `XisoSkeleton.Petrify` currently writes a fixed SHA-1 `.hash` sidecar; add
  algorithm selection (SHA-1/SHA-256/MD5), stream/async overloads, and
  `Apply`/`VerifyHashes` cancellation/progress.
- Expose a helper to verify per-file hash sidecars against containers/ZAR/STFS
  consistently with `file-hashes`/`verify-hashes`.

---

## 5. CLI missing features and UX enhancements

| ID | Item | Type | Priority |
|---|---|---|---|
| `CLI-01` | Multi-image extract/unpack batch naming and destination policy | Implemented | P2 |
| `CLI-02` | JSON summaries and progress events for mutating/batch verbs | Implemented | P2 |
| `CLI-03` | `--jobs` parity for ZAR/STFS extraction and other heavy paths | Implemented | P2 |
| `CLI-04` | Batch coverage for `verify-dat`, `verify-hashes`, `file-hashes`, `hash`, `checksum` | Implemented | P2 |
| `CLI-05` | Expose new patcher operations/options (`--copy-in` symlink/dry-run, delete/move/mkdir/grow) | Implemented | P2 |
| `CLI-06` | `--file-time`/`--deterministic` on directory `compress` and batch-equivalent controls | Implemented | P2 |
| `CLI-07` | Optional compatibility alias/policy flags (`-o[ffset]` style, charset, progress verbosity) | Implemented | P3 |

### `CLI-01` - Multi-image extract/unpack naming

- **Status (2026-12-20): Implemented.** `--output-name <template>` is accepted
  by extract and `--unpack` with `{name}`/`{stem}`, `{index}`, `{ext}` and
  `{format}` (`tree` for extraction folders). Multiple images sharing a `-d` or
  `--unpack` destination default to one `<dest>/<stem>` folder per image;
  duplicate, nested, existing-file and input-colliding destinations are rejected
  before writing. Single-image extraction keeps writing directly into the
  explicit destination, and `--unpack --batch <dir> [dest]` supports multi-image
  unpacking (including ZAR/STFS containers).

Currently an explicit single destination cannot safely extract multiple images
without collision risk. Add `--output-name <template>` support for
extract/`--unpack` (and possibly list/tree/hash outputs) with tokens such as
`{name}`, `{stem}`, `{index}`, `{ext}`, `{format}`, plus a policy for creating
per-image folders. Validate collisions before writing and preserve existing
single-image behavior.

### `CLI-02` - Machine-readable output for all operations

- **Status (2026-12-20): Implemented.** Added versioned (`schemaVersion: 1`)
  JSON reports and NDJSON progress events via `--json`, `--progress-json` and
  `--report-json <file|->` across batch container verbs (single and batch),
  extract/unpack/rewrite/create/copy/mutation/repair/salvage/audit, validate,
  checksum/hash/file-hashes/verify-hashes/verify-dat and the existing read-only
  metadata verbs. Reports include per-item status/error/skip/cancellation fields,
  batch conversion skips/failures/validation counts and `errors` arrays for
  collection verbs; human logs, prompts and errors stay on stderr. Schema
  versioning and golden contract tests were added (`CliBatchReportingTests.cs`,
  docs/cli.md JSON output).

`--json` currently applies only to read-only modes; mutating/batch verbs reject
it. Add versioned JSON/NDJSON reporting (`--json`, `--progress-json`, or
`--report-json`) for batch summaries, per-file skip/errors, cancellations,
validation reports, checksums and container conversions, while keeping human
logs on stderr. Document schema versioning and golden tests.

### `CLI-03` - Parallelism gaps

- **Status (2026-12-20): Implemented.** ZArchive extraction already honors
  parallel file jobs; STFS extraction now accepts `--jobs 1..64` (sequential,
  because upstream `StfsPackage.ExtractTo` is whole-call) and `--copy-out`
  accepts `--jobs` for parallel directory copies. `--jobs` is exposed
  consistently for extract/unpack/copy-out/ZAR extraction/STFS/copy-in,
  checksum/hash/file-hashes/verify-dat/verify-hashes and validation workflows,
  with ordered byte-identical output. `--continue-on-error` for STFS remains
  documented as an upstream all-or-nothing limitation (not faked).

`--jobs` is rejected for ZArchive extraction and STFS extraction, and directory
copy-in/other new paths have no parallel/progress story. Add safe parallel
copy/extract support where independent (with deterministic output/log order),
and expose `--jobs 1..64` consistently across extract, unpack, copy-in/copy-out,
ZAR extraction, STFS extraction and hash/validate workflows.

### `CLI-04` - Batch coverage

- **Status (2026-12-20): Implemented.** Batch/mixed-container discovery now
  scans `.iso`/`.xiso`/`.img`/`.cso`/`.cci`/`.zar`/`.stfs` deterministically
  (split sets collapse to `.1`; `.N.zar` stays ordinary) for verify-dat,
  verify-hashes, file-hashes, hash, checksum, main extract/unpack/list/tree/
  rewrite/audit and container verbs. `verify-hashes --batch <dir>` verifies
  companion sidecars with `--output-name`/`--skip-existing`/`--continue-on-error`
  and `--jobs`; `file-hashes` adds multi-image/batch mode, output templates,
  skip-existing, continue-on-error and jobs; `verify-dat` adds `--batch <dir>`,
  `--batch-recursive`, `--jobs` and per-image error reporting; checksum/hash add
  recursive batch scanning, jobs and JSON `errors`. Exact extension and
  offset-rule behavior is documented in `docs/cli.md`.

Extend batch discovery/recursive processing and input filtering to
`verify-dat`, `verify-hashes`, `file-hashes`, `hash`, `checksum`, and mixed
container inputs; document exact extension/offset rules. Add `--output-name`
and skip/continue-on-error semantics consistently to these verbs.

### `CLI-05` / `CLI-06` / `CLI-07`

- **Status (2026-12-20): `CLI-05`, `CLI-06` and `CLI-07` implemented.**
  `CLI-07`: `--offset N` is an additive alias for `--skip-sectors N` (the
  extract-xiso issue #33 `-o[ffset]` request) across the main parser, `disc-info`
  and `convert`; `-o` deliberately remains the output-filename flag and the
  difference is documented. `--charset`/`--name-charset` selects
  `latin1`/`cp1252` XDVDFS name-byte mapping for extract/`--unpack`/`--copy-out`,
  create/`--pack` directory and `--copy-in` (library `XisoNameCharset`,
  `UnpackOptions.NameCharset`, `XisoPatchOptions.NameCharset`, charset-aware
  `XisoWriter.CreateXiso`/`PackFromDirectory` overloads and `XisoNameRules`
  helpers; `--strict-names` honors the selected charset). `--quiet` is a long
  alias for `-q`; `-Q` stays short-only because `--silent` remains the
  established checksum scripting flag, and JSON/progress reporting remains
  `--json`/`--progress-json`/`--report-json`. Documented deliberate
  extract-xiso differences in `docs/cli.md`/man page and covered by
  `BacklogBatch10Tests`.
- **Status (2026-12-20): `CLI-05` implemented.**
  `CLI-05`: `--copy-in`/mutation verbs expose `--dry-run`, `--symlink-mode`,
  `--no-backup`, `--allow-grow`/`--grow`, `--recursive` and delete/move/mkdir/
  set-attrs with named arity errors and end-to-end CLI coverage
  (`BacklogBatch5Tests`, `XisoPatchOptionsTests`).
- **Status (2026-12-20): `CLI-06` implemented.** Directory `compress` accepts
  `--file-time`/`--deterministic` (batch/file sources reject the flag instead of
  ignoring it); `decompress` applies or overrides the output FILETIME (single
  and batch); `convert` preserves GOD/CISO/CCI source timestamps, repacks STFS
  with an optional timestamp, and applies `--file-time`/`--deterministic` to
  plain-`.iso` outputs (single and `--batch --format iso`) while rejecting ZAR/
  CCI/CISO outputs. ZAR conversion synthesizes deterministic FILETIME `0`
  because the archive does not carry volume metadata. Rewrite preserves the
  source timestamp unless `--deterministic`; CISO/CCI preserve logical image
  bytes. Covered by `CliConversionFileTimeTests`.
- Original items:
  - Expose `INP-02`/`INP-03` options (`--copy-in --dry-run`, symlink mode,
    delete/move/mkdir, grow) and report clear errors.
  - Add `--file-time`/`--deterministic` to directory `compress`/`convert` paths and
    ensure CISO/CCI/ZAR/rw operations preserve or set volume FILETIME consistently.
  - Consider compatibility aliases from extract-xiso (`-o[ffset]` style) and
    configurable charset/name-policy flags if user demand exists; document
    deliberate differences rather than silently changing established CLI flags.

---

## 6. GUI (XISOSharp.Gui)

The bundled Avalonia GUI is intentionally a lightweight front-end to the CLI;
XISOStudio already provides the full explorer/converter experience. Choose one
of two directions explicitly:

| ID | Item | Type | Priority |
|---|---|---|---|
| `GUI-01` | Expose existing CLI safety/policy options in tabs (resume, continue-on-error, name-policy, jobs, symlink-mode, strict-names, deterministic, layout/file-time) | Implemented | P2 |
| `GUI-02` | Add Explorer/browser tab with tree, metadata, per-file copy-out, hashes and previews (reuse `XisoExplorer`/`XisoImage`) | Implemented | P2 |
| `GUI-03` | Add missing verbs/panels (Split/Join, Copy-in, Verify hashes/DAT, Disc info, XEX/XBE info) | Implemented | P2 |
| `GUI-04` | In-process library backend instead of shelling out to CLI, with structured progress/cancel | Implemented | P3 |

- **Status (2026-12-20): `GUI-01` implemented.** Extract/Unpack expose
  `--skip-existing`, `--continue-on-error`, `--name-policy` and `--jobs`;
  Create exposes `--name-policy`, `--strict-names`, `--symlink-mode`,
  `--layout` and `--file-time`/`--deterministic`; Rewrite/Compress expose
  `--deterministic` (Compress also `--file-time`); Validate adds
  `--validate-strict`; Checksum adds `--jobs`/`--report-json`; and a new
  `file-hashes` group exposes `--algorithm`, `-o`, `--skip-existing`,
  `--continue-on-error`, `--jobs` and `--report-json`. Command builders,
  self-test argv contracts, view-model conflict checks and GUI tests cover the
  new controls.
- **Status (2026-12-20): `GUI-02`/`GUI-03` implemented.** Added a standalone
  **Explorer** tab backed directly by `XisoImageFactory.Open` (`ExplorerViewModel`
  + `ExplorerTreeNode`) with a tree, format/volume/title metadata, bounded
  4 KiB text/hex previews plus XBE/XEX metadata, per-file/full-image hashes,
  validation, copy-out and clean close/error handling across ISO/split/CISO/CCI/
  GOD/ZAR/STFS. Added **Split / Join**, **Copy-in**, **Verify** (single/batch
  `verify-hashes` and `verify-dat`), **Disc info** (sidecar/export/JSON options)
  and **XEX / XBE** info tabs with pickers and CLI argv builders; `SelfTest`
  checks every new builder and `GuiPanelsTests` round-trips synthetic fixtures
  through the CLI and Explorer view-model.
- Original note: `GUI-01` is the lowest-effort win: current Extract tab lacks
  checkboxes for `--skip-existing`, `--continue-on-error`, `--name-policy`,
  `--jobs`; Create tab lacks `--strict-names`, `--deterministic`,
  `--symlink-mode`, `--layout`, `--file-time`; Validate/Checksum tabs lack
  algorithms/report options already available in CLI.
- `GUI-02`/`GUI-03`: XISOStudio already owns the rich UI; if XISOSharp GUI
  should remain standalone, implement a basic explorer using
  `XisoImage`/`XisoExplorer`, or explicitly link to XISOStudio for advanced
  workflows. Coordinate so features are not duplicated unnecessarily.
- **Status (2026-12-20): `GUI-04` implemented.** Added `InProcessRunner` and
  typed job records so Create, Rewrite, Rebuild, Compress (CISO/CCI), ZAR pack,
  Convert, Decompress (CISO/CCI/GOD), Split and Join execute directly against
  the library with `IProgress<ProgressInfo>`/`IProgress<ZarProgress>` events,
  cancellation tokens and scoped `XisoLogOptions` log forwarding;
  `MainViewModel.RunJobAsync` routes supported conversion jobs in-process
  without requiring a CLI binary and keeps `CliCommands`/`CliRunner` as the
  fallback for the remaining verbs. `SelfTest` now checks in-process
  compress/decompress/cancel alongside the argv contracts; `GuiInProcessTests`
  covers CISO/CCI/GOD/ZAR/convert/split/join/create/rewrite progress,
  overwrite/policy rules, cancellation cleanup and no-CLI view-model runs.
  Docs and backlog updated; no public library API change for this item.
- `GUI-04` detail (historical): currently the GUI stages/invokes the CLI
  process for conversion verbs; direct library calls would remove process
  startup/CLI parsing overhead and give typed progress/errors, but keep CLI
  fallback for compatibility and headless smoke tests. The Explorer tab is
  already in-process through `IXisoImage`/`IXisoExplorer`.

---

## 7. Library architecture, performance, safety and tests

| ID | Item | Type | Priority |
|---|---|---|---|
| `FIX-02` | Per-operation immutable options and scoped logger settings (eliminate global-state serialization) | Implemented | P1 |
| `PERF-01` | Performance benchmarks/optimizations for new directory copy, ZAR/CHD streams, CCI HC, hashing/validation | Implemented | P2 |
| `SEC-01` | Fuzz/regression hardening for directory copy-in, ZAR/STFS name trees and new XML/container paths | Implemented | P2 |
| `TEST-01` | Add upstream regression fixtures (XboxKit #4/#5, real Redump/XRD/CCI samples) and cross-platform symlink/case tests | Implemented | P2 |
| `DOC-01` | Keep docs, API reference, known limitations, upstream scan and this backlog synchronized | Implemented | P3 |

### `FIX-02` — Per-operation options and scoped state

- **Status (2026-12-20): Implemented.** `XisoLogOptions` carries scoped
  overrides for `Out`/`Error`, `Quiet`, `RealQuiet`, `RouteInfoToError`,
  `Warned`, `MediaEnable`, `RemoveSystemUpdate`, `XboxDiscLseek` and the four
  forwarding delegates; `Logger` resolves/updates the active `AsyncLocal` scope
  and falls back to the static compatibility path when no scope is active.
  Scoped sinks now honor per-operation `Quiet`/`RealQuiet` as well as
  `SuppressStaticOutput`. Explicit `XisoLogOptions? log = null` parameters were
  added across the remaining public operation surfaces: `XisoWriter` local
  directory/stream/device and async overloads, `XisoReader` rewrite/extract/
  unpack/list/tree/decode/copy-out/repair/salvage/split facades (plus
  `UnpackOptions.Log`), `XisoValidator` (`XisoValidationOptions.Log`),
  `XisoSkeleton` Petrify/Apply/VerifyHashes, `XisoRedump` video/update/rebuild/
  playable overloads (`XisoRebuildOptions.Log`), `XisoZarchive` create/extract/
  convert, `CisoWriter`/`CisoReader`/`XisoCci`, `XisoSplitter`,
  `RemapFilesystem`, `XisoPatcher`, `XisoOperations`, `SecuritySectors`,
  `XboxPrng`, `XisoDiscInfo`, `XisoSecuritySector` and
  `VirtualXisoBlockDevice` (plus `XisoAuditOptions.Log`). `PerOperationOptionsTests`
  verifies local-writer sinks/quiet, concurrent rewrite isolation of
  `MediaEnable`/`RemoveSystemUpdate`, validator media-enable isolation, and
  CISO/ZAR/skeleton/remap log routing without touching static `Logger` state.
Current static/global settings create cross-operation hazards and force
XISOStudio's `XisoLibraryScope` semaphore:

- `Logger.MediaEnable`, `Logger.RemoveSystemUpdate`, `Logger.Quiet`,
  `Logger.RealQuiet`, `Logger.RouteInfoToError`, `Logger.Warned`,
  `Logger.XboxDiscLseek`, `Logger.ForwardInfo/Error/Warning/Debug`.
- `XisoLogScope` already uses `AsyncLocal` for sinks and counters; extend it (or
  add `XisoOperationOptions`) with:
  - media-enable patch policy;
  - `$SystemUpdate` filter policy;
  - quiet / route-to-error / warning-state isolation;
  - explicit disc lseek/offset passed through operations (stop writing the
    global `Logger.XboxDiscLseek` in `DecodeXisoCore`);
  - structured progress and cancellation;
  - consistent logging on patcher/redump/skeleton/splitter/ZAR/CISO/CCI APIs
    that currently lack an `XisoLogOptions` parameter.
- Provide a compatibility path that mirrors new per-call values to static
  properties only when no scope is active, preserving existing callers/tests.
- Add concurrent-operation tests proving two operations with opposite
  media-enable/filter/quiet settings cannot affect each other.

### `PERF-01` - Performance and memory

- **Status (2026-12-20): Implemented (copy-in streaming and benchmark/allocation
  coverage).** Single-file, `ISourceFilesystem`, stream and recursive-directory
  copy-in now stream through bounded 64 KiB buffers: seekable streams wrap a
  bounded substream, non-seekable streams spool to a delete-on-close temp file
  before planning, and `.xbe` media-enable patching scans incrementally with a
  7-byte carry across chunk boundaries (all previously materialized whole files
  with `File.ReadAllBytes`/`MemoryStream.ToArray`, and `.xbe` overlay copy did
  too). `ArchitectureHardeningBatchTests` asserts bounded allocation for 16 MiB
  host-file and 8 MiB seekable/non-seekable stream copy-in;
  `XisoEndToEndBenchmarks` adds `CopyInHostFile`, `CopyInSeekableStream`,
  `CopyInNonSeekableStream` and `CopyInDirectory` with `[MemoryDiagnoser]`
  alongside the existing pack/list/extract/hash/CISO/CCI/large-read benchmarks.
- Original items: benchmark and bound recursive directory copy-in memory;
  benchmark ZAR random access, CCI/CISO caches, HC compression and hashing and
  add allocation/GC regression checks.

### `SEC-01` / `TEST-01` - Hardening and fixtures

- **Status (2026-12-20): Implemented.** `XISOSharp.Fuzz` now also targets the
  `XisoPatcher` planner (malformed/internal paths, directory copy dry-runs,
  table relocation/no-space/case-collision planning), plain/gzip XML DAT
  parsing, `XisoZarArchive`/virtual-image traversal, `StfsImage` adapter
  operations and `XisoImageSource.OpenRead`/`OpenBlockDevice`/
  `XisoExplorer`/`XisoImageFactory` stream/device adapters. Directory-table
  entry header/filename bounds are checked against both the table and image in
  `XisoReader` (read/raw walks), `XisoRanges` (`CollectFileEntries`/
  `GetValidSectors`) and `XisoZarchive` (parse/pack extents), so truncated
  tables fail with named errors instead of reading adjacent data.
  `ArchitectureHardeningBatchTests` adds synthetic XboxKit #4
  (truncated-entry-header) and #5 (extent-boundary/deep-cycle) regression
  fixtures asserting clean named failures; existing cross-platform suites cover
  symlink policy, case collisions, long/Latin-1 names and sector-0/standard
  header updates.

### `DOC-01` - Documentation and planning hygiene

- **Status (2026-12-20): Implemented.** Synced completed status tables across
  the backlog (`INP-01`-`INP-06`, `FIX-01`/`FIX-02`, `API-01`-`API-06`,
  `FMT-01`/`FMT-06`-`FMT-10`, `DISC-01`-`DISC-06`, `STF-01`-`STF-05`,
  `ARC-01`-`ARC-06`, `CLI-01`-`CLI-07`, `GUI-01`-`GUI-04`, `DOC-01`),
  keeping remaining adapter/out-of-scope work (`FMT-02`/`FMT-03` adapters,
  `FMT-09` and out-of-scope items) explicit. Docs, completions,
  man page, API baseline, known limitations and `docs/project-history.md`
  remain synchronized with each batch.
- Link this backlog from `docs/README.md`/`README.md` if it becomes the active
  planning document; keep `docs/known-limitations.md`, API docs, CLI help,
  shell completions, man page and compatibility matrix synchronized with every
  implemented item.
- Record upstream dispositions (open xdvdfs/extract-xiso/XboxKit issues/PRs)
  after each backlog pass; update `docs/project-history.md` with verification
  counts and release history.

---

## 8. Ecosystem boundaries (do not duplicate in core)

| Capability | Owner / status | XISOSharp action |
|---|---|---|
| Dokan/FUSE mounting | `SimpleXisoDrive` | Keep read-only `IBlockDevice`/stream/explorer APIs strong; add virtual image/typed errors |
| CHD read/write | `XISOStudio` + `CHDSharp` | Provide optional `IBlockDevice` adapter contract; do not add core dependency |
| ZIP/7z/RAR input | `XISOStudio` + SharpCompress/7-Zip | Optional `ISourceFilesystem` bridge only |
| Rich desktop explorer/converter UI | `XISOStudio` | Keep XISOSharp GUI lean or add basic explorer; avoid duplicate work |
| STFS write/sign/rebuild, signature verification | Explicit out of scope | Keep read-only/structural validation; document |
| XEX decryption/decompression, XBE editing/signing | Explicit out of scope | Keep metadata/image extraction read-only |
| Direct optical-drive reading | Out of scope (implement `IBlockDevice`) | Document adapter pattern |
| Python bindings / native ABI | Out of scope | Keep CLI/dotnet tool as boundary |
| FSD/NFS/FUSE daemon | Out of scope (companion apps) | Provide reusable read/virtual-image primitives |
| XGD-shaped synthesis from folder / XGD header writer | Out of scope | Keep `rebuild`/`prepend-sectors` workflows |

## 9. Upstream open issues/PR disposition (snapshot 2026-12-18)

| Upstream | Item(s) | Disposition |
|---|---|---|
| xdvdfs | #165 copy files into image | Files and recursive directories implemented (`659ae8f`); remaining enhancement is growable patch/streams/deletes (`INP-01`–`INP-04`) |
| xdvdfs | #185 CCI PR | Already implemented in XISOSharp/CCISharp (single/split, LZ4/HC, parallel); CCI stream/exact-HC polish in `FMT-06` |
| xdvdfs | #155 / #37 timestamps | Already implemented on create/rewrite/pack/info/filetime; directory `compress` parity in `INP-06` |
| xdvdfs | #49 explicit layout, #97 split, #101 deterministic pack, #93 batch/naming | Implemented |
| xdvdfs | #190 resume/"view already saved files" | Library/CLI implemented (`--skip-existing`, `--continue-on-error`, name policy); GUI exposure implemented in `GUI-01` |
| xdvdfs | #166/#167 unpacking/copier, #36 overwrite guard, #46/#120/#102/#114 web UI | Implemented in library/CLI/native GUI or out-of-scope web-front-end work; further GUI/explorer work in `GUI-02`/`GUI-03` |
| xdvdfs | #100/#106/#119/#131 FSD/NFS/FUSE mounting | Out of scope; companion `SimpleXisoDrive` |
| xdvdfs | #88 Python bindings, #81/#192 Rust dependencies, #145/#144/#139/#138/#137/#107 test-only items | Out of scope / already covered by XISOSharp tests |
| extract-xiso | #33 offset, #66 audit, #67 rewrite filename, #68 media patch, #69 diagnostics, #74/#81 names, #83 symlinks, #85 multiple images, #92 empty dirs, #95 large files, #21 version, #26 preallocate, #28 Xbox 360 | Implemented (XGD3/360 metadata, STFS/GOD read-only, explicit symlink modes, validation/diagnostics, etc.) |
| extract-xiso | #112 GTK GUI, #108 universal macOS CI, #79/#80/#83/#44/#53/#73/#87/#89/#90 readme/build/refactor PRs | Superseded by Avalonia/native packaging or C-specific maintenance; no core feature gap. `FIX-01`/`FIX-02` cover consumer workarounds |
| XboxKit | #4 UShort failure, #5 XISO compress failure | Bug reports; add fixtures/regression analogues (`TEST-01`) |
| XboxKit | XRD metadata, trimmed-XISO rebuild without filler, ZAR rebuild | ZAR rebuild implemented; XRD in `FMT-01`; lossy rebuild in `ARC-01` |
| ParseXboxMetadata (reference repo) | XBE/XEX fields, DMI, SS parsing, CleanSS/RepairSS/RebuildSS | New `DISC-01`–`DISC-06` backlog items (no current XISOSharp equivalents except partial PFI/SS-ranges/XBE/XEX metadata) |
| StfsSharp (`D:\repo\CSharp_STFSSharp`) | Read-only STFS/GOD readers, stream/adapters, metadata, validation | Already consumed as NuGet `StfsSharp` 1.0.0; integration/API-exposure gaps in `STF-01`–`STF-05` and `INP-05` |

## 10. Recently completed - do not re-propose

- Backlog pass 2026-12-20 (sixteenth): `CLI-07` `--offset` alias for
  `--skip-sectors` (extract-xiso issue #33 style; `-o` remains output filename),
  `--charset`/`--name-charset` CP1252/Latin-1 XDVDFS name mapping for
  extract/unpack/copy-out/create/pack-directory/copy-in and `--strict-names`
  (`XisoNameCharset`, options and writer overloads), `--quiet` alias and
  documented deliberate differences; `FMT-10` read-only `XisoIso9660` /
  `iso9660-info` ECMA-119 descriptor inspector (boot/El Torito, PVD/SVD +
  Joliet/root record, volume partition, terminator, base-sector, JSON/text)
  with an explicit descriptor-only boundary and `BacklogBatch10Tests.cs`; public
  API baseline, help/man/completions/READMEs/docs synced; package validation
  baseline moved to 2.2.1 with reviewed CP0002 suppressions for post-2.2.1
  optional-parameter signature extensions (both packages pack cleanly); suite
  2582/5 on net11 and 2474/5 on each of net8/net9/net10; build 0 warnings;
  InspectCode 0; format/docs/completions/GUI self-test clean.
- Backlog pass 2026-12-20 (fifteenth): `FMT-01` residual video-partition
  ISO9660 file-table enumeration (version 2, L0/L1 boundary file hashing,
  hashes-disabled zeroing, unavailable warning, security-sector serialization
  order, optional real pressed-disc oracle test); `API-04` residual
  `removeUpdate` filtering through `ZarBlockDevice`/`XisoImageSource`/
  `XisoReader`/`XisoImage`/`XisoExplorer`/hash/checksum/entry-stream and CLI
  paths; `STF-05` sibling `docs/interop.md` rewrite and XISOSharp contract docs
  alignment with direct StfsSharp 1.0.0 MIT clean-room usage/non-goals
  (`XisoXrdVideoTests.cs`, `ZarRandomAccessTests.cs`); suite 2576/5 on net11
  and 2468/5 on each of net8/net9/net10; build 0 warnings; InspectCode 0;
  format/docs/completions/GUI self-test clean.
- Backlog pass 2026-12-20 (fourteenth): `GUI-04` in-process conversion backend
  (`InProcessRunner`/typed jobs for Create/Rewrite/Rebuild/Compress/Decompress/
  ZAR/Convert/Split/Join with `ProgressInfo`/`ZarProgress`, cancellation and
  scoped log forwarding; `MainViewModel` no-CLI routing with CLI fallback;
  `SelfTest` in-process checks; `GuiInProcessTests.cs`) and `STF-04` public
  `GodVolumeBlockDevice` adapter/factories (`FromVolume`,
  `XisoImageSource.OpenGodBlockDevice`/`OpenBlockDevice(GodVolume)`) plus
  `StfsFile` container-helper reuse across library/CLI/GUI
  (`StfsContainerHelpersTests.cs`); suite 2572/4 on net11 and 2464/4 on each of
  net8/net9/net10; build 0 warnings; InspectCode 0; format/docs/completions/GUI
  self-test clean.
- Backlog pass 2026-12-20 (thirteenth): `GUI-02` standalone Explorer tab backed
  by `XisoImageFactory.Open` (`ExplorerViewModel`/`ExplorerTreeNode`) with
  tree, metadata, bounded previews, copy-out, per-file/full-image hashes,
  validation and STFS/ZAR/container parity; `GUI-03` Split/Join, Copy-in,
  Verify hashes/DAT, Disc info and XEX/XBE info panels with CLI builders,
  pickers, self-test coverage and synthetic round-trip tests
  (`GuiPanelsTests.cs`); suite 2548/4 on net11 and 2450/4 on each of
  net8/net9/net10; build 0 warnings; InspectCode 0; format/docs/completions/GUI
  self-test clean.
- Backlog pass 2026-12-20 (twelfth): `API-05` unified `IXisoImage`/`IXisoExplorer`
  contracts with `XisoImage`/`XisoExplorer` adapters, `StfsImage` and
  `XisoImageFactory.Open`/`TryOpen`/`XisoImage.OpenAny`; `API-06` typed path-miss
  diagnostics (`XisoPathNotFoundException` + `XisoPathErrors.IsPathNotFound` with
  legacy `InvalidDataException` metadata); `PERF-01` bounded streaming copy-in
  (host files, streams, non-seekable temp spool, incremental `.xbe` patching),
  allocation regression tests and `CopyIn*` benchmarks; `SEC-01`/`TEST-01`
  fuzzer targets (copy-in planner, DAT XML/gzip, ZAR/STFS adapters, stream/device
  adapters), TOC entry bounds hardening and synthetic XboxKit #4/#5 regression
  fixtures. Tests: `ArchitectureHardeningBatchTests.cs`.
- Backlog pass 2026-12-20 (eleventh): `ARC-04` validator policy checks
  (`VerifyAttributes`/`RequireDeterministicAttributes`/`VerifyVolumeTimestamp`/
  `VerifySectorLayout`/`VerifySectorGaps`) with structured `Detail` in
  logs/reports/JSON and container-aware comparisons; `ARC-02` `sectors.txt`
  generation/export/validation; `DISC-04` PFI geometry/layer-break, DMI PFI CRC
  vs wave/PFI, SS PSN data-start/final, range-table/CPR_MAI and Media ID/XeMID
  cross-validation with lower-confidence DMI/SS fallback; `DISC-06` shared
  `XisoSidecars` discovery/ambiguity rules, atomic dry-run/backup exports and
  reference-sidecar overwrite protection. Tests: `ValidationSidecarBatchTests.cs`.
- Backlog pass 2026-12-20 (tenth): `CLI-01` multi-image extract/unpack
  destination policy and `--output-name` tokens (`{name}`/`{stem}`/`{index}`/
  `{ext}`/`{format}`) with pre-write collision checks; `CLI-02` versioned
  JSON/NDJSON reporting (`--json`, `--progress-json`, `--report-json`) for
  batch/mutating/collection/validation operations with stderr-only human logs
  and schema versioning docs/golden tests; `CLI-03` STFS `--jobs` acceptance,
  parallel copy-out, and consistent jobs coverage; `CLI-04` mixed-container
  batch discovery plus batch/output-name/skip/continue/jobs support for
  checksum, hash, file-hashes, verify-hashes and verify-dat. Tests:
  `CliBatchReportingTests.cs` plus updated CLI docs/help/man/completions.
- Backlog pass 2026-12-19 (ninth): `API-01` stream/device overload matrix
  (writer/rewrite/skeleton/splitter/redump/ZAR/patcher/checksum/DAT/disc/
  validator helpers), `API-02` `VirtualXisoBlockDevice` in-memory virtual XISO
  source over `ISourceFilesystem`/directory, `API-03` device overloads and
  async wrappers, and `INP-03` copy-in sources/targets plus
  `CopyIntoNewImage` container/split/GOD/STFS/ZAR repack output.
- Backlog pass 2026-12-19 (eighth): `FMT-07` CP1252/Latin-1 mapping helpers
  (`XisoNameRules`) and create/pack/copy-in `CreateNamePolicy`
  (`Warn`/`Sanitize`/`AutoRename`) across writer, patcher and CLI with shared
  collision diagnostics; `FMT-08` ZArchive nested `$SystemUpdate` filtering in
  create/list/extract/hash/convert/CLI, `ExtractZar` size-aware skip-existing,
  `jobs`/progress/cancellation, stream and `IFilesystem` overloads,
  `CreateZar` stream/`ISourceFilesystem` sources, and stream
  `ConvertZarToIso`/`ZarBlockDevice` support.
- Backlog pass 2026-12-19 (seventh): `INP-04` transactional in-place patching
  (`PatchTransaction` undo journal rollback on failure/cancellation, growth
  truncation, cancel-safe atomic `.old` backup, single-file host/writable
  preflight, structured phase progress and cancellation checks) and `FMT-06`
  CCI `CompressStream`/`DecompressStream`, encoding level capability profiles,
  and unified ISO/CISO/CCI split-set gap/mixed-part validation (multi-digit
  CCI parts included).
- Backlog pass 2026-12-19 (sixth): `FMT-01` SabreTools-compatible binary XRD
  metadata generation (`XisoXrd` model/builder/serializer/validator, XGD/ringcode/
  certificates/image+file+directory hashes, CLI `xrd`/`--xrd`, JSON/validate,
  unknown markers for non-Redump/container sources).
- Backlog pass 2026-12-19 (fifth): `INP-02` in-place `XisoPatcher`
  `Remove`/`Move`/`CreateDirectory`/`SetAttributes` (recursive variants,
  collision/self-subtree guards, freed-extent wipe/reuse, table relocation
  cascade) and CLI `--remove`/`--move`/`--rename`/`--mkdir`/`--set-attrs`.
- Backlog pass 2026-12-19 (fourth): `ARC-03` DAT namespaces/`disk`/`file`/
  gzip/zip/stream/text/recursive batch and DTD hardening; `ARC-04` partial
  deep data audit (`XisoAuditOptions`, `--deep`/`--verify-data`); `ARC-06`
  skeleton MD5/SHA-1/SHA-256 sidecars, stream/async/progress and algorithm-
  aware `Apply`/`VerifyHashes`; `STF-01` `stfs-info`/`god-info` layout and
  structured validation JSON; `DISC-04`/`ARC-02` rebuild accepts binary
  `SS.bin` security-sector sidecars and discovers sibling SS files.
- Backlog pass 2026-12-19 (third): `ARC-01` playable/lossy rebuild options +
  CLI `--rebuild-mode playable`/`--allow-missing-filler`/`--allow-missing-video`,
  `ARC-02` partial `sectors.txt` export (`ss-info --sectors-out`,
  `disc-info --export-sectors`), `FMT-08` partial ZAR `removeUpdate` filter
  across list/extract/hash/checksum/convert/virtual-image and `--jobs`
  acceptance, `API-06` typed `XisoDetectionFailure`/`Detect` diagnostics and
  `TryGetEntryInfo`/`TryGetNode`/`TryOpenReadStream` helpers.
- Backlog pass 2026-12-19 (second): `DISC-01` DMI parser/model/`dmi-info`,
  `DISC-02` full SS parser/model/`ss-info`, `DISC-03` SS clean/repair/rebuild
  toolkit + CLI verbs, `DISC-04` partial sidecar/cross-validation integration,
  `DISC-05` extended XBE/XEX metadata, `DISC-06` partial sidecar discovery.
- Backlog pass 2026-12-19: `FIX-01` rewrite `$SystemUpdate` pruning, `FIX-02`
  scoped `XisoLogOptions` policy flags, `INP-01` growable patcher with freed-extent
  reuse, `INP-03` copy-in `XisoPatchOptions`/dry-run/symlink/cancel/progress,
  `INP-06` directory `compress` `--file-time`/`--deterministic`, and
  `API-02`/`API-04` ZAR entry streams plus `ZarBlockDevice` virtual XISO view
  (open/read/image/explorer/hash/convert integration).
- Recursive directory `--copy-in` merge with pre-write validation, table
  relocation, empty directories, `.xbe` patching and `--strict-names` support
  (`659ae8f`; xdvdfs #165 directory portion).
- CLI/GUI update notices now open the matching platform asset download URL with
  release-page fallback (`670251f`).
- 2.2.1 correctness hardening: validation tree comparison/media-enable
  acceptance, skeleton Apply/media hashing, writer short-read/padding/progress,
  reader TOC sentinels, sector-0 rewrite/audit, trim offsets, extent bounds,
  container CISO/CCI/ZAR hardening, remap/AVL/UTF/UNC/CLI/GUI fixes.
- 2.2.1 release, NuGet packages, six RID bundles + SPDX, security policy/security
  settings, CI/InspectCode/test verification (see `docs/project-history.md`).
