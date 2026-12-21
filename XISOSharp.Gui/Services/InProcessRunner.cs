using System.Globalization;
using System.Text;
using XISOSharp.Logging;
using XISOSharp.Models;
using ZArchiveSharp.Pipeline;

namespace XISOSharp.Gui.Services;

/// <summary>
/// Executes the GUI's conversion verbs directly against the XISOSharp library
/// with structured <see cref="ProgressInfo"/>/<see cref="ZarProgress"/> events
/// and cooperative cancellation. Unsupported verbs remain on
/// <see cref="CliRunner"/> so the CLI stays available as a fallback.
/// </summary>
internal static class InProcessRunner
{
    /// <summary>Returns whether <paramref name="job"/> can run in-process.</summary>
    internal static bool Supports(InProcessJob? job) =>
        job is CompressJob or DecompressJob or ConvertJob or ZarJob or SplitJob or JoinJob
            or CreateJob or RewriteJob or RebuildJob;

    /// <summary>Runs a job on a thread-pool thread.</summary>
    internal static Task<int> RunAsync(InProcessJob job, Action<string>? onLine = null,
        IProgress<ProgressInfo>? progress = null, IProgress<ZarProgress>? zarProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        return Task.Run(() => Run(job, onLine, progress, zarProgress, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Runs a job synchronously. Returns 0 on success and 1 on an expected
    /// library/input error; cancellation propagates as
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    internal static int Run(InProcessJob job, Action<string>? onLine = null,
        IProgress<ProgressInfo>? progress = null, IProgress<ZarProgress>? zarProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        InProcessLogSink log = new(onLine);
        InProcessProgressReporter progressReporter = new(progress, log);
        InProcessZarProgressReporter zarProgressReporter = new(zarProgress, log);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return job switch
            {
                CompressJob compress => RunCompress(compress, log, progressReporter, cancellationToken),
                DecompressJob decompress => RunDecompress(decompress, log, progressReporter, cancellationToken),
                ConvertJob convert => RunConvert(convert, log, progressReporter, zarProgressReporter,
                    cancellationToken),
                ZarJob zar => RunZar(zar, log, zarProgressReporter, cancellationToken),
                SplitJob split => RunSplit(split, log, progressReporter, cancellationToken),
                JoinJob join => RunJoin(join, log, progressReporter, cancellationToken),
                CreateJob create => RunCreate(create, log, progressReporter, cancellationToken),
                RewriteJob rewrite => RunRewrite(rewrite, log, progressReporter, cancellationToken),
                RebuildJob rebuild => RunRebuild(rebuild, log, cancellationToken),
                _ => throw new NotSupportedException($"Unsupported in-process job '{job.Title}'."),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.Line($"Error: {ex.Message}");
            return 1;
        }
    }

    private static int RunCompress(CompressJob job, InProcessLogSink log,
        IProgress<ProgressInfo> progress, CancellationToken ct)
    {
        string source = job.Source.Trim();
        string? output = NullIfEmpty(job.Output);
        bool cci = job.Cci;
        int maxLevel = cci ? 12 : 9;
        if (job.Level < 0 || job.Level > maxLevel)
        {
            throw new ArgumentOutOfRangeException(nameof(job), job.Level,
                $"Compression level must be 0..{maxLevel}.");
        }

        if (job.Jobs < 1 || job.Jobs > CisoWriter.MaxParallelism)
        {
            throw new ArgumentOutOfRangeException(nameof(job), job.Jobs,
                $"Jobs must be 1..{CisoWriter.MaxParallelism}.");
        }

        XisoImageSource.TryDetect(source, out XisoImageSourceInfo? info);
        if (info?.Format == XisoImageFormat.Stfs)
        {
            throw new NotSupportedException(
                "STFS packages are not sector images; convert them to ISO first (XISOSharp convert) " +
                "or extract them (XISOSharp -x).");
        }

        bool god = info?.Format == XisoImageFormat.God;
        bool isDir = Directory.Exists(source) && !god;
        if (!isDir && !File.Exists(source) && !god)
        {
            throw new FileNotFoundException($"Source not found: {source}", source);
        }

        long? splitBytes = cci ? XisoCci.DefaultSplitBytes : CisoWriter.DefaultSplitPoint;
        if (!string.IsNullOrWhiteSpace(job.Split))
        {
            string splitText = job.Split.Trim();
            if (!long.TryParse(splitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) ||
                parsed < 0)
            {
                throw new ArgumentException(
                    $"--{(cci ? "cci" : "ciso")}-split requires a non-negative integer (bytes)");
            }

            splitBytes = parsed == 0 ? null : parsed;
        }

        ulong? fileTime = null;
        if (job.Deterministic)
        {
            fileTime = 0;
        }
        else if (!string.IsNullOrWhiteSpace(job.FileTime))
        {
            if (!FileTimeHelper.TryParseFileTime(job.FileTime, out ulong parsedTime, out _))
            {
                throw new ArgumentException(
                    "--file-time requires a value (ISO-8601, decimal raw, 0x hex, 'now', or '0' for deterministic images)");
            }

            fileTime = parsedTime;
        }

        if (fileTime.HasValue && !isDir)
        {
            throw new ArgumentException(
                "--file-time/--deterministic only applies when compress packs a directory source");
        }

        string outputBase = output ?? (cci
            ? XisoCci.DeriveDefaultCciPath(source, isDir)
            : CisoWriter.DeriveDefaultCsoPath(source, isDir));
        string extension = cci ? ".cci" : ".cso";
        bool split = splitBytes.HasValue;
        string probePath = ResolveCompressProbe(outputBase, cci, split);
        List<string> existingOutputs = split
            ? FindExistingContainerParts(outputBase, extension)
            : File.Exists(probePath) ? [probePath] : [];

        foreach (string existing in existingOutputs)
        {
            if (IsSameAsInputPart(source, info, existing))
            {
                throw new IOException(
                    $"Output part {existing} is the same file as the input {source}; choose another name.");
            }
        }

        if (existingOutputs.Count > 0 && !job.Overwrite)
        {
            throw new IOException($"Output already exists: {existingOutputs[0]}");
        }

        if (split && existingOutputs.Count > 0)
        {
            foreach (string existing in existingOutputs)
            {
                File.Delete(existing);
            }
        }

        int rc;
        if (cci)
        {
            rc = XisoCci.CompressToCci(source, outputBase, job.Level, splitBytes ?? 0, overwrite: true,
                job.Jobs, fileTime, progress, ct, log.ToOptions());
        }
        else
        {
            rc = CisoWriter.CompressToCso(source, outputBase, job.Level, splitBytes,
                job.CisoVersion, job.Jobs, fileTime, progress, ct, log.ToOptions());
        }

        if (rc != 0)
        {
            return rc;
        }

        log.Line($"compress: {source} -> {probePath}");
        return 0;
    }

    private static int RunDecompress(DecompressJob job, InProcessLogSink log,
        IProgress<ProgressInfo> progress, CancellationToken ct)
    {
        string source = job.Source.Trim();
        string? output = NullIfEmpty(job.Output);
        XisoImageSource.TryDetect(source, out XisoImageSourceInfo? info);
        if (info?.Format == XisoImageFormat.Stfs)
        {
            throw new NotSupportedException(
                "STFS packages are not sector images; convert them to ISO first (XISOSharp convert) " +
                "or extract them (XISOSharp -x).");
        }

        bool isGod = info?.Format == XisoImageFormat.God;
        bool isCci = info?.Format is XisoImageFormat.Cci or XisoImageFormat.SplitCci;
        if (!isCci && Path.GetExtension(source).Equals(".cci", StringComparison.OrdinalIgnoreCase))
        {
            isCci = true;
        }

        string probePath = output ?? (isGod
            ? DeriveGodIsoPath(source)
            : isCci ? XisoCci.DeriveDefaultIsoPath(source) : CisoReader.DeriveDefaultIsoPath(source));
        if (XisoPaths.AreSamePath(source, probePath))
        {
            throw new IOException("Source and destination paths are the same.");
        }

        if (!job.Overwrite && File.Exists(probePath))
        {
            throw new IOException($"Output already exists: {probePath}");
        }

        int rc;
        if (isGod)
        {
            XisoConverter.ConvertToIso(source, probePath, new XisoConversionOptions
            {
                Progress = progress,
                CancellationToken = ct,
                Log = log.ToOptions(),
            });
            rc = 0;
        }
        else if (isCci)
        {
            rc = XisoCci.DecompressToIso(source, output, overwrite: true, progress, ct, log.ToOptions());
        }
        else
        {
            rc = CisoReader.DecompressToIso(source, output, progress, ct, log.ToOptions());
        }

        if (rc != 0)
        {
            return rc;
        }

        log.Line($"decompress: {source} -> {probePath}");
        return 0;
    }

    private static int RunConvert(ConvertJob job, InProcessLogSink log,
        IProgress<ProgressInfo> progress, IProgress<ZarProgress> zarProgress, CancellationToken ct)
    {
        string source = job.Source.Trim();
        string output = job.Output.Trim();
        if (XisoPaths.AreSamePath(source, output))
        {
            throw new IOException("Output path must not overwrite the source image.");
        }

        if (!job.Overwrite && File.Exists(output))
        {
            throw new IOException($"Output already exists: {output}");
        }

        XisoConversionFormat format = XisoConverter.GetOutputFormat(output);
        XisoConverter.Convert(source, output, format, new XisoConversionOptions
        {
            Progress = progress,
            ZarProgress = zarProgress,
            CancellationToken = ct,
            Log = log.ToOptions(),
        });
        log.Line($"convert: {source} -> {output}");
        return 0;
    }

    private static int RunZar(ZarJob job, InProcessLogSink log,
        IProgress<ZarProgress> zarProgress, CancellationToken ct)
    {
        string source = job.Source.Trim();
        string? output = NullIfEmpty(job.Output);
        if (Path.GetExtension(source).Equals(".zar", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"'{source}' is already a ZArchive; convert it to ISO instead.");
        }

        string outZar = output ?? DeriveZarPath(source);
        string policyText = NormalizeOption(job.Policy);
        ZarCollisionPolicy policy = policyText switch
        {
            "skip" => ZarCollisionPolicy.Skip,
            "auto-rename" => ZarCollisionPolicy.AutoRename,
            "overwrite" or null or "" => ZarCollisionPolicy.Overwrite,
            _ => throw new ArgumentException($"Unknown ZAR collision policy '{job.Policy}'."),
        };
        string? resolved = ZarPackEngine.ResolveOutputPath(outZar, policy);
        if (resolved is null)
        {
            log.Line($"[INFO] Skipping --zar for {source}: output exists");
            return 0;
        }

        long isoOffset = 0;
        long sourceSize = new FileInfo(source).Length;
        int redumpType = XgdTables.GetRedumpIsoTypeBySize(sourceSize);
        if (redumpType >= 0)
        {
            int xgdType = XgdTables.GetXgdType(redumpType);
            if (xgdType >= 0 && xgdType < XgdTables.XisoOffset.Length)
            {
                isoOffset = XgdTables.XisoOffset[xgdType];
            }
        }

        bool ok = XisoZarchive.CreateZar(source, resolved, removeUpdate: false, isoOffset, quiet: false,
            ct: ct, compressor: null, progress: zarProgress, log: log.ToOptions());
        if (!ok)
        {
            log.Line($"[ERROR] Failed creating ZAR for {source}");
            return 1;
        }

        log.Line($"ZAR written to {resolved}");
        return 0;
    }

    private static int RunSplit(SplitJob job, InProcessLogSink log,
        IProgress<ProgressInfo> progress, CancellationToken ct)
    {
        string iso = job.Image.Trim();
        bool halves = false;
        long partSize = XisoSplitter.DefaultPartSizeBytes;
        if (!string.IsNullOrWhiteSpace(job.Size))
        {
            if (!TryParseSplitSize(job.Size.Trim(), out partSize, out halves))
            {
                throw new ArgumentException($"invalid --size '{job.Size}' (bytes, K/M/G suffix, or 'half')");
            }

            if (!halves && partSize < Constants.SectorSize)
            {
                throw new ArgumentException(
                    $"--size must be at least one sector ({Constants.SectorSize} bytes)");
            }

            if (!halves && partSize > Constants.FatxMaxFileSize)
            {
                log.Line($"Warning: --size {partSize:N0} exceeds the conservative FATX file-size cap " +
                         $"({Constants.FatxMaxFileSize:N0} bytes); FATX targets cannot store parts this large");
            }
        }

        if (File.Exists(iso))
        {
            if (StfsSharp.StfsPackage.IsStfsPackage(iso))
            {
                throw new NotSupportedException(
                    $"cannot split STFS package '{iso}'; convert it to ISO first (XISOSharp convert)");
            }

            if (!XisoImageSource.TryDetect(iso, out XisoImageSourceInfo? splitInfo) || splitInfo is null ||
                splitInfo.Format != XisoImageFormat.Iso)
            {
                throw new NotSupportedException(
                    $"cannot split '{iso}' directly: input is not a plain .iso image; " +
                    "decompress/convert it to ISO first");
            }
        }

        string splitBase = string.IsNullOrWhiteSpace(job.OutputBase)
            ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(iso)) ?? string.Empty,
                Path.GetFileNameWithoutExtension(iso))
            : job.OutputBase.Trim();
        List<string> collisions = FindExistingSplitParts(iso, splitBase);
        foreach (string collider in collisions)
        {
            if (XisoPaths.AreSamePath(collider, iso))
            {
                throw new IOException(
                    $"output part {collider} is the same file as the input; choose another base");
            }

            if (!job.Overwrite)
            {
                throw new IOException($"Output already exists: {collider}");
            }
        }

        if (collisions.Count > 0)
        {
            foreach (string collider in collisions)
            {
                File.Delete(collider);
            }
        }

        IReadOnlyList<string> parts = halves
            ? XisoReader.SplitXisoHalves(iso, splitBase, ct, progress, log.ToOptions())
            : XisoReader.SplitXiso(iso, splitBase, partSize, ct, progress, log.ToOptions());
        foreach (string part in parts)
        {
            log.Line($"split: {part}");
        }

        return 0;
    }

    private static int RunJoin(JoinJob job, InProcessLogSink log,
        IProgress<ProgressInfo> progress, CancellationToken ct)
    {
        string first = job.FirstPart.Trim();
        if (!XisoSplitter.IsSplitPath(first))
        {
            throw new ArgumentException($"Join expects the first split part (*.1.iso): {first}");
        }

        string output = string.IsNullOrWhiteSpace(job.Output)
            ? first[..^6] + first[^4..]
            : job.Output.Trim();
        string? collision = FindJoinInputPartCollision(first, output);
        if (collision is not null)
        {
            throw new ArgumentException($"Output must not be one of the parts: {output}");
        }

        if (!File.Exists(first))
        {
            throw new FileNotFoundException($"Split part not found: {first}", first);
        }

        if (File.Exists(output))
        {
            if (!job.Overwrite)
            {
                throw new IOException($"Output already exists: {output}");
            }

            File.Delete(output);
        }

        XisoReader.JoinSplitXiso(first, output, ct, progress, log.ToOptions());
        log.Line($"join: {output}");
        return 0;
    }

    private static int RunCreate(CreateJob job, InProcessLogSink log,
        IProgress<ProgressInfo> progress, CancellationToken ct)
    {
        string source = job.Source.Trim();
        if (!Directory.Exists(source))
        {
            throw new DirectoryNotFoundException($"Source directory not found: {source}");
        }

        string? name = NullIfEmpty(job.Name);
        string? outputDir = null;
        string? isoName = null;
        if (name is not null)
        {
            int lastSep = name.LastIndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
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

        if (!string.IsNullOrEmpty(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        bool strictNames = job.StrictNames;
        if (strictNames)
        {
            ValidateSourceNames(source);
        }

        ulong? fileTime = null;
        if (job.Deterministic)
        {
            fileTime = 0;
        }
        else if (!string.IsNullOrWhiteSpace(job.FileTime))
        {
            if (!FileTimeHelper.TryParseFileTime(job.FileTime, out ulong parsedTime, out _))
            {
                throw new ArgumentException(
                    "--file-time requires a value (ISO-8601, decimal raw, 0x hex, 'now', or '0' for deterministic images)");
            }

            fileTime = parsedTime;
        }

        XisoLayoutSpec? layout = null;
        if (!string.IsNullOrWhiteSpace(job.Layout))
        {
            string layoutPath = job.Layout.Trim();
            try
            {
                layout = XisoLayoutSpec.Load(layoutPath);
            }
            catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException or
                                           ArgumentException)
            {
                throw new InvalidOperationException(
                    $"cannot read sector layout {layoutPath}: {ex.Message}", ex);
            }
        }

        string namePolicyText = NormalizeOption(job.NamePolicy);
        CreateNamePolicy namePolicy = namePolicyText switch
        {
            "" or "warn" => CreateNamePolicy.Warn,
            "sanitize" => CreateNamePolicy.Sanitize,
            "auto-rename" => CreateNamePolicy.AutoRename,
            _ => throw new ArgumentException($"Unknown create name policy '{job.NamePolicy}'."),
        };
        string symlinkText = NormalizeOption(job.SymlinkMode);
        SymlinkMode symlinkMode = symlinkText switch
        {
            "" or "follow" => SymlinkMode.Follow,
            "skip" => SymlinkMode.Skip,
            "reject" => SymlinkMode.Reject,
            _ => throw new ArgumentException($"Unknown symlink mode '{job.SymlinkMode}'."),
        };
        IReadOnlyList<string>? excludes = job.Excludes.Count > 0 ? job.Excludes : null;
        XisoLogOptions options = log.ToOptions(
            mediaEnable: job.DisableXbePatch ? false : null,
            removeSystemUpdate: job.SkipSystemUpdate ? true : null);
        int rc = XisoWriter.CreateXiso(source, outputDir, null, null, out string? createdIsoPath, isoName,
            namePolicy, cancellationToken: ct, excludePatterns: excludes, progress: progress,
            fileTime: fileTime, sourceDiscLseek: 0, layout: layout, symlinkMode: symlinkMode, log: options);
        if (rc != 0 || createdIsoPath is null)
        {
            log.Line($"create failed for {source}");
            return rc != 0 ? rc : 1;
        }

        log.Line($"create: {source} -> {createdIsoPath}");
        return 0;
    }

    private static int RunRewrite(RewriteJob job, InProcessLogSink log,
        IProgress<ProgressInfo> progress, CancellationToken ct)
    {
        if (job.Images.Count == 0)
        {
            throw new ArgumentException("Select at least one image.");
        }

        string? output = NullIfEmpty(job.Output);
        if (output is not null && job.Images.Count != 1)
        {
            throw new InvalidOperationException("Error: -o <output> can only be used with a single input file");
        }

        string? workDir = NullIfEmpty(job.WorkDir);
        string? report = NullIfEmpty(job.ValidateReport);
        ulong? fileTime = job.Deterministic ? 0 : null;
        int exit = 0;
        foreach (string rawImage in job.Images)
        {
            ct.ThrowIfCancellationRequested();
            string xisoPath = rawImage.Trim();
            try
            {
                if (StfsSharp.StfsFile.IsContainer(xisoPath))
                {
                    throw StfsSharp.StfsPackage.IsStfsPackage(xisoPath)
                        ? new NotSupportedException(
                            $"cannot rewrite STFS package '{xisoPath}' in place; " +
                            "convert it to ISO (XISOSharp convert) or extract it (XISOSharp -x)")
                        : new NotSupportedException(
                            $"Cannot rewrite GOD container '{xisoPath}' in place; " +
                            "decompress it to ISO first.");
                }

                if (XisoReader.IsOptimizedImage(xisoPath))
                {
                    log.Line($"{xisoPath} is already optimized, skipping...");
                    continue;
                }

                string oldPath = xisoPath + ".old";
                if (File.Exists(oldPath))
                {
                    throw new IOException($"{oldPath} already exists, cannot rewrite {xisoPath}");
                }

                if (output is not null && !job.Overwrite)
                {
                    string target = ResolveRewriteTarget(output, workDir);
                    if (File.Exists(target))
                    {
                        throw new IOException($"Output already exists: {target}");
                    }
                }

                XisoLogOptions options = log.ToOptions(
                    mediaEnable: job.DisableXbePatch ? false : null);
                File.Move(xisoPath, oldPath);
                string? newIsoPath;
                int rewriteResult = fileTime is { } deterministicTime
                    ? XisoReader.DecodeXiso(oldPath, workDir, ExtractMode.Rewrite, out newIsoPath,
                        llCompat: true, cancellationToken: ct, outputName: output, skipSectors: null,
                        prependSectors: null, progress: progress, unpackOptions: null,
                        preserveAttributes: false, fileTime: deterministicTime, log: options)
                    : XisoReader.DecodeXiso(oldPath, workDir, ExtractMode.Rewrite, out newIsoPath,
                        llCompat: true, cancellationToken: ct, outputName: output, skipSectors: null,
                        prependSectors: null, progress: progress, unpackOptions: null,
                        preserveAttributes: false, log: options);
                if (rewriteResult != 0 || newIsoPath is null)
                {
                    log.Line($"rewrite failed for {xisoPath}");
                    exit = rewriteResult != 0 ? rewriteResult : 1;
                    continue;
                }

                int validationResult = 0;
                if (job.Validate || job.ValidateChecksums || job.ValidateStrict || report is not null)
                {
                    XisoValidationOptions validationOptions = new()
                    {
                        VerifyChecksums = job.ValidateChecksums,
                        Log = options,
                    };
                    ValidationResult result =
                        XisoValidator.ValidateConversion(oldPath, newIsoPath, validationOptions);
                    XisoValidator.LogResult(result, oldPath, newIsoPath, job.ValidateChecksums, options);
                    if (report is not null)
                    {
                        XisoValidator.WriteReport(result, oldPath, newIsoPath, report);
                        log.Line($"[VALIDATE] Report written to {report}");
                    }

                    if (!result.Passed)
                    {
                        validationResult = 2;
                    }
                }

                if (validationResult == 0 && job.DeleteOld)
                {
                    File.Delete(oldPath);
                }

                log.Line($"rewrite: {xisoPath} -> {newIsoPath}");
                if (validationResult != 0)
                {
                    exit = validationResult;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                log.Line($"Error rewriting {xisoPath}: {ex.Message}");
                exit = 1;
            }
        }

        return exit;
    }

    private static int RunRebuild(RebuildJob job, InProcessLogSink log, CancellationToken ct)
    {
        if (job.Parts.Count == 0)
        {
            throw new ArgumentException(
                "rebuild requires at least <xiso|game.zar> [video.iso] [filler|seed] [su...]");
        }

        if (job.Parts.Count > 4)
        {
            throw new ArgumentException(
                "rebuild takes at most 4 positional files: <xiso|game.zar> [video.iso] [filler|seed] [update]");
        }

        string xisoPath = job.Parts[0].Trim();
        string? videoPath = job.Parts.Count > 1 ? NullIfEmpty(job.Parts[1]) : null;
        string? fillerOrSeed = job.Parts.Count > 2 ? NullIfEmpty(job.Parts[2]) : null;
        string? updatePath = job.Parts.Count > 3 ? NullIfEmpty(job.Parts[3]) : null;
        XisoSidecarDiscovery companions = XisoSidecars.Discover(xisoPath);
        if (videoPath is null)
        {
            if (!string.IsNullOrEmpty(companions.VideoPath))
            {
                videoPath = companions.VideoPath;
            }
            else
            {
                string directory = Path.GetDirectoryName(xisoPath) ?? ".";
                string baseName = XisoSidecars.DeriveBaseName(xisoPath);
                string candidate = Path.Combine(directory, baseName + ".video.iso");
                if (File.Exists(candidate))
                {
                    videoPath = candidate;
                }
            }
        }

        if (videoPath is null)
        {
            throw new InvalidOperationException(
                $"no video partition found beside {xisoPath} (looked for <name>.video.iso); " +
                "pass [video.iso] explicitly");
        }

        fillerOrSeed ??= !string.IsNullOrEmpty(companions.FillerPath)
            ? companions.FillerPath
            : companions.SeedPath;
        updatePath ??= companions.UpdatePath;
        string output = job.Output.Trim();
        if (!job.Overwrite && File.Exists(output))
        {
            throw new IOException($"Output already exists: {output}");
        }

        XisoLogOptions options = log.ToOptions();
        XisoRebuildOptions rebuildOptions = new() { Log = options };
        bool ok = XisoRedump.RebuildRedump(xisoPath, videoPath, fillerOrSeed, updatePath, output,
            NullIfEmpty(job.SecuritySectors), quiet: false, ct, rebuildOptions, options);
        if (!ok)
        {
            log.Line($"[ERROR] Rebuild failed for {xisoPath}");
            return 1;
        }

        log.Line($"Rebuilt {output} ({new FileInfo(output).Length} bytes)");
        return 0;
    }

    private static void ValidateSourceNames(string directory)
    {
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
                    string? error = XisoNameRules.GetPathError(relative);
                    if (error is not null)
                    {
                        throw new InvalidOperationException($"Error: {error} Source path: '{relative}'.");
                    }

                    FileAttributes attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.Directory) != FileAttributes.None &&
                        (attributes & FileAttributes.ReparsePoint) == FileAttributes.None)
                    {
                        pending.Push(entry);
                    }
                }
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new InvalidOperationException(
                $"Error scanning source names in {directory}: {ex.Message}", ex);
        }
    }

    private static string ResolveRewriteTarget(string output, string? workDir)
    {
        if (Path.IsPathRooted(output))
        {
            return Path.GetFullPath(output);
        }

        string baseDirectory = workDir ?? Directory.GetCurrentDirectory();
        return Path.GetFullPath(Path.Combine(baseDirectory, output));
    }

    private static bool IsSameAsInputPart(string source, XisoImageSourceInfo? info, string candidate)
    {
        IReadOnlyList<string> inputs = info?.Parts ?? [source];
        foreach (string input in inputs)
        {
            if (XisoPaths.AreSamePath(input, candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static string ResolveCompressProbe(string outputBase, bool cci, bool split)
    {
        string extension = cci ? ".cci" : ".cso";
        if (cci)
        {
            string file = outputBase;
            if (!file.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                return split ? $"{file}.1{extension}" : file + extension;
            }

            return split ? $"{file[..^extension.Length]}.1{extension}" : file;
        }

        if (!split)
        {
            return outputBase;
        }

        string basePath = outputBase.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            ? outputBase[..^extension.Length]
            : outputBase;
        return $"{basePath}.1{extension}";
    }

    private static List<string> FindExistingContainerParts(string outputBase, string extension)
    {
        string fullBase = Path.GetFullPath(outputBase);
        string basePath = fullBase.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            ? fullBase[..^extension.Length]
            : fullBase;
        string directory = Path.GetDirectoryName(basePath) ?? ".";
        string stem = Path.GetFileName(basePath);
        if (stem.Length == 0)
        {
            return [];
        }

        string prefix = stem + ".";
        List<(int Index, string Path)> found = [];
        try
        {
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
            return [];
        }

        found.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        return found.Select(static item => item.Path).ToList();
    }

    private static List<string> FindExistingSplitParts(string iso, string splitBase)
    {
        List<string> existing = [];
        try
        {
            if (!File.Exists(iso) || !XisoReader.GetVolumeInfo(iso).IsValid)
            {
                return existing;
            }

            string fullBase = Path.GetFullPath(splitBase);
            if (fullBase.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            {
                fullBase = fullBase[..^4];
            }

            string directory = Path.GetDirectoryName(fullBase) ?? ".";
            string stem = Path.GetFileName(fullBase);
            if (stem.Length == 0)
            {
                return existing;
            }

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
            // Probing must never fail the command; Split reports the real error.
            existing.Clear();
        }

        return existing;
    }

    private static string? FindJoinInputPartCollision(string firstPart, string output)
    {
        if (XisoPaths.AreSamePath(firstPart, output))
        {
            return firstPart;
        }

        if (!XisoSplitter.IsSplitPath(firstPart))
        {
            return null;
        }

        string baseName = firstPart[..^6];
        string extension = firstPart[^4..];
        for (int index = 2; ; index++)
        {
            string part = $"{baseName}.{index}{extension}";
            if (!File.Exists(part))
            {
                break;
            }

            if (XisoPaths.AreSamePath(part, output))
            {
                return part;
            }
        }

        return null;
    }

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
            {
                return false;
            }

            digits = text[..^1];
        }

        if (!long.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out long count) ||
            count <= 0)
        {
            return false;
        }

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

    private static string DeriveGodIsoPath(string source)
    {
        string full = Path.GetFullPath(source).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string directory = Path.GetDirectoryName(full) ?? string.Empty;
        string rawName = StfsSharp.GodHeader.ReadTitle(full)?.TitleName ?? string.Empty;
        string name = SanitizeDefaultFileStem(rawName);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = Path.GetFileName(full);
            if (name.EndsWith(".data", StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^5];
            }
        }

        return Path.Combine(directory, name + ".iso");
    }

    private static string DeriveZarPath(string input)
    {
        string directory = Path.GetDirectoryName(input) ?? string.Empty;
        string file = Path.GetFileName(input);
        if (file.EndsWith(".redump.iso", StringComparison.OrdinalIgnoreCase))
        {
            file = file[..^".redump.iso".Length];
        }
        else if (file.EndsWith(".video.iso", StringComparison.OrdinalIgnoreCase))
        {
            file = file[..^".video.iso".Length];
        }
        else if (file.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
        {
            file = file[..^".iso".Length];
        }
        else if (file.EndsWith(".xiso", StringComparison.OrdinalIgnoreCase))
        {
            file = file[..^".xiso".Length];
        }

        return Path.Combine(directory, file + ".zar");
    }

    private static string SanitizeDefaultFileStem(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        HashSet<char> invalid = [.. Path.GetInvalidFileNameChars(), '/', '\\', ':', '\0'];
        StringBuilder builder = new(title.Length);
        foreach (char c in title.Trim())
        {
            builder.Append(char.IsControl(c) || invalid.Contains(c) ? '_' : c);
        }

        string sanitized = builder.ToString().Trim().TrimEnd('.');
        return sanitized is "." or ".." ? string.Empty : sanitized;
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string NormalizeOption(string? value) =>
        value is null ? string.Empty : value.Trim().ToLowerInvariant();
}
