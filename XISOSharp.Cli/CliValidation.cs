using XISOSharp.Models;

namespace XISOSharp.Cli;

/// <summary>Parsed <c>--validate*</c> flags for one conversion invocation.</summary>
internal sealed class CliValidationFlags
{
    /// <summary>Gets or sets whether validation was requested explicitly or via a flavor flag.</summary>
    internal bool Enabled { get; set; }

    /// <summary>Gets or sets whether per-file SHA-256 checksums are verified.</summary>
    internal bool Checksums { get; set; }

    /// <summary>Gets or sets whether entry attribute bytes are compared.</summary>
    internal bool Attributes { get; set; }

    /// <summary>Gets or sets whether output entries must use canonical deterministic attributes.</summary>
    internal bool DeterministicAttributes { get; set; }

    /// <summary>Gets or sets whether sector-layout overlaps and internal gaps are checked.</summary>
    internal bool SectorLayout { get; set; }

    /// <summary>Gets or sets whether the volume-descriptor FILETIME is compared.</summary>
    internal bool VolumeTimestamp { get; set; }

    /// <summary>Gets or sets the optional JSON report path.</summary>
    internal string? ReportPath { get; set; }

    /// <summary>Gets a value indicating whether any validation flag was supplied.</summary>
    internal bool Requested => Enabled || Checksums || Attributes || DeterministicAttributes || SectorLayout ||
                               VolumeTimestamp || ReportPath != null;

    /// <summary>
    /// Applies these parsed flags to <paramref name="options"/> (or a fresh
    /// <see cref="XisoValidationOptions"/> when null), preserving any policy
    /// flags the caller already set.
    /// </summary>
    internal XisoValidationOptions ToOptions(XisoValidationOptions? options = null)
    {
        XisoValidationOptions baseline = options ?? new XisoValidationOptions();
        return baseline with
        {
            VerifyChecksums = Checksums || baseline.VerifyChecksums,
            VerifyAttributes = Attributes || baseline.VerifyAttributes,
            RequireDeterministicAttributes = DeterministicAttributes || baseline.RequireDeterministicAttributes,
            VerifyVolumeTimestamp = VolumeTimestamp || baseline.VerifyVolumeTimestamp,
            VerifySectorLayout = SectorLayout || baseline.VerifySectorLayout,
            VerifySectorGaps = SectorLayout || baseline.VerifySectorGaps,
        };
    }
}

/// <summary>
/// Shared parsing and execution for the <c>--validate</c>, <c>--validate-checksums</c>,
/// <c>--validate-strict</c> and <c>--validate-report &lt;file&gt;</c> flags across
/// conversion modes (rewrite, create, convert, build-image, compress, decompress).
/// </summary>
internal static class CliValidation
{
    /// <summary>
    /// Tries to consume one validation flag at <paramref name="index"/>.
    /// Returns <c>true</c> when the token was a validation flag; parse errors are
    /// reported through <paramref name="error"/>.
    /// </summary>
    internal static bool TryConsume(string[] args, ref int index, CliValidationFlags flags, out string? error)
    {
        error = null;
        string arg = args[index];
        if (string.Equals(arg, "--validate", StringComparison.Ordinal))
        {
            flags.Enabled = true;
            return true;
        }

        if (string.Equals(arg, "--validate-checksums", StringComparison.Ordinal))
        {
            flags.Enabled = true;
            flags.Checksums = true;
            return true;
        }

        if (string.Equals(arg, "--validate-strict", StringComparison.Ordinal))
        {
            // Retained for parity: mismatches exit 2 with or without it.
            flags.Enabled = true;
            return true;
        }

        if (string.Equals(arg, "--validate-attrs", StringComparison.Ordinal))
        {
            flags.Enabled = true;
            flags.Attributes = true;
            return true;
        }

        if (string.Equals(arg, "--validate-deterministic-attrs", StringComparison.Ordinal))
        {
            flags.Enabled = true;
            flags.DeterministicAttributes = true;
            return true;
        }

        if (string.Equals(arg, "--validate-layout", StringComparison.Ordinal))
        {
            flags.Enabled = true;
            flags.SectorLayout = true;
            return true;
        }

        if (string.Equals(arg, "--validate-timestamp", StringComparison.Ordinal))
        {
            flags.Enabled = true;
            flags.VolumeTimestamp = true;
            return true;
        }

        if (string.Equals(arg, "--validate-report", StringComparison.Ordinal))
        {
            flags.Enabled = true;
            if (index + 1 >= args.Length)
            {
                error = "Error: --validate-report requires a file path\n";
                return true;
            }

            flags.ReportPath = args[++index];
            return true;
        }

        return false;
    }

    /// <summary>
    /// Runs conversion validation and logs the <c>[VALIDATE]</c> summary. Returns
    /// <c>0</c> on a clean pass, <c>2</c> on mismatch and <c>1</c> on read/usage error.
    /// </summary>
    internal static int Run(CliValidationFlags flags, string sourcePath, string outputPath,
        XisoValidationOptions? options = null)
    {
        XisoValidationOptions effective = flags.ToOptions(options);
        try
        {
            ValidationResult result = XisoValidator.ValidateConversion(sourcePath, outputPath, effective);
            XisoValidator.LogResult(result, sourcePath, outputPath, flags.Checksums);
            if (flags.ReportPath != null)
            {
                XisoValidator.WriteReport(result, sourcePath, outputPath, flags.ReportPath);
                Logger.Log($"[VALIDATE] Report written to {flags.ReportPath}\n");
            }

            return result.Passed ? 0 : 2;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or XisoFormatException or
                                       NotSupportedException or UnauthorizedAccessException)
        {
            Logger.LogErr($"Error validating {outputPath} against {sourcePath}: {ex.Message}\n");
            return 1;
        }
    }
}
