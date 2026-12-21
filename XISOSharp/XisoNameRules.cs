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
    public static string? GetComponentError(string component) =>
        GetComponentError(component, XisoNameCharset.Latin1);

    /// <summary>
    /// Returns <c>null</c> when <paramref name="component"/> can be stored in an
    /// XDVDFS directory entry under <paramref name="charset"/>; otherwise
    /// returns an actionable error message.
    /// </summary>
    /// <param name="component">One path component (no separators).</param>
    /// <param name="charset">Name byte mapping (Latin-1 or Windows-1252).</param>
    public static string? GetComponentError(string component, XisoNameCharset charset)
    {
        ArgumentNullException.ThrowIfNull(component);
        ValidateCharset(charset);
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
            if (!TryEncodeHostChar(c, charset, out _))
            {
                return charset == XisoNameCharset.Cp1252
                    ? $"Filename '{component}' contains U+{(int)c:X4}, which is not representable in Windows-1252."
                    : $"Filename '{component}' contains U+{(int)c:X4}, which is outside the Latin-1/Windows-1252 " +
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
    public static string? GetPathError(string internalPath) =>
        GetPathError(internalPath, XisoNameCharset.Latin1);

    /// <summary>
    /// Validates every component of a path under <paramref name="charset"/>
    /// (leading/trailing separators are ignored).
    /// </summary>
    /// <param name="internalPath">Path using <c>/</c> or <c>\</c> separators.</param>
    /// <param name="charset">Name byte mapping (Latin-1 or Windows-1252).</param>
    /// <returns>The first actionable error, or <c>null</c> when every component is valid.</returns>
    public static string? GetPathError(string internalPath, XisoNameCharset charset)
    {
        ArgumentNullException.ThrowIfNull(internalPath);
        ValidateCharset(charset);
        foreach (string component in internalPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            string? error = GetComponentError(component, charset);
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
    /// Decodes raw XDVDFS name bytes under <paramref name="charset"/>.
    /// </summary>
    /// <param name="bytes">Raw name bytes.</param>
    /// <param name="charset">Name byte mapping (Latin-1 or Windows-1252).</param>
    public static string DecodeName(ReadOnlySpan<byte> bytes, XisoNameCharset charset) =>
        charset switch
        {
            XisoNameCharset.Latin1 => DecodeLatin1(bytes),
            XisoNameCharset.Cp1252 => DecodeCp1252(bytes),
            _ => throw new ArgumentOutOfRangeException(nameof(charset), charset, "Unknown name charset."),
        };

    /// <summary>
    /// Encodes a string as raw XDVDFS name bytes under <paramref name="charset"/>.
    /// </summary>
    /// <param name="text">Text to encode.</param>
    /// <param name="charset">Name byte mapping (Latin-1 or Windows-1252).</param>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">A character cannot be represented in <paramref name="charset"/>.</exception>
    public static byte[] EncodeName(string text, XisoNameCharset charset) =>
        charset switch
        {
            XisoNameCharset.Latin1 => EncodeLatin1(text),
            XisoNameCharset.Cp1252 => EncodeCp1252(text),
            _ => throw new ArgumentOutOfRangeException(nameof(charset), charset, "Unknown name charset."),
        };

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
            if (!TryEncodeCp1252Char(c, out byte value))
            {
                throw new ArgumentException(
                    $"Character U+{(int)c:X4} at position {index} is not representable in Windows-1252.",
                    nameof(text));
            }

            bytes[index] = value;
        }

        return bytes;
    }

    /// <summary>
    /// Maps one host character to its internal Latin-1 byte string form under
    /// <paramref name="charset"/>. For CP1252 this converts printable
    /// <c>0x80..0x9F</c> characters into the corresponding internal Latin-1
    /// character so the on-disk bytes are preserved.
    /// </summary>
    internal static bool TryEncodeHostChar(char c, XisoNameCharset charset, out char internalChar)
    {
        switch (charset)
        {
            case XisoNameCharset.Latin1:
                if (c <= 0xFF)
                {
                    internalChar = c;
                    return true;
                }

                internalChar = '\0';
                return false;

            case XisoNameCharset.Cp1252:
                if (TryEncodeCp1252Char(c, out byte value))
                {
                    internalChar = (char)value;
                    return true;
                }

                internalChar = '\0';
                return false;

            default:
                throw new ArgumentOutOfRangeException(nameof(charset), charset, "Unknown name charset.");
        }
    }

    /// <summary>
    /// Encodes a host component into XDVDFS's internal (byte-preserving Latin-1)
    /// string form. Returns <c>false</c> when a character cannot be represented
    /// in <paramref name="charset"/>.
    /// </summary>
    internal static bool TryEncodeHostComponent(string hostName, XisoNameCharset charset, out string internalName)
    {
        ArgumentNullException.ThrowIfNull(hostName);
        char[] chars = new char[hostName.Length];
        for (int index = 0; index < hostName.Length; index++)
        {
            if (!TryEncodeHostChar(hostName[index], charset, out char internalChar))
            {
                internalName = hostName;
                return false;
            }

            chars[index] = internalChar;
        }

        internalName = new string(chars);
        return true;
    }

    /// <summary>
    /// Decodes an internal XDVDFS name string (whose characters map 1:1 to raw
    /// bytes) back to the host Unicode representation for <paramref name="charset"/>.
    /// </summary>
    internal static string DecodeInternalName(string internalName, XisoNameCharset charset)
    {
        ArgumentNullException.ThrowIfNull(internalName);
        if (charset == XisoNameCharset.Latin1 || internalName.Length == 0)
        {
            return internalName;
        }

        if (charset != XisoNameCharset.Cp1252)
        {
            throw new ArgumentOutOfRangeException(nameof(charset), charset, "Unknown name charset.");
        }

        char[] chars = internalName.ToCharArray();
        for (int index = 0; index < chars.Length; index++)
        {
            char c = chars[index];
            if (c is >= (char)0x80 and <= (char)0x9F)
            {
                chars[index] = Cp1252High[c - 0x80];
            }
        }

        return new string(chars);
    }

    private static bool TryEncodeCp1252Char(char c, out byte value)
    {
        if (c <= 0x7F || (c >= 0xA0 && c <= 0xFF))
        {
            value = (byte)c;
            return true;
        }

        int mapped = Array.IndexOf(Cp1252High, c);
        if (mapped >= 0)
        {
            value = (byte)(0x80 + mapped);
            return true;
        }

        value = 0;
        return false;
    }

    private static void ValidateCharset(XisoNameCharset charset)
    {
        if (charset is not (XisoNameCharset.Latin1 or XisoNameCharset.Cp1252))
        {
            throw new ArgumentOutOfRangeException(nameof(charset), charset, "Unknown name charset.");
        }
    }

    /// <summary>
    /// Sanitizes one create/pack/copy-in host component for XDVDFS: replaces
    /// separators, NUL/control characters and characters outside Latin-1 with
    /// <c>'_'</c>, then truncates to <see cref="MaxComponentLength"/> while
    /// preserving a short extension when possible.
    /// </summary>
    internal static string SanitizeCreateComponent(string component) =>
        SanitizeCreateComponent(component, XisoNameCharset.Latin1);

    /// <summary>
    /// Sanitizes one create/pack/copy-in host component for XDVDFS under
    /// <paramref name="charset"/>.
    /// </summary>
    internal static string SanitizeCreateComponent(string component, XisoNameCharset charset)
    {
        ArgumentNullException.ThrowIfNull(component);
        ValidateCharset(charset);
        StringBuilder builder = new(component.Length);
        foreach (char c in component)
        {
            if (c is '/' or '\\' or '\0' || c < ' ' || c == '\u007F' ||
                !TryEncodeHostChar(c, charset, out char internalChar))
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(internalChar);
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
        ArgumentNullException.ThrowIfNull(usedNames);
        string baseName = TruncateCreateComponent(candidate);
        if (usedNames.Add(baseName))
        {
            return baseName;
        }

        int dot = baseName.LastIndexOf('.');
        bool hasExtension = dot > 0 && dot < baseName.Length - 1;
        string stem = hasExtension ? baseName[..dot] : baseName;
        string extension = hasExtension ? baseName[dot..] : string.Empty;
        for (int index = 1; ; index++)
        {
            string suffix = "~" + index.ToString(CultureInfo.InvariantCulture);
            int suffixBudget = MaxComponentLength - suffix.Length;
            int extensionLimit = Math.Max(0, suffixBudget - 1);
            string effectiveExtension = extension.Length <= extensionLimit
                ? extension
                : extension[..extensionLimit];
            int maxStemLength = Math.Max(1, suffixBudget - effectiveExtension.Length);
            string trimmedStem = stem.Length > maxStemLength ? stem[..maxStemLength] : stem;
            string result = trimmedStem + suffix + effectiveExtension;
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
        out string? warning) =>
        ResolveCreateComponent(rawName, policy, usedNames, contextPath, XisoNameCharset.Latin1, out warning);

    /// <summary>
    /// Resolves a raw host/source component under <paramref name="policy"/> and
    /// <paramref name="charset"/>. Returns the effective internal (byte-preserving
    /// Latin-1) name and, for sanitize/auto-rename, a warning when the name
    /// changed; throws a clear collision diagnostic when sanitize produces a
    /// duplicate.
    /// </summary>
    internal static string ResolveCreateComponent(
        string rawName,
        CreateNamePolicy policy,
        HashSet<string> usedNames,
        string contextPath,
        XisoNameCharset charset,
        out string? warning)
    {
        ValidateCharset(charset);
        warning = null;
        bool representable = TryEncodeHostComponent(rawName, charset, out string rawInternal);
        switch (policy)
        {
            case CreateNamePolicy.Warn:
                {
                    string effective = representable ? rawInternal : rawName;
                    usedNames.Add(effective);
                    return effective;
                }

            case CreateNamePolicy.Sanitize:
                {
                    string sanitized = SanitizeCreateComponent(rawName, charset);
                    string sanitizedDisplay = DecodeInternalName(sanitized, charset);
                    if (!usedNames.Add(sanitized))
                    {
                        throw new InvalidDataException(
                            $"Cannot pack '{contextPath}': sanitized name '{sanitizedDisplay}' collides with another entry " +
                            "in the same directory (rename the source or use --name-policy auto-rename).");
                    }

                    string compare = representable ? rawInternal : rawName;
                    if (!string.Equals(sanitized, compare, StringComparison.Ordinal))
                    {
                        warning = $"sanitized host name '{rawName}' to '{sanitizedDisplay}' ({contextPath}).\n";
                    }

                    return sanitized;
                }

            case CreateNamePolicy.AutoRename:
                {
                    string sanitized = SanitizeCreateComponent(rawName, charset);
                    string unique = MakeUniqueCreateComponent(sanitized, usedNames);
                    string uniqueDisplay = DecodeInternalName(unique, charset);
                    string compare = representable ? rawInternal : rawName;
                    if (!string.Equals(unique, compare, StringComparison.Ordinal))
                    {
                        warning = string.Equals(unique, sanitized, StringComparison.Ordinal)
                            ? $"sanitized host name '{rawName}' to '{uniqueDisplay}' ({contextPath}).\n"
                            : $"renamed host entry '{rawName}' to '{uniqueDisplay}' to avoid a collision ({contextPath}).\n";
                    }

                    return unique;
                }

            default:
                throw new ArgumentOutOfRangeException(nameof(policy), policy, "Unknown create name policy.");
        }
    }
}
