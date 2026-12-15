namespace Nexus.Orchestrator.Core.Logs;

/// <summary>Series of the log-level histogram, in stacking order (bottom to top).</summary>
public enum LogLevelSeries
{
    Debug = 0,
    Information = 1,
    Warning = 2,
    Error = 3
}

/// <summary>Severity-classified line counts for one time bucket of a service's histogram.</summary>
public readonly record struct LogLevelBucket(
    DateTimeOffset Start,
    int Debug,
    int Information,
    int Warning,
    int Error)
{
    public int Total => Debug + Information + Warning + Error;

    public int CountOf(LogLevelSeries series) => series switch
    {
        LogLevelSeries.Debug => Debug,
        LogLevelSeries.Information => Information,
        LogLevelSeries.Warning => Warning,
        _ => Error
    };
}

/// <summary>
/// Immutable view of a service's histogram: fixed-width buckets covering a rolling window,
/// oldest first, plus the totals across the whole window.
/// </summary>
public sealed record LogLevelTimelineSnapshot(
    DateTimeOffset Start,
    int BucketSeconds,
    IReadOnlyList<LogLevelBucket> Buckets,
    int Debug,
    int Information,
    int Warning,
    int Error)
{
    public int Total => Debug + Information + Warning + Error;

    /// <summary>Tallest bucket, i.e. the value the chart's Y axis has to cover.</summary>
    public int Peak => Buckets.Count == 0 ? 0 : Buckets.Max(bucket => bucket.Total);

    public DateTimeOffset End => Start.AddSeconds((double)BucketSeconds * Buckets.Count);

    public int TotalOf(LogLevelSeries series) => series switch
    {
        LogLevelSeries.Debug => Debug,
        LogLevelSeries.Information => Information,
        LogLevelSeries.Warning => Warning,
        _ => Error
    };
}

/// <summary>
/// O(1) per line, zero UI cost: a rolling severity histogram in a ring of fixed-width
/// buckets aligned to wall-clock boundaries. Runs on the <see cref="LogHub"/> pump thread
/// only; readers get immutable snapshots.
/// </summary>
public sealed class LogLevelTimeline
{
    public const int DefaultBucketCount = 60;

    /// <summary>15 seconds × 60 buckets = a 15-minute window, matching the Grafana view.</summary>
    public const int DefaultBucketSeconds = 15;

    private readonly Bucket[] _buckets;
    private readonly object _sync = new();

    public LogLevelTimeline(
        int bucketCount = DefaultBucketCount,
        int bucketSeconds = DefaultBucketSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bucketCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bucketSeconds);

        _buckets = new Bucket[bucketCount];
        BucketSeconds = bucketSeconds;
    }

    public int BucketCount => _buckets.Length;

    public int BucketSeconds { get; }

    public TimeSpan Window => TimeSpan.FromSeconds((double)BucketSeconds * _buckets.Length);

    /// <summary>Counts a line in the bucket for its own timestamp (tests and explicit timestamps).</summary>
    public void Observe(LogLine line)
    {
        ArgumentNullException.ThrowIfNull(line);

        Observe(Classify(line), line.Timestamp);
    }

    /// <summary>
    /// Counts a line in the bucket that contains <paramref name="observedAt"/>. Callers that
    /// ingest live output pass the arrival time: a container's own clock can be hours off, and
    /// the histogram must show when output arrived, not when the service thinks it happened.
    /// </summary>
    public void Observe(LogLine line, DateTimeOffset observedAt)
    {
        ArgumentNullException.ThrowIfNull(line);

        Observe(Classify(line), observedAt);
    }

    public LogLevelTimelineSnapshot Snapshot(DateTimeOffset now)
    {
        var currentBucket = FloorToBucket(now.ToUnixTimeSeconds());
        var startSecond = currentBucket - (long)(_buckets.Length - 1) * BucketSeconds;
        var buckets = new LogLevelBucket[_buckets.Length];

        var debug = 0;
        var information = 0;
        var warning = 0;
        var error = 0;

        lock (_sync)
        {
            for (var offset = 0; offset < _buckets.Length; offset++)
            {
                var bucketStart = startSecond + (long)offset * BucketSeconds;
                ref var slot = ref _buckets[IndexFor(bucketStart)];

                var isCurrent = slot.Used && slot.StartSecond == bucketStart;
                var bucket = new LogLevelBucket(
                    ToLocal(bucketStart),
                    isCurrent ? slot.Debug : 0,
                    isCurrent ? slot.Information : 0,
                    isCurrent ? slot.Warning : 0,
                    isCurrent ? slot.Error : 0);

                buckets[offset] = bucket;
                debug += bucket.Debug;
                information += bucket.Information;
                warning += bucket.Warning;
                error += bucket.Error;
            }
        }

        return new LogLevelTimelineSnapshot(
            ToLocal(startSecond),
            BucketSeconds,
            buckets,
            debug,
            information,
            warning,
            error);
    }

    /// <summary>An all-zero window, so a service with no output still draws a time axis.</summary>
    public static LogLevelTimelineSnapshot Empty(
        DateTimeOffset now,
        int bucketCount = DefaultBucketCount,
        int bucketSeconds = DefaultBucketSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bucketCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bucketSeconds);

        var currentBucket = FloorToBucket(now.ToUnixTimeSeconds(), bucketSeconds);
        var startSecond = currentBucket - (long)(bucketCount - 1) * bucketSeconds;
        var buckets = new LogLevelBucket[bucketCount];

        for (var offset = 0; offset < bucketCount; offset++)
        {
            buckets[offset] = new LogLevelBucket(
                ToLocal(startSecond + (long)offset * bucketSeconds),
                0,
                0,
                0,
                0);
        }

        return new LogLevelTimelineSnapshot(
            ToLocal(startSecond),
            bucketSeconds,
            buckets,
            0,
            0,
            0,
            0);
    }

    public void Reset()
    {
        lock (_sync)
        {
            Array.Clear(_buckets);
        }
    }

    private void Observe(LogLevelSeries series, DateTimeOffset timestamp)
    {
        var bucketStart = FloorToBucket(timestamp.ToUnixTimeSeconds());

        // Backlog older than the window cannot be shown, and must not overwrite a live slot.
        var oldest = FloorToBucket(DateTimeOffset.UtcNow.ToUnixTimeSeconds()) -
                     (long)(_buckets.Length - 1) * BucketSeconds;

        if (bucketStart < oldest)
        {
            return;
        }

        lock (_sync)
        {
            ref var slot = ref _buckets[IndexFor(bucketStart)];

            if (!slot.Used || slot.StartSecond != bucketStart)
            {
                slot.Used = true;
                slot.StartSecond = bucketStart;
                slot.Debug = 0;
                slot.Information = 0;
                slot.Warning = 0;
                slot.Error = 0;
            }

            switch (series)
            {
                case LogLevelSeries.Debug:
                    slot.Debug++;
                    break;
                case LogLevelSeries.Information:
                    slot.Information++;
                    break;
                case LogLevelSeries.Warning:
                    slot.Warning++;
                    break;
                default:
                    slot.Error++;
                    break;
            }
        }
    }

    private long FloorToBucket(long unixSeconds) => FloorToBucket(unixSeconds, BucketSeconds);

    private static long FloorToBucket(long unixSeconds, int bucketSeconds) =>
        unixSeconds - (unixSeconds % bucketSeconds + bucketSeconds) % bucketSeconds;

    private int IndexFor(long bucketStartSecond) =>
        (int)((bucketStartSecond / BucketSeconds % _buckets.Length + _buckets.Length) % _buckets.Length);

    private static DateTimeOffset ToLocal(long unixSeconds) =>
        DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime();

    /// <summary>
    /// Same classification the log surface uses for colouring: a parsed level wins, and the
    /// text heuristics only run for lines the parser left unclassified.
    /// </summary>
    private static LogLevelSeries Classify(LogLine line) => line.EffectiveSeverity switch
    {
        >= LogSeverity.Error => LogLevelSeries.Error,
        LogSeverity.Warning => LogLevelSeries.Warning,
        LogSeverity.Information => LogLevelSeries.Information,
        LogSeverity.Debug => LogLevelSeries.Debug,
        LogSeverity.Trace => LogLevelSeries.Debug,
        _ => LogLevelSeries.Information
    };

    private struct Bucket
    {
        public bool Used;
        public long StartSecond;
        public int Debug;
        public int Information;
        public int Warning;
        public int Error;
    }
}
