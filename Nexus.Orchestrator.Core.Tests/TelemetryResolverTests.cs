using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class TelemetryResolverTests
{
    [Fact]
    public void Auto_uses_actuator_for_a_spring_health_url()
    {
        var resolved = TelemetryResolver.Resolve(new ServiceDefinition
        {
            Id = "core",
            Ports = { 8081 },
            Health = new HealthDefinition
            {
                Type = HealthCheckType.Http,
                Url = "http://localhost:8081/actuator/health"
            }
        });

        Assert.Equal(TelemetryKind.Actuator, resolved.Kind);
        Assert.Equal("http://localhost:8081", resolved.BaseUrl);
        Assert.Equal("/actuator/prometheus", resolved.MetricsPath);
        Assert.Equal("/actuator/health", resolved.HealthPath);
        Assert.Equal("http://localhost:8081/actuator/prometheus", resolved.MetricsUrl);
    }

    [Fact]
    public void Auto_uses_scrape_for_an_explicit_generic_metrics_path()
    {
        var resolved = TelemetryResolver.Resolve(new ServiceDefinition
        {
            Id = "suite",
            Ports = { 3003 },
            Telemetry = new TelemetryDefinition
            {
                Kind = TelemetryKind.Auto,
                MetricsPath = "/api/metrics"
            }
        });

        Assert.Equal(TelemetryKind.Scrape, resolved.Kind);
        Assert.Equal("http://localhost:3003/api/metrics", resolved.MetricsUrl);
    }

    [Fact]
    public void Auto_uses_actuator_when_the_metrics_path_is_actuator()
    {
        var resolved = TelemetryResolver.Resolve(new ServiceDefinition
        {
            Id = "core",
            Ports = { 8081 },
            Telemetry = new TelemetryDefinition
            {
                MetricsPath = "/actuator/prometheus"
            }
        });

        Assert.Equal(TelemetryKind.Actuator, resolved.Kind);
        Assert.Equal("/actuator/health", resolved.HealthPath);
    }

    [Fact]
    public void Auto_uses_actuator_for_a_java_process_with_a_port()
    {
        var resolved = TelemetryResolver.Resolve(new ServiceDefinition
        {
            Id = "pms",
            Command = "java",
            Ports = { 8083 }
        });

        Assert.Equal(TelemetryKind.Actuator, resolved.Kind);
    }

    [Fact]
    public void Auto_falls_back_to_process_without_a_port_or_base_url()
    {
        var resolved = TelemetryResolver.Resolve(new ServiceDefinition
        {
            Id = "worker",
            Command = "java"
        });

        Assert.Equal(TelemetryKind.Process, resolved.Kind);
        Assert.Null(resolved.MetricsUrl);
    }

    [Fact]
    public void Auto_falls_back_to_process_for_a_node_frontend()
    {
        var resolved = TelemetryResolver.Resolve(new ServiceDefinition
        {
            Id = "suite",
            Command = "npm",
            Ports = { 3003 },
            Health = new HealthDefinition
            {
                Type = HealthCheckType.Http,
                Url = "http://localhost:3003/"
            }
        });

        Assert.Equal(TelemetryKind.Process, resolved.Kind);
    }

    [Fact]
    public void Explicit_actuator_without_a_base_url_falls_back_with_a_hint()
    {
        var resolved = TelemetryResolver.Resolve(new ServiceDefinition
        {
            Id = "core",
            Telemetry = new TelemetryDefinition { Kind = TelemetryKind.Actuator }
        });

        Assert.Equal(TelemetryKind.Process, resolved.Kind);
        Assert.NotNull(resolved.Hint);
    }

    [Fact]
    public void Docker_uses_the_configured_container()
    {
        var resolved = TelemetryResolver.Resolve(new ServiceDefinition
        {
            Id = "jaeger",
            Kind = ServiceKind.Docker,
            Telemetry = new TelemetryDefinition
            {
                Kind = TelemetryKind.Docker,
                DockerContainer = "nexus-jaeger"
            }
        });

        Assert.Equal(TelemetryKind.Docker, resolved.Kind);
        Assert.Equal("nexus-jaeger", resolved.Container);
    }

    [Fact]
    public void Auto_on_a_docker_service_uses_the_container_when_named()
    {
        var resolved = TelemetryResolver.Resolve(new ServiceDefinition
        {
            Id = "jaeger",
            Kind = ServiceKind.Docker,
            Ports = { 16686 },
            Telemetry = new TelemetryDefinition { DockerContainer = "nexus-jaeger" }
        });

        Assert.Equal(TelemetryKind.Docker, resolved.Kind);
        Assert.Equal("nexus-jaeger", resolved.Container);
    }

    [Fact]
    public void Auto_on_a_docker_service_without_a_container_falls_back_to_process()
    {
        var resolved = TelemetryResolver.Resolve(new ServiceDefinition
        {
            Id = "keycloak",
            Kind = ServiceKind.Docker,
            Ports = { 9090 },
            Health = new HealthDefinition
            {
                Type = HealthCheckType.Http,
                Url = "http://localhost:9090/realms/master"
            }
        });

        Assert.Equal(TelemetryKind.Process, resolved.Kind);
        Assert.Null(resolved.Container);
    }

    [Fact]
    public void Docker_without_a_container_falls_back_with_a_hint()
    {
        var resolved = TelemetryResolver.Resolve(new ServiceDefinition
        {
            Id = "jaeger",
            Kind = ServiceKind.Docker,
            Telemetry = new TelemetryDefinition { Kind = TelemetryKind.Docker }
        });

        Assert.Equal(TelemetryKind.Process, resolved.Kind);
        Assert.NotNull(resolved.Hint);
    }

    [Fact]
    public void Explicit_base_url_wins_over_the_port()
    {
        var resolved = TelemetryResolver.Resolve(new ServiceDefinition
        {
            Id = "core",
            Ports = { 8081 },
            Telemetry = new TelemetryDefinition
            {
                Kind = TelemetryKind.Actuator,
                BaseUrl = "http://127.0.0.1:9090/"
            }
        });

        Assert.Equal("http://127.0.0.1:9090", resolved.BaseUrl);
        Assert.Equal("http://127.0.0.1:9090/actuator/prometheus", resolved.MetricsUrl);
    }
}
