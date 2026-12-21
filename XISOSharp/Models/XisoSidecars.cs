using System.Diagnostics.CodeAnalysis;

namespace XISOSharp.Models;

#pragma warning disable MA0048 // Related sidecar discovery types are grouped intentionally.

/// <summary>
/// Consistent sidecar discovery result for a disc image: resolved DMI,
/// security-sector, <c>sectors.txt</c> and Redump companion paths, plus any
/// ambiguity or mismatch warnings. Explicit options always take precedence over
/// discovered siblings; ambiguous sibling sets are never selected silently.
/// </summary>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
    Justification = "Public discovery payload: consumers and CLI output read every field.")]
public sealed record XisoSidecarDiscovery
{
    /// <summary>Image path or label used for discovery.</summary>
    public string ImagePath { get; init; } = string.Empty;

    /// <summary>Resolved DMI sidecar path, or <c>null</c>.</summary>
    public string? DmiPath { get; init; }

    /// <summary>Resolved 2048-byte security-sector sidecar path, or <c>null</c>.</summary>
    public string? SecuritySectorPath { get; init; }

    /// <summary>Resolved <c>sectors.txt</c> path, or <c>null</c>.</summary>
    public string? SectorsTxtPath { get; init; }

    /// <summary>Resolved video partition companion (<c>&lt;name&gt;.video.iso</c>), or <c>null</c>.</summary>
    public string? VideoPath { get; init; }

    /// <summary>Resolved filler companion (<c>&lt;name&gt;.filler</c>), or <c>null</c>.</summary>
    public string? FillerPath { get; init; }

    /// <summary>Resolved XGD1 seed companion (<c>&lt;name&gt;.seed</c>), or <c>null</c>.</summary>
    public string? SeedPath { get; init; }

    /// <summary>Resolved XGD3 system-update companion (<c>su20076000_00000000</c>), or <c>null</c>.</summary>
    public string? UpdatePath { get; init; }

    /// <summary>All DMI candidate files found beside the image.</summary>
    public IReadOnlyList<string> DmiCandidates { get; init; } = [];

    /// <summary>All security-sector candidate files found beside the image.</summary>
    public IReadOnlyList<string> SecuritySectorCandidates { get; init; } = [];

    /// <summary>
    /// Ambiguous sibling sets that were not selected. Callers should surface
    /// these and require an explicit option to choose one.
    /// </summary>
    public IReadOnlyList<string> Ambiguities { get; init; } = [];

    /// <summary>Actionable discovery warnings (explicit path missing, ignored extras, fallbacks).</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Shared sidecar discovery rules used by <see cref="XisoDiscInfo"/>,
/// <see cref="XisoRedump"/> and the CLI metadata/rebuild verbs.
/// </summary>
public static class XisoSidecars
{
    private static readonly string[] CompanionSuffixes =
    [
        ".redump.iso", ".video.iso", ".xiso", ".iso", ".zar", ".cso", ".cci",
    ];

    /// <summary>
    /// Discovers sidecars beside <paramref name="imagePath"/> using the shared
    /// rules: exact canonical names win over patterned candidates, multiple
    /// patterned candidates are reported as ambiguous and left unselected, and
    /// <c>sectors.txt</c> beside the image is preferred over the working
    /// directory.
    /// </summary>
    /// <param name="imagePath">Image file or GOD <c>.data</c> directory path.</param>
    /// <param name="includeCurrentDirectory">
    /// When <c>true</c>, also consider <c>sectors.txt</c> in the current working
    /// directory (historical rebuild behavior).
    /// </param>
    public static XisoSidecarDiscovery Discover(string imagePath, bool includeCurrentDirectory = false) =>
        Resolve(imagePath, includeCurrentDirectory: includeCurrentDirectory);

    /// <summary>
    /// Resolves explicit sidecar/companion paths with automatic sibling discovery
    /// for every option left <c>null</c>.
    /// </summary>
    public static XisoSidecarDiscovery Resolve(
        string imagePath,
        string? dmiPath = null,
        string? securitySectorPath = null,
        string? sectorsTxtPath = null,
        string? videoPath = null,
        string? fillerPath = null,
        string? seedPath = null,
        string? updatePath = null,
        bool includeCurrentDirectory = false)
    {
        string? directory = ResolveDirectory(imagePath);
        string baseName = DeriveBaseName(imagePath);
        List<string> ambiguities = [];
        List<string> warnings = [];

        List<string> files = [];
        if (directory is not null && Directory.Exists(directory))
        {
            try
            {
                files.AddRange(Directory.EnumerateFiles(directory));
                files.Sort(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Could not scan sidecar directory {directory}: {ex.Message}");
            }
        }

        List<string> dmiCandidates = files.Where(static file =>
        {
            string name = Path.GetFileName(file);
            return name.StartsWith("DMI", StringComparison.OrdinalIgnoreCase) &&
                   name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);
        }).ToList();
        List<string> ssCandidates = files.Where(static file =>
        {
            string name = Path.GetFileName(file);
            return string.Equals(name, "SS.bin", StringComparison.OrdinalIgnoreCase) ||
                   (name.StartsWith("SS_", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) ||
                   name.EndsWith(".ss", StringComparison.OrdinalIgnoreCase);
        }).ToList();

        string? resolvedDmi = SelectSidecar("DMI", dmiPath, dmiCandidates, "DMI.bin", "--dmi", ambiguities,
            warnings);
        string? resolvedSs = SelectSidecar("security-sector", securitySectorPath, ssCandidates, "SS.bin", "--ss",
            ambiguities, warnings);

        string? resolvedSectors = ResolveSectorsTxt(sectorsTxtPath, files, includeCurrentDirectory, warnings);

        string? resolvedVideo = SelectCompanion("video", videoPath, directory, baseName + ".video.iso", warnings);
        string? resolvedFiller = SelectCompanion("filler", fillerPath, directory, baseName + ".filler", warnings);
        string? resolvedSeed = SelectCompanion("seed", seedPath, directory, baseName + ".seed", warnings);
        string? resolvedUpdate = SelectCompanion("update", updatePath, directory, "su20076000_00000000", warnings);

        return new XisoSidecarDiscovery
        {
            ImagePath = imagePath,
            DmiPath = resolvedDmi,
            SecuritySectorPath = resolvedSs,
            SectorsTxtPath = resolvedSectors,
            VideoPath = resolvedVideo,
            FillerPath = resolvedFiller,
            SeedPath = resolvedSeed,
            UpdatePath = resolvedUpdate,
            DmiCandidates = dmiCandidates,
            SecuritySectorCandidates = ssCandidates,
            Ambiguities = ambiguities,
            Warnings = warnings,
        };
    }

    /// <summary>Derives the companion base name for an image path (strips container/split suffixes).</summary>
    public static string DeriveBaseName(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return string.Empty;
        }

        string full = Path.GetFileName(imagePath);
        foreach (string suffix in CompanionSuffixes)
        {
            if (!full.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string stem = full[..^suffix.Length];
            if (suffix.Equals(".cci", StringComparison.OrdinalIgnoreCase))
            {
                // CCISharp accepts any numbered part as an entry into the set
                // (game.1.cci, game.10.cci, ...).
                int dot = stem.LastIndexOf('.');
                if (dot > 0 && IsSplitPartNumber(stem[(dot + 1)..]))
                {
                    return stem[..dot];
                }
            }
            else if ((suffix.Equals(".iso", StringComparison.OrdinalIgnoreCase) ||
                      suffix.Equals(".cso", StringComparison.OrdinalIgnoreCase)) &&
                     stem.EndsWith(".1", StringComparison.Ordinal))
            {
                // Plain split ISO and split CISO sets only enter through .1.
                return stem[..^2];
            }

            return stem;
        }

        return Path.GetFileNameWithoutExtension(full);
    }

    private static bool IsSplitPartNumber(string digits)
    {
        if (digits.Length == 0 || digits[0] == '0')
        {
            return false;
        }

        foreach (char digit in digits)
        {
            if (digit is < '0' or > '9')
            {
                return false;
            }
        }

        return int.TryParse(digits, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int part) && part >= 1;
    }

    private static string? ResolveDirectory(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return Directory.GetCurrentDirectory();
        }

        try
        {
            if (Directory.Exists(imagePath))
            {
                return Path.GetFullPath(imagePath);
            }

            if (File.Exists(imagePath))
            {
                return Path.GetDirectoryName(Path.GetFullPath(imagePath)) ?? Directory.GetCurrentDirectory();
            }

            // Non-existent path: only treat it as a path when it looks like one.
            // Streams pass arbitrary labels such as "memory"; those must not
            // discover sidecars from the current directory.
            if (Path.IsPathRooted(imagePath) ||
                imagePath.Contains(Path.DirectorySeparatorChar) ||
                imagePath.Contains(Path.AltDirectorySeparatorChar))
            {
                return Path.GetDirectoryName(Path.GetFullPath(imagePath));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        return null;
    }

    private static string? SelectSidecar(
        string label,
        string? explicitPath,
        List<string> candidates,
        string canonicalName,
        string optionName,
        List<string> ambiguities,
        List<string> warnings)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (File.Exists(explicitPath))
            {
                return explicitPath;
            }

            warnings.Add($"{label} sidecar not found: {explicitPath} (explicit {optionName})");
            return null;
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        string? canonical = candidates.FirstOrDefault(file =>
            string.Equals(Path.GetFileName(file), canonicalName, StringComparison.OrdinalIgnoreCase));
        if (canonical is not null)
        {
            if (candidates.Count > 1)
            {
                string others = string.Join(", ", candidates
                    .Where(file => !string.Equals(file, canonical, StringComparison.OrdinalIgnoreCase))
                    .Select(static file => Path.GetFileName(file)));
                warnings.Add(
                    $"Ignoring additional {label} sidecar candidate(s): {others}; using {Path.GetFileName(canonical)} " +
                    $"(pass {optionName} to choose)");
            }

            return canonical;
        }

        if (candidates.Count == 1)
        {
            return candidates[0];
        }

        string names = string.Join(", ", candidates.Select(static file => Path.GetFileName(file)));
        ambiguities.Add(
            $"Multiple {label} sidecars found: {names}; pass {optionName} to choose one");
        return null;
    }

    private static string? ResolveSectorsTxt(
        string? explicitPath,
        List<string> directoryFiles,
        bool includeCurrentDirectory,
        List<string> warnings)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (File.Exists(explicitPath))
            {
                return explicitPath;
            }

            warnings.Add($"sectors.txt not found: {explicitPath} (explicit --sectors/--security-sectors)");
            return null;
        }

        string? sibling = directoryFiles.FirstOrDefault(static file =>
            string.Equals(Path.GetFileName(file), "sectors.txt", StringComparison.OrdinalIgnoreCase));
        string? working = null;
        if (includeCurrentDirectory)
        {
            string cwdCandidate = Path.Combine(Directory.GetCurrentDirectory(), "sectors.txt");
            if (File.Exists(cwdCandidate) &&
                (sibling is null ||
                 !string.Equals(Path.GetFullPath(cwdCandidate), Path.GetFullPath(sibling),
                     OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            {
                working = cwdCandidate;
            }
        }

        if (sibling is not null)
        {
            if (working is not null)
            {
                warnings.Add(
                    $"Both sibling and working-directory sectors.txt exist; using {sibling} " +
                    "(pass --security-sectors to override)");
            }

            return sibling;
        }

        if (working is not null)
        {
            warnings.Add($"Using working-directory sectors.txt {working}");
            return working;
        }

        return null;
    }

    private static string? SelectCompanion(
        string label,
        string? explicitPath,
        string? directory,
        string fileName,
        List<string> warnings)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (File.Exists(explicitPath))
            {
                return explicitPath;
            }

            warnings.Add($"{label} companion not found: {explicitPath}");
            return null;
        }

        if (directory is null || !Directory.Exists(directory))
        {
            return null;
        }

        string candidate = Path.Combine(directory, fileName);
        if (File.Exists(candidate))
        {
            return candidate;
        }

        try
        {
            return Directory.EnumerateFiles(directory)
                .FirstOrDefault(file => string.Equals(Path.GetFileName(file), fileName,
                    StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
