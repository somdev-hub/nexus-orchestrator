using System.Text.RegularExpressions;

namespace Nexus.Orchestrator.Core.Telemetry.Tracing;

/// <summary>A piece of a log line; <see cref="TraceId"/> is set when the piece is a trace token.</summary>
public sealed record TraceSegment(string Text, string? TraceId);

/// <summary>
/// Pure tokenizer for trace ids in log lines. Recognizes the Spring log pattern
/// <c>[service,4bf92f3577b34da6a3ce929d0e0e4736,00f067aa0ba902b7]</c> (through the 32-hex id),
/// <c>trace_id=…</c>, <c>traceId: …</c>, and any standalone 32-hex token. No I/O, no browser.
/// </summary>
public static class TraceTokenSplitter
{
    private const string Hex32 = "[0-9a-fA-F]{32}";

    private static readonly Regex TraceIdPattern = new(
        $"(?<![0-9a-fA-F])(?<trace>{Hex32})(?![0-9a-fA-F])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(2));

    /// <summary>Splits into plain-text and trace-id segments, preserving the original text.</summary>
    public static IReadOnlyList<TraceSegment> Split(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<TraceSegment>();
        }

        MatchCollection matches;
        try
        {
            matches = TraceIdPattern.Matches(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return new[] { new TraceSegment(text, null) };
        }

        if (matches.Count == 0)
        {
            return new[] { new TraceSegment(text, null) };
        }

        var segments = new List<TraceSegment>(matches.Count * 2 + 1);
        var index = 0;

        foreach (Match match in matches)
        {
            if (match.Index > index)
            {
                segments.Add(new TraceSegment(text[index..match.Index], null));
            }

            segments.Add(new TraceSegment(match.Value, match.Value));
            index = match.Index + match.Length;
        }

        if (index < text.Length)
        {
            segments.Add(new TraceSegment(text[index..], null));
        }

        return segments;
    }

    /// <summary>First trace id in the line, or <c>null</c> when there is none.</summary>
    public static string? ExtractTraceId(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        try
        {
            var match = TraceIdPattern.Match(text);
            return match.Success ? match.Value : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Builds the Jaeger link for a trace. When the template contains <c>{traceId}</c> it is
    /// substituted; otherwise <c>/trace/{id}</c> is appended (Jaeger's UI route).
    /// </summary>
    public static string? BuildTraceUrl(string? traceUiUrl, string? traceId)
    {
        if (string.IsNullOrWhiteSpace(traceUiUrl) || string.IsNullOrWhiteSpace(traceId))
        {
            return null;
        }

        var baseUrl = traceUiUrl.TrimEnd('/');
        return baseUrl.Contains("{traceId}", StringComparison.OrdinalIgnoreCase)
            ? traceUiUrl.Replace(
                "{traceId}",
                traceId,
                StringComparison.OrdinalIgnoreCase)
            : $"{baseUrl}/trace/{traceId}";
    }
}
