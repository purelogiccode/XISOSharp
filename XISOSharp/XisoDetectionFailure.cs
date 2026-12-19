using System.Diagnostics.CodeAnalysis;

namespace XISOSharp;

/// <summary>Typed reason why <see cref="XisoImageSource.TryDetect(string?, out XisoImageSourceInfo?)"/>
/// could not classify a path.</summary>
public enum XisoDetectionFailure
{
    /// <summary>Detection succeeded.</summary>
    None,

    /// <summary>The supplied path was null or whitespace.</summary>
    EmptyPath,

    /// <summary>The file or directory does not exist.</summary>
    MissingPath,

    /// <summary>The path exists but cannot be read.</summary>
    AccessDenied,

    /// <summary>A container header or footer magic is invalid.</summary>
    InvalidMagic,

    /// <summary>The container variant, version or metadata is not supported.</summary>
    UnsupportedVariant,

    /// <summary>A split image set has no readable parts (or a part is missing).</summary>
    MissingSplitPart,

    /// <summary>A header/footer ended before the minimum required bytes.</summary>
    TruncatedHeader,

    /// <summary>An I/O error occurred while probing the path.</summary>
    IoError,
}

/// <summary>Result of <see cref="XisoImageSource.Detect(string?, FileShare)"/>.</summary>
/// <param name="Success">Whether classification succeeded.</param>
/// <param name="Info">Detected source metadata when successful.</param>
/// <param name="Failure">Typed failure reason when unsuccessful.</param>
/// <param name="Detail">Optional diagnostic detail.</param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public diagnostic payload: consumers and CLI read every field.")]
public sealed record XisoDetectionDiagnostic(
    bool Success,
    XisoImageSourceInfo? Info,
    XisoDetectionFailure Failure,
    string? Detail);


