namespace XISOSharp.Models;

/// <summary>
/// How create/pack/copy-in handles host names that do not fit the Xbox
/// 42-character Latin-1/Windows-1252 name contract. The default
/// (<see cref="Warn"/>) preserves the historical behavior: overlong
/// representable names warn and pack, while names that cannot be stored fail.
/// </summary>
public enum CreateNamePolicy
{
    /// <summary>
    /// Preserve representable names; warn on components over the 42-character
    /// Xbox limit and fail on components outside Latin-1/Windows-1252.
    /// </summary>
    Warn = 0,

    /// <summary>
    /// Rewrite unsupported characters to <c>'_'</c> and truncate overlong
    /// components to the 42-character limit (preserving the extension when
    /// possible). Sanitized names that collide with another entry in the same
    /// directory fail with a collision diagnostic.
    /// </summary>
    Sanitize = 1,

    /// <summary>
    /// Like <see cref="Sanitize"/>, but disambiguates resulting collisions with
    /// <c>~1</c>, <c>~2</c>, ... suffixes before the extension, fitting within
    /// the 42-character limit.
    /// </summary>
    AutoRename = 2,
}
