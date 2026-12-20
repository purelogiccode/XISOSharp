using XISOSharp.Interfaces;

namespace XISOSharp;

/// <summary>
/// Opens any supported Xbox image or archive through the unified
/// <see cref="IXisoImage"/> abstraction: ISO/split/CISO/CCI/GOD/ZAR are
/// adapted by <see cref="XisoImage"/> (including the virtual ZAR image view)
/// and STFS packages by <see cref="StfsImage"/>.
/// </summary>
public static class XisoImageFactory
{
    /// <summary>Opens an image/archive as <see cref="IXisoImage"/>.</summary>
    /// <param name="path">Image or package path.</param>
    /// <param name="options">Optional share mode.</param>
    public static IXisoImage Open(string path, XisoImageOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (StfsSharp.StfsPackage.IsStfsPackage(path))
            return StfsImage.Open(path, options);
        return XisoImage.Open(path, options);
    }

    /// <summary>Non-throwing open variant; returns <c>false</c> when the path is unsupported or invalid.</summary>
    public static bool TryOpen(string path, out IXisoImage? image, XisoImageOptions? options = null)
    {
        image = null;
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            image = Open(path, options);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                       NotSupportedException or ArgumentException or XisoFormatException)
        {
            return false;
        }
    }
}
