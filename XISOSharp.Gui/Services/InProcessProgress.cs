using System.Globalization;
using System.Text;
using XISOSharp.Logging;
using XISOSharp.Models;
using ZArchiveSharp.Pipeline;

namespace XISOSharp.Gui.Services;

/// <summary>
/// Serializes messages from the worker thread into the GUI's line sink while
/// ensuring a failing sink can never mask the original operation result.
/// </summary>
internal sealed class InProcessLogSink(Action<string>? onLine)
{
    private readonly Lock _gate = new();

    internal void Line(string? message)
    {
        if (onLine is null || string.IsNullOrEmpty(message))
        {
            return;
        }

        lock (_gate)
        {
            try
            {
                onLine(message);
            }
            catch
            {
                // A UI/log sink failure must not fail the conversion.
            }
        }
    }

    internal void Message(string message)
    {
        if (onLine is null || string.IsNullOrEmpty(message))
        {
            return;
        }

        foreach (string line in message.Split('\n'))
        {
            string trimmed = line.TrimEnd('\r');
            if (trimmed.Length > 0)
            {
                Line(trimmed);
            }
        }
    }

    internal XisoLogOptions ToOptions(bool? mediaEnable = null, bool? removeSystemUpdate = null) => new()
    {
        Sink = new ForwardingLogger(this),
        MediaEnable = mediaEnable,
        RemoveSystemUpdate = removeSystemUpdate,
    };

    private sealed class ForwardingLogger(InProcessLogSink owner) : IXisoLogger
    {
        public void Log(string message) => owner.Message(message);

        public void LogWarning(string message) => owner.Message(message);

        public void LogError(string message) => owner.Message(message);

        public void LogDebug(string message) => owner.Message(message);
    }
}

/// <summary>
/// Bridges the library's <see cref="ProgressInfo"/> channel to an optional
/// typed consumer and the GUI log, throttling byte/sector progress to 10% steps.
/// </summary>
internal sealed class InProcessProgressReporter(IProgress<ProgressInfo>? sink, InProcessLogSink log)
    : IProgress<ProgressInfo>
{
    private long _totalSectors;
    private long _lastBucket = -1;
    private string? _lastPath;

    public void Report(ProgressInfo value)
    {
        try
        {
            sink?.Report(value);
        }
        catch
        {
            // A progress consumer must not break the conversion.
        }

        switch (value.Type)
        {
            case ProgressInfoType.FileCount:
                _totalSectors = value.Count;
                log.Line(FormatProgress($"files: {value.Count}"));
                break;
            case ProgressInfoType.DirCount:
                log.Line(FormatProgress($"dirs: {value.Count}"));
                break;
            case ProgressInfoType.DirAdded:
                log.Line(FormatProgress($"dir {value.Path}"));
                break;
            case ProgressInfoType.FileAdded when value.Path?.StartsWith("/sector/", StringComparison.Ordinal) == true:
                ReportSector(value);
                break;
            case ProgressInfoType.FileAdded:
                log.Line(FormatProgress($"file {value.Path} ({value.Size} bytes)"));
                break;
            case ProgressInfoType.FileProgress:
                ReportBytes(value);
                break;
            case ProgressInfoType.FinishedPacking:
                log.Line(FormatProgress("finished"));
                break;
        }
    }

    private void ReportSector(ProgressInfo value)
    {
        long sector = value.Sector + 1;
        long total = _totalSectors;
        long percent = total > 0 ? Math.Clamp(sector * 100 / total, 0, 100) : 0;
        long bucket = percent / 10 * 10;
        if (bucket != _lastBucket || percent >= 100)
        {
            _lastBucket = bucket;
            log.Line(FormatProgress($"{percent}% ({sector}/{total} sectors)"));
        }
    }

    private void ReportBytes(ProgressInfo value)
    {
        long percent = value.Count > 0 ? Math.Clamp(value.Size * 100 / value.Count, 0, 100) : 0;
        long bucket = percent / 10 * 10;
        bool final = value.Count > 0 && value.Size >= value.Count;
        if (bucket != _lastBucket || final ||
            !string.Equals(_lastPath, value.Path, StringComparison.Ordinal))
        {
            if (!final && bucket == _lastBucket &&
                string.Equals(_lastPath, value.Path, StringComparison.Ordinal))
            {
                return;
            }

            _lastBucket = bucket;
            _lastPath = value.Path;
            StringBuilder text = new();
            text.Append(CultureInfo.InvariantCulture, $"{percent}% ({value.Size}/{value.Count} bytes)");
            if (!string.IsNullOrEmpty(value.Path))
            {
                text.Append(' ').Append(value.Path);
            }

            log.Line(FormatProgress(text.ToString()));
        }
    }

    private static string FormatProgress(string message) => $"[progress] {message}";
}

/// <summary>
/// Bridges ZArchive pack progress to an optional typed consumer and the GUI
/// log, throttling updates to 10% steps.
/// </summary>
internal sealed class InProcessZarProgressReporter(IProgress<ZarProgress>? sink, InProcessLogSink log)
    : IProgress<ZarProgress>
{
    private long _lastBucket = -1;

    public void Report(ZarProgress value)
    {
        try
        {
            sink?.Report(value);
        }
        catch
        {
            // A progress consumer must not break the conversion.
        }

        long percent;
        if (value.BytesTotal > 0)
        {
            percent = Math.Clamp(value.BytesCompleted * 100 / value.BytesTotal, 0, 100);
        }
        else if (value.FilesTotal > 0)
        {
            percent = Math.Clamp(value.FilesCompleted * 100 / value.FilesTotal, 0, 100);
        }
        else
        {
            percent = 100;
        }

        long bucket = percent / 10 * 10;
        if (bucket == _lastBucket && percent < 100)
        {
            return;
        }

        _lastBucket = bucket;
        string file = string.IsNullOrEmpty(value.CurrentFile) ? string.Empty : $" {value.CurrentFile}";
        log.Line($"[progress] {value.Operation}: {percent.ToString(CultureInfo.InvariantCulture)}% " +
                 $"({value.FilesCompleted}/{value.FilesTotal} files, " +
                 $"{value.BytesCompleted}/{value.BytesTotal} bytes){file}");
    }
}
