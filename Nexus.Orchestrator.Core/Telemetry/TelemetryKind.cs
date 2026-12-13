namespace Nexus.Orchestrator.Core.Telemetry;

/// <summary>
/// How a service's metrics are collected.
/// </summary>
/// <remarks>
/// <see cref="Scrape"/> means "the service exposes metrics in the Prometheus text exposition
/// format". It is deliberately not called Prometheus: no Prometheus server is involved, the
/// orchestrator just parses the locally exposed text.
/// </remarks>
public enum TelemetryKind
{
    /// <summary>Probe once, cache the resolution, fall back to <see cref="Process"/>.</summary>
    Auto,

    /// <summary>OS/process metrics plus log statistics. Works for every service.</summary>
    Process,

    /// <summary>Spring Boot actuator: health JSON + metrics text.</summary>
    Actuator,

    /// <summary>Any endpoint that exposes metrics text (for example Next.js).</summary>
    Scrape,

    /// <summary>Metrics from <c>docker stats</c>.</summary>
    Docker,

    /// <summary>Telemetry disabled for this service.</summary>
    None
}
