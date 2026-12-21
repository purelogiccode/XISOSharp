namespace XISOSharp.Models;

/// <summary>
/// How XDVDFS entry-name bytes are mapped to and from host Unicode strings.
/// The default (<see cref="Latin1"/>) is the historical byte-preserving
/// ISO-8859-1 mapping. <see cref="Cp1252"/> additionally maps the printable
/// Windows-1252 characters in bytes <c>0x80..0x9F</c> (euro sign, smart quotes,
/// trademark, ...) at the extraction and create/copy-in boundaries.
/// </summary>
public enum XisoNameCharset
{
    /// <summary>
    /// ISO-8859-1: every byte maps 1:1 to the same Unicode code point
    /// <c>U+0000..U+00FF</c>. This is the default and matches the reference
    /// tools' byte-preserving behavior.
    /// </summary>
    Latin1 = 0,

    /// <summary>
    /// Windows-1252: bytes <c>0x80..0x9F</c> map to their printable CP1252
    /// code points (with the five undefined slots preserved as C1 controls).
    /// </summary>
    Cp1252 = 1,
}
