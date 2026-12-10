namespace Nexus.Orchestrator.Core.Processes;

public sealed class ProcessExitedEventArgs : EventArgs
{
    public ProcessExitedEventArgs(
        string serviceId,
        int exitCode,
        bool stopRequested,
        DateTimeOffset startedAt,
        DateTimeOffset exitedAt)
    {
        ServiceId = serviceId;
        ExitCode = exitCode;
        StopRequested = stopRequested;
        StartedAt = startedAt;
        ExitedAt = exitedAt;
    }

    public string ServiceId { get; }

    public int ExitCode { get; }

    /// <summary>True when the exit was caused by an explicit Stop/Restart request.</summary>
    public bool StopRequested { get; }

    public DateTimeOffset StartedAt { get; }

    public DateTimeOffset ExitedAt { get; }

    public TimeSpan Duration => ExitedAt - StartedAt;

    public bool IsFailure => !StopRequested && ExitCode != 0;
}
