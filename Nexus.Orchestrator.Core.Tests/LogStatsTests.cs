using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class LogStatsTests
{
    [Fact]
    public void Counts_errors_and_warnings_including_ansi_prefixed_lines()
    {
        var counter = new LogStatsCounter();
        var now = DateTimeOffset.UtcNow;

        counter.Observe("\u001b[31mERROR\u001b[0m boom", now);
        counter.Observe("2026-01-01 WARN low disk", now);
        counter.Observe("Exception in thread main", now);
        counter.Observe("a normal line", now);

        var snapshot = counter.Snapshot(now);

        Assert.Equal(2, snapshot.ErrorsLastMinute);
        Assert.Equal(1, snapshot.WarningsLastMinute);
        Assert.Equal(4, snapshot.TotalLines);
        Assert.NotNull(snapshot.LastErrorText);
        Assert.DoesNotContain('\u001b', snapshot.LastErrorText);
        Assert.Equal(now, snapshot.LastErrorAt);
    }

    [Fact]
    public void Parsed_severity_counts_errors_without_the_word_error()
    {
        var counter = new LogStatsCounter();
        var now = DateTimeOffset.UtcNow;
        var line = new LogLine("iam", now, LogStream.StandardOutput, "payment declined")
        {
            Severity = LogSeverity.Error
        };

        counter.Observe(line);

        var snapshot = counter.Snapshot(now);
        Assert.Equal(1, snapshot.ErrorsLastMinute);
        Assert.Equal(0, snapshot.WarningsLastMinute);
        Assert.Equal(1, snapshot.TotalLines);
        Assert.Equal("payment declined", snapshot.LastErrorText);
    }

    [Fact]
    public void Drops_buckets_outside_the_window()
    {
        var counter = new LogStatsCounter();
        var now = DateTimeOffset.UtcNow;

        counter.Observe("ERROR old", now);
        counter.Observe("WARN old", now);

        var later = counter.Snapshot(now.AddSeconds(61));

        Assert.Equal(0, later.ErrorsLastMinute);
        Assert.Equal(0, later.WarningsLastMinute);
        Assert.Equal(2, later.TotalLines);
    }

    [Fact]
    public void Reset_clears_counts()
    {
        var counter = new LogStatsCounter();
        var now = DateTimeOffset.UtcNow;

        counter.Observe("ERROR boom", now);
        counter.Reset();

        var snapshot = counter.Snapshot(now);

        Assert.Equal(0, snapshot.ErrorsLastMinute);
        Assert.Equal(0, snapshot.TotalLines);
        Assert.Null(snapshot.LastErrorText);
    }

    [Fact]
    public void Last_error_text_is_truncated()
    {
        var counter = new LogStatsCounter();
        var now = DateTimeOffset.UtcNow;

        counter.Observe("ERROR " + new string('x', 1000), now);

        var snapshot = counter.Snapshot(now);

        Assert.NotNull(snapshot.LastErrorText);
        Assert.Equal(300, snapshot.LastErrorText!.Length);
    }
}
