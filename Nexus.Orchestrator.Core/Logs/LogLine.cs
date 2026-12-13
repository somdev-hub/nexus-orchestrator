using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Logs;

public sealed record LogLine(
    string ServiceId,
    DateTimeOffset Timestamp,
    LogStream Stream,
    string Text)
{
    /// <summary>
    /// Severity parsed from the line text (Phase 3 parser). Until then it stays
    /// <see cref="LogSeverity.Unknown"/> and <see cref="EffectiveSeverity"/> infers one.
    /// </summary>
    public LogSeverity Severity { get; init; } = LogSeverity.Unknown;

    /// <summary>Trace id extracted from the line, or <c>null</c> when it has none.</summary>
    public string? TraceId { get; init; }

    /// <summary>
    /// Stack-trace / continuation lines that belong to this entry. Collapsed by default
    /// in the log surface.
    /// </summary>
    public IReadOnlyList<string>? Continuation { get; init; }

    /// <summary>
    /// Original line text when the parser rewrote <see cref="Text"/> (structured JSON is
    /// flattened to its message). Kept for file export and copy fidelity.
    /// </summary>
    public string? RawText { get; init; }

    /// <summary>
    /// Severity usable for filtering: the parsed value when present, otherwise a cheap
    /// text heuristic that preserves the previous stderr-is-an-error behaviour.
    /// </summary>
    public LogSeverity EffectiveSeverity =>
        Severity != LogSeverity.Unknown ? Severity : InferSeverity();

    public bool IsError =>
        Stream == LogStream.StandardError ||
        Text.Contains("ERROR", StringComparison.Ordinal) ||
        Text.Contains("Exception", StringComparison.Ordinal);

    public bool IsWarning =>
        EffectiveSeverity == LogSeverity.Warning;

    private LogSeverity InferSeverity()
    {
        if (Text.Contains("ERROR", StringComparison.Ordinal) ||
            Text.Contains("FATAL", StringComparison.Ordinal) ||
            Text.Contains("Exception", StringComparison.Ordinal))
        {
            return LogSeverity.Error;
        }

        if (Text.Contains("WARN", StringComparison.Ordinal))
        {
            return LogSeverity.Warning;
        }

        // stderr is not necessarily an error (many CLIs print progress there), but it is
        // worth keeping out of "info only" views.
        return Stream == LogStream.StandardError ? LogSeverity.Warning : LogSeverity.Information;
    }
}
