using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Telemetry.Adapters;

namespace Nexus.Orchestrator.Core.Telemetry;

/// <summary>
/// Single adapter handed to <see cref="TelemetryPoller"/>. Resolves the effective kind per service
/// and always layers Tier 0 underneath Tier 1 so CPU/RSS/uptime stay visible even when the
/// endpoint only knows about HTTP/JVM numbers.
/// </summary>
public sealed class RoutingTelemetryAdapter : ITelemetryAdapter
{
    private readonly ProcessTelemetryAdapter _process;
    private readonly ActuatorAdapter _actuator = new();
    private readonly ScrapeAdapter _scrape = new();
    private readonly DockerAdapter _docker = new();

    public RoutingTelemetryAdapter(Func<string, LogStatsSnapshot?>? logStats = null)
    {
        _process = new ProcessTelemetryAdapter(logStats);
    }

    public TelemetryKind Kind => TelemetryKind.Auto;

    public async Task<MetricSnapshot?> CollectAsync(
        ServiceDefinition definition,
        TelemetryContext context,
        CancellationToken cancellationToken)
    {
        var resolved = TelemetryResolver.Resolve(definition);

        if (resolved.Kind == TelemetryKind.Docker)
        {
            return await _docker
                .CollectAsync(definition, context, cancellationToken)
                .ConfigureAwait(false);
        }

        var processSnapshot = await _process
            .CollectAsync(definition, context, cancellationToken)
            .ConfigureAwait(false);

        if (processSnapshot is null)
        {
            return null;
        }

        if (resolved.Kind is not (TelemetryKind.Actuator or TelemetryKind.Scrape))
        {
            return resolved.Hint is null
                ? processSnapshot
                : processSnapshot.WithEndpointError(resolved.Hint);
        }

        var endpoint = resolved.Kind == TelemetryKind.Actuator
            ? await _actuator.CollectAsync(definition, context, cancellationToken).ConfigureAwait(false)
            : await _scrape.CollectAsync(definition, context, cancellationToken).ConfigureAwait(false);

        if (endpoint is null)
        {
            var missing = resolved.Kind == TelemetryKind.Actuator
                ? "Actuator did not respond; showing process metrics only."
                : "Metrics endpoint did not respond; showing process metrics only.";

            return processSnapshot.WithEndpointError(missing);
        }

        if (resolved.Hint is { Length: > 0 } hint && string.IsNullOrWhiteSpace(endpoint.LastError))
        {
            endpoint = endpoint with { LastError = hint };
        }

        return processSnapshot.MergeEndpoint(endpoint);
    }
}
