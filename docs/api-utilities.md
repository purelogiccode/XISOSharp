# Utilities & Types

Supporting public API surface of `XISOSharp.Core`: logging, glob matching, AVL tree
helpers, format constants, records, enums, delegates, and exceptions.

- [Logger](#logger)
- [GlobMatcher](#globmatcher)
- [AvlTree](#avltree)
- [BoyerMoore](#boyermoore)
- [FileTimeHelper](#filetimehelper)
- [XisoExplorer & XisoAttributes](#xisoexplorer--xisoattributes)
- [Constants](#constants)
- [XisoValidator](#xisovalidator)
- [XisoConverter](#xisoconverter)
- [XisoDiscInfo](#xisodiscinfo)
- [XisoDat](#xisodat)
- [XisoNameRules](#xisonamerules)
- [HostIoDiagnostics](#hostiodiagnostics)
- [XisoSkeleton.Apply](#xisoskeletonapply)
- [Unpack & path safety](#unpack--path-safety)
- [Records](#records)
- [Enums](#enums)
- [Delegates](#delegates)
- [Exceptions](#exceptions)

## Logger

`public static class Logger` — centralized, redirectable output.

| Member | Type | Description |
|---|---|---|
| `Out` | `TextWriter` | Normal output (default `Console.Out`) |
| `Error` | `TextWriter` | Error output (default `Console.Error`) |
| `Quiet` | `bool` | Suppress non-error output |
| `RealQuiet` | `bool` | Suppress all output including errors |
| `RouteInfoToError` | `bool` | Send `Log`/`LogLine`/`Flush` to `Error` instead of `Out` (CLI `--json` keeps stdout machine-readable) |
| `Warned` | `bool` | Set when a warning is issued |
| `TotalBytes` / `TotalFiles` | `long` / `int` | Per-operation totals |
| `TotalBytesAllIsos` / `TotalFilesAllIsos` | `long` / `int` | Cross-operation totals |
| `RemoveSystemUpdate` | `bool` | Skip `$SystemUpdate` entries (read + create) |
| `MediaEnable` | `bool` | `.xbe` media-enable patching (default `true`) |
| `XboxDiscLseek` | `long` | Detected disc offset (used by rewrite) |
| `Log(message, args)` | `void` | Write to `Out` unless `Quiet` |
| `LogLine(message)` | `void` | Write a line to `Out` unless `Quiet` |
| `Flush()` | `void` | Flush `Out` unless `Quiet` |
| `LogErr(message, args)` | `void` | Write to `Error` unless `RealQuiet` |

## GlobMatcher / WaxGlob

`public sealed class GlobMatcher` — matches relative paths against glob patterns.
Used by `XisoWriter.CreateXiso` for `excludePatterns`; also the façade over `WaxGlob` for ordered remapping.

```csharp
var matcher = new GlobMatcher(["**/*.tmp", "**/node_modules/**"]);
bool excluded = matcher.IsMatch("sub/notes.tmp"); // true

// With captures (build-image)
GlobMatchResult r = matcher.MatchWithGroups("assets/foo.bin");
if (r.IsMatch) Console.WriteLine(string.Join(", ", r.Groups)); // Groups[0]=whole, [1..n]=per-*/**
```

| Member | Description |
|---|---|
| `GlobMatcher(IEnumerable<string> patterns)` | Compile patterns (empty ones ignored; `null` argument throws) |
| `bool IsMatch(string? relativePath)` | `true` if any pattern matches; backslashes normalized to `/` |
| `GlobMatchResult MatchWithGroups(string? path)` / `bool TryMatch(..., out GlobMatchResult)` | Remap-aware: returns `IsMatch` + `Groups` (`Groups[0]` whole + per-`*/**` captures) via `WaxGlob` delegation |

Syntax (case-insensitive, `/` separator, same as xdvdfs `wax`):

| Pattern | Meaning |
|---|---|
| `*` | Any characters within one segment |
| `?` | Exactly one character within one segment |
| `**` | As a complete segment: zero or more segments. A trailing `/**` also matches the directory itself |
| `[abc]`, `[a-z]`, `[!abc]` | Character classes with `!`/`^` negation |
| `\x` | Escapes the next character |
| `{a,b}` | Brace alternation (xdvdfs `wax` compat) |
| `{0}` / `{1..n}` | Capture substitution in `imagePath` (whole match / per-`*/**` segment) — evaluated in `RemapFilesystem` ordered first-wins with `!negation` + suffix re-add |

Patterns without a leading `**/` are anchored to the source root. A trailing `/` is
treated as `/**`. Malformed patterns degrade to literals and never throw.

`WaxGlob` is the underlying `wax`-style engine: `new WaxGlob(string pattern)` (public sealed, `RegexPattern` exposed), `bool IsMatch(string)` + `string? GetCapture(string)` + `{0}` whole. `GlobMatcher` keeps single matcher entry point — `-X` (non-capturing) and remap (capturing) both use it.

### RemapFilesystem

`public static class RemapFilesystem` — ordered `host→image` remapping (`xdvdfs` `RemapOverlayFilesystem` parity).

| Member | Description |
|---|---|
| `RemapRule { string HostGlob; string ImagePath; bool IsExclusion; }` | `!` prefix → `IsExclusion` |
| `DryRunRemap(sourceDir, rules)` | Returns `IReadOnlyList<(HostPath,ImagePath)>` without writing |
| `BuildImage(sourceDir, outputIso, rules, progress, ct)` | `CreateFromRemapTree` via `IsRemap` |
| `GenerateSpecText(rules, outputPath)` / `ParseSpecFile(path)` / `WriteSpec(path,rules,output)` | `xdvdfs.toml` preserve-order `[metadata] output` + `[map_rules]` |

Manual `xdvdfs.toml` subset parser — see [xdvdfs Compat — Build-Image](xdvdfs-compat.md#build-image).

## BlockDevice

`XISOSharp/BlockDevice/` — `xdvdfs-core/src/blockdev.rs` parity (`read(offset,buf)`/`write`/`len()` + `OffsetWrapper`):

| Type | Description |
|---|---|
| `IBlockDevice : IDisposable` | `long Length; int Read(long offset, Span<byte> buf); void Write(long offset, ReadOnlySpan<byte> buf);` |
| `FileBlockDevice` | Wraps `FileStream` (`BufferSize 65536`, `Stream.CopyTo` chunked) |
| `MemoryBlockDevice` | In-memory `byte[]` (golden `.iso` blobs, no temp files) |
| `OffsetBlockDevice` | `OffsetWrapper` parity - probes `[0, Global, Xgd3, Hybrid, Xgd1]` skip-sectors & CISO offset |
| `StreamBlockDevice` | Any readable, seekable `Stream` (split ISO, archives, test streams) with serialized reads/writes |
| `CisoBlockDevice` | CISO random-access, `index[totalBlocks+1]` LE u32 + single-sector cache, DEFLATE v1 + LZ4 v2 on-demand |
| `CciBlockDevice` | CCI/CCIM random-access over `CCISharp.CciFile`; single or split `.cci` sets |
| `GodVolumeBlockDevice` | Public read-only `IBlockDevice` adapter over a GOD/SVOD header + `DataNNNN` fragments; construct from a path/`FileShare` or an existing `StfsSharp.GodVolume`, or use `FromVolume`/`XisoImageSource.OpenGodBlockDevice`/`XisoImageSource.OpenBlockDevice(GodVolume)`. `GodVolume.OpenStream()` remains the seekable `Stream` path. |

Overloads: `VerifyXiso(IBlockDevice)`, `AuditXiso(IBlockDevice)` (plus `AuditXiso(IBlockDevice, isoName, requireOptimizedTag)`), `ListDirectory(IBlockDevice, path)`. FileStream overloads delegate thinly.

## Redump / Ranges / Archival

| Type | Purpose |
|---|---|
| `XgdTables` | Port of `LibXGD/XGD.cs:11` — `XISO_OFFSET[4]` (incl. `0x89D80000` hybrid), `REDUMP_ISO_LENGTH[9]`, `VIDEO_L0_LENGTH[19]`, `VIDEO_L1_LENGTH[19]`, `WAVE_PVD[24]`, `GetVideoType`, `GetRedumpIsoTypeBySize`, `GetWave` (PVD at `0x832D`) |
| `XisoRanges` | `GetXisoRanges`/`GetValidSectors`/`MergeRanges`/`CollectFileEntries` (sorted by `Offset`, `quiet` → `Logger.Quiet`) — in-order `cur=isoOffset+rootOffset+childOffset` table walk with an explicit stack (any legal left/right skew), `left==0xFFFF` sentinel; `Stream` overloads read container-backed images (CISO/CCI/split ISO) |
| `XboxPrng` | RC4-like PRNG (`XboxPRNG.cs`) — `BruteForceSeed(ReadOnlySpan<byte>)`, `SimulateSectors(long)`, `WriteSectors(Stream,long)` (XGD1 seed extraction) |
| `XisoOperations` | `ExtractFiller`, `TryExtractSeed`/`ExtractSeed`, `WipeFiller`/`ProcessWipe`, `TrimXiso`/`WipeAndTrim` |
| `XisoSkeleton` | `Petrify` (zeroed XISO + hash sidecar), `Apply` and `VerifyHashes` with path, `Stream` and `IBlockDevice` inputs/outputs plus async wrappers |
| `XisoRedump` | `TryExtractVideo`/`TryExtractUpdate`/`RebuildRedump`/`RebuildPlayable` path, `Stream` and `IBlockDevice` overloads, async wrappers and cancellation |
| `SecuritySectors` | `ParseFile`/`ParseLines`/`Parse` → `int[]` sorted, `4096`-sector `start-end` validation (`4095` length); `ParseFile` also accepts a 2048-byte `SS.bin`/`SS_*.bin`/`*.ss` sidecar and derives/validates ranges via `SecuritySectorInfo.ToSectorsTxt()` |
| `XisoDmi` | `Parse`/`ParseFile` for 2048-byte DMI sectors: XGD1/XGD2/3 system, XMID/XeMID, FILETIME, XOR key, Media ID, PFI CRC map, Xbox signature, final checksum and warnings (empty Media ID/non-printable XeMID) (`DiscManufacturingInfo`) |
| `XisoSidecars` / `XisoSidecarDiscovery` | Shared explicit/sibling sidecar and companion discovery with ambiguity reporting for `DMI.bin`, `SS.bin`/`SS_*.bin`/`*.ss`, `sectors.txt`, `.video.iso`, `.filler`, `.seed` and `su20076000_00000000`; `DeriveBaseName` strips container extensions and split markers (`.1.iso`/`.1.cso`, any numbered `.cci`) |
| `XisoSecuritySector` | `Parse`/`ParseFile` for full 2048-byte SS metadata (`SecuritySectorInfo`: PFI/LBA, CPR_MAI, CCRT/challenges/responses, XGD1 little-endian FILETIME/Unix timestamps, range tables with per-entry challenge IDs, CRC32 hashes, abgx360 name, `ToSectorsTxt`); `Clean(ssv2, fix)`, `Repair`, `Rebuild`/`RebuildFromRaw` clean-room SS transforms |
| `XisoRebuildOptions` / `XisoRedump.RebuildPlayable` | Strict/playable rebuild policy: zero-fill missing filler/security gaps, pad trimmed game partitions, optional missing video (`AllowMissingVideo`), explicit non-Redump warnings |
| `XisoPatcher` mutations | In-place `Remove` (recursive directory subtree support), `Move`/rename, `CreateDirectory` (empty `0xFF` table), and `SetAttributes` (reserved-bit masking, directory-bit enforcement, recursive subtree updates) with the shared `XisoPatchOptions` backup/grow/dry-run/progress/log policies; parent/ancestor tables are rebuilt with root-table relocation cascade and removed extents are wiped/reusable. All single-file, directory and mutation write batches run inside `PatchTransaction` (temporary undo journal snapshots changed ranges in reverse order, truncates growth on failure/cancellation, even with `--no-backup`); `.old` backups are created temp+rename and progress/cancellation cover preflight, backup, grow, data, table, header, wipe, grow-descriptor and commit phases. `CopyIntoImage` also accepts host files/directories, `ISourceFilesystem` trees and file streams against file-path, writable `Stream` or `IBlockDevice` targets; `CopyIntoNewImage` repacks container/split/GOD/STFS/ZAR sources into a new plain ISO without mutating the source. Async wrappers are available |
| `XisoDetectionFailure` / `XisoDetectionDiagnostic` | Typed `TryDetect`/`Detect` failure reasons (empty/missing path, access denied, invalid magic, unsupported variant, missing split part, truncated header, I/O) plus non-throwing `TryGetEntryInfo`/`TryGetNode`/`TryOpenReadStream` helpers |
| `XisoSkeleton` / `XisoAuditOptions` | Skeleton `Petrify` (MD5/SHA-1/SHA-256 sidecars, stream/device overloads, async, progress), `Apply` (algorithm-detecting hash verify + progress; path, stream and device overloads), `VerifyHashes` progress/async; deep `AuditXiso(..., XisoAuditOptions)` with end-to-end data verification, per-file hashes, extent-overlap checks and cancellation |
| `XisoDat` | DAT parsing from path/stream/text, gzip/zip decompression, namespaces and `game`/`machine`/`software` + `rom`/`disk`/`file` elements, DOCTYPE declarations ignored without resolving DTDs/entities (custom entities rejected), recursive deterministic input expansion, `Verify` overloads for paths/streams/text/parsed entries and direct `Stream`/`IBlockDevice` images |
| `stfs-info` / `god-info` (CLI) | Structured `StfsPackageInfo`/`GodVolumeInfo` layout and title inspection plus optional `StfsValidationReport` JSON |
| `XisoXrd` / `XisoXrdDocument` | SabreTools-compatible binary XRD (`XRD\xFF\x00`) generation: `Build`/`Generate`/`Serialize`/`Validate`; XGD type/subtype/wave detection, ringcode from XBE/XEX certificates, typed XBE/XEX certificate fields, Redump/raw/cooked/video/wiped-video/filler CRC32/MD5/SHA-1 digests, security-sector starts, per-file SHA-1 table, ISO9660 video-partition file table (version 2; L0/L1 boundary hashing), raw volume/layout descriptors and directory records; explicit unknown markers/warnings for non-Redump/container inputs; CLI `xrd`/`--xrd` |
| `XisoIso9660` / `Iso9660ImageInfo` | Read-only ISO9660/ECMA-119 volume descriptor inspector (`Read(path, baseSector, quiet, log)` and `Read(stream, imageName, baseSector, quiet, log)`): descriptor sequence from sector 16 (boot record with El Torito catalog LBA, primary/supplementary volume descriptors with root directory record/Joliet escape sequences, volume partition descriptors, set terminator), both-endian validation warnings and `DescriptorByteOffset`/`HasTerminator`; descriptor-only boundary (no generic ISO9660 directory/path-table extractor, UDF or track TOC); CLI `iso9660-info`/`--iso9660-info` |
| `XisoDat` | `Parse`/`ParseText` (plain/gzip/zip, Redump/No-Intro/Logiqx elements, namespaces, DOCTYPE ignored / custom entities rejected), `Verify` (path/stream/text/parsed entries), `ExpandImageInputs` (deterministic recursive directory scanning); CLI `verify-dat --recursive|--batch` |
| `XisoPatchOptions` | Per-call copy-in/mutation options: `CreateBackup`, `AllowGrow` (append sectors, align 64 KiB, update PVD `VolumeSpaceSize`, reuse freed extents in the batch), `DryRun`, `NamePolicy` (`CreateNamePolicy.Warn`/`Sanitize`/`AutoRename` for host directory entries and explicit target paths), `NameCharset` (`XisoNameCharset.Latin1` default or `Cp1252`), `SymlinkMode`, `CancellationToken` (checked at every phase and inside copy/wipe chunks), `Progress` (`FileProgress`, `FileAdded`, `FinishedPacking`), `Log`; failed/cancelled writes roll back through the undo journal |
| `CreateNamePolicy` | Create/pack/copy-in name handling: `Warn` (default; warn on >42 chars, reject unrepresentable names), `Sanitize` (replace unsupported/control chars with `_`, truncate to 42 preserving short extension, reject sanitized collisions), `AutoRename` (sanitize plus collision-safe `~N` suffixes). Writer/patcher/CLI share the same diagnostics |
| `XisoNameRules` / `XisoNameCharset` | `GetComponentError`/`GetPathError`/`IsValidComponent` (42-char Latin-1 contract, plus charset overloads), explicit `DecodeLatin1`/`EncodeLatin1` and `DecodeCp1252`/`EncodeCp1252` helpers plus `DecodeName`/`EncodeName` under `XisoNameCharset` (`Latin1` default, `Cp1252` for Windows-1252 bytes `0x80..0x9F` such as euro/smart quotes/trademark/undefined-slot preservation), and create/pack/copy-in/extract charset wiring (`UnpackOptions.NameCharset`, `XisoPatchOptions.NameCharset`, `XisoWriter.CreateXiso`/`PackFromDirectory` charset overloads, CLI `--charset`/`--name-charset`) without changing default byte-preserving behavior |
| `XisoLogOptions` / `XisoLogScope` | `AsyncLocal` per-operation sink plus isolated policy flags (`MediaEnable`, `RemoveSystemUpdate`, `Quiet`, `RealQuiet`, `RouteInfoToError`, `Warned`, `XboxDiscLseek`, `Out`/`Error`, forwarding hooks); scoped sinks honor `Quiet`/`RealQuiet`, nested policy-only scopes inherit the nearest enclosing sink and its static-output suppression, and explicit `log` parameters (or `Log` properties on `UnpackOptions`, `XisoPatchOptions`, `XisoConversionOptions`, `XisoValidationOptions`, `XisoAuditOptions` and `XisoRebuildOptions`) cover writer/reader/validator/skeleton/redump/ZAR/CISO/CCI/splitter/remap/patcher/operations/disc/SS APIs so concurrent operations cannot race on process-wide `Logger` settings |
| `XisoChecksum` | `ComputeImageChecksum` / `ComputeImageChecksumHex` - SHA3-256 `SortedDictionary Ordinal` (`/path` UTF-8 + streamed data, `xdvdfs` compat; BCL `SHA3_256` when supported, else pure-managed fallback; optional ZAR `removeUpdate` overloads); `ComputeZarChecksum`/`ComputeZarChecksumHex` for `.zar` (optional nested `$SystemUpdate` filtering); `ComputeStfsChecksum`/`ComputeStfsChecksumHex` for XBLA/XBLIG STFS packages |
| `XisoZarchive` | `CreateZar` (path, `FileStream`/seekable `Stream`, `IBlockDevice`, stream output, or `ISourceFilesystem`; nested `removeUpdate`, zstd levels/raw fallback, progress/cancellation); `ListZar` (path/stream/device, `removeUpdate`); `ExtractZar` (path/stream/device source, host directory or `IFilesystem` target, `ExtractNamePolicy`, size-aware `skipExisting`, `jobs` 1..64, progress/cancellation, nested `$SystemUpdate` filtering, async); `ConvertZarToIso` (path/stream source and optional stream destination, `removeUpdate`); `ComputeFileHash`; `Open`/`OpenEntryStream`; all normalized against the same nested directory filter |
| `ZarBlockDevice` | Read-only `IBlockDevice` presenting a ZAR name tree as a synthesized XISO sector image from a path or seekable `Stream` (`leaveOpen`, `removeUpdate`), with metadata tables in memory and lazy cached file extents. `removeUpdate` is forwarded by `XisoImageSource.OpenRead`/`OpenBlockDevice`, `XisoReader.OpenImageStream`, `XisoImageOptions.RemoveSystemUpdate`, `XisoExplorerOptions.RemoveSystemUpdate`, `XisoImageHash.Compute`/`ComputeAsync`, `XisoChecksum.ComputeImageChecksum` and `XisoZarArchive`/`XisoZarchive.OpenEntryStream`/`ReadEntry` overloads |
| `VirtualXisoBlockDevice` | Read-only in-memory virtual XISO sector image built from an `ISourceFilesystem` or `FromDirectory`; deterministic directory tables/descriptors/optimized tag, lazy file reads with small-file cache, `OpenRead` stream view and `WriteTo(Stream)` materialization without host temp files |
| `StfsSharp.StfsPackage` / `StfsEntry` / `StfsPackageInfo` | Read-only single-file XBLA/XBLIG STFS package from the `StfsSharp` package: `IsStfsPackage`, `Open`, `TryOpen`, `Entries`, `Find`, `ReadAllBytes`, `CopyTo`, `ExtractTo`, `Validate`; file table, hash-chain block lists, SHA-1 hash-tree verification and volume/title metadata. `StfsSharp.StfsFile.IsContainer`/`OpenGodVolume`/`OpenPackage` are the shared container detection/opening helpers used by XISOSharp |
| `StfsSharp.StfsValidationReport` / `StfsValidationIssue` | Result of `StfsPackage.Validate`: file/block/table counts, bytes checked, `IsValid` and the per-area mismatch list |
| `CisoWriter` / `CisoReader` | `CompressToCso` (BCL DEFLATE v1 `0x80000000`, `align` 0/1/2, threshold `+12`, `--ciso-split` shim, optional `jobs` 1..64 for bounded-parallel sector compression with byte-identical output) / `DecompressToIso` (v1 DEFLATE + v2 LZ4) |
| `XisoCci` | `CompressToCci` / `DecompressToIso` / `CompressStream` / `DecompressStream` / `EncodingProfiles` / `GetEncodingProfile` / `DeriveDefaultCciPath` / `DeriveDefaultIsoPath` (CCISharp-backed CCI/CCIM; single-container stream APIs mirror CISO; split-set gap and mixed-part validation uses the shared discovery) |
| `XisoCciEncodingProfile` / `XisoCciEncoder` / `XisoCciParity` | Explicit CCI level capability table (`0` store, `1..9` fast LZ4 acceleration, `10..12` managed LZ4-HC; spec-valid interoperability with best-effort reference byte parity) |
| `HostIoDiagnostics` | `Describe(exception, operation, path)` maps permission-denied, long-path, sharing, existing-destination, illegal-name, full-disk and file-too-large (FAT32 4 GB) failures to a message naming the path, operation and likely fix |
| `XisoDat` | `Parse` / `Verify`: Redump-style XML DAT (`game/rom` size + MD5/SHA-1/CRC32) matching with verified/ambiguous/not-in-DAT and missing-entry reports |
| `SymlinkMode` | `Follow` (default), `Skip` or `Reject` for create/pack/remap/Apply source walks |
| `XisoImageSource` | `TryDetect` / `IsSupportedImage` / `IsCompressedImage` / `IsGodImage` / `OpenRead` / `OpenBlockDevice` (including `removeUpdate` overloads for ZAR virtual views) / `OpenGodBlockDevice` / `StripImageSuffix` across ISO, split ISO, CISO, CCI, GOD/SVOD, ZAR and STFS packages; split recognition validates contiguous parts and rejects missing/mixed/malformed parts (including multi-digit CCI parts) with clear `InvalidDataException` diagnostics |
| `XisoConverter` / `XisoConversionOptions` / `XisoConversionFormat` | Direct stream/transcode pipelines from sector/STFS sources to ISO, CISO, CCI or ZAR with `SkipSectors`, `PrependSectors`, `RemoveSystemUpdate`, deterministic FILETIME, compression codecs, progress/cancellation, bounded temp only for seekable CISO/CCI rewrite stages and `Log` routed through every rewrite/pack/compression stage |

See [Archival](archival.md) and [Compression](compression.md).

## AvlTree

`public static class AvlTree` — AVL tree operations on `AvlNode` (in
`XISOSharp.DataStructures`).

| Method | Description |
|---|---|
| `int AvlCompareKey(string lhs, string rhs)` | Case-insensitive key comparison |
| `AvlNode? AvlFetch(AvlNode? root, string filename)` | Look up a node by filename |
| `AvlResult AvlInsert(ref AvlNode? root, AvlNode node)` | Insert + rebalance; `AvlError` on duplicate |
| `int AvlTraverseDepthFirst(AvlNode? root, TraversalCallback callback, object? context, AvlTraversalMethod method, int depth)` | Pre/In/Post-order traversal |
| `void FreeTree(AvlNode? root)` | Release a tree (postfix) |

`AvlNode` members: `Filename`, `FileSize`, `StartSector`, `OldStartSector`, `Left`,
`Right`, `Parent`, `Subdirectory`, `Offset`, `DirStart`, and the singleton
`AvlNode.EmptySubdirectory` sentinel used for empty directories.

## BoyerMoore

`public class BoyerMoore` — Boyer–Moore pattern search (used for `.xbe` media
patching; also standalone).

```csharp
var bm = new BoyerMoore([0xE8, 0xCA, 0xFD, 0xFF, 0xFF, 0x85, 0xC0, 0x7D]);
bm.Init();
int index = bm.Search(buffer, 0, buffer.Length);   // -1 when not found
bm.Done();
```

| Member | Description |
|---|---|
| `BoyerMoore(byte[] pattern, int alphabetSize = 256)` | Constructor |
| `void Init()` / `void Done()` | Build / release lookup tables |
| `int Search(byte[] text, int startIndex, int length)` | First match index or −1 |
| `int Search(byte[] text)` | Convenience overload |

## FileTimeHelper

`public static class FileTimeHelper` — `void WriteFileTimeNow(Span<byte> destination)`
writes the current Windows FILETIME (8 bytes, little-endian) into the header area.

## XisoExplorer & XisoAttributes

`public sealed class XisoExplorer : IDisposable, IXisoExplorer` - UI-agnostic explorer over one image (`.iso`,
single `.cso`/`.cci`, or split `.1.cso`/`.1.cci`/`.1.iso`). Stateless by default;
`XisoExplorerOptions` switches it to keep-open for VFS/mount consumers.

| Member | Description |
|---|---|
| `XisoExplorer(string isoPath)` | Opens and probes eagerly; throws `XisoFormatException` on a bad image |
| `XisoExplorer(string, XisoExplorerOptions)` | Same, with `KeepOpen`/`Share`/`RemoveSystemUpdate` control |
| `SourcePath` / `Format` / `Length` | `IXisoExplorer` metadata (source path, detected format, logical length) |
| `Volume` | Probed `VolumeInfo` (see records below) |
| `List` / `ListChildren` | Direct children, on-disc order (`List` is an alias for `ListChildren`) |
| `ListFlat` | Recursive descendants sorted case-insensitively by path |
| `GetNode` / `TryGetNode` | Exact-path node or `null`/`false`; `"/"` is the synthetic root |
| `OpenReadStream` / `TryOpenReadStream` | Bounded seekable `Stream` over a file's extent; directories throw `InvalidDataException` (Try variant returns `false`) |
| `ReadFile(string)` / `ReadFile(string, Span<byte>, long)` | Whole-file or bounded range read without extracting |
| `CopyOut`, `ComputeHashHex`, `GetXexInfo`, `GetXbeInfo` | Per-node extraction/hashing/XEX/XBE parsing |
| `Normalize` / `Combine` | Static image-internal path helpers |
| `Dispose()` | Releases the held stream (keep-open); a no-op in stateless mode |

`XisoImage` implements `IXisoImage` and `StfsImage` adapts STFS packages to the
same contract; open any format through `XisoImageFactory.Open`/`TryOpen`.
`XisoPathErrors.IsPathNotFound(exception, out string? path)` classifies path
misses without message matching (legacy APIs keep throwing `InvalidDataException`
with path metadata; `StfsImage` throws `XisoPathNotFoundException`).

`XisoExplorerOptions`: `KeepOpen` (hold one stream for the explorer's lifetime),
`Share` (image `FileShare`, default `FileShare.Read`; use `FileShare.ReadWrite`
so AV scanners/sync clients can touch the image while mounted - applies to plain
ISOs, single `.cso` containers, and split `*.1.cso` part sets), and
`RemoveSystemUpdate` (exclude `$SystemUpdate` from a ZAR virtual XISO view;
ignored for non-ZAR images). `XisoImageOptions` exposes the same `Share` and
`RemoveSystemUpdate` controls for `XisoImage.Open`.

**Read-bounds contract.** `OpenReadStream`/`ReadFileBytes` expose only a file's own
`[0, Size)` extent: the offset is `DiscLseek + StartSector * 2048` and the length is
the entry's `FileSize`, never the image's remaining bytes. A corrupt TOC therefore
cannot leak the next file's sectors. Seeking at/after the end and reading returns 0
bytes (standard `Stream` semantics), and short image data simply returns fewer bytes —
no copy is made, so 4 GB files stream in place. CISO/split-CISO inputs work
transparently because the stream rides the decompressed block device. A stateless
explorer's read stream owns the image handle (dispose it); a keep-open explorer's read
streams stay valid until the explorer is disposed. Operations on a keep-open explorer
are serialized by an internal lock (mirrors a VFS mounter's single-handle design).

```csharp
using var explorer = new XisoExplorer("game.cso", new XisoExplorerOptions { KeepOpen = true });
VolumeInfo vol = explorer.Volume;
using Stream s = explorer.OpenReadStream("/default.xex");
s.Seek(0x100, SeekOrigin.Begin);
int n = s.Read(buffer);                       // 0 at/past the file end
int oneShot = XisoReader.ReadFileBytes("game.iso", "/default.xbe", buffer, fileOffset: 0);
```

`XisoReader.ReadFileBytes` has string and stream overloads; the stream overload leaves
the caller's stream open. Both throw `InvalidDataException` for a missing path or a
directory target, and `ArgumentOutOfRangeException` for a negative offset.

`public static class XisoAttributes` — pure bit math (no Win32 calls) mapping a raw
XDVDFS attribute byte to `System.IO.FileAttributes`:

| Raw bit | Windows flag |
|---|---|
| always set | `ReadOnly` (images are read-only) |
| `0x10` / `0x02` / `0x04` / `0x20` | `Directory` / `Hidden` / `System` / `Archive` |
| none of the above | `Normal` added |

Reserved bits (`0x48`) are masked first, so raw on-disk bytes map identically to the
already-masked `ExplorerNode.Attributes` / `EntryInfo.Attributes`.

## Constants

`public static class Constants` — all format constants (see
[XISO Format](xiso-format.md) for context). Highlights:

| Constant | Value |
|---|---|
| `HeaderData` / `HeaderDataLength` | `"MICROSOFT*XBOX*MEDIA"` / 20 |
| `HeaderOffset` | `0x10000` |
| `SectorSize` / `FileModulus` | 2048 / `0x10000` |
| `RootDirectorySector` | `0x108` |
| `OptimizedTagOffset` / `OptimizedTag` | 31337 / `"in!xiso!2.7.1 (01.11.14)"` (`in!xiso` prefix) |
| `GlobalLseekOffset` / `Xgd2LseekOffset` | `0x0FD90000` |
| `Xgd2HybridLseekOffset` | `0x89D80000` — hybrid (probe #4, `HybridLseekOffset` alias) |
| `Xgd3LseekOffset` / `Xgd1LseekOffset` | `0x02080000` / `0x18300000` |
| `AttributeRo/Hid/Sys/Dir/Arc/Nor` | `0x01/0x02/0x04/0x10/0x20/0x80` + `AttributeReservedMask 0x48` / `AttributeValidMask 0xB7` / `MaskAttributes(byte)` |
| `EmptyDirectorySentinel` | `0xFFFF` and `0x0000` + 12-byte `0x00` header (`IsEmptyDirectoryHeader`, `xdvdfs` compat) |
| `MediaEnable` / `MediaEnableByte` | `E8 CA FD FF FF 85 C0 7D` / `0xEB` (`Length 8`, overlap `7`) |
| `CisoMagic` / `Ciso*` | `CISO` / `BlockSize 2048` / `HeaderSize 24` / `VersionDeflate 1` `0x80000000` vs `VersionLz4 2` / `align` 0/1/2 / `CompressionSavingThreshold 12` |
| `ExisoVersion` | `"2.7.1 (01.11.14)"` — extract-xiso baseline this port tracks (provenance only; not printed) |
| `NumSectors(uint size)` | Ceiling sector count |
| `Banner` | `XISOSharp v<version> for <os> - https://github.com/purelogiccode/XISOSharp` (`OperatingSystem.Is*()`; version from the assembly informational version) |

## XisoValidator

`public static class XisoValidator` — conversion validation (see
[Validation](validation.md)).

| Method | Description |
|---|---|
| `ValidationResult ValidateConversion(string sourcePath, string outputPath, bool verifyChecksums = false)` | Compare two trees' file counts, paths, sizes, and optional SHA-256. Either side may be ISO, CISO/CCI (single or split), a split plain-ISO set, GOD, STFS package, `.zar` archive, or a host directory. When `Logger.MediaEnable` is enabled, the expected `.xbe` media-enable patch is accepted during checksum comparison |
| `ValidationResult ValidateConversion(string sourcePath, string outputPath, XisoValidationOptions options)` | Same with explicit `VerifyChecksums`, directory `ExcludePatterns`/`RemoveSystemUpdate`/`SymlinkMode`, `RemapRules` (build-image mapping), `SkipSectors`/`OutputSkipSectors` for source/output Redump/prepended offsets, and opt-in policy checks (`VerifyAttributes`, `RequireDeterministicAttributes`, `VerifyVolumeTimestamp`/`ExpectedVolumeFileTime`, `VerifySectorLayout`/`VerifySectorGaps`) |
| `ValidationResult ValidateConversion(Stream source, string sourceName, Stream output, string outputName, XisoValidationOptions? options = null)` / `IBlockDevice` pair | Compare two already-open logical image streams or block-device views; both remain open |
| `void LogResult(ValidationResult result, string sourcePath, string outputPath, bool checksumsVerified = false)` | Print the `[VALIDATE]` summary (checksum line reports `MATCH (SHA-256 verified)` or `SKIPPED`) |
| `void WriteReport(ValidationResult result, string sourcePath, string outputPath, string reportPath)` | Write a JSON report |

`XisoValidationOptions` (in `XISOSharp.Models`) carries `VerifyChecksums`,
`ExcludePatterns`, `RemoveSystemUpdate`, `SymlinkMode`, `RemapRules`,
`SkipSectors` (source offset), `OutputSkipSectors` (prepended output offset),
`VerifyAttributes`, `RequireDeterministicAttributes`, `VerifyVolumeTimestamp`,
`ExpectedVolumeFileTime`, `VerifySectorLayout` and `VerifySectorGaps`.
Policy issues (`AttributeMismatch`, `NonDeterministicAttribute`,
`VolumeTimestampMismatch`, `SectorLayoutOverlap`, `SectorLayoutGapMismatch`)
carry an optional `ValidationIssue.Detail` string surfaced in logs, JSON reports
and `validate --json`. `Logger.MediaEnable` defaults to `true` (matching
`extract-xiso`); disable it to require strict byte-identical `.xbe` hashes.

## XisoConverter

`public static class XisoConverter` is the direct streaming conversion matrix
used by the CLI `convert` verb.

| Member | Description |
|---|---|
| `GetOutputFormat(string outputPath)` | Infer `Iso`/`Ciso`/`Cci`/`Zar` from `.iso`/`.xiso`/`.img`/`.cso`/`.cci`/`.zar` |
| `Convert(string sourcePath, string outputPath, XisoConversionOptions? options = null)` | Convert to the format inferred from the output path |
| `Convert(string sourcePath, string outputPath, XisoConversionFormat outputFormat, XisoConversionOptions? options = null)` | Convert to an explicit container; atomic temp output and input-part collision refusal |
| `ConvertToIso` / `ConvertToCso` / `ConvertToCci` / `ConvertToZar` | Typed convenience overloads |
| `Convert(Stream sourceImageStream, string sourceName, Stream outputStream, XisoConversionFormat outputFormat, XisoConversionOptions? options = null)` / `ConvertToIso(Stream, string, Stream, ...)` | Stream-to-stream direct transform for sector views (ISO/split/CISO/CCI/GOD/ZAR virtual) |

`XisoConversionOptions` controls `SkipSectors`, `PrependSectors`,
`RemoveSystemUpdate`, `FileTime` (`0` = deterministic), `PreserveAttributes`,
`CisoLevel`, `CisoVersion`, `CciLevel`, `Jobs`, `ZarCompressor`, `Quiet`,
`Progress`, `ZarProgress`, `CancellationToken` and `Log`. XBLA/XBLIG STFS
sources use a lazy `ISourceFilesystem` over `StfsPackage.CopyTo` and support
all four targets. Plain output is byte-copied when no rewrite option is active;
rewrites/packs/compression stream directly. ZAR output rejects
`PrependSectors > 0` and non-zero `FileTime` because the archive stores only
the file tree.

## XisoDiscInfo

`public static class XisoDiscInfo` inspects a plain/Redump image without
modifying it and returns an `XisoDiscLayout`:

| Member | Description |
|---|---|
| `Read(path, securitySectorsPath = null, skipSectors = null, quiet = false)` / `Read(..., dmiPath, ssPath, log)` | XGD type/wave, video L0/L1 and game-partition `DiscPartition` ranges, validated `DiscPhysicalFormatInfo` (PFI geometry/layer break), `DiscSecuritySectorRange` list, Redump-size match, DMI/SS sidecar metadata, discovery paths and cross-validation `Warnings`; uses lower-confidence DMI/SS fallback only when image size/PVD wave is inconclusive. |
| `Read(Stream imageStream, string imageName, ...)` / `Read(IBlockDevice imageDevice, string imageName, ...)` | Same inspection over an open logical sector stream or block device; caller streams/devices remain open. |
| `IsKnownRedumpSize(path)` | True when the file length matches one of `XgdTables.RedumpIsoLength`. |
| `XisoDiscLayout.ToSectorsTxt()` | Formats `SecuritySectors` as validated `sectors.txt` `start-end` lines (`SecuritySectors.ParseFile`/`rebuild --security-sectors`). |

`XisoSidecars.Discover`/`Resolve` applies the shared sidecar/companion
discovery rules (`DMI.bin`/`DMI*.bin`, `SS.bin`/`SS_*.bin`/`*.ss`,
`sectors.txt`, `.video.iso`, `.filler`, `.seed`, `su20076000_00000000`):
explicit paths win, canonical names win over patterned candidates, multiple
patterned candidates are reported as `Ambiguities` and left unselected, and
missing explicit paths produce actionable warnings.

Containers (CISO/CCI/GOD/split sets) report `IsContainer = true`, the
game-partition view, and leave video/PFI fields null.

## XisoDat

`public static class XisoDat` parses Redump-style XML DATs and matches whole
images by full-image size plus MD5/SHA-1/CRC32:

| Member | Description |
|---|---|
| `Parse(datPath, ct = default)` | Reads `datafile`/`datfile` → `game`/`machine` → `rom` entries; requires at least one content hash per entry. |
| `Verify(datPath, imagePaths, ct = default)` | Hashes each image once and returns `DatVerificationResult` (`Images`, `MissingRoms`, `Verified`, `Ambiguous`, `NotInDat`, `Missing`, `Passed`). |
| `Verify(roms, datSource, Stream/IBlockDevice image, imageName, ct = default)` | Verifies one logical image stream or block-device view against parsed DAT entries without a host path. |

`DatImageMatch` carries the image path, `DatMatchStatus`, size, MD5, SHA-1,
CRC32 and the matched `DatRom` entries. DAT `DOCTYPE` declarations are ignored
(no external DTD or entity resolution); custom entities fail parsing. No DAT
source is bundled.

## XisoNameRules

`public static class XisoNameRules` owns the Xbox filename contract:

| Member | Description |
|---|---|
| `MaxComponentLength` | `42` (classic Xbox/Xbox 360 component limit). |
| `GetComponentError(component)` | Actionable error for empty/separator/non-Latin-1/over-long components; `null` when valid. |
| `GetPathError(internalPath)` | Validates every `/`/`\` component. |
| `IsValidComponent(component)` | Convenience boolean. |

## HostIoDiagnostics

`public static class HostIoDiagnostics` turns host filesystem exceptions into
actionable messages: `Describe(exception, operation, path = null)` names the
path and operation and suggests a fix for permission-denied, long-path,
sharing/lock, existing-destination, illegal-name, missing-path and full-disk
failures.

## XisoSkeleton.Apply

`public static int XisoSkeleton.Apply(skeletonPath, sourceDirectory, outputPath,
hashPath = null, cancellationToken = default, strictNames = false)` restores
file data into a `Petrify` skeleton, verifies the optional SHA-1 `.hash` while
writing, and reproduces the original image byte-for-byte. When
`Logger.MediaEnable` is enabled, `.xbe` source files go through the same
deterministic media-enable patch as packed images; a supplied `.hash` must
contain an entry for every skeleton file. The overload with
`SymlinkMode` applies the create-time link policy to the source tree.
`Apply(Stream skeleton, ISourceFilesystem source, Stream output, TextReader? hashReader, ...)`
and its `IBlockDevice` counterpart run the same overlay without a temporary
host file; `VerifyHashes(Stream/IBlockDevice, imageName, TextReader, ...)` and
`VerifyHashesAsync` expose the same verification over open images.

## Unpack & path safety

`public sealed class UnpackOptions` — resume + robustness options for extract/unpack/copy-out
(see [XisoReader API](api-xisoreader.md#resume-interrupted-unpacks)):

| Member | Description |
|---|---|
| `const int MaxParallelism` | Ceiling for `MaxDegreeOfParallelism` (`64`) |
| `bool SkipExisting { get; set; }` | Skip destinations already holding a same-size file (`skip: <path>`) |
| `bool ContinueOnError { get; set; }` | Record per-file failures and continue; the run ends with the `ErrExtractFailed` summary |
| `ExtractNamePolicy NamePolicy { get; set; }` | Handle host-unsafe entry names: `Reject` (default), `Sanitize` (replace unsafe characters and disambiguate collisions) or `Skip` (omit the entry/subtree) |
| `int MaxDegreeOfParallelism { get; set; }` | Copy independent files with 1..64 workers (`1` = sequential); output and `FileAdded` order are unchanged |
| `bool ShouldSkip(string destPath, long fileSize)` | The size-match predicate (never skips unresolvable paths) |
| `bool ShouldSkip(string destPath, long fileSize, IFilesystem filesystem)` | Same predicate against any destination filesystem (disk, memory, custom) |

`public static class XisoPaths` — full-path comparison behind the input==output
guards (an output must never silently overwrite one of its inputs). Case sensitivity
follows the OS: insensitive on Windows/macOS, sensitive on Unix.

| Member | Description |
|---|---|
| `bool AreSamePath(string? a, string? b)` | `true` when both paths resolve to the same file system entry |
| `bool IsWithinDirectory(string? path, string? directory)` | `true` when `path` lies inside `directory` (sibling-prefix safe, e.g. `C:\src2\x` is not inside `C:\src`) |

The library throws `IOException` before writing when an output collides with an
input (`CompressToCso` / `DecompressToIso`, split `.N.cso` parts onto the source,
`WipeFiller` / `WipeAndTrim`, `RebuildRedump` onto any component); the CLI refuses
even earlier — before any prompt, move, or write — and additionally covers rewrite
`-o` onto the input or its `.old` backup. The only same-path write allowed is the
explicit in-place one: `TrimXiso(input, input)` (safe `SetLength` truncation).

## IFilesystem destinations

`public interface IFilesystem` — write-only destination abstraction for extraction
(TODO #7, xdvdfs #166). `UnpackImage` (see
[filesystem-based overloads](api-xisoreader.md#filesystem-based-overloads-todo-7-xdvdfs-166))
lands the unpacked tree in any implementation; `UnpackOptions.ShouldSkip` probes it
for resume.

| Member | Description |
|---|---|
| `Stream CreateFile(string path)` | Create/truncate the file for writing; the stream's final length must match the image's reported size |
| `Stream CreateFile(string path, long? expectedLength)` | Optional overload (default calls the single-argument member): pre-size the destination when the size is known |
| `void CreateDirectory(string path)` | Create the directory and all parents; root is a no-op |
| `bool FileExists(string path)` | `true` when a file (not a directory) exists — resume probe |
| `long FileLength(string path)` | Byte length, or `-1` when unresolvable (never skipped, reports as truncated) |
| `void DeleteFile(string path)` | Delete the file after a failed extraction; deleting a missing file is a no-op. Default implementation does nothing (partial content stays) |

Paths are destination-root-relative, forward-slash separated, case-insensitive
(`"sub/file.bin"`, `"/sub/file.bin"`, `"sub\\file.bin"` all denote the same file);
`""`/`"/"` denotes the root. Implementations need not be thread-safe.

| Implementation | Behavior |
|---|---|
| `LocalFilesystem(string? root = null)` | Local disk under `root` (cwd-relative when `null`). `static LocalFilesystem Instance` is the shared cwd-relative instance. File creation matches the reader's direct path (`FileMode.Create`, 64 KiB buffered, no sharing, `SequentialScan`); a known `expectedLength` is applied with `SetLength` before the first write. Parent directories are **not** auto-created |
| `MemoryFilesystem` | In-process memory: files are byte snapshots committed when the unpack closes each stream (visible to `FileExists`/`FileLength`/`ReadAllBytes`/`FileNames` immediately after). Re-creating a file truncates it; a known `expectedLength` preallocates the buffer; parent directories are materialized automatically. `ReadAllBytes(path)`, `FileNames`, `DirectoryNames` for inspection |
| custom | Zip archives, network uploads, GUI preview panes — implement the members (the `DeleteFile` default may stay a no-op) |

## Records

| Record | Members |
|---|---|
| `VolumeInfo` | `IsValid`, `RootDirSector`, `RootDirSize`, `DiscLseek`, `DiscFormat` (friendly layout name), `FileLength`, `TotalSectors`, `CreationTime` (`DateTimeOffset?` from the descriptor FILETIME), `FileTimeRaw`, `DescriptorSector` (partition-relative: `32` for standard layouts, `0` for rebuilt sector-0 images — the partition shift is `DiscLseek`; −1 when invalid) |
| `EntryInfo` | `Name`, `IsDirectory`, `StartSector`, `FileSize`, `Attributes` (masked `0xB7`), `LeftChildOffset`, `RightChildOffset` |
| `AuditResult` | `IsValid`, `FilesChecked`, `DirsChecked`, `Issues` (incl. `Reserved attribute bits set: 0x…`), `IsOptimized` (optimized tag present) |
| `RepairResult` / `RepairFix` / `RepairFixKind` | `Fixed`, `Fixes` (`Kind`, `Path`, `Message`, `Offset`), `Remaining`, `BackupPath`, `DryRun`, `Success` - outcome of `XisoReader.Repair` (see [Repair](api-xisoreader.md#repair)) |
| `SalvageResult` / `SalvageManifestEntry` / `SalvageIssueKind` | `Copied`, `Skipped`, `Manifest`/`SkippedEntries` (`Path`, `Kind`/`Category`, `Reason`, `Sector`, `Size`, `Attributes`, `AvailableBytes`, `Offset`), `OutputPath`, `OutputIssues`, `Success` - outcome of `XisoReader.Salvage` (see [Salvage](api-xisoreader.md#salvage)) |
| `ValidationIssue` | `Type`, `Path`, `SourceSize`, `OutputSize`, `SourceHash`, `OutputHash` |
| `ValidationResult` | `Passed`, `SourceFileCount`, `OutputFileCount`, `SourceDirCount`, `OutputDirCount`, `SourceTotalBytes`, `OutputTotalBytes`, `Issues` |
| `ProgressInfo` | `Type` (`ProgressInfoType`), `Count`, `Path`, `Sector`, `Size` — structured progress event for writes and extraction (see [XisoWriter API](api-xisowriter.md#structured-progress-iprogresprogressinfo)) |
| `XexInfo` | `ModuleFlags`, `HeaderSize`, `EntryPoint`, `ImageBaseAddress`, `ImageSize`, `LoadAddress`, `Region`, `AllowedMediaTypes`, `MediaId`, `TitleId`, `Version`, `Platform`, `DiscNumber`, `DiscCount`, `EncryptionType`, `CompressionType` — Xbox 360 XEX2 header (see [XisoReader API](api-xisoreader.md#getxexinfo)) |
| `RemapRule` | `HostGlob`, `ImagePath`, `IsExclusion` — ordered remap rule (`!` prefix) |
| `GlobMatchResult` | `IsMatch`, `Groups` (`Groups[0]` whole + per-`*/**` captures) |
| `CisoHeader` | `BlockSize`, `TotalBlocks`, `Align`, `Version` (1 DEFLATE `0x80000000` vs 2 LZ4) |
| `XisoDiscLayout` | `Format`, `IsContainer`, `FileLength`, `TotalSectors`, `Volume`, `XgdType`, Redump fields, video/game `DiscPartition` ranges, `Pfi` (geometry warnings + flags), `SecuritySectors`, `Warnings`, `Dmi`, `SecuritySector`, `DmiSidecarPath`, `SecuritySectorSidecarPath`, `SectorsTxtPath`, `Sidecars`, `ToSectorsTxt()` |
| `DiscPartition` / `DiscSecuritySectorRange` | Byte/sector ranges and 4096-sector security ranges |
| `DatVerificationResult` / `DatImageMatch` / `DatRom` | Redump DAT parse/verify payloads |
| `FileHashEntry` | `Path`, `Size`, `Algorithm`, `HashHex` |

## Enums

| Enum | Values |
|---|---|
| `ExtractMode` | `GenerateAvl`, `Extract`, `List`, `Rewrite`, `Tree`, `Verify` |
| `ExtractNamePolicy` | `Reject` (default), `Sanitize`, `Skip` — hostile-name handling for extraction |
| `ExtractError` | `ErrEndOfSector` (−5001), `ErrIsoRewritten` (−5002), `ErrIsoNoFiles` (−5003) |
| `AvlResult` | `NoErr`, `AvlError`, `AvlBalanced` |
| `AvlTraversalMethod` | `Prefix`, `Infix`, `Postfix` |
| `ValidationIssueType` | `MissingInOutput`, `ExtraInOutput`, `SizeMismatch`, `ChecksumMismatch` |
| `ProgressInfoType` | `FileCount`, `DirCount`, `DirAdded`, `FileAdded`, `FileProgress`, `FinishedPacking` - progress event kinds (`FileAdded` also fires per written file in extract/repair/salvage mode; `FileProgress` fires per chunk while extracting/salvaging) |
| `SymlinkMode` | `Follow` (default), `Skip`, `Reject` — create-time host-link policy |
| `DatMatchStatus` | `Verified`, `Ambiguous`, `NotInDat` |

## Delegates

| Delegate | Signature | Used by |
|---|---|---|
| `ProgressCallback` | `void(long currentValue, long finalValue)` | `XisoWriter.CreateXiso` |
| `TraversalCallback` | `int(AvlNode node, object? context, int depth)` | `AvlTree.AvlTraverseDepthFirst` |

## Exceptions

| Exception | Base | Notes |
|---|---|---|
| `XisoFormatException` | `IOException` | Invalid or corrupt image |
| `XisoPathNotFoundException` | `IOException` | Missing image-internal path thrown by new adapters (`StfsImage`); exposes `InternalPath` |
| `XisoPathErrors` | static helper | `IsPathNotFound(exception, out path)` classifies legacy `InvalidDataException` path-miss metadata and `XisoPathNotFoundException` without message matching; `NotFound(...)` builds the legacy exception |
| `XisoEmptyException` | `ExtractErrorException` | Image has no files |
| `XisoFileTooLargeException` | `IOException` | File > ~4 GB; exposes `FileName`, `FileSize` |
| `ExtractErrorException` | `Exception` | Non-fatal errors; exposes `ErrorCode` (`ExtractError`) |

See also: [Library Overview](library.md) · [XisoReader API](api-xisoreader.md) ·
[XisoWriter API](api-xisowriter.md)
