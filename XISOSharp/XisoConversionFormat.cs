namespace XISOSharp;

/// <summary>Output container format for <see cref="XisoConverter"/>.</summary>
public enum XisoConversionFormat
{
    /// <summary>Plain uncompressed XISO/ISO image.</summary>
    Iso,

    /// <summary>Single-file CISO (<c>.cso</c>) compressed image.</summary>
    Ciso,

    /// <summary>Single-file CCI (<c>.cci</c>) compressed image.</summary>
    Cci,

    /// <summary>ZArchive (<c>.zar</c>) name-tree container.</summary>
    Zar,
}
