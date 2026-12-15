using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class LogLevelTimelineTests
{
    private static LogLine Line(
        string text,
        DateTimeOffset timestamp,
        LogSeverity severity = LogSeverity.Unknown) =>
        new("iam", timestamp, LogStream.StandardOutput, text) { Severity = severity };

    [Fact]
    public void Classifies_parsed_severities_into_series()
    {
        var timeline = new LogLevelTimeline(bucketCount: 4, bucketSeconds: 15);
        var now = DateTimeOffset.UtcNow;

        timeline.Observe(Line("debug line", now, LogSeverity.Debug));
        timeline.Observe(Line("info line", now, LogSeverity.Information));
        timeline.Observe(Line("warn line", now, LogSeverity.Warning));
        timeline.Observe(Line("error line", now, LogSeverity.Error));
        timeline.Observe(Line("fatal line", now, LogSeverity.Critical));

        var snapshot = timeline.Snapshot(now);

        Assert.Equal(1, snapshot.Debug);
        Assert.Equal(1, snapshot.Information);
        Assert.Equal(1, snapshot.Warning);
        Assert.Equal(2, snapshot.Error);
        Assert.Equal(5, snapshot.Total);
        Assert.Equal(5, snapshot.Peak);
    }

    [Fact]
    public void Falls_back_to_text_heuristics_for_unparsed_lines()
    {
        var timeline = new LogLevelTimeline(bucketCount: 4, bucketSeconds: 15);
        var now = DateTimeOffset.UtcNow;

        timeline.Observe(Line("a normal line", now));
        timeline.Observe(Line("ERROR boom", now));

        var snapshot = timeline.Snapshot(now);

        Assert.Equal(1, snapshot.Information);
        Assert.Equal(1, snapshot.Error);
    }

    [Fact]
    public void Window_covers_the_configured_span_oldest_first()
    {
        var timeline = new LogLevelTimeline(bucketCount: 6, bucketSeconds: 10);
        var now = DateTimeOffset.UtcNow;

        var snapshot = timeline.Snapshot(now);

        Assert.Equal(6, snapshot.Buckets.Count);
        Assert.Equal(10, snapshot.BucketSeconds);
        Assert.Equal(60, (snapshot.End - snapshot.Start).TotalSeconds);

        for (var index = 1; index < snapshot.Buckets.Count; index++)
        {
            Assert.True(snapshot.Buckets[index].Start > snapshot.Buckets[index - 1].Start);
        }
    }

    [Fact]
    public void Separate_lines_land_in_separate_buckets()
    {
        var timeline = new LogLevelTimeline(bucketCount: 6, bucketSeconds: 10);
        var now = DateTimeOffset.UtcNow;

        timeline.Observe(Line("first", now, LogSeverity.Information));
        timeline.Observe(Line("second", now.AddSeconds(10), LogSeverity.Warning));

        var snapshot = timeline.Snapshot(now.AddSeconds(10));

        Assert.Equal(1, snapshot.Information);
        Assert.Equal(1, snapshot.Warning);
        Assert.Equal(2, snapshot.Buckets.Count(bucket => bucket.Total > 0));
    }

    [Fact]
    public void Lines_older_than_the_window_are_ignored()
    {
        var timeline = new LogLevelTimeline(bucketCount: 4, bucketSeconds: 15);
        var now = DateTimeOffset.UtcNow;

        timeline.Observe(Line("stale", now.AddMinutes(-30), LogSeverity.Error));

        var snapshot = timeline.Snapshot(now);

        Assert.Equal(0, snapshot.Total);
    }

    [Fact]
    public void Reset_clears_every_bucket()
    {
        var timeline = new LogLevelTimeline(bucketCount: 4, bucketSeconds: 15);
        var now = DateTimeOffset.UtcNow;

        timeline.Observe(Line("ERROR boom", now, LogSeverity.Error));
        timeline.Reset();

        var snapshot = timeline.Snapshot(now);

        Assert.Equal(0, snapshot.Total);
        Assert.All(snapshot.Buckets, bucket => Assert.Equal(0, bucket.Total));
    }

    [Fact]
    public void Empty_snapshot_still_carries_the_time_axis()
    {
        var now = DateTimeOffset.UtcNow;

        var snapshot = LogLevelTimeline.Empty(now, bucketCount: 6, bucketSeconds: 10);

        Assert.Equal(6, snapshot.Buckets.Count);
        Assert.Equal(0, snapshot.Peak);
        Assert.Equal(60, (snapshot.End - snapshot.Start).TotalSeconds);
    }

    [Fact]
    public void Log_store_returns_a_histogram_per_service()
    {
        var store = new LogStore(perServiceCapacity: 100);
        var now = DateTimeOffset.UtcNow;

        store.Append(Line("ERROR boom", now, LogSeverity.Error));

        var known = store.GetLevelTimeline("iam", now);
        var unknown = store.GetLevelTimeline("cms", now);

        Assert.Equal(1, known.Error);
        Assert.Equal(0, unknown.Total);
        Assert.NotEmpty(unknown.Buckets);

        store.Clear("iam");
        Assert.Equal(0, store.GetLevelTimeline("iam", now).Total);
    }

    [Fact]
    public void Log_store_buckets_by_arrival_so_skewed_container_clocks_still_count()
    {
        var store = new LogStore(perServiceCapacity: 100);
        var now = DateTimeOffset.UtcNow;

        // A container whose clock is a day behind must still show up as live output.
        store.Append(Line("WARNING stale clock", now.AddDays(-1), LogSeverity.Warning));

        var snapshot = store.GetLevelTimeline("iam", now);

        Assert.Equal(1, snapshot.Warning);
        Assert.Equal(1, snapshot.Total);
    }
}
