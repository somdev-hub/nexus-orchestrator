using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Telemetry;

/// <summary>
/// Collects one snapshot for one service. Implementations must never throw for a service that is
/// simply unreachable; they return <c>null</c> (or a snapshot with <c>LastError</c>) instead.
/// </summary>
public interface ITelemetryAdapter
{
    TelemetryKind Kind { get; }

    Task<MetricSnapshot?> CollectAsync(
        ServiceDefinition definition,
        TelemetryContext context,
        CancellationToken cancellationToken);
}
