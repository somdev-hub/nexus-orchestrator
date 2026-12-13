using System.Text;

namespace Nexus.Orchestrator.Core.Logs;

/// <summary>
/// Appends log lines to per-service daily files:
/// {root}/{serviceId}-{yyyyMMdd}.log
/// </summary>
public sealed class LogFileWriter : IDisposable
{
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private readonly string _root;
    private readonly Dictionary<string, WriterEntry> _writers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private bool _disposed;

    public LogFileWriter(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = root;
    }

    public void Write(LogLine line)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var localTimestamp = line.Timestamp.LocalDateTime;
        var date = localTimestamp.Date;

        lock (_gate)
        {
            if (_writers.TryGetValue(line.ServiceId, out var entry) && entry.Date != date)
            {
                // Daily rollover: close yesterday's file and open today's.
                entry.Writer.Dispose();
                _writers.Remove(line.ServiceId);
            }

            if (!_writers.TryGetValue(line.ServiceId, out entry))
            {
                Directory.CreateDirectory(_root);
                var path = Path.Combine(
                    _root,
                    $"{Sanitize(line.ServiceId)}-{date:yyyyMMdd}.log");

                var writer = new StreamWriter(
                    new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                {
                    AutoFlush = false
                };

                entry = new WriterEntry(date, writer);
                _writers[line.ServiceId] = entry;
            }

            entry.Writer.Write(localTimestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"));
            entry.Writer.Write(line.Stream == Processes.LogStream.StandardError ? " [ERR] " : " [OUT] ");
            entry.Writer.WriteLine(line.RawText ?? line.Text);
        }
    }

    public void FlushAll()
    {
        lock (_gate)
        {
            foreach (var entry in _writers.Values)
            {
                entry.Writer.Flush();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        lock (_gate)
        {
            foreach (var entry in _writers.Values)
            {
                try
                {
                    entry.Writer.Dispose();
                }
                catch (IOException)
                {
                    // Best effort on shutdown.
                }
            }

            _writers.Clear();
        }
    }

    public static string Sanitize(string serviceId)
    {
        if (string.IsNullOrEmpty(serviceId))
        {
            return "service";
        }

        var builder = new StringBuilder(serviceId.Length);
        foreach (var c in serviceId)
        {
            builder.Append(Array.IndexOf(InvalidFileNameChars, c) >= 0 ? '_' : c);
        }

        return builder.ToString();
    }

    private sealed record WriterEntry(DateTime Date, StreamWriter Writer);
}
