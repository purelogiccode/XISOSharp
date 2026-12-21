# Project History

This page records completed releases, the implemented baseline, the reference
oracles, the 2026-11-07 upstream issue/PR scan and the edit/progress log. It
preserves the completed-work sections from the retired missing-feature plan
(`PlanToEnhance.md`).

- [Release history](#release-history)
- [Implemented baseline](#implemented-baseline)
- [Distribution and cross-repo status](#distribution-and-cross-repo-status)
- [Reference oracles](#reference-oracles)
- [Upstream issue/PR scan (2026-11-07)](#upstream-issuepr-scan-2026-11-07)
- [Progress log](#progress-log)
- [Historical handoff (2026-11-07)](#historical-handoff-2026-11-07)

## Release history

| Version | Date | Highlights |
|---|---|---|
| `1.5.0` | 2026-11-01 | Last release before the current plan; the CLI `dotnet tool` was retired and distribution moved to RID bundles. |
| `1.6.0` | 2026-11-06 | XDBF/XSRC 360 metadata, XBE logo/title/save images, FATX split cap, `--delete-source`, GOD/STFS title naming, read-only GOD input, XBLA/XBLIG STFS listing/extraction/validation, parallel CISO compression and extraction, safe-extract policy and CWD-free reader/writer. |
| `StfsSharp 1.0.0` | 2026-11-07 | Standalone read-only GOD/SVOD and STFS package readers; XISOSharp consumes the NuGet package through temporary facades. |
| `1.7.0` | 2026-11-07 | `StfsSharp` extraction; unchanged XISOSharp public API; moved readers, tests, fixtures, fuzzer and benchmarks. |
| `CCISharp 1.1.0` | 2026-11-07 | LZ4-HC levels 10..12, parallel CCI compression, multi-digit split discovery, `CCISharp.Cli`, fuzz and benchmarks. |
| `1.8.0` | 2026-11-07 | LIB-01…08 (source filesystems, per-call logging, sparse outputs, property tests, benchmarks, support policy, validation baseline), DOC-01…03 (DocFX link gate, public corpus, docs refresh) and GUI-01…05 (Xbox 360 GUI). |
| `1.8.x` distribution | 2026-11-07 | DST-03/04/05: winget/Scoop/Homebrew manifests, shell completions + `xisosharp(1)`, GHCR container image. DST-01/02 signing pipelines implemented behind repository secrets. |
| `1.9.0` | 2026-11-08 | `FAC-01` facade removal plus the feature pass (`BRF-01`…`BRF-13`) and distribution track (`DST-01`…`DST-05`): disc/DAT/hash sidecars, skeleton overlay, parallel collection verbs, symlink/name/determinism policies, Xbox 360 metadata, package manifests, completions, man page, container image and docs refresh. Downstream consumers moved to direct `CCISharp`/`StfsSharp` references (`XRP-04`). |
| `1.9.1` | 2026-11-08 | Patch release: GUI folder-picker failure handling and UI-thread-safe picker logging; tag-release, SBOM and Docker hardening; package manifests refreshed from the GitHub API digests. No public-API changes. |
| `2.0.0` | 2026-11-13 | Major release: .NET 11/C# 15 retarget; platform-native bundles (Windows `.zip`, Linux `.tar.gz`, macOS `.dmg`); drive-root picker fix; Docker, updater and packaging updates. Accidentally shipped net11-only and was superseded by 2.0.1. |
| `2.0.1` | 2026-11-14 | Patch release: restores `net8.0`/`net9.0`/`net10.0` package, CLI, test and fixture-generator targets alongside `net11.0`; CI installs the runtime matrix for all four test hosts. |
| `2.1.0` | 2026-11-16 | Minor release: XBLA/XBLIG STFS packages convert to optimized ISOs through `convert`/`XisoReader.Rewrite` (extract + repack); content-based STFS detection (`XisoImageFormat.Stfs`, misnamed `.iso` included); FAT32 file-too-large and truncated-read diagnostics; package baseline moves to 2.0.1. |
| `2.1.1` | 2026-11-29 | Patch release: Avalonia 12.2.0, Serilog 4.4.1 and Meziantou.Analyzer 3.0.343; SourceLink 10.0.403 retained on `net8.0`/`net9.0` for warning-free Release builds; GitHub Actions and 2.1.0 package manifests refreshed; package validation baseline moves to 2.1.0. No public API or CLI behavior changes. |
| `2.2.0` | 2026-11-29 | Minor release: the CLI is published as the `XISOSharp.Cli` .NET tool (`xisosharp`) alongside the release bundles; CI packs, smoke-tests and publishes both NuGet packages; SourceLink pin restored after a regression; package validation baseline moves to 2.1.1. |
| `2.2.1` | 2026-12-18 | Patch release: broad correctness hardening across validation (directory trees + media-enable checksum acceptance), skeleton Apply, reader/writer/container edge cases, CLI/GUI guards and ProcessRunner; dependency refresh and SourceLink pin restored; package validation baseline moves to 2.2.0. |
| `2.3.0` | 2026-12-21 | Minor release: CLI reporting/batch coverage (`CLI-01`-`CLI-04`), patch-option parity (`CLI-05`), conversion FILETIME consistency (`CLI-06`), GUI safety/policy controls (`GUI-01`), direct conversion pipelines (`INP-05`/`STF-03`: `XisoConverter`, generalized `convert`, validation skip/filter options), unified image interfaces/path diagnostics/streaming copy-in (`API-05`/`API-06`/`PERF-01`/`SEC-01`/`TEST-01`), GUI Explorer + missing tool panels (`GUI-02`/`GUI-03`), STFS/GOD extraction progress/cancellation parity (`STF-02`), GUI in-process conversion backend with typed progress/cancel and CLI fallback (`GUI-04`), public GOD block-device adapter/factories and `StfsFile` container-helper reuse (`STF-04`), expanded repair/salvage coverage with progress/cancellation, attribute preservation, structured manifests and CLI JSON reports (`ARC-05`), compatibility aliases/CP1252 charset flags (`CLI-07`), the read-only ISO9660/ECMA-119 descriptor inspector (`FMT-10`) and post-release review hardening. |

Release notes and per-release detail live in [Release Notes](release-notes.md) and
[`WhatsNew.md`](https://github.com/purelogiccode/XISOSharp/blob/master/WhatsNew.md).

## 1.9.0 feature pass (2026-11-07)

Released as 1.9.0 together with the `FAC-01` cleanup and the distribution
track.

| Item | What landed | Tests |
|---|---|---|
| `BRF-01` | `XisoDiscInfo.Read` + `disc-info`/`--disc-info` and JSON: XGD type/wave, video/game partitions, PFI layer break, embedded/`sectors.txt` security ranges, Redump-size warnings | `XisoDiscInfoTests` (10) |
| `BRF-02` | `XisoSkeleton.Apply` + `apply-skeleton`/`--apply-skeleton`: skeleton extents + optional `.hash` verification; skeleton now also preserves the system preamble and 0xFF file-tail padding so Petrify→Apply is byte-identical | `XisoSkeletonApplyTests` (10) plus existing skeleton suite |
| `BRF-03` | `title-info` merges embedded `default.xex` XDBF/XSRC publisher/developer/genre/description/thumbnail into GOD and XBLA/XBLIG header metadata; `XisoReader.GetLooseXexTitleInfo`/`GetXexTitleInfo(byte[])` support | `XexContainerMetadataTests` |
| `BRF-04` | `xex-image --type thumbnail` exports the XDBF `0x8000` PNG payload, with a clean absent/unsupported error | `XexContainerMetadataTests` |
| `BRF-05` | `XisoReader.ComputeFileHashSidecar` + `file-hashes` for ISO/split/CISO/CCI/GOD/STFS/ZAR; `verify-hashes` detects MD5/SHA-1/SHA-256 line lengths and STFS/GOD/ZAR inputs | `XisoFileHashSidecarTests` (11) |
| `BRF-07` | `--zar-level 1..22` for `--zar`, `--compress` and `convert --format zar`; level 6 stays byte-identical | `ZarLevelTests` (9) |
| `BRF-08` | `--xex-info`, `--xbe-info` and `--xbe-image` accept a single loose `.xex`/`.xbe`; `XisoReader.GetLoose*` and `XbeAssets.GetLooseImage` | `XexContainerMetadataTests` |
| `BRF-10` | `XisoNameRules` + `--strict-names` for create/pack/copy-in/petrify/build-image/Apply; >42-character components warn by default, non-Latin-1 names fail with an actionable message, `+`/`!`/spaces/Latin-1 round-trip | `XisoNameRulesTests` (11) |
| `BRF-11` | `--deterministic` alias (`--file-time 0`), accepted for rewrite too; repeated pack/create/build-image/memory-source tests are byte-identical | `DeterministicPackTests` (7) |
| `BRF-06` | `--jobs 1..64` for multi-image `checksum`/`hash`, `-V`/audit and `--batch` extract/list/tree/rewrite; per-image log capture replays in input order, JSON arrays keep order, and scoped `Logger` counters keep per-image summaries exact | `ParallelCollectionTests` (6) |
| `BRF-09` | `XisoDat.Parse`/`Verify` + `verify-dat`: Redump-style XML DAT `game/rom` size/MD5/SHA-1/CRC32 matching, verified/ambiguous/not-in-DAT/missing reports, text and `--json` | `XisoDatTests` (5) |
| `BRF-12` | `--symlink-mode follow\|skip\|reject` for `-c`, `--pack`, `build-image` and `apply-skeleton`; cyclic directory links always terminate, and `reject` names the link before writing | `XisoSymlinkTests` (9) |
| `BRF-13` | `HostIoDiagnostics.Describe` maps permission-denied, long-path, sharing, existing-destination, illegal-name and full-disk failures to path/operation/fix messages used by extraction and CLI modes | `HostIoDiagnosticsTests` (6) |
| `FAC-01` | `XISOSharp.GodHeader`/`StfsHeader`/`StfsPackage`/`GodBlockDevice` and the `GodTitleInfo`/`GodVolumeInfo`/`StfsEntry`/`StfsPackageInfo`/`StfsPackageKind`/`StfsTitleInfo`/`StfsValidationIssue`/`StfsValidationReport` facades removed; library, CLI, GUI, fuzz and tests use `StfsSharp` directly; internal `GodVolumeBlockDevice` keeps `XisoImageSource` intact; package baseline moved to 1.8.0 with reviewed CP0001 suppressions | `StfsSharpIntegrationTests`, existing GOD/STFS suites, `PublicApiTests` |

Verification for the pass: suite **2312 passed / 1 opt-in skip** on `net10.0`
and **2239 passed / 1 opt-in skip** on `net8.0`/`net9.0`; public API baseline
refreshed; build, pack and InspectCode clean.

## Implemented baseline

Do not re-implement these; they are covered by the shipped library and tests.

| Area | Already implemented |
|---|---|
| **Core XISO** | `XisoImage` facade, create, list, tree, extract, rewrite, validate, repair, salvage, checksum/hash, sector layout, explicit layout packing, pathological-TOC traversal, pre-sized extraction/writer I/O |
| **Containers** | one detection layer for ISO, split ISO, CISO v1/v2, split CISO, CCI/CCIM, split CCI, ZAR, read-only GOD/SVOD, read-only XBLA/XBLIG STFS, and STFS-to-ISO conversion |
| **Metadata** | XBE/XEX headers, XDBF/XSRC 360 metadata, GOD/STFS XContent title metadata, XBE logo/title/save images |
| **CLI** | extract/list/tree/checksum/hash/verify-hashes/validate/title-info/xbe-image, compress/decompress/convert/split, batch, JSON, `--layout`, `--jobs` (CISO/CCI/extraction), `--name-policy`, `--delete-source` |
| **1.6.0 scope** | XDBF, XBE assets, FATX cap, `--delete-source`, GOD/STFS title naming, read-only GOD input, STFS package listing/extraction/validation, parallel CISO compression, parallel extraction, safe-extract policy, CWD-free writer/reader |
| **1.7.0 scope** | `StfsSharp` extraction: standalone GOD/SVOD + STFS readers, NuGet 1.0.0, XISOSharp facades with an unchanged public API, moved tests/fixtures/fuzzer/benchmarks |
| **CCISharp 1.1 scope** | LZ4-HC levels 10..12, parallel sector compression (`Jobs` 1..64, byte-identical), multi-digit split discovery, `CCISharp.Cli`, fuzz + benchmarks, `CCISharp 1.1.0` on NuGet |
| **Quality** | 3-OS CI, format gate, InspectCode, AOT smoke, mutation fuzz, battle-interop, coverage floors, SBOM and build provenance |
| **Distribution (1.8.x)** | winget/Scoop/Homebrew manifests + generator, PowerShell/bash/zsh/fish completions, `xisosharp(1)`, CLI container image (GHCR), optional NuGet/Authenticode/macOS signing pipelines |
| **Cross-repo (XRP)** | SimpleXisoDrive GOD mounts via `XisoImage` + real-corpus verification; XISO Studio GOD explorer + title panel + XBE preview; ZArchiveSharp mutation fuzzer + reader benchmarks + NUL-name hardening; SimpleXisoDrive/XISO Studio direct `CCISharp`/`StfsSharp` consumers |

## Distribution and cross-repo status

### Package installation

- `winget`, Scoop and Homebrew manifests are generated from the release assets by
  `scripts/update-packaging.ps1 -Version <version>`.
- Completions live in `docs/completions/`; the man page is `docs/man/xisosharp.1`.
- The CLI image is published to `ghcr.io/purelogiccode/xisosharp`.
- `DST-03`, `DST-04` and `DST-05` are complete and covered by CI smoke jobs.

### Signing (DST-01/DST-02)

The NuGet author-signing and Windows Authenticode / macOS codesign+notarization
pipelines are implemented but stay unverified until a release is produced with
the real repository secrets. Configuration is documented in
[Building](building.md#distribution-artifacts); the close-out checks are:

- `dotnet nuget verify --all` on the published `.nupkg` and `.snupkg`.
- `signtool verify /pa` on both Windows bundles.
- `spctl --assess --type execute` on the macOS binaries (notarization ticket).

| Item | Required repository configuration |
|---|---|
| NuGet author signing | secrets `NUGET_SIGNING_CERT` (base64 PFX), `NUGET_SIGNING_PASSWORD`; optional variable `NUGET_SIGNING_TIMESTAMPER` |
| Windows Authenticode | variable `ENABLE_WINDOWS_SIGNING=true`; secrets `WINDOWS_SIGNING_CERT`, `WINDOWS_SIGNING_PASSWORD` |
| macOS codesign | variable `ENABLE_MACOS_SIGNING=true`; secrets `MACOS_SIGNING_CERT`, `MACOS_SIGNING_PASSWORD`, `MACOS_SIGNING_IDENTITY` |
| macOS notarization | additionally secrets `MACOS_NOTARY_APPLE_ID`, `MACOS_NOTARY_TEAM_ID`, `MACOS_NOTARY_PASSWORD` |

### Cross-repo consumers

| Item | Status |
|---|---|
| `XRP-01` SimpleXisoDrive | Done: XISOSharp 1.8.0 + StfsSharp, `XisoImage` adoption, GOD header/`.data`/parent resolution, real Bobble Head GOD mount verified; 436 tests; CI run `42405304528` green. |
| `XRP-02` XISO Studio | Done: XISOSharp 1.8.0, GOD input, title metadata panel, XBE logo/title/save preview; 1,561 tests; CI run `42405778091` green. |
| `XRP-03` ZArchiveSharp | Done: mutation fuzzer (16,385 iterations / 0 failures), reader benchmarks, NUL-name hardening; 4,293 tests × 3 TFMs + 43 CLI; CI run `42405322199` green. |
| `XRP-04` Other consumers | Done 2026-11-07: SimpleXisoDrive (441 tests: 407 core + 34 Unix) uses `XISOSharp` for mounting/XDVDFS reads and `StfsSharp` directly for GOD header/`.data`/parent resolution; XISO Studio (1,582 tests) uses `XISOSharp` for reads, `StfsSharp` directly for GOD metadata and `CCISharp` directly for CCI validation. Both build 0 warnings, pass their suites, and the changed files pass the whitespace check. |

## Reference oracles

All paths are under `References/`. These are **behaviour/format oracles** unless
noted otherwise.

| Reference | License | Used for | Status |
|---|---|---|---|
| `extract-xiso-build-202609111233` | BSD-style | Core XISO/CLI parity and oracle | Complete |
| `libCCI-0.1.0-1b0087e` | GPL-2.0-or-later | Normative CCI `FORMAT.md` and `cci_*` oracle | Complete — CCISharp 1.1 HC/parallel/multi-digit work verified |
| `Xbox360Convert-1.0.1` | GPL-3.0 (no own license file; links XboxToolkit) | GOD input, FATX split point, delete-source, GOD title naming | Complete — 1.6.0 work; reference only |
| `XboxKit-0.7` | Permissive (upstream) | Redump/ZAR parity baseline | Complete except the deferred XRD metadata |
| `XboxToolkit-main` | GPL-3.0-only | GOD/STFS read, XEX XDBF metadata, XBE image assets | Used as a behaviour oracle; `StfsSharp` extraction done in 1.7.0 |
| `xdvdfs-0.8.3` | MIT | CISO/split/checksum/CLI parity baseline | Complete |
| `XDVDFS-TR-0.8.4-TR` | MIT | `xdvdfs-cci` (covered by CCISharp); `xdvdfs-fsd`/`xdvdfs-web` reviewed | NFS/WASM are deliberately out of scope |
| `XeCrypt-main` | MIT | XBE certificate/STFS hash-tree reference | Signature verification excluded; the STFS hash tree is implemented independently |

**Licensing guardrail:** `libCCI` (GPL-2.0-or-later), `XboxToolkit` (GPL-3.0-only)
and `Xbox360Convert` (no license file; links GPL code) are **behaviour oracles
only**. Do not copy, port or transliterate their code. Implement from
`FORMAT.md` and observed on-disk layouts. `xdvdfs` is MIT; retain attribution if
code is ported.

**Reference baselines**

- CCI: `References/libCCI-0.1.0-1b0087e/FORMAT.md` wins over any summary in this repo.
- CISO/checksum: `xdvdfs 0.8.3` is the byte-parity baseline.
- Core XISO/CLI: `extract-xiso` build `202609111233` is the parity/oracle baseline.
- GOD/STFS: `XboxToolkit`/`Xbox360Convert` are behaviour references only.

## Upstream issue/PR scan (2026-11-07)

The open and closed issue/PR lists of `XboxDev/extract-xiso` and
`antangelo/xdvdfs` were reviewed on 2026-11-07. Conclusion: there is no large
missing feature. Nearly every feature request is already implemented in
XISOSharp; the remainder are platform/build questions, web/daemon/mounting work
that belongs to companion projects, or explicit non-goals. The few actionable
items became `BRF-11`…`BRF-13` in the (now retired) missing-feature plan.

### Already implemented (no new work)

| Upstream request | XISOSharp equivalent |
|---|---|
| extract-xiso #66 audit an XISO | `-V` deep audit |
| extract-xiso #67 custom rewrite filename | `-r -o <name>` |
| extract-xiso #33 `-o[ffset]` skip video partition | `--skip-sectors` |
| extract-xiso #92 empty directories become files | empty-directory `0xFF` sentinel |
| extract-xiso #26 preallocate output files | pre-sized/sparse extraction and writer |
| extract-xiso #85 multiple ISO arguments | multi-image + `--batch` |
| extract-xiso #95 large file / AVL failure | `XisoFileTooLargeException` + typed errors |
| extract-xiso #25 OOM on invalid TOC | pathological-TOC guards |
| xdvdfs #49 explicit sector layout | `--sector-layout` + `--layout` |
| xdvdfs #54 unpack a single file | `--copy-out` |
| xdvdfs #165 copy files into an image | `--copy-in` (files + recursive directory merge) |
| xdvdfs #62/#185 CCI support | CCISharp 1.1 integration |
| xdvdfs #97 split XISO | `split`/`join` |
| xdvdfs #93 batch convert + naming | `--batch` + `--output-name` |
| xdvdfs #37/#155 image timestamps | `--file-time` / `--set-filetime` |
| xdvdfs #121 show XGD offset in info | `-i` prints `Disc Offset` and `Disc Format`; deeper PFI/SS layout in `BRF-01` |
| xdvdfs #101 predictable pack output | sorted entries + `--file-time 0`; planned determinism guarantee |
| xdvdfs #17 / extract-xiso #68 media patching | implemented in create/rewrite and covered by [Media-patch integration verification](testing.md#media-patch-integration-verification) |
| extract-xiso #74/#81 long or special names | planned filename-limit validation |
| extract-xiso PR #83 symlinks | current follow-files/skip-directories policy; planned explicit modes |
| extract-xiso #69 permission/long-path errors | planned actionable diagnostics |

### Out of scope or not applicable

| Upstream item | Why no XISOSharp action |
|---|---|
| extract-xiso #63 direct DVD-drive reading | permanent non-goal; implement `IBlockDevice` |
| extract-xiso build/CI/readme/C++ modernization items | C-project maintenance, not library behavior |
| xdvdfs #88 Python bindings | non-goal (managed .NET only) |
| xdvdfs #100/#106/#116/#117/#119/#129/#131 desktop/FUSE/NFS/fsd | SimpleXisoDrive owns mounting; NFS/daemon work is out of scope |
| xdvdfs #167/#120/#102/#114/#46/#36/#190 web UI items | `xdvdfs-web` is a separate Rust/browser app |
| xdvdfs #187 web FileSystem permission errors | browser File System Access API limitation |
| xdvdfs #192 `std` via `bincode` | Rust dependency detail |
| xdvdfs #191 Steel Battalion Recomp | filed in the wrong repository (closed) |

## Progress log

| Date | Item | Version | Notes |
|---|---|---|---|
| 2026-11-06 | Plan rewritten as a checkbox backlog | — | Baseline 1.5.0; 1.6.0 code-complete but untagged |
| 2026-11-06 | `REL-01` 1.6.0 documentation finalized | 1.6.0 | Release notes/WhatsNew dated; README and support docs refreshed |
| 2026-11-06 | `REL-02` verification complete | 1.6.0 | Build 0/0; tests 2098/1 + 2162/1; format clean; InspectCode 0; pack OK; AOT, fuzz and synthetic battle passed |
| 2026-11-06 | InspectCode/NU1903 cleanup | — | 44 InspectCode warnings fixed; ILCompiler pack pinned to 10.0.14 |
| 2026-11-06 | macOS CWD test fix | 1.6.0 | Compare actual CWD before/after; avoids `/var` vs `/private/var` symlink mismatch |
| 2026-11-06 | `REL-03` tagged and published | 1.6.0 | Tag `1.6.0` at `350f629`; NuGet indexed; GitHub release 6 zips + SPDX |
| 2026-11-06 | `REL-04` post-release smoke | 1.6.0 | win/linux/macOS bundles passed; downloaded win-x64 CLI/GUI smoke passed |
| 2026-11-07 | `STF-01` repo/package skeleton | StfsSharp 1.0.0 | 4 projects, 3-OS CI, NuGet package published; GitHub repo `purelogiccode/STFSSharp` |
| 2026-11-07 | `STF-08` StfsSharp release | StfsSharp 1.0.0 | `v1.0.0` tag pushed, CI green, GitHub release published |
| 2026-11-07 | `STF-02`–`STF-05` readers moved | StfsSharp 1.0.0 | GOD/SVOD + STFS readers, metadata and validation ported; 37 tests per TFM |
| 2026-11-07 | `STF-06` XISOSharp integration | 1.7.0-prep | NuGet dependency + facades; public API unchanged; pack validation green |
| 2026-11-07 | `STF-07` tests/fixtures/fuzz | StfsSharp 1.0.0 | Tests and fixture moved, fuzzer added; XISOSharp suite 2101/2165 |
| 2026-11-07 | Real-corpus verification | StfsSharp 1.0.0 | Aegis Wing XBLA (validate PASS), 1on1 Soccer XBLIG, GOD mapping; CLI smoke passed |
| 2026-11-07 | `STF-08` XISOSharp 1.7.0 released | 1.7.0 | Tag `1.7.0` at `84d12d9`; CI green + NuGet publish; GitHub release 6 zips + SPDX; win-x64 bundle/`--self-test` passed |
| 2026-11-07 | `CCI-01`/`CCI-06` LZ4-HC + interop | CCISharp 1.1.0 | Managed HC levels 10..12; libCCI decodes fast/HC/parallel output; HC equal-or-smaller on synthetic corpora; interop report written |
| 2026-11-07 | `CCI-02`/`CCI-03` parallel + multi-digit | CCISharp 1.1.0 | `Jobs` 1..64 byte-identical; XISOSharp `--jobs` wired; multi-digit reader discovery with single-digit writer output |
| 2026-11-07 | `CCI-04`/`CCI-07` fuzz, benchmarks, CLI | CCISharp 1.1.0 | Fuzz + benchmark projects; `CCISharp.Cli` pack/unpack/info/validate; CI `fuzz-smoke` + `cli-smoke` green |
| 2026-11-07 | `CCI-05` CCISharp 1.1.0 published | CCISharp 1.1.0 | Tag `v1.1.0`; CI green; NuGet 1.1.0 indexed; XISOSharp ref bumped; pack validation green |
| 2026-11-07 | CCISharp 1.1 integration verification | 1.8.0-dev | XISOSharp suite 2106/1 (net8/net9) + 2170/1 (net10); build 0 warnings; format clean; full restore from nuget.org |
| 2026-11-07 | `LIB-01` source filesystem packing | 1.8.0 | `ISourceFilesystem` + `MemoryFilesystem` source; `CreateXiso`/`PackFromDirectory` overloads; host-parity and concurrent CWD tests |
| 2026-11-07 | `LIB-02` per-call logging | 1.8.0 | `IXisoLogger`/`XisoLogOptions`/`XisoLogScope`; `UnpackOptions.Log`; isolated concurrent sinks and static fallback tests |
| 2026-11-07 | `LIB-03` sparse output | 1.8.0 | NTFS sparse marking + zero-skip CISO/CCI/ZAR; NTFS allocation and round-trip tests |
| 2026-11-07 | `LIB-04` property round-trips | 1.8.0 | Seeded boundary-size pack/extract, split/join, CISO, CCI and ZAR cases |
| 2026-11-07 | `LIB-05`/`LIB-06` benchmarks | 1.8.0 | End-to-end extract/CCI/large-read cases; `docs/benchmarks.md` + `scripts/bench-compare.ps1`; BDN and 1 GiB CLI comparison captured |
| 2026-11-07 | `LIB-07`/`LIB-08` support + validation baseline | 1.8.0 | `net8`/`net9` compatibility-only through 1.x; validation baseline moved to 1.7.0 and old suppressions retired; pack green |
| 2026-11-07 | `DOC-01` DocFX link gate | 1.8.0 | Live API site retained; `docs-links` CI job + `scripts/check_docs_links.py` (2428 local links checked) |
| 2026-11-07 | `DOC-02` public corpus | 1.8.0 | `TestDataGenerator --corpus` covers XISO/split/CISO/CCI/ZAR/GOD/STFS/XBE/XEX/corrupt + manifest; `PublicCorpusTests` and BattleTests consume it |
| 2026-11-07 | `DOC-03` docs refresh | 1.8.0 | READMEs, feature/limitations/compression/library/CLI/testing docs, release notes and support policy updated |
| 2026-11-07 | `GUI-01`–`GUI-05` Xbox 360 GUI | 1.8.0 | GOD/STFS open/list/tree/extract/unpack/audit, title panel, XBE preview, drop routing, `--jobs` controls; self-test and GUI parity tests |
| 2026-11-07 | 1.8.0 verification | 1.8.0 | Suite 2144/1 (net8/net9) + 2217/1 (net10); format clean; InspectCode 0; pack 1.7.0 baseline; AOT, fuzz 6,605 iterations, battle 40/40, GUI self-test and docs links green |
| 2026-11-07 | 1.8.0 released | 1.8.0 | Tag `bce1393`; CI green; NuGet 1.8.0 indexed; GitHub release has six RID zips + SPDX; downloaded win-x64 bundle reports v1.8.0, `--probe-cli` 1.8.0 and `SELF-TEST: all passed` |
| 2026-11-07 | `DST-04` completions + man page | 1.8.x | PowerShell/bash/zsh/fish completions and `xisosharp(1)` in docs; CLI-flag coverage checker; `packaging-smoke` CI |
| 2026-11-07 | `DST-03` package manifests | 1.8.x | winget/Scoop/Homebrew manifests generated from 1.8.0 digests; `winget validate` green; asset hash + nested layout verified; install-smoke CI |
| 2026-11-07 | `DST-05` container image | 1.8.x | `Dockerfile` + `docker.yml`; local publish/smoke arguments validated; GHCR publish on tags |
| 2026-11-07 | `DST-01`/`DST-02` signing pipelines | 1.8.x | NuGet sign/verify and Windows/macOS sign jobs gated on repository secrets; local self-signed sign/verify passed; open until real certs verify |
| 2026-11-07 | Distribution verification | 1.8.x | Full suite 2144/1 + 2217/1; build 0 warnings; format clean; pack green; docs links 263 OK; real `XBOXReady` ISOs audit/checksum/title-info PASS; winget asset hash + layout verified |
| 2026-11-07 | Work paused | 1.8.x | Distribution track implemented and locally validated; CI/install-smoke and real signing certs remain. |
| 2026-11-07 | First distribution CI run | 1.8.x | Docker + packaging-windows green; man-page `grep -q` SIGPIPE, winget uninstall cleanup and Homebrew local-cask restriction fixed; follow-up run pending |
| 2026-11-07 | Distribution CI green | 1.8.x | Scoop `bucket add` local-path failure fixed by installing the checked-in manifest; CI run `42396783434` fully green (build/test 3 OS, package installs, Docker, packaging, docs, AOT, fuzz) |
| 2026-11-07 | `XRP-01` SimpleXisoDrive | — | XISOSharp 1.8.0 + StfsSharp; `XisoImage` adoption; GOD header/`.data`/parent resolution; real Bobble Head GOD mount verified; 436 tests; format + InspectCode clean; CI run `42405304528` green |
| 2026-11-07 | `XRP-02` XISOStudio | — | XISOSharp 1.8.0; GOD input (file/folder pickers); title metadata panel; XBE logo/title/save preview; 1,561 tests; real GOD metadata verified. First CI flagged four solution-wide InspectCode suggestions; fixed in `0c43f02`; follow-up CI run `42405778091` green including InspectCode and all six publishes |
| 2026-11-07 | `XRP-03` ZArchiveSharp | — | `ZArchiveSharp.Fuzz` + CI fuzz-smoke (16,385 iterations/0 failures); `ZarReaderBenchmarks` + documented baseline; fuzzer found and fixed NUL-name extraction exception; 4,293 tests × 3 TFMs + 43 CLI; CI run `42405322199` green including fuzz-smoke and pack |
| 2026-11-07 | Plan retired | — | All tracked items complete; `PlanToEnhance.md` deleted and README/docs/sidebar references removed. |
| 2026-11-07 | `XRP-04` downstream packages | — | Hybrid consumer split: SimpleXisoDrive uses `XISOSharp` for mounting/XDVDFS and `StfsSharp` directly for GOD resolution; XISO Studio uses `XISOSharp` for reads, `StfsSharp` directly for GOD metadata and `CCISharp` directly for CCI validation; CCI added to SimpleXisoDrive path resolution and XISO Studio Explorer/integrity tests; build 0 warnings, suites green, changed files whitespace-clean; package usage documented in `docs/library.md` |
| 2026-11-07 | Documentation refresh | 1.8.x | XISOSharp README/library now list SimpleXisoDrive and XISO Studio as downstream `XisoImage` consumers; SimpleXisoDrive Architecture, Virtual File System and Contributing now describe `XisoImage` instead of the old `XisoExplorer`; plan/handoff finalized; XISOSharp code CI green (`f3c8a98`) and the docs-only follow-up is committed |
| 2026-11-07 | Plan extended with the 1.9.0 tracks | — | Owner decision: keep `net8.0`/`net9.0`/`net10.0`; added `FAC-01`/`FAC-02` (facade removal only) and `BRF-01`…`BRF-10` (beyond-reference features, later extended to `BRF-13` by the upstream scan after the already-covered media-patch and compare items were dropped). Planned, not started. |
| 2026-11-07 | Upstream issue/PR scan | — | Reviewed the `extract-xiso` and `xdvdfs` issue/PR lists; most requests are already covered; added the remaining scan items (now `BRF-11`…`BRF-13`) and the scan notes above. No product code changed. |
| 2026-11-07 | `DOC-04` companion README links | 1.8.x | Root, library (NuGet readme), CLI and `docs/library.md` now link SimpleXisoDrive, XISO Studio, StfsSharp, CCISharp and ZArchiveSharp. |
| 2026-11-07 | Plan reduced to missing features | — | Completed releases, the implemented baseline, the reference map, the upstream scan and the edit history moved to this page; `PlanToEnhance.md` now lists only `FAC-01`/`FAC-02`, `BRF-01`…`BRF-13` and the optional `XRP-04`. |
| 2026-11-07 | `BRF-01` disc-layout inspector | 1.9.0-dev | `XisoDiscInfo.Read` + `disc-info` human/JSON; synthetic XGD1/XGD2/XGD3/hybrid, truncation and container tests |
| 2026-11-07 | `BRF-02` skeleton overlay | 1.9.0-dev | `XisoSkeleton.Apply` + CLI; Petrify→Apply byte-identical; missing/extra/size/hash errors; skeleton preserves preamble and pad tails |
| 2026-11-07 | `BRF-03`/`BRF-04` embedded XEX metadata + thumbnail | 1.9.0-dev | GOD/STFS title-info merge; loose/byte[] XEX parsers; `xex-image --type thumbnail` PNG export |
| 2026-11-07 | `BRF-05` per-file hash sidecars | 1.9.0-dev | `ComputeFileHashSidecar` + `file-hashes`; ISO/CISO/CCI/GOD/STFS/ZAR parity; mixed SHA-1/SHA-256/MD5 verify |
| 2026-11-07 | `BRF-07` ZAR level + `BRF-08` loose executables | 1.9.0-dev | `--zar-level` 1..22; loose `.xex`/`.xbe` info/image forms share the image parsers |
| 2026-11-07 | `BRF-10` name policy + `BRF-11` determinism | 1.9.0-dev | `XisoNameRules`/`--strict-names`; `--deterministic` alias accepted for create/pack/rewrite/build-image |
| 2026-11-07 | 1.9.0 feature-pass verification | 1.9.0-dev | Suite 2312/1 (net10) + 2239/1 (net8/net9); public API baseline refreshed; build/pack/InspectCode 0 warnings |
| 2026-11-07 | `BRF-06` parallel collection verbs | 1.9.0-dev | `--jobs 1..64` for checksum/hash/audit/batch extract/list/tree/rewrite; ordered captured output and JSON; scoped logger counters |
| 2026-11-07 | `BRF-09` Redump DAT verification | 1.9.0-dev | `XisoDat.Parse`/`Verify` + `verify-dat`; size/MD5/SHA-1/CRC32 matching; verified/ambiguous/not-in-DAT/missing text and JSON |
| 2026-11-07 | `BRF-12` symlink policy + `BRF-13` host-I/O diagnostics | 1.9.0-dev | `--symlink-mode follow\|skip\|reject` for create/pack/build-image/Apply; `HostIoDiagnostics` actionable messages wired into extraction and CLI modes |
| 2026-11-07 | `FAC-01` facade removal | 1.9.0-dev | Removed the StfsSharp compatibility facades and models; library/CLI/GUI/fuzz/tests use StfsSharp directly; internal GOD adapter; baseline 1.8.0 + reviewed CP0001 suppressions |
| 2026-11-07 | `FAC-02` TFM matrix documented | 1.9.0-prep | Support policy, known limitations, README and release notes now describe `net8.0`/`net9.0` as supported compatibility targets; all three TFMs remain in the build/test matrix. |
| 2026-11-08 | 1.9.0 review fixes | 1.9.0 | Deterministic rewrite FILETIME overloads, size-only DAT entry handling, Unix `EWOULDBLOCK` mapping and default petrify name warnings; regression tests added. |
| 2026-11-08 | 1.9.0 released | 1.9.0 | Tag `bca71d0`; CI green with NuGet publish; six RID zips on GitHub; winget/Scoop/Homebrew manifests regenerated; DocFX/site/docs links green. |
| 2026-11-08 | 1.9.1 GUI picker fix | 1.9.1 | Avalonia's missing-directory picker exception is treated as a cancelled selection with a clear message; all picker failure logging is marshaled to the UI thread; regression tests added. |
| 2026-11-08 | 1.9.1 verification | 1.9.1 | Full suite 2315/1 (net10) + 2239/1 (net8/net9); solution build 0 warnings; InspectCode 0; format clean; GUI self-test passed. |
| 2026-11-08 | 1.9.1 release workflow fix | 1.9.1 | Release job now uses `always()` with explicit resolve/smoke success checks, so skipped optional signing jobs no longer skip release creation; MinVer override makes dispatch builds use the requested version. |
| 2026-11-08 | 1.9.1 released | 1.9.1 | Tag `796ca4a`; tag CI `42548688104` green including NuGet 1.9.1; release dispatch `42549214611` produced six RID zips + SPDX; downloaded win-x64 bundle reports v1.9.1, `--probe-cli` 1.9.1 and `SELF-TEST: all passed`; packaging manifests refreshed in `7601370`. |
| 2026-11-13 | 2.0.0 .NET 11 retarget | 2.0.0 | All projects target `net11.0`/C# 15; the net8.0/net9.0/net10.0 package assets are intentionally dropped with a reviewed `PKV006` suppression; release assets move to Windows `.zip`, Linux `.tar.gz`, macOS `.dmg`; GUI drive-root picker and updater/packaging extension handling fixed. |
| 2026-11-13 | 2.0.0 verification | 2.0.0 | Suite 2317/1 on net11; build 0 warnings; InspectCode 0; format, docs links and pack clean; release dry run `43542358429` green across all six bundles and smoke tests. |
| 2026-11-13 | 2.0.0 released | 2.0.0 | Tag `7552d51`; CI `43542653159` green after refreshing the stale NuGet environment key; NuGet 2.0.0 indexed; release `43542653106` green with six native bundles + SPDX; winget/Scoop/Homebrew manifests refreshed. |
| 2026-11-14 | 2.0.1 multi-target restoration | 2.0.1 | Restored `net8.0`/`net9.0`/`net10.0` alongside `net11.0` for the library, CLI, tests and fixture generator; package validation moved to the 2.0.0 baseline with no suppressions; CI installs the runtime matrix. |
| 2026-11-14 | 2.0.1 verification | 2.0.1 | Suite 2317/1 on net11 and 2239/1 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format and docs links clean; master CI `43550930819` green. |
| 2026-11-14 | 2.0.1 released | 2.0.1 | Tag `00c5af2`; tag CI `43552996152` green including NuGet publish; NuGet 2.0.1 indexed; release `43552996113` green with six native bundles + SPDX; Docker `43552996227` green; packaging manifests refreshed. |
| 2026-11-16 | STFS-to-ISO conversion | 2.1.0 | `convert` and `XisoReader.Rewrite` extract an XBLA/XBLIG package's file table and repack it as an optimized XISO; content detection reports `XisoImageFormat.Stfs` (misnamed `.iso` included) and the sector-image APIs refuse it; `HostIoDiagnostics` maps FAT32 `ERROR_FILE_TOO_LARGE`/`EFBIG`; truncated reads preserve the inner `TruncatedCopyException`; create/rewrite summaries report real file/byte totals; conversion tree matches the `Extract-STFS` 1.0.0 reference byte-for-byte. |
| 2026-11-16 | 2.1.0 verification | 2.1.0 | Suite 2323/1 on net11 and 2245/1 on each of net8/net9/net10; build 0 warnings (SourceLink 11 restricted to net10/net11); InspectCode 0; format and docs links clean; package baseline 2.0.1; master CI `43909738364` and release dry run `43909787120` green. |
| 2026-11-16 | 2.1.0 released | 2.1.0 | Tag `3081e30`; tag CI `43916570501` green including NuGet publish; release `43916570706` green with six native bundles + SPDX; Docker `43916570538` green; packaging manifests refreshed. |
| 2026-11-29 | 2.1.1 dependency refresh | 2.1.1 | Avalonia 12.2.0, Serilog 4.4.1 and Meziantou.Analyzer 3.0.343; SourceLink 10.0.403 restored on net8/net9 after the 11.0.100 bump reintroduced the System.IO.Hashing TFM warning; GitHub Actions bumped; 2.1.0 winget/Scoop/Homebrew manifests refreshed from the published assets. |
| 2026-11-29 | 2.1.1 verification | 2.1.1 | Suite 2323/1 on net11 and 2245/1 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format and docs links clean; pack against the 2.1.0 baseline succeeds; master CI `46332803913` green. |
| 2026-11-29 | 2.1.1 released | 2.1.1 | Tag `1990ee1`; tag CI `46337293142` green including NuGet publish; release `46337293005` green with six native bundles + SPDX; Docker `46337293038` green; packaging manifests refreshed. |
| 2026-11-29 | 2.2.0 CLI tool package | 2.2.0 | CLI packs as the `XISOSharp.Cli` framework-dependent dotnet tool (`PackAsTool`, command `xisosharp`, `net8.0`/`net9.0`/`net10.0`/`net11.0`) while the release bundles stay framework-dependent; CI packs both packages and smoke-tests the packed tool; SourceLink 10.0.403 restored on `net8.0`/`net9.0`; package validation baseline moves to 2.1.1. |
| 2026-11-29 | 2.2.0 verification | 2.2.0 | Suite 2323/1 on net11 and 2245/1 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format and docs links clean; library + CLI packs succeed; packed tool installs and `xisosharp -v` passes; master CI `46344196135` green. |
| 2026-11-29 | 2.2.0 released | 2.2.0 | Tag `9b5e68f`; tag CI `46346960251` green including NuGet publish of `XISOSharp` and `XISOSharp.Cli`; release `46346960344` green with six native bundles + SPDX; Docker `46346960361` green; packaging manifests refreshed. |
| 2026-12-18 | 2.2.1 bug-fix pass | 2.2.1 | Validation directory comparison + media-enable checksum acceptance; skeleton Apply patch and complete `.hash` enforcement; writer short-read/padding and progress fixes; reader TOC sentinels, sector-0 rewrite/audit, trim offsets and extent bounds; container CISO/CCI/CISO-split/ZAR hardening; CLI/GUI guards, XEX preview and ProcessRunner pipe drain; Remap TOML/dotfile, AVL/UTF, UNC root fixes; dependency refresh with SourceLink 10.0.403 restored on net8/net9 and AotSmoke KnownILCompilerPack pinned to 11.0.1 without an explicit ILCompiler reference. |
| 2026-12-18 | 2.2.1 verification | 2.2.1 | Suite 2348/1 on net11 and 2270/1 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format and docs links clean; package validation baseline moves to 2.2.0. |
| 2026-12-18 | 2.2.1 security setup | 2.2.1 | Security tab audited: Dependabot alerts and security updates, CodeQL, secret scanning with push protection, private vulnerability reporting and the `Protect master` ruleset verified; `SECURITY.md` updated to the `2.2.x` support window; non-provider patterns and validity checks remain unavailable on the free organization plan. |
| 2026-12-18 | 2.2.1 released | 2.2.1 | Tag `b4c52cb`; tag CI `50363460934` green including NuGet publish of `XISOSharp` and `XISOSharp.Cli` 2.2.1; release `50363460908` green with six native bundles + SPDX; Docker `50363460843` green; packaging manifests refreshed. |
| 2026-12-18 | Update download redirect | post-2.2.1 | CLI update notices and the GUI update prompt now open the matching platform asset download URL, falling back to the release page/releases index when no asset is attached; suite 2360/1 on net11 and 2276/1 on each of net8/net9/net10. |
| 2026-12-18 | Recursive directory copy-in | post-2.2.1 | xdvdfs #165 completed for host directories: `--copy-in` / `XisoReader.CopyIn` merges trees into existing/new directories (empty directories, nested table relocation cascades, type/name conflict validation, atomic pre-write planning, `.xbe` patching); `--strict-names` validates the host tree; suite 2368/1 on net11 and 2284/1 on each of net8/net9/net10. |
| 2026-12-18 | Inline validation and tree comparators | post-2.2.1 | `XisoValidator` accepts host directories, remapped `build-image` trees and STFS packages via `XisoValidationOptions`; `--validate*` runs inline on create (`-c`/`--pack`), `build-image`, `convert`, `compress`, `decompress`, `rebuild` and the `--wipe`/`--trim`/`--zar` redump outputs (single and batch, mismatch exits 2); `Checksums: MATCH (SHA-256 verified)` documented/logged; media-enable patching remains default-on matching extract-xiso; suite 2384/1 on net11 and 2300/1 on each of net8/net9/net10. |
| 2026-12-20 | CLI reporting and batch coverage | post-2.2.1 | `CLI-01` multi-image extract/unpack destination policy and `--output-name` templates with collision checks; `CLI-02` versioned JSON/NDJSON/report outputs (`--json`/`--progress-json`/`--report-json`) for batch, mutating, validation and collection verbs with stderr-only human logs; `CLI-03` STFS `--jobs` acceptance, parallel copy-out and consistent jobs coverage; `CLI-04` mixed-container batch discovery and output-name/skip/continue/jobs support for checksum/hash/file-hashes/verify-hashes/verify-dat; docs/help/man/completions synchronized; net11 suite 2488 passed/4 skipped, net8 2404/4 (reference oracles absent), build 0 warnings, InspectCode 0, format/docs/completion checks clean. |
| 2026-12-20 | Direct conversion pipelines | post-2.2.1 | `INP-05`/`STF-03`: `XisoConverter`/`XisoConversionOptions`/`XisoConversionFormat` stream plain/Redump/split ISO, CISO, CCI, GOD/SVOD, ZAR virtual views and STFS packages to ISO/CISO/CCI/ZAR without a host directory (lazy `ISourceFilesystem` for STFS; bounded temp ISO only for CISO/CCI rewrite stages); `convert` applies `--skip-sectors`, `--prepend-sectors`, `--remove-update`, `--file-time`/`--deterministic` and inline `--validate*` with unified input-part guards; `XisoValidationOptions` gains `SkipSectors`/`OutputSkipSectors` and image/STFS/ZAR `RemoveSystemUpdate` filtering; docs/help/man/completions synchronized; suite 2511/4 on net11 and 2420/4 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format/docs/completions/GUI self-test clean. |
| 2026-12-20 | Per-operation options completion | post-2.2.1 | `FIX-02`: explicit `XisoLogOptions` parameters added across remaining writer/reader/validator/skeleton/Redump/ZAR/CISO/CCI/splitter/remap/patcher/operations/disc/security-sector/virtual-device APIs and `Log` properties on `XisoValidationOptions`/`XisoAuditOptions`/`XisoRebuildOptions`; scoped sinks honor `Quiet`/`RealQuiet`; concurrent opposite media-enable/filter/quiet tests in `PerOperationOptionsTests`; suite 2515/4 on net11 and 2424/4 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format/docs/completions/GUI self-test clean. |
| 2026-12-20 | Validation policy and sidecar automation | post-2.2.1 | `ARC-04` `XisoValidationOptions`/`XisoValidator` opt-in attribute/deterministic-attribute/volume-timestamp/sector-layout overlap+gap checks across container-aware views with structured `Detail` in logs/reports/JSON; `ARC-02` `XisoDiscLayout.ToSectorsTxt()` + validated `sectors.txt`/SS/DMI exports; `DISC-04` PFI geometry/layer-break, DMI PFI CRC vs wave/PFI, SS PSN data start/final, duplicate range-table/CPR_MAI, Media ID/XeMID cross-validation and lower-confidence DMI/SS fallback; `DISC-06` shared `XisoSidecars` discovery/ambiguity rules, validated SS/DMI use, atomic dry-run/backup exports and no silent reference-sidecar overwrites; docs/help/man/completions synchronized; suite 2530/4 on net11 and 2439/4 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format/docs/completions/GUI self-test clean. |
| 2026-12-20 | Architecture &amp; hardening batch | post-2.2.1 | `API-05` unified `IXisoImage`/`IXisoExplorer` contracts implemented by `XisoImage`/`XisoExplorer`, new `StfsImage` adapter and `XisoImageFactory.Open`/`TryOpen`/`XisoImage.OpenAny`; `API-06` typed path-miss diagnostics (`XisoPathNotFoundException` + `XisoPathErrors.IsPathNotFound` with legacy `InvalidDataException` metadata); `PERF-01` bounded streaming copy-in (single-file/streams/non-seekable temp spool/incremental `.xbe` scan), allocation regression tests and `CopyIn*` benchmarks; `SEC-01`/`TEST-01` fuzzer targets (copy-in planner, DAT XML/gzip, ZAR/STFS and stream/device adapters), directory-table entry/name bounds hardening and synthetic XboxKit #4/#5 regression fixtures; docs/API baseline synchronized; suite 2541/4 on net11 and 2450/4 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format/docs/completions/GUI self-test clean. |
| 2026-12-20 | GUI Explorer and tool panels | post-2.2.1 | `GUI-02` standalone Explorer tab backed directly by `XisoImageFactory.Open` (`ExplorerViewModel`/`ExplorerTreeNode`) with ISO/split/CISO/CCI/GOD/ZAR/STFS tree, metadata, bounded 4 KiB text/hex + XBE/XEX previews, per-file/full-image hashes, validation and copy-out; `GUI-03` Split/Join, Copy-in, Verify hashes/DAT, Disc info and XEX/XBE info tabs with CLI builders, pickers and self-test checks; `GuiPanelsTests` covers Explorer view-model parity and CLI round-trips; no public API changes; suite 2548/4 on net11 and 2450/4 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format/docs/completions/GUI self-test clean. |
| 2026-12-20 | GUI in-process conversion backend and public GOD adapter | post-2.2.1 | `GUI-04` `InProcessRunner`/typed job records execute Create, Rewrite, Rebuild, Compress (CISO/CCI), Decompress (CISO/CCI/GOD), ZAR/Convert, Split and Join through library APIs with `IProgress<ProgressInfo>`/`ZarProgress`, scoped `XisoLogOptions` forwarding and cancellation; `MainViewModel` routes supported conversion jobs in-process without requiring the CLI and keeps `CliCommands`/`CliRunner` fallback for remaining verbs; `SelfTest` adds in-process compress/decompress/cancel checks and `GuiInProcessTests` covers progress, overwrite/policy rules, cancellation cleanup and no-CLI view-model runs. `STF-04` makes `GodVolumeBlockDevice` public with path/`GodVolume` constructors, `FromVolume` and `XisoImageSource.OpenGodBlockDevice`/`OpenBlockDevice(GodVolume)` factories, documents `GodVolume.OpenStream()` and reuses `StfsSharp.StfsFile.IsContainer`/`OpenGodVolume`/`OpenPackage` plus shared container guards across library/CLI/GUI; public API baseline, README/library/API/testing docs updated; suite 2572/4 on net11 and 2464/4 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format/docs/completions/GUI self-test clean. |
| 2026-12-20 | XRD video file table, ZAR update filter, contract docs | post-2.2.1 | `FMT-01` version-2 XRD now enumerates the ISO9660 video-partition file table from the joined L0/L1 view (nested directories, layer-boundary hashing, hashes-disabled zeroing, unavailable warning) and serializes security-sector starts before the certificate; synthetic XGD3 round-trip tests plus environment-gated real pressed-disc XRD oracle comparison (`XISO_XRD_ORACLE_ISO`/`XISO_XRD_ORACLE_XRD`/`XISO_XRD_ORACLE_DIR`). `API-04` `removeUpdate` filtering flows through `ZarBlockDevice`/`XisoImageSource`/`XisoReader`/`XisoImageOptions.RemoveSystemUpdate`/`XisoExplorerOptions.RemoveSystemUpdate`/`XisoImageHash`/`XisoChecksum`/`XisoZarArchive` entry streams and CLI `checksum`/`hash`. `STF-05` rewrote sibling `docs/interop.md` and aligned XISOSharp contract docs with direct StfsSharp 1.0.0 MIT clean-room usage and non-goals. Public API baseline, README/library/API/testing docs updated; CI/local InspectCode pin bumped to 2026.3.2 for C# 15 support; XGD3 XRD test fixtures use `SparseFile.Prepare` to avoid Windows runner disk pressure; backlog completion tables synced (`DOC-01`); suite 2576/5 on net11 and 2468/5 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format/docs/completions/GUI self-test clean. |
| 2026-12-20 | CLI compatibility aliases and ISO9660 descriptor inspector | post-2.2.1 | `CLI-07`: `--offset N` alias for `--skip-sectors` (extract-xiso issue #33 style; `-o` deliberately stays output filename) across main parser/`disc-info`/`convert`; `--charset`/`--name-charset` (`latin1`/`cp1252`, `XisoNameCharset` + `UnpackOptions.NameCharset`/`XisoPatchOptions.NameCharset`/charset-aware `XisoWriter.CreateXiso`/`PackFromDirectory` overloads and `XisoNameRules` helpers) for extract/unpack/copy-out, create/pack-directory and copy-in including `--strict-names`; `--quiet` alias for `-q` (`-Q` short-only; `--silent` remains checksum-only), with deliberate differences documented. `FMT-10`: read-only `XisoIso9660.Read`/`iso9660-info`/`--iso9660-info` inspects ECMA-119 descriptors from sector 16 (boot/El Torito catalog, PVD/SVD identifiers/geometry/root record/dates/Joliet escape sequences, volume partition descriptors, set terminator, both-endian warnings, `--base-sector`, `--json`) with an explicit descriptor-only boundary (no generic ISO9660 directory/path-table, UDF or track-TOC parser; XDVDFS behavior unchanged). Public API baseline, help/man/completions/READMEs/library/API/limitations/testing docs and backlog synced; package validation baseline moved to 2.2.1 with reviewed `CompatibilitySuppressions.xml` CP0002 entries for post-2.2.1 optional-parameter signature extensions and both package packs verified; suite 2582/5 on net11 and 2474/5 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format/docs/completions/GUI self-test clean. |
| 2026-12-20 | Review hardening and release docs | post-2.2.1 | Added regression coverage and fixes for XGD1 SS little-endian timestamps/range-table challenge matching, XGD2 angle wrap and XGD3/Kreon guards, 42/255-char name collision truncation, symlink copy-in target lengths, independent `VerifySectorGaps`, missing-output volume timestamps, DAT `DOCTYPE` parsing (custom entities rejected), ISO9660 PVD/SVD version warnings, unsafe ZAR entry names, `.zar` share propagation, non-seekable `Join`/`XisoImageHash` guards, split-marker sidecar base names, nested log-scope inheritance, converter log routing, SS transform `-y`/`-n` conflict + write-only JSON, stale `.N.iso` split cleanup (CLI/batch/GUI), split-CCI `--skip-existing` trailing-part detection, STFS copy-out temp cleanup and `disc-info` access errors; updated release notes, `WhatsNew.md`, READMEs, CLI/validation/API/limitations/testing docs; suite 2603/5 on net11 and 2495/5 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format/docs/completions/GUI self-test clean; library and CLI package packs verified. |
| 2026-12-21 | 2.3.0 release prep | 2.3.0 | Finalized release date/notes, `WhatsNew.md`, root/library/CLI/tests READMEs, security/support policy and documentation version references; suite 2603/5 on net11 and 2495/5 on each of net8/net9/net10; build 0 warnings; InspectCode 0; format/docs/completions clean; library and CLI pack validation against 2.2.1 passed. |
| 2026-12-21 | 2.3.0 released | 2.3.0 | Tag `c1f87ca`; tag CI `50725142513` green including NuGet publish of `XISOSharp` and `XISOSharp.Cli` 2.3.0; release `50725142475` green with six platform bundles + SPDX; Docker `50725142630` green; packaging manifests refreshed. |

## Historical handoff (2026-11-07)

This section is a snapshot from 2026-11-07, before the plan was reduced to the
missing-feature list. That plan has since been retired; all tracked items are
complete.

**State at pause:** the distribution track is green in CI, and the cross-repo
`XRP-01`/`XRP-02`/`XRP-03` upgrades are implemented, committed and pushed. Their
CI is green (SimpleXisoDrive `42405304528`, XISO Studio `42405778091`,
ZArchiveSharp `42405322199`). The XISOSharp repository itself has no
product-source changes from that session beyond the plan/CI fix.

### Completed locally

- XISOSharp: CI run `42396783434` fully green (3-OS build/test, package installs,
  packaging, Docker, docs, AOT, fuzz, InspectCode).
- SimpleXisoDrive: XISOSharp 1.8.0 + StfsSharp 1.0.0, `XisoImage` adoption, GOD
  mounts; build 0/0, format clean, InspectCode clean, **436** tests (402 core +
  34 Unix).
- XISO Studio: XISOSharp 1.8.0, GOD input, title metadata panel, XBE preview;
  build 0/0, InspectCode 0 warnings, **1,561** tests.
- ZArchiveSharp: `ZArchiveSharp.Fuzz` (16,385 seeded iterations / 0 failures),
  `ZarReaderBenchmarks` baseline, NUL-name extraction hardening; build 0/0,
  **4,293** tests on each of `net8.0`/`net9.0`/`net10.0` + 43 CLI tests.
- Real-corpus verification: Bobble Head GOD set mounts in SimpleXisoDrive (13
  root entries, XEX2 reads, `image.iso`) and opens in XISO Studio with
  `Title=Bobble Head`, `0x58480813`, `default.xex`.
- Documentation refresh: XISOSharp README/library list the companion projects;
  SimpleXisoDrive Architecture/Virtual File System/Contributing describe the
  `XisoImage` path; all companion docs/WhatsNew entries are current.

### First actions after the pause

1. The three companion repositories are committed and pushed; their CI is green
   (including ZArchiveSharp's 120-second `fuzz-smoke` and XISO Studio's
   solution-wide InspectCode).
2. The next product work was **1.9.0** (`FAC-01`/`FAC-02` plus
   `BRF-01`…`BRF-13` and `DST-01`…`DST-05`): the `StfsSharp` facades were
   removed while **`net8.0`/`net9.0`/`net10.0`** stay supported. **XRP-04** is
   complete and **DST-01/DST-02** await real signing certificates.
3. Do not delete anything under `bin/Release`, `publish*` or the release zips.

### Signing checklist

See [Distribution and cross-repo status](#distribution-and-cross-repo-status)
for the current configuration table and close-out commands.
