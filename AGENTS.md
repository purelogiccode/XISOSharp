# AGENTS.md

Project instructions for AI agents working in this repository. Read this before
building, cleaning, or releasing anything.

## Repository layout

Every project has its own top-level folder beside the solution file — there are
no `src`/`apps`/`tests`/`samples` grouping folders. The solution mirrors the
disk (always keep the two in sync — a project's path in `CSharp_XISOSharp.sln`
must match its real folder):

| Folder | Contents |
|---|---|
| `XISOSharp/` | Shipped library (`NuGet: XISOSharp`) |
| `XISOSharp.Cli/` | Shipped CLI (`NuGet: XISOSharp.Cli` dotnet tool + release executable) |
| `XISOSharp.Gui/` | Shipped Avalonia desktop app |
| `XISOSharpTester/` | Windows-only WPF regression rig |
| `XISOSharp.Sample/` | Library walkthrough app |
| `XISOSharp.Tests/` | xUnit suite |
| `XISOSharp.BattleTests/` | CLI-vs-reference battle harness |
| `XISOSharp.Benchmarks/` | BenchmarkDotNet harness |
| `XISOSharp.Fuzz/` | Mutation fuzzer |
| `XISOSharp.AotSmoke/` | NativeAOT publish/run smoke check |
| `XISOSharp.TestDataGenerator/` | Deterministic `TestData/` fixture generator |
| `docs/`, `References/`, `TestData/` | Docs, vendored upstream sources, gitignored fixtures — stay at the repo root |

- `Directory.Build.props` defines `$(RepoRoot)`; cross-project paths (linked
  `Compile` items, `ProjectReference`, the strong-name key, staged CLI outputs)
  use it instead of `..\..\` chains. Add new cross-project references that way.
- `TestDataLocator` finds the repo root by walking up to `CSharp_XISOSharp.sln`,
  so keep the solution file at the root. `TestData/` stays there too.
- `References/**` is never part of the solution; it holds oracle binaries and
  third-party sources for parity work.

## Hard rule: never delete files in Release output paths

Release output trees are artifact stores, not disposable caches. They hold
previously shipped bundles (e.g.
`XISOSharp.Gui/bin/Release/release_1.0.1_win-x64.zip`) that may not be
reproducible or re-downloadable. Never delete them.

- Never delete or remove files under a project's Release output paths:
  - any `*/bin/Release/**` (library, CLI, GUI, Tests, Tester, Benchmarks,
    BattleTests, TestDataGenerator)
  - `D:\repo\CSharp_XISOSharp\XISOSharp.Cli\bin\Release` (repo path
    `XISOSharp.Cli/bin/Release/**`) is explicitly append-only: never delete,
    rename, or move any file there. Besides build output, it holds a complete
    mirror of every historical GitHub release bundle
    (`release_<version>_<rid>.*`), which may not be re-downloadable.
  - `publish/**`, `publish-gui/**` (publish-script outputs)
  - any `release_*.zip`, `release_*.tar.gz`, `release_*.dmg`, `*.nupkg`,
    `*.snupkg` file anywhere
- Never run destructive cleanups against them: `dotnet clean -c Release`,
  `Remove-Item -Recurse` on `bin`/`obj`/`publish*`, `git clean -xdf`, etc.
- Fresh builds go through a temp staging directory
  (`%TEMP%\xiso_bundle\<rid>` — safe to wipe) and only write/overwrite the
  exact artifact being rebuilt in the Release path. Creating new files and
  overwriting the same-named artifact for the current version is fine;
  deleting older or unrelated artifacts is not.
- If a clean of a Release path seems required (corrupt output, TFM/RID change),
  stop and ask the user first.

## Hard rule: run InspectCode before every commit

Run JetBrains InspectCode before every commit and fix every warning and error it
reports. Do not commit while the report is non-empty.

```powershell
dotnet build CSharp_XISOSharp.sln -c Release -m:1
jb inspectcode CSharp_XISOSharp.sln --output=inspectcode.sarif --format=Sarif `
  --severity=WARNING --no-build --no-updates --verbosity=WARN
```

The CI `inspectcode` job runs the same command. Keep the local
`JetBrains.ReSharper.GlobalTools` version aligned with CI when it is bumped:

```powershell
dotnet tool update --global JetBrains.ReSharper.GlobalTools --version 2026.3.2
```

## CI

- `.github/workflows/ci.yml` builds the full solution on ubuntu/windows/macos
  and runs the sequential test suite on all three. The suite restores the
  process working directory after each test; keep that invariant when adding
  CWD-sensitive tests.
- The same workflow gates on `gui-smoke` (CLI `-v`, GUI `--probe-cli` /
  `--self-test`), `inspectcode` (JetBrains InspectCode, pinned
  `2026.3.2`, fails on any warning/error and uploads SARIF),
  `dependency-audit` (`dotnet list package --vulnerable`), `aot-smoke`
  (NativeAOT publish + run), `fuzz-smoke` (2-minute mutation fuzz),
  `battle-interop` (synthetic copyright-free corpus vs the checked-in
  extract-xiso/xdvdfs/xboxkit oracles), `packaging-smoke` (completion/man-page
  syntax + CLI-flag coverage), `packaging-windows` (`winget validate` and
  Scoop consistency) and `package-install-smoke` (winget/Scoop/Homebrew
  installs). Keep InspectCode at 0 warnings; the floor is enforced in CI.
- Coverage: the Windows test job writes merged line/branch coverage to the job
  summary and fails below `MIN_LINE_COVERAGE` (70%) or
  `MIN_BRANCH_COVERAGE` (60%).
- Formatting: `dotnet format whitespace --verify-no-changes` runs on the Windows
  runner (the CRLF working tree matches `.editorconfig`); run it locally before
  pushing.
- The test suite runs on Ubuntu, Windows and macOS (the suite restores the
  process working directory); Linux/macOS also build the Windows-only Tester/GUI
  projects.
- Companion workflows: `codeql.yml` (CodeQL C#), `dependency-review.yml` (PRs),
  `scorecard.yml` (OpenSSF Scorecard), `release.yml` (tag: six RID bundles +
  GitHub release), `docker.yml` (CLI image build/smoke; GHCR publish on tags),
  `pages.yml`/`wiki.yml` (docs).
- Tag pushes trigger the tag-only `publish-nuget` job; PR/branch runs stop at
  pack. `release.yml` runs in parallel and creates the GitHub release.
- The library, CLI, tests and fixture generator multi-target
  `net8.0`/`net9.0`/`net10.0`/`net11.0`; the GUI and internal tools target
  `net11.0` (`net11.0-windows` for the WPF Tester). All use C# 15. The test
  hosts share one `TestData/` tree; the fixture stamps
  `TestData/output/fixture.stamp` so only the first host rebuilds the ISO
  (`TestDataWriter`). Do not make the ISO rebuild unconditional again.
- `XISOSharp.Tests` is strong-named with `XISOSharp/XISOSharp.snk` because the
  library grants it `InternalsVisibleTo` with the matching public key embedded
  in `XISOSharp.csproj`; keep the key file, the test `SignAssembly` settings,
  and the embedded public key in sync when touching signing.

## Routine: publish packages (NuGet)

### Versioning facts

- **2.3.0 is published (2026-12-21).** Do not reuse the version or move the
  `2.3.0` tag again. It is a minor release with additive APIs/CLI flags
  (reporting/batch coverage, direct conversion, per-operation logging,
  validation sidecars, STFS/GOD access, GUI Explorer/tool panels, ISO9660
  inspection) plus post-2.2.1 review hardening; the next release must use a new
  tag (e.g. `2.3.1` or later).
- Version comes from git tags via **MinVer**. Never add or edit a `Version`
  property in a csproj.
- Release tags are bare semver: `1.0.0`, `1.0.1`, `1.0.2` (`v1.0.2` also
  works). N commits after tag `1.0.1` report `1.0.2-alpha.0.N+<sha>`.
- NuGet versions are immutable: never reuse one. `--skip-duplicate` makes
  re-runs idempotent.
- CI is `.github/workflows/ci.yml`; its tag-only `publish-nuget` job packs the
  library and the `XISOSharp.Cli` dotnet tool, then pushes both nupkgs (plus
  the library `.snupkg`) using the `NUGET_API_KEY` secret in the `nuget`
  environment (already configured).

### Steps

1. Finalize documentation first - the packages bake it in:
   - `XISOSharp/README.md` and `XISOSharp.Cli/README.md` are packed into their
     nupkgs (`PackageReadmeFile`); the csprojs hold the nuget.org
     `Description`.
   - Add the release section to `docs/release-notes.md`, refresh `WhatsNew.md`,
     and update the READMEs (root, library, CLI, Tests, Tester) plus any docs
     the change touched.
   - Upstream parity references use the dated build (`extract-xiso` build
     `202609111233`), not `v2.7.1`. Never change the on-disk optimized tag
     `in!xiso!2.7.1 (01.11.14)` or `Constants.ExisoVersion`.
2. Run the full suite: `dotnet test XISOSharp.Tests/XISOSharp.Tests.csproj -c Release`
   (currently 2603 passed / 5 skipped on net11.0; 2495 / 5 on each of
   net8.0/net9.0/net10.0).
3. Commit + push `master` (only when the user asks), then tag and push:
   `git tag <version> && git push origin <version>`.
4. The tag push triggers CI pack + publish. If the `nuget` environment has
   protection rules, approve the deployment in GitHub Actions. Verify with
   `gh run list --workflow=ci.yml`,
   `https://api.nuget.org/v3-flatcontainer/xisosharp/index.json` and
   `https://api.nuget.org/v3-flatcontainer/xisosharp.cli/index.json` (indexing
   can lag a few minutes).
5. Manual fallback (CI unavailable or local verification):

   ```powershell
   dotnet pack XISOSharp/XISOSharp.csproj -c Release -o artifacts\<version>
   dotnet pack XISOSharp.Cli/XISOSharp.Cli.csproj -c Release -o artifacts\<version>
   dotnet nuget push "artifacts\<version>\XISOSharp.<version>.nupkg" --api-key $env:NUGET_API_KEY --source https://api.nuget.org/v3/index.json --skip-duplicate
   dotnet nuget push "artifacts\<version>\XISOSharp.Cli.<version>.nupkg" --api-key $env:NUGET_API_KEY --source https://api.nuget.org/v3/index.json --skip-duplicate
   dotnet nuget push "artifacts\<version>\XISOSharp.<version>.snupkg" --api-key $env:NUGET_API_KEY --source https://api.nuget.org/v3/index.json --skip-duplicate
   ```

   Push the nupkgs before the snupkg (symbols require the package to exist).

### Distribution artifacts

- `scripts/update-packaging.ps1 -Version <version>` regenerates the winget
  manifests (`packaging/winget/...`), the Scoop manifest
  (`packaging/scoop/xisosharp.json` + repository-root `bucket/`) and the
  Homebrew cask from the published release digests. Run it after a release and
  commit the refreshed files.
- Optional signing is gated on repository variables/secrets:
  `NUGET_SIGNING_CERT`/`NUGET_SIGNING_PASSWORD` (NuGet author signing),
  `ENABLE_WINDOWS_SIGNING` + `WINDOWS_SIGNING_CERT`/`WINDOWS_SIGNING_PASSWORD`
  (Authenticode), and `ENABLE_MACOS_SIGNING` + `MACOS_SIGNING_*` /
  `MACOS_NOTARY_*` (codesign/notarization). Unsigned is the default; enabling a
  flag without its secrets fails the job.
- Completions and the man page live in `docs/completions` / `docs/man` and are
  part of the docs site, not the five-file RID bundles.

## Routine: publish a GitHub release

GitHub releases carry only the six RID app bundles; the library and CLI tool
packages stay NuGet-only (user decision). Windows ships `.zip`, Linux `.tar.gz` and macOS
`.dmg`; the CLI's `[UPDATE]` check downloads the platform asset
(`release_<version>_<rid>.<ext>`) from the latest release, so asset names and
the release tag must match the version exactly.

**Automated path (default):** `.github/workflows/release.yml` runs on the tag
push, builds the bundles on their native runners (Ubuntu for Windows/Linux
cross-publishes, macOS for the disk images), smoke-tests
`win-x64`/`linux-x64`/`MacOsX-arm64`, and creates the release from the tag with
the version's `docs/release-notes.md` section as the body. Re-runs refresh the
same-named assets (`gh release upload --clobber`) and never delete other assets.
To rehearse without tagging, dispatch the workflow with `dry_run: true`.

**Manual fallback (CI unavailable or local verification):**

1. Build the bundles (recipe below) for: `win-x64`, `win-arm64`, `linux-x64`,
   `linux-arm64`, `MacOsX-x64`, `MacOsX-arm64`.
2. Create the release from the pushed tag. The body is the version's section of
   `docs/release-notes.md`:

   ```bash
   gh release create <version> --title <version> --notes-file <version-notes.md>
   ```

3. Upload all six bundles:

   ```bash
   gh release upload <version> XISOSharp.Gui/bin/Release/release_<version>_win-x64.zip \
     XISOSharp.Gui/bin/Release/release_<version>_win-arm64.zip \
     XISOSharp.Gui/bin/Release/release_<version>_linux-x64.tar.gz \
     XISOSharp.Gui/bin/Release/release_<version>_linux-arm64.tar.gz \
     XISOSharp.Gui/bin/Release/release_<version>_MacOsX-x64.dmg \
     XISOSharp.Gui/bin/Release/release_<version>_MacOsX-arm64.dmg
   ```

4. Verify:
   - `gh release view <version> --json assets` lists exactly the six bundles.
   - `https://github.com/purelogiccode/XISOSharp/releases/download/<version>/release_<version>_win-x64.zip`
     returns HTTP 200.
5. Never attach `*.nupkg`/`*.snupkg` to the release, and never delete existing
   release assets unless the user asks.

## Bundle build recipe (framework-dependent)

Outputs need the .NET 11 runtime (Desktop Runtime for the GUI). For each RID,
stage into `%TEMP%` (safe to wipe) and produce the platform archive under
`XISOSharp.Gui/bin/Release/`:

```powershell
$stage = "$env:TEMP\xiso_bundle\<rid>"
# create/clear ONLY the temp stage
dotnet publish XISOSharp.Gui/XISOSharp.Gui.csproj -c Release -r <rid> --no-self-contained -o $stage
dotnet publish XISOSharp.Cli/XISOSharp.Cli.csproj -c Release -f net11.0 -r <rid> --no-self-contained -p:PublishTrimmed=false -o $stage
Get-ChildItem $stage -Include *.pdb,*.xml -Recurse | Remove-Item -Force
Copy-Item README.md $stage
Copy-Item LICENSE $stage
Copy-Item WhatsNew.md $stage
$asset = "XISOSharp.Gui\bin\Release\release_<version>_<asset-rid>"
switch -Wildcard (<rid>) {
    'win-*'   { Compress-Archive "$stage\*" "$asset.zip" -Force }
    'linux-*' { tar -czf "$asset.tar.gz" -C $stage . }
    'osx-*'   { hdiutil create -volname "XISOSharp <version>" -srcfolder $stage -ov -format UDZO "$asset.dmg" }
}
```

`<asset-rid>` is `win-*`/`linux-*` unchanged and `MacOsX-*` for `osx-*`; the
macOS `.dmg` step requires `hdiutil` (run it on macOS). Each archive must contain
exactly the GUI app, `XISOSharp(.exe)`, `README.md`, `LICENSE`, and
`WhatsNew.md` - no `*.pdb` / `*.xml`.

Smoke-test from an extracted/mounted archive:

- `XISOSharp.exe -v` →
  `XISOSharp v<version> for <platform> - https://github.com/purelogiccode/XISOSharp`
- `XISOSharp.Gui.exe --probe-cli` → `XISOSharp <version>`
- `XISOSharp.Gui.exe --self-test <path-to-cli>` → `SELF-TEST: all passed`
