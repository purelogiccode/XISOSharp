using System.Diagnostics.CodeAnalysis;

namespace XISOSharp.Models;

/// <summary>
/// One structured in-place repair change (applied, or would-be in dry-run mode).
/// </summary>
/// <param name="Kind">The safe repair category.</param>
/// <param name="Path">Image-internal path the fix targets (<c>/</c> for image-wide fixes).</param>
/// <param name="Message">Human-readable description matching <see cref="RepairResult.Fixed"/>.</param>
/// <param name="Offset">Byte offset patched in the image when applicable.</param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global",
    Justification = "Public repair report payload: consumers and CLI JSON render every field; the library only builds it.")]
public record RepairFix(
    RepairFixKind Kind,
    string Path,
    string Message,
    long? Offset = null);
