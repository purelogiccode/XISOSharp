using StfsSharp;
using StfsSharp.Models;
using XISOSharp.Interfaces;

namespace XISOSharp.BlockDevice;

/// <summary>
/// Read-only <see cref="IBlockDevice"/> adapter over a Games-on-Demand
/// (GOD/SVOD) container. Consumers that need random-access sector reads can
/// use this type directly or open through
/// <see cref="XisoImageSource.OpenGodBlockDevice(string, FileShare)"/>; for a
/// sequential seekable stream over the same logical image use
/// <see cref="GodVolume.OpenStream"/>.
/// </summary>
public sealed class GodVolumeBlockDevice : IBlockDevice
{
    private readonly GodVolume _volume;

    /// <summary>Opens a GOD container (header file or its <c>.data</c> directory).</summary>
    /// <param name="path">GOD header file or matching <c>.data</c> directory.</param>
    public GodVolumeBlockDevice(string path) : this(path, FileShare.Read)
    {
    }

    /// <summary>Opens a GOD container (header file or its <c>.data</c> directory).</summary>
    /// <param name="path">GOD header file or matching <c>.data</c> directory.</param>
    /// <param name="share">File sharing mode for the header and fragment files.</param>
    public GodVolumeBlockDevice(string path, FileShare share)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _volume = StfsFile.OpenGodVolume(path, share);
        Info = _volume.Info;
    }

    /// <summary>
    /// Wraps an already-open <see cref="GodVolume"/> as an <see cref="IBlockDevice"/>.
    /// The adapter takes ownership of <paramref name="volume"/>: disposing the
    /// device disposes the volume.
    /// </summary>
    /// <param name="volume">Open GOD volume.</param>
    public GodVolumeBlockDevice(GodVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        _volume = volume;
        Info = volume.Info;
    }

    /// <summary>Creates an <see cref="IBlockDevice"/> adapter around an already-open GOD volume.</summary>
    /// <param name="volume">Open GOD volume; the returned adapter owns and disposes it.</param>
    /// <returns>A read-only block device over the logical GOD image.</returns>
    public static GodVolumeBlockDevice FromVolume(GodVolume volume) => new(volume);

    /// <summary>Gets the parsed header and fragment metadata.</summary>
    public GodVolumeInfo Info { get; }

    /// <summary>Gets the full path of the GOD header file.</summary>
    public string HeaderPath => Info.HeaderPath;

    /// <summary>Gets the full path of the matching <c>.data</c> directory.</summary>
    public string DataDirectory => Info.DataDirectory;

    /// <summary>Gets the underlying open GOD volume.</summary>
    public GodVolume Volume => _volume;

    /// <summary>Gets the logical uncompressed image length in bytes.</summary>
    public long Length => _volume.Length;

    /// <inheritdoc/>
    public int Read(long offset, Span<byte> buffer) => _volume.Read(offset, buffer);

    /// <inheritdoc/>
    public void Write(long offset, ReadOnlySpan<byte> buffer) =>
        throw new NotSupportedException("GOD containers are read-only through this block device.");

    /// <inheritdoc/>
    public void Dispose() => _volume.Dispose();
}
