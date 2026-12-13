using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class LogStoreTests
{
    [Fact]
    public void Merged_view_is_ordered_by_timestamp_and_capped()
    {
        var store = new LogStore(perServiceCapacity: 10);
        var start = DateTimeOffset.UnixEpoch;

        store.Append(Line("iam", start.AddSeconds(1), "iam-1"));
        store.Append(Line("core", start.AddSeconds(2), "core-1"));
        store.Append(Line("iam", start.AddSeconds(3), "iam-2"));
        store.Append(Line("core", start.AddSeconds(4), "core-2"));

        var merged = store.GetMergedSnapshot(maxLines: 3);

        Assert.Equal(new[] { "core-1", "iam-2", "core-2" }, merged.Select(line => line.Text));
    }

    [Fact]
    public void Merged_view_returns_a_single_buffer_untouched()
    {
        var store = new LogStore();
        store.Append(Line("iam", DateTimeOffset.UnixEpoch, "one"));
        store.Append(Line("iam", DateTimeOffset.UnixEpoch.AddSeconds(1), "two"));

        var merged = store.GetMergedSnapshot();

        Assert.Equal(new[] { "one", "two" }, merged.Select(line => line.Text));
    }

    [Fact]
    public void Per_service_buffers_stay_bounded()
    {
        var store = new LogStore(perServiceCapacity: 2);
        for (var index = 0; index < 5; index++)
        {
            store.Append(Line("iam", DateTimeOffset.UnixEpoch.AddSeconds(index), $"line-{index}"));
        }

        var snapshot = store.GetServiceSnapshot("iam");

        Assert.Equal(new[] { "line-3", "line-4" }, snapshot.Select(line => line.Text));
        Assert.Equal(3, store.DroppedCount);
        Assert.Equal(2, store.TotalLineCount);
    }

    [Fact]
    public void Unknown_services_report_empty_snapshots()
    {
        var store = new LogStore();

        Assert.Empty(store.GetServiceSnapshot("missing"));
        Assert.Empty(store.GetMergedSnapshot());
        Assert.Null(store.GetStats("missing"));
    }

    [Fact]
    public void Error_counts_are_kept_per_service()
    {
        var store = new LogStore();
        var now = DateTimeOffset.UtcNow;

        store.Append(Line("iam", now, "ERROR boom"));
        store.Append(Line("core", now, "all good"));

        Assert.Equal(1, store.GetStats("iam")!.ErrorsLastMinute);
        Assert.Equal(0, store.GetStats("core")!.ErrorsLastMinute);
    }

    [Fact]
    public void Clearing_one_service_leaves_the_others_alone()
    {
        var store = new LogStore();
        store.Append(Line("iam", DateTimeOffset.UtcNow, "one"));
        store.Append(Line("core", DateTimeOffset.UtcNow, "two"));

        store.Clear("iam");

        Assert.Empty(store.GetServiceSnapshot("iam"));
        Assert.Single(store.GetServiceSnapshot("core"));
        Assert.Equal(0, store.GetStats("iam")!.TotalLines);
    }

    [Fact]
    public void ClearAll_empties_every_buffer()
    {
        var store = new LogStore();
        store.Append(Line("iam", DateTimeOffset.UtcNow, "one"));
        store.Append(Line("core", DateTimeOffset.UtcNow, "two"));

        store.ClearAll();

        Assert.Equal(0, store.TotalLineCount);
        Assert.All(store.ServiceIds, id => Assert.Empty(store.GetServiceSnapshot(id)));
    }

    [Fact]
    public void Filter_matches_visible_services_case_insensitively()
    {
        var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "iam" };
        var filter = new LogFilterOptions { VisibleServices = visible };

        Assert.True(filter.Matches(Line("IAM", DateTimeOffset.UnixEpoch, "hi")));
        Assert.False(filter.Matches(Line("core", DateTimeOffset.UnixEpoch, "hi")));
        Assert.True(filter.IsActive);
    }

    [Fact]
    public void Filter_honours_the_minimum_severity()
    {
        var filter = new LogFilterOptions { MinimumSeverity = LogSeverity.Warning };

        Assert.False(filter.Matches(Line("iam", DateTimeOffset.UnixEpoch, "all good")));
        Assert.True(filter.Matches(Line("iam", DateTimeOffset.UnixEpoch, "WARN slow")));
        Assert.True(filter.Matches(Line("iam", DateTimeOffset.UnixEpoch, "ERROR boom")));
    }

    [Fact]
    public void Filter_search_is_case_insensitive_and_trimmed()
    {
        var filter = new LogFilterOptions { SearchText = "  timeout " };

        Assert.True(filter.Matches(Line("iam", DateTimeOffset.UnixEpoch, "Read TIMEOUT")));
        Assert.True(filter.Matches(Line("timeout-svc", DateTimeOffset.UnixEpoch, "anything")));
        Assert.False(filter.Matches(Line("iam", DateTimeOffset.UnixEpoch, "all good")));
    }

    [Fact]
    public void An_empty_filter_accepts_everything_and_is_inactive()
    {
        var filter = LogFilterOptions.All;

        Assert.False(filter.IsActive);
        Assert.True(filter.Matches(Line("iam", DateTimeOffset.UnixEpoch, "anything")));
    }

    [Fact]
    public void A_filter_with_only_whitespace_search_is_still_active_but_matches()
    {
        var filter = new LogFilterOptions { SearchText = "   " };

        Assert.False(filter.IsActive);
        Assert.True(filter.Matches(Line("iam", DateTimeOffset.UnixEpoch, "anything")));
    }

    [Fact]
    public void Unparsed_lines_fall_back_to_a_text_heuristic()
    {
        Assert.Equal(LogSeverity.Information, Parse("plain output"));
        Assert.Equal(LogSeverity.Warning, Parse("WARN something"));
        Assert.Equal(LogSeverity.Error, Parse("ERROR something"));
        Assert.Equal(LogSeverity.Error, Parse("java.lang.IllegalStateException: bad"));
        Assert.Equal(
            LogSeverity.Warning,
            new LogLine("iam", DateTimeOffset.UnixEpoch, LogStream.StandardError, "plain").EffectiveSeverity);
    }

    [Fact]
    public void A_parsed_severity_overrides_the_heuristic()
    {
        var line = new LogLine("iam", DateTimeOffset.UnixEpoch, LogStream.StandardError, "plain")
        {
            Severity = LogSeverity.Debug
        };

        Assert.Equal(LogSeverity.Debug, line.EffectiveSeverity);
    }

    private static LogSeverity Parse(string text) =>
        new LogLine("iam", DateTimeOffset.UnixEpoch, LogStream.StandardOutput, text).EffectiveSeverity;

    private static LogLine Line(string serviceId, DateTimeOffset timestamp, string text) =>
        new(serviceId, timestamp, LogStream.StandardOutput, text);
}
