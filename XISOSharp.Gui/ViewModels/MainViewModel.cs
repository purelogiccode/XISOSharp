using System.Text;
using System.Text.Json;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using XISOSharp.Gui.Logging;
using XISOSharp.Gui.Models;
using XISOSharp.Gui.Services;

namespace XISOSharp.Gui.ViewModels;

/// <summary>
/// Single view-model behind every GUI tab. Conversion verbs run in-process
/// through <see cref="InProcessRunner"/> with structured progress/cancellation;
/// the remaining verbs build an argv via <see cref="CliCommands"/> and run it
/// through <see cref="CliRunner"/> as the CLI fallback, streaming output into
/// <see cref="LogText"/>.
/// </summary>
internal sealed partial class MainViewModel : ObservableObject
{
    // Bounded log: keeps the UI responsive while retaining batch-run evidence.
    // 5000 lines (~500 KB) stays smooth in the Avalonia TextBox; truncation
    // drops from the head only so the most recent errors remain visible.
    private const int MaxLogLines = 5000;
    private readonly Queue<string> _logLines = new();
    private readonly Lock _runningCtsLock = new();
    private CancellationTokenSource? _runningCts;

    /// <summary>Gets the standalone Explorer/browser view-model backed by <see cref="XisoImageFactory"/>.</summary>
    public ExplorerViewModel Explorer { get; } = new();

    // Settings
    /// <summary>Gets or sets the resolved CLI executable path.</summary>
    [ObservableProperty]
    public partial string CliPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the CLI readiness status line shown on the Settings tab.</summary>
    [ObservableProperty]
    public partial string CliStatus { get; set; } = "CLI not located yet.";

    /// <summary>Gets or sets whether commands pass <c>-y</c> (overwrite) instead of <c>-n</c>.</summary>
    [ObservableProperty]
    public partial bool OverwriteExisting { get; set; }

    // Shared run state
    /// <summary>Gets or sets whether a CLI job is currently running.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun))]
    [NotifyCanExecuteChangedFor(nameof(RunExtractCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunListCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunTreeCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunInfoCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunUnpackCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunCopyOutCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunCreateCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunRewriteCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunWipeCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunTrimCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunRebuildCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunCompressCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunZarCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunDecompressCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunValidateCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunChecksumCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunFileHashesCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunBatchCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXboxListCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXboxTreeCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXboxExtractCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXboxUnpackCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXboxAuditCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXboxTitleCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXboxDecompressCommand))]
    [NotifyCanExecuteChangedFor(nameof(LoadXbePreviewCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunSplitCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunJoinCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunCopyInCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunVerifyHashesCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunVerifyDatCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunDiscInfoCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXbeInfoCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXexInfoCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelRunCommand))]
    public partial bool IsRunning { get; set; }

    /// <summary>Gets whether a new job can start (i.e. none is running).</summary>
    public bool CanRun => !IsRunning;

    /// <summary>Gets or sets the streamed CLI output log (capped, head-truncated).</summary>
    [ObservableProperty]
    public partial string LogText { get; set; } = string.Empty;

    /// <summary>Gets or sets the last CLI exit-code line.</summary>
    [ObservableProperty]
    public partial string LastExit { get; set; } = string.Empty;

    // Extract tab
    /// <summary>Gets or sets the extract/list/tree/unpack image path.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunExtractCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunListCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunTreeCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunInfoCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunUnpackCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunCopyOutCommand))]
    public partial string ExImage { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional extract/unpack destination directory.</summary>
    [ObservableProperty]
    public partial string ExDest { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional in-image path for the info command.</summary>
    [ObservableProperty]
    public partial string ExInfoPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the in-image source path for copy-out.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCopyOutCommand))]
    public partial string ExCopyPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the on-disk destination for copy-out.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCopyOutCommand))]
    public partial string ExCopyDest { get; set; } = string.Empty;

    /// <summary>Gets or sets extraction workers for the Extract tab (1..64).</summary>
    [ObservableProperty]
    public partial int ExJobs { get; set; } = 1;

    /// <summary>Gets or sets whether Extract/Unpack passes <c>--skip-existing</c> to resume.</summary>
    [ObservableProperty]
    public partial bool ExSkipExisting { get; set; }

    /// <summary>Gets or sets whether Extract/Unpack passes <c>--continue-on-error</c>.</summary>
    [ObservableProperty]
    public partial bool ExContinueOnError { get; set; }

    /// <summary>Gets or sets the extraction name policy (<c>Reject</c>/<c>Sanitize</c>/<c>Skip</c>).</summary>
    [ObservableProperty]
    public partial string ExNamePolicy { get; set; } = "Reject";

    /// <summary>Gets the extraction name policies offered in the UI.</summary>
    internal IReadOnlyList<string> ExtractNamePolicies { get; } = ["Reject", "Sanitize", "Skip"];

    // Xbox 360 tab
    /// <summary>Gets or sets the GOD/SVOD, STFS, XISO or compressed image path.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunXboxListCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXboxTreeCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXboxExtractCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXboxUnpackCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXboxAuditCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXboxTitleCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXboxDecompressCommand))]
    [NotifyCanExecuteChangedFor(nameof(LoadXbePreviewCommand))]
    [NotifyPropertyChangedFor(nameof(XbCanDecompress))]
    public partial string XbSource { get; set; } = string.Empty;

    /// <summary>Gets or sets the Xbox 360 extraction destination directory.</summary>
    [ObservableProperty]
    public partial string XbDest { get; set; } = string.Empty;

    /// <summary>Gets or sets extraction workers for the Xbox 360 tab (1..64).</summary>
    [ObservableProperty]
    public partial int XbJobs { get; set; } = 1;

    /// <summary>Gets or sets the in-image XBE path used by the preview panel.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadXbePreviewCommand))]
    public partial string XbAssetPath { get; set; } = "/default.xbe";

    /// <summary>Gets or sets the XBE asset kind shown in the preview panel.</summary>
    [ObservableProperty]
    public partial string XbAssetKind { get; set; } = "Title";

    /// <summary>Gets or sets the formatted <c>title-info --json</c> summary.</summary>
    [ObservableProperty]
    public partial string XbTitleInfo { get; set; } = "No title inspected yet.";

    /// <summary>Gets or sets the decoded XBE preview, or <c>null</c> when none is loaded.</summary>
    [ObservableProperty]
    public partial Bitmap? XbPreviewImage { get; set; }

    /// <summary>Gets or sets the preview status or clean missing-asset message.</summary>
    [ObservableProperty]
    public partial string XbPreviewStatus { get; set; } = "Choose an image and load a preview.";

    /// <summary>Gets a value indicating whether the source is a compressed image that can be decompressed.</summary>
    public bool XbCanDecompress
    {
        get
        {
            string source = XbSource.Trim();
            return source.EndsWith(".cso", StringComparison.OrdinalIgnoreCase)
                   || source.EndsWith(".cci", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Gets the XBE asset kinds offered in the preview panel.</summary>
    internal IReadOnlyList<string> XbeAssetKinds { get; } = ["Logo", "Title", "Save"];

    private Stream? _previewStream;

    // Create tab
    /// <summary>Gets or sets the source directory to pack into a new image.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCreateCommand))]
    public partial string CrSource { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional output name for the created image.</summary>
    [ObservableProperty]
    public partial string CrName { get; set; } = string.Empty;

    /// <summary>Gets or sets newline-separated exclude patterns (<c>-X</c>).</summary>
    [ObservableProperty]
    public partial string CrExcludes { get; set; } = string.Empty;

    /// <summary>Gets or sets whether to pass <c>-s</c> (skip system update).</summary>
    [ObservableProperty]
    public partial bool CrSkipSystemUpdate { get; set; }

    /// <summary>Gets or sets whether to pass <c>-m</c> (disable media/XBE patch).</summary>
    [ObservableProperty]
    public partial bool CrDisableXbePatch { get; set; }

    /// <summary>Gets or sets whether to pass <c>--strict-names</c> on create.</summary>
    [ObservableProperty]
    public partial bool CrStrictNames { get; set; }

    /// <summary>Gets or sets whether to pass <c>--deterministic</c> on create (<c>--file-time 0</c>).</summary>
    [ObservableProperty]
    public partial bool CrDeterministic { get; set; }

    /// <summary>Gets or sets the create symlink mode (<c>Follow</c>/<c>Skip</c>/<c>Reject</c>).</summary>
    [ObservableProperty]
    public partial string CrSymlinkMode { get; set; } = "Follow";

    /// <summary>Gets or sets the optional <c>--layout</c> sector-layout file path.</summary>
    [ObservableProperty]
    public partial string CrLayout { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional <c>--file-time</c> value.</summary>
    [ObservableProperty]
    public partial string CrFileTime { get; set; } = string.Empty;

    /// <summary>Gets or sets the create name policy (<c>Warn</c>/<c>Sanitize</c>/<c>Auto-rename</c>).</summary>
    [ObservableProperty]
    public partial string CrNamePolicy { get; set; } = "Warn";

    /// <summary>Gets the create name policies offered in the UI.</summary>
    internal IReadOnlyList<string> CreateNamePolicies { get; } = ["Warn", "Sanitize", "Auto-rename"];

    /// <summary>Gets the symlink policy choices offered in the UI.</summary>
    internal IReadOnlyList<string> SymlinkModes { get; } = ["Follow", "Skip", "Reject"];

    // Rewrite tab (+ wipe/trim helpers)
    /// <summary>Gets or sets the newline-separated image list for rewrite.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunRewriteCommand))]
    public partial string RwImages { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional rewrite <c>-o</c> output path.</summary>
    [ObservableProperty]
    public partial string RwOutput { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional rewrite <c>-d</c> work directory.</summary>
    [ObservableProperty]
    public partial string RwWorkDir { get; set; } = string.Empty;

    /// <summary>Gets or sets whether to pass <c>-D</c> (delete .old backup).</summary>
    [ObservableProperty]
    public partial bool RwDeleteOld { get; set; }

    /// <summary>Gets or sets whether to pass <c>-m</c> (disable media patch) for rewrite.</summary>
    [ObservableProperty]
    public partial bool RwDisableXbePatch { get; set; }

    /// <summary>Gets or sets whether to pass <c>--validate</c> for rewrite.</summary>
    [ObservableProperty]
    public partial bool RwValidate { get; set; }

    /// <summary>Gets or sets whether to pass <c>--validate-checksums</c> for rewrite.</summary>
    [ObservableProperty]
    public partial bool RwChecksums { get; set; }

    /// <summary>Gets or sets whether to pass <c>--validate-strict</c> for rewrite.</summary>
    [ObservableProperty]
    public partial bool RwStrict { get; set; }

    /// <summary>Gets or sets the optional <c>--validate-report</c> path for rewrite.</summary>
    [ObservableProperty]
    public partial string RwReport { get; set; } = string.Empty;

    /// <summary>Gets or sets whether to pass <c>--deterministic</c> for rewrite.</summary>
    [ObservableProperty]
    public partial bool RwDeterministic { get; set; }

    /// <summary>Gets or sets the wipe/trim source image path.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunWipeCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunTrimCommand))]
    public partial string WpImage { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional wipe/trim output path.</summary>
    [ObservableProperty]
    public partial string WpOutput { get; set; } = string.Empty;

    // Rebuild tab
    /// <summary>Gets or sets the newline-separated Redump component paths for rebuild.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunRebuildCommand))]
    public partial string RbParts { get; set; } = string.Empty;

    /// <summary>Gets or sets the rebuild output Redump ISO path.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunRebuildCommand))]
    public partial string RbOutput { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional rebuild <c>--security-sectors</c> file path.</summary>
    [ObservableProperty]
    public partial string RbSectors { get; set; } = string.Empty;

    // Compress tab
    /// <summary>Gets or sets the compress source image or directory.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCompressCommand))]
    public partial string CpSource { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional compress output path.</summary>
    [ObservableProperty]
    public partial string CpOutput { get; set; } = string.Empty;

    /// <summary>Gets or sets the compression container format ("CISO" or "CCI").</summary>
    [ObservableProperty]
    public partial string CpFormat { get; set; } = "CISO";

    /// <summary>Gets or sets the CISO/CCI compression level (0-9).</summary>
    [ObservableProperty]
    public partial int CpLevel { get; set; } = 9;

    /// <summary>Gets or sets the CISO version ("1" or "2").</summary>
    [ObservableProperty]
    public partial string CpVersion { get; set; } = "2";

    /// <summary>Gets or sets the optional <c>--ciso-split</c> value.</summary>
    [ObservableProperty]
    public partial string CpSplit { get; set; } = string.Empty;

    /// <summary>Gets or sets sector-compression workers for CISO/CCI (1..64).</summary>
    [ObservableProperty]
    public partial int CpJobs { get; set; } = 1;

    /// <summary>Gets or sets whether to pass <c>--deterministic</c> when compressing a directory.</summary>
    [ObservableProperty]
    public partial bool CpDeterministic { get; set; }

    /// <summary>Gets or sets the optional <c>--file-time</c> value for directory compression.</summary>
    [ObservableProperty]
    public partial string CpFileTime { get; set; } = string.Empty;

    // ZAR tab
    /// <summary>
    /// Gets or sets the ZAR source: an ISO/XISO/Redump image to pack into a
    /// <c>.zar</c>, or a <c>.zar</c> to convert back to ISO.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunZarCommand))]
    [NotifyPropertyChangedFor(nameof(ZaIsConvert))]
    [NotifyPropertyChangedFor(nameof(ZaActionLabel))]
    [NotifyPropertyChangedFor(nameof(ZaOutputLabel))]
    [NotifyPropertyChangedFor(nameof(ZaCanPickPolicy))]
    public partial string ZaSource { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional output path (auto-derived when empty).</summary>
    [ObservableProperty]
    public partial string ZaOutput { get; set; } = string.Empty;

    /// <summary>Gets or sets the selected overwrite policy label (<see cref="ZarPolicies"/>).</summary>
    [ObservableProperty]
    public partial string ZaPolicy { get; set; } = "Overwrite";

    /// <summary>
    /// Gets a value indicating whether the ZAR tab is converting a <c>.zar</c>
    /// back to ISO rather than packing an image into a <c>.zar</c>.
    /// </summary>
    public bool ZaIsConvert =>
        ZaSource.Trim().EndsWith(".zar", StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets the ZAR-tab primary action label for the current direction.</summary>
    public string ZaActionLabel => ZaIsConvert ? "Convert to ISO" : "Create ZAR";

    /// <summary>Gets the ZAR-tab output field label for the current direction.</summary>
    public string ZaOutputLabel => ZaIsConvert ? "Output ISO" : "Output .zar";

    /// <summary>Gets a value indicating whether the ZAR collision policy applies (pack only).</summary>
    public bool ZaCanPickPolicy => !ZaIsConvert;

    // Decompress tab
    /// <summary>Gets or sets the source CSO path for decompression.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunDecompressCommand))]
    public partial string DcCso { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional decompressed ISO output path.</summary>
    [ObservableProperty]
    public partial string DcOutput { get; set; } = string.Empty;

    // Validate tab (+ checksum group)
    /// <summary>Gets or sets the validate source ISO path.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunValidateCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunChecksumCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunFileHashesCommand))]
    public partial string VaSource { get; set; } = string.Empty;

    /// <summary>Gets or sets the validate output ISO path.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunValidateCommand))]
    public partial string VaOutput { get; set; } = string.Empty;

    /// <summary>Gets or sets whether validate passes <c>--validate-checksums</c>.</summary>
    [ObservableProperty]
    public partial bool VaChecksums { get; set; }

    /// <summary>Gets or sets whether validate passes <c>--validate-strict</c>.</summary>
    [ObservableProperty]
    public partial bool VaStrict { get; set; }

    /// <summary>Gets or sets the optional validate <c>--validate-report</c> path.</summary>
    [ObservableProperty]
    public partial string VaReport { get; set; } = string.Empty;

    /// <summary>Gets or sets the newline-separated image list for checksum (falls back to validate source).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunChecksumCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunFileHashesCommand))]
    public partial string CsImages { get; set; } = string.Empty;

    /// <summary>Gets or sets whether checksum passes <c>--silent</c>.</summary>
    [ObservableProperty]
    public partial bool CsSilent { get; set; }

    /// <summary>Gets or sets checksum hashing workers (1..64).</summary>
    [ObservableProperty]
    public partial int CsJobs { get; set; } = 1;

    /// <summary>Gets or sets the optional checksum <c>--report-json</c> path.</summary>
    [ObservableProperty]
    public partial string CsReport { get; set; } = string.Empty;

    /// <summary>Gets or sets the newline-separated image list for file-hashes (falls back to validate source).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunFileHashesCommand))]
    public partial string FhImages { get; set; } = string.Empty;

    /// <summary>Gets or sets the sidecar digest algorithm (<c>sha1</c>/<c>sha256</c>/<c>md5</c>).</summary>
    [ObservableProperty]
    public partial string FhAlgorithm { get; set; } = "sha1";

    /// <summary>Gets or sets the optional sidecar output path (<c>-o</c>).</summary>
    [ObservableProperty]
    public partial string FhOutput { get; set; } = string.Empty;

    /// <summary>Gets or sets whether file-hashes passes <c>--skip-existing</c>.</summary>
    [ObservableProperty]
    public partial bool FhSkipExisting { get; set; }

    /// <summary>Gets or sets whether file-hashes passes <c>--continue-on-error</c>.</summary>
    [ObservableProperty]
    public partial bool FhContinueOnError { get; set; }

    /// <summary>Gets or sets file-hashes hashing workers (1..64).</summary>
    [ObservableProperty]
    public partial int FhJobs { get; set; } = 1;

    /// <summary>Gets or sets the optional file-hashes <c>--report-json</c> path.</summary>
    [ObservableProperty]
    public partial string FhReport { get; set; } = string.Empty;

    /// <summary>Gets the file-hashes digest algorithms offered in the UI.</summary>
    internal IReadOnlyList<string> HashAlgorithms { get; } = ["sha1", "sha256", "md5"];

    // Batch tab
    /// <summary>Gets or sets the batch scan directory.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunBatchCommand))]
    public partial string BaDir { get; set; } = string.Empty;

    /// <summary>Gets or sets whether batch scans recursively.</summary>
    [ObservableProperty]
    public partial bool BaRecursive { get; set; }

    /// <summary>Gets or sets the selected batch mode (Extract, List, Tree, Rewrite, Audit).</summary>
    [ObservableProperty]
    public partial string BaMode { get; set; } = "Extract";

    /// <summary>Gets or sets the optional batch <c>-d</c> destination directory.</summary>
    [ObservableProperty]
    public partial string BaDest { get; set; } = string.Empty;

    /// <summary>Gets the batch mode names offered in the UI.</summary>
    internal IReadOnlyList<string> BatchModes { get; } = ["Extract", "List", "Tree", "Rewrite", "Audit"];

    /// <summary>Gets the CISO version choices offered in the UI.</summary>
    internal IReadOnlyList<string> CisoVersions { get; } = ["1", "2"];

    /// <summary>Gets the compression format choices offered in the UI.</summary>
    internal IReadOnlyList<string> CompressionFormats { get; } = ["CISO", "CCI"];

    /// <summary>Gets the ZAR output-exists policies offered in the UI.</summary>
    internal IReadOnlyList<string> ZarPolicies { get; } = ["Overwrite", "Skip", "Auto-rename"];

    // Split / Join tab
    /// <summary>Gets or sets the plain ISO image to split.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunSplitCommand))]
    public partial string SpImage { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional split size (<c>--size</c>: bytes, K/M/G, or <c>half</c>).</summary>
    [ObservableProperty]
    public partial string SpSize { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional split output base (<c>-o</c>).</summary>
    [ObservableProperty]
    public partial string SpOutput { get; set; } = string.Empty;

    /// <summary>Gets or sets the first split part (<c>*.1.iso</c>) to join.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunJoinCommand))]
    public partial string JpPart { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional join output ISO (<c>-o</c>).</summary>
    [ObservableProperty]
    public partial string JpOutput { get; set; } = string.Empty;

    // Copy-in tab
    /// <summary>Gets or sets the target XISO image for copy-in.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCopyInCommand))]
    public partial string CiImage { get; set; } = string.Empty;

    /// <summary>Gets or sets the host file or directory to copy into the image.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCopyInCommand))]
    public partial string CiHost { get; set; } = string.Empty;

    /// <summary>Gets or sets the image-internal destination path for copy-in.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCopyInCommand))]
    public partial string CiInternalPath { get; set; } = "/";

    /// <summary>Gets or sets whether copy-in passes <c>--no-backup</c>.</summary>
    [ObservableProperty]
    public partial bool CiNoBackup { get; set; }

    /// <summary>Gets or sets whether copy-in passes <c>--allow-grow</c>.</summary>
    [ObservableProperty]
    public partial bool CiAllowGrow { get; set; }

    /// <summary>Gets or sets whether copy-in validates without writing (<c>--dry-run</c>).</summary>
    [ObservableProperty]
    public partial bool CiDryRun { get; set; }

    /// <summary>Gets or sets the copy-in name policy (<c>Warn</c>/<c>Sanitize</c>/<c>Auto-rename</c>).</summary>
    [ObservableProperty]
    public partial string CiNamePolicy { get; set; } = "Warn";

    /// <summary>Gets or sets the copy-in symlink policy (<c>Follow</c>/<c>Skip</c>/<c>Reject</c>).</summary>
    [ObservableProperty]
    public partial string CiSymlinkMode { get; set; } = "Follow";

    /// <summary>Gets or sets whether copy-in passes <c>--strict-names</c>.</summary>
    [ObservableProperty]
    public partial bool CiStrictNames { get; set; }

    // Verify hashes / DAT tab
    /// <summary>Gets or sets the verify-hashes mode (<c>Single</c> or <c>Batch</c>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VhIsSingle))]
    [NotifyPropertyChangedFor(nameof(VhIsBatch))]
    [NotifyCanExecuteChangedFor(nameof(RunVerifyHashesCommand))]
    public partial string VhMode { get; set; } = "Single";

    /// <summary>Gets a value indicating whether verify-hashes is in single-image mode.</summary>
    public bool VhIsSingle => !string.Equals(VhMode, "Batch", StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets a value indicating whether verify-hashes is in batch-directory mode.</summary>
    public bool VhIsBatch => !VhIsSingle;

    /// <summary>Gets the verify-hashes modes offered in the UI.</summary>
    internal IReadOnlyList<string> VerifyHashModes { get; } = ["Single", "Batch"];

    /// <summary>Gets or sets the image for single-image verify-hashes.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunVerifyHashesCommand))]
    public partial string VhImage { get; set; } = string.Empty;

    /// <summary>Gets or sets the hash sidecar for single-image verify-hashes.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunVerifyHashesCommand))]
    public partial string VhHashFile { get; set; } = string.Empty;

    /// <summary>Gets or sets whether verify-hashes ignores extra image files (<c>--ignore-extra</c>).</summary>
    [ObservableProperty]
    public partial bool VhIgnoreExtra { get; set; }

    /// <summary>Gets or sets the directory for batch verify-hashes.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunVerifyHashesCommand))]
    public partial string VhBatchDir { get; set; } = string.Empty;

    /// <summary>Gets or sets whether batch verify-hashes scans recursively.</summary>
    [ObservableProperty]
    public partial bool VhBatchRecursive { get; set; }

    /// <summary>Gets or sets the optional sidecar template (<c>--output-name</c>).</summary>
    [ObservableProperty]
    public partial string VhOutputName { get; set; } = string.Empty;

    /// <summary>Gets or sets whether batch verify-hashes skips images without sidecars.</summary>
    [ObservableProperty]
    public partial bool VhSkipExisting { get; set; }

    /// <summary>Gets or sets whether batch verify-hashes continues after errors.</summary>
    [ObservableProperty]
    public partial bool VhContinueOnError { get; set; }

    /// <summary>Gets or sets batch verify-hashes workers (1..64).</summary>
    [ObservableProperty]
    public partial int VhJobs { get; set; } = 1;

    /// <summary>Gets or sets the DAT file for verify-dat.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunVerifyDatCommand))]
    public partial string VdDat { get; set; } = string.Empty;

    /// <summary>Gets or sets the newline-separated images/directories for verify-dat.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunVerifyDatCommand))]
    public partial string VdImages { get; set; } = string.Empty;

    /// <summary>Gets or sets whether verify-dat scans directories recursively.</summary>
    [ObservableProperty]
    public partial bool VdRecursive { get; set; }

    /// <summary>Gets or sets whether verify-dat continues after per-image errors.</summary>
    [ObservableProperty]
    public partial bool VdContinueOnError { get; set; }

    /// <summary>Gets or sets verify-dat workers (1..64).</summary>
    [ObservableProperty]
    public partial int VdJobs { get; set; } = 1;

    // Disc info tab
    /// <summary>Gets or sets the disc image for disc-info.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunDiscInfoCommand))]
    public partial string DiSource { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional <c>--sectors</c> sidecar path.</summary>
    [ObservableProperty]
    public partial string DiSectors { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional <c>--dmi</c> sidecar path.</summary>
    [ObservableProperty]
    public partial string DiDmi { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional <c>--ss</c> sidecar path.</summary>
    [ObservableProperty]
    public partial string DiSs { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional <c>--skip-sectors</c> count (0 = unset).</summary>
    [ObservableProperty]
    public partial int DiSkipSectors { get; set; }

    /// <summary>Gets or sets whether disc-info prints JSON (<c>--json</c>).</summary>
    [ObservableProperty]
    public partial bool DiJson { get; set; }

    /// <summary>Gets or sets the optional sectors export path (<c>--export-sectors</c>).</summary>
    [ObservableProperty]
    public partial string DiExportSectors { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional SS export path (<c>--export-ss</c>).</summary>
    [ObservableProperty]
    public partial string DiExportSs { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional DMI export path (<c>--export-dmi</c>).</summary>
    [ObservableProperty]
    public partial string DiExportDmi { get; set; } = string.Empty;

    /// <summary>Gets or sets whether sidecar exports run in dry-run mode.</summary>
    [ObservableProperty]
    public partial bool DiDryRun { get; set; }

    /// <summary>Gets or sets whether sidecar exports skip backups (<c>--no-backup</c>).</summary>
    [ObservableProperty]
    public partial bool DiNoBackup { get; set; }

    // XEX / XBE info tab
    /// <summary>Gets or sets the source image or loose executable for XBE/XEX info.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunXbeInfoCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunXexInfoCommand))]
    public partial string XiSource { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional in-image executable path (empty for a loose file).</summary>
    [ObservableProperty]
    public partial string XiInternalPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the formatted XBE/XEX info result.</summary>
    [ObservableProperty]
    public partial string XiResultText { get; set; } = "No executable inspected yet.";

    /// <summary>
    /// Loads persisted settings and probes for the CLI at startup.
    /// </summary>
    internal async Task InitializeAsync()
    {
        try
        {
            GuiSettings settings = GuiSettings.Load();
            CliPath = settings.CliPath;
            OverwriteExisting = settings.OverwriteByDefault;
            await DetectCliAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GUI InitializeAsync failed");
            AppendLog($"[GUI] Initialization failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task DetectCliAsync()
    {
        try
        {
            string? resolved = CliLocator.Resolve(string.IsNullOrWhiteSpace(CliPath) ? null : CliPath);
            if (resolved is null)
            {
                CliStatus =
                    $"XISOSharp CLI ({CliLocator.CliFileName}) not found — set the CLI path on the Settings tab.";
                AppendLog($"[GUI] XISOSharp CLI ({CliLocator.CliFileName}) not found (override, app folder, or PATH).");
                Log.ForContext(BugReportSink.NoBugReportProperty, true)
                    .Warning("CLI {CliFile} not found (override, app folder, or PATH)", CliLocator.CliFileName);
                return;
            }

            CliPath = resolved;
            AppendLog($"[GUI] Using CLI: {resolved}");
            string? banner =
                await CliLocator.ProbeVersionAsync(resolved, CancellationToken.None).ConfigureAwait(false);
            if (banner is null)
            {
                SetOnUi(() => CliStatus = $"Found but -v failed: {resolved}");
                AppendLog("[GUI] CLI -v probe failed.");
                Log.ForContext(BugReportSink.NoBugReportProperty, true)
                    .Warning("CLI -v probe failed for {Cli}", resolved);
                return;
            }

            // Probe with -v for validation; display the product label read from
            // the CLI binary's version metadata for stable, branded status text.
            string label = CliLocator.ProductLabel(resolved);
            SetOnUi(() => CliStatus = $"Ready — {label}");
            AppendLog($"[GUI] {label} ready.");
            Log.Information("CLI ready: {Cli} ({Label})", resolved, label);
            Log.Debug("CLI -v banner: {Banner}", banner);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "DetectCliAsync failed");
            // After the ConfigureAwait(false) probe above this catch can resume
            // on a pool thread, so the bound property must go through SetOnUi.
            SetOnUi(() => CliStatus = $"CLI detection failed: {ex.Message}");
            AppendLog($"[GUI] CLI detection failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private void SaveSettings()
    {
        try
        {
            new GuiSettings { CliPath = CliPath, OverwriteByDefault = OverwriteExisting }.Save();
            AppendLog("[GUI] Settings saved.");
            Log.Information("GUI settings saved");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "SaveSettings failed");
            AppendLog($"[GUI] Settings save failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ClearLog()
    {
        _logLines.Clear();
        LogText = string.Empty;
    }

    /// <summary>Logs a GUI-originated message (e.g. drag-and-drop routing).</summary>
    internal void LogMessage(string line) => AppendLog(line);

    [RelayCommand(CanExecute = nameof(CanCancelRun))]
    private void CancelRun()
    {
        CancellationTokenSource? snapshot;
        lock (_runningCtsLock)
        {
            snapshot = _runningCts;
        }

        try
        {
            snapshot?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Run already finished — nothing to cancel.
        }
    }

    private bool CanCancelRun() => IsRunning;

    private bool CanRunExtract() => !IsRunning && !string.IsNullOrWhiteSpace(ExImage);

    private bool CanRunList() => !IsRunning && !string.IsNullOrWhiteSpace(ExImage);

    private bool CanRunTree() => !IsRunning && !string.IsNullOrWhiteSpace(ExImage);

    private bool CanRunInfo() => !IsRunning && !string.IsNullOrWhiteSpace(ExImage);

    private bool CanRunUnpack() => !IsRunning && !string.IsNullOrWhiteSpace(ExImage);

    private bool CanRunCopyOut() =>
        !IsRunning && !string.IsNullOrWhiteSpace(ExImage)
                   && !string.IsNullOrWhiteSpace(ExCopyPath) && !string.IsNullOrWhiteSpace(ExCopyDest);

    private bool CanRunCreate() => !IsRunning && !string.IsNullOrWhiteSpace(CrSource);

    private bool CanRunRewrite() => !IsRunning && !string.IsNullOrWhiteSpace(RwImages);

    private bool CanRunWipe() => !IsRunning && !string.IsNullOrWhiteSpace(WpImage);

    private bool CanRunTrim() => !IsRunning && !string.IsNullOrWhiteSpace(WpImage);

    private bool CanRunRebuild() =>
        !IsRunning && !string.IsNullOrWhiteSpace(RbParts) && !string.IsNullOrWhiteSpace(RbOutput);

    private bool CanRunCompress() => !IsRunning && !string.IsNullOrWhiteSpace(CpSource);

    private bool CanRunZar() => !IsRunning && !string.IsNullOrWhiteSpace(ZaSource);

    private bool CanRunDecompress() => !IsRunning && !string.IsNullOrWhiteSpace(DcCso);

    private bool CanRunValidate() =>
        !IsRunning && !string.IsNullOrWhiteSpace(VaSource) && !string.IsNullOrWhiteSpace(VaOutput);

    private bool CanRunChecksum() =>
        !IsRunning && (!string.IsNullOrWhiteSpace(CsImages) || !string.IsNullOrWhiteSpace(VaSource));

    private bool CanRunFileHashes() =>
        !IsRunning && (!string.IsNullOrWhiteSpace(FhImages) || !string.IsNullOrWhiteSpace(VaSource));

    private bool CanRunBatch() => !IsRunning && !string.IsNullOrWhiteSpace(BaDir);

    private bool CanRunXbox() => !IsRunning && !string.IsNullOrWhiteSpace(XbSource);

    private bool CanRunXboxPreview() =>
        !IsRunning && !string.IsNullOrWhiteSpace(XbSource) && !string.IsNullOrWhiteSpace(XbAssetPath);

    private bool CanRunXboxDecompress() => CanRunXbox() && XbCanDecompress;

    private bool CanRunSplit() => !IsRunning && !string.IsNullOrWhiteSpace(SpImage);

    private bool CanRunJoin() => !IsRunning && !string.IsNullOrWhiteSpace(JpPart);

    private bool CanRunCopyIn() =>
        !IsRunning && !string.IsNullOrWhiteSpace(CiImage) && !string.IsNullOrWhiteSpace(CiHost)
                   && !string.IsNullOrWhiteSpace(CiInternalPath);

    private bool CanRunVerifyHashes() =>
        !IsRunning && (VhIsSingle
            ? !string.IsNullOrWhiteSpace(VhImage) && !string.IsNullOrWhiteSpace(VhHashFile)
            : !string.IsNullOrWhiteSpace(VhBatchDir));

    private bool CanRunVerifyDat() =>
        !IsRunning && !string.IsNullOrWhiteSpace(VdDat) && !string.IsNullOrWhiteSpace(VdImages);

    private bool CanRunDiscInfo() => !IsRunning && !string.IsNullOrWhiteSpace(DiSource);

    private bool CanRunXbeInfo() => !IsRunning && !string.IsNullOrWhiteSpace(XiSource);

    private bool CanRunXexInfo() => !IsRunning && !string.IsNullOrWhiteSpace(XiSource);

    [RelayCommand(CanExecute = nameof(CanRunExtract))]
    private Task RunExtractAsync() =>
        GuardedAsync(() => RunSingleImageAsync("extract", ExImage,
            CliCommands.Extract(RequireOne(ExImage, "image"), NullIfEmpty(ExDest), OverwriteExisting,
                ExJobs, ExSkipExisting, ExContinueOnError, ExtractNamePolicyArgument(ExNamePolicy))));

    [RelayCommand(CanExecute = nameof(CanRunList))]
    private Task RunListAsync() =>
        GuardedAsync(() => RunSingleImageAsync("list", ExImage,
            CliCommands.List(RequireOne(ExImage, "image"))));

    [RelayCommand(CanExecute = nameof(CanRunTree))]
    private Task RunTreeAsync() =>
        GuardedAsync(() => RunSingleImageAsync("tree", ExImage,
            CliCommands.Tree(RequireOne(ExImage, "image"))));

    [RelayCommand(CanExecute = nameof(CanRunInfo))]
    private Task RunInfoAsync() =>
        GuardedAsync(() => RunSingleImageAsync("info", ExImage,
            CliCommands.Info(RequireValue(ExImage, "image"), NullIfEmpty(ExInfoPath))));

    [RelayCommand(CanExecute = nameof(CanRunUnpack))]
    private Task RunUnpackAsync() =>
        GuardedAsync(() => RunSingleImageAsync("unpack", ExImage,
            CliCommands.Unpack(RequireValue(ExImage, "image"), NullIfEmpty(ExDest), ExJobs,
                ExSkipExisting, ExContinueOnError, ExtractNamePolicyArgument(ExNamePolicy))));

    [RelayCommand(CanExecute = nameof(CanRunCopyOut))]
    private Task RunCopyOutAsync() =>
        GuardedAsync(() => RunJobAsync("copy-out",
            CliCommands.CopyOut(RequireValue(ExImage, "image"), RequireValue(ExCopyPath, "in-image path"),
                RequireValue(ExCopyDest, "destination"))));

    [RelayCommand(CanExecute = nameof(CanRunCreate))]
    private Task RunCreateAsync() =>
        GuardedAsync(() =>
        {
            string source = RequireValue(CrSource, "source directory");
            List<string> excludes = SplitLines(CrExcludes);
            string? fileTime = NullIfEmpty(CrFileTime);
            ValidateDeterministicAndFileTime(CrDeterministic, fileTime, "create");
            string? namePolicy = CreateNamePolicyArgument(CrNamePolicy);
            if (CrStrictNames && namePolicy is not null)
            {
                throw new InvalidOperationException(
                    "Strict names cannot be combined with the sanitize or auto-rename name policy.");
            }

            string? name = NullIfEmpty(CrName);
            string? layout = NullIfEmpty(CrLayout);
            string? symlinkMode = SymlinkModeArgument(CrSymlinkMode);
            string[] args = CliCommands.Create(source, name, excludes, CrSkipSystemUpdate,
                CrDisableXbePatch, OverwriteExisting, CrStrictNames, CrDeterministic, symlinkMode, layout,
                fileTime, namePolicy);
            return RunJobAsync("create", args,
                inProcess: new CreateJob(source, name, excludes, CrSkipSystemUpdate, CrDisableXbePatch,
                    CrStrictNames, CrDeterministic, CrSymlinkMode, layout, fileTime, CrNamePolicy));
        });

    [RelayCommand(CanExecute = nameof(CanRunRewrite))]
    private Task RunRewriteAsync() =>
        GuardedAsync(() =>
        {
            List<string> images = RequireLines(RwImages, "image");
            string? output = NullIfEmpty(RwOutput);
            string? workDir = NullIfEmpty(RwWorkDir);
            string? report = NullIfEmpty(RwReport);
            ThrowIfRewriteCollision(output, images);
            string[] args = CliCommands.Rewrite(images, output, workDir,
                RwDeleteOld, RwDisableXbePatch, RwValidate, RwChecksums, RwStrict, report,
                OverwriteExisting, RwDeterministic);
            return RunJobAsync("rewrite", args,
                inProcess: new RewriteJob(images, output, workDir, RwDeleteOld, RwDisableXbePatch,
                    RwValidate, RwChecksums, RwStrict, report, OverwriteExisting, RwDeterministic));
        });

    [RelayCommand(CanExecute = nameof(CanRunWipe))]
    private Task RunWipeAsync() =>
        GuardedAsync(() =>
        {
            string image = RequireValue(WpImage, "image");
            ThrowIfSameOutput(NullIfEmpty(WpOutput), [image], "Wipe output");
            return RunJobAsync("wipe",
                CliCommands.Wipe(image, NullIfEmpty(WpOutput), OverwriteExisting));
        });

    [RelayCommand(CanExecute = nameof(CanRunTrim))]
    private Task RunTrimAsync() =>
        GuardedAsync(() =>
        {
            string image = RequireValue(WpImage, "image");
            ThrowIfSameOutput(NullIfEmpty(WpOutput), [image], "Trim output");
            return RunJobAsync("trim",
                CliCommands.Trim(image, NullIfEmpty(WpOutput), OverwriteExisting));
        });

    [RelayCommand(CanExecute = nameof(CanRunRebuild))]
    private Task RunRebuildAsync() =>
        GuardedAsync(() =>
        {
            List<string> parts = RequireLines(RbParts, "component");
            string output = RequireValue(RbOutput, "output Redump ISO");
            string? securitySectors = NullIfEmpty(RbSectors);
            ThrowIfSameOutput(output, securitySectors is null ? parts : [.. parts, securitySectors],
                "Rebuild output");
            return RunJobAsync("rebuild",
                CliCommands.Rebuild(parts, output, securitySectors, OverwriteExisting),
                inProcess: new RebuildJob(parts, output, securitySectors, OverwriteExisting));
        });

    [RelayCommand(CanExecute = nameof(CanRunCompress))]
    private Task RunCompressAsync() =>
        GuardedAsync(() =>
        {
            string source = RequireValue(CpSource, "source directory or image");
            bool cci = string.Equals(CpFormat, "CCI", StringComparison.OrdinalIgnoreCase);
            string? fileTime = NullIfEmpty(CpFileTime);
            ValidateDeterministicAndFileTime(CpDeterministic, fileTime, "compress");
            ThrowIfCompressCollision(source, NullIfEmpty(CpOutput), NullIfEmpty(CpSplit), cci);
            int level = Math.Clamp(CpLevel, 0, cci ? 12 : 9);
            int version = string.Equals(CpVersion, "1", StringComparison.Ordinal) ? 1 : 2;
            return RunJobAsync("compress", CliCommands.Compress(source, NullIfEmpty(CpOutput),
                level, version, NullIfEmpty(CpSplit), OverwriteExisting, cci ? "cci" : "cso", CpJobs,
                CpDeterministic, fileTime),
                inProcess: new CompressJob(source, NullIfEmpty(CpOutput), cci, level, (byte)version,
                    NullIfEmpty(CpSplit), OverwriteExisting, CpJobs > 1 ? CpJobs : 1, CpDeterministic,
                    fileTime));
        });

    [RelayCommand(CanExecute = nameof(CanRunZar))]
    private Task RunZarAsync() =>
        GuardedAsync(() =>
        {
            string source = RequireValue(ZaSource, "source image");
            string? output = NullIfEmpty(ZaOutput);

            if (ZaIsConvert)
            {
                output ??= Path.ChangeExtension(source, ".iso");
                if (Path.GetExtension(output).Equals(".zar", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        "A .zar source converts to a plain ISO; choose an .iso output.");
                }

                ThrowIfSameOutput(output, [source], "ISO output");
                return RunJobAsync("convert", CliCommands.Convert(source, output, OverwriteExisting),
                    inProcess: new ConvertJob(source, output, OverwriteExisting));
            }

            if (output is not null)
            {
                ThrowIfSameOutput(output, [source], "ZAR output");
            }

            string policy = ZaPolicy switch
            {
                "Skip" => "skip",
                "Auto-rename" => "auto-rename",
                _ => "overwrite",
            };
            return RunJobAsync("zar", CliCommands.Zar(source, output, policy),
                inProcess: new ZarJob(source, output, policy));
        });

    [RelayCommand(CanExecute = nameof(CanRunDecompress))]
    private Task RunDecompressAsync() =>
        GuardedAsync(() =>
        {
            string cso = RequireValue(DcCso, "CSO file");
            string? output = NullIfEmpty(DcOutput);
            ThrowIfDecompressCollision(cso, output);
            return RunJobAsync("decompress",
                CliCommands.Decompress(cso, output, OverwriteExisting),
                inProcess: new DecompressJob(cso, output, OverwriteExisting));
        });

    [RelayCommand(CanExecute = nameof(CanRunValidate))]
    private Task RunValidateAsync() =>
        GuardedAsync(() =>
        {
            string source = RequireValue(VaSource, "source ISO");
            string output = RequireValue(VaOutput, "output ISO");
            return RunJobAsync("validate", CliCommands.Validate(source, output, VaChecksums, NullIfEmpty(VaReport),
                VaStrict));
        });

    [RelayCommand(CanExecute = nameof(CanRunChecksum))]
    private Task RunChecksumAsync() =>
        GuardedAsync(() =>
        {
            List<string> images = RequireLines(string.IsNullOrWhiteSpace(CsImages) ? VaSource : CsImages, "image");
            return RunJobAsync("checksum", CliCommands.Checksum(images, CsSilent, CsJobs, NullIfEmpty(CsReport)));
        });

    [RelayCommand(CanExecute = nameof(CanRunFileHashes))]
    private Task RunFileHashesAsync() =>
        GuardedAsync(() =>
        {
            List<string> images = RequireLines(string.IsNullOrWhiteSpace(FhImages) ? VaSource : FhImages, "image");
            return RunJobAsync("file-hashes", CliCommands.FileHashes(images, FhAlgorithm, NullIfEmpty(FhOutput),
                FhSkipExisting, FhContinueOnError, FhJobs, NullIfEmpty(FhReport)));
        });

    [RelayCommand(CanExecute = nameof(CanRunBatch))]
    private Task RunBatchAsync() =>
        GuardedAsync(() =>
        {
            string dir = RequireValue(BaDir, "batch directory");
            string modeFlag = BaMode switch
            {
                "List" => "-l",
                "Tree" => "-t",
                "Rewrite" => "-r",
                "Audit" => "-V",
                _ => "-x",
            };
            return RunJobAsync("batch",
                CliCommands.Batch(dir, BaRecursive, modeFlag, NullIfEmpty(BaDest), OverwriteExisting));
        });

    [RelayCommand(CanExecute = nameof(CanRunSplit))]
    private Task RunSplitAsync() =>
        GuardedAsync(() =>
        {
            string image = RequireValue(SpImage, "plain ISO image");
            string? outputBase = NullIfEmpty(SpOutput);
            string? size = NullIfEmpty(SpSize);
            return RunJobAsync("split",
                CliCommands.Split(image, outputBase, size, OverwriteExisting),
                inProcess: new SplitJob(image, outputBase, size, OverwriteExisting));
        });

    [RelayCommand(CanExecute = nameof(CanRunJoin))]
    private Task RunJoinAsync() =>
        GuardedAsync(() =>
        {
            string firstPart = RequireValue(JpPart, "first split part (*.1.iso)");
            string? output = NullIfEmpty(JpOutput);
            return RunJobAsync("join",
                CliCommands.Join(firstPart, output, OverwriteExisting),
                inProcess: new JoinJob(firstPart, output, OverwriteExisting));
        });

    [RelayCommand(CanExecute = nameof(CanRunCopyIn))]
    private Task RunCopyInAsync() =>
        GuardedAsync(() =>
        {
            string image = RequireValue(CiImage, "ISO image");
            string host = RequireValue(CiHost, "host file or directory");
            string internalPath = RequireValue(CiInternalPath, "in-image path");
            string? namePolicy = CreateNamePolicyArgument(CiNamePolicy);
            if (CiStrictNames && namePolicy is not null)
            {
                throw new InvalidOperationException(
                    "Strict names cannot be combined with the sanitize or auto-rename name policy.");
            }

            try
            {
                if (XisoPaths.AreSamePath(image, host))
                {
                    throw new InvalidOperationException(
                        $"Host path is the same file as the image ({host}); choose another file or directory.");
                }
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Copy-in paths could not be verified ({ex.Message}); refusing to continue.", ex);
            }

            return RunJobAsync("copy-in", CliCommands.CopyIn(image, host, internalPath,
                CiNoBackup, CiAllowGrow, CiDryRun, namePolicy, SymlinkModeArgument(CiSymlinkMode), CiStrictNames));
        });

    [RelayCommand(CanExecute = nameof(CanRunVerifyHashes))]
    private Task RunVerifyHashesAsync() =>
        GuardedAsync(() =>
        {
            if (VhIsSingle)
            {
                string image = RequireValue(VhImage, "image");
                string hashFile = RequireValue(VhHashFile, "hash sidecar file");
                return RunJobAsync("verify-hashes",
                    CliCommands.VerifyHashesSingle(image, hashFile, VhIgnoreExtra));
            }

            string directory = RequireValue(VhBatchDir, "batch directory");
            return RunJobAsync("verify-hashes",
                CliCommands.VerifyHashesBatch(directory, VhBatchRecursive, NullIfEmpty(VhOutputName),
                    VhSkipExisting, VhContinueOnError, VhJobs));
        });

    [RelayCommand(CanExecute = nameof(CanRunVerifyDat))]
    private Task RunVerifyDatAsync() =>
        GuardedAsync(() =>
        {
            string dat = RequireValue(VdDat, "DAT file");
            List<string> images = RequireLines(VdImages, "image or directory");
            return RunJobAsync("verify-dat",
                CliCommands.VerifyDat(dat, images, VdRecursive, VdJobs, VdContinueOnError));
        });

    [RelayCommand(CanExecute = nameof(CanRunDiscInfo))]
    private Task RunDiscInfoAsync() =>
        GuardedAsync(() =>
        {
            string source = RequireValue(DiSource, "disc image");
            return RunJobAsync("disc-info", CliCommands.DiscInfo(source, NullIfEmpty(DiSectors),
                NullIfEmpty(DiDmi), NullIfEmpty(DiSs), DiSkipSectors > 0 ? DiSkipSectors : null, DiJson,
                NullIfEmpty(DiExportSectors), NullIfEmpty(DiExportSs), NullIfEmpty(DiExportDmi), DiDryRun,
                DiNoBackup, OverwriteExisting));
        });

    [RelayCommand(CanExecute = nameof(CanRunXbeInfo))]
    private Task RunXbeInfoAsync() =>
        GuardedAsync(async () =>
        {
            string source = RequireValue(XiSource, "image or executable");
            StringBuilder output = new();
            int exit = await RunJobAsync("xbe-info",
                CliCommands.XbeInfo(source, NullIfEmpty(XiInternalPath)), line => output.AppendLine(line))
                .ConfigureAwait(false);
            SetOnUi(() => XiResultText = exit == 0
                ? (output.Length == 0 ? "(no XBE output)" : output.ToString().TrimEnd())
                : $"xbe-info failed with exit code {exit}; see the log.");
        });

    [RelayCommand(CanExecute = nameof(CanRunXexInfo))]
    private Task RunXexInfoAsync() =>
        GuardedAsync(async () =>
        {
            string source = RequireValue(XiSource, "image or executable");
            StringBuilder output = new();
            int exit = await RunJobAsync("xex-info",
                CliCommands.XexInfo(source, NullIfEmpty(XiInternalPath)), line => output.AppendLine(line))
                .ConfigureAwait(false);
            SetOnUi(() => XiResultText = exit == 0
                ? (output.Length == 0 ? "(no XEX output)" : output.ToString().TrimEnd())
                : $"xex-info failed with exit code {exit}; see the log.");
        });

    [RelayCommand(CanExecute = nameof(CanRunXbox))]
    private Task RunXboxListAsync() =>
        GuardedAsync(() => RunJobAsync("xbox-list",
            CliCommands.List(RequireOne(XbSource, "Xbox 360 image or package"))));

    [RelayCommand(CanExecute = nameof(CanRunXbox))]
    private Task RunXboxTreeAsync() =>
        GuardedAsync(() => RunJobAsync("xbox-tree",
            CliCommands.Tree(RequireOne(XbSource, "Xbox 360 image or package"))));

    [RelayCommand(CanExecute = nameof(CanRunXbox))]
    private Task RunXboxExtractAsync() =>
        GuardedAsync(() => RunJobAsync("xbox-extract",
            CliCommands.Extract(RequireOne(XbSource, "Xbox 360 image or package"),
                NullIfEmpty(XbDest), OverwriteExisting, XbJobs)));

    [RelayCommand(CanExecute = nameof(CanRunXbox))]
    private Task RunXboxUnpackAsync() =>
        GuardedAsync(() => RunJobAsync("xbox-unpack",
            CliCommands.Unpack(RequireValue(XbSource, "Xbox 360 image or package"),
                NullIfEmpty(XbDest), XbJobs)));

    [RelayCommand(CanExecute = nameof(CanRunXbox))]
    private Task RunXboxAuditAsync() =>
        GuardedAsync(() => RunJobAsync("xbox-audit",
            CliCommands.Audit(RequireValue(XbSource, "Xbox 360 image or package"))));

    [RelayCommand(CanExecute = nameof(CanRunXbox))]
    private Task RunXboxTitleAsync() =>
        GuardedAsync(async () =>
        {
            string source = RequireValue(XbSource, "Xbox 360 image or package");
            StringBuilder json = new();
            int exit = await RunJobAsync("title-info", CliCommands.TitleInfo(source, json: true),
                line => json.AppendLine(line)).ConfigureAwait(false);
            string summary = exit == 0
                ? FormatTitleInfo(json.ToString())
                : $"title-info failed with exit code {exit}; see the log.";
            SetOnUi(() => XbTitleInfo = summary);

            if (exit == 0)
            {
                string? assetPath = TryGetTitleAssetPath(json.ToString());
                if (!string.IsNullOrWhiteSpace(assetPath))
                {
                    SetOnUi(() => XbAssetPath = assetPath);
                }
            }
        });

    [RelayCommand(CanExecute = nameof(CanRunXboxDecompress))]
    private Task RunXboxDecompressAsync() =>
        GuardedAsync(() =>
        {
            string source = RequireValue(XbSource, "compressed image");
            if (!XbCanDecompress)
            {
                throw new InvalidOperationException(
                    "Decompress is available for .cso/.cci sources; use Extract/Unpack for GOD and STFS packages.");
            }

            return RunJobAsync("xbox-decompress",
                CliCommands.Decompress(source, null, OverwriteExisting),
                inProcess: new DecompressJob(source, null, OverwriteExisting));
        });

    [RelayCommand(CanExecute = nameof(CanRunXboxPreview))]
    private Task LoadXbePreviewAsync() =>
        GuardedAsync(async () =>
        {
            string source = RequireValue(XbSource, "Xbox 360 image");
            string internalPath = RequireValue(XbAssetPath, "XBE path");
            string kind = XbAssetKind.Trim().ToLowerInvariant();
            if (kind is not ("logo" or "title" or "save"))
            {
                throw new InvalidOperationException($"Unknown XBE asset kind '{XbAssetKind}'.");
            }

            string temp = Path.Combine(Path.GetTempPath(), $"xiso_preview_{Guid.NewGuid():N}.png");
            try
            {
                bool isXex = internalPath.EndsWith(".xex", StringComparison.OrdinalIgnoreCase);
                int exit = await RunJobAsync(isXex ? "xex-image" : "xbe-image",
                    isXex
                        ? CliCommands.XexImage(source, internalPath, temp)
                        : CliCommands.XbeImage(source, internalPath, kind, temp)).ConfigureAwait(false);
                if (exit != 0 || !File.Exists(temp))
                {
                    SetOnUi(() =>
                    {
                        XbPreviewImage?.Dispose();
                        XbPreviewImage = null;
                        XbPreviewStatus =
                            $"No {XbAssetKind.ToLowerInvariant()} preview: " +
                            "the asset is missing or not decodable (see the log).";
                    });
                    return;
                }

                byte[] bytes = await File.ReadAllBytesAsync(temp).ConfigureAwait(false);
                MemoryStream stream = new(bytes, writable: false);
                Bitmap bitmap;
                try
                {
                    bitmap = new Bitmap(stream);
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }

                SetOnUi(() =>
                {
                    XbPreviewImage?.Dispose();
                    _previewStream?.Dispose();
                    _previewStream = stream;
                    XbPreviewImage = bitmap;
                    XbPreviewStatus = $"{XbAssetKind} asset {bitmap.PixelSize.Width}x{bitmap.PixelSize.Height}";
                });
            }
            finally
            {
                try
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                catch
                {
                    // Best effort temp cleanup.
                }
            }
        });

    /// <summary>
    /// Formats <c>title-info --json</c> into the compact panel text. Returns the
    /// raw payload when it cannot be parsed, so the user still sees the CLI
    /// output instead of an empty panel.
    /// </summary>
    internal static string FormatTitleInfo(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "(no title metadata)";
        }

        string text = json.Trim();
        int start = text.IndexOf('{', StringComparison.Ordinal);
        int end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return text;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(text[start..(end + 1)]);
            JsonElement root = document.RootElement;
            List<string> lines = [];
            AddTitleLine(lines, root, "kind", "Kind");
            AddTitleLine(lines, root, "titleName", "Title");
            AddTitleLine(lines, root, "titleIdHex", "Title ID");
            AddTitleLine(lines, root, "gameRegionName", "Region");
            AddTitleLine(lines, root, "discNumber", "Disc number");
            AddTitleLine(lines, root, "diskNumber", "Disc number");
            AddTitleLine(lines, root, "discCount", "Disc count");
            AddTitleLine(lines, root, "version", "Version");
            AddTitleLine(lines, root, "xbePath", "XBE");
            AddTitleLine(lines, root, "xexPath", "XEX");
            AddTitleLine(lines, root, "headerPath", "GOD header");
            AddTitleLine(lines, root, "packagePath", "Package");
            AddTitleLine(lines, root, "publisher", "Publisher");
            AddTitleLine(lines, root, "developer", "Developer");
            AddTitleLine(lines, root, "genre", "Genre");
            AddTitleLine(lines, root, "description", "Description");
            AddTitleLine(lines, root, "contentType", "Content type");
            AddTitleLine(lines, root, "hasThumbnail", "Thumbnail");
            return lines.Count == 0 ? text : string.Join(Environment.NewLine, lines);
        }
        catch (JsonException)
        {
            return text;
        }
    }

    /// <summary>Reads the executable path from a <c>title-info --json</c> payload.</summary>
    internal static string? TryGetTitleAssetPath(string json)
    {
        try
        {
            string text = json.Trim();
            int start = text.IndexOf('{', StringComparison.Ordinal);
            int end = text.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                return null;
            }

            using JsonDocument document = JsonDocument.Parse(text[start..(end + 1)]);
            return GetString(document.RootElement, "xbePath") ?? GetString(document.RootElement, "xexPath");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AddTitleLine(List<string> lines, JsonElement root, string property, string label)
    {
        if (!root.TryGetProperty(property, out JsonElement value))
        {
            return;
        }

        string? text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => "yes",
            JsonValueKind.False => "no",
            _ => null,
        };
        if (!string.IsNullOrWhiteSpace(text))
        {
            // "discNumber" and "diskNumber" are aliases; keep one line.
            string line = $"{label}: {text}";
            if (!lines.Contains(line, StringComparer.Ordinal))
            {
                lines.Add(line);
            }
        }
    }

    private static string? GetString(JsonElement root, string property) =>
        root.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private async Task GuardedAsync(Func<Task> run)
    {
        try
        {
            await run().ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            Log.ForContext(BugReportSink.NoBugReportProperty, true)
                .Warning(ex, "GUI validation: {Message}", ex.Message);
            AppendLog($"[GUI] {ex.Message}");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GUI command failed");
            AppendLog($"[GUI] Error: {ex.Message}");
        }
    }

    /// <summary>
    /// Warn-before-run mirror of the CLI input==output guards (#15): refuses to
    /// start a job whose output would overwrite one of its inputs. Thrown before
    /// any CLI process spawns; <see cref="GuardedAsync"/> logs the message.
    /// Fail-closed like <c>CliOutputGuard</c>: an unverifiable comparison blocks
    /// the run instead of waving it through.
    /// </summary>
    private static void ThrowIfSameOutput(string? output, IEnumerable<string> inputs, string what)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(output))
            {
                return;
            }

            foreach (string input in inputs)
            {
                if (XisoPaths.AreSamePath(output, input))
                {
                    throw new InvalidOperationException(
                        $"{what} is the same file as the input ({input}); choose another output.");
                }
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"{what} could not be verified against its inputs ({ex.Message}); refusing to overwrite.", ex);
        }
    }

    /// <summary>
    /// Rewrite guard mirroring <c>CliOutputGuard.CheckRewriteOutput</c> per input:
    /// an <c>-o</c> pointing at any input or at the <c>.old</c> backup about to
    /// hold it is refused. A <c>null</c> output means in-place rewrite rules.
    /// </summary>
    private static void ThrowIfRewriteCollision(string? output, IReadOnlyList<string> images)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(output))
            {
                return;
            }

            string trimmed = output.Trim();
            foreach (string raw in images)
            {
                string input = raw.Trim();
                if (XisoPaths.AreSamePath(trimmed, input))
                {
                    throw new InvalidOperationException(
                        $"Rewrite output is the same file as the input ({input}); omit -o to rewrite in place.");
                }

                if (XisoPaths.AreSamePath(trimmed, input + ".old"))
                {
                    throw new InvalidOperationException(
                        $"Rewrite output would overwrite the {input}.old backup; choose another name.");
                }
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Rewrite output could not be verified ({ex.Message}); refusing to overwrite.", ex);
        }
    }

    /// <summary>
    /// Compress guard mirroring the CLI compress path: the (explicit or derived)
    /// base output must not equal the source, and when splitting the derived
    /// first-part probe (<c>.1.cso</c>/<c>.1.cci</c>) must not equal the source either.
    /// </summary>
    private static void ThrowIfCompressCollision(string source, string? output, string? splitBytes, bool cci)
    {
        try
        {
            string src = source.Trim();
            string outputBase;
            if (string.IsNullOrWhiteSpace(output))
            {
                bool isDir;
                try
                {
                    isDir = Directory.Exists(src);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException(
                        $"Could not verify compress output against {src} ({ex.Message}); refusing to overwrite.", ex);
                }

                try
                {
                    outputBase = cci
                        ? XisoCci.DeriveDefaultCciPath(src, isDir)
                        : CisoWriter.DeriveDefaultCsoPath(src, isDir);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"Could not verify compress output against {src} ({ex.Message}); refusing to overwrite.", ex);
                }
            }
            else
            {
                outputBase = output.Trim();
            }

            if (XisoPaths.AreSamePath(src, outputBase))
            {
                throw new InvalidOperationException(
                    $"Compress output is the same file as the input ({src}); choose another output.");
            }

            bool splitting = !string.IsNullOrWhiteSpace(splitBytes)
                             && !string.Equals(splitBytes.Trim(), "0", StringComparison.Ordinal);
            if (splitting)
            {
                string firstPart;
                try
                {
                    firstPart = Path.ChangeExtension(outputBase, cci ? "1.cci" : "1.cso");
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    throw new InvalidOperationException(
                        $"Could not verify compress split output {outputBase} ({ex.Message}); refusing to overwrite.",
                        ex);
                }

                if (XisoPaths.AreSamePath(src, firstPart))
                {
                    throw new InvalidOperationException(
                        $"Compress output part {firstPart} is the same file as the input ({src}); choose another output.");
                }
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Compress output could not be verified ({ex.Message}); refusing to overwrite.", ex);
        }
    }

    /// <summary>
    /// Decompress guard mirroring the CLI decompress path: the (explicit or
    /// derived) <c>.iso</c> output must not equal the source container (CISO or CCI).
    /// </summary>
    private static void ThrowIfDecompressCollision(string cso, string? output)
    {
        try
        {
            string src = cso.Trim();
            bool cci = Path.GetExtension(src).Equals(".cci", StringComparison.OrdinalIgnoreCase);
            if (!cci && XisoImageSource.TryDetect(src, out XisoImageSourceInfo? info) && info is not null)
            {
                cci = info.Format is XisoImageFormat.Cci or XisoImageFormat.SplitCci;
            }

            string probe;
            if (string.IsNullOrWhiteSpace(output))
            {
                try
                {
                    probe = cci
                        ? XisoCci.DeriveDefaultIsoPath(src)
                        : CisoReader.DeriveDefaultIsoPath(src);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"Could not verify decompress output against {src} ({ex.Message}); refusing to overwrite.", ex);
                }
            }
            else
            {
                probe = output.Trim();
            }

            if (XisoPaths.AreSamePath(src, probe))
            {
                throw new InvalidOperationException(
                    $"Decompress output is the same file as the input ({src}); choose another output.");
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Decompress output could not be verified ({ex.Message}); refusing to overwrite.", ex);
        }
    }

    private async Task RunSingleImageAsync(string title, string image, string[] args)
    {
        RequireOne(image, "image");
        await RunJobAsync(title, args).ConfigureAwait(false);
    }

    private async Task<int> RunJobAsync(string title, string[] args, Action<string>? onLine = null,
        InProcessJob? inProcess = null)
    {
        if (IsRunning)
        {
            return -1;
        }

        bool runInProcess = InProcessRunner.Supports(inProcess);
        string? cli = null;
        if (!runInProcess)
        {
            try
            {
                cli = CliLocator.Resolve(string.IsNullOrWhiteSpace(CliPath) ? null : CliPath);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "CLI resolve failed for job {Title}", title);
                AppendLog($"[GUI] CLI resolve failed: {ex.Message}");
                return -1;
            }

            if (cli is null)
            {
                Log.ForContext(BugReportSink.NoBugReportProperty, true)
                    .Warning("Run {Title} refused: CLI {CliFile} not found", title, CliLocator.CliFileName);
                AppendLog(
                    $"[GUI] XISOSharp CLI ({CliLocator.CliFileName}) not found — set the CLI path on the Settings tab.");
                return -1;
            }
        }

        IsRunning = true;
        LastExit = string.Empty;
        CancellationTokenSource cts = new();
        lock (_runningCtsLock)
        {
            _runningCts = cts;
        }

        int exit = -1;
        CancellationToken cancelToken = cts.Token;
        try
        {
            AppendLog($"$ XISOSharp {Quote(args)}");
            if (runInProcess)
            {
                Log.Information("Starting {Title} in-process: XISOSharp {Args}", title, Quote(args));
                AppendLog($"[GUI] Running {title} in-process.");
                try
                {
                    InProcessJob job = inProcess!;
                    exit = await Task.Run(() => InProcessRunner.Run(job, line =>
                    {
                        AppendLog(line);
                        onLine?.Invoke(line);
                    }, cancellationToken: cancelToken), cancelToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Log.Information("In-process run cancelled: {Title}", title);
                    AppendLog("[GUI] In-process run cancelled.");
                    exit = -1;
                }
            }
            else
            {
                Log.Information("Starting {Title}: XISOSharp {Args}", title, Quote(args));
                string cliPath = cli!;
                exit = await CliRunner.RunAsync(cliPath, args,
                        line =>
                        {
                            AppendLog(line);
                            onLine?.Invoke(line);
                        }, cancelToken)
                    .ConfigureAwait(false);
            }

            string exitText = $"Exit code: {exit}";
            SetOnUi(() => LastExit = exitText);
            AppendLog($"[GUI] {title} finished with exit code {exit}.");
            if (exit != 0)
            {
                Log.ForContext(BugReportSink.NoBugReportProperty, true)
                    .Warning("Job {Title} exited with code {Exit}", title, exit);
            }
            else
            {
                Log.Information("Job {Title} finished with exit code 0", title);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Job {Title} failed", title);
            AppendLog($"[GUI] {title} failed: {ex.Message}");
        }
        finally
        {
            lock (_runningCtsLock)
            {
                if (ReferenceEquals(_runningCts, cts))
                {
                    _runningCts = null;
                }
            }

            cts.Dispose();
            SetOnUi(() => IsRunning = false);
        }

        return exit;
    }

    private void AppendLog(string line)
    {
        try
        {
            Log.Information("{GuiLine}", line);
        }
        catch
        {
            // Serilog must never break UI logging.
        }

        SetOnUi(() => AppendLogCore(line));
    }

    /// <summary>
    /// Runs <paramref name="update"/> on the Avalonia UI thread. Observable
    /// properties must only change on the UI thread — several flows above
    /// hop to the pool with <c>ConfigureAwait(false)</c>, so every UI-bound
    /// set after an await goes through here.
    /// </summary>
    private static void SetOnUi(Action update)
    {
        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                update();
            }
            else
            {
                Dispatcher.UIThread.Post(update);
            }
        }
        catch
        {
            // Dispatcher gone (shutdown) — dropping a UI refresh is safe.
        }
    }

    private void AppendLogCore(string line)
    {
        foreach (string part in line.Split('\n'))
        {
            string text = part.Length > 0 && part[^1] == '\r' ? part[..^1] : part;
            _logLines.Enqueue(text);
        }

        while (_logLines.Count > MaxLogLines)
        {
            _logLines.Dequeue();
        }

        StringBuilder sb = new();
        foreach (string queued in _logLines)
        {
            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(queued);
        }

        LogText = sb.ToString();
    }

    private static string Quote(IReadOnlyList<string> args) => string.Join(" ", args.Select(QuoteOne));

    private static string QuoteOne(string arg)
    {
        if (arg.Length == 0)
        {
            return "\"\"";
        }

        bool needsQuotes = arg.Contains(' ', StringComparison.Ordinal) || arg.Contains('\t', StringComparison.Ordinal)
                                                                       || arg.Contains('"', StringComparison.Ordinal) ||
                                                                       arg.Contains('\n', StringComparison.Ordinal)
                                                                       || arg.Contains('\r', StringComparison.Ordinal);
        if (!needsQuotes)
        {
            return arg;
        }

        string escaped = arg.Replace("\\", @"\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    /// <summary>Maps an Extract-tab name policy label to the CLI argument, or null for the default reject policy.</summary>
    internal static string? ExtractNamePolicyArgument(string? policy) =>
        policy?.Trim().ToLowerInvariant() switch
        {
            null or "" or "reject" => null,
            "sanitize" => "sanitize",
            "skip" => "skip",
            _ => throw new InvalidOperationException($"Unknown extraction name policy '{policy}'."),
        };

    /// <summary>Maps a Create-tab name policy label to the CLI argument, or null for the default warn policy.</summary>
    internal static string? CreateNamePolicyArgument(string? policy) =>
        policy?.Trim().ToLowerInvariant() switch
        {
            null or "" or "warn" => null,
            "sanitize" => "sanitize",
            "auto-rename" => "auto-rename",
            _ => throw new InvalidOperationException($"Unknown create name policy '{policy}'."),
        };

    /// <summary>Maps a symlink mode label to the CLI argument, or null for the default follow policy.</summary>
    internal static string? SymlinkModeArgument(string? mode) =>
        mode?.Trim().ToLowerInvariant() switch
        {
            null or "" or "follow" => null,
            "skip" => "skip",
            "reject" => "reject",
            _ => throw new InvalidOperationException($"Unknown symlink mode '{mode}'."),
        };

    /// <summary>
    /// Rejects a deterministic request combined with a non-zero explicit
    /// FILETIME; <c>0</c> is the same timestamp and stays valid.
    /// </summary>
    internal static void ValidateDeterministicAndFileTime(bool deterministic, string? fileTime, string operation)
    {
        string? value = string.IsNullOrWhiteSpace(fileTime) ? null : fileTime.Trim();
        if (deterministic && value is not null && !string.Equals(value, "0", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{operation}: deterministic output conflicts with a non-zero file time; " +
                "clear the file-time field or uncheck deterministic.");
        }
    }

    private static List<string> RequireOne(string value, string what) => [RequireValue(value, what)];

    private static string RequireValue(string value, string what)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Select {what} first.");
        }

        return value.Trim();
    }

    private static List<string> RequireLines(string value, string what)
    {
        List<string> lines = SplitLines(value);
        if (lines.Count == 0)
        {
            throw new InvalidOperationException($"Select {what} first.");
        }

        return lines;
    }

    private static List<string> SplitLines(string value) =>
        value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
