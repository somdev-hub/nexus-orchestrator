using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Telemetry;

/// <summary>Effective telemetry endpoint for one service, after applying <c>auto</c>.</summary>
public sealed record ResolvedTelemetry(
    TelemetryKind Kind,
    string? BaseUrl,
    string? MetricsPath,
    string? HealthPath,
    string? Container,
    string? Hint)
{
    public string? MetricsUrl => Join(BaseUrl, MetricsPath);

    public string? HealthUrl => Join(BaseUrl, HealthPath);

    private static string? Join(string? baseUrl, string? path)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return $"{baseUrl.TrimEnd('/')}/{path.TrimStart('/')}";
    }
}

/// <summary>
/// Turns the optional <c>telemetry</c> node plus the service definition into a concrete endpoint.
/// <c>auto</c> prefers actuator for Spring services, scrape when a metrics path was configured,
/// and always falls back to Tier 0 (process + log statistics) so a service always shows numbers.
/// </summary>
public static class TelemetryResolver
{
    public static ResolvedTelemetry Resolve(ServiceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var telemetry = definition.Telemetry ?? TelemetryDefinition.Default;
        var baseUrl = ResolveBaseUrl(definition, telemetry);
        var healthPath = telemetry.HealthPath;
        var metricsPath = telemetry.MetricsPath;

        var kind = telemetry.Kind;

        if (kind == TelemetryKind.Auto && definition.Kind == ServiceKind.Docker)
        {
            // A Docker service's process is the short-lived docker client, so stats must come
            // from the container. Without a name, process metrics are the only honest answer.
            kind = string.IsNullOrWhiteSpace(telemetry.DockerContainer)
                ? TelemetryKind.Process
                : TelemetryKind.Docker;
        }

        if (kind == TelemetryKind.Auto)
        {
            kind = ResolveAuto(definition, baseUrl, metricsPath, healthPath);
        }

        if (kind == TelemetryKind.Docker)
        {
            return string.IsNullOrWhiteSpace(telemetry.DockerContainer)
                ? new ResolvedTelemetry(
                    TelemetryKind.Process, baseUrl, null, null, null,
                    "telemetry.dockerContainer is not set; using process metrics.")
                : new ResolvedTelemetry(
                    TelemetryKind.Docker, null, null, null, telemetry.DockerContainer, null);
        }

        if (kind is TelemetryKind.Actuator or TelemetryKind.Scrape)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return new ResolvedTelemetry(
                    TelemetryKind.Process, null, null, null, null,
                    "No port or baseUrl is configured, so only process metrics are available.");
            }

            if (kind == TelemetryKind.Actuator)
            {
                metricsPath ??= "/actuator/prometheus";
                healthPath ??= "/actuator/health";
            }
            else
            {
                metricsPath ??= "/metrics";
            }
        }

        return new ResolvedTelemetry(kind, baseUrl, metricsPath, healthPath, null, null);
    }

    private static TelemetryKind ResolveAuto(
        ServiceDefinition definition,
        string? baseUrl,
        string? metricsPath,
        string? healthPath)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return TelemetryKind.Process;
        }

        if (!string.IsNullOrWhiteSpace(healthPath))
        {
            return TelemetryKind.Actuator;
        }

        if (!string.IsNullOrWhiteSpace(metricsPath))
        {
            return metricsPath.Contains("actuator", StringComparison.OrdinalIgnoreCase)
                ? TelemetryKind.Actuator
                : TelemetryKind.Scrape;
        }

        if (LooksLikeSpringBoot(definition))
        {
            return TelemetryKind.Actuator;
        }

        return TelemetryKind.Process;
    }

    private static bool LooksLikeSpringBoot(ServiceDefinition definition)
    {
        var healthUrl = definition.Health?.Url;
        if (!string.IsNullOrWhiteSpace(healthUrl) &&
            healthUrl.Contains("/actuator", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(definition.RunMode, "spring-boot-run", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(definition.RunMode, "jar", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var command = definition.Command;
        if (!string.IsNullOrWhiteSpace(command) &&
            command.Contains("java", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return definition.Args.Any(argument =>
            argument.Contains("spring-boot", StringComparison.OrdinalIgnoreCase));
    }

    private static string? ResolveBaseUrl(
        ServiceDefinition definition,
        TelemetryDefinition telemetry)
    {
        if (!string.IsNullOrWhiteSpace(telemetry.BaseUrl))
        {
            return telemetry.BaseUrl.TrimEnd('/');
        }

        if (Uri.TryCreate(definition.Health?.Url, UriKind.Absolute, out var healthUri) &&
            healthUri.Scheme is "http" or "https")
        {
            return $"{healthUri.Scheme}://{healthUri.Authority}";
        }

        if (definition.Ports.Count > 0 && definition.Ports[0] is >= 1 and <= 65535)
        {
            return $"http://localhost:{definition.Ports[0]}";
        }

        if (Uri.TryCreate(definition.OpenUrl, UriKind.Absolute, out var openUri) &&
            openUri.Scheme is "http" or "https")
        {
            return $"{openUri.Scheme}://{openUri.Authority}";
        }

        return null;
    }
}
