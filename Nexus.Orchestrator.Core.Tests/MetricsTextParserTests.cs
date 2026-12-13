using Nexus.Orchestrator.Core.Telemetry.Metrics;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class MetricsTextParserTests
{
    [Fact]
    public void Parses_comments_labels_escapes_and_timestamps()
    {
        const string text = """
            # HELP jvm_memory_used_bytes Used heap
            # TYPE jvm_memory_used_bytes gauge
            jvm_memory_used_bytes{area="heap",id="G1 Eden Space"} 314572800
            jvm_memory_used_bytes{area="heap",id="G1 Old Gen",note="a\"b\\c"} 104857600 1699999999000
            plain_metric 12.5

            """;

        var set = MetricsTextParser.Parse(text);

        Assert.Equal(3, set.Samples.Count);
        Assert.Equal(314572800d, set.Get("jvm_memory_used_bytes", ("area", "heap"), ("id", "G1 Eden Space")));
        Assert.Equal(419430400d, set.Sum("jvm_memory_used_bytes", ("area", "heap")));

        var oldGen = set.Series("jvm_memory_used_bytes")
            .Single(sample => sample.Labels["id"] == "G1 Old Gen");
        Assert.Equal("a\"b\\c", oldGen.Labels["note"]);
        Assert.Equal(1699999999000, oldGen.Timestamp);
        Assert.Equal(12.5d, set.Get("plain_metric"));
    }

    [Fact]
    public void Handles_nan_and_infinities()
    {
        var set = MetricsTextParser.Parse(
            "a NaN\nb +Inf\nc -Inf\n");

        Assert.True(double.IsNaN(set.Get("a")!.Value));
        Assert.True(double.IsPositiveInfinity(set.Get("b")!.Value));
        Assert.True(double.IsNegativeInfinity(set.Get("c")!.Value));
    }

    [Fact]
    public void Ignores_malformed_lines_without_throwing()
    {
        var set = MetricsTextParser.Parse(
            "this is not metrics\n{broken} 1\nvalid_metric 3\n");

        Assert.Equal(3d, set.Get("valid_metric"));
        Assert.Null(set.Get("this"));
    }

    [Fact]
    public void Computes_a_histogram_quantile_with_linear_interpolation()
    {
        const string text = """
            http_server_requests_seconds_bucket{le="0.01"} 10
            http_server_requests_seconds_bucket{le="0.05"} 50
            http_server_requests_seconds_bucket{le="0.1"} 90
            http_server_requests_seconds_bucket{le="+Inf"} 100
            http_server_requests_seconds_count 100
            """;

        var set = MetricsTextParser.Parse(text);

        var p95 = set.HistogramQuantile("http_server_requests_seconds_bucket", 0.95);

        Assert.NotNull(p95);
        // Rank 95 is in the +Inf bucket, so the best finite answer is the last finite bound.
        Assert.Equal(0.1d, p95!.Value, 3);
    }

    [Fact]
    public void Histogram_quantile_returns_null_for_empty_or_zero_counts()
    {
        var empty = MetricsTextParser.Parse(
            "http_server_requests_seconds_bucket{le=\"+Inf\"} 0\n");

        Assert.Null(empty.HistogramQuantile("http_server_requests_seconds_bucket", 0.95));
        Assert.Null(empty.HistogramQuantile("missing_bucket", 0.5));
    }
}
