# Archival Workflows (Redump)

XboxKit's value is **lossless** round-trip: Redump full-disc images ↔ trimmed XISO. XISOSharp implements the entire pipeline in pure C# (port of `References/XboxKit-0.7/LibXGD/XGD.cs:11`, `LibXGD/XDVDFS.cs`, `LibXGD/XboxPRNG.cs`, `LibXGD/ZArchive`).

- [Concepts](#concepts)
- [Video partition](#video)
- [Filler / random](#random)
- [Seed (XGD1 PRNG)](#seed)
- [Wipe](#wipe)
- [Trim](#trim)
- [Petrify / skeleton](#petrify)
- [System update (XGD3)](#update)
- [ZArchive / ZAR](#zar)
- [Security sectors](#security-sectors)
- [Aliases --all / --best / --compress](#aliases)
- [Rebuild](#rebuild)
- [API surface](#api-surface)
- [Examples](#examples)

## Concepts

A Redump dump is `L0` video head + `l0Padding` zeroes + **game partition** (XDVDFS, what XISOSharp extracts) + `l1Padding` + `L1` video tail (optionally `l1Trimmed + updateFS + lastSector` for XGD3). Tables live in `XISOSharp/XgdTables.cs` (verbatim `XISO_OFFSET`/`REDUMP_ISO_LENGTH[9]`/`VIDEO_L*_LENGTH[19]`/`WAVE_PVD[24]` + PVD at `0x832D` via `GetVideoType`/`GetRedumpIsoTypeBySize`). Ranges live in `XISOSharp/XisoRanges.cs` (`GetXisoRanges`/`GetValidSectors`/`MergeRanges`), seeded gaps in `XboxPrng.cs`, skeleton in `XisoSkeleton.cs`, `SecuritySectors.cs` parses `sectors.txt`.

```
Redump: [ L0 (VIDEO_L0_LENGTH[wave]) | l0Padding | game partition (fileRanges + gaps) | l1Padding | L1 (VIDEO_L1_LENGTH[wave]) ]
                                                                  └─ l1 split for XGD3: l1Trimmed | su20076000_00000000 FS | last sector
```

`GetXisoRanges(fs, isoOffset, quiet)` walks `cur = isoOffset+rootOffset+childOffset`, `left==0xFFFF` sentinel, collecting `SysRanges` (directory tables) + `FileRanges` (`fileOffset/fileSize`). `MergeRanges(a,b)` coalesces sorted distinct ranges — filler = `xisoLength - merged`. All sector math is `SectorSize 2048`, image padded to `FileModulus 0x10000`.

## Video

```bash
XISOSharp --video -o <video.iso> <redump.iso>
```

`XisoRedump.TryExtractVideo(redumpPath, outputVideoPath, out outPath)` — head `VIDEO_L0_LENGTH[videoType]` at `0` + tail `VIDEO_L1_LENGTH[videoType]` at `isoSize-L1`, streamed `64*SectorSize` chunks via `Logger`. Gracefully fails (warning) when `GetVideoType == -1`. As sidecar of `--all`/`--best`/`--compress` (see aliases). XGD3 `su…` is **not** in video when `--update` also extracts it (zeroed in video for dedup).

## Random

```bash
XISOSharp --random -o <filler.bin> <input.iso>
```

`XisoOperations.ExtractFiller(isoPath, isoOffset)` — bytes **not** in `SysRanges ∪ FileRanges` after `MergeRanges`, i.e. gaps. Validates `filler % SectorSize==0`. Mirrors `XDVDFS.GetValidSectors` → `ProcessXISO` filler path.

## Seed

```bash
XISOSharp --seed -o <seed.bin> <input.iso>
```

XGD1 only. `XisoOperations.TryExtractSeed` + `XboxPrng.BruteForceSeed(ReadOnlySpan<byte> fillerSample)` / `SimulateSectors` / `WriteSectors` — RC4-like PRNG (port of `XboxPRNG.cs`). Brute-forces 4-byte LE seed from first filler gap; gate `GetXisoType==0` (XGD1). Writes 4-byte LE seed to `*.seed`.

## Wipe

```bash
XISOSharp --wipe -o <wiped.xiso> <input.iso>
```

`XisoOperations.WipeFiller` → `ProcessWipe` — walks `currentByte < xisoLength`, writing zeroes for filler extents instead of original/PRNG bytes. Part of `--best` (`-twx`). Improves compression for emulator use.

## Trim

```bash
XISOSharp --trim -o <trimmed.xiso> <input.iso>
```

`XisoOperations.TrimXiso` — truncate after last file extent (`ranges.Max(End)+1)*SectorSize`), already `FileModulus`-aligned collection via `MergeRanges`. `FileStream.SetLength(trimmedLen)`.

## Petrify

```bash
XISOSharp --petrify -o <skeleton.xiso> <input.iso>   # hash derives as <base>.hash
```

`XisoSkeleton.Petrify` - XISO with file extents zeroed + SHA-1 hex per file (`CollectFileEntries` sorted by `Offset`, `SHA1` streaming `sector*SectorSize+isoOffset`, line `hex + " " + path`). Skeleton = every filesystem (bone) sector verbatim, the system preamble (ECMA-119 PVD + optimized tag) and all-0xFF file-tail padding preserved, everything else zeroed, walked as keep-segments so bone islands inside mixed bone/file extents survive (zeroing to merged-extent ends would pave over them and leave an unlistable skeleton - see [Troubleshooting](troubleshooting.md#petrify-battle-skipped-oracle-emits-unreadable-skeleton)). On Redump inputs only the game partition is emitted (no Redump prefix), matching `xboxkit -p` sizing.

`XisoSkeleton.Apply` is the inverse: it copies the skeleton's filesystem/system sectors, places each source file at its recorded extent, and verifies the optional `.hash` while writing. When `Logger.MediaEnable` is enabled (the default), `.xbe` files are written through the same deterministic media-enable patch as packed images, so `Petrify` → `Apply` on the same source tree remains byte-identical; a supplied `.hash` must cover every skeleton file (missing or empty entries are rejected). Missing/extra files, size mismatches and hash mismatches are named errors; `Petrify` → `Apply` on the same tree reproduces the original image byte-for-byte.

```bash
XISOSharp --petrify -o game.skeleton.xiso game.iso
XISOSharp apply-skeleton game.skeleton.xiso ./files -o game-restored.iso --hash game.hash
```

`Apply` applies the same deterministic `.xbe` media-enable patch as packed
images when `Logger.MediaEnable` is enabled, and a supplied `.hash` must cover
every skeleton file; missing or empty entries are rejected before writing.

`disc-info` reports the XGD/Redump layout used by these workflows:

```bash
XISOSharp disc-info game.redump.iso
XISOSharp disc-info game.redump.iso --json
```

It prints the XGD type/wave, video L0/L1 and game-partition ranges, validated PFI geometry and layer break, embedded or sidecar security ranges, known-Redump-size match and consistency warnings. It also discovers and cross-validates sibling `DMI.bin`, `SS.bin`/`SS_*.bin`/`*.ss` and `sectors.txt` sidecars (explicit `--dmi`/`--ss`/`--sectors` override discovery; ambiguous patterned sidecars are reported, not guessed), validates PFI geometry flags and layer breaks, checks DMI PFI CRC against the PVD wave/PFI metadata, checks SS PSN data start/final coordinates and duplicate range tables, and uses DMI/SS as lower-confidence XGD type/wave fallback only when the image size/PVD wave is inconclusive. Containers report the game-partition view and mark video/PFI fields unavailable.

```bash
XISOSharp disc-info game.redump.iso --export-sectors sectors.txt
XISOSharp disc-info game.redump.iso --export-ss SS.bin --export-dmi DMI.bin --dry-run
XISOSharp ss-info SS.bin --sectors-out sectors.txt -y
```

Exports are atomic and never silently overwrite an existing reference sidecar: `-n` refuses, `-y` overwrites and keeps a `.old` backup unless `--no-backup`, and `--dry-run` previews without writing. Exported `sectors.txt` files validate with `SecuritySectors.ParseFile` / `rebuild --security-sectors`.

## Update

```bash
XISOSharp --update -o <updateFile> <redump.iso>
```

`XisoRedump.TryExtractUpdate(redumpPath, outputUpdatePath, outputVideoPath)` — extracts `su20076000_00000000` from video `L1` tail and zeroes it in output `video.iso` for dedup (XGD3 only, `GetVideoType` 17/18). Heuristic `FindUpdateOffset` tail scan `ABCDABCD`, `l1Trimmed = L1 - suSize - SectorSize`. Warns no-op on XGD1/2.

## ZAR

```bash
XISOSharp --zar -o <output.zar> <input.iso|redump.iso>
XISOSharp rebuild <game.zar> [video.iso] [filler|seed] [su...] -o <redump.iso>
```

`XisoZarchive.CreateZar` - streams the XISO file tree straight into `ZArchiveSharp.ZArchiveWriter`
(no intermediate directory): every 64 KiB block is compressed with the pure-C# zstd
encoder (level 6 by default, `IZarBlockCompressor` overridable, raw fallback for
incompressible blocks — all BCL-only, trimmable/AOT-safe). Output is byte-compatible
with `zarchive.exe` archives: reference archives open here and ours open there
(covered both directions in tests). This is the same layout ZarManager produces
(extract ISO → pack tree), and what Xenia canary loads as a compressed dump —
`--zar` is the one-step equivalent:

```bash
XISOSharp --zar -o game.zar game.iso   # load game.zar directly in Xenia canary
```

Notes: empty directories survive the conversion; `--zar` also runs inside the
Redump batch (zar of the XISO component); pass-through `removeUpdate` (or `-s`
for `--zar`) drops `$SystemUpdate` directories at every nesting depth from the
archive tree. The name table follows the XDVDFS btree discovery order (not pack
order), so output is byte-identical to xboxkit's (`--zar` battle-verified
SHA-256 match). `CreateZar` also accepts seekable XISO/ISO `Stream` sources,
destination streams and `ISourceFilesystem` trees (`MemoryFilesystem` or custom
virtual stores). ZArchive stores the file tree, not the volume descriptor, so
the synthesized virtual ISO uses the deterministic FILETIME `0`; pass
`--file-time <value>`/`--deterministic` to `convert` when writing a plain ISO
from a `.zar` if another timestamp is needed. `convert` can also pack GOD,
STFS and container sources directly into `.zar` via `XisoConverter`
(`--skip-sectors`/`--remove-update`/`--deterministic`; prepended sectors and
non-zero FILETIME are rejected for ZAR output).

Read side: `XisoZarchive.ListZar` (path or `Stream`, optional `removeUpdate`),
`ExtractZar` (path or `Stream` source; host directory or `IFilesystem` target;
path-safe, depth-bounded, pre-sized destinations with exact-length copies,
size-aware `skipExisting`, `ExtractNamePolicy`, parallel `jobs` for independent
file copies, structured progress, cancellation and nested `$SystemUpdate`
filtering), `ConvertZarToIso` (path or stream source/destination, optional
`removeUpdate`) and `ComputeFileHash` (per-entry MD5/SHA-256, with `removeUpdate`
matching directory-name filtering). `XisoChecksum.ComputeZarChecksum` returns the
same SHA3-256 tree digest as the equivalent ISO. The CLI accepts `.zar` for
`-l`, `-t`, `-x`, `--unpack`, `checksum`, `validate` and `convert`; extraction
honors `--jobs`, `--skip-existing`, `--name-policy` and `-s`.

## Security sectors

```bash
XISOSharp rebuild ... --security-sectors <sectors.txt> -o <redump.iso>
```

`SecuritySectors.cs` parses `start-end` lines (`start-end` where `end-start==4095`, `4096`-sector ranges), sorted `int[]`; `SecuritySectors.ParseFile` also accepts a 2048-byte `SS.bin`/`SS_*.bin`/`*.ss` sidecar and derives/validates its ranges through `SecuritySectorInfo.ToSectorsTxt()`. Rebuild-only (alias `--sectors`; rejected outside the `rebuild` verb), zeroed in Redump, skipped via `XboxPrng.SimulateSectors` in rebuild. `disc-info --export-sectors <out.txt>`, `disc-info --export-ss/--export-dmi` and `ss-info --sectors-out <out.txt>` generate portable sidecars atomically (dry-run/backup/overwrite-protection), and `rebuild` discovers sibling `sectors.txt`, `SS.bin`, `SS_*.bin`, `*.ss`, `.video.iso`, `.filler`, `.seed` and `su20076000_00000000` companions with explicit options always winning and ambiguous patterned sidecars reported instead of guessed. Playable/lossy rebuilds never claim Redump parity without valid layout/SS evidence.

## Aliases

```bash
XISOSharp --all <redump.iso>       # == --random --seed --trim --update --video --wipe (+ --xiso)
XISOSharp --best <redump.iso>      # == --trim --wipe --xiso  (mirrors XboxKit -b / -twx)
XISOSharp --compress <input.iso>   # == --petrify --update --video --zar (mirrors -c / -puvz)
XISOSharp --zar --jobs 4 --policy auto-rename game1.iso game2.iso  # parallel ZAR pack + overwrite policy (skip|overwrite|auto-rename)
```

`Program.cs:482` expands `allMode`/`bestMode`/`compressAlias` + `RunRedumpBatch:693` dispatches batch with `-o` single-file guard. Aliases match XboxKit `-a` (`-rstuvwx`) / `-b` / `-c`.

## Rebuild

```bash
XISOSharp rebuild <xiso|game.zar> [video.iso] [filler|seed] [su20076000_00000000] -o <redump.iso>
XISOSharp <input.xiso> [files...]   # XboxKit compat alias (no flags)
```

`XisoRedump.RebuildRedump(xisoPath, videoPath, fillerOrSeedPath, updatePath, outputRedumpPath, securitySectors, progress, ct)` — faithful `RebuildRedump` port: `GetXISORanges(xisoFS,0,quiet)` → `MergeRanges` → sector walk with `XboxPRNG` fallback. Validates `l0Padding = xisoOffset - L0 >=0`, `l1Padding = (redumpLen-L1)-(xisoOffset+xisoLength)`, last-sector split for XGD3 updates. Pads via `WriteZeroes`. Checks `currentByte==xisoLength`.

A `.zar` sidecar may stand in for `<xiso>` (XboxKit roadmap "ZArchive rebuild is coming soon!",
beyond parity): a single embedded XISO image is used verbatim (byte-identical rebuild stays
possible), otherwise the archived file tree is extracted to a temp dir and repacked via
`XisoWriter.PackFromDirectory` — file data is exact, directory layout is regenerated, so the
rebuilt Redump matches only if no gaps depend on the original layout (filler still covers gaps).
Temp files are deleted afterwards; corrupt archives fail with an error instead of rebuilding.

Positional file mode (`rebuild <xiso> [files...]`) expands via `Program.cs:RunRebuildMode:1259` (files may appear before `-o`), matching XboxKit `xboxkit.exe <input.xiso> [files...]`.

Workflow:

```bash
# Full archival export
XISOSharp --all game.redump.iso

# Lossless rebuild (video + filler/seed + update)
XISOSharp rebuild game.xiso game.video.iso game.filler su20076000_00000000 -o rebuilt.redump.iso

# XGD1 seed variant
XISOSharp rebuild game.xiso game.video.iso seed.bin -o rebuilt.redump.iso

# From a .zar sidecar instead of the XISO
XISOSharp rebuild game.zar game.video.iso game.filler su20076000_00000000 -o rebuilt.redump.iso

# Validate
XISOSharp validate --validate-checksums game.redump.iso rebuilt.redump.iso
```

## API surface

| Type | Members |
|---|---|
| `XgdTables` | `XISO_OFFSET`, `REDUMP_ISO_LENGTH`, `VIDEO_L0_LENGTH`, `VIDEO_L1_LENGTH`, `WAVE_PVD`, `GetVideoType(path)`, `GetRedumpIsoTypeBySize(long)`, `GetWave` PVD `0x832D` |
| `XisoRanges` | `GetXisoRanges(string isoPath, long isoOffset)`, `GetXisoRanges(FileStream, long, bool quiet)`, `MergeRanges`, `GetValidSectors`, `CollectFileEntries` sorted by `Offset` |
| `XboxPrng` | `BruteForceSeed(ReadOnlySpan<byte>)`, `SimulateSectors(long count)`, `WriteSectors(Stream, long sectorCount)` |
| `XisoRedump` | `TryExtractVideo`, `TryExtractUpdate`, `RebuildRedump` |
| `XisoOperations` | `ExtractFiller`, `TryExtractSeed`/`ExtractSeed`, `WipeFiller`, `TrimXiso`, `WipeAndTrim` |
| `XisoSkeleton` | `Petrify(skeletonPath, hashPath)`, `Apply(skeletonPath, sourceDirectory, outputPath, hashPath)`, `CollectFileEntries` |
| `XisoZarchive` | `CreateZar` |
| `SecuritySectors` | `Parse(string path)` → `int[]`, validation `4095` length |
| CLI | `rebuild` verb `RunRebuildMode` (`--security-sectors`/`--sectors` rebuild-only), `--video`/`--random`/`--seed`/`--wipe`/`--trim`/`--petrify`/`--update`/`--zar`/`--all`/`--best`/`--compress` → `RunRedumpBatch` (`--jobs` parallel ZAR pack, `--policy skip|overwrite|auto-rename`), `--security-sectors` threaded through rebuild only |

## Examples

```bash
# Redump → components (one pass)
XISOSharp --all H:\dumps\game.redump.iso

# Components → Redump (with update extraction)
XISOSharp --update game.redump.iso su.bin
XISOSharp --video game.redump.iso game.video.iso
XISOSharp --random game.xiso game.filler
XISOSharp rebuild game.xiso game.video.iso game.filler su.bin -o rebuilt.redump.iso
XISOSharp validate --validate-checksums game.redump.iso rebuilt.redump.iso

# Trim for emulator
XISOSharp --best game.iso          # trimmed + wiped
XISOSharp --trim -o small.xiso game.iso
```

See also: [CLI](cli.md) · [Redump & Disc Layouts](redump-workflows.md) · [Compression](compression.md) · [Library](library.md)
