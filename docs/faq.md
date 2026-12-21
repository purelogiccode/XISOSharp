# FAQ

Frequently asked questions about XISOSharp, XISO images, and Xbox disc formats.

## General

**What is XISO / XDVDFS?**

XISO (XDVDFS — Xbox DVD Filesystem) is the filesystem used on Xbox game discs. It is a
simple, sector-based filesystem with an AVL-tree directory structure — see
[XISO Format](xiso-format.md).

**Is XISOSharp a wrapper around the C tool?**

No. It is a **pure C# port** of `extract-xiso.c` (reference build `202609111233`) — no native code, no P/Invoke.
The C sources under `References/` are used only for cross-checking during development.

**Is the output byte-identical to the original extract-xiso?**

Yes, by design. The port reproduces the C tool's algorithms exactly (including AVL
rebalancing and directory layout), and the oracle-gated interop tests plus the
battle harness continuously verify SHA-256 equality of outputs. Rewrites (`-r`) are additionally
SHA-256-verified byte-identical against real Redump dumps by the
[XISOSharp.BattleTests](testing.md#the-cli-battle-harness) harness (list, extract,
and rewrite vs `extract-xiso.exe`; `checksum`/`md5`/`unpack`/`pack`/`cso` vs
`xdvdfs.exe`; `petrify`/`video`/`random`/`seed`/`trim`/`wipe`/`zar`/`rebuild` vs
`xboxkit.exe`). One deliberate divergence is opt-in: `--preserve-attrs` keeps the
source dirent attribute bits (RO/HID/SYS/NOR) on rewrite, where extract-xiso always
re-encodes files as Archive (`0x20`) — see [XISO Format › Attributes](xiso-format.md#attributes).

**Which disc formats are supported?**

RAW (bare XISO), GLOBAL, XGD2, XGD3, XGD2-Hybrid, and XGD1 — detected
automatically and reported by friendly name (`VolumeInfo.DiscFormat`, the
`-i` `Disc Format:` line). Redump images
with a video partition are supported via `--skip-sectors` / `--prepend-sectors` (see
[Redump & Disc Layouts](redump-workflows.md)).

Rebuilt "sector-0" XISOs (volume descriptor at absolute offset 0, no 32-sector pad)
are also accepted by every reader and reporter as `DiscLseek = 0` /
`DescriptorSector = 0`; writers still emit the standard sector-32 layout.

## Usage

**Why does `extract-xiso` say a Redump image is invalid?**

Redump dumps contain a video partition followed by the game partition. If the game
partition sits at a nonstandard offset, auto-detection can fail. Find the offset and
use `--skip-sectors`:

```bash
XISOSharp --skip-sectors 129824 -d ./out dump.iso    # XGD2-style offset
```

**Do I need `--skip-sectors` for every Redump image?**

Only when the game partition is not at one of the probed offsets (RAW, `0x0FD90000`,
`0x02080000`, `0x18300000`). Many dumps are detected automatically.

**What does `-s` do exactly?**

`-s` skips `$SystemUpdate` entries. During **create** it is implemented as the exclude
pattern `**/$SystemUpdate/**` (matches entries named exactly `$SystemUpdate`); during
**extract/rewrite** it filters `$SystemUpdate` paths while reading (substring match).

**How do I exclude files when creating an image?**

Use the repeatable `-X` flag with glob patterns:

```bash
XISOSharp -X "**/*.tmp" -X "**/node_modules/**" -c ./game_files
```

Patterns without a `**/` prefix match only at the root. See
[CLI Reference](cli.md#exclude-patterns).

**Why is my ISO "already optimized"?**

The image carries the optimized tag (`in!xiso!2.7.1 (01.11.14)` at offset 31337),
which means it was already rewritten by an extract-xiso-family tool. Rewrite mode skips
such images because there is nothing left to optimize.

**How do I resume an interrupted extraction?**

Re-run the same command with `--skip-existing` (extract, `--unpack`, or
`--copy-out`; pairs with `--batch`):

```bash
XISOSharp --skip-existing --unpack game.iso ./out
```

Files already on disk with matching sizes are skipped (`skip: <path>`); missing or
short files are written. XISO stores no per-file timestamps, so size is the match
signal. See [CLI Reference](cli.md#resume-interrupted-unpacks).

**My image is corrupt. Can XISOSharp fix it?**

Often, yes — diagnose with the deep audit, then repair or rebuild:

```bash
XISOSharp -V game.iso            # list every issue found
XISOSharp --repair game.iso      # patchable issues, in place (+ .old backup)
XISOSharp --salvage game.iso     # rebuild game.salvaged.iso from reachable entries
```

`--repair` fixes reserved attribute bits, a missing optimized tag, and path
separators in filenames. `--salvage` carries every entry still reachable
through truncation or structural damage into a fresh image and reports
`Carried:` vs `Dropped:`. See
[Troubleshooting](troubleshooting.md#recovering-a-corrupt-image--v---repair---salvage).

**How do I replace a file inside an ISO without rebuilding it?**

Use `--copy-in` (the reverse of `--copy-out`): it patches a host file, or
recursively merges a host directory tree, into the image in place, replacing
matching files when they exist and adding new files/directories otherwise:

```bash
XISOSharp --copy-in game.iso ./my-config.ini /config.ini
XISOSharp --copy-in game.iso ./mods /mods
```

A `game.iso.old` backup is kept unless `--no-backup` is passed. Host
name/type conflicts and out-of-space errors are validated before anything is
written. See [CLI Reference](cli.md) and [CopyIn](api-xisoreader.md#copyin).

**Why does rewrite/compress refuse with "is the same file as the input"?**

An output pointing back at its own input is refused (exit 1) to prevent silent data
loss — e.g. `-r -o game.iso game.iso`, or a `rebuild -o` naming a component. Omit
`-o` to rewrite in place, or choose another name. See
[CLI Reference](cli.md#inputoutput-safety-guard).

**What is the 4 GB limit?**

The on-disk file-size field is a 32-bit unsigned integer, so individual files cannot
exceed 4,294,967,295 bytes (~4 GB). Larger files throw `XisoFileTooLargeException`.

## Library

**Which .NET versions does the library support?**

`net8.0`, `net9.0`, `net10.0` and `net11.0` with C# 15. The CLI multi-targets
the same frameworks (the release bundle ships net11.0) and can be published
self-contained for any platform (see [Building](building.md#publish)).

**Is the library thread-safe?**

The engine uses thread-static scratch buffers, so independent operations on different
threads are safe. `CreateXiso`/`PackFromDirectory` resolve the source to absolute host
paths and keep their progress state per call, so concurrent creates run independently
and never change the process working directory; a caller-supplied `inRoot` is resolved
once against the caller's CWD. `Extract`/`UnpackImage` likewise resolve entry paths
through a `LocalFilesystem` rooted at the output directory, so concurrent extracts are
independent too; `UnpackImage(..., IFilesystem)` targets a custom store.

**How do I suppress console output from the library?**

```csharp
Logger.Quiet = true;      // suppress normal output
Logger.RealQuiet = true;  // suppress everything, including errors
```

You can also redirect `Logger.Out` / `Logger.Error` to any `TextWriter`.

**What does `llCompat` mean?**

It selects the directory right-offset calculation: `true` for legacy
linked-list-compatible images (not written by extract-xiso-family tools), `false` for
optimized images. The CLI chooses automatically via the optimized tag.

## Format

**Are filenames UTF-8?**

No. XDVDFS filenames are **byte strings** (Windows-1252 / Latin-1). XISOSharp reads and
writes them with a Latin-1 encoding by default so every byte round-trips; names
containing `.`, `..`, `/`, or `\` are rejected on read. Pass `--charset cp1252` (or
`--name-charset cp1252`; library `UnpackOptions.NameCharset` /
`XisoPatchOptions.NameCharset` and the `XisoWriter` charset overloads) to map
printable Windows-1252 bytes `0x80..0x9F` (euro sign, smart quotes, ...) at the
host-name boundary. ZAR/STFS names are already Unicode and are unaffected.

**What is the optimized tag for?**

It marks an image as having the optimized AVL directory layout so readers can skip the
legacy linked-list compatibility path. It is a 24-byte marker at byte offset 31337.

**Why are empty directories one sector of 0xFF?**

The format has no explicit empty-directory marker; an empty directory table is written
as a single 0xFF-filled sector with a table size of 2048 bytes, and readers detect the
leading `0xFFFF` as "end of table".

**Does XISOSharp support split ISOs (.iso.001, …)?**

Numbered `.001`-style spans are out of scope, but XISOSharp splits and
reassembles its own FATX-friendly parts: `split` cuts a plain ISO into
sector-aligned `<base>.1.iso`, `<base>.2.iso`, … parts and `join` concatenates
them back bit-for-bit (`XisoReader.SplitXiso` / `JoinSplitXiso`). Split CISO
input (`.1.cso`, …) is read transparently everywhere.

## Misc

**Where is the C# code different from the C original?**

Only additively: new CLI flags and verbs (`-t`, `-i`, `-V`, `-o`, `--ls`,
`--copy-out`, `--copy-in`, `--no-backup`, `--md5`, `--sha256`, `-X`,
`--skip-sectors`/`--offset`, `--prepend-sectors`, `--charset`/`--name-charset`,
`--quiet`, `iso9660-info`, `--skip-existing`,
`--continue-on-error`, `--xex-info`, `--xbe-info`, `--filetime`,
`--set-filetime`, `--file-time`, `--repair`, `--dry-run`, `--salvage`, `--repair-out`,
`validate`/`--validate*`, `split`/`join`/`joinsplit`, Redump verbs
`--video`/`--random`/`--seed`/`--wipe`/`--trim`/`--petrify`/`--update`/`--zar`/`--jobs`/`--policy`/`rebuild`
and aliases, xdvdfs verbs `build-image`/`image-spec`/`compress`/`cso`/`decompress`/`uncso`/`decso`/`checksum`/`--checksum`/`--silent`),
the deep audit plus in-place repair and salvage rebuild (no reference tool
does these), XBE/XEX executable parsing, friendly disc-layout identity, the
input==output safety guard, misplaced-flag
diagnostics, `-d` tolerance for batch-script artifacts (trailing separators,
UNC paths, spaces), unpack resume (`UnpackOptions`), per-file extraction
errors with entry/sector/size context plus `--continue-on-error`
(`ExtractFileException`), GUI drag-and-drop, async
APIs, progress callbacks, a public stream-based read API (`OpenImageStream` +
`Stream` overloads of `Extract`/`UnpackImage`/`List`/`Tree`/`DecodeXiso`), and a
public library surface. Core algorithms are unchanged.

**Where can I report bugs or request features?**

Open an issue on the repository. The open research epics are listed under
[Areas to contribute](contributing.md#areas-to-contribute).

See also: [Getting Started](getting-started.md) · [CLI Reference](cli.md) ·
[Troubleshooting](troubleshooting.md)
