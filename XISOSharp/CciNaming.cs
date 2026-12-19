using System.Globalization;
using CCISharp;

namespace XISOSharp;

/// <summary>
/// CCI naming and part discovery, matching <see cref="CciFile"/>: any numeric
/// part resolves the full contiguous set starting at <c>.1</c>, and reader
/// discovery accepts multi-digit part names such as <c>game.10.cci</c>.
/// </summary>
internal static class CciNaming
{
    /// <summary>
    /// Returns true when the path names a numbered CCI part
    /// (<c>game.1.cci</c>, <c>game.10.cci</c>, .).
    /// </summary>
    internal static bool IsSplitPath(string? path) =>
        TryParsePart(path, out _, out _);

    /// <summary>
    /// Enumerates existing parts for a CCI path. A numbered path resolves
    /// <c>.1.cci</c> upward; an unsuffixed <c>game.cci</c> resolves to itself.
    /// A numbered path outside the contiguous set is treated as a standalone
    /// image, matching <see cref="CciFile"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// A higher-numbered part exists after a missing part (for example
    /// <c>game.10.cci</c> exists while <c>game.9.cci</c> is missing), or the
    /// same part number appears under duplicate file names.
    /// </exception>
    internal static List<string> DiscoverPartPaths(string path)
    {
        List<string> parts = [];
        if (!TryParsePart(path, out string baseName, out int requestedPart))
        {
            if (File.Exists(path)) parts.Add(path);
            return parts;
        }

        string extension = path[^CciFormat.Extension.Length..];
        parts = SplitPartDiscovery.DiscoverContiguous(baseName, extension, "CCI");
        if (parts.Count == 0)
        {
            // A numeric filename that is not part of a contiguous set starting
            // at .1 is a standalone image (e.g. game.10.cci with no game.1.cci).
            if (File.Exists(path)) parts.Add(path);
            return parts;
        }

        if (requestedPart > parts.Count)
        {
            parts.Clear();
            if (File.Exists(path)) parts.Add(path);
        }

        return parts;
    }

    /// <summary>
    /// Discovers the part set and validates gap-free numbering plus per-part
    /// header validity/consistency. Throws a clear
    /// <see cref="InvalidDataException"/> for missing or mixed parts on open
    /// paths (detection uses <see cref="TryGetLength"/> to keep the first-part
    /// invalid-header fallback).
    /// </summary>
    internal static List<string> ValidateForOpen(string path, FileShare share)
    {
        List<string> parts = DiscoverPartPaths(path);
        if (parts.Count == 0)
            return parts;

        if (!TryGetLength(parts, share, out _))
        {
            throw new InvalidDataException(
                $"Invalid CCI image '{path}': part '{parts[0]}' has an unreadable or invalid header.");
        }

        return parts;
    }

    /// <summary>
    /// Removes a trailing numeric part marker from a CCI path
    /// (<c>game.10.cci</c> to <c>game.cci</c>). Paths without a marker are
    /// returned unchanged.
    /// </summary>
    internal static string StripPartSuffix(string path)
    {
        if (!TryParsePart(path, out string baseName, out _)) return path;

        return baseName + path[^CciFormat.Extension.Length..];
    }

    private static bool TryParsePart(string? path, out string baseName, out int partNumber)
    {
        baseName = string.Empty;
        partNumber = 0;

        if (path is null || !path.EndsWith(CciFormat.Extension, StringComparison.OrdinalIgnoreCase))
            return false;

        string stem = path[..^CciFormat.Extension.Length];
        int dot = stem.LastIndexOf('.');
        if (dot < 0 || dot == stem.Length - 1) return false;

        string digits = stem[(dot + 1)..];
        if (digits.Length == 0 || digits[0] == '0') return false;

        foreach (char digit in digits)
        {
            if (digit is < '0' or > '9') return false;
        }

        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out partNumber) ||
            partNumber < 1)
        {
            return false;
        }

        baseName = stem[..dot];
        return baseName.Length > 0;
    }

    /// <summary>Returns the total uncompressed length of a validated CCI part set.</summary>
    /// <exception cref="InvalidDataException">
    /// A later part has an invalid header or mixed format settings (different
    /// version, block size, index alignment or format constants).
    /// </exception>
    internal static bool TryGetLength(IReadOnlyList<string> parts, FileShare share, out long length)
    {
        length = 0;
        CciHeader? firstHeader = null;
        try
        {
            for (int index = 0; index < parts.Count; index++)
            {
                string part = parts[index];
                if (!TryReadHeader(part, share, out CciHeader header))
                {
                    if (index == 0)
                        return false;

                    throw new InvalidDataException(
                        $"Invalid or mixed CCI split part {index + 1} '{part}': header is invalid or not a CCI image.");
                }

                if (firstHeader is { } expected &&
                    (header.BlockSize != expected.BlockSize ||
                     header.Version != expected.Version ||
                     header.IndexAlignment != expected.IndexAlignment))
                {
                    throw new InvalidDataException(
                        $"Mixed CCI split parts: part {index + 1} '{part}' uses version {header.Version}, " +
                        $"block size {header.BlockSize}, index alignment {header.IndexAlignment}; expected " +
                        $"version {expected.Version}, block size {expected.BlockSize}, index alignment " +
                        $"{expected.IndexAlignment} from '{parts[0]}'.");
                }

                firstHeader ??= header;
                if (header.UncompressedSize > long.MaxValue) return false;

                length = checked(length + (long)header.UncompressedSize);
            }

            return true;
        }
        catch (OverflowException)
        {
            length = 0;
            return false;
        }
    }

    private static bool TryReadHeader(string path, FileShare share, out CciHeader header)
    {
        header = default;
        try
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, share, 64);
            Span<byte> buffer = stackalloc byte[CciFormat.HeaderSize];
            int read = 0;
            while (read < buffer.Length)
            {
                int n = fs.Read(buffer[read..]);
                if (n == 0) return false;
                read += n;
            }

            return CciHeader.TryRead(buffer, out header) == CciError.None;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
