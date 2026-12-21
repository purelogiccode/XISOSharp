# Known Limitations

XISOSharp aims to be the most complete **XISO/XDVDFS** library, not every
Xbox container. This page lists deliberate boundaries and current workarounds.

- **ISO9660/ECMA-119 boundary (FMT-10):** `XisoIso9660.Read` / `iso9660-info`
  provide a read-only **volume descriptor inspector** (boot record including
  El Torito catalog LBA, primary/supplementary descriptors with root directory
  record and Joliet escape sequences, volume partition descriptors, terminator,
  and structural warnings) for standard ISO9660 images, including video
  partitions via `--base-sector`. This is intentionally descriptor-only: XISOSharp
  does not implement a generic ISO9660 directory/path-table extractor, UDF
  parsing, or CD/DVD track-TOC/PFI parsing beyond the XGD layout metadata in
  `XisoDiscInfo`. XDVDFS-specific reading, extraction and rewriting keep their
  existing behavior and validation.

- [Scope](#scope)
- [Concurrency](#concurrency)
- [Windows paths and names](#windows-paths-and-names)
- [Archival metadata](#archival-metadata)
- [Compression](#compression)
- [Platforms and support](#platforms-and-support)
- [Distribution](#distribution)

## Scope

XISO/XDVDFS, Redump full-disc images, split ISO, CISO/CSO, CCI/CCIM, ZAR,
read-only GOD/SVOD sector input, GOD and single-file XBLA/XBLIG header title
metadata, XBLA/XBLIG STFS package listing/extraction, STFS-to-ISO conversion and
SHA-1 hash-tree validation, Xbox 360 XDBF/XSRC title
metadata, XBE logo/title/save image extraction, and XBE/XEX **read-only**
metadata are in scope.

Deliberately out of scope:

- STFS/CON/LIVE/PIRS **writing**, package rebuild and re-signing. The
  independent MIT-licensed, clean-room `StfsSharp` 1.0.0 package is consumed
  directly for read-only GOD/SVOD (`StfsSharp.GodVolume`/`GodVolumeStream`) and
  XBLA/XBLIG STFS (`StfsSharp.StfsPackage`) input; XISOSharp re-exports no
  facades (the 1.x facades were removed in 1.9.0). Saves, profiles and DLC
  packages are out of scope (XBLA/XBLIG/Community Games only), STFS writes stay
  out of scope, `StfsSharp.StfsPackage.Validate` checks the SHA-1 hash tree
  rather than RSA signatures, and read-only GOD/SVOD exposes the logical disc
  image without parsing FATX inside it. Truncated marketplace GOD stubs that
  declare more data than their stored `DataNNNN` fragments throw
  `InvalidDataException` instead of zero-filling.
- CHD containers
- XEX decryption or XBE editing
- FUSE/Dokan mounting (see SimpleXisoDrive)
- direct optical-drive reading (implement `IBlockDevice`)
- Python bindings / a native ABI
- executable signature verification (owner decision 2026-11-01; `--validate`
  stays structural)
- ZIP input (XISO Studio already ships SharpCompress)
- XGD-shaped synthesis from a folder / an XGD header writer (cannot produce a
  bootable disc; `--prepend-sectors` + `rebuild` cover real workflows)

## Concurrency

`XisoWriter.CreateXiso`/`PackFromDirectory` resolve a local source to absolute
host paths, keep progress counters per operation, and take no process-wide lock.
Concurrent creates run independently and never change the process working
directory. A caller-supplied `inRoot` without host paths is resolved once against
the caller's CWD, so it is CWD-free too.

`XisoReader.Extract`/`UnpackImage` also never change the process working
directory: extraction resolves entry paths through a `LocalFilesystem` rooted at
the output directory, and concurrent extracts into different destinations stay
independent. `XisoReader.UnpackImage(..., IFilesystem)` remains the way to target
a custom store.

Create sources can also be virtual: `ISourceFilesystem` (and the
`MemoryFilesystem` source overloads) packs a custom store without host paths.
Implementations need not be thread-safe; enumeration and reads are sequential.
Per-call log sinks (`XisoLogScope`) are `AsyncLocal`-based, so they isolate
concurrent operations without changing the static `Logger` facade.

## Windows paths and names

The CLI and GUI manifests opt into `longPathAware`, and extraction rejects or
sanitizes path separators, drive-relative colons, trailing dots/spaces and DOS
device names (`CON`, `NUL`, `COM1`…). `--name-policy reject|sanitize|skip` (and
`UnpackOptions.NamePolicy`) chooses fail-fast, collision-safe renaming, or
skipping for a recovery run. For create/pack/copy-in, `--name-policy
warn|sanitize|auto-rename` (and `CreateNamePolicy`) handles the Xbox 42-character
Latin-1 contract instead of only `--strict-names`; `XisoNameRules` exposes the
Windows-1252 `0x80..0x9F` mapping helpers and `--charset`/`--name-charset`
(`XisoNameCharset`, `UnpackOptions.NameCharset`, `XisoPatchOptions.NameCharset`,
and the `XisoWriter` charset overloads) opts into CP1252 name mapping while the
default remains byte-preserving Latin-1. The OS must still have long paths enabled
(`LongPathsEnabled`) on Windows 10 1607+.

## Archival metadata

- **XRD** metadata generation (`xrd`/`XisoXrd`) covers the SabreTools binary
  XRD fields (certificates, image/file/directory hashes and tables, security
  sectors, and the version-2 video ISO file table). Video files are enumerated
  from the ISO9660 filesystem in the joined video L0/L1 partition (including
  files crossing the layer boundary) with per-file SHA-1 entries. A real
  pressed-disc XRD oracle comparison is available as an environment-gated test
  (`XISO_XRD_ORACLE_ISO`/`XISO_XRD_ORACLE_XRD` or `XISO_XRD_ORACLE_DIR`); no
  copyrighted disc image or fixture is bundled, and non-Redump/container
  inputs carry explicit unknown markers and zeroed unavailable digest blocks.
  Live ringcode verification against a real pressed disc oracle remains
  external.
- Redump **rebuild** needs the original video partition and filler/seed (or ZAR
  sidecar) for an archival match; `--allow-missing-filler` /
  `--rebuild-mode playable` / `XisoRedump.RebuildPlayable` produces an explicitly
  lossy zero-filled playable image with warnings and never claims Redump parity.
- `verify-hashes` validates the per-file `.hash` sidecar and detects MD5,
  SHA-1 and SHA-256 digests; `file-hashes` generates the sidecar for any
  supported container. `verify-dat` matches whole images against a Redump-style
  XML DAT by size and MD5/SHA-1/CRC32 (DOCTYPE declarations are ignored without
  resolving DTDs/entities; custom entities are rejected); no DAT source is
  bundled, so callers supply their own file. STFS packages are not sector
  images, so full-image `hash`/`verify-dat` report them as per-item errors; use
  `checksum` or `file-hashes` for STFS trees.

## Compression

- CCI levels `0..9` use the fast LZ4 block encoder; levels `10..12` use
  CCISharp's managed LZ4-HC encoder (12 = highest effort). Output is spec-valid
  and interoperable; HC byte parity with libCCI/Repackinator is best-effort,
  not a guarantee. `XisoCci.EncodingProfiles`/`GetEncodingProfile` documents the
  encoder, acceleration and parity expectation per level.
- CCI stream APIs (`CompressStream`/`DecompressStream`) handle a single
  container on seekable streams and round the compressed input length up to a
  2048-byte sector boundary; split output remains path-only.
- Single-file CCI `--jobs 1..64` compresses sectors in parallel with
  byte-identical output; batch `--jobs` still runs conversions in parallel.
- CISO v2 is byte-identical to modern `xdvdfs compress`; CISO v1 (DEFLATE) is
  supported for reading and writing but is legacy.
- In-place `--repair`, `--copy-in`, `--set-filetime`, `-r` (rewrite) and `split`
  refuse compressed, GOD, STFS and split containers; decompress/join/extract
  first. An STFS package can be converted to ISO/CISO/CCI/ZAR with
  `convert`/`XisoConverter` (streaming from the package file table), or to an
  optimized ISO with `XisoReader.Rewrite` (extract + repack); only the in-place
  rewrite is refused.
- `--copy-in` is fixed-size by default; pass `--allow-grow` (or
  `XisoPatchOptions.AllowGrow`) to append sectors and update the volume
  descriptor total-sector fields when a tightly packed image has no free space.
  In-place patch writes are transactional against host I/O errors and
  cancellation via an undo journal; a hard power loss during the write is not
  crash-recoverable by the journal, so keep `.old` backups enabled when that
  matters.
- ZArchive inputs expose a read-only virtual XISO view and random-access entry
  streams; the synthesized layout is deterministic but is not byte-identical to
  `XisoWriter`-created images (the tree/checksums are identical). ZAR extraction
  honors nested `$SystemUpdate` filtering, size-aware `skipExisting`,
  `ExtractNamePolicy`, `jobs` 1..64 (sequential for non-thread-safe
  `IFilesystem` destinations), progress and cancellation; stream/device/`ISourceFilesystem`
  create/list/extract/convert overloads are available. A `ZarBlockDevice` over a
  caller stream follows the standard `leaveOpen` ownership contract.
- Plain writers/readers accept caller-owned streams and `IBlockDevice` views
  (writer/rewrite/skeleton/split/redump/validator/hash/DAT/disc info); virtual
  images from `VirtualXisoBlockDevice` exist in memory and require the caller to
  materialize them (`WriteTo`/`OpenRead`) for path-only tools. Stream/device
  targets of `XisoPatcher.CopyIntoImage` do not create `.old` backups (the
  caller owns the snapshot). In-place patching still targets plain writable
  sector images; container/STFS/GOD/split sources can be patched to a new plain
  ISO with `XisoPatcher.CopyIntoNewImage`. Direct conversion across ISO/split/
  CISO/CCI/GOD/ZAR/STFS and ISO/CISO/CCI/ZAR targets is available through
  `XisoConverter` (and CLI `convert`), using a bounded temp ISO only where the
  CISO/CCI writers need a seekable rewritten stream.

## Platforms and support

- The library targets `net8.0`, `net9.0`, `net10.0` and `net11.0` with C# 15.
  .NET 8 and .NET 9 are EOL (10 November 2026) but remain supported
  compatibility targets; no security fixes come from those runtimes. The GUI
  and internal tools target .NET 11.
- The test suite runs on Windows, Linux and macOS. The WPF `XISOSharpTester`
  harness only runs on Windows (it builds everywhere).
- The per-file size field is 32-bit, so a single file cannot exceed ~4 GiB.
  Plain-ISO `split` defaults to `0xFF000000` (4 GiB - 16 MiB) so parts fit FATX;
  CISO/CCI keep `0xffbf6000` as their xdvdfs-compatible compression default.
- Sparse output is best-effort: NTFS/Unix mark pre-sized files sparse and skip
  zero chunks, but FAT/exFAT and file systems without sparse support fall back
  to dense allocation. The written bytes and image length are unchanged.

## Distribution

- Release bundles and the NuGet library are built by CI with an SBOM and build
  provenance. Authenticode signing, macOS notarization and NuGet author signing
  are implemented but disabled by default: enable them with the repository
  variables/secrets listed in [Building](building.md#distribution-artifacts).
  Unsigned builds remain the default and are fully supported.
- Shell completions and the `xisosharp(1)` man page ship in the docs tree
  (`docs/completions`, `docs/man`); the six RID archives keep their five-file
  layout and do not embed them.
- winget/Scoop/Homebrew manifests are generated from release assets. winget and
  Homebrew still require submission to their upstream repositories (or a local
  manifest/cask install); the checked-in Scoop bucket works directly.
- The container image contains the CLI only (no GUI, no .NET SDK).
- The CLI ships as the framework-dependent `XISOSharp.Cli` dotnet tool and as
  the GitHub release bundles. The bundles are framework-dependent (need the
  .NET 11 runtime); the self-contained single-file builds come from
  `publish-cli.ps1` / `publish-gui.ps1`.
