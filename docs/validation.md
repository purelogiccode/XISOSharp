# Validation

XISOSharp can verify that a conversion (Redump → XISO, rewrite, directory pack,
container/ZAR/STFS/GOD conversion) produced a correct image by comparing the source
and output **file trees**. This is exposed as a standalone command and inline on
conversion commands.

- [Standalone `validate` command](#standalone-validate-command)
- [Inline validation on conversions](#inline-validation-on-conversions)
- [Directory and remapped inputs](#directory-and-remapped-inputs)
- [What is compared](#what-is-compared)
- [JSON report](#json-report)
- [Exit codes](#exit-codes)
- [Examples](#examples)

## Standalone `validate` command

The `validate` command compares two existing trees and must be the **first**
token on the command line (it does not start with `-`):

```bash
XISOSharp validate <source> <output> [--validate-checksums] [--validate-strict]
    [--validate-attrs] [--validate-deterministic-attrs] [--validate-layout]
    [--validate-timestamp] [--validate-report <file>]
```

| Flag | Effect |
|---|---|
| `--validate-checksums` | Additionally verify SHA-256 per file (reads all file data twice; slower). Implies `--validate`. |
| `--validate-strict` | Retained for parity (mismatches exit 2 with or without it). Implies `--validate`. |
| `--validate-attrs` | Compare entry attribute bytes (reserved bits masked) for files and directories present on both sides; a host directory source uses the canonical writer defaults (`0x10` directory, `0x20` file). |
| `--validate-deterministic-attrs` | Require every output entry to use canonical deterministic attributes (directory `0x10`, file `0x20`, no RO/HID/SYS/NOR bits). |
| `--validate-layout` | Inspect each image side for overlapping file/directory-table sector extents and compare internal free-sector gaps between source and output (leading/trailing free space is ignored so Redump vs game-partition XISO compares cleanly). |
| `--validate-timestamp` | Compare the volume-descriptor FILETIME between source and output images. |
| `--validate-report <file>` | Write the result as a JSON report. Implies `--validate`. |
| `-q` / `-Q` | Apply as usual. |

Library callers can also set `XisoValidationOptions.ExpectedVolumeFileTime` to
assert an exact output volume FILETIME (for example `0` for deterministic
images); it reports a timestamp mismatch when the output side has no valid
volume descriptor (host directories, STFS or ZAR). `VerifySectorGaps` can be
set independently of `VerifySectorLayout`.
All policy checks are opt-in; the default comparison remains file/directory
paths, sizes, empty directories, and optional checksums.

Either side may be:

- a Redump image (game partition auto-detected at its known offset) or an ordinary XISO;
- a CISO/CCI container (single or split) or split plain-ISO set, read through the
  decompressed view;
- a GOD/SVOD container (header or `.data` folder);
- a single-file XBLA/XBLIG **STFS package**;
- a **ZArchive (`.zar`)**, hashed directly from its name tree (no extraction);
- a **host directory**, walked as a 1:1 tree (see
  [Directory and remapped inputs](#directory-and-remapped-inputs)).

## Inline validation on conversions

Append `--validate`, `--validate-checksums`, `--validate-strict` or
`--validate-report <file>` to a conversion command to validate its output
immediately. The flavor flags imply `--validate`, a mismatch exits `2`, and an
unreadable/unsupported validation exits `1`.

| Command | Source → output validated |
|---|---|
| `-r` rewrite, `--pack <iso>` | source image (`.old`) → rewritten image |
| `-c <dir>`, `--pack <dir>` | source directory → created image (`-X`, `-s` and `--symlink-mode` are mirrored) |
| `build-image` | remapped source tree derived from the map rules → output image |
| `convert` (single and `--batch`) | source ISO/split/CISO/CCI/GOD/STFS/ZAR → output ISO/CSO/CCI/ZAR (`--skip-sectors`, `--remove-update` and output `--prepend-sectors` mirrored) |
| `compress` (`cso`, `cci`), `decompress` (`uncso`, `decso`, `uncci`) (single and `--batch`) | source (directory/image/container) → output container/ISO |
| `rebuild` | source XISO/ZAR → rebuilt Redump image |
| `--wipe`, `--trim`, `--zar` (and aliases `--best`/`--all`/`--compress`) | each complete file-tree output those modes produce is validated against the source image |

The redump extractor-only modes (`--video`, `--random`, `--seed`, `--update`,
`--petrify`) do not produce an equivalent file-tree image and are not validated;
using validation flags with only those modes is rejected (exit `1`). Combined
modes validate their file-tree outputs (`--wipe`/`--trim`/`--zar`) and skip the
extractor outputs.

`--validate-report` reports one result per input; on `convert`/`compress`/
`decompress` it is rejected together with `--batch` (multiple outputs would
overwrite the same report). For batch runs a validation mismatch marks that item
failed, removes its incomplete/invalid output, and keeps the source when
`--delete-source` was requested.

> [!NOTE]
> `convert` accepts `--skip-sectors`, `--prepend-sectors` and `--remove-update`
> together with inline validation; the CLI mirrors them through
> `XisoValidationOptions.SkipSectors`, `OutputSkipSectors` and
> `RemoveSystemUpdate`. Other conversion modes and standalone `validate` still
> do not accept those transform flags alongside validation; Redump game
> partitions at known offsets are auto-detected so the common case needs no
> offset flag. `ValidateConversion` also honors `RemoveSystemUpdate` for image,
> STFS and `.zar` sources (not just host directories).

## Directory and remapped inputs

`XisoValidator.ValidateConversion` accepts a host directory on either side and
walks it recursively:

- files and directories are included, including empty directories;
- paths are `/`-prefixed image paths and compare case-insensitively, matching the
  XDVDFS tree;
- sizes come from the packed file length (symlinks resolve to their target);
- `--validate-checksums` computes SHA-256 directly from the host files;
- directory reparse points (symlinks/junctions) are skipped like create mode;
  file links follow their target by default, matching `--symlink-mode follow`.

The library overload
`ValidateConversion(sourcePath, outputPath, XisoValidationOptions)` exposes the
same walking policies used by create (`ExcludePatterns`, `RemoveSystemUpdate`,
`SymlinkMode`) and remap packing (`RemapRules`), plus `SkipSectors` for a
Redump/offset source image and `OutputSkipSectors` for a prepended output image.
Inline `-c` validation passes the command's excludes/`-s`/symlink mode
automatically; inline `convert` passes `--skip-sectors`, `--remove-update` and
`--prepend-sectors`; inline `build-image` validation derives the expected tree
from the map rules so renamed, filtered or reorganized trees compare cleanly.

## What is compared

1. **File counts** — total files and directories.
2. **Paths** — case-insensitive matching per the XDVDFS spec, including empty
   directories.
3. **File sizes** — byte-accurate.
4. **Checksums** - SHA-256 per file, only when `--validate-checksums` is given.
   Each side is hashed directly in its native form where possible (host files,
   `.zar` name-tree entries, STFS entries, container-decompressed image data).
   While `Logger.MediaEnable` is enabled (the default, matching `extract-xiso`),
   an output `.xbe` that differs from the source only by the deterministic
   media-enable patch is accepted; disable media-enable patching (`-m` or
   `Logger.MediaEnable = false`) on both creation and validation for strict
   byte-identical comparison.
5. **Policy checks** (opt-in) - attributes, deterministic attributes, volume
   timestamp, sector-layout overlaps and internal free-sector gaps. Every image
   side is read through the same container-aware view as extraction, so CISO,
   CCI, split sets, GOD, STFS, ZAR and host directories can be compared
   consistently. Sides without a volume descriptor or sector layout (host
   directories, ZAR, STFS) skip only the checks that need those fields.

Reported issue types: `MissingInOutput`, `ExtraInOutput`, `SizeMismatch`,
`ChecksumMismatch`, `AttributeMismatch`, `NonDeterministicAttribute`,
`VolumeTimestampMismatch`, `SectorLayoutOverlap`, `SectorLayoutGapMismatch`.
Policy-check issues carry an optional `Detail` string (for example
`source 0x22, output 0x20`, `expected 0x20, output 0x24`, or the overlapping
sector extents) surfaced in the text log, JSON report and `validate --json`.

Example output:

```text
[VALIDATE] Source: game.redump.iso (1,247 files, 4,312,453,120 bytes)
[VALIDATE] Output: game.xiso (1,247 files, 4,312,453,120 bytes)
[VALIDATE] File count: MATCH
[VALIDATE] File paths: MATCH
[VALIDATE] File sizes: MATCH
[VALIDATE] Checksums: MATCH (SHA-256 verified)
[VALIDATE] RESULT: PASS — All files validated successfully
```

Error reporting:

```text
[VALIDATE] MISSING: /default.xbe (expected 2,457,600 bytes)
[VALIDATE] SIZE MISMATCH: /media/video.bik — source: 15,728,640, output: 15,728,000
[VALIDATE] CHECKSUM FAIL: /audio/sound.wav — source: a1b2c3..., output: d4e5f6...
[VALIDATE] RESULT: FAIL — 3 issues found
```

## JSON report

`--validate-report <file>` writes a machine-readable report:

```json
{
  "source": { "path": "source.iso", "fileCount": 1247, "dirCount": 42, "totalBytes": 4312453120 },
  "output": { "path": "output.iso", "fileCount": 1247, "dirCount": 42, "totalBytes": 4312453120 },
  "passed": true,
  "issueCount": 0,
  "issues": []
}
```

Each issue entry carries `type`, `path`, `sourceSize`, `outputSize`, `sourceHash`, and
`outputHash` (hashes are lowercase hex, `null` when checksums were not verified), plus
an optional `detail` for policy-check issues. `validate --json` adds a `policy` object
(`attributes`, `deterministicAttributes`, `sectorLayout`, `volumeTimestamp`) and the
same `detail` field on each issue.

## Exit codes

| Code | Meaning |
|---|---|
| `0` | Validation passed. |
| `2` | Validation failed (`validate` command, inline `--validate*` on a conversion, or a batch whose failures are validation mismatches). |
| `1` | Error while reading/validating (invalid ISO, I/O error) or validation flags used with a mode that does not produce a validatable tree. |

## Examples

```bash
# Compare a Redump source with a rebuilt XISO, including checksums
XISOSharp validate --validate-checksums game.redump.iso rebuilt.xiso

# Compare a packed directory with the resulting XISO
XISOSharp validate --validate-checksums ./game_files game.iso

# Verify an ISO → ZAR conversion (or ZAR → ISO) without extracting
XISOSharp validate --validate-checksums game.zar game.iso

# Validate during conversion (fail with exit 2 on any mismatch)
XISOSharp -c --validate-checksums ./game_files game.iso
XISOSharp build-image --validate-checksums -m "bin:/" -m "assets/**:/assets/{1}" ./src out.iso
XISOSharp convert --validate-checksums game.zar game.iso
XISOSharp compress --validate-checksums --ciso-split 0 game.iso
XISOSharp -r --validate --validate-report report.json game.iso

# Validate --trim / --zar outputs inline
XISOSharp --trim --validate-checksums game.redump.iso

# Policy checks: attributes, deterministic attrs, layout gaps and volume timestamp
XISOSharp validate --validate-attrs --validate-layout --validate-timestamp game.iso rewritten.iso
XISOSharp -r --validate-deterministic-attrs --validate-timestamp --validate-layout game.iso
```

See also: [CLI Reference](cli.md) · [Redump & Disc Layouts](redump-workflows.md) ·
[Library API — XisoValidator](api-utilities.md#xisovalidator)
