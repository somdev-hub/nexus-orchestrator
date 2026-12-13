using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Tests;

/// <summary>
/// Parser cases use samples copied from the machine's real logs
/// (<c>%LOCALAPPDATA%\NexusOrchestrator\logs</c>): Spring Boot console output from
/// <c>nexusbuddy</c>, Maven output from <c>iam</c>, and Next.js output from <c>nexus-suite</c>.
/// </summary>
public sealed class LogParserTests
{
    private readonly LogParser _parser = new();
    private readonly LogGrouper _grouper = new();

    [Fact]
    public void Spring_boot_console_line_gets_level_and_trace_id()
    {
        const string sample =
            "\u001b[2m2026-12-13T02:00:48.361+05:30\u001b[0;39m \u001b[33m WARN " +
            "[NexusBuddy,cf4dc0288ba971e035045c99bac26eb5,bc18fb0e8da441a2]\u001b[0;39m " +
            "\u001b[35m30224\u001b[0;39m \u001b[2m--- [NexusBuddy] [task-1] ---\u001b[0;39m";

        var parsed = _parser.Parse(Raw(sample));

        Assert.Equal(LogSeverity.Warning, parsed.Severity);
        Assert.Equal("cf4dc0288ba971e035045c99bac26eb5", parsed.TraceId);
        Assert.Null(parsed.RawText);
    }

    [Fact]
    public void Maven_info_warning_and_error_prefixes_are_parsed()
    {
        Assert.Equal(
            LogSeverity.Information,
            _parser.Parse(Raw("\u001b[1;34mINFO\u001b[m] \u001b[1mBuilding iam\u001b[m")).Severity);
        Assert.Equal(
            LogSeverity.Warning,
            _parser.Parse(Raw("\u001b[1;33m[WARNING]\u001b[m] deprecated goal")).Severity);
        Assert.Equal(
            LogSeverity.Error,
            _parser.Parse(Raw("\u001b[1;31m[ERROR]\u001b[m] BUILD FAILURE")).Severity);
    }

    [Fact]
    public void Jvm_warnings_on_stderr_are_not_errors()
    {
        var parsed = _parser.Parse(Raw(
            "WARNING: A restricted method in java.lang.System has been called",
            LogStream.StandardError));

        Assert.Equal(LogSeverity.Warning, parsed.Severity);
    }

    [Fact]
    public void Nextjs_output_is_classified()
    {
        // Emoji-prefixed Next.js banners have no severity keyword.
        Assert.Equal(LogSeverity.Unknown, _parser.Parse(Raw("\u25b2 Next.js 16.4.5 (Turbopack)")).Severity);
        Assert.Equal(LogSeverity.Unknown, _parser.Parse(Raw("\u2713 Ready in 1185ms")).Severity);
        Assert.Equal(LogSeverity.Error, _parser.Parse(Raw("\u2a2f Module not found: Can't resolve './x'")).Severity);
        Assert.Equal(LogSeverity.Error, _parser.Parse(Raw("Failed to compile.")).Severity);
    }

    [Fact]
    public void Plain_unstructured_stderr_stays_unknown_for_the_fallback()
    {
        var parsed = _parser.Parse(Raw("Container keycloak Started", LogStream.StandardError));

        Assert.Equal(LogSeverity.Unknown, parsed.Severity);
        Assert.Equal(LogSeverity.Warning, parsed.EffectiveSeverity);
    }

    [Fact]
    public void Json_line_is_flattened_and_keeps_the_raw_text()
    {
        const string sample =
            "{\"@timestamp\":\"2026-12-13T02:00:48.361+05:30\",\"level\":\"ERROR\"," +
            "\"message\":\"Payment failed\",\"traceId\":\"4bf92f3577b34da6a3ce929d0e0e4736\"," +
            "\"logger\":\"com.nexus.pay\"}";

        var parsed = _parser.Parse(Raw(sample));

        Assert.Equal(LogSeverity.Error, parsed.Severity);
        Assert.Equal("Payment failed", parsed.Text);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", parsed.TraceId);
        Assert.Equal(sample, parsed.RawText);
    }

    [Fact]
    public void Json_numeric_levels_cover_microsoft_and_bunyan_ranges()
    {
        Assert.Equal(
            LogSeverity.Warning,
            _parser.Parse(Raw("{\"level\":3,\"message\":\"disk 91% used\"}")).Severity);
        Assert.Equal(
            LogSeverity.Error,
            _parser.Parse(Raw("{\"level\":50,\"msg\":\"boom\"}")).Severity);
        Assert.Equal(
            LogSeverity.Debug,
            _parser.Parse(Raw("{\"severity\":20,\"msg\":\"tick\"}")).Severity);
    }

    [Fact]
    public void Json_exception_becomes_the_continuation()
    {
        var parsed = _parser.Parse(Raw(
            "{\"level\":\"ERROR\",\"message\":\"order failed\",\"exception\":\"java.lang.IllegalStateException: boom\\n\\tat com.nexus.Order.run(Order.java:12)\"}"));

        Assert.Equal(LogSeverity.Error, parsed.Severity);
        Assert.NotNull(parsed.Continuation);
        Assert.Equal(2, parsed.Continuation!.Count);
        Assert.StartsWith("java.lang.IllegalStateException", parsed.Continuation[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Java_stack_trace_lines_are_grouped_into_their_head()
    {
        var emitted = Feed(
            "java.lang.IllegalStateException: boom",
            "\tat com.nexus.Foo.bar(Foo.java:42)",
            "\tat com.nexus.Baz.qux(Baz.java:7)",
            "Caused by: java.lang.NullPointerException: nope",
            "\tat com.nexus.Foo.bar(Foo.java:40)",
            "\t... 3 more",
            "INFO recovered");

        var head = Assert.Single(emitted);
        Assert.Equal("java.lang.IllegalStateException: boom", head.Text);
        Assert.NotNull(head.Continuation);
        Assert.Equal(5, head.Continuation!.Count);
        Assert.Contains(head.Continuation, line => line.Contains("Caused by", StringComparison.Ordinal));
        Assert.Contains(head.Continuation, line => line.Contains("... 3 more", StringComparison.Ordinal));
    }

    [Fact]
    public void Pretty_printed_json_is_grouped_and_parsed_as_a_block()
    {
        Feed(
            "{",
            "  \"level\": \"INFO\",",
            "  \"message\": \"started\",",
            "  \"traceId\": \"4bf92f3577b34da6a3ce929d0e0e4736\"",
            "}");

        var emitted = Feed("done");

        var entry = Assert.Single(emitted);
        Assert.Equal(LogSeverity.Information, entry.Severity);
        Assert.Equal("started", entry.Text);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", entry.TraceId);
        Assert.NotNull(entry.RawText);
        Assert.StartsWith("{", entry.RawText, StringComparison.Ordinal);
        Assert.NotNull(entry.Continuation);
        Assert.Contains(entry.Continuation!, line => line.Contains("\"message\"", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unbalanced_json_brace_cannot_swallow_normal_lines_forever()
    {
        Feed("{");
        var emitted = Feed("a plain line that is not JSON");
        var entry = Assert.Single(emitted);

        Assert.Equal("{", entry.Text);
    }

    [Fact]
    public void A_continuation_without_an_open_line_is_flushed_as_a_plain_line()
    {
        Feed("\tat com.nexus.Foo.bar(Foo.java:42)");
        var emitted = _grouper.Flush();

        var entry = Assert.Single(emitted);
        Assert.Equal("\tat com.nexus.Foo.bar(Foo.java:42)", entry.Text);
        Assert.Null(entry.Continuation);
    }

    [Fact]
    public void Flush_exposes_the_newest_open_entry()
    {
        var emitted = Feed("just one line");
        Assert.Empty(emitted);

        var flushed = _grouper.Flush();

        var entry = Assert.Single(flushed);
        Assert.Equal("just one line", entry.Text);
    }

    private List<LogLine> Feed(params string[] lines)
    {
        var emitted = new List<LogLine>();
        foreach (var line in lines)
        {
            emitted.AddRange(_grouper.Add(Raw(line)));
        }

        return emitted;
    }

    private static LogLine Raw(string text, LogStream stream = LogStream.StandardOutput) =>
        new("nexusbuddy", DateTimeOffset.UnixEpoch, stream, text);
}
