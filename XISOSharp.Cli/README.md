# XISOSharp CLI (`XISOSharp.Cli`)

[![CI](https://github.com/purelogiccode/XISOSharp/actions/workflows/ci.yml/badge.svg)](https://github.com/purelogiccode/XISOSharp/actions/workflows/ci.yml)
[![NuGet XISOSharp.Cli](https://img.shields.io/nuget/v/XISOSharp.Cli.svg)](https://www.nuget.org/packages/XISOSharp.Cli/)
[![NuGet downloads](https://img.shields.io/nuget/dt/XISOSharp.Cli.svg)](https://www.nuget.org/packages/XISOSharp.Cli/)
[![.NET](https://img.shields.io/badge/.NET-8%20%7C%209%20%7C%2010%20%7C%2011-512BD4)](https://dotnet.microsoft.com/)
[![GitHub release](https://img.shields.io/github/v/release/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/releases/latest)
![Platform](https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20macOS-lightgrey)
![RIDs](https://img.shields.io/badge/RIDs-7-blue)
![Single-file](https://img.shields.io/badge/single--file-yes-blue)
![Trimmed](https://img.shields.io/badge/trimmed-yes-success)
[![extract-xiso parity](https://img.shields.io/badge/extract--xiso-2.7.1%20parity-blueviolet)](https://github.com/XboxDev/extract-xiso)
[![Downloads](https://img.shields.io/github/downloads/purelogiccode/XISOSharp/total)](https://github.com/purelogiccode/XISOSharp/releases)
[![Release date](https://img.shields.io/github/release-date/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/releases/latest)
[![GitHub stars](https://img.shields.io/github/stars/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/stargazers)
[![GitHub issues](https://img.shields.io/github/issues/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/issues)
[![GitHub contributors](https://img.shields.io/github/contributors/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/graphs/contributors)
[![Last commit](https://img.shields.io/github/last-commit/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/commits/master)
[![License](https://img.shields.io/badge/License-MIT-green)](https://github.com/purelogiccode/XISOSharp/blob/master/LICENSE)
[![Docs](https://img.shields.io/badge/docs-GitHub%20Pages-blue)](https://purelogiccode.github.io/XISOSharp/)

Command-line tool for creating, extracting, listing, and rewriting Xbox ISO (XISO) disc images. Ships as `XISOSharp(.exe)` (see [Install](#install) below).

This project is a direct conversion of the [extract-xiso](https://github.com/XboxDev/extract-xiso) CLI tool (reference build [202609111233](https://github.com/XboxDev/extract-xiso/releases/tag/build-202609111233)) from C to C#. It provides the same interface and produces byte-identical output for all operations, plus 40+ extra modes (Redump archival, xdvdfs parity, audit/repair/salvage, CISO/CCI, disc/DAT inspection, skeleton overlay, per-file hashes, checksums).

Version 2.3.0 is a minor release adding CLI versioned JSON/NDJSON reports,
multi-image extract/unpack destinations and mixed-container batch collection
verbs, `iso9660-info` (read-only ISO9660/ECMA-119 descriptors),
`--offset`/`--charset`/`--name-charset` compatibility mapping and direct
conversion stage options; the 2.2.0 publication of the CLI as the
`XISOSharp.Cli` .NET tool (`dotnet tool install --global XISOSharp.Cli`,
command `xisosharp`) and the 2.2.1 hardening fixes carry forward. The
`net8.0`/`net9.0` SourceLink pin stays at 10.0.403 so Release builds remain
warning-free. The 2.1.0 feature set adds **STFS-to-ISO conversion**
(`XISOSharp convert <package> <out.iso>`; direct streaming conversion now also
targets `.cso`/`.cci`/`.zar` through `XisoConverter`) and content-based STFS
detection, including packages misnamed `.iso`. Host-I/O diagnostics now recognize the FAT32 4 GB
limit. The tool still multi-targets .NET 8, .NET 9, .NET 10 and .NET 11 with
C# 15. Release bundles remain Windows `.zip`, Linux `.tar.gz` and macOS
`.dmg`, with the net11.0 executable. The 1.9.0 feature set carries forward:
`disc-info`,
`apply-skeleton`, `file-hashes`, `verify-dat`, `xex-image`, parallel collection
verbs, `--symlink-mode`, `--strict-names`, `--deterministic`, `--zar-level` and
actionable host-I/O diagnostics. The reviewed API cleanup removes the 1.x
StfsSharp facades; the CLI uses `StfsSharp` directly.

Reader probing also accepts rebuilt "sector-0" XISOs (volume descriptor at absolute offset 0, `DescriptorSector = 0`): extract/list/tree/info, `--filetime`, `--sector-layout`, `--ranges`, `--copy-in`, and ZAR packing all work on them. `rebuild` rejects them with a clear error — repack to the standard sector-32 layout first.

## Companion projects

- **[SimpleXisoDrive](https://github.com/purelogiccode/SimpleXisoDrive)** — read-only Dokan/FUSE drive that mounts ISO/CISO and GOD/SVOD sources through `XisoImage`/`XisoImageSource`, plus CHD and ZAR through their dedicated readers.
- **[XISO Studio](https://github.com/purelogiccode/XISOStudio)** — desktop converter/explorer with GOD/SVOD input, the title metadata panel and XBE logo/title/save previews.
- **[StfsSharp](https://github.com/purelogiccode/STFSSharp)**, **[CCISharp](https://github.com/purelogiccode/CCISharp)** and **[ZArchiveSharp](https://github.com/purelogiccode/ZArchiveSharp)** — the standalone reader/writer packages consumed by the CLI.

## Install

### .NET tool (recommended)

```bash
dotnet tool install --global XISOSharp.Cli
xisosharp -v

# update / uninstall
dotnet tool update --global XISOSharp.Cli
dotnet tool uninstall --global XISOSharp.Cli
```

The package is framework-dependent and targets `net8.0`, `net9.0`, `net10.0`
and `net11.0`; install a matching .NET runtime first. The command is
`xisosharp`.

### From source or release bundle

```bash
# Framework-dependent build (requires the .NET 11 SDK, pinned in global.json)
dotnet build XISOSharp.Cli -c Release
# bin: XISOSharp.Cli/bin/Release/net11.0/XISOSharp.Cli(.exe)

# Self-contained trimmed single-file (no runtime needed), renamed to XISOSharp(.exe)
./publish-cli.ps1
# binaries land in publish/<rid>/XISOSharp(.exe), ~14-16 MB each
# RIDs: win-x86, win-x64, win-arm64, linux-x64, linux-arm64, osx-x64, osx-arm64

# ... or one RID manually (single-file + trimmed come from the csproj defaults)
dotnet publish XISOSharp.Cli -c Release -f net11.0 -r win-x64 --self-contained
```

> [!TIP]
> Double-clicking `XISOSharp.exe` in Explorer prints the usage text and **keeps the
> window open** (`Press any key to exit...`) instead of flashing away. The pause only
> happens on an interactive no-argument launch — scripts, pipes, test hosts, and
> `XISO_NO_PAUSE=1` are never blocked.

## Automatic update checks

On every launch the CLI compares its version against the latest GitHub release
(at most one network request per 24 hours — the result is cached under
`%LocalAppData%/XISOSharp/update-check.json`). When a newer release exists you get
a stderr notice with the matching platform asset download URL
(`release_<version>_<rid>.<ext>`: Windows `.zip`, Linux `.tar.gz`, macOS `.dmg`;
e.g. `release_1.0.0_win-x64.zip`) and release notes URL, and on an interactive
console you are offered to open that download URL in your browser (falling back
to the release page when the asset is absent).

```text
[UPDATE] XISOSharp 1.0.3 is available (you have 1.0.2).
[UPDATE] Download: https://github.com/purelogiccode/XISOSharp/releases/download/1.0.3/release_1.0.3_win-x64.zip
[UPDATE] Release notes: https://github.com/purelogiccode/XISOSharp/releases/tag/1.0.3
Open the download URL in your browser now? [y/N]:
```

Skipped (no network, no output) for `-q`/`-Q`/`-v` runs and under test hosts.
Set `XISO_NO_UPDATE_CHECK=1` to disable the check entirely. The check never
fails the run and never files a bug report.

## Usage

```
XISOSharp [options] [-[lrx]] <file1.xiso> [file2.xiso] ...
XISOSharp [options] -c <dir> [name] [-c <dir> [name]] ...
XISOSharp validate <source.iso> <output.iso> [options]
    [--validate-checksums] [--validate-attrs] [--validate-deterministic-attrs] [--validate-layout] [--validate-timestamp]
XISOSharp rebuild <xiso|game.zar> [video.iso] [filler|seed] [su...] -o <redump.iso>
XISOSharp build-image [sourceDir] [output.iso] -m "host:image" [-f <toml>] [-O output] [-D|--dry-run]
XISOSharp image-spec from -O <out> -m "host:image" ... [specPath]
XISOSharp compress|cso|cci <sourceDir|image> [output] [--format cso|cci]
    [--ciso-level 0..9] [--ciso-version 1|2|auto] [--ciso-split bytes]
    [--cci-level 0..12] [--cci-split bytes] [--batch <dir>] [--jobs <n>]
    [--file-time <value>|--deterministic]
XISOSharp decompress|uncso|decso|uncci [--file-time <value>|--deterministic] <cso|cci|god>
    [output.iso] [--batch <dir>]
XISOSharp checksum [--batch <dir> [--batch-recursive]] [--jobs <n>] [--silent] <image> [images...]
XISOSharp hash [--batch <dir> [--batch-recursive]] [--jobs <n>] [--continue-on-error] <image> [images...] [--json]
XISOSharp verify-hashes <image> <hash-file> [--ignore-extra] [--json]
XISOSharp verify-hashes --batch <dir> [--batch-recursive] [--output-name <template>] [--skip-existing] [--continue-on-error] [--jobs <n>] [--json]
XISOSharp verify-dat <dat> <image|dir>... [--recursive|--batch [<dir>]] [--jobs <n>] [--continue-on-error] [--json]
XISOSharp file-hashes [--batch <dir>] [--output-name <template>] <image>... [-o <file>] [--algorithm sha1|sha256|md5] [--skip-existing] [--continue-on-error] [--jobs <n>] [--json]
XISOSharp xrd <image> [-o <out.xrd>] [--json] [--validate]
XISOSharp disc-info <image> [--json] [--sectors <sectors.txt>] [--dmi <DMI.bin>] [--ss <SS.bin>] [--skip-sectors <n>|--offset <n>]
    [--export-sectors <out.txt>] [--export-ss <out.bin>] [--export-dmi <out.bin>] [--dry-run] [--no-backup] [-y|-n]
XISOSharp iso9660-info <image> [--json] [--base-sector <n>]
XISOSharp dmi-info <file>... [--json] [--recursive]
XISOSharp ss-info <file>... [--json] [--recursive] [--sectors-out <out.txt>] [--dry-run] [--no-backup] [-y|-n]
XISOSharp clean-ss <file> [-o <out>] [--ssv2] [--fix] [--dry-run] [--no-backup]
XISOSharp repair-ss <file> [-o <out>] [--dry-run] [--no-backup]
XISOSharp rebuild-ss <raw2064> [-o <out>] [--dry-run] [--no-backup]
XISOSharp apply-skeleton <skeleton.xiso> <source-dir> -o <out.iso> [--hash <file>] [--strict-names]
XISOSharp xex-image <image> <path>|game.xex --type thumbnail -o <out.png>
XISOSharp split [--size <bytes|half>] [--output <base>] <image> [images...] [--batch <dir>]
XISOSharp join [--output <file>] <first.1.iso> [...]
XISOSharp convert [--validate*] [--remove-update] [--skip-sectors <n>] [--prepend-sectors <n>]
    [--file-time <value>|--deterministic] <src.zar|src.iso|xiso|img|cso|cci|god|stfs>
    <out.iso|out.cso|out.cci|out.zar> [--batch <dir> --format iso|zar]
```

Rules: flags must precede positional arguments (the first non-flag token ends option
parsing, except the first-token verbs above). Flags match exactly — combined shorts
like `-lr` are NOT supported. An unknown flag is treated as a filename; a *known*
flag in a filename slot fails fast (`must come before ISO filenames`). Help is `-h`
or `--help`; both exit 0, as does `-v`/`--version`; with no arguments usage is
printed and the tool exits 1.

## Modes (mutually exclusive; extract is the default)

| Flag | Description |
|---|---|
| `-c <dir> [name]` | Create an ISO from `<dir>` (optional `name` overrides output, may include a path; repeatable) |
| `--pack <input> [name]` | Pack a directory into an ISO, or repack an existing ISO in place (rewrite) |
| `-x` | Extract xiso(s) (explicit; the default mode) |
| `--unpack <file> [dest]` | Unpack the whole image (auto-named `./<game>/` when dest omitted). Supports `--batch <dir> [dest]` and `--output-name <template>` for multi-image unpacking. XBLA/XBLIG STFS packages unpack through their file table (`--jobs` accepted, sequential) |
| `-l` | List top-level entries (non-recursive); also `.zar` and XBLA/XBLIG STFS packages |
| `-t` | Tree — recursive listing with full paths, sizes, totals (ISO, `.zar`, STFS) |
| `-i <file> [path]` | Volume info + directory entry metadata (sector, size, attributes) |
| `--ls <file> [path]` | Flat directory listing, names only (mirrors `ls`) |
| `--md5 <file> [path]` / `--sha256 <file> [path]` | Hash files inside the image (whole image / directory / single file) |
| `--xex-info <file> <path>` | Xbox 360 XEX2 header (module flags, entry point, title ID, region, ...) plus XDBF/XSRC title name, publisher, developer, genre and description when present |
| `--xbe-info <file> <path>` | Original-Xbox XBEH header + certificate (title ID/name, media, region); `--json` adds `hasLogoBitmap` / `hasTitleImage` / `hasSaveImage` |
| `--xbe-image <file> <path> --type logo\|title\|save -o <out.png\|out.dds>` | Extract an XBE logo, `$$XTIMAGE` title image or `$$XSIMAGE` save image as PNG or DDS |
| `--copy-out <iso> <path> <dest>` | Copy a file or directory out of an image |
| `--copy-in <iso> <host> <path>` | Patch a host file or directory into an image (replace/add; directories merge recursively; writes `<iso>.old` unless `--no-backup`). Streams files in bounded 64 KiB buffers (non-seekable streams spool to a temp file; `.xbe` patching scans incrementally). Supports `--allow-grow`/`--grow` (append sectors and update volume descriptors when tightly packed), `--dry-run` (validate only) and `--symlink-mode follow\|skip\|reject`. Writes are transactional: host I/O errors or cancellation roll back changed ranges and growth even without a backup |
| `--remove <iso> <path> [--recursive]` | Remove a file or empty directory; `--recursive` removes a non-empty directory subtree. Freed extents are wiped and reusable |
| `--move <iso> <src> <dst>` (`--rename`) | Move/rename a file or directory inside an image; collisions and self-subtree moves are rejected |
| `--mkdir <iso> <path>` | Create an empty directory (`0xFF` sector table) in an image |
| `--set-attrs <iso> <path> <attrs> [--recursive]` | Set attributes (`ro,hid,sys,arc,nor,directory` or hex byte); reserved bits are masked and the directory bit is enforced |
| `-V <file1.xiso> ...` | Deep integrity audit: header, tree, sector bounds, cycles, attributes; prints `Optimized: yes/no` (the tag is reported, not required) |
| `--repair <file>` | Fix audit issues in place (reserved/empty attributes, tag, separator names, malformed table padding, zero-length empty-directory size; `.old` backup; `--dry-run` previews; `--no-backup` skips; `--json` adds structured `fixed`/`remaining`) |
| `--salvage <file>` | Rebuild reachable entries from a corrupt image, preserving masked attributes and emitting a structured skipped/corrupt manifest (`--repair-out` overrides output; `--salvage-manifest <file>` writes the manifest JSON; `--json` includes it) |
| `-r` | Rewrite as optimized ISO (byte-identical to `extract-xiso -r`) |
| `validate <src> <out>` | Validate conversion between two trees (+ `--validate*` flags; mismatch exits 2). Both sides accept ISO, CISO/CCI (single or split), split ISO sets, GOD, STFS packages, `.zar` and host directories |
| `checksum [images...]` / `--checksum` | SHA3-256 deterministic image checksum (`--silent` → hex only); ISO/ZAR/STFS tree hashes compare equal |
| `verify-dat <dat> <image\|dir>... [--recursive\|--batch [<dir>]]` | Plain/gzip/zip Redump/No-Intro/Logiqx XML DAT verification (`rom`/`disk`/`file`, namespaces, size + MD5/SHA-1/CRC32; `DOCTYPE` declarations ignored without external DTD/entity resolution, custom entities rejected); reports verified/ambiguous/not-in-DAT/missing entries, `--json`; directories scan supported images deterministically; `--batch <dir>`, `--jobs` and `--continue-on-error` report per-image errors. STFS packages are not sector images and report per-item errors (use `checksum`/`file-hashes` for STFS) |
| `file-hashes <image>...` | Generate per-file sidecars for ISO/split/CISO/CCI/GOD/STFS/ZAR (`--algorithm sha1\|sha256\|md5`, `-o <file>`, `--json`); `--batch <dir>`, `--output-name <template>`, `--skip-existing`, `--continue-on-error`, `--jobs` |
| `xrd <image> [-o <out.xrd>]` | Generate SabreTools-compatible XRD archival metadata (XGD type/wave, ringcode, XBE/XEX certificate, image/file/directory hashes and tables; `--validate`, `--json`; flag form `--xrd <out.xrd> <image>`) |
| `disc-info <image>` | XGD/Redump layout inspector: XGD type/wave, video/game partitions, validated PFI geometry/layer break, security sectors, DMI/SS sidecar discovery/validation and cross-validation warnings, lower-confidence sidecar fallback; exports `sectors.txt`/SS/DMI atomically (`--export-sectors`, `--export-ss`, `--export-dmi`, `--dry-run`, `--no-backup`, `-y`/`-n`; `--json`, `--sectors`, `--dmi`, `--ss`, `--skip-sectors`/`--offset`) |
| `iso9660-info <image>` | Read-only ISO9660/ECMA-119 descriptor inspector: boot record (El Torito catalog LBA), primary/supplementary volume descriptors (identifiers, geometry, root directory record, dates, escape sequences/Joliet), volume partition descriptors, terminator and warnings (`--json`, `--base-sector <n>`); descriptor-only boundary (no generic ISO9660/UDF/track-TOC reader) |
| `dmi-info <file>` / `ss-info <file>` | Parse DMI or full security-sector metadata (`--json`, `--recursive`; `ss-info --sectors-out <file>` exports validated `sectors.txt` atomically with dry-run/backup/overwrite protection) |
| `rebuild --rebuild-mode playable` / `--allow-missing-filler` | Lossy/playable rebuild: zero-fill missing filler/security sectors with explicit non-Redump warnings (`--allow-missing-video` writes game-partition XISO only) |
| `convert --remove-update` / `-s` | Exclude `$SystemUpdate` from converted ISO/CISO/CCI images and ZAR archives |
| `clean-ss` / `repair-ss` / `rebuild-ss` | Fixed-angle clean, challenge-table repair, or rebuild a 2048-byte SS from a raw 2064-byte lead-out sector (`--dry-run`, `--no-backup`, `-o`; `clean-ss` also `--ssv2`, `--fix`) |
| `apply-skeleton <skeleton> <dir> -o <out>` | Restore a `--petrify` skeleton from a source tree; verifies the optional `.hash` (`--strict-names`; `.hash` must cover every file) |
| `xex-image <image> <path> --type thumbnail -o <out.png>` | Export the XDBF `0x8000` thumbnail; a loose `.xex` is accepted |
| `title-info <image> [--json]` | Root `default.xbe`, `default.xex` or `default_mp.xbe` title metadata (name, ID, region, disc, version); Xbox 360 XDBF adds publisher/developer/genre/description/thumbnail presence. A GOD header or its `.data` folder, or a single-file XBLA/XBLIG STFS package, reports `XContent` name/ID/disc metadata |
| `stfs-info <package> [--validate] [--json]` | STFS package layout (`StfsPackageInfo`: blocks, file table, read-only format, file/directory counts, total size), XContent title fields and optional structured `StfsValidationReport` |
| `god-info <header\|.data> [--json]` | GOD/SVOD volume layout (`GodVolumeInfo`: header/data paths, data files/blocks, starting block, enhanced GDF, length, parts) plus XContent title metadata |
| `verify-hashes <image> <hash-file>` | Verify `--petrify`/`file-hashes` sidecars; MD5 (32), SHA-1 (40) and SHA-256 (64) digests are auto-detected. `--batch <dir> [--output-name <template>]` verifies companion sidecars; `--skip-existing` treats missing sidecars as skipped; `--continue-on-error`/`--jobs` supported |
| `split` / `join` (`joinsplit`) | Split into `<base>.1.iso`… parts / reassemble (`--size`, `--output`, `--batch`; default size `0xFF000000`, 4 GiB − 16 MiB). Overwrite (`-y`) replaces all existing numbered parts, including stale higher-numbered parts from an earlier split |
| `--filetime <image>` / `--set-filetime <image> <value>` | Show / set the FILETIME volume field |
| `--sector-layout <image>` | Full sector map: volume summary, per-file extents, used/free ranges |
| `--ranges <image>` | System (bone) vs file sector ranges (inclusive spans) |
| `--is-optimized <image>` | Print whether the image carries the optimized tag (supports `--skip-sectors`) |
| `--batch <dir>` (+ `--batch-recursive`) | Process supported images (`.iso`/`.xiso`/`.img`/`.cso`/`.cci`/`.zar`/`.stfs`, split sets collapsed to `.1`) for extract/`--unpack`/list/tree/rewrite/audit/checksum/hash/file-hashes/verify-hashes/verify-dat (full-image `hash`/`verify-dat` report STFS as per-item errors), or the verb's inputs (`compress`/`decompress`/`convert`/`split`) |
| `compress` (`cso`, `cci`) / `decompress` (`uncso`, `decso`, `uncci`) | CISO v2 LZ4 (default) / v1 DEFLATE, CCI LZ4 and GOD/SVOD round-trip (`--format`, `--ciso-*`, `--cci-*`, `--batch`); image inputs preserve volume FILETIME, directory compression accepts `--file-time`/`--deterministic`, decompression can override the output FILETIME |
| `convert` | Direct streaming conversion matrix: plain/split ISO, CISO, CCI, GOD/SVOD, ZAR and STFS sources to `.iso`/`.cso`/`.cci`/`.zar` without a host directory; applies `--skip-sectors`, `--prepend-sectors`, `--remove-update`, `--file-time`/`--deterministic` and inline `--validate*`; preserves source FILETIME where representable (ZAR synthesizes deterministic 0 and rejects non-zero time/prepend); `--batch --format iso\|zar` for whole directories |
| `build-image` / `image-spec` | xdvdfs-parity ordered packing from globs / TOML spec generation |
| `--video` / `--random` / `--seed` / `--wipe` / `--trim` / `--petrify` / `--update` / `--zar` | Redump archival verbs (`--jobs`/`--policy` for `--zar`; `--all`/`--best`/`--compress` aliases; `--security-sectors` for rebuild) |
| `rebuild` | Rebuild a lossless Redump image from components (`-o <redump.iso>`) |

## Options

| Flag | Description |
|---|---|
| `-d <directory>` | Extract: output directory. Rewrite: directory for the rewritten ISO |
| `-D` | Rewrite: delete old xiso after processing. `build-image`: dry-run alias |
| `-h` | Print help and exit (the ONLY help flag) |
| `-m` | Disable automatic `.xbe` media-enable patching (create/rewrite/apply-skeleton; not recommended) |
| `-n`, `--no` | Never overwrite: refuse when an output exists (cannot combine with `-y`) |
| `-y`, `--yes` | Always overwrite without prompting |
| `-o <filename>` | Custom output filename (rewrite/rebuild/compress); relative or rooted paths used as-is. Stays the output flag; the extract-xiso #33 offset alias is `--offset`/`--skip-sectors` |
| `-q`, `--quiet` | Quiet (suppress non-error output) |
| `-Q` | Silent (suppress all output; short-only because `--silent` is the established checksum-only flag) |
| `-s` | Skip `$SystemUpdate` folder (create: implies `-X "**/$SystemUpdate/**"`) |
| `-v`, `--version` | Print the version banner plus XISOSharp/CCISharp/ZArchiveSharp/runtime/commit details and exit |
| `-X <glob>` | Create mode only: exclude files/dirs by glob (repeatable; `/` separator, case-insensitive) |
| `--skip-sectors N`, `--offset N` | Filesystem starts N sectors into the file (Redump video partition); extract/list/tree/rewrite/unpack/filetime/decompress/disc-info/convert; not checksum/hash/file-hashes/verify-hashes/verify-dat/STFS. `--offset` is the extract-xiso #33 compatibility alias |
| `--prepend-sectors N` | Write N empty sectors before the filesystem (create/rewrite/decompress/convert except ZAR) |
| `--layout <file>` | Create/`--pack`/`build-image`: pack at fixed sectors from a `--sector-layout --json` file or a `path=sector` text spec; unlisted entries are first-fit |
| `--preserve-attrs` | Rewrite: keep source RO/HID/SYS/NOR bits instead of DIR/ARC defaults |
| `--file-time <value>` | Fixed volume FILETIME on create/pack/build-image, directory `compress`, `decompress`, and `convert` to ISO/CISO/CCI (ISO-8601, decimal, `0x` hex, `now`, `0` = deterministic); ZAR accepts only `0`/omitted |
| `--deterministic` | Alias for `--file-time 0`; accepted for create, `--pack`, rewrite, directory `compress`, `decompress`, every `convert` target (ZAR is inherently deterministic) and `build-image` |
| `--strict-names` | Fail before writing when a component exceeds the Xbox 42-character limit or is outside Latin-1 (default warns). Conflicts with create `--name-policy sanitize\|auto-rename` |
| `--skip-existing` | Extract/unpack/copy-out: skip files already on disk with matching sizes (resume). Batch conversions/file-hashes: skip sources whose complete output/sidecar exists (stale higher-numbered split parts are replaced on overwrite; split CCI output must cover the full logical source length before it is skipped); verify-hashes batch skips missing sidecars |
| `--continue-on-error` | Extract/unpack/copy-out: log per-file failures and continue (still exits non-zero). Batch verbs: keep converting after a failure; file-hashes/verify-hashes/verify-dat report per-item errors. STFS extraction is whole-call upstream and rejects this flag |
| `--name-policy <p>` | Extract/unpack: `reject` (default), `sanitize` (collision-safe `~N`), `skip` (omit unsafe entry/subtree). Create/pack/copy-in: `warn` (default), `sanitize` (replace unsupported chars with `_`, truncate to 42 preserving extension), `auto-rename` (sanitize + collision-safe `~N`). |
| `--charset <latin1\|cp1252>` (`--name-charset`) | XDVDFS name mapping for extract/unpack/copy-out and create/pack-directory/copy-in: `latin1` (default) or `cp1252` (Windows-1252 `0x80..0x9F` printable characters such as the euro sign); `--strict-names` uses this mapping. ZAR/STFS names are already Unicode |
| `--delete-source` | Batch verbs only: delete each source after a successful conversion (requires `-y`; refused with `-n`; split sets delete every part) |
| `--output-name <template>` | Name multi-image outputs/folders from `{name}`/`{stem}`, `{index}`, `{ext}` and `{format}` (`tree` for extract/unpack, `hash` for sidecars, output extension for conversions; e.g. `"{name}.xiso.{format}"`). Extract/unpack multi-image runs with a shared destination create one per-image folder and reject colliding destinations before writing |
| `--no-backup` | Skip the `.old` backup (copy-in, mutation verbs, repair, sidecar exports/SS transforms) |
| `--dry-run` | Preview `--repair` fixes, validate `--copy-in`/mutation verbs, or preview `disc-info`/`ss-info` sidecar exports without writing |
| `--allow-grow` / `--grow` | With `--copy-in` or mutation verbs, append sectors when data/tables do not fit free ranges and update volume descriptors |
| `--recursive` | With `--remove`, delete a non-empty directory subtree; with `--set-attrs`, apply to all descendants |
| `--repair-out <path>` | Salvage output override (salvage only) |
| `--salvage-manifest <path>` (`--manifest`) | Write the standalone salvage manifest JSON (salvage only) |
| `--validate` / `--validate-checksums` / `--validate-strict` / `--validate-attrs` / `--validate-deterministic-attrs` / `--validate-layout` / `--validate-timestamp` / `--validate-report <file>` | Inline conversion validation (works with `validate`, `-r`, `-c`/`--pack`, `convert`, `build-image`, `compress`, `decompress`, `rebuild`, and `--wipe`/`--trim`/`--zar`); policy checks are opt-in and issues carry structured details; mismatch exits 2 |
| `--ciso-level 0..9` / `--ciso-version 1\|2\|auto` / `--ciso-split <bytes>` | CISO codec options (compress only) |
| `--format cso\|cci` / `--cci-level 0..12` / `--cci-split <bytes>` | CCI output and codec options (compress only): `0` stores raw, `1..9` use fast LZ4, `10..12` use managed LZ4-HC. |
| `--jobs <n>` / `--policy <skip\|overwrite\|auto-rename>` | Parallel + overwrite handling for `--zar`; batch verbs accept `--jobs 1..64`; single-file CISO/CCI `compress` accepts `--jobs 1..64` for sector compression (byte-identical output); extract (`-x`), `--unpack` and `--copy-out` accept `--jobs 1..64` to copy independent files in parallel (ZAR parallel; STFS unpack/--copy-in sequential); multi-image `checksum`, `hash`, `file-hashes`, `verify-dat`, `verify-hashes`, `-V`, `-l`, `-t`, `-r` and `validate` workflows process images in parallel with identical output |
| `--symlink-mode <follow\|skip\|reject>` | Link policy for `-c`, `--pack`, `--copy-in`, `build-image` and `apply-skeleton` (`follow` is the historical behavior) |
| `--zar-level <1..22>` | zstd level for `--zar`, `--compress` and `convert --format zar` (default 6 stays byte-identical) |
| `--security-sectors <file>` (`--sectors`) | Rebuild-only security-sector range override |
| `-f <toml>` / `-m "host:image"` (`--map`) / `-O <out>` (`--output`) | `build-image`/`image-spec` inputs |
| `--json` | Versioned (`schemaVersion: 1`) machine-readable output for read-only verbs, validation, checksums/hashes, container conversions, batch operations, and mutating main verbs (extract/unpack, rewrite, create, copy-in/out, repair/salvage, audit). JSON on stdout, human logs on stderr |
| `--progress-json` | NDJSON progress events (`schemaVersion: 1`, `command`, `event` `item`/`summary`, `index`, `total`, `source`/`output`/`status`/`exitCode`/`error`) on stdout; human logs on stderr |
| `--salvage-manifest <file>` | Write the standalone salvage manifest JSON (carried, skipped/corrupt manifest entries, output issues); `--manifest` alias |
| `--report-json <file>` | Write the final versioned JSON report to `<file>` (`-` = stdout), keeping stdout free for `--progress-json`; human logs on stderr |
| `--deep` / `--verify-data` | With `-V` audit: read every file extent, detect sector overlaps/truncation and print per-file SHA-256 hashes |
| `--petrify-hash <sha1\|sha256\|md5>` | Sidecar hash algorithm for `--petrify` (alias `--petrify-algorithm`; default `sha1`) |

## Exit codes

| Code | Meaning |
|---|---|
| `0` | Success; `-h`; `-v`; `validate` passed; audit passed; empty image (`ErrIsoNoFiles` is success) |
| `1` | Any error: usage, flag values, mode conflicts, open failures, invalid ISO |
| `2` | Validation mismatch (`validate` command or an inline `--validate*` conversion) |

## Examples

```bash
# Extract / list / audit
XISOSharp -d ./out game.iso
XISOSharp --unpack game.iso ./out
XISOSharp -t game.iso
XISOSharp -V game1.iso game2.iso

# Resume an interrupted unpack
XISOSharp --skip-existing --unpack game.iso ./out

# Create (skip updates + temp files, custom name)
XISOSharp -s -X "**/*.tmp" -c ./game_files custom.iso

# Pack / repack / rewrite
XISOSharp --pack ./game_files
XISOSharp --pack game.iso
XISOSharp -r --validate --validate-strict game.iso

# Redump-style round-trip (game partition at the XGD2 offset)
XISOSharp -c --prepend-sectors 129824 ./game_files redump.iso
XISOSharp --skip-sectors 129824 -d ./out redump.iso

# Copy out / patch in / hashes / headers
XISOSharp --copy-out game.iso /media ./media_out
XISOSharp --copy-in game.iso ./my-config.ini /config.ini
XISOSharp --copy-in game.iso ./mods /mods
XISOSharp --sha256 game.iso
XISOSharp --xbe-info game.iso /default.xbe
XISOSharp title-info game360.iso
XISOSharp --xbe-image game.iso /default.xbe --type title -o title.png

# Sector map, sector ranges, optimized-tag probe
XISOSharp --sector-layout game.iso
XISOSharp --ranges game.iso
XISOSharp --is-optimized game.iso

# Repack at an existing image's sector layout (JSON or path=sector text)
XISOSharp --sector-layout --json game.iso > game.layout.json
XISOSharp -c ./game_files game.iso --layout game.layout.json
XISOSharp --pack ./game_files game.iso --layout layout.txt

# Batch a folder of ISOs
XISOSharp --batch ./isos -d ./extracted
XISOSharp -r --batch ./isos --batch-recursive

# Archival (Redump) - plain ISOs only; decompress/convert/join containers first
XISOSharp --video game.redump.iso
XISOSharp --best game.redump.iso
XISOSharp --zar -o game.zar game.iso
XISOSharp rebuild x.iso video.iso filler.bin su20076000_00000000 -o rebuilt.redump.iso

# xdvdfs parity
XISOSharp build-image ./src -m "bin:/" -m "assets/**:/assets/{1}" -O out.iso
XISOSharp compress game.iso game.cso --ciso-level 9
XISOSharp decompress game.cso game.iso
XISOSharp compress --format cci game.iso game.cci --cci-split 0
XISOSharp decompress game.1.cci game.iso
XISOSharp checksum game.iso
XISOSharp checksum game.zar
XISOSharp checksum game.stfs
XISOSharp validate --validate-checksums game.zar game.iso
XISOSharp convert game.zar game.iso
XISOSharp -l game.stfs                        # XBLA/XBLIG STFS package
XISOSharp -x -d game game.stfs                # extract the package file table
XISOSharp -l "4D5307E6"                       # GOD header (or its .data folder)
XISOSharp decompress "4D5307E6" game.iso      # GOD -> ISO
XISOSharp convert "4D5307E6" game.cci         # GOD -> CCI
XISOSharp split --size half --output base game.iso
XISOSharp join --output rejoined.iso base.1.iso

# Batch container conversion
XISOSharp compress --batch ./isos --format cci --cci-split 0 -y
XISOSharp decompress --batch ./compressed --skip-existing -y
XISOSharp convert --batch ./isos --format zar -y
XISOSharp split --batch ./isos --size half -y
XISOSharp compress --batch ./isos --output-name "{name}.xiso.{format}" --jobs 4 -y
XISOSharp compress --batch ./isos --delete-source -y   # delete sources after success

# Multi-image extract / unpack naming (per-image folders under a shared -d)
XISOSharp -x -d ./out --output-name "{index}-{name}" ./isos/a.iso ./isos/b.iso
XISOSharp --unpack --batch ./isos --output-name "{name}" ./out

# Compatibility aliases and charset boundary
XISOSharp --offset 129824 -x -d ./out game.redump.iso
XISOSharp --charset cp1252 -c ./src game.iso
XISOSharp iso9660-info --json --base-sector 0 video-partition.iso

# Machine-readable output (stdout JSON, stderr logs)
XISOSharp -i --json game.iso
XISOSharp -l --json game.iso | ConvertFrom-Json
XISOSharp checksum --json game.iso game.cci
XISOSharp checksum --batch ./isos --json --jobs 2
XISOSharp file-hashes --batch ./isos --output-name "{name}.{format}" --json
XISOSharp verify-hashes --batch ./isos --output-name "{name}.{format}" --skip-existing --json
XISOSharp validate --json game.iso rewritten.iso
XISOSharp compress game.iso game.cso --progress-json --report-json report.json
XISOSharp -v --json
```

## Full reference

Every mode, option matrix, restriction table, and deep-dive lives in the
[CLI Reference](../docs/cli.md). New additions beyond `extract-xiso` (audit,
repair/salvage, unpack/batch/pack, copy-in/out, hashes, XEX/XBE parsing,
Redump archival, xdvdfs parity) are listed there and in the
[main README](../README.md#using-the-cli).

## License

MIT
