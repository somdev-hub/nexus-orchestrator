namespace Nexus.Orchestrator.Core.Logs;

/// <summary>Point-in-time view of a service's log counters.</summary>
public sealed record LogStatsSnapshot(
    int ErrorsLastMinute,
    int WarningsLastMinute,
    long TotalLines,
    string? LastErrorText,
    DateTimeOffset? LastErrorAt);

/// <summary>
/// O(1) per line, zero UI cost: keeps a rolling 60-second window of error/warning counts in a
/// ring of one-second buckets. Runs on the <see cref="LogHub"/> pump thread only.
/// </summary>
public sealed class LogStatsCounter
{
    private const int WindowSeconds = 60;
    private const int MaxErrorTextLength = 300;

    private readonly Bucket[] _buckets = new Bucket[WindowSeconds];
    private readonly object _sync = new();

    private long _totalLines;
    private string? _lastErrorText;
    private DateTimeOffset? _lastErrorAt;

    public void Observe(string text, DateTimeOffset timestamp)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        Observe(Classify(AnsiStripper.Strip(text)), text, timestamp);
    }

    /// <summary>
    /// Severity-aware overload used by <see cref="LogStore"/>: a parsed level wins, and text
    /// heuristics only run for lines the parser left at <see cref="LogSeverity.Unknown"/>.
    /// </summary>
    public void Observe(LogLine line)
    {
        ArgumentNullException.ThrowIfNull(line);

        var kind = line.Severity switch
        {
            >= LogSeverity.Error => LogLineKind.Error,
            LogSeverity.Warning => LogLineKind.Warning,
            _ => Classify(AnsiStripper.Strip(line.Text))
        };

        Observe(kind, line.Text, line.Timestamp);
    }

    private void Observe(LogLineKind kind, string text, DateTimeOffset timestamp)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var clean = AnsiStripper.Strip(text);

        lock (_sync)
        {
            _totalLines++;

            if (kind == LogLineKind.None)
            {
                return;
            }

            var second = timestamp.ToUnixTimeSeconds();
            var index = (int)(second % WindowSeconds);
            ref var bucket = ref _buckets[index];

            if (!bucket.Used || bucket.Second != second)
            {
                bucket.Used = true;
                bucket.Second = second;
                bucket.Errors = 0;
                bucket.Warnings = 0;
            }

            if (kind == LogLineKind.Error)
            {
                bucket.Errors++;
                _lastErrorText = clean.Length > MaxErrorTextLength
                    ? clean[..MaxErrorTextLength]
                    : clean;
                _lastErrorAt = timestamp;
            }
            else
            {
                bucket.Warnings++;
            }
        }
    }

    public LogStatsSnapshot Snapshot(DateTimeOffset now)
    {
        var threshold = now.ToUnixTimeSeconds() - WindowSeconds;
        var errors = 0;
        var warnings = 0;

        lock (_sync)
        {
            foreach (var bucket in _buckets)
            {
                if (!bucket.Used || bucket.Second <= threshold)
                {
                    continue;
                }

                errors += bucket.Errors;
                warnings += bucket.Warnings;
            }

            return new LogStatsSnapshot(errors, warnings, _totalLines, _lastErrorText, _lastErrorAt);
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            Array.Clear(_buckets);
            _totalLines = 0;
            _lastErrorText = null;
            _lastErrorAt = null;
        }
    }

    private enum LogLineKind
    {
        None,
        Error,
        Warning
    }

    private static LogLineKind Classify(string text)
    {
        if (text.Contains("ERROR", StringComparison.Ordinal) ||
            text.Contains("Exception", StringComparison.Ordinal) ||
            text.Contains("FATAL", StringComparison.Ordinal))
        {
            return LogLineKind.Error;
        }

        if (text.Contains("WARN", StringComparison.Ordinal))
        {
            return LogLineKind.Warning;
        }

        return LogLineKind.None;
    }

    private struct Bucket
    {
        public bool Used;
        public long Second;
        public int Errors;
        public int Warnings;
    }
}
