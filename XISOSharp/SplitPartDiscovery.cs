using System.Globalization;

namespace XISOSharp;

/// <summary>
/// Shared numbered split-part discovery used by plain ISO, CISO and CCI sets.
/// Validates contiguous numbering from <c>.1</c>, supports multi-digit part
/// numbers, and reports gaps, duplicate numbers and mixed-casing parts instead
/// of silently treating an incomplete prefix as the whole image.
/// </summary>
internal static class SplitPartDiscovery
{
    /// <summary>
    /// Discovers the contiguous numbered part files for <paramref name="basePath"/>
    /// plus <paramref name="extension"/> (for example <c>game</c> + <c>.cci</c>).
    /// Returns an empty list when part 1 does not exist.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// A higher-numbered part exists after a missing part, or the same part
    /// number appears under mixed-case/duplicate file names.
    /// </exception>
    internal static List<string> DiscoverContiguous(string basePath, string extension, string label)
    {
        List<string> parts = [];
        string directory = Path.GetDirectoryName(basePath) ?? string.Empty;
        string lookupDirectory = directory.Length == 0 ? "." : directory;
        string stem = Path.GetFileName(basePath);
        if (stem.Length == 0 || extension.Length == 0)
            return parts;

        Dictionary<int, string> indexed = new();
        try
        {
            foreach (string candidate in Directory.EnumerateFiles(lookupDirectory))
            {
                string name = Path.GetFileName(candidate);
                if (!TryParsePartName(name, stem, extension, out int partNumber))
                    continue;
                if (indexed.TryGetValue(partNumber, out string? existing))
                {
                    throw new InvalidDataException(
                        $"Duplicate {label} part {partNumber}: '{existing}' and '{candidate}' (mixed part naming).");
                }

                indexed.Add(partNumber, candidate);
            }
        }
        catch (DirectoryNotFoundException)
        {
            // Missing first part; caller reports not-found.
            return parts;
        }

        for (int index = 1; ; index++)
        {
            string canonical = string.Concat(
                basePath, ".", index.ToString(CultureInfo.InvariantCulture), extension);
            bool hasCanonical = File.Exists(canonical);
            bool hasDiscovered = indexed.TryGetValue(index, out string? discovered);
            if (!hasCanonical && !hasDiscovered)
                break;

            parts.Add(hasCanonical ? canonical : discovered!);
        }

        if (parts.Count == 0)
            return parts;

        int? firstExtra = null;
        foreach (int number in indexed.Keys)
        {
            if (number > parts.Count && (firstExtra is null || number < firstExtra.Value))
                firstExtra = number;
        }

        if (firstExtra.HasValue)
        {
            string missing = string.Concat(
                basePath, ".", (parts.Count + 1).ToString(CultureInfo.InvariantCulture), extension);
            throw new InvalidDataException(
                $"{label} part {firstExtra.Value} exists but part {parts.Count + 1} is missing: " +
                $"'{indexed[firstExtra.Value]}' (expected '{missing}').");
        }

        return parts;
    }

    private static bool TryParsePartName(string name, string stem, string extension, out int partNumber)
    {
        partNumber = 0;
        string prefix = stem + ".";
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            return false;
        if (name.Length <= prefix.Length + extension.Length)
            return false;

        string digits = name[prefix.Length..^extension.Length];
        if (digits.Length == 0 || digits[0] == '0')
            return false;
        foreach (char digit in digits)
        {
            if (digit is < '0' or > '9')
                return false;
        }

        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out partNumber) &&
               partNumber >= 1;
    }
}
