namespace XISOSharp.Gui.Services;

using Serilog;
using XISOSharp.Logging;
using XISOSharp.Models;

/// <summary>
/// Headless verification for <c>--self-test</c>: asserts every
/// <see cref="CliCommands"/> builder emits the exact argv the CLI parsers
/// expect (flags before positionals, explicit <c>-y</c>/<c>-n</c>), exercises
/// the in-process conversion runner (including progress/cancellation), and
/// with a CLI path argument runs the real CLI <c>-v</c> through
/// <see cref="CliRunner"/>, i.e. the fallback spawn/stream path.
/// </summary>
internal static class SelfTest
{
    /// <summary>
    /// Asserts every <see cref="CliCommands"/> builder emits the expected argv and,
    /// with <paramref name="e2ECliPath"/>, runs the real CLI <c>-v</c> via <see cref="CliRunner"/>.
    /// </summary>
    /// <param name="log">Sink for PASS/FAIL lines.</param>
    /// <param name="e2ECliPath">Optional CLI path for the end-to-end runner check.</param>
    /// <returns>0 when all checks pass; otherwise 1.</returns>
    internal static async Task<int> RunAsync(Action<string> log, string? e2ECliPath = null)
    {
        int failures = 0;
        try
        {
            Log.Information("GUI self-test started");

            Check("extract", CliCommands.Extract(["a.iso"], "out", overwrite: false),
                ["-d", "out", "-x", "-n", "a.iso"]);
            Check("extract-nodest", CliCommands.Extract(["a.iso", "b.cso"], null, overwrite: true),
                ["-x", "-y", "a.iso", "b.cso"]);
            Check("extract-jobs", CliCommands.Extract(["a.iso"], null, overwrite: false, jobs: 4),
                ["--jobs", "4", "-x", "-n", "a.iso"]);
            Check("unpack-jobs", CliCommands.Unpack("a.iso", "out", jobs: 3),
                ["--jobs", "3", "--unpack", "a.iso", "out"]);
            Check("extract-policy",
                CliCommands.Extract(["a.iso"], "out", overwrite: false, jobs: 4, skipExisting: true,
                    continueOnError: true, namePolicy: "sanitize"),
                [
                    "-d", "out", "--skip-existing", "--continue-on-error", "--name-policy", "sanitize",
                    "--jobs", "4", "-x", "-n", "a.iso"
                ]);
            Check("unpack-policy",
                CliCommands.Unpack("a.iso", "out", jobs: 3, skipExisting: true, continueOnError: true,
                    namePolicy: "skip"),
                [
                    "--skip-existing", "--continue-on-error", "--name-policy", "skip", "--jobs", "3",
                    "--unpack", "a.iso", "out"
                ]);
            Check("list", CliCommands.List(["a.iso"]), ["-l", "a.iso"]);
            Check("tree", CliCommands.Tree(["a.iso"]), ["-t", "a.iso"]);
            Check("info", CliCommands.Info("a.iso", "/default.xbe"), ["-i", "a.iso", "/default.xbe"]);
            Check("unpack", CliCommands.Unpack("a.iso", "out"), ["--unpack", "a.iso", "out"]);
            Check("copy-out", CliCommands.CopyOut("a.iso", "/f.txt", "f.txt"),
                ["--copy-out", "a.iso", "/f.txt", "f.txt"]);
            Check("create",
                CliCommands.Create("src", "game", ["*.tmp"], skipSystemUpdate: true, disableXbePatch: false,
                    overwrite: true),
                ["-c", "src", "game", "-X", "*.tmp", "-s", "-y"]);
            Check("create-policy",
                CliCommands.Create("src", "game", ["*.tmp"], skipSystemUpdate: true, disableXbePatch: false,
                    overwrite: true, strictNames: true, deterministic: false, symlinkMode: "reject",
                    layout: "layout.json", fileTime: "2024-01-02T03:04:05Z", namePolicy: "sanitize"),
                [
                    "-c", "src", "game", "-X", "*.tmp", "-s", "--name-policy", "sanitize", "--strict-names",
                    "--symlink-mode", "reject", "--layout", "layout.json", "--file-time",
                    "2024-01-02T03:04:05Z", "-y"
                ]);
            Check("create-deterministic",
                CliCommands.Create("src", null, [], skipSystemUpdate: false, disableXbePatch: false,
                    overwrite: false, deterministic: true),
                ["-c", "src", "--deterministic", "-n"]);
            Check("rewrite", CliCommands.Rewrite(["a.iso"], "b.iso", null, deleteOld: true, disableXbePatch: false,
                    validate: true, validateChecksums: false, validateStrict: true, validateReport: "r.json",
                    overwrite: false),
                [
                    "-r", "-o", "b.iso", "-D", "--validate", "--validate-strict", "--validate-report", "r.json",
                    "-n",
                    "a.iso"
                ]);
            Check("rewrite-deterministic", CliCommands.Rewrite(["a.iso"], null, null, deleteOld: false,
                    disableXbePatch: false, validate: false, validateChecksums: false, validateStrict: false,
                    validateReport: null, overwrite: false, deterministic: true),
                ["-r", "--deterministic", "-n", "a.iso"]);
            Check("wipe", CliCommands.Wipe("a.iso", null, overwrite: true), ["--wipe", "-y", "a.iso"]);
            Check("trim", CliCommands.Trim("a.iso", "t.iso", overwrite: false),
                ["--trim", "-n", "-o", "t.iso", "a.iso"]);
            Check("rebuild", CliCommands.Rebuild(["x.iso", "v.iso"], "r.iso", "s.txt", overwrite: true),
                ["rebuild", "x.iso", "v.iso", "-o", "r.iso", "--security-sectors", "s.txt", "-y"]);
            Check("compress", CliCommands.Compress("a.iso", null, 9, 2, "0", overwrite: false),
                ["compress", "--ciso-level", "9", "--ciso-version", "2", "--ciso-split", "0", "a.iso", "-n"]);
            Check("compress-cci", CliCommands.Compress("a.iso", "a.cci", 9, 2, "0", overwrite: false, "cci"),
                [
                    "compress", "--format", "cci", "--cci-level", "9", "--cci-split", "0", "a.iso", "a.cci", "-n"
                ]);
            Check("compress-jobs", CliCommands.Compress("a.iso", null, 12, 2, "0", overwrite: false, "cci",
                jobs: 8),
                [
                    "compress", "--format", "cci", "--cci-level", "12", "--cci-split", "0", "--jobs", "8",
                    "a.iso", "-n"
                ]);
            Check("compress-deterministic",
                CliCommands.Compress("src", null, 9, 2, "0", overwrite: false, deterministic: true),
                [
                    "compress", "--ciso-level", "9", "--ciso-version", "2", "--ciso-split", "0",
                    "--deterministic", "src", "-n"
                ]);
            Check("title-info", CliCommands.TitleInfo("game", json: true), ["title-info", "game", "--json"]);
            Check("audit", CliCommands.Audit("game"), ["-V", "game"]);
            Check("xbe-image", CliCommands.XbeImage("a.iso", "/default.xbe", "logo", "out.png"),
                ["--xbe-image", "a.iso", "/default.xbe", "--type", "logo", "-o", "out.png"]);
            Check("zar", CliCommands.Zar("a.iso", "a.zar", "skip"),
                ["--zar", "--policy", "skip", "-o", "a.zar", "a.iso"]);
            Check("zar-derived", CliCommands.Zar("a.iso", null, null), ["--zar", "a.iso"]);
            Check("convert", CliCommands.Convert("a.zar", "a.iso", overwrite: false),
                ["convert", "a.zar", "a.iso", "-n"]);
            Check("decompress", CliCommands.Decompress("a.cso", "a.iso", overwrite: true),
                ["decompress", "a.cso", "a.iso", "-y"]);
            Check("validate", CliCommands.Validate("a.iso", "b.iso", checksums: true, report: "r.json"),
                ["validate", "--validate-checksums", "--validate-report", "r.json", "a.iso", "b.iso"]);
            Check("validate-strict",
                CliCommands.Validate("a.iso", "b.iso", checksums: true, report: "r.json", strict: true),
                [
                    "validate", "--validate-checksums", "--validate-strict", "--validate-report", "r.json",
                    "a.iso", "b.iso"
                ]);
            Check("checksum", CliCommands.Checksum(["a.iso"], silent: false), ["checksum", "a.iso"]);
            Check("checksum-options",
                CliCommands.Checksum(["a.iso"], silent: true, jobs: 4, reportJson: "c.json"),
                ["checksum", "--jobs", "4", "--report-json", "c.json", "a.iso", "--silent"]);
            Check("file-hashes",
                CliCommands.FileHashes(["a.iso", "b.iso"], algorithm: "sha256", output: "hashes.txt",
                    skipExisting: true, continueOnError: true, jobs: 4, reportJson: "r.json"),
                [
                    "file-hashes", "--algorithm", "sha256", "-o", "hashes.txt", "--skip-existing",
                    "--continue-on-error", "--jobs", "4", "--report-json", "r.json", "a.iso", "b.iso"
                ]);
            Check("batch", CliCommands.Batch("dir", recursive: true, "-r", "out", overwrite: false),
                ["--batch", "dir", "--batch-recursive", "-d", "out", "-r", "-n"]);
            Check("split", CliCommands.Split("a.iso", "out", "half", overwrite: true),
                ["split", "--size", "half", "-o", "out", "-y", "a.iso"]);
            Check("split-default", CliCommands.Split("a.iso", null, null, overwrite: false),
                ["split", "-n", "a.iso"]);
            Check("join", CliCommands.Join("a.1.iso", "joined.iso", overwrite: false),
                ["join", "-o", "joined.iso", "-n", "a.1.iso"]);
            Check("copy-in",
                CliCommands.CopyIn("a.iso", "mods", "/mods", noBackup: true, allowGrow: true, dryRun: true,
                    namePolicy: "sanitize", symlinkMode: "reject"),
                [
                    "--no-backup", "--allow-grow", "--dry-run", "--name-policy", "sanitize",
                    "--symlink-mode", "reject", "--copy-in", "a.iso", "mods", "/mods"
                ]);
            Check("verify-hashes-single", CliCommands.VerifyHashesSingle("a.iso", "a.hash", ignoreExtra: true),
                ["verify-hashes", "--ignore-extra", "a.iso", "a.hash"]);
            Check("verify-hashes-batch",
                CliCommands.VerifyHashesBatch("dir", recursive: true, outputName: "{name}.hash",
                    skipExisting: true, continueOnError: true, jobs: 4),
                [
                    "verify-hashes", "--batch", "dir", "--batch-recursive", "--output-name", "{name}.hash",
                    "--skip-existing", "--continue-on-error", "--jobs", "4"
                ]);
            Check("verify-dat",
                CliCommands.VerifyDat("a.dat", ["x.iso", "dir"], recursive: true, jobs: 2,
                    continueOnError: true),
                ["verify-dat", "--recursive", "--jobs", "2", "--continue-on-error", "a.dat", "x.iso", "dir"]);
            Check("disc-info",
                CliCommands.DiscInfo("a.iso", sectors: "sectors.txt", dmi: "DMI.bin", ss: "SS.bin",
                    skipSectors: 16, json: true, exportSectors: "out.txt", exportSs: "out.ss",
                    exportDmi: "out.dmi", dryRun: true, noBackup: true, overwrite: true),
                [
                    "disc-info", "--json", "--sectors", "sectors.txt", "--dmi", "DMI.bin", "--ss", "SS.bin",
                    "--skip-sectors", "16", "--export-sectors", "out.txt", "--export-ss", "out.ss",
                    "--export-dmi", "out.dmi", "--dry-run", "--no-backup", "-y", "a.iso"
                ]);
            Check("xbe-info", CliCommands.XbeInfo("a.iso", "/default.xbe"),
                ["--xbe-info", "a.iso", "/default.xbe"]);
            Check("xbe-info-loose", CliCommands.XbeInfo("default.xbe", json: true),
                ["--json", "--xbe-info", "default.xbe"]);
            Check("xex-info", CliCommands.XexInfo("a.iso", "/default.xex", json: true),
                ["--json", "--xex-info", "a.iso", "/default.xex"]);

            CheckInProcessRunner(log, ref failures);

            log(failures == 0 ? "SELF-TEST: all passed" : $"SELF-TEST: {failures} failure(s)");
            if (failures != 0)
            {
                Log.Warning("GUI self-test: {Failures} failure(s)", failures);
                return 1;
            }

            if (!string.IsNullOrWhiteSpace(e2ECliPath))
            {
                try
                {
                    List<string> lines = new();
                    int exit = await CliRunner.RunAsync(e2ECliPath, ["-v"], lines.Add, CancellationToken.None)
                        .ConfigureAwait(false);
                    bool ok = exit == 0 && lines.Count > 0;
                    log($"{(ok ? "PASS" : "FAIL")} runner-e2e (-v via CliRunner, exit {exit}, {lines.Count} line(s))");
                    if (!ok)
                    {
                        Log.Warning("GUI self-test runner-e2e failed (exit {Exit})", exit);
                        return 1;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "GUI self-test runner-e2e failed");
                    log($"FAIL runner-e2e ({ex.Message})");
                    return 1;
                }
            }

            Log.Information("GUI self-test passed");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GUI self-test crashed");
            try
            {
                log($"SELF-TEST: crashed ({ex.Message})");
            }
            catch
            {
                // ignored
            }

            return 1;
        }

        void CheckInProcessRunner(Action<string> emit, ref int failed)
        {
            string? tempDir = null;
            try
            {
                tempDir = Path.Combine(Path.GetTempPath(), $"xiso_gui_selftest_{Guid.NewGuid():N}");
                string source = Path.Combine(tempDir, "src");
                Directory.CreateDirectory(source);
                File.WriteAllText(Path.Combine(source, "readme.txt"), "gui self-test\n");
                string iso = Path.Combine(tempDir, "game.iso");
                int pack = XisoWriter.PackFromDirectory(source, iso, fileTime: 0,
                    log: new XisoLogOptions { Quiet = true });
                string cso = Path.Combine(tempDir, "game.cso");
                CountingProgress progress = new();
                int compress = pack == 0
                    ? InProcessRunner.Run(
                        new CompressJob(iso, cso, Cci: false, Level: 1, CisoWriter.VersionLz4, Split: "0",
                            Overwrite: false, Jobs: 1, Deterministic: false, FileTime: null),
                        null, progress)
                    : -1;
                bool compressOk = pack == 0 && compress == 0 && File.Exists(cso) && progress.Count > 0;
                emit($"{(compressOk ? "PASS" : "FAIL")} in-process-compress " +
                     $"(progress events {progress.Count})");
                if (!compressOk)
                {
                    failed++;
                }

                string restored = Path.Combine(tempDir, "restored.iso");
                int decompress = compressOk
                    ? InProcessRunner.Run(new DecompressJob(cso, restored, Overwrite: false))
                    : -1;
                bool decompressOk = decompress == 0 && File.Exists(restored) &&
                                    XisoReader.GetVolumeInfo(restored).IsValid;
                emit($"{(decompressOk ? "PASS" : "FAIL")} in-process-decompress");
                if (!decompressOk)
                {
                    failed++;
                }

                using CancellationTokenSource cts = new();
                cts.Cancel();
                bool cancelled = false;
                try
                {
                    InProcessRunner.Run(
                        new CompressJob(iso, Path.Combine(tempDir, "cancel.cso"), Cci: false, Level: 1,
                            CisoWriter.VersionLz4, Split: "0", Overwrite: false, Jobs: 1,
                            Deterministic: false, FileTime: null),
                        cancellationToken: cts.Token);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }

                emit($"{(cancelled ? "PASS" : "FAIL")} in-process-cancel");
                if (!cancelled)
                {
                    failed++;
                }
            }
            catch (Exception ex)
            {
                emit($"FAIL in-process-runner ({ex.Message})");
                failed++;
            }
            finally
            {
                if (tempDir is not null)
                {
                    try
                    {
                        if (Directory.Exists(tempDir))
                        {
                            Directory.Delete(tempDir, recursive: true);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Best effort temp cleanup.
                    }
                }
            }
        }

        void Check(string name, string[] actual, string[] expected)
        {
            bool ok = actual.Length == expected.Length;
            if (ok)
            {
                for (int i = 0; i < actual.Length; i++)
                {
                    if (!string.Equals(actual[i], expected[i], StringComparison.Ordinal))
                    {
                        ok = false;
                        break;
                    }
                }
            }

            log($"{(ok ? "PASS" : "FAIL")} {name}");
            if (!ok)
            {
                log($"  expected: {string.Join(" ", expected)}");
                log($"  actual:   {string.Join(" ", actual)}");
                try
                {
                    Log.Warning("Self-test FAIL {Name}: expected [{Expected}] actual [{Actual}]",
                        name, string.Join(" ", expected), string.Join(" ", actual));
                }
                catch
                {
                    // Logging must never break the self-test.
                }

                failures++;
            }
        }
    }

    private sealed class CountingProgress : IProgress<ProgressInfo>
    {
        internal int Count { get; private set; }

        public void Report(ProgressInfo value) => Count++;
    }
}
