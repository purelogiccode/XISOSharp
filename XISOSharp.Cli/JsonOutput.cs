using System.Text.Json.Serialization;

namespace XISOSharp.Cli;

#pragma warning disable MA0048 // Related JSON DTOs are grouped intentionally.

/// <summary>
/// Source-generated JSON DTOs for <c>--json</c> (PlanToEnhance Phase 6). The
/// schema is intentionally flat and versioned by <c>schemaVersion</c>; command
/// output always writes JSON to stdout while human progress stays on stderr.
/// </summary>
internal sealed record JsonVersion(
    int SchemaVersion,
    string Command,
    string XisoSharp,
    string CciSharp,
    string ZArchiveSharp,
    string Runtime,
    string Os,
    string Architecture,
    string? Commit);

/// <summary>Volume summary shared by <c>info</c> and <c>sector-layout</c>.</summary>
internal sealed record JsonVolume(
    bool IsValid,
    string Format,
    long FileLength,
    long TotalSectors,
    long DiscOffset,
    int DescriptorSector,
    uint RootDirSector,
    uint RootDirSize,
    string? FileTime,
    ulong FileTimeRaw);

/// <summary>One directory entry (recursive list/tree output).</summary>
internal sealed record JsonEntry(
    string Path,
    string Name,
    bool IsDirectory,
    uint StartSector,
    long Size,
    byte Attributes);

/// <summary>One direct-child entry in <c>info</c> output.</summary>
internal sealed record JsonInfoEntry(
    string Name,
    bool IsDirectory,
    uint StartSector,
    long Size,
    byte Attributes,
    int LeftChildOffset,
    int RightChildOffset);

/// <summary><c>info</c> command payload.</summary>
internal sealed record JsonInfo(
    int SchemaVersion,
    string Command,
    string Source,
    string Path,
    JsonVolume Volume,
    List<JsonInfoEntry> Entries);

/// <summary>One image's recursive listing.</summary>
internal sealed record JsonImageListing(
    string Source,
    int FileCount,
    long TotalBytes,
    List<JsonEntry> Entries);

/// <summary><c>list</c>/<c>tree</c> command payload.</summary>
internal sealed record JsonListing(
    int SchemaVersion,
    string Command,
    List<JsonImageListing> Images);

/// <summary>One checksum result.</summary>
internal sealed record JsonChecksum(
    string Path,
    string Algorithm,
    string Hash);

/// <summary><c>checksum</c> command payload (always an array, even for one input).</summary>
internal sealed record JsonChecksums(
    int SchemaVersion,
    string Command,
    List<JsonChecksum> Checksums,
    List<JsonReportItem>? Errors = null);

/// <summary>One extent in a sector layout.</summary>
internal sealed record JsonExtent(
    string Path,
    bool IsDirectory,
    uint StartSector,
    uint SectorCount,
    long Size);

/// <summary>One contiguous sector range.</summary>
internal sealed record JsonRange(
    uint StartSector,
    uint SectorCount);

/// <summary><c>sector-layout</c> command payload.</summary>
internal sealed record JsonSectorLayout(
    int SchemaVersion,
    string Command,
    string Source,
    JsonVolume Volume,
    int FileCount,
    int DirCount,
    List<JsonExtent> Entries,
    List<JsonRange> UsedRanges,
    List<JsonRange> FreeRanges);

/// <summary><c>ranges</c> command payload.</summary>
internal sealed record JsonRanges(
    int SchemaVersion,
    string Command,
    string Source,
    List<JsonRange> System,
    List<JsonRange> Files);

/// <summary><c>filetime</c> command payload.</summary>
internal sealed record JsonFileTime(
    int SchemaVersion,
    string Command,
    string Source,
    string Iso8601,
    ulong Raw,
    string Hex);

/// <summary><c>xex-info</c> command payload.</summary>
internal sealed record JsonXexInfo(
    int SchemaVersion,
    string Command,
    string Source,
    string Path,
    uint ModuleFlags,
    uint HeaderSize,
    uint EntryPoint,
    uint ImageBaseAddress,
    uint ImageSize,
    uint LoadAddress,
    uint Region,
    uint AllowedMediaTypes,
    uint MediaId,
    uint TitleId,
    uint Version,
    byte Platform,
    byte DiscNumber,
    byte DiscCount,
    ushort EncryptionType,
    ushort CompressionType,
    string? TitleName = null,
    string? Publisher = null,
    string? Developer = null,
    string? Genre = null,
    string? Description = null,
    bool? HasThumbnail = null,
    string? CertificateMediaId = null,
    string? RegionNames = null,
    uint BaseVersion = 0,
    uint SavegameId = 0);

/// <summary><c>xbe-info</c> command payload.</summary>
internal sealed record JsonXbeInfo(
    int SchemaVersion,
    string Command,
    string Source,
    string Path,
    uint BaseAddress,
    uint EntryPoint,
    uint SectionCount,
    uint InitFlags,
    uint CertSize,
    uint CertTimeDate,
    uint TitleId,
    string TitleName,
    uint[] AlternateTitleIds,
    uint AllowedMedia,
    uint GameRegion,
    uint GameRatings,
    uint DiskNumber,
    uint Version,
    bool HasLogoBitmap = false,
    bool HasTitleImage = false,
    bool HasSaveImage = false,
    uint XbeTimestamp = 0,
    uint HeaderSize = 0,
    uint CertificateOffset = 0,
    bool CertificateOffsetMatchesHeaderSize = true,
    string? TitleIdDisplay = null);

/// <summary>One side of a conversion validation report.</summary>
internal sealed record JsonValidationSide(
    string Path,
    int FileCount,
    int DirCount,
    long TotalBytes);

/// <summary>One validation issue.</summary>
internal sealed record JsonValidationIssue(
    string Type,
    string Path,
    long SourceSize,
    long OutputSize,
    string? SourceHash,
    string? OutputHash,
    string? Detail = null);

/// <summary>Policy checks enabled for a validation run.</summary>
internal sealed record JsonValidationPolicy(
    bool Attributes,
    bool DeterministicAttributes,
    bool SectorLayout,
    bool VolumeTimestamp);

/// <summary><c>validate</c> command payload.</summary>
internal sealed record JsonValidation(
    int SchemaVersion,
    string Command,
    string Source,
    string Output,
    bool Checksums,
    bool Passed,
    JsonValidationSide SourceSummary,
    JsonValidationSide OutputSummary,
    List<JsonValidationIssue> Issues,
    JsonValidationPolicy? Policy = null);

/// <summary>Full-image hashes for one input.</summary>
internal sealed record JsonImageHash(
    string Source,
    long TotalBytes,
    string Crc32,
    string Md5,
    string Sha1,
    string Sha256,
    string Sha3256);

/// <summary><c>hash</c> command payload.</summary>
internal sealed record JsonImageHashes(
    int SchemaVersion,
    string Command,
    List<JsonImageHash> Hashes,
    List<JsonReportItem>? Errors = null);

/// <summary>One entry in a <c>verify-hashes</c> report.</summary>
internal sealed record JsonHashEntry(
    string Path,
    string Status,
    string? ExpectedSha1,
    string? ActualSha1,
    string? Algorithm = null);

/// <summary>One file in a generated <c>--file-hashes</c> sidecar.</summary>
internal sealed record JsonFileHashEntry(
    string Path,
    long Size,
    string Algorithm,
    string Hash);

/// <summary><c>file-hashes</c> command payload.</summary>
internal sealed record JsonFileHashes(
    int SchemaVersion,
    string Command,
    string Source,
    string? Output,
    string Algorithm,
    int FileCount,
    long TotalBytes,
    List<JsonFileHashEntry> Entries,
    bool? Skipped = null,
    string? Error = null);

/// <summary><c>verify-hashes</c> command payload.</summary>
internal sealed record JsonHashVerification(
    int SchemaVersion,
    string Command,
    string Source,
    string HashFile,
    bool Passed,
    int Checked,
    int Matched,
    int Mismatched,
    int Missing,
    int Extra,
    List<JsonHashEntry> Entries,
    bool? Skipped = null,
    string? Error = null);

/// <summary>One disc-layout partition range.</summary>
internal sealed record JsonDiscRange(
    string Name,
    long ByteOffset,
    long ByteLength,
    long StartSector,
    long SectorCount,
    bool Available);

/// <summary>One security-sector range.</summary>
internal sealed record JsonDiscSecurityRange(
    long StartSector,
    long EndSector,
    long SectorCount);

/// <summary>Physical Format Information fields observed in a Redump image.</summary>
internal sealed record JsonDiscPfi(
    long ByteOffset,
    int BookType,
    int PartVersion,
    int DiscSize,
    int MaximumRate,
    int LayerCount,
    int TrackPath,
    int LayerType,
    long DataStartSector,
    long DataEndSector,
    long Layer0EndSector,
    int Reserved = 0,
    int TrackDensity = 0,
    int LinearDensity = 0,
    int BcaReserved = 0,
    int Bca = 0);

/// <summary><c>disc-info</c> command payload.</summary>
internal sealed record JsonDiscInfo(
    int SchemaVersion,
    string Command,
    string Source,
    string Format,
    bool IsContainer,
    long FileLength,
    long TotalSectors,
    JsonVolume Volume,
    string DiscFormat,
    string XgdType,
    int? RedumpTypeIndex,
    bool RedumpSizeMatch,
    string? RedumpTypeName,
    int? VideoTypeIndex,
    string? VideoTypeName,
    string? Wave,
    JsonDiscRange? VideoL0,
    JsonDiscRange? VideoL1,
    JsonDiscRange? GamePartition,
    JsonDiscPfi? Pfi,
    string? SecuritySectorsSource,
    List<JsonDiscSecurityRange> SecuritySectors,
    List<string> Warnings,
    JsonDmiInfo? Dmi = null,
    JsonSsInfo? SecuritySector = null,
    string? DmiSidecarPath = null,
    string? SecuritySectorSidecarPath = null,
    string? SectorsTxtPath = null);

/// <summary>One ECMA-119 directory record in an <c>iso9660-info</c> payload.</summary>
internal sealed record JsonIso9660DirectoryRecord(
    long ExtentSector,
    int ExtendedAttributeSectors,
    long DataLength,
    int Flags,
    int FileUnitSize,
    int InterleaveGap,
    int VolumeSequenceNumber,
    string Name,
    bool IsDirectory);

/// <summary>Parsed primary/supplementary volume descriptor payload.</summary>
internal sealed record JsonIso9660VolumeDescriptor(
    string SystemIdentifier,
    string VolumeIdentifier,
    long VolumeSpaceSize,
    int VolumeSetSize,
    int VolumeSequenceNumber,
    int LogicalBlockSize,
    long PathTableSize,
    long TypeLPathTableSector,
    long OptionalTypeLPathTableSector,
    long TypeMPathTableSector,
    long OptionalTypeMPathTableSector,
    JsonIso9660DirectoryRecord? RootDirectory,
    string VolumeSetIdentifier,
    string PublisherIdentifier,
    string DataPreparerIdentifier,
    string ApplicationIdentifier,
    string CopyrightFileIdentifier,
    string AbstractFileIdentifier,
    string BibliographicFileIdentifier,
    string? CreationDate,
    string? ModificationDate,
    string? ExpirationDate,
    string? EffectiveDate,
    int FileStructureVersion,
    string ApplicationUse,
    string? EscapeSequences,
    bool IsJoliet);

/// <summary>Parsed boot record payload.</summary>
internal sealed record JsonIso9660BootRecord(
    string BootSystemIdentifier,
    string BootIdentifier,
    long? BootCatalogSector);

/// <summary>Parsed volume partition descriptor payload.</summary>
internal sealed record JsonIso9660PartitionDescriptor(
    string SystemIdentifier,
    string VolumePartitionIdentifier,
    long VolumePartitionStartSector,
    long VolumePartitionSize);

/// <summary>One descriptor in an ISO9660 volume descriptor sequence.</summary>
internal sealed record JsonIso9660Descriptor(
    long Sector,
    long ByteOffset,
    int TypeCode,
    string Kind,
    string StandardIdentifier,
    int Version,
    JsonIso9660BootRecord? BootRecord = null,
    JsonIso9660VolumeDescriptor? Volume = null,
    JsonIso9660PartitionDescriptor? Partition = null);

/// <summary><c>iso9660-info</c> command payload.</summary>
internal sealed record JsonIso9660Info(
    int SchemaVersion,
    string Command,
    string Source,
    long FileLength,
    long BaseSector,
    long DescriptorByteOffset,
    bool HasTerminator,
    List<JsonIso9660Descriptor> Descriptors,
    List<string> Warnings);

/// <summary>Parsed DMI sidecar payload.</summary>
internal sealed record JsonDmiInfo(
    int SchemaVersion,
    string Command,
    string Source,
    bool Valid,
    string System,
    int SystemByte,
    int XgdGeneration,
    string? Xmid,
    ulong FileTimeRaw,
    string? FileTime,
    int? XorKeyId,
    string? XorKeyName,
    string? MediaId,
    string? XeMid,
    bool HasTrailer,
    string? PfiCrc,
    string? PfiCrcKey,
    bool? XboxSignatureValid,
    ulong? FinalChecksum,
    List<string> Warnings);

/// <summary>PFI fields embedded in a security sector.</summary>
internal sealed record JsonSsPfi(
    int Version,
    int BookType,
    int MaximumRate,
    int DiscSize,
    int LayerType,
    int Path,
    int LayerCount,
    int Reserved,
    int TrackDensity,
    int LinearDensity,
    int BcaReserved,
    int Bca,
    long LbaDataStart,
    long LbaLayerBreak,
    long LbaDataFinal);

/// <summary>Security-sector range entry payload.</summary>
internal sealed record JsonSsRange(
    int Index,
    long StartPsn,
    long EndPsn,
    long StartLba,
    long EndLba,
    long Layer1StartLba,
    long Layer1EndLba);

/// <summary>Parsed security-sector sidecar payload.</summary>
internal sealed record JsonSsInfo(
    int SchemaVersion,
    string Command,
    string Source,
    bool Valid,
    int XgdType,
    string System,
    string Profile,
    bool IsXgd3Ssv2,
    uint LayerBreakRaw,
    int RangeCount,
    JsonSsPfi? Pfi,
    uint Unknown1,
    uint Unknown2,
    string Sha1Unknown,
    string CprMai,
    int CcrtVersion,
    int CcrtCount,
    int EncryptedChallengeCount,
    int ChallengeCount,
    int ResponseEntryCount,
    List<JsonSsRange> Ranges,
    bool DuplicateRangesMatch,
    string SsCrc32,
    string? RedumpCrc32,
    string? FixedAnglesCrc32,
    string? InternalCrc32,
    string? AbgxFilename,
    string? MediaId,
    int? Marker49E,
    int? Marker4Ba,
    int? Marker5Fa,
    int? Marker65F,
    string? CreationTime,
    string? AuthoringTime,
    string? MasteringTime,
    string? CertificateTime,
    List<string> Warnings);

/// <summary>Result of a <c>clean-ss</c>/<c>repair-ss</c>/<c>rebuild-ss</c> verb.</summary>
internal sealed record JsonSsTransform(
    int SchemaVersion,
    string Command,
    string Source,
    string? Output,
    bool DryRun,
    bool Written,
    int InputBytes,
    int OutputBytes);

/// <summary><c>title-info</c> command payload.</summary>
internal sealed record JsonTitleInfo(
    int SchemaVersion,
    string Command,
    string Source,
    string XbePath,
    string TitleName,
    uint TitleId,
    string TitleIdHex,
    uint GameRegion,
    string GameRegionName,
    uint DiskNumber,
    uint Version,
    string? Kind = null,
    string? XexPath = null,
    string? Publisher = null,
    string? Developer = null,
    string? Genre = null,
    string? Description = null,
    bool? HasThumbnail = null,
    byte? DiscCount = null);

/// <summary><c>title-info</c> command payload for a GOD/SVOD container.</summary>
internal sealed record JsonGodTitleInfo(
    int SchemaVersion,
    string Command,
    string Source,
    string Kind,
    string HeaderPath,
    string TitleName,
    uint TitleId,
    string TitleIdHex,
    byte DiscNumber,
    byte DiscCount,
    string? XexPath = null,
    string? Publisher = null,
    string? Developer = null,
    string? Genre = null,
    string? Description = null,
    bool? HasThumbnail = null);

/// <summary><c>title-info</c> command payload for a single-file XBLA/XBLIG STFS package.</summary>
internal sealed record JsonStfsTitleInfo(
    int SchemaVersion,
    string Command,
    string Source,
    string Kind,
    string PackagePath,
    string TitleName,
    uint TitleId,
    string TitleIdHex,
    byte DiscNumber,
    byte DiscCount,
    uint ContentType,
    string? XexPath = null,
    string? Publisher = null,
    string? Developer = null,
    string? Genre = null,
    string? Description = null,
    bool? HasThumbnail = null);

/// <summary>One issue in a structured STFS validation report.</summary>
internal sealed record JsonStfsValidationIssue(string Area, string Reason);

/// <summary>Structured <c>StfsValidationReport</c> payload.</summary>
internal sealed record JsonStfsValidation(
    bool IsValid,
    int FilesChecked,
    int BlocksChecked,
    int HashTablesChecked,
    long BytesChecked,
    List<JsonStfsValidationIssue> Issues);

/// <summary><c>stfs-info</c> command payload (STFS package layout + title + optional validation).</summary>
internal sealed record JsonStfsInfo(
    int SchemaVersion,
    string Command,
    string Source,
    string Kind,
    string PackagePath,
    string TitleName,
    uint TitleId,
    string TitleIdHex,
    byte DiscNumber,
    byte DiscCount,
    uint ContentType,
    long PackageLength,
    uint HeaderSize,
    long FirstBlockOffset,
    uint TotalBlockCount,
    uint FreeBlockCount,
    ushort FileTableBlockCount,
    uint FileTableBlockNumber,
    bool IsReadOnlyFormat,
    int FileCount,
    int DirectoryCount,
    long TotalFileSize,
    JsonStfsValidation? Validation = null);

/// <summary>GOD/SVOD volume title metadata payload.</summary>
internal sealed record JsonGodVolumeTitle(
    string HeaderPath,
    string TitleName,
    uint TitleId,
    string TitleIdHex,
    byte DiscNumber,
    byte DiscCount);

/// <summary><c>god-info</c> command payload (GOD/SVOD volume layout + optional title).</summary>
internal sealed record JsonGodInfo(
    int SchemaVersion,
    string Command,
    string Source,
    string HeaderPath,
    string DataDirectory,
    uint DataFileCount,
    uint StartingBlock,
    uint DataBlockCount,
    bool EnhancedGdf,
    long Length,
    List<string> Parts,
    JsonGodVolumeTitle? Title = null);

/// <summary>One XRD image digest block.</summary>
internal sealed record JsonXrdDigest(long Size, string Crc32, string Md5, string Sha1);

/// <summary><c>xrd</c> command payload.</summary>
internal sealed record JsonXrd(
    int SchemaVersion,
    string Command,
    string Source,
    string Output,
    bool IsRedumpDump,
    byte Version,
    byte XgdType,
    string XgdTypeName,
    byte XgdSubtype,
    string XgdSubtypeName,
    string Ringcode,
    int FileCount,
    int DirectoryCount,
    int VideoFileCount,
    JsonXrdDigest Redump,
    JsonXrdDigest RawXiso,
    JsonXrdDigest CookedXiso,
    JsonXrdDigest VideoIso,
    JsonXrdDigest? WipedVideoIso,
    JsonXrdDigest Filler,
    string? XboxTitleName,
    uint? XboxTitleId,
    string? Xbox360MediaId,
    bool Validated,
    List<string> Warnings);

/// <summary><c>verify-dat</c> DAT entry payload.</summary>
internal sealed record JsonDatRom(
    string Game,
    string Name,
    long Size,
    string? Md5,
    string? Sha1,
    string? Crc);

/// <summary><c>verify-dat</c> image payload.</summary>
internal sealed record JsonDatImage(
    string Image,
    string Status,
    long Size,
    string Md5,
    string Sha1,
    string Crc,
    List<JsonDatRom> Matches);

/// <summary><c>verify-dat</c> command payload.</summary>
internal sealed record JsonDatVerification(
    int SchemaVersion,
    string Command,
    string Dat,
    bool Passed,
    int Verified,
    int Missing,
    int Ambiguous,
    int NotInDat,
    int Images,
    List<JsonDatImage> Results,
    List<JsonDatRom> MissingRoms,
    List<JsonReportItem>? Errors = null);

/// <summary>One item in a generic mutating/batch operation report.</summary>
internal sealed record JsonReportItem(
    string Source,
    string? Output,
    string Status,
    int ExitCode,
    string? Error = null);

/// <summary>Versioned report payload for mutating and batch operations.</summary>
internal sealed record JsonBatchReport(
    int SchemaVersion,
    string Command,
    bool Success,
    bool Cancelled,
    string? Error,
    int Total,
    int Converted,
    int Skipped,
    int Failed,
    int FailedValidation,
    int Deleted,
    List<JsonReportItem> Items);

/// <summary>One structured in-place repair change.</summary>
internal sealed record JsonRepairFix(
    string Kind,
    string Path,
    string Message,
    long? Offset = null);

/// <summary><c>repair</c> command payload: batch report fields plus detailed fixes/remaining issues.</summary>
internal sealed record JsonRepairReport(
    int SchemaVersion,
    string Command,
    bool Success,
    bool Cancelled,
    string? Error,
    int Total,
    int Converted,
    int Skipped,
    int Failed,
    int FailedValidation,
    int Deleted,
    List<JsonReportItem> Items,
    string Source,
    bool DryRun,
    string? BackupPath,
    List<JsonRepairFix> Fixed,
    List<string> Remaining);

/// <summary>One skipped/corrupt entry in a salvage manifest.</summary>
internal sealed record JsonSalvageManifestEntry(
    string Path,
    string Kind,
    string Reason,
    long? Sector = null,
    long? Size = null,
    byte? Attributes = null,
    long? AvailableBytes = null,
    long? Offset = null);

/// <summary><c>salvage</c> command payload: batch report fields plus carried entries and manifest.</summary>
internal sealed record JsonSalvageReport(
    int SchemaVersion,
    string Command,
    bool Success,
    bool Cancelled,
    string? Error,
    int Total,
    int Converted,
    int Skipped,
    int Failed,
    int FailedValidation,
    int Deleted,
    List<JsonReportItem> Items,
    string Source,
    string Output,
    List<string> Copied,
    List<JsonSalvageManifestEntry> Manifest,
    List<string> OutputIssues,
    string? ManifestPath = null);

/// <summary>Standalone <c>--salvage-manifest</c> file payload.</summary>
internal sealed record JsonSalvageManifest(
    int SchemaVersion,
    string Command,
    string Source,
    string Output,
    List<string> Copied,
    List<string> Skipped,
    List<JsonSalvageManifestEntry> Manifest,
    List<string> OutputIssues);

/// <summary>One NDJSON progress record emitted by <c>--progress-json</c>.</summary>
internal sealed record JsonProgressEvent(
    int SchemaVersion,
    string Command,
    string Event,
    int Index,
    int Total,
    string? Source = null,
    string? Output = null,
    string? Status = null,
    int? ExitCode = null,
    string? Error = null);

/// <summary><c>file-hashes --batch</c> command payload.</summary>
internal sealed record JsonFileHashesBatch(
    int SchemaVersion,
    string Command,
    bool Success,
    int FileCount,
    long TotalBytes,
    List<JsonFileHashes> Results,
    List<JsonReportItem>? Errors = null);

/// <summary><c>verify-hashes --batch</c> command payload.</summary>
internal sealed record JsonHashVerificationBatch(
    int SchemaVersion,
    string Command,
    bool Success,
    int Checked,
    int Matched,
    int Mismatched,
    int Missing,
    int Extra,
    int Images,
    int Skipped,
    List<JsonHashVerification> Results,
    List<JsonReportItem>? Errors = null);

/// <summary>
/// Trim/AOT-safe source-generation context for every <c>--json</c> payload.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JsonVersion))]
[JsonSerializable(typeof(JsonInfo))]
[JsonSerializable(typeof(JsonListing))]
[JsonSerializable(typeof(JsonChecksums))]
[JsonSerializable(typeof(JsonSectorLayout))]
[JsonSerializable(typeof(JsonRanges))]
[JsonSerializable(typeof(JsonFileTime))]
[JsonSerializable(typeof(JsonXexInfo))]
[JsonSerializable(typeof(JsonXbeInfo))]
[JsonSerializable(typeof(JsonValidation))]
[JsonSerializable(typeof(JsonImageHashes))]
[JsonSerializable(typeof(JsonHashVerification))]
[JsonSerializable(typeof(JsonFileHashes))]
[JsonSerializable(typeof(JsonDiscInfo))]
[JsonSerializable(typeof(JsonIso9660Info))]
[JsonSerializable(typeof(JsonDmiInfo))]
[JsonSerializable(typeof(JsonSsInfo))]
[JsonSerializable(typeof(JsonSsTransform))]
[JsonSerializable(typeof(JsonTitleInfo))]
[JsonSerializable(typeof(JsonGodTitleInfo))]
[JsonSerializable(typeof(JsonStfsTitleInfo))]
[JsonSerializable(typeof(JsonStfsInfo))]
[JsonSerializable(typeof(JsonGodInfo))]
[JsonSerializable(typeof(JsonXrd))]
[JsonSerializable(typeof(JsonDatVerification))]
[JsonSerializable(typeof(JsonBatchReport))]
[JsonSerializable(typeof(JsonRepairReport))]
[JsonSerializable(typeof(JsonRepairFix))]
[JsonSerializable(typeof(JsonSalvageReport))]
[JsonSerializable(typeof(JsonSalvageManifest))]
[JsonSerializable(typeof(JsonSalvageManifestEntry))]
[JsonSerializable(typeof(JsonReportItem))]
[JsonSerializable(typeof(JsonProgressEvent))]
[JsonSerializable(typeof(JsonFileHashesBatch))]
[JsonSerializable(typeof(JsonHashVerificationBatch))]
internal sealed partial class JsonOutputContext : JsonSerializerContext;
