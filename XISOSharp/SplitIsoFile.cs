namespace XISOSharp;

/// <summary>
/// Split plain-ISO naming and part discovery for <c>game.1.iso</c>,
/// <c>game.2.iso</c>, . sets produced by <see cref="XisoSplitter"/>.
/// </summary>
internal static class SplitIsoFile
{
    /// <summary>Length of the <c>.1.iso</c> part suffix.</summary>
    private const int PartSuffixLength = 6;

    /// <summary>Returns true when <paramref name="path"/> is a <c>*.1.iso</c> first part.</summary>
    internal static bool IsSplitPath(string? path) =>
        path?.EndsWith(".1.iso", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Recovers the base name from a <c>*.1.iso</c> path.</summary>
    internal static string BaseName(string firstPartPath) => firstPartPath[..^PartSuffixLength];

    /// <summary>
    /// Enumerates consecutive existing parts (<c>.1.iso</c>, <c>.2.iso</c>, .),
    /// including multi-digit indices. Stops at the first missing part; an
    /// empty list means the first part does not exist.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// A higher-numbered part exists after a missing one (a truncated or
    /// incomplete set would otherwise read as silent truncation).
    /// </exception>
    internal static List<string> DiscoverPartPaths(string firstPartPath)
    {
        if (!IsSplitPath(firstPartPath)) return [];
        string baseName = BaseName(firstPartPath);
        string extension = firstPartPath[^4..];
        return SplitPartDiscovery.DiscoverContiguous(baseName, extension, "Split ISO");
    }

    /// <summary>Computes the combined length of every part in a split set.</summary>
    internal static long GetCombinedLength(IReadOnlyList<string> parts)
    {
        long length = 0;
        foreach (string part in parts)
        {
            length = checked(length + new FileInfo(part).Length);
        }

        return length;
    }

    /// <summary>
    /// Validates plain split-set part shapes: every part is non-empty and every
    /// non-final part is sector-aligned (as produced by <see cref="XisoSplitter"/>).
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// A part is empty or a non-final part is not sector-aligned (missing,
    /// truncated or mixed split parts).
    /// </exception>
    internal static void ValidatePartSizes(IReadOnlyList<string> parts)
    {
        for (int index = 0; index < parts.Count; index++)
        {
            FileInfo info = new(parts[index]);
            if (info.Length <= 0)
            {
                throw new InvalidDataException(
                    $"Split ISO part {index + 1} is empty (missing, truncated or mixed split parts?): '{parts[index]}'.");
            }

            if (index < parts.Count - 1 && info.Length % Constants.SectorSize != 0)
            {
                throw new InvalidDataException(
                    $"Split ISO part {index + 1} length {info.Length} is not sector-aligned " +
                    $"(corrupt or mixed split parts): '{parts[index]}'.");
            }
        }
    }
}
