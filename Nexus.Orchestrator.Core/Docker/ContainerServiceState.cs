using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Docker;

public enum ContainerPhase
{
    /// <summary>Not inspected yet.</summary>
    Unknown,

    /// <summary>The Docker engine cannot be reached; the connection is being retried.</summary>
    Disconnected,

    /// <summary>No container exists for this service yet.</summary>
    NotCreated,

    Starting,
    Running,
    Stopped,

    /// <summary>Exited with a non-zero code.</summary>
    Exited,

    Stopping
}

/// <summary>
/// Container-side state for one service, produced by <see cref="ContainerSupervisor"/>. The engine
/// folds this into its own <c>Runtime</c> so the rest of the app keeps consuming ServiceSnapshot.
/// </summary>
public sealed record ContainerServiceState(
    string ServiceId,
    ContainerPhase Phase,
    bool? Healthy = null,
    string? HealthMessage = null,
    int? ExitCode = null,
    string? LastError = null,
    string? ContainerName = null,
    bool EngineAvailable = true,
    DateTimeOffset? StartedAt = null,
    IReadOnlyList<string>? WaitingOn = null)
{
    public static ContainerServiceState Disconnected(string serviceId, string message) =>
        new(serviceId, ContainerPhase.Disconnected, false, message, EngineAvailable: false);

    public static ContainerServiceState NotCreated(string serviceId) =>
        new(serviceId, ContainerPhase.NotCreated);

    public IReadOnlyList<string> WaitingOnServices => WaitingOn ?? Array.Empty<string>();

    public string? Describe()
    {
        if (WaitingOnServices.Count > 0)
        {
            return $"waiting on {string.Join(", ", WaitingOnServices)}";
        }

        return HealthMessage ?? Phase switch
        {
            ContainerPhase.Disconnected => "Docker engine unavailable — retrying…",
            ContainerPhase.NotCreated => "container not created",
            ContainerPhase.Starting => "starting",
            ContainerPhase.Stopping => "stopping",
            ContainerPhase.Exited => ExitCode is int code ? $"exit {code}" : "exited",
            _ => null
        };
    }
}
