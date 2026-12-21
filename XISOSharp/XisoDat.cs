using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using XISOSharp.Interfaces;

namespace XISOSharp;

/// <summary>
/// One ROM entry from a Redump-style XML DAT (<c>game/rom</c> with size and
/// MD5/SHA-1/CRC hashes).
/// </summary>
/// <param name="GameName">The <c>game</c> name attribute (or empty).</param>
/// <param name="Name">The <c>rom</c> name attribute.</param>
/// <param name="Size">Declared byte size (0 when absent).</param>
/// <param name="Md5">Lowercase MD5 hex, when present.</param>
/// <param name="Sha1">Lowercase SHA-1 hex, when present.</param>
/// <param name="Crc">Lowercase CRC32 hex, when present.</param>
public sealed record DatRom(
    string GameName,
    string Name,
    long Size,
    string? Md5,
    string? Sha1,
    string? Crc);

/// <summary>Result of matching one supplied image against a DAT.</summary>
public enum DatMatchStatus
{
    /// <summary>Exactly one DAT entry matched every declared hash.</summary>
    Verified,

    /// <summary>More than one DAT entry matched; the DAT is ambiguous.</summary>
    Ambiguous,

    /// <summary>No DAT entry matched the image.</summary>
    NotInDat,
}

/// <summary>One supplied image and the DAT entries it matched.</summary>
/// <param name="ImagePath">Image passed to <see cref="XisoDat.Verify(string, IReadOnlyList{string}, CancellationToken)"/>.</param>
/// <param name="Status">Verification outcome.</param>
/// <param name="Size">Computed full-image size in bytes.</param>
/// <param name="Md5">Computed lowercase MD5.</param>
/// <param name="Sha1">Computed lowercase SHA-1.</param>
/// <param name="Crc">Computed lowercase CRC32.</param>
/// <param name="Matches">DAT entries that matched the image.</param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public verification payload: consumers and JSON output render every field.")]
public sealed record DatImageMatch(
    string ImagePath,
    DatMatchStatus Status,
    long Size,
    string Md5,
    string Sha1,
    string Crc,
    IReadOnlyList<DatRom> Matches);

/// <summary>Aggregate result of a <see cref="XisoDat.Verify(string, IReadOnlyList{string}, CancellationToken)"/> run.</summary>
/// <param name="DatPath">DAT file, stream name or text source label that was read.</param>
/// <param name="Images">One entry per supplied image, in input order.</param>
/// <param name="MissingRoms">DAT entries not matched by any supplied image.</param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public verification payload: consumers render the DAT path; the library only builds it.")]
public sealed record DatVerificationResult(
    string DatPath,
    IReadOnlyList<DatImageMatch> Images,
    IReadOnlyList<DatRom> MissingRoms)
{
    /// <summary>Number of images with exactly one match.</summary>
    public int Verified => Images.Count(static image => image.Status == DatMatchStatus.Verified);

    /// <summary>Number of images with more than one match.</summary>
    public int Ambiguous => Images.Count(static image => image.Status == DatMatchStatus.Ambiguous);

    /// <summary>Number of images with no match.</summary>
    public int NotInDat => Images.Count(static image => image.Status == DatMatchStatus.NotInDat);

    /// <summary>Number of DAT entries not matched by any image.</summary>
    public int Missing => MissingRoms.Count;

    /// <summary>True when every supplied image matched exactly one DAT entry.</summary>
    public bool Passed => Images.Count > 0 &&
                          Images.All(static image => image.Status == DatMatchStatus.Verified);
}

/// <summary>
/// Redump DAT verification: parses an XML DAT (plain, gzip or zip compressed)
/// and matches images by full-image size and hashes. No DAT source is built in;
/// callers supply any Redump/No-Intro/Logiqx-style XML file, stream or text.
/// </summary>
public static class XisoDat
{
    private static readonly string[] SupportedImageExtensions =
    [
        ".iso", ".xiso", ".cso", ".cci", ".zar", ".stfs",
    ];

    /// <summary>
    /// Parses every <c>game/rom</c>, <c>machine/rom</c>, <c>software/rom</c>,
    /// <c>*/disk</c> or <c>*/file</c> entry from a Redump/No-Intro/Logiqx-style
    /// XML DAT. <c>.gz</c>/<c>.gzip</c> and <c>.zip</c> DATs are decompressed
    /// transparently.
    /// </summary>
    /// <param name="datPath">Path to the XML or compressed DAT file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Entries in document order, without duplicate identical hashes.</returns>
    /// <exception cref="ArgumentException"><paramref name="datPath"/> is empty.</exception>
    /// <exception cref="FileNotFoundException">The DAT does not exist.</exception>
    /// <exception cref="InvalidDataException">The XML/container is malformed or is not a DAT.</exception>
    public static IReadOnlyList<DatRom> Parse(string datPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(datPath);
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(datPath))
        {
            throw new FileNotFoundException($"DAT not found: {datPath}", datPath);
        }

        using FileStream file = new(datPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        return ParseFileStream(file, datPath, ct);
    }

    /// <summary>
    /// Stream overload of <see cref="Parse(string, CancellationToken)"/>.
    /// The stream is not disposed; seekable gzip/zip streams are decompressed
    /// automatically. Non-seekable streams are parsed as XML directly.
    /// </summary>
    /// <param name="stream">DAT byte stream.</param>
    /// <param name="sourceName">Display name used in diagnostics.</param>
    /// <param name="ct">Cancellation token.</param>
    public static IReadOnlyList<DatRom> Parse(Stream stream, string sourceName = "<stream>",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ct.ThrowIfCancellationRequested();
        if (stream.CanSeek)
        {
            return ParseFileStream(stream, sourceName, ct);
        }

        return ParseXmlStream(stream, sourceName, ct);
    }

    /// <summary>
    /// Parses DAT XML supplied as text instead of a file path.
    /// </summary>
    /// <param name="xml">DAT XML content.</param>
    /// <param name="sourceName">Display name used in diagnostics.</param>
    /// <param name="ct">Cancellation token.</param>
    public static IReadOnlyList<DatRom> ParseText(string xml, string sourceName = "<text>",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(xml);
        ct.ThrowIfCancellationRequested();
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(xml));
        return ParseXmlStream(stream, sourceName, ct);
    }

    private static IReadOnlyList<DatRom> ParseFileStream(Stream stream, string sourceName, CancellationToken ct)
    {
        long start = stream.Position;
        Span<byte> header = stackalloc byte[4];
        int read = 0;
        while (read < header.Length)
        {
            int n = stream.Read(header[read..]);
            if (n == 0)
                break;
            read += n;
        }

        stream.Position = start;
        bool isGzip = (read >= 2 && header[0] == 0x1F && header[1] == 0x8B) ||
                      sourceName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ||
                      sourceName.EndsWith(".gzip", StringComparison.OrdinalIgnoreCase);
        bool isZip = (read >= 4 && header[0] == 0x50 && header[1] == 0x4B &&
                      (header[2] == 0x03 || header[2] == 0x05 || header[2] == 0x07)) ||
                     sourceName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

        try
        {
            if (isGzip)
            {
                using GZipStream gzip = new(stream, CompressionMode.Decompress, leaveOpen: true);
                return ParseXmlStream(gzip, sourceName, ct);
            }

            if (isZip)
            {
                using ZipArchive archive = new(stream, ZipArchiveMode.Read, leaveOpen: true);
                ZipArchiveEntry? entry = archive.Entries
                    .Where(static e => e.Length > 0 && !string.IsNullOrEmpty(e.Name))
                    .OrderBy(static e => EntryPriority(e.FullName))
                    .ThenBy(static e => e.FullName, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (entry is null)
                {
                    throw new InvalidDataException($"ZIP DAT archive contains no files: {sourceName}");
                }

                using Stream entryStream = entry.Open();
                return ParseXmlStream(entryStream, sourceName, ct);
            }

            return ParseXmlStream(stream, sourceName, ct);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"Could not read DAT '{sourceName}': {ex.Message}", ex);
        }

        static int EntryPriority(string name) =>
            name.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                ? 0
                : 1;
    }

    private static IReadOnlyList<DatRom> ParseXmlStream(Stream stream, string sourceName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        XmlReaderSettings settings = new()
        {
            // DATs are data-only XML: skip DOCTYPE declarations (common in
            // Logiqx/No-Intro DATs) without resolving external DTDs/entities.
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            CloseInput = false,
        };

        XDocument document;
        try
        {
            using XmlReader reader = XmlReader.Create(stream, settings);
            document = XDocument.Load(reader);
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        {
            throw new InvalidDataException($"Invalid DAT XML '{sourceName}': {ex.Message}", ex);
        }

        ct.ThrowIfCancellationRequested();
        XElement root = document.Root ?? throw new InvalidDataException($"Empty DAT XML: {sourceName}");
        if (!IsNamed(root, "datafile") && !IsNamed(root, "datfile"))
        {
            throw new InvalidDataException(
                $"DAT root is '{root.Name.LocalName}', expected 'datafile' or 'datfile': {sourceName}");
        }

        List<DatRom> roms = [];
        HashSet<(string GameName, string Name, long Size, string? Md5, string? Sha1, string? Crc)> seen = [];
        foreach (XElement game in root.Elements().Where(static element =>
                     IsNamed(element, "game") || IsNamed(element, "machine") || IsNamed(element, "software")))
        {
            ct.ThrowIfCancellationRequested();
            string gameName = AttributeValue(game, "name") ?? string.Empty;
            foreach (XElement entryElement in game.Elements().Where(static element =>
                         IsNamed(element, "rom") || IsNamed(element, "disk") || IsNamed(element, "file")))
            {
                string name = AttributeValue(entryElement, "name") ?? string.Empty;
                if (name.Length == 0)
                {
                    continue;
                }

                long size = ParseSize(AttributeValue(entryElement, "size"));
                string? md5 = NormalizeHash(AttributeValue(entryElement, "md5"), 32);
                string? sha1 = NormalizeHash(
                    AttributeValue(entryElement, "sha1", "sha-1"), 40);
                string? crc = NormalizeHash(AttributeValue(entryElement, "crc"), 8);
                if (md5 is null && sha1 is null && crc is null)
                {
                    // A size-only declaration cannot verify content; keeping it
                    // would report the entry as permanently "missing" because
                    // Verify matches on at least one declared hash.
                    continue;
                }

                DatRom entry = new(gameName, name, size, md5, sha1, crc);
                if (seen.Add((entry.GameName, entry.Name, entry.Size, entry.Md5, entry.Sha1, entry.Crc)))
                {
                    roms.Add(entry);
                }
            }
        }

        if (roms.Count == 0)
        {
            throw new InvalidDataException($"DAT contains no usable game/rom entries: {sourceName}");
        }

        return roms;
    }

    private static bool IsNamed(XElement element, string localName) =>
        string.Equals(element.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase);

    private static string? AttributeValue(XElement element, params string[] names)
    {
        foreach (XAttribute attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration)
            {
                continue;
            }

            foreach (string name in names)
            {
                if (string.Equals(attribute.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
                {
                    return attribute.Value;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Matches each supplied image against <paramref name="datPath"/> by
    /// full-image size and MD5/SHA-1/CRC32. Each image is hashed once.
    /// </summary>
    /// <param name="datPath">Path to the XML/compressed DAT file.</param>
    /// <param name="imagePaths">Images to verify.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ArgumentException">No image paths were supplied.</exception>
    public static DatVerificationResult Verify(string datPath, IReadOnlyList<string> imagePaths,
        CancellationToken ct = default) =>
        VerifyCore(Parse(datPath, ct), datPath, imagePaths, ct);

    /// <summary>
    /// Verifies images against an already-parsed DAT.
    /// </summary>
    /// <param name="roms">Parsed DAT entries (for example from <see cref="ParseText"/>).</param>
    /// <param name="datSource">Display name recorded in the result.</param>
    /// <param name="imagePaths">Images to verify.</param>
    /// <param name="ct">Cancellation token.</param>
    public static DatVerificationResult Verify(IReadOnlyList<DatRom> roms, string datSource,
        IReadOnlyList<string> imagePaths, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(roms);
        ArgumentException.ThrowIfNullOrEmpty(datSource);
        return VerifyCore(roms, datSource, imagePaths, ct);
    }

    /// <summary>
    /// Stream overload of <see cref="Verify(string, IReadOnlyList{string}, CancellationToken)"/>.
    /// </summary>
    /// <param name="datStream">DAT stream (plain XML, or seekable gzip/zip).</param>
    /// <param name="datSource">Display name recorded in the result.</param>
    /// <param name="imagePaths">Images to verify.</param>
    /// <param name="ct">Cancellation token.</param>
    public static DatVerificationResult Verify(Stream datStream, string datSource,
        IReadOnlyList<string> imagePaths, CancellationToken ct = default) =>
        VerifyCore(Parse(datStream, datSource, ct), datSource, imagePaths, ct);

    /// <summary>
    /// Text overload of <see cref="Verify(string, IReadOnlyList{string}, CancellationToken)"/>.
    /// </summary>
    /// <param name="xml">DAT XML content.</param>
    /// <param name="datSource">Display name recorded in the result.</param>
    /// <param name="imagePaths">Images to verify.</param>
    /// <param name="ct">Cancellation token.</param>
    public static DatVerificationResult VerifyText(string xml, string datSource,
        IReadOnlyList<string> imagePaths, CancellationToken ct = default) =>
        VerifyCore(ParseText(xml, datSource, ct), datSource, imagePaths, ct);

    /// <summary>
    /// Verifies an <see cref="IBlockDevice"/>-backed image against
    /// <paramref name="datPath"/> without a host image path.
    /// </summary>
    public static DatVerificationResult Verify(string datPath, IBlockDevice imageDevice, string imageName,
        CancellationToken ct = default) =>
        VerifyCore(Parse(datPath, ct), datPath, imageDevice, imageName, ct);

    /// <summary>
    /// Verifies an <see cref="IBlockDevice"/>-backed image against an
    /// already-parsed DAT.
    /// </summary>
    public static DatVerificationResult Verify(IReadOnlyList<DatRom> roms, string datSource,
        IBlockDevice imageDevice, string imageName, CancellationToken ct = default) =>
        VerifyCore(roms, datSource, imageDevice, imageName, ct);

    /// <summary>
    /// Verifies a logical image stream against <paramref name="datPath"/>.
    /// The stream must be readable and seekable and remains open.
    /// </summary>
    public static DatVerificationResult Verify(string datPath, Stream imageStream, string imageName,
        CancellationToken ct = default) =>
        VerifyCore(Parse(datPath, ct), datPath, imageStream, imageName, ct);

    /// <summary>
    /// Verifies a logical image stream against an already-parsed DAT.
    /// </summary>
    public static DatVerificationResult Verify(IReadOnlyList<DatRom> roms, string datSource,
        Stream imageStream, string imageName, CancellationToken ct = default) =>
        VerifyCore(roms, datSource, imageStream, imageName, ct);

    private static DatVerificationResult VerifyCore(IReadOnlyList<DatRom> roms, string datSource,
        IBlockDevice imageDevice, string imageName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(imageDevice);
        ArgumentException.ThrowIfNullOrEmpty(imageName);
        ct.ThrowIfCancellationRequested();
        return VerifySingle(roms, datSource, imageName, XisoImageHash.Compute(imageDevice, ct));
    }

    private static DatVerificationResult VerifyCore(IReadOnlyList<DatRom> roms, string datSource,
        Stream imageStream, string imageName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(imageStream);
        ArgumentException.ThrowIfNullOrEmpty(imageName);
        ct.ThrowIfCancellationRequested();
        return VerifySingle(roms, datSource, imageName, XisoImageHash.Compute(imageStream, ct));
    }

    private static DatVerificationResult VerifySingle(IReadOnlyList<DatRom> roms, string datSource,
        string imageName, XisoImageHashResult hash)
    {
        ArgumentNullException.ThrowIfNull(roms);
        ArgumentException.ThrowIfNullOrEmpty(datSource);
        DatImageMatch match = MatchImage(roms, imageName, hash);
        HashSet<DatRom> matched = new(match.Matches);
        List<DatRom> missing = roms.Where(rom => !matched.Contains(rom)).ToList();
        return new DatVerificationResult(datSource, [match], missing);
    }

    private static DatVerificationResult VerifyCore(IReadOnlyList<DatRom> roms, string datSource,
        IReadOnlyList<string> imagePaths, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(imagePaths);
        if (imagePaths.Count == 0)
        {
            throw new ArgumentException("At least one image is required.", nameof(imagePaths));
        }

        List<DatImageMatch> matches = new(imagePaths.Count);
        HashSet<DatRom> matchedRoms = [];
        foreach (string imagePath in imagePaths)
        {
            ct.ThrowIfCancellationRequested();
            XisoImageHashResult hash = XisoImageHash.Compute(imagePath, ct);
            DatImageMatch match = MatchImage(roms, imagePath, hash);
            foreach (DatRom rom in match.Matches)
            {
                matchedRoms.Add(rom);
            }

            matches.Add(match);
        }

        List<DatRom> missing = roms.Where(rom => !matchedRoms.Contains(rom)).ToList();
        return new DatVerificationResult(datSource, matches, missing);
    }

    private static DatImageMatch MatchImage(IReadOnlyList<DatRom> roms, string imageName, XisoImageHashResult hash)
    {
        List<DatRom> imageMatches = [];
        foreach (DatRom rom in roms)
        {
            if (rom.Size > 0 && rom.Size != hash.TotalBytes)
            {
                continue;
            }

            bool hasHash = false;
            if (rom.Md5 is not null)
            {
                hasHash = true;
                if (!string.Equals(rom.Md5, hash.Md5, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            if (rom.Sha1 is not null)
            {
                hasHash = true;
                if (!string.Equals(rom.Sha1, hash.Sha1, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            if (rom.Crc is not null)
            {
                hasHash = true;
                if (!string.Equals(rom.Crc, hash.Crc32, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            if (hasHash)
            {
                imageMatches.Add(rom);
            }
        }

        DatMatchStatus status = imageMatches.Count switch
        {
            0 => DatMatchStatus.NotInDat,
            1 => DatMatchStatus.Verified,
            _ => DatMatchStatus.Ambiguous,
        };
        return new DatImageMatch(imageName, status, hash.TotalBytes, hash.Md5, hash.Sha1,
            hash.Crc32, imageMatches);
    }

    /// <summary>
    /// Expands input paths for batch verification: plain files are kept in
    /// input order; directories are either scanned recursively for supported
    /// image files (deterministically sorted) or treated as GOD containers.
    /// </summary>
    /// <param name="inputs">File and/or directory inputs.</param>
    /// <param name="recursive">Allow directory expansion.</param>
    /// <returns>Expanded image paths.</returns>
    public static IReadOnlyList<string> ExpandImageInputs(IReadOnlyList<string> inputs, bool recursive)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        List<string> expanded = [];
        foreach (string input in inputs)
        {
            if (File.Exists(input))
            {
                expanded.Add(input);
                continue;
            }

            if (!Directory.Exists(input))
            {
                // Preserve missing paths so Verify reports the natural error.
                expanded.Add(input);
                continue;
            }

            if (!recursive)
            {
                throw new ArgumentException(
                    $"'{input}' is a directory; pass --recursive/--batch to scan it.", nameof(inputs));
            }

            // A GOD container data directory is itself one image.
            if (StfsSharp.GodHeader.TryReadVolume(input, out _))
            {
                expanded.Add(input);
                continue;
            }

            IEnumerable<string> files = Directory.EnumerateFiles(input, "*", SearchOption.AllDirectories)
                .Where(static path => SupportedImageExtensions.Any(ext =>
                    path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static path => path, StringComparer.Ordinal);
            expanded.AddRange(files);
        }

        return expanded;
    }

    private static long ParseSize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        return long.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out long size) && size >= 0
            ? size
            : 0;
    }

    private static string? NormalizeHash(string? value, int expectedLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        if (trimmed.Length != expectedLength)
        {
            return null;
        }

        foreach (char c in trimmed)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return null;
            }
        }

        return trimmed.ToLowerInvariant();
    }
}
