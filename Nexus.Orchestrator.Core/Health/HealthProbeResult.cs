using System.Diagnostics;

namespace Nexus.Orchestrator.Core.Health;

public sealed record HealthProbeResult(bool IsHealthy, string Message, TimeSpan Duration)
{
    public static HealthProbeResult Healthy(TimeSpan duration, string message = "Healthy") =>
        new(true, message, duration);

    public static HealthProbeResult Unhealthy(TimeSpan duration, string message) =>
        new(false, message, duration);
}
