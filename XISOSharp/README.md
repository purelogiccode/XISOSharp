# XISOSharp

[![CI](https://github.com/purelogiccode/XISOSharp/actions/workflows/ci.yml/badge.svg)](https://github.com/purelogiccode/XISOSharp/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/XISOSharp.svg)](https://www.nuget.org/packages/XISOSharp/)
[![NuGet downloads](https://img.shields.io/nuget/dt/XISOSharp.svg)](https://www.nuget.org/packages/XISOSharp/)
[![.NET](https://img.shields.io/badge/.NET-8%20%7C%209%20%7C%2010%20%7C%2011-512BD4)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/License-MIT-green)](https://github.com/purelogiccode/XISOSharp/blob/master/LICENSE)
![Trim-ready](https://img.shields.io/badge/trimming-compatible-success)
![AOT-ready](https://img.shields.io/badge/AOT-compatible-success)
![Strong-named](https://img.shields.io/badge/strong--named-yes-blue)
![SourceLink](https://img.shields.io/badge/SourceLink-enabled-blue)
![XML docs](https://img.shields.io/badge/XML%20docs-included-blue)
[![GitHub stars](https://img.shields.io/github/stars/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/stargazers)
[![GitHub issues](https://img.shields.io/github/issues/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/issues)
[![GitHub contributors](https://img.shields.io/github/contributors/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/graphs/contributors)
[![Last commit](https://img.shields.io/github/last-commit/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/commits/master)
[![Release date](https://img.shields.io/github/release-date/purelogiccode/XISOSharp)](https://github.com/purelogiccode/XISOSharp/releases/latest)
[![Docs](https://img.shields.io/badge/docs-GitHub%20Pages-blue)](https://purelogiccode.github.io/XISOSharp/)

**XISOSharp is the most advanced library for managing Xbox XISO/XDVDFS images.**
It is a pure C# class library for creating, extracting, listing, inspecting and
rewriting Xbox ISO (XISO) disc images. A direct conversion of the
[extract-xiso](https://github.com/XboxDev/extract-xiso) tool from C to C# -
byte-identical output, no native dependencies - extended with the archival
power of [XboxKit](https://github.com/Deterous/XboxKit) (Redump
video/filler/seed/wipe/trim/petrify/update/rebuild, ZAR) and the modern packing
of [xdvdfs](https://github.com/antangelo/xdvdfs) (build-image remapping, CISO
compress/decompress, checksums). Container input is unified through
`XisoImageSource`: plain ISO, split `.1.iso` sets, CISO/CSO (v1/v2, single or
split), CCI/CCIM via [CCISharp](https://github.com/purelogiccode/CCISharp),
read-only GOD/SVOD sectors, and ZAR for listing/extraction/conversion;
single-file XBLA/XBLIG STFS packages are read directly through
[StfsSharp](https://github.com/purelogiccode/STFSSharp). All logic - including
the AVL tree, Boyer-Moore search, XISO header verification, directory
traversal, format rewriting, and media-enable patching - is ported directly
from the reference C implementation.

The 1.9.0 additions cover the beyond-reference tooling: `XisoDiscInfo`
(XGD/Redump layout inspection), `XisoSkeleton.Apply` (byte-identical skeleton
overlay), `XisoReader.ComputeFileHashSidecar` (per-file hashes for every
container), `XisoDat`/`verify-dat` (Redump DAT matching), parallel collection
verbs (`--jobs` for checksum/hash/audit/batch extract/list/tree/rewrite),
`--symlink-mode`, `HostIoDiagnostics`, embedded `default.xex` XDBF/XSRC
metadata for GOD/STFS, XEX thumbnail export, loose `.xex`/`.xbe` parsing,
`--zar-level`, `XisoNameRules`/`--strict-names`, and `--deterministic` packing.
The reviewed 1.9.0 API cleanup also removes the 1.x StfsSharp compatibility
facades; reference the `StfsSharp` package directly.

XISOSharp 2.2.1 is a patch release with broad correctness hardening across
validation, readers/writers, containers, the CLI and the GUI; the 2.2.0 release
that publishes the CLI as the `XISOSharp.Cli` .NET tool carries forward, and
the library API is unchanged. Release builds stay warning-free on
`net8.0`/`net9.0` by keeping `Microsoft.SourceLink.GitHub` 10.0.403. Validation
now compares directory trees and accepts the deterministic `.xbe` media-enable
patch for checksum comparisons when `Logger.MediaEnable` is enabled; disable it
for strict byte-for-byte comparison. The 2.1.0 feature set adds
**STFS-to-ISO conversion**: `XisoReader.Rewrite` (and the CLI's `convert`)
extracts a single-file XBLA/XBLIG package's file table and repacks it as an
optimized XISO, leaving the package untouched. Detection is content-based (the
new `XisoImageFormat.Stfs`), so a package misnamed `.iso` is refused by the
sector-image APIs with an actionable message. New **direct conversion pipelines**
(`XisoConverter`) convert plain/split ISO, CISO, CCI, GOD/SVOD, ZAR and STFS
sources to ISO, CISO, CCI or ZAR without extracting a host directory, applying
skip/prepend sectors, `$SystemUpdate` filtering, deterministic FILETIME and
optional CLI validation. The 2.0.1 compatibility matrix
remains: `net8.0`/`net9.0`/`net10.0`/`net11.0`, C# 15.
The 1.9.1 GUI folder-picker fixes carry forward, and the drive-root/non-local
selection fix resolves Avalonia's relative URIs through `TryGetLocalPath`.

Post-2.2.1 additions include a read-only ISO9660/ECMA-119 volume descriptor
inspector (`XisoIso9660` / `iso9660-info`), `--charset`/`--name-charset`
(`XisoNameCharset`) CP1252 name-boundary support and the `--offset` compatibility
alias for `--skip-sectors`.

## Companion projects

XISOSharp is part of a small Xbox image toolchain:

- **[SimpleXisoDrive](https://github.com/purelogiccode/SimpleXisoDrive)** - read-only Dokan/FUSE drive that mounts ISO/CISO/CCI and GOD/SVOD sources through `XisoImage`/`XisoImageSource`, plus CHD and ZAR through their dedicated readers.
- **[XISO Studio](https://github.com/purelogiccode/XISOStudio)** - desktop converter/explorer with CCI validation, GOD/SVOD input, the title metadata panel and XBE logo/title/save previews.
- **[StfsSharp](https://github.com/purelogiccode/STFSSharp)** — standalone read-only GOD/SVOD and XBLA/XBLIG STFS reader consumed by this package.
- **[CCISharp](https://github.com/purelogiccode/CCISharp)** — CCI/CCIM reader/writer consumed by this package.
- **[ZArchiveSharp](https://github.com/purelogiccode/ZArchiveSharp)** — ZArchive/zstd reader/writer consumed by this package.

SimpleXisoDrive uses `XISOSharp` for mounting and XDVDFS reads and references
`StfsSharp` directly for GOD/SVOD header, `.data` and parent-folder resolution;
GOD containers can be mounted as an `IBlockDevice` through
`XisoImageSource.OpenBlockDevice`, `XisoImageSource.OpenGodBlockDevice`, or
`new GodVolumeBlockDevice(path)`/`GodVolumeBlockDevice.FromVolume(volume)`, or
read as a seekable stream with `GodVolume.OpenStream()`. XISO Studio uses
`XISOSharp` for exploring/reading the filesystem, `StfsSharp` directly for GOD
header/title metadata, and `CCISharp` directly for CCI container validation.
Shared container detection/opening uses `StfsSharp.StfsFile.IsContainer`,
`OpenGodVolume` and `OpenPackage`. The packages remain standalone NuGet
dependencies, so neither app depends on the XISOSharp compatibility facades
removed in 1.9.0.

Full documentation (getting started, CLI reference, archival workflows, library API) lives in the [docs folder on GitHub](https://github.com/purelogiccode/XISOSharp/tree/master/docs).

---

## Table of Contents

- [Companion Projects](#companion-projects)
- [Installation](#installation)
- [Supported Disc Formats](#supported-disc-formats)
- [Quick Start](#quick-start)
- [API Reference](#api-reference)
  - [XisoReader](#xisoreader)
  - [XisoWriter](#xisowriter)
  - [Disc layout (XisoDiscInfo)](#disc-layout-xisodiscinfo)
  - [ISO9660 descriptors (XisoIso9660)](#iso9660-descriptors-xisoiso9660)
  - [Redump DAT verification (XisoDat)](#redump-dat-verification-xisodat)
  - [Name rules and host-I/O diagnostics](#name-rules-and-host-io-diagnostics)
  - [Skeleton overlay (XisoSkeleton.Apply)](#skeleton-overlay-xisoskeletonapply)
  - [Logger](#logger)
  - [AvlTree](#avltree)
  - [BoyerMoore](#boyermoore)
  - [FileTimeHelper](#filetimehelper)
  - [Constants](#constants)
- [Data Types](#data-types)
  - [Enums](#enums)
  - [Classes](#classes)
  - [Delegates](#delegates)
  - [Exceptions](#exceptions)
- [Usage Examples](#usage-examples)
  - [Extracting Files from an XISO](#extracting-files-from-an-xiso)
  - [Listing Files in an XISO](#listing-files-in-an-xiso)
  - [Rewriting an XISO](#rewriting-an-xiso)
  - [Creating an XISO from a Directory](#creating-an-xiso-from-a-directory)
  - [Packing from a Source Filesystem](#packing-from-a-source-filesystem)
  - [Direct conversion pipelines](#direct-conversion-pipelines)
- [Auditing, Repairing, and Salvaging an XISO](#auditing-repairing-and-salvaging-an-xiso)
  - [Progress Reporting](#progress-reporting)
  - [Cancellation Support](#cancellation-support)
  - [Suppressing Output](#suppressing-output)
  - [Disabling Media-Enable Patching](#disabling-media-enable-patching)
  - [Skipping System Update Folders](#skipping-system-update-folders)
  - [Redirecting Log Output](#redirecting-log-output)
  - [Graphical Progress (WPF / Blazor)](#graphical-progress-wpf--blazor)
- [Error Handling](#error-handling)
- [Thread Safety](#thread-safety)
- [Compatibility](#compatibility)
- [Performance](#performance)
- [License](#license)

---

## Installation

```
dotnet add package XISOSharp
```

The package is strong-name signed and includes XML documentation, Source Link for debugging, and `.snupkg` symbol packages for all target frameworks.

Release history: [Release Notes](https://github.com/purelogiccode/XISOSharp/blob/master/docs/release-notes.md) · [What's New](https://github.com/purelogiccode/XISOSharp/blob/master/WhatsNew.md).

---

## Supported Disc Formats

| Format | Description | Lseek Offset |
|--------|-------------|--------------|
| **RAW** | Raw XISO (no offset) | `0` |
| **Rebuilt (sector 0)** | Rebuilt XISO without the 32-sector pad; descriptor at absolute offset 0 (`DescriptorSector = 0`) | `0` |
| **GLOBAL** | Retail/Xbox Live discs | `0x0FD90000` |
| **XGD2** | Xbox 360 XGD2 discs (same as GLOBAL) | `0x0FD90000` |
| **XGD3** | Xbox 360 XGD3 discs | `0x02080000` |
| **XGD2 Hybrid** | Xbox 360 hybrid discs | `0x89D80000` |
| **XGD1** | Xbox 360 XGD1 discs | `0x18300000` |

The library automatically detects the disc format during verification by probing each known offset, plus the rebuilt sector-0 layout (descriptor at absolute offset 0). Standard images keep offset 0 zeroed, so the candidates never collide.

### Container input (`XisoImageSource`)

Every reader verb (`Extract`, `List`, `Tree`, `UnpackImage`, `GetVolumeInfo`,
`VerifyXiso`, `AuditXiso`, `GetSectorLayout`, `ReadFileBytes`, `Rewrite`, checksum)
accepts these sources through `XisoReader.OpenImageStream`:

| Input | Behavior |
|---|---|
| `.iso`, `.xiso`, `.img` | Opened directly. |
| `game.1.iso` … | Split plain ISO, concatenated and seekable; a missing middle part throws. |
| `.cso`, `.1.cso` | CISO v1/v2, single or split, decompressed on demand (`CisoBlockDevice`); missing middle/higher parts and non-increasing split part lengths are rejected during detection. |
| `.cci`, `.N.cci` | CCI/CCIM via [CCISharp](https://github.com/purelogiccode/CCISharp), single or split (`CciBlockDevice`); reader discovery accepts multi-digit parts such as `.10.cci`, and gaps or mixed/invalid part headers report the offending part. |
| GOD header or `<header>.data` | GOD/SVOD sector input: `DataNNNN` fragments are mapped to the logical image through `StfsSharp.GodVolume` (read-only), exposed as the public `GodVolumeBlockDevice`/`XisoImageSource.OpenGodBlockDevice` adapter and as a seekable `GodVolume.OpenStream()` stream. |
| `.zar` | ZArchive name tree: list/extract/checksum/validate/convert (`XisoZarchive`), random-access entry streams (`XisoZarchive.Open`/`OpenEntryStream`), and a virtual XISO sector view (`ZarBlockDevice`, `XisoImageSource.OpenRead`/`OpenBlockDevice`, `XisoImage.Open`). Set `RemoveSystemUpdate`/`removeUpdate` on `XisoImageOptions`, `XisoExplorerOptions`, the `XisoImageSource`/`XisoReader` open overloads or `XisoImageHash.Compute` to filter `$SystemUpdate` from virtual reads and hashes. |

Detection is extension-led with a `CISO`/`CCIM` magic sniff fallback, so renamed
containers (including the CLI rewrite backup `game.cso.old`) still resolve.
Compressed and split inputs are read through the decompressed view; output names
strip the container suffix and `.N` part marker (`game.1.cci` → `game`).
`XisoCci.CompressStream`/`DecompressStream` cover single-container stream
compression/decompression, and `XisoCci.EncodingProfiles`/`GetEncodingProfile`
expose the explicit level capability table (store, fast LZ4, managed LZ4-HC and
reference byte-parity expectations).
In-place operations (`Repair`, `CopyIntoImage`, structural `XisoPatcher`
mutations, `SetFileTime`) refuse compressed containers and require decompressing
first.

---

## Quick Start

```csharp
using XISOSharp;

// Extract all files from an XISO image
XisoReader.DecodeXiso("game.iso", "output_folder", ExtractMode.Extract, out _);

// List all files in an XISO image (prints to console)
XisoReader.DecodeXiso("game.iso", null, ExtractMode.List, out _);

// Create an XISO image from a directory
XisoWriter.CreateXiso("source_folder", "output_folder", null, null, out _, "game.iso", null);
```

---

## API Reference

Namespaces: core operations live in `XISOSharp`; data models, records, and enums
(`UnpackOptions`, `ProgressInfo`, `ExplorerNode`, `XisoExplorerOptions`,
`ProcessRunResult`, `AuditResult`, …) live in `XISOSharp.Models`; interfaces
(`IBlockDevice`, `IFilesystem`, `IXisoImage`, `IXisoExplorer`) live in
`XISOSharp.Interfaces`. Add `using XISOSharp.Models;` (and
`using XISOSharp.Interfaces;`) alongside `using XISOSharp;` in consuming code.

### Unified image abstraction (`IXisoImage`, `IXisoExplorer`)

`XisoImageFactory.Open` / `TryOpen` returns the same read-only `IXisoImage`
contract for every supported source: plain/split ISO, CISO, CCI, GOD/SVOD and
ZAR (adapted by `XisoImage`, including the ZAR virtual sector view) and
single-file XBLA/XBLIG STFS packages (adapted by `StfsImage`). `XisoImage` and
`XisoExplorer` implement `IXisoImage`/`IXisoExplorer`; `IXisoExplorer` exposes
source/format/length/volume metadata, `List`/`ListChildren`/`ListFlat`, node
lookup (`GetNode`/`TryGetNode`), bounded streams (`OpenReadStream`/
`TryOpenReadStream`), `ReadFile` (whole file and bounded range), `CopyOut`,
per-file hashing and XBE/XEX parsing. `IXisoImage` adds `IsOptimized`,
`GetTitleInfo`, `Extract`, `ComputeImageHash` (null for STFS, which has no
sector image) and `Validate`.

```csharp
using XISOSharp.Interfaces;

using IXisoImage image = XisoImageFactory.Open(path); // ISO/CISO/CCI/GOD/ZAR/STFS
Console.WriteLine($"{image.Format} {image.Length}");
byte[] readme = image.ReadFile("/readme.txt");
TitleInfo? title = image.GetTitleInfo();
AuditResult? audit = image.Validate();

if (!XisoImageFactory.TryOpen(path, out IXisoImage? opened))
    Console.WriteLine("Unsupported or invalid image.");
```

Path-miss diagnostics are typed without changing legacy exceptions:
`XisoReader`/`XisoExplorer`/`XisoImage`/`XisoZarchive`/`XisoPatcher` still throw
`InvalidDataException` with the historical messages, now carrying metadata read
by `XisoPathErrors.IsPathNotFound(exception, out string? internalPath)`. New
adapter APIs (`StfsImage`) throw `XisoPathNotFoundException` (derives
`IOException`, exposes `InternalPath`); `XisoPathErrors` classifies both forms.
`XisoImage.Open` still refuses STFS with `NotSupportedException`; use
`XisoImageFactory.Open`/`XisoImage.OpenAny` or `StfsImage.Open`.

### XisoReader

Static class for reading and processing XISO disc images.

#### `DecodeXiso`

Main entry point for processing an XISO image. Verifies the image header, then performs extraction, listing, or rewriting based on the specified mode.

```csharp
public static int DecodeXiso(
    string xisoPath,
    string? outputPath,
    ExtractMode mode,
    out string? outIsoPath,
    bool llCompat = false,
    CancellationToken cancellationToken = default,
    string? outputName = null,
    int? skipSectors = null,
    int? prependSectors = null)
```

| Parameter | Type | Description |
|-----------|------|-------------|
| `xisoPath` | `string` | Path to the XISO file to process. |
| `outputPath` | `string?` | Output directory for extraction or rewrite output. When `null` in extract mode, a directory named after the ISO is created. |
| `mode` | `ExtractMode` | Operating mode: `Extract`, `List`, or `Rewrite`. |
| `outIsoPath` | `out string?` | Receives the path to the output ISO file when in rewrite mode. |
| `llCompat` | `bool` | If `true`, uses backwards-compatible (non-optimized) right-offset calculation. Defaults to `false`. |
| `cancellationToken` | `CancellationToken` | Token to monitor for cancellation requests. |
| `outputName` | `string?` | Custom output filename for rewrite mode. When `null`, the original filename with `.iso` extension is used. |
| `skipSectors` | `int?` | Optional number of 2048-byte sectors to skip in the source file before the XISO filesystem begins (Redump-style images with a video partition). When set, offset probing is skipped and the header must be at `skipSectors * 2048 + 0x10000`. |
| `prependSectors` | `int?` | Optional number of 2048-byte sectors to prepend to the output image in rewrite mode, leaving room for a video partition. Stored sector numbers remain partition-relative. Ignored in non-rewrite modes. |

**Returns**: `0` on success, non-zero on error.

**Exceptions**:
- `FileNotFoundException` — input file does not exist
- `InvalidDataException` — file is not a valid XISO image
- `IOException` — read errors
- `ExtractErrorException` — non-fatal extraction error (see error code)

The directory walk is iterative within each table (explicit in-order stack), so
deep left-skewed tables do not consume stack frames; `MaxTocDepth` bounds
subdirectory nesting only. Corrupt offsets and cycles still throw
`XisoFormatException` with an `invalid TOC entry` message. The audit,
sector-range, repair, salvage and ZAR walks use the same explicit stack, so a
pathological table behaves identically across every read path.

#### `DecodeXisoAsync`

Asynchronous wrapper around `DecodeXiso` that runs the synchronous engine on a thread pool thread.

```csharp
public static async Task<(int Result, string? OutIsoPath)> DecodeXisoAsync(
    string xisoPath,
    string? outputPath,
    ExtractMode mode,
    bool llCompat = false,
    CancellationToken cancellationToken = default)
```

**Returns**: A tuple containing `Result` (0 on success) and `OutIsoPath` (the output ISO path in rewrite mode).

`Extract`, `UnpackImage`, `List`, `Tree`, `DecodeXiso`, and `DecodeXisoAsync`
each have a `Stream` overload taking `(Stream imageStream, string imageName, ...)`
in place of the input path — for memory, network, or embedded-resource images.
The stream must be readable and seekable and is left open; `imageName` (typically
the file name) drives output naming and messages. Rewrite stays path-only.

```csharp
using var image = new MemoryStream(File.ReadAllBytes("game.iso"));
int rc = XisoReader.UnpackImage(image, "game.iso", "./out"); // stream stays open
```

#### Destination filesystems (`IFilesystem`, TODO #7)

`UnpackImage` also accepts any `IFilesystem` destination in place of `outputPath`:

```csharp
public static int UnpackImage(
    string isoPath, IFilesystem filesystem,
    CancellationToken cancellationToken = default, int? skipSectors = null,
    UnpackOptions? options = null, IProgress<ProgressInfo>? progress = null)

public static int UnpackImage(
    Stream imageStream, string imageName, IFilesystem filesystem,
    CancellationToken cancellationToken = default, int? skipSectors = null,
    UnpackOptions? options = null, IProgress<ProgressInfo>? progress = null)
```

Files land at the **filesystem root** (no ISO-named subdirectory, no process
working-directory changes) with the same per-file hardening as the disk path:
skip-existing resume probes the destination filesystem, truncated data and failed
writes throw the same `ExtractFileException` errors. Paths are
destination-root-relative, `/`-separated, case-insensitive; `FileLength` returns
`-1` for unresolvable paths (never skipped, reports as truncated). A failed or
cancelled copy deletes its partial destination through `DeleteFile` (default
no-op, so custom stores keep their partial content if they cannot delete).

`UnpackOptions.MaxDegreeOfParallelism` (`1..64`, default `1`) copies independent
files on a bounded worker pool after the sequential tree walk. Output is
byte-identical to a sequential unpack, `FileAdded` progress stays in traversal
order, and destination filesystem calls are serialized, so a non-thread-safe
store such as `MemoryFilesystem` remains correct.

`UnpackOptions.NamePolicy` controls hostile entry names: `Reject` (default,
named error), `Sanitize` (replace unsafe characters with `_`, add `~N` on
collisions) or `Skip` (omit the entry and a skipped directory's subtree).
`StfsSharp.StfsPackage.ExtractTo` and `XisoZarchive.ExtractZar` expose the same policy on
their `ExtractNamePolicy` overloads. `StfsImage.Extract` bridges
`StfsProgress` synchronously to `IProgress<ProgressInfo>` (`DirectoryAdded`/`FileAdded`
with path, start block and size), honors cancellation before/after `ExtractTo`,
and rejects `UnpackOptions.ContinueOnError` with `NotSupportedException`
(upstream `ExtractTo` is whole-call/fail-fast; `MaxDegreeOfParallelism` above 1
runs sequentially because StfsSharp has no parallel extraction API).

Built-in implementations:

| Type | Behavior |
|------|----------|
| `LocalFilesystem(string? root = null)` | Local disk under `root` (cwd-relative when `null`); `LocalFilesystem.Instance` is the shared cwd-relative instance; parent directories are not auto-created. Files open with `SequentialScan` and are pre-sized when the entry size is known |
| `MemoryFilesystem` | In-process byte snapshots committed when the unpack closes each file's stream; re-creating a file truncates it; known sizes preallocate the buffer; parents auto-created; inspect via `ReadAllBytes(path)`, `FileNames`, `DirectoryNames` |

```csharp
var memory = new MemoryFilesystem();
XisoReader.UnpackImage("game.iso", memory);
byte[] defaultXbe = memory.ReadAllBytes("default.xbe"); // never touched the disk

XisoReader.UnpackImage("game.iso", new LocalFilesystem(@"D:\games\out")); // disk, no chdir
```

#### Image explorer (`XisoExplorer`, TODO #11)

UI-agnostic explorer over one `.iso` or `.cso` image (the engine behind the Tester's
Explore tab). The constructor probes the volume eagerly; by default every operation
opens and closes the image, so instances are safe for concurrent background use.
Pass `XisoExplorerOptions { KeepOpen = true }` to hold one stream for the explorer's
lifetime (VFS/mount mode), where operations are serialized by an internal lock and
`Dispose()` releases the stream. Paths are image-internal, `/`-separated,
case-insensitive.

```csharp
public sealed class XisoExplorer : IDisposable, IXisoExplorer
{
    public XisoExplorer(string isoPath); // fail fast: ArgumentException / FileNotFoundException / XisoFormatException
    public XisoExplorer(string isoPath, XisoExplorerOptions options); // KeepOpen / Share / RemoveSystemUpdate
    public string IsoPath { get; }
    public string SourcePath { get; }   // IXisoExplorer alias of IsoPath
    public XisoImageFormat Format { get; }
    public long Length { get; }
    public XisoExplorerOptions Options { get; }
    public VolumeInfo Volume { get; }
    public bool IsKeepOpen { get; }
    public IReadOnlyList<ExplorerNode> List(string internalPath = "/");
    public IReadOnlyList<ExplorerNode> ListChildren(string internalPath);
    public IReadOnlyList<ExplorerNode> ListFlat(string internalPath = "/");
    public ExplorerNode? GetNode(string internalPath); // synthetic "/" root; null when missing
    public bool TryGetNode(string internalPath, out ExplorerNode? node);
    public Stream OpenReadStream(string internalPath); // bounded to the file size; InvalidDataException on dir/missing
    public Stream OpenReadStream(ExplorerNode node);   // ArgumentException when the node is a directory
    public bool TryOpenReadStream(string internalPath, out Stream? stream);
    public byte[] ReadFile(string internalPath);
    public int ReadFile(string internalPath, Span<byte> buffer, long fileOffset);
    public void CopyOut(string internalPath, string destPath, UnpackOptions? options = null,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null);
    public string? ComputeHashHex(string internalPath, HashAlgorithmName algorithm); // null when missing
    public XexInfo? GetXexInfo(string internalPath); // null when missing/dir/not XEX2
    public XbeInfo? GetXbeInfo(string internalPath); // null when missing/dir/not XBEH
    public static string Combine(string directory, string name);
    public static string Normalize(string? internalPath);
}

public sealed record XisoExplorerOptions
{
    public bool KeepOpen { get; init; }                       // default false
    public FileShare Share { get; init; } = FileShare.Read;   // FileShare.ReadWrite for writer coexistence (ISO, single/split CSO)
    public bool RemoveSystemUpdate { get; init; }             // filter $SystemUpdate from ZAR virtual views; ignored for other formats
}

public sealed record ExplorerNode(
    string Name, string FullPath, bool IsDirectory, long Size, uint StartSector, byte Attributes);
```

```csharp
var explorer = new XisoExplorer("game.iso");
foreach (var node in explorer.ListChildren("/sub"))
    Console.WriteLine($"{node.FullPath} ({node.Size} B)");
explorer.CopyOut("/docs/readme.txt", "./readme.txt");
string? sha256 = explorer.ComputeHashHex("/default.xbe", HashAlgorithmName.SHA256);

// In-place reads (VFS/Dokan ReadFile hot path; no extraction, .cso-aware)
using Stream data = explorer.OpenReadStream("/default.xex");
data.Seek(0x100, SeekOrigin.Begin);
int n = data.Read(buffer);                          // 0 at/past the file end
int oneShot = XisoReader.ReadFileBytes("game.iso", "/default.xbe", buffer, fileOffset: 0);

// Keep-open mount mode: one held handle, serialized ops, read streams die with Dispose
using var mounted = new XisoExplorer("game.iso",
    new XisoExplorerOptions { KeepOpen = true, Share = FileShare.ReadWrite });
VolumeInfo vol = mounted.Volume;                    // CreationTime, DescriptorSector, DiscFormat, ...
FileAttributes attrs = XisoAttributes.ToWindowsFileAttributes(mounted.GetNode("/default.xbe")!.Attributes);
```

#### Image splitting (`XisoSplitter`, TODO #17)

Splits a plain `.iso` into FATX-friendly parts and reassembles them (the
plain-ISO counterpart to CSO `--ciso-split`). Parts are a pure byte partition
at sector-aligned cut points (`<base>.1.iso`, `<base>.2.iso`, …), so
concatenation restores the image bit-for-bit. Inputs are pre-validated, the
joined output is post-validated, existing targets are refused, and partial
outputs are removed on failure/cancel. Join (and `XisoImageSource` detection)
shares gap validation with CISO/CCI sets, supports multi-digit part indices, and
rejects missing middle/higher parts or empty/non-sector-aligned parts with a
clear `InvalidDataException`.

```csharp
public static class XisoSplitter
{
    public const long DefaultPartSizeBytes = Constants.FatxMaxFileSize; // 0xFF000000 (4 GiB - 16 MiB)
    public static IReadOnlyList<string> Split(string isoPath, string outputBase, long partSizeBytes,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null);
    public static IReadOnlyList<string> SplitHalves(string isoPath, string outputBase,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null);
    public static string Join(string firstPartPath, string outputPath,
        CancellationToken cancellationToken = default, IProgress<ProgressInfo>? progress = null);
    public static string PartPath(string outputBase, int partIndex); // 0-based
    public static bool IsSplitPath(string? path); // *.1.iso
}
// XisoReader facades: SplitXiso / SplitXisoHalves / JoinSplitXiso
// CLI: split [--size <bytes|half>] [--output <base>] <image>… / join [--output <file>] <first.1.iso>…
```

```csharp
var parts = XisoReader.SplitXiso("game.iso", "game", XisoSplitter.DefaultPartSizeBytes);
XisoReader.JoinSplitXiso(parts[0], "rejoined.iso");
```

#### GOD header title metadata (`StfsSharp.GodHeader`)

GOD/SVOD and single-file XBLA/XBLIG readers live in the standalone
[StfsSharp](https://github.com/purelogiccode/STFSSharp) 1.0.0 package, an
independent MIT-licensed, clean-room, pure-managed read-only implementation.
XISOSharp references it directly; there are no 1.x compatibility facades (they
were removed in 1.9.0). XISOSharp shares StfsSharp's non-goals: no
STFS/CON/LIVE/PIRS writing, rebuild or re-signing; saves, profiles and DLC are
out of scope (XBLA/XBLIG/Community Games only); `Validate` checks the SHA-1
hash tree, not RSA signatures; GOD/SVOD reading exposes the logical disc image
without parsing FATX inside it; and truncated marketplace GOD stubs throw
`InvalidDataException` instead of zero-filling missing fragments.

```csharp
using StfsSharp;
using StfsSharp.Models;
using XISOSharp.BlockDevice;

GodTitleInfo? title = GodHeader.ReadTitle(@"C:\games\4D5307E6");
using GodVolume volume = StfsFile.OpenGodVolume(@"C:\games\4D5307E6"); // header or .data folder
using GodVolumeStream stream = volume.OpenStream(); // seekable read-only stream
using GodVolumeBlockDevice device = GodVolumeBlockDevice.FromVolume(volume); // IBlockDevice adapter
using StfsPackage package = StfsFile.OpenPackage(@"C:\games\XBLA-title");
```

`StfsSharp.GodHeader` reads the plaintext `XContent` title fields without mounting the
container; names are sanitised for FATX and fall back to the hex title ID.
`GodVolume` parses the SVOD descriptor and fragment list and exposes the sector
mapping as a seekable reader; `GodVolume.OpenStream()` gives the same data as a
`Stream`, while the public `GodVolumeBlockDevice` adapter (also created by
`XisoImageSource.OpenGodBlockDevice` or `OpenBlockDevice(GodVolume)`) exposes
random-access `IBlockDevice` reads. XISOSharp's `XisoImageSource` detects a GOD
header or its `.data` folder internally, so every read verb accepts a GOD
container. In-place `Repair`, `CopyIntoImage`, structural `XisoPatcher`
mutations, `SetFileTime`, rewrite and split refuse GOD and ask for `decompress`
first.

#### Single-file STFS packages (`StfsSharp.StfsPackage`)

XBLA and XBLIG downloads are single-file STFS packages, not GOD containers:
they have no `.data` directory. The package file itself starts with the same
XContent header. Use `StfsSharp.StfsHeader` for title metadata and
`StfsSharp.StfsPackage` for file-table listing, reads, extraction and SHA-1
hash-tree validation:

```csharp
using StfsSharp;
using StfsSharp.Models;

using StfsPackage package = StfsFile.OpenPackage(@"C:\games\XBLA-title");
foreach (StfsEntry entry in package.Entries)
    Console.WriteLine($"{entry.Path} {entry.Size}");

package.ExtractTo(@"C:\games\XBLA-title-extracted", ExtractNamePolicy.Reject);
StfsValidationReport report = package.Validate();
```

Supported content types are XBLA `0x000D0000` and XBLIG `0x00000002`
(Community Game `0x02000000` is treated as XBLIG). `StfsPackageInfo` reports
the XContent title fields and the volume layout; `StfsEntry` carries the path,
size, block range, contiguity flag and FAT timestamps. The reader handles
contiguous files, hash-chain block lists and writable-format packages with
primary/secondary hash tables. STFS writing and rebuilding remain out of scope,
but `XisoReader.Rewrite` converts a package to a new optimized XISO (extract the
file table to a temporary directory, then pack it) and leaves the package
untouched:

```csharp
int rc = XisoReader.Rewrite(@"C:\games\XBLA-title", @"C:\games\iso", out string? isoPath);
// isoPath = C:\games\iso\XBLA-title.iso (a standard optimized XISO)
```

For direct STFS/GOD/container conversion to ISO, CISO, CCI or ZAR without a
temporary directory, use `XisoConverter`:

```csharp
XisoConverter.Convert(@"C:\games\XBLA-title", @"C:\games\title.cci",
    new XisoConversionOptions
    {
        RemoveSystemUpdate = true,
        FileTime = 0, // deterministic
    });
XisoConverter.ConvertToZar(@"C:\games\game.redump.iso", @"C:\games\game.zar",
    new XisoConversionOptions { SkipSectors = 16, RemoveSystemUpdate = true });
```

`XisoChecksum.ComputeStfsChecksum` hashes the same sorted-path tree
as ISO and ZAR, so equivalent trees compare equal.

`StfsPackage.Validate` performs a deep read-only integrity check: it hashes
every logical data block and compares it with its level-0 hash entry, walks each
file's block chain for truncation/cycles, verifies the level-0/1/2 tables, and
checks the top hash and header hash in the volume descriptor. It returns a
`StfsValidationReport` with the counts and a `StfsValidationIssue` per mismatch;
package signatures are not verified. The CLI exposes the same check through
`-V`/audit for an XBLA/XBLIG package.

#### `VerifyXiso`

Low-level method that validates the XISO header and returns root directory metadata. Most users should use `DecodeXiso` instead.

```csharp
public static (uint rootDirSector, uint rootDirSize, long discLseek) VerifyXiso(
    Stream fs, string isoName, int? skipSectors = null)
```

| Parameter | Type | Description |
|-----------|------|-------------|
| `fs` | `Stream` | Open stream positioned anywhere. |
| `isoName` | `string` | Display name for error messages. |
| `skipSectors` | `int?` | Optional number of 2048-byte sectors to skip from the start of the file before the XISO filesystem begins. When set, the header magic is verified at `skipSectors * SectorSize + HeaderOffset` and offset probing is skipped. Negative values throw `ArgumentOutOfRangeException`. |

**Returns**: Tuple of `(rootDirSector, rootDirSize, discLseek)`.

**Exceptions**:
- `InvalidDataException` — no valid XISO header found or trailing magic byte mismatch
- `IOException` — file too short to contain expected header data
- `ExtractErrorException` — root directory sector and size are both zero (empty ISO)

#### `Tree`

Recursively lists all files in an XISO image in a tree format, showing full paths and sizes.

```csharp
public static int Tree(
    string xisoPath,
    bool llCompat = false,
    CancellationToken cancellationToken = default)
```

#### `GetVolumeInfo`

Reads the XISO volume descriptor and returns metadata about the image without throwing on validation errors.

```csharp
public static VolumeInfo GetVolumeInfo(string isoPath)
```

**Returns**: A `VolumeInfo` record containing `IsValid`, `RootDirSector`, `RootDirSize`, `DiscLseek`, `DiscFormat` (friendly layout name: `RAW`, `GLOBAL (XGD2)`, `XGD3`, `XGD2 Hybrid`, `XGD1`, `Unknown`), `FileLength`, `TotalSectors`, `CreationTime` (descriptor FILETIME as `DateTimeOffset?`, from the same probe), `FileTimeRaw`, and `DescriptorSector` (partition-relative descriptor sector: `32` for standard layouts, `0` for rebuilt sector-0 images — the partition shift is `DiscLseek`; −1 when invalid).

#### `ReadFileBytes`

Reads up to `buffer.Length` bytes of a file's data starting at `fileOffset` without extracting to disk. The read is clamped to the entry's own `FileSize` (not the image length), so a corrupt TOC cannot leak the next file's sectors; an offset at/past the file end returns 0.

```csharp
public static int ReadFileBytes(string isoPath, string internalPath, Span<byte> buffer, long fileOffset)
public static int ReadFileBytes(Stream imageStream, string imageName, string internalPath,
    Span<byte> buffer, long fileOffset) // stream left open
```

**Returns**: Bytes actually read. **Throws**: `InvalidDataException` for a missing path or directory target; `ArgumentOutOfRangeException` for a negative offset.

#### `ListDirectory`

Returns metadata about all entries in the specified directory within an XISO image.

```csharp
public static IReadOnlyList<EntryInfo> ListDirectory(string isoPath, string internalPath = "/")
```

| Parameter | Type | Description |
|-----------|------|-------------|
| `isoPath` | `string` | Path to the XISO file. |
| `internalPath` | `string` | Path within the ISO (e.g. `"/"` for root, `"/subdir"` for a subdirectory). |

**Returns**: List of `EntryInfo` records, each containing `Name`, `IsDirectory`, `StartSector`, `FileSize`, `Attributes`, `LeftChildOffset`, `RightChildOffset`.

#### `GetEntryInfo`

Returns metadata about a specific file or directory entry within an XISO image.

```csharp
public static EntryInfo? GetEntryInfo(string isoPath, string internalPath)
```

**Returns**: An `EntryInfo` record, or `null` if the path does not exist.

#### `CopyOut`

Copies a single file or directory from an XISO image to the local filesystem. If the path points to a file, it is extracted to `destPath`. If the path points to a directory, all its contents are recursively extracted.

```csharp
public static void CopyOut(string isoPath, string internalPath, string destPath)
```

**Exceptions**:
- `InvalidDataException` — path does not exist in the XISO
- `IOException` — read or write errors

#### `XisoPatcher` structural mutations

`XisoPatcher` also edits an existing image in place without a host source:

```csharp
XisoPatcher.Remove(isoPath, "/old.txt", new XisoPatchOptions { CreateBackup = false });
XisoPatcher.Remove(isoPath, "/old-dir", recursive: true);
XisoPatcher.Move(isoPath, "/a.txt", "/sub/a-renamed.txt");
XisoPatcher.CreateDirectory(isoPath, "/empty-dir");
XisoPatcher.SetAttributes(isoPath, "/sub", Constants.AttributeRo, recursive: true);
```

All mutations share `XisoPatchOptions` (`CreateBackup`, `AllowGrow`, `DryRun`,
`CancellationToken`, `Progress`, `Log`). Non-empty directory removal requires
`recursive: true`; destination collisions, root moves, missing parents, and
moving a directory into its own subtree are rejected before writing. Extended
parent/ancestor directory tables are re-serialized through the same AVL table
writer as `CopyIntoImage` (including root-table relocation and header updates),
new empty directories use the standard `0xFF` table, removed extents are wiped
with `0xFF` and become free for later patches, and `SetAttributes` masks
reserved bits while enforcing the directory bit for the entry type. Every
write batch is transactional: changed byte ranges are journaled to a temp undo
file and restored in reverse on I/O failure or cancellation (with grown images
truncated back), even when `CreateBackup` is false. `.old` backups are created
via a temp sibling and rename so a failed/cancelled copy never leaves a partial
backup. Progress reports byte-level `FileProgress`, per-file `FileAdded` and a
final `FinishedPacking`; cancellation is checked between phases and inside
copy/wipe chunks.

#### `CopyIn`

Copies a host file or directory into an XISO image, modifying it in place: a file replaces the entry at `internalPath` when it exists, or adds a new file when only its parent directory exists; a directory merges recursively (existing subdirectories merge, existing files are replaced, new files and empty directories are added). A `.old` backup of the pre-patch image is written first (an existing backup is kept) unless `createBackup` is false. Host files, `ISourceFilesystem` entries and caller streams are copied in bounded 64 KiB buffers (non-seekable streams spool through a temp file so planning still knows the length; `.xbe` media-enable patching scans incrementally across chunk boundaries) instead of materializing whole files in memory.

```csharp
public static void CopyIn(string isoPath, string hostFile, string internalPath, bool createBackup = true)
```

**Exceptions**:
- `FileNotFoundException` - host path does not exist
- `InvalidDataException` - path malformed, parent missing, type conflicts, invalid/colliding names, or data does not fit in free space
- `XisoFormatException` — not a valid XISO image
- `IOException` — read or write errors

#### `ComputeFileHash`

Computes the hash of a single file within an XISO image.

```csharp
public static byte[]? ComputeFileHash(string isoPath, string internalPath, HashAlgorithmName algorithm)
```

| Parameter | Type | Description |
|-----------|------|-------------|
| `isoPath` | `string` | Path to the XISO file. |
| `internalPath` | `string` | Path within the ISO (e.g. `"/subdir/file.xbe"`). |
| `algorithm` | `HashAlgorithmName` | Hash algorithm to use (`HashAlgorithmName.MD5` or `HashAlgorithmName.SHA256`). |

**Returns**: Hash bytes, or `null` if the file does not exist.

#### `ComputeDirectoryHashes`

Computes hashes for all files in a directory (or the entire image) within an XISO.

```csharp
public static List<(string Path, byte[] Hash)> ComputeDirectoryHashes(
    string isoPath, string internalPath, HashAlgorithmName algorithm)
```

**Returns**: List of `(path, hash)` tuples for all files.

#### `GetXexInfo`

Parses the Xbox 360 XEX2 header of a `.xex` file inside the image: module flags, header size, entry point, image base/size, load address, region, allowed media types, media/title IDs, version, platform, disc number/count, encryption and compression types. Path and `Stream` overloads.

```csharp
public static XexInfo? GetXexInfo(string isoPath, string internalPath)
public static XexInfo? GetXexInfo(Stream imageStream, string imageName, string internalPath)
```

**Returns**: An `XexInfo` record, or `null` when the entry is missing, a directory, or not an XEX2 executable.

**Exceptions**:
- `FileNotFoundException` — input file does not exist (path overload)
- `XisoFormatException` — not a valid XISO image
- `IOException` — read errors

#### `GetXexTitleInfo`

Reads the plaintext XDBF resource from the XEX header-section table: title name, publisher, developer, genre, description and optional thumbnail. No decryption or image decompression is involved. Path and `Stream` overloads.

```csharp
public static XexTitleInfo? GetXexTitleInfo(string isoPath, string internalPath)
public static XexTitleInfo? GetXexTitleInfo(Stream imageStream, string imageName, string internalPath)
```

**Returns**: An `XexTitleInfo` record (with an empty title name when a valid XEX has no readable XDBF), or `null` when the entry is missing, a directory, or not an XEX2 executable. `GetTitleInfo` uses this for `default.xex` and sets `TitleInfo.Kind = TitleKind.Xex`.

#### `GetTitleInfo`

Resolves the root executable in order: `default.xbe` (original Xbox), then `default.xex` (Xbox 360), then `default_mp.xbe`. Path and `Stream` overloads.

```csharp
public static TitleInfo? GetTitleInfo(string isoPath)
public static TitleInfo? GetTitleInfo(Stream imageStream, string imageName)
```

**Returns**: A `TitleInfo` with the title name, ID, region, disc and version, or `null` when no supported root executable is present. `TitleInfo.Kind` is `Xbe` or `Xex`; `TitleInfo.Xbe` and `TitleInfo.Xex` carry the source-specific metadata.

#### `GetXbeInfo`

Parses the original-Xbox XBEH header + certificate of a `.xbe` file inside the image — no reference tool does this: base address, entry point, section count, init flags, cert size/timestamp, title ID and UTF-16 title name (+ 16 alternate title IDs), allowed-media, region, and ratings bitmasks, disc number, version. All multi-byte fields are read little-endian (cert address is a load pointer: file offset = address − base). Path and `Stream` overloads.

```csharp
public static XbeInfo? GetXbeInfo(string isoPath, string internalPath)
public static XbeInfo? GetXbeInfo(Stream imageStream, string imageName, string internalPath)
```

**Returns**: An `XbeInfo` record, or `null` when the entry is missing, a directory, not an XBEH executable, or the certificate is out of range, below base, truncated, or the wrong size.

**Exceptions**:
- `FileNotFoundException` — input file does not exist (path overload)
- `XisoFormatException` — not a valid XISO image
- `IOException` — read errors

#### `XbeAssets`

Extracts the Microsoft logo bitmap, `$$XTIMAGE` title image or `$$XSIMAGE` save image from an XBE. The section walk is bounded by the XBE header/section table; DXT1/3/5, BGR24/BGRA32, XPR0 and the 54-byte title-image header are decoded with a BCL-only PNG writer. DDS output is a passthrough when the payload already is a DDS, otherwise a standard header is written around the decoded texture.

```csharp
public static XbeImage? GetLogo(string imagePath, string internalPath)
public static XbeImage? GetTitleImage(string imagePath, string internalPath)
public static XbeImage? GetSaveImage(string imagePath, string internalPath)
public static XbeImage? GetImage(string imagePath, string internalPath, XbeImageKind kind)
public static XbeImage? GetImage(Stream imageStream, string imageName, string internalPath,
    XbeImageKind kind)
```

**Returns**: An `XbeImage` (`Raw`, `Png`, `Dds`, dimensions and detected pixel format), or `null` when the asset is absent. Unsupported payloads return the record with `Png`/`Dds` set to `null` instead of throwing. `XbeInfo.HasLogoBitmap`, `HasTitleImage` and `HasSaveImage` report presence without decoding. The CLI exposes this as `--xbe-image`.

#### `AuditXiso`

Performs a deep integrity audit of an XISO image. Validates the header, walks the entire directory tree, checks sector bounds, detects cycles, and validates filenames and attributes. By default the audit also requires the optimized tag; pass `requireOptimizedTag: false` to audit raw (unconverted) images, where tag presence is reported through `IsOptimized` instead of failing the audit. Plain `.iso` and `.cso` images are both accepted.

```csharp
public static AuditResult AuditXiso(string isoPath)
public static AuditResult AuditXiso(string isoPath, bool requireOptimizedTag)
public static AuditResult AuditXiso(string isoPath, XisoAuditOptions options)
public static AuditResult AuditXiso(IBlockDevice dev, string isoName, XisoAuditOptions options)
```

| Parameter | Type | Description |
|-----------|------|-------------|
| `isoPath` | `string` | Path to the XISO file to audit. |
| `requireOptimizedTag` | `bool` | When `false`, a missing optimized tag is not an audit issue (default `true`). |
| `options` | `XisoAuditOptions` | `RequireOptimizedTag`, `VerifyData`, `HashAlgorithm` (SHA-256 default; MD5/SHA-1 accepted), `Progress`, `CancellationToken`. `VerifyData` reads every file extent end-to-end, reports truncation/unreadable data and sector-extent overlaps, and populates per-file hashes. |

**Returns**: An `AuditResult` record with `IsValid`, `FilesChecked`, `DirsChecked`, `Issues`, `IsOptimized`, `DataVerified`, `BytesChecked`, and `FileHashes` (lowercase hex keyed by image path).

**Exceptions**:
- `FileNotFoundException` — input file does not exist
- `IOException` — read errors

#### `Repair`

Repairs the audit's safely-patchable (class-C/ARC-05) issues in place: reserved or empty attribute bits (rewritten with `MaskAttributes`; an empty `0x00` file byte becomes `AttributeArc` while valid RO/HID/SYS/NOR bits are preserved), a missing optimized tag (exact `CreateXiso` tag bytes at offset 31337), path separators in filenames (length-preserving `_` substitution; left alone on collision), malformed directory-table padding (unreachable gap/tail bytes normalized to `0xFF`), and zero-length empty directories whose sector holds the empty-table sentinel (normalized to one sector). Every patch is length-preserving - image size never changes. Pointers from corrupt records are not trusted (converges over bounded passes); truncation, structural, duplicate/case-collision and refused classes are reported, never patched. A `.old` backup is written first unless `createBackup` is false. Progress and cancellation are supported.

```csharp
public static RepairResult Repair(string isoPath, bool createBackup = true, bool dryRun = false,
    XisoLogOptions? log = null, IProgress<ProgressInfo>? progress = null,
    CancellationToken cancellationToken = default)
```

**Returns**: A `RepairResult` record with `Fixed`, `Fixes` (structured `RepairFix` entries: `Kind`, `Path`, `Message`, `Offset`), `Remaining`, `BackupPath`, `DryRun`, and `Success` (true when the image now passes the audit).

**Exceptions**:
- `FileNotFoundException` — input file does not exist
- `InvalidDataException` — CISO container or split part (decompress/reassemble first)
- `XisoFormatException` — not a valid XISO image
- `IOException` — read or write errors

#### `Salvage`

Rebuilds a readable image from a corrupt one: a bounded walk reusing the auditor's hardening limits carries every entry reachable without tripping a truncation or structural gate into a staging directory, preserves the masked source attributes (RO/HID/SYS/NOR) on the rebuilt entries, then repacks it via `CreateXiso` into a fresh plain `.iso`. The source is only read, never modified (CISO input allowed); the rebuilt image is re-audited. Progress (entry staging events plus `FinishedPacking`) and cancellation are supported; cancelled runs clean staging and leave no partial output.

```csharp
public static SalvageResult Salvage(string sourcePath, string? outputPath = null,
    XisoLogOptions? log = null, IProgress<ProgressInfo>? progress = null,
    CancellationToken cancellationToken = default)
```

`outputPath` defaults to the source's directory plus the source stem with a `.salvaged.iso` suffix; an existing file is overwritten and a missing parent directory is created.

**Returns**: A `SalvageResult` record with `Copied`, `Skipped`, `Manifest` (`SkippedEntries` alias: structured `SalvageManifestEntry` items with `Path`, `Kind`/`Category`, `Reason`, `Sector`, `Size`, `Attributes`, `AvailableBytes`, `Offset`), `OutputPath`, and `OutputIssues` (`Success` when the rebuilt image passes the audit).

**Exceptions**:
- `FileNotFoundException` — source file does not exist
- `XisoFormatException` — not a valid XISO image, or the tree root itself is unreachable
- `IOException` — read or write errors, or repacking failed

#### `GetFileTime` / `SetFileTime`

Read and write the Windows FILETIME field of the volume descriptor (xdvdfs-compatible: `0` is 1601-01-01, the deterministic-image value). Path and `IBlockDevice` overloads for reading; the setter takes a raw value or a `DateTimeOffset` (see `FileTimeHelper`).

```csharp
public static ulong GetFileTimeRaw(string isoPath, int? skipSectors = null)
public static DateTimeOffset GetFileTime(string isoPath, int? skipSectors = null)
public static ulong GetFileTimeRaw(IBlockDevice dev, string isoName = "memory", int? skipSectors = null)
public static DateTimeOffset GetFileTime(IBlockDevice dev, string isoName = "memory", int? skipSectors = null)
public static void SetFileTime(string isoPath, ulong fileTime, int? skipSectors = null)
public static void SetFileTime(string isoPath, DateTimeOffset dateTime, int? skipSectors = null)
```

**Exceptions**:
- `FileNotFoundException` — input file does not exist (path overloads)
- `XisoFormatException` — not a valid XISO image
- `IOException` — read or write errors

---

Static class for creating and rewriting XISO disc images.

#### `CreateXiso`

Creates a new XISO from a local directory, or rewrites an existing ISO using a pre-built AVL tree.

```csharp
public static int CreateXiso(
    string rootDirectory,
    string? outputDirectory,
    AvlNode? inRoot,
    Stream? sourceStream,
    out string? outIsoPath,
    string? inName,
    ProgressCallback? progressCallback = null,
    CancellationToken cancellationToken = default,
    int? prependSectors = null,
    IReadOnlyList<string>? excludePatterns = null,
    IProgress<ProgressInfo>? progress = null,
    ulong? fileTime = null,
    long sourceDiscLseek = 0,
    XisoLayoutSpec? layout = null)
```

| Parameter | Type | Description |
|-----------|------|-------------|
| `rootDirectory` | `string` | Source directory for creation, or base name for rewrite mode. |
| `outputDirectory` | `string?` | Directory where the output ISO is written. When `null`, the current working directory is used. |
| `inRoot` | `AvlNode?` | Pre-built AVL tree root. When `null`, the tree is generated from the file system. |
| `sourceStream` | `Stream?` | Source ISO stream for reading file data in rewrite mode; `null` when creating from a file system. |
| `outIsoPath` | `out string?` | Receives the full path of the created output ISO file. |
| `inName` | `string?` | Explicit output filename. When `null`, the directory name plus `.iso` is used. |
| `progressCallback` | `ProgressCallback?` | Optional callback invoked with `(currentBytes, totalBytes)` during write. |
| `cancellationToken` | `CancellationToken` | Token to monitor for cancellation requests. |
| `prependSectors` | `int?` | Optional number of 2048-byte sectors to prepend to the output image before the XISO filesystem begins, leaving room for a video partition. The placeholder area is zero-filled; stored sector numbers remain partition-relative. Negative values throw `ArgumentOutOfRangeException`. |
| `excludePatterns` | `IReadOnlyList<string>?` | Optional glob patterns of files/directories to omit from the image when creating from a file system (see [`GlobMatcher`](#globmatcher)). Excluded directories are not recursed into. When `Logger.RemoveSystemUpdate` is set, `**/$SystemUpdate/**` is implicitly added. Ignored in rewrite mode. |
| `fileTime` | `ulong?` | Optional fixed FILETIME for the volume descriptor; `0` makes deterministic images. |
| `sourceDiscLseek` | `long` | Disc offset of the rewrite source stream (set by `XisoReader.Rewrite`). |
| `layout` | `XisoLayoutSpec?` | Optional explicit sector layout. Matching files/tables are written at their requested sectors; the rest are allocated first-fit around them. |

**Returns**: `0` on success, `1` on error.

#### `CreateXisoAsync`

Asynchronous wrapper around `CreateXiso`.

```csharp
public static async Task<(int Result, string? OutIsoPath)> CreateXisoAsync(
    string rootDirectory,
    string? outputDirectory,
    AvlNode? inRoot,
    Stream? sourceStream,
    string? inName,
    ProgressCallback? progressCallback = null,
    CancellationToken cancellationToken = default)
```

**Returns**: A tuple containing `Result` (0 on success) and `OutIsoPath`.

### Skip / Prepend Sectors (Redump-style images)

Xbox disc images (especially Redump dumps) contain a **video partition** followed by the
**game partition** (the XISO filesystem). When the game partition does not start at file
offset 0, pass the partition start to the read APIs via `skipSectors`:

```csharp
// XGD1 Redump image: game partition starts at sector 0xC180 (0x18300000 bytes)
int result = XisoReader.Extract("game.iso", "output", llCompat: false, skipSectors: 0xC180);
```

When creating an image that must sit after a video partition, use `prependSectors` to leave
zero-filled space at the start of the file. The two options are symmetric, enabling
round-trip reconstruction:

```csharp
// Write the game partition at the same offset it was read from
XisoWriter.CreateXiso(srcDir, outputDir, null, null, out _, "game.iso", null,
    prependSectors: 0xC180);
```

Both parameters are also exposed on the CLI as `--skip-sectors N` and `--prepend-sectors N`.

### Explicit sector-layout packing

`XisoLayoutSpec` fixes the sectors of named files and directory tables so a repack can
reproduce an existing image's layout:

```csharp
SectorLayout layout = XisoReader.GetSectorLayout("game.iso");
XisoLayoutSpec spec = XisoLayoutSpec.FromSectorLayout(layout);

// Or load the CLI's JSON / a compact "path=sector" text file
XisoLayoutSpec json = XisoLayoutSpec.Load("game.layout.json");
XisoLayoutSpec text = XisoLayoutSpec.ParseText("total-sectors=512\n/readme.txt=400\n");

XisoWriter.PackFromDirectory("game_dir", "repacked.iso", fileTime: 0, layout: spec);
```

- Matching entries are written at their requested sectors; a too-small extent,
  an overlap, an extent in the reserved system area (`[0, 33)`), or one outside
  `TotalSectors` throws `InvalidDataException` before writing.
- Unlisted source entries are allocated first-fit from `0x108` around the fixed
  extents. JSON layouts may contain extra entries (their extents are reserved);
  the compact text form rejects paths that are not in the source tree.
- `RemapFilesystem.BuildImage(..., layout: spec)` and `build-image --layout <file>`
  apply the same placement to remapped trees; the CLI also exposes `-c --layout`
  and `--pack <dir> --layout`.

### Disc metadata (`XisoDmi`, `XisoSecuritySector`)

`XisoDmi.Parse`/`ParseFile` parses 2048-byte DMI sectors (XGD1/XGD2-3 system,
XMID/XeMID, FILETIME, XOR key, Media ID, PFI CRC table, Xbox signature, final
checksum, warnings including empty Media ID/non-printable XeMID).
`XisoSecuritySector.Parse`/`ParseFile` parses full 2048-byte
security sectors (PFI/LBA geometry, CPR_MAI, CCRT/challenge/response tables,
little-endian XGD1 FILETIME/Unix timestamps/GUIDs, duplicated range tables and
per-entry range challenge IDs, CRC32/Redump/abgx hashes and warnings).
`XisoSecuritySector.Clean`, `.Repair` and `.Rebuild` provide the
clean-room fixed-angle cleaning, challenge-table repair and raw 2064-byte
lead-out sector rebuild paths; `XisoDiscInfo.Read` discovers and cross-validates
explicit or sibling `DMI.bin`/`SS.bin`/`SS_*.bin`/`*.ss` sidecars (PFI geometry
and layer break, DMI PFI CRC vs PVD wave/PFI metadata, Media ID/XeMID, SS PSN
data start/final and range tables, lower-confidence XGD type/wave fallback only
when the image size/PVD wave is inconclusive). `XisoSidecars.Discover`/`Resolve`
provides the shared sidecar/companion discovery rules (explicit options win;
ambiguous patterned sidecars are reported, not guessed), and
`XisoSidecars.DeriveBaseName` strips container extensions and split markers.

### Disc layout (`XisoDiscInfo`)

```csharp
XisoDiscLayout layout = XisoDiscInfo.Read("game.redump.iso");
XisoDiscLayout fromContainer = XisoDiscInfo.Read("game.cso");
bool known = XisoDiscInfo.IsKnownRedumpSize("game.redump.iso");
```

Reports the detected `XisoImageFormat`, XGD generation (`RAW`, `XGD1`, `XGD2`,
`XGD2 Hybrid`, `XGD3`), Redump type index/name, video and game partition
ranges, validated PFI fields/geometry and layer break, embedded (or
`sectors.txt`/SS-sidecar) security-sector ranges and consistency warnings.
`XisoDiscLayout.ToSectorsTxt()` formats the ranges as a `sectors.txt` sidecar
validated by `SecuritySectors.ParseFile`/`rebuild --security-sectors`.
Containers (CISO/CCI/split/GOD) report the logical game-partition view and mark
video/PFI fields unavailable.

### ISO9660 descriptors (`XisoIso9660`)

```csharp
Iso9660ImageInfo info = XisoIso9660.Read("standard.iso");
Iso9660ImageInfo fromVideo = XisoIso9660.Read("redump.iso", baseSector: 0);
foreach (Iso9660Descriptor descriptor in info.Descriptors)
    Console.WriteLine($"{descriptor.Sector}: {descriptor.Kind}");
```

Parses the ECMA-119 volume descriptor sequence starting at logical sector 16
(boot record with El Torito boot-catalog sector, primary/supplementary volume
descriptors with identifiers, volume/path-table geometry, root directory
record, dates and Joliet escape sequences, volume partition descriptors and the
set terminator) and reports mismatched endian copies or malformed records as
warnings. `baseSector` skips leading 2048-byte sectors. This is deliberately a
descriptor-only inspector, not a generic ISO9660 directory/path-table, UDF or
track-TOC reader; XDVDFS behavior stays on `XisoReader`/`XisoDiscInfo`.

### Redump DAT verification (`XisoDat`)

```csharp
IReadOnlyList<DatRom> roms = XisoDat.Parse("redump.dat");
DatVerificationResult result = XisoDat.Verify("redump.dat", ["game.iso", "game2.iso"]);
Console.WriteLine($"{result.Verified} verified, {result.Ambiguous} ambiguous, {result.NotInDat} not in DAT");
```

Parses Redump-style XML DATs (`datafile`/`datfile` → `game`/`machine` → `rom`)
from plain, `.gz` or `.zip` files, streams or text (`Parse`, `ParseText`,
`Verify` overloads), including namespaces and `software`/`disk`/`file`
variants; `DOCTYPE` declarations are ignored without resolving external DTDs or
entities, while custom entities are rejected. Matches whole images by
declared size plus MD5/SHA-1/CRC32. Size-only entries are ignored because they
cannot verify content. `ExpandImageInputs`/`verify-dat --recursive`
deterministically scans directories for supported image extensions.

### Name rules and host-I/O diagnostics

```csharp
string? error = XisoNameRules.GetComponentError("naïve file.txt"); // 42-char Latin-1 contract
string? pathError = XisoNameRules.GetPathError("/sub/日本語.txt");
string message = HostIoDiagnostics.Describe(exception, "writing the extracted file", path);
```

`XisoNameRules` enforces the Xbox 42-character component limit and Latin-1
storage. It also exposes optional Windows-1252 conversion helpers
(`DecodeCp1252`/`EncodeCp1252`, `DecodeName`/`EncodeName` with
`XisoNameCharset`) for bytes `0x80..0x9F` alongside byte-preserving
`DecodeLatin1`/`EncodeLatin1`; default readers keep the on-disk byte mapping.
`UnpackOptions.NameCharset`, `XisoPatchOptions.NameCharset` and the
`XisoWriter.CreateXiso`/`PackFromDirectory` charset overloads (CLI
`--charset`/`--name-charset`) opt into CP1252 at the host-name boundary.
`CreateNamePolicy` (`Warn`, `Sanitize`, `AutoRename`) is shared by create/pack
(`XisoWriter.PackFromDirectory`/`CreateXiso`) and `--copy-in`
(`XisoPatchOptions.NamePolicy`) to sanitize unsupported/overlong host components
and disambiguate collisions with `~N` suffixes. `HostIoDiagnostics` turns
permission-denied, long-path, sharing, existing-destination, illegal-name and
full-disk failures into actionable path/operation/fix messages.

### XRD archival metadata (`XisoXrd`)

```csharp
XisoXrdDocument doc = XisoXrd.Build("game.iso");
byte[] xrd = XisoXrd.Serialize(doc);          // or XisoXrd.Generate("game.iso")
XisoXrdValidationResult check = XisoXrd.Validate(xrd);
```

`XisoXrd` writes the SabreTools-compatible Xbox Rebuild/Recovery/Redump Data
binary format (`XRD\xFF\x00`): format version, XGD type/subtype/wave, ringcode
derived from the root XBE/XEX certificate, XBE and Xbox 360 certificate fields,
Redump/raw/cooked/video/wiped-video/filler sizes + CRC32/MD5/SHA-1, security
sector starts, per-file SHA-1 table, raw XDVDFS volume/layout descriptors and
directory records. Version-2 files also enumerate the ISO9660 video-partition
file table from the joined video L0/L1 view, hashing each file across the layer
boundary when needed. Non-Redump, trimmed or container inputs emit explicit
unknown markers (`0xFF` XGD type/subtype, zeroed unavailable digest blocks) and
`Warnings`; `XisoXrdOptions.ComputeImageHashes`/`IncludeFileHashes` allow
skipping expensive passes. `Validate` checks magic/version and the trailing
`XRDSize`/`XRDSHA1`. A real pressed-disc XRD oracle comparison is available as
an environment-gated test (`XISO_XRD_ORACLE_ISO`/`XISO_XRD_ORACLE_XRD` or
`XISO_XRD_ORACLE_DIR`).

### Skeleton overlay (`XisoSkeleton.Apply`)

```csharp
int files = XisoSkeleton.Apply("game.skeleton.xiso", "./game_files", "restored.iso", "game.hash");
```

Restores file data into a `XisoSkeleton.Petrify` skeleton, verifies the optional
`.hash` while writing (MD5, SHA-1 and SHA-256 digests are detected by length),
and reproduces the original image byte-for-byte. `Petrify` supports selecting
the sidecar algorithm (`HashAlgorithmName`), writing to streams
(`Petrify(Stream, Stream, TextWriter?, ...)`), `PetrifyAsync`, and structured
progress; `Apply`/`ApplyAsync` and `VerifyHashes` accept progress and
cancellation. When `Logger.MediaEnable` is enabled, `.xbe` source files are
written through the same deterministic media-enable patch as packed images, and
a supplied `.hash` sidecar must contain an entry for every skeleton file
(missing or empty entries are rejected before writing). Missing/extra source
files, size mismatches and hash mismatches are named exceptions before the
destination is replaced. `symlinkMode` and `strictNames` apply the same
create-time policies as `XisoWriter`.

### `GlobMatcher`

Matches relative paths against shell-style glob patterns. Used by `CreateXiso`
`excludePatterns`; also available as a standalone utility.

```csharp
var matcher = new GlobMatcher(["**/*.tmp", "**/node_modules/**"]);
bool excluded = matcher.IsMatch("sub/notes.tmp"); // true
```

Supported syntax (use `/` as the separator; matching is case-insensitive):

| Pattern | Meaning |
|---|---|
| `*` | Any characters within a single path segment |
| `?` | Exactly one character within a single path segment |
| `**` | As a complete segment: zero or more path segments. A trailing `/**` also matches the directory itself |
| `[abc]`, `[a-z]`, `[!abc]` | Character classes with optional `!`/`^` negation |
| `\x` | Escapes the next character |

Patterns without a leading `**/` are anchored to the source root. A trailing `/` is
treated as `/**`. On the CLI, patterns are passed via the repeatable `-X <glob>` flag;
`-s` implicitly adds `**/$SystemUpdate/**` (create side matches entries named exactly
`$SystemUpdate`, unlike the extract-side `-s` check which uses substring matching).

---

### Logger

Static class providing configurable text output. All output is thread-safe and can be redirected.

#### Properties

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Out` | `TextWriter` | `Console.Out` | Writer for normal output. Set to `TextWriter.Null` to discard. |
| `Error` | `TextWriter` | `Console.Error` | Writer for error output. Set to `TextWriter.Null` to discard. |

#### Fields

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `Quiet` | `bool` | `false` | When `true`, suppresses all non-error output. |
| `RealQuiet` | `bool` | `false` | When `true`, suppresses all output including errors. |
| `RouteInfoToError` | `bool` | `false` | When `true`, `Log`/`LogLine`/`Flush` write to `Error` instead of `Out` (CLI `--json` keeps stdout machine-readable). |
| `Warned` | `bool` | `false` | Set to `true` when a warning is issued during processing. |
| `TotalBytes` | `long` | `0` | Cumulative bytes written across the current operation. |
| `TotalFiles` | `int` | `0` | Cumulative files processed in the current operation. |
| `TotalBytesAllIsos` | `long` | `0` | Cumulative bytes across all processed ISO images. |
| `TotalFilesAllIsos` | `int` | `0` | Cumulative file count across all processed ISO images. |
| `RemoveSystemUpdate` | `bool` | `false` | When `true`, files in `$SystemUpdate` folders are skipped. |
| `MediaEnable` | `bool` | `true` | When `true`, `.xbe` files are automatically patched for media-enable during creation/rewrite and `XisoSkeleton.Apply`; conversion validation accepts the expected patch. |
| `XboxDiscLseek` | `long` | `0` | Disc lseek offset detected during verification, used in rewrite mode. |

#### Methods

```csharp
// Writes a formatted message to Out (unless Quiet is true).
public static void Log(string message, params object?[] args)

// Writes a line to Out (unless Quiet is true). No format arguments.
public static void LogLine(string message)

// Flushes Out (unless Quiet is true).
public static void Flush()

// Writes a formatted error message to Error (unless RealQuiet is true).
public static void LogErr(string message, params object?[] args)
```

---

### AvlTree

Static class providing AVL (Adelson-Velsky/Landis) balanced binary search tree operations. Used internally for XISO directory indexing but exposed for advanced scenarios.

#### `AvlCompareKey`

Compares two strings case-insensitively using ASCII rules.

```csharp
public static int AvlCompareKey(string lhs, string rhs)
```

#### `AvlFetch`

Looks up a node in the AVL tree by filename.

```csharp
public static AvlNode? AvlFetch(AvlNode? root, string filename)
```

**Returns**: The matching `AvlNode` or `null` if not found.

#### `AvlInsert`

Inserts a node into the AVL tree, rebalancing as needed. Duplicate filenames are rejected.

```csharp
public static AvlResult AvlInsert(ref AvlNode? root, AvlNode node)
```

**Returns**:
- `AvlResult.AvlBalanced` — tree grew taller
- `AvlResult.NoErr` — insertion completed without height change
- `AvlResult.AvlError` — duplicate key

#### `AvlTraverseDepthFirst`

Traverses the AVL tree depth-first in the specified order.

```csharp
public static int AvlTraverseDepthFirst(
    AvlNode? root,
    TraversalCallback callback,
    object? context,
    AvlTraversalMethod method,
    int depth)
```

**Returns**: `0` if the full traversal completed, or the non-zero value returned by the callback (early termination).

#### `FreeTree`

Frees an entire AVL tree by clearing all node references so the garbage collector can reclaim memory.

```csharp
public static void FreeTree(AvlNode? root)
```

---

### BoyerMoore

Implements the Boyer-Moore string search algorithm for efficient pattern matching in byte arrays. Used internally for media-enable patching of `.xbe` files.

```csharp
public class BoyerMoore
{
    public BoyerMoore(byte[] pattern, int alphabetSize = 256)
    public void Init()
    public int Search(byte[] text, int startIndex, int length)
    public int Search(byte[] text)
    public void Done()
}
```

| Member | Description |
|--------|-------------|
| Constructor | Initializes a new pattern matcher with the given pattern and alphabet size. |
| `Init()` | Builds the bad-character and good-suffix shift tables. Must be called before `Search`. |
| `Search(byte[], int, int)` | Searches for the pattern within a subrange of the text buffer. Returns the index of the first match, or `-1`. Throws `InvalidOperationException` if `Init` was not called (or after `Done`). |
| `Search(byte[])` | Searches the entire text buffer starting at offset 0. Same `InvalidOperationException` contract. |
| `Done()` | Releases the shift tables. Re-initialize before searching again. |

---

### FileTimeHelper

Static helper for converting between .NET timestamps and Windows FILETIME values.

```csharp
public static class FileTimeHelper
{
    public static void WriteFileTimeNow(Span<byte> destination)
}
```

Writes the current UTC time as a Windows FILETIME (two little-endian 32-bit words, 8 bytes total) into the destination span. Used internally for writing timestamps into XISO headers.

---

### Constants

Static class containing all magic values, offsets, and constants used by the XISO format. See the IntelliSense tooltips or XML documentation for detailed descriptions.

Key constants include:

| Constant | Value | Description |
|----------|-------|-------------|
| `HeaderData` | `"MICROSOFT*XBOX*MEDIA"` | XISO header magic string |
| `HeaderOffset` | `0x10000` | Offset of XISO header from start of image |
| `SectorSize` | `2048` | One sector = 2 KB |
| `RootDirectorySector` | `0x108` | Sector index of root directory table |
| `GlobalLseekOffset` | `0x0FD90000` | Sector offset for GLOBAL layout |
| `Xgd2LseekOffset` | `0x0FD90000` | Sector offset for XGD2 layout (same as Global) |
| `Xgd3LseekOffset` | `0x02080000` | Sector offset for XGD3 layout |
| `Xgd1LseekOffset` | `0x18300000` | Sector offset for XGD1 layout |
| `ReadWriteBufferSize` | `0x00200000` | 2 MB buffer for file copy operations |
| `ExisoVersion` | `"2.7.1 (01.11.14)"` | extract-xiso baseline this port tracks (provenance only; not printed) |
| `Banner` | — | Startup banner: XISOSharp product version (MinVer stamp) + platform + repository URL |
| `NumSectors(uint size)` | — | Computes the number of sectors required to hold `size` bytes |

---

## Data Types

### Enums

#### `ExtractMode`

Operating mode for XISO image processing.

| Value | Description |
|-------|-------------|
| `GenerateAvl` | Build the AVL tree directory structure without writing an output file. |
| `Extract` | Extract files from the XISO image to disk. |
| `List` | List the contents of the XISO image to the logger. |
| `Rewrite` | Rewrite the XISO image with an optimized AVL directory structure. |
| `Tree` | Recursively list all files with sizes in a tree format. |
| `Verify` | Deep-audit the XISO image: validate header, walk tree, check sector bounds, detect cycles. |

#### `ExtractError`

Error codes for non-fatal extraction failures.

| Value | Code | Description |
|-------|------|-------------|
| `ErrEndOfSector` | `-5001` | Unexpected end of sector while reading a directory entry chain. |
| `ErrIsoRewritten` | `-5002` | XISO image has already been rewritten (optimized format detected). |
| `ErrIsoNoFiles` | `-5003` | XISO image references no files in its directory table. |
| `ErrFileTruncated` | `-5004` | File data ends before the reported size (truncated image or entry pointing past end of image). |
| `ErrFileWrite` | `-5005` | Destination file or directory could not be created or written. |
| `ErrExtractFailed` | `-5006` | End-of-run summary of a `ContinueOnError` run: one or more files failed (message lists each). |

#### `SymlinkMode`

Create-time host-link policy for `XisoWriter`, `RemapFilesystem` and
`XisoSkeleton.Apply`.

| Value | Description |
|-------|-------------|
| `Follow` | Default: file links pack their target's bytes; directory reparse points are skipped. |
| `Skip` | Omit file and directory links, logging each skip. |
| `Reject` | Fail with the offending link path before any output is written. |

#### `DatMatchStatus`

Result of matching one image against a Redump DAT.

| Value | Description |
|-------|-------------|
| `Verified` | Exactly one DAT entry matched every declared hash. |
| `Ambiguous` | More than one DAT entry matched. |
| `NotInDat` | No DAT entry matched the image. |

#### `AvlResult`

Result codes returned by AVL tree insertion.

| Value | Description |
|-------|-------------|
| `NoErr` | Operation completed successfully without requiring rebalancing. |
| `AvlError` | An error occurred during the operation (e.g., duplicate key). |
| `AvlBalanced` | Operation completed and the tree was rebalanced. |

#### `AvlTraversalMethod`

Traversal order when walking an AVL tree.

| Value | Description |
|-------|-------------|
| `Prefix` | Pre-order: visit node before children. |
| `Infix` | In-order: visit left child, then node, then right child. |
| `Postfix` | Post-order: visit children before node. |

#### `AvlSkew`

Skew direction of an AVL tree node.

| Value | Description |
|-------|-------------|
| `NoSkew` | Node is balanced (subtrees have equal height). |
| `LeftSkew` | Left subtree is taller. |
| `RightSkew` | Right subtree is taller. |

---

### Records

#### `VolumeInfo`

Metadata about an XISO volume descriptor.

| Property | Type | Description |
|----------|------|-------------|
| `IsValid` | `bool` | Whether the volume magic is valid. |
| `RootDirSector` | `uint` | Sector index of the root directory table. |
| `RootDirSize` | `uint` | Size of the root directory table in bytes. |
| `DiscLseek` | `long` | Disc lseek offset detected during probing. |
| `DiscFormat` | `string` | Friendly disc-layout identity from `DiscLseek` (`RAW`, `GLOBAL (XGD2)`, `XGD3`, `XGD2 Hybrid`, `XGD1`, `Unknown`; `Unknown` when invalid). |
| `FileLength` | `long` | Total size of the ISO file in bytes. |
| `TotalSectors` | `long` | Total number of sectors in the ISO. |
| `CreationTime` | `DateTimeOffset?` | Descriptor FILETIME as UTC time (`null` when invalid; raw 0 = 1601-01-01); agrees with `XisoReader.GetFileTime`. |
| `FileTimeRaw` | `ulong` | Raw FILETIME field as stored in the descriptor. |
| `DescriptorSector` | `int` | Partition-relative descriptor sector: `32` for standard layouts, `0` for rebuilt sector-0 images (the partition shift is `DiscLseek`); `-1` when invalid. |

#### `XisoDiscLayout` / `DiscPartition` / `DiscPhysicalFormatInfo` / `DiscSecuritySectorRange`

`XisoDiscInfo.Read` result. The layout carries the detected format, XGD/Redump
type and wave, optional video L0/L1 and game-partition `DiscPartition` ranges,
optional PFI fields (`BookType`, `LayerCount`, `Layer0EndSector`, data-area
bounds), security-sector ranges and warning strings. `DiscPartition` exposes
byte and sector offsets plus `Available`; `DiscSecuritySectorRange` exposes the
start/end sector and 4096-sector count.

#### `DatVerificationResult` / `DatImageMatch` / `DatRom`

`XisoDat.Verify` result: `Images` keeps input order, each `DatImageMatch` carries
`Status`, the image's full size/MD5/SHA-1/CRC32 and matched `Matches`, and
`MissingRoms` lists DAT entries not matched by any supplied image. `Verified`,
`Ambiguous`, `NotInDat`, `Missing` and `Passed` are aggregate helpers.

#### `FileHashEntry`

One file in a generated sidecar: `Path`, `Size`, `Algorithm` (`sha1`, `sha256`
or `md5`) and `HashHex`.

#### `EntryInfo`

Metadata about a single directory entry within an XISO image.

| Property | Type | Description |
|----------|------|-------------|
| `Name` | `string` | Filename of the entry. |
| `IsDirectory` | `bool` | Whether this entry is a directory. |
| `StartSector` | `uint` | Sector index where the entry's data begins. |
| `FileSize` | `uint` | Size of the file data in bytes (0 for directories). |
| `Attributes` | `byte` | Raw attribute byte (see `Constants` for flag definitions). |
| `LeftChildOffset` | `ushort` | Left child offset in the directory tree (0 if none). |
| `RightChildOffset` | `ushort` | Right child offset in the directory tree (0 if none). |

#### `AuditResult`

Result of a deep integrity audit of an XISO image.

| Property | Type | Description |
|----------|------|-------------|
| `IsValid` | `bool` | Whether the image passed all checks. |
| `FilesChecked` | `int` | Number of file entries audited. |
| `DirsChecked` | `int` | Number of directory entries audited. |
| `Issues` | `IReadOnlyList<string>` | List of human-readable issues found during the audit. |
| `IsOptimized` | `bool` | Whether the optimized tag was found (audit does not fail on it when `requireOptimizedTag` is `false`). |

#### `RepairResult`

Outcome of an in-place repair pass (`Repair`).

| Property | Type | Description |
|----------|------|-------------|
| `Fixed` | `IReadOnlyList<string>` | Applied (or dry-run would-be) fixes. |
| `Fixes` | `IReadOnlyList<RepairFix>` | Structured detail (`Kind`, `Path`, `Message`, `Offset`) matching `Fixed`. |
| `Remaining` | `IReadOnlyList<string>` | Post-repair audit issues; empty when the image passes. |
| `BackupPath` | `string?` | Path of the `.old` pre-repair backup, or `null` when none was written. |
| `DryRun` | `bool` | Whether this was a preview pass that changed nothing. |
| `Success` | `bool` | True when `Remaining` is empty. |

#### `SalvageResult`

Outcome of a salvage rebuild (`Salvage`).

| Property | Type | Description |
|----------|------|-------------|
| `Copied` | `IReadOnlyList<string>` | Carried image-internal paths (directories carry a trailing `/`). |
| `Skipped` | `IReadOnlyList<string>` | Dropped entries with reasons. |
| `Manifest` / `SkippedEntries` | `IReadOnlyList<SalvageManifestEntry>` | Structured skipped/corrupt entries with `Path`, `Kind`/`Category`, `Reason`, `Sector`, `Size`, `Attributes`, `AvailableBytes`, `Offset`. |
| `OutputPath` | `string` | Path of the rebuilt plain `.iso` image. |
| `OutputIssues` | `IReadOnlyList<string>` | Re-audit issues of the rebuilt image. |
| `Success` | `bool` | True when the rebuilt image passes the audit. |

#### `XexInfo`

Xbox 360 XEX2 header of an executable inside the image (`GetXexInfo`).

| Property | Type | Description |
|----------|------|-------------|
| `ModuleFlags` | `uint` | Module flags. |
| `HeaderSize` | `uint` | Header size in bytes. |
| `EntryPoint` | `uint` | Entry point address. |
| `ImageBaseAddress` | `uint` | Image base address. |
| `ImageSize` | `uint` | Image size in bytes. |
| `LoadAddress` | `uint` | Load address. |
| `Region` | `uint` | Region bitmask. |
| `AllowedMediaTypes` | `uint` | Allowed-media bitmask. |
| `MediaId` | `uint` | Media ID. |
| `TitleId` | `uint` | Title ID. |
| `Version` | `uint` | Version. |
| `Platform` | `byte` | Platform byte. |
| `DiscNumber` | `byte` | Disc number of a multi-disc title. |
| `DiscCount` | `byte` | Total disc count. |
| `EncryptionType` | `ushort` | Encryption type. |
| `CompressionType` | `ushort` | File compression type (0 = none, 1 = basic, 2 = normal, 3 = delta). |

#### `XexTitleInfo`

XDBF/XSRC title metadata of an Xbox 360 executable inside the image (`GetXexTitleInfo`).

| Property | Type | Description |
|----------|------|-------------|
| `XexPath` | `string` | Image-internal path of the executable. |
| `TitleName` | `string` | Title name from XSRC/XSTR (empty when absent). |
| `Publisher` / `Developer` / `Genre` / `Description` | `string?` | XSRC product-information strings. |
| `Thumbnail` | `byte[]?` | Raw XDBF `0x8000` thumbnail payload (usually PNG/JPEG). |
| `HasThumbnail` | `bool` | Whether a thumbnail payload was present. |
| `TitleId` / `TitleIdHex` | `uint` / `string` | Title ID from the XEX execution info. |
| `Info` | `XexInfo` | Full XEX2 header metadata. |

#### `XbeInfo`

Original-Xbox XBEH header + certificate of an executable inside the image (`GetXbeInfo`).

| Property | Type | Description |
|----------|------|-------------|
| `BaseAddress` | `uint` | Image base address (retail: `0x00010000`). |
| `EntryPoint` | `uint` | Entry point address. |
| `SectionCount` | `uint` | Number of section headers. |
| `InitFlags` | `uint` | Init flags (e.g. `0x01` mount utility drive). |
| `CertSize` | `uint` | Certificate size in bytes (retail: 464, `0x1D0`). |
| `CertTimeDate` | `uint` | Certificate timestamp (raw DWORD). |
| `TitleId` | `uint` | Title ID from the certificate. |
| `TitleName` | `string` | Title name from the certificate (UTF-16, up to 40 chars). |
| `AlternateTitleIds` | `uint[]` | Alternate title IDs (16 entries, usually zero). |
| `AllowedMedia` | `uint` | Allowed-media bitmask (`0x01` hard disk … `0x80` media board). |
| `GameRegion` | `uint` | Game-region bitmask (`0x01` NA, `0x02` JP, `0x04` RoW). |
| `GameRatings` | `uint` | Game-ratings bitmask (ESRB etc.). |
| `DiskNumber` | `uint` | Disc number of a multi-disc title. |
| `Version` | `uint` | Game version from the certificate. |
| `HasLogoBitmap` | `bool` | Whether the image header points at a logo bitmap. |
| `HasTitleImage` | `bool` | Whether the executable has a `$$XTIMAGE` section. |
| `HasSaveImage` | `bool` | Whether the executable has a `$$XSIMAGE` section. |

#### `XbeImage`

An image extracted from an XBE (`XbeAssets`).

| Property | Type | Description |
|----------|------|-------------|
| `Kind` | `XbeImageKind` | `Logo`, `Title` or `Save`. |
| `SectionName` | `string` | Section name (`$$XTIMAGE`/`$$XSIMAGE`) or `logo`. |
| `Width` / `Height` | `int` | Decoded dimensions (0 when unknown). |
| `PixelFormat` | `string` | Detected source format (for example `DXT1`, `BGR24`, `XPR0/DXT5`). |
| `Raw` | `byte[]` | Raw on-disk payload. |
| `Png` | `byte[]?` | BCL-generated PNG, or `null` when unsupported. |
| `Dds` | `byte[]?` | DDS passthrough/generated DDS, or `null` when unsupported. |

---

### Classes

#### `AvlNode`

Node in an AVL balanced binary search tree. Used to index XISO directory entries by filename.

| Field | Type | Description |
|-------|------|-------------|
| `Offset` | `uint` | Byte offset of this node's directory entry within its parent sector. |
| `DirStart` | `long` | Start byte position of the directory table this node belongs to. |
| `Filename` | `string` | Filename (case-insensitive key for the AVL tree). |
| `FileSize` | `uint` | Size of the file in bytes, or size of the directory entry table for directories. |
| `StartSector` | `uint` | Sector index where the file data or subdirectory table begins. |
| `Subdirectory` | `AvlNode?` | Root of an AVL tree containing the children of this directory node, or `EmptySubdirectory`. |
| `OldStartSector` | `uint` | Original sector position before rewrite. |
| `Skew` | `AvlSkew` | Current balance state of this node. |
| `Left` | `AvlNode?` | Left child in the AVL tree. |
| `Right` | `AvlNode?` | Right child in the AVL tree. |
| `EmptySubdirectory` | `static AvlNode` | Singleton sentinel representing an empty subdirectory. |

#### `DirEntry`

Represents an on-disk directory entry in the XISO filesystem.

| Field | Type | Description |
|-------|------|-------------|
| `Left` | `DirEntry?` | Left child directory entry in the on-disk tree. |
| `Parent` | `DirEntry?` | Parent directory entry. |
| `AvlNode` | `AvlNode?` | Associated AVL node that indexes this entry by filename. |
| `Filename` | `string` | Filename of the file or directory. |
| `FilenameLength` | `byte` | Length of the filename in bytes (ASCII). |
| `ROffset` | `ushort` | Right-child offset (in DWORDs) within the directory sector. |
| `Attributes` | `byte` | File attribute flags (e.g., `Constants.AttributeDir`, `Constants.AttributeArc`). |
| `FileSize` | `uint` | Size of the file in bytes, or size of the directory entry table for directories. |
| `StartSector` | `uint` | Sector index where the file data or subdirectory begins. |

#### `CreateList`

Describes a source directory and optional output name for creating an XISO image. Entries can be chained for batch creation.

| Property | Type | Description |
|----------|------|-------------|
| `Path` | `string` | Source directory path whose contents will be packed into the XISO. |
| `Name` | `string?` | Optional output filename. When `null`, the directory name is used. |
| `Next` | `CreateList?` | Next entry in a linked list of creation tasks, or `null`. |

---

### Delegates

#### `ProgressCallback`

```csharp
public delegate void ProgressCallback(long currentValue, long finalValue);
```

Invoked during extraction/creation to report progress.
- `currentValue` — number of bytes processed so far
- `finalValue` — total number of bytes to process (may be `0` if unknown)

#### `TraversalCallback`

```csharp
public delegate int TraversalCallback(AvlNode node, object? context, int depth);
```

Invoked for each node during an AVL tree traversal.
- `node` — the current tree node being visited
- `context` — arbitrary context object passed to the traversal
- `depth` — current depth within the tree (0 = root)
- **Returns**: `0` to continue traversal; any non-zero value stops the traversal

---

### Exceptions

#### `ExtractErrorException`

Thrown when a non-fatal extraction error occurs.

```csharp
public class ExtractErrorException : Exception
{
    public ExtractError ErrorCode { get; }
    public ExtractErrorException(ExtractError code)
}
```

| Member | Type | Description |
|--------|------|-------------|
| `ErrorCode` | `ExtractError` | The specific error code that caused this exception. |

#### `ExtractFileException`

Per-file extraction failure carrying the full error context: which entry failed,
where it lives in the image, where it was going on disk, and the underlying
cause as `InnerException`. `Message` reads
`Failed to extract "<entry>" (sector N, M bytes) -> "<dest>": <reason>`.
Collected across a `ContinueOnError` run and summarized as `ErrExtractFailed`.

```csharp
public sealed class ExtractFileException : ExtractErrorException
{
    public string InternalPath { get; }
    public string DestPath { get; }
    public uint StartSector { get; }
    public long FileSize { get; }
    public long BytesRead { get; }
}
```

#### `XisoFormatException`

Thrown when an XISO image has an invalid format - missing or corrupt header magic, truncated image, or sector pointers that exceed file bounds.

```csharp
public class XisoFormatException : IOException
{
    public XisoFormatException(string message)
}
```

#### `XisoPathNotFoundException`

Typed path-miss exception thrown by new adapter APIs such as `StfsImage` when an
image-internal path does not exist. It derives from `IOException`, preserves the
historical `Path not found: <path>` message and exposes `InternalPath`. Legacy
sector-image APIs keep throwing `InvalidDataException` with the same message and
attach the path in `Exception.Data`; use
`XisoPathErrors.IsPathNotFound(exception, out string? path)` to classify either
form without matching message text.

```csharp
public sealed class XisoPathNotFoundException : IOException
{
    public string InternalPath { get; }
}
```

#### `XisoEmptyException`

Thrown when an XISO image is structurally valid but contains no files.

```csharp
public class XisoEmptyException : ExtractErrorException
{
    public XisoEmptyException()
}
```

#### `XisoFileTooLargeException`

Thrown when a file exceeds the maximum size supported by the XISO format (4 GB, the 32-bit unsigned integer limit).

```csharp
public class XisoFileTooLargeException : IOException
{
    public string FileName { get; }
    public long FileSize { get; }
}
```

---

## Usage Examples

### Extracting Files from an XISO

```csharp
using XISOSharp;

var result = XisoReader.DecodeXiso(
    xisoPath: "game.iso",
    outputPath: "extracted_files",
    mode: ExtractMode.Extract,
    outIsoPath: out _,
    llCompat: false);

if (result == 0)
    Console.WriteLine("Extraction completed successfully.");
```

With a custom progress callback:

```csharp
XisoReader.DecodeXiso(
    "game.iso", "output", ExtractMode.Extract, out _,
    llCompat: false,
    cancellationToken: CancellationToken.None);

// Access stats after completion:
Console.WriteLine($"Processed {Logger.TotalFiles} files, {Logger.TotalBytes} bytes");
```

### Listing Files in an XISO

```csharp
using XISOSharp;

// Lists all files in the XISO to the configured Logger output
XisoReader.DecodeXiso("game.iso", null, ExtractMode.List, out _);
```

Output appears on `Logger.Out` (defaults to `Console.Out`) and includes filename, size, and starting sector for each entry.

### Rewriting an XISO

Rewriting rebuilds the directory structure into an optimized AVL layout, reducing fragmentation and potentially improving read performance on original Xbox hardware.

```csharp
XisoReader.DecodeXiso(
    xisoPath: "game.iso",
    outputPath: "rewritten",
    mode: ExtractMode.Rewrite,
    outIsoPath: out var rewrittenPath,
    llCompat: false);

Console.WriteLine($"Rewritten ISO written to: {rewrittenPath}");

// Optionally delete the original after successful rewrite
if (File.Exists(rewrittenPath))
    File.Delete("game.iso");
```

### Creating an XISO from a Directory

```csharp
using XISOSharp;

var result = XisoWriter.CreateXiso(
    rootDirectory: "my_game_files",
    outputDirectory: "output",
    inRoot: null,           // Null to generate AVL tree from filesystem
    sourceStream: null,     // Null when creating from filesystem
    outIsoPath: out var isoPath,
    inName: "my_game.iso",
    progressCallback: null,
    cancellationToken: CancellationToken.None);

if (result == 0)
    Console.WriteLine($"ISO created at: {isoPath}");
```

### Auditing, Repairing, and Salvaging an XISO

No reference tool repairs images — these APIs diagnose and recover corrupt ones:

```csharp
using XISOSharp;

// Diagnose: header, full tree walk, sector bounds, cycles, names; the optimized
// tag is required by default — pass requireOptimizedTag: false for raw images.
AuditResult audit = XisoReader.AuditXiso("game.iso");
if (!audit.IsValid)
    foreach (var issue in audit.Issues)
        Console.WriteLine($"  - {issue}");
Console.WriteLine($"optimized: {audit.IsOptimized}");

// Repair what is safely patchable in place (keeps game.iso.old unless disabled)
RepairResult repaired = XisoReader.Repair("game.iso");
Console.WriteLine($"fixed {repaired.Fixed.Count}, remaining {repaired.Remaining.Count}");

// Truncated / structurally damaged: rebuild reachable entries into a fresh image
SalvageResult salvaged = XisoReader.Salvage("game.iso"); // -> game.salvaged.iso
Console.WriteLine($"carried {salvaged.Copied.Count}, dropped {salvaged.Skipped.Count}");
```

### Progress Reporting

The `ProgressCallback` delegate provides real-time progress during creation and extraction:

```csharp
void OnProgress(long current, long total)
{
    if (total > 0)
    {
        var pct = (double)current / total * 100;
        Console.Write($"\rProgress: {pct:F1}% ({current:N0} / {total:N0} bytes)");
    }
    else
    {
        Console.Write($"\rBytes written: {current:N0}");
    }
}

XisoWriter.CreateXiso(
    "source", "output", null, null, out _,
    inName: "game.iso",
    progressCallback: OnProgress);
```

### Cancellation Support

Both `DecodeXiso` and `CreateXiso` accept a `CancellationToken`:

```csharp
var cts = new CancellationTokenSource();

// Cancel after 30 seconds
cts.CancelAfter(TimeSpan.FromSeconds(30));

try
{
    XisoReader.DecodeXiso("large.iso", "output", ExtractMode.Extract, out _,
        cancellationToken: cts.Token);
}
catch (OperationCanceledException)
{
    Console.WriteLine("Operation was cancelled.");
}
```

Async overloads are also available:

```csharp
var cts = new CancellationTokenSource();

var (result, outPath) = await XisoReader.DecodeXisoAsync(
    "game.iso", "output", ExtractMode.Extract,
    cancellationToken: cts.Token);
```

### Suppressing Output

Configure `Logger.Quiet` or `Logger.RealQuiet` before calling any API:

```csharp
// Suppress informational output, keep errors
Logger.Quiet = true;

// Suppress ALL output including errors
Logger.RealQuiet = true;

XisoReader.DecodeXiso("game.iso", "output", ExtractMode.Extract, out _);
```

Reset them after processing if you need normal output for subsequent operations.

### Disabling Media-Enable Patching

By default, `.xbe` files are automatically patched to bypass media-check on modified Xbox consoles. Disable this behavior:

```csharp
Logger.MediaEnable = false;

XisoWriter.CreateXiso("source", "output", null, null, out _, "game.iso", null);
```

### Skipping System Update Folders

```csharp
Logger.RemoveSystemUpdate = true;

XisoReader.DecodeXiso("game.iso", "output", ExtractMode.Extract, out _);
```

When enabled, any files within a `$SystemUpdate` folder are excluded from extraction and creation.

### Redirecting Log Output

Send log output to a file or custom `TextWriter`:

```csharp
using var logWriter = new StreamWriter("xiso.log");

Logger.Out = logWriter;
Logger.Error = logWriter;

XisoReader.DecodeXiso("game.iso", "output", ExtractMode.Extract, out _);

logWriter.Flush();
```

For concurrent operations, pass `XisoLogOptions` directly (or use an
`XisoLogScope` when calling code you do not control) instead of changing the
process-wide `Logger` settings:

```csharp
using XISOSharp.Logging;

XisoWriter.PackFromDirectory("src", "game.iso",
    log: new XisoLogOptions { Sink = mySink, RemoveSystemUpdate = true });
XisoReader.Rewrite("game.iso", "out", out _,
    log: new XisoLogOptions { Sink = mySink, MediaEnable = false });
```

`XisoLogOptions` also carries `Quiet`, `RealQuiet`, `Out`/`Error`,
`RouteInfoToError`, `Warned`, `XboxDiscLseek` and forwarding hooks; scoped sinks
honor `Quiet`/`RealQuiet`, and nested policy-only scopes inherit the nearest
enclosing sink and its static-output suppression. `XisoLogScope` is
`AsyncLocal`-based, so two tasks can log independently, and explicit `log` parameters (or `Log` properties on
`UnpackOptions`, `XisoPatchOptions`, `XisoConversionOptions`,
`XisoValidationOptions`, `XisoAuditOptions` and `XisoRebuildOptions`) are
available across writer, reader, validator, skeleton, Redump, ZAR, CISO/CCI,
splitter, remap, patcher, operations, disc-info and security-sector APIs. Static
`Logger` output remains the fallback when no scope is active.

### Packing from a Source Filesystem

`ISourceFilesystem` lets a custom store be packed without host paths
(`MemoryFilesystem` implements both the source and destination interfaces):

```csharp
MemoryFilesystem source = new();
// ... populate source files ...
XisoWriter.PackFromDirectory(source, "src", "game.iso", fileTime: 0);
```

The output is byte-identical to packing an equivalent directory. Entries are
enumerated through `DirectoryExists`/`EnumerateEntries` and read through
`OpenRead`; the writer sorts them ordinally. `CreateXiso`/`PackFromDirectory`
also accept a seekable writable `Stream` or an `IBlockDevice` as the output
target, and `XisoReader.Rewrite`/`DecodeXiso` can rewrite directly to a stream.

For consumers that need an `image.iso` view without host temp files,
`VirtualXisoBlockDevice.Create(source)` (or `FromDirectory`) materializes the
directory tables, descriptors and optimized tag in memory and serves file
extents lazily from the source tree:

```csharp
using VirtualXisoBlockDevice virtualImage = VirtualXisoBlockDevice.Create(source);
using Stream imageView = virtualImage.OpenRead();
// Pass imageView or virtualImage (IBlockDevice) to readers/hashers,
// or materialize the synthesized image to a destination with virtualImage.WriteTo(dest).
```

`XisoPatcher.CopyIntoImage` accepts host paths, `ISourceFilesystem` trees and
file streams as copy sources, and file-path, writable `Stream` or
`IBlockDevice` targets. For containers, split sets, GOD/STFS and ZAR sources,
`CopyIntoNewImage` repacks the patched tree into a new plain ISO without
mutating the source.

### Direct conversion pipelines

`XisoConverter` provides the same streaming conversion matrix as the CLI's
`convert` verb: plain/Redump/split ISO, CISO, CCI, GOD/SVOD, ZAR and XBLA/XBLIG
STFS sources to ISO, CISO, CCI or ZAR. Sector sources stream through
`XisoImageSource.OpenRead`; STFS is exposed as a lazy `ISourceFilesystem` over
`StfsPackage.CopyTo`. No host directory is extracted; a bounded temporary ISO
file is used only where CISO/CCI need a seekable rewritten logical stream.

```csharp
using XISOSharp.Models;

XisoConverter.Convert(@"C:\games\game.redump.iso", @"C:\games\game.cso",
    new XisoConversionOptions
    {
        SkipSectors = 16,
        RemoveSystemUpdate = true,
        FileTime = 0,
        CisoLevel = 9,
    });

using MemoryStream isoStream = new();
XisoConverter.ConvertToIso(
    File.OpenRead(@"C:\games\game.1.cci"),
    "game.1.cci",
    isoStream,
    new XisoConversionOptions { FileTime = 0 });
```

`XisoConversionFormat` selects `Iso`, `Ciso`, `Cci` or `Zar` explicitly (or
`GetOutputFormat(path)` infers it from the extension). ZAR output is inherently
deterministic and rejects prepended sectors or a non-zero `FileTime`.
`XisoConversionOptions.Log` routes logs and policy overrides through every
rewrite, pack, ZAR and CISO/CCI compression stage.
`XisoValidationOptions` also provides opt-in policy checks:
`VerifyAttributes` (entry attribute bytes, with canonical `0x10`/`0x20` for host
directories), `RequireDeterministicAttributes` (canonical output attributes),
`VerifyVolumeTimestamp`/`ExpectedVolumeFileTime`, and
`VerifySectorLayout`/`VerifySectorGaps` (overlap detection and internal
free-sector gap comparison across container-aware image views). Policy issues
carry a structured `Detail` string in `ValidationResult`, `LogResult`,
`WriteReport` and `validate --json`. The CLI `convert` verb (including the GUI ZAR tab) routes
through this pipeline; image/container outputs use atomic temp files and
refuse paths that collide with any source container part.

### Sparse Outputs

Pre-sized writer and extraction outputs are marked sparse where supported
(NTFS and Unix), and CISO/CCI decompression/ZAR extraction skip all-zero
chunks. Unsupported file systems fall back to dense allocation with identical
bytes and lengths.

### Graphical Progress (WPF / Blazor)

The `ProgressCallback` delegate integrates naturally into GUI frameworks:

```csharp
// WPF example
var progress = new Progress<(long current, long total)>(p =>
{
    Dispatcher.Invoke(() =>
    {
        if (p.total > 0)
            progressBar.Value = (double)p.current / p.total * 100;
        statusLabel.Text = $"{p.current:N0} / {p.total:N0} bytes";
    });
});

await Task.Run(() =>
{
    XisoReader.DecodeXiso("game.iso", "output", ExtractMode.Extract, out _,
        cancellationToken: tokenSource.Token);
});
```

---

## Error Handling

The library uses a combination of return codes and exceptions:

| Mechanism | Usage |
|-----------|-------|
| **Return code** (`int`) | `0` = success, non-zero = failure. Returned by `DecodeXiso` and `CreateXiso`. |
| `ExtractErrorException` | Thrown for non-fatal extraction errors. Check `ErrorCode` for the specific error. |
| `ExtractFileException` | Per-file extraction failure (entry, sector, expected/actual bytes, OS cause as inner). |
| `XisoFormatException` | Thrown when an XISO image has an invalid format (corrupt header, truncated, bad sector pointers). |
| `XisoEmptyException` | Thrown when an XISO image contains no files. |
| `XisoFileTooLargeException` | Thrown when a file exceeds the 4 GB XISO format limit. |
| `InvalidDataException` | Thrown when a requested path does not exist within the XISO. |
| `IOException` | Thrown for file read/write errors. |
| `FileNotFoundException` | Thrown when the input file does not exist. |
| `OperationCanceledException` | Thrown when a `CancellationToken` is triggered. |

**Example:**

```csharp
try
{
    var result = XisoReader.DecodeXiso("game.iso", "output", ExtractMode.Extract, out _);
    if (result != 0)
        Console.Error.WriteLine("Operation failed.");
}
catch (ExtractErrorException ex)
{
    Console.Error.WriteLine($"Extract error: {ex.ErrorCode} - {ex.Message}");
}
catch (InvalidDataException ex)
{
    Console.Error.WriteLine($"Invalid XISO: {ex.Message}");
}
```

---

## Thread Safety

The core processing engine is **not thread-safe** for concurrent operations on the same file. However:

- Each call to `DecodeXiso` or `CreateXiso` is self-contained and safe to call from different threads when processing different files.
- `CreateXiso`/`PackFromDirectory` use absolute host paths and per-operation progress state: concurrent creates run independently and never change the process working directory. A caller-supplied `inRoot` without host paths is resolved once against the caller's CWD. `Extract`/`UnpackImage` resolve entry paths through a `LocalFilesystem` rooted at the output directory, so extraction never changes the CWD either; `UnpackImage(..., IFilesystem)` targets any custom store.
- `Logger` is safe for concurrent access across multiple operations.
- Async overloads (`DecodeXisoAsync`, `CreateXisoAsync`) run the synchronous engine on a thread pool thread via `Task.Run`, which is safe for UI thread responsiveness.

---

## Compatibility

| Target | Version |
|--------|---------|
| .NET 8 | `net8.0` |
| .NET 9 | `net9.0` |
| .NET 10 | `net10.0` |
| .NET 11 | `net11.0` |

The library targets all four TFMs with C# 15. `net8.0`/`net9.0` remain
compatibility targets even though those runtimes are out of support; `net10.0`
is LTS and `net11.0` is STS (see
[Support Policy](https://github.com/purelogiccode/XISOSharp/blob/master/docs/support-policy.md)).
Its runtime dependencies beyond the .NET runtime are [ZArchiveSharp](https://www.nuget.org/packages/ZArchiveSharp)
(ZAR archive support), [CCISharp](https://www.nuget.org/packages/CCISharp)
(CCI/CCIM containers) and [StfsSharp](https://www.nuget.org/packages/StfsSharp)
(GOD/SVOD and XBLA/XBLIG STFS readers); everything else is BCL-only.

---

## Performance

- **2 MB read/write buffer** for file copy operations, configurable via `Constants.ReadWriteBufferSize`.
- **Bounded copy-in streaming**: host files, `ISourceFilesystem` entries and streams copy through 64 KiB buffers (non-seekable streams spool to a delete-on-close temp file); `.xbe` media-enable scanning keeps a 7-byte carry instead of loading the file. `ArchitectureHardeningBatchTests` asserts bounded allocation for 16 MiB host/8 MiB stream copy-in and `XisoEndToEndBenchmarks` includes `CopyInHostFile`/`CopyInSeekableStream`/`CopyInNonSeekableStream`/`CopyInDirectory` with `[MemoryDiagnoser]`.
- **Boyer-Moore search** for efficient `.xbe` media-enable pattern matching.
- **AVL balanced tree** for O(log n) directory lookups during create/rewrite.
- **Synchronous I/O** for maximum throughput; async overloads are provided for UI responsiveness, not I/O concurrency.
- The library produces **byte-identical output** to the original C `extract-xiso` tool (reference build [`202609111233`](https://github.com/XboxDev/extract-xiso/releases/tag/build-202609111233)).

---

## License

MIT License — see the [LICENSE](LICENSE) file included in the package for full terms.
