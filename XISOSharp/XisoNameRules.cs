using System.Globalization;
using System.Text;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// Name rules shared by the writer, patcher and skeleton overlay: XDVDFS stores
/// Latin-1 bytes, and Xbox tooling expects each path component to fit the
/// classic 42-character limit (extract-xiso #74/#81).
/// <para>
/// Internally XISOSharp stores names as strings whose characters map 1:1 to
/// on-disk bytes <c>0x00..0xFF</c> (ISO-8859-1). Windows-1252 differs in bytes
/// <c>0x80..0x9F</c>, where it maps printable punctuation such as the euro sign
/// (<c>0x80</c>) and curly quotes; <see cref="DecodeCp1252"/> and
/// <see cref="EncodeCp1252"/> expose that optional mapping without changing the
/// default byte-preserving Latin-1 behavior of the readers and writers.
/// </para>
/// </summary>
public static class XisoNameRules
{
    /// <summary>
    /// Maximum length of one XDVDFS path component accepted by Xbox and Xbox
    /// 360 tooling. XDVDFS itself stores a one-byte length, but the console
    /// filesystem rejects longer components.
    /// </summary>
    public const int MaxComponentLength = 42;

    // Windows-1252 printable mapping for bytes 0x80..0x9F. The five undefined
    // CP1252 slots map to the same C1 control code point so decode/encode is
    // lossless for raw archive bytes.
    private static readonly char[] Cp1252High =
    [
        '\u20AC', '\u0081', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021',
        '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\u008D', '\u017D', '\u008F',
        '\u0090', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014',
        '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\u009D', '\u017E', '\u0178',
    ];

    /// <summary>
    /// Returns <c>null</c> when <paramref name="component"/> can be stored in an
    /// XDVDFS directory entry; otherwise returns an actionable error message.
    /// </summary>
    /// <param name="component">One path component (no separators).</param>
    public static string? GetComponentError(string component)
    {
        ArgumentNullException.ThrowIfNull(component);
        if (component.Length == 0)
        {
            return "Filename component is empty.";
        }

        if (component.Contains('/') || component.Contains('\\'))
        {
            return $"Filename '{component}' contains a path separator; one directory entry holds one component.";
        }

        foreach (char c in component)
        {
            if (c > 0xFF)
            {
                return $"Filename '{component}' contains U+{(int)c:X4}, which is outside the Latin-1/Windows-1252 " +
                       "range XDVDFS stores.";
            }
        }

        if (component.Length > MaxComponentLength)
        {
            return $"Filename component '{component}' is {component.Length} characters; the Xbox limit is " +
                   $"{MaxComponentLength} characters.";
        }

        return null;
    }

    /// <summary>
    /// Validates every component of an image-internal path (leading/trailing
    /// separators are ignored).
    /// </summary>
    /// <param name="internalPath">Path using <c>/</c> or <c>\</c> separators.</param>
    /// <returns>The first actionable error, or <c>null</c> when every component is valid.</returns>
    public static string? GetPathError(string internalPath)
    {
        ArgumentNullException.ThrowIfNull(internalPath);
        foreach (string component in internalPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            string? error = GetComponentError(component);
            if (error != null)
            {
                return error;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="component"/> fits the Xbox
    /// 42-character limit and is Latin-1 representable.
    /// </summary>
    /// <param name="component">One path component.</param>
    public static bool IsValidComponent(string component) => GetComponentError(component) is null;

    /// <summary>
    /// Decodes raw XDVDFS bytes as ISO-8859-1 (each byte maps to the same code
    /// point <c>U+0000..U+00FF</c>), preserving bytes <c>0x80..0x9F</c> as C1
    /// controls exactly like the internal reader/writer representation.
    /// </summary>
    /// <param name="bytes">Raw Latin-1 bytes.</param>
    public static string DecodeLatin1(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        char[] chars = new char[bytes.Length];
        for (int index = 0; index < bytes.Length; index++)
        {
            chars[index] = (char)bytes[index];
        }

        return new string(chars);
    }

    /// <summary>
    /// Decodes raw XDVDFS/archive bytes using Windows-1252, including the
    /// printable mapping for bytes <c>0x80..0x9F</c> (for example <c>0x80</c> is
    /// the euro sign <c>U+20AC</c>). This mapping is optional; the default
    /// readers preserve bytes through <see cref="DecodeLatin1"/>.
    /// </summary>
    /// <param name="bytes">Raw Windows-1252 bytes.</param>
    public static string DecodeCp1252(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        char[] chars = new char[bytes.Length];
        for (int index = 0; index < bytes.Length; index++)
        {
            byte value = bytes[index];
            chars[index] = value is >= 0x80 and <= 0x9F ? Cp1252High[value - 0x80] : (char)value;
        }

        return new string(chars);
    }

    /// <summary>
    /// Encodes a string as raw Latin-1 bytes (<c>U+0000..U+00FF</c> only).
    /// </summary>
    /// <param name="text">Text to encode.</param>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">A character is outside <c>U+0000..U+00FF</c>.</exception>
    public static byte[] EncodeLatin1(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] bytes = new byte[text.Length];
        for (int index = 0; index < text.Length; index++)
        {
            char c = text[index];
            if (c > 0xFF)
            {
                throw new ArgumentException(
                    $"Character U+{(int)c:X4} at position {index} is outside the Latin-1 range (0x00-0xFF).",
                    nameof(text));
            }

            bytes[index] = (byte)c;
        }

        return bytes;
    }

    /// <summary>
    /// Encodes a string as Windows-1252 bytes, including the printable
    /// <c>0x80..0x9F</c> mapping (for example <c>U+20AC</c> becomes <c>0x80</c>).
    /// Characters outside the CP1252 repertoire throw an actionable error.
    /// </summary>
    /// <param name="text">Text to encode.</param>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">A character cannot be represented in Windows-1252.</exception>
    public static byte[] EncodeCp1252(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] bytes = new byte[text.Length];
        for (int index = 0; index < text.Length; index++)
        {
            char c = text[index];
            if (c <= 0x7F || (c >= 0xA0 && c <= 0xFF))
            {
                bytes[index] = (byte)c;
                continue;
            }

            int mapped = Array.IndexOf(Cp1252High, c);
            if (mapped >= 0)
            {
                bytes[index] = (byte)(0x80 + mapped);
                continue;
            }

            throw new ArgumentException(
                $"Character U+{(int)c:X4} at position {index} is not representable in Windows-1252.",
                nameof(text));
        }

        return bytes;
    }

    /// <summary>
    /// Sanitizes one create/pack/copy-in host component for XDVDFS: replaces
    /// separators, NUL/control characters and characters outside Latin-1 with
    /// <c>'_'</c>, then truncates to <see cref="MaxComponentLength"/> while
    /// preserving a short extension when possible.
    /// </summary>
    internal static string SanitizeCreateComponent(string component)
    {
        ArgumentNullException.ThrowIfNull(component);
        StringBuilder builder = new(component.Length);
        foreach (char c in component)
        {
            if (c is '/' or '\\' or '\0' || c < ' ' || c == '\u007F' || c > '\u00FF')
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(c);
            }
        }

        if (builder.Length == 0)
        {
            builder.Append('_');
        }

        return TruncateCreateComponent(builder.ToString());
    }

    /// <summary>
    /// Returns <paramref name="name"/> truncated to the Xbox 42-character limit,
    /// keeping a short extension when possible.
    /// </summary>
    internal static string TruncateCreateComponent(string name)
    {
        if (name.Length <= MaxComponentLength)
        {
            return name;
        }

        int dot = name.LastIndexOf('.');
        if (dot > 0 && dot < name.Length - 1)
        {
            int extensionLength = name.Length - dot;
            if (extensionLength <= 16)
            {
                int stemLength = MaxComponentLength - extensionLength;
                return name[..stemLength] + name[dot..];
            }
        }

        return name[..MaxComponentLength];
    }

    /// <summary>
    /// Adds <paramref name="candidate"/> to <paramref name="usedNames"/>, or
    /// appends <c>~1</c>, <c>~2</c>, ... before the extension until the
    /// case-insensitive name is unique and fits the 42-character limit.
    /// </summary>
    internal static string MakeUniqueCreateComponent(string candidate, HashSet<string> usedNames)
    {
        if (usedNames.Add(candidate))
        {
            return candidate;
        }

        int dot = candidate.LastIndexOf('.');
        bool hasExtension = dot > 0 && dot < candidate.Length - 1;
        string stem = hasExtension ? candidate[..dot] : candidate;
        string extension = hasExtension ? candidate[dot..] : string.Empty;
        for (int index = 1; ; index++)
        {
            string suffix = "~" + index.ToString(CultureInfo.InvariantCulture);
            int maxStemLength = Math.Max(1, MaxComponentLength - suffix.Length - extension.Length);
            string trimmedStem = stem.Length > maxStemLength ? stem[..maxStemLength] : stem;
            string result = trimmedStem + suffix + extension;
            if (result.Length <= MaxComponentLength && usedNames.Add(result))
            {
                return result;
            }
        }
    }

    /// <summary>
    /// Resolves a raw host/source component under <paramref name="policy"/>.
    /// Returns the effective name and, for sanitize/auto-rename, a warning when
    /// the name changed; throws a clear collision diagnostic when sanitize
    /// produces a duplicate.
    /// </summary>
    internal static string ResolveCreateComponent(
        string rawName,
        CreateNamePolicy policy,
        HashSet<string> usedNames,
        string contextPath,
        out string? warning)
    {
        warning = null;
        switch (policy)
        {
            case CreateNamePolicy.Warn:
                usedNames.Add(rawName);
                return rawName;

            case CreateNamePolicy.Sanitize:
                {
                    string sanitized = SanitizeCreateComponent(rawName);
                    if (!usedNames.Add(sanitized))
                    {
                        throw new InvalidDataException(
                            $"Cannot pack '{contextPath}': sanitized name '{sanitized}' collides with another entry " +
                            "in the same directory (rename the source or use --name-policy auto-rename).");
                    }

                    if (!string.Equals(sanitized, rawName, StringComparison.Ordinal))
                    {
                        warning = $"sanitized host name '{rawName}' to '{sanitized}' ({contextPath}).\n";
                    }

                    return sanitized;
                }

            case CreateNamePolicy.AutoRename:
                {
                    string sanitized = SanitizeCreateComponent(rawName);
                    string unique = MakeUniqueCreateComponent(sanitized, usedNames);
                    if (!string.Equals(unique, rawName, StringComparison.Ordinal))
                    {
                        warning = string.Equals(unique, sanitized, StringComparison.Ordinal)
                            ? $"sanitized host name '{rawName}' to '{unique}' ({contextPath}).\n"
                            : $"renamed host entry '{rawName}' to '{unique}' to avoid a collision ({contextPath}).\n";
                    }

                    return unique;
                }

            default:
                throw new ArgumentOutOfRangeException(nameof(policy), policy, "Unknown create name policy.");
        }
    }
}
