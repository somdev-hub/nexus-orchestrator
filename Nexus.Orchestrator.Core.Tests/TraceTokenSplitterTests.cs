using Nexus.Orchestrator.Core.Telemetry.Tracing;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class TraceTokenSplitterTests
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string SpanId = "00f067aa0ba902b7";

    [Fact]
    public void Extracts_the_trace_id_from_the_spring_log_pattern()
    {
        var text = $"2026-12-13 INFO [core,{TraceId},{SpanId}] Started CoreApplication";

        Assert.Equal(TraceId, TraceTokenSplitter.ExtractTraceId(text));
    }

    [Fact]
    public void Extracts_ids_from_key_value_forms()
    {
        Assert.Equal(TraceId, TraceTokenSplitter.ExtractTraceId($"trace_id={TraceId}"));
        Assert.Equal(TraceId, TraceTokenSplitter.ExtractTraceId($"traceId: {TraceId}"));
        Assert.Equal(TraceId, TraceTokenSplitter.ExtractTraceId($"trace-id={TraceId}"));
    }

    [Fact]
    public void Ignores_short_or_long_hex_runs()
    {
        Assert.Null(TraceTokenSplitter.ExtractTraceId(SpanId));
        Assert.Null(TraceTokenSplitter.ExtractTraceId(TraceId + "ab"));
        Assert.Null(TraceTokenSplitter.ExtractTraceId("no ids here"));
    }

    [Fact]
    public void Split_marks_only_the_trace_tokens()
    {
        var text = $"before {TraceId} after";

        var segments = TraceTokenSplitter.Split(text);

        Assert.Equal(3, segments.Count);
        Assert.Equal("before ", segments[0].Text);
        Assert.Null(segments[0].TraceId);
        Assert.Equal(TraceId, segments[1].Text);
        Assert.Equal(TraceId, segments[1].TraceId);
        Assert.Equal(" after", segments[2].Text);
        Assert.Equal(text, string.Concat(segments.Select(segment => segment.Text)));
    }

    [Fact]
    public void Builds_a_jaeger_url_with_or_without_a_template()
    {
        Assert.Equal(
            $"http://localhost:16686/trace/{TraceId}",
            TraceTokenSplitter.BuildTraceUrl("http://localhost:16686/", TraceId));

        Assert.Equal(
            $"http://localhost:16686/#/trace/{TraceId}",
            TraceTokenSplitter.BuildTraceUrl("http://localhost:16686/#/trace/{traceId}", TraceId));

        Assert.Null(TraceTokenSplitter.BuildTraceUrl(null, TraceId));
        Assert.Null(TraceTokenSplitter.BuildTraceUrl("http://localhost:16686", null));
    }
}
