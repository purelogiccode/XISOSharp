namespace XISOSharp.Models;

/// <summary>Encoder family used by a CCI compression level.</summary>
public enum XisoCciEncoder
{
    /// <summary>Level <c>0</c>: sectors are stored raw.</summary>
    Store,

    /// <summary>Levels <c>1..9</c>: fast managed LZ4 block encoder.</summary>
    FastLz4,

    /// <summary>Levels <c>10..12</c>: managed LZ4 high-compression encoder.</summary>
    HighCompressionLz4,
}

/// <summary>Byte-parity expectation against the reference libCCI/Repackinator encoders.</summary>
public enum XisoCciParity
{
    /// <summary>The encoded bytes are expected to match the reference encoder.</summary>
    Exact,

    /// <summary>
    /// Output is spec-valid and decodes identically everywhere, but the encoder's
    /// match choices are independent of liblz4 and can differ byte-for-byte.
    /// </summary>
    BestEffort,
}

/// <summary>
/// Capability/profile description for one CCI compression level. Use
/// <see cref="XisoCci.EncodingProfiles"/> or <see cref="XisoCci.GetEncodingProfile"/>
/// to inspect what a level selects without hard-coding the mapping.
/// </summary>
/// <param name="Level">Compression level <c>0..12</c>.</param>
/// <param name="Encoder">Encoder family selected by the level.</param>
/// <param name="Acceleration">
/// LZ4 acceleration for the fast encoder (<c>10 - level</c>, clamped to
/// <c>1..10</c>); <c>0</c> for store and HC levels.
/// </param>
/// <param name="ReferenceParity">Byte-parity expectation versus libCCI/Repackinator.</param>
/// <param name="Description">Human-readable summary of the level.</param>
public sealed record XisoCciEncodingProfile(
    int Level,
    XisoCciEncoder Encoder,
    int Acceleration,
    XisoCciParity ReferenceParity,
    string Description);
