using System.Globalization;
using XISOSharp.Interfaces;
using XISOSharp.Models;

namespace XISOSharp.Gui.ViewModels;

/// <summary>
/// One node in the standalone Explorer tree. Wraps an <see cref="ExplorerNode"/>
/// from the unified <see cref="IXisoExplorer"/> tree and carries the lazy-free
/// child collection built when the image is opened.
/// </summary>
internal sealed class ExplorerTreeNode
{
    private readonly List<ExplorerTreeNode> _children;

    internal ExplorerTreeNode(ExplorerNode node)
    {
        Node = node;
        _children = [];
    }

    internal ExplorerNode Node { get; }

    public string Name => Node.Name;

    public string FullPath => Node.FullPath;

    public bool IsDirectory => Node.IsDirectory;

    public long Size => Node.Size;

    public uint StartSector => Node.StartSector;

    public byte Attributes => Node.Attributes;

    /// <summary>Display label with a trailing slash for directories.</summary>
    public string DisplayName => IsDirectory ? Name + "/" : Name;

    /// <summary>Compact size label shown next to file names.</summary>
    public string SizeText => IsDirectory ? string.Empty : FormatBytes(Size);

    /// <summary>Child nodes populated by <see cref="ExplorerViewModel"/> when opened.</summary>
    public IReadOnlyList<ExplorerTreeNode> Children => _children;

    internal List<ExplorerTreeNode> MutableChildren => _children;

    /// <summary>Formats a byte count with binary units for explorer metadata.</summary>
    internal static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            return $"{bytes.ToString(CultureInfo.InvariantCulture)} B";
        }

        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes.ToString("N0", CultureInfo.InvariantCulture)} B"
            : $"{value.ToString("0.##", CultureInfo.InvariantCulture)} {units[unit]}";
    }
}
