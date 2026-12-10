namespace Nexus.Orchestrator.Core.Models;

/// <summary>
/// Describes how to verify that a service is actually serving, not merely alive.
/// </summary>
public sealed class HealthDefinition
{
    public HealthCheckType Type { get; set; } = HealthCheckType.None;

    /// <summary>Absolute URL for <see cref="HealthCheckType.Http"/>.</summary>
    public string? Url { get; set; }

    /// <summary>Host for <see cref="HealthCheckType.Tcp"/>.</summary>
    public string? Host { get; set; }

    /// <summary>Port for <see cref="HealthCheckType.Tcp"/>.</summary>
    public int? Port { get; set; }

    /// <summary>Expected HTTP status code. Defaults to 200.</summary>
    public int ExpectStatus { get; set; } = 200;

    /// <summary>Optional substring that must appear in the response body.</summary>
    public string? BodyContains { get; set; }

    public int TimeoutSeconds { get; set; } = 5;
}
