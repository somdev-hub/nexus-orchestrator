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
    int? ProcessTreeCount)
{
    public bool IsActivelyRunning =>
        Status is ServiceStatus.Running or ServiceStatus.Starting or ServiceStatus.Unhealthy;
}
