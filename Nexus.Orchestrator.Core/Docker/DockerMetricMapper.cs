using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Docker;

/// <summary>
/// Projects a container stats sample onto the shared <see cref="MetricSnapshot"/> shape, so the
/// UI never knows whether numbers came from the Engine API or the CLI fallback.
/// </summary>
public static class DockerMetricMapper
{
    public static MetricSnapshot Create(
        ServiceDefinition definition,
        DockerStatsSample sample,
        TelemetryContext context)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(context);

        var uptime = context.RunningSince is { } since && sample.SampledAt > since
            ? sample.SampledAt - since
            : (TimeSpan?)null;

        return new MetricSnapshot(
            definition.Id,
            sample.SampledAt,
            TelemetryKind.Docker,
            context.Health,
            Array.Empty<HealthComponent>(),
            sample.CpuPercent,
            sample.MemoryUsageBytes > 0 ? sample.MemoryUsageBytes : null,
            null,
            sample.Pids > 0 ? sample.Pids : null,
            null,
            uptime,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null);
    }
}
