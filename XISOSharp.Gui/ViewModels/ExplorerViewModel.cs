using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XISOSharp.Interfaces;
using XISOSharp.Models;

namespace XISOSharp.Gui.ViewModels;

/// <summary>
/// Standalone Explorer/browser tab backed directly by
/// <see cref="XisoImageFactory.Open"/> so ISO, split ISO, CISO, CCI, GOD, ZAR
/// and STFS all share one contract. Exposes a tree, bounded metadata/byte
/// previews, per-file and full-image hashes, validation and copy-out.
/// </summary>
internal sealed partial class ExplorerViewModel : ObservableObject, IDisposable
{
    /// <summary>Maximum bytes read for a file preview (bounded read).</summary>
    internal const int PreviewByteLimit = 4096;

    private const int HexPreviewBytes = 1024;

    private IXisoImage? _image;
    private bool _disposed;

    /// <summary>Gets or sets the image or package path to open.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand))]
    public partial string SourcePath { get; set; } = string.Empty;

    /// <summary>Gets or sets whether an open/hash/copy/validate operation is running.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand))]
    [NotifyCanExecuteChangedFor(nameof(CloseCommand))]
    [NotifyCanExecuteChangedFor(nameof(HashSelectedCommand))]
    [NotifyCanExecuteChangedFor(nameof(ComputeImageHashCommand))]
    [NotifyCanExecuteChangedFor(nameof(ValidateImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopyOutCommand))]
    public partial bool IsBusy { get; set; }

    /// <summary>Gets or sets whether an image is currently open.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CloseCommand))]
    [NotifyCanExecuteChangedFor(nameof(HashSelectedCommand))]
    [NotifyCanExecuteChangedFor(nameof(ComputeImageHashCommand))]
    [NotifyCanExecuteChangedFor(nameof(ValidateImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopyOutCommand))]
    public partial bool IsImageOpen { get; set; }

    /// <summary>Gets or sets the explorer status line.</summary>
    [ObservableProperty]
    public partial string Status { get; set; } = "Choose an image or package and open it.";

    /// <summary>Gets or sets the formatted format/volume/title metadata panel.</summary>
    [ObservableProperty]
    public partial string MetadataText { get; set; } = "No image open.";

    /// <summary>Gets or sets the root-level tree nodes.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<ExplorerTreeNode> Tree { get; set; } = [];

    /// <summary>Gets or sets the node selected in the tree.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(HashSelectedCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopyOutCommand))]
    public partial ExplorerTreeNode? SelectedNode { get; set; }

    /// <summary>Gets or sets the selected node's image-internal path.</summary>
    [ObservableProperty]
    public partial string SelectedPath { get; set; } = "/";

    /// <summary>Gets or sets the selected node's metadata summary.</summary>
    [ObservableProperty]
    public partial string SelectedDetails { get; set; } = "Select a node in the tree.";

    /// <summary>Gets or sets the bounded preview (text or hex, plus executable metadata).</summary>
    [ObservableProperty]
    public partial string PreviewText { get; set; } = "Select a file to preview up to 4 KiB.";

    /// <summary>Gets or sets the per-file digest algorithm label.</summary>
    [ObservableProperty]
    public partial string HashAlgorithm { get; set; } = "SHA256";

    /// <summary>Gets or sets the last hash result text.</summary>
    [ObservableProperty]
    public partial string HashResult { get; set; } = "No hash computed yet.";

    /// <summary>Gets or sets the last validation result text.</summary>
    [ObservableProperty]
    public partial string ValidationText { get; set; } = "Not validated.";

    /// <summary>Gets or sets the host destination for copy-out.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyOutCommand))]
    public partial string CopyDestination { get; set; } = string.Empty;

    /// <summary>Gets the per-file hash algorithms offered in the UI.</summary>
    internal IReadOnlyList<string> HashAlgorithms { get; } = ["SHA256", "MD5", "SHA1", "SHA384", "SHA512"];

    private bool CanOpen() => !IsBusy && !string.IsNullOrWhiteSpace(SourcePath);

    private bool CanClose() => !IsBusy && IsImageOpen;

    private bool CanHashSelected() => !IsBusy && IsImageOpen && SelectedNode is { IsDirectory: false };

    private bool CanImageOperation() => !IsBusy && IsImageOpen;

    private bool CanCopyOut() =>
        !IsBusy && IsImageOpen && SelectedNode is not null && !string.IsNullOrWhiteSpace(CopyDestination);

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private Task OpenAsync() => OpenImageAsync();

    [RelayCommand(CanExecute = nameof(CanClose))]
    private void Close() => CloseImage();

    [RelayCommand(CanExecute = nameof(CanHashSelected))]
    private Task HashSelectedAsync() => HashSelectedCoreAsync();

    [RelayCommand(CanExecute = nameof(CanImageOperation))]
    private Task ComputeImageHashAsync() => ComputeImageHashCoreAsync();

    [RelayCommand(CanExecute = nameof(CanImageOperation))]
    private Task ValidateImageAsync() => ValidateImageCoreAsync();

    [RelayCommand(CanExecute = nameof(CanCopyOut))]
    private Task CopyOutAsync() => CopyOutCoreAsync();

    /// <summary>Opens <see cref="SourcePath"/> through <see cref="XisoImageFactory.Open"/>.</summary>
    internal async Task<bool> OpenImageAsync()
    {
        if (IsBusy)
        {
            return false;
        }

        string target = SourcePath.Trim();
        if (target.Length == 0)
        {
            Status = "Choose an image or package path first.";
            return false;
        }

        SourcePath = target;
        IsBusy = true;
        Status = $"Opening {target}...";
        CloseImageCore(clearStatus: false);
        try
        {
            OpenResult result = await Task.Run(() => OpenCore(target));
            _image = result.Image;
            Tree = result.Tree;
            MetadataText = result.Metadata;
            IsImageOpen = true;
            Status = $"Opened {result.Format} ({result.NodeCount:N0} entries)";
            return true;
        }
        catch (Exception ex)
        {
            Status = $"Open failed: {ex.Message}";
            IsImageOpen = false;
            Tree = [];
            MetadataText = "No image open.";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Closes the open image and releases its handle.</summary>
    internal void CloseImage()
    {
        CloseImageCore(clearStatus: true);
    }

    private void CloseImageCore(bool clearStatus)
    {
        IXisoImage? image = _image;
        _image = null;
        image?.Dispose();
        SelectedNode = null;
        IsImageOpen = false;
        Tree = [];
        MetadataText = "No image open.";
        SelectedPath = "/";
        SelectedDetails = "Select a node in the tree.";
        PreviewText = "Select a file to preview up to 4 KiB.";
        HashResult = "No hash computed yet.";
        ValidationText = "Not validated.";
        if (clearStatus)
        {
            Status = "Closed.";
        }
    }

    /// <summary>Selects a tree node by image-internal path.</summary>
    internal bool SelectPath(string fullPath)
    {
        ExplorerTreeNode? node = FindNode(fullPath);
        if (node is null)
        {
            SelectedNode = null;
            SelectedPath = fullPath;
            SelectedDetails = $"Path not found in tree: {fullPath}";
            PreviewText = string.Empty;
            return false;
        }

        SelectedNode = node;
        return true;
    }

    /// <summary>Finds a tree node by image-internal path (case-insensitive).</summary>
    internal ExplorerTreeNode? FindNode(string fullPath)
    {
        string target = NormalizePath(fullPath);
        Stack<ExplorerTreeNode> pending = new();
        for (int index = Tree.Count - 1; index >= 0; index--)
        {
            pending.Push(Tree[index]);
        }

        while (pending.Count > 0)
        {
            ExplorerTreeNode node = pending.Pop();
            if (string.Equals(NormalizePath(node.FullPath), target, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            for (int index = node.Children.Count - 1; index >= 0; index--)
            {
                pending.Push(node.Children[index]);
            }
        }

        return null;
    }

    /// <summary>Computes the selected file's digest and updates <see cref="HashResult"/>.</summary>
    internal async Task<string> HashSelectedCoreAsync()
    {
        IXisoImage? image = _image;
        ExplorerTreeNode? node = SelectedNode;
        if (image is null || node is null)
        {
            HashResult = "Open an image and select a file first.";
            return HashResult;
        }

        if (node.IsDirectory)
        {
            HashResult = "Cannot hash a directory; select a file.";
            return HashResult;
        }

        HashAlgorithmName algorithm;
        try
        {
            algorithm = ParseHashAlgorithm(HashAlgorithm);
        }
        catch (InvalidOperationException ex)
        {
            HashResult = ex.Message;
            return HashResult;
        }

        IsBusy = true;
        try
        {
            string path = node.FullPath;
            string? hex = await Task.Run(() => image.ComputeHashHex(path, algorithm));
            HashResult = hex is null
                ? $"Missing in image: {path}"
                : $"{algorithm.Name} {path}: {hex}";
        }
        catch (Exception ex)
        {
            HashResult = $"Hash failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }

        return HashResult;
    }

    /// <summary>Computes full logical-image hashes and updates <see cref="HashResult"/>.</summary>
    internal async Task<string> ComputeImageHashCoreAsync()
    {
        IXisoImage? image = _image;
        if (image is null)
        {
            HashResult = "Open an image first.";
            return HashResult;
        }

        IsBusy = true;
        try
        {
            XisoImageHashResult? result = await Task.Run(() => image.ComputeImageHash());
            if (result is null)
            {
                HashResult = "Full-image hash unavailable: STFS packages are not sector images.";
            }
            else
            {
                HashResult =
                    $"Bytes: {result.TotalBytes.ToString("N0", CultureInfo.InvariantCulture)}\n" +
                    $"CRC32: {result.Crc32}\n" +
                    $"MD5: {result.Md5}\n" +
                    $"SHA-1: {result.Sha1}\n" +
                    $"SHA-256: {result.Sha256}\n" +
                    $"SHA3-256: {result.Sha3256}";
            }
        }
        catch (Exception ex)
        {
            HashResult = $"Full-image hash failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }

        return HashResult;
    }

    /// <summary>Runs the format's integrity audit and updates <see cref="ValidationText"/>.</summary>
    internal async Task<string> ValidateImageCoreAsync()
    {
        IXisoImage? image = _image;
        if (image is null)
        {
            ValidationText = "Open an image first.";
            return ValidationText;
        }

        IsBusy = true;
        try
        {
            AuditResult? audit = await Task.Run(() => image.Validate());
            if (audit is null)
            {
                ValidationText = "Validation unavailable for this format.";
            }
            else
            {
                StringBuilder text = new();
                text.Append(audit.IsValid ? "Validation: PASS" : "Validation: FAIL");
                text.Append(" | files=").Append(audit.FilesChecked.ToString(CultureInfo.InvariantCulture));
                text.Append(" dirs=").Append(audit.DirsChecked.ToString(CultureInfo.InvariantCulture));
                if (audit.DataVerified)
                {
                    text.Append(" bytes=").Append(audit.BytesChecked.ToString("N0", CultureInfo.InvariantCulture));
                }

                if (audit.Issues.Count > 0)
                {
                    text.AppendLine();
                    foreach (string issue in audit.Issues.Take(20))
                    {
                        text.Append(" - ").AppendLine(issue);
                    }

                    if (audit.Issues.Count > 20)
                    {
                        text.Append(" - ... ").Append(audit.Issues.Count - 20).AppendLine(" more issue(s)");
                    }
                }

                ValidationText = text.ToString();
            }
        }
        catch (Exception ex)
        {
            ValidationText = $"Validation failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }

        return ValidationText;
    }

    /// <summary>Copies the selected file or directory out to <see cref="CopyDestination"/>.</summary>
    internal async Task<bool> CopyOutCoreAsync()
    {
        IXisoImage? image = _image;
        ExplorerTreeNode? node = SelectedNode;
        string destination = CopyDestination.Trim();
        if (image is null || node is null)
        {
            Status = "Open an image and select a node first.";
            return false;
        }

        if (destination.Length == 0)
        {
            Status = "Choose a copy-out destination first.";
            return false;
        }

        IsBusy = true;
        try
        {
            string path = node.FullPath;
            await Task.Run(() => image.CopyOut(path, destination));
            Status = $"Copied {path} to {destination}.";
            return true;
        }
        catch (Exception ex)
        {
            Status = $"Copy failed: {ex.Message}";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Maps a UI hash algorithm label to <see cref="HashAlgorithmName"/>.</summary>
    internal static HashAlgorithmName ParseHashAlgorithm(string? label) =>
        label?.Trim().ToUpperInvariant() switch
        {
            "MD5" => HashAlgorithmName.MD5,
            "SHA1" => HashAlgorithmName.SHA1,
            "SHA256" => HashAlgorithmName.SHA256,
            "SHA384" => HashAlgorithmName.SHA384,
            "SHA512" => HashAlgorithmName.SHA512,
            _ => throw new InvalidOperationException($"Unknown hash algorithm '{label}'."),
        };

    /// <summary>Builds the bounded preview string for a node (readable in pure tests).</summary>
    internal static string FormatPreview(string path, ReadOnlySpan<byte> bytes, long totalSize)
    {
        StringBuilder text = new();
        text.Append("Bounded preview: first ")
            .Append(bytes.Length.ToString("N0", CultureInfo.InvariantCulture))
            .Append(" of ")
            .Append(totalSize.ToString("N0", CultureInfo.InvariantCulture))
            .AppendLine(" bytes");
        if (bytes.IsEmpty)
        {
            text.Append("(empty file)");
            return text.ToString();
        }

        if (LooksLikeText(bytes))
        {
            text.AppendLine(Encoding.UTF8.GetString(bytes));
            return text.ToString();
        }

        int shown = Math.Min(bytes.Length, HexPreviewBytes);
        for (int offset = 0; offset < shown; offset += 16)
        {
            int count = Math.Min(16, shown - offset);
            text.Append(offset.ToString("X8", CultureInfo.InvariantCulture)).Append("  ");
            for (int i = 0; i < 16; i++)
            {
                if (i < count)
                {
                    text.Append(bytes[offset + i].ToString("X2", CultureInfo.InvariantCulture));
                }
                else
                {
                    text.Append("  ");
                }

                text.Append(i == 7 ? "  " : " ");
            }

            text.Append(' ');
            for (int i = 0; i < count; i++)
            {
                byte value = bytes[offset + i];
                text.Append(value is >= 0x20 and < 0x7F ? (char)value : '.');
            }

            text.AppendLine();
        }

        if (bytes.Length > HexPreviewBytes)
        {
            text.Append("(hex preview truncated at ")
                .Append(HexPreviewBytes.ToString(CultureInfo.InvariantCulture))
                .AppendLine(" bytes)");
        }

        return text.ToString();
    }

    private static bool LooksLikeText(ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
        {
            if (value == 0)
            {
                return false;
            }

            if (value < 0x20 && value is not ((byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                return false;
            }
        }

        return true;
    }

    partial void OnSelectedNodeChanged(ExplorerTreeNode? value)
    {
        if (value is null)
        {
            SelectedPath = "/";
            SelectedDetails = "Select a node in the tree.";
            PreviewText = "Select a file to preview up to 4 KiB.";
            return;
        }

        SelectedPath = value.FullPath;
        StringBuilder details = new();
        details.Append(value.IsDirectory ? "Directory: " : "File: ").AppendLine(value.FullPath);
        details.Append("Size: ")
            .Append(value.Size.ToString("N0", CultureInfo.InvariantCulture))
            .AppendLine(" bytes");
        details.Append("Start sector: ")
            .Append(value.StartSector.ToString(CultureInfo.InvariantCulture))
            .AppendLine();
        details.Append("Attributes: 0x")
            .Append(value.Attributes.ToString("X2", CultureInfo.InvariantCulture));
        if (value.IsDirectory)
        {
            details.AppendLine();
            details.Append("Direct children: ")
                .Append(value.Children.Count.ToString(CultureInfo.InvariantCulture));
        }

        SelectedDetails = details.ToString();
        PreviewText = BuildPreview(value);
    }

    private string BuildPreview(ExplorerTreeNode node)
    {
        if (node.IsDirectory)
        {
            return $"Directory contains {node.Children.Count:N0} direct entries.";
        }

        IXisoImage? image = _image;
        if (image is null)
        {
            return "No image open.";
        }

        try
        {
            if (node.Size == 0)
            {
                return "Bounded preview: 0 bytes (empty file)";
            }

            int toRead = (int)Math.Min(PreviewByteLimit, node.Size);
            byte[] buffer = new byte[toRead];
            int read = image.ReadFile(node.FullPath, buffer, 0);
            StringBuilder preview = new(FormatPreview(node.FullPath, buffer.AsSpan(0, read), node.Size));
            AppendExecutableMetadata(preview, image, node.FullPath);
            return preview.ToString();
        }
        catch (Exception ex)
        {
            return $"Preview unavailable: {ex.Message}";
        }
    }

    private static void AppendExecutableMetadata(StringBuilder preview, IXisoImage image, string path)
    {
        if (path.EndsWith(".xbe", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                XbeInfo? info = image.GetXbeInfo(path);
                if (info is not null)
                {
                    preview.AppendLine().Append("XBE: title=").Append(info.TitleName)
                        .Append(", titleId=0x").Append(info.TitleId.ToString("X8", CultureInfo.InvariantCulture))
                        .Append(", entry=0x").Append(info.EntryPoint.ToString("X8", CultureInfo.InvariantCulture))
                        .Append(", sections=").Append(info.SectionCount.ToString(CultureInfo.InvariantCulture))
                        .Append(", version=0x").Append(info.Version.ToString("X8", CultureInfo.InvariantCulture));
                }
            }
            catch (Exception ex)
            {
                preview.AppendLine().Append("XBE metadata unavailable: ").Append(ex.Message);
            }
        }
        else if (path.EndsWith(".xex", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                XexInfo? info = image.GetXexInfo(path);
                if (info is not null)
                {
                    preview.AppendLine().Append("XEX: titleId=0x")
                        .Append(info.TitleId.ToString("X8", CultureInfo.InvariantCulture))
                        .Append(", flags=0x").Append(info.ModuleFlags.ToString("X8", CultureInfo.InvariantCulture))
                        .Append(", entry=0x").Append(info.EntryPoint.ToString("X8", CultureInfo.InvariantCulture))
                        .Append(", imageSize=0x").Append(info.ImageSize.ToString("X8", CultureInfo.InvariantCulture));
                }
            }
            catch (Exception ex)
            {
                preview.AppendLine().Append("XEX metadata unavailable: ").Append(ex.Message);
            }
        }
    }

    private static OpenResult OpenCore(string path)
    {
        IXisoImage image = XisoImageFactory.Open(path);
        try
        {
            List<ExplorerTreeNode> tree = BuildTree(image, out int nodeCount);
            string metadata = BuildMetadata(image);
            return new OpenResult(image, tree, metadata, nodeCount, image.Format);
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static List<ExplorerTreeNode> BuildTree(IXisoExplorer image, out int nodeCount)
    {
        List<ExplorerTreeNode> root = [];
        Stack<(List<ExplorerTreeNode> Parent, string Path)> pending = new();
        pending.Push((root, "/"));
        int count = 0;
        while (pending.Count > 0)
        {
            (List<ExplorerTreeNode> parent, string path) = pending.Pop();
            IReadOnlyList<ExplorerNode> children = image.ListChildren(path);
            foreach (ExplorerNode child in children)
            {
                ExplorerTreeNode node = new(child);
                parent.Add(node);
                count++;
                if (child.IsDirectory)
                {
                    pending.Push((node.MutableChildren, child.FullPath));
                }
            }
        }

        nodeCount = count;
        return root;
    }

    private static string BuildMetadata(IXisoImage image)
    {
        StringBuilder text = new();
        text.Append("Format: ").AppendLine(image.Format.ToString());
        text.Append("Source: ").AppendLine(image.SourcePath);
        text.Append("Length: ")
            .Append(ExplorerTreeNode.FormatBytes(image.Length))
            .Append(" (")
            .Append(image.Length.ToString("N0", CultureInfo.InvariantCulture))
            .AppendLine(" bytes)");
        try
        {
            text.Append("Optimized: ").AppendLine(image.IsOptimized ? "yes" : "no");
        }
        catch (Exception ex)
        {
            text.Append("Optimized: unavailable (").Append(ex.Message).AppendLine(")");
        }

        VolumeInfo? volume = image.Volume;
        if (volume is null)
        {
            text.AppendLine("Volume: none (STFS package)");
        }
        else
        {
            text.Append("Volume: valid=").Append(volume.IsValid ? "yes" : "no")
                .Append(", disc=").Append(volume.DiscFormat)
                .Append(", descriptor sector=").Append(volume.DescriptorSector.ToString(CultureInfo.InvariantCulture))
                .AppendLine();
            text.Append("Root table: sector ")
                .Append(volume.RootDirSector.ToString(CultureInfo.InvariantCulture))
                .Append(", size ")
                .Append(volume.RootDirSize.ToString("N0", CultureInfo.InvariantCulture))
                .Append(", total sectors ")
                .Append(volume.TotalSectors.ToString("N0", CultureInfo.InvariantCulture));
            if (volume.CreationTime is { } created)
            {
                text.Append(", created ").Append(created.ToString("O", CultureInfo.InvariantCulture));
            }

            text.AppendLine();
        }

        try
        {
            TitleInfo? title = image.GetTitleInfo();
            if (title is null)
            {
                text.AppendLine("Title: (no supported root executable)");
            }
            else
            {
                text.Append("Title: ").Append(title.TitleName)
                    .Append(" (").Append(title.TitleIdHex).Append("), kind=").Append(title.Kind)
                    .AppendLine();
                text.Append("Executable: ").Append(title.XbePath)
                    .Append(", region=").Append(title.GameRegionName)
                    .Append(", disc=").Append(title.DiskNumber.ToString(CultureInfo.InvariantCulture))
                    .Append(", version=").Append(title.Version.ToString(CultureInfo.InvariantCulture));
                if (!string.IsNullOrWhiteSpace(title.Xex?.Publisher))
                {
                    text.Append(", publisher=").Append(title.Xex.Publisher);
                }

                text.AppendLine();
            }
        }
        catch (Exception ex)
        {
            text.Append("Title: unavailable (").Append(ex.Message).AppendLine(")");
        }

        return text.ToString().TrimEnd();
    }

    private static string NormalizePath(string path)
    {
        string normalized = path.Replace('\\', '/').Trim('/');
        return normalized.Length == 0 ? "/" : "/" + normalized;
    }

    /// <summary>Releases the open image handle.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseImageCore(clearStatus: false);
    }

    private sealed record OpenResult(
        IXisoImage Image,
        IReadOnlyList<ExplorerTreeNode> Tree,
        string Metadata,
        int NodeCount,
        XisoImageFormat Format);
}
