using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Orchestration;

namespace Nexus.Orchestrator.Core.Domain;

/// <summary>
/// Translates the engine's <see cref="ServiceSnapshot"/> into the display model. Kept free
/// of UI types so it can be unit tested.
/// </summary>
public static class ServiceStateMapper
{
    public static ServiceState FromSnapshot(
        ServiceDefinition definition,
        ServiceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(snapshot);

        var message = snapshot.LastError ?? snapshot.HealthMessage;
        var startedAt = snapshot.StartedAt;

        return snapshot.Status switch
        {
            ServiceStatus.Stopped => new ServiceState(
                definition.Id,
                ServicePhase.Stopped,
                HealthState.Unknown,
                Message: message),

            ServiceStatus.Starting => new ServiceState(
                definition.Id,
                ServicePhase.Starting,
                HealthState.Starting,
                StartedAt: startedAt,
                Message: message),

            ServiceStatus.Running => new ServiceState(
                definition.Id,
                ServicePhase.Running,
                snapshot.IsHealthy ? HealthState.Healthy : HealthState.Unknown,
                StartedAt: startedAt,
                Message: message),

            ServiceStatus.Stopping => new ServiceState(
                definition.Id,
                ServicePhase.Stopping,
                HealthState.Unknown,
                StartedAt: startedAt,
                Message: message),

            ServiceStatus.Unhealthy => new ServiceState(
                definition.Id,
                ServicePhase.Running,
                HealthState.Unhealthy,
                StartedAt: startedAt,
                Message: message),

            ServiceStatus.Failed => new ServiceState(
                definition.Id,
                ServicePhase.Failed,
                HealthState.Unknown,
                StartedAt: startedAt,
                Message: message),

            ServiceStatus.WaitingOnDependency => new ServiceState(
                definition.Id,
                ServicePhase.WaitingOnDependency,
                HealthState.Unknown,
                WaitingOnServiceId: snapshot.WaitingOnServiceId,
                Message: snapshot.HealthMessage ?? $"Waiting on {snapshot.WaitingOnServiceId}."),

            _ => new ServiceState(definition.Id, ServicePhase.Stopped, Message: message)
        };
    }

    /// <summary>
    /// Builds the "waiting on &lt;dep&gt;" state used when a service is created/starting while
    /// a dependency is not healthy. This is informational, not an error.
    /// </summary>
    public static ServiceState WaitingOn(ServiceDefinition definition, string dependencyId)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(dependencyId);

        return new ServiceState(
            definition.Id,
            ServicePhase.WaitingOnDependency,
            HealthState.Unknown,
            WaitingOnServiceId: dependencyId,
            Message: $"{DisplayName(definition)} is waiting for {dependencyId}.");
    }

    /// <summary>Builds an exited/crashed state from a process exit code.</summary>
    public static ServiceState Exited(ServiceDefinition definition, int exitCode, string? message = null)
    {
        ArgumentNullException.ThrowIfNull(definition);

        return new ServiceState(
            definition.Id,
            exitCode == 0 ? ServicePhase.Stopped : ServicePhase.Exited,
            HealthState.Unknown,
            ExitCode: exitCode,
            ExitedAt: DateTimeOffset.UtcNow,
            Message: message);
    }

    private static string DisplayName(ServiceDefinition definition) =>
        string.IsNullOrWhiteSpace(definition.Name) ? definition.Id : definition.Name;
}
