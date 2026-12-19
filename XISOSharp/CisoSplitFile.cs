namespace XISOSharp;

/// <summary>
/// Split CSO naming and part discovery, mirroring <c>ciso::split</c> from the <c>ciso</c> crate 0.2
/// (xdvdfs 0.8.3). Part files are <c>&lt;base&gt;.1.cso</c>, <c>&lt;base&gt;.2.cso</c>, .; each part
/// receives its data at the <em>global</em> (absolute) stream position, so part <c>n</c> holds the
/// global byte range <c>[(n-1)*splitPoint, n*splitPoint)</c> and its leading gap reads as zeros -
/// the sparse-file layout the Rust <c>SplitOutput</c> produces.
/// </summary>
internal static class CisoSplitFile
{
    /// <summary>Number of characters in the <c>.1.cso</c> part suffix.</summary>
    private const int PartSuffixLength = 6;

    /// <summary>
    /// Builds the path of split part <paramref name="partIndex"/> (0-based) for an output path,
    /// mirroring Rust <c>Path::with_extension(format!("{n}.cso"))</c>:
    /// <c>game.cso</c> to <c>game.1.cso</c>, <c>game</c> to <c>game.1.cso</c>, <c>a.b.cso</c> to <c>a.b.1.cso</c>.
    /// </summary>
    internal static string PartPath(string outputCsoPath, long partIndex)
    {
        string stem = outputCsoPath.EndsWith(".cso", StringComparison.OrdinalIgnoreCase)
            ? outputCsoPath[..^4]
            : outputCsoPath;
        return $"{stem}.{partIndex + 1}.cso";
    }

    /// <summary>
    /// Returns true when <paramref name="path"/> refers to the first part of a split CSO
    /// (<c>*.1.cso</c>), matching the detection in <c>xdvdfs-cli/src/img.rs::open_image</c>.
    /// </summary>
    internal static bool IsSplitPath(string path) => path.EndsWith(".1.cso", StringComparison.OrdinalIgnoreCase);

    /// <summary>Opens every existing part for a split path such as <c>game.1.cso</c>.</summary>
    /// <param name="firstPartPath">Path of the first part (<c>*.1.cso</c>).</param>
    /// <param name="share">File sharing mode for the part files.</param>
    internal static List<FileStream> OpenParts(string firstPartPath, FileShare share = FileShare.Read)
    {
        List<FileStream> parts = new();
        try
        {
            foreach (string partPath in DiscoverPartPaths(firstPartPath))
            {
                parts.Add(new FileStream(partPath, FileMode.Open, FileAccess.Read, share, 65536));
            }

            return parts;
        }
        catch
        {
            foreach (FileStream part in parts)
            {
                part.Dispose();
            }

            throw;
        }
    }

    /// <summary>
    /// Enumerates existing split part paths for a <c>*.1.cso</c> path. A
    /// non-split path resolves to itself when it exists.
    /// </summary>
    internal static List<string> DiscoverPartPaths(string firstPartPath)
    {
        List<string> parts = new();
        if (!IsSplitPath(firstPartPath))
        {
            if (File.Exists(firstPartPath)) parts.Add(firstPartPath);
            return parts;
        }

        string baseName = firstPartPath[..^PartSuffixLength];
        string extension = firstPartPath[^4..];
        return SplitPartDiscovery.DiscoverContiguous(baseName, extension, "Split CISO");
    }

    /// <summary>
    /// Validates split CISO part lengths: parts are sparse at global positions,
    /// so every later part must be larger than the previous one (the split
    /// writer starts each new part at the previous global end). A non-increasing
    /// length indicates a missing, truncated or mixed part set.
    /// </summary>
    /// <param name="parts">Ordered part paths from <see cref="DiscoverPartPaths"/>.</param>
    /// <returns>The composite stream length (the last part's length).</returns>
    /// <exception cref="InvalidDataException">A part is empty or lengths are not increasing.</exception>
    internal static long ValidatePartSizes(IReadOnlyList<string> parts)
    {
        long previous = 0;
        long length = 0;
        for (int index = 0; index < parts.Count; index++)
        {
            length = new FileInfo(parts[index]).Length;
            if (length <= 0)
            {
                throw new InvalidDataException(
                    $"Split CISO part {index + 1} is empty (missing, truncated or mixed split parts?): '{parts[index]}'.");
            }

            if (index > 0 && length <= previous)
            {
                throw new InvalidDataException(
                    $"Split CISO part {index + 1} length {length} is not larger than part {index} length {previous} " +
                    $"(corrupt or mixed split parts): '{parts[index]}'.");
            }

            previous = length;
        }

        return length;
    }
}
