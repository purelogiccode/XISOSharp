using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using XISOSharp.Logging;

namespace XISOSharp;

/// <summary>
/// Centralised logging for the XISO tool. Writes informational messages to
/// <see cref="Out"/> and error messages to <see cref="Error"/>,
/// with optional quiet/silent modes. By default <see cref="Out"/> points to
/// <see cref="Console.Out"/> and <see cref="Error"/> points to
/// <see cref="Console.Error"/>, but both can be redirected for use in
/// non-console applications.
/// </summary>
/// <remarks>
/// Thread safety: the progress counters (<see cref="TotalBytes"/>,
/// <see cref="TotalFiles"/>, <see cref="TotalBytesAllIsos"/>,
/// <see cref="TotalFilesAllIsos"/>) are updated with
/// <see cref="Interlocked"/> and safe to bump from concurrent operations.
/// The sinks (<see cref="Out"/>, <see cref="Error"/>) and the mode flags
/// (<see cref="Quiet"/>, <see cref="RealQuiet"/>, <see cref="Warned"/>,
/// <see cref="RemoveSystemUpdate"/>, <see cref="MediaEnable"/>,
/// <see cref="XboxDiscLseek"/>) are set-at-startup configuration and are not
/// synchronized; configure them before starting work. Per-operation offsets
/// such as the disc lseek travel as explicit method parameters (see
/// <c>XisoWriter.CreateXiso</c>), not through
/// <see cref="XboxDiscLseek"/>, so concurrent rewrites cannot cross-read them.
/// </remarks>
public static class Logger
{
    /// <summary>
    /// The <see cref="TextWriter"/> used for normal output.
    /// Defaults to <see cref="Console.Out"/>. Set to <c>null</c> or
    /// <see cref="TextWriter.Null"/> to discard output.
    /// </summary>
    /// <remarks>
    /// The getter never returns <c>null</c>: assigning <c>null</c> stores
    /// <see cref="TextWriter.Null"/>, so call sites cannot fault.
    /// </remarks>
    [AllowNull]
    public static TextWriter Out
    {
        get
        {
            for (XisoLogScope.ScopeState? scope = XisoLogScope.Current; scope is not null; scope = scope.Parent)
            {
                if (scope.Out is { } writer) return writer;
            }

            return _out;
        }
        set
        {
            TextWriter writer = value ?? TextWriter.Null;
            if (XisoLogScope.Current is { } scope)
                scope.Out = writer;
            else
                _out = writer;
        }
    }

    /// <summary>
    /// The <see cref="TextWriter"/> used for error output.
    /// Defaults to <see cref="Console.Error"/>. Set to <c>null</c> or
    /// <see cref="TextWriter.Null"/> to discard error output.
    /// </summary>
    /// <remarks>See <see cref="Out"/>: the getter never returns <c>null</c>.</remarks>
    [AllowNull]
    public static TextWriter Error
    {
        get
        {
            for (XisoLogScope.ScopeState? scope = XisoLogScope.Current; scope is not null; scope = scope.Parent)
            {
                if (scope.Error is { } writer) return writer;
            }

            return _error;
        }
        set
        {
            TextWriter writer = value ?? TextWriter.Null;
            if (XisoLogScope.Current is { } scope)
                scope.Error = writer;
            else
                _error = writer;
        }
    }

    private static TextWriter _out = Console.Out;
    private static TextWriter _error = Console.Error;

    /// <summary>When <c>true</c>, suppresses all non-error output.</summary>
    public static bool Quiet
    {
        get => ResolveBool(static s => s.Quiet, _quiet);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.Quiet = value;
            else _quiet = value;
        }
    }

    private static bool _quiet;

    /// <summary>
    /// When <c>true</c>, informational output (<see cref="Log"/>/<see cref="LogLine"/>)
    /// is written to <see cref="Error"/> instead of <see cref="Out"/>. The CLI sets
    /// this in <c>--json</c> mode so machine-readable JSON can own stdout while
    /// human progress/status stays on stderr.
    /// </summary>
    public static bool RouteInfoToError
    {
        get => ResolveBool(static s => s.RouteInfoToError, _routeInfoToError);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.RouteInfoToError = value;
            else _routeInfoToError = value;
        }
    }

    private static bool _routeInfoToError;

    /// <summary>The sink informational writes currently use.</summary>
    private static TextWriter InfoWriter => RouteInfoToError ? Error : Out;

    /// <summary>When <c>true</c>, suppresses all output including errors.</summary>
    public static bool RealQuiet
    {
        get => ResolveBool(static s => s.RealQuiet, _realQuiet);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.RealQuiet = value;
            else _realQuiet = value;
        }
    }

    private static bool _realQuiet;

    /// <summary>Set to <c>true</c> when a warning is issued during processing.</summary>
    public static bool Warned
    {
        get => ResolveBool(static s => s.Warned, _warned);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.Warned = value;
            else _warned = value;
        }
    }

    private static bool _warned;

    /// <summary>Cumulative bytes written across the current operation (thread-safe).</summary>
    private static long _totalBytes;

    /// <summary>Cumulative bytes written across the current operation.</summary>
    public static long TotalBytes
    {
        get => XisoLogScope.Current?.Counters.TotalBytes ?? Interlocked.Read(ref _totalBytes);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.Counters.TotalBytes = value;
            else Interlocked.Exchange(ref _totalBytes, value);
        }
    }

    /// <summary>Cumulative files processed in the current operation (thread-safe).</summary>
    private static int _totalFiles;

    /// <summary>Cumulative files processed in the current operation.</summary>
    public static int TotalFiles
    {
        get => XisoLogScope.Current?.Counters.TotalFiles ?? Volatile.Read(ref _totalFiles);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.Counters.TotalFiles = value;
            else Volatile.Write(ref _totalFiles, value);
        }
    }

    /// <summary>Cumulative bytes across all processed ISO images (thread-safe).</summary>
    private static long _totalBytesAllIsos;

    /// <summary>Cumulative bytes across all processed ISO images.</summary>
    public static long TotalBytesAllIsos
    {
        get => XisoLogScope.Current?.Counters.TotalBytesAllIsos ?? Interlocked.Read(ref _totalBytesAllIsos);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.Counters.TotalBytesAllIsos = value;
            else Interlocked.Exchange(ref _totalBytesAllIsos, value);
        }
    }

    /// <summary>Cumulative file count across all processed ISO images (thread-safe).</summary>
    private static int _totalFilesAllIsos;

    /// <summary>Cumulative file count across all processed ISO images.</summary>
    public static int TotalFilesAllIsos
    {
        get => XisoLogScope.Current?.Counters.TotalFilesAllIsos ?? Volatile.Read(ref _totalFilesAllIsos);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.Counters.TotalFilesAllIsos = value;
            else Volatile.Write(ref _totalFilesAllIsos, value);
        }
    }

    /// <summary>
    /// Records one processed file of <paramref name="byteCount"/> bytes in the
    /// current-operation totals. Thread-safe (BUG-LIB-013).
    /// </summary>
    public static void RecordFileWritten(long byteCount)
    {
        if (XisoLogScope.Current is { } scope)
        {
            scope.Counters.RecordFileWritten(byteCount);
            return;
        }

        Interlocked.Increment(ref _totalFiles);
        Interlocked.Add(ref _totalBytes, byteCount);
    }

    /// <summary>
    /// Records one processed file of <paramref name="byteCount"/> bytes in both the
    /// current-operation and the all-images totals. Thread-safe (BUG-LIB-013).
    /// </summary>
    public static void RecordIsoFileWritten(long byteCount)
    {
        if (XisoLogScope.Current is { } scope)
        {
            scope.Counters.RecordIsoFileWritten(byteCount);
            return;
        }

        RecordFileWritten(byteCount);
        Interlocked.Increment(ref _totalFilesAllIsos);
        Interlocked.Add(ref _totalBytesAllIsos, byteCount);
    }

    /// <summary>When <c>true</c>, files in a <c>$SystemUpdate</c> folder are skipped.</summary>
    public static bool RemoveSystemUpdate
    {
        get => ResolveBool(static s => s.RemoveSystemUpdate, _removeSystemUpdate);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.RemoveSystemUpdate = value;
            else _removeSystemUpdate = value;
        }
    }

    private static bool _removeSystemUpdate;

    /// <summary>
    /// When <c>true</c> (the default), <c>.xbe</c> files are automatically patched
    /// for media-enable during creation/rewrite.
    /// </summary>
    public static bool MediaEnable
    {
        get => ResolveBool(static s => s.MediaEnable, _mediaEnable);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.MediaEnable = value;
            else _mediaEnable = value;
        }
    }

    private static bool _mediaEnable = true;

    /// <summary>
    /// Legacy mirror of the disc lseek offset detected during verification.
    /// Kept for compatibility and diagnostics; operational code passes the
    /// offset as an explicit parameter (see <c>XisoWriter.CreateXiso</c>) and
    /// never reads this back, so concurrent rewrites cannot race on it
    /// (BUG-LIB-013). A <see cref="XisoLogScope"/> can isolate this value per
    /// operation; without a scope it is process-wide.
    /// </summary>
    public static long XboxDiscLseek
    {
        get
        {
            for (XisoLogScope.ScopeState? scope = XisoLogScope.Current; scope is not null; scope = scope.Parent)
            {
                if (scope.XboxDiscLseek is { } offset) return offset;
            }

            return _xboxDiscLseek;
        }
        set
        {
            if (XisoLogScope.Current is { } scope) scope.XboxDiscLseek = value;
            else _xboxDiscLseek = value;
        }
    }

    private static long _xboxDiscLseek;

    /// <summary>
    /// Optional Serilog bridge. Host apps (CLI/GUI/Tester) set these in their
    /// logging bootstrap so every <see cref="Log"/>/<see cref="LogErr"/> write is
    /// also routed through Serilog (file sinks + Warning+ bug-report forwarding).
    /// Invocation is best-effort and never throws.
    /// </summary>
    public static Action<string>? ForwardInfo
    {
        get => ResolveForward(static s => s.ForwardInfo, _forwardInfo);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.ForwardInfo = value;
            else _forwardInfo = value;
        }
    }

    private static Action<string>? _forwardInfo;

    /// <summary>
    /// Optional Serilog bridge for error output. See <see cref="ForwardInfo"/>.
    /// </summary>
    public static Action<string>? ForwardError
    {
        get => ResolveForward(static s => s.ForwardError, _forwardError);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.ForwardError = value;
            else _forwardError = value;
        }
    }

    private static Action<string>? _forwardError;

    /// <summary>
    /// Optional Serilog bridge for internal diagnostics (Debug level). Library
    /// catch/fallback paths report here so swallowed errors stay observable in
    /// the host log. Invocation is best-effort and never throws.
    /// </summary>
    public static Action<string>? ForwardDebug
    {
        get => ResolveForward(static s => s.ForwardDebug, _forwardDebug);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.ForwardDebug = value;
            else _forwardDebug = value;
        }
    }

    private static Action<string>? _forwardDebug;

    /// <summary>
    /// Optional Serilog bridge for library warnings. See <see cref="ForwardInfo"/>.
    /// </summary>
    public static Action<string>? ForwardWarning
    {
        get => ResolveForward(static s => s.ForwardWarning, _forwardWarning);
        set
        {
            if (XisoLogScope.Current is { } scope) scope.ForwardWarning = value;
            else _forwardWarning = value;
        }
    }

    private static Action<string>? _forwardWarning;

    private static bool ResolveBool(Func<XisoLogScope.ScopeState, bool?> selector, bool fallback)
    {
        for (XisoLogScope.ScopeState? scope = XisoLogScope.Current; scope is not null; scope = scope.Parent)
        {
            if (selector(scope) is { } value) return value;
        }

        return fallback;
    }

    private static Action<string>? ResolveForward(
        Func<XisoLogScope.ScopeState, Action<string>?> selector, Action<string>? fallback)
    {
        for (XisoLogScope.ScopeState? scope = XisoLogScope.Current; scope is not null; scope = scope.Parent)
        {
            if (selector(scope) is { } value) return value;
        }

        return fallback;
    }

    /// <summary>
    /// Writes a formatted message to <see cref="Out"/> unless <see cref="Quiet"/>
    /// or <see cref="RealQuiet"/> is <c>true</c>.
    /// </summary>
    /// <param name="message">Composite format string.</param>
    /// <param name="args">Format arguments.</param>
    public static void Log(string message, params object?[] args)
    {
        bool quiet = Quiet;
        bool realQuiet = RealQuiet;
        XisoLogScope.ScopeState? sinkScope =
            XisoLogScope.ResolveSinkScope(XisoLogScope.Current);
        if (sinkScope is { Sink: { } sink })
        {
            if (!quiet && !realQuiet)
            {
                WriteScoped(sink.Log, message, args);
            }

            if (sinkScope.SuppressStaticOutput)
            {
                return;
            }
        }

        if (!quiet && !realQuiet)
        {
            // Call sites pass pre-interpolated text (file names, tool output) that may
            // itself contain braces; only run composite formatting when args exist.
            TextWriter writer = InfoWriter;
            if (args.Length == 0)
                writer.Write(message);
            else
                writer.Write(message, args);
        }

        Forward(ForwardInfo, message, args);
    }

    /// <summary>
    /// Writes a line to <see cref="Out"/> unless <see cref="Quiet"/> or
    /// <see cref="RealQuiet"/> is <c>true</c>.
    /// </summary>
    /// <param name="message">The line of text to write (no format arguments).</param>
    public static void LogLine(string message)
    {
        bool quiet = Quiet;
        bool realQuiet = RealQuiet;
        XisoLogScope.ScopeState? sinkScope =
            XisoLogScope.ResolveSinkScope(XisoLogScope.Current);
        if (sinkScope is { Sink: { } sink })
        {
            if (!quiet && !realQuiet)
            {
                WriteScoped(sink.Log, message, Array.Empty<object?>());
            }

            if (sinkScope.SuppressStaticOutput)
            {
                return;
            }
        }

        if (!quiet && !realQuiet) InfoWriter.WriteLine(message);
        Forward(ForwardInfo, message, Array.Empty<object?>());
    }

    /// <summary>
    /// Reports an internal diagnostic message through <see cref="ForwardDebug"/>
    /// without writing to <see cref="Out"/>. Library catch blocks use this so
    /// swallowed errors stay observable in the host log.
    /// </summary>
    /// <param name="message">The diagnostic message.</param>
    public static void LogDebug(string message)
    {
        XisoLogScope.ScopeState? sinkScope =
            XisoLogScope.ResolveSinkScope(XisoLogScope.Current);
        if (sinkScope is { Sink: { } sink })
        {
            WriteScoped(sink.LogDebug, message, Array.Empty<object?>());
            if (sinkScope.SuppressStaticOutput) return;
        }

        Forward(ForwardDebug, message, Array.Empty<object?>());
    }

    /// <summary>
    /// Reports a library warning through <see cref="ForwardWarning"/> without
    /// writing to <see cref="Error"/>. See <see cref="LogDebug"/>.
    /// </summary>
    /// <param name="message">The warning message.</param>
    public static void LogWarn(string message)
    {
        XisoLogScope.ScopeState? sinkScope =
            XisoLogScope.ResolveSinkScope(XisoLogScope.Current);
        if (sinkScope is { Sink: { } sink })
        {
            WriteScoped(sink.LogWarning, message, Array.Empty<object?>());
            if (sinkScope.SuppressStaticOutput) return;
        }

        Forward(ForwardWarning, message, Array.Empty<object?>());
    }

    /// <summary>
    /// Flushes <see cref="Out"/> unless <see cref="Quiet"/> or
    /// <see cref="RealQuiet"/> is <c>true</c>.
    /// </summary>
    public static void Flush()
    {
        XisoLogScope.ScopeState? sinkScope =
            XisoLogScope.ResolveSinkScope(XisoLogScope.Current);
        if (sinkScope is { Sink: { } sink })
        {
            try
            {
                sink.Flush();
            }
            catch
            {
                // Per-call sinks must not break library output.
            }

            if (sinkScope.SuppressStaticOutput) return;
        }

        if (!Quiet && !RealQuiet) InfoWriter.Flush();
    }

    /// <summary>
    /// Writes a formatted error message to <see cref="Error"/>
    /// unless <see cref="RealQuiet"/> is <c>true</c>.
    /// </summary>
    /// <param name="message">Composite format string.</param>
    /// <param name="args">Format arguments.</param>
    public static void LogErr(string message, params object?[] args)
    {
        bool realQuiet = RealQuiet;
        XisoLogScope.ScopeState? sinkScope =
            XisoLogScope.ResolveSinkScope(XisoLogScope.Current);
        if (sinkScope is { Sink: { } sink })
        {
            if (!realQuiet)
            {
                WriteScoped(sink.LogError, message, args);
            }

            if (sinkScope.SuppressStaticOutput) return;
        }

        if (!realQuiet)
        {
            // See Log: never composite-format caller-interpolated text without args.
            if (args.Length == 0)
                Error.Write(message);
            else
                Error.Write(message, args);
        }

        Forward(ForwardError, message, args);
    }

    /// <summary>Formats and writes one message to a per-call sink without throwing.</summary>
    private static void WriteScoped(Action<string> write, string message, object?[] args)
    {
        try
        {
            string text = args.Length == 0
                ? message
                : string.Format(CultureInfo.CurrentCulture, message, args);
            if (!string.IsNullOrEmpty(text))
            {
                write(text);
            }
        }
        catch
        {
            // The per-call sink must never break library output.
        }
    }

    private static void Forward(Action<string>? target, string message, object?[] args)
    {
        if (target is null)
            return;

        try
        {
            string text = args.Length == 0 ? message : string.Format(message, args);
            if (!string.IsNullOrEmpty(text))
                target(text);
        }
        catch
        {
            // The Serilog bridge must never break library output.
        }
    }
}
