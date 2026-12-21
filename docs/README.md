# XISOSharp — Documentation

[![CI](https://github.com/purelogiccode/XISOSharp/actions/workflows/ci.yml/badge.svg)](https://github.com/purelogiccode/XISOSharp/actions/workflows/ci.yml)
[![Docs](https://img.shields.io/badge/docs-GitHub%20Pages-blue)](https://purelogiccode.github.io/XISOSharp/)
[![Docsify](https://img.shields.io/badge/docsify-4.x-blueviolet)](https://docsify.js.org/)
[![Pages](https://github.com/purelogiccode/XISOSharp/actions/workflows/pages.yml/badge.svg)](https://github.com/purelogiccode/XISOSharp/actions/workflows/pages.yml)
[![Wiki sync](https://github.com/purelogiccode/XISOSharp/actions/workflows/wiki.yml/badge.svg)](https://github.com/purelogiccode/XISOSharp/actions/workflows/wiki.yml)
[![.NET](https://img.shields.io/badge/.NET-8%20%7C%209%20%7C%2010%20%7C%2011-512BD4)](https://dotnet.microsoft.com/)
[![NuGet](https://img.shields.io/nuget/v/XISOSharp.svg)](https://www.nuget.org/packages/XISOSharp/)
[![GitHub stars](https://img.shields.io/github/stars/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/stargazers)
[![GitHub contributors](https://img.shields.io/github/contributors/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/graphs/contributors)
[![Last commit](https://img.shields.io/github/last-commit/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/commits/master)
[![License](https://img.shields.io/badge/License-MIT-green)](https://github.com/purelogiccode/XISOSharp/blob/master/LICENSE)

**XISOSharp is the most advanced library for managing Xbox XISO/XDVDFS images.**
It is a pure C# implementation of [extract-xiso](https://github.com/XboxDev/extract-xiso)
build [`202609111233`](https://github.com/XboxDev/extract-xiso/releases/tag/build-202609111233) - the tool and library for creating, extracting, listing, inspecting, auditing, and rewriting
Xbox ISO (XISO / XDVDFS) disc images. It is a direct, byte-identical port of the original
C codebase into idiomatic managed C# - no native dependencies, no P/Invoke.

This documentation set is published twice from the same sources and covers the CLI, the .NET
library API, the XISO on-disk format, Xbox disc formats (XGD1/XGD2/XGD3/Hybrid, Redump images),
archival workflows, and `xdvdfs` parity:

- **GitHub Pages** — rendered with **Docsify** in a dark theme; the fixed **left sidebar**
  comes from `_sidebar.md`, served by `index.html` (`pages.yml` deploys `docs/`).
  The **DocFX API reference** is generated into `/api/` from the library XML docs and
  included in the same Pages deployment.
- **GitHub Wiki** — `wiki.yml` runs `sync-wiki.ps1`, which copies every page, generates
  `Home.md` from this index, and builds the wiki **side menu** `_Sidebar.md` from the same
  `_sidebar.md`, so both targets always share one navigation.

Both side menus list the same pages; relative page links work in either renderer.
The DocFX API link is absolute because the generated reference is published on Pages.

---

## Table of contents

> **Left menu:** the sidebar (`_sidebar.md`) is the canonical navigation for Pages and the wiki.
> The table below mirrors it for plain GitHub rendering.

### User guide

| Page | What it covers |
|---|---|
| [Getting Started](getting-started.md) | Installation, first extract/create/list, requirements |
| [CLI Reference](cli.md) | Every command, flag, mode, exit code, and batch behavior (incl. archival, xdvdfs, `disc-info`, `iso9660-info`, `--offset`/`--charset` compatibility aliases, `verify-dat`, `file-hashes`, `apply-skeleton`, `xex-image` and parallel collection verbs) |
| [Shell Completions & Man Page](shell-completions.md) | PowerShell/bash/zsh/fish completion and `xisosharp(1)` |
| [Validation](validation.md) | `validate` command, inline `--validate*` flags on conversions, directory/remap inputs, media-enable handling |
| [Redump & Disc Layouts](redump-workflows.md) | XGD offsets (incl. hybrid `0x89D80000`), video partitions, `--skip-sectors` / `--prepend-sectors` |
| [Archival Workflows](archival.md) | Redump lossless pipeline: `--video` / `--random` / `--seed` / `--wipe` / `--trim` / `--petrify` / `--update` / `--zar` / `--all` / `--best` / `--compress` / `rebuild` / `--security-sectors` |
| [Build-Image & Image-Spec](xdvdfs-compat.md#build-image) | Ordered `wax` remapping (`host/**:image/{1}`, `!negation`, `{n}` captures), `--dry-run`, `xdvdfs.toml` |
| [Compression (CISO)](compression.md) | `compress`/`decompress` (CISO DEFLATE v1 + LZ4 v2, `align` 0/1/2), `BlockDevice` stack |
| [Checksums](xdvdfs-compat.md#checksum) | SHA3-256 image checksum (`checksum`), per-file MD5/SHA-256 (`--md5`/`--sha256`), per-file sidecars (`file-hashes`/`verify-hashes`) and Redump DAT matching (`verify-dat`) |
| [XISO Format](xiso-format.md) | On-disk format: header, directory entries, AVL tree, ECMA-119, empty-dir `0x0000` sentinel |
| [FAQ](faq.md) | Frequently asked questions |

### Library API reference

| Page | What it covers |
|---|---|
| [DocFX API Reference](https://purelogiccode.github.io/XISOSharp/api/) | Generated API reference for every public type, member and overload |
| [Library Overview](library.md) | Architecture, packages, error handling, quick samples |
| [XisoReader](api-xisoreader.md) | Read/extract/list/audit/hash/checksum APIs (+ `IBlockDevice` overloads) |
| [XisoWriter](api-xisowriter.md) | Create/rewrite + remap (`build-image`) APIs |
| [Utilities & Types](api-utilities.md) | `Logger`, `GlobMatcher`/`WaxGlob`, `AvlTree`, `Constants`, `XisoRanges`, `XboxPrng`, `SecuritySectors`, `BlockDevice`, records, enums, exceptions |
| [xdvdfs Compatibility](xdvdfs-compat.md) | Block-device abstraction, CISO parity, remap semantics |

### Development

| Page | What it covers |
|---|---|
| [Building](building.md) | SDK requirements, build/publish, CI pipeline |
| [Testing](testing.md) | Test suite, TestData, public corpus, reference-tool comparison, BattleTests |
| [Benchmarks](benchmarks.md) | In-process BenchmarkDotNet baseline and reproducible extract-xiso/xdvdfs comparison |
| [Contributing](contributing.md) | Contribution workflow, code style, definition of done, PR guidelines |
| [Project History](project-history.md) | Completed releases, implemented baseline, reference oracles, upstream scan and progress log |
| [Troubleshooting](troubleshooting.md) | Common errors and how to resolve them |
| [Release Notes](release-notes.md) | What changed in each release |

---

## Feature highlights

- **Create** XISO images from a directory, with glob-based exclusion (`-X` via `GlobMatcher`/`WaxGlob`)
- **Pack to a fixed layout** (`--layout <file>`, `XisoLayoutSpec`): replay a `--sector-layout --json` or compact `path=sector` spec, placing matching files/tables at exact sectors and first-fitting the rest; overlaps, system-area placements, out-of-range extents and too-small extents fail before writing
- **Extract** full images, or single files/directories with `--copy-out` / `--unpack` (auto `llCompat`); resume interrupted runs with `--skip-existing` (`skip: <path>`); patch files or directories back in with `--copy-in` (keeps `.old` backup)
- **List** (`-l`), recursive **tree** (`-t`), volume **info** (`-i`), **hash** (`--md5` / `--sha256`), per-image **SHA3-256** `checksum`, read-only ISO9660 descriptor inspection (`iso9660-info`), XEX2 (`--xex-info`) and XBE (`--xbe-info`) executable info, 360 XDBF/XSRC `title-info`, and XBE logo/title/save image extraction (`--xbe-image`)
- **Rewrite** images into an optimized AVL layout (`-r`) + **validate** (`validate` / `--validate*`); outputs colliding with their inputs are refused (input==output guard)
- **Audit** (`-V`) deep integrity: header (5 offsets), tag `31337`, tree cycles, sector bounds, reserved `0x48`, empty `0x0000`
- **Repair** (`--repair`) fixable issues in place (reserved bits, tag, separators; `.old` backup, `--dry-run`) and **salvage** (`--salvage`) rebuilds of damaged images into fresh audited `.iso` — no reference tool does either
- **Disc coverage** — RAW `0x0`, **GLOBAL/XGD2** `0x0FD90000`, **XGD3** `0x02080000`, **Hybrid** `0x89D80000`, **XGD1** `0x18300000` (native) + arbitrary `--skip-sectors`/`--prepend-sectors`
- **Redump archival (XboxKit parity):** `--video`, `--random` (filler), `--seed` (XGD1 PRNG brute-force), `--wipe`, `--trim`, `--petrify` (skeleton + SHA-1), `--update` (XGD3 `su…`), `--zar` (ZArchive/zstd, `--jobs`/`--policy`), `--security-sectors <sectors.txt>` (rebuild only), aliases `--all`/`--best`/`--compress`, verb `rebuild` for lossless Redump ↔ XISO
- **xdvdfs parity:** `build-image` ordered `host/**:image/{0|1}` (`!` + `{n}` captures, `xdvdfs.toml`, `--dry-run`, `\:` colon escaping), `image-spec from`, **CISO** `compress`/`cso`/`decompress`/`uncso`/`decso` (DEFLATE v1 `0x80000000` + LZ4 v2, `align` 0/1/2, `--ciso-level`/`--ciso-version`/`--ciso-split`) with `CisoBlockDevice` random-access, `split`/`join`/`joinsplit` FATX parts, `IBlockDevice` (`File`/`Memory`/`Offset`/`Ciso`)
- **Containers:** read ISO, split ISO, CISO, CCI, GOD/SVOD and ZAR through one content/extension detection layer; list, extract and SHA-1 validate XBLA/XBLIG STFS packages; **convert an STFS package directly** to ISO/CISO/CCI/ZAR with `convert`/`XisoConverter` (streaming from the package file table without extracting a host directory; `XisoReader.Rewrite` keeps the extract-and-repack optimized-ISO path) — the package is left untouched
- Automatic `.xbe` **media-enable patching** (Boyer–Moore `E8 CA FD FF FF 85 C0 7D → EB`)
- Async APIs, `IProgress<ProgressInfo>` (`FileCount`/`DirCount`/`DirAdded`/`FileAdded`/`FileProgress`/`FinishedPacking`, with `FileAdded` also per written file and per-chunk `FileProgress` in extract mode), `CancellationToken` throughout
- Targets **.NET 8 / 9 / 10 / 11** with **C# 15**; strong-named; trim/AOT compatible; **left side menu** on Pages and the GitHub Wiki

## Quick start

```bash
# Extract an ISO to a directory
XISOSharp -d output_dir game.iso

# Create an ISO from a directory
XISOSharp -c source_dir

# List contents
XISOSharp -l game.iso
```

```csharp
// Library usage
using XISOSharp;

int result = XisoReader.Extract("game.iso", "output_directory", llCompat: false);
int result = XisoWriter.CreateXiso("source_directory", "output_directory",
    inRoot: null, sourceStream: null, out _, inName: "game.iso", progressCallback: null);
```

See [Getting Started](getting-started.md) for details.

## Project layout

Every project lives in its own top-level folder next to the solution file — the
library, the shipped executables, the verification harnesses and the sample all
sit at the repository root with no grouping folders.

| Project | Description |
|---|---|
| `XISOSharp` | Class library (NuGet package `XISOSharp`) — complete read/write engine |
| `XISOSharp.Cli` | Command-line tool `XISOSharp` and `XISOSharp.Cli` dotnet tool (extract-xiso-compatible flags) |
| `XISOSharp.Gui` | Avalonia desktop app (dark-only; in-process Explorer via `IXisoImage`, in-process conversion verbs with CLI fallback for the remaining verb panels) |
| `XISOSharpTester` | WPF GUI for batch regression testing against the reference C tool (Windows-only) |
| `XISOSharp.Tests` | xUnit test suite |
| `XISOSharp.Benchmarks` | BenchmarkDotNet benchmarks (AVL tree, Boyer-Moore, sector math + end-to-end pack/list/extract/hash/CISO/CCI/large-image I/O) |
| `XISOSharp.BattleTests` | CLI-vs-reference oracle harness (`extract-xiso` / `xdvdfs` / `xboxkit`) |
| `XISOSharp.Fuzz` | Mutation fuzzer (ISO/split/CISO/CCI/GOD/ZAR/STFS, copy-in planner, DAT XML/gzip, stream/device and unified adapters) |
| `XISOSharp.AotSmoke` | NativeAOT publish/run smoke check |
| `XISOSharp.TestDataGenerator` | Deterministic `TestData/` fixture and public synthetic corpus generator |
| `XISOSharp.Sample` | Library walkthrough console app |
| `References/` | Reference sources: `extract-xiso` build `202609111233` (`extract-xiso.c`, same internal version 2.7.1, empty-dir rewrite fix), xdvdfs 0.8.3, XboxKit 0.7 |
| `TestData/` | Fixtures used by tests and the output-comparison scripts |
| `XISOSharp.Tests/Fixtures/` | Checked-in `test_fixture.iso` snapshot reference (see [Testing](testing.md#test-suite)) |

## License

MIT — see [LICENSE](../LICENSE).
