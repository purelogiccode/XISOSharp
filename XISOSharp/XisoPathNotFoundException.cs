namespace XISOSharp;

/// <summary>
/// Typed path-miss exception for new adapter APIs. Derives from
/// <see cref="IOException"/>; legacy sector-image APIs keep throwing
/// <see cref="InvalidDataException"/> with the same message and attach typed
/// miss metadata readable through <see cref="XisoPathErrors.IsPathNotFound"/>.
/// </summary>
#pragma warning disable RCS1194 // Implement exception constructors — path-aware overloads are provided
public sealed class XisoPathNotFoundException : IOException
{
    /// <summary>Creates a path-miss exception for the root path.</summary>
    public XisoPathNotFoundException()
        : this("/", "Path not found.", innerException: null)
    {
    }

    /// <summary>Creates an exception for a missing image-internal path.</summary>
    /// <param name="internalPath">Image-internal path that was not found.</param>
    public XisoPathNotFoundException(string internalPath)
        : this(internalPath, $"Path not found: {internalPath}", innerException: null)
    {
    }

    /// <summary>Creates an exception with an explicit message for a missing image-internal path.</summary>
    /// <param name="internalPath">Image-internal path that was not found.</param>
    /// <param name="message">Diagnostic message.</param>
    public XisoPathNotFoundException(string internalPath, string message)
        : this(internalPath, message, innerException: null)
    {
    }

    /// <summary>Creates an exception with an explicit message and inner exception.</summary>
    /// <param name="internalPath">Image-internal path that was not found.</param>
    /// <param name="message">Diagnostic message.</param>
    /// <param name="innerException">Optional inner exception.</param>
    public XisoPathNotFoundException(string internalPath, string message, Exception? innerException)
        : base(message, innerException)
    {
        InternalPath = internalPath;
    }

    /// <summary>Image-internal path that was not found.</summary>
    public string InternalPath { get; }
}
#pragma warning restore RCS1194

/// <summary>
/// Typed helpers for classifying image-internal path misses without matching
/// exception message text.
/// </summary>
public static class XisoPathErrors
{
    /// <summary>Key stored in <see cref="Exception.Data"/> on legacy path-miss exceptions.</summary>
    public const string DataKey = "XisoPathNotFound";

    /// <summary>
    /// Creates an <see cref="InvalidDataException"/> preserving the historical
    /// exception type/message while attaching the missing internal path for
    /// <see cref="IsPathNotFound"/>.
    /// </summary>
    public static InvalidDataException NotFound(string internalPath) =>
        NotFound(internalPath, $"Path not found: {internalPath}");

    /// <summary>
    /// Creates an <see cref="InvalidDataException"/> with an explicit message
    /// and attached missing internal path.
    /// </summary>
    public static InvalidDataException NotFound(string internalPath, string message)
    {
        InvalidDataException exception = new(message);
        exception.Data[DataKey] = internalPath;
        return exception;
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="exception"/> represents a missing
    /// image-internal path, reporting the path through
    /// <paramref name="internalPath"/>. Handles both typed
    /// <see cref="XisoPathNotFoundException"/> and legacy
    /// <see cref="InvalidDataException"/> throws carrying typed metadata.
    /// </summary>
    public static bool IsPathNotFound(Exception? exception, out string? internalPath)
    {
        if (exception is XisoPathNotFoundException typed)
        {
            internalPath = typed.InternalPath;
            return true;
        }

        if (exception is InvalidDataException && exception.Data[DataKey] is string path)
        {
            internalPath = path;
            return true;
        }

        internalPath = null;
        return false;
    }
}
