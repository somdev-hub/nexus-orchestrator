namespace Nexus.Orchestrator.Core.Logs;

/// <summary>
/// Parsed severity of a log line. The numeric order is meaningful: a filter that keeps
/// <see cref="Warning"/> also keeps <see cref="Error"/> and <see cref="Critical"/>.
/// <see cref="Unknown"/> ranks below everything, so "warn and above" hides unparsed lines.
/// </summary>
public enum LogSeverity
{
    Unknown = 0,
    Trace = 1,
    Debug = 2,
    Information = 3,
    Warning = 4,
    Error = 5,
    Critical = 6
}
