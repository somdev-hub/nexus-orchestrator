namespace Nexus.Orchestrator.Core.Domain;

/// <summary>
/// Lifecycle phase of a service as the rail, banner and status bar present it. This is the
/// UI-facing model; the engine keeps reporting <c>ServiceSnapshot</c> and
/// <see cref="ServiceStateMapper"/> translates it.
/// </summary>
public enum ServicePhase
{
    Stopped,

    /// <summary>Created/starting while a dependency is not healthy yet.</summary>
    WaitingOnDependency,

    Starting,

    Running,

    Stopping,

    /// <summary>Exited on its own (clean exit or crash); the code is in <see cref="ServiceState.ExitCode"/>.</summary>
    Exited,

    /// <summary>Could not start, or hit the crash-loop limit.</summary>
    Failed
}

public enum HealthState
{
    Unknown,
    Starting,
    Healthy,
    Unhealthy
}

/// <summary>
/// Normalized, display-oriented service state. Status is never carried by color alone:
/// <see cref="ShortLabel"/> always has text to show next to the status dot.
/// </summary>
public sealed record ServiceState(
    string ServiceId,
    ServicePhase Phase,
    HealthState Health = HealthState.Unknown,
    int? ExitCode = null,
    string? WaitingOnServiceId = null,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? ExitedAt = null,
    string? Message = null)
{
    public bool IsActive =>
        Phase is ServicePhase.Starting or ServicePhase.Running or ServicePhase.Stopping;

    public bool NeedsAttention =>
        Phase is ServicePhase.Failed or ServicePhase.Exited || Health == HealthState.Unhealthy;

    public bool IsBlocked => Phase == ServicePhase.WaitingOnDependency;

    /// <summary>
    /// Compact second-line text: "running", "waiting on iam", "exit 1", "unhealthy".
    /// </summary>
    public string ShortLabel => Phase switch
    {
        ServicePhase.WaitingOnDependency =>
            $"waiting on {WaitingOnServiceId ?? "a dependency"}",
        ServicePhase.Exited => ExitCode is int exited ? $"exit {exited}" : "exited",
        ServicePhase.Failed => ExitCode is int failed ? $"exit {failed}" : "failed",
        ServicePhase.Starting => "starting",
        ServicePhase.Stopping => "stopping",
        ServicePhase.Running => Health switch
        {
            HealthState.Unhealthy => "unhealthy",
            HealthState.Starting => "starting",
            _ => "running"
        },
        _ => "stopped"
    };
}
