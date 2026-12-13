using System.Text.Json;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Telemetry.Metrics;

namespace Nexus.Orchestrator.Core.Telemetry.Adapters;

/// <summary>
/// Tier 1 for Spring Boot: reads the metrics text and health JSON exposed by actuator. Returns
/// <c>null</c> when the endpoint is unreachable so the poller can back off, and a snapshot with a
/// hint when the endpoint exists but <c>prometheus</c> is not exposed.
/// </summary>
public sealed class ActuatorAdapter : ITelemetryAdapter
{
    public TelemetryKind Kind => TelemetryKind.Actuator;

    public async Task<MetricSnapshot?> CollectAsync(
        ServiceDefinition definition,
        TelemetryContext context,
        CancellationToken cancellationToken)
    {
        var resolved = TelemetryResolver.Resolve(definition);
        if (resolved.Kind != TelemetryKind.Actuator || resolved.MetricsUrl is null)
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
            return MetricSnapshot.Empty(definition.Id, TelemetryKind.Actuator, DateTimeOffset.UtcNow) with
            {
                Health = context.Health,
                LastError = "Actuator metrics not exposed. Add management.endpoints.web.exposure.include=prometheus."
            };
        }

        if (!payload.IsSuccess)
        {
            return null;
        }

        var set = MetricsTextParser.Parse(payload.Body);
        var sampledAt = DateTimeOffset.UtcNow;

        var cpu = Scale(set.Get("process_cpu_usage"), 100d);
        var workingSet = FirstValue(set, "process_memory_usage", "process_memory_used_bytes")
            .ToLong();
        var threads = set.Get("jvm_threads_live_threads").ToInt();
        var uptime = set.Get("process_uptime_seconds") is double seconds
            ? TimeSpan.FromSeconds(Math.Max(0d, seconds))
            : (TimeSpan?)null;

        var heapUsed = set.Sum("jvm_memory_used_bytes", ("area", "heap"));
        var heapMax = set.Sum("jvm_memory_max_bytes", ("area", "heap"));

        var requests = UpdateRate(
            set.Sum("http_server_requests_seconds_count"),
            context.LastRequestsTotal,
            context.LastRequestsAt,
            sampledAt,
            scale: 1d);
        context.LastRequestsTotal = requests.Total;
        context.LastRequestsAt = requests.At;

        var errors = UpdateRate(
            set.Sum("logback_events_total", ("level", "error")),
            context.LastErrorTotal,
            context.LastErrorTotalAt,
            sampledAt,
            scale: 60d);
        context.LastErrorTotal = errors.Total;
        context.LastErrorTotalAt = errors.At;

        var gcPause = UpdateGc(set.Sum("jvm_gc_pause_seconds_sum"), context, sampledAt);

        var p95 = set.HistogramQuantile("http_server_requests_seconds_bucket", 0.95);
        var dbActive = set.Sum("hikaricp_connections_active").ToInt();
        var dbPending = set.Sum("hikaricp_connections_pending").ToInt();
        var dbMax = set.Sum("hikaricp_connections_max").ToInt();
        var startup = set.Get("application_ready_time_seconds");

        var (health, components) = await ReadHealthAsync(
            resolved.HealthUrl,
            telemetry,
            context.Health,
            cancellationToken).ConfigureAwait(false);

        return new MetricSnapshot(
            definition.Id,
            sampledAt,
            TelemetryKind.Actuator,
            health,
            components,
            cpu,
            workingSet,
            null,
            threads,
            null,
            uptime,
            errors.Rate,
            null,
            requests.Rate,
            p95 is double value ? value * 1000d : null,
            heapUsed,
            heapMax,
            dbActive,
            dbPending,
            dbMax,
            null,
            gcPause,
            startup,
            null);
    }

    private static double? UpdateGc(
        double? totalSeconds,
        TelemetryContext context,
        DateTimeOffset now)
    {
        if (totalSeconds is not double total)
        {
            return null;
        }

        double? result = null;
        if (context.LastGcPauseSeconds is double previous &&
            context.LastGcAt is { } previousAt &&
            total >= previous)
        {
            var elapsed = (now - previousAt).TotalSeconds;
            if (elapsed > 0.001)
            {
                result = (total - previous) / elapsed * 1000d;
            }
        }

        context.LastGcPauseSeconds = total;
        context.LastGcAt = now;
        return result;
    }

    private static (double? Rate, double? Total, DateTimeOffset At) UpdateRate(
        double? total,
        double? previousTotal,
        DateTimeOffset? previousAt,
        DateTimeOffset now,
        double scale)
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
                rate = (current - previous) / elapsed * scale;
            }
        }

        return (rate, current, now);
    }

    private static async Task<(HealthState Health, IReadOnlyList<HealthComponent> Components)> ReadHealthAsync(
        string? healthUrl,
        TelemetryDefinition telemetry,
        HealthState fallback,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(healthUrl))
        {
            return (fallback, Array.Empty<HealthComponent>());
        }

        var payload = await HttpTelemetryClient
            .GetAsync(healthUrl, telemetry, cancellationToken)
            .ConfigureAwait(false);

        if (payload is null || !payload.IsSuccess || string.IsNullOrWhiteSpace(payload.Body))
        {
            return (fallback, Array.Empty<HealthComponent>());
        }

        try
        {
            using var document = JsonDocument.Parse(payload.Body);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return (fallback, Array.Empty<HealthComponent>());
            }

            var status = root.TryGetProperty("status", out var statusElement) &&
                         statusElement.ValueKind == JsonValueKind.String
                ? statusElement.GetString()
                : null;

            var components = new List<HealthComponent>();

            if (root.TryGetProperty("components", out var componentsElement) &&
                componentsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var component in componentsElement.EnumerateObject())
                {
                    if (component.Value.ValueKind == JsonValueKind.Object &&
                        component.Value.TryGetProperty("status", out var componentStatus) &&
                        componentStatus.ValueKind == JsonValueKind.String)
                    {
                        components.Add(new HealthComponent(
                            component.Name,
                            componentStatus.GetString() ?? "UNKNOWN"));
                    }
                }
            }

            return (MapHealth(status, fallback), components);
        }
        catch (JsonException)
        {
            return (fallback, Array.Empty<HealthComponent>());
        }
    }

    private static HealthState MapHealth(string? status, HealthState fallback) => status switch
    {
        null => fallback,
        "UP" => HealthState.Up,
        "DOWN" => HealthState.Down,
        "OUT_OF_SERVICE" or "DEGRADED" => HealthState.Degraded,
        "UNKNOWN" => HealthState.Unknown,
        _ => fallback
    };

    private static double? Scale(double? value, double factor) =>
        value is double number ? number * factor : null;

    private static double? FirstValue(MetricsTextSet set, params string[] names)
    {
        foreach (var name in names)
        {
            if (set.Sum(name) is double value)
            {
                return value;
            }
        }

        return null;
    }
}

internal static class MetricNumberExtensions
{
    public static long? ToLong(this double? value) =>
        value is double number && double.IsFinite(number)
            ? (long)Math.Clamp(number, long.MinValue, long.MaxValue)
            : null;

    public static int? ToInt(this double? value) =>
        value is double number && double.IsFinite(number)
            ? (int)Math.Clamp(number, int.MinValue, int.MaxValue)
            : null;
}
