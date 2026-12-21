# Support Policy

## Targets

| Target | Status | Notes |
|---|---|---|
| `net11.0` | **STS** (supported to 14 Nov 2028) | Additional target; C# 15; ships in the release bundles and the `XISOSharp.Cli` tool. |
| `net10.0` | **LTS** (supported to 14 Nov 2028) | Supported compatibility target. |
| `net9.0` | EOL (10 Nov 2026) | Supported compatibility target; no security fixes after EOL. |
| `net8.0` | EOL (10 Nov 2026) | Supported compatibility target; no security fixes after EOL. |

2.0.1 restored the `net8.0`/`net9.0`/`net10.0` assets that 2.0.0 accidentally
dropped; 2.1.0 keeps that matrix and adds STFS-to-ISO conversion, 2.1.1 is a
maintenance release with no target changes, 2.2.0 adds the `XISOSharp.Cli`
dotnet tool package on the same matrix, 2.2.1 is a patch release with
correctness fixes and a dependency refresh, and 2.3.0 is a minor release adding
APIs, CLI flags and behavior fixes on the same target matrix.
`netstandard2.0`/`net6.0` are **not** targets: the library uses
`Span<T>`/`FileStreamOptions`/`SHA3_256` and modern BCL APIs. Consumers on
older frameworks can use the 1.4.x package line.

## Versioning

- **Major**: breaking public-API changes (announced in the release notes).
- **Minor**: additive APIs, new CLI verbs/flags, new package IDs, behavior fixes. Optional
  parameters may be added; package validation against the previous release
  catches accidental removals.
- **Patch**: fixes only, no new public surface.

The package validates against `PackageValidationBaselineVersion` (currently
2.2.1). `XISOSharp/CompatibilitySuppressions.xml` contains reviewed `CP0002`
entries for the source-compatible 2.3.0 optional-parameter/signature
extensions (per-operation `XisoLogOptions` parameters, symlink/name policies and
other additive options that changed CLR signatures); no accidental removals or
renames are suppressed. The `FAC-01` facade removals remain part of the baseline
history. Do not add suppressions without a written reason.

## Platform support

Windows 10 1607+, Linux (glibc) and macOS are supported. Release bundles cover
`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `MacOsX-x64` and
`MacOsX-arm64`; the CLI also builds `win-x86`. The WPF tester is Windows-only.

## Security

See [SECURITY.md](../SECURITY.md) for reporting and [Known
Limitations](known-limitations.md) for the current boundaries. Release artifacts
ship with an SPDX SBOM and build-provenance attestation; code signing is
conditional on repository signing secrets.
