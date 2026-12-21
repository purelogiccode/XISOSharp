using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Serilog;
using XISOSharp.Cli.Logging;
using XISOSharp.Logging;
using XISOSharp.Models;
using ZArchiveSharp;
using ZArchiveSharp.Pipeline;
using ZArchiveSharp.Zstd;
using GodHeader = StfsSharp.GodHeader;
using GodTitleInfo = StfsSharp.Models.GodTitleInfo;
using GodVolumeInfo = StfsSharp.Models.GodVolumeInfo;
using StfsEntry = StfsSharp.Models.StfsEntry;
using StfsPackage = StfsSharp.StfsPackage;
using StfsPackageInfo = StfsSharp.Models.StfsPackageInfo;
using StfsPackageKind = StfsSharp.Models.StfsPackageKind;
using StfsProgress = StfsSharp.Models.StfsProgress;
using StfsProgressKind = StfsSharp.Models.StfsProgressKind;
using StfsSharpExtractNamePolicy = StfsSharp.Models.ExtractNamePolicy;
using StfsTitleInfo = StfsSharp.Models.StfsTitleInfo;
using StfsValidationIssue = StfsSharp.Models.StfsValidationIssue;
using StfsValidationReport = StfsSharp.Models.StfsValidationReport;
using StfsHeader = StfsSharp.StfsHeader;

namespace XISOSharp.Cli;

/// <summary>
/// Command-line entry point for the XISOSharp CLI (extract-xiso-compatible).
/// Parses arguments and dispatches to <see cref="XisoReader"/> for extraction/listing/rewriting
/// or <see cref="XisoWriter"/> for image creation.
/// </summary>
internal static class Program
{
    /// <summary>Serializes parallel <c>--zar</c> batch summaries.</summary>
#if NET9_0_OR_GREATER
    private static readonly Lock LogLock = new();
#else
    private static readonly object LogLock = new();
#endif

    /// <summary>
    /// Cancellation source for the current invocation. Ctrl+C requests a
    /// cooperative stop; collection loops no longer start new images.
    /// </summary>
    private static CancellationTokenSource? _collectionCancellationSource;

    private static CancellationToken CollectionToken => _collectionCancellationSource?.Token ?? default;

    /// <summary>
    /// Parses a <c>--policy</c> value (<c>skip</c> / <c>overwrite</c> /
    /// <c>auto-rename</c>) into a <see cref="ZarCollisionPolicy"/>.
    /// </summary>
    private static bool TryParseCollisionPolicy(string text, out ZarCollisionPolicy? policy)
    {
        if (string.Equals(text, "skip", StringComparison.OrdinalIgnoreCase))
        {
            policy = ZarCollisionPolicy.Skip;
            return true;
        }

        if (string.Equals(text, "overwrite", StringComparison.OrdinalIgnoreCase))
        {
            policy = ZarCollisionPolicy.Overwrite;
            return true;
        }

        if (string.Equals(text, "auto-rename", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, "autorename", StringComparison.OrdinalIgnoreCase))
        {
            policy = ZarCollisionPolicy.AutoRename;
            return true;
        }

        policy = null;
        return false;
    }

    /// <summary>
    /// Parses a <c>--name-policy</c> value: <c>reject</c> (default),
    /// <c>sanitize</c> or <c>skip</c>.
    /// </summary>
    private static bool TryParseExtractNamePolicy(string text, out ExtractNamePolicy policy)
    {
        if (string.Equals(text, "reject", StringComparison.OrdinalIgnoreCase))
        {
            policy = ExtractNamePolicy.Reject;
            return true;
        }

        if (string.Equals(text, "sanitize", StringComparison.OrdinalIgnoreCase))
        {
            policy = ExtractNamePolicy.Sanitize;
            return true;
        }

        if (string.Equals(text, "skip", StringComparison.OrdinalIgnoreCase))
        {
            policy = ExtractNamePolicy.Skip;
            return true;
        }

        policy = ExtractNamePolicy.Reject;
        return false;
    }

    /// <summary>
    /// Parses a create/pack/copy-in <c>--name-policy</c> value: <c>warn</c>
    /// (default), <c>sanitize</c> or <c>auto-rename</c>.
    /// </summary>
    private static bool TryParseCreateNamePolicy(string text, out CreateNamePolicy policy)
    {
        if (string.Equals(text, "warn", StringComparison.OrdinalIgnoreCase))
        {
            policy = CreateNamePolicy.Warn;
            return true;
        }

        if (string.Equals(text, "sanitize", StringComparison.OrdinalIgnoreCase))
        {
            policy = CreateNamePolicy.Sanitize;
            return true;
        }

        if (string.Equals(text, "auto-rename", StringComparison.OrdinalIgnoreCase))
        {
            policy = CreateNamePolicy.AutoRename;
            return true;
        }

        policy = CreateNamePolicy.Warn;
        return false;
    }

    /// <summary>
    /// Parses <c>--charset</c>/<c>--name-charset</c>: <c>latin1</c> (default;
    /// aliases <c>latin-1</c>, <c>iso-8859-1</c>) or <c>cp1252</c> (aliases
    /// <c>windows-1252</c>, <c>win1252</c>, <c>1252</c>).
    /// </summary>
    private static bool TryParseNameCharset(string text, out XisoNameCharset charset)
    {
        if (text.Equals("latin1", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("latin-1", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("iso-8859-1", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("iso8859-1", StringComparison.OrdinalIgnoreCase))
        {
            charset = XisoNameCharset.Latin1;
            return true;
        }

        if (text.Equals("cp1252", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("cp-1252", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("windows-1252", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("win1252", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("1252", StringComparison.OrdinalIgnoreCase))
        {
            charset = XisoNameCharset.Cp1252;
            return true;
        }

        charset = XisoNameCharset.Latin1;
        return false;
    }

    /// <summary>Maps the CLI/library name policy onto the StfsSharp package policy.</summary>
    private static StfsSharpExtractNamePolicy MapStfsNamePolicy(ExtractNamePolicy policy) => policy switch
    {
        ExtractNamePolicy.Sanitize => StfsSharpExtractNamePolicy.Sanitize,
        ExtractNamePolicy.Skip => StfsSharpExtractNamePolicy.Skip,
        _ => StfsSharpExtractNamePolicy.Reject,
    };

    /// <summary>
    /// Parses a <c>--symlink-mode</c> value: <c>follow</c> (default),
    /// <c>skip</c> or <c>reject</c>.
    /// </summary>
    private static bool TryParseSymlinkMode(string text, out SymlinkMode mode)
    {
        if (string.Equals(text, "follow", StringComparison.OrdinalIgnoreCase))
        {
            mode = SymlinkMode.Follow;
            return true;
        }

        if (string.Equals(text, "skip", StringComparison.OrdinalIgnoreCase))
        {
            mode = SymlinkMode.Skip;
            return true;
        }

        if (string.Equals(text, "reject", StringComparison.OrdinalIgnoreCase))
        {
            mode = SymlinkMode.Reject;
            return true;
        }

        mode = SymlinkMode.Follow;
        return false;
    }

    /// <summary>
    /// Emits UTF-8 on stdout/stderr regardless of the host console code page so
    /// Latin-1 filenames render and pipe identically on every platform (and match
    /// xdvdfs's UTF-8 output). Best-effort: hosts that refuse the change keep the
    /// default encoding.
    /// </summary>
    private static void ConfigureConsoleEncoding()
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            // Redirected/no-console hosts that reject the code-page change.
        }
    }

    /// <summary>
    /// Entry point. Parses command-line flags and positional arguments,
    /// then invokes the appropriate XISO operation.
    /// Internal (not private) so the test suite can drive end-to-end CLI runs.
    /// </summary>
    /// <param name="args">Command-line arguments.</param>
    /// <returns>0 on success, 1 on error.</returns>
    internal static int Main(string[] args)
    {
        ConfigureConsoleEncoding();
        AppLogging.Configure("XISOSharp");
        // Machine-readable output (--json) owns stdout: route every human log to
        // stderr for the duration of the run (PlanToEnhance Phase 6).
        bool jsonRequested = Array.Exists(args, static a =>
            string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--progress-json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--report-json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--salvage-manifest", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--manifest", StringComparison.OrdinalIgnoreCase));
        bool priorRouteInfoToError = Logger.RouteInfoToError;
        if (jsonRequested) Logger.RouteInfoToError = true;
        // Launch ping for usage stats (fire-and-forget, opt out with
        // XISO_DISABLE_STATS=1; test hosts are skipped).
        ApplicationStats.RecordLaunch("xisosharp");
        // Daily GitHub update check (stderr notice + optional browser
        // redirect). Skipped for quiet/version runs, test hosts, offline
        // machines pay at most one short timeout per day — never fails the run.
        UpdateChecker.CheckForUpdates(args);
        // Launched by double-click (Explorer: no arguments on an interactive
        // console): keep the window open at the end so the usage text stays
        // readable instead of flashing away.
        bool pauseBeforeExit = args.Length == 0 && IsInteractiveConsoleLaunch();
        CancellationTokenSource cancellation = new();
        _collectionCancellationSource = cancellation;
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            // Keep the process alive so in-flight writers can clean up; the
            // collection loops observe the token and stop scheduling new work.
            eventArgs.Cancel = true;
            _collectionCancellationSource?.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            return MainInner(args);
        }
        catch (OperationCanceledException)
        {
            Logger.LogErr("Canceled\n");
            return 1;
        }
        catch (NotSupportedException ex)
        {
            // Expected user error (for example a .zar archive passed to a
            // sector-only verb): report it without a stack trace.
            Logger.LogErr($"Error: {ex.Message}\n");
            return 1;
        }
        catch (Exception ex)
        {
            try
            {
                Log.Fatal(ex, "Unhandled CLI exception");
            }
            catch
            {
                // Logging must never throw from the top-level handler.
            }

            Logger.LogErr($"Fatal error: {ex.Message}\n");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            _collectionCancellationSource = null;
            cancellation.Dispose();
            Logger.RouteInfoToError = priorRouteInfoToError;
            // X-003: deliver pending bug-report sends before the process exits;
            // a short-lived CLI would otherwise drop crash reports every time.
            try
            {
                BugReporter.Flush(TimeSpan.FromSeconds(2));
                ApplicationStats.Flush(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Reporting must never fail the CLI.
            }

            AppLogging.CloseAndFlush();

            if (pauseBeforeExit)
                PauseBeforeExit();
        }
    }

    /// <summary>
    /// Reports whether the process was launched interactively with no console
    /// redirection — the double-click-from-Explorer case. Never true under test
    /// hosts (which drive <see cref="Main"/> directly) or when I/O is piped.
    /// </summary>
    private static bool IsInteractiveConsoleLaunch()
    {
        try
        {
            if (!Environment.UserInteractive)
                return false;
            if (Console.IsInputRedirected || Console.IsOutputRedirected)
                return false;
            if (string.Equals(Environment.GetEnvironmentVariable("XISO_NO_PAUSE"), "1",
                    StringComparison.Ordinal))
            {
                return false;
            }

            string? entry = Assembly.GetEntryAssembly()?.GetName().Name;
            if (entry?.Contains("test", StringComparison.OrdinalIgnoreCase) == true)
                return false;
            if (AppDomain.CurrentDomain.FriendlyName.Contains("test", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Waits for a key press before exiting so a double-clicked console window
    /// stays readable. Never throws.
    /// </summary>
    private static void PauseBeforeExit()
    {
        try
        {
            Console.WriteLine();
            Console.WriteLine("Press any key to exit...");
            _ = Console.ReadKey(intercept: true);
        }
        catch
        {
            // No console to pause on — exit normally.
        }
    }

    private static int MainInner(string[] args)
    {
        if (args.Length < 1)
        {
            PrintUsage();
            return 1;
        }

        bool extract = true;
        bool rewrite = false;
        bool listMode = false;
        bool tree = false;
        bool info = false;
        bool lsMode = false;
        bool xexInfoMode = false;
        bool xbeInfoMode = false;
        bool repairMode = false;
        bool repairDryRun = false;
        bool salvageMode = false;
        string? repairOut = null;
        string? salvageManifestPath = null;
        bool unpackMode = false;
        bool hashMode = false;
        bool copyOut = false;
        bool copyIn = false;
        bool removeMode = false;
        bool moveMode = false;
        bool mkdirMode = false;
        bool setAttrsMode = false;
        bool mutationRecursive = false;
        bool copyInNoBackup = false;
        bool copyInGrow = false;
        bool auditMode = false;
        bool auditDeep = false;
        bool auditDeepSpecified = false;
        bool validateMode = false;
        bool checksumFlagMode = false;
        bool checksumSilent = false;
        bool silentFlag = false;
        string? hashAlgo = null;
        HashAlgorithmName petrifyHashAlgorithm = HashAlgorithmName.SHA1;
        bool petrifyHashSpecified = false;
        bool xSeen = false;
        bool deleteOld = false;
        bool preserveAttrs = false;
        bool assumeYes = false;
        bool assumeNo = false;
        string? path = null;
        string? outputName = null;
        List<(string Dir, string? Name)> createList = new();
        int isos = 0;
        int err = 0;

        CliValidationFlags validation = new();

        int? skipSectors = null;
        int? prependSectors = null;
        ulong? createFileTime = null;
        List<string> excludePatterns = new();
        string? batchDir = null;
        bool batchRecursive = false;
        bool skipExisting = false;
        bool continueOnError = false;
        bool namePolicySpecified = false;
        string? namePolicyText = null;
        ExtractNamePolicy namePolicy = ExtractNamePolicy.Reject;
        CreateNamePolicy createNamePolicy = CreateNamePolicy.Warn;
        XisoNameCharset nameCharset = XisoNameCharset.Latin1;
        bool nameCharsetSpecified = false;
        string? packInput = null;
        string? packName = null;
        string? packIsoFile = null;
        string? layoutFile = null;

        bool filetimeMode = false;
        bool setFiletimeMode = false;
        bool sectorLayoutMode = false;
        bool rangesMode = false;
        bool isOptimizedMode = false;
        bool deterministic = false;
        bool strictNames = false;
        bool jsonMode = false;
        bool progressJson = false;
        string? reportJsonPath = null;
        string? outputNameTemplate = null;
        SymlinkMode symlinkMode = SymlinkMode.Follow;
        bool symlinkModeSpecified = false;

        // XboxKit redump / archival modes
        bool videoMode = false;
        bool randomMode = false;
        bool seedMode = false;
        bool wipeMode = false;
        bool trimMode = false;
        bool petrifyMode = false;
        bool updateMode = false;
        bool zarMode = false;
        bool allMode = false;
        bool bestMode = false;
        bool compressAlias = false;
        int jobs = 1;
        int zarLevel = 6;
        ZarCollisionPolicy? zarPolicy = null;
        string? securitySectorsPath = null;

        int optind = 0;

        // CLI-002 order-independence for -v/-h: those return mid-parse and
        // cannot consult the parsed silentFlag/checksumFlagMode (Todo #32).
        // Scan the raw arguments so `--silent -v --checksum` is accepted in
        // any order instead of failing on the flags seen so far.
        bool silentRequestedAnywhere =
            Array.Exists(args, static a => string.Equals(a, "--silent", StringComparison.Ordinal));
        bool checksumRequestedAnywhere =
            Array.Exists(args, static a => string.Equals(a, "--checksum", StringComparison.Ordinal));
        bool jsonRequestedAnywhere =
            Array.Exists(args, static a => string.Equals(a, "--json", StringComparison.Ordinal));

        // Handle standalone verb commands early (don't start with '-')
        if (args.Length > 0 && string.Equals(args[0], "validate", StringComparison.OrdinalIgnoreCase))
        {
            validateMode = true;
            extract = false;
            optind = 1;
        }
        else if (args.Length > 0 && string.Equals(args[0], "rebuild", StringComparison.OrdinalIgnoreCase))
        {
            // Rebuild has its own positional+flag parsing (files may appear before -o), handle directly
            return RunRebuildMode(args, 1, null, null);
        }
        else if (args.Length > 0 && string.Equals(args[0], "build-image", StringComparison.OrdinalIgnoreCase))
        {
            return RunBuildImage(args, 1);
        }
        else if (args.Length > 0 && string.Equals(args[0], "image-spec", StringComparison.OrdinalIgnoreCase))
        {
            return RunImageSpec(args, 1);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "compress", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "cso", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "cci", StringComparison.OrdinalIgnoreCase)))
        {
            string defaultFormat = string.Equals(args[0], "cci", StringComparison.OrdinalIgnoreCase)
                ? "cci"
                : "cso";
            return RunCompressMode(args, 1, defaultFormat);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "decompress", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "uncso", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "decso", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "uncci", StringComparison.OrdinalIgnoreCase)))
        {
            return RunDecompressMode(args, 1);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "checksum", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "--checksum", StringComparison.OrdinalIgnoreCase)))
        {
            return RunChecksumMode(args, 1);
        }
        else if (args.Length > 0 && string.Equals(args[0], "split", StringComparison.OrdinalIgnoreCase))
        {
            return RunSplitMode(args, 1);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "join", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "joinsplit", StringComparison.OrdinalIgnoreCase)))
        {
            return RunJoinMode(args, 1);
        }
        else if (args.Length > 0 && string.Equals(args[0], "convert", StringComparison.OrdinalIgnoreCase))
        {
            return RunConvertMode(args, 1);
        }
        else if (args.Length > 0 && string.Equals(args[0], "hash", StringComparison.OrdinalIgnoreCase))
        {
            return RunImageHashMode(args, 1);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "verify-hashes", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "verify-hash", StringComparison.OrdinalIgnoreCase)))
        {
            return RunVerifyHashesMode(args, 1);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "verify-dat", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "verify-dats", StringComparison.OrdinalIgnoreCase)))
        {
            return RunVerifyDatMode(args, 1);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "file-hashes", StringComparison.OrdinalIgnoreCase) ||
                                     Array.Exists(args, static a =>
                                         string.Equals(a, "--file-hashes", StringComparison.OrdinalIgnoreCase))))
        {
            return RunFileHashesMode(args);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "title-info", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "title", StringComparison.OrdinalIgnoreCase)))
        {
            return RunTitleInfoMode(args, 1);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "xrd", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "--xrd", StringComparison.OrdinalIgnoreCase)))
        {
            return RunXrdMode(args);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "stfs-info", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "--stfs-info", StringComparison.OrdinalIgnoreCase)))
        {
            return RunStfsInfoMode(args, 1);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "god-info", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "--god-info", StringComparison.OrdinalIgnoreCase)))
        {
            return RunGodInfoMode(args, 1);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "disc-info", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "--disc-info", StringComparison.OrdinalIgnoreCase)))
        {
            return RunDiscInfoMode(args, 1);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "iso9660-info", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "--iso9660-info", StringComparison.OrdinalIgnoreCase)))
        {
            return RunIso9660InfoMode(args, 1);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "dmi-info", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "--dmi-info", StringComparison.OrdinalIgnoreCase)))
        {
            return RunDmiInfoMode(args, 1);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "ss-info", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "--ss-info", StringComparison.OrdinalIgnoreCase)))
        {
            return RunSsInfoMode(args, 1);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "clean-ss", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "--clean-ss", StringComparison.OrdinalIgnoreCase)))
        {
            return RunSsTransformMode(args, 1, SsTransformKind.Clean);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "repair-ss", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "--repair-ss", StringComparison.OrdinalIgnoreCase)))
        {
            return RunSsTransformMode(args, 1, SsTransformKind.Repair);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "rebuild-ss", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(args[0], "--rebuild-ss", StringComparison.OrdinalIgnoreCase)))
        {
            return RunSsTransformMode(args, 1, SsTransformKind.Rebuild);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "apply-skeleton", StringComparison.OrdinalIgnoreCase) ||
                                     Array.Exists(args, static a =>
                                         string.Equals(a, "--apply-skeleton", StringComparison.OrdinalIgnoreCase))))
        {
            return RunApplySkeletonMode(args);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "xbe-image", StringComparison.OrdinalIgnoreCase) ||
                                     Array.Exists(args, static a =>
                                         string.Equals(a, "--xbe-image", StringComparison.OrdinalIgnoreCase))))
        {
            return RunXbeImageMode(args);
        }
        else if (args.Length > 0 && (string.Equals(args[0], "xex-image", StringComparison.OrdinalIgnoreCase) ||
                                     Array.Exists(args, static a =>
                                         string.Equals(a, "--xex-image", StringComparison.OrdinalIgnoreCase))))
        {
            return RunXexImageMode(args);
        }

        for (int i = optind; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.StartsWith('-') && arg.Length > 1)
            {
                switch (arg)
                {
                    case "-v":
                    case "--version":
                        if (silentRequestedAnywhere && !checksumRequestedAnywhere)
                        {
                            Logger.LogErr("Error: --silent requires --checksum\n");
                            return 1;
                        }

                        if (jsonRequestedAnywhere)
                        {
                            WriteJsonVersion();
                            return 0;
                        }

                        WriteVersionInfo();
                        return 0;
                    case "-h":
                    case "--help":
                        if (silentRequestedAnywhere && !checksumRequestedAnywhere)
                        {
                            Logger.LogErr("Error: --silent requires --checksum\n");
                            return 1;
                        }

                        PrintUsage();
                        return 0;
                    case "-c":
                        {
                            if (xSeen || rewrite || !extract || i + 1 >= args.Length)
                            {
                                PrintUsage();
                                return 1;
                            }

                            string dir = args[++i];
                            string? name = null;
                            if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                            {
                                name = args[++i];
                            }

                            createList.Add((dir, name));
                            break;
                        }
                    case "-x":
                        {
                            // CLI-002: -x is order-independent. It is the default, so a
                            // repeat is harmless, but after any operational mode (or
                            // -r/-c) it is a conflict, not a silent no-op.
                            if (xSeen)
                                break;
                            if (rewrite || !extract || createList.Count > 0 || ClassicModeSelected())
                            {
                                PrintUsage();
                                return 1;
                            }

                            xSeen = true;
                            break;
                        }
                    case "--unpack":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        unpackMode = true;
                        break;
                    case "-X":
                        if (i + 1 < args.Length)
                        {
                            excludePatterns.Add(args[++i]);
                        }
                        else
                        {
                            PrintUsage();
                            return 1;
                        }

                        break;
                    case "-l":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        listMode = true;
                        break;
                    case "-t":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        tree = true;
                        break;
                    case "-i":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        info = true;
                        break;
                    case "--ls":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        lsMode = true;
                        break;
                    case "--xex-info":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        xexInfoMode = true;
                        break;
                    case "--xbe-info":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        xbeInfoMode = true;
                        break;
                    case "--repair":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        repairMode = true;
                        break;
                    case "--salvage":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        salvageMode = true;
                        break;
                    case "--md5":
                        // CLI-001: --md5/--sha256 share hashMode; a second hash
                        // selection would silently overwrite the first.
                        if (hashMode || xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        hashMode = true;
                        hashAlgo = "MD5";
                        break;
                    case "--sha256":
                        if (hashMode || xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        hashMode = true;
                        hashAlgo = "SHA256";
                        break;
                    case "-V":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        auditMode = true;
                        break;
                    case "--deep":
                    case "--verify-data":
                        auditDeep = true;
                        auditDeepSpecified = true;
                        break;
                    case "validate":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        validateMode = true;
                        break;
                    case "--validate":
                        validation.Enabled = true;
                        break;
                    case "--validate-checksums":
                        // CLI-003: the flavor flags imply --validate so they
                        // can never be set without effect (GUI-002 parity).
                        validation.Enabled = true;
                        validation.Checksums = true;
                        break;
                    case "--validate-strict":
                        validation.Enabled = true;
                        break;
                    case "--validate-attrs":
                        validation.Enabled = true;
                        validation.Attributes = true;
                        break;
                    case "--validate-deterministic-attrs":
                        validation.Enabled = true;
                        validation.DeterministicAttributes = true;
                        break;
                    case "--validate-layout":
                        validation.Enabled = true;
                        validation.SectorLayout = true;
                        break;
                    case "--validate-timestamp":
                        validation.Enabled = true;
                        validation.VolumeTimestamp = true;
                        break;
                    case "--validate-report":
                        validation.Enabled = true;
                        if (i + 1 < args.Length)
                        {
                            validation.ReportPath = args[++i];
                        }
                        else
                        {
                            PrintUsage();
                            return 1;
                        }

                        break;
                    case "--copy-out":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        copyOut = true;
                        break;
                    case "--copy-in":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        copyIn = true;
                        break;
                    case "--remove":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        removeMode = true;
                        break;
                    case "--move":
                    case "--rename":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        moveMode = true;
                        break;
                    case "--mkdir":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        mkdirMode = true;
                        break;
                    case "--set-attrs":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        setAttrsMode = true;
                        break;
                    case "--recursive":
                        mutationRecursive = true;
                        break;
                    case "--no-backup":
                        copyInNoBackup = true;
                        break;
                    case "--allow-grow":
                    case "--grow":
                        copyInGrow = true;
                        break;
                    case "--dry-run":
                        repairDryRun = true;
                        break;
                    case "--repair-out":
                        if (i + 1 < args.Length)
                        {
                            repairOut = args[++i];
                        }
                        else
                        {
                            PrintUsage();
                            return 1;
                        }

                        break;
                    case "--salvage-manifest":
                    case "--manifest":
                        if (i + 1 < args.Length)
                        {
                            salvageManifestPath = args[++i];
                        }
                        else
                        {
                            PrintUsage();
                            return 1;
                        }

                        break;
                    case "-r":
                        if (xSeen || !extract || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        rewrite = true;
                        break;
                    case "-q":
                    case "--quiet":
                        Logger.Quiet = true;
                        break;
                    case "-Q": Logger.Quiet = Logger.RealQuiet = true; break;
                    case "-s": Logger.RemoveSystemUpdate = true; break;
                    case "-D": deleteOld = true; break;
                    case "-m": Logger.MediaEnable = false; break;
                    case "-y":
                    case "--yes":
                        assumeYes = true;
                        break;
                    case "-n":
                    case "--no":
                        assumeNo = true;
                        break;
                    case "-d":
                        if (i + 1 < args.Length)
                        {
                            path = args[++i];
                        }
                        else
                        {
                            PrintUsage();
                            return 1;
                        }

                        break;
                    case "-o":
                        if (i + 1 < args.Length)
                        {
                            outputName = args[++i];
                        }
                        else
                        {
                            PrintUsage();
                            return 1;
                        }

                        break;
                    case "--skip-sectors":
                    case "--offset":
                        if (i + 1 < args.Length &&
                            int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out int skipVal) && skipVal >= 0)
                        {
                            skipSectors = skipVal;
                            i++;
                        }
                        else
                        {
                            Logger.LogErr(
                                "Error: --skip-sectors/--offset requires a non-negative integer (number of 2048-byte sectors)\n");
                            return 1;
                        }

                        break;
                    case "--prepend-sectors":
                        if (i + 1 < args.Length &&
                            int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out int prependVal) &&
                            prependVal >= 0)
                        {
                            prependSectors = prependVal;
                            i++;
                        }
                        else
                        {
                            Logger.LogErr(
                                "Error: --prepend-sectors requires a non-negative integer (number of 2048-byte sectors)\n");
                            return 1;
                        }

                        break;
                    case "--preserve-attrs":
                        preserveAttrs = true;
                        break;
                    case "--file-time":
                        if (i + 1 < args.Length &&
                            FileTimeHelper.TryParseFileTime(args[i + 1], out ulong createRaw, out _))
                        {
                            createFileTime = createRaw;
                            i++;
                        }
                        else
                        {
                            Logger.LogErr(
                                "Error: --file-time requires a value (ISO-8601, decimal raw, 0x hex, 'now', or '0' for deterministic images)\n");
                            return 1;
                        }

                        break;
                    case "--deterministic":
                        deterministic = true;
                        break;
                    case "--strict-names":
                        strictNames = true;
                        break;
                    case "--symlink-mode":
                        if (i + 1 >= args.Length || !TryParseSymlinkMode(args[i + 1], out symlinkMode))
                        {
                            Logger.LogErr("Error: --symlink-mode must be follow, skip or reject\n");
                            return 1;
                        }

                        symlinkModeSpecified = true;
                        i++;
                        break;
                    case "--batch":
                        if (i + 1 < args.Length)
                        {
                            batchDir = args[++i];
                        }
                        else
                        {
                            PrintUsage();
                            return 1;
                        }

                        break;
                    case "--batch-recursive":
                        batchRecursive = true;
                        break;
                    case "--skip-existing":
                        skipExisting = true;
                        break;
                    case "--continue-on-error":
                        continueOnError = true;
                        break;
                    case "--name-policy":
                        if (i + 1 >= args.Length)
                        {
                            PrintUsage();
                            return 1;
                        }

                        namePolicyText = args[i + 1];
                        namePolicySpecified = true;
                        i++;
                        break;
                    case "--charset":
                    case "--name-charset":
                        if (i + 1 >= args.Length || !TryParseNameCharset(args[i + 1], out nameCharset))
                        {
                            Logger.LogErr(
                                "Error: --charset must be latin1 or cp1252 (aliases: iso-8859-1, windows-1252)\n");
                            return 1;
                        }

                        nameCharsetSpecified = true;
                        i++;
                        break;
                    case "--pack":
                        if (packInput != null || xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        if (i + 1 >= args.Length)
                        {
                            PrintUsage();
                            return 1;
                        }

                        packInput = args[++i];
                        if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                        {
                            packName = args[++i];
                        }

                        break;
                    case "--layout":
                        if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                        {
                            Logger.LogErr("Error: --layout requires a layout file\n");
                            return 1;
                        }

                        layoutFile = args[++i];
                        break;
                    case "--video":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        videoMode = true;
                        break;
                    case "--random":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        randomMode = true;
                        break;
                    case "--seed":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        seedMode = true;
                        break;
                    case "--wipe":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        wipeMode = true;
                        break;
                    case "--trim":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        trimMode = true;
                        break;
                    case "--petrify":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        petrifyMode = true;
                        break;
                    case "--petrify-hash":
                    case "--petrify-algorithm":
                        if (i + 1 >= args.Length ||
                            !TryParseHashAlgorithm(args[i + 1], out petrifyHashAlgorithm))
                        {
                            Logger.LogErr("Error: --petrify-hash must be sha1, sha256 or md5\n");
                            return 1;
                        }

                        petrifyHashSpecified = true;
                        i++;
                        break;
                    case "--update":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        updateMode = true;
                        break;
                    case "--zar":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        zarMode = true;
                        break;
                    case "--jobs":
                        if (i + 1 >= args.Length || !int.TryParse(args[i + 1],
                                NumberStyles.Integer, CultureInfo.InvariantCulture, out jobs) ||
                            jobs < 1 || jobs > UnpackOptions.MaxParallelism)
                        {
                            PrintUsage();
                            return 1;
                        }

                        i++;
                        break;
                    case "--policy":
                        if (i + 1 >= args.Length || !TryParseCollisionPolicy(args[i + 1], out zarPolicy))
                        {
                            PrintUsage();
                            return 1;
                        }

                        i++;
                        break;
                    case "--zar-level":
                        if (i + 1 >= args.Length ||
                            !int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture,
                                out zarLevel) ||
                            zarLevel < 1 || zarLevel > 22)
                        {
                            Logger.LogErr("Error: --zar-level requires an integer from 1 to 22\n");
                            return 1;
                        }

                        i++;
                        break;
                    case "--all":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        allMode = true;
                        break;
                    case "--best":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        bestMode = true;
                        break;
                    case "--compress":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        compressAlias = true;
                        break;
                    case "--security-sectors":
                    case "--sectors":
                        if (i + 1 < args.Length)
                        {
                            securitySectorsPath = args[++i];
                        }
                        else
                        {
                            PrintUsage();
                            return 1;
                        }

                        break;
                    case "--checksum":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        checksumFlagMode = true;
                        break;
                    case "--filetime":
                    case "--get-filetime":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        filetimeMode = true;
                        break;
                    case "--set-filetime":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        setFiletimeMode = true;
                        break;
                    case "--sector-layout":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        sectorLayoutMode = true;
                        break;
                    case "--ranges":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        rangesMode = true;
                        break;
                    case "--is-optimized":
                        if (xSeen || rewrite || createList.Count > 0)
                        {
                            PrintUsage();
                            return 1;
                        }

                        extract = false;
                        isOptimizedMode = true;
                        break;
                    case "--silent":
                        // Recorded here and validated after the whole command line
                        // is parsed: consulting checksumFlagMode while parsing made
                        // `--silent --checksum` fail while `--checksum --silent`
                        // worked (Todo #32).
                        silentFlag = true;
                        break;
                    case "--json":
                        jsonMode = true;
                        break;
                    case "--progress-json":
                        progressJson = true;
                        break;
                    case "--report-json":
                        if (i + 1 < args.Length)
                        {
                            reportJsonPath = args[++i];
                        }
                        else
                        {
                            Logger.LogErr("Error: --report-json requires a file path or '-'\n");
                            return 1;
                        }

                        break;
                    case "--output-name":
                        if (i + 1 < args.Length)
                        {
                            outputNameTemplate = args[++i];
                        }
                        else
                        {
                            Logger.LogErr("Error: --output-name requires a template\n");
                            return 1;
                        }

                        break;
                    default:
                        optind = i;
                        goto parse_done;
                }

                optind = i + 1;
            }
            else
            {
                optind = i;
                break;
            }
        }

    parse_done:

        bool mutationMode = removeMode || moveMode || mkdirMode || setAttrsMode;
        if (mutationRecursive && !removeMode && !setAttrsMode)
        {
            Logger.LogErr("Error: --recursive is only valid with --remove or --set-attrs\n");
            return 1;
        }

        if ((jsonMode || progressJson || reportJsonPath != null) &&
            !(info || listMode || tree || checksumFlagMode || sectorLayoutMode ||
              rangesMode || filetimeMode || xexInfoMode || xbeInfoMode || validateMode ||
              extract || unpackMode || rewrite || auditMode || copyOut || copyIn ||
              mutationMode || repairMode || salvageMode || createList.Count > 0))
        {
            Logger.LogErr(
                "Error: --json/--progress-json/--report-json are not supported with redump or control modes\n");
            return 1;
        }

        // Upstream #61: `game.iso -d ./new/` silently probed `-d` as an image
        // ("open error: -d"). Flags must precede filenames, so name the mistake
        // instead. CLI-025: no existence bypass — a file literally named like a
        // flag is still reachable as ./-y or by absolute path.
        for (int i = optind; i < args.Length; i++)
        {
            string? misplaced = CliOutputGuard.CheckMisplacedFlag(args[i]);
            if (misplaced != null)
            {
                Logger.LogErr(misplaced);
                return 1;
            }
        }

        // --pack translates to create mode (directory input) or rewrite mode (ISO input),
        // reusing the existing create/rewrite machinery.
        if (TranslatePackInput(packInput, packName, batchDir, rewrite, info, lsMode, xexInfoMode, xbeInfoMode,
                repairMode, salvageMode,
                unpackMode, hashMode, copyOut, copyIn, mutationMode, auditMode, validateMode, tree, extract, checksumFlagMode,
                filetimeMode, setFiletimeMode, sectorLayoutMode, rangesMode, isOptimizedMode,
                optind, args.Length, createList, ref rewrite, ref packIsoFile, ref path) != 0)
        {
            return 1;
        }

        // --layout is a create modifier: it needs a directory source so every
        // entry has a host file to read from. Rewrite/extract/list modes reject it.
        if (layoutFile != null && createList.Count == 0)
        {
            Logger.LogErr("Error: --layout is only used with -c <directory> or --pack <directory>\n");
            return 1;
        }

        if (checksumFlagMode && (info || lsMode || xexInfoMode || xbeInfoMode || repairMode || salvageMode || tree ||
                                 hashMode || copyOut || copyIn || mutationMode || auditMode ||
                                 validateMode || unpackMode || createList.Count > 0 || rewrite || filetimeMode ||
                                 setFiletimeMode || sectorLayoutMode || rangesMode || isOptimizedMode))
        {
            Logger.LogErr("Error: --checksum cannot be combined with other modes\n");
            return 1;
        }

        // Item #32: order-independent --silent validation.
        if (silentFlag)
        {
            if (!checksumFlagMode)
            {
                Logger.LogErr("Error: --silent requires --checksum\n");
                PrintUsage();
                return 1;
            }

            checksumSilent = true;
        }

        // --deterministic is a friendly alias for the reproducible-build
        // timestamp (--file-time 0). Unlike an explicit --file-time, it is
        // meaningful for rewrite/repack too.
        if (deterministic && createFileTime.HasValue && createFileTime.Value != 0)
        {
            Logger.LogErr("Error: --deterministic conflicts with an explicit non-zero --file-time\n");
            return 1;
        }

        if (petrifyHashSpecified && !petrifyMode)
        {
            Logger.LogErr("Error: --petrify-hash is only valid with --petrify\n");
            return 1;
        }

        if (auditDeepSpecified && !auditMode)
        {
            Logger.LogErr("Error: --deep/--verify-data is only valid with -V (audit)\n");
            return 1;
        }

        if (strictNames && createList.Count == 0 && !copyIn && !petrifyMode)
        {
            Logger.LogErr(
                "Error: --strict-names is only used with -c, --pack, --copy-in, --petrify or build-image\n");
            return 1;
        }

        if (symlinkModeSpecified && createList.Count == 0 && !copyIn)
        {
            Logger.LogErr(
                "Error: --symlink-mode is only used with -c (create mode), --pack, --copy-in, build-image or apply-skeleton\n");
            return 1;
        }

        // An explicit --file-time remains create/pack/build-image only (the old
        // contract); --deterministic is the opt-in for deterministic rewrites.
        if (!deterministic && createFileTime.HasValue && createList.Count == 0)
        {
            Logger.LogErr(
                "Error: --file-time is only used with -c (create mode), --pack <directory>, or build-image\n");
            return 1;
        }

        if (deterministic && createList.Count == 0 && !rewrite)
        {
            Logger.LogErr(
                "Error: --deterministic is only used with -c (create mode), --pack, -r (rewrite), or build-image\n");
            return 1;
        }

        if (deterministic)
        {
            createFileTime = 0;
        }

        // Item #34: --preserve-attrs is only consumed by rewrite; extract/list/
        // tree and the redump modes used to accept and ignore it.
        if (preserveAttrs && !rewrite)
        {
            Logger.LogErr("Error: --preserve-attrs is only used with -r (rewrite)\n");
            return 1;
        }

        // Item #37: --jobs/--policy are only consumed by the parallel ZAR path
        // (--compress expands to --zar later, so accept it here too), the
        // parallel extract/--unpack path, and the multi-image collection verbs
        // (checksum, hash, audit, list, tree, rewrite).
        bool parallelExtract = (extract && !rewrite && createList.Count == 0) || unpackMode ||
                               copyOut || copyIn || validateMode;
        bool collectionMode = checksumFlagMode || auditMode || listMode || tree || rewrite;
        if (!zarMode && !compressAlias && !parallelExtract && !collectionMode && jobs != 1)
        {
            Logger.LogErr(
                "Error: --jobs is only used with --zar, extract (-x), --unpack, --copy-out, --copy-in, " +
                "validate, checksum, hash, -V, -l, -t or -r\n");
            return 1;
        }

        if (!zarMode && !compressAlias && zarPolicy != null)
        {
            Logger.LogErr("Error: --policy is only used with --zar\n");
            return 1;
        }

        if (zarLevel != 6 && !zarMode && !compressAlias)
        {
            Logger.LogErr("Error: --zar-level is only used with --zar or --compress\n");
            return 1;
        }

        if (filetimeMode && (info || lsMode || xexInfoMode || xbeInfoMode || repairMode || salvageMode || tree ||
                             hashMode || copyOut || copyIn || mutationMode || auditMode ||
                             validateMode || unpackMode || createList.Count > 0 || rewrite || checksumFlagMode ||
                             setFiletimeMode || sectorLayoutMode || rangesMode || isOptimizedMode))
        {
            Logger.LogErr("Error: --filetime cannot be combined with other modes\n");
            return 1;
        }

        if (setFiletimeMode && (info || lsMode || xexInfoMode || xbeInfoMode || repairMode || salvageMode || tree ||
                                hashMode || copyOut || copyIn || mutationMode || auditMode ||
                                validateMode || unpackMode || createList.Count > 0 || rewrite || checksumFlagMode ||
                                filetimeMode || sectorLayoutMode || rangesMode || isOptimizedMode))
        {
            Logger.LogErr("Error: --set-filetime cannot be combined with other modes\n");
            return 1;
        }

        if (createList.Count > 0 && skipSectors.HasValue)
        {
            Logger.LogErr("Error: --skip-sectors cannot be combined with -c (create mode)\n");
            return 1;
        }

        if (prependSectors.HasValue && createList.Count == 0 && !rewrite)
        {
            Logger.LogErr("Error: --prepend-sectors requires -c (create) or -r (rewrite) mode\n");
            return 1;
        }

        // CLI-013: only the rebuild verb consumes --security-sectors; the
        // redump batch entry point explicitly discards it. Reject it loudly
        // everywhere the main parser accepts it instead of ignoring it.
        if (securitySectorsPath != null)
        {
            Logger.LogErr("Error: --security-sectors/--sectors is only supported by the rebuild verb\n");
            return 1;
        }

        if ((skipSectors.HasValue || prependSectors.HasValue) &&
            (info || lsMode || xexInfoMode || xbeInfoMode || repairMode || salvageMode || hashMode || copyOut ||
             copyIn || mutationMode || auditMode || validateMode || validation.Requested || sectorLayoutMode || rangesMode ||
             // CLI-015: --skip-sectors is also ignored by the redump batch
             // (RunRedumpBatch takes no offset) and by --checksum
             // (ComputeImageChecksum takes no offset). --filetime/--set-filetime
             // consume skipSectors, so they stay allowed.
             videoMode || randomMode || seedMode || wipeMode || trimMode || petrifyMode || updateMode || zarMode ||
             allMode || bestMode || compressAlias || checksumFlagMode))
        {
            Logger.LogErr(
                "Error: --skip-sectors/--prepend-sectors are only supported in extract, list, tree, rewrite (-r), unpack, filetime, set-filetime, and --is-optimized modes; --prepend-sectors is also valid with create (-c)\n");
            return 1;
        }

        if (excludePatterns.Count > 0 && createList.Count == 0)
        {
            Logger.LogErr("Error: -X (exclude pattern) requires -c (create) mode\n");
            return 1;
        }

        if (batchRecursive && batchDir == null)
        {
            Logger.LogErr("Error: --batch-recursive requires --batch <directory>\n");
            return 1;
        }

        if (batchDir != null && (createList.Count > 0 || info || lsMode || xexInfoMode || xbeInfoMode || repairMode ||
                                 salvageMode || hashMode ||
                                 copyOut || copyIn || mutationMode || validateMode || checksumFlagMode || filetimeMode ||
                                 setFiletimeMode || sectorLayoutMode || rangesMode || isOptimizedMode))
        {
            Logger.LogErr(
                "Error: --batch is only supported in extract, --unpack, list, tree, rewrite (-r), and audit (-V) modes\n");
            return 1;
        }

        if (outputNameTemplate != null && !((extract && !rewrite && createList.Count == 0) || unpackMode))
        {
            Logger.LogErr("Error: --output-name is only supported in extract (-x) and --unpack modes\n");
            return 1;
        }

        if (outputNameTemplate != null)
        {
            string? templateError = BatchConversion.ValidateTemplate(outputNameTemplate);
            if (templateError != null)
            {
                Logger.LogErr($"Error: {templateError}\n");
                return 1;
            }
        }

        // #13 (xdvdfs #190): resume only makes sense where files are unpacked.
        // `extract` is still true for rewrite (-r) and create (-c), so exclude those.
        if (skipExisting && !((extract && !rewrite && createList.Count == 0) || unpackMode || copyOut))
        {
            Logger.LogErr(
                "Error: --skip-existing is only supported in extract (-x), --unpack, and --copy-out modes\n");
            return 1;
        }

        // #9 (xdvdfs #187): per-file robustness only makes sense where files are unpacked.
        if (continueOnError && !((extract && !rewrite && createList.Count == 0) || unpackMode || copyOut))
        {
            Logger.LogErr(
                "Error: --continue-on-error is only supported in extract (-x), --unpack, and --copy-out modes\n");
            return 1;
        }

        // --name-policy selects extraction host-safety values
        // (reject|sanitize|skip) for -x/--unpack, or create-time name values
        // (warn|sanitize|auto-rename) for -c/--pack and --copy-in.
        bool extractNamePolicyTarget = (extract && !rewrite && createList.Count == 0) || unpackMode;
        bool createNamePolicyTarget = createList.Count > 0 || copyIn;
        if (namePolicySpecified)
        {
            if (extractNamePolicyTarget)
            {
                if (!TryParseExtractNamePolicy(namePolicyText!, out namePolicy))
                {
                    PrintUsage();
                    return 1;
                }
            }
            else if (createNamePolicyTarget)
            {
                if (!TryParseCreateNamePolicy(namePolicyText!, out createNamePolicy))
                {
                    Logger.LogErr(
                        "Error: --name-policy for create/pack/copy-in must be warn, sanitize or auto-rename\n");
                    PrintUsage();
                    return 1;
                }
            }
            else
            {
                Logger.LogErr(
                    "Error: --name-policy is only supported in extract (-x), --unpack, -c/--pack directory and --copy-in modes\n");
                return 1;
            }
        }

        if (strictNames && namePolicySpecified && createNamePolicyTarget &&
            createNamePolicy != CreateNamePolicy.Warn)
        {
            Logger.LogErr("Error: --strict-names cannot be combined with --name-policy sanitize/auto-rename\n");
            return 1;
        }

        bool extractCharsetTarget = (extract && !rewrite && createList.Count == 0) || unpackMode || copyOut;
        bool createCharsetTarget = createList.Count > 0 || copyIn;
        if (nameCharsetSpecified && !extractCharsetTarget && !createCharsetTarget)
        {
            Logger.LogErr(
                "Error: --charset/--name-charset is only supported in extract (-x), --unpack, --copy-out, " +
                "-c/--pack directory and --copy-in modes\n");
            return 1;
        }

        if (copyInNoBackup && !copyIn && !mutationMode && !repairMode)
        {
            Logger.LogErr("Error: --no-backup requires --copy-in, a mutation verb or --repair\n");
            return 1;
        }

        if (repairDryRun && !repairMode && !copyIn && !mutationMode)
        {
            Logger.LogErr("Error: --dry-run requires --repair, --copy-in or a mutation verb\n");
            return 1;
        }

        if (copyInGrow && !copyIn && !mutationMode)
        {
            Logger.LogErr("Error: --allow-grow/--grow requires --copy-in or a mutation verb\n");
            return 1;
        }

        if (repairOut != null && !salvageMode)
        {
            Logger.LogErr("Error: --repair-out requires --salvage\n");
            return 1;
        }

        if (salvageManifestPath != null && !salvageMode)
        {
            Logger.LogErr("Error: --salvage-manifest requires --salvage\n");
            return 1;
        }

        if (unpackMode && (info || lsMode || xexInfoMode || xbeInfoMode || repairMode || salvageMode || tree ||
                           hashMode || copyOut || copyIn || mutationMode || auditMode || validateMode ||
                           checksumFlagMode || filetimeMode || setFiletimeMode || sectorLayoutMode || rangesMode ||
                           isOptimizedMode))
        {
            Logger.LogErr("Error: --unpack cannot be combined with other modes\n");
            return 1;
        }

        // CLI-001: the classic operational modes stack silently (last flag wins);
        // require exactly one. (--md5/--sha256 double-selection is rejected
        // during parsing since both share hashMode.)
        int classicModes = new[]
        {
            listMode, tree, info, lsMode, xexInfoMode, xbeInfoMode, repairMode, salvageMode, hashMode, copyOut,
            copyIn, removeMode, moveMode, mkdirMode, setAttrsMode, auditMode, validateMode, sectorLayoutMode,
            rangesMode, isOptimizedMode
        }.Count(b => b);
        if (classicModes > 1)
        {
            Logger.LogErr(
                "Error: -l/-t/-i/--ls/--xex-info/--xbe-info/--repair/--salvage/--md5/--sha256/-V/validate/--copy-out/--copy-in/--remove/--move/--mkdir/--set-attrs/--sector-layout/--ranges/--is-optimized cannot be combined with other modes\n");
            return 1;
        }

        // XboxKit redump modes are mutually exclusive with other operational modes
        bool anyRedumpMode = videoMode || randomMode || seedMode || wipeMode || trimMode || petrifyMode || updateMode ||
                             zarMode || allMode || bestMode || compressAlias;
        if (anyRedumpMode && (info || lsMode || xexInfoMode || xbeInfoMode || repairMode || salvageMode || tree ||
                              hashMode || copyOut || copyIn || mutationMode || auditMode ||
                              validateMode || unpackMode || createList.Count > 0 || rewrite || checksumFlagMode ||
                              filetimeMode || setFiletimeMode || sectorLayoutMode || rangesMode || isOptimizedMode))
        {
            Logger.LogErr(
                "Error: --video/--random/--seed/--wipe/--trim/--petrify/--update/--zar/--all/--best/--compress/rebuild cannot be combined with other modes\n");
            return 1;
        }

        if ((filetimeMode || setFiletimeMode) && (anyRedumpMode || batchDir != null))
        {
            Logger.LogErr("Error: --filetime/--set-filetime cannot be combined with redump or --batch modes\n");
            return 1;
        }

        if (anyRedumpMode && batchDir != null)
        {
            Logger.LogErr("Error: --batch cannot be combined with redump modes\n");
            return 1;
        }

        // Expand --all / --best / --compress aliases into individual flags
        if (allMode)
        {
            randomMode = true;
            seedMode = true;
            trimMode = true;
            updateMode = true;
            videoMode = true;
            wipeMode = true;
        }

        if (bestMode)
        {
            trimMode = true;
            wipeMode = true;
        }

        if (compressAlias)
        {
            petrifyMode = true;
            updateMode = true;
            videoMode = true;
            zarMode = true;
        }

        // Item 37 follow-up: --jobs only takes effect for a lone --zar over
        // several inputs (the parallel branch) or for extract/--unpack.
        // --compress/multi-mode used to accept it and silently run serially.
        int redumpModeCount = new[]
        {
            videoMode, randomMode, seedMode, wipeMode, trimMode, petrifyMode, updateMode, zarMode
        }.Count(b => b);
        bool parallelExtractMode = redumpModeCount == 0 &&
                                   ((extract && !rewrite && createList.Count == 0) || unpackMode ||
                                    copyOut || copyIn || validateMode);
        bool parallelCollectionMode = redumpModeCount == 0 &&
                                      (checksumFlagMode || auditMode || listMode || tree || rewrite);
        if (jobs != 1 && !(zarMode && redumpModeCount == 1) &&
            !parallelExtractMode && !parallelCollectionMode)
        {
            Logger.LogErr(
                "Error: --jobs is only used with a lone --zar over several inputs, extract (-x), " +
                "--unpack, --copy-out, --copy-in, validate, checksum, hash, -V, -l, -t or -r\n");
            return 1;
        }

        // CLI-016: the -y/-n conflict must fire before the early-return
        // dispatches below (--filetime/--set-filetime/--checksum), which
        // previously swallowed it.
        if (assumeYes && assumeNo)
        {
            Logger.LogErr("[ERROR] Cannot use both --no (-n) and --yes (-y)\n");
            return 1;
        }

        // CLI-003: --validate* is only consumed by commands that produce a converted
        // image/archive: validate, -r (rewrite), -c/--pack (create), the separate
        // conversion verbs (convert, build-image, compress, decompress, rebuild),
        // which parse the same flags in their own parsers, and redump modes that
        // emit a complete file tree (--wipe, --trim, --zar, or an alias including one).
        bool redumpValidationTarget = wipeMode || trimMode || zarMode;
        if (validation.Requested && !validateMode && !rewrite && createList.Count == 0 &&
            !redumpValidationTarget)
        {
            Logger.LogErr(
                "Error: --validate/--validate-checksums/--validate-strict/--validate-report require validate mode, " +
                "-r (rewrite), -c (create), --pack, --wipe/--trim/--zar, or a conversion verb " +
                "(convert, build-image, compress, decompress, rebuild)\n");
            return 1;
        }

        // --filetime / --set-filetime dispatch before batch expansion (positional value handling).
        if (filetimeMode)
        {
            // CLI-012: exact arity. CLI-017: -d/-o/-D are ignored here.
            if (RejectIgnoredOutputFlags("--filetime"))
                return 1;

            if (optind >= args.Length)
            {
                Logger.LogErr("Error: --filetime requires <iso>\n");
                PrintUsage();
                return 1;
            }

            if (optind + 1 < args.Length)
            {
                Logger.LogErr("Error: --filetime takes exactly one <iso> (extra arguments not allowed)\n");
                PrintUsage();
                return 1;
            }

            string isoPath = args[optind];
            try
            {
                ulong raw = XisoReader.GetFileTimeRaw(isoPath, skipSectors);
                DateTimeOffset dto = FileTimeHelper.FromFileTimeRaw(raw);
                string iso8601 = dto.ToString("O", CultureInfo.InvariantCulture);
                Logger.Log($"FileTime: {iso8601} ({raw}) 0x{raw:X16}\n");
                if (jsonMode || reportJsonPath != null)
                {
                    WriteJsonReport(new JsonFileTime(1, "filetime", isoPath, iso8601, raw, $"0x{raw:X16}"),
                        jsonMode, reportJsonPath);
                }

                // Also emit raw only to stdout for scripting when quiet? Match xdvdfs raw behavior on --silent?
                return 0;
            }
            catch (Exception ex) when (ex is XisoFormatException or IOException or FileNotFoundException
                                           or DirectoryNotFoundException)
            {
                Logger.LogErr($"Error reading filetime from {isoPath}: {ex.Message}\n");
                return 1;
            }
        }

        if (setFiletimeMode)
        {
            // CLI-012: exact arity. CLI-017: -d/-o/-D are ignored here.
            if (RejectIgnoredOutputFlags("--set-filetime"))
                return 1;

            if (optind + 1 >= args.Length)
            {
                Logger.LogErr(
                    "Error: --set-filetime requires <iso> <value> (value: ISO-8601, decimal raw, 0x hex, or 'now')\n");
                PrintUsage();
                return 1;
            }

            if (optind + 2 < args.Length)
            {
                Logger.LogErr("Error: --set-filetime takes exactly <iso> <value>\n");
                PrintUsage();
                return 1;
            }

            string isoPath = args[optind];
            string valueStr = args[optind + 1];
            if (!FileTimeHelper.TryParseFileTime(valueStr, out ulong raw, out DateTimeOffset dto))
            {
                Logger.LogErr(
                    $"Error: invalid filetime value '{valueStr}' (expected ISO-8601, decimal, 0x hex, 'now', or '0')\n");
                return 1;
            }

            try
            {
                XisoReader.SetFileTime(isoPath, raw, skipSectors);
                string iso8601 = dto.ToString("O", CultureInfo.InvariantCulture);
                Logger.Log($"Set FileTime for {isoPath} to {iso8601} ({raw}) 0x{raw:X16}\n");
                return 0;
            }
            catch (Exception ex) when (ex is XisoFormatException or IOException or FileNotFoundException
                                           or UnauthorizedAccessException)
            {
                Logger.LogErr($"Error setting filetime for {isoPath}: {ex.Message}\n");
                return 1;
            }
        }

        if (sectorLayoutMode)
        {
            // CLI-012: exactly one <iso>. CLI-017: -d/-o/-D ignored.
            if (RejectIgnoredOutputFlags("--sector-layout"))
                return 1;

            if (optind >= args.Length)
            {
                Logger.LogErr("Error: --sector-layout requires <iso>\n");
                PrintUsage();
                return 1;
            }

            if (optind + 1 < args.Length)
            {
                Logger.LogErr("Error: --sector-layout takes exactly one <iso> (extra arguments not allowed)\n");
                PrintUsage();
                return 1;
            }

            string isoPath = args[optind];
            if (IsZarPath(isoPath))
            {
                Logger.LogErr(
                    "Error: ZArchive (.zar) files are not sector images; use XisoZarchive.ListZar/ExtractZar/ConvertZarToIso " +
                    "or the CLI's list/extract/checksum/validate/convert verbs.\n");
                return 1;
            }

            try
            {
                SectorLayout layout = XisoReader.GetSectorLayout(isoPath);
                VolumeInfo volume = layout.Volume;
                int fileCount = 0;
                int dirCount = 0;
                foreach (FileSectorExtent entry in layout.Entries)
                {
                    if (entry.IsDirectory)
                        dirCount++;
                    else
                        fileCount++;
                }

                Logger.Log($"Sector layout: {isoPath}\n");
                Logger.Log($"  Format:         {volume.DiscFormat}\n");
                Logger.Log($"  Root dir:       sector {volume.RootDirSector} ({volume.RootDirSize} bytes)\n");
                Logger.Log($"  Total sectors:  {volume.TotalSectors} ({volume.FileLength} bytes)\n");
                Logger.Log($"  Entries:        {fileCount} file(s), {dirCount} dir(s)\n");
                foreach (FileSectorExtent entry in layout.Entries)
                {
                    string kind = entry.IsDirectory ? "dir " : "file";
                    Logger.Log(
                        $"    [{kind}] {entry.Path}  sector {entry.StartSector} (+{entry.SectorCount})  {entry.FileSize} bytes\n");
                }

                Logger.Log($"  Used ranges:    {layout.UsedRanges.Count}\n");
                foreach (SectorRange range in layout.UsedRanges)
                {
                    Logger.Log($"    {range.StartSector}-{range.StartSector + range.SectorCount - 1}\n");
                }

                Logger.Log($"  Free ranges:    {layout.FreeRanges.Count}\n");
                foreach (SectorRange range in layout.FreeRanges)
                {
                    Logger.Log($"    {range.StartSector}-{range.StartSector + range.SectorCount - 1}\n");
                }

                if (jsonMode || reportJsonPath != null)
                {
                    JsonSectorLayout payload = new(
                        1,
                        "sector-layout",
                        isoPath,
                        ToJsonVolume(volume, null, volume.FileTimeRaw),
                        fileCount,
                        dirCount,
                        layout.Entries.Select(static e => new JsonExtent(
                            e.Path,
                            e.IsDirectory,
                            e.StartSector,
                            e.SectorCount,
                            e.FileSize)).ToList(),
                        layout.UsedRanges.Select(static r => new JsonRange(r.StartSector, r.SectorCount)).ToList(),
                        layout.FreeRanges.Select(static r => new JsonRange(r.StartSector, r.SectorCount)).ToList());
                    WriteJsonReport(payload, jsonMode, reportJsonPath);
                }

                return 0;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or ExtractErrorException)
            {
                Logger.LogErr($"Error reading sector layout from {isoPath}: {ex.Message}\n");
                return 1;
            }
        }

        if (rangesMode)
        {
            // CLI-012: exactly one <iso>. CLI-017: -d/-o/-D ignored.
            if (RejectIgnoredOutputFlags("--ranges"))
                return 1;

            if (optind >= args.Length)
            {
                Logger.LogErr("Error: --ranges requires <iso>\n");
                PrintUsage();
                return 1;
            }

            if (optind + 1 < args.Length)
            {
                Logger.LogErr("Error: --ranges takes exactly one <iso> (extra arguments not allowed)\n");
                PrintUsage();
                return 1;
            }

            string isoPath = args[optind];
            try
            {
                (List<(uint Start, uint End)> sys, List<(uint Start, uint End)> files) =
                    XisoRanges.GetXisoRanges(isoPath, quiet: Logger.Quiet);
                Logger.Log($"Sector ranges: {isoPath}\n");
                Logger.Log($"  System ({sys.Count} range(s)):\n");
                foreach ((uint start, uint end) in sys)
                {
                    Logger.Log($"    {start}-{end}\n");
                }

                Logger.Log($"  Files ({files.Count} range(s)):\n");
                foreach ((uint start, uint end) in files)
                {
                    Logger.Log($"    {start}-{end}\n");
                }

                if (jsonMode || reportJsonPath != null)
                {
                    JsonRanges payload = new(
                        1,
                        "ranges",
                        isoPath,
                        sys.Select(static r => new JsonRange(r.Start, r.End - r.Start + 1)).ToList(),
                        files.Select(static r => new JsonRange(r.Start, r.End - r.Start + 1)).ToList());
                    WriteJsonReport(payload, jsonMode, reportJsonPath);
                }

                return 0;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or ExtractErrorException)
            {
                Logger.LogErr($"Error reading sector ranges from {isoPath}: {ex.Message}\n");
                return 1;
            }
        }

        if (isOptimizedMode)
        {
            // CLI-012: exactly one <iso>. CLI-017: -d/-o/-D ignored.
            if (RejectIgnoredOutputFlags("--is-optimized"))
                return 1;

            if (optind >= args.Length)
            {
                Logger.LogErr("Error: --is-optimized requires <iso>\n");
                PrintUsage();
                return 1;
            }

            if (optind + 1 < args.Length)
            {
                Logger.LogErr("Error: --is-optimized takes exactly one <iso> (extra arguments not allowed)\n");
                PrintUsage();
                return 1;
            }

            string isoPath = args[optind];
            try
            {
                bool optimized = XisoReader.IsOptimizedImage(isoPath, skipSectors);
                Logger.Log($"{isoPath}: {(optimized ? "optimized" : "not optimized")}\n");
                return 0;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                Logger.LogErr($"Error probing {isoPath}: {ex.Message}\n");
                return 1;
            }
        }

        if (checksumFlagMode)
        {
            // CLI-017: -d/-o/-D are ignored here.
            if (RejectIgnoredOutputFlags("--checksum"))
                return 1;

            if (optind >= args.Length)
            {
                Logger.LogErr("Error: --checksum requires <iso>\n");
                PrintUsage();
                return 1;
            }

            int cExit = 0;
            bool checksumMachineOutput = jsonMode || progressJson || reportJsonPath != null;
            List<JsonChecksum>? jsonChecksums = checksumMachineOutput ? [] : null;
            List<JsonReportItem>? checksumFlagErrors = checksumMachineOutput ? [] : null;
            List<string> checksumImages = args.Skip(optind).ToList();
            bool removeUpdate = Logger.RemoveSystemUpdate;
            IReadOnlyList<CollectionJobResult<(string? Hex, string? Error)>> checksumRuns =
                RunOrderedParallel<(string? Hex, string? Error)>(checksumImages, jobs, (iso, _) =>
                {
                    try
                    {
                        byte[] hash = XisoChecksum.ComputeImageChecksum(iso, removeUpdate, CollectionToken);
                        return (Convert.ToHexString(hash).ToLowerInvariant(), null);
                    }
                    catch (Exception ex)
                    {
                        return (null, ex.Message);
                    }
                });

            for (int k = 0; k < checksumImages.Count; k++)
            {
                CollectionJobResult<(string? Hex, string? Error)> run = checksumRuns[k];
                run.Replay();
                string iso = checksumImages[k];
                if (run.Value.Error is not null)
                {
                    Logger.LogErr($"Error checksumming {iso}: {run.Value.Error}\n");
                    checksumFlagErrors?.Add(new JsonReportItem(iso, null, "failed", 1, run.Value.Error));
                    if (progressJson)
                    {
                        WriteProgressEvent(new JsonProgressEvent(1, "checksum", "item", k + 1,
                            checksumImages.Count, iso, null, "failed", 1, run.Value.Error));
                    }

                    cExit = 1;
                    continue;
                }

                string hex = run.Value.Hex!;
                if (checksumSilent)
                    Logger.Log($"{hex}\n");
                else
                    Logger.Log($"{hex}\t{iso}\n");
                jsonChecksums?.Add(new JsonChecksum(iso, "sha3-256", hex));
                if (progressJson)
                {
                    WriteProgressEvent(new JsonProgressEvent(1, "checksum", "item", k + 1,
                        checksumImages.Count, iso, null, "ok", 0));
                }
            }

            if (progressJson)
            {
                WriteProgressEvent(new JsonProgressEvent(1, "checksum", "summary",
                    checksumImages.Count, checksumImages.Count,
                    Status: cExit == 0 ? "ok" : "failed", ExitCode: cExit == 0 ? 0 : 1));
            }

            if (jsonChecksums != null)
            {
                WriteJsonReport(new JsonChecksums(1, "checksum", jsonChecksums,
                    checksumFlagErrors is { Count: > 0 } ? checksumFlagErrors : null),
                    jsonMode, reportJsonPath);
            }

            return cExit;
        }

        if (unpackMode)
        {
            // CLI-017: --unpack takes its destination positionally; -o/-D are ignored.
            if (RejectIgnoredOutputFlags("--unpack"))
                return 1;

            return RunUnpackMode(args, optind, path, skipSectors, skipExisting, continueOnError, jobs,
                namePolicy, nameCharset, batchDir, batchRecursive, outputNameTemplate, jsonMode, progressJson,
                reportJsonPath);
        }

        // The list of ISO files to process: explicit filenames, a --batch directory scan,
        // or a --pack ISO input.
        string[] batchExtensions = rewrite ? [".iso", ".xiso"] : BatchConversion.DefaultImageExtensions;
        bool batchIncludeFirstPart = !rewrite;
        List<string>? isoFiles = ExpandIsoFiles(batchDir, batchRecursive, args, optind, packIsoFile,
            batchExtensions, batchIncludeFirstPart);
        if (isoFiles == null)
        {
            return 1;
        }

        if (createList.Count > 0)
        {
            if (optind < args.Length)
            {
                PrintUsage();
                return 1;
            }
        }
        else if (isoFiles.Count == 0)
        {
            PrintUsage();
            return 1;
        }

        // CLI-010: a shared -o across a rewrite batch would clobber every input
        // into the same file (mirrors the RunRedumpBatch single-output guard).
        if (rewrite && outputName != null && isoFiles.Count != 1)
        {
            Logger.LogErr("Error: -o <output> can only be used with a single input file\n");
            return 1;
        }

        Logger.Log(Constants.Banner);

        // Dispatch XboxKit redump modes (batch) — after expansion so --batch handling is uniform,
        // but rebuild already returned above.
        if (videoMode || randomMode || seedMode || wipeMode || trimMode || petrifyMode || updateMode || zarMode)
        {
            // CLI-017: RunRedumpBatch consumes -o but ignores -d/-D.
            if (path != null)
            {
                Logger.LogErr("Error: -d <dir> is not used with redump modes\n");
                return 1;
            }

            if (deleteOld)
            {
                Logger.LogErr("Error: -D is only used with -r (rewrite)\n");
                return 1;
            }

            return RunRedumpBatch(isoFiles, videoMode, randomMode, seedMode, wipeMode, trimMode, petrifyMode,
                updateMode, zarMode, outputName, assumeYes, assumeNo, jobs, zarPolicy, zarLevel, strictNames,
                validation, petrifyHashAlgorithm);
        }

        if (createList.Count > 0)
        {
            // CLI-017: create carries its output in the -c name slot; -d/-o/-D are ignored.
            if (RejectIgnoredOutputFlags("-c (create)"))
                return 1;

            XisoLayoutSpec? layout = null;
            if (layoutFile != null)
            {
                try
                {
                    layout = XisoLayoutSpec.Load(layoutFile);
                }
                catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException or ArgumentException)
                {
                    Logger.LogErr($"Error: cannot read sector layout {layoutFile}: {ex.Message}\n");
                    return 1;
                }

                Logger.Log(
                    $"using sector layout {layoutFile} ({layout.Entries.Count} fixed extent(s)" +
                    (layout.TotalSectors is { } total ? $", {total} total sector(s)" : "") + ")\n");
            }

            int createExit = 0;
            List<JsonReportItem> createReportItems = new(createList.Count);
            foreach ((string dir, string? name) in createList)
            {
                string? outputDir = null;
                string? isoName = null;

                if (name != null)
                {
                    int lastSep = name.LastIndexOf(Constants.PathChar);
                    if (lastSep >= 0)
                    {
                        outputDir = name[..lastSep];
                        isoName = name[(lastSep + 1)..];
                    }
                    else
                    {
                        isoName = name;
                    }
                }

                try
                {
                    // Allow the output name to include a not-yet-existing directory.
                    if (outputDir != null)
                    {
                        Directory.CreateDirectory(outputDir);
                    }

                    if (!ValidateSourceNames(dir, strictNames, nameCharset))
                    {
                        return 1;
                    }

                    int createResult = XisoWriter.CreateXiso(dir, outputDir, null, null, out string? createdIsoPath,
                        isoName, createNamePolicy, nameCharset,
                        cancellationToken: default,
                        prependSectors: prependSectors,
                        excludePatterns: excludePatterns.Count > 0 ? excludePatterns : null,
                        progress: null,
                        fileTime: createFileTime,
                        sourceDiscLseek: 0,
                        layout: layout,
                        symlinkMode: symlinkMode);
                    if (createResult != 0 || createdIsoPath == null)
                    {
                        return 1;
                    }

                    int itemValidationResult = 0;
                    if (validation.Requested)
                    {
                        Logger.Log("\n");
                        XisoValidationOptions validationOptions = new()
                        {
                            ExcludePatterns = excludePatterns.Count > 0 ? excludePatterns : null,
                            RemoveSystemUpdate = Logger.RemoveSystemUpdate,
                            SymlinkMode = symlinkMode,
                        };
                        itemValidationResult = CliValidation.Run(validation, dir, createdIsoPath, validationOptions);
                        if (itemValidationResult == 2)
                        {
                            createExit = 2;
                        }
                        else if (itemValidationResult != 0)
                        {
                            return itemValidationResult;
                        }
                    }

                    createReportItems.Add(new JsonReportItem(dir, createdIsoPath,
                        itemValidationResult == 2 ? "validation_failed" : "ok",
                        itemValidationResult == 2 ? 2 : 0,
                        itemValidationResult == 2 ? "validation failed" : null));
                }
                catch (UnauthorizedAccessException ex)
                {
                    Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "creating the image", dir)}\n");
                    return 1;
                }
                catch (IOException ex)
                {
                    Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "creating the image", dir)}\n");
                    return 1;
                }
                catch (Exception ex)
                {
                    Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "creating the image", dir)}\n");
                    return 1;
                }
            }

            if (jsonMode || progressJson || reportJsonPath != null)
            {
                int createFailed = createReportItems.Count(static item =>
                    !string.Equals(item.Status, "ok", StringComparison.Ordinal));
                int createValidationFailed = createReportItems.Count(static item =>
                    string.Equals(item.Status, "validation_failed", StringComparison.Ordinal));
                BatchConversion.WriteReport(ReportOptions(), "create", createReportItems,
                    createReportItems.Count - createFailed, 0, createFailed, createValidationFailed, 0);
            }

            return createExit;
        }

        if (info)
        {
            // CLI-012: at most <iso> [internal-path]. CLI-017: -d/-o/-D ignored.
            if (RejectIgnoredOutputFlags("-i"))
                return 1;

            if (optind >= args.Length)
            {
                PrintUsage();
                return 1;
            }

            if (optind + 2 < args.Length)
            {
                Logger.LogErr("Error: -i takes at most <iso> [internal-path] (extra arguments not allowed)\n");
                return 1;
            }

            string xisoPath = args[optind];
            string internalPath = optind + 1 < args.Length ? args[optind + 1] : "/";

            try
            {
                VolumeInfo volInfo = XisoReader.GetVolumeInfo(xisoPath, skipSectors);

                if (!volInfo.IsValid)
                {
                    Logger.LogErr($"{xisoPath} does not appear to be a valid xbox iso image\n");
                    return 1;
                }

                Logger.Log($"Volume: {xisoPath}\n");
                Logger.Log($"  Valid:          {volInfo.IsValid}\n");
                Logger.Log($"  File Length:    {volInfo.FileLength} bytes ({volInfo.FileLength / 1024 / 1024} MB)\n");
                Logger.Log($"  Total Sectors:  {volInfo.TotalSectors}\n");
                Logger.Log($"  Disc Offset:    0x{volInfo.DiscLseek:X8}\n");
                Logger.Log($"  Disc Format:    {volInfo.DiscFormat}\n");
                Logger.Log($"  Root Sector:    {volInfo.RootDirSector}\n");
                Logger.Log($"  Root Size:      {volInfo.RootDirSize} bytes\n");
                try
                {
                    ulong raw = XisoReader.GetFileTimeRaw(xisoPath, skipSectors);
                    DateTimeOffset dto = FileTimeHelper.FromFileTimeRaw(raw);
                    string iso8601 = dto.ToString("O", CultureInfo.InvariantCulture);
                    Logger.Log($"  FileTime:       {iso8601} ({raw})\n");
                    Logger.Log($"  FileTime raw:   0x{raw:X16} ({raw})\n");
                }
                catch (Exception ex) when (ex is XisoFormatException or IOException)
                {
                    Logger.Log($"  FileTime:       (unavailable: {ex.Message})\n");
                }

                Logger.Log("\n");

                IReadOnlyList<EntryInfo> entries = XisoReader.ListDirectory(xisoPath, internalPath, skipSectors);
                if (entries.Count == 0)
                {
                    Logger.Log($"{internalPath}: empty directory\n");
                }
                else
                {
                    Logger.Log($"Directory: {internalPath}\n\n");
                    foreach (EntryInfo entry in entries)
                    {
                        Logger.Log($"  {entry.Name}{(entry.IsDirectory ? "/" : "")}\n");
                        Logger.Log($"    Sector:    {entry.StartSector}\n");
                        Logger.Log($"    Size:      {entry.FileSize} bytes\n");
                        Logger.Log($"    Attrs:     0x{entry.Attributes:X2}{FormatAttributes(entry.Attributes)}\n");
                        Logger.Log(
                            $"    L-Offset:  {(entry.LeftChildOffset == 0 ? "none" : entry.LeftChildOffset.ToString())}\n");
                        Logger.Log(
                            $"    R-Offset:  {(entry.RightChildOffset == 0 ? "none" : entry.RightChildOffset.ToString())}\n");
                        Logger.Log("\n");
                    }
                }

                if (jsonMode || reportJsonPath != null)
                {
                    string? fileTimeIso = null;
                    ulong fileTimeRaw = 0;
                    try
                    {
                        fileTimeRaw = XisoReader.GetFileTimeRaw(xisoPath, skipSectors);
                        fileTimeIso = FileTimeHelper.FromFileTimeRaw(fileTimeRaw)
                            .ToString("O", CultureInfo.InvariantCulture);
                    }
                    catch (Exception ex) when (ex is XisoFormatException or IOException)
                    {
                        // JSON keeps fileTime null when the descriptor tail is unreadable.
                    }

                    JsonInfo payload = new(
                        1,
                        "info",
                        xisoPath,
                        internalPath,
                        ToJsonVolume(volInfo, fileTimeIso, fileTimeRaw),
                        entries.Select(static e => new JsonInfoEntry(
                            e.Name,
                            e.IsDirectory,
                            e.StartSector,
                            e.FileSize,
                            e.Attributes,
                            e.LeftChildOffset,
                            e.RightChildOffset)).ToList());
                    WriteJsonReport(payload, jsonMode, reportJsonPath);
                    return 0;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "reading the image", xisoPath)}\n");
                return 1;
            }

            return 0;
        }

        if (lsMode)
        {
            // CLI-012: at most <iso> [internal-path]. CLI-017: -d/-o/-D ignored.
            if (RejectIgnoredOutputFlags("--ls"))
                return 1;

            if (optind >= args.Length)
            {
                PrintUsage();
                return 1;
            }

            if (optind + 2 < args.Length)
            {
                Logger.LogErr("Error: --ls takes at most <iso> [internal-path] (extra arguments not allowed)\n");
                return 1;
            }

            string xisoPath = args[optind];
            string internalPath = optind + 1 < args.Length ? args[optind + 1] : "/";

            try
            {
                IReadOnlyList<string> entries = XisoReader.ListDirectoryFlat(xisoPath, internalPath);
                if (entries.Count == 0)
                {
                    Logger.Log($"{internalPath}: empty directory\n");
                }
                else
                {
                    foreach (string name in entries)
                    {
                        Logger.Log($"{name}\n");
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "listing the image", xisoPath)}\n");
                return 1;
            }

            return 0;
        }

        if (xexInfoMode)
        {
            // CLI-012: <iso> <internal-path>, or a single standalone .xex.
            // CLI-017: -d/-o/-D ignored.
            if (RejectIgnoredOutputFlags("--xex-info"))
                return 1;

            if (optind >= args.Length)
            {
                PrintUsage();
                return 1;
            }

            if (optind + 2 < args.Length)
            {
                Logger.LogErr("Error: --xex-info takes <iso> <internal-path> or one standalone .xex\n");
                return 1;
            }

            string xisoPath = args[optind];
            bool loose = optind + 1 >= args.Length;
            string internalPath = loose ? Path.GetFileName(xisoPath) : args[optind + 1];

            try
            {
                XexInfo? xex = loose
                    ? XisoReader.GetLooseXexInfo(xisoPath)
                    : XisoReader.GetXexInfo(xisoPath, internalPath);
                if (xex == null)
                {
                    Logger.LogErr($"Not an XEX2 executable: {internalPath}\n");
                    return 1;
                }

                XexTitleInfo? xexTitle = loose
                    ? XisoReader.GetLooseXexTitleInfo(xisoPath)
                    : XisoReader.GetXexTitleInfo(xisoPath, internalPath);

                Logger.Log($"XEX info: {internalPath}\n");
                Logger.Log($"  Module flags:      0x{xex.ModuleFlags:X8}{FormatXexModuleFlags(xex.ModuleFlags)}\n");
                Logger.Log($"  Header size:       0x{xex.HeaderSize:X8}\n");
                Logger.Log($"  Entry point:       0x{xex.EntryPoint:X8}\n");
                Logger.Log($"  Image base:        0x{xex.ImageBaseAddress:X8}\n");
                Logger.Log($"  Image size:        0x{xex.ImageSize:X8}\n");
                Logger.Log($"  Load address:      0x{xex.LoadAddress:X8}\n");
                Logger.Log($"  Region:            0x{xex.Region:X8}{FormatXexRegion(xex.Region)}\n");
                Logger.Log(
                    $"  Media types:       0x{xex.AllowedMediaTypes:X8}{FormatXexMediaTypes(xex.AllowedMediaTypes)}\n");
                Logger.Log($"  Media ID:          0x{xex.MediaId:X8}\n");
                if (!string.IsNullOrEmpty(xex.CertificateMediaId))
                    Logger.Log($"  Certificate Media: {xex.CertificateMediaId}\n");
                Logger.Log($"  Region names:      {xex.RegionNames}\n");
                Logger.Log($"  Title ID:          0x{xex.TitleId:X8}\n");
                Logger.Log($"  Version:           0x{xex.Version:X8}\n");
                Logger.Log($"  Base version:      0x{xex.BaseVersion:X8}\n");
                Logger.Log($"  Savegame ID:       0x{xex.SavegameId:X8}\n");
                Logger.Log($"  Platform:          0x{xex.Platform:X2}\n");
                Logger.Log($"  Disc:              {xex.DiscNumber}/{xex.DiscCount}\n");
                Logger.Log($"  Encryption:        {xex.EncryptionType} ({FormatXexEncryption(xex.EncryptionType)})\n");
                Logger.Log(
                    $"  Compression:       {xex.CompressionType} ({FormatXexCompression(xex.CompressionType)})\n");

                if (!string.IsNullOrEmpty(xexTitle?.TitleName))
                    Logger.Log($"  Title name:        {xexTitle.TitleName}\n");
                if (!string.IsNullOrEmpty(xexTitle?.Publisher))
                    Logger.Log($"  Publisher:         {xexTitle.Publisher}\n");
                if (!string.IsNullOrEmpty(xexTitle?.Developer))
                    Logger.Log($"  Developer:         {xexTitle.Developer}\n");
                if (!string.IsNullOrEmpty(xexTitle?.Genre))
                    Logger.Log($"  Genre:             {xexTitle.Genre}\n");
                if (!string.IsNullOrEmpty(xexTitle?.Description))
                    Logger.Log($"  Description:       {xexTitle.Description}\n");
                if (xexTitle?.HasThumbnail == true)
                    Logger.Log("  Thumbnail:         present\n");

                if (jsonMode || reportJsonPath != null)
                {
                    WriteJsonReport(new JsonXexInfo(
                        1,
                        "xex-info",
                        xisoPath,
                        internalPath,
                        xex.ModuleFlags,
                        xex.HeaderSize,
                        xex.EntryPoint,
                        xex.ImageBaseAddress,
                        xex.ImageSize,
                        xex.LoadAddress,
                        xex.Region,
                        xex.AllowedMediaTypes,
                        xex.MediaId,
                        xex.TitleId,
                        xex.Version,
                        xex.Platform,
                        xex.DiscNumber,
                        xex.DiscCount,
                        xex.EncryptionType,
                        xex.CompressionType,
                        xexTitle?.TitleName,
                        xexTitle?.Publisher,
                        xexTitle?.Developer,
                        xexTitle?.Genre,
                        xexTitle?.Description,
                        xexTitle?.HasThumbnail,
                        xex.CertificateMediaId,
                        xex.RegionNames,
                        xex.BaseVersion,
                        xex.SavegameId), jsonMode, reportJsonPath);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "reading the XEX", xisoPath)}\n");
                return 1;
            }

            return 0;
        }

        if (xbeInfoMode)
        {
            // CLI-012: <iso> <internal-path>, or a single standalone .xbe.
            // CLI-017: -d/-o/-D ignored.
            if (RejectIgnoredOutputFlags("--xbe-info"))
                return 1;

            if (optind >= args.Length)
            {
                PrintUsage();
                return 1;
            }

            if (optind + 2 < args.Length)
            {
                Logger.LogErr("Error: --xbe-info takes <iso> <internal-path> or one standalone .xbe\n");
                return 1;
            }

            string xisoPath = args[optind];
            bool loose = optind + 1 >= args.Length;
            string internalPath = loose ? Path.GetFileName(xisoPath) : args[optind + 1];

            try
            {
                XbeInfo? xbe = loose
                    ? XisoReader.GetLooseXbeInfo(xisoPath)
                    : XisoReader.GetXbeInfo(xisoPath, internalPath);
                if (xbe == null)
                {
                    Logger.LogErr($"Not an XBEH executable: {internalPath}\n");
                    return 1;
                }

                Logger.Log($"XBE info: {internalPath}\n");
                Logger.Log($"  Base address:    0x{xbe.BaseAddress:X8}\n");
                Logger.Log($"  Entry point:     0x{xbe.EntryPoint:X8}\n");
                Logger.Log($"  Sections:        {xbe.SectionCount}\n");
                Logger.Log($"  Init flags:      0x{xbe.InitFlags:X8}\n");
                Logger.Log($"  Header size:     0x{xbe.HeaderSize:X8}\n");
                Logger.Log($"  XBE timestamp:   0x{xbe.XbeTimestamp:X8}\n");
                Logger.Log($"  Cert offset:     0x{xbe.CertificateOffset:X8}" +
                           $"{(xbe.CertificateOffsetMatchesHeaderSize ? "" : " (does not match header size)")}\n");
                Logger.Log($"  Cert size:       {xbe.CertSize} bytes\n");
                Logger.Log($"  Cert timestamp:  0x{xbe.CertTimeDate:X8}\n");
                Logger.Log($"  Title ID:        0x{xbe.TitleId:X8} ({xbe.TitleIdDisplay})\n");
                Logger.Log($"  Title name:      {xbe.TitleName}\n");
                Logger.Log($"  Media:           0x{xbe.AllowedMedia:X8}{FormatXbeMedia(xbe.AllowedMedia)}\n");
                Logger.Log($"  Region:          0x{xbe.GameRegion:X8}{FormatXbeRegion(xbe.GameRegion)}\n");
                Logger.Log($"  Ratings:         0x{xbe.GameRatings:X8}\n");
                Logger.Log($"  Disc:            {xbe.DiskNumber}\n");
                Logger.Log($"  Version:         0x{xbe.Version:X8}\n");

                if (jsonMode || reportJsonPath != null)
                {
                    WriteJsonReport(new JsonXbeInfo(
                        1,
                        "xbe-info",
                        xisoPath,
                        internalPath,
                        xbe.BaseAddress,
                        xbe.EntryPoint,
                        xbe.SectionCount,
                        xbe.InitFlags,
                        xbe.CertSize,
                        xbe.CertTimeDate,
                        xbe.TitleId,
                        xbe.TitleName,
                        xbe.AlternateTitleIds,
                        xbe.AllowedMedia,
                        xbe.GameRegion,
                        xbe.GameRatings,
                        xbe.DiskNumber,
                        xbe.Version,
                        xbe.HasLogoBitmap,
                        xbe.HasTitleImage,
                        xbe.HasSaveImage,
                        xbe.XbeTimestamp,
                        xbe.HeaderSize,
                        xbe.CertificateOffset,
                        xbe.CertificateOffsetMatchesHeaderSize,
                        xbe.TitleIdDisplay), jsonMode, reportJsonPath);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "reading the XBE", xisoPath)}\n");
                return 1;
            }

            return 0;
        }

        if (repairMode)
        {
            // CLI-017: -d/-o/-D are ignored here (extras already rejected below).
            if (RejectIgnoredOutputFlags("--repair"))
                return 1;

            if (optind >= args.Length || optind + 1 < args.Length)
            {
                PrintUsage();
                return 1;
            }

            string xisoPath = args[optind];
            string backupPath = xisoPath + ".old";
            bool hadBackup = File.Exists(backupPath);
            try
            {
                RepairResult result = XisoReader.Repair(xisoPath, createBackup: !copyInNoBackup,
                    dryRun: repairDryRun, cancellationToken: CollectionToken);
                Logger.Log($"Repairing {xisoPath}:\n\n");
                if (result.BackupPath != null)
                {
                    Logger.Log(hadBackup
                        ? $"Backup of pre-repair image replaced at {backupPath}\n"
                        : $"Backup of pre-repair image written to {backupPath}\n");
                }

                if (result.Fixed.Count > 0)
                {
                    Logger.Log(repairDryRun ? "  Would fix:\n" : "  Fixed:\n");
                    foreach (string fix in result.Fixed)
                    {
                        Logger.Log($"    - {fix}\n");
                    }
                }

                if (result.Remaining.Count == 0)
                {
                    Logger.Log("  Result:         PASS\n");
                }
                else
                {
                    Logger.Log($"  Result:         FAIL ({result.Remaining.Count} issue(s))\n");
                    foreach (string issue in result.Remaining)
                    {
                        Logger.LogErr($"    - {issue}\n");
                    }

                    WriteRepairReport(ReportOptions(), xisoPath, result, 1,
                        $"remaining issues: {result.Remaining.Count}");
                    return 1;
                }

                Logger.Log("\n");
                WriteRepairReport(ReportOptions(), xisoPath, result, 0);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "repairing the image", xisoPath)}\n");
                WriteRepairReport(ReportOptions(), xisoPath, null, 1, ex.Message);
                return 1;
            }

            return 0;
        }

        if (salvageMode)
        {
            // CLI-017: -d/-o/-D are ignored here (--repair-out carries the output).
            if (RejectIgnoredOutputFlags("--salvage"))
                return 1;

            if (optind >= args.Length || optind + 1 < args.Length)
            {
                PrintUsage();
                return 1;
            }

            string xisoPath = args[optind];
            string salvageOutput = repairOut ?? XisoSalvager.DefaultOutputPath(xisoPath);
            if (!OverwritePrompt.ConfirmOverwrite(salvageOutput, assumeYes, assumeNo))
                return 1;

            try
            {
                SalvageResult result = XisoReader.Salvage(xisoPath, salvageOutput,
                    cancellationToken: CollectionToken);
                Logger.Log($"Salvaging {xisoPath} -> {result.OutputPath}:\n\n");
                if (result.Copied.Count > 0)
                {
                    Logger.Log($"  Carried ({result.Copied.Count}):\n");
                    foreach (string carried in result.Copied)
                    {
                        Logger.Log($"    + {carried}\n");
                    }
                }

                if (result.Skipped.Count > 0)
                {
                    Logger.Log($"  Dropped ({result.Skipped.Count}):\n");
                    foreach (string dropped in result.Skipped)
                    {
                        Logger.LogErr($"    - {dropped}\n");
                    }
                }

                if (salvageManifestPath != null)
                {
                    WriteSalvageManifestFile(salvageManifestPath, xisoPath, result);
                }

                if (result.OutputIssues.Count == 0)
                {
                    Logger.Log("  Result:         PASS\n");
                }
                else
                {
                    Logger.Log(
                        $"  Result:         FAIL ({result.OutputIssues.Count} issue(s) in rebuilt image)\n");
                    foreach (string issue in result.OutputIssues)
                    {
                        Logger.LogErr($"    - {issue}\n");
                    }

                    WriteSalvageReport(ReportOptions(), xisoPath, salvageOutput, result, 1,
                        $"output issues: {result.OutputIssues.Count}", salvageManifestPath);
                    return 1;
                }

                Logger.Log("\n");
                WriteSalvageReport(ReportOptions(), xisoPath, salvageOutput, result, 0,
                    manifestPath: salvageManifestPath);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "salvaging the image", xisoPath)}\n");
                WriteSalvageReport(ReportOptions(), xisoPath, salvageOutput, null, 1, ex.Message,
                    salvageManifestPath);
                return 1;
            }

            return 0;
        }

        // #13 (xdvdfs #190): resume an interrupted unpack by skipping files already
        // on disk with matching sizes. Pairs with --batch: each image in the bulk
        // run resumes instead of redoing completed files.
        // #9 (xdvdfs #187): with --continue-on-error, per-file failures are logged
        // and skipped instead of aborting the run; the summary still fails the exit code.
        // --jobs > 1 queues independent files and copies them on a bounded pool.
        UnpackOptions? unpackOptions = skipExisting || continueOnError || jobs > 1 ||
                                       namePolicy != ExtractNamePolicy.Reject ||
                                       nameCharset != XisoNameCharset.Latin1
            ? new UnpackOptions
            {
                SkipExisting = skipExisting,
                ContinueOnError = continueOnError,
                MaxDegreeOfParallelism = jobs,
                NamePolicy = namePolicy,
                NameCharset = nameCharset
            }
            : null;

        if (hashMode)
        {
            // CLI-012: at most <iso> [internal-path]. CLI-017: -d/-o/-D ignored.
            if (RejectIgnoredOutputFlags("--md5/--sha256"))
                return 1;

            if (optind >= args.Length)
            {
                PrintUsage();
                return 1;
            }

            if (optind + 2 < args.Length)
            {
                Logger.LogErr("Error: --md5/--sha256 takes at most <iso> [internal-path]\n");
                return 1;
            }

            string xisoPath = args[optind];
            string? internalPath = optind + 1 < args.Length ? args[optind + 1] : null;
            HashAlgorithmName algorithm = new(hashAlgo);

            try
            {
                if (internalPath != null)
                {
                    // Hash specific file or all files in a directory
                    EntryInfo? entry = XisoReader.GetEntryInfo(xisoPath, internalPath);
                    if (entry == null)
                    {
                        Logger.LogErr($"Path not found: {internalPath}\n");
                        return 1;
                    }

                    if (entry.IsDirectory)
                    {
                        IReadOnlyList<(string Path, byte[] Hash)> results =
                            XisoReader.ComputeDirectoryHashes(xisoPath, internalPath, algorithm);
                        foreach ((string filePath, byte[] hash) in results)
                        {
                            Logger.Log($"{Convert.ToHexString(hash).ToLowerInvariant()}  {filePath}\n");
                        }
                    }
                    else
                    {
                        byte[]? hash = XisoReader.ComputeFileHash(xisoPath, internalPath, algorithm);
                        if (hash != null)
                            Logger.Log($"{Convert.ToHexString(hash).ToLowerInvariant()}  {internalPath}\n");
                    }
                }
                else
                {
                    // Hash all files
                    IReadOnlyList<(string Path, byte[] Hash)> results =
                        XisoReader.ComputeDirectoryHashes(xisoPath, "/", algorithm);
                    foreach ((string filePath, byte[] hash) in results)
                    {
                        Logger.Log($"{Convert.ToHexString(hash).ToLowerInvariant()}  {filePath}\n");
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "hashing image files", xisoPath)}\n");
                return 1;
            }

            return 0;
        }

        if (copyOut)
        {
            // CLI-012: exactly 3 positionals. CLI-017: -d/-o/-D are ignored here.
            if (RejectIgnoredOutputFlags("--copy-out"))
                return 1;

            if (optind + 2 >= args.Length)
            {
                PrintUsage();
                return 1;
            }

            if (optind + 3 < args.Length)
            {
                Logger.LogErr("Error: --copy-out takes exactly <iso> <internal-path> <dest>\n");
                return 1;
            }

            string xisoPath = args[optind];
            string internalPath = args[optind + 1];
            string destPath = args[optind + 2];

            try
            {
                EntryInfo? entry = XisoReader.GetEntryInfo(xisoPath, internalPath);
                if (entry == null)
                {
                    Logger.LogErr($"Path not found in XISO: {internalPath}\n");
                    BatchConversion.WriteSingleReport(ReportOptions(), "copy-out", xisoPath, destPath, 1,
                        $"path not found: {internalPath}");
                    return 1;
                }

                // #13 (xdvdfs #190): with --skip-existing, an up-to-date destination
                // is reported as skipped instead of being recopied.
                if (!entry.IsDirectory && unpackOptions?.ShouldSkip(destPath, entry.FileSize) == true)
                {
                    Logger.Log($"skip: {destPath} ({entry.FileSize} bytes)\n");
                    BatchConversion.WriteReport(ReportOptions(), "copy-out",
                        [new JsonReportItem(xisoPath, destPath, "skipped", 0, "destination exists")],
                        0, 1, 0, 0, 0);
                    return 0;
                }

                XisoReader.CopyOut(xisoPath, internalPath, destPath, unpackOptions);
                Logger.Log($"Copied {internalPath} to {destPath}\n");
                BatchConversion.WriteSingleReport(ReportOptions(), "copy-out", xisoPath, destPath, 0);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
                                           or ExtractErrorException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "copying out of the image", destPath)}\n");
                BatchConversion.WriteSingleReport(ReportOptions(), "copy-out", xisoPath, destPath, 1, ex.Message);
                return 1;
            }

            return 0;
        }

        if (copyIn)
        {
            // CLI-012: exactly 3 positionals. CLI-017: -d/-o/-D are ignored here.
            if (RejectIgnoredOutputFlags("--copy-in"))
                return 1;

            if (optind + 2 >= args.Length || optind + 3 < args.Length)
            {
                Logger.LogErr("Error: --copy-in takes exactly <iso> <host-file> <internal-path>\n");
                return 1;
            }

            string xisoPath = args[optind];
            string hostPath = args[optind + 1];
            string internalPath = args[optind + 2];
            if (!File.Exists(hostPath) && !Directory.Exists(hostPath))
            {
                Logger.LogErr($"Host file or directory not found: {hostPath}\n");
                return 1;
            }

            string? nameError = createNamePolicy == CreateNamePolicy.Warn
                ? XisoNameRules.GetPathError(internalPath, nameCharset)
                : null;
            if (nameError != null)
            {
                if (strictNames)
                {
                    Logger.LogErr($"Error: {nameError}\n");
                    return 1;
                }

                Logger.LogErr($"warning: {nameError}\n");
            }

            if (strictNames && Directory.Exists(hostPath))
            {
                string? treeError = ValidateStrictHostDirectory(hostPath, nameCharset);
                if (treeError != null)
                {
                    Logger.LogErr($"Error: {treeError}\n");
                    return 1;
                }
            }

            if (XisoPaths.AreSamePath(xisoPath, hostPath))
            {
                Logger.LogErr($"Error: host path {hostPath} is the image itself; choose another file or directory\n");
                return 1;
            }

            string backupPath = xisoPath + ".old";
            bool hadBackup = File.Exists(backupPath);
            try
            {
                XisoReader.CopyIn(xisoPath, hostPath, internalPath, new XisoPatchOptions
                {
                    CreateBackup = !copyInNoBackup,
                    AllowGrow = copyInGrow,
                    DryRun = repairDryRun,
                    NamePolicy = createNamePolicy,
                    NameCharset = nameCharset,
                    SymlinkMode = symlinkMode,
                });
                if (repairDryRun)
                {
                    Logger.Log($"Dry run: validated copy of {hostPath} into {xisoPath}:{internalPath} (no changes written)\n");
                }
                else
                {
                    if (!copyInNoBackup)
                    {
                        Logger.Log(hadBackup
                            ? $"Backup of pre-patch image replaced at {backupPath}\n"
                            : $"Backup of pre-patch image written to {backupPath}\n");
                    }

                    Logger.Log($"Copied {hostPath} into {xisoPath}:{internalPath}\n");
                }

                BatchConversion.WriteSingleReport(ReportOptions(), "copy-in", xisoPath,
                    xisoPath + ":" + internalPath, 0);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
                                           or ExtractErrorException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "copying into the image", xisoPath)}\n");
                BatchConversion.WriteSingleReport(ReportOptions(), "copy-in", xisoPath,
                    xisoPath + ":" + internalPath, 1, ex.Message);
                return 1;
            }

            return 0;
        }

        if (mutationMode)
        {
            string modeName = removeMode ? "--remove" : moveMode ? "--move" :
                mkdirMode ? "--mkdir" : "--set-attrs";
            if (RejectIgnoredOutputFlags(modeName))
                return 1;

            int expectedPositionals = removeMode || mkdirMode ? 2 : 3;
            if (optind + expectedPositionals != args.Length)
            {
                Logger.LogErr($"Error: {modeName} takes exactly {expectedPositionals} arguments\n");
                return 1;
            }

            string xisoPath = args[optind];
            string firstPath = args[optind + 1];
            XisoPatchOptions patchOptions = new()
            {
                CreateBackup = !copyInNoBackup,
                AllowGrow = copyInGrow,
                DryRun = repairDryRun,
            };
            try
            {
                if (removeMode)
                {
                    XisoPatcher.Remove(xisoPath, firstPath, mutationRecursive, patchOptions);
                    Logger.Log(repairDryRun
                        ? $"Dry run: would remove {firstPath} from {xisoPath} (no changes written)\n"
                        : $"Removed {firstPath} from {xisoPath}\n");
                }
                else if (moveMode)
                {
                    string destinationPath = args[optind + 2];
                    XisoPatcher.Move(xisoPath, firstPath, destinationPath, patchOptions);
                    Logger.Log(repairDryRun
                        ? $"Dry run: would move {firstPath} to {destinationPath} in {xisoPath} (no changes written)\n"
                        : $"Moved {firstPath} to {destinationPath} in {xisoPath}\n");
                }
                else if (mkdirMode)
                {
                    XisoPatcher.CreateDirectory(xisoPath, firstPath, patchOptions);
                    Logger.Log(repairDryRun
                        ? $"Dry run: would create directory {firstPath} in {xisoPath} (no changes written)\n"
                        : $"Created directory {firstPath} in {xisoPath}\n");
                }
                else
                {
                    string attributeText = args[optind + 2];
                    if (!TryParseAttributeValue(attributeText, out byte attributes))
                    {
                        Logger.LogErr(
                            $"Error: invalid attribute list '{attributeText}' (use comma-separated ro,hid,sys,arc,nor,directory or a hex byte)\n");
                        return 1;
                    }

                    XisoPatcher.SetAttributes(xisoPath, firstPath, attributes, mutationRecursive, patchOptions);
                    Logger.Log(repairDryRun
                        ? $"Dry run: would set attributes 0x{attributes:X2} on {firstPath} in {xisoPath} (no changes written)\n"
                        : $"Set attributes 0x{attributes:X2} on {firstPath} in {xisoPath}\n");
                }

                BatchConversion.WriteSingleReport(ReportOptions(), modeName, xisoPath, firstPath, 0);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
                                           or XisoFormatException or XisoFileTooLargeException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "patching the image", xisoPath)}\n");
                BatchConversion.WriteSingleReport(ReportOptions(), modeName, xisoPath, firstPath, 1, ex.Message);
                return 1;
            }

            return 0;
        }

        if (auditMode)
        {
            // CLI-017: -d/-o/-D are ignored here.
            if (RejectIgnoredOutputFlags("-V"))
                return 1;

            if (isoFiles.Count == 0)
            {
                PrintUsage();
                return 1;
            }

            bool allValid = true;
            bool verifyData = auditDeep;
            IReadOnlyList<CollectionJobResult<bool>> runs =
                RunOrderedParallel(isoFiles, jobs, (xisoPath, _) => AuditOne(xisoPath, verifyData));
            List<JsonReportItem> auditItems = new(isoFiles.Count);
            for (int index = 0; index < runs.Count; index++)
            {
                CollectionJobResult<bool> run = runs[index];
                run.Replay();
                if (!run.Value)
                {
                    allValid = false;
                }

                auditItems.Add(new JsonReportItem(isoFiles[index], null,
                    run.Value ? "ok" : "failed", run.Value ? 0 : 1, run.Value ? null : "audit failed"));
            }

            if (jsonMode || progressJson || reportJsonPath != null)
            {
                int auditFailed = auditItems.Count(static item =>
                    !string.Equals(item.Status, "ok", StringComparison.Ordinal));
                BatchConversion.WriteReport(new BatchOptions
                {
                    Json = jsonMode,
                    ProgressJson = progressJson,
                    ReportJson = reportJsonPath,
                }, "audit", auditItems, auditItems.Count - auditFailed, 0, auditFailed, 0, 0);
            }

            return allValid ? 0 : 1;

            static bool AuditOne(string xisoPath, bool deep)
            {
                try
                {
                    if (StfsPackage.IsStfsPackage(xisoPath))
                    {
                        using StfsPackage package = StfsSharp.StfsFile.OpenPackage(xisoPath);
                        StfsValidationReport report = package.Validate();
                        Logger.Log($"Auditing {xisoPath}:\n\n");
                        Logger.Log($"  Files checked:  {report.FilesChecked}\n");
                        Logger.Log($"  Blocks checked: {report.BlocksChecked}\n");
                        Logger.Log($"  Hash tables:    {report.HashTablesChecked}\n");

                        if (report.IsValid)
                        {
                            Logger.Log("  Result:         PASS\n");
                        }
                        else
                        {
                            Logger.Log($"  Result:         FAIL ({report.Issues.Count} issue(s))\n");
                            foreach (StfsValidationIssue issue in report.Issues)
                            {
                                Logger.LogErr($"    - {issue.Area}: {issue.Reason}\n");
                            }
                        }

                        Logger.Log("\n");
                        return report.IsValid;
                    }

                    // Integrity audit: a missing optimized tag is reported through
                    // IsOptimized but does not fail the audit, so raw (unconverted)
                    // images pass. Use --is-optimized to require the tag.
                    AuditResult result = XisoReader.AuditXiso(xisoPath, new XisoAuditOptions
                    {
                        RequireOptimizedTag = false,
                        VerifyData = deep,
                        HashAlgorithm = HashAlgorithmName.SHA256,
                        CancellationToken = CollectionToken,
                    });
                    Logger.Log($"Auditing {xisoPath}:\n\n");
                    Logger.Log($"  Files checked:  {result.FilesChecked}\n");
                    Logger.Log($"  Dirs checked:   {result.DirsChecked}\n");
                    Logger.Log($"  Optimized:      {(result.IsOptimized ? "yes" : "no")}\n");
                    if (result.DataVerified)
                    {
                        Logger.Log($"  Data verified:  yes ({result.BytesChecked} bytes)\n");
                        if (result.FileHashes is not null)
                        {
                            foreach ((string path, string hash) in result.FileHashes
                                         .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
                            {
                                Logger.Log($"    {hash} {path}\n");
                            }
                        }
                    }

                    if (result.Issues.Count == 0)
                    {
                        Logger.Log("  Result:         PASS\n");
                    }
                    else
                    {
                        Logger.Log($"  Result:         FAIL ({result.Issues.Count} issue(s))\n");
                        foreach (string issue in result.Issues)
                        {
                            Logger.LogErr($"    - {issue}\n");
                        }
                    }

                    Logger.Log("\n");
                    return result.Issues.Count == 0;
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    Logger.LogErr($"Error auditing {xisoPath}: {ex.Message}\n");
                    return false;
                }
            }
        }

        if (validateMode)
        {
            // CLI-012: exactly <src> <out> (-o would be silently dropped).
            // CLI-017: -d/-o/-D are ignored here.
            if (RejectIgnoredOutputFlags("validate"))
                return 1;

            if (optind + 1 >= args.Length)
            {
                PrintUsage();
                return 1;
            }

            if (optind + 2 < args.Length)
            {
                Logger.LogErr("Error: validate takes exactly <src> <out>\n");
                return 1;
            }

            string sourcePath = args[optind];
            string outputPath = args[optind + 1];

            try
            {
                XisoValidationOptions validationOptions = validation.ToOptions();
                ValidationResult result =
                    XisoValidator.ValidateConversion(sourcePath, outputPath, validationOptions);
                XisoValidator.LogResult(result, sourcePath, outputPath, validation.Checksums);

                if (validation.ReportPath != null)
                {
                    XisoValidator.WriteReport(result, sourcePath, outputPath, validation.ReportPath);
                    Logger.Log($"[VALIDATE] Report written to {validation.ReportPath}\n");
                }

                if (jsonMode || progressJson || reportJsonPath != null)
                {
                    JsonValidation payload = new(
                        1,
                        "validate",
                        sourcePath,
                        outputPath,
                        validation.Checksums,
                        result.Passed,
                        new JsonValidationSide(sourcePath, result.SourceFileCount, result.SourceDirCount,
                            result.SourceTotalBytes),
                        new JsonValidationSide(outputPath, result.OutputFileCount, result.OutputDirCount,
                            result.OutputTotalBytes),
                        result.Issues.Select(static i => new JsonValidationIssue(
                            i.Type.ToString(),
                            i.Path,
                            i.SourceSize,
                            i.OutputSize,
                            i.SourceHash == null ? null : Convert.ToHexString(i.SourceHash).ToLowerInvariant(),
                            i.OutputHash == null ? null : Convert.ToHexString(i.OutputHash).ToLowerInvariant(),
                            i.Detail)).ToList(),
                        new JsonValidationPolicy(validationOptions.VerifyAttributes,
                            validationOptions.RequireDeterministicAttributes,
                            validationOptions.VerifySectorLayout || validationOptions.VerifySectorGaps,
                            validationOptions.VerifyVolumeTimestamp || validationOptions.ExpectedVolumeFileTime.HasValue));
                    if (progressJson)
                    {
                        WriteProgressEvent(new JsonProgressEvent(1, "validate", "item", 1, 1,
                            sourcePath, outputPath, result.Passed ? "ok" : "failed",
                            result.Passed ? 0 : 2, result.Passed ? null : "validation failed"));
                        WriteProgressEvent(new JsonProgressEvent(1, "validate", "summary", 1, 1,
                            Status: result.Passed ? "ok" : "failed",
                            ExitCode: result.Passed ? 0 : 2,
                            Error: result.Passed ? null : "validation failed"));
                    }

                    WriteJsonReport(payload, jsonMode, reportJsonPath);
                }

                return result.Passed ? 0 : 2;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or XisoFormatException)
            {
                Logger.LogErr($"Error validating: {ex.Message}\n");
                return 1;
            }
        }

        // CLI-017: the final loop consumes -d only for extract and -o/-D only
        // for rewrite (checked above). Pure extract ignores -o/-D; tree/list
        // ignore all three. Placed after every early-return dispatch so the
        // redump/create/info modes that own these flags are unaffected.
        if (extract && !rewrite)
        {
            if (outputName != null)
            {
                Logger.LogErr(
                    "Error: -o <output> is only used with -r (rewrite), redump modes, and the rebuild/compress/decompress verbs\n");
                return 1;
            }

            if (deleteOld)
            {
                Logger.LogErr("Error: -D is only used with -r (rewrite)\n");
                return 1;
            }
        }
        else if (!rewrite)
        {
            if (RejectIgnoredOutputFlags(tree ? "-t (tree)" : "-l (list)"))
                return 1;
        }

        List<string?> extractDestinations = [];
        List<string> extractEffectiveDestinations = [];
        if (extract && !rewrite && isoFiles.Count > 0)
        {
            if (!TryResolveExtractionDestinations(isoFiles, path, outputNameTemplate,
                    out extractDestinations, out extractEffectiveDestinations, out string? destinationError))
            {
                Logger.LogErr($"Error: {destinationError}\n");
                return 1;
            }
        }

        List<JsonImageListing>? jsonListings = (jsonMode || reportJsonPath != null) && !rewrite && !extract ? [] : null;
        bool emitGenericReport = (jsonMode || progressJson || reportJsonPath != null) &&
                                 (rewrite || (extract && !rewrite));
        string mainReportCommand = rewrite ? "rewrite" : "extract";
        List<JsonReportItem> mainReportItems = new(isoFiles.Count);

        // Resolved extraction destinations are validated for collisions, so
        // multiple images can be processed in parallel even with an explicit
        // base destination (each image owns its own subfolder).
        bool parallelImages = jobs > 1 && isoFiles.Count > 1;

        if (parallelImages)
        {
            IReadOnlyList<CollectionJobResult<(int ExitCode, List<JsonImageListing>? Listings, bool Warned)>> runs =
                RunOrderedParallel(isoFiles, jobs, (iso, index) =>
                {
                    List<JsonImageListing>? localListings = jsonListings != null ? [] : null;
                    Logger.TotalBytesAllIsos = 0;
                    Logger.TotalFilesAllIsos = 0;
                    int exitCode = ProcessImage(iso, localListings,
                        extract && !rewrite ? extractDestinations[index] : null);
                    return (exitCode, localListings, Logger.Warned);
                });

            for (int index = 0; index < runs.Count; index++)
            {
                isos++;
                CollectionJobResult<(int ExitCode, List<JsonImageListing>? Listings, bool Warned)> run = runs[index];
                run.Replay();
                if (run.Value.ExitCode != 0)
                {
                    err = run.Value.ExitCode;
                }

                if (emitGenericReport)
                {
                    string xisoPath = isoFiles[index];
                    string output = rewrite
                        ? outputName ?? (path != null
                            ? Path.Combine(path, Path.GetFileName(xisoPath))
                            : xisoPath)
                        : extractEffectiveDestinations[index];
                    mainReportItems.Add(new JsonReportItem(
                        xisoPath,
                        output,
                        run.Value.ExitCode == 0 ? "ok" : "failed",
                        run.Value.ExitCode,
                        run.Value.ExitCode == 0 ? null : "failed"));
                }

                if (run.Value.Warned)
                {
                    Logger.Warned = true;
                }

                if (jsonListings != null && run.Value.Listings != null)
                {
                    jsonListings.AddRange(run.Value.Listings);
                }

                Logger.TotalFilesAllIsos = checked(Logger.TotalFilesAllIsos + run.FilesAllIsos);
                Logger.TotalBytesAllIsos = checked(Logger.TotalBytesAllIsos + run.BytesAllIsos);
            }
        }
        else
        {
            for (int index = 0; index < isoFiles.Count; index++)
            {
                string xisoPath = isoFiles[index];
                isos++;
                int exitCode = ProcessImage(xisoPath, jsonListings,
                    extract && !rewrite ? extractDestinations[index] : null);
                if (exitCode != 0)
                {
                    err = exitCode;
                }

                if (emitGenericReport)
                {
                    string output = rewrite
                        ? outputName ?? (path != null
                            ? Path.Combine(path, Path.GetFileName(xisoPath))
                            : xisoPath)
                        : extractEffectiveDestinations[index];
                    mainReportItems.Add(new JsonReportItem(
                        xisoPath,
                        output,
                        exitCode == 0 ? "ok" : "failed",
                        exitCode,
                        exitCode == 0 ? null : "failed"));
                }
            }
        }

        if (emitGenericReport)
        {
            int converted = mainReportItems.Count(static item => string.Equals(item.Status, "ok", StringComparison.Ordinal));
            int failed = mainReportItems.Count - converted;
            BatchConversion.WriteReport(new BatchOptions
            {
                Json = jsonMode,
                ProgressJson = progressJson,
                ReportJson = reportJsonPath,
            }, mainReportCommand, mainReportItems, converted, 0, failed, 0, 0);
        }

        if (jsonListings != null)
        {
            WriteJsonReport(new JsonListing(1, tree ? "tree" : "list", jsonListings), jsonMode, reportJsonPath);
            return err;
        }

        if (err == 0 && isos > 1)
            Logger.Log($"\n{Logger.TotalFilesAllIsos} files in {isos} xiso's total {Logger.TotalBytesAllIsos} bytes\n");

        if (Logger.Warned)
            Logger.Log("\nWARNING:  Warning(s) were issued during execution--review stderr!\n");

        return err;

        int ProcessImage(string xisoPath, List<JsonImageListing>? localListings, string? extractDestination = null)
        {
            Logger.Log("\n");
            Logger.TotalBytes = Logger.TotalFiles = 0;

            if (IsZarPath(xisoPath))
            {
                try
                {
                    if (rewrite)
                    {
                        Logger.LogErr($"Error: cannot rewrite ZArchive '{xisoPath}'; convert it to ISO first\n");
                        return 1;
                    }
                    else if (extract)
                    {
                        string destination = extractDestination ?? path ?? DeriveZarExtractDirectory(xisoPath);
                        Logger.Log($"extracting {Path.GetFileName(xisoPath)}:\n\n");
                        XisoZarchive.ExtractZar(xisoPath, destination, namePolicy,
                            skipExisting: unpackOptions?.SkipExisting ?? false,
                            removeUpdate: Logger.RemoveSystemUpdate,
                            jobs: jobs,
                            ct: CollectionToken);
                    }
                    else if (localListings != null)
                    {
                        List<JsonEntry> entries = [];
                        int fileCount = 0;
                        long totalBytes = 0;
                        foreach (ZarEntry entry in XisoZarchive.ListZar(xisoPath, Logger.RemoveSystemUpdate))
                        {
                            entries.Add(new JsonEntry(
                                entry.Path,
                                Path.GetFileName(entry.Path),
                                entry.IsDirectory,
                                0,
                                entry.Size > long.MaxValue ? long.MaxValue : (long)entry.Size,
                                0));
                            if (!entry.IsDirectory)
                            {
                                fileCount++;
                                if (entry.Size <= long.MaxValue) totalBytes += (long)entry.Size;
                            }
                        }

                        localListings.Add(new JsonImageListing(xisoPath, fileCount, totalBytes, entries));
                    }
                    else
                    {
                        PrintZarEntries(xisoPath, tree, Logger.RemoveSystemUpdate);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    Logger.LogErr($"Error processing ZArchive {xisoPath}: {ex.Message}\n");
                    return 1;
                }

                return 0;
            }

            if (StfsPackage.IsStfsPackage(xisoPath))
            {
                try
                {
                    using StfsPackage package = StfsSharp.StfsFile.OpenPackage(xisoPath);
                    if (rewrite)
                    {
                        Logger.LogErr($"Error: cannot rewrite STFS package '{xisoPath}' in place; " +
                                      "convert it to ISO (XISOSharp convert) or extract it (XISOSharp -x)\n");
                        return 1;
                    }
                    else if (skipSectors is not null)
                    {
                        Logger.LogErr("Error: --skip-sectors is not supported for STFS packages\n");
                        return 1;
                    }
                    else if (extract && unpackOptions?.ContinueOnError == true)
                    {
                        Logger.LogErr("Error: --continue-on-error is not supported for STFS packages\n");
                        return 1;
                    }
                    else if (extract)
                    {
                        string destination = extractDestination ?? path ?? DeriveStfsExtractDirectory(xisoPath);
                        ExtractStfsPackage(package, xisoPath, destination, namePolicy,
                            unpackOptions?.SkipExisting ?? false);
                        Logger.Log(
                            $"\n{Logger.TotalFiles} files in {xisoPath} total {Logger.TotalBytes} bytes\n");
                    }
                    else if (localListings != null)
                    {
                        List<JsonEntry> entries = package.Entries
                            .Select(static entry => new JsonEntry(
                                "/" + entry.Path,
                                entry.Name,
                                entry.IsDirectory,
                                0,
                                entry.Size,
                                0))
                            .ToList();
                        localListings.Add(new JsonImageListing(
                            xisoPath, package.Info.FileCount, package.Info.TotalFileSize, entries));
                    }
                    else
                    {
                        PrintStfsEntries(package, xisoPath, tree);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    Logger.LogErr($"Error processing STFS package {xisoPath}: {ex.Message}\n");
                    return 1;
                }

                return 0;
            }

            bool optimized;

            try
            {
                // Probed through the decompressed view so .cso input is detected too.
                // skipSectors shifts the tag offset for prepended (Redump/XGD) images,
                // matching the extraction/list walks that consume `optimized`.
                optimized = XisoReader.IsOptimizedImage(xisoPath, skipSectors);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // CLI-011: report the actual failure instead of always
                // claiming a missing file.
                Logger.LogErr($"open error: {xisoPath}: No such file or directory\n");
                return 1;
            }
            catch (UnauthorizedAccessException ex)
            {
                Logger.LogErr($"open error: {xisoPath}: permission denied ({ex.Message})\n");
                return 1;
            }
            catch (Exception ex) when (ex is XisoFormatException or InvalidDataException)
            {
                Logger.LogErr($"open error: {xisoPath} is not a valid xbox iso image ({ex.Message})\n");
                return 1;
            }
            catch (Exception ex)
            {
                Logger.LogErr($"open error: {xisoPath} ({ex.Message})\n");
                return 1;
            }

            if (rewrite)
            {
                // #15 (xdvdfs #36): refuse an -o that points at the input or its
                // backup before anything else (even an "already optimized" skip).
                string? rewriteRefusal = CliOutputGuard.CheckRewriteOutput(xisoPath, outputName);
                if (rewriteRefusal != null)
                {
                    Logger.LogErr(rewriteRefusal);
                    return 1;
                }

                if (optimized)
                {
                    Logger.Log($"{xisoPath} is already optimized, skipping...\n");
                    return 0;
                }

                string oldPath = xisoPath + ".old";
                if (File.Exists(oldPath))
                {
                    Logger.LogErr($"{oldPath} already exists, cannot rewrite {xisoPath}\n");
                    return 1;
                }

                // An explicit -o target may already exist (default output is the
                // just-moved-away input path, which is always free). Confirm first:
                // after the move below there is no going back.
                if (outputName != null && !OverwritePrompt.ConfirmOverwrite(outputName, assumeYes, assumeNo))
                {
                    return 1;
                }

                try
                {
                    File.Move(xisoPath, oldPath);
                    string? newIsoPath;
                    int rewriteResult = createFileTime is { } deterministicFileTime
                        ? XisoReader.DecodeXiso(oldPath, path, ExtractMode.Rewrite,
                            out newIsoPath, true, cancellationToken: CollectionToken,
                            outputName: outputName, skipSectors: skipSectors,
                            prependSectors: prependSectors, progress: null, unpackOptions: null,
                            preserveAttributes: preserveAttrs, fileTime: deterministicFileTime)
                        : XisoReader.DecodeXiso(oldPath, path, ExtractMode.Rewrite,
                            out newIsoPath, true, cancellationToken: CollectionToken,
                            outputName: outputName, skipSectors: skipSectors,
                            prependSectors: prependSectors, preserveAttributes: preserveAttrs);

                    // The input now lives at <input>.old; a failed rewrite must
                    // not print success or exit 0. Track this file's own result
                    // so an earlier file's failure does not suppress the success
                    // output or keep the backup of a later, successful rewrite.
                    int fileErr = rewriteResult;

                    if (fileErr == 0)
                    {
                        Logger.Log($"\n{Logger.TotalFiles} files in {newIsoPath} total {Logger.TotalBytes} bytes\n");
                        Logger.Log(
                            $"\n{xisoPath} successfully rewritten{(path != null ? " as " : ".")}{(path != null ? newIsoPath : "")}\n");
                    }

                    if (fileErr == 0 && validation.Requested && newIsoPath != null)
                    {
                        Logger.Log("\n");
                        // CLI-020: a failed validation is exit 2, matching the
                        // standalone validate verb (non-strict used to log and
                        // return 0). --validate-strict is retained for CLI parity.
                        fileErr = CliValidation.Run(validation, oldPath, newIsoPath);
                    }

                    // Only unlink the backup after a fully successful rewrite
                    // (including validation): a failed rewrite must keep the
                    // only remaining copy.
                    if (deleteOld && fileErr == 0) File.Delete(oldPath);
                    return fileErr;
                }
                catch (Exception ex)
                {
                    Logger.LogErr($"{ex.Message}\n");
                    return 1;
                }
            }
            else
            {
                if (localListings != null)
                {
                    List<JsonEntry> entries = [];
                    int fileCount = 0;
                    long totalBytes = 0;
                    using (Stream stream = XisoReader.OpenImageStream(xisoPath))
                    {
                        CollectJsonEntries(stream, xisoPath, "/", skipSectors, entries,
                            new HashSet<(uint Sector, uint Size)>(), 0, ref fileCount, ref totalBytes);
                    }

                    localListings.Add(new JsonImageListing(xisoPath, fileCount, totalBytes, entries));
                    return 0;
                }

                // The outer collection loop already runs images in parallel;
                // keep each image's file copies sequential to avoid jobs^2 work.
                UnpackOptions? imageOptions = unpackOptions;
                if (parallelImages && unpackOptions is not null)
                {
                    imageOptions = new UnpackOptions
                    {
                        Log = unpackOptions.Log,
                        SkipExisting = unpackOptions.SkipExisting,
                        ContinueOnError = unpackOptions.ContinueOnError,
                        NamePolicy = unpackOptions.NamePolicy,
                        NameCharset = unpackOptions.NameCharset,
                        MaxDegreeOfParallelism = 1,
                    };
                }

                try
                {
                    if (extract)
                    {
                        XisoReader.Extract(xisoPath, extractDestination ?? path, !optimized,
                            cancellationToken: CollectionToken, skipSectors: skipSectors, options: imageOptions);
                    }
                    else if (tree)
                    {
                        XisoReader.Tree(xisoPath, !optimized, cancellationToken: CollectionToken,
                            skipSectors: skipSectors);
                    }
                    else
                    {
                        XisoReader.List(xisoPath, !optimized, cancellationToken: CollectionToken,
                            skipSectors: skipSectors);
                    }
                }
                catch (ExtractErrorException ex) when (ex.ErrorCode == ExtractError.ErrIsoNoFiles)
                {
                    // CLI-009: an empty ISO is not a failure — but it must not
                    // clear a previous file's failure either. Leave err untouched.
                }
                catch (UnauthorizedAccessException ex)
                {
                    Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "extracting the image", xisoPath)}\n");
                    return 1;
                }
                catch (IOException ex)
                {
                    Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "extracting the image", xisoPath)}\n");
                    return 1;
                }
                catch (Exception ex)
                {
                    Logger.LogErr(
                        $"failed to {(extract ? "extract" : tree ? "tree" : "list")} xbox iso image " +
                        $"{xisoPath}: {HostIoDiagnostics.Describe(ex, "reading the image", xisoPath)}\n");
                    return 1;
                }
            }

            if (tree)
                Logger.Log($"{Logger.TotalFiles} files, {Logger.TotalBytes} bytes\n");
            else
                Logger.Log($"\n{Logger.TotalFiles} files in {xisoPath} total {Logger.TotalBytes} bytes\n");
            return 0;
        }


        // CLI-001/CLI-002: the classic operational modes are mutually exclusive.
        // (-x/extract is the default, not a mode; -r/-c/rewrite/create, --unpack,
        // --checksum/--filetime/--set-filetime and the redump modes keep their own
        // guards below.)
        bool ClassicModeSelected()
        {
            return listMode || tree || info || lsMode || xexInfoMode || xbeInfoMode || repairMode || salvageMode ||
                   hashMode || copyOut || copyIn || removeMode || moveMode || mkdirMode || setAttrsMode ||
                   auditMode || validateMode || sectorLayoutMode || rangesMode || isOptimizedMode;
        }

        // CLI-017: -d (path), -o (outputName) and -D (deleteOld) are consumed by
        // a few modes only (extract/rewrite/redump/rebuild/compress/decompress).
        // Every other dispatch must reject them instead of silently ignoring them.
        BatchOptions ReportOptions() => new()
        {
            Json = jsonMode,
            ProgressJson = progressJson,
            ReportJson = reportJsonPath,
        };

        bool RejectIgnoredOutputFlags(string modeName)
        {
            if (path != null)
            {
                Logger.LogErr($"Error: -d <dir> is not used with {modeName}\n");
                return true;
            }

            if (outputName != null)
            {
                Logger.LogErr($"Error: -o <output> is not used with {modeName}\n");
                return true;
            }

            if (deleteOld)
            {
                Logger.LogErr("Error: -D is only used with -r (rewrite)\n");
                return true;
            }

            if (preserveAttrs)
            {
                Logger.LogErr("Error: --preserve-attrs is only used with -r (rewrite)\n");
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Serializes one <c>--json</c> payload with the source-generated context.
    /// Writes to <see cref="Logger.Out"/> so redirected hosts and tests observe
    /// the same stream as a real stdout.
    /// </summary>
    internal static void WriteJson<T>(T payload) where T : class
    {
        string json = JsonSerializer.Serialize(payload, typeof(T), JsonOutputContext.Default);
        Logger.Out.WriteLine(json);
        Logger.Out.Flush();
    }

    /// <summary>
    /// Writes a versioned JSON report either to stdout (when <paramref name="jsonToStdout"/>
    /// is set) or to a report file path (or stdout when the path is <c>-</c>).
    /// </summary>
    internal static void WriteJsonReport<T>(T payload, bool jsonToStdout, string? reportPath) where T : class
    {
        if (jsonToStdout)
        {
            WriteJson(payload);
        }

        if (string.IsNullOrEmpty(reportPath))
        {
            return;
        }

        string json = JsonSerializer.Serialize(payload, typeof(T), JsonOutputContext.Default);
        if (string.Equals(reportPath, "-", StringComparison.Ordinal))
        {
            Logger.Out.WriteLine(json);
            Logger.Out.Flush();
            return;
        }

        string full = Path.GetFullPath(reportPath);
        string? directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(full, json + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>Writes one NDJSON progress event for batch-capable commands.</summary>
    internal static void WriteProgressEvent(JsonProgressEvent progressEvent) =>
        WriteJson(progressEvent);

    /// <summary>Emits the single-item NDJSON item/summary events used by repair/salvage reports.</summary>
    private static void EmitSingleItemProgress(BatchOptions options, string verb, JsonReportItem item)
    {
        if (!options.ProgressJson)
            return;

        WriteProgressEvent(new JsonProgressEvent(1, verb, "item", 1, 1,
            item.Source, item.Output, item.Status, item.ExitCode, item.Error));
        WriteProgressEvent(new JsonProgressEvent(1, verb, "summary", 1, 1,
            Status: string.Equals(item.Status, "ok", StringComparison.Ordinal) ? "ok" : "failed",
            ExitCode: item.ExitCode,
            Error: item.Error));
    }

    private static string RepairFixKindName(RepairFixKind kind) => kind switch
    {
        RepairFixKind.OptimizedTag => "optimized-tag",
        RepairFixKind.DirectorySize => "directory-size",
        _ => kind.ToString().ToLowerInvariant(),
    };

    private static List<JsonRepairFix> ToJsonRepairFixes(RepairResult? result)
    {
        if (result is null)
            return [];
        if (result.Fixes.Count > 0)
        {
            return result.Fixes
                .Select(static fix => new JsonRepairFix(
                    RepairFixKindName(fix.Kind), fix.Path, fix.Message, fix.Offset))
                .ToList();
        }

        return result.Fixed.Select(static message => new JsonRepairFix("unknown", "/", message)).ToList();
    }

    private static List<JsonSalvageManifestEntry> ToJsonSalvageManifest(SalvageResult? result) =>
        result is null
            ? []
            : result.Manifest.Select(static entry => new JsonSalvageManifestEntry(
                entry.Path,
                entry.Category,
                entry.Reason,
                entry.Sector,
                entry.Size,
                entry.Attributes,
                entry.AvailableBytes,
                entry.Offset)).ToList();

    private static void WriteRepairReport(BatchOptions options, string source, RepairResult? result,
        int exitCode, string? error = null)
    {
        bool success = exitCode == 0 && (result?.Success ?? true);
        string? reportError = success ? null : error ?? "repair failed";
        JsonReportItem item = new(source, source, success ? "ok" : "failed", exitCode, reportError);
        JsonRepairReport report = new(
            1,
            "repair",
            success,
            false,
            reportError,
            1,
            success ? 1 : 0,
            0,
            success ? 0 : 1,
            0,
            0,
            [item],
            source,
            result?.DryRun ?? false,
            result?.BackupPath,
            ToJsonRepairFixes(result),
            result?.Remaining.ToList() ?? []);
        EmitSingleItemProgress(options, "repair", item);
        WriteJsonReport(report, options.Json, options.ReportJson);
    }

    private static void WriteSalvageReport(BatchOptions options, string source, string output,
        SalvageResult? result, int exitCode, string? error = null, string? manifestPath = null)
    {
        bool success = exitCode == 0 && (result?.Success ?? false);
        string? reportError = success ? null : error ?? "salvage failed";
        JsonReportItem item = new(source, result?.OutputPath ?? output,
            success ? "ok" : "failed", exitCode, reportError);
        JsonSalvageReport report = new(
            1,
            "salvage",
            success,
            false,
            reportError,
            1,
            success ? 1 : 0,
            result?.Skipped.Count ?? 0,
            success ? 0 : 1,
            0,
            0,
            [item],
            source,
            result?.OutputPath ?? output,
            result?.Copied.ToList() ?? [],
            ToJsonSalvageManifest(result),
            result?.OutputIssues.ToList() ?? [],
            manifestPath);
        EmitSingleItemProgress(options, "salvage", item);
        WriteJsonReport(report, options.Json, options.ReportJson);
    }

    private static void WriteSalvageManifestFile(string manifestPath, string source, SalvageResult result)
    {
        JsonSalvageManifest payload = new(
            1,
            "salvage-manifest",
            source,
            result.OutputPath,
            result.Copied.ToList(),
            result.Skipped.ToList(),
            ToJsonSalvageManifest(result),
            result.OutputIssues.ToList());
        WriteJsonReport(payload, false, manifestPath);
    }

    /// <summary>Reads the MinVer informational version (build metadata trimmed).</summary>
    private static string GetVersion(Type type)
    {
        string? info = type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+', StringComparison.Ordinal);
            return (plus >= 0 ? info[..plus] : info).Trim();
        }

        Version? version = type.Assembly.GetName().Version;
        return version?.ToString(3) ?? "unknown";
    }

    /// <summary>Reads the commit suffix MinVer appends to the informational version.</summary>
    private static string? GetCommit(Type type)
    {
        string? info = type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (string.IsNullOrWhiteSpace(info)) return null;
        int plus = info.IndexOf('+', StringComparison.Ordinal);
        return plus >= 0 && plus + 1 < info.Length ? info[(plus + 1)..].Trim() : null;
    }

    /// <summary>
    /// Prints the enriched <c>-v</c>/<c>--version</c> banner: the historical
    /// one-line banner first (scripts parse that line), then component, runtime
    /// and commit details (PlanToEnhance Phase 6, extract-xiso #21).
    /// </summary>
    private static void WriteVersionInfo()
    {
        Console.Write(Constants.Banner);
        Console.Write($"  XISOSharp:      {GetVersion(typeof(Constants))}\n");
        Console.Write($"  CCISharp:       {GetVersion(typeof(CCISharp.CciFile))}\n");
        Console.Write($"  ZArchiveSharp:  {GetVersion(typeof(ZArchiveReader))}\n");
        Console.Write($"  Runtime:        {RuntimeInformation.FrameworkDescription}\n");
        Console.Write($"  OS:             {RuntimeInformation.OSDescription}\n");
        Console.Write($"  Architecture:   {RuntimeInformation.ProcessArchitecture}\n");
        string? commit = GetCommit(typeof(Constants));
        if (commit != null) Console.Write($"  Commit:         {commit}\n");
    }

    /// <summary>Emits the <c>--json</c> form of the version report.</summary>
    private static void WriteJsonVersion()
    {
        JsonVersion payload = new(
            1,
            "version",
            GetVersion(typeof(Constants)),
            GetVersion(typeof(CCISharp.CciFile)),
            GetVersion(typeof(ZArchiveReader)),
            RuntimeInformation.FrameworkDescription,
            RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture.ToString(),
            GetCommit(typeof(Constants)));
        WriteJson(payload);
    }

    /// <summary>Maps a <see cref="VolumeInfo"/> to the JSON volume shape.</summary>
    private static JsonVolume ToJsonVolume(VolumeInfo volume, string? fileTimeIso, ulong fileTimeRaw) =>
        new(
            volume.IsValid,
            volume.DiscFormat,
            volume.FileLength,
            volume.TotalSectors,
            volume.DiscLseek,
            volume.DescriptorSector,
            volume.RootDirSector,
            volume.RootDirSize,
            fileTimeIso,
            fileTimeRaw);

    /// <summary>
    /// Recursively collects every entry under <paramref name="dirPath"/> for
    /// <c>--json -l</c>/<c>-t</c>. Uses the same directory reader as the text
    /// walk (all image containers and skip offsets) and fails on a table cycle
    /// instead of recursing forever.
    /// </summary>
    private static void CollectJsonEntries(
        Stream imageStream,
        string imageName,
        string dirPath,
        int? skipSectors,
        List<JsonEntry> entries,
        HashSet<(uint Sector, uint Size)> visitedDirectories,
        // Recursion-depth bound (#16 hardening); kept explicit by design.
        // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
        int depth,
        ref int fileCount,
        ref long totalBytes)
    {
        if (depth > Constants.MaxTocDepth)
        {
            throw new XisoFormatException(
                $"invalid TOC entry at '{dirPath}': maximum directory depth {Constants.MaxTocDepth} exceeded (possible directory cycle).");
        }

        foreach (EntryInfo entry in XisoReader.ListDirectory(imageStream, imageName, dirPath, skipSectors))
        {
            string path = string.Equals(dirPath, "/", StringComparison.Ordinal)
                ? "/" + entry.Name
                : dirPath.TrimEnd('/') + "/" + entry.Name;

            entries.Add(new JsonEntry(
                path,
                entry.Name,
                entry.IsDirectory,
                entry.StartSector,
                entry.FileSize,
                entry.Attributes));

            if (entry.IsDirectory)
            {
                if (entry.FileSize > 0 && !visitedDirectories.Add((entry.StartSector, entry.FileSize)))
                {
                    throw new XisoFormatException(
                        $"invalid TOC entry at '{path}': directory cycle detected at sector {entry.StartSector}.");
                }

                CollectJsonEntries(imageStream, imageName, path, skipSectors, entries, visitedDirectories,
                    depth + 1, ref fileCount, ref totalBytes);
            }
            else
            {
                fileCount++;
                totalBytes += entry.FileSize;
            }
        }
    }

    /// <summary>
    /// Resolves the default destination directory for one image using the same
    /// naming rules as extract/unpack: ZArchive/STFS derive a sibling directory,
    /// GOD uses its title display name and ISO/CISO/CCI derive the game stem
    /// relative to the current working directory.
    /// </summary>
    private static string DeriveExtractDestination(string source)
    {
        try
        {
            if (IsZarPath(source))
            {
                return Path.GetFullPath(DeriveZarExtractDirectory(source));
            }

            if (StfsPackage.IsStfsPackage(source))
            {
                return Path.GetFullPath(DeriveStfsExtractDirectory(source));
            }

            if (XisoImageSource.TryDetect(source, out XisoImageSourceInfo? info) && info is not null &&
                info.Format == XisoImageFormat.God)
            {
                string godName = SanitizeDefaultFileStem(info.DisplayName);
                if (godName.Length > 0)
                {
                    return Path.GetFullPath(godName);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                       ArgumentException or NotSupportedException)
        {
            // Fall back to the filename-derived stem; the actual operation
            // reports any open error.
        }

        string stem = BatchConversion.BaseName(source);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = Path.GetFileNameWithoutExtension(source);
        }

        return Path.GetFullPath(stem);
    }

    /// <summary>
    /// Resolves extraction/unpack destinations for one or more images.
    /// A single image without a template keeps the historical destination
    /// (optional base directory or derived name). Multiple images sharing an
    /// explicit base receive one folder per image; templates may contain
    /// <c>{name}</c>, <c>{stem}</c>, <c>{index}</c>, <c>{ext}</c> and
    /// <c>{format}</c> (<c>tree</c> for extraction). Duplicate, nested or
    /// existing-file destinations are rejected before any image is written.
    /// </summary>
    private static bool TryResolveExtractionDestinations(
        IReadOnlyList<string> sources,
        string? baseDestination,
        string? outputTemplate,
        out List<string?> destinations,
        out List<string> effectivePaths,
        out string? error)
    {
        destinations = new List<string?>(sources.Count);
        effectivePaths = new List<string>(sources.Count);
        error = null;

        if (outputTemplate != null)
        {
            string? templateError = BatchConversion.ValidateTemplate(outputTemplate);
            if (templateError != null)
            {
                error = templateError;
                return false;
            }
        }

        string? baseFull = null;
        if (baseDestination != null)
        {
            try
            {
                baseFull = Path.GetFullPath(baseDestination);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or PathTooLongException)
            {
                error = $"invalid destination directory {baseDestination}: {ex.Message}";
                return false;
            }
        }

        string templateBase = baseFull ?? Directory.GetCurrentDirectory();
        for (int index = 0; index < sources.Count; index++)
        {
            string source = sources[index];
            string? destination;
            if (outputTemplate != null)
            {
                try
                {
                    string expanded = BatchConversion.ExpandTemplate(outputTemplate, source, "tree", index + 1);
                    if (string.IsNullOrWhiteSpace(expanded))
                    {
                        error = $"--output-name expanded to an empty destination for {source}";
                        return false;
                    }

                    string combined = Path.IsPathRooted(expanded)
                        ? expanded
                        : Path.Combine(templateBase, expanded);
                    destination = Path.GetFullPath(combined);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or PathTooLongException)
                {
                    error = $"invalid --output-name result for {source}: {ex.Message}";
                    return false;
                }
            }
            else if (sources.Count == 1)
            {
                destination = baseFull;
            }
            else if (baseFull != null)
            {
                string folder = BatchConversion.BaseName(source);
                if (string.IsNullOrWhiteSpace(folder))
                {
                    folder = Path.GetFileNameWithoutExtension(source);
                }

                try
                {
                    destination = Path.GetFullPath(Path.Combine(baseFull, folder));
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or PathTooLongException)
                {
                    error = $"invalid extract destination for {source}: {ex.Message}";
                    return false;
                }
            }
            else
            {
                try
                {
                    destination = DeriveExtractDestination(source);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or PathTooLongException)
                {
                    error = $"invalid extract destination for {source}: {ex.Message}";
                    return false;
                }
            }

            destinations.Add(destination);
            effectivePaths.Add(destination ?? DeriveExtractDestination(source));
        }

        if (sources.Count > 1 || outputTemplate != null)
        {
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            List<string> sourceFulls = [];
            foreach (string source in sources)
            {
                try
                {
                    sourceFulls.Add(Path.GetFullPath(source));
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or PathTooLongException)
                {
                    // Missing/invalid input paths are reported by the per-image
                    // open path; they cannot collide with an output string.
                }
            }

            for (int i = 0; i < effectivePaths.Count; i++)
            {
                string path = effectivePaths[i];
                string normalized = TrimTrailingSeparators(path);
                if (!seen.Add(normalized))
                {
                    error = $"extract destinations collide on {path}; " +
                            "use --output-name with {name} or {index} to keep them distinct";
                    return false;
                }

                if (File.Exists(path))
                {
                    error = $"extract destination {path} is an existing file";
                    return false;
                }

                foreach (string sourceFull in sourceFulls)
                {
                    if (XisoPaths.AreSamePath(sourceFull, path))
                    {
                        error = $"extract destination {path} is also an input image";
                        return false;
                    }
                }

                for (int j = 0; j < i; j++)
                {
                    string other = TrimTrailingSeparators(effectivePaths[j]);
                    if (IsPathUnder(normalized, other) || IsPathUnder(other, normalized))
                    {
                        error = $"extract destinations overlap ({path} and {effectivePaths[j]}); " +
                                "choose distinct per-image folders";
                        return false;
                    }
                }
            }
        }

        return true;

        static string TrimTrailingSeparators(string path)
        {
            string root = Path.GetPathRoot(path) ?? string.Empty;
            string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return trimmed.Length < root.Length ? root : trimmed;
        }

        static bool IsPathUnder(string candidate, string parent)
        {
            if (string.Equals(candidate, parent, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string prefix = parent + Path.DirectorySeparatorChar;
            return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Executes the <c>--unpack</c> mode: unpack one or more images to destination
    /// directories (defaulting to each image's name). Returns the process exit code.
    /// </summary>
    private static int RunUnpackMode(string[] args, int optind, string? path, int? skipSectors, bool skipExisting,
        bool continueOnError, int jobs, ExtractNamePolicy namePolicy, XisoNameCharset nameCharset, string? batchDir,
        bool batchRecursive, string? outputNameTemplate, bool json, bool progressJson, string? reportJsonPath)
    {
        if (path != null)
        {
            Logger.LogErr("Error: --unpack takes the destination as an argument; -d is not used with --unpack\n");
            return 1;
        }

        List<string> sources;
        string? baseDestination = null;
        if (batchDir != null)
        {
            int extra = args.Length - optind;
            if (extra > 1)
            {
                Logger.LogErr("Error: --unpack --batch accepts at most one destination directory\n");
                return 1;
            }

            if (extra == 1)
            {
                baseDestination = args[optind];
            }

            try
            {
                sources = BatchConversion.EnumerateSources(batchDir, batchRecursive,
                    includeFirstPart: true, BatchConversion.DefaultImageExtensions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "scanning the batch directory", batchDir)}\n");
                return 1;
            }

            if (sources.Count == 0)
            {
                Logger.LogErr($"Error: no supported image files found in {batchDir}\n");
                return 1;
            }
        }
        else
        {
            if (optind >= args.Length)
            {
                PrintUsage();
                return 1;
            }

            List<string> positionals = args.Skip(optind).ToList();
            if (positionals.Count == 1)
            {
                sources = positionals;
            }
            else if (positionals.Count == 2)
            {
                // Historical CLI-012 shape: --unpack <iso> [dest]. When the
                // second argument is an existing image file rather than a
                // destination folder, treat both as inputs so multi-image
                // unpacking works without --batch.
                if (File.Exists(positionals[1]) && !Directory.Exists(positionals[1]) &&
                    (outputNameTemplate != null ||
                     XisoImageSource.HasImageSuffix(positionals[1]) ||
                     StfsPackage.IsStfsPackage(positionals[1])))
                {
                    sources = positionals;
                }
                else
                {
                    sources = [positionals[0]];
                    baseDestination = positionals[1];
                }
            }
            else if (positionals.Count > 2)
            {
                sources = positionals;
            }
            else
            {
                PrintUsage();
                return 1;
            }
        }

        if (!TryResolveExtractionDestinations(sources, baseDestination, outputNameTemplate,
                out List<string?> destinations, out List<string> effectiveDestinations, out string? destinationError))
        {
            Logger.LogErr($"Error: {destinationError}\n");
            return 1;
        }

        BatchOptions reportOptions = new()
        {
            Json = json,
            ProgressJson = progressJson,
            ReportJson = reportJsonPath,
        };

        (int ExitCode, string? Error)[] results = new (int, string?)[sources.Count];
        if (jobs > 1 && sources.Count > 1)
        {
            IReadOnlyList<CollectionJobResult<(int ExitCode, string? Error)>> runs =
                RunOrderedParallel(sources, jobs, (source, index) =>
                    UnpackOne(source, destinations[index], perImageJobs: 1));
            for (int index = 0; index < runs.Count; index++)
            {
                runs[index].Replay();
                results[index] = runs[index].Value;
            }
        }
        else
        {
            for (int index = 0; index < sources.Count; index++)
            {
                results[index] = UnpackOne(sources[index], destinations[index], jobs);
            }
        }

        int exit = 0;
        List<JsonReportItem> reportItems = new(sources.Count);
        for (int index = 0; index < sources.Count; index++)
        {
            (int exitCode, string? itemError) = results[index];
            if (exitCode != 0)
            {
                exit = exitCode;
            }

            reportItems.Add(new JsonReportItem(
                sources[index],
                effectiveDestinations[index],
                exitCode == 0 ? "ok" : "failed",
                exitCode,
                exitCode == 0 ? null : itemError ?? "failed"));
        }

        BatchConversion.WriteReport(reportOptions, "unpack", reportItems,
            reportItems.Count(static item => string.Equals(item.Status, "ok", StringComparison.Ordinal)),
            0,
            reportItems.Count(static item => !string.Equals(item.Status, "ok", StringComparison.Ordinal)),
            0, 0);
        return exit;

        (int ExitCode, string? Error) UnpackOne(string xisoPath, string? destPath, int perImageJobs)
        {
            try
            {
                if (IsZarPath(xisoPath))
                {
                    int zarRc = XisoZarchive.ExtractZar(xisoPath, destPath ?? DeriveZarExtractDirectory(xisoPath),
                        namePolicy, skipExisting, Logger.RemoveSystemUpdate, jobs: perImageJobs, ct: CollectionToken);
                    return (zarRc == 0 ? 0 : 1, zarRc == 0 ? null : "ZArchive extraction failed");
                }

                if (StfsPackage.IsStfsPackage(xisoPath))
                {
                    if (skipSectors is not null)
                    {
                        Logger.LogErr("Error: --skip-sectors is not supported for STFS packages\n");
                        return (1, "--skip-sectors is not supported for STFS packages");
                    }

                    if (continueOnError)
                    {
                        Logger.LogErr("Error: --continue-on-error is not supported for STFS packages\n");
                        return (1, "--continue-on-error is not supported for STFS packages");
                    }

                    using StfsPackage package = StfsSharp.StfsFile.OpenPackage(xisoPath);
                    ExtractStfsPackage(package, xisoPath,
                        destPath ?? DeriveStfsExtractDirectory(xisoPath), namePolicy, skipExisting);
                    return (0, null);
                }

                UnpackOptions? unpackOptions = skipExisting || continueOnError || perImageJobs > 1 ||
                                               namePolicy != ExtractNamePolicy.Reject ||
                                               nameCharset != XisoNameCharset.Latin1
                    ? new UnpackOptions
                    {
                        SkipExisting = skipExisting,
                        ContinueOnError = continueOnError,
                        MaxDegreeOfParallelism = perImageJobs,
                        NamePolicy = namePolicy,
                        NameCharset = nameCharset
                    }
                    : null;
                int result = XisoReader.UnpackImage(xisoPath, destPath, cancellationToken: CollectionToken,
                    skipSectors: skipSectors,
                    options: unpackOptions);
                return (result == 0 ? 0 : 1, result == 0 ? null : "unpack failed");
            }
            catch (ExtractErrorException ex) when (ex.ErrorCode == ExtractError.ErrIsoNoFiles)
            {
                return (0, null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UnauthorizedAccessException ex)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "unpacking the image", xisoPath)}\n");
                return (1, ex.Message);
            }
            catch (IOException ex)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "unpacking the image", xisoPath)}\n");
                return (1, ex.Message);
            }
            catch (Exception ex)
            {
                Logger.LogErr($"failed to unpack xbox iso image {xisoPath}: {ex.Message}\n");
                return (1, ex.Message);
            }
        }
    }

    private static int RunRebuildMode(string[] args, int optind, string? outputName, string? securitySectorsPath)
    {
        string? outRebuild = outputName;
        string? secPath = securitySectorsPath;
        bool assumeYes = false;
        bool assumeNo = false;
        bool allowMissingFiller = false;
        bool allowMissingSecuritySectors = false;
        bool allowMissingVideo = false;
        CliValidationFlags validation = new();
        List<string> positionals = new();
        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "-o", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--output", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: -o requires a filename\n");
                    return 1;
                }

                outRebuild = args[++i];
            }
            else if (string.Equals(a, "--security-sectors", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--sectors", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    PrintUsage();
                    return 1;
                }

                secPath = args[++i];
            }
            else if (string.Equals(a, "--allow-missing-filler", StringComparison.OrdinalIgnoreCase))
            {
                allowMissingFiller = true;
            }
            else if (string.Equals(a, "--allow-missing-security-sectors",
                         StringComparison.OrdinalIgnoreCase))
            {
                allowMissingSecuritySectors = true;
            }
            else if (string.Equals(a, "--allow-missing-video", StringComparison.OrdinalIgnoreCase))
            {
                allowMissingVideo = true;
            }
            else if (string.Equals(a, "--rebuild-mode", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: --rebuild-mode requires strict or playable\n");
                    return 1;
                }

                string mode = args[++i];
                if (string.Equals(mode, "playable", StringComparison.OrdinalIgnoreCase))
                {
                    allowMissingFiller = true;
                    allowMissingSecuritySectors = true;
                    allowMissingVideo = true;
                }
                else if (string.Equals(mode, "strict", StringComparison.OrdinalIgnoreCase))
                {
                    allowMissingFiller = false;
                    allowMissingSecuritySectors = false;
                    allowMissingVideo = false;
                }
                else
                {
                    Logger.LogErr("Error: --rebuild-mode requires strict or playable\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "--playable", StringComparison.OrdinalIgnoreCase))
            {
                allowMissingFiller = true;
                allowMissingSecuritySectors = true;
                allowMissingVideo = true;
            }
            else if (CliValidation.TryConsume(args, ref i, validation, out string? validationError))
            {
                if (validationError != null)
                {
                    Logger.LogErr(validationError);
                    return 1;
                }
            }
            else if (string.Equals(a, "-q", StringComparison.Ordinal))
            {
                Logger.Quiet = true;
            }
            else if (string.Equals(a, "-Q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = Logger.RealQuiet = true;
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
            {
                assumeYes = true;
            }
            else if (string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                assumeNo = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (string.Equals(a, "-v", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase))
            {
                Console.Write(Constants.Banner);
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for rebuild: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (positionals.Count == 0)
        {
            Logger.LogErr("Error: rebuild requires at least <xiso|game.zar> [video.iso] [filler|seed] [su...]\n");
            PrintUsage();
            return 1;
        }

        if (assumeYes && assumeNo)
        {
            Logger.LogErr("[ERROR] Cannot use both --no (-n) and --yes (-y)\n");
            return 1;
        }

        string xisoPath = positionals[0];
        string? videoPath = positionals.Count > 1 ? positionals[1] : null;
        string? fillerOrSeed = positionals.Count > 2 ? positionals[2] : null;
        string? updatePath = positionals.Count > 3 ? positionals[3] : null;

        if (positionals.Count > 4)
        {
            Logger.LogErr(
                "Error: rebuild takes at most 4 positional files: <xiso|game.zar> [video.iso] [filler|seed] [update]\n");
            return 1;
        }

        XisoSidecarDiscovery companions = XisoSidecars.Discover(xisoPath);

        // If companion paths were not provided, use the shared sibling discovery
        // rules (<name>.video.iso, <name>.filler, <name>.seed, su20076000_00000000).
        // Explicit positionals always win.
        if (videoPath == null)
        {
            if (!string.IsNullOrEmpty(companions.VideoPath))
            {
                videoPath = companions.VideoPath;
            }
            else
            {
                string dir = Path.GetDirectoryName(xisoPath) ?? ".";
                string baseName = XisoSidecars.DeriveBaseName(xisoPath);
                string candidate = Path.Combine(dir, baseName + ".video.iso");
                if (File.Exists(candidate))
                {
                    videoPath = candidate;
                }
            }
        }

        if (videoPath == null)
        {
            if (allowMissingVideo)
            {
                videoPath = string.Empty;
            }
            else
            {
                Logger.LogErr(
                    $"Error: no video partition found beside {xisoPath} (looked for <name>.video.iso); pass [video.iso] explicitly\n");
                return 1;
            }
        }

        fillerOrSeed ??= !string.IsNullOrEmpty(companions.FillerPath)
            ? companions.FillerPath
            : companions.SeedPath;
        updatePath ??= companions.UpdatePath;

        XisoRebuildOptions rebuildOptions = new()
        {
            AllowMissingFiller = allowMissingFiller,
            AllowMissingSecuritySectors = allowMissingSecuritySectors,
            AllowMissingVideo = allowMissingVideo,
        };

        string outRedump = outRebuild ?? DeriveRedumpPath(xisoPath);

        // #15 (xdvdfs #36): the output is written while the parts are read.
        string? rebuildRefusal = CliOutputGuard.CheckRebuildOutput(outRedump, secPath,
            xisoPath, videoPath, fillerOrSeed, updatePath);
        if (rebuildRefusal != null)
        {
            Logger.LogErr(rebuildRefusal);
            return 1;
        }

        if (!OverwritePrompt.ConfirmOverwrite(outRedump, assumeYes, assumeNo))
            return 1;

        try
        {
            bool ok = XisoRedump.RebuildRedump(xisoPath, videoPath, fillerOrSeed, updatePath, outRedump, secPath,
                quiet: Logger.Quiet, cancellationToken: default, rebuildOptions);
            if (!ok)
            {
                Logger.LogErr($"[ERROR] Rebuild failed for {xisoPath}\n");
                return 1;
            }

            if (allowMissingFiller)
            {
                Logger.LogErr(
                    "Warning: playable/lossy rebuild output is not Redump-verified; missing filler/security sectors were zero-filled\n");
            }

            Logger.Log($"Rebuilt {outRedump} ({new FileInfo(outRedump).Length} bytes)\n");
            if (!validation.Requested)
            {
                return 0;
            }

            Logger.Log("\n");
            return CliValidation.Run(validation, xisoPath, outRedump);
        }
        catch (Exception ex)
        {
            Logger.LogErr($"Error rebuilding: {ex.Message}\n");
            return 1;
        }
    }

    private static int RunBuildImage(string[] args, int optind)
    {
        string? specFile = null;
        List<string> mapRaw = new();
        string? metaOutput = null;
        bool dryRun = false;
        bool strictNames = false;
        ulong? fileTime = null;
        string? layoutFile = null;
        SymlinkMode symlinkMode = SymlinkMode.Follow;
        CliValidationFlags validation = new();
        List<string> positionals = new();

        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "-f", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--file", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: -f requires a filename\n");
                    return 1;
                }

                specFile = args[++i];
            }
            else if (string.Equals(a, "-m", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--map", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: -m requires a rule\n");
                    return 1;
                }

                mapRaw.Add(args[++i]);
            }
            else if (string.Equals(a, "-O", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--output", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: -O requires a path\n");
                    return 1;
                }

                metaOutput = args[++i];
            }
            else if (string.Equals(a, "-D", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--dry-run", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--dryrun", StringComparison.OrdinalIgnoreCase))
            {
                dryRun = true;
            }
            else if (string.Equals(a, "--file-time", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length ||
                    !FileTimeHelper.TryParseFileTime(args[i + 1], out ulong raw, out _))
                {
                    Logger.LogErr(
                        "Error: --file-time requires a value (ISO-8601, decimal raw, 0x hex, 'now', or '0' for deterministic images)\n");
                    return 1;
                }

                fileTime = raw;
                i++;
            }
            else if (string.Equals(a, "--deterministic", StringComparison.OrdinalIgnoreCase))
            {
                fileTime = 0;
            }
            else if (string.Equals(a, "--strict-names", StringComparison.OrdinalIgnoreCase))
            {
                strictNames = true;
            }
            else if (string.Equals(a, "--symlink-mode", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !TryParseSymlinkMode(args[i + 1], out symlinkMode))
                {
                    Logger.LogErr("Error: --symlink-mode must be follow, skip or reject\n");
                    return 1;
                }

                i++;
            }
            else if (string.Equals(a, "--layout", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                {
                    Logger.LogErr("Error: --layout requires a layout file\n");
                    return 1;
                }

                layoutFile = args[++i];
            }
            else if (CliValidation.TryConsume(args, ref i, validation, out string? validationError))
            {
                if (validationError != null)
                {
                    Logger.LogErr(validationError);
                    return 1;
                }
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (string.Equals(a, "-v", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase))
            {
                Console.Write(Constants.Banner);
                return 0;
            }
            else if (string.Equals(a, "-q", StringComparison.Ordinal))
            {
                Logger.Quiet = true;
            }
            else if (string.Equals(a, "-Q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = Logger.RealQuiet = true;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for build-image: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (specFile != null && mapRaw.Count > 0)
        {
            Logger.LogErr("Error: --file and --map are mutually exclusive\n");
            return 1;
        }

        if (specFile != null && metaOutput != null)
        {
            Logger.LogErr("Error: --file and --output are mutually exclusive (use output inside spec file)\n");
            return 1;
        }

        if (positionals.Count > 2)
        {
            Logger.LogErr("Error: build-image takes at most 2 positional arguments: [sourceDir] [output.iso]\n");
            return 1;
        }

        string sourcePathStr = positionals.Count >= 1 ? positionals[0] : Directory.GetCurrentDirectory();
        string? imagePathStr = positionals.Count >= 2 ? positionals[1] : null;

        // Resolve sourceDir and specPath candidate
        string sourceDir;
        string specPath;
        {
            bool isDir = false;
            bool isFile = false;
            try
            {
                isDir = Directory.Exists(sourcePathStr) &&
                        (File.GetAttributes(sourcePathStr) & FileAttributes.Directory) != FileAttributes.None;
            }
            catch
            {
                // ignored
            }

            try
            {
                isFile = File.Exists(sourcePathStr);
            }
            catch
            {
                // ignored
            }

            if (isDir)
            {
                sourceDir = Path.GetFullPath(sourcePathStr);
                specPath = Path.Combine(sourceDir, "xdvdfs.toml");
            }
            else if (isFile)
            {
                specPath = Path.GetFullPath(sourcePathStr);
                sourceDir = Path.GetDirectoryName(specPath) ?? Directory.GetCurrentDirectory();
            }
            else
            {
                // Non-existent path – treat as directory to be created / must exist
                sourceDir = Path.GetFullPath(sourcePathStr);
                specPath = Path.Combine(sourceDir, "xdvdfs.toml");
            }

            if (specFile != null)
                specPath = Path.GetFullPath(specFile);
        }

        List<RemapRule> rules = new();
        string? specOutput = null;

        if (mapRaw.Count > 0)
        {
            foreach (string raw in mapRaw)
            {
                if (!RemapRule.TryParse(raw, out RemapRule? r, out string? err))
                {
                    Logger.LogErr($"Error: invalid map rule \"{raw}\": {err}\n");
                    return 1;
                }

                rules.Add(r!);
            }

            specOutput = metaOutput;
        }
        else
        {
            if (File.Exists(specPath))
            {
                try
                {
                    (string? outp, List<RemapRule> parsed) = RemapFilesystem.ParseSpecFile(specPath);
                    specOutput = outp;
                    rules.AddRange(parsed);
                }
                catch (Exception ex)
                {
                    Logger.LogErr($"Error reading spec file {specPath}: {ex.Message}\n");
                    return 1;
                }
            }
        }

        if (rules.Count == 0)
        {
            Logger.LogErr("Must specify at least one map rule (via -m or xdvdfs.toml)\n");
            PrintUsage();
            return 1;
        }

        string outputIso;
        if (imagePathStr != null)
        {
            outputIso = Path.GetFullPath(imagePathStr);
        }
        else if (specOutput != null)
        {
            outputIso = Path.IsPathRooted(specOutput) ? specOutput : Path.Combine(sourceDir, specOutput);
            outputIso = Path.GetFullPath(outputIso);
        }
        else if (metaOutput != null && mapRaw.Count > 0)
        {
            outputIso = Path.IsPathRooted(metaOutput) ? metaOutput : Path.Combine(sourceDir, metaOutput);
            outputIso = Path.GetFullPath(outputIso);
        }
        else
        {
            // Default: <sourceDir>.xiso.iso sibling of sourceDir
            string trimmed = sourceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string parent = Path.GetDirectoryName(trimmed) ?? Directory.GetCurrentDirectory();
            string name = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(name)) name = "image";
            // with_extension is_dir=true logic: append .xiso.iso
            outputIso = Path.Combine(parent, name + ".xiso.iso");
            outputIso = Path.GetFullPath(outputIso);
        }

        if (dryRun)
        {
            if (validation.Requested)
            {
                Logger.LogErr("Error: --validate/--validate-checksums/--validate-strict/--validate-report " +
                              "cannot be combined with --dry-run\n");
                return 1;
            }

            try
            {
                IReadOnlyList<(string HostPath, string ImagePath)> list =
                    RemapFilesystem.DryRunRemap(sourceDir, rules, symlinkMode);
                foreach ((string host, string guest) in list)
                    Console.WriteLine($"{host} -> {guest}");
                return 0;
            }
            catch (Exception ex)
            {
                Logger.LogErr($"Dry-run failed: {ex.Message}\n");
                return 1;
            }
        }
        else
        {
            if (!Directory.Exists(sourceDir))
            {
                Logger.LogErr($"Source directory not found: {sourceDir}\n");
                return 1;
            }

            // Ensure output directory exists
            string? outDir = Path.GetDirectoryName(outputIso);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);

            XisoLayoutSpec? layout = null;
            if (layoutFile != null)
            {
                try
                {
                    layout = XisoLayoutSpec.Load(layoutFile);
                }
                catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException or ArgumentException)
                {
                    Logger.LogErr($"Error: cannot read sector layout {layoutFile}: {ex.Message}\n");
                    return 1;
                }
            }

            Logger.Log($"{Constants.Banner}");
            if (strictNames)
            {
                IReadOnlyList<(string HostPath, string ImagePath)> remapped =
                    RemapFilesystem.DryRunRemap(sourceDir, rules, symlinkMode);
                foreach ((string hostPath, string imagePath) in remapped)
                {
                    string? nameError = XisoNameRules.GetPathError(imagePath);
                    if (nameError != null)
                    {
                        Logger.LogErr($"Error: {nameError} Image path: '{imagePath}' (host: {hostPath}).\n");
                        return 1;
                    }
                }
            }

            int buildResult = RemapFilesystem.BuildImage(sourceDir, outputIso, rules, progress: null,
                ct: default, fileTime: fileTime, layout: layout, symlinkMode: symlinkMode);
            if (buildResult != 0 || !validation.Requested)
            {
                return buildResult;
            }

            Logger.Log("\n");
            XisoValidationOptions validationOptions = new()
            {
                RemapRules = rules,
                SymlinkMode = symlinkMode,
            };
            return CliValidation.Run(validation, sourceDir, outputIso, validationOptions);
        }
    }

    private static int RunImageSpec(string[] args, int optind)
    {
        if (optind >= args.Length || !string.Equals(args[optind], "from", StringComparison.OrdinalIgnoreCase))
        {
            Logger.LogErr("Error: image-spec requires 'from' subcommand\n");
            PrintUsage();
            return 1;
        }

        optind++;
        List<string> mapRaw = new();
        string? metaOutput = null;
        List<string> positionals = new();
        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "-m", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--map", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: -m requires a rule\n");
                    return 1;
                }

                mapRaw.Add(args[++i]);
            }
            else if (string.Equals(a, "-O", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--output", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: -O requires a path\n");
                    return 1;
                }

                metaOutput = args[++i];
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (string.Equals(a, "-v", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase))
            {
                Console.Write(Constants.Banner);
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for image-spec from: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (positionals.Count > 1)
        {
            Logger.LogErr("Error: image-spec from takes at most one output file\n");
            return 1;
        }

        List<RemapRule> rules = new();
        foreach (string raw in mapRaw)
        {
            if (!RemapRule.TryParse(raw, out RemapRule? r, out string? err))
            {
                Logger.LogErr($"Error: invalid map rule \"{raw}\": {err}\n");
                return 1;
            }

            rules.Add(r!);
        }

        string? outFile = positionals.Count == 1 ? positionals[0] : null;
        string toml = RemapFilesystem.GenerateSpecText(rules, metaOutput);
        if (outFile != null)
        {
            try
            {
                File.WriteAllText(outFile, toml, Encoding.UTF8);
                Logger.Log($"Wrote {outFile}\n");
            }
            catch (Exception ex)
            {
                Logger.LogErr($"Failed to write {outFile}: {ex.Message}\n");
                return 1;
            }
        }
        else
        {
            Console.Write(toml);
        }

        return 0;
    }

    private static int RunCompressMode(string[] args, int optind, string defaultFormat = "cso")
    {
        string? output = null;
        int level = 9;
        string format = defaultFormat;
        // xdvdfs compress always writes through ciso::split::SplitOutput (split point 0xffbf6000,
        // ~4 GiB). Match that by default; --ciso-split overrides the point, --ciso-split 0
        // writes a single .cso. CCI uses the same ~4 GiB default.
        long? cisoSplitBytes = CisoWriter.DefaultSplitPoint;
        long? cciSplitBytes = XisoCci.DefaultSplitBytes;
        byte version = CisoWriter.VersionLz4;
        bool assumeYes = false;
        bool assumeNo = false;
        bool cisoLevelSpecified = false;
        bool cciLevelSpecified = false;
        bool cisoVersionSpecified = false;
        bool cisoSplitSpecified = false;
        bool cciSplitSpecified = false;
        ulong? createFileTime = null;
        bool deterministic = false;
        CliValidationFlags validation = new();
        BatchOptions batch = new();
        List<string> positionals = new();

        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (BatchConversion.TryConsume(args, ref i, batch, out string? batchFlagError))
            {
                if (batchFlagError != null)
                {
                    Logger.LogErr($"Error: {batchFlagError}\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "-o", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--output", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: -o requires a filename\n");
                    return 1;
                }

                output = args[++i];
            }
            else if (string.Equals(a, "--format", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: --format requires cso or cci\n");
                    return 1;
                }

                string value = args[++i];
                if (string.Equals(value, "cso", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, "ciso", StringComparison.OrdinalIgnoreCase))
                {
                    format = "cso";
                }
                else if (string.Equals(value, "cci", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(value, "ccim", StringComparison.OrdinalIgnoreCase))
                {
                    format = "cci";
                }
                else
                {
                    Logger.LogErr("Error: --format requires cso or cci\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "--ciso-level", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "-l", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--level", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out level) ||
                    level < 0 || level > 9)
                {
                    Logger.LogErr("Error: --ciso-level requires an integer 0..9\n");
                    return 1;
                }

                cisoLevelSpecified = string.Equals(a, "--ciso-level", StringComparison.OrdinalIgnoreCase);
                i++;
            }
            else if (string.Equals(a, "--cci-level", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out level) ||
                    level < 0 || level > 12)
                {
                    Logger.LogErr("Error: --cci-level requires an integer 0..12 (10..12 = LZ4-HC)\n");
                    return 1;
                }

                cciLevelSpecified = true;
                i++;
            }
            else if (string.Equals(a, "--ciso-version", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: --ciso-version requires 1, 2 or auto\n");
                    return 1;
                }

                string v = args[++i];
                if (string.Equals(v, "1", StringComparison.OrdinalIgnoreCase))
                {
                    version = CisoWriter.VersionDeflate;
                }
                else if (string.Equals(v, "2", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(v, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    version = CisoWriter.VersionLz4;
                }
                else
                {
                    Logger.LogErr("Error: --ciso-version requires 1, 2 or auto\n");
                    return 1;
                }

                cisoVersionSpecified = true;
            }
            else if (string.Equals(a, "--ciso-split", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !long.TryParse(args[i + 1], CultureInfo.InvariantCulture, out long sb) ||
                    sb < 0)
                {
                    Logger.LogErr("Error: --ciso-split requires a non-negative integer (bytes)\n");
                    return 1;
                }

                cisoSplitBytes = sb == 0 ? null : sb;
                cisoSplitSpecified = true;
                i++;
            }
            else if (string.Equals(a, "--cci-split", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !long.TryParse(args[i + 1], CultureInfo.InvariantCulture, out long sb) ||
                    sb < 0)
                {
                    Logger.LogErr("Error: --cci-split requires a non-negative integer (bytes)\n");
                    return 1;
                }

                cciSplitBytes = sb == 0 ? null : sb;
                cciSplitSpecified = true;
                i++;
            }
            else if (string.Equals(a, "--split", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !long.TryParse(args[i + 1], CultureInfo.InvariantCulture, out long sb) ||
                    sb < 0)
                {
                    Logger.LogErr("Error: --split requires a non-negative integer (bytes)\n");
                    return 1;
                }

                cisoSplitBytes = sb == 0 ? null : sb;
                cciSplitBytes = sb == 0 ? null : sb;
                i++;
            }
            else if (string.Equals(a, "--file-time", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length &&
                    FileTimeHelper.TryParseFileTime(args[i + 1], out ulong raw, out _))
                {
                    createFileTime = raw;
                    i++;
                }
                else
                {
                    Logger.LogErr(
                        "Error: --file-time requires a value (ISO-8601, decimal raw, 0x hex, 'now', or '0' for deterministic images)\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "--deterministic", StringComparison.OrdinalIgnoreCase))
            {
                deterministic = true;
            }
            else if (CliValidation.TryConsume(args, ref i, validation, out string? validationError))
            {
                if (validationError != null)
                {
                    Logger.LogErr(validationError);
                    return 1;
                }
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
            {
                assumeYes = true;
            }
            else if (string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                assumeNo = true;
            }
            else if (string.Equals(a, "-q", StringComparison.Ordinal))
            {
                Logger.Quiet = true;
            }
            else if (string.Equals(a, "-Q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = Logger.RealQuiet = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (string.Equals(a, "-v", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase))
            {
                Console.Write(Constants.Banner);
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for compress: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (assumeYes && assumeNo)
        {
            Logger.LogErr("[ERROR] Cannot use both --no (-n) and --yes (-y)\n");
            return 1;
        }

        if (deterministic && createFileTime.HasValue && createFileTime.Value != 0)
        {
            Logger.LogErr("Error: --deterministic conflicts with an explicit non-zero --file-time\n");
            return 1;
        }

        if (deterministic)
            createFileTime = 0;

        bool cci = string.Equals(format, "cci", StringComparison.OrdinalIgnoreCase);
        int jobs = batch.JobsSpecified ? batch.Jobs : 1;

        if (cci && cisoLevelSpecified)
        {
            Logger.LogErr("Error: --ciso-level is only valid for CISO output; use --cci-level\n");
            return 1;
        }

        if (!cci && cciLevelSpecified)
        {
            Logger.LogErr("Error: --cci-level is only valid for CCI output; use --ciso-level\n");
            return 1;
        }

        if (cci && cisoVersionSpecified)
        {
            Logger.LogErr("Error: --ciso-version is only valid for CISO output\n");
            return 1;
        }

        if (cci && cisoSplitSpecified)
        {
            Logger.LogErr("Error: --ciso-split is only valid for CISO output; use --cci-split\n");
            return 1;
        }

        if (!cci && cciSplitSpecified)
        {
            Logger.LogErr("Error: --cci-split is only valid for CCI output; use --ciso-split\n");
            return 1;
        }

        string? batchError = BatchConversion.Validate(batch, allowJobsWithoutBatch: true);
        if (batchError != null)
        {
            Logger.LogErr($"Error: {batchError}\n");
            return 1;
        }

        if (batch.Directory != null)
        {
            if (positionals.Count > 0 || output != null)
            {
                Logger.LogErr("Error: --batch cannot be combined with an explicit source or output\n");
                return 1;
            }

            if (validation.ReportPath != null)
            {
                Logger.LogErr("Error: --validate-report cannot be combined with --batch\n");
                return 1;
            }

            if (createFileTime.HasValue)
            {
                Logger.LogErr("Error: --file-time/--deterministic only applies when compress packs a directory source\n");
                return 1;
            }

            batch.AssumeYes = assumeYes;
            batch.AssumeNo = assumeNo;
            return RunCompressBatch(batch, cci, level, cisoSplitBytes, cciSplitBytes, version, validation);
        }

        if (positionals.Count < 1 || positionals.Count > 2)
        {
            Logger.LogErr("Error: compress requires <source> [output.cso|output.cci]\n");
            PrintUsage();
            return 1;
        }

        // CLI-005: a positional output and -o together are ambiguous; the
        // positional used to win and -o was silently dropped.
        if (positionals.Count == 2 && output != null)
        {
            Logger.LogErr("Error: compress takes either [output] or -o <output>, not both\n");
            return 1;
        }

        string source = positionals[0];
        string? outPath = positionals.Count == 2 ? positionals[1] : output;
        long? effectiveSplit = cci ? cciSplitBytes : cisoSplitBytes;
        if (createFileTime.HasValue)
        {
            bool packsDirectory = Directory.Exists(source);
            if (packsDirectory &&
                XisoImageSource.TryDetect(source, out XisoImageSourceInfo? detectedSource) &&
                detectedSource?.Format == XisoImageFormat.God)
            {
                // A GOD .data folder is a container, not a directory to pack.
                packsDirectory = false;
            }

            if (!packsDirectory)
            {
                Logger.LogErr("Error: --file-time/--deterministic only applies when compress packs a directory source\n");
                return 1;
            }
        }

        if (StfsPackage.IsStfsPackage(source))
        {
            Logger.LogErr(
                "Error: STFS packages are not sector images; convert them to ISO first (XISOSharp convert) " +
                "or extract them (XISOSharp -x).\n");
            return 1;
        }

        // #15 (xdvdfs #36): refuse before the -y/-n prompt, not after it.
        string probeBase = outPath ?? (cci
            ? XisoCci.DeriveDefaultCciPath(source, Directory.Exists(source))
            : CisoWriter.DeriveDefaultCsoPath(source, Directory.Exists(source)));
        string? compressRefusal = CliOutputGuard.CheckImageOutput(source, probeBase);
        if (compressRefusal != null)
        {
            Logger.LogErr(compressRefusal);
            return 1;
        }

        // Resolve the path the writer will create (first split part when
        // splitting) so an existing output triggers the -y/-n prompt instead
        // of a silent overwrite.
        string containerExtension = cci ? ".cci" : ".cso";
        string probePath = probeBase;
        if (effectiveSplit.HasValue)
        {
            probePath = SplitPartPath(probeBase, containerExtension, 1);
        }
        else if (cci && !probePath.EndsWith(".cci", StringComparison.OrdinalIgnoreCase))
        {
            probePath += ".cci";
        }

        List<string> existingOutputs = effectiveSplit.HasValue
            ? FindExistingContainerParts(probeBase, containerExtension)
            : (File.Exists(probePath) ? [probePath] : []);
        if (effectiveSplit.HasValue && InputsContainAnyOutput(existingOutputs, source))
        {
            Logger.LogErr($"Error: output part is the same file as the input {source}; " +
                          "choose another name\n");
            return 1;
        }

        foreach (string existing in existingOutputs)
        {
            if (!OverwritePrompt.ConfirmOverwrite(existing, assumeYes, assumeNo))
                return 1;
        }

        if (!existingOutputs.Any(existing => XisoPaths.AreSamePath(existing, probePath)) &&
            !OverwritePrompt.ConfirmOverwrite(probePath, assumeYes, assumeNo))
        {
            return 1;
        }

        if (effectiveSplit.HasValue && existingOutputs.Count > 0)
        {
            foreach (string existing in existingOutputs)
            {
                try
                {
                    File.Delete(existing);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.LogErr($"Error compressing: cannot remove existing output {existing}: {ex.Message}\n");
                    return 1;
                }
            }
        }

        try
        {
            Logger.Log(Constants.Banner);
            int compressRc = cci
                ? XisoCci.CompressToCci(source, outPath, level, cciSplitBytes ?? 0,
                    overwrite: true, jobs: jobs, fileTime: createFileTime)
                : CisoWriter.CompressToCso(source, outPath, level, cisoSplitBytes, version, jobs,
                    fileTime: createFileTime);
            int finalRc = compressRc;
            if (compressRc == 0 && validation.Requested)
            {
                Logger.Log("\n");
                finalRc = CliValidation.Run(validation, source, probePath);
            }

            BatchConversion.WriteSingleReport(batch, "compress", source, probePath,
                finalRc == 0 ? 0 : finalRc == 2 ? 2 : 1,
                finalRc == 0 ? null : finalRc == 2 ? "validation failed" : "failed");
            return finalRc;
        }
        catch (Exception ex)
        {
            BatchConversion.WriteSingleReport(batch, "compress", source, probePath, 1, ex.Message);
            Logger.LogErr($"Error compressing: {ex.Message}\n");
            return 1;
        }
    }

    private static bool InputsContainAnyOutput(IReadOnlyList<string> outputs, string source)
    {
        if (outputs.Count == 0)
            return false;

        IReadOnlyList<string> inputs = XisoImageSource.TryDetect(source, out XisoImageSourceInfo? info) &&
                                       info is not null
            ? info.Parts
            : [source];
        for (int i = 0; i < outputs.Count; i++)
        {
            foreach (string input in inputs)
            {
                if (XisoPaths.AreSamePath(input, outputs[i]))
                    return true;
            }
        }

        return false;
    }

    private static string SplitPartBase(string output, string extension)
    {
        string full = Path.GetFullPath(output);
        return full.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            ? full[..^extension.Length]
            : full;
    }

    private static string SplitPartPath(string output, string extension, int partNumber) =>
        $"{SplitPartBase(output, extension)}.{partNumber}{extension}";

    private static List<string> FindExistingContainerParts(string output, string extension)
    {
        string fullBase = SplitPartBase(output, extension);
        string directory = Path.GetDirectoryName(fullBase) ?? ".";
        string stem = Path.GetFileName(fullBase);
        if (stem.Length == 0)
            return [];

        string prefix = stem + ".";
        List<(int Index, string Path)> found = [];
        try
        {
            foreach (string candidate in Directory.EnumerateFiles(directory))
            {
                string name = Path.GetFileName(candidate);
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Length <= prefix.Length + extension.Length) continue;

                string digits = name[prefix.Length..^extension.Length];
                if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                    index < 1)
                {
                    continue;
                }

                found.Add((index, candidate));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Treat an unreadable directory as empty; the writer reports the real error.
            return [];
        }

        found.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        return found.Select(static item => item.Path).ToList();
    }

    /// <summary>
    /// Phase 5: <c>compress --batch</c>. Converts every plain ISO in the batch
    /// directory to CISO or CCI, with the shared skip/continue/parallel and
    /// naming-template policy from <see cref="BatchConversion"/>.
    /// </summary>
    private static int RunCompressBatch(
        BatchOptions batch,
        bool cci,
        int level,
        long? cisoSplitBytes,
        long? cciSplitBytes,
        byte version,
        CliValidationFlags validation)
    {
        string format = cci ? "cci" : "cso";
        bool split = cci ? cciSplitBytes.HasValue : cisoSplitBytes.HasValue;

        List<string> sources;
        try
        {
            sources = BatchConversion.EnumerateSources(batch.Directory!, batch.Recursive,
                includeFirstPart: true, ".iso", ".xiso");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "scanning the batch directory", batch.Directory)}\n");
            return 1;
        }

        if (sources.Count == 0)
        {
            Logger.LogErr($"Error: no .iso/.xiso files found in {batch.Directory}\n");
            return 1;
        }

        Logger.Log(Constants.Banner);
        return BatchConversion.Run(
            "compress",
            batch,
            sources,
            (source, index) => BatchConversion.OutputPath(source, batch.OutputName, format, appendExtension: true, index),
            (_, output) => split
                ? ContainerSplitTargets(output, cci ? ".cci" : ".cso",
                    cci ? cciSplitBytes : cisoSplitBytes)
                : [output],
            (source, output) =>
            {
                if (split)
                {
                    foreach (string existing in FindExistingContainerParts(output, cci ? ".cci" : ".cso"))
                    {
                        if (File.Exists(existing))
                            File.Delete(existing);
                    }
                }

                return cci
                    ? XisoCci.CompressToCci(source, output, level, cciSplitBytes ?? 0, overwrite: true, jobs: 1)
                    : CisoWriter.CompressToCso(source, output, level, cisoSplitBytes, version, jobs: 1);
            },
            (source, output) =>
            {
                string extension = cci ? ".cci" : ".cso";
                IReadOnlyList<string> targets = split
                    ? ContainerSplitTargets(output, extension, cci ? cciSplitBytes : cisoSplitBytes)
                    : [output];
                foreach (string target in targets)
                {
                    if (InputsContainAnyOutput([target], source))
                    {
                        return $"Error: compress output part {target} is the same file as the input {source}; " +
                               "choose another name\n";
                    }
                }

                return null;
            },
            validation.Requested
                ? (source, output) => CliValidation.Run(validation, source,
                    split ? SplitPartPath(output, cci ? ".cci" : ".cso", 1) : output)
                : null,
            split && cci ? IsCompleteCciSplit : null);
    }

    /// <summary>
    /// Returns true when an existing split CCI set beside <paramref name="outputBase"/>
    /// covers the full logical source length. CCISharp headers only describe each
    /// part's own sectors, so a missing trailing part is detected by comparing the
    /// combined existing length with the probed source image length.
    /// </summary>
    private static bool IsCompleteCciSplit(string sourcePath, string outputBase)
    {
        if (!XisoImageSource.TryDetect(sourcePath, out XisoImageSourceInfo? sourceInfo) ||
            sourceInfo is null)
        {
            return true;
        }

        string firstPart = SplitPartPath(outputBase, ".cci", 1);
        if (!File.Exists(firstPart))
        {
            return false;
        }

        if (!XisoImageSource.TryDetect(firstPart, out XisoImageSourceInfo? existingInfo) ||
            existingInfo is null || existingInfo.Format != XisoImageFormat.SplitCci)
        {
            return false;
        }

        return existingInfo.Length == sourceInfo.Length;
    }

    private static IReadOnlyList<string> ContainerSplitTargets(string output, string extension, long? splitBytes)
    {
        int expected = 1;
        if (string.Equals(extension, ".cso", StringComparison.OrdinalIgnoreCase) && splitBytes is > 0)
        {
            expected = Math.Max(expected, ExpectedCisoSplitPartCount(output, splitBytes.Value));
        }

        List<string> targets = [];
        for (int index = 1; index <= expected; index++)
        {
            targets.Add(SplitPartPath(output, extension, index));
        }

        foreach (string existing in FindExistingContainerParts(output, extension))
        {
            if (!targets.Any(target => XisoPaths.AreSamePath(target, existing)))
                targets.Add(existing);
        }

        return targets;
    }

    private static int ExpectedCisoSplitPartCount(string output, long splitPoint)
    {
        string first = SplitPartPath(output, ".cso", 1);
        if (!File.Exists(first))
            return 1;

        try
        {
            using FileStream fs = new(first, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[(int)CisoWriter.HeaderSize];
            fs.ReadExactly(header);
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header[..4]);
            uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            ulong uncompressedSize = BinaryPrimitives.ReadUInt64LittleEndian(header[8..16]);
            uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian(header[16..20]);
            byte align = header[21];
            if (magic != CisoWriter.Magic || headerSize != CisoWriter.HeaderSize ||
                blockSize != CisoWriter.BlockSize || align > 2 || uncompressedSize > long.MaxValue)
            {
                return 1;
            }

            long blocks = (long)((uncompressedSize + blockSize - 1) / blockSize);
            long indexLength = blocks + 1;
            long lastOffset = CisoWriter.HeaderSize + ((indexLength - 1) * 4L);
            if (indexLength <= 0 || indexLength > int.MaxValue || lastOffset + 4 > fs.Length)
                return 1;

            fs.Seek(lastOffset, SeekOrigin.Begin);
            Span<byte> lastEntry = stackalloc byte[4];
            fs.ReadExactly(lastEntry);
            long totalCompressed = ((long)BinaryPrimitives.ReadUInt32LittleEndian(lastEntry)) << align;
            if (totalCompressed <= 0)
                return 1;

            long parts = (totalCompressed + splitPoint - 1) / splitPoint;
            return parts is >= 1 and <= int.MaxValue ? (int)parts : 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 1;
        }
    }

    private static int RunDecompressMode(string[] args, int optind)
    {
        string? output = null;
        bool assumeYes = false;
        bool assumeNo = false;
        ulong? createFileTime = null;
        bool deterministic = false;
        CliValidationFlags validation = new();
        BatchOptions batch = new();
        List<string> positionals = new();

        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (BatchConversion.TryConsume(args, ref i, batch, out string? batchFlagError))
            {
                if (batchFlagError != null)
                {
                    Logger.LogErr($"Error: {batchFlagError}\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "-o", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--output", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: -o requires a filename\n");
                    return 1;
                }

                output = args[++i];
            }
            else if (string.Equals(a, "--file-time", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length &&
                    FileTimeHelper.TryParseFileTime(args[i + 1], out ulong raw, out _))
                {
                    createFileTime = raw;
                    i++;
                }
                else
                {
                    Logger.LogErr(
                        "Error: --file-time requires a value (ISO-8601, decimal raw, 0x hex, 'now', or '0' for deterministic images)\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "--deterministic", StringComparison.OrdinalIgnoreCase))
            {
                deterministic = true;
            }
            else if (CliValidation.TryConsume(args, ref i, validation, out string? validationError))
            {
                if (validationError != null)
                {
                    Logger.LogErr(validationError);
                    return 1;
                }
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
            {
                assumeYes = true;
            }
            else if (string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                assumeNo = true;
            }
            else if (string.Equals(a, "-q", StringComparison.Ordinal))
            {
                Logger.Quiet = true;
            }
            else if (string.Equals(a, "-Q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = Logger.RealQuiet = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (string.Equals(a, "-v", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase))
            {
                Console.Write(Constants.Banner);
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for decompress: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (assumeYes && assumeNo)
        {
            Logger.LogErr("[ERROR] Cannot use both --no (-n) and --yes (-y)\n");
            return 1;
        }

        if (deterministic && createFileTime.HasValue && createFileTime.Value != 0)
        {
            Logger.LogErr("Error: --deterministic conflicts with an explicit non-zero --file-time\n");
            return 1;
        }

        if (deterministic)
            createFileTime = 0;

        string? batchError = BatchConversion.Validate(batch);
        if (batchError != null)
        {
            Logger.LogErr($"Error: {batchError}\n");
            return 1;
        }

        if (batch.Directory != null)
        {
            if (positionals.Count > 0 || output != null)
            {
                Logger.LogErr("Error: --batch cannot be combined with an explicit source or output\n");
                return 1;
            }

            if (validation.ReportPath != null)
            {
                Logger.LogErr("Error: --validate-report cannot be combined with --batch\n");
                return 1;
            }

            batch.AssumeYes = assumeYes;
            batch.AssumeNo = assumeNo;
            return RunDecompressBatch(batch, validation, createFileTime);
        }

        if (positionals.Count < 1 || positionals.Count > 2)
        {
            Logger.LogErr("Error: decompress requires <cso|cci|god> [output.iso]\n");
            PrintUsage();
            return 1;
        }

        // CLI-005: a positional output and -o together are ambiguous; the
        // positional used to win and -o was silently dropped.
        if (positionals.Count == 2 && output != null)
        {
            Logger.LogErr("Error: decompress takes either [output.iso] or -o <output>, not both\n");
            return 1;
        }

        string source = positionals[0];
        string? outIso = positionals.Count == 2 ? positionals[1] : output;

        if (StfsPackage.IsStfsPackage(source))
        {
            Logger.LogErr(
                "Error: STFS packages are not sector images; convert them to ISO first (XISOSharp convert) " +
                "or extract them (XISOSharp -x).\n");
            return 1;
        }

        bool isCci = Path.GetExtension(source).Equals(".cci", StringComparison.OrdinalIgnoreCase);
        bool isGod = false;
        if (XisoImageSource.TryDetect(source, out XisoImageSourceInfo? info) && info is not null)
        {
            isCci = info.Format is XisoImageFormat.Cci or XisoImageFormat.SplitCci;
            isGod = info.Format == XisoImageFormat.God;
        }

        // #15 (xdvdfs #36): refuse before the -y/-n prompt, not after it.
        string probeIso = outIso ?? (isGod
            ? DeriveGodIsoPath(source)
            : isCci
                ? XisoCci.DeriveDefaultIsoPath(source)
                : CisoReader.DeriveDefaultIsoPath(source));
        string? decompressRefusal = CliOutputGuard.CheckImageOutput(source, probeIso);
        if (decompressRefusal == null)
            decompressRefusal = CheckGodHeaderCollision(source, probeIso);
        if (decompressRefusal != null)
        {
            Logger.LogErr(decompressRefusal);
            return 1;
        }

        // Resolve the path the decompressor will write so an existing output
        // triggers the -y/-n prompt instead of a silent overwrite.
        if (!OverwritePrompt.ConfirmOverwrite(probeIso, assumeYes,
                assumeNo))
        {
            return 1;
        }

        try
        {
            Logger.Log(Constants.Banner);
            int rc = isGod
                ? DecompressGodToIso(source, probeIso)
                : isCci
                    ? XisoCci.DecompressToIso(source, outIso, overwrite: true)
                    : CisoReader.DecompressToIso(source, outIso);
            if (rc == 0 && createFileTime is { } decompressedFileTime)
                XisoReader.SetFileTime(probeIso, decompressedFileTime);
            int finalRc = rc;
            if (rc == 0 && validation.Requested)
            {
                Logger.Log("\n");
                finalRc = CliValidation.Run(validation, source, probeIso);
            }

            BatchConversion.WriteSingleReport(batch, "decompress", source, probeIso,
                finalRc == 0 ? 0 : finalRc == 2 ? 2 : 1,
                finalRc == 0 ? null : finalRc == 2 ? "validation failed" : "failed");
            return finalRc;
        }
        catch (Exception ex)
        {
            BatchConversion.WriteSingleReport(batch, "decompress", source, probeIso, 1, ex.Message);
            Logger.LogErr($"Error decompressing: {ex.Message}\n");
            return 1;
        }
    }

    /// <summary>
    /// Derives the default ISO name for a GOD container: the header title when
    /// available, otherwise the header file name (or the <c>.data</c> folder
    /// name without its suffix).
    /// </summary>
    private static string DeriveGodIsoPath(string source)
    {
        string full = Path.GetFullPath(source).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string directory = Path.GetDirectoryName(full) ?? string.Empty;
        string rawName = GodHeader.ReadTitle(full)?.TitleName ?? string.Empty;
        string name = SanitizeDefaultFileStem(rawName);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = Path.GetFileName(full);
            if (name.EndsWith(".data", StringComparison.OrdinalIgnoreCase))
                name = name[..^5];
        }

        return Path.Combine(directory, name + ".iso");
    }

    /// <summary>
    /// Reduces a title to a single safe filename stem (no separators, invalid
    /// host characters, or dot-only names) so an embedded GOD title cannot
    /// traverse outside the source directory.
    /// </summary>
    private static string SanitizeDefaultFileStem(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        HashSet<char> invalid = [.. Path.GetInvalidFileNameChars(), '/', '\\', ':', '\0'];
        StringBuilder builder = new(title.Length);
        foreach (char c in title.Trim())
        {
            builder.Append(char.IsControl(c) || invalid.Contains(c) ? '_' : c);
        }

        string sanitized = builder.ToString().Trim().TrimEnd('.');
        return sanitized is "." or ".." ? string.Empty : sanitized;
    }

    /// <summary>
    /// Refuses an output that would overwrite a GOD header or data fragment
    /// when the source was passed as its <c>.data</c> folder.
    /// </summary>
    private static string? CheckGodHeaderCollision(string source, string output)
    {
        if (!GodHeader.TryReadVolume(source, out GodVolumeInfo? volume))
            return null;

        foreach (string part in volume.Parts)
        {
            if (XisoPaths.AreSamePath(part, output))
            {
                return $"Error: output {output} is part of the GOD container; " +
                       "choose another name\n";
            }
        }

        return null;
    }

    /// <summary>
    /// Materializes a GOD/SVOD container as a plain ISO through the seekable
    /// decompressed view. The output is written to a temporary file and moved
    /// into place, so a failed copy never leaves a partial ISO.
    /// </summary>
    private static int DecompressGodToIso(string source, string output)
    {
        using Stream input = XisoImageSource.OpenRead(source);
        string fullOutput = Path.GetFullPath(output);
        string? directory = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        string temp = fullOutput + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (FileStream destination = new(
                       temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       1 << 20, FileOptions.SequentialScan))
            {
                destination.SetLength(input.Length);
                input.CopyTo(destination);
            }

            File.Move(temp, fullOutput, overwrite: true);
            return 0;
        }
        catch
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
                // Best-effort cleanup; the original error is more useful.
            }

            throw;
        }
    }

    /// <summary>
    /// Phase 5: <c>decompress --batch</c>. Converts every CISO/CCI (single or
    /// split first part) in the batch directory back to a plain ISO.
    /// </summary>
    private static int RunDecompressBatch(BatchOptions batch, CliValidationFlags validation,
        ulong? fileTime = null)
    {
        List<string> sources;
        try
        {
            sources = BatchConversion.EnumerateSources(batch.Directory!, batch.Recursive,
                includeFirstPart: true, ".cso", ".cci");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "scanning the batch directory", batch.Directory)}\n");
            return 1;
        }

        if (sources.Count == 0)
        {
            Logger.LogErr($"Error: no .cso/.cci files found in {batch.Directory}\n");
            return 1;
        }

        Logger.Log(Constants.Banner);
        return BatchConversion.Run(
            "decompress",
            batch,
            sources,
            (source, index) => BatchConversion.OutputPath(source, batch.OutputName, "iso", appendExtension: true, index),
            (_, output) => [output],
            (source, output) =>
            {
                bool isCci = Path.GetExtension(source).Equals(".cci", StringComparison.OrdinalIgnoreCase);
                if (!isCci && XisoImageSource.TryDetect(source, out XisoImageSourceInfo? info) && info is not null)
                {
                    isCci = info.Format is XisoImageFormat.Cci or XisoImageFormat.SplitCci;
                }

                int rc = isCci
                    ? XisoCci.DecompressToIso(source, output, overwrite: true)
                    : CisoReader.DecompressToIso(source, output);
                if (rc == 0 && fileTime is { } decompressedFileTime)
                    XisoReader.SetFileTime(output, decompressedFileTime);
                return rc;
            },
            CliOutputGuard.CheckImageOutput,
            validation.Requested
                ? (source, output) => CliValidation.Run(validation, source, output)
                : null);
    }

    private static bool IsZarPath(string path) =>
        Path.GetExtension(path).Equals(".zar", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns a refusal message when <paramref name="path"/> is a container the
    /// raw-sector redump modes (video/filler/seed/wipe/trim/petrify/update/ZAR)
    /// cannot process, or <c>null</c> for a plain ISO/XISO. Those modes read and
    /// write absolute sectors through a raw <see cref="FileStream"/>, so handing
    /// them a compressed or split container used to parse container bytes as an
    /// XISO and fail with a confusing TOC error (or produce garbage output).
    /// </summary>
    private static string? RedumpInputRefusal(string path)
    {
        if (XisoSplitter.IsSplitPath(path))
        {
            return $"'{path}' is a split-ISO part; join it first (XISOSharp join).";
        }

        if (IsZarPath(path))
        {
            return $"'{path}' is a ZArchive; convert it to ISO first (XISOSharp convert).";
        }

        if (StfsSharp.StfsFile.IsContainer(path))
        {
            return StfsPackage.IsStfsPackage(path)
                ? $"'{path}' is an STFS package; convert it to ISO first (XISOSharp convert) " +
                  "or extract it (XISOSharp -x)."
                : $"'{path}' is a GOD container; decompress it to ISO first (XISOSharp decompress).";
        }

        if (XisoImageSource.IsCompressedContainerPath(path))
        {
            return $"'{path}' is a compressed CISO/CCI container; decompress it first (XISOSharp decompress).";
        }

        if (!XisoImageSource.TryDetect(path, out XisoImageSourceInfo? info) || info is null)
        {
            return null;
        }

        return info.Format switch
        {
            XisoImageFormat.Iso => null,
            XisoImageFormat.SplitIso => $"'{path}' is a split-ISO part; join it first (XISOSharp join).",
            XisoImageFormat.Ciso or XisoImageFormat.SplitCiso =>
                $"'{path}' is a CISO container; decompress it first (XISOSharp decompress).",
            XisoImageFormat.Cci or XisoImageFormat.SplitCci =>
                $"'{path}' is a CCI container; decompress it first (XISOSharp decompress).",
            XisoImageFormat.God =>
                $"'{path}' is a GOD container; decompress it to ISO first (XISOSharp decompress).",
            XisoImageFormat.Zar => $"'{path}' is a ZArchive; convert it to ISO first (XISOSharp convert).",
            _ => null,
        };
    }

    private static string DeriveZarExtractDirectory(string zarPath)
    {
        string directory = Path.GetDirectoryName(zarPath) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(zarPath);
        return Path.Combine(directory, name);
    }

    private static string DeriveStfsExtractDirectory(string packagePath)
    {
        string directory = Path.GetDirectoryName(packagePath) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(packagePath);
        if (name.Length == 0)
        {
            name = Path.GetFileName(packagePath);
        }

        return Path.Combine(directory, name);
    }

    /// <summary>
    /// Runs one STFS extraction through the shared CLI progress bridge so
    /// StfsProgress events update per-file logs and totals and cancellation is
    /// observed through CollectionToken. StfsSharp's ExtractTo is whole-call,
    /// so --continue-on-error is rejected by callers and --jobs runs
    /// sequentially.
    /// </summary>
    private static void ExtractStfsPackage(StfsPackage package, string packagePath, string destination,
        ExtractNamePolicy namePolicy, bool skipExisting)
    {
        CollectionToken.ThrowIfCancellationRequested();
        Logger.Log($"extracting {Path.GetFileName(packagePath)}:\n\n");
        IProgress<ProgressInfo> logging = new StfsCliProgressReporter();
        IProgress<StfsProgress> progress = new StfsCliProgressBridge(logging);
        package.ExtractTo(destination, MapStfsNamePolicy(namePolicy), skipExisting,
            progress, warning: message => Logger.LogErr(message), ct: CollectionToken);
        CollectionToken.ThrowIfCancellationRequested();
    }

    /// <summary>Synchronous StfsProgress-to-ProgressInfo bridge for CLI extraction.</summary>
    private sealed class StfsCliProgressBridge(IProgress<ProgressInfo> inner) : IProgress<StfsProgress>
    {
        public void Report(StfsProgress value) =>
            inner.Report(new ProgressInfo(
                value.Type == StfsProgressKind.DirectoryAdded
                    ? ProgressInfoType.DirAdded
                    : ProgressInfoType.FileAdded,
                Path: value.Path,
                Sector: value.Sector,
                Size: value.Size));
    }

    /// <summary>
    /// CLI sink for STFS progress events: logs per-entry lines and updates the
    /// scoped Logger totals used by multi-image summaries.
    /// </summary>
    private sealed class StfsCliProgressReporter : IProgress<ProgressInfo>
    {
        public void Report(ProgressInfo value)
        {
            if (value.Type == ProgressInfoType.DirAdded)
            {
                if (!string.IsNullOrEmpty(value.Path))
                {
                    string display = value.Path.Replace('/', Constants.PathChar).TrimStart(Constants.PathChar);
                    Logger.Log($"creating {display}{(display.EndsWith(Constants.PathChar) ? "" : Constants.PathChar.ToString())} (0 bytes)\n");
                    Logger.Flush();
                }

                return;
            }

            if (value.Type == ProgressInfoType.FileAdded)
            {
                string display = (value.Path ?? string.Empty).Replace('/', Constants.PathChar)
                    .TrimStart(Constants.PathChar);
                Logger.Log($"extracting {display} ({value.Size} bytes) [100%]\n");
                Logger.Flush();
                Logger.RecordIsoFileWritten(value.Size);
            }
        }
    }

    private static void PrintStfsEntries(StfsPackage package, string packagePath, bool tree)
    {
        string name = Path.GetFileName(packagePath);
        Logger.Log($"{(tree ? "tree" : "listing")} {name}:\n\n");
        foreach (StfsEntry entry in package.Entries)
        {
            if (tree)
            {
                int depth = entry.Path.Count(static c => c == '/');
                Logger.Log(
                    $"{new string(' ', depth * 2)}{entry.Name}{(entry.IsDirectory ? "\\" : "")} ({entry.Size} bytes)\n");
            }
            else
            {
                Logger.Log($"{entry.Path.Replace('/', '\\')} ({entry.Size} bytes)\n");
            }
        }

        Logger.TotalFiles = package.Info.FileCount;
        Logger.TotalBytes = package.Info.TotalFileSize;
        Logger.Log($"\n{package.Info.FileCount} files in {name} total {package.Info.TotalFileSize} bytes\n");
    }

    private static void PrintZarEntries(string zarPath, bool tree, bool removeUpdate)
    {
        IReadOnlyList<ZarEntry> entries = XisoZarchive.ListZar(zarPath, removeUpdate);
        string name = Path.GetFileName(zarPath);
        Logger.Log($"{(tree ? "tree" : "listing")} {name}:\n\n");

        foreach (ZarEntry entry in entries)
        {
            if (tree)
            {
                int depth = Math.Max(0, entry.Path.Count(static c => c == '/') - 1);
                string leaf = entry.Path[(entry.Path.LastIndexOf('/') + 1)..];
                Logger.Log($"{new string(' ', depth * 2)}{leaf}{(entry.IsDirectory ? "\\" : "")} ({entry.Size} bytes)\n");
            }
            else
            {
                Logger.Log($"{entry.Path.Replace('/', '\\')} ({entry.Size} bytes)\n");
            }
        }

        long files = entries.LongCount(static entry => !entry.IsDirectory);
        ulong total = 0;
        foreach (ZarEntry entry in entries)
        {
            if (!entry.IsDirectory) total += entry.Size;
        }

        Logger.Log($"\n{files} files in {name} total {total} bytes\n");
    }

    private static int RunChecksumMode(string[] args, int optind)
    {
        bool silent = false;
        BatchOptions batch = new();
        List<string> positionals = new();

        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (BatchConversion.TryConsume(args, ref i, batch, out string? batchFlagError))
            {
                if (batchFlagError != null)
                {
                    Logger.LogErr($"Error: {batchFlagError}\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "-s", StringComparison.OrdinalIgnoreCase))
            {
                silent = true;
            }
            else if (string.Equals(a, "-q", StringComparison.Ordinal))
            {
                Logger.Quiet = true;
            }
            else if (string.Equals(a, "-Q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = Logger.RealQuiet = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (string.Equals(a, "-v", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase))
            {
                if (batch.Json) WriteJsonVersion();
                else WriteVersionInfo();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for checksum: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        string? batchError = BatchConversion.Validate(batch, allowJobsWithoutBatch: true);
        if (batchError != null)
        {
            Logger.LogErr($"Error: {batchError}\n");
            return 1;
        }

        if (batch.OutputName != null || batch.SkipExisting || batch.DeleteSource)
        {
            Logger.LogErr("Error: --output-name/--skip-existing/--delete-source are not supported with checksum\n");
            return 1;
        }

        List<string> sources;
        if (batch.Directory != null)
        {
            if (positionals.Count > 0)
            {
                Logger.LogErr("Error: --batch cannot be combined with explicit images\n");
                return 1;
            }

            try
            {
                sources = BatchConversion.EnumerateSources(batch.Directory, batch.Recursive,
                    includeFirstPart: true, BatchConversion.DefaultImageExtensions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "scanning the batch directory", batch.Directory)}\n");
                return 1;
            }

            if (sources.Count == 0)
            {
                Logger.LogErr($"Error: no supported image files found in {batch.Directory}\n");
                return 1;
            }
        }
        else
        {
            sources = positionals;
        }

        if (sources.Count == 0)
        {
            Logger.LogErr("Error: checksum requires at least one image\n");
            PrintUsage();
            return 1;
        }

        int jobs = batch.JobsSpecified ? batch.Jobs : 1;
        int exit = 0;
        List<JsonChecksum>? jsonChecksums = batch.Json || batch.ReportJson != null ? [] : null;
        List<JsonReportItem>? checksumErrors = jsonChecksums != null ? [] : null;
        bool removeUpdate = Logger.RemoveSystemUpdate;
        IReadOnlyList<CollectionJobResult<(string? Hex, string? Error)>> runs =
            RunOrderedParallel<(string? Hex, string? Error)>(sources, jobs, (iso, _) =>
            {
                try
                {
                    byte[] hash = IsZarPath(iso)
                        ? XisoChecksum.ComputeZarChecksum(iso, removeUpdate, CollectionToken)
                        : StfsPackage.IsStfsPackage(iso)
                            ? XisoChecksum.ComputeStfsChecksum(iso, CollectionToken)
                            : XisoChecksum.ComputeImageChecksum(iso, removeUpdate, CollectionToken);
                    return (Convert.ToHexString(hash).ToLowerInvariant(), null);
                }
                catch (Exception ex)
                {
                    return (null, ex.Message);
                }
            });

        for (int index = 0; index < sources.Count; index++)
        {
            CollectionJobResult<(string? Hex, string? Error)> run = runs[index];
            run.Replay();
            string iso = sources[index];
            if (run.Value.Error is not null)
            {
                Logger.LogErr($"Error checksumming {iso}: {run.Value.Error}\n");
                checksumErrors?.Add(new JsonReportItem(iso, null, "failed", 1, run.Value.Error));
                if (batch.ProgressJson)
                {
                    WriteProgressEvent(new JsonProgressEvent(1, "checksum", "item", index + 1, sources.Count,
                        iso, null, "failed", 1, run.Value.Error));
                }

                exit = 1;
                continue;
            }

            string hex = run.Value.Hex!;
            if (silent)
                Logger.Log($"{hex}\n");
            else
                Logger.Log($"{hex}\t{iso}\n");
            jsonChecksums?.Add(new JsonChecksum(iso, "sha3-256", hex));
            if (batch.ProgressJson)
            {
                WriteProgressEvent(new JsonProgressEvent(1, "checksum", "item", index + 1, sources.Count,
                    iso, null, "ok", 0));
            }
        }

        if (batch.ProgressJson)
        {
            WriteProgressEvent(new JsonProgressEvent(1, "checksum", "summary", sources.Count, sources.Count,
                Status: exit == 0 ? "ok" : "failed", ExitCode: exit == 0 ? 0 : 1));
        }

        if (jsonChecksums != null)
        {
            WriteJsonReport(new JsonChecksums(1, "checksum", jsonChecksums,
                checksumErrors is { Count: > 0 } ? checksumErrors : null), batch.Json, batch.ReportJson);
        }

        return exit;
    }

    /// <summary>
    /// <c>hash &lt;image&gt;... [--json]</c>: full logical-image CRC32/MD5/SHA-1/
    /// SHA-256/SHA3-256 in one streaming pass, through the decompressed view so
    /// ISO/CISO/CCI/split inputs agree.
    /// </summary>
    private static int RunImageHashMode(string[] args, int optind)
    {
        BatchOptions batch = new();
        List<string> positionals = new();
        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (BatchConversion.TryConsume(args, ref i, batch, out string? batchFlagError))
            {
                if (batchFlagError != null)
                {
                    Logger.LogErr($"Error: {batchFlagError}\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "-q", StringComparison.Ordinal))
            {
                Logger.Quiet = true;
            }
            else if (string.Equals(a, "-Q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = Logger.RealQuiet = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (string.Equals(a, "-v", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase))
            {
                if (batch.Json) WriteJsonVersion();
                else WriteVersionInfo();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for hash: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        string? batchError = BatchConversion.Validate(batch, allowJobsWithoutBatch: true);
        if (batchError != null)
        {
            Logger.LogErr($"Error: {batchError}\n");
            return 1;
        }

        if (batch.OutputName != null || batch.SkipExisting || batch.DeleteSource)
        {
            Logger.LogErr("Error: --output-name/--skip-existing/--delete-source are not supported with hash\n");
            return 1;
        }

        List<string> sources;
        if (batch.Directory != null)
        {
            if (positionals.Count > 0)
            {
                Logger.LogErr("Error: --batch cannot be combined with explicit images\n");
                return 1;
            }

            try
            {
                sources = BatchConversion.EnumerateSources(batch.Directory, batch.Recursive,
                    includeFirstPart: true, BatchConversion.DefaultImageExtensions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "scanning the batch directory", batch.Directory)}\n");
                return 1;
            }

            if (sources.Count == 0)
            {
                Logger.LogErr($"Error: no supported image files found in {batch.Directory}\n");
                return 1;
            }
        }
        else
        {
            sources = positionals;
        }

        if (sources.Count == 0)
        {
            Logger.LogErr("Error: hash requires at least one image\n");
            PrintUsage();
            return 1;
        }

        int jobs = batch.JobsSpecified ? batch.Jobs : 1;
        int exit = 0;
        List<JsonImageHash>? payloads = batch.Json || batch.ReportJson != null ? [] : null;
        List<JsonReportItem>? hashErrors = payloads != null ? [] : null;
        bool removeUpdate = Logger.RemoveSystemUpdate;
        IReadOnlyList<CollectionJobResult<(XisoImageHashResult? Result, string? Error)>> runs =
            RunOrderedParallel<(XisoImageHashResult? Result, string? Error)>(sources, jobs, (image, _) =>
            {
                try
                {
                    return (XisoImageHash.Compute(image, removeUpdate, CollectionToken), null);
                }
                catch (Exception ex)
                {
                    return (null, ex.Message);
                }
            });

        for (int index = 0; index < sources.Count; index++)
        {
            CollectionJobResult<(XisoImageHashResult? Result, string? Error)> run = runs[index];
            run.Replay();
            string image = sources[index];
            if (run.Value.Error is not null)
            {
                Logger.LogErr($"Error hashing {image}: {run.Value.Error}\n");
                hashErrors?.Add(new JsonReportItem(image, null, "failed", 1, run.Value.Error));
                if (batch.ProgressJson)
                {
                    WriteProgressEvent(new JsonProgressEvent(1, "hash", "item", index + 1, sources.Count,
                        image, null, "failed", 1, run.Value.Error));
                }

                exit = 1;
                continue;
            }

            XisoImageHashResult result = run.Value.Result!;
            if (!batch.Json)
            {
                Logger.Log($"{image}\n");
                Logger.Log($"  CRC32     {result.Crc32}\n");
                Logger.Log($"  MD5       {result.Md5}\n");
                Logger.Log($"  SHA-1     {result.Sha1}\n");
                Logger.Log($"  SHA-256   {result.Sha256}\n");
                Logger.Log($"  SHA3-256  {result.Sha3256}\n");
                Logger.Log($"  Bytes     {result.TotalBytes}\n");
            }

            payloads?.Add(new JsonImageHash(image, result.TotalBytes, result.Crc32, result.Md5,
                result.Sha1, result.Sha256, result.Sha3256));
            if (batch.ProgressJson)
            {
                WriteProgressEvent(new JsonProgressEvent(1, "hash", "item", index + 1, sources.Count,
                    image, null, "ok", 0));
            }
        }

        if (batch.ProgressJson)
        {
            WriteProgressEvent(new JsonProgressEvent(1, "hash", "summary", sources.Count, sources.Count,
                Status: exit == 0 ? "ok" : "failed", ExitCode: exit == 0 ? 0 : 1));
        }

        if (payloads is not null)
        {
            WriteJsonReport(new JsonImageHashes(1, "hash", payloads,
                hashErrors is { Count: > 0 } ? hashErrors : null), batch.Json, batch.ReportJson);
        }

        return exit;
    }

    /// <summary>
    /// <c>file-hashes &lt;image&gt;... [-o &lt;file&gt;] [--algorithm sha1|sha256|md5] [--json]</c>:
    /// generates the per-file hash sidecar <c>verify-hashes</c> consumes for any
    /// supported container. Multiple images, <c>--batch &lt;dir&gt;</c>,
    /// <c>--output-name</c>, <c>--skip-existing</c>, <c>--continue-on-error</c>
    /// and <c>--jobs</c> are supported for batch sidecar generation.
    /// </summary>
    private static int RunFileHashesMode(string[] args)
    {
        bool assumeYes = false;
        bool assumeNo = false;
        string? output = null;
        HashAlgorithmName algorithm = HashAlgorithmName.SHA1;
        BatchOptions batch = new();
        List<string> positionals = new();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "file-hashes", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--file-hashes", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(a, "-o", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--output", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: -o requires an output path (or '-' for stdout)\n");
                    return 1;
                }

                output = args[++i];
            }
            else if (string.Equals(a, "--algorithm", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--algo", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length ||
                    !TryParseHashAlgorithm(args[i + 1], out algorithm))
                {
                    Logger.LogErr("Error: --algorithm must be sha1, sha256 or md5\n");
                    return 1;
                }

                i++;
            }
            else if (BatchConversion.TryConsume(args, ref i, batch, out string? batchFlagError))
            {
                if (batchFlagError != null)
                {
                    Logger.LogErr($"Error: {batchFlagError}\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
            {
                assumeYes = true;
            }
            else if (string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                assumeNo = true;
            }
            else if (string.Equals(a, "-q", StringComparison.Ordinal))
            {
                Logger.Quiet = true;
            }
            else if (string.Equals(a, "-Q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = Logger.RealQuiet = true;
            }
            else if (string.Equals(a, "-v", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase))
            {
                if (batch.Json) WriteJsonVersion();
                else WriteVersionInfo();
                return 0;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for file-hashes: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (assumeYes && assumeNo)
        {
            Logger.LogErr("[ERROR] Cannot use both --no (-n) and --yes (-y)\n");
            return 1;
        }

        if (batch.DeleteSource)
        {
            Logger.LogErr("Error: --delete-source is not supported with file-hashes\n");
            return 1;
        }

        if (batch.Recursive && batch.Directory == null)
        {
            Logger.LogErr("Error: --batch-recursive requires --batch <directory>\n");
            return 1;
        }

        if (batch.OutputName != null)
        {
            string? templateError = BatchConversion.ValidateTemplate(batch.OutputName);
            if (templateError != null)
            {
                Logger.LogErr($"Error: {templateError}\n");
                return 1;
            }
        }

        List<string> sources;
        if (batch.Directory != null)
        {
            if (positionals.Count > 0)
            {
                Logger.LogErr("Error: --batch cannot be combined with explicit images\n");
                return 1;
            }

            try
            {
                sources = BatchConversion.EnumerateSources(batch.Directory, batch.Recursive,
                    includeFirstPart: true, BatchConversion.DefaultImageExtensions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "scanning the batch directory", batch.Directory)}\n");
                return 1;
            }

            if (sources.Count == 0)
            {
                Logger.LogErr($"Error: no supported image files found in {batch.Directory}\n");
                return 1;
            }
        }
        else
        {
            if (positionals.Count == 0)
            {
                Logger.LogErr("Error: file-hashes requires at least one image\n");
                PrintUsage();
                return 1;
            }

            sources = positionals;
        }

        if (output != null && !string.Equals(output, "-", StringComparison.Ordinal) && sources.Count > 1)
        {
            Logger.LogErr("Error: -o <file> accepts one image; use --output-name or --batch for multiple images\n");
            return 1;
        }

        bool batchMode = batch.Directory != null || sources.Count > 1;
        int jobs = batch.JobsSpecified ? batch.Jobs : 1;
        string algorithmName = algorithm == HashAlgorithmName.MD5
            ? "md5"
            : algorithm == HashAlgorithmName.SHA256
                ? "sha256"
                : "sha1";

        List<string?> outputPaths = new(sources.Count);
        for (int index = 0; index < sources.Count; index++)
        {
            string source = sources[index];
            string? actualOutput;
            if (sources.Count == 1 && output != null)
            {
                actualOutput = string.Equals(output, "-", StringComparison.Ordinal) ? null : output;
            }
            else if (batch.OutputName != null)
            {
                actualOutput = BatchConversion.OutputPath(source, batch.OutputName, "hash",
                    appendExtension: true, index + 1);
            }
            else if (string.Equals(output, "-", StringComparison.Ordinal))
            {
                actualOutput = null;
            }
            else
            {
                actualOutput = XisoImageSource.StripImageSuffix(source) + ".hash";
            }

            outputPaths.Add(actualOutput);
        }

        HashSet<string> seenOutputs = new(StringComparer.OrdinalIgnoreCase);
        List<string> sourceFullPaths = [];
        foreach (string source in sources)
        {
            try
            {
                sourceFullPaths.Add(Path.GetFullPath(source));
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or PathTooLongException)
            {
                // Let the per-image hash open report an invalid path.
            }
        }

        for (int index = 0; index < sources.Count; index++)
        {
            string? actualOutput = outputPaths[index];
            if (actualOutput == null)
            {
                continue;
            }

            string fullOutput;
            try
            {
                fullOutput = Path.GetFullPath(actualOutput);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or PathTooLongException)
            {
                Logger.LogErr($"Error: invalid hash output path {actualOutput}: {ex.Message}\n");
                return 1;
            }

            if (!seenOutputs.Add(fullOutput))
            {
                Logger.LogErr($"Error: file-hashes outputs collide on {actualOutput}; " +
                              "use --output-name with {name} or {index} to keep them distinct\n");
                return 1;
            }

            foreach (string inputFile in BatchConversion.SourceFiles(sources[index]))
            {
                string? guardRefusal = CliOutputGuard.CheckImageOutput(inputFile, actualOutput);
                if (guardRefusal != null)
                {
                    Logger.LogErr(guardRefusal);
                    return 1;
                }
            }

            foreach (string sourceFull in sourceFullPaths)
            {
                if (XisoPaths.AreSamePath(sourceFull, fullOutput))
                {
                    Logger.LogErr($"Error: hash output {actualOutput} is also an input image; choose another name\n");
                    return 1;
                }
            }
        }

        bool[] skip = new bool[sources.Count];
        string?[] preError = new string?[sources.Count];
        bool stopped = false;
        for (int index = 0; index < sources.Count; index++)
        {
            if (stopped)
            {
                preError[index] = "not processed";
                continue;
            }

            string? actualOutput = outputPaths[index];
            if (actualOutput == null || !File.Exists(actualOutput))
            {
                continue;
            }

            if (batch.SkipExisting)
            {
                skip[index] = true;
                continue;
            }

            if (!OverwritePrompt.ConfirmOverwrite(actualOutput, assumeYes, assumeNo))
            {
                preError[index] = "output exists";
                if (!batch.ContinueOnError)
                {
                    stopped = true;
                }
            }
        }

        (JsonFileHashes? Payload, JsonReportItem Report)[] outcomes =
            new (JsonFileHashes?, JsonReportItem)[sources.Count];

        (JsonFileHashes? Payload, JsonReportItem Report) ExecuteFileHash(int index)
        {
            string source = sources[index];
            string? actualOutput = outputPaths[index];
            if (skip[index])
            {
                return (
                    new JsonFileHashes(1, "file-hashes", source, actualOutput, algorithmName, 0, 0, [],
                        Skipped: true, Error: "output exists"),
                    new JsonReportItem(source, actualOutput, "skipped", 0, "output exists"));
            }

            if (preError[index] != null)
            {
                bool notProcessed = string.Equals(preError[index], "not processed", StringComparison.Ordinal);
                return (
                    null,
                    new JsonReportItem(source, actualOutput, notProcessed ? "not_run" : "failed",
                        notProcessed ? 0 : 1, preError[index]));
            }

            try
            {
                IReadOnlyList<FileHashEntry> entries =
                    XisoReader.ComputeFileHashSidecar(source, algorithm, CollectionToken);
                if (actualOutput is not null)
                {
                    string? directory = Path.GetDirectoryName(Path.GetFullPath(actualOutput));
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    using StreamWriter writer = new(actualOutput, false, new UTF8Encoding(false));
                    foreach (FileHashEntry entry in entries)
                    {
                        writer.Write(entry.HashHex);
                        writer.Write(' ');
                        writer.WriteLine(entry.Path);
                    }
                }

                if (!batch.Json)
                {
                    if (actualOutput is null)
                    {
                        foreach (FileHashEntry entry in entries)
                        {
                            Logger.Log($"{entry.HashHex} {entry.Path}\n");
                        }
                    }
                    else
                    {
                        Logger.Log(
                            $"Wrote {entries.Count} file hash(es) ({algorithmName}) to {actualOutput}\n");
                    }
                }

                List<JsonFileHashEntry> jsonEntries = entries
                    .Select(static entry => new JsonFileHashEntry(
                        entry.Path, entry.Size, entry.Algorithm, entry.HashHex))
                    .ToList();
                long totalBytes = entries.Sum(static entry => entry.Size);
                return (
                    new JsonFileHashes(1, "file-hashes", source, actualOutput, algorithmName,
                        entries.Count, totalBytes, jsonEntries),
                    new JsonReportItem(source, actualOutput, "ok", 0));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or
                                           NotSupportedException or ArgumentException)
            {
                Logger.LogErr($"Error hashing files in {source}: {ex.Message}\n");
                return (
                    new JsonFileHashes(1, "file-hashes", source, actualOutput, algorithmName, 0, 0, [],
                        Error: ex.Message),
                    new JsonReportItem(source, actualOutput, "failed", 1, ex.Message));
            }
        }

        if (jobs > 1 && sources.Count > 1)
        {
            IReadOnlyList<CollectionJobResult<(JsonFileHashes? Payload, JsonReportItem Report)>> runs =
                RunOrderedParallel(sources, jobs, (_, index) => ExecuteFileHash(index));
            for (int index = 0; index < runs.Count; index++)
            {
                runs[index].Replay();
                outcomes[index] = runs[index].Value;
            }
        }
        else
        {
            for (int index = 0; index < sources.Count; index++)
            {
                outcomes[index] = ExecuteFileHash(index);
                if (batchMode && !batch.ContinueOnError &&
                    string.Equals(outcomes[index].Report.Status, "failed", StringComparison.Ordinal))
                {
                    for (int rest = index + 1; rest < sources.Count; rest++)
                    {
                        outcomes[rest] = (null, new JsonReportItem(sources[rest], outputPaths[rest],
                            "not_run", 0, "not processed"));
                    }

                    break;
                }
            }
        }

        int exit = 0;
        int written = 0;
        int skippedCount = 0;
        int failed = 0;
        List<JsonReportItem> reportItems = new(sources.Count);
        List<JsonFileHashes> results = new(sources.Count);
        List<JsonReportItem> errors = [];
        int totalFileCount = 0;
        long totalBytesAll = 0;
        for (int index = 0; index < sources.Count; index++)
        {
            JsonReportItem reportItem = outcomes[index].Report;
            reportItems.Add(reportItem);
            if (outcomes[index].Payload is { } payload)
            {
                results.Add(payload);
                if (!string.Equals(reportItem.Status, "skipped", StringComparison.Ordinal))
                {
                    totalFileCount += payload.FileCount;
                    totalBytesAll += payload.TotalBytes;
                }
            }

            if (string.Equals(reportItem.Status, "ok", StringComparison.Ordinal))
            {
                written++;
            }
            else if (string.Equals(reportItem.Status, "skipped", StringComparison.Ordinal))
            {
                skippedCount++;
            }
            else if (string.Equals(reportItem.Status, "failed", StringComparison.Ordinal))
            {
                failed++;
                exit = 1;
                errors.Add(reportItem);
            }
            else if (string.Equals(reportItem.Status, "not_run", StringComparison.Ordinal))
            {
                exit = 1;
            }
        }

        if (batch.ProgressJson)
        {
            for (int index = 0; index < reportItems.Count; index++)
            {
                JsonReportItem item = reportItems[index];
                WriteProgressEvent(new JsonProgressEvent(1, "file-hashes", "item", index + 1,
                    reportItems.Count, item.Source, item.Output, item.Status, item.ExitCode, item.Error));
            }

            WriteProgressEvent(new JsonProgressEvent(1, "file-hashes", "summary",
                reportItems.Count, reportItems.Count,
                Status: exit == 0 ? "ok" : "failed", ExitCode: exit == 0 ? 0 : 1));
        }

        if (!batchMode)
        {
            if (batch.Json || batch.ReportJson != null)
            {
                JsonFileHashes payload = outcomes[0].Payload ?? new JsonFileHashes(
                    1, "file-hashes", sources[0], outputPaths[0], algorithmName, 0, 0, [],
                    Error: outcomes[0].Report.Error);
                WriteJsonReport(payload, batch.Json, batch.ReportJson);
            }
        }
        else
        {
            if (batch.Json || batch.ReportJson != null)
            {
                WriteJsonReport(new JsonFileHashesBatch(
                    1, "file-hashes", failed == 0 && exit == 0, totalFileCount, totalBytesAll, results,
                    errors.Count > 0 ? errors : null), batch.Json, batch.ReportJson);
            }

            Logger.Log($"batch file-hashes: {written} written, {skippedCount} skipped, {failed} failed\n");
        }

        return exit;
    }

    /// <summary>
    /// Strict-name preflight for create/pack: walks the host tree (never
    /// descending into directory reparse points) and fails on the first
    /// component that cannot be represented on Xbox.
    /// </summary>
    private static bool ValidateSourceNames(string directory, bool strictNames,
        XisoNameCharset nameCharset = XisoNameCharset.Latin1)
    {
        if (!strictNames)
        {
            return true;
        }

        try
        {
            string root = Path.GetFullPath(directory);
            Stack<string> pending = new();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string current = pending.Pop();
                foreach (string entry in Directory.GetFileSystemEntries(current))
                {
                    string relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                    string? error = XisoNameRules.GetPathError(relative, nameCharset);
                    if (error != null)
                    {
                        Logger.LogErr($"Error: {error} Source path: '{relative}'.\n");
                        return false;
                    }

                    FileAttributes attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.Directory) != FileAttributes.None &&
                        (attributes & FileAttributes.ReparsePoint) == FileAttributes.None)
                    {
                        pending.Push(entry);
                    }
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Logger.LogErr($"Error scanning source names in {directory}: {ex.Message}\n");
            return false;
        }
    }

    /// <summary>
    /// Name preflight for <c>--petrify</c>: validates the image's own internal
    /// paths before any skeleton is written. With <paramref name="strictNames"/>
    /// a violation fails; otherwise it warns and the skeleton is still written.
    /// </summary>
    private static bool ValidateImageNames(string imagePath, bool strictNames)
    {
        try
        {
            using XisoImage image = XisoImage.Open(imagePath);
            foreach (ExplorerNode node in image.ListFlat())
            {
                if (node.IsDirectory)
                {
                    continue;
                }

                string? error = XisoNameRules.GetPathError(node.FullPath);
                if (error == null)
                {
                    continue;
                }

                if (strictNames)
                {
                    Logger.LogErr($"Error: {error} Image path: '{node.FullPath}'.\n");
                    return false;
                }

                Logger.LogErr($"warning: {error} Image path: '{node.FullPath}'.\n");
                Logger.Warned = true;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                       NotSupportedException)
        {
            Logger.LogErr($"Error scanning image names in {imagePath}: {ex.Message}\n");
            return false;
        }
    }

    /// <summary>
    /// Parses a <c>--set-attrs</c> value: a hex/decimal byte or comma/plus/pipe
    /// separated attribute names (<c>ro</c>, <c>hid</c>, <c>sys</c>, <c>arc</c>,
    /// <c>nor</c>, <c>dir</c>).
    /// </summary>
    private static bool TryParseAttributeValue(string text, out byte attributes)
    {
        attributes = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        string trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            byte.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte hex))
        {
            attributes = hex;
            return true;
        }

        if (byte.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte dec))
        {
            attributes = dec;
            return true;
        }

        foreach (string rawToken in trimmed.Split([',', '+', '|', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            string token = rawToken.Trim();
            if (string.Equals(token, "ro", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "readonly", StringComparison.OrdinalIgnoreCase))
                attributes |= Constants.AttributeRo;
            else if (string.Equals(token, "hid", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(token, "hidden", StringComparison.OrdinalIgnoreCase))
                attributes |= Constants.AttributeHid;
            else if (string.Equals(token, "sys", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(token, "system", StringComparison.OrdinalIgnoreCase))
                attributes |= Constants.AttributeSys;
            else if (string.Equals(token, "dir", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(token, "directory", StringComparison.OrdinalIgnoreCase))
                attributes |= Constants.AttributeDir;
            else if (string.Equals(token, "arc", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(token, "archive", StringComparison.OrdinalIgnoreCase))
                attributes |= Constants.AttributeArc;
            else if (string.Equals(token, "nor", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(token, "normal", StringComparison.OrdinalIgnoreCase))
                attributes |= Constants.AttributeNor;
            else if (string.Equals(token, "none", StringComparison.OrdinalIgnoreCase))
            {
                // Leaves attributes unchanged (zero unless other tokens follow).
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseHashAlgorithm(string text, out HashAlgorithmName algorithm)
    {
        if (string.Equals(text, "sha1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, "sha-1", StringComparison.OrdinalIgnoreCase))
        {
            algorithm = HashAlgorithmName.SHA1;
            return true;
        }

        if (string.Equals(text, "sha256", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, "sha-256", StringComparison.OrdinalIgnoreCase))
        {
            algorithm = HashAlgorithmName.SHA256;
            return true;
        }

        if (string.Equals(text, "md5", StringComparison.OrdinalIgnoreCase))
        {
            algorithm = HashAlgorithmName.MD5;
            return true;
        }

        algorithm = HashAlgorithmName.SHA1;
        return false;
    }

    /// <summary>
    /// Builds the ZAR block compressor for a level. Level 6 is the format
    /// default (and stays byte-identical to the historical output); null tells
    /// the pipeline to use its shared default instance.
    /// </summary>
    private static IZarBlockCompressor? CreateZarCompressor(int level) =>
        level == 6 ? null : new ZstdCompressor(ZstdCompressionOptions.FromLevel(level));

    /// <summary>
    /// <c>verify-hashes &lt;image&gt; &lt;hash-file&gt; [--json] [--ignore-extra]</c>:
    /// compares every entry in a <c>--petrify</c>/XboxKit <c>.hash</c> sidecar
    /// with the image. Missing or mismatched files fail the command; extra image
    /// files are reported but can be ignored with <c>--ignore-extra</c>.
    /// <c>--batch &lt;dir&gt;</c> verifies each discovered image against its
    /// companion sidecar (default <c>&lt;stem&gt;.hash</c>, overridable with
    /// <c>--output-name</c>).
    /// </summary>
    private static int RunVerifyHashesMode(string[] args, int optind)
    {
        bool ignoreExtra = false;
        BatchOptions batch = new();
        List<string> positionals = new();
        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (BatchConversion.TryConsume(args, ref i, batch, out string? batchFlagError))
            {
                if (batchFlagError != null)
                {
                    Logger.LogErr($"Error: {batchFlagError}\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "--ignore-extra", StringComparison.OrdinalIgnoreCase))
            {
                ignoreExtra = true;
            }
            else if (string.Equals(a, "-q", StringComparison.Ordinal))
            {
                Logger.Quiet = true;
            }
            else if (string.Equals(a, "-Q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = Logger.RealQuiet = true;
            }
            else if (string.Equals(a, "-v", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase))
            {
                if (batch.Json) WriteJsonVersion();
                else WriteVersionInfo();
                return 0;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for verify-hashes: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (batch.DeleteSource)
        {
            Logger.LogErr("Error: --delete-source is not supported with verify-hashes\n");
            return 1;
        }

        if (batch.OutputName != null)
        {
            string? templateError = BatchConversion.ValidateTemplate(batch.OutputName);
            if (templateError != null)
            {
                Logger.LogErr($"Error: {templateError}\n");
                return 1;
            }

            if (batch.Directory == null)
            {
                Logger.LogErr("Error: --output-name requires --batch <directory> with verify-hashes\n");
                return 1;
            }
        }

        if (batch.Directory == null)
        {
            if (batch.Recursive)
            {
                Logger.LogErr("Error: --batch-recursive requires --batch <directory>\n");
                return 1;
            }

            if (batch.SkipExisting || batch.ContinueOnError)
            {
                Logger.LogErr("Error: --skip-existing/--continue-on-error require --batch <directory> with verify-hashes\n");
                return 1;
            }

            if (positionals.Count != 2)
            {
                Logger.LogErr("Error: verify-hashes requires <image> <hash-file>\n");
                PrintUsage();
                return 1;
            }

            return VerifySingle(positionals[0], positionals[1]);
        }

        if (positionals.Count > 0)
        {
            Logger.LogErr("Error: --batch cannot be combined with explicit image/hash paths\n");
            return 1;
        }

        List<string> sources;
        try
        {
            sources = BatchConversion.EnumerateSources(batch.Directory, batch.Recursive,
                includeFirstPart: true, BatchConversion.DefaultImageExtensions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "scanning the batch directory", batch.Directory)}\n");
            return 1;
        }

        if (sources.Count == 0)
        {
            Logger.LogErr($"Error: no supported image files found in {batch.Directory}\n");
            return 1;
        }

        List<string> hashFiles = new(sources.Count);
        for (int index = 0; index < sources.Count; index++)
        {
            string source = sources[index];
            string hashFile;
            if (batch.OutputName != null)
            {
                hashFile = BatchConversion.OutputPath(source, batch.OutputName, "hash",
                    appendExtension: true, index + 1);
            }
            else
            {
                hashFile = XisoImageSource.StripImageSuffix(source) + ".hash";
            }

            hashFiles.Add(hashFile);
        }

        return VerifyBatch(sources, hashFiles);

        int VerifySingle(string source, string hashFile)
        {
            int rc = VerifyOne(source, hashFile, out JsonHashVerification? payload, out JsonReportItem reportItem);
            if (batch.ProgressJson)
            {
                WriteProgressEvent(new JsonProgressEvent(1, "verify-hashes", "item", 1, 1,
                    source, hashFile, reportItem.Status, reportItem.ExitCode, reportItem.Error));
                WriteProgressEvent(new JsonProgressEvent(1, "verify-hashes", "summary", 1, 1,
                    Status: rc == 0 ? "ok" : "failed", ExitCode: rc == 0 ? 0 : 1,
                    Error: reportItem.Error));
            }

            if ((batch.Json || batch.ReportJson != null) && payload != null)
            {
                WriteJsonReport(payload, batch.Json, batch.ReportJson);
            }

            return rc;
        }

        int VerifyBatch(IReadOnlyList<string> batchSources, IReadOnlyList<string> batchHashFiles)
        {
            (JsonHashVerification? Payload, JsonReportItem Report)[] outcomes =
                new (JsonHashVerification?, JsonReportItem)[batchSources.Count];
            int jobs = batch.JobsSpecified ? batch.Jobs : 1;
            if (jobs > 1 && batchSources.Count > 1)
            {
                IReadOnlyList<CollectionJobResult<(JsonHashVerification? Payload, JsonReportItem Report)>> runs =
                    RunOrderedParallel(batchSources, jobs, (source, index) =>
                    {
                        VerifyOne(source, batchHashFiles[index], out JsonHashVerification? payload,
                            out JsonReportItem item);
                        return (payload, item);
                    });
                for (int index = 0; index < runs.Count; index++)
                {
                    runs[index].Replay();
                    outcomes[index] = runs[index].Value;
                }
            }
            else
            {
                bool stopped = false;
                for (int index = 0; index < batchSources.Count; index++)
                {
                    if (stopped)
                    {
                        outcomes[index] = (null,
                            new JsonReportItem(batchSources[index], batchHashFiles[index], "not_run", 0,
                                "not processed"));
                        continue;
                    }

                    VerifyOne(batchSources[index], batchHashFiles[index], out JsonHashVerification? payload,
                        out JsonReportItem item);
                    outcomes[index] = (payload, item);
                    if (item.ExitCode != 0 &&
                        !string.Equals(item.Status, "skipped", StringComparison.Ordinal) &&
                        !batch.ContinueOnError)
                    {
                        stopped = true;
                    }
                }
            }

            int exit = 0;
            int checkedTotal = 0;
            int matchedTotal = 0;
            int mismatchedTotal = 0;
            int missingTotal = 0;
            int extraTotal = 0;
            int passedCount = 0;
            int failedCount = 0;
            int skippedCount = 0;
            List<JsonReportItem> reportItems = new(batchSources.Count);
            List<JsonHashVerification> results = new(batchSources.Count);
            List<JsonReportItem> errors = [];
            for (int index = 0; index < outcomes.Length; index++)
            {
                JsonReportItem item = outcomes[index].Report;
                reportItems.Add(item);
                if (outcomes[index].Payload is { } payload)
                {
                    results.Add(payload);
                    checkedTotal += payload.Checked;
                    matchedTotal += payload.Matched;
                    mismatchedTotal += payload.Mismatched;
                    missingTotal += payload.Missing;
                    extraTotal += payload.Extra;
                }

                if (string.Equals(item.Status, "ok", StringComparison.Ordinal))
                {
                    passedCount++;
                }
                else if (string.Equals(item.Status, "skipped", StringComparison.Ordinal))
                {
                    skippedCount++;
                }
                else if (string.Equals(item.Status, "failed", StringComparison.Ordinal))
                {
                    failedCount++;
                    exit = 1;
                    errors.Add(item);
                }
                else if (string.Equals(item.Status, "not_run", StringComparison.Ordinal))
                {
                    exit = 1;
                }
            }

            if (batch.ProgressJson)
            {
                // Emit deterministic per-item events followed by one summary.
                for (int itemIndex = 0; itemIndex < reportItems.Count; itemIndex++)
                {
                    JsonReportItem item = reportItems[itemIndex];
                    WriteProgressEvent(new JsonProgressEvent(1, "verify-hashes", "item", itemIndex + 1,
                        reportItems.Count, item.Source, item.Output, item.Status, item.ExitCode, item.Error));
                }

                WriteProgressEvent(new JsonProgressEvent(1, "verify-hashes", "summary",
                    reportItems.Count, reportItems.Count,
                    Status: exit == 0 ? "ok" : "failed", ExitCode: exit == 0 ? 0 : 1));
            }

            bool success = failedCount == 0 && exit == 0;
            if (batch.Json || batch.ReportJson != null)
            {
                WriteJsonReport(new JsonHashVerificationBatch(
                    1, "verify-hashes", success,
                    checkedTotal, matchedTotal, mismatchedTotal, missingTotal, extraTotal,
                    results.Count, skippedCount, results, errors.Count > 0 ? errors : null),
                    batch.Json, batch.ReportJson);
            }

            if (!batch.Json)
            {
                Logger.Log($"batch verify-hashes: {passedCount} passed, {failedCount} failed, " +
                           $"{skippedCount} skipped\n");
            }

            return exit;
        }

        int VerifyOne(string source, string hashFile, out JsonHashVerification? payload,
            out JsonReportItem reportItem)
        {
            payload = null;
            if (!File.Exists(hashFile))
            {
                string message = $"Hash file not found: {hashFile}";
                if (batch.SkipExisting)
                {
                    Logger.Log($"skip: {source} ({hashFile} missing)\n");
                    payload = new JsonHashVerification(1, "verify-hashes", source, hashFile, false,
                        0, 0, 0, 0, 0, [], Skipped: true, Error: message);
                    reportItem = new JsonReportItem(source, hashFile, "skipped", 0, message);
                    return 0;
                }

                Logger.LogErr($"Error verifying hashes for {source}: {message}\n");
                payload = new JsonHashVerification(1, "verify-hashes", source, hashFile, false,
                    0, 0, 0, 0, 0, [], Error: message);
                reportItem = new JsonReportItem(source, hashFile, "failed", 1, message);
                return 1;
            }

            try
            {
                HashVerificationResult result = XisoSkeleton.VerifyHashes(source, hashFile, CollectionToken);
                bool passed = result.Mismatched == 0 && result.Missing == 0 &&
                              (ignoreExtra || result.Extra == 0);
                List<JsonHashEntry> entries = result.Entries
                    .Select(static entry => new JsonHashEntry(entry.Path, entry.Status.ToString(),
                        entry.ExpectedSha1, entry.ActualSha1, entry.Algorithm))
                    .ToList();
                payload = new JsonHashVerification(1, "verify-hashes", source, hashFile, passed,
                    result.Checked, result.Matched, result.Mismatched, result.Missing, result.Extra, entries);
                reportItem = new JsonReportItem(source, hashFile, passed ? "ok" : "failed",
                    passed ? 0 : 1, passed ? null : "hash verification failed");

                if (!batch.Json)
                {
                    Logger.Log($"verify-hashes {source} against {hashFile}:\n");
                    Logger.Log($"  Checked:    {result.Checked}\n");
                    Logger.Log($"  Matched:    {result.Matched}\n");
                    Logger.Log($"  Mismatched: {result.Mismatched}\n");
                    Logger.Log($"  Missing:    {result.Missing}\n");
                    Logger.Log($"  Extra:      {result.Extra}\n");
                    foreach (HashVerificationEntry entry in result.Entries)
                    {
                        if (entry.Status == HashVerificationStatus.Match)
                        {
                            continue;
                        }

                        Logger.Log($"  {entry.Status,-10} {entry.Algorithm,-6} {entry.Path} " +
                                   $"expected={entry.ExpectedSha1 ?? "-"} actual={entry.ActualSha1 ?? "-"}\n");
                    }

                    Logger.Log(passed ? "Result: PASS\n" : "Result: FAIL\n");
                }

                return passed ? 0 : 1;
            }
            catch (Exception ex)
            {
                Logger.LogErr($"Error verifying hashes for {source}: {ex.Message}\n");
                payload = new JsonHashVerification(1, "verify-hashes", source, hashFile, false,
                    0, 0, 0, 0, 0, [], Error: ex.Message);
                reportItem = new JsonReportItem(source, hashFile, "failed", 1, ex.Message);
                return 1;
            }
        }
    }

    /// <summary>
    /// <c>verify-dat &lt;dat&gt; &lt;image&gt;... [--json]</c>: matches images
    /// against a Redump-style XML DAT by full-image size/MD5/SHA-1/CRC32 and
    /// reports verified, ambiguous and missing entries. Supports directory
    /// expansion (<c>--recursive</c>/legacy <c>--batch</c>), directory batch
    /// mode (<c>--batch &lt;dir&gt;</c>), <c>--batch-recursive</c>, parallel
    /// <c>--jobs</c> and <c>--continue-on-error</c>.
    /// </summary>
    private static int RunVerifyDatMode(string[] args, int optind)
    {
        bool recursive = false;
        BatchOptions batch = new();
        List<string> positionals = [];
        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--batch", StringComparison.OrdinalIgnoreCase))
            {
                // Preserve the historical boolean `--batch` alias for
                // `--recursive` while accepting the common `--batch <dir>`
                // directory form when the next token is an existing folder.
                if (i + 1 < args.Length && !args[i + 1].StartsWith('-') &&
                    Directory.Exists(args[i + 1]))
                {
                    batch.Directory = args[++i];
                }
                else
                {
                    recursive = true;
                }
            }
            else if (string.Equals(a, "--batch-recursive", StringComparison.OrdinalIgnoreCase))
            {
                batch.Recursive = true;
                recursive = true;
            }
            else if (string.Equals(a, "-r", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--recursive", StringComparison.OrdinalIgnoreCase))
            {
                recursive = true;
            }
            else if (BatchConversion.TryConsume(args, ref i, batch, out string? batchFlagError))
            {
                if (batchFlagError != null)
                {
                    Logger.LogErr($"Error: {batchFlagError}\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "-q", StringComparison.Ordinal))
            {
                Logger.Quiet = true;
            }
            else if (string.Equals(a, "-Q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = Logger.RealQuiet = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (string.Equals(a, "-v", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase))
            {
                if (batch.Json) WriteJsonVersion();
                else WriteVersionInfo();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for verify-dat: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (batch.DeleteSource || batch.OutputName != null || batch.SkipExisting)
        {
            Logger.LogErr("Error: --output-name/--skip-existing/--delete-source are not supported with verify-dat\n");
            return 1;
        }

        if (batch.Directory != null)
        {
            if (positionals.Count != 1)
            {
                Logger.LogErr("Error: verify-dat --batch <dir> requires exactly one <dat> argument\n");
                PrintUsage();
                return 1;
            }
        }
        else if (positionals.Count < 2)
        {
            Logger.LogErr("Error: verify-dat requires <dat> <image>... (at least one image)\n");
            PrintUsage();
            return 1;
        }

        string datPath = positionals[0];
        List<string> images;
        try
        {
            if (batch.Directory != null)
            {
                images = BatchConversion.EnumerateSources(batch.Directory, batch.Recursive,
                    includeFirstPart: true, BatchConversion.DefaultImageExtensions);
            }
            else
            {
                images = ExpandVerifyDatInputs(positionals.Skip(1).ToList(), recursive || batch.Recursive);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Logger.LogErr($"Error expanding image inputs: {ex.Message}\n");
            return 1;
        }

        if (images.Count == 0)
        {
            Logger.LogErr("Error: verify-dat found no image files to verify\n");
            return 1;
        }

        try
        {
            IReadOnlyList<DatRom> roms = XisoDat.Parse(datPath, CollectionToken);
            int jobs = batch.JobsSpecified ? batch.Jobs : 1;
            IReadOnlyList<CollectionJobResult<(DatImageMatch? Match, string? Error)>> runs =
                RunOrderedParallel<(DatImageMatch? Match, string? Error)>(images, jobs, (image, _) =>
                {
                    try
                    {
                        DatVerificationResult single = XisoDat.Verify(roms, datPath, [image], CollectionToken);
                        return (single.Images.Count > 0 ? single.Images[0] : null, null);
                    }
                    catch (Exception ex)
                    {
                        return (null, ex.Message);
                    }
                });

            List<DatImageMatch> matches = new(images.Count);
            List<JsonReportItem> errors = [];
            for (int index = 0; index < images.Count; index++)
            {
                CollectionJobResult<(DatImageMatch? Match, string? Error)> run = runs[index];
                run.Replay();
                string image = images[index];
                if (run.Value.Error is not null)
                {
                    Logger.LogErr($"Error verifying {image}: {run.Value.Error}\n");
                    errors.Add(new JsonReportItem(image, null, "failed", 1, run.Value.Error));
                    if (batch.ProgressJson)
                    {
                        WriteProgressEvent(new JsonProgressEvent(1, "verify-dat", "item", index + 1,
                            images.Count, image, null, "failed", 1, run.Value.Error));
                    }

                    if (!batch.ContinueOnError)
                    {
                        // Without --continue-on-error the historical behavior
                        // stops at the first unreadable image.
                        break;
                    }

                    continue;
                }

                if (run.Value.Match is { } match)
                {
                    matches.Add(match);
                }

                if (batch.ProgressJson)
                {
                    WriteProgressEvent(new JsonProgressEvent(1, "verify-dat", "item", index + 1,
                        images.Count, image, null, "ok", 0));
                }
            }

            HashSet<DatRom> matchedRoms = [];
            foreach (DatImageMatch match in matches)
            {
                foreach (DatRom rom in match.Matches)
                {
                    matchedRoms.Add(rom);
                }
            }

            List<DatRom> missing = roms.Where(rom => !matchedRoms.Contains(rom)).ToList();
            DatVerificationResult result = new(datPath, matches, missing);
            int exit = errors.Count == 0 && result.Passed ? 0 : 1;

            if (batch.ProgressJson)
            {
                WriteProgressEvent(new JsonProgressEvent(1, "verify-dat", "summary", images.Count,
                    images.Count, Status: exit == 0 ? "ok" : "failed", ExitCode: exit));
            }

            if (batch.Json || batch.ReportJson != null)
            {
                WriteJsonReport(new JsonDatVerification(
                    1,
                    "verify-dat",
                    datPath,
                    result.Passed && errors.Count == 0,
                    result.Verified,
                    result.Missing,
                    result.Ambiguous,
                    result.NotInDat,
                    result.Images.Count,
                    result.Images.Select(static image => new JsonDatImage(
                        image.ImagePath,
                        image.Status.ToString(),
                        image.Size,
                        image.Md5,
                        image.Sha1,
                        image.Crc,
                        image.Matches.Select(static rom => new JsonDatRom(
                            rom.GameName, rom.Name, rom.Size, rom.Md5, rom.Sha1, rom.Crc)).ToList()))
                        .ToList(),
                    result.MissingRoms.Select(static rom => new JsonDatRom(
                        rom.GameName, rom.Name, rom.Size, rom.Md5, rom.Sha1, rom.Crc)).ToList(),
                    errors.Count > 0 ? errors : null), batch.Json, batch.ReportJson);
            }
            else
            {
                Logger.Log($"verify-dat {datPath}:\n");
                foreach (DatImageMatch image in result.Images)
                {
                    string status = image.Status switch
                    {
                        DatMatchStatus.Verified => "VERIFIED",
                        DatMatchStatus.Ambiguous => "AMBIGUOUS",
                        _ => "NOT IN DAT",
                    };
                    Logger.Log($"  {status,-10} {image.ImagePath}\n");
                    foreach (DatRom rom in image.Matches)
                    {
                        string game = string.IsNullOrEmpty(rom.GameName) ? rom.Name : rom.GameName;
                        Logger.Log($"             {game} ({rom.Name}, {rom.Size} bytes)\n");
                    }
                }

                foreach (DatRom rom in result.MissingRoms)
                {
                    string game = string.IsNullOrEmpty(rom.GameName) ? rom.Name : rom.GameName;
                    Logger.Log($"  MISSING    {game} ({rom.Name}, {rom.Size} bytes)\n");
                }

                Logger.Log(
                    $"  Summary:   {result.Verified} verified, {result.Ambiguous} ambiguous, " +
                    $"{result.NotInDat} not in DAT, {result.Missing} DAT entr(y/ies) missing\n");
                Logger.Log(exit == 0 ? "Result: PASS\n" : "Result: FAIL\n");
            }

            return exit;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or
                                       ArgumentException or NotSupportedException or System.Xml.XmlException)
        {
            Logger.LogErr($"Error verifying DAT: {HostIoDiagnostics.Describe(ex, "reading the DAT", datPath)}\n");
            return 1;
        }
    }

    /// <summary>
    /// Expands <c>verify-dat</c> image/directory inputs for legacy directory
    /// scanning. Explicit files stay in order; GOD data directories remain one
    /// image; other directories scan supported container extensions through
    /// <see cref="BatchConversion.EnumerateSources"/> when <paramref name="recursive"/>
    /// is set.
    /// </summary>
    private static List<string> ExpandVerifyDatInputs(IReadOnlyList<string> inputs, bool recursive)
    {
        List<string> expanded = [];
        foreach (string input in inputs)
        {
            if (File.Exists(input))
            {
                expanded.Add(input);
                continue;
            }

            if (!Directory.Exists(input))
            {
                // Preserve missing paths so verification reports the natural error.
                expanded.Add(input);
                continue;
            }

            if (!recursive)
            {
                throw new ArgumentException(
                    $"'{input}' is a directory; pass --recursive/--batch to scan it.", nameof(inputs));
            }

            if (GodHeader.TryReadVolume(input, out _))
            {
                expanded.Add(input);
                continue;
            }

            expanded.AddRange(BatchConversion.EnumerateSources(input, recursive: true,
                includeFirstPart: true, BatchConversion.DefaultImageExtensions));
        }

        return expanded;
    }

    /// <summary>
    /// <c>title-info &lt;image&gt; [--json]</c>: finds the root
    /// <c>default.xbe</c>/<c>default.xex</c>/<c>default_mp.xbe</c> and reports
    /// the available title name, title ID, region, disc and version fields.
    /// </summary>
    private static int RunTitleInfoMode(string[] args, int optind)
    {
        bool json = false;
        List<string> positionals = new();
        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase))
            {
                json = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for title-info: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (positionals.Count != 1)
        {
            Logger.LogErr("Error: title-info requires exactly one image\n");
            PrintUsage();
            return 1;
        }

        try
        {
            if (GodHeader.IsGodContainer(positionals[0]))
            {
                if (!GodHeader.TryReadTitle(positionals[0], out GodTitleInfo? god))
                {
                    Logger.LogErr($"Error: {positionals[0]} is a GOD container but its XContent " +
                                  "header has no readable title block\n");
                    return 1;
                }

                XexTitleInfo? godXex = TryReadEmbeddedXex(positionals[0]);
                string godTitle = string.IsNullOrEmpty(god.TitleName)
                    ? godXex?.TitleName ?? string.Empty
                    : god.TitleName;
                if (json)
                {
                    WriteJson(new JsonGodTitleInfo(1, "title-info", positionals[0], "god",
                        god.HeaderPath, godTitle, god.TitleId, god.TitleIdHex,
                        god.DiscNumber, god.DiscCount,
                        XexPath: godXex?.XexPath,
                        Publisher: godXex?.Publisher,
                        Developer: godXex?.Developer,
                        Genre: godXex?.Genre,
                        Description: godXex?.Description,
                        HasThumbnail: godXex?.HasThumbnail));
                }
                else
                {
                    Logger.Log($"Title:          {godTitle}\n");
                    Logger.Log($"Title ID:       {god.TitleIdHex}\n");
                    Logger.Log($"Disc number:    {god.DiscNumber}\n");
                    Logger.Log($"Disc count:     {god.DiscCount}\n");
                    Logger.Log($"GOD header:     {god.HeaderPath}\n");
                    PrintXexTitleFields(godXex);
                }

                return 0;
            }

            if (StfsHeader.TryReadTitle(positionals[0], out StfsTitleInfo? stfs))
            {
                string kind = stfs.Kind == StfsPackageKind.Xbla ? "xbla" : "xblig";
                XexTitleInfo? stfsXex = TryReadStfsXex(positionals[0]);
                string stfsTitle = string.IsNullOrEmpty(stfs.TitleName)
                    ? stfsXex?.TitleName ?? string.Empty
                    : stfs.TitleName;
                if (json)
                {
                    WriteJson(new JsonStfsTitleInfo(1, "title-info", positionals[0], kind,
                        stfs.PackagePath, stfsTitle, stfs.TitleId, stfs.TitleIdHex,
                        stfs.DiscNumber, stfs.DiscCount, stfs.ContentType,
                        XexPath: stfsXex?.XexPath,
                        Publisher: stfsXex?.Publisher,
                        Developer: stfsXex?.Developer,
                        Genre: stfsXex?.Genre,
                        Description: stfsXex?.Description,
                        HasThumbnail: stfsXex?.HasThumbnail));
                }
                else
                {
                    Logger.Log($"Title:          {stfsTitle}\n");
                    Logger.Log($"Title ID:       {stfs.TitleIdHex}\n");
                    Logger.Log($"Disc number:    {stfs.DiscNumber}\n");
                    Logger.Log($"Disc count:     {stfs.DiscCount}\n");
                    Logger.Log($"Package:        {kind.ToUpperInvariant()}\n");
                    Logger.Log($"Package path:   {stfs.PackagePath}\n");
                    Logger.Log($"Content type:   0x{stfs.ContentType:X8}\n");
                    PrintXexTitleFields(stfsXex);
                }

                return 0;
            }

            if (StfsHeader.IsStfsPackage(positionals[0]))
            {
                Logger.LogErr($"Error: {positionals[0]} is an STFS package but its XContent " +
                              "header has no readable title block\n");
                return 1;
            }

            TitleInfo? title = XisoReader.GetTitleInfo(positionals[0]);
            if (title is null)
            {
                Logger.LogErr($"Error: no root default.xbe, default.xex or default_mp.xbe with readable " +
                              $"title metadata in {positionals[0]}\n");
                return 1;
            }

            if (json)
            {
                if (title.Kind == TitleKind.Xex && title.Xex is not null)
                {
                    WriteJson(new JsonTitleInfo(1, "title-info", positionals[0], title.XbePath,
                        title.TitleName, title.TitleId, title.TitleIdHex, title.GameRegion,
                        title.GameRegionName, title.DiskNumber, title.Version,
                        Kind: "xex",
                        XexPath: title.Xex.XexPath,
                        Publisher: title.Xex.Publisher,
                        Developer: title.Xex.Developer,
                        Genre: title.Xex.Genre,
                        Description: title.Xex.Description,
                        HasThumbnail: title.Xex.HasThumbnail,
                        DiscCount: title.Xex.Info.DiscCount));
                }
                else
                {
                    WriteJson(new JsonTitleInfo(1, "title-info", positionals[0], title.XbePath,
                        title.TitleName, title.TitleId, title.TitleIdHex, title.GameRegion,
                        title.GameRegionName, title.DiskNumber, title.Version, Kind: "xbe"));
                }
            }
            else if (title.Kind == TitleKind.Xex && title.Xex is not null)
            {
                Logger.Log($"Title:          {title.TitleName}\n");
                Logger.Log($"Title ID:       {title.TitleIdHex}\n");
                Logger.Log($"Region:         {title.GameRegionName} (0x{title.GameRegion:X8})\n");
                Logger.Log($"Disc number:    {title.DiskNumber}/{title.Xex.Info.DiscCount}\n");
                Logger.Log($"Version:        0x{title.Version:X8}\n");
                Logger.Log($"XEX:            {title.XbePath}\n");
                if (!string.IsNullOrEmpty(title.Xex.Publisher))
                    Logger.Log($"Publisher:      {title.Xex.Publisher}\n");
                if (!string.IsNullOrEmpty(title.Xex.Developer))
                    Logger.Log($"Developer:      {title.Xex.Developer}\n");
                if (!string.IsNullOrEmpty(title.Xex.Genre))
                    Logger.Log($"Genre:          {title.Xex.Genre}\n");
                if (!string.IsNullOrEmpty(title.Xex.Description))
                    Logger.Log($"Description:    {title.Xex.Description}\n");
                if (title.Xex.HasThumbnail)
                    Logger.Log("Thumbnail:      present\n");
            }
            else
            {
                Logger.Log($"Title:          {title.TitleName}\n");
                Logger.Log($"Title ID:       {title.TitleIdHex}\n");
                Logger.Log($"Region:         {title.GameRegionName} (0x{title.GameRegion:X8})\n");
                Logger.Log($"Disc number:    {title.DiskNumber}\n");
                Logger.Log($"Version:        0x{title.Version:X8}\n");
                Logger.Log($"XBE:            {title.XbePath}\n");
            }

            return 0;
        }
        catch (Exception ex)
        {
            Logger.LogErr($"Error reading title info from {positionals[0]}: {ex.Message}\n");
            return 1;
        }
    }

    /// <summary>
    /// <c>stfs-info &lt;package&gt; [--validate] [--json]</c>: reports
    /// <c>StfsPackageInfo</c> layout fields, XContent title metadata and an
    /// optional structured <c>StfsValidationReport</c>.
    /// </summary>
    private static int RunStfsInfoMode(string[] args, int optind)
    {
        bool json = false;
        bool validate = false;
        List<string> positionals = [];
        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase))
            {
                json = true;
            }
            else if (string.Equals(a, "--validate", StringComparison.OrdinalIgnoreCase))
            {
                validate = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for stfs-info: {a}\n");
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (positionals.Count != 1)
        {
            Logger.LogErr("Error: stfs-info requires exactly one STFS package path\n");
            PrintUsage();
            return 1;
        }

        string source = positionals[0];
        try
        {
            if (!StfsPackage.IsStfsPackage(source))
            {
                Logger.LogErr($"Error: {source} is not an STFS package (use god-info for a GOD/SVOD container)\n");
                return 1;
            }

            using StfsPackage package = StfsSharp.StfsFile.OpenPackage(source);
            StfsPackageInfo info = package.Info;
            StfsValidationReport? report = validate ? package.Validate(CollectionToken) : null;
            string kind = info.Kind == StfsPackageKind.Xbla ? "xbla" : "xblig";

            if (json)
            {
                WriteJson(new JsonStfsInfo(
                    1, "stfs-info", source, kind, info.PackagePath,
                    info.TitleName, info.TitleId, info.TitleIdHex,
                    info.DiscNumber, info.DiscCount, info.ContentType,
                    info.PackageLength, info.HeaderSize, info.FirstBlockOffset,
                    info.TotalBlockCount, info.FreeBlockCount,
                    info.FileTableBlockCount, info.FileTableBlockNumber, info.IsReadOnlyFormat,
                    info.FileCount, info.DirectoryCount, info.TotalFileSize,
                    report is null ? null : ToJsonStfsValidation(report)));
            }
            else
            {
                Logger.Log($"STFS package:   {source}\n");
                Logger.Log($"Kind:           {kind.ToUpperInvariant()}\n");
                Logger.Log($"Title:          {info.TitleName}\n");
                Logger.Log($"Title ID:       {info.TitleIdHex}\n");
                Logger.Log($"Disc number:    {info.DiscNumber}/{info.DiscCount}\n");
                Logger.Log($"Content type:   0x{info.ContentType:X8}\n");
                Logger.Log($"Package path:   {info.PackagePath}\n");
                Logger.Log($"Package size:   {info.PackageLength}\n");
                Logger.Log($"Header size:    {info.HeaderSize}\n");
                Logger.Log($"First block:    {info.FirstBlockOffset}\n");
                Logger.Log($"Blocks:         {info.TotalBlockCount} total, {info.FreeBlockCount} free\n");
                Logger.Log($"File table:     block {info.FileTableBlockNumber}, {info.FileTableBlockCount} block(s)\n");
                Logger.Log($"Read-only format: {(info.IsReadOnlyFormat ? "yes" : "no")}\n");
                Logger.Log($"Files/directories: {info.FileCount} file(s), {info.DirectoryCount} directory(ies)\n");
                Logger.Log($"Total file size: {info.TotalFileSize}\n");
                if (report is not null)
                {
                    PrintStfsValidation(report);
                }
            }

            return report?.IsValid == false ? 1 : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                       ArgumentException or NotSupportedException)
        {
            Logger.LogErr($"Error reading STFS layout from {source}: {ex.Message}\n");
            return 1;
        }
    }

    /// <summary>
    /// <c>god-info &lt;header-or-data-dir&gt; [--json]</c>: reports
    /// <c>GodVolumeInfo</c> layout fields, fragment list and optional
    /// <c>GodTitleInfo</c> metadata.
    /// </summary>
    private static int RunGodInfoMode(string[] args, int optind)
    {
        bool json = false;
        List<string> positionals = [];
        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase))
            {
                json = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for god-info: {a}\n");
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (positionals.Count != 1)
        {
            Logger.LogErr("Error: god-info requires exactly one GOD/SVOD header or .data directory\n");
            PrintUsage();
            return 1;
        }

        string source = positionals[0];
        try
        {
            if (!GodHeader.TryReadVolume(source, out GodVolumeInfo? volume))
            {
                Logger.LogErr($"Error: {source} is not a GOD/SVOD container\n");
                return 1;
            }

            GodTitleInfo? title = GodHeader.TryReadTitle(volume.HeaderPath, out GodTitleInfo? parsedTitle)
                ? parsedTitle
                : null;
            List<string> parts = volume.Parts.ToList();
            if (json)
            {
                WriteJson(new JsonGodInfo(
                    1, "god-info", source, volume.HeaderPath, volume.DataDirectory,
                    volume.DataFileCount, volume.StartingBlock, volume.DataBlockCount,
                    volume.EnhancedGdf, volume.Length, parts,
                    title is null
                        ? null
                        : new JsonGodVolumeTitle(title.HeaderPath, title.TitleName, title.TitleId,
                            title.TitleIdHex, title.DiscNumber, title.DiscCount)));
            }
            else
            {
                Logger.Log($"GOD header:     {volume.HeaderPath}\n");
                Logger.Log($"Data directory: {volume.DataDirectory}\n");
                Logger.Log($"Data files:     {volume.DataFileCount}\n");
                Logger.Log($"Starting block: {volume.StartingBlock}\n");
                Logger.Log($"Data blocks:    {volume.DataBlockCount}\n");
                Logger.Log($"Enhanced GDF:   {(volume.EnhancedGdf ? "yes" : "no")}\n");
                Logger.Log($"Length:         {volume.Length} bytes\n");
                Logger.Log($"Parts:          {parts.Count}\n");
                foreach (string part in parts)
                {
                    Logger.Log($"  {part}\n");
                }

                if (title is not null)
                {
                    Logger.Log($"Title:          {title.TitleName}\n");
                    Logger.Log($"Title ID:       {title.TitleIdHex}\n");
                    Logger.Log($"Disc number:    {title.DiscNumber}/{title.DiscCount}\n");
                }
            }

            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                       ArgumentException or NotSupportedException)
        {
            Logger.LogErr($"Error reading GOD layout from {source}: {ex.Message}\n");
            return 1;
        }
    }

    /// <summary>
    /// <c>xrd &lt;image&gt; [-o &lt;out.xrd&gt;] [--json] [--validate]</c> or
    /// <c>--xrd &lt;out.xrd&gt; &lt;image&gt;</c>: generates SabreTools-compatible
    /// XRD metadata from an Xbox/Xbox 360 image.
    /// </summary>
    private static int RunXrdMode(string[] args)
    {
        bool json = false;
        bool validate = false;
        bool assumeYes = false;
        bool assumeNo = false;
        string? output = null;
        List<string> inputs = [];
        int start = 1;
        if (string.Equals(args[0], "--xrd", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length < 2)
            {
                Logger.LogErr("Error: --xrd requires <out.xrd> <image>\n");
                PrintUsage();
                return 1;
            }

            output = args[1];
            start = 2;
        }

        for (int i = start; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "-o", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--output", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: xrd -o requires an output path\n");
                    return 1;
                }

                output = args[++i];
            }
            else if (string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase))
            {
                json = true;
            }
            else if (string.Equals(a, "--validate", StringComparison.OrdinalIgnoreCase))
            {
                validate = true;
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
            {
                assumeYes = true;
            }
            else if (string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                assumeNo = true;
            }
            else if (string.Equals(a, "-q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = true;
            }
            else if (string.Equals(a, "-Q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = Logger.RealQuiet = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for xrd: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                inputs.Add(a);
            }
        }

        if (inputs.Count == 0)
        {
            Logger.LogErr("Error: xrd requires at least one image\n");
            PrintUsage();
            return 1;
        }

        if (output != null && inputs.Count != 1)
        {
            Logger.LogErr("Error: -o/--output with xrd requires exactly one input image\n");
            return 1;
        }

        if (assumeYes && assumeNo)
        {
            Logger.LogErr("[ERROR] Cannot use both --no (-n) and --yes (-y)\n");
            return 1;
        }

        int exit = 0;
        foreach (string input in inputs)
        {
            string outPath = output ?? XisoImageSource.StripImageSuffix(input) + ".xrd";
            if (XisoPaths.AreSamePath(input, outPath))
            {
                Logger.LogErr($"Error: XRD output {outPath} is the same file as the input; choose another name\n");
                exit = 1;
                continue;
            }

            if (!OverwritePrompt.ConfirmOverwrite(outPath, assumeYes, assumeNo))
            {
                exit = 1;
                continue;
            }

            try
            {
                XisoXrdDocument document = XisoXrd.Build(input, new XisoXrdOptions
                {
                    CancellationToken = CollectionToken,
                });
                byte[] bytes = XisoXrd.Serialize(document);
                XisoXrdValidationResult validation = XisoXrd.Validate(bytes);
                if (validate && !validation.IsValid)
                {
                    Logger.LogErr(
                        $"Error: generated XRD failed validation: {string.Join("; ", validation.Issues)}\n");
                    exit = 1;
                    continue;
                }

                string? directory = Path.GetDirectoryName(Path.GetFullPath(outPath));
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                string temp = outPath + ".tmp";
                try
                {
                    File.WriteAllBytes(temp, bytes);
                    File.Move(temp, outPath, overwrite: true);
                }
                catch
                {
                    try
                    {
                        if (File.Exists(temp)) File.Delete(temp);
                    }
                    catch
                    {
                        // Best effort cleanup.
                    }

                    throw;
                }

                if (json)
                {
                    WriteJson(new JsonXrd(
                        1,
                        "xrd",
                        input,
                        outPath,
                        document.IsRedumpDump,
                        document.Version,
                        document.XgdType,
                        document.XgdTypeName,
                        document.XgdSubtype,
                        document.XgdSubtypeName,
                        document.Ringcode,
                        document.Files.Count,
                        document.Directories.Count,
                        document.VideoFiles.Count,
                        ToJsonXrdDigest(document.Redump),
                        ToJsonXrdDigest(document.RawXiso),
                        ToJsonXrdDigest(document.CookedXiso),
                        ToJsonXrdDigest(document.VideoIso),
                        document.WipedVideoIso is null ? null : ToJsonXrdDigest(document.WipedVideoIso),
                        ToJsonXrdDigest(document.Filler),
                        document.XboxCertificate?.TitleName,
                        document.XboxCertificate?.TitleId,
                        document.Xbox360Certificate?.MediaId is { Length: 16 } mediaId
                            ? Convert.ToHexString(mediaId)
                            : null,
                        validation.IsValid,
                        document.Warnings.ToList()));
                }
                else
                {
                    foreach (string warning in document.Warnings)
                        Logger.LogErr($"warning: {warning}\n");
                    Logger.Log(
                        $"Wrote XRD metadata to {outPath} ({bytes.Length} bytes, {document.XgdTypeName} " +
                        $"{document.XgdSubtypeName}, {document.Files.Count} file(s), " +
                        $"{document.Directories.Count} director(ies))\n");
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or
                                           NotSupportedException or ArgumentException or XisoFormatException)
            {
                Logger.LogErr($"Error generating XRD for {input}: {ex.Message}\n");
                exit = 1;
            }
        }

        return exit;
    }

    private static JsonXrdDigest ToJsonXrdDigest(XisoXrdImageDigest digest) =>
        new(digest.Size, digest.Crc32, digest.Md5, digest.Sha1);

    private static JsonStfsValidation ToJsonStfsValidation(StfsValidationReport report) =>
        new(report.IsValid, report.FilesChecked, report.BlocksChecked,
            report.HashTablesChecked, report.BytesChecked,
            report.Issues.Select(static issue =>
                new JsonStfsValidationIssue(issue.Area, issue.Reason)).ToList());

    private static void PrintStfsValidation(StfsValidationReport report)
    {
        Logger.Log($"Validation:     {(report.IsValid ? "PASS" : "FAIL")}\n");
        Logger.Log($"  Files checked:  {report.FilesChecked}\n");
        Logger.Log($"  Blocks checked: {report.BlocksChecked}\n");
        Logger.Log($"  Hash tables:    {report.HashTablesChecked}\n");
        Logger.Log($"  Bytes checked:  {report.BytesChecked}\n");
        foreach (StfsValidationIssue issue in report.Issues)
        {
            Logger.LogErr($"  - {issue.Area}: {issue.Reason}\n");
        }
    }

    /// <summary>
    /// Reads the root <c>default.xex</c> metadata from a GOD container through
    /// its logical stream. Returns <c>null</c> when the container has no
    /// readable XEX (for example an original-Xbox title).
    /// </summary>
    private static XexTitleInfo? TryReadEmbeddedXex(string path)
    {
        try
        {
            return XisoReader.GetTitleInfo(path)?.Xex;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or
                                       XisoFormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the package's <c>default.xex</c> (when present) and parses its
    /// XDBF/XSRC metadata.
    /// </summary>
    private static XexTitleInfo? TryReadStfsXex(string path)
    {
        try
        {
            using StfsPackage package = StfsSharp.StfsFile.OpenPackage(path);
            StfsEntry? entry = package.Find("default.xex");
            if (entry is null || entry.IsDirectory)
            {
                return null;
            }

            byte[] data = package.ReadAllBytes(entry);
            return XisoReader.GetXexTitleInfo(data, "/" + entry.Path);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or
                                       NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static void PrintXexTitleFields(XexTitleInfo? xex)
    {
        if (xex is null)
        {
            return;
        }

        Logger.Log($"XEX:            {xex.XexPath}\n");
        if (!string.IsNullOrEmpty(xex.Publisher))
        {
            Logger.Log($"Publisher:      {xex.Publisher}\n");
        }

        if (!string.IsNullOrEmpty(xex.Developer))
        {
            Logger.Log($"Developer:      {xex.Developer}\n");
        }

        if (!string.IsNullOrEmpty(xex.Genre))
        {
            Logger.Log($"Genre:          {xex.Genre}\n");
        }

        if (!string.IsNullOrEmpty(xex.Description))
        {
            Logger.Log($"Description:    {xex.Description}\n");
        }

        if (xex.HasThumbnail)
        {
            Logger.Log("Thumbnail:      present\n");
        }
    }

    /// <summary>
    /// <c>disc-info &lt;image&gt; [--json] [--sectors &lt;sectors.txt&gt;] [--skip-sectors &lt;n&gt;]</c>:
    /// reports the XGD/Redump disc layout, video and game partition ranges, PFI
    /// layer break, embedded security-sector ranges and consistency warnings.
    /// </summary>
    private static int RunDiscInfoMode(string[] args, int optind)
    {
        bool json = false;
        string? securitySectors = null;
        string? dmiPath = null;
        string? ssPath = null;
        string? exportSectors = null;
        string? exportSs = null;
        string? exportDmi = null;
        bool dryRun = false;
        bool noBackup = false;
        bool assumeYes = false;
        bool assumeNo = false;
        int? skipSectors = null;
        List<string> positionals = new();
        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase))
            {
                json = true;
            }
            else if (string.Equals(a, "--sectors", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--security-sectors", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: --sectors requires a sectors.txt path\n");
                    return 1;
                }

                securitySectors = args[++i];
            }
            else if (string.Equals(a, "--dmi", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: --dmi requires a DMI.bin path\n");
                    return 1;
                }

                dmiPath = args[++i];
            }
            else if (string.Equals(a, "--ss", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: --ss requires a security-sector (SS.bin) path\n");
                    return 1;
                }

                ssPath = args[++i];
            }
            else if (string.Equals(a, "--export-sectors", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: --export-sectors requires an output path\n");
                    return 1;
                }

                exportSectors = args[++i];
            }
            else if (string.Equals(a, "--export-ss", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: --export-ss requires an output path\n");
                    return 1;
                }

                exportSs = args[++i];
            }
            else if (string.Equals(a, "--export-dmi", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: --export-dmi requires an output path\n");
                    return 1;
                }

                exportDmi = args[++i];
            }
            else if (string.Equals(a, "--dry-run", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--dryrun", StringComparison.OrdinalIgnoreCase))
            {
                dryRun = true;
            }
            else if (string.Equals(a, "--no-backup", StringComparison.OrdinalIgnoreCase))
            {
                noBackup = true;
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
            {
                assumeYes = true;
            }
            else if (string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                assumeNo = true;
            }
            else if (string.Equals(a, "--skip-sectors", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--offset", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length ||
                    !int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int skip) ||
                    skip < 0)
                {
                    Logger.LogErr("Error: --skip-sectors/--offset requires a non-negative integer\n");
                    return 1;
                }

                skipSectors = skip;
                i++;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for disc-info: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (positionals.Count != 1)
        {
            Logger.LogErr("Error: disc-info requires exactly one image\n");
            PrintUsage();
            return 1;
        }

        if (assumeYes && assumeNo)
        {
            Logger.LogErr("Error: Cannot use both --no (-n) and --yes (-y)\n");
            return 1;
        }

        string source = positionals[0];
        try
        {
            XisoDiscLayout info = XisoDiscInfo.Read(source, securitySectors, skipSectors, quiet: false,
                dmiPath, ssPath);
            if (exportSectors != null)
            {
                string text = info.ToSectorsTxt();
                if (string.IsNullOrEmpty(text))
                {
                    Logger.LogErr("Error: no security-sector ranges available to export\n");
                    return 1;
                }

                if (!SidecarExport.WriteText(exportSectors, text, dryRun, noBackup, assumeYes, assumeNo,
                        "sectors.txt"))
                {
                    return 1;
                }
            }

            if (exportSs != null)
            {
                if (info.SecuritySectorSidecarPath is null ||
                    !File.Exists(info.SecuritySectorSidecarPath))
                {
                    Logger.LogErr(
                        "Error: no security-sector sidecar available to export (pass --ss <SS.bin> or place " +
                        "SS.bin beside the image)\n");
                    return 1;
                }

                if (!SidecarExport.Write(exportSs, File.ReadAllBytes(info.SecuritySectorSidecarPath), dryRun,
                        noBackup, assumeYes, assumeNo, "SS sidecar"))
                {
                    return 1;
                }
            }

            if (exportDmi != null)
            {
                if (info.DmiSidecarPath is null || !File.Exists(info.DmiSidecarPath))
                {
                    Logger.LogErr(
                        "Error: no DMI sidecar available to export (pass --dmi <DMI.bin> or place DMI.bin " +
                        "beside the image)\n");
                    return 1;
                }

                if (!SidecarExport.Write(exportDmi, File.ReadAllBytes(info.DmiSidecarPath), dryRun, noBackup,
                        assumeYes, assumeNo, "DMI sidecar"))
                {
                    return 1;
                }
            }

            if (json)
            {
                WriteJson(new JsonDiscInfo(
                    1,
                    "disc-info",
                    source,
                    info.Format.ToString(),
                    info.IsContainer,
                    info.FileLength,
                    info.TotalSectors,
                    ToJsonVolume(info.Volume, null, info.Volume.FileTimeRaw),
                    info.DiscFormat,
                    info.XgdType,
                    info.RedumpTypeIndex,
                    info.RedumpSizeMatch,
                    info.RedumpTypeName,
                    info.VideoTypeIndex,
                    info.VideoTypeName,
                    info.Wave,
                    ToJsonDiscRange(info.VideoL0),
                    ToJsonDiscRange(info.VideoL1),
                    ToJsonDiscRange(info.GamePartition),
                    info.Pfi is null
                        ? null
                        : new JsonDiscPfi(
                            info.Pfi.ByteOffset,
                            info.Pfi.BookType,
                            info.Pfi.PartVersion,
                            info.Pfi.DiscSize,
                            info.Pfi.MaximumRate,
                            info.Pfi.LayerCount,
                            info.Pfi.TrackPath,
                            info.Pfi.LayerType,
                            info.Pfi.DataStartSector,
                            info.Pfi.DataEndSector,
                            info.Pfi.Layer0EndSector,
                            info.Pfi.Reserved,
                            info.Pfi.TrackDensity,
                            info.Pfi.LinearDensity,
                            info.Pfi.BcaReserved,
                            info.Pfi.Bca),
                    info.SecuritySectorsSource,
                    info.SecuritySectors.Select(static range => new JsonDiscSecurityRange(
                        range.StartSector,
                        range.EndSector,
                        range.SectorCount)).ToList(),
                    info.Warnings.ToList(),
                    info.Dmi is null ? null : ToJsonDmiInfo(source, info.Dmi),
                    info.SecuritySector is null ? null : ToJsonSsInfo(source, info.SecuritySector),
                    info.DmiSidecarPath,
                    info.SecuritySectorSidecarPath,
                    info.SectorsTxtPath));
                return 0;
            }

            Logger.Log($"Disc:            {info.Path}\n");
            Logger.Log($"Format:          {info.Format}{(info.IsContainer ? " (container)" : "")}\n");
            Logger.Log($"XGD type:        {info.XgdType}\n");
            Logger.Log($"Disc format:     {info.DiscFormat}\n");
            Logger.Log(info.RedumpTypeIndex is { } redumpType
                ? $"Redump type:     {info.RedumpTypeName} (type {redumpType})\n"
                : "Redump type:     not a known Redump image size\n");
            Logger.Log(info.VideoTypeIndex is { } videoType
                ? $"Video type:      {info.VideoTypeName} (type {videoType})\n"
                : "Video type:      unavailable\n");
            if (!string.IsNullOrEmpty(info.Wave))
            {
                Logger.Log($"Wave:            {info.Wave}\n");
            }

            Logger.Log(
                $"File length:     {info.FileLength} bytes ({info.TotalSectors} sectors)\n");
            Logger.Log(info.Volume.IsValid
                ? $"Volume:          valid, offset 0x{info.Volume.DiscLseek:X8}, " +
                  $"root sector {info.Volume.RootDirSector}\n"
                : "Volume:          invalid (no XISO volume descriptor)\n");

            PrintDiscRange("Video L0", info.VideoL0, info.IsContainer);
            PrintDiscRange("Video L1", info.VideoL1, info.IsContainer);
            PrintDiscRange("Game partition", info.GamePartition, false);

            if (info.Pfi is { } pfi)
            {
                Logger.Log(
                    $"PFI:             present at 0x{pfi.ByteOffset:X}, layer break 0x{pfi.Layer0EndSector:X} " +
                    $"(sector {pfi.Layer0EndSector})\n");
                Logger.Log(
                    $"                 data area 0x{pfi.DataStartSector:X}-0x{pfi.DataEndSector:X}, " +
                    $"layers {pfi.LayerCount}\n");
            }
            else
            {
                Logger.Log(info.IsContainer
                    ? "PFI:             unavailable (container)\n"
                    : "PFI:             not found\n");
            }

            if (info.SecuritySectors.Count == 0)
            {
                Logger.Log("Security:        none\n");
            }
            else
            {
                Logger.Log(
                    $"Security:        {info.SecuritySectorsSource} ({info.SecuritySectors.Count} range(s))\n");
                foreach (DiscSecuritySectorRange range in info.SecuritySectors)
                {
                    Logger.Log(
                        $"                 0x{range.StartSector:X}-0x{range.EndSector:X} " +
                        $"({range.SectorCount} sectors)\n");
                }
            }

            if (info.Dmi is { } dmi)
            {
                Logger.Log(
                    $"DMI:             {dmi.SystemName}, PFI CRC {(dmi.PfiCrc ?? "unknown")}, " +
                    $"signature {(dmi.XboxSignatureValid == true ? "valid" : "invalid/absent")}\n");
            }

            if (info.SecuritySector is { } ss)
            {
                Logger.Log(
                    $"SS:              {ss.System} ({ss.Profile}), SS CRC {ss.SsCrc32}, " +
                    $"{ss.SecuritySectorRanges.Count} range(s)\n");
            }

            if (info.Warnings.Count == 0)
            {
                Logger.Log("Warnings:        none\n");
            }
            else
            {
                Logger.Log($"Warnings:        {info.Warnings.Count}\n");
                foreach (string warning in info.Warnings)
                {
                    Logger.LogErr($"  - {warning}\n");
                }
            }

            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or
                                       UnauthorizedAccessException)
        {
            Logger.LogErr($"Error reading disc layout from {source}: {ex.Message}\n");
            return 1;
        }
    }

    /// <summary>
    /// <c>iso9660-info &lt;image&gt; [--json] [--base-sector &lt;n&gt;]</c>: read-only
    /// ECMA-119/ISO9660 volume descriptor inspector.
    /// </summary>
    private static int RunIso9660InfoMode(string[] args, int optind)
    {
        bool json = false;
        int baseSector = 0;
        List<string> positionals = new();
        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase))
            {
                json = true;
            }
            else if (string.Equals(a, "--base-sector", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length ||
                    !int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out int parsedBase) || parsedBase < 0)
                {
                    Logger.LogErr("Error: --base-sector requires a non-negative integer\n");
                    return 1;
                }

                baseSector = parsedBase;
                i++;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for iso9660-info: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (positionals.Count != 1)
        {
            Logger.LogErr("Error: iso9660-info requires exactly one image\n");
            PrintUsage();
            return 1;
        }

        string source = positionals[0];
        try
        {
            Iso9660ImageInfo info = XisoIso9660.Read(source, baseSector, quiet: false);
            if (json)
            {
                WriteJson(new JsonIso9660Info(
                    1,
                    "iso9660-info",
                    source,
                    info.FileLength,
                    info.BaseSector,
                    info.DescriptorByteOffset,
                    info.HasTerminator,
                    info.Descriptors.Select(ToJsonIso9660Descriptor).ToList(),
                    info.Warnings.ToList()));
                return 0;
            }

            Logger.Log($"ISO9660:         {info.Source}\n");
            Logger.Log($"File length:     {info.FileLength} bytes\n");
            Logger.Log($"Base sector:     {info.BaseSector}\n");
            Logger.Log($"Descriptor area: 0x{info.DescriptorByteOffset:X}\n");
            Logger.Log(
                $"Descriptors:     {info.Descriptors.Count} (terminator: {(info.HasTerminator ? "yes" : "no")})\n");

            foreach (Iso9660Descriptor descriptor in info.Descriptors)
            {
                string label = descriptor.Kind switch
                {
                    Iso9660DescriptorKind.BootRecord => "Boot Record",
                    Iso9660DescriptorKind.PrimaryVolume => "Primary Volume Descriptor",
                    Iso9660DescriptorKind.SupplementaryVolume => "Supplementary Volume Descriptor",
                    Iso9660DescriptorKind.VolumePartition => "Volume Partition Descriptor",
                    Iso9660DescriptorKind.Terminator => "Volume Descriptor Set Terminator",
                    _ => "Unknown Descriptor",
                };
                Logger.Log(
                    $"  [{descriptor.Sector}] {label} (type {descriptor.TypeCode}, version {descriptor.Version}) " +
                    $"at 0x{descriptor.ByteOffset:X}\n");

                if (descriptor.BootRecord is { } boot)
                {
                    Logger.Log($"    Boot system:  '{boot.BootSystemIdentifier}'\n");
                    Logger.Log($"    Boot id:      '{boot.BootIdentifier}'\n");
                    if (boot.BootCatalogSector is { } catalog)
                    {
                        Logger.Log($"    Boot catalog: sector {catalog}\n");
                    }
                }

                if (descriptor.Partition is { } partition)
                {
                    Logger.Log($"    System id:    '{partition.SystemIdentifier}'\n");
                    Logger.Log($"    Partition id: '{partition.VolumePartitionIdentifier}'\n");
                    Logger.Log(
                        $"    Partition:    location {partition.VolumePartitionStartSector}, " +
                        $"size {partition.VolumePartitionSize} block(s)\n");
                }

                if (descriptor.Volume is { } volume)
                {
                    Logger.Log($"    System id:    '{volume.SystemIdentifier}'\n");
                    Logger.Log($"    Volume id:    '{volume.VolumeIdentifier}'\n");
                    Logger.Log(
                        $"    Volume space: {volume.VolumeSpaceSize} block(s) of {volume.LogicalBlockSize} bytes\n");
                    Logger.Log(
                        $"    Volume set:   size {volume.VolumeSetSize}, sequence {volume.VolumeSequenceNumber}\n");
                    Logger.Log(
                        $"    Path table:   {volume.PathTableSize} bytes, L {volume.TypeLPathTableSector} " +
                        $"(optional {volume.OptionalTypeLPathTableSector}), M {volume.TypeMPathTableSector} " +
                        $"(optional {volume.OptionalTypeMPathTableSector})\n");
                    if (volume.RootDirectory is { } root)
                    {
                        Logger.Log(
                            $"    Root dir:     sector {root.DataStartSector} (extent {root.ExtentSector}), " +
                            $"{root.DataLength} bytes, flags 0x{root.Flags:X2}\n");
                    }

                    if (!string.IsNullOrEmpty(volume.VolumeSetIdentifier))
                    {
                        Logger.Log($"    Volume set id: '{volume.VolumeSetIdentifier}'\n");
                    }

                    if (!string.IsNullOrEmpty(volume.PublisherIdentifier))
                    {
                        Logger.Log($"    Publisher:    '{volume.PublisherIdentifier}'\n");
                    }

                    if (!string.IsNullOrEmpty(volume.DataPreparerIdentifier))
                    {
                        Logger.Log($"    Preparer:     '{volume.DataPreparerIdentifier}'\n");
                    }

                    if (!string.IsNullOrEmpty(volume.ApplicationIdentifier))
                    {
                        Logger.Log($"    Application:  '{volume.ApplicationIdentifier}'\n");
                    }

                    if (volume.CreationDate is not null)
                    {
                        Logger.Log($"    Created:      {volume.CreationDate}\n");
                    }

                    if (volume.ModificationDate is not null)
                    {
                        Logger.Log($"    Modified:     {volume.ModificationDate}\n");
                    }

                    if (volume.ExpirationDate is not null)
                    {
                        Logger.Log($"    Expires:      {volume.ExpirationDate}\n");
                    }

                    if (volume.EffectiveDate is not null)
                    {
                        Logger.Log($"    Effective:    {volume.EffectiveDate}\n");
                    }

                    if (!string.IsNullOrEmpty(volume.EscapeSequences))
                    {
                        Logger.Log(
                            $"    Escape seq:   '{volume.EscapeSequences}'{(volume.IsJoliet ? " (Joliet)" : "")}\n");
                    }

                    if (!string.IsNullOrEmpty(volume.ApplicationUse))
                    {
                        Logger.Log($"    Application use: '{volume.ApplicationUse}'\n");
                    }
                }
            }

            if (info.Warnings.Count == 0)
            {
                Logger.Log("Warnings:        none\n");
            }
            else
            {
                Logger.Log($"Warnings:        {info.Warnings.Count}\n");
                foreach (string warning in info.Warnings)
                {
                    Logger.LogErr($"  - {warning}\n");
                }
            }

            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or
                                       UnauthorizedAccessException)
        {
            Logger.LogErr($"Error reading ISO9660 descriptors from {source}: {ex.Message}\n");
            return 1;
        }
    }

    private static JsonIso9660Descriptor ToJsonIso9660Descriptor(Iso9660Descriptor descriptor) =>
        new(
            descriptor.Sector,
            descriptor.ByteOffset,
            descriptor.TypeCode,
            descriptor.Kind.ToString(),
            descriptor.StandardIdentifier,
            descriptor.Version,
            descriptor.BootRecord is null
                ? null
                : new JsonIso9660BootRecord(
                    descriptor.BootRecord.BootSystemIdentifier,
                    descriptor.BootRecord.BootIdentifier,
                    descriptor.BootRecord.BootCatalogSector),
            descriptor.Volume is null
                ? null
                : ToJsonIso9660Volume(descriptor.Volume),
            descriptor.Partition is null
                ? null
                : new JsonIso9660PartitionDescriptor(
                    descriptor.Partition.SystemIdentifier,
                    descriptor.Partition.VolumePartitionIdentifier,
                    descriptor.Partition.VolumePartitionStartSector,
                    descriptor.Partition.VolumePartitionSize));

    private static JsonIso9660VolumeDescriptor ToJsonIso9660Volume(Iso9660VolumeDescriptor volume) =>
        new(
            volume.SystemIdentifier,
            volume.VolumeIdentifier,
            volume.VolumeSpaceSize,
            volume.VolumeSetSize,
            volume.VolumeSequenceNumber,
            volume.LogicalBlockSize,
            volume.PathTableSize,
            volume.TypeLPathTableSector,
            volume.OptionalTypeLPathTableSector,
            volume.TypeMPathTableSector,
            volume.OptionalTypeMPathTableSector,
            volume.RootDirectory is null
                ? null
                : new JsonIso9660DirectoryRecord(
                    volume.RootDirectory.ExtentSector,
                    volume.RootDirectory.ExtendedAttributeSectors,
                    volume.RootDirectory.DataLength,
                    volume.RootDirectory.Flags,
                    volume.RootDirectory.FileUnitSize,
                    volume.RootDirectory.InterleaveGap,
                    volume.RootDirectory.VolumeSequenceNumber,
                    volume.RootDirectory.Name,
                    volume.RootDirectory.IsDirectory),
            volume.VolumeSetIdentifier,
            volume.PublisherIdentifier,
            volume.DataPreparerIdentifier,
            volume.ApplicationIdentifier,
            volume.CopyrightFileIdentifier,
            volume.AbstractFileIdentifier,
            volume.BibliographicFileIdentifier,
            volume.CreationDate,
            volume.ModificationDate,
            volume.ExpirationDate,
            volume.EffectiveDate,
            volume.FileStructureVersion,
            volume.ApplicationUse,
            volume.EscapeSequences,
            volume.IsJoliet);

    private enum SsTransformKind
    {
        Clean,
        Repair,
        Rebuild,
    }

    private static int RunDmiInfoMode(string[] args, int optind) => RunMetadataInfoMode(args, optind, ss: false);

    private static int RunSsInfoMode(string[] args, int optind) => RunMetadataInfoMode(args, optind, ss: true);

    private static int RunMetadataInfoMode(string[] args, int optind, bool ss)
    {
        bool json = false;
        bool recursive = false;
        bool dryRun = false;
        bool noBackup = false;
        bool assumeYes = false;
        bool assumeNo = false;
        string? sectorsOut = null;
        List<string> inputs = [];
        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase))
            {
                json = true;
            }
            else if (string.Equals(a, "--sectors-out", StringComparison.OrdinalIgnoreCase))
            {
                if (!ss)
                {
                    Logger.LogErr("Error: --sectors-out is only valid for ss-info\n");
                    return 1;
                }

                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: --sectors-out requires an output path\n");
                    return 1;
                }

                sectorsOut = args[++i];
            }
            else if (string.Equals(a, "--dry-run", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--dryrun", StringComparison.OrdinalIgnoreCase))
            {
                dryRun = true;
            }
            else if (string.Equals(a, "--no-backup", StringComparison.OrdinalIgnoreCase))
            {
                noBackup = true;
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
            {
                assumeYes = true;
            }
            else if (string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                assumeNo = true;
            }
            else if (string.Equals(a, "-r", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--recursive", StringComparison.OrdinalIgnoreCase))
            {
                recursive = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for {(ss ? "ss-info" : "dmi-info")}: {a}\n");
                return 1;
            }
            else
            {
                inputs.Add(a);
            }
        }

        if (inputs.Count == 0)
        {
            Logger.LogErr($"Error: {(ss ? "ss-info" : "dmi-info")} requires at least one file or directory\n");
            return 1;
        }

        if (assumeYes && assumeNo)
        {
            Logger.LogErr("Error: Cannot use both --no (-n) and --yes (-y)\n");
            return 1;
        }

        List<string> files;
        try
        {
            files = ExpandMetadataInputs(inputs, recursive);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogErr($"Error scanning metadata inputs: {ex.Message}\n");
            return 1;
        }

        if (files.Count == 0)
        {
            Logger.LogErr("Error: no files found for metadata inspection\n");
            return 1;
        }

        if (sectorsOut != null && files.Count != 1)
        {
            Logger.LogErr("Error: --sectors-out requires exactly one input file\n");
            return 1;
        }

        bool allValid = true;
        foreach (string file in files)
        {
            try
            {
                if (ss)
                {
                    SecuritySectorInfo info = XisoSecuritySector.ParseFile(file);
                    allValid &= info.IsValid;
                    if (sectorsOut != null)
                    {
                        if (string.IsNullOrEmpty(info.ToSectorsTxt()))
                        {
                            Logger.LogErr($"Error: SS {file} contains no security-sector ranges to export\n");
                            allValid = false;
                        }
                        else if (!SidecarExport.WriteText(sectorsOut, info.ToSectorsTxt(), dryRun, noBackup,
                                     assumeYes, assumeNo, "sectors.txt"))
                        {
                            allValid = false;
                        }
                    }

                    if (json)
                    {
                        WriteJson(ToJsonSsInfo(file, info));
                    }
                    else
                    {
                        PrintSsInfo(file, info);
                    }
                }
                else
                {
                    DiscManufacturingInfo info = XisoDmi.ParseFile(file);
                    allValid &= info.IsValid;
                    if (json)
                    {
                        WriteJson(ToJsonDmiInfo(file, info));
                    }
                    else
                    {
                        PrintDmiInfo(file, info);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Logger.LogErr($"Error reading {file}: {ex.Message}\n");
                allValid = false;
            }
        }

        return allValid ? 0 : 1;
    }

    private static int RunSsTransformMode(string[] args, int optind, SsTransformKind kind)
    {
        string verb = kind switch
        {
            SsTransformKind.Clean => "clean-ss",
            SsTransformKind.Repair => "repair-ss",
            _ => "rebuild-ss",
        };
        string? output = null;
        bool ssv2 = false;
        bool fix = false;
        bool dryRun = false;
        bool noBackup = false;
        bool assumeNo = false;
        bool assumeYes = false;
        bool json = false;
        bool recursive = false;
        List<string> inputs = [];
        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "-o", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--output", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr($"Error: {verb} {a} requires an output path\n");
                    return 1;
                }

                output = args[++i];
            }
            else if (string.Equals(a, "--ssv2", StringComparison.OrdinalIgnoreCase))
            {
                if (kind != SsTransformKind.Clean)
                {
                    Logger.LogErr($"Error: --ssv2 is only valid for {verb}\n");
                    return 1;
                }

                ssv2 = true;
            }
            else if (string.Equals(a, "--fix", StringComparison.OrdinalIgnoreCase))
            {
                if (kind != SsTransformKind.Clean)
                {
                    Logger.LogErr($"Error: --fix is only valid for {verb}\n");
                    return 1;
                }

                fix = true;
            }
            else if (string.Equals(a, "--dry-run", StringComparison.OrdinalIgnoreCase))
            {
                dryRun = true;
            }
            else if (string.Equals(a, "--no-backup", StringComparison.OrdinalIgnoreCase))
            {
                noBackup = true;
            }
            else if (string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                assumeNo = true;
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
            {
                assumeYes = true;
            }
            else if (string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase))
            {
                json = true;
            }
            else if (string.Equals(a, "-r", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--recursive", StringComparison.OrdinalIgnoreCase))
            {
                recursive = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for {verb}: {a}\n");
                return 1;
            }
            else
            {
                inputs.Add(a);
            }
        }

        if (assumeYes && assumeNo)
        {
            Logger.LogErr("[ERROR] Cannot use both --no (-n) and --yes (-y)\n");
            return 1;
        }

        if (inputs.Count == 0)
        {
            Logger.LogErr($"Error: {verb} requires at least one file\n");
            return 1;
        }

        List<string> files;
        try
        {
            files = ExpandMetadataInputs(inputs, recursive);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogErr($"Error scanning inputs: {ex.Message}\n");
            return 1;
        }

        if (output != null && files.Count != 1)
        {
            Logger.LogErr($"Error: -o/--output with {verb} requires exactly one input file\n");
            return 1;
        }

        if (files.Count == 0)
        {
            Logger.LogErr("Error: no files found\n");
            return 1;
        }

        bool ok = true;
        foreach (string input in files)
        {
            string target = output ?? input;
            try
            {
                byte[] original = File.ReadAllBytes(input);
                byte[] transformed = kind switch
                {
                    SsTransformKind.Clean => XisoSecuritySector.Clean(original, ssv2, fix),
                    SsTransformKind.Repair => XisoSecuritySector.Repair(original),
                    _ => XisoSecuritySector.Rebuild(original),
                };

                if (dryRun)
                {
                    if (json)
                    {
                        WriteJson(new JsonSsTransform(1, verb, input, null, DryRun: true,
                            Written: false, original.Length, transformed.Length));
                    }
                    else
                    {
                        Logger.Log($"Dry run: would {verb} {input} -> {target} ({original.Length} -> {transformed.Length} bytes)\n");
                    }

                    continue;
                }

                bool inPlace = string.Equals(Path.GetFullPath(input), Path.GetFullPath(target),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                if (!inPlace && File.Exists(target))
                {
                    if (!OverwritePrompt.ConfirmOverwrite(target, assumeYes, assumeNo))
                    {
                        ok = false;
                        continue;
                    }
                }

                string? backup = null;
                if (!inPlace && File.Exists(target) && !noBackup)
                {
                    backup = target + ".old";
                    if (!File.Exists(backup))
                        File.Copy(target, backup);
                    else
                        backup = null;
                }
                else if (inPlace && !noBackup)
                {
                    backup = input + ".old";
                    if (!File.Exists(backup))
                        File.Copy(input, backup);
                    else
                        backup = null;
                }

                string temp = target + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllBytes(temp, transformed);
                    File.Move(temp, target, overwrite: true);
                }
                catch
                {
                    try
                    {
                        if (File.Exists(temp)) File.Delete(temp);
                    }
                    catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                    {
                        // Best-effort temp cleanup.
                    }

                    throw;
                }

                if (json)
                {
                    WriteJson(new JsonSsTransform(1, verb, input, target, DryRun: false,
                        Written: true, original.Length, transformed.Length));
                }
                else
                {
                    Logger.Log(
                        $"{verb}: {input} -> {target} ({original.Length} -> {transformed.Length} bytes)" +
                        (backup is null ? "" : $", backup {backup}") + "\n");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Logger.LogErr($"Error: {verb} failed for {input}: {ex.Message}\n");
                ok = false;
            }
        }

        return ok ? 0 : 1;
    }

    private static List<string> ExpandMetadataInputs(IReadOnlyList<string> inputs, bool recursive)
    {
        List<string> files = [];
        foreach (string input in inputs)
        {
            if (File.Exists(input))
            {
                files.Add(input);
            }
            else if (Directory.Exists(input))
            {
                SearchOption option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                files.AddRange(Directory.EnumerateFiles(input, "*", option)
                    .Order(StringComparer.OrdinalIgnoreCase));
            }
            else
            {
                Logger.LogErr($"Error: path not found: {input}\n");
            }
        }

        return files;
    }

    private static void PrintDmiInfo(string source, DiscManufacturingInfo info)
    {
        Logger.Log($"DMI:             {source}\n");
        Logger.Log($"System:          {info.SystemName}\n");
        if (info.XgdGeneration == 1)
        {
            Logger.Log($"XMID:            {info.Xmid}\n");
            if (info.FileTime is { } time)
                Logger.Log($"DMI Datetime:    {time.UtcDateTime:yyyy-MM-dd HH:mm:ss.fffffff}\n");
        }
        else if (info.XgdGeneration == 2)
        {
            if (info.FileTime is { } time)
                Logger.Log($"DMI Date:        {time.UtcDateTime:yyyy-MM-dd HH:mm:ss}\n");
            Logger.Log($"XOR Key:         {info.XorKeyName ?? info.XorKeyId?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}\n");
            Logger.Log($"Media ID:        {info.MediaId}\n");
            Logger.Log($"XeMID:           {info.XeMid}\n");
        }

        Logger.Log($"PFI CRC:         {info.PfiCrc ?? "Unknown"}\n");
        if (info.XboxSignatureValid is { } valid)
            Logger.Log($"Xbox Signature:  {(valid ? "Valid" : "Invalid")}\n");
        if (info.FinalChecksum is { } checksum)
            Logger.Log($"Final Checksum:  {checksum:X16}\n");
        foreach (string warning in info.Warnings)
            Logger.LogErr($"warning: {warning}\n");
    }

    private static void PrintSsInfo(string source, SecuritySectorInfo info)
    {
        Logger.Log($"SS:              {source}\n");
        Logger.Log($"System:          {info.System}\n");
        Logger.Log($"Profile:         {info.Profile}\n");
        Logger.Log($"SS Hash:         {info.SsCrc32}\n");
        if (info.RedumpCrc32 != null) Logger.Log($"Redump SS Hash:  {info.RedumpCrc32}\n");
        if (info.FixedAnglesCrc32 != null) Logger.Log($"Fixed angles:    {info.FixedAnglesCrc32}\n");
        if (info.InternalCrc32 != null) Logger.Log($"Internal SS Hash:{info.InternalCrc32}\n");
        if (info.AbgxFilename != null) Logger.Log($"abgx360 filename:{info.AbgxFilename}\n");
        if (info.Pfi is { } pfi)
        {
            Logger.Log($"LBA Data Start:  {pfi.LbaDataStart}\n");
            Logger.Log($"LBA Layerbreak:  {pfi.LbaLayerBreak}\n");
            Logger.Log($"LBA Data Final:  {pfi.LbaDataFinal}\n");
        }

        if (info.XgdType != 1 && info.Unknown1 != 0)
            Logger.Log($"Unknown1 Value:  {info.Unknown1:X8}\n");
        if (info.XgdType != 1 && info.Unknown2 != 0)
            Logger.Log($"Unknown2 Value:  {info.Unknown2:X8}\n");
        Logger.Log($"CPR_MAI Key:     {info.CprMaiHex}\n");
        Logger.Log($"CCRT:            version {info.CcrtVersion}, count {info.CcrtCount}, encrypted {info.EncryptedChallengeCount}\n");
        if (info.MediaId != null) Logger.Log($"Media ID:        {info.MediaId}\n");
        if (info.CreationTime is { } creation) Logger.Log($"Creation:        {creation.UtcDateTime:yyyy-MM-dd HH:mm:ss}\n");
        if (info.AuthoringTime is { } authoring) Logger.Log($"Authoring:       {authoring.UtcDateTime:yyyy-MM-dd HH:mm:ss}\n");
        if (info.CertificateTime is { } cert) Logger.Log($"Certificate:     {cert.UtcDateTime:yyyy-MM-dd HH:mm:ss}\n");
        if (info.MasteringTime is { } mastering) Logger.Log($"Mastering:       {mastering.UtcDateTime:yyyy-MM-dd HH:mm:ss}\n");
        foreach (SecuritySectorRangeEntry range in info.Ranges)
        {
            if (range.StartPsn == 0 && range.EndPsn == 0)
                continue;
            Logger.Log(
                $"SS Range #{range.Index:D2}:   LBA {range.StartLba}-{range.EndLba} " +
                $"(PSN 0x{range.StartPsn:X6}-0x{range.EndPsn:X6})\n");
        }

        Logger.Log($"Encrypted challenges: {info.Xgd1Challenges.Count + info.Challenges.Count}, " +
                   $"responses: {info.ResponseEntries.Count}\n");
        foreach (string warning in info.Warnings)
            Logger.LogErr($"warning: {warning}\n");
    }

    private static JsonDmiInfo ToJsonDmiInfo(string source, DiscManufacturingInfo info, string command = "dmi-info") =>
        new(
            1,
            command,
            source,
            info.IsValid,
            info.SystemName,
            info.SystemByte,
            info.XgdGeneration,
            info.Xmid,
            info.FileTimeRaw,
            info.FileTime?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            info.XorKeyId,
            info.XorKeyName,
            info.MediaId,
            info.XeMid,
            info.HasTrailer,
            info.PfiCrc,
            info.PfiCrcKey,
            info.XboxSignatureValid,
            info.FinalChecksum,
            info.Warnings.ToList());

    private static JsonSsInfo ToJsonSsInfo(string source, SecuritySectorInfo info, string command = "ss-info") =>
        new(
            1,
            command,
            source,
            info.IsValid,
            info.XgdType,
            info.System,
            info.Profile,
            info.IsXgd3Ssv2,
            info.LayerBreakRaw,
            info.RangeCount,
            info.Pfi is null
                ? null
                : new JsonSsPfi(
                    info.Pfi.Version,
                    info.Pfi.BookType,
                    info.Pfi.MaximumRate,
                    info.Pfi.DiscSize,
                    info.Pfi.LayerType,
                    info.Pfi.Path,
                    info.Pfi.LayerCount,
                    info.Pfi.Reserved,
                    info.Pfi.TrackDensity,
                    info.Pfi.LinearDensity,
                    info.Pfi.BcaReserved,
                    info.Pfi.Bca,
                    info.Pfi.LbaDataStart,
                    info.Pfi.LbaLayerBreak,
                    info.Pfi.LbaDataFinal),
            info.Unknown1,
            info.Unknown2,
            Convert.ToHexString(info.Sha1Unknown),
            info.CprMaiHex,
            info.CcrtVersion,
            info.CcrtCount,
            info.EncryptedChallengeCount,
            info.Xgd1Challenges.Count + info.Challenges.Count,
            info.ResponseEntries.Count,
            info.Ranges
                .Where(static r => r.StartPsn != 0 || r.EndPsn != 0)
                .Select(static r => new JsonSsRange(r.Index, r.StartPsn, r.EndPsn, r.StartLba, r.EndLba,
                    r.Layer1StartLba, r.Layer1EndLba))
                .ToList(),
            info.DuplicateRangesMatch,
            info.SsCrc32,
            info.RedumpCrc32,
            info.FixedAnglesCrc32,
            info.InternalCrc32,
            info.AbgxFilename,
            info.MediaId,
            info.Marker49E,
            info.Marker4Ba,
            info.Marker5Fa,
            info.Marker65F,
            info.CreationTime?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            info.AuthoringTime?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            info.MasteringTime?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            info.CertificateTime?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            info.Warnings.ToList());

    private static JsonDiscRange? ToJsonDiscRange(DiscPartition? range) => range is null
        ? null
        : new JsonDiscRange(
            range.Name,
            range.ByteOffset,
            range.ByteLength,
            range.StartSector,
            range.SectorCount,
            range.Available);

    private static void PrintDiscRange(string label, DiscPartition? range, bool container)
    {
        string name = label + ":";
        if (range is null)
        {
            Logger.Log($"{name,-16} unavailable{(container ? " (container)" : "")}\n");
            return;
        }

        long endByte = range.ByteLength > 0 ? range.ByteOffset + range.ByteLength - 1 : range.ByteOffset;
        long endSector = range.SectorCount > 0 ? range.StartSector + range.SectorCount - 1 : range.StartSector;
        Logger.Log(
            $"{name,-16} bytes 0x{range.ByteOffset:X}-0x{endByte:X}, " +
            $"sectors 0x{range.StartSector:X}-0x{endSector:X} ({range.SectorCount})\n");
    }

    /// <summary>
    /// <c>apply-skeleton &lt;skeleton.xiso&gt; &lt;source-dir&gt; -o &lt;out.iso&gt; [--hash &lt;file&gt;]</c>
    /// or <c>--apply-skeleton &lt;skeleton.xiso&gt; &lt;source-dir&gt; -o ...</c>:
    /// restores file data into a skeleton image (the inverse of <c>--petrify</c>).
    /// </summary>
    private static int RunApplySkeletonMode(string[] args)
    {
        string? skeleton = null;
        string? output = null;
        string? hash = null;
        bool assumeYes = false;
        bool assumeNo = false;
        bool strictNames = false;
        SymlinkMode symlinkMode = SymlinkMode.Follow;
        List<string> positionals = new();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--apply-skeleton", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "apply-skeleton", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(a, "--apply-skeleton", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    skeleton = args[++i];
                }

                continue;
            }

            if (string.Equals(a, "-o", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--output", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: -o requires an output path\n");
                    return 1;
                }

                output = args[++i];
            }
            else if (string.Equals(a, "--hash", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--hashes", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: --hash requires a .hash file path\n");
                    return 1;
                }

                hash = args[++i];
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
            {
                assumeYes = true;
            }
            else if (string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                assumeNo = true;
            }
            else if (string.Equals(a, "--strict-names", StringComparison.OrdinalIgnoreCase))
            {
                strictNames = true;
            }
            else if (string.Equals(a, "--symlink-mode", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !TryParseSymlinkMode(args[i + 1], out symlinkMode))
                {
                    Logger.LogErr("Error: --symlink-mode must be follow, skip or reject\n");
                    return 1;
                }

                i++;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for apply-skeleton: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (skeleton is null)
        {
            if (positionals.Count < 1)
            {
                Logger.LogErr("Error: apply-skeleton requires <skeleton.xiso> <source-dir> -o <out.iso>\n");
                PrintUsage();
                return 1;
            }

            skeleton = positionals[0];
            positionals.RemoveAt(0);
        }

        if (positionals.Count != 1 || string.IsNullOrEmpty(output))
        {
            Logger.LogErr("Error: apply-skeleton requires exactly one source directory, -o <out.iso>\n");
            PrintUsage();
            return 1;
        }

        string sourceDirectory = positionals[0];
        if (!OverwritePrompt.ConfirmOverwrite(output, assumeYes, assumeNo))
        {
            return 1;
        }

        try
        {
            int files = XisoSkeleton.Apply(skeleton, sourceDirectory, output, hash,
                cancellationToken: CollectionToken, strictNames: strictNames, symlinkMode: symlinkMode);
            Logger.Log($"Applied skeleton: {files} file(s) restored to {output}\n");
            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or
                                       ArgumentException or NotSupportedException)
        {
            Logger.LogErr($"Error applying skeleton: " +
                          $"{HostIoDiagnostics.Describe(ex, "applying the skeleton", sourceDirectory)}\n");
            return 1;
        }
    }

    /// <summary>
    /// <c>xbe-image &lt;image&gt; &lt;internal-path&gt; --type logo|title|save -o &lt;out.png|out.dds&gt;</c>:
    /// extracts a logo, <c>$$XTIMAGE</c> title image or <c>$$XSIMAGE</c> save
    /// image from an XBE inside an image.
    /// </summary>
    private static int RunXbeImageMode(string[] args)
    {
        string? type = null;
        string? output = null;
        List<string> positionals = new();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--xbe-image", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "xbe-image", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(a, "--type", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: --type requires logo, title or save\n");
                    return 1;
                }

                type = args[++i];
            }
            else if (string.Equals(a, "-o", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--output", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: -o requires an output path\n");
                    return 1;
                }

                output = args[++i];
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                // xbe-image has always overwritten its output; keep that
                // behavior while accepting the shared overwrite flags.
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for xbe-image: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (positionals.Count is not (1 or 2))
        {
            Logger.LogErr("Error: xbe-image requires <image> <internal-path> or one standalone .xbe\n");
            PrintUsage();
            return 1;
        }

        if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(output))
        {
            Logger.LogErr("Error: xbe-image requires --type and -o\n");
            PrintUsage();
            return 1;
        }

        XbeImageKind kind;
        if (string.Equals(type, "logo", StringComparison.OrdinalIgnoreCase))
            kind = XbeImageKind.Logo;
        else if (string.Equals(type, "title", StringComparison.OrdinalIgnoreCase))
            kind = XbeImageKind.Title;
        else if (string.Equals(type, "save", StringComparison.OrdinalIgnoreCase))
            kind = XbeImageKind.Save;
        else
        {
            Logger.LogErr($"Error: unknown XBE image type '{type}' (expected logo, title or save)\n");
            return 1;
        }

        string extension = Path.GetExtension(output);
        bool png = string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase);
        bool dds = string.Equals(extension, ".dds", StringComparison.OrdinalIgnoreCase);
        if (!png && !dds)
        {
            Logger.LogErr("Error: output must end in .png or .dds\n");
            return 1;
        }

        try
        {
            bool loose = positionals.Count == 1;
            XbeImage? image = loose
                ? XbeAssets.GetLooseImage(positionals[0], kind)
                : XbeAssets.GetImage(positionals[0], positionals[1], kind);
            if (image is null)
            {
                string where = loose ? positionals[0] : $"{positionals[0]} at {positionals[1]}";
                Logger.LogErr($"Error: no {type} image in {where}\n");
                return 1;
            }

            byte[]? data = png ? image.Png : image.Dds;
            if (data is null)
            {
                string assetPath = loose ? positionals[0] : positionals[1];
                Logger.LogErr($"Error: {type} image in {assetPath} could not be decoded to " +
                              $"{(png ? "PNG" : "DDS")} (format: {image.PixelFormat})\n");
                return 1;
            }

            string? directory = Path.GetDirectoryName(Path.GetFullPath(output));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllBytes(output, data);
            Logger.Log($"Wrote {type} image ({image.Width}x{image.Height}, {image.PixelFormat}) to {output}\n");
            return 0;
        }
        catch (Exception ex)
        {
            Logger.LogErr($"Error reading XBE image from {positionals[0]}: {ex.Message}\n");
            return 1;
        }
    }

    /// <summary>
    /// <c>xex-image &lt;image&gt; &lt;internal-path&gt; --type thumbnail -o &lt;out.png&gt;</c>
    /// (or the standalone <c>.xex</c> form): exports the XDBF <c>0x8000</c>
    /// thumbnail payload.
    /// </summary>
    private static int RunXexImageMode(string[] args)
    {
        string? type = null;
        string? output = null;
        bool assumeYes = false;
        bool assumeNo = false;
        List<string> positionals = new();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--xex-image", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "xex-image", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(a, "--type", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: --type requires thumbnail\n");
                    return 1;
                }

                type = args[++i];
            }
            else if (string.Equals(a, "-o", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--output", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: -o requires an output path\n");
                    return 1;
                }

                output = args[++i];
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
            {
                assumeYes = true;
            }
            else if (string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                assumeNo = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for xex-image: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (positionals.Count is not (1 or 2))
        {
            Logger.LogErr("Error: xex-image requires <image> <internal-path> or one standalone .xex\n");
            PrintUsage();
            return 1;
        }

        if (!string.Equals(type, "thumbnail", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(output))
        {
            Logger.LogErr("Error: xex-image requires --type thumbnail and -o <out.png>\n");
            PrintUsage();
            return 1;
        }

        string extension = Path.GetExtension(output);
        if (!string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase))
        {
            Logger.LogErr("Error: xex-image output must end in .png\n");
            return 1;
        }

        if (!OverwritePrompt.ConfirmOverwrite(output, assumeYes, assumeNo))
        {
            return 1;
        }

        try
        {
            bool loose = positionals.Count == 1;
            XexTitleInfo? title = loose
                ? XisoReader.GetLooseXexTitleInfo(positionals[0])
                : XisoReader.GetXexTitleInfo(positionals[0], positionals[1]);
            if (title is null)
            {
                Logger.LogErr($"Error: not an XEX2 executable: {(loose ? positionals[0] : positionals[1])}\n");
                return 1;
            }

            byte[]? thumbnail = title.Thumbnail;
            if (thumbnail is not { Length: > 0 })
            {
                Logger.LogErr($"Error: no thumbnail resource in {title.XexPath}\n");
                return 1;
            }

            ReadOnlySpan<byte> pngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            if (thumbnail.Length < pngMagic.Length || !thumbnail.AsSpan(0, pngMagic.Length).SequenceEqual(pngMagic))
            {
                Logger.LogErr(
                    $"Error: thumbnail in {title.XexPath} is not a PNG payload " +
                    $"({thumbnail.Length} bytes, first byte 0x{thumbnail[0]:X2})\n");
                return 1;
            }

            string? directory = Path.GetDirectoryName(Path.GetFullPath(output));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllBytes(output, thumbnail);
            Logger.Log($"Wrote thumbnail ({thumbnail.Length} bytes) to {output}\n");
            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Logger.LogErr($"Error reading XEX thumbnail: {ex.Message}\n");
            return 1;
        }
    }

    /// <summary>
    /// CLI-008: every existing numbered part path for <paramref name="splitBase"/>
    /// (<c>base.1.iso</c>, <c>base.2.iso</c>, including stale parts beyond the
    /// count the current split would produce). Empty when the source cannot be
    /// probed - the split call itself then reports the real error and nothing
    /// is deleted.
    /// </summary>
    private static List<string> FindExistingSplitParts(string iso, string splitBase)
    {
        List<string> existing = [];
        try
        {
            if (!File.Exists(iso) || !XisoReader.GetVolumeInfo(iso).IsValid)
                return existing;

            string fullBase = Path.GetFullPath(splitBase);
            if (fullBase.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            {
                fullBase = fullBase[..^4];
            }

            string directory = Path.GetDirectoryName(fullBase) ?? ".";
            string stem = Path.GetFileName(fullBase);
            if (stem.Length == 0)
                return existing;

            string prefix = stem + ".";
            const string extension = ".iso";
            List<(int Index, string Path)> found = [];
            foreach (string candidate in Directory.EnumerateFiles(directory))
            {
                string name = Path.GetFileName(candidate);
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ||
                    name.Length <= prefix.Length + extension.Length)
                {
                    continue;
                }

                string digits = name[prefix.Length..^extension.Length];
                if (digits.Length == 0 || digits[0] == '0' ||
                    !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                    index < 1)
                {
                    continue;
                }

                found.Add((index, candidate));
            }

            found.Sort(static (a, b) => a.Index != b.Index
                ? a.Index.CompareTo(b.Index)
                : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
            existing.AddRange(found.Select(static item => item.Path));
        }
        catch
        {
            // Probing must never fail the command; Split reports real errors.
            existing.Clear();
        }

        return existing;
    }

    private static int RunConvertMode(string[] args, int optind)
    {
        bool assumeYes = false;
        bool assumeNo = false;
        bool removeUpdate = false;
        string? format = null;
        int zarLevel = 6;
        int? skipSectors = null;
        int? prependSectors = null;
        ulong? createFileTime = null;
        bool deterministic = false;
        CliValidationFlags validation = new();
        BatchOptions batch = new();
        List<string> positionals = new();

        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (BatchConversion.TryConsume(args, ref i, batch, out string? batchFlagError))
            {
                if (batchFlagError != null)
                {
                    Logger.LogErr($"Error: {batchFlagError}\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "--format", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Logger.LogErr("Error: convert --format requires iso or zar\n");
                    return 1;
                }

                string value = args[++i];
                if (string.Equals(value, "iso", StringComparison.OrdinalIgnoreCase))
                {
                    format = "iso";
                }
                else if (string.Equals(value, "zar", StringComparison.OrdinalIgnoreCase))
                {
                    format = "zar";
                }
                else
                {
                    Logger.LogErr("Error: convert --format requires iso or zar\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "--skip-sectors", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--offset", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length &&
                    int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out int skipValue) && skipValue >= 0)
                {
                    skipSectors = skipValue;
                    i++;
                }
                else
                {
                    Logger.LogErr(
                        "Error: --skip-sectors/--offset requires a non-negative integer (number of 2048-byte sectors)\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "--prepend-sectors", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length &&
                    int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out int prependValue) && prependValue >= 0)
                {
                    prependSectors = prependValue;
                    i++;
                }
                else
                {
                    Logger.LogErr(
                        "Error: --prepend-sectors requires a non-negative integer (number of 2048-byte sectors)\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "--file-time", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length &&
                    FileTimeHelper.TryParseFileTime(args[i + 1], out ulong raw, out _))
                {
                    createFileTime = raw;
                    i++;
                }
                else
                {
                    Logger.LogErr(
                        "Error: --file-time requires a value (ISO-8601, decimal raw, 0x hex, 'now', or '0' for deterministic images)\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "--deterministic", StringComparison.OrdinalIgnoreCase))
            {
                deterministic = true;
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
            {
                assumeYes = true;
            }
            else if (string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                assumeNo = true;
            }
            else if (string.Equals(a, "--zar-level", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length ||
                    !int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out zarLevel) ||
                    zarLevel < 1 || zarLevel > 22)
                {
                    Logger.LogErr("Error: --zar-level requires an integer from 1 to 22\n");
                    return 1;
                }

                i++;
            }
            else if (string.Equals(a, "--remove-update", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "-s", StringComparison.OrdinalIgnoreCase))
            {
                removeUpdate = true;
            }
            else if (CliValidation.TryConsume(args, ref i, validation, out string? validationError))
            {
                if (validationError != null)
                {
                    Logger.LogErr(validationError);
                    return 1;
                }
            }
            else if (string.Equals(a, "-q", StringComparison.Ordinal))
            {
                Logger.Quiet = true;
            }
            else if (string.Equals(a, "-Q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = Logger.RealQuiet = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for convert: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (assumeYes && assumeNo)
        {
            Logger.LogErr("[ERROR] Cannot use both --no (-n) and --yes (-y)\n");
            return 1;
        }

        if (deterministic && createFileTime.HasValue && createFileTime.Value != 0)
        {
            Logger.LogErr("Error: --deterministic conflicts with an explicit non-zero --file-time\n");
            return 1;
        }

        if (deterministic)
            createFileTime = 0;

        string? batchError = BatchConversion.Validate(batch);
        if (batchError != null)
        {
            Logger.LogErr($"Error: {batchError}\n");
            return 1;
        }

        if (batch.Directory != null)
        {
            if (positionals.Count > 0)
            {
                Logger.LogErr("Error: --batch cannot be combined with explicit source or output paths\n");
                return 1;
            }

            if (validation.ReportPath != null)
            {
                Logger.LogErr("Error: --validate-report cannot be combined with --batch\n");
                return 1;
            }

            string batchFormat = format ?? "zar";
            if (string.Equals(batchFormat, "zar", StringComparison.OrdinalIgnoreCase))
            {
                if (prependSectors is > 0)
                {
                    Logger.LogErr(
                        "Error: ZArchive output cannot represent prepended sectors; omit --prepend-sectors or use --format iso\n");
                    return 1;
                }

                if (createFileTime is > 0)
                {
                    Logger.LogErr(
                        "Error: ZArchive output does not store a volume FILETIME; omit --file-time or use 0/--deterministic\n");
                    return 1;
                }
            }

            batch.AssumeYes = assumeYes;
            batch.AssumeNo = assumeNo;
            return RunConvertBatch(batch, batchFormat, zarLevel, validation, removeUpdate, createFileTime,
                skipSectors, prependSectors);
        }

        if (format != null)
        {
            Logger.LogErr("Error: --format requires --batch; single-file convert infers the direction from the extensions\n");
            return 1;
        }

        if (positionals.Count != 2)
        {
            Logger.LogErr(
                "Error: convert requires <source.iso|xiso|img|cso|cci|god|stfs|zar> <output.iso|output.cso|output.cci|output.zar>\n");
            return 1;
        }

        string source = positionals[0];
        string output = positionals[1];
        if (!File.Exists(source) && !Directory.Exists(source))
        {
            Logger.LogErr($"Error: source image not found: {source}\n");
            return 1;
        }

        XisoConversionFormat outputFormat;
        try
        {
            outputFormat = XisoConverter.GetOutputFormat(output);
        }
        catch (ArgumentException ex)
        {
            Logger.LogErr($"Error: {ex.Message}\n");
            return 1;
        }

        string? convertRefusal = CliOutputGuard.CheckImageOutput(source, output);
        if (convertRefusal == null)
            convertRefusal = CheckGodHeaderCollision(source, output);
        if (convertRefusal == null)
            convertRefusal = CheckConvertPartsCollision(source, output);
        if (convertRefusal != null)
        {
            Logger.LogErr(convertRefusal);
            return 1;
        }

        if (File.Exists(source) && StfsPackage.IsStfsPackage(source) && skipSectors is > 0)
        {
            Logger.LogErr(
                "Error: --skip-sectors is not supported for STFS packages; the package has no disc-sector layout\n");
            return 1;
        }

        if (outputFormat == XisoConversionFormat.Zar)
        {
            if (prependSectors is > 0)
            {
                Logger.LogErr(
                    "Error: ZArchive output cannot represent prepended sectors; omit --prepend-sectors or use a .iso/.cso/.cci target\n");
                return 1;
            }

            if (createFileTime is > 0)
            {
                Logger.LogErr(
                    "Error: ZArchive output does not store a volume FILETIME; omit --file-time or use 0/--deterministic\n");
                return 1;
            }
        }

        if (!OverwritePrompt.ConfirmOverwrite(output, assumeYes, assumeNo)) return 1;

        XisoConversionOptions conversionOptions =
            BuildConversionOptions(zarLevel, createFileTime, removeUpdate, skipSectors, prependSectors);
        XisoValidationOptions validationOptions = new()
        {
            RemoveSystemUpdate = removeUpdate,
            SkipSectors = skipSectors,
            OutputSkipSectors = prependSectors is > 0 ? prependSectors : null,
        };

        int Finish(int conversionRc, string sourcePath, string outputPath)
        {
            if (conversionRc != 0)
            {
                BatchConversion.WriteSingleReport(batch, "convert", sourcePath, outputPath, 1, "conversion failed");
                return 1;
            }

            int finalRc = validation.Requested
                ? CliValidation.Run(validation, sourcePath, outputPath, validationOptions)
                : 0;
            BatchConversion.WriteSingleReport(batch, "convert", sourcePath, outputPath,
                finalRc == 0 ? 0 : finalRc == 2 ? 2 : 1,
                finalRc == 0 ? null : finalRc == 2 ? "validation failed" : "failed");
            return finalRc;
        }

        try
        {
            XisoConverter.Convert(source, output, outputFormat, conversionOptions);
            return Finish(0, source, output);
        }
        catch (Exception ex)
        {
            BatchConversion.WriteSingleReport(batch, "convert", source, output, 1, ex.Message);
            Logger.LogErr($"Error converting: {ex.Message}\n");
            return 1;
        }
    }

    private static XisoConversionOptions BuildConversionOptions(int zarLevel, ulong? fileTime, bool removeUpdate,
        int? skipSectors, int? prependSectors) =>
        new()
        {
            SkipSectors = skipSectors,
            PrependSectors = prependSectors,
            RemoveSystemUpdate = removeUpdate,
            FileTime = fileTime,
            ZarCompressor = CreateZarCompressor(zarLevel),
            Quiet = Logger.Quiet,
        };

    private static string? CheckConvertPartsCollision(string source, string output)
    {
        try
        {
            if (XisoImageSource.TryDetect(source, out XisoImageSourceInfo? info) && info is not null)
            {
                foreach (string part in info.Parts)
                {
                    if (XisoPaths.AreSamePath(part, output))
                    {
                        return $"Error: output {output} is part of the input {source}; choose another name\n";
                    }
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "CheckConvertPartsCollision failed for {Source}", source);
            return $"Error: could not verify output {output} against {source} ({ex.Message}); refusing to overwrite\n";
        }
    }

    /// <summary>
    /// Phase 5: <c>convert --batch --format iso|zar</c>. <c>zar</c> (the
    /// default) packs every plain ISO into a ZArchive; <c>iso</c> expands every
    /// ZArchive back to a plain ISO. Both directions use the direct
    /// <see cref="XisoConverter"/> pipeline.
    /// </summary>
    private static int RunConvertBatch(BatchOptions batch, string format, int zarLevel,
        CliValidationFlags validation, bool removeUpdate = false, ulong? fileTime = null,
        int? skipSectors = null, int? prependSectors = null)
    {
        bool toZar = string.Equals(format, "zar", StringComparison.OrdinalIgnoreCase);
        XisoConversionFormat outputFormat = toZar ? XisoConversionFormat.Zar : XisoConversionFormat.Iso;
        XisoConversionOptions conversionOptions =
            BuildConversionOptions(zarLevel, fileTime, removeUpdate, skipSectors, prependSectors);
        XisoValidationOptions validationOptions = new()
        {
            RemoveSystemUpdate = removeUpdate,
            SkipSectors = skipSectors,
            OutputSkipSectors = prependSectors is > 0 ? prependSectors : null,
        };

        List<string> sources;
        try
        {
            sources = BatchConversion.EnumerateSources(batch.Directory!, batch.Recursive,
                includeFirstPart: false,
                extensions: toZar ? [".iso", ".xiso"] : [".zar"]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "scanning the batch directory", batch.Directory)}\n");
            return 1;
        }

        if (sources.Count == 0)
        {
            string kind = toZar ? "unsplit .iso/.xiso" : ".zar";
            Logger.LogErr($"Error: no {kind} files found in {batch.Directory}\n");
            return 1;
        }

        return BatchConversion.Run(
            "convert",
            batch,
            sources,
            (source, index) => BatchConversion.OutputPath(source, batch.OutputName, format, appendExtension: true, index),
            (_, output) => [output],
            (source, output) =>
            {
                XisoConverter.Convert(source, output, outputFormat, conversionOptions);
                return 0;
            },
            CliOutputGuard.CheckImageOutput,
            validation.Requested
                ? (source, output) => CliValidation.Run(validation, source, output, validationOptions)
                : null);
    }

    private static int RunSplitMode(string[] args, int optind)
    {
        string? sizeText = null;
        string? outputBase = null;
        bool assumeYes = false;
        bool assumeNo = false;
        BatchOptions batch = new();
        List<string> positionals = new();

        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (BatchConversion.TryConsume(args, ref i, batch, out string? batchFlagError))
            {
                if (batchFlagError != null)
                {
                    Logger.LogErr($"Error: {batchFlagError}\n");
                    return 1;
                }
            }
            else if (string.Equals(a, "--size", StringComparison.OrdinalIgnoreCase))
            {
                if (++i >= args.Length)
                {
                    Logger.LogErr("Error: --size requires a value (bytes, e.g. 732M, or 'half')\n");
                    PrintUsage();
                    return 1;
                }

                sizeText = args[i];
            }
            else if (string.Equals(a, "--output", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "-o", StringComparison.OrdinalIgnoreCase))
            {
                if (++i >= args.Length)
                {
                    Logger.LogErr("Error: --output requires a base path\n");
                    PrintUsage();
                    return 1;
                }

                outputBase = args[i];
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
            {
                assumeYes = true;
            }
            else if (string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                assumeNo = true;
            }
            else if (string.Equals(a, "-q", StringComparison.Ordinal))
            {
                Logger.Quiet = true;
            }
            else if (string.Equals(a, "-Q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = Logger.RealQuiet = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (string.Equals(a, "-v", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase))
            {
                Console.Write(Constants.Banner);
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for split: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        bool halves = false;
        long partSize = XisoSplitter.DefaultPartSizeBytes;
        if (sizeText != null)
        {
            if (!TryParseSplitSize(sizeText, out partSize, out halves))
            {
                Logger.LogErr($"Error: invalid --size '{sizeText}' (bytes, K/M/G suffix, or 'half')\n");
                return 1;
            }

            if (!halves && partSize < Constants.SectorSize)
            {
                Logger.LogErr($"Error: --size must be at least one sector ({Constants.SectorSize} bytes)\n");
                return 1;
            }

            if (!halves && partSize > Constants.FatxMaxFileSize)
            {
                Logger.LogErr($"Warning: --size {partSize:N0} exceeds the conservative FATX " +
                              $"file-size cap ({Constants.FatxMaxFileSize:N0} bytes); " +
                              "FATX targets cannot store parts this large\n");
            }
        }

        if (assumeYes && assumeNo)
        {
            Logger.LogErr("[ERROR] Cannot use both --no (-n) and --yes (-y)\n");
            return 1;
        }

        string? batchError = BatchConversion.Validate(batch);
        if (batchError != null)
        {
            Logger.LogErr($"Error: {batchError}\n");
            return 1;
        }

        if (batch.Directory != null)
        {
            if (positionals.Count > 0 || outputBase != null)
            {
                Logger.LogErr("Error: --batch cannot be combined with explicit images or --output\n");
                return 1;
            }

            batch.AssumeYes = assumeYes;
            batch.AssumeNo = assumeNo;
            return RunSplitBatch(batch, partSize, halves);
        }

        if (positionals.Count == 0)
        {
            Logger.LogErr("Error: split requires at least one image\n");
            PrintUsage();
            return 1;
        }

        if (outputBase != null && positionals.Count > 1)
        {
            Logger.LogErr("Error: --output accepts a single base path; pass one image at a time\n");
            return 1;
        }

        int exit = 0;
        List<JsonReportItem> splitReportItems = [];
        foreach (string iso in positionals)
        {
            try
            {
                if (StfsPackage.IsStfsPackage(iso))
                {
                    Logger.LogErr($"Error: cannot split STFS package '{iso}'; " +
                                  "convert it to ISO first (XISOSharp convert)\n");
                    splitReportItems.Add(new JsonReportItem(iso, null, "failed", 1,
                        "cannot split STFS package"));
                    exit = 1;
                    continue;
                }

                if (File.Exists(iso) &&
                    (!XisoImageSource.TryDetect(iso, out XisoImageSourceInfo? splitInfo) ||
                     splitInfo is null || splitInfo.Format != XisoImageFormat.Iso))
                {
                    Logger.LogErr($"Error: cannot split '{iso}' directly: input is not a plain .iso image; " +
                                  "decompress/convert it to ISO first\n");
                    splitReportItems.Add(new JsonReportItem(iso, null, "failed", 1,
                        "input is not a plain .iso image"));
                    exit = 1;
                    continue;
                }

                string splitBase = outputBase
                                   ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(iso)) ?? "",
                                       Path.GetFileNameWithoutExtension(iso));
                // CLI-008: prompt before clobbering existing parts (-y deletes the
                // confirmed colliders first, -n/refusal skips the image).
                List<string> collisions = FindExistingSplitParts(iso, splitBase);
                bool refused = false;
                foreach (string collider in collisions)
                {
                    if (XisoPaths.AreSamePath(collider, iso))
                    {
                        Logger.LogErr($"Error splitting {iso}: output part {collider} is the same file as the input; " +
                                      "choose another base\n");
                        exit = 1;
                        refused = true;
                        break;
                    }

                    if (!OverwritePrompt.ConfirmOverwrite(collider, assumeYes, assumeNo))
                    {
                        Logger.LogErr($"Error splitting {iso}: not overwriting existing {collider}\n");
                        exit = 1;
                        refused = true;
                        break;
                    }
                }

                if (!refused && collisions.Count > 0)
                {
                    // The source probed valid inside FindExistingSplitParts, so
                    // removing the confirmed colliders cannot strand a bad split.
                    foreach (string collider in collisions)
                    {
                        try
                        {
                            File.Delete(collider);
                        }
                        catch (Exception ex)
                        {
                            Logger.LogErr($"Error splitting {iso}: cannot remove {collider}: {ex.Message}\n");
                            exit = 1;
                            refused = true;
                            break;
                        }
                    }
                }

                if (refused)
                {
                    splitReportItems.Add(new JsonReportItem(iso, splitBase, "failed", 1, "output collision"));
                    continue;
                }

                IReadOnlyList<string> parts = halves
                    ? XisoReader.SplitXisoHalves(iso, splitBase)
                    : XisoReader.SplitXiso(iso, splitBase, partSize);
                splitReportItems.Add(new JsonReportItem(iso, parts.Count > 0 ? parts[0] : splitBase, "ok", 0));
                foreach (string part in parts)
                    Logger.Log($"split: {part}\n");
            }
            catch (Exception ex)
            {
                splitReportItems.Add(new JsonReportItem(iso, null, "failed", 1, ex.Message));
                Logger.LogErr($"Error splitting {iso}: {ex.Message}\n");
                exit = 1;
            }
        }

        BatchConversion.WriteReport(batch, "split", splitReportItems,
            splitReportItems.Count(static item => string.Equals(item.Status, "ok", StringComparison.Ordinal)),
            splitReportItems.Count(static item => string.Equals(item.Status, "skipped", StringComparison.Ordinal)),
            splitReportItems.Count(static item => !string.Equals(item.Status, "ok", StringComparison.Ordinal)),
            0, 0);
        return exit;
    }

    /// <summary>
    /// Phase 5: <c>split --batch</c>. Splits every unsplit ISO in the batch
    /// directory, reusing the shared skip/continue/parallel policy.
    /// </summary>
    private static int RunSplitBatch(BatchOptions batch, long partSize, bool halves)
    {
        List<string> sources;
        try
        {
            sources = BatchConversion.EnumerateSources(batch.Directory!, batch.Recursive,
                includeFirstPart: false, ".iso", ".xiso");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogErr($"Error: {HostIoDiagnostics.Describe(ex, "scanning the batch directory", batch.Directory)}\n");
            return 1;
        }

        if (sources.Count == 0)
        {
            Logger.LogErr($"Error: no unsplit .iso/.xiso files found in {batch.Directory}\n");
            return 1;
        }

        return BatchConversion.Run(
            "split",
            batch,
            sources,
            (source, index) => BatchConversion.OutputPath(source, batch.OutputName, "iso", appendExtension: false, index),
            (source, output) => BatchConversion.SplitTargets(source, output, partSize, halves),
            (source, output) =>
            {
                if (!XisoImageSource.TryDetect(source, out XisoImageSourceInfo? splitInfo) ||
                    splitInfo is null || splitInfo.Format != XisoImageFormat.Iso || splitInfo.IsSplit)
                {
                    throw new NotSupportedException(
                        $"cannot split '{source}': input is not a plain .iso image");
                }

                // The runner confirmed every existing part before this point.
                foreach (string target in BatchConversion.SplitTargets(source, output, partSize, halves))
                {
                    if (File.Exists(target))
                        File.Delete(target);
                }

                IReadOnlyList<string> parts = halves
                    ? XisoReader.SplitXisoHalves(source, output)
                    : XisoReader.SplitXiso(source, output, partSize);
                foreach (string part in parts)
                    Logger.Log($"split: {part}\n");
                return 0;
            });
    }

    /// <summary>
    /// Returns the matching input part path when <paramref name="output"/> is
    /// the first part or any existing sibling of <paramref name="firstPart"/>.
    /// </summary>
    private static string? FindJoinInputPartCollision(string firstPart, string output)
    {
        if (XisoPaths.AreSamePath(firstPart, output))
            return firstPart;
        if (!XisoSplitter.IsSplitPath(firstPart))
            return null;

        string baseName = firstPart[..^6];
        string extension = firstPart[^4..];
        for (int index = 2; ; index++)
        {
            string part = $"{baseName}.{index}{extension}";
            if (!File.Exists(part))
                break;
            if (XisoPaths.AreSamePath(part, output))
                return part;
        }

        return null;
    }

    private static int RunJoinMode(string[] args, int optind)
    {
        string? outputPath = null;
        bool assumeYes = false;
        bool assumeNo = false;
        List<string> positionals = new();

        for (int i = optind; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--output", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "-o", StringComparison.OrdinalIgnoreCase))
            {
                if (++i >= args.Length)
                {
                    Logger.LogErr("Error: --output requires a file path\n");
                    PrintUsage();
                    return 1;
                }

                outputPath = args[i];
            }
            else if (string.Equals(a, "-y", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
            {
                assumeYes = true;
            }
            else if (string.Equals(a, "-n", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--no", StringComparison.OrdinalIgnoreCase))
            {
                assumeNo = true;
            }
            else if (string.Equals(a, "-q", StringComparison.Ordinal))
            {
                Logger.Quiet = true;
            }
            else if (string.Equals(a, "-Q", StringComparison.OrdinalIgnoreCase))
            {
                Logger.Quiet = Logger.RealQuiet = true;
            }
            else if (string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage();
                return 0;
            }
            else if (string.Equals(a, "-v", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase))
            {
                Console.Write(Constants.Banner);
                return 0;
            }
            else if (a.StartsWith('-'))
            {
                Logger.LogErr($"Error: unknown option for join: {a}\n");
                PrintUsage();
                return 1;
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (positionals.Count == 0)
        {
            Logger.LogErr("Error: join requires at least one *.1.iso part\n");
            PrintUsage();
            return 1;
        }

        if (outputPath != null && positionals.Count > 1)
        {
            Logger.LogErr("Error: --output accepts a single file; pass one part set at a time\n");
            return 1;
        }

        int exit = 0;
        foreach (string first in positionals)
        {
            try
            {
                // CLI-007: require the .1.iso suffix instead of slicing blindly
                // (short/foreign names threw ArgumentOutOfRangeException).
                if (!XisoSplitter.IsSplitPath(first))
                {
                    Logger.LogErr($"Error joining {first}: expected the first split part (*.1.iso)\n");
                    exit = 1;
                    continue;
                }

                string joined = outputPath
                                ?? first[..^6] + first[^4..];
                // CLI-008: prompt before clobbering an existing output, but never
                // treat one of the input parts as a disposable output.
                string? partCollision = FindJoinInputPartCollision(first, joined);
                if (partCollision != null)
                {
                    Logger.LogErr($"Error joining {first}: output {joined} is one of the split parts; " +
                                  "choose another name\n");
                    exit = 1;
                    continue;
                }

                if (File.Exists(joined))
                {
                    if (!File.Exists(first))
                    {
                        Logger.LogErr($"Error joining {first}: split part not found\n");
                        exit = 1;
                        continue;
                    }

                    if (!OverwritePrompt.ConfirmOverwrite(joined, assumeYes, assumeNo))
                    {
                        Logger.LogErr($"Error joining {first}: not overwriting existing {joined}\n");
                        exit = 1;
                        continue;
                    }

                    try
                    {
                        File.Delete(joined);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogErr($"Error joining {first}: cannot remove {joined}: {ex.Message}\n");
                        exit = 1;
                        continue;
                    }
                }

                XisoReader.JoinSplitXiso(first, joined);
                Logger.Log($"join: {joined}\n");
            }
            catch (Exception ex)
            {
                Logger.LogErr($"Error joining {first}: {ex.Message}\n");
                exit = 1;
            }
        }

        return exit;
    }

    /// <summary>
    /// Parses a <c>--size</c> value for split mode: a plain byte count with an
    /// optional K/M/G (binary) suffix, or <c>half</c>/<c>halves</c>.
    /// </summary>
    private static bool TryParseSplitSize(string text, out long bytes, out bool halves)
    {
        bytes = 0;
        halves = false;
        if (string.Equals(text, "half", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, "halves", StringComparison.OrdinalIgnoreCase))
        {
            halves = true;
            return true;
        }

        long multiplier = 1;
        string digits = text;
        if (text.Length > 1 && char.IsAsciiLetter(text[^1]))
        {
            multiplier = char.ToUpperInvariant(text[^1]) switch
            {
                'K' => 1024L,
                'M' => 1024L * 1024,
                'G' => 1024L * 1024 * 1024,
                _ => 0,
            };
            if (multiplier == 0)
                return false;
            digits = text[..^1];
        }

        if (!long.TryParse(digits, CultureInfo.InvariantCulture, out long count) || count <= 0)
            return false;
        try
        {
            bytes = checked(count * multiplier);
        }
        catch (OverflowException)
        {
            return false;
        }

        return bytes > 0;
    }

    private static string DeriveRedumpPath(string xisoPath)
    {
        string dir = Path.GetDirectoryName(xisoPath) ?? "";
        string full = Path.GetFileName(xisoPath);
        string baseName = full;
        if (full.EndsWith(".xiso", StringComparison.OrdinalIgnoreCase))
        {
            baseName = full[..^5];
        }
        else if (full.EndsWith(".zar", StringComparison.OrdinalIgnoreCase) ||
                 full.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
        {
            baseName = full[..^4];
        }

        return Path.Combine(dir, baseName + ".redump.iso");
    }

    private static int RunRedumpBatch(List<string> isoFiles, bool video, bool random, bool seed, bool wipe, bool trim,
        bool petrify, bool update, bool zar, string? outputName,
        bool assumeYes, bool assumeNo, int jobs = 1, ZarCollisionPolicy? policy = null, int zarLevel = 6,
        bool strictNames = false, CliValidationFlags? validation = null,
        HashAlgorithmName petrifyHashAlgorithm = default)
    {
        validation ??= new CliValidationFlags();
        // Single-output guard
        bool singleModeCount = new[] { video, random, seed, wipe, trim, petrify, update, zar }.Count(b => b) == 1;
        // CLI-014: -o with several redump modes used to skip the single-input
        // guard below and then be ignored per-file. Fail loudly instead.
        if (outputName != null && !singleModeCount)
        {
            Logger.LogErr("Error: -o <output> requires exactly one redump mode and a single input file\n");
            return 1;
        }

        if (outputName != null && isoFiles.Count != 1 && singleModeCount)
        {
            Logger.LogErr("Error: -o <output> can only be used with a single input file\n");
            return 1;
        }

        // #15 (xdvdfs #36): a single-input -o must not point back at the input.
        if (outputName != null && singleModeCount && isoFiles.Count == 1)
        {
            string? batchRefusal = CliOutputGuard.CheckSingleInputOutput(isoFiles[0], outputName);
            if (batchRefusal != null)
            {
                Logger.LogErr(batchRefusal);
                return 1;
            }
        }

        int exit = 0;

        // Container inputs are not raw sector images. Refuse them before any
        // mode touches the file so a .cci/.cso/.zar/split set gets a clear
        // "decompress/convert/join first" message instead of a TOC parse error.
        List<string> supportedInputs = new(isoFiles.Count);
        foreach (string iso in isoFiles)
        {
            string? refusal = RedumpInputRefusal(iso);
            if (refusal is null)
            {
                supportedInputs.Add(iso);
                continue;
            }

            if (singleModeCount)
            {
                Logger.LogErr($"Error: redump operations require a plain ISO; {refusal}\n");
                exit = 1;
            }
            else
            {
                Logger.Log($"[INFO] Skipping {iso}: {refusal}\n");
            }
        }

        if (supportedInputs.Count == 0) return exit;
        isoFiles = supportedInputs;

        // ZarManager-style batch: a lone --zar over several inputs with an
        // explicit (non-interactive) policy packs in parallel.
        if (zar && singleModeCount && policy.HasValue && jobs > 1 && isoFiles.Count > 1)
        {
            int failures = 0;
            Parallel.ForEach(isoFiles, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, jobs) }, iso =>
            {
                int packRc = DeriveAndPackZar(iso, policy.Value);
                if (packRc == 2)
                {
                    Interlocked.Exchange(ref failures, 2);
                }
                else if (packRc != 0)
                {
                    Interlocked.CompareExchange(ref failures, 1, 0);
                }
            });
            return failures != 0 ? (exit == 0 ? failures : exit) : exit;
        }

        foreach (string iso in isoFiles)
        {
            long size;
            try
            {
                size = new FileInfo(iso).Length;
            }
            catch
            {
                Logger.LogErr($"Cannot stat {iso}\n");
                exit = 1;
                continue;
            }

            int redumpType = XgdTables.GetRedumpIsoTypeBySize(size);
            int vidType = XgdTables.GetVideoTypeBySize(size);
            bool isRedump = redumpType >= 0;
            bool isVideo = vidType >= 0;

            // Derive isoOffset / length for partition ops
            long isoOffset = 0;
            long xisoLen = size;
            if (isRedump)
            {
                int videoTypeForRedump = -1;
                // Need to get videoType via PVD for wave-dependent sizes — open file
                try
                {
                    using FileStream fs = new(iso, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                    videoTypeForRedump = XgdTables.GetVideoType(fs, redumpType);
                }
                catch
                {
                    // ignored
                }

                int vType = videoTypeForRedump >= 0 ? videoTypeForRedump : 0;
                int xsType = XgdTables.GetXisoTypeFromVideo(vType);
                if (xsType < 0 || xsType >= XgdTables.XisoOffset.Length)
                    xsType = redumpType >= 0 ? XgdTables.GetXgdType(redumpType) : 0;
                isoOffset = XgdTables.XisoOffset[xsType];
                xisoLen = XgdTables.XisoLength[xsType];
            }

            string dir = Path.GetDirectoryName(iso) ?? "";
            string full = Path.GetFileName(iso);
            string baseName = full;
            if (full.EndsWith(".redump.iso", StringComparison.OrdinalIgnoreCase))
                baseName = full[..^".redump.iso".Length];
            else if (full.EndsWith(".video.iso", StringComparison.OrdinalIgnoreCase))
                baseName = full[..^".video.iso".Length];
            else if (full.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) baseName = full[..^".iso".Length];
            else if (full.EndsWith(".xiso", StringComparison.OrdinalIgnoreCase)) baseName = full[..^".xiso".Length];

            if (video)
            {
                if (!isRedump)
                {
                    if (singleModeCount)
                    {
                        Logger.LogErr($"[ERROR] --video requires a Redump ISO (got {iso} size {size})\n");
                        exit = 1;
                    }
                    else
                    {
                        Logger.Log($"[INFO] Skipping --video for non-Redump {iso}\n");
                    }
                }
                else
                {
                    string outVideo = (outputName != null && singleModeCount)
                        ? outputName
                        : Path.Combine(dir, baseName + ".video.iso");
                    if (!ConfirmOutput(outVideo, $"--video for {iso}"))
                    {
                        // Skipped by user choice (-n refusal already failed this file above).
                    }
                    else if (!XisoRedump.TryExtractVideo(iso, outVideo, out string? outPath, Logger.Quiet))
                    {
                        Logger.LogErr($"[ERROR] Failed extracting video from {iso}\n");
                        exit = 1;
                    }
                    else
                    {
                        Logger.Log($"Video extracted to {outPath}\n");
                    }
                }
            }

            if (update)
            {
                if (isVideo)
                {
                    string outUpd = (outputName != null && singleModeCount)
                        ? outputName
                        : Path.Combine(dir, "su20076000_00000000");
                    if (!ConfirmOutput(outUpd, $"--update for {iso}"))
                    {
                        // Skipped by user choice (-n refusal already failed this file above).
                    }
                    else if (!XisoRedump.TryExtractUpdate(iso, outUpd, wipe: true, quiet: Logger.Quiet))
                    {
                        Logger.LogErr($"[ERROR] Failed extracting update from video {iso}\n");
                        exit = 1;
                    }
                    else
                    {
                        Logger.Log($"Update extracted to {outUpd}\n");
                    }
                }
                else if (isRedump)
                {
                    // Need video file — if video was just extracted, it will exist at derived path
                    string videoPath = Path.Combine(dir, baseName + ".video.iso");
                    if (!File.Exists(videoPath))
                    {
                        if (singleModeCount)
                        {
                            Logger.LogErr(
                                $"[ERROR] --update for Redump requires video partition {videoPath} (run --video first)\n");
                            exit = 1;
                        }
                        else
                        {
                            Logger.Log($"[INFO] Skipping --update (video {videoPath} not found) for {iso}\n");
                        }
                    }
                    else
                    {
                        string outUpd = (outputName != null && singleModeCount)
                            ? outputName
                            : Path.Combine(dir, "su20076000_00000000");
                        if (!ConfirmOutput(outUpd, $"--update for {iso}"))
                        {
                            // Skipped by user choice (-n refusal already failed this file above).
                        }
                        else if (!XisoRedump.TryExtractUpdate(videoPath, outUpd, wipe: true, quiet: Logger.Quiet))
                        {
                            Logger.LogErr($"[ERROR] Failed extracting update from {videoPath}\n");
                            exit = 1;
                        }
                        else
                        {
                            Logger.Log($"Update extracted to {outUpd}\n");
                        }
                    }
                }
                else
                {
                    if (singleModeCount)
                    {
                        Logger.LogErr($"[ERROR] --update requires a video or Redump ISO (got {iso})\n");
                        exit = 1;
                    }
                    else
                    {
                        Logger.Log($"[INFO] Skipping --update for {iso}\n");
                    }
                }
            }

            if (random)
            {
                // Extract filler
                string outFiller = (outputName != null && singleModeCount)
                    ? outputName
                    : Path.Combine(dir, baseName + ".filler");
                // A declined output counts as handled (skipped) so later ops still run.
                bool fillerConfirmed = ConfirmOutput(outFiller, $"--random for {iso}");
                bool ok = !fillerConfirmed || (isRedump
                    ? XisoOperations.ExtractFiller(iso, outFiller, isoOffset, xisoLen, Logger.Quiet)
                    : XisoOperations.ExtractFiller(iso, outFiller, 0, null, Logger.Quiet));
                if (!ok)
                {
                    Logger.LogErr($"[ERROR] Failed extracting filler from {iso}\n");
                    exit = 1;
                }
                else if (fillerConfirmed)
                {
                    Logger.Log($"Filler extracted to {outFiller} ({new FileInfo(outFiller).Length} bytes)\n");
                }
            }

            if (seed)
            {
                string outSeed = (outputName != null && singleModeCount)
                    ? outputName
                    : Path.Combine(dir, baseName + ".seed");
                // A declined output counts as handled (skipped) so later ops still run;
                // the failure cleanup below must not touch a file we refused to overwrite.
                bool seedConfirmed = ConfirmOutput(outSeed, $"--seed for {iso}");
                bool ok = !seedConfirmed ||
                          XisoOperations.TryExtractSeed(iso, outSeed, isRedump ? isoOffset : 0, Logger.Quiet);
                if (!ok)
                {
                    if (singleModeCount)
                    {
                        Logger.LogErr($"[ERROR] Failed extracting seed from {iso} (only XGD1)\n");
                        exit = 1;
                    }
                    else
                    {
                        Logger.Log($"[INFO] Skipping --seed for {iso} (only XGD1)\n");
                        try
                        {
                            if (File.Exists(outSeed)) File.Delete(outSeed);
                        }
                        catch
                        {
                            // ignored
                        }
                    }
                }
                else if (seedConfirmed)
                {
                    Logger.Log($"Seed extracted to {outSeed}\n");
                }
            }

            bool wipeDeclined = false;

            if (wipe)
            {
                string outWiped = (outputName != null && singleModeCount)
                    ? outputName
                    : Path.Combine(dir, baseName + ".wiped.xiso");
                // A declined output counts as handled (skipped) so later ops still run.
                bool wipeConfirmed = ConfirmOutput(outWiped, $"--wipe for {iso}");
                wipeDeclined = !wipeConfirmed;
                bool ok = !wipeConfirmed || (isRedump
                    ? XisoOperations.WipeFiller(iso, outWiped, isoOffset, Logger.Quiet)
                    : XisoOperations.WipeFiller(iso, outWiped, 0, Logger.Quiet));

                if (!ok)
                {
                    Logger.LogErr($"[ERROR] Failed wiping {iso}\n");
                    exit = 1;
                }
                else if (wipeConfirmed)
                {
                    Logger.Log($"Wiped XISO written to {outWiped}\n");
                    int validationRc = ValidateRedumpOutput(iso, outWiped);
                    if (validationRc != 0 && exit == 0) exit = validationRc;
                }

                // If trim also requested and wiping produced a file, trim that file instead of doing separate
                // To avoid double I/O when both --wipe and --trim are set, the batch will handle --best as wipe+trim
                // via WipeAndTrim below.
            }

            if (trim)
            {
                // If both wipe and trim are set (e.g. --best/--all), do combined operation to avoid double work
                bool combinedWipeTrim = wipe;
                if (combinedWipeTrim)
                {
                    string outTrimWiped = (outputName != null && singleModeCount)
                        ? outputName
                        : Path.Combine(dir, baseName + ".trim.wiped.xiso");
                    // The wiped file from previous step is at .wiped.xiso; we could do WipeAndTrim directly from original
                    string wipedPath = Path.Combine(dir, baseName + ".wiped.xiso");
                    // If we already produced wiped, trim it; else do combined.
                    // A declined --wipe must not be consumed+deleted here: fall through to
                    // the combined op (which confirms its own output) instead.
                    if (File.Exists(wipedPath) && !singleModeCount && !wipeDeclined)
                    {
                        // Trim the already-wiped file
                        if (!ConfirmOutput(outTrimWiped, $"--trim for {iso}"))
                        {
                            // Skipped by user choice (-n refusal already failed this file above).
                        }
                        else if (!XisoOperations.TrimXiso(wipedPath, outTrimWiped, 0, Logger.Quiet))
                        {
                            Logger.LogErr($"[ERROR] Failed trimming {wipedPath}\n");
                            exit = 1;
                        }
                        else
                        {
                            try
                            {
                                File.Delete(wipedPath);
                            }
                            catch
                            {
                                // ignored
                            }

                            Logger.Log($"Wiped+trimmed XISO written to {outTrimWiped}\n");
                            int validationRc = ValidateRedumpOutput(iso, outTrimWiped);
                            if (validationRc != 0 && exit == 0) exit = validationRc;
                        }
                    }
                    else
                    {
                        string outPath2 = (outputName != null && singleModeCount)
                            ? outputName
                            : Path.Combine(dir, baseName + ".wiped.xiso");
                        // Do combined directly. A declined output counts as handled
                        // (skipped); the separate-trim branch below is the outer
                        // else and is not reached from here (Todo #30).
                        bool trimConfirmed = ConfirmOutput(outPath2, $"--trim for {iso}");
                        bool ok = !trimConfirmed ||
                                  XisoOperations.WipeAndTrim(iso, outPath2, isRedump ? isoOffset : 0, Logger.Quiet);
                        if (!ok)
                        {
                            Logger.LogErr($"[ERROR] Failed wiping+trimming {iso}\n");
                            exit = 1;
                        }
                        else if (trimConfirmed)
                        {
                            Logger.Log($"Wiped+trimmed XISO written to {outPath2}\n");
                            int validationRc = ValidateRedumpOutput(iso, outPath2);
                            if (validationRc != 0 && exit == 0) exit = validationRc;
                        }
                    }
                }
                else
                {
                    string outTrim = (outputName != null && singleModeCount)
                        ? outputName
                        : Path.Combine(dir, baseName + ".trim.xiso");
                    // A declined output counts as handled (skipped) so later ops still run.
                    bool trimConfirmed = ConfirmOutput(outTrim, $"--trim for {iso}");
                    bool ok = !trimConfirmed ||
                              XisoOperations.TrimXiso(iso, outTrim, isRedump ? isoOffset : 0, Logger.Quiet);
                    if (!ok)
                    {
                        Logger.LogErr($"[ERROR] Failed trimming {iso}\n");
                        exit = 1;
                    }
                    else if (trimConfirmed)
                    {
                        Logger.Log($"Trimmed XISO written to {outTrim}\n");
                        int validationRc = ValidateRedumpOutput(iso, outTrim);
                        if (validationRc != 0 && exit == 0) exit = validationRc;
                    }
                }
            }

            if (petrify)
            {
                if (!ValidateImageNames(iso, strictNames))
                {
                    exit = 1;
                    continue;
                }

                string outSkel = (outputName != null && singleModeCount)
                    ? outputName
                    : Path.Combine(dir, baseName + ".skeleton.xiso");
                string outHash = Path.Combine(dir, baseName + ".hash");
                // petrify already derives hash path internally if null, but we pass explicit
                if (!ConfirmOutput(outSkel, $"--petrify for {iso}") ||
                    !ConfirmOutput(outHash, $"--petrify hash for {iso}"))
                {
                    // Skipped by user choice (-n refusal already failed this file above).
                }
                else if (!XisoSkeleton.Petrify(iso, outSkel, outHash, isRedump ? isoOffset : 0,
                             isRedump ? xisoLen : null, Logger.Quiet, CollectionToken,
                             petrifyHashAlgorithm == default ? HashAlgorithmName.SHA1 : petrifyHashAlgorithm,
                             progress: null))
                {
                    Logger.LogErr($"[ERROR] Failed petrifying {iso}\n");
                    exit = 1;
                }
                else
                {
                    Logger.Log($"Skeleton written to {outSkel}, hash to {outHash}\n");
                }
            }

            if (zar)
            {
                string outZar = (outputName != null && singleModeCount)
                    ? outputName
                    : Path.Combine(dir, baseName + ".zar");
                if (policy == null)
                {
                    if (!ConfirmOutput(outZar, $"--zar for {iso}"))
                    {
                        // Skipped by user choice (-n refusal already failed this file above).
                    }
                    else if (!XisoZarchive.CreateZar(iso, outZar, Logger.RemoveSystemUpdate,
                                 isRedump ? isoOffset : 0, quiet: Logger.Quiet,
                                 compressor: CreateZarCompressor(zarLevel)))
                    {
                        Logger.LogErr($"[ERROR] Failed creating ZAR for {iso}\n");
                        exit = 1;
                    }
                    else
                    {
                        Logger.Log($"ZAR written to {outZar}\n");
                        int validationRc = ValidateRedumpOutput(iso, outZar);
                        if (validationRc != 0 && exit == 0) exit = validationRc;
                    }
                }
                else
                {
                    int packRc = PackZarResolved(iso, outZar, isRedump ? isoOffset : 0, policy.Value, parallel: false);
                    if (packRc != 0 && exit == 0) exit = packRc;
                }
            }
        }

        return exit;

        int ValidateRedumpOutput(string sourceIso, string outputPath)
        {
            if (!validation.Requested)
            {
                return 0;
            }

            Logger.Log("\n");
            return CliValidation.Run(validation, sourceIso, outputPath);
        }

        // Non-interactive --zar for one ISO: resolve the output under the
        // collision policy, then pack. Returns 0 on success or skip, 1 on
        // failure. Parallel workers stay quiet; one summary line is logged
        // under a lock so batch output does not interleave.
        int DeriveAndPackZar(string isoPath, ZarCollisionPolicy pol)
        {
            long size;
            try
            {
                size = new FileInfo(isoPath).Length;
            }
            catch
            {
                lock (LogLock)
                {
                    Logger.LogErr($"Cannot stat {isoPath}\n");
                }

                return 1;
            }

            int redumpType = XgdTables.GetRedumpIsoTypeBySize(size);
            long offset = 0;
            if (redumpType >= 0)
            {
                int xsType = XgdTables.GetXgdType(redumpType);
                if (xsType >= 0 && xsType < XgdTables.XisoOffset.Length)
                    offset = XgdTables.XisoOffset[xsType];
            }

            string isoDir = Path.GetDirectoryName(isoPath) ?? "";
            string full = Path.GetFileName(isoPath);
            string stem = full;
            if (full.EndsWith(".redump.iso", StringComparison.OrdinalIgnoreCase))
                stem = full[..^".redump.iso".Length];
            else if (full.EndsWith(".video.iso", StringComparison.OrdinalIgnoreCase))
                stem = full[..^".video.iso".Length];
            else if (full.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) stem = full[..^".iso".Length];
            else if (full.EndsWith(".xiso", StringComparison.OrdinalIgnoreCase)) stem = full[..^".xiso".Length];
            return PackZarResolved(isoPath, Path.Combine(isoDir, stem + ".zar"), offset, pol, parallel: true);
        }

        int PackZarResolved(string isoPath, string outZar, long isoOffset, ZarCollisionPolicy pol, bool parallel)
        {
            string? resolved;
            try
            {
                resolved = ZarPackEngine.ResolveOutputPath(outZar, pol);
            }
            catch (IOException)
            {
                Logger.LogErr($"[ERROR] Output file already exists: {outZar}\n");
                return 1;
            }

            if (resolved == null)
            {
                if (parallel)
                {
                    lock (LogLock)
                    {
                        Logger.Log($"[INFO] Skipping --zar for {isoPath}: output exists\n");
                    }
                }
                else
                {
                    Logger.Log($"[INFO] Skipping --zar for {isoPath}: output exists\n");
                }

                return 0;
            }

            bool ok;
            try
            {
                ok = XisoZarchive.CreateZar(isoPath, resolved, Logger.RemoveSystemUpdate, isoOffset,
                    quiet: parallel || Logger.Quiet, compressor: CreateZarCompressor(zarLevel));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                if (parallel)
                {
                    lock (LogLock)
                    {
                        Logger.LogErr($"[ERROR] Failed creating ZAR for {isoPath}: {ex.Message}\n");
                    }
                }
                else
                {
                    Logger.LogErr($"[ERROR] Failed creating ZAR for {isoPath}: {ex.Message}\n");
                }

                return 1;
            }

            if (!ok)
            {
                if (parallel)
                {
                    lock (LogLock)
                    {
                        Logger.LogErr($"[ERROR] Failed creating ZAR for {isoPath}\n");
                    }
                }
                else
                {
                    Logger.LogErr($"[ERROR] Failed creating ZAR for {isoPath}\n");
                }

                return 1;
            }

            if (parallel)
            {
                lock (LogLock)
                {
                    Logger.Log($"ZAR written to {resolved}\n");
                }
            }
            else
            {
                Logger.Log($"ZAR written to {resolved}\n");
            }

            if (validation.Requested)
            {
                int validationRc;
                if (parallel)
                {
                    lock (LogLock)
                    {
                        validationRc = ValidateRedumpOutput(isoPath, resolved);
                    }
                }
                else
                {
                    validationRc = ValidateRedumpOutput(isoPath, resolved);
                }

                if (validationRc != 0)
                {
                    return validationRc;
                }
            }

            return 0;
        }

        // -y/--yes/-n/--no gate for every file this batch writes (XboxKit ConfirmOverwrite
        // parity). A declined output skips just that operation; a -n refusal also fails
        // the file (the [ERROR] line is printed by the helper itself).
        bool ConfirmOutput(string outPath, string what)
        {
            if (OverwritePrompt.ConfirmOverwrite(outPath, assumeYes, assumeNo))
                return true;
            if (assumeNo)
                exit = 1;
            else
                Logger.Log($"[INFO] Skipping {what}: output exists\n");
            return false;
        }
    }

    /// <summary>
    /// Translates a <c>--pack</c> input: a directory becomes a create-mode entry, an
    /// existing ISO file becomes an in-place rewrite. Returns 0 on success, 1 on error
    /// (the message is logged). Invalid combinations are rejected.
    /// </summary>
    private static int TranslatePackInput(
        string? packInput,
        string? packName,
        string? batchDir,
        bool rewrite,
        bool info,
        bool lsMode,
        bool xexInfoMode,
        bool xbeInfoMode,
        bool repairMode,
        bool salvageMode,
        bool unpackMode,
        bool hashMode,
        bool copyOut,
        bool copyIn,
        bool mutationMode,
        bool auditMode,
        bool validateMode,
        bool tree,
        bool extract,
        bool checksumFlagMode,
        bool filetimeMode,
        bool setFiletimeMode,
        bool sectorLayoutMode,
        bool rangesMode,
        bool isOptimizedMode,
        int optind,
        int argsLength,
        List<(string Dir, string? Name)> createList,
        ref bool rewriteFlag,
        ref string? packIsoFile,
        ref string? outputPath)
    {
        if (packInput == null)
        {
            return 0;
        }

        if (rewrite || info || lsMode || xexInfoMode || xbeInfoMode || repairMode || salvageMode || unpackMode ||
            hashMode || copyOut || copyIn || mutationMode || auditMode ||
            validateMode || tree || !extract || checksumFlagMode || filetimeMode || setFiletimeMode ||
            sectorLayoutMode || rangesMode || isOptimizedMode)
        {
            Logger.LogErr("Error: --pack cannot be combined with other modes\n");
            return 1;
        }

        if (batchDir != null)
        {
            Logger.LogErr("Error: --pack cannot be combined with --batch\n");
            return 1;
        }

        if (optind < argsLength)
        {
            Logger.LogErr("Error: --pack takes the input as an argument; extra filenames are not allowed\n");
            return 1;
        }

        if (Directory.Exists(packInput))
        {
            if (outputPath != null)
            {
                Logger.LogErr("Error: --pack <dir> does not use -d; put the destination path in the output name\n");
                return 1;
            }

            createList.Add((packInput, packName));
        }
        else if (File.Exists(packInput))
        {
            if (packName != null)
            {
                Logger.LogErr("Error: --pack <iso> rewrites the image in place and does not take an output name\n");
                return 1;
            }

            rewriteFlag = true;
            packIsoFile = packInput;

            // Repack in place: default the rewrite output to the source's directory
            // (an explicit -d still wins).
            outputPath ??= Path.GetDirectoryName(Path.GetFullPath(packInput));
        }
        else
        {
            Logger.LogErr($"Error: {packInput} is not a directory or an ISO file\n");
            return 1;
        }

        return 0;
    }

    /// <summary>
    /// Resolves the list of ISO files to process: explicit filenames, a <c>--batch</c>
    /// directory scan, or a <c>--pack</c> ISO input. Returns <c>null</c> (after logging
    /// the error) when the inputs are invalid.
    /// </summary>
    private static List<string>? ExpandIsoFiles(
        string? batchDir,
        bool batchRecursive,
        string[] args,
        int optind,
        string? packIsoFile,
        string[] extensions,
        bool includeFirstPart)
    {
        if (batchDir != null)
        {
            if (optind < args.Length)
            {
                Logger.LogErr("Error: --batch cannot be combined with explicit ISO filenames\n");
                return null;
            }

            try
            {
                List<string> isoFiles = BatchConversion.EnumerateSources(
                    batchDir, batchRecursive, includeFirstPart, extensions);

                if (isoFiles.Count == 0)
                {
                    string extensionList = string.Join("/", extensions);
                    Logger.LogErr($"Error: no {extensionList} files found in {batchDir}\n");
                    return null;
                }

                Logger.Log(
                    $"batch: processing {isoFiles.Count} image file(s) from {batchDir}{(batchRecursive ? " (recursive)" : "")}\n");
                return isoFiles;
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or IOException)
            {
                Logger.LogErr($"Error: cannot read batch directory {batchDir}: {ex.Message}\n");
                return null;
            }
        }

        List<string> files = args.Skip(optind).ToList();
        if (packIsoFile != null)
        {
            files.Insert(0, packIsoFile);
        }

        return files;
    }

    /// <summary>
    /// Runs independent collection jobs with at most <paramref name="jobs"/>
    /// workers and returns their results in input order. Each job's log output
    /// is captured so parallel runs replay byte-identically to a sequential run.
    /// </summary>
    private static IReadOnlyList<CollectionJobResult<T>> RunOrderedParallel<T>(
        IReadOnlyList<string> items,
        int jobs,
        Func<string, int, T> worker)
    {
        if (items.Count == 0)
        {
            return [];
        }

        if (jobs <= 1 || items.Count == 1)
        {
            CollectionJobResult<T>[] sequential = new CollectionJobResult<T>[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                sequential[i] = RunCaptured(items[i], i, worker);
            }

            return sequential;
        }

        CollectionJobResult<T>[] results = new CollectionJobResult<T>[items.Count];
        Parallel.For(0, items.Count,
            new ParallelOptions { MaxDegreeOfParallelism = jobs, CancellationToken = CollectionToken },
            i => results[i] = RunCaptured(items[i], i, worker));
        return results;
    }

    private static CollectionJobResult<T> RunCaptured<T>(string item, int index, Func<string, int, T> worker)
    {
        CapturingLogger sink = new();
        using (XisoLogScope.Begin(new XisoLogOptions { Sink = sink }))
        {
            T value = worker(item, index);
            return new CollectionJobResult<T>(
                value,
                sink.Messages,
                Logger.TotalFilesAllIsos,
                Logger.TotalBytesAllIsos);
        }
    }

    /// <summary>
    /// Buffers one collection job's log events (info and error in call order)
    /// so the parent can replay them deterministically after the job finishes.
    /// </summary>
    private sealed class CapturingLogger : IXisoLogger
    {
        private readonly List<CapturedLogEvent> _messages = [];
#if NET9_0_OR_GREATER
        private readonly Lock _gate = new();
#else
        private readonly object _gate = new();
#endif

        internal IReadOnlyList<CapturedLogEvent> Messages
        {
            get
            {
                lock (_gate)
                {
                    return _messages.ToArray();
                }
            }
        }

        public void Log(string message) => Add(error: false, message);

        public void LogWarning(string message) => Add(error: false, message);

        public void LogError(string message) => Add(error: true, message);

        public void LogDebug(string message)
        {
            // Debug diagnostics are not part of the command output contract.
        }

        private void Add(bool error, string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return;
            }

            lock (_gate)
            {
                _messages.Add(new CapturedLogEvent(error, message));
            }
        }
    }

    private readonly record struct CapturedLogEvent(bool IsError, string Text);

    private sealed record CollectionJobResult<T>(
        T Value,
        IReadOnlyList<CapturedLogEvent> Messages,
        int FilesAllIsos,
        long BytesAllIsos)
    {
        /// <summary>Replays the captured output through the static logger in order.</summary>
        internal void Replay()
        {
            foreach (CapturedLogEvent message in Messages)
            {
                if (message.IsError)
                {
                    Logger.LogErr(message.Text);
                }
                else
                {
                    Logger.Log(message.Text);
                }
            }
        }
    }

    /// <summary>
    /// Formats the XEX module flags as a comma-separated list of names.
    /// </summary>
    private static string FormatXexModuleFlags(uint flags)
    {
        List<string> parts = new();
        if ((flags & 0x01) != 0) parts.Add("Title");
        if ((flags & 0x02) != 0) parts.Add("ExportsToTitle");
        if ((flags & 0x04) != 0) parts.Add("SystemDebugger");
        if ((flags & 0x08) != 0) parts.Add("DllModule");
        if ((flags & 0x10) != 0) parts.Add("ModulePatch");
        if ((flags & 0x20) != 0) parts.Add("PatchFull");
        if ((flags & 0x40) != 0) parts.Add("PatchDelta");
        if ((flags & 0x80) != 0) parts.Add("UserMode");
        return parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "";
    }

    /// <summary>
    /// Formats the XEX region flags as the best-matching region name.
    /// </summary>
    private static string FormatXexRegion(uint region)
    {
        if (region == 0xFFFFFFFF) return " (All)";
        if ((region & 0x000000FF) != 0) return " (NTSC-U)";
        if ((region & 0x0000FF00) != 0) return " (NTSC-J)";
        if ((region & 0x00FF0000) != 0) return " (PAL)";
        if ((region & 0xFF000000) != 0) return " (Other)";

        return "";
    }

    /// <summary>
    /// Formats the XEX allowed-media-types bitmask as a comma-separated list of names.
    /// </summary>
    private static string FormatXexMediaTypes(uint media)
    {
        List<string> parts = new();
        if ((media & 0x00000001) != 0) parts.Add("HardDisk");
        if ((media & 0x00000002) != 0) parts.Add("DvdX2");
        if ((media & 0x00000004) != 0) parts.Add("DvdCd");
        if ((media & 0x00000008) != 0) parts.Add("Dvd5");
        if ((media & 0x00000010) != 0) parts.Add("Dvd9");
        if ((media & 0x00000020) != 0) parts.Add("SystemFlash");
        if ((media & 0x00000080) != 0) parts.Add("MemoryUnit");
        if ((media & 0x00000100) != 0) parts.Add("UsbMassStorage");
        if ((media & 0x00000200) != 0) parts.Add("Network");
        if ((media & 0x00000400) != 0) parts.Add("DirectFromMemory");
        if ((media & 0x00000800) != 0) parts.Add("RamDrive");
        if ((media & 0x00001000) != 0) parts.Add("Svod");
        if ((media & 0x01000000) != 0) parts.Add("InsecurePackage");
        if ((media & 0x02000000) != 0) parts.Add("SavegamePackage");
        if ((media & 0x04000000) != 0) parts.Add("LocallySignedPackage");
        if ((media & 0x08000000) != 0) parts.Add("LiveSignedPackage");
        if ((media & 0x10000000) != 0) parts.Add("XboxPackage");
        return parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "";
    }

    /// <summary>Formats the XEX encryption type as a name.</summary>
    private static string FormatXexEncryption(ushort encryption) =>
        encryption switch
        {
            0 => "None",
            1 => "Normal",
            _ => "Unknown"
        };

    /// <summary>Formats the XEX compression type as a name.</summary>
    private static string FormatXexCompression(ushort compression) =>
        compression switch
        {
            0 => "None",
            1 => "Basic",
            2 => "Normal",
            3 => "Delta",
            _ => "Unknown"
        };

    /// <summary>
    /// Formats the XBE allowed-media bitmask as a comma-separated list of names.
    /// </summary>
    private static string FormatXbeMedia(uint media)
    {
        List<string> parts = new();
        if ((media & 0x01) != 0) parts.Add("HardDisk");
        if ((media & 0x02) != 0) parts.Add("DvdCd");
        if ((media & 0x04) != 0) parts.Add("Dvd5Ro");
        if ((media & 0x08) != 0) parts.Add("Dvd9Ro");
        if ((media & 0x10) != 0) parts.Add("Dvd5Rw");
        if ((media & 0x20) != 0) parts.Add("Dvd9Rw");
        if ((media & 0x40) != 0) parts.Add("Dongle");
        if ((media & 0x80) != 0) parts.Add("MediaBoard");
        return parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "";
    }

    /// <summary>
    /// Formats the XBE game-region bitmask as a comma-separated list of names.
    /// </summary>
    private static string FormatXbeRegion(uint region)
    {
        List<string> parts = new();
        if ((region & 0x01) != 0) parts.Add("NorthAmerica");
        if ((region & 0x02) != 0) parts.Add("Japan");
        if ((region & 0x04) != 0) parts.Add("RestOfWorld");
        return parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "";
    }

    /// <summary>
    /// Formats a directory entry attribute byte as a human-readable string.
    /// </summary>
    private static string FormatAttributes(byte attrs)
    {
        List<string> parts = new();
        if ((attrs & Constants.AttributeDir) != 0) parts.Add("Directory");
        if ((attrs & Constants.AttributeRo) != 0) parts.Add("ReadOnly");
        if ((attrs & Constants.AttributeHid) != 0) parts.Add("Hidden");
        if ((attrs & Constants.AttributeSys) != 0) parts.Add("System");
        if ((attrs & Constants.AttributeArc) != 0) parts.Add("Archive");
        if ((attrs & Constants.AttributeNor) != 0) parts.Add("Normal");
        return parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "";
    }

    /// <summary>
    /// Prints the usage/help text to standard error.
    /// </summary>
    private static string? ValidateStrictHostDirectory(string hostDirectory,
        XisoNameCharset nameCharset = XisoNameCharset.Latin1)
    {
        Stack<string> pending = new();
        pending.Push(hostDirectory);
        while (pending.Count > 0)
        {
            string directory = pending.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"Cannot validate host directory '{directory}': {ex.Message}";
            }

            Array.Sort(entries, StringComparer.Ordinal);
            foreach (string entry in entries)
            {
                string name = Path.GetFileName(entry);
                string? error = XisoNameRules.GetComponentError(name, nameCharset);
                if (error != null)
                    return $"{error} ('{entry}')";

                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) != FileAttributes.None &&
                    (attributes & FileAttributes.ReparsePoint) == FileAttributes.None)
                {
                    pending.Push(entry);
                }
            }
        }

        return null;
    }

    private static void PrintUsage() =>
        Console.Error.Write(Constants.Banner + """
                                                 Usage:

                                                    XISOSharp [options] [-[lrx]] <file1.xiso> [file2.xiso] ...
                                                    XISOSharp [options] -c <dir> [name] [-c <dir> [name]] ...

                                                   Read inputs: ISO/XISO, split .1.iso, CISO, CCI, GOD
                                                   (header or .data folder) and ZAR (name-tree verbs).

                                                   Mutually exclusive modes:

                                                     -c <dir> [name]     Create xiso from file(s) starting in <dir>.
                                                      --copy-out <iso> <path> <dest>  Copy a file or directory out of an xiso.
                                                      --copy-in <iso> <host> <path>  Copy a host file or directory into
                                                                            an xiso (replace/add; directories merge
                                                                            recursively; writes <iso>.old backup
                                                                            unless --no-backup). Use --allow-grow
                                                                            to append sectors when data/tables do
                                                                            not fit, --dry-run to validate only,
                                                                            and --symlink-mode for link handling.
                                                     --remove <iso> <path> [--recursive]  Remove a file, empty directory
                                                                            or (with --recursive) a directory subtree.
                                                     --move <iso> <src> <dst>  Rename or move a file/directory inside an
                                                                            image (--rename alias; destination parent
                                                                            must exist; collisions are rejected).
                                                     --mkdir <iso> <path>  Create an empty directory in the image.
                                                     --set-attrs <iso> <path> <attrs> [--recursive]
                                                                            Set attributes (ro,hid,sys,arc,nor,directory
                                                                            or a hex byte); reserved bits are masked and
                                                                            the directory bit follows the entry type.
                                                     -i <file> [path]    Show volume info and directory entry metadata.
                                                     --ls <file> [path]   List the entries of a directory (default root)
                                                                           without recursion. Mirrors 'ls' on the image.
                                                     --xex-info <file> <path>  Show the Xbox 360 XEX2 executable
                                                                           header of a .xex file inside the image
                                                                           (module flags, entry point, title ID, ...).
                                                                           A single loose .xex is accepted too.
                                                     --xbe-info <file> <path>  Show the original-Xbox XBEH executable
                                                                           header + certificate of a .xbe file inside
                                                                           the image (title ID/name, media, region).
                                                                           A single loose .xbe is accepted too.
                                                     --xbe-image <file> <path> --type logo|title|save -o <out>
                                                                           Extract the XBE logo, $$XTIMAGE title image
                                                                           or $$XSIMAGE save image as PNG or DDS.
                                                     --xex-image <file> <path> --type thumbnail -o <out.png>
                                                                           Export the XDBF 0x8000 thumbnail as PNG
                                                                           (a single loose .xex is accepted too).
                                                     disc-info <image> [--json] [--sectors <sectors.txt>] [--dmi <DMI.bin>] [--ss <SS.bin>]
                                                               [--export-sectors <out.txt>] [--export-ss <out.bin>] [--export-dmi <out.bin>]
                                                               [--dry-run] [--no-backup] [-y|-n]
                                                                           Report XGD type/wave, video/game partition
                                                                           ranges, PFI layer break, security-sector
                                                                           ranges and Redump-size consistency warnings.
                                                                           Sibling DMI.bin / SS.bin / SS_*.bin / *.ss
                                                                           sidecars are discovered and validated; exports
                                                                           are atomic, prompt before overwrite and keep a
                                                                           .old backup unless --no-backup/--dry-run.
                                                     iso9660-info <image> [--json] [--base-sector <n>]
                                                                           Read-only ISO9660/ECMA-119 volume descriptor
                                                                           inspector (boot record, primary/supplementary
                                                                           descriptors, volume partition, terminator,
                                                                           root directory record and parse warnings).
                                                                           Descriptor-only boundary: not a generic
                                                                           ISO9660/UDF filesystem or track-TOC reader.
                                                     dmi-info <file>... [--json] [--recursive]
                                                                           Parse Xbox DMI metadata (XGD1/XGD2/3, media ID,
                                                                           PFI CRC, signature, checksum, warnings).
                                                     ss-info <file>... [--json] [--recursive] [--sectors-out <out.txt>]
                                                               [--dry-run] [--no-backup] [-y|-n]
                                                                           Parse a full Xbox security sector (XGD1/XGD2/XGD3,
                                                                           SSv2, ranges, challenges, hashes, warnings);
                                                                           --sectors-out exports ranges as sectors.txt
                                                                           atomically (backup/overwrite prompts apply).
                                                     clean-ss <file> [-o <out>] [--ssv2] [--fix] [--dry-run] [--no-backup]
                                                                           Fixed-angle clean an SS file (in place with .old
                                                                           backup unless -o/--no-backup).
                                                     repair-ss <file> [-o <out>] [--dry-run] [--no-backup]
                                                                           Repair an XGD2/XGD3 SS from its decrypted
                                                                           challenge table (rejects unsafe layouts).
                                                     rebuild-ss <raw2064> [-o <out>] [--dry-run] [--no-backup]
                                                                           Rebuild a 2048-byte Redump-style SS from a raw
                                                                           2064-byte lead-out sector (descramble/repair/clean).
                                                     apply-skeleton <skeleton.xiso> <source-dir> -o <out.iso> [--hash <file>]
                                                                           Restore file data into a skeleton image
                                                                           (the inverse of --petrify). Missing/extra
                                                                           files and hash mismatches are named errors.
                                                     stfs-info <package> [--validate] [--json]
                                                                           Report STFS package layout (blocks, file table,
                                                                           size), XContent title fields and an optional
                                                                           structured validation report.
                                                     god-info <header|.data> [--json]
                                                                           Report GOD/SVOD volume layout, data fragments
                                                                           and XContent title metadata.
                                                     file-hashes [--batch <dir>] [--batch-recursive] [--output-name <t>]
                                                                       <image>... [-o <file>] [--algorithm sha1|sha256|md5]
                                                                       [--skip-existing] [--continue-on-error] [--jobs <n>]
                                                                       [--json] [--progress-json] [--report-json <file>]
                                                                           Generate per-file hash sidecars for any
                                                                           supported container; verified by verify-hashes.
                                                                           --batch/--output-name generate one sidecar per
                                                                           image; --skip-existing skips existing sidecars.
                                                     xrd <image> [-o <out.xrd>] [--json] [--validate]
                                                                           Generate SabreTools-compatible Xbox XRD
                                                                           metadata (XGD type/wave, ringcode, XBE/XEX
                                                                           certificate, Redump/raw/cooked/video/filler
                                                                           hashes, file/directory tables). --validate
                                                                           checks the trailing XRDSize/XRDSHA1.
                                                                           Flag form: --xrd <out.xrd> <image>.
                                                     -l                  List files in xiso(s).
                                                     --md5 <file> [path] Compute MD5 hash of file(s) in xiso.
                                                     -r                  Rewrite xiso(s) as optimized xiso(s).
                                                     --sha256 <file> [path] Compute SHA-256 hash of file(s) in xiso.
                                                      -t                  List all files recursively with sizes (tree).
                                                      -V <file1.xiso> ...  Deep-audit xiso(s): validate header, tree,
                                                                           sectors, and attributes; the optimized tag
                                                                           is reported but not required (see
                                                                           --is-optimized). An XBLA/XBLIG STFS
                                                                           package is audited through its block
                                                                           hash tree instead. Add --deep/--verify-data
                                                                           to read every file extent, check overlaps and
                                                                           print per-file SHA-256 hashes.
                                                     --repair <file>     Repair fixable issues in place (reserved/
                                                                           empty attribute bits, missing optimized
                                                                           tag, separators in names, malformed
                                                                           table padding, zero-length empty
                                                                           directories); writes <file>.old backup
                                                                           unless --no-backup.
                                                      --dry-run           With --repair, --copy-in or mutation verbs
                                                                            (--remove/--move/--mkdir/--set-attrs),
                                                                            validate/preview without changing anything.
                                                      --allow-grow, --grow  With --copy-in or mutation verbs, append
                                                                            sectors when data/tables exceed existing
                                                                            free ranges and update volume descriptors.
                                                      --recursive         With --remove (remove a non-empty directory
                                                                            subtree) or --set-attrs (apply to all
                                                                            descendants).
                                                      --salvage <file>    Rebuild a readable image from a corrupt
                                                                            one: carry every reachable entry into
                                                                            <file> named after the game plus
                                                                            '.salvaged.iso' (source never modified;
                                                                            CISO/CCI input allowed), preserving
                                                                            masked attributes and emitting a
                                                                            skipped/corrupt manifest. --repair-out
                                                                            overrides the output path.
                                                                            --salvage-manifest <path> writes the
                                                                            manifest JSON (existing files follow
                                                                            -y/-n).
                                                      --filetime <image>   Show FILETIME header field (ISO-8601 + raw u64, xdvdfs compatible; 0 = 1601-01-01).
                                                      --set-filetime <image> <value>  Set FILETIME field: value may be ISO-8601 (2023-08-26T15:00:00Z), decimal raw, 0x hex, 'now', or '0'.
                                                      --batch <dir>        Process supported images in <dir> instead of
                                                                           explicit filenames (extract, --unpack, list,
                                                                           tree, rewrite (-r), audit (-V), checksum, hash,
                                                                           file-hashes, verify-hashes, verify-dat); mixed
                                                                           .iso/.xiso/.img/.cso/.cci/.zar/.stfs sources are
                                                                           accepted, with split sets collapsed to part 1.
                                                                           On compress/decompress/convert/split, the verb's
                                                                           own inputs are scanned.
                                                     --batch-recursive    With --batch, search subdirectories recursively.
                                                     --pack <input> [name]  Pack a directory into an ISO (name defaults
                                                                           to the directory name; may include a path),
                                                                           or repack an existing ISO in place (rewrite).
                                                     validate <src> <out> Validate conversion by comparing source and output trees
                                                                           (files, directories, sizes, optional SHA-256).
                                                                           Both sides accept ISO, CISO/CCI (single or split),
                                                                           split ISO sets, GOD, STFS packages, .zar and
                                                                           host directories.
                                                     -x                  Extract xiso(s) (the default mode if none is given).
                                                     --unpack <file> [dest]  Unpack the whole image to <dest>, or to a
                                                                           directory named after the ISO when omitted.
                                                                           --batch <dir> [dest] unpacks multiple images;
                                                                           with a shared dest each image gets its own
                                                                           folder, or use --output-name <template>.
                                                                           --jobs 1..64 copies independent files
                                                                           in parallel (output is byte-identical; ZAR
                                                                           runs parallel jobs; STFS accepts the flag
                                                                           and extracts sequentially with per-file
                                                                           progress and cancellation; upstream
                                                                           ExtractTo rejects --continue-on-error).
                                                                           -l/-t/-x/--unpack/checksum accept .zar
                                                                           archives directly (ZArchive name tree) and
                                                                           XBLA/XBLIG STFS packages (STFS file table).
                                                     -X <glob_pattern>   In create mode (-c), exclude files/directories
                                                                           matching the glob pattern from the image.
                                                                           Repeatable. Examples: "*.tmp", "**/node_modules/**",
                                                                           "screenshots/**". Use "/" as the path separator.
                                                                           With -s, $SystemUpdate is excluded automatically.

                                                     Redump / XboxKit modes (lossless archival):

                                                      rebuild <xiso|game.zar> [video.iso] [filler|seed] [su...] -o <redump.iso>
                                                                            Rebuild a Redump ISO from its components.
                                                                            --rebuild-mode strict|playable (or
                                                                            --allow-missing-filler / --playable):
                                                                            playable zero-fills missing filler/security
                                                                            sectors and warns that output is not Redump-
                                                                            verified; --allow-missing-video writes the
                                                                            game-partition XISO when no video is present.
                                                                            <xiso> may be a .zar sidecar (single embedded
                                                                            XISO used verbatim, else tree repacked).
                                                                            Auto-detects XGD type by size; video type via
                                                                           PVD at 0x832D. Supports filler file or 4-byte
                                                                           seed (XGD1 PRNG) plus optional sectors.txt for
                                                                           security sectors (--security-sectors).
                                                     --video <redump.iso> -o <video.iso>  Extract video partition (L0+L1).
                                                     --random <iso> -o <filler.bin>  Extract random filler gaps.
                                                     --seed <iso> -o <seed.bin>  Extract XGD1 PRNG seed (brute-force, 4 bytes).
                                                     --wipe <iso> -o <wiped.xiso>  Write XISO with filler zeroed.
                                                     --trim <iso> -o <trimmed.xiso>  Trim XISO after last file extent.
                                                     --petrify <iso> [-o <skeleton.xiso>]  Zero file data, emit hashes (.hash alongside).
                                                     --petrify-hash <sha1|sha256|md5>  Sidecar digest algorithm for --petrify (default sha1).
                                                     --update <video.iso|redump.iso> [-o <update>]  Extract su20076000_00000000 (XGD3) and zero it in video.
                                                     --zar <iso> -o <out.zar>   Create ZArchive (zstd blocks, raw fallback; trimmable).
                                                                                -o is only valid with exactly one mode and
                                                                                one input; without it each mode derives
                                                                                its own output name.
                                                     --jobs <n>               With a lone --zar over several inputs, pack
                                                                            up to <n> archives in parallel (default 1).
                                                                            Multi-image checksum/hash/-V and batch
                                                                            extract/list/tree/rewrite also use up to
                                                                            <n> workers; output stays ordered.
                                                     --policy <p>            --zar overwrite handling without prompting:
                                                                            skip | overwrite | auto-rename.
                                                     --zar-level <n>         zstd level 1..22 for --zar/--compress
                                                                            and convert --format zar (default 6;
                                                                            level 6 stays byte-identical).
                                                     --all <redump.iso>         Alias: --random --seed --trim --update --video --wipe
                                                     --best <iso>               Alias: --trim --wipe
                                                     --compress <iso>           Alias: --petrify --update --video --zar
                                                      --security-sectors <sectors.txt>  Override security sector ranges (start-end, 4096 sectors).

                                                      CISO / CCI / Compression modes:

                                                      compress|cso|cci [--validate*] <sourceDir|image> [output] [--format cso|cci]
                                                               [--ciso-level 0..9] [--ciso-version 1|2|auto] [--ciso-split bytes]
                                                               [--cci-level 0..12] [--cci-split bytes] [--batch <dir>]
                                                               [--jobs <n>] [--file-time <value>|--deterministic]
                                                                            Pack and compress to CISO/CSO (default) or CCI.
                                                                            Source may be a directory (packed then compressed),
                                                                            an ISO, or a split ISO/CISO/CCI image (decompressed
                                                                            to a temporary ISO first).
                                                                            CISO level 0=store, 1=fastest … 9=smallest. Default 9.
                                                                            CCI levels 0=store, 1..9=fast, 10..12=LZ4-HC
                                                                            (12 is the smallest/HC preset). Default 9.
                                                                            CISO version 2 (default) writes LZ4 sectors with fixed
                                                                            align 2 — byte-compatible with modern `xdvdfs compress`;
                                                                            version 1 writes classic DEFLATE sectors.
                                                                            --jobs 1..64 compresses CISO or CCI sectors in parallel
                                                                            (default 1; output is byte-identical).
                                                                            --file-time/--deterministic set the volume FILETIME
                                                                            when packing a directory source (0 = deterministic).
                                                                            Like xdvdfs, CISO output is split at 0xffbf6000
                                                                            (~4 GiB) into .1.cso/.2.cso parts; --ciso-split bytes
                                                                            overrides the point, --ciso-split 0 writes a single .cso.
                                                                            CCI output is split at 0xffbf6000 into .1.cci/.2.cci …
                                                                            parts; --cci-split 0 writes a single .cci.
                                                                            Aliases: cso (CISO), cci (CCI).
                                                      decompress [--validate*] [--file-time <v>|--deterministic] <cso|cci|god> [output.iso] [--batch <dir>]
                                                                            Decompress CISO/CSO, CCI or a GOD/SVOD container to
                                                                            ISO (DEFLATE v1, LZ4 v2 and CCI LZ4; single files and
                                                                            split parts). GOD output is named after the header title
                                                                            when available. Existing volume FILETIME is preserved
                                                                            unless --file-time/--deterministic overrides it
                                                                            (0 = deterministic).
                                                                            Aliases: uncso, decso, uncci.
                                                       checksum [--batch <dir> [--batch-recursive]] [--jobs <n>]
                                                                     <image> [images...] [--silent] [--json] [--progress-json] [--report-json <file>]
                                                                             Compute SHA3-256 image checksum (xdvdfs-compatible:
                                                                             SHA3-256 over sorted path bytes + file data). Output: hex tab path.
                                                       hash [--batch <dir> [--batch-recursive]] [--jobs <n>]
                                                                 <image> [images...] [--continue-on-error] [--json] [--progress-json] [--report-json <file>]
                                                                             Full-image CRC32/MD5/SHA-1/SHA-256/SHA3-256 in one pass.
                                                       verify-hashes <image> <hash-file> [--ignore-extra] [--json] [--progress-json] [--report-json <file>]
                                                       verify-hashes --batch <dir> [--batch-recursive] [--output-name <t>]
                                                                     [--skip-existing] [--continue-on-error] [--jobs <n>] [--json]
                                                                             Verify a --petrify/XboxKit .hash sidecar against the image;
                                                                             MD5 (32), SHA-1 (40) and SHA-256 (64) line lengths are detected.
                                                                             --batch verifies each image against its companion <stem>.hash
                                                                             (or the --output-name template); --skip-existing skips images
                                                                             whose sidecar is missing.
                                                       verify-dat <dat> <image|dir>... [--recursive|--batch [<dir>] [--batch-recursive]] [--jobs <n>] [--continue-on-error] [--json]
                                                                             Match whole images against a Redump-style XML DAT
                                                                             (plain/gzip/zip; game/machine/software rom/disk/file
                                                                             entries; size + MD5/SHA-1/CRC32); report verified,
                                                                             ambiguous, not-in-DAT and missing entries. Directories
                                                                             scan supported images deterministically with --recursive;
                                                                             --batch <dir> scans a directory directly and --continue-on-error
                                                                             reports unreadable image errors per item.
                                                       title-info <image> [--json]  Find the root default.xbe/default.xex (or a GOD/STFS package) and report title name, title ID, region, disc, version. GOD/STFS packages also merge embedded default.xex XDBF/XSRC publisher, developer, genre, description and thumbnail fields.
                                                       split <image> [images...] [--size <bytes|half>] [--output <base>] [--batch <dir>]  Split ISO into sector-aligned
                                                                             .1.iso/.2.iso… parts (default 0xFF000000 = 4 GiB − 16 MiB FATX cap; 'half' splits in two).
                                                       join <first.1.iso> [...] [--output <file>]  Reassemble split parts (output validated as XISO).
                                                       convert [--validate*] [--remove-update] [--skip-sectors <n>] [--prepend-sectors <n>] [--file-time <v>|--deterministic]
                                                               <src.zar|src.iso|xiso|img|cso|cci|god|stfs> <out.iso|out.cso|out.cci|out.zar>
                                                                             Direct streaming conversion: plain/split ISO, CISO, CCI,
                                                                             GOD/SVOD, STFS and ZAR sources to .iso, .cso, .cci or
                                                                             .zar. Existing outputs follow -y/-n. No host directory
                                                                             is extracted; a bounded temp ISO is used only where CISO/
                                                                             CCI need a rewritable logical stream. --skip-sectors strips
                                                                             a Redump video partition, --prepend-sectors writes empty
                                                                             leading sectors, --remove-update filters $SystemUpdate,
                                                                             and --file-time/--deterministic set/preserve the volume
                                                                             FILETIME. ZAR output is deterministic and cannot represent
                                                                             prepended sectors or a non-zero --file-time. --batch <dir>
                                                                             --format iso|zar converts a whole directory (default zar).
                                                       Batch/multi-image reporting and naming:
                                                       --skip-existing      Extract/unpack/copy-out: skip files already on
                                                                            disk with matching sizes. Batch verbs: skip sources
                                                                            whose output exists; verify-hashes/file-hashes skip
                                                                            generated/existing sidecars.
                                                       --continue-on-error  Extract/unpack/copy-out: log per-file failures
                                                                            and continue. Batch verbs: keep converting after a
                                                                            failed item and exit 1 after the summary; verify-dat/
                                                                            verify-hashes/file-hashes report per-item errors.
                                                       --delete-source      With --batch and -y, delete each source after a
                                                                            successful conversion (split sets: every part).
                                                       --jobs <n>           Explicitly persists 1..64 workers for multi-
                                                                            image/collection/extract operations (extract, unpack,
                                                                            copy-out, ZAR extraction, validator, checksum, hash,
                                                                            file-hashes, verify-hashes, verify-dat, audit/list/tree/
                                                                            rewrite). STFS extraction and copy-in accept --jobs and
                                                                            run sequentially. Output stays ordered/byte-identical.
                                                       --output-name <t>    Name multi-image outputs/folders from tokens
                                                                            {name}/{stem} (source stem, split marker stripped),
                                                                            {index} (1-based input index), {ext} (source
                                                                            extension), {format} (output format; "tree" for
                                                                            extract/unpack, "hash" for hash sidecars).
                                                                            Extract/unpack, file-hashes and verify-hashes accept
                                                                            the template; a relative template resolves against
                                                                            -d/--unpack dest or the source directory for sidecars.
                                                                            Example: "{name}.xiso.{format}"; extract/unpack
                                                                            multi-image runs with a shared destination create one
                                                                            per-image folder and reject colliding destinations
                                                                            before writing.
                                                       --filetime <image>             Show FILETIME header field (human-readable + raw, supports --skip-sectors).
                                                       --set-filetime <image> <value> Set FILETIME header field (value: ISO-8601, decimal raw, 0x hex, 'now', '0').
                                                       --sector-layout <image>      Show the full sector map: volume summary, per-file extents, used/free ranges.
                                                       --ranges <image>             List system (bone) vs file sector ranges (inclusive spans).
                                                       --is-optimized <image>       Print whether the image carries the optimized tag (supports --skip-sectors).

                                                       XDVDFS / Packing modes (ordered remapping):

                                                      build-image [sourceDir] [output.iso] -f <xdvdfs.toml> -m "hostGlob:imagePath" [-O output] [-D|--dry-run] [--file-time <value>] [--layout <file>] [--deterministic] [--strict-names]
                                                                            Pack an image with ordered wax-glob remapping ({0} whole match, {1..n} per '*'/'**' capture, '!' exclusion). Examples:
                                                                              build-image -m "bin:/" -m "assets/**:/assets/{1}" ./src dist/final.xiso.iso
                                                                              build-image --dry-run -f xdvdfs.toml ./src
                                                                            Globs support '*', '?', '**', '[]', '{a,b}'. Order matters; first match wins, negation clears and allows re-inclusion.
                                                                            In -m rules the separator is the first unescaped ':' — write '\:' for a literal colon, '\\' for a backslash, and drive prefixes like C:/... are kept (TOML -f needs no escaping).
                                                                            When -m is used, -f is ignored; -O sets output when no positional is given. Dry-run prints "host -> image".
                                                      image-spec from -O <out> -m <host:image> ... [specPath]
                                                                            Generate an xdvdfs.toml from map rules (stdout when omitted, file when given). Example:
                                                                              image-spec from -O dist/image.xiso.iso -m "bin:/" -m "assets/**:/{0}" xdvdfs.toml

                                                    Options:

                                                    -d <directory>      In extract mode, expand xiso in <directory>.
                                                                        In rewrite mode, rewrite xiso in <directory>.
                                                    -D                  In rewrite mode, delete old xiso after processing.
                                                    -h, --help         Print this help text and exit.
                                                    -n, --no            Never overwrite: refuse when an output file
                                                                          exists (rebuild, rewrite -o, compress,
                                                                          decompress, redump batch outputs).
                                                    -y, --yes           Always overwrite without prompting.
                                                    -m                  In create or rewrite mode, disable automatic .xbe
                                                                          media enable patching (not recommended).
                                                    -o <filename>       In rewrite mode, set custom output filename
                                                                          (default: original name with .iso extension).
                                                                          -o stays the output flag; use --skip-sectors
                                                                          or --offset for a video-partition offset.
                                                     --skip-sectors N, --offset N
                                                                           Treat the image as if the XISO filesystem
                                                                           begins N sectors (2048 bytes each) into the
                                                                           file. Use for Redump images where a video
                                                                           partition precedes the game partition.
                                                                           Valid in extract, list, tree, rewrite, unpack,
                                                                           filetime, decompress and convert modes.
                                                                           --offset is the extract-xiso issue #33
                                                                           compatibility alias; -o remains the output
                                                                           filename flag.
                                                     --prepend-sectors N  Write the output image with N empty sectors
                                                                           before the XISO filesystem, leaving room for
                                                                           a video partition. Valid in create (-c),
                                                                           rewrite (-r), decompress and convert (except
                                                                           ZAR output) modes. Combine with --skip-sectors
                                                                           for round-trip Redump-style reconstruction.
                                                     --layout <file>      Create (-c), --pack <dir> and build-image:
                                                                           place matching files/directories at the sectors
                                                                           from a --sector-layout --json file or a compact
                                                                           "path=sector" text spec; other entries are
                                                                           allocated first-fit around them. Overlaps,
                                                                           too-small extents and out-of-range sectors fail.
                                                     --preserve-attrs     In rewrite (-r) mode, re-encode the source
                                                                           dirent attribute bits (RO/HID/SYS/NOR) into
                                                                           the output. Default is extract-xiso parity:
                                                                           entries are re-encoded with the DIR/ARC
                                                                           defaults (dir=0x10, file=0x20) so rewritten
                                                                           images are byte-identical to extract-xiso.
                                                     --file-time <value>  Fixed FILETIME for the volume descriptor
                                                                          (value: ISO-8601, decimal raw, 0x hex,
                                                                          'now', '0'). '0' writes the xdvdfs
                                                                          deterministic timestamp so identical input
                                                                          produces byte-identical output. Valid in
                                                                          create (-c), --pack, build-image, directory
                                                                          compress, decompress and convert (non-ZAR
                                                                          targets; ZAR accepts only 0/omitted).
                                                     --deterministic      Alias for --file-time 0, accepted with
                                                                           -r/rewrite, directory compress, decompress
                                                                           and every convert target (ZAR is inherently
                                                                           deterministic) so repacking is reproducible.
                                                     --strict-names       Fail before writing when a path component is
                                                                           over the Xbox 42-character limit or outside
                                                                           Latin-1; the default warns and packs. Use
                                                                           --name-policy sanitize/auto-rename to repair
                                                                           host names instead of failing.
                                                     --zar-level <n>      zstd level 1..22 for --zar, --compress and
                                                                           convert --format zar (default 6).
                                                     --no-backup         With --copy-in, --repair or mutation verbs, skip
                                                                           writing the <image>.old backup.
                                                     --skip-existing      In extract, --unpack, and --copy-out modes,
                                                                          skip files already on disk with matching
                                                                          sizes (logged as "skip: <path>") instead of
                                                                          overwriting them. Re-run an interrupted
                                                                          unpack to resume it. Pairs with --batch so
                                                                          an interrupted bulk run resumes instead of
                                                                          redoing completed files. Batch conversions
                                                                          and file-hashes skip sources whose complete
                                                                          output (all split parts/sidecar) exists;
                                                                          verify-hashes batch skips missing sidecars.
                                                     --continue-on-error  In extract, --unpack, and --copy-out modes,
                                                                          log per-file failures (uncreatable output,
                                                                          truncated data) as "Error: Failed to
                                                                          extract ..." and continue with the next
                                                                          entry instead of aborting. An uncreatable
                                                                          directory skips its subtree. The run still
                                                                          ends with a "Failed to unpack image"
                                                                          summary and a non-zero exit code. Batch
                                                                          conversions and file-hashes/verify-hashes/
                                                                          verify-dat report failed items and continue
                                                                          with the remaining images.
                                                     --name-policy <p>    Extract/--unpack: reject (default; named
                                                                          error), sanitize (replace unsafe host
                                                                          characters with '_' and add ~N on
                                                                          collisions), or skip (omit the entry and
                                                                          a skipped directory's subtree). Create/pack/
                                                                          --copy-in: warn (default; warn on >42
                                                                          chars, fail unrepresentable names),
                                                                          sanitize (replace unsupported chars with
                                                                          '_' and truncate to 42), or auto-rename
                                                                          (sanitize and add ~N on collisions).
                                                     --charset <c>        XDVDFS name-byte mapping for extract/unpack/
                                                                          copy-out, create/pack directory and copy-in:
                                                                          latin1 (default; iso-8859-1, byte-preserving)
                                                                          or cp1252 (windows-1252; maps 0x80..0x9F
                                                                          printable characters such as the euro sign).
                                                                          --name-charset is an alias. ZAR/STFS entry
                                                                          names already arrive as Unicode.
                                                     --jobs <n>           In extract (-x), --unpack and --copy-out modes,
                                                                          copy independent files with up to <n> workers
                                                                          (1..64, default 1; output is byte-identical and
                                                                          FileAdded progress stays in entry order). ZAR
                                                                          extraction uses parallel jobs; STFS unpack and
                                                                          --copy-in accept the flag and run sequentially.
                                                                          Multi-image checksum/hash/file-hashes/verify-dat/
                                                                          verify-hashes/-V and batch extract/list/tree/
                                                                          rewrite/validate workflows also parallelize.
                                                     --symlink-mode <m>   Link policy for -c/--pack/--copy-in/
                                                                          build-image/apply-skeleton: follow (default),
                                                                          skip or reject.
                                                    -q, --quiet         Run quiet (suppress all non-error output).
                                                    -Q                  Run silent (suppress all output; short-only
                                                                        because --silent is the established checksum
                                                                        scripting flag).
                                                    -s                  Skip $SystemUpdate folder.
                                                    -v, --version       Print version information (XISOSharp, CCISharp,
                                                                        ZArchiveSharp, runtime, commit) and exit.
                                                    --json              Versioned (schemaVersion 1) machine-readable output
                                                                        for read-only modes and mutating/batch verbs (extract,
                                                                        unpack, rewrite, create, copy-in/out, repair/salvage,
                                                                        compress/decompress/convert/split, checksum, hash,
                                                                        file-hashes, verify-hashes/verify-dat, validate,
                                                                        audit, -v). JSON goes to stdout; human logs go to
                                                                        stderr. Batch reports carry success/items/counts.
                                                    --progress-json     Emit NDJSON progress events (schemaVersion 1,
                                                                        command, event, index/total, source/output/status/
                                                                        exitCode/error) on stdout; human logs go to stderr.
                                                    --report-json <f>   Write the final versioned JSON report to <f>
                                                                        (or '-' for stdout); human logs go to stderr.

                                                    Validation options (validate, -c/--pack, -r, convert, build-image,
                                                    compress, decompress, rebuild, --wipe, --trim, --zar):

                                                    --validate          Run post-conversion validation after the conversion.
                                                    --validate-checksums  Also verify SHA-256 checksums (slower).
                                                    --validate-strict   Retained for parity: mismatches exit 2 with
                                                                        or without it. Implies --validate.
                                                    --validate-attrs    Compare entry attribute bytes (reserved bits
                                                                        masked; host directories use canonical 0x10/0x20).
                                                    --validate-deterministic-attrs  Require canonical output attributes
                                                                        (dir 0x10, file 0x20).
                                                    --validate-layout   Check sector-layout overlaps on both sides and
                                                                        compare internal free-sector gaps.
                                                    --validate-timestamp  Compare volume-descriptor FILETIME values.
                                                    --validate-report <file>  Write JSON validation report to file.

                                               """);
}
