namespace Nexus.Orchestrator.Core.Telemetry;

/// <summary>
/// Optional per-service telemetry settings loaded from the <c>telemetry</c> node of services.json.
/// Every field has a sensible default, so the node itself is optional.
/// </summary>
public sealed class TelemetryDefinition
{
    /// <summary>Shared defaults used when a service has no <c>telemetry</c> node.</summary>
    public static TelemetryDefinition Default { get; } = new();

    public TelemetryKind Kind { get; set; } = TelemetryKind.Auto;

    /// <summary>Base URL for HTTP telemetry. Derived from the first port when omitted.</summary>
    public string? BaseUrl { get; set; }

    public string? HealthPath { get; set; }

    public string? MetricsPath { get; set; }

    /// <summary>Polling interval in seconds, clamped to 1-300.</summary>
    public int IntervalSeconds { get; set; } = 5;

    /// <summary>Per-request timeout in seconds, clamped to 1-30.</summary>
    public int TimeoutSeconds { get; set; } = 1;

    /// <summary>Extra HTTP headers, for example a local metrics token.</summary>
    public Dictionary<string, string> Headers { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Container name for <see cref="TelemetryKind.Docker"/>.</summary>
    public string? DockerContainer { get; set; }

    public TimeSpan Interval => TimeSpan.FromSeconds(Math.Clamp(IntervalSeconds, 1, 300));

    public TimeSpan Timeout => TimeSpan.FromSeconds(Math.Clamp(TimeoutSeconds, 1, 30));
}
