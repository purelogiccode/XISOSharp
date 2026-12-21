using System.Globalization;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// Host-safety rules for XISO entry names. Image names are Latin1 byte strings
/// that may contain characters the host filesystem treats specially: path
/// separators, the drive-relative colon on Windows (<c>C:evil</c> would resolve
/// against another directory), and trailing dots/spaces that Win32 strips
/// during path normalization (<c>".. "</c> normalizes to <c>".."</c>). Used by
/// the extract walkers (reject/sanitize/skip under
/// <see cref="Models.ExtractNamePolicy"/>), the salvager/repairer (sanitize)
/// and the auditor (report) so every path agrees on what is representable.
/// Other host-invalid characters (NUL, <c>&lt;</c>, …) fail per-file at create
/// time with a named error under the default policy; sanitize replaces them on
/// Windows.
/// </summary>
internal static class XisoEntryNames
{
    /// <summary>
    /// Returns true when <paramref name="name"/> is invalid for every walker,
    /// on every host: an empty name or one carrying a path separator. Exact
    /// <c>"."</c>/<c>".."</c> records are not flagged — walkers skip those
    /// separately. Rewrite/archive paths (which never build host paths) must
    /// use this check so a structurally readable image stays readable on
    /// Windows, matching the reference tool.
    /// </summary>
    internal static bool IsStructurallyInvalidEntryName(string name)
    {
        if (string.IsNullOrEmpty(name))
            return true;

        // Exact structural records are skipped by the walkers, not rejected.
        if (name is "." or "..")
            return false;

        foreach (char c in name)
        {
            if (c is '/' or '\\')
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true when <paramref name="name"/> cannot be used as a host file
    /// name safely. Structural <c>"."</c>/<c>".."</c> records are not flagged
    /// here — walkers skip those separately — but names that normalize to them
    /// on Windows are.
    /// </summary>
    internal static bool IsInvalidEntryName(string name)
    {
        if (IsStructurallyInvalidEntryName(name))
            return true;

        // Exact structural records are skipped by the walkers, not rejected.
        if (name is "." or "..")
            return false;

        foreach (char c in name)
        {
            if (c == ':' && OperatingSystem.IsWindows())
                return true;
        }

        if (OperatingSystem.IsWindows())
        {
            // Win32 strips trailing dots/spaces, so a name that normalizes to
            // nothing, to a parent reference, or to a *different* existing name
            // (`foo.` -> `foo`) would escape or silently collide on extract.
            if (name.TrimEnd(' ', '.').Length != name.Length)
                return true;

            // DOS device names are special even with an extension (`CON.txt`
            // still opens the console). Extracting one would fail or, worse,
            // write to a device instead of a file.
            if (IsReservedWindowsName(name))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Replaces every host-unsafe character with <c>'_'</c>. The replacement is
    /// length-preserving in Latin1, so the repairer can patch the name bytes in
    /// place; on Windows trailing dots/spaces are also replaced because Win32
    /// would silently strip them.
    /// </summary>
    internal static string SanitizeEntryName(string name)
    {
        char[] chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (IsInvalidEntryChar(chars[i]))
                chars[i] = '_';
        }

        if (OperatingSystem.IsWindows())
        {
            if (chars.Length > 0 && IsReservedWindowsName(name))
            {
                chars[0] = '_';
            }

            int end = chars.Length;
            while (end > 0 && (chars[end - 1] == ' ' || chars[end - 1] == '.'))
                end--;

            bool normalizedAway = end == 0 || new string(chars, 0, end) is "." or "..";
            int replaceFrom = normalizedAway ? 0 : end;
            for (int i = replaceFrom; i < chars.Length; i++)
                chars[i] = '_';
        }

        return new string(chars);
    }

    /// <summary>
    /// Resolves an entry name for extraction under <paramref name="policy"/>.
    /// Returns <c>false</c> when the entry should be skipped; otherwise
    /// <paramref name="resolvedName"/> is unique within
    /// <paramref name="usedNames"/> (the current destination directory).
    /// </summary>
    internal static bool TryResolveExtractionName(
        string name,
        ExtractNamePolicy policy,
        HashSet<string> usedNames,
        out string resolvedName,
        out bool renamed)
    {
        ArgumentNullException.ThrowIfNull(usedNames);
        renamed = false;

        switch (policy)
        {
            case ExtractNamePolicy.Sanitize:
                resolvedName = SanitizeEntryName(name);
                if (resolvedName.Length == 0 || resolvedName is "." or "..")
                {
                    resolvedName = "_";
                }

                renamed = !string.Equals(resolvedName, name, StringComparison.Ordinal);
                break;

            case ExtractNamePolicy.Skip:
                // A name that SanitizeEntryName would change is unsafe on this
                // host; skip it instead of creating a surprising replacement.
                if (name is "." or ".." ||
                    IsInvalidEntryName(name) ||
                    !string.Equals(SanitizeEntryName(name), name, StringComparison.Ordinal))
                {
                    resolvedName = name;
                    return false;
                }

                resolvedName = name;
                break;

            case ExtractNamePolicy.Reject:
                // Preserve the historical fail-fast rule: only the escape-
                // capable names flagged by IsInvalidEntryName abort the walk.
                // Other host-invalid characters still fail per-file at create
                // time with their natural named error.
                if (name is "." or ".." || IsInvalidEntryName(name))
                {
                    Logger.LogErr($"filename '{name}' contains invalid character(s), aborting.\n");
                    throw new XisoFormatException($"Filename '{name}' contains invalid character(s).");
                }

                resolvedName = name;
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(policy), policy, "Unknown extract name policy.");
        }

        string unique = MakeUniqueExtractionName(resolvedName, usedNames);
        if (!string.Equals(unique, resolvedName, StringComparison.Ordinal))
        {
            renamed = true;
        }

        resolvedName = unique;
        return true;
    }

    /// <summary>
    /// Adds <paramref name="name"/> to <paramref name="usedNames"/>, appending
    /// <c>~1</c>, <c>~2</c> … before the extension when it is already taken.
    /// </summary>
    private static string MakeUniqueExtractionName(string name, HashSet<string> usedNames)
    {
        if (usedNames.Add(name))
        {
            return name;
        }

        string baseName = name.Length <= MaxHostFileNameLength ? name : name[..MaxHostFileNameLength];
        int dot = baseName.LastIndexOf('.');
        bool hasExtension = dot > 0 && dot < baseName.Length - 1;
        string stem = hasExtension ? baseName[..dot] : baseName;
        string extension = hasExtension ? baseName[dot..] : string.Empty;

        for (int index = 1; ; index++)
        {
            string suffix = "~" + index.ToString(CultureInfo.InvariantCulture);
            int suffixBudget = MaxHostFileNameLength - suffix.Length;
            int extensionLimit = Math.Max(0, suffixBudget - 1);
            string effectiveExtension = extension.Length <= extensionLimit
                ? extension
                : extension[..extensionLimit];
            int maxStemLength = Math.Max(1, suffixBudget - effectiveExtension.Length);
            string candidate = (stem.Length > maxStemLength ? stem[..maxStemLength] : stem) +
                               suffix + effectiveExtension;
            if (candidate.Length <= MaxHostFileNameLength && usedNames.Add(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>Longest host file-name component used when disambiguating.</summary>
    private const int MaxHostFileNameLength = 255;

    /// <summary>
    /// Returns true when <paramref name="name"/> is a DOS device name on
    /// Windows (case-insensitive, with or without an extension): <c>CON</c>,
    /// <c>PRN</c>, <c>AUX</c>, <c>NUL</c>, <c>CONIN$</c>, <c>CONOUT$</c>,
    /// <c>COM1</c>…<c>COM9</c> and <c>LPT1</c>…<c>LPT9</c>.
    /// </summary>
    internal static bool IsReservedWindowsName(string name)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(name))
            return false;

        int dot = name.IndexOf('.');
        string stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        if (stem.Length == 0)
            return false;

        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            stem[3] is >= '1' and <= '9')
        {
            return true;
        }

        return false;
    }

    // Escape-capable characters plus the Windows-invalid punctuation that a
    // sanitized extraction replaces. The colon is drive-relative on Windows
    // (`C:evil` resolves against another directory) but a perfectly valid host
    // character on Unix, where the writer/patcher accept it — rejecting it
    // there would make XISOSharp unable to read images it just created.
    // Other host-invalid characters (NUL, `<`, `>` …) still fail per-file at
    // create time with a named ExtractFileException under Reject, which
    // continue-on-error can record; Sanitize replaces them on Windows.
    private static bool IsInvalidEntryChar(char c) =>
        c is '/' or '\\' or '\0' ||
        (OperatingSystem.IsWindows() &&
         (c == ':' || c is '<' or '>' or '"' or '|' or '?' or '*' || c < ' '));
}
