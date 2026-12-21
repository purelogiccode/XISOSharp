using System.Diagnostics.CodeAnalysis;

namespace XISOSharp.Models;

#pragma warning disable MA0048 // File name must match type name — related inspection types are grouped intentionally

/// <summary>
/// Type of an ECMA-119/ISO9660 volume descriptor (the first byte of the
/// 2048-byte descriptor sector).
/// </summary>
public enum Iso9660DescriptorKind
{
    /// <summary>Unrecognized descriptor type code.</summary>
    Unknown = -1,

    /// <summary>Boot record (type 0, for example El Torito).</summary>
    BootRecord = 0,

    /// <summary>Primary volume descriptor (type 1).</summary>
    PrimaryVolume = 1,

    /// <summary>Supplementary/enhanced volume descriptor (type 2, for example Joliet).</summary>
    SupplementaryVolume = 2,

    /// <summary>Volume partition descriptor (type 3).</summary>
    VolumePartition = 3,

    /// <summary>Volume descriptor set terminator (type 255).</summary>
    Terminator = 255,
}

/// <summary>
/// One ECMA-119 directory record (used for the root directory record in the
/// primary/supplementary volume descriptors).
/// </summary>
/// <param name="ExtentSector">Logical block number recorded in the extent location field.</param>
/// <param name="ExtendedAttributeSectors">Number of extended-attribute logical blocks before the data.</param>
/// <param name="DataLength">Data length in bytes.</param>
/// <param name="Flags">Raw file flags byte (bit 1 = directory).</param>
/// <param name="FileUnitSize">File unit size (interleaved files).</param>
/// <param name="InterleaveGap">Interleave gap size.</param>
/// <param name="VolumeSequenceNumber">Volume sequence number.</param>
/// <param name="Name">Decoded file identifier (root record reports <c>"."</c>).</param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public inspection payload: consumers render every field.")]
public sealed record Iso9660DirectoryRecord(
    long ExtentSector,
    int ExtendedAttributeSectors,
    long DataLength,
    byte Flags,
    byte FileUnitSize,
    byte InterleaveGap,
    int VolumeSequenceNumber,
    string Name)
{
    /// <summary>True when the directory flag (bit 1, <c>0x02</c>) is set.</summary>
    public bool IsDirectory => (Flags & 0x02) != 0;

    /// <summary>True when the hidden flag (bit 0, <c>0x01</c>) is set.</summary>
    public bool IsHidden => (Flags & 0x01) != 0;

    /// <summary>True when the associated-file flag (bit 2, <c>0x04</c>) is set.</summary>
    public bool IsAssociatedFile => (Flags & 0x04) != 0;

    /// <summary>True when the record flag (bit 3, <c>0x08</c>) is set.</summary>
    public bool IsRecord => (Flags & 0x08) != 0;

    /// <summary>True when the protection flag (bit 4, <c>0x10</c>) is set.</summary>
    public bool IsProtected => (Flags & 0x10) != 0;

    /// <summary>True when the multi-extent flag (bit 7, <c>0x80</c>) is set.</summary>
    public bool IsMultiExtent => (Flags & 0x80) != 0;

    /// <summary>First logical block of the file data (extent plus extended attributes).</summary>
    public long DataStartSector => ExtentSector + ExtendedAttributeSectors;
}

/// <summary>
/// Parsed fields of an ECMA-119 primary or supplementary volume descriptor.
/// </summary>
/// <param name="SystemIdentifier">System identifier field.</param>
/// <param name="VolumeIdentifier">Volume identifier field.</param>
/// <param name="VolumeSpaceSize">Volume space size in logical blocks.</param>
/// <param name="VolumeSetSize">Volume set size.</param>
/// <param name="VolumeSequenceNumber">Volume sequence number.</param>
/// <param name="LogicalBlockSize">Logical block size in bytes.</param>
/// <param name="PathTableSize">Path table size in bytes.</param>
/// <param name="TypeLPathTableSector">Location of the type-L path table.</param>
/// <param name="OptionalTypeLPathTableSector">Location of the optional type-L path table (0 when absent).</param>
/// <param name="TypeMPathTableSector">Location of the type-M path table.</param>
/// <param name="OptionalTypeMPathTableSector">Location of the optional type-M path table (0 when absent).</param>
/// <param name="RootDirectory">Root directory record, or <c>null</c> when malformed.</param>
/// <param name="VolumeSetIdentifier">Volume set identifier field.</param>
/// <param name="PublisherIdentifier">Publisher identifier field.</param>
/// <param name="DataPreparerIdentifier">Data preparer identifier field.</param>
/// <param name="ApplicationIdentifier">Application identifier field.</param>
/// <param name="CopyrightFileIdentifier">Copyright file identifier field.</param>
/// <param name="AbstractFileIdentifier">Abstract file identifier field.</param>
/// <param name="BibliographicFileIdentifier">Bibliographic file identifier field.</param>
/// <param name="CreationDate">Volume creation date field (17-byte ECMA-119 date/time).</param>
/// <param name="ModificationDate">Volume modification date field.</param>
/// <param name="ExpirationDate">Volume expiration date field.</param>
/// <param name="EffectiveDate">Volume effective date field.</param>
/// <param name="FileStructureVersion">File structure version byte (1 for ECMA-119).</param>
/// <param name="ApplicationUse">Application use field.</param>
/// <param name="EscapeSequences">
/// Escape sequences field (supplementary descriptors only; for example
/// <c>%/@</c> for Joliet level 1), or <c>null</c> for primary descriptors.
/// </param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public inspection payload: consumers render every descriptor field.")]
public sealed record Iso9660VolumeDescriptor(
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
    Iso9660DirectoryRecord? RootDirectory,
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
    byte FileStructureVersion,
    string ApplicationUse,
    string? EscapeSequences)
{
    /// <summary>
    /// True when <see cref="EscapeSequences"/> declares a Joliet supplementary
    /// volume (<c>%/@</c>, <c>%/C</c> or <c>%/E</c>).
    /// </summary>
    public bool IsJoliet => EscapeSequences is not null &&
                            (EscapeSequences.StartsWith("%/@", StringComparison.Ordinal) ||
                             EscapeSequences.StartsWith("%/C", StringComparison.Ordinal) ||
                             EscapeSequences.StartsWith("%/E", StringComparison.Ordinal));
}

/// <summary>
/// Parsed fields of an ECMA-119 boot record volume descriptor.
/// </summary>
/// <param name="BootSystemIdentifier">Boot system identifier (for example <c>EL TORITO SPECIFICATION</c>).</param>
/// <param name="BootIdentifier">Boot identifier.</param>
/// <param name="BootCatalogSector">
/// El Torito boot catalog logical block when the boot system identifier is El
/// Torito, otherwise <c>null</c>.
/// </param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public inspection payload: consumers render every boot-record field.")]
public sealed record Iso9660BootRecord(
    string BootSystemIdentifier,
    string BootIdentifier,
    long? BootCatalogSector);

/// <summary>
/// Parsed fields of an ECMA-119 volume partition descriptor.
/// </summary>
/// <param name="SystemIdentifier">System identifier field.</param>
/// <param name="VolumePartitionIdentifier">Volume partition identifier field.</param>
/// <param name="VolumePartitionStartSector">First logical block of the partition.</param>
/// <param name="VolumePartitionSize">Partition size in logical blocks.</param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public inspection payload: consumers render every partition-descriptor field.")]
public sealed record Iso9660VolumePartitionDescriptor(
    string SystemIdentifier,
    string VolumePartitionIdentifier,
    long VolumePartitionStartSector,
    long VolumePartitionSize);

/// <summary>
/// One descriptor in an ISO9660 volume descriptor sequence.
/// </summary>
/// <param name="Sector">Logical 2048-byte sector within the source stream where the descriptor was found (includes <c>baseSector</c>; with no base offset the sequence starts at sector 16).</param>
/// <param name="ByteOffset">Absolute byte offset of the descriptor within the source stream.</param>
/// <param name="TypeCode">Raw volume descriptor type byte.</param>
/// <param name="Kind">Classified descriptor kind.</param>
/// <param name="StandardIdentifier">Standard identifier field (normally <c>CD001</c>).</param>
/// <param name="Version">Volume descriptor version byte.</param>
/// <param name="BootRecord">Parsed boot-record payload, when applicable.</param>
/// <param name="Volume">Parsed primary/supplementary volume payload, when applicable.</param>
/// <param name="Partition">Parsed volume-partition payload, when applicable.</param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public inspection payload: consumers render every descriptor field.")]
public sealed record Iso9660Descriptor(
    long Sector,
    long ByteOffset,
    byte TypeCode,
    Iso9660DescriptorKind Kind,
    string StandardIdentifier,
    byte Version,
    Iso9660BootRecord? BootRecord = null,
    Iso9660VolumeDescriptor? Volume = null,
    Iso9660VolumePartitionDescriptor? Partition = null);

/// <summary>
/// Read-only ISO9660/ECMA-119 volume descriptor inspection result produced by
/// <see cref="XISOSharp.XisoIso9660"/>.
/// </summary>
/// <param name="Source">Source path or display name.</param>
/// <param name="FileLength">Logical source length in bytes.</param>
/// <param name="BaseSector">Logical 2048-byte sectors skipped before the volume begins.</param>
/// <param name="DescriptorByteOffset">Absolute byte offset where the descriptor sequence starts (base sector + 16).</param>
/// <param name="Descriptors">Descriptors in on-disc order, including the terminator when present.</param>
/// <param name="Primary">The first primary volume descriptor, or <c>null</c> when absent.</param>
/// <param name="Supplementary">The first supplementary volume descriptor, or <c>null</c> when absent.</param>
/// <param name="Warnings">Non-fatal parse and consistency warnings.</param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public inspection payload: consumers render the descriptor list and warnings.")]
public sealed record Iso9660ImageInfo(
    string Source,
    long FileLength,
    long BaseSector,
    long DescriptorByteOffset,
    IReadOnlyList<Iso9660Descriptor> Descriptors,
    Iso9660Descriptor? Primary,
    Iso9660Descriptor? Supplementary,
    IReadOnlyList<string> Warnings)
{
    /// <summary>True when the descriptor sequence ended with a set terminator (type 255).</summary>
    public bool HasTerminator => Descriptors.Any(static descriptor =>
        descriptor.Kind == Iso9660DescriptorKind.Terminator);
}
