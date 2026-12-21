using System.Diagnostics.CodeAnalysis;

namespace XISOSharp.Logging;

/// <summary>
/// Per-operation log sink. Messages arrive already formatted and retain the
/// newlines the static <see cref="XISOSharp.Logger"/> call sites emit.
/// Implementations must be thread-safe when used by concurrent operations.
/// </summary>
public interface IXisoLogger
{
    /// <summary>Writes an informational message.</summary>
    /// <param name="message">Formatted message.</param>
    void Log(string message);

    /// <summary>Writes a warning message.</summary>
    /// <param name="message">Formatted message.</param>
    void LogWarning(string message);

    /// <summary>Writes an error message.</summary>
    /// <param name="message">Formatted message.</param>
    void LogError(string message);

    /// <summary>Writes an internal diagnostic message.</summary>
    /// <param name="message">Formatted message.</param>
    void LogDebug(string message);

    /// <summary>Flushes buffered output, when the sink buffers.</summary>
    void Flush()
    {
        // Sinks are not required to buffer.
    }
}

/// <summary>
/// Options for routing one operation's log output to an
/// <see cref="IXisoLogger"/> (or scoped writers) and overriding
/// <see cref="XISOSharp.Logger"/> policy flags without changing process-wide
/// state (LIB-02, FIX-02). Pass directly to an operation's <c>log</c>
/// parameter, through an options object's <c>Log</c> property, or inside
/// <see cref="XisoLogScope.Begin(XisoLogOptions?)"/>.
/// </summary>
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global",
    Justification = "Public options: callers initialize these properties; XisoLogScope reads them.")]
public sealed record XisoLogOptions
{
    /// <summary>Gets the per-operation sink; <c>null</c> keeps static logging.</summary>
    public IXisoLogger? Sink { get; init; }

    /// <summary>
    /// Gets whether static <see cref="XISOSharp.Logger.Out"/> /
    /// <see cref="XISOSharp.Logger.Error"/> writes are suppressed while the
    /// scope is active. Defaults to <c>true</c>, so concurrent operations do not
    /// interleave in the process-wide writers. Suppression only applies when a
    /// <see cref="Sink"/> is supplied; a policy-only scope still writes to the
    /// configured writers.
    /// </summary>
    public bool SuppressStaticOutput { get; init; } = true;

    /// <summary>
    /// Optional per-operation normal output writer overriding
    /// <see cref="XISOSharp.Logger.Out"/> for the scope.
    /// </summary>
    public TextWriter? Out { get; init; }

    /// <summary>
    /// Optional per-operation error output writer overriding
    /// <see cref="XISOSharp.Logger.Error"/> for the scope.
    /// </summary>
    public TextWriter? Error { get; init; }

    /// <summary>
    /// Optional per-operation override for <see cref="XISOSharp.Logger.Quiet"/>.
    /// Suppresses informational output to both scoped sinks and static writers.
    /// </summary>
    public bool? Quiet { get; init; }

    /// <summary>
    /// Optional per-operation override for <see cref="XISOSharp.Logger.RealQuiet"/>.
    /// Suppresses all output, including errors, to scoped sinks and static writers.
    /// </summary>
    public bool? RealQuiet { get; init; }

    /// <summary>Optional per-operation override for <see cref="XISOSharp.Logger.RouteInfoToError"/>.</summary>
    public bool? RouteInfoToError { get; init; }

    /// <summary>Optional initial per-operation override for <see cref="XISOSharp.Logger.Warned"/>.</summary>
    public bool? Warned { get; init; }

    /// <summary>Optional per-operation override for <see cref="XISOSharp.Logger.MediaEnable"/>.</summary>
    public bool? MediaEnable { get; init; }

    /// <summary>Optional per-operation override for <see cref="XISOSharp.Logger.RemoveSystemUpdate"/>.</summary>
    public bool? RemoveSystemUpdate { get; init; }

    /// <summary>Optional per-operation override for <see cref="XISOSharp.Logger.XboxDiscLseek"/>.</summary>
    public long? XboxDiscLseek { get; init; }

    /// <summary>Optional per-operation bridge overriding <see cref="XISOSharp.Logger.ForwardInfo"/>.</summary>
    public Action<string>? ForwardInfo { get; init; }

    /// <summary>Optional per-operation bridge overriding <see cref="XISOSharp.Logger.ForwardError"/>.</summary>
    public Action<string>? ForwardError { get; init; }

    /// <summary>Optional per-operation bridge overriding <see cref="XISOSharp.Logger.ForwardWarning"/>.</summary>
    public Action<string>? ForwardWarning { get; init; }

    /// <summary>Optional per-operation bridge overriding <see cref="XISOSharp.Logger.ForwardDebug"/>.</summary>
    public Action<string>? ForwardDebug { get; init; }

    /// <summary>Gets whether any policy or sink override is configured.</summary>
    internal bool HasOverrides =>
        Sink is not null || Out is not null || Error is not null ||
        Quiet.HasValue || RealQuiet.HasValue || RouteInfoToError.HasValue || Warned.HasValue ||
        MediaEnable.HasValue || RemoveSystemUpdate.HasValue || XboxDiscLseek.HasValue ||
        ForwardInfo is not null || ForwardError is not null ||
        ForwardWarning is not null || ForwardDebug is not null;
}

/// <summary>
/// Ambient per-operation log scope. <see cref="Begin"/> routes every static
/// <see cref="XISOSharp.Logger"/> call made in the current async/thread flow to
/// the supplied sink until the returned scope is disposed. The static writers
/// remain the compatibility path when no scope is active.
/// </summary>
/// <remarks>
/// Scopes use <see cref="AsyncLocal{T}"/>, so two concurrent operations (on
/// separate tasks/threads) can log to separate sinks without sharing state.
/// They nest: an inner scope restores the outer sink on dispose.
/// </remarks>
public static class XisoLogScope
{
    internal sealed class ScopeState(XisoLogOptions options, ScopeState? parent)
    {
        internal IXisoLogger? Sink { get; } = options.Sink;
        internal bool SuppressStaticOutput { get; } =
            options.Sink is not null && options.SuppressStaticOutput;
        internal ScopeState? Parent { get; } = parent;
        internal ScopedCounters Counters { get; } = new();

        internal TextWriter? Out { get; set; } = options.Out;
        internal TextWriter? Error { get; set; } = options.Error;
        internal bool? Quiet { get; set; } = options.Quiet;
        internal bool? RealQuiet { get; set; } = options.RealQuiet;
        internal bool? RouteInfoToError { get; set; } = options.RouteInfoToError;
        internal bool? Warned { get; set; } = options.Warned;
        internal bool? MediaEnable { get; set; } = options.MediaEnable;
        internal bool? RemoveSystemUpdate { get; set; } = options.RemoveSystemUpdate;
        internal long? XboxDiscLseek { get; set; } = options.XboxDiscLseek;
        internal Action<string>? ForwardInfo { get; set; } = options.ForwardInfo;
        internal Action<string>? ForwardError { get; set; } = options.ForwardError;
        internal Action<string>? ForwardWarning { get; set; } = options.ForwardWarning;
        internal Action<string>? ForwardDebug { get; set; } = options.ForwardDebug;
    }

    /// <summary>
    /// Per-scope progress counters. A log scope isolates the process-wide
    /// <see cref="XISOSharp.Logger"/> totals so concurrent operations can each
    /// report their own file/byte counts without sharing state.
    /// </summary>
    internal sealed class ScopedCounters
    {
        private long _totalBytes;
        private int _totalFiles;
        private long _totalBytesAllIsos;
        private int _totalFilesAllIsos;

        internal long TotalBytes
        {
            get => Interlocked.Read(ref _totalBytes);
            set => Interlocked.Exchange(ref _totalBytes, value);
        }

        internal int TotalFiles
        {
            get => Volatile.Read(ref _totalFiles);
            set => Volatile.Write(ref _totalFiles, value);
        }

        internal long TotalBytesAllIsos
        {
            get => Interlocked.Read(ref _totalBytesAllIsos);
            set => Interlocked.Exchange(ref _totalBytesAllIsos, value);
        }

        internal int TotalFilesAllIsos
        {
            get => Volatile.Read(ref _totalFilesAllIsos);
            set => Volatile.Write(ref _totalFilesAllIsos, value);
        }

        internal void RecordFileWritten(long byteCount)
        {
            Interlocked.Increment(ref _totalFiles);
            Interlocked.Add(ref _totalBytes, byteCount);
        }

        internal void RecordIsoFileWritten(long byteCount)
        {
            RecordFileWritten(byteCount);
            Interlocked.Increment(ref _totalFilesAllIsos);
            Interlocked.Add(ref _totalBytesAllIsos, byteCount);
        }
    }

    private sealed class NoopScope : IDisposable
    {
        internal static readonly NoopScope Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class RestoreScope(ScopeState? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            CurrentState.Value = previous;
        }
    }

    private static readonly AsyncLocal<ScopeState?> CurrentState = new();

    /// <summary>Gets the active scope, or <c>null</c> when static logging is in effect.</summary>
    internal static ScopeState? Current => CurrentState.Value;

    /// <summary>
    /// Resolves the nearest enclosing scope that carries a sink. Policy-only
    /// scopes are transparent so nested operations keep routing to the outer
    /// sink (and inherit its static-output suppression) instead of falling
    /// through to the process-wide writers.
    /// </summary>
    internal static ScopeState? ResolveSinkScope(ScopeState? scope)
    {
        for (; scope is not null; scope = scope.Parent)
        {
            if (scope.Sink is not null)
            {
                return scope;
            }
        }

        return null;
    }

    /// <summary>
    /// Starts a logging scope. A <c>null</c> options object or one without any
    /// sink or policy override is a no-op, so callers can pass an optional value
    /// unconditionally.
    /// </summary>
    /// <param name="options">Per-call sink and policy options.</param>
    /// <returns>A disposable that restores the previous scope.</returns>
    public static IDisposable Begin(XisoLogOptions? options)
    {
        if (options is null || !options.HasOverrides)
        {
            return NoopScope.Instance;
        }

        ScopeState? previous = CurrentState.Value;
        CurrentState.Value = new ScopeState(options, previous);
        return new RestoreScope(previous);
    }

    /// <summary>
    /// Starts a logging scope for an operation and disposes it when the
    /// operation completes.
    /// </summary>
    /// <typeparam name="T">Operation result type.</typeparam>
    /// <param name="options">Per-call sink options.</param>
    /// <param name="operation">Operation to run inside the scope.</param>
    /// <returns>The operation result.</returns>
    public static T Run<T>(XisoLogOptions? options, Func<T> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        using IDisposable scope = Begin(options);
        return operation();
    }
}
