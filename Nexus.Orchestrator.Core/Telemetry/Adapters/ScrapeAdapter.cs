using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Telemetry.Metrics;

namespace Nexus.Orchestrator.Core.Telemetry.Adapters;

/// <summary>
/// Tier 1 for any service that exposes metrics text on an HTTP path (Next.js, custom Node
/// adapters, non-Spring backends). Same parser as actuator, generic metric names, no assumptions.
/// </summary>
public sealed class ScrapeAdapter : ITelemetryAdapter
{
    public TelemetryKind Kind => TelemetryKind.Scrape;

    public async Task<MetricSnapshot?> CollectAsync(
        ServiceDefinition definition,
        TelemetryContext context,
        CancellationToken cancellationToken)
    {
        var resolved = TelemetryResolver.Resolve(definition);
        if (resolved.Kind != TelemetryKind.Scrape || resolved.MetricsUrl is null)
        {
            return null;
        }

        var telemetry = definition.Telemetry ?? TelemetryDefinition.Default;
        var payload = await HttpTelemetryClient
            .GetAsync(resolved.MetricsUrl, telemetry, cancellationToken)
            .ConfigureAwait(false);

        if (payload is null)
        {
            return null;
        }

        if (payload.IsNotFound)
        {
            return MetricSnapshot.Empty(definition.Id, TelemetryKind.Scrape, DateTimeOffset.UtcNow) with
            {
                Health = context.Health,
                LastError = $"No metrics endpoint at {resolved.MetricsUrl}."
            };
        }

        if (!payload.IsSuccess)
        {
            return null;
        }

        var set = MetricsTextParser.Parse(payload.Body);
        var sampledAt = DateTimeOffset.UtcNow;

        var cpu = set.Get("process_cpu_usage") is double usage
            ? usage * 100d
            : (double?)null;

        var workingSet = set.Sum("process_resident_memory_bytes").ToLong();
        var uptime = set.Get("process_uptime_seconds") is double uptimeSeconds
            ? TimeSpan.FromSeconds(Math.Max(0d, uptimeSeconds))
            : (TimeSpan?)null;

        var heapUsed = set.Sum("nodejs_heap_size_used_bytes");
        var heapMax = set.Sum("nodejs_heap_size_total_bytes");

        var eventLoopLag = set.Get("nodejs_eventloop_lag_p99_seconds") ??
                           set.Get("nodejs_eventloop_lag_mean_seconds");

        var requests = UpdateCounter(
            set.Sum("http_requests_total") ?? set.Sum("http_request_duration_seconds_count"),
            context.LastRequestsTotal,
            context.LastRequestsAt,
            sampledAt);
        context.LastRequestsTotal = requests.Total;
        context.LastRequestsAt = requests.At;

        var p95 = set.HistogramQuantile("http_request_duration_seconds_bucket", 0.95);

        return new MetricSnapshot(
            definition.Id,
            sampledAt,
            TelemetryKind.Scrape,
            context.Health,
            Array.Empty<HealthComponent>(),
            cpu,
            workingSet,
            null,
            null,
            null,
            uptime,
            null,
            null,
            requests.Rate,
            p95 is double value ? value * 1000d : null,
            heapUsed,
            heapMax,
            null,
            null,
            null,
            eventLoopLag is double lag ? lag * 1000d : null,
            null,
            null,
            null);
    }

    private static (double? Rate, double? Total, DateTimeOffset At) UpdateCounter(
        double? total,
        double? previousTotal,
        DateTimeOffset? previousAt,
        DateTimeOffset now)
    {
        if (total is not double current)
        {
            return (null, previousTotal, previousAt ?? now);
        }

        double? rate = null;
        if (previousTotal is double previous &&
            previousAt is { } at &&
            current >= previous)
        {
            var elapsed = (now - at).TotalSeconds;
            if (elapsed > 0.001)
            {
                rate = (current - previous) / elapsed;
            }
        }

        return (rate, current, now);
    }
}
