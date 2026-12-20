namespace XISOSharp.Gui.Services;

/// <summary>
/// Pure builders for <c>XISOSharp</c> CLI argument lists. Flags always precede
/// positionals: the CLI treats unknown positionals as image paths, so an
/// option placed after an image (e.g. <c>-x game.cso -d out</c>) is opened
/// as a file instead of parsed as an option.
/// The GUI always passes <c>-y</c> or <c>-n</c> for commands that may prompt,
/// because there is no console to answer an interactive overwrite prompt.
/// </summary>
internal static class CliCommands
{
    /// <summary>
    /// Returns the non-interactive overwrite flag for CLI runs.
    /// </summary>
    /// <param name="overwrite"><c>true</c> for <c>-y</c> (overwrite); <c>false</c> for <c>-n</c> (refuse).</param>
    /// <returns><c>"-y"</c> or <c>"-n"</c>.</returns>
    internal static string OverwriteFlag(bool overwrite) => overwrite ? "-y" : "-n";

    /// <summary>
    /// Builds the <c>-v</c> version argv.
    /// </summary>
    /// <returns>The version argument list.</returns>
    internal static string[] Version() => ["-v"];

    /// <summary>
    /// Builds the extract argv (<c>-d</c> destination, extraction safety/policy
    /// options, <c>-x</c> images, overwrite flag).
    /// </summary>
    /// <param name="images">Image paths to extract.</param>
    /// <param name="destDir">Optional destination directory (<c>-d</c>).</param>
    /// <param name="overwrite">Whether to pass <c>-y</c> instead of <c>-n</c>.</param>
    /// <param name="jobs">Extraction workers (1..64); values above 1 pass <c>--jobs</c>.</param>
    /// <param name="skipExisting">Whether to pass <c>--skip-existing</c> to resume an interrupted extract.</param>
    /// <param name="continueOnError">Whether to pass <c>--continue-on-error</c>.</param>
    /// <param name="namePolicy">Optional extraction name policy (<c>reject</c>/<c>sanitize</c>/<c>skip</c>).</param>
    /// <returns>The extract argument list.</returns>
    internal static string[] Extract(IReadOnlyList<string> images, string? destDir, bool overwrite, int jobs = 1,
        bool skipExisting = false, bool continueOnError = false, string? namePolicy = null)
    {
        List<string> args = new();
        if (!string.IsNullOrWhiteSpace(destDir))
        {
            args.Add("-d");
            args.Add(destDir);
        }

        AddExtractOptions(args, jobs, skipExisting, continueOnError, namePolicy);
        args.Add("-x");
        args.Add(OverwriteFlag(overwrite));
        args.AddRange(images);
        return [.. args];
    }

    /// <summary>
    /// Builds the list argv (<c>-l</c> plus images).
    /// </summary>
    /// <param name="images">Image paths to list.</param>
    /// <returns>The list argument list.</returns>
    internal static string[] List(IReadOnlyList<string> images) => ["-l", .. images];

    /// <summary>
    /// Builds the tree argv (<c>-t</c> plus images).
    /// </summary>
    /// <param name="images">Image paths to show as a tree.</param>
    /// <returns>The tree argument list.</returns>
    internal static string[] Tree(IReadOnlyList<string> images) => ["-t", .. images];

    /// <summary>
    /// Builds the info argv (<c>-i</c> image plus optional in-image path).
    /// </summary>
    /// <param name="image">Image path.</param>
    /// <param name="path">Optional directory path inside the image.</param>
    /// <returns>The info argument list.</returns>
    internal static string[] Info(string image, string? path)
    {
        List<string> args = new() { "-i", image };
        if (!string.IsNullOrWhiteSpace(path))
        {
            args.Add(path);
        }

        return [.. args];
    }

    /// <summary>
    /// Builds the unpack argv (<c>--unpack</c> image plus optional destination,
    /// extraction safety/policy options).
    /// </summary>
    /// <param name="image">Image path.</param>
    /// <param name="destDir">Optional destination directory.</param>
    /// <param name="jobs">Extraction workers (1..64); values above 1 pass <c>--jobs</c>.</param>
    /// <param name="skipExisting">Whether to pass <c>--skip-existing</c>.</param>
    /// <param name="continueOnError">Whether to pass <c>--continue-on-error</c>.</param>
    /// <param name="namePolicy">Optional name policy (<c>reject</c>/<c>sanitize</c>/<c>skip</c>).</param>
    /// <returns>The unpack argument list.</returns>
    internal static string[] Unpack(string image, string? destDir, int jobs = 1, bool skipExisting = false,
        bool continueOnError = false, string? namePolicy = null)
    {
        List<string> args = new();
        AddExtractOptions(args, jobs, skipExisting, continueOnError, namePolicy);
        args.Add("--unpack");
        args.Add(image);
        if (!string.IsNullOrWhiteSpace(destDir))
        {
            args.Add(destDir);
        }

        return [.. args];
    }

    /// <summary>
    /// Appends shared extract/unpack safety options before the mode flag.
    /// </summary>
    private static void AddExtractOptions(List<string> args, int jobs, bool skipExisting, bool continueOnError,
        string? namePolicy)
    {
        if (skipExisting)
        {
            args.Add("--skip-existing");
        }

        if (continueOnError)
        {
            args.Add("--continue-on-error");
        }

        if (!string.IsNullOrWhiteSpace(namePolicy))
        {
            args.Add("--name-policy");
            args.Add(namePolicy.Trim());
        }

        if (jobs > 1)
        {
            args.Add("--jobs");
            args.Add(jobs.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Builds the copy-out argv (<c>--copy-out</c> image, in-image path, destination).
    /// </summary>
    /// <param name="image">Image path.</param>
    /// <param name="imagePath">Path of the file inside the image.</param>
    /// <param name="dest">Destination path on disk.</param>
    /// <returns>The copy-out argument list.</returns>
    internal static string[] CopyOut(string image, string imagePath, string dest) =>
        ["--copy-out", image, imagePath, dest];

    /// <summary>
    /// Builds the create argv (<c>-c</c> source, optional name, <c>-X</c> excludes,
    /// <c>-s</c>/<c>-m</c>, naming/symlink/determinism/layout options).
    /// </summary>
    /// <param name="sourceDir">Source directory to pack.</param>
    /// <param name="name">Optional output name.</param>
    /// <param name="excludes">Exclude patterns, each emitted as <c>-X</c>.</param>
    /// <param name="skipSystemUpdate">Whether to pass <c>-s</c>.</param>
    /// <param name="disableXbePatch">Whether to pass <c>-m</c>.</param>
    /// <param name="overwrite">Whether to pass <c>-y</c> instead of <c>-n</c>.</param>
    /// <param name="strictNames">Whether to pass <c>--strict-names</c>.</param>
    /// <param name="deterministic">Whether to pass <c>--deterministic</c>.</param>
    /// <param name="symlinkMode">Optional link policy (<c>follow</c>/<c>skip</c>/<c>reject</c>).</param>
    /// <param name="layout">Optional <c>--layout</c> sector-layout file path.</param>
    /// <param name="fileTime">Optional fixed volume FILETIME (<c>--file-time</c>).</param>
    /// <param name="namePolicy">Optional create name policy (<c>warn</c>/<c>sanitize</c>/<c>auto-rename</c>).</param>
    /// <returns>The create argument list.</returns>
    internal static string[] Create(
        string sourceDir,
        string? name,
        IReadOnlyList<string> excludes,
        bool skipSystemUpdate,
        bool disableXbePatch,
        bool overwrite,
        bool strictNames = false,
        bool deterministic = false,
        string? symlinkMode = null,
        string? layout = null,
        string? fileTime = null,
        string? namePolicy = null)
    {
        List<string> args = new() { "-c", sourceDir };
        if (!string.IsNullOrWhiteSpace(name))
        {
            args.Add(name);
        }

        foreach (string exclude in excludes)
        {
            if (!string.IsNullOrWhiteSpace(exclude))
            {
                args.Add("-X");
                args.Add(exclude);
            }
        }

        if (skipSystemUpdate)
        {
            args.Add("-s");
        }

        if (disableXbePatch)
        {
            args.Add("-m");
        }

        if (!string.IsNullOrWhiteSpace(namePolicy))
        {
            args.Add("--name-policy");
            args.Add(namePolicy.Trim());
        }

        if (strictNames)
        {
            args.Add("--strict-names");
        }

        if (!string.IsNullOrWhiteSpace(symlinkMode))
        {
            args.Add("--symlink-mode");
            args.Add(symlinkMode.Trim());
        }

        if (!string.IsNullOrWhiteSpace(layout))
        {
            args.Add("--layout");
            args.Add(layout.Trim());
        }

        if (deterministic)
        {
            args.Add("--deterministic");
        }
        else if (!string.IsNullOrWhiteSpace(fileTime))
        {
            args.Add("--file-time");
            args.Add(fileTime.Trim());
        }

        args.Add(OverwriteFlag(overwrite));
        return [.. args];
    }

    /// <summary>
    /// Builds the rewrite argv (<c>-r</c> with <c>-d</c>/<c>-o</c>/<c>-D</c>/<c>-m</c> and validate flags).
    /// </summary>
    /// <param name="images">Image paths to rewrite.</param>
    /// <param name="output">Optional <c>-o</c> output path.</param>
    /// <param name="workDir">Optional <c>-d</c> work directory.</param>
    /// <param name="deleteOld">Whether to pass <c>-D</c>.</param>
    /// <param name="disableXbePatch">Whether to pass <c>-m</c>.</param>
    /// <param name="validate">Whether to pass <c>--validate</c>.</param>
    /// <param name="validateChecksums">Whether to pass <c>--validate-checksums</c> instead.</param>
    /// <param name="validateStrict">Whether to pass <c>--validate-strict</c>.</param>
    /// <param name="validateReport">Optional <c>--validate-report</c> path.</param>
    /// <param name="overwrite">Whether to pass <c>-y</c> instead of <c>-n</c>.</param>
    /// <param name="deterministic">Whether to pass <c>--deterministic</c> for reproducible output.</param>
    /// <returns>The rewrite argument list.</returns>
    internal static string[] Rewrite(
        IReadOnlyList<string> images,
        string? output,
        string? workDir,
        bool deleteOld,
        bool disableXbePatch,
        bool validate,
        bool validateChecksums,
        bool validateStrict,
        string? validateReport,
        bool overwrite,
        bool deterministic = false)
    {
        List<string> args = new() { "-r" };
        if (!string.IsNullOrWhiteSpace(workDir))
        {
            args.Add("-d");
            args.Add(workDir);
        }

        if (!string.IsNullOrWhiteSpace(output))
        {
            args.Add("-o");
            args.Add(output);
        }

        if (deleteOld)
        {
            args.Add("-D");
        }

        if (disableXbePatch)
        {
            args.Add("-m");
        }

        if (deterministic)
        {
            args.Add("--deterministic");
        }

        if (validateChecksums)
        {
            args.Add("--validate-checksums");
        }
        else if (validate)
        {
            args.Add("--validate");
        }

        if (validateStrict)
        {
            args.Add("--validate-strict");
        }

        if (!string.IsNullOrWhiteSpace(validateReport))
        {
            args.Add("--validate-report");
            args.Add(validateReport);
        }

        args.Add(OverwriteFlag(overwrite));
        args.AddRange(images);
        return [.. args];
    }

    /// <summary>
    /// Builds the wipe argv (<c>--wipe</c> image plus optional output).
    /// </summary>
    /// <param name="image">Image path.</param>
    /// <param name="output">Optional output path.</param>
    /// <param name="overwrite">Whether to pass <c>-y</c> instead of <c>-n</c>.</param>
    /// <returns>The wipe argument list.</returns>
    internal static string[] Wipe(string image, string? output, bool overwrite)
    {
        // -o must precede the image: the CLI main parser stops at the first
        // positional, and a flag after a filename is rejected as misplaced.
        List<string> args = new() { "--wipe", OverwriteFlag(overwrite) };
        if (!string.IsNullOrWhiteSpace(output))
        {
            // The CLI expands positional arguments as extra inputs; the chosen
            // output must go through -o or it would be processed as an image.
            args.Add("-o");
            args.Add(output);
        }

        args.Add(image);
        return [.. args];
    }

    /// <summary>
    /// Builds the trim argv (<c>--trim</c> image plus optional output).
    /// </summary>
    /// <param name="image">Image path.</param>
    /// <param name="output">Optional output path.</param>
    /// <param name="overwrite">Whether to pass <c>-y</c> instead of <c>-n</c>.</param>
    /// <returns>The trim argument list.</returns>
    internal static string[] Trim(string image, string? output, bool overwrite)
    {
        // -o must precede the image: the CLI main parser stops at the first
        // positional, and a flag after a filename is rejected as misplaced.
        List<string> args = new() { "--trim", OverwriteFlag(overwrite) };
        if (!string.IsNullOrWhiteSpace(output))
        {
            // The CLI expands positional arguments as extra inputs; the chosen
            // output must go through -o or it would be processed as an image.
            args.Add("-o");
            args.Add(output);
        }

        args.Add(image);
        return [.. args];
    }

    /// <summary>
    /// Builds the rebuild argv (<c>rebuild</c> parts, <c>-o</c> output, optional sectors file).
    /// </summary>
    /// <param name="parts">Redump component paths.</param>
    /// <param name="output">Output Redump ISO path.</param>
    /// <param name="securitySectors">Optional <c>--security-sectors</c> path.</param>
    /// <param name="overwrite">Whether to pass <c>-y</c> instead of <c>-n</c>.</param>
    /// <returns>The rebuild argument list.</returns>
    internal static string[] Rebuild(
        IReadOnlyList<string> parts,
        string output,
        string? securitySectors,
        bool overwrite)
    {
        List<string> args = new() { "rebuild" };
        args.AddRange(parts);
        args.Add("-o");
        args.Add(output);
        if (!string.IsNullOrWhiteSpace(securitySectors))
        {
            args.Add("--security-sectors");
            args.Add(securitySectors);
        }

        args.Add(OverwriteFlag(overwrite));
        return [.. args];
    }

    /// <summary>
    /// Builds the compress argv (<c>compress</c> with format, level, version,
    /// optional split and output).
    /// </summary>
    /// <param name="source">Source image or directory.</param>
    /// <param name="output">Optional output path.</param>
    /// <param name="level">CISO/CCI compression level.</param>
    /// <param name="version">CISO version (1 or 2).</param>
    /// <param name="splitBytes">Optional split value (bytes).</param>
    /// <param name="overwrite">Whether to pass <c>-y</c> instead of <c>-n</c>.</param>
    /// <param name="format">Output format: <c>cso</c> (default) or <c>cci</c>.</param>
    /// <param name="jobs">Sector-compression workers (1..64); values above 1 pass <c>--jobs</c>.</param>
    /// <param name="deterministic">Whether to pass <c>--deterministic</c> (directory sources).</param>
    /// <param name="fileTime">Optional fixed volume FILETIME for directory sources (<c>--file-time</c>).</param>
    /// <returns>The compress argument list.</returns>
    internal static string[] Compress(
        string source,
        string? output,
        int level,
        int version,
        string? splitBytes,
        bool overwrite,
        string format = "cso",
        int jobs = 1,
        bool deterministic = false,
        string? fileTime = null)
    {
        bool cci = string.Equals(format, "cci", StringComparison.OrdinalIgnoreCase);
        List<string> args = new() { "compress" };

        if (cci)
        {
            args.Add("--format");
            args.Add("cci");
            args.Add("--cci-level");
            args.Add(level.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(splitBytes))
            {
                args.Add("--cci-split");
                args.Add(splitBytes);
            }
        }
        else
        {
            args.Add("--ciso-level");
            args.Add(level.ToString(System.Globalization.CultureInfo.InvariantCulture));
            args.Add("--ciso-version");
            args.Add(version.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(splitBytes))
            {
                args.Add("--ciso-split");
                args.Add(splitBytes);
            }
        }

        if (jobs > 1)
        {
            args.Add("--jobs");
            args.Add(jobs.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (deterministic)
        {
            args.Add("--deterministic");
        }
        else if (!string.IsNullOrWhiteSpace(fileTime))
        {
            args.Add("--file-time");
            args.Add(fileTime.Trim());
        }

        args.Add(source);
        if (!string.IsNullOrWhiteSpace(output))
        {
            args.Add(output);
        }

        args.Add(OverwriteFlag(overwrite));
        return [.. args];
    }

    /// <summary>
    /// Builds the ZAR argv (<c>--zar</c> with optional collision policy and <c>-o</c> output).
    /// </summary>
    /// <param name="source">Source ISO/XISO/Redump image.</param>
    /// <param name="output">Optional <c>.zar</c> output path (auto-derived when null).</param>
    /// <param name="policy">Optional non-interactive policy: <c>overwrite</c>, <c>skip</c>, or <c>auto-rename</c>.</param>
    /// <returns>The ZAR argument list.</returns>
    internal static string[] Zar(string source, string? output, string? policy)
    {
        List<string> args = new() { "--zar" };
        if (!string.IsNullOrWhiteSpace(policy))
        {
            args.Add("--policy");
            args.Add(policy);
        }

        if (!string.IsNullOrWhiteSpace(output))
        {
            args.Add("-o");
            args.Add(output);
        }

        args.Add(source);
        return [.. args];
    }

    /// <summary>
    /// Builds the convert argv (<c>convert</c> with an explicit source and
    /// output, plus the overwrite flag). Handles <c>.zar</c> to <c>.iso</c>
    /// and <c>.iso</c> to <c>.zar</c>; the direction follows the extensions.
    /// </summary>
    /// <param name="source">Source <c>.zar</c> or <c>.iso</c> path.</param>
    /// <param name="output">Destination <c>.iso</c> or <c>.zar</c> path.</param>
    /// <param name="overwrite">Whether to pass <c>-y</c> instead of <c>-n</c>.</param>
    /// <returns>The convert argument list.</returns>
    internal static string[] Convert(string source, string output, bool overwrite) =>
        ["convert", source, output, OverwriteFlag(overwrite)];

    /// <summary>
    /// Builds the decompress argv (<c>decompress</c> CSO plus optional output).
    /// </summary>
    /// <param name="cso">Source CSO path.</param>
    /// <param name="output">Optional output ISO path.</param>
    /// <param name="overwrite">Whether to pass <c>-y</c> instead of <c>-n</c>.</param>
    /// <returns>The decompress argument list.</returns>
    internal static string[] Decompress(string cso, string? output, bool overwrite)
    {
        List<string> args = new() { "decompress", cso };
        if (!string.IsNullOrWhiteSpace(output))
        {
            args.Add(output);
        }

        args.Add(OverwriteFlag(overwrite));
        return [.. args];
    }

    /// <summary>
    /// Builds the validate argv (<c>validate</c> with optional checksums flag and report).
    /// </summary>
    /// <param name="source">Source ISO path.</param>
    /// <param name="output">Output ISO path.</param>
    /// <param name="checksums">Whether to pass <c>--validate-checksums</c>.</param>
    /// <param name="report">Optional <c>--validate-report</c> path.</param>
    /// <param name="strict">Whether to pass <c>--validate-strict</c>.</param>
    /// <returns>The validate argument list.</returns>
    internal static string[] Validate(string source, string output, bool checksums, string? report,
        bool strict = false)
    {
        List<string> args = new() { "validate" };
        if (checksums)
        {
            args.Add("--validate-checksums");
        }

        if (strict)
        {
            args.Add("--validate-strict");
        }

        if (!string.IsNullOrWhiteSpace(report))
        {
            args.Add("--validate-report");
            args.Add(report);
        }

        args.Add(source);
        args.Add(output);
        return [.. args];
    }

    /// <summary>
    /// Builds the checksum argv (<c>checksum</c> images plus optional jobs,
    /// report and <c>--silent</c>).
    /// </summary>
    /// <param name="images">Image paths to checksum.</param>
    /// <param name="silent">Whether to pass <c>--silent</c>.</param>
    /// <param name="jobs">Hashing workers (1..64); values above 1 pass <c>--jobs</c>.</param>
    /// <param name="reportJson">Optional <c>--report-json</c> path.</param>
    /// <returns>The checksum argument list.</returns>
    internal static string[] Checksum(IReadOnlyList<string> images, bool silent, int jobs = 1,
        string? reportJson = null)
    {
        List<string> args = new() { "checksum" };
        if (jobs > 1)
        {
            args.Add("--jobs");
            args.Add(jobs.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(reportJson))
        {
            args.Add("--report-json");
            args.Add(reportJson.Trim());
        }

        args.AddRange(images);
        if (silent)
        {
            args.Add("--silent");
        }

        return [.. args];
    }

    /// <summary>
    /// Builds the <c>file-hashes</c> argv (per-file hash sidecar generation with
    /// optional algorithm, output, resume options, jobs and JSON report).
    /// </summary>
    /// <param name="images">Image paths to hash.</param>
    /// <param name="algorithm">Digest algorithm: <c>sha1</c> (default), <c>sha256</c> or <c>md5</c>.</param>
    /// <param name="output">Optional sidecar output path (<c>-o</c>).</param>
    /// <param name="skipExisting">Whether to pass <c>--skip-existing</c>.</param>
    /// <param name="continueOnError">Whether to pass <c>--continue-on-error</c>.</param>
    /// <param name="jobs">Hashing workers (1..64); values above 1 pass <c>--jobs</c>.</param>
    /// <param name="reportJson">Optional <c>--report-json</c> path.</param>
    /// <param name="json">Whether to pass <c>--json</c>.</param>
    /// <returns>The file-hashes argument list.</returns>
    internal static string[] FileHashes(
        IReadOnlyList<string> images,
        string? algorithm = null,
        string? output = null,
        bool skipExisting = false,
        bool continueOnError = false,
        int jobs = 1,
        string? reportJson = null,
        bool json = false)
    {
        List<string> args = new() { "file-hashes" };
        if (!string.IsNullOrWhiteSpace(algorithm))
        {
            args.Add("--algorithm");
            args.Add(algorithm.Trim());
        }

        if (!string.IsNullOrWhiteSpace(output))
        {
            args.Add("-o");
            args.Add(output.Trim());
        }

        if (skipExisting)
        {
            args.Add("--skip-existing");
        }

        if (continueOnError)
        {
            args.Add("--continue-on-error");
        }

        if (jobs > 1)
        {
            args.Add("--jobs");
            args.Add(jobs.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(reportJson))
        {
            args.Add("--report-json");
            args.Add(reportJson.Trim());
        }

        if (json)
        {
            args.Add("--json");
        }

        args.AddRange(images);
        return [.. args];
    }

    /// <summary>
    /// Builds the batch argv (<c>--batch</c> directory with recursion, mode flag, and destination).
    /// </summary>
    /// <param name="dir">Directory to scan for images.</param>
    /// <param name="recursive">Whether to pass <c>--batch-recursive</c>.</param>
    /// <param name="modeFlag">Mode flag such as <c>-x</c>, <c>-l</c>, <c>-t</c>, <c>-r</c>, or <c>-V</c>.</param>
    /// <param name="destDir">Optional <c>-d</c> destination directory.</param>
    /// <param name="overwrite">Whether to pass <c>-y</c> instead of <c>-n</c>.</param>
    /// <returns>The batch argument list.</returns>
    internal static string[] Batch(
        string dir,
        bool recursive,
        string modeFlag,
        string? destDir,
        bool overwrite)
    {
        ArgumentException.ThrowIfNullOrEmpty(modeFlag);
        List<string> args = new() { "--batch", dir };
        if (recursive)
        {
            args.Add("--batch-recursive");
        }

        if (!string.IsNullOrWhiteSpace(destDir))
        {
            args.Add("-d");
            args.Add(destDir);
        }

        args.Add(modeFlag);
        args.Add(OverwriteFlag(overwrite));
        return [.. args];
    }

    /// <summary>
    /// Builds the <c>title-info</c> argv for a XISO, CISO/CCI, GOD or STFS input.
    /// </summary>
    /// <param name="image">Image or package path.</param>
    /// <param name="json">Whether to request machine-readable JSON.</param>
    /// <returns>The title-info argument list.</returns>
    internal static string[] TitleInfo(string image, bool json)
    {
        List<string> args = ["title-info", image];
        if (json)
        {
            args.Add("--json");
        }

        return [.. args];
    }

    /// <summary>
    /// Builds the deep-audit argv (<c>-V</c>) used for STFS/GOD and image
    /// validation in the Xbox 360 tab.
    /// </summary>
    /// <param name="image">Image or package path.</param>
    /// <returns>The audit argument list.</returns>
    internal static string[] Audit(string image) => ["-V", image];

    /// <summary>
    /// Builds the XEX thumbnail extraction argv (<c>xex-image --type thumbnail</c>).
    /// </summary>
    /// <param name="image">Image or loose XEX path.</param>
    /// <param name="internalPath">Path of the XEX inside the image.</param>
    /// <param name="output">Output PNG path.</param>
    /// <returns>The XEX image argument list.</returns>
    internal static string[] XexImage(string image, string internalPath, string output) =>
        ["xex-image", image, internalPath, "--type", "thumbnail", "-o", output];

    /// <summary>
    /// Builds the XBE asset extraction argv (<c>--xbe-image</c> plus
    /// <c>--type</c> and <c>-o</c>).
    /// </summary>
    /// <param name="image">Image path.</param>
    /// <param name="internalPath">Path of the XBE inside the image.</param>
    /// <param name="kind">Asset kind: <c>logo</c>, <c>title</c> or <c>save</c>.</param>
    /// <param name="output">Output PNG/DDS path.</param>
    /// <returns>The XBE image argument list.</returns>
    internal static string[] XbeImage(string image, string internalPath, string kind, string output)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        return ["--xbe-image", image, internalPath, "--type", kind, "-o", output];
    }

    /// <summary>
    /// Builds the <c>split</c> argv (<c>--size</c>, optional <c>-o</c> base,
    /// non-interactive overwrite flag, then the source image).
    /// </summary>
    internal static string[] Split(string image, string? outputBase, string? size, bool overwrite)
    {
        List<string> args = new() { "split" };
        if (!string.IsNullOrWhiteSpace(size))
        {
            args.Add("--size");
            args.Add(size.Trim());
        }

        if (!string.IsNullOrWhiteSpace(outputBase))
        {
            args.Add("-o");
            args.Add(outputBase.Trim());
        }

        args.Add(OverwriteFlag(overwrite));
        args.Add(image);
        return [.. args];
    }

    /// <summary>
    /// Builds the <c>join</c> argv (optional <c>-o</c> output, overwrite flag,
    /// first split part <c>*.1.iso</c>).
    /// </summary>
    internal static string[] Join(string firstPart, string? output, bool overwrite)
    {
        List<string> args = new() { "join" };
        if (!string.IsNullOrWhiteSpace(output))
        {
            args.Add("-o");
            args.Add(output.Trim());
        }

        args.Add(OverwriteFlag(overwrite));
        args.Add(firstPart);
        return [.. args];
    }

    /// <summary>
    /// Builds the <c>--copy-in</c> argv with copy-in safety/policy flags before
    /// the three required positionals.
    /// </summary>
    internal static string[] CopyIn(
        string image,
        string hostPath,
        string internalPath,
        bool noBackup = false,
        bool allowGrow = false,
        bool dryRun = false,
        string? namePolicy = null,
        string? symlinkMode = null,
        bool strictNames = false)
    {
        List<string> args = [];
        if (noBackup)
        {
            args.Add("--no-backup");
        }

        if (allowGrow)
        {
            args.Add("--allow-grow");
        }

        if (dryRun)
        {
            args.Add("--dry-run");
        }

        if (!string.IsNullOrWhiteSpace(namePolicy))
        {
            args.Add("--name-policy");
            args.Add(namePolicy.Trim());
        }

        if (strictNames)
        {
            args.Add("--strict-names");
        }

        if (!string.IsNullOrWhiteSpace(symlinkMode))
        {
            args.Add("--symlink-mode");
            args.Add(symlinkMode.Trim());
        }

        args.Add("--copy-in");
        args.Add(image);
        args.Add(hostPath);
        args.Add(internalPath);
        return [.. args];
    }

    /// <summary>Builds the single-image <c>verify-hashes</c> argv.</summary>
    internal static string[] VerifyHashesSingle(string image, string hashFile, bool ignoreExtra = false)
    {
        List<string> args = new() { "verify-hashes" };
        if (ignoreExtra)
        {
            args.Add("--ignore-extra");
        }

        args.Add(image);
        args.Add(hashFile);
        return [.. args];
    }

    /// <summary>Builds the batch-directory <c>verify-hashes</c> argv.</summary>
    internal static string[] VerifyHashesBatch(
        string directory,
        bool recursive = false,
        string? outputName = null,
        bool skipExisting = false,
        bool continueOnError = false,
        int jobs = 1)
    {
        List<string> args = new() { "verify-hashes", "--batch", directory };
        if (recursive)
        {
            args.Add("--batch-recursive");
        }

        if (!string.IsNullOrWhiteSpace(outputName))
        {
            args.Add("--output-name");
            args.Add(outputName.Trim());
        }

        if (skipExisting)
        {
            args.Add("--skip-existing");
        }

        if (continueOnError)
        {
            args.Add("--continue-on-error");
        }

        if (jobs > 1)
        {
            args.Add("--jobs");
            args.Add(jobs.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return [.. args];
    }

    /// <summary>Builds the <c>verify-dat</c> argv.</summary>
    internal static string[] VerifyDat(
        string datPath,
        IReadOnlyList<string> images,
        bool recursive = false,
        int jobs = 1,
        bool continueOnError = false)
    {
        List<string> args = new() { "verify-dat" };
        if (recursive)
        {
            args.Add("--recursive");
        }

        if (jobs > 1)
        {
            args.Add("--jobs");
            args.Add(jobs.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (continueOnError)
        {
            args.Add("--continue-on-error");
        }

        args.Add(datPath);
        args.AddRange(images);
        return [.. args];
    }

    /// <summary>Builds the <c>disc-info</c> argv with all sidecar/export options before the image.</summary>
    internal static string[] DiscInfo(
        string image,
        string? sectors = null,
        string? dmi = null,
        string? ss = null,
        int? skipSectors = null,
        bool json = false,
        string? exportSectors = null,
        string? exportSs = null,
        string? exportDmi = null,
        bool dryRun = false,
        bool noBackup = false,
        bool overwrite = true)
    {
        List<string> args = new() { "disc-info" };
        if (json)
        {
            args.Add("--json");
        }

        if (!string.IsNullOrWhiteSpace(sectors))
        {
            args.Add("--sectors");
            args.Add(sectors.Trim());
        }

        if (!string.IsNullOrWhiteSpace(dmi))
        {
            args.Add("--dmi");
            args.Add(dmi.Trim());
        }

        if (!string.IsNullOrWhiteSpace(ss))
        {
            args.Add("--ss");
            args.Add(ss.Trim());
        }

        if (skipSectors.HasValue)
        {
            args.Add("--skip-sectors");
            args.Add(skipSectors.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(exportSectors))
        {
            args.Add("--export-sectors");
            args.Add(exportSectors.Trim());
        }

        if (!string.IsNullOrWhiteSpace(exportSs))
        {
            args.Add("--export-ss");
            args.Add(exportSs.Trim());
        }

        if (!string.IsNullOrWhiteSpace(exportDmi))
        {
            args.Add("--export-dmi");
            args.Add(exportDmi.Trim());
        }

        if (dryRun)
        {
            args.Add("--dry-run");
        }

        if (noBackup)
        {
            args.Add("--no-backup");
        }

        args.Add(OverwriteFlag(overwrite));
        args.Add(image);
        return [.. args];
    }

    /// <summary>
    /// Builds the <c>--xbe-info</c> argv for an image entry or a loose
    /// <c>.xbe</c> (omit <paramref name="internalPath"/> for a loose file).
    /// </summary>
    internal static string[] XbeInfo(string source, string? internalPath = null, bool json = false)
    {
        List<string> args = [];
        if (json)
        {
            args.Add("--json");
        }

        args.Add("--xbe-info");
        args.Add(source);
        if (!string.IsNullOrWhiteSpace(internalPath))
        {
            args.Add(internalPath.Trim());
        }

        return [.. args];
    }

    /// <summary>
    /// Builds the <c>--xex-info</c> argv for an image entry or a loose
    /// <c>.xex</c> (omit <paramref name="internalPath"/> for a loose file).
    /// </summary>
    internal static string[] XexInfo(string source, string? internalPath = null, bool json = false)
    {
        List<string> args = [];
        if (json)
        {
            args.Add("--json");
        }

        args.Add("--xex-info");
        args.Add(source);
        if (!string.IsNullOrWhiteSpace(internalPath))
        {
            args.Add(internalPath.Trim());
        }

        return [.. args];
    }
}
