namespace Nexus.Orchestrator.Core.Orchestration;

public enum ServiceStatus
{
    /// <summary>Not running (or never started).</summary>
    Stopped,

    /// <summary>Process launched, waiting for health / startup marker.</summary>
    Starting,

    /// <summary>Process is alive and healthy (or healthy for a docker/endpoint target).</summary>
    Running,

    /// <summary>A stop was requested and the process tree is being terminated.</summary>
    Stopping,

    /// <summary>Process is alive but the health check keeps failing.</summary>
    Unhealthy,

    /// <summary>
    /// A dependency is not ready yet. This is informational, not an error: the service has not
    /// been started because a process or container it depends on is still starting.
    /// </summary>
    WaitingOnDependency,

    /// <summary>Could not start, exited unexpectedly, or hit the crash-loop limit.</summary>
    Failed
}

public sealed record ServiceSnapshot(
    string ServiceId,
    ServiceStatus Status,
    int? ProcessId,
    int? PortOwnerProcessId,
    bool IsExternallyManaged,
    bool IsHealthy,
    string? HealthMessage,
    string? LastError,
    DateTimeOffset? StartedAt,
    int RestartAttempts,
    int? ProcessTreeCount,
    string? WaitingOnServiceId = null)
{
    public bool IsActivelyRunning =>
        Status is ServiceStatus.Running or ServiceStatus.Starting or ServiceStatus.Unhealthy;

    /// <summary>
    /// True when the process was already running outside the orchestrator and is being observed
    /// rather than owned. An adopted process cannot expose its stdout/stderr to this app.
    /// </summary>
    public bool IsAdoptedExternal => IsExternallyManaged;

    /// <summary>
    /// PID of the actual process listening on the first configured port, when known. For
    /// `mvn spring-boot:run` and `npm run dev` this is the server process, not the launcher.
    /// </summary>
    public int? ServerProcessId => PortOwnerProcessId ?? ProcessId;
}
