# What's New in 2.3.0 (unreleased)

_Status: post-2.2.1 `master` work; no tag or package has been published yet._

The post-2.2.1 line adds CLI reporting/batch coverage, direct conversion
pipelines (`XisoConverter`), per-operation logging completion, validation
policy checks and sidecar automation, STFS/GOD progress parity, GUI Explorer
and tool panels with an in-process conversion backend, XRD video-file metadata,
ZAR update filtering, compatibility aliases/CP1252 name mapping and the
read-only ISO9660 descriptor inspector.

This review pass also fixed the newly introduced and surrounding edge cases:
- XGD1 security-sector timestamps/range challenge matching and angled
  response wrapping across 0°; effective XGD3 angle guards.
- Name collision suffixes always fit the 42-character Xbox and 255-character
  host limits; host symlink copy-in uses the packed target length.
- Independent `VerifySectorGaps` validation and missing-output volume timestamp
  reporting; DAT `DOCTYPE` declarations ignored without resolving external
  DTDs/entities (custom entities still rejected); primary/supplementary ISO9660
  version warnings.
- Safe ZAR entry-name listing; `.zar` caller share propagation; non-seekable
  join output and non-seekable hash-stream validation.
- Split-set companion base names strip split markers; nested policy-only log
  scopes inherit the outer sink/suppression; converter `Log` reaches every
  stage.
- SS transform JSON is emitted only after a successful write (and conflicts
  `-y`/`-n`); stale split parts are replaced on overwrite; split-CCI
  `--skip-existing` detects missing trailing parts; STFS copy-out cleans up
  partial/temp files on cancellation.

See [docs/release-notes.md](docs/release-notes.md) for the full list.

## Verification

The full suite is **2603 passed / 5 skipped** on `net11.0` and **2495 passed
/ 5 skipped** on each of `net8.0`, `net9.0` and `net10.0`. Build, formatting,
InspectCode, docs/completion checks and package packs are clean.

# What's New in 2.2.1

_Release date: 2026-12-18._

XISOSharp 2.2.1 is a patch release with broad correctness fixes across the
library, CLI and GUI, plus a dependency refresh. There are no public API or
CLI flag additions.

## Highlights

- **Validation:** conversion validation now checks directory trees (including
  empty directories). With `Logger.MediaEnable` enabled (the default), an
  output `.xbe` that differs only by the deterministic media-enable patch is
  accepted for ISO/ZAR comparisons; disable it for strict byte comparison.
- **Skeleton Apply:** applies the same `.xbe` media-enable patch and requires
  a supplied `.hash` sidecar to cover every file.
- **Container and reader fixes:** TOC sentinel handling, sector-0 rewrite
  FILETIME, audit extent/tag checks, prepended-image trim math, CISO temp
  output/bounded Deflate/split overwrite, CCI gap validation, case-insensitive
  and dotted-base split part discovery, ZAR bounds/path guards, LZ4
  acceleration safety, and more.
- **CLI/GUI:** `-r` returns 1 when `.old` exists; split/join/file-hashes guard
  against clobbering inputs; GOD default names are sanitized; `--JSON` and
  misplaced-flag handling are consistent; ProcessRunner no longer hangs on
  inherited pipes; Xbox 360 XEX thumbnails and single-file screenshot paths
  work.
- **Build:** `net8.0`/`net9.0` keep the warning-free SourceLink 10.0.403 pin;
  `net10.0`/`net11.0` use 11.0.101. The NativeAOT smoke project pins
  `KnownILCompilerPack` 11.0.1 correctly for SDK 11.0.101. Package validation
  baseline moves to 2.2.0.

See [docs/release-notes.md](docs/release-notes.md) for the full list.

## Verification

The full suite is **2348 passed / 1 opt-in skip** on `net11.0` and **2270
passed / 1 opt-in skip** on each of `net8.0`, `net9.0` and `net10.0`. Build,
formatting, InspectCode and pack are clean.

# What's New in 2.2.0

_Release date: 2026-11-29._

XISOSharp 2.2.0 publishes the CLI as the **`XISOSharp.Cli` .NET tool**:

```bash
dotnet tool install --global XISOSharp.Cli
xisosharp -v
```

The tool is framework-dependent and targets `net8.0`, `net9.0`, `net10.0` and
`net11.0`. It carries the same version, README and icon as the library, and the
GitHub release bundles plus the self-contained `publish-cli.ps1` builds remain
available. The retired `XISOSharp.Tool` package ID is not reused.

## Fixes and packaging

- Restored the `net8.0`/`net9.0` SourceLink 10.0.403 pin after a later
  dependency bump reintroduced the `System.IO.Hashing` TFM warning; Release
  builds are warning-free again.
- CI now packs both NuGet packages, installs the packed CLI tool in a clean
  tool path, smoke-tests `xisosharp -v`, and publishes both on version tags.
- Package validation now compares against the published 2.1.1 baseline.

## Verification

The full suite is **2323 passed / 1 opt-in skip** on `net11.0` and **2245 passed
/ 1 opt-in skip** on each of `net8.0`, `net9.0` and `net10.0`. Build, formatting,
InspectCode and pack are clean.

# What's New in 2.1.1

_Release date: 2026-11-29._

XISOSharp 2.1.1 is a maintenance release. There are no public API or CLI
behavior changes; the 2.1.0 STFS-to-ISO conversion and the four-TFM
(`net8.0`/`net9.0`/`net10.0`/`net11.0`) compatibility matrix carry forward.

## Dependencies and builds

- `Avalonia` 12.2.0 for the desktop app, `Serilog` 4.4.1 for the
  CLI/GUI/Tester, and `Meziantou.Analyzer` 3.0.343.
- `net8.0`/`net9.0` keep `Microsoft.SourceLink.GitHub` 10.0.403;
  `net10.0`/`net11.0` use 11.0.100. SourceLink 11's `System.IO.Hashing` 11
  dependency warns on the older TFMs, so the pin keeps Release builds
  warning-free.
- CI actions updated (`actions/dependency-review-action` 5.0.1,
  `ossf/scorecard-action` 2.6.0), and the winget/Scoop/Homebrew manifests are
  refreshed from the published assets.
- Package validation now compares against the published 2.1.0 baseline.

## Verification

The full suite is **2323 passed / 1 opt-in skip** on `net11.0` and **2245 passed
/ 1 opt-in skip** on each of `net8.0`, `net9.0` and `net10.0`. Build, formatting,
InspectCode and package validation are clean.

# What's New in 2.1.0

_Release date: 2026-11-16._

XISOSharp 2.1.0 adds **STFS-to-ISO conversion**. A single-file XBLA/XBLIG
package (`.live`/`.xcp`, or even a package misnamed `.iso`) can now be turned
into a normal optimized XISO without an external extractor:

```bash
XISOSharp convert package.iso game.iso
```

`XisoReader.Rewrite(package, outputDirectory, out isoPath)` performs the same
conversion from code. The package file table is extracted to a temporary
directory and packed with `XisoWriter.CreateXiso`; the source package is only
read, and the result is a standard optimized XISO (extract-xiso tag, AVL tree,
`XisoReader.AuditXiso` clean). `skipSectors` is rejected because a package has
no disc-sector layout. The in-place `-r` rewrite and `split` still refuse a
package and now point at `convert`.

## Detection and diagnostics

- STFS packages are recognized **by content** (XContent header, STFS volume
  type and XBLA/XBLIG/Community Game content type), before the plain-ISO
  fallback, so a misnamed `.iso` is no longer treated as sector data.
  `XisoImageSource.TryDetect` reports the new `XisoImageFormat.Stfs`, and the
  sector-image APIs (`XisoImageSource.OpenRead`/`OpenBlockDevice`,
  `XisoImage.Open`, `XisoDiscInfo`, `XisoImageHash`, `compress`, `decompress`,
  redump verbs) refuse it with an actionable message instead of a bogus
  format error.
- Host-I/O diagnostics recognize the FAT32 4 GB per-file limit
  (`ERROR_FILE_TOO_LARGE` / `EFBIG`) and suggest an NTFS/exFAT destination or
  `split`; `CisoReader.DecompressToIso` wraps destination failures with the
  output path and that fix.
- Truncated reads keep the short read as the `ExtractFileException` inner
  `IOException` (`TruncatedCopyException`), so consumers can distinguish a torn
  input from an application defect. The drag-and-drop copy path now performs
  the same pre-check as unpack and never leaves a partial destination.
- Create/rewrite summaries report real totals: the per-directory write contexts
  now propagate their counts to the root, so the "N files totalling B bytes
  added" line (including the new STFS conversion) no longer prints zero.

## Build and packaging

- `Meziantou.Analyzer` 3.0.341 and `coverlet.collector` 10.1.1.
- `net8.0`/`net9.0` keep `Microsoft.SourceLink.GitHub` 10.0.403 (SourceLink 11
  pulls `System.IO.Hashing` 11, which warns on those TFMs); `net10.0`/`net11.0`
  use 11.0.100.
- Package validation now compares against the published 2.0.1 baseline.
- Documentation: CLI reference, library/API pages, known limitations,
  troubleshooting and the man page cover the conversion path.

## Verification

The full suite is **2323 passed / 1 opt-in skip** on `net11.0` and **2245 passed
/ 1 opt-in skip** on each of `net8.0`, `net9.0` and `net10.0`. Build, formatting,
InspectCode and package validation are clean. The converted corpus tree matches
the `Extract-STFS` 1.0.0 reference byte-for-byte.

# What's New in 2.0.1

_Release date: 2026-11-14._

XISOSharp 2.0.1 restores **.NET 8, .NET 9 and .NET 10 support** that was
accidentally dropped in 2.0.0. The package now ships four target frameworks:

- `net8.0`
- `net9.0`
- `net10.0`
- `net11.0`

The library, CLI, tests and fixture generator all multi-target those four TFMs
with C# 15. Consumers can stay on .NET 8/9/10 or move to .NET 11 without
changing packages.

## Bundles and CI

Release bundles continue to use the platform-native formats (Windows `.zip`,
Linux `.tar.gz`, macOS `.dmg`) and ship the net11.0 CLI executable. CI now
installs the .NET 8/9/10 runtimes alongside the pinned .NET 11 SDK so every
test host runs on Ubuntu, Windows and macOS.

## Verification

The full suite is **2317 passed / 1 opt-in skip** on `net11.0` and **2239 passed
/ 1 opt-in skip** on each of `net8.0`, `net9.0` and `net10.0`. Build, formatting,
InspectCode and package validation are clean.

# What's New in 2.0.0

_Release date: 2026-11-13._

> **Superseded by 2.0.1:** 2.0.0 shipped net11 only; 2.0.1 restores .NET 8/9/10.

XISOSharp 2.0 moves the entire toolchain to **.NET 11 and C# 15**. The library,
CLI, GUI, sample and test harnesses all target `net11.0`; the WPF Tester targets
`net11.0-windows`. Consumers that need .NET 8, .NET 9 or .NET 10 should stay on
the 1.9.x package line.

## Platform-native release bundles

The six release assets now use the native archive format for each platform:

- Windows: `release_<version>_win-x64.zip` / `win-arm64.zip`
- Linux: `release_<version>_linux-x64.tar.gz` / `linux-arm64.tar.gz`
- macOS: `release_<version>_MacOsX-x64.dmg` / `MacOsX-arm64.dmg`

The CLI/GUI update check, Homebrew generation and publish scripts follow the new
extensions. The release workflow builds macOS disk images on macOS, signs and
notarizes them when configured, and smoke-tests the Linux tarballs and macOS
images as well as the Windows zips.

## GUI and CLI fixes

- Drive-root selections work again: Avalonia returns a relative path URI for a
  root directory, and the GUI now resolves it through `TryGetLocalPath` instead
  of throwing from `Uri.LocalPath`.
- File, save and folder pickers plus drag/drop now share that safe conversion;
  non-local selections are treated as cancelled input.
- Update-cache timestamps parse with the invariant culture.
- The CLI keeps usage/validation refusals local-only, so a misplaced `-d` is a
  clear usage error rather than a filed bug report.

## Build and packaging

- `global.json` pins SDK 11.0.100; `Directory.Build.props` pins C# 15.
- Docker images use .NET 11, and the winget desktop-runtime dependency moves to
  .NET 11.
- Package validation now compares against 1.9.1 and records the intentional
  `net10.0` framework drop.
- Avalonia and the analyzer/test/packaging dependencies are refreshed.

## Verification

The full suite is **2317 passed / 1 opt-in skip** on `net11.0`. Build,
formatting, InspectCode and `dotnet pack` are clean.

# What's New in 1.9.1

_Release date: 2026-11-08._

XISOSharp 1.9.1 is a patch release for the 1.9 line. The library API, CLI
arguments, archive formats and `net8.0`/`net9.0`/`net10.0` targets are
unchanged. The release focuses on two areas: the GUI no longer treats a folder
that disappeared during picking as an internal error, and tag-driven releases
now publish reliably with hardened SBOM and container inputs.

## Folder picker failures are user input, not crashes

Avalonia's folder picker throws when the selected directory no longer exists
(for example, because it was deleted from inside the native dialog). XISOSharp
1.9.1 recognizes that case, reports it as a cancelled selection, and tells you
the path is not an existing folder so you can pick another folder or type the
path directly. It is no longer logged as an application error or filed as a bug
report.

Picker failure messages are now written through the UI thread. Previously, a
handled picker failure on a thread-pool continuation could itself throw
`InvalidOperationException` from `DataContext` access and produce a second,
misleading report.

## Release and container hardening

- Tag pushes create the GitHub release reliably, while `workflow_dispatch`
  rehearsals still skip publication when `dry_run=true`.
- The release SBOM tool is pinned to `Microsoft.Sbom.DotNetTool` 4.1.13.
- Docker SDK/runtime images are pinned by digest, and GHCR write permission is
  limited to the Docker build job.
- Winget, Scoop and Homebrew manifests are generated from GitHub REST API asset
  digests; the refreshed 1.9.0 manifests match the published release assets.

## Verification

The full suite is **2315 passed / 1 opt-in skip** on `net10.0` and **2239 passed
/ 1 opt-in skip** on `net8.0`/`net9.0`. Build, formatting and InspectCode are
clean.

# What's New in 1.9.0

_Release date: 2026-11-08._

XISOSharp 1.9.0 is the most advanced release of the library for managing Xbox
XISO/XDVDFS images. It combines the reviewed public-API cleanup with a
beyond-reference tooling pass, complete distribution packaging and a refreshed
documentation set. `net8.0`, `net9.0` and `net10.0` remain supported.

## Breaking change: StfsSharp compatibility facades removed

The 1.x facades over the standalone
[StfsSharp](https://www.nuget.org/packages/StfsSharp) package are gone. Use
`StfsSharp.GodHeader`, `StfsSharp.StfsHeader`, `StfsSharp.StfsPackage`,
`StfsSharp.GodVolume` and the `StfsSharp.Models` records directly. The removed
`XISOSharp` types are `GodHeader`, `StfsHeader`, `StfsPackage`, `GodBlockDevice`,
`GodTitleInfo`, `GodVolumeInfo`, `StfsEntry`, `StfsPackageInfo`,
`StfsPackageKind`, `StfsTitleInfo`, `StfsValidationIssue` and
`StfsValidationReport`.

`XisoChecksum.ComputeStfsChecksum`/`ComputeStfsChecksumHex` remain as direct
StfsSharp-backed helpers, and `XisoImageSource` still opens GOD/SVOD inputs
through an internal adapter. Package validation compares against 1.8.0; the
reviewed suppressions cover exactly these intentional facade removals.
Downstream consumers follow the hybrid split: SimpleXisoDrive uses `XISOSharp`
for mounting/XDVDFS and `StfsSharp` directly for GOD/SVOD resolution; XISO
Studio uses `XISOSharp` for reads, `StfsSharp` directly for GOD metadata and
`CCISharp` directly for CCI validation.

## Inspection and archival tools

- **Disc-layout inspector (`BRF-01`):** `disc-info` / `XisoDiscInfo.Read`
  reports XGD type/subtype and wave, video L0/L1 and game-partition byte/sector
  ranges, PFI presence and layer break, embedded or `sectors.txt`
  security-sector ranges, Redump-size matching and consistency warnings, with
  `--json`.
- **Skeleton overlay (`BRF-02`):** `apply-skeleton` / `XisoSkeleton.Apply`
  restores a `--petrify` skeleton from a source tree and verifies its `.hash`;
  Petrify → Apply reproduces the original image byte-for-byte. Skeleton creation
  preserves the system preamble and 0xFF file-tail padding.
- **Per-file hash sidecars (`BRF-05`):** `file-hashes` /
  `XisoReader.ComputeFileHashSidecar` generate SHA-1 (default), SHA-256 or MD5
  sidecars for ISO/split/CISO/CCI/GOD/STFS/ZAR; `verify-hashes` detects all
  three digest lengths and accepts the same containers.
- **Redump DAT verification (`BRF-09`):** `verify-dat` / `XisoDat.Verify` match
  whole images against a Redump-style XML DAT (`game/rom` size + MD5/SHA-1/CRC32)
  and report verified, ambiguous, not-in-DAT and missing entries, with `--json`.
- **Parallel collection verbs (`BRF-06`):** `--jobs 1..64` now also runs
  multi-image `checksum`, `hash`, `-V`/audit and `--batch`
  extract/list/tree/rewrite over images in parallel. Per-image output is
  captured and replayed in input order, JSON arrays stay ordered, and scoped
  logger counters keep each image's summary exact.

## Xbox 360 metadata and executables

- **Embedded `default.xex` metadata (`BRF-03`):** GOD headers and XBLA/XBLIG
  STFS packages merge XDBF/XSRC publisher, developer, genre, description and
  thumbnail presence into `title-info`/`TitleInfo`, in text and `--json`.
- **Thumbnail export (`BRF-04`):** `xex-image --type thumbnail` writes the XDBF
  `0x8000` PNG payload (image or loose `.xex` input).
- **Loose executables (`BRF-08`):** `--xex-info`, `--xbe-info` and
  `--xbe-image` accept a standalone `.xex`/`.xbe` with the same parser and JSON
  shape as the image-plus-path form.
- **ZAR level (`BRF-07`):** `--zar-level 1..22` for `--zar`, `--compress` and
  `convert --format zar`; level 6 remains byte-identical.

## Name, link and determinism policy

- **Create-time link policy (`BRF-12`):** `--symlink-mode follow|skip|reject`
  for `-c`, `--pack`, `build-image` and `apply-skeleton`. Cyclic directory links
  always terminate.
- **Actionable host-I/O diagnostics (`BRF-13`):** `HostIoDiagnostics` names the
  path, operation and likely fix for permission-denied, long-path, sharing,
  existing-destination, illegal-name and full-disk failures.
- **Xbox filename rules (`BRF-10`):** `XisoNameRules` exposes the 42-character
  component limit and Latin-1 contract. `--strict-names` fails before writing;
  the default warns. `+`, `!`, spaces and Latin-1 names round-trip.
- **Deterministic packing (`BRF-11`):** `--deterministic` is an alias for
  `--file-time 0` and is accepted for create, `--pack`, rewrite and
  `build-image`; repeated packs are byte-identical. A deterministic rewrite
  overload writes FILETIME 0 instead of preserving the source timestamp.

## Distribution and docs

- **Package managers:** generated winget, Scoop and Homebrew manifests under
  `packaging/`; the repository root is also a Scoop bucket
  (`bucket/xisosharp.json`), refreshed by
  `scripts/update-packaging.ps1 -Version <version>`.
- **Shell completions and man page:** PowerShell, bash, zsh and fish
  completions in `docs/completions/`, and `xisosharp(1)` in `docs/man/`; CI
  checks that every CLI flag is completable.
- **Container image:** `Dockerfile` builds a framework-dependent CLI image;
  `ghcr.io/purelogiccode/xisosharp:<version>` is published on tag pushes.
- **Optional signing:** NuGet author signing, Windows Authenticode and macOS
  codesign/notarization run when the repository secrets exist; unsigned builds
  remain the default.
- **Docs:** the DocFX API reference is generated from the library XML docs, and
  the Docsify site, GitHub Wiki, release notes and every README are refreshed.
- **Tests:** 2312 passed / 1 opt-in skip on `net10.0` and 2239 passed / 1
  opt-in skip on `net8.0`/`net9.0`.

# What's New in 1.8.0

_Release date: 2026-11-07._

XISOSharp 1.8.0 is the hardening release: custom source filesystems, per-call
logging, sparse pre-sized outputs, deterministic property coverage, benchmark
comparisons, a public synthetic corpus and a new Xbox 360 GUI tab. No read/write
behavior changed and no public API was removed; the package validates against
1.7.0.

## CCISharp 1.1

XISOSharp now integrates **CCISharp 1.1**:

- CCI levels `10..12` select the managed LZ4-HC encoder (level 12 is the
  highest effort); levels `0..9` keep the existing fast encoder and output.
- Single-file `compress --format cci --jobs 1..64` compresses sectors on a
  bounded worker pool with byte-identical output.
- CCI readers accept multi-digit parts (`game.10.cci`) when the contiguous set
  starts at `game.1.cci`; the writer keeps the `.1.cci` … `.9.cci` layout.
- `XisoCci.CompressToCci` gains a `jobs` overload. Existing code and read verbs
  are unchanged.

## Library

- **Pack from any source store.** `ISourceFilesystem` is the read-side
  counterpart to `IFilesystem`; `MemoryFilesystem` implements both. New
  `XisoWriter.CreateXiso`/`PackFromDirectory` overloads pack a custom store
  without host source paths and produce a byte-identical image.
- **Per-call logging.** `IXisoLogger`, `XisoLogOptions` and `XisoLogScope` route
  one operation's output to an isolated sink (also via `UnpackOptions.Log`).
  Concurrent operations no longer have to share the static `Logger` writers.
- **Sparse outputs.** Pre-sized writer/extraction outputs use sparse files on
  NTFS and Unix; CISO/CCI decompression and ZAR extraction skip all-zero
  chunks. Dense behavior remains the fallback.
- **Property-style tests.** Seeded round-trip coverage for pack/extract,
  split/join, CISO, CCI and ISO/ZAR at boundary sizes (empty, one byte, sector,
  sector+1, compression threshold).
- **Benchmarks.** Extract, CCI compress/decompress and a 64 MiB random-read case
  join the end-to-end suite; [Benchmarks](docs/benchmarks.md) records the
  in-process and CLI-comparison numbers with a reproducible script.
- **Support policy.** `net10.0` is the primary target; `net8.0`/`net9.0`
  remain supported compatibility targets in 2.x.

## Xbox 360 GUI

- New **Xbox 360** tab: open GOD/SVOD headers or `.data` folders,
  XBLA/XBLIG STFS packages and images; list, tree, extract, unpack and audit
  (`-V`) with the same CLI verbs as the command line.
- **Title panel** parses `title-info --json` for XBE/XEX/GOD/STFS.
- **XBE preview** renders the logo, `$$XTIMAGE` title and `$$XSIMAGE` save
  asset, with a clean message when an asset is absent or unsupported.
- Drag/drop routes GOD/STFS inputs to the new tab.
- Extraction and CISO/CCI compression expose `--jobs 1..64`; CCI levels
  `10..12` (LZ4-HC) are selectable.

## Docs and test infrastructure

- The DocFX API reference is live and CI now fails on broken local documentation
  links.
- `XISOSharp.TestDataGenerator --corpus` generates the public synthetic corpus
  (XISO, split ISO, CISO, CCI, ZAR, GOD/SVOD, XBLA/XBLIG STFS, XBE/XEX and corrupt
  variants) with a SHA-256 manifest; tests and BattleTests consume it.
- Package validation baseline moved to 1.7.0; the 1.4.4-era suppressions were
  retired.

# What's New in 1.7.0

_Release date: 2026-11-07._

XISOSharp 1.7.0 extracts the GOD/SVOD and single-file XBLA/XBLIG STFS readers
into the standalone MIT package
[`StfsSharp`](https://www.nuget.org/packages/StfsSharp) 1.0.0. The existing
XISOSharp API is preserved through thin facades, so `title-info`, `list`,
`extract`, `checksum` and `-V` output is unchanged.

- **StfsSharp dependency**: `XISOSharp` now references `StfsSharp` 1.0.0 from
  NuGet. `GodHeader`, `StfsHeader`, `StfsPackage` and `GodBlockDevice` map the
  StfsSharp models/readers to the existing public records and interfaces.
- **Standalone readers**: `StfsSharp.GodVolume`/`GodVolumeStream` expose a GOD
  container as a seekable read-only stream; `StfsSharp.StfsPackage` adds
  `ReadFileChunks`, extraction progress and warning channels.
- **Facade removal plan**: the XISOSharp facades stay through 1.x and are
  removed in 1.9.0, after which consumers use `StfsSharp` directly.
- **Tests**: the moved unit tests now run in the StfsSharp repository; XISOSharp
  keeps integration tests, including facade parity checks. The XISOSharp suite
  is **2101 passed / 1 opt-in skip** on net8.0/net9.0 and **2165 passed / 1
  opt-in skip** on net10.0.
- **Verification**: InspectCode 0 warnings, `dotnet format` clean, package
  validation green, and the real XBLA/XBLIG/GOD corpus opens and validates
  through both the StfsSharp API and the XISOSharp CLI.

# What's New in 1.6.0

_Release date: 2026-11-06._

XISOSharp 1.6.0 is the Phase 10 Tier A release (A1-A5), plus the first slice
of Tier B: read-only GOD/SVOD sector input and XBLA/XBLIG STFS package
listing/extraction. Full suite green: **2098 passed / 1 opt-in skip on
net8.0/net9.0** and **2162 passed / 1 opt-in skip on net10.0**.

- **Concurrent creation and extraction**: `XisoWriter.CreateXiso`/`PackFromDirectory`
  use absolute source paths and per-operation progress state, so concurrent
  creates run independently and never change the process working directory. A
  caller-supplied `inRoot` without host paths is resolved once against the
  caller's CWD. `XisoReader.Extract`/`UnpackImage` extract through a rooted
  `LocalFilesystem` instead of `Directory.SetCurrentDirectory`, so concurrent
  extracts are independent too; `UnpackImage(..., IFilesystem)` still accepts any
  custom destination.
- **Xbox 360 title metadata**: `title-info` and `--xex-info` read the plaintext
  XDBF/XSTR/XSRC resources from `default.xex` and report the title name,
  publisher, developer, genre, description, thumbnail presence and XEX header
  fields (`XexTitleInfo`, `GetXexTitleInfo`). `GetTitleInfo` resolves
  `default.xbe` → `default.xex` → `default_mp.xbe`, and `TitleInfo` now exposes
  `Kind` (`Xbe`/`Xex`) and `Xex`.
- **XBE image assets**: `XbeAssets` and `--xbe-image` extract the Microsoft
  logo, `$$XTIMAGE` title image and `$$XSIMAGE` save image as PNG or DDS.
  DXT1/3/5, BGR24/BGRA32 and XPR0 payloads are decoded with a BCL-only PNG
  writer; `XbeInfo` reports `HasLogoBitmap`/`HasTitleImage`/`HasSaveImage`.
- **GOD read-only input**: `GodBlockDevice` maps a GOD/SVOD header and its
  `DataNNNN` fragments into the sector view, so list/tree/extract/checksum/
  hash/validate/sector-layout/ranges accept a GOD container. `decompress`
  writes a plain ISO and `convert` accepts GOD → ISO/CCI/CISO; in-place
  repair/copy-in/set-filetime/rewrite and split refuse GOD with a
  "decompress first" message.
- **GOD title metadata**: `title-info` reads a GOD header or its `.data`
  folder and reports title name, title ID, disc number and disc count without
  mounting the container (`GodHeader`/`GodTitleInfo`).
- **XBLA/XBLIG header metadata**: `StfsHeader`/`StfsTitleInfo` read the same
  fields from single-file XBLA/XBLIG STFS packages, which have no `.data`
  folder.
- **XBLA/XBLIG package contents**: `StfsPackage` reads the STFS file table and
  file data behind the hash tables, so `-l`, `-t`, `-x`, `--unpack`, `checksum`
  and `-l/--json` accept an XBLA/XBLIG package directly. `XisoChecksum.ComputeStfsChecksum`
  uses the same sorted-path SHA3-256 tree hash as ISO and ZAR. STFS writing
  stays out of scope.
- **STFS hash-tree validation**: `StfsPackage.Validate` checks every data
  block against its SHA-1 hash entry, walks each file's block chain, verifies
  the level-0/1/2 hash tables, the top hash and the header hash, and returns a
  `StfsValidationReport`. `-V`/audit now accepts an XBLA/XBLIG package and
  reports `Files checked` / `Blocks checked` / `Hash tables` / `Result`.
- **FATX-safe split default**: plain-ISO splits now default to
  `Constants.FatxMaxFileSize` (`0xFF000000`, 4 GiB − 16 MiB); an explicit
  larger `--size` warns.
- **Parallel CISO compression**: `compress`/`cso --jobs 1..64` (and
  `CisoWriter.CompressToCso(..., jobs: n)` / `CompressStream(..., jobs: n)`)
  compresses sectors on a bounded worker pool. Batches are compressed in
  parallel and written in sector order, so the output is byte-identical to the
  sequential writer and progress stays ordered. CCI compression remains
  single-threaded (CCISharp 1.1 work).
- **Parallel extraction**: `-x`/`--unpack --jobs 1..64` (and
  `UnpackOptions.MaxDegreeOfParallelism`) queues independent files during the
  tree walk and copies them on a bounded pool. Output is byte-identical,
  `FileAdded` progress and completion logs stay in traversal order, and
  `--skip-existing`/`--continue-on-error` keep working. Plain ISOs are read
  positionally; CISO/CCI/GOD/split and in-memory sources serialize reads, and
  destination filesystem calls are serialized so non-thread-safe stores stay
  correct.
- **Safe-extract name policy**: `ExtractNamePolicy` (`Reject` default,
  `Sanitize`, `Skip`) and `UnpackOptions.NamePolicy`, plus
  `StfsPackage.ExtractTo`/`XisoZarchive.ExtractZar` overloads. `Sanitize`
  replaces unsafe characters with `_` and adds `~N` on collisions; `Skip` omits
  the entry (and a skipped directory's subtree). The CLI exposes
  `--name-policy reject|sanitize|skip` on `-x`/`--unpack`.
- **`--delete-source`**: batch `compress`/`decompress`/`convert`/`split` can
  delete each source after a successful conversion (requires `-y`; split sets
  delete every part; the summary reports the count).

# What's New in 1.5.0

XISOSharp 1.5.0 is the first public release since 1.4.4 and merges the
1.5.0 development work (CCI, split ISO, ZAR input, traversal hardening, batch
conversion, JSON, preallocation and explicit layout packing) with the Phase 9
"world-class library" work.

## World-class library (Phase 9)

- **`XisoImage`**: disposable, open-once facade over ISO/split ISO/CISO/CCI with
  `List`, `ListFlat`, `ReadFile`, `OpenReadStream`, `Extract`, `Validate`,
  `GetTitleInfo`, `ComputeImageHash` and async wrappers.
- **Full-image hashes**: `XisoImageHash.Compute` streams CRC32, MD5, SHA-1,
  SHA-256 and SHA3-256 in one pass; the CLI exposes `hash <image>`.
- **`verify-hashes`**: verify a `--petrify`/XboxKit `.hash` sidecar for ISO,
  CISO, CCI, split ISO and ZAR.
- **`title-info`**: find the root `default.xbe` and report title name, ID,
  region, disc and version.
- **Hardening**: Windows long-path manifests, reserved device-name
  rejection/sanitization, ZAR extraction byte/entry caps, and CISO
  alignment/index validation (the new mutation fuzzer found an
  `OverflowException` on a corrupt index).
- **Quality**: 3-OS tests, formatting gate, AOT publish smoke, mutation fuzzing,
  75% line / 60% branch coverage floors, package validation against 1.4.4.
- **Packaging**: SBOM + build provenance, community files and a console sample;
  the CLI ships as GitHub release bundles.

## Layout packing (Phase 8)

XISOSharp can now **pack to an explicit sector layout**.
Take the JSON from `--sector-layout --json` (or write a compact `path=sector`
text spec), and `-c`, `--pack <dir>` or `build-image` will place matching files
and directory tables at exactly those sectors while allocating the rest
first-fit around them. A round-trip of an unchanged tree is byte-identical.

The Phase 4 TOC hardening follow-up also lands here: the audit, sector-range,
repair, salvage and ZAR walks use the same explicit in-order table traversal as
extract/list/rewrite, so `MaxTocDepth` bounds real subdirectory nesting only.
The raw-sector redump modes now refuse container inputs up front, the GUI ZAR
tab converts a `.zar` back to a plain ISO, ZAR extraction is depth-bounded and
pre-sized, and CISO compression reads split/container sources directly.

Targets remain `net8.0` / `net9.0` / `net10.0`. Full suite green on all three:
**1979 passed / 1 opt-in skip (1980) on net8.0/net9.0** and **2043 passed / 1
opt-in skip (2044) on net10.0**.

## Highlights

- **`XisoLayoutSpec`**: parse the `--sector-layout --json` payload or a compact
  `path=sector` text file (`#`/`;` comments, `0x` hex, optional `total-sectors=N`).
- **Fixed-extent packing**: matching files/tables land at their requested sectors;
  unlisted entries are allocated first-fit from `0x108` around the fixed extents.
- **Layout fidelity**: `TotalSectors` is preserved; `prependSectors` keeps layout
  sectors partition-relative; an unchanged tree repacks byte-for-byte.
- **Fail-fast validation**: overlaps, reserved system-area extents (`[0, 33)`),
  out-of-range extents and too-small extents throw `InvalidDataException` before
  anything is written. JSON extra entries are reserved; text extra entries are
  rejected as typos.
- **All create paths**: `CreateXiso`, `CreateXisoAsync`, `PackFromDirectory`,
  `PackFromDirectoryAsync`, `RemapFilesystem.BuildImage`, and the CLI's `-c`,
  `--pack <dir>` and `build-image`.
- **Every table walker hardened**: a 4,096-entry left-skewed table audits, maps,
  repairs, salvages and packs to ZAR instead of failing at `MaxTocDepth`.
- **ZAR validation**: `validate game.zar game.iso` (and the reverse) compares the
  archive's name tree with the image, with `--validate-checksums` hashing each
  entry through `XisoZarchive.ComputeFileHash` without extracting. `.zar` on a
  sector-only verb is now a clean error instead of a stack trace.
- **ZAR extraction hardening**: the extract walk is bounded by `MaxTocDepth`
  like list/checksum, each destination is pre-sized from the name tree and
  copied exactly (a truncated entry fails instead of silently producing a short
  file), and a failed or canceled entry no longer leaves a partial file behind.
- **Direct container compression**: `CisoWriter.CompressToCso` reads split ISO
  and CISO/CCI inputs through the seekable decompressed view instead of writing
  a joined temporary ISO first; the split-output guard checks every source part,
  not just the entry path.
- **GUI ZAR round-trip**: the ZAR tab detects a `.zar` source and converts it
  back to a plain ISO through the CLI's `convert` verb; packing an image keeps
  the overwrite/skip/auto-rename policies.
- **Redump modes refuse containers**: `--video`, `--random`, `--seed`, `--wipe`,
  `--trim`, `--petrify`, `--update` and `--zar` now reject `.cso`/`.cci`, split
  ISO and `.zar` inputs with a "decompress/convert/join first" message instead
  of parsing container bytes as an XISO.
- **CCI part naming**: a split CCI opened through `.2.cci` … `.9.cci` now names
  outputs after the game (`game/`, `game.iso`) and recompresses to `game.cci`
  instead of the numbered part; plain ISO/CISO sets still strip only `.1`.
- **Quieter bug reports**: expected overwrite refusals (`-n`, redirected stdin)
  stay in the local log and no longer file bug reports.

## CLI

```bash
# Capture a layout, then repack at it
XISOSharp --sector-layout --json game.iso > game.layout.json
XISOSharp -c ./game_files game.iso --layout game.layout.json

# Compact text form
cat > layout.txt <<'EOF'
total-sectors=512
/readme.txt=400
/sub/game.bin=0x190
EOF
XISOSharp --pack ./game_files game.iso --layout layout.txt

# build-image remapping also honours a layout
XISOSharp build-image -m "**:{0}" ./src out.iso --layout layout.txt

# Validate an ISO → ZAR (or ZAR → ISO) conversion without extracting
XISOSharp validate --validate-checksums game.zar game.iso
```

- `--layout` is create-only: it is rejected with rewrite/extract/list modes and
  with `--pack <iso>` (a rewrite has no host files to place).
- Flags still precede positional arguments.

## Library

- `XisoLayoutSpec.FromSectorLayout(SectorLayout)`, `.Load(path)`, `.Parse(text)`,
  `.ParseJson(json)`, `.ParseText(text)`.
- `XisoWriter.CreateXiso`/`PackFromDirectory`/`...Async` and
  `RemapFilesystem.BuildImage` accept `XisoLayoutSpec? layout = null`.
- `LayoutPlanner` (internal) validates and seeds `SectorAllocator`; no public API
  break for existing callers (all new parameters are optional).

## Tests

New `LayoutPackingTests` (41) covers JSON/text parsing, byte-identical JSON
round-trips, fixed/first-fit placement, reserved JSON extents, total-sector
preservation, prepended partitions, case-insensitive paths, empty entries,
`build-image`, and CLI `-c`/`--pack`/`build-image` with usage errors. Seven new
`SectorAllocatorTests.SeedUsedRanges` cases cover the one-pass bulk seeding used
by large layouts. Five new `PathologicalTocTests` prove the 4,096-entry left
spine audits/maps, repairs its deepest entry, salvages and packs to ZAR. Ten new
`ZarValidateTests` cover ZAR↔ISO/CCI tree and checksum validation, per-entry
`ComputeFileHash`, CLI `validate --json`/`--validate-report`, and the clean
sector-only rejection for `.zar` inputs. Eleven `RedumpInputGuardTests` prove
every redump mode refuses container inputs while a plain ISO still runs;
`CliCommandsTests.Convert`, `MainViewModelTests` and the GUI self-test cover the
ZAR→ISO direction/argv, and `OverwritePromptExtraTests` asserts expected
refusals carry `NoBugReport`. Seven `XisoImageSourceTests` suffix cases plus
`CciAutoDetectTests.SecondCciPart_NamesOutputsAfterGameStem` and
`XisoRepairerRefusalTests.Salvage_DefaultOutputPath_Naming` cover numbered CCI
part naming for extraction, rewrite, recompress and salvage. One new
`ZarInputTests` case rejects a 65-level tree in both list and extract, and one
new `CisoTests` case recompresses a CISO through the direct decompressed view.
Net8/net9: **1979 passed / 1 skipped (1980)**; net10:
**2043 passed / 1 skipped (2044)**.

---

# What's New in 1.5.0 (since 1.4.5)

XISOSharp now speaks **JSON** on every read-only verb, and extraction/creation
sizes destinations before writing them. `--json` gives scripts a stable,
source-generated schema (`schemaVersion: 1`) while human logs move to stderr;
`-v`/`--version` reports the full component/runtime/commit stack. The new
preallocation and sequential-scan path keeps large extractions from growing
files sector by sector, and the writer sizes the image once the layout is
known.

Targets remain `net8.0` / `net9.0` / `net10.0`. Full suite green on all three:
**1860 passed / 1 opt-in skip (1861) on net8.0/net9.0** and **1922 passed / 1
opt-in skip (1923) on net10.0**.

## Highlights

- **`--json` for read-only verbs**: `-i`, `-l`, `-t`, `checksum`,
  `--sector-layout`, `--ranges`, `--filetime`, `--xex-info`, `--xbe-info`,
  `validate`, and `-v`/`--version`.
- **Clean stdout/stderr split**: JSON owns stdout; banners, progress, warnings
  and errors go to stderr (`Logger.RouteInfoToError`).
- **Stable schema**: `{ "schemaVersion": 1, "command": "...", ... }`; list/tree
  use an `images` array so multi-image runs stay one document; checksum uses a
  `checksums` array.
- **Trim/AOT-safe serialization**: source-generated `JsonOutputContext`, no
  reflection fallback.
- **Preallocation**: `IFilesystem.CreateFile(path, expectedLength)`, disk
  `SetLength` before writes, in-memory capacity reservation, writer output
  sized once from the computed layout.
- **Sequential I/O**: `FileOptions.SequentialScan` on plain-ISO sources and
  extraction/writer destinations.
- **Version enrichment**: XISOSharp, CCISharp, ZArchiveSharp, runtime, OS,
  architecture and MinVer commit (`-v`, `--version`, `-v --json`).

## CLI

```bash
XISOSharp -i --json game.iso
XISOSharp -l --json game.iso | ConvertFrom-Json
XISOSharp -t --json game.iso
XISOSharp checksum --json game.iso game.cci
XISOSharp --sector-layout --json game.iso
XISOSharp --ranges --json game.iso
XISOSharp --filetime --json game.iso
XISOSharp validate --json game.iso rewritten.iso
XISOSharp -v --json
```

- Flags still precede positional arguments (`-i --json game.iso`, not
  `-i game.iso --json`).
- `--json` is rejected for mutating modes (extract, rewrite, create,
  compress/decompress, redump) with a clear error.
- `-v` keeps its historical first line for scripts, then prints the component
  details.

## Library

- `IFilesystem.CreateFile(string path, long? expectedLength)` - additive default
  member; `LocalFilesystem` and `MemoryFilesystem` override it.
- `Logger.RouteInfoToError` - route informational output to `Logger.Error`.
- `GetVolumeInfo`/`ListDirectory`/`GetSectorLayout` overloads accepting
  `skipSectors` for explicit Redump/XGD partition offsets.
- `XisoRanges.GetXisoRanges`/`GetFileEntries` `Stream` overloads + container-aware
  `string` overloads (split ISO/CISO/CCI).
- `XisoReader.ExtractFile`/`CopyOutFile` and `XisoWriter` pre-size known-length
  destinations; plain-ISO opens use `SequentialScan`.

## Tests

New `CliJsonTests` (12) and `PreallocationTests` (5), plus `--xbe-info`/
`--xex-info` JSON cases; `CliHelpFlagTests` now covers the enriched version
banner. Net8/net9: **1860 passed / 1 skipped (1861)**; net10: **1922 passed /
1 skipped (1923)**.

---

# What's New in 1.4.5 (since 1.4.4)

XISOSharp now reads **CCI/CCIM** images, **split plain-ISO** sets, and
**ZArchive** (`.zar`) inputs, all through one unified image-source layer.
`compress` can write CCI (`--format cci`), `decompress` auto-detects CISO vs
CCI, and a new `convert` verb bridges ZAR and ISO. The container verbs also
accept `--batch`, so whole folders convert in one command. CCI support comes
from the standalone MIT [CCISharp](https://github.com/purelogiccode/CCISharp)
1.0.0 package (pure managed, no native code).

Targets remain `net8.0` / `net9.0` / `net10.0`. Full suite green on all three:
**1841 passed / 1 opt-in skip (1842) on net8.0/net9.0** and **1903 passed / 1
opt-in skip (1904) on net10.0**.

## Highlights

- **CCI/CCIM read + write**: single `game.cci` and split `game.1.cci` …
  `game.9.cci` sets; random access, extraction, validation and recompression.
- **Split ISO input**: `game.1.iso` … is read as one concatenated, seekable
  image. A missing middle part is a clear error, never silent truncation.
- **ZArchive input**: `-l`, `-t`, `-x`, `--unpack`, `checksum` and `convert`
  work directly on `.zar`; the tree checksum matches the equivalent ISO.
- **One detection table**: `XisoImageSource` replaces scattered `.cso` checks
  and resolves renamed containers by `CISO`/`CCIM` magic.
- **Format-aware CLI/GUI**: `compress --format cso|cci`, `cci`/`uncci`
  aliases, CCI-level/split flags, a GUI Format selector, and `.cci` filters.
- **Pathological TOC hardening**: the directory walk uses an explicit in-order
  stack, so a 4,096-entry left-skewed table lists/extracts/rewrites instead of
  hitting the depth cap or overflowing the stack.
- **Batch conversion**: `compress`, `decompress`, `convert` and `split` accept
  `--batch`/`--batch-recursive`, `--skip-existing`, `--continue-on-error`,
  `--jobs 1..64` and `--output-name` templates (`{name}`, `{ext}`, `{format}`).

## Library

- `XisoImageSource` / `XisoImageFormat` / `XisoImageSourceInfo` -
  `TryDetect`, `OpenRead`, `OpenBlockDevice`, `StripImageSuffix`.
- `XisoCci` - `CompressToCci`, `DecompressToIso`, default-path helpers.
- `CciBlockDevice` - `IBlockDevice` over CCISharp's random-access reader.
- `SplitIsoFile` / `SplitIsoStream` - split ISO discovery and concatenation.
- `XisoZarchive.ListZar` / `ExtractZar` / `ConvertZarToIso`.
- `XisoChecksum.ComputeZarChecksum` / `ComputeZarChecksumHex`.
- `StreamBlockDevice` - any seekable stream as an `IBlockDevice`.
- `XisoReader.OpenImageStream` and `XisoChecksum` now use the factory, so every
  reader verb sees the decompressed/concatenated view.
- `Repair`, `CopyIntoImage` and `SetFileTime` refuse CISO/CCI in place with a
  clear "decompress first" message (even for a missing or corrupt container).
- `CisoWriter.CompressToCso` and `XisoCci.CompressToCci` accept split ISO,
  CISO and CCI sources by materializing a temporary ISO first.
- `TraverseXiso` uses an explicit in-order stack (`Constants.MaxTocStackFrames`);
  `MaxTocDepth` now bounds subdirectory nesting only.
- Runtime dependencies: `ZArchiveSharp` 1.4.0 and `CCISharp` 1.0.0.

## CLI

```bash
XISOSharp compress --format cci game.iso game.cci --cci-level 9 --cci-split 0
XISOSharp cci game.iso game.cci --cci-split 0
XISOSharp decompress game.1.cci game.iso
XISOSharp uncci game.cci game.iso
XISOSharp convert game.zar game.iso
XISOSharp -l game.zar
XISOSharp checksum game.zar
XISOSharp compress --batch ./isos --format cci --cci-split 0 -y
XISOSharp decompress --batch ./compressed --skip-existing -y
XISOSharp convert --batch ./isos --format zar -y
XISOSharp split --batch ./isos --size half -y
```

- `--format cso|cci` (default `cso`), `--cci-level 0..9`, `--cci-split bytes`.
- `-l`/`--level` and `--split` stay format-neutral; `--ciso-*` is rejected for
  CCI output and `--cci-*` for CISO output.
- `decompress` detects CISO vs CCI by extension and magic.
- `convert` supports `.zar -> .iso` and `.iso -> .zar`, and
  `convert --batch --format iso|zar` converts a whole directory.
- `--batch` on `compress`/`decompress`/`convert`/`split` scans the verb's own
  inputs, collapses split sets to their first part, refuses duplicate outputs
  and input clobbers before writing, and removes partial outputs on failure.

## GUI

- Compress tab has a **Format** selector (CISO/CCI); the save dialog and split
  placeholder follow the selection.
- Picker filters and drag-and-drop include `.cci`/`.1.cci` and `.zar`.
- A dropped `.zar` opens the Extract tab (list/extract/checksum); compressed
  images route to Decompress.
- Decompress collision guards use CCI-aware default output naming.

## Tests

New suites: `XisoImageSourceTests`, `CciAutoDetectTests`,
`SplitIsoAutoDetectTests`, `CliCciTests`, `ZarInputTests`,
`PathologicalTocTests` and `CliBatchConvertTests`. They cover the detection
table, CCI round-trips, split recompression, ZAR conversion/checksum, CLI
aliases, format-specific flag contracts, pathological left/right/alternating TOC
chains, and batch conversion with naming templates, resume, continue-on-error
and parallel jobs.
