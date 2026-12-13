using Nexus.Orchestrator.Core.Docker;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Tests;

/// <summary>
/// Covers the pure parts of the Docker layer: compose config parsing, container resolution and
/// dependency waiting. None of these need a Docker daemon.
/// </summary>
public sealed class DockerComposeTests
{
    private const string ComposeJson = """
        {
          "name": "iam",
          "services": {
            "keycloak-db": {
              "image": "postgres:16-alpine",
              "ports": [
                { "mode": "ingress", "target": 5432, "published": "5433", "protocol": "tcp" }
              ],
              "healthcheck": {
                "test": ["CMD-SHELL", "pg_isready -U keycloak"]
              }
            },
            "keycloak": {
              "image": "keycloak/keycloak:26.5.6",
              "depends_on": {
                "keycloak-db": { "condition": "service_healthy", "required": true }
              },
              "ports": ["9090:8080"],
              "labels": { "com.docker.compose.service": "keycloak" },
              "healthcheck": { "test": ["NONE"] }
            }
          }
        }
        """;

    [Fact]
    public void Parses_services_dependencies_ports_and_healthchecks()
    {
        var project = ComposeConfigParser.Parse("nexus/iam/docker-compose.yml", "iam", ComposeJson);

        Assert.Equal("iam", project.Name);
        Assert.Equal(2, project.Services.Count);

        // Sorted by name.
        Assert.Equal("keycloak", project.Services[0].Name);
        Assert.Equal("keycloak-db", project.Services[1].Name);

        var keycloak = project.Services[0];
        Assert.Equal("keycloak/keycloak:26.5.6", keycloak.Image);
        Assert.Equal(new[] { "keycloak-db" }, keycloak.DependsOn);
        Assert.True(keycloak.WaitsForHealthyDependency);
        Assert.Equal(new[] { 9090 }, keycloak.PublishedPorts);
        Assert.Null(keycloak.HealthCheck); // test: ["NONE"] disables it.
        Assert.Equal("keycloak", keycloak.Labels["com.docker.compose.service"]);

        var database = project.Services[1];
        Assert.Empty(database.DependsOn);
        Assert.False(database.WaitsForHealthyDependency);
        Assert.Equal(new[] { 5433 }, database.PublishedPorts);
        Assert.Equal("CMD-SHELL pg_isready -U keycloak", database.HealthCheck);
    }

    [Fact]
    public void Returns_an_empty_project_when_the_document_is_not_json()
    {
        var project = ComposeConfigParser.Parse("docker-compose.yml", "fallback", "time=... level=warning");

        Assert.Equal("fallback", project.Name);
        Assert.Empty(project.Services);
    }

    [Fact]
    public void Parses_the_jaeger_compose_invocation_from_services_json()
    {
        var definition = new ServiceDefinition
        {
            Id = "jaeger",
            Command = "docker",
            Args = { "compose", "-f", "docker-compose.yml", "up", "-d" },
            WorkingDirectory = "{repoRoot}/nexus-orchestrator",
            ResolvedWorkingDirectory = @"C:\repo\nexus-orchestrator"
        };

        var invocation = ContainerTargetResolver.ParseInvocation(definition, @"C:\repo");

        Assert.NotNull(invocation);
        Assert.True(invocation!.IsCompose);
        Assert.Equal(@"C:\repo\nexus-orchestrator\docker-compose.yml", invocation.ComposeFile);
        Assert.Equal(@"C:\repo\nexus-orchestrator", invocation.WorkingDirectory);
        Assert.Null(invocation.ContainerName);
    }

    [Fact]
    public void Parses_the_redis_docker_run_invocation()
    {
        var definition = new ServiceDefinition
        {
            Id = "redis",
            Command = "docker",
            Args = { "run", "--rm", "--name", "nexus-redis", "-p", "6060:6379", "redis:alpine" },
            ResolvedWorkingDirectory = @"C:\repo"
        };

        var invocation = ContainerTargetResolver.ParseInvocation(definition, @"C:\repo");

        Assert.NotNull(invocation);
        Assert.False(invocation!.IsCompose);
        Assert.Equal("nexus-redis", invocation.ContainerName);
    }

    [Fact]
    public void Resolves_a_container_through_its_compose_service_label()
    {
        var definition = new ServiceDefinition { Id = "kafka" };
        var containers = new[]
        {
            Container("id-1", "cms-kafka-1", project: "cms", service: "kafka", running: true),
            Container("id-2", "cms-kafka-ui-1", project: "cms", service: "kafka-ui", running: true)
        };

        var target = ContainerTargetResolver.Resolve(definition, null, containers);

        Assert.NotNull(target);
        Assert.Equal("id-1", target!.ContainerId);
        Assert.Equal("kafka", target.ComposeService);
    }

    [Fact]
    public void Prefers_the_explicit_container_name_from_telemetry()
    {
        var definition = new ServiceDefinition
        {
            Id = "jaeger",
            Telemetry = new TelemetryDefinition { Kind = TelemetryKind.Docker, DockerContainer = "nexus-jaeger" }
        };

        var containers = new[]
        {
            Container("id-1", "other", project: "p", service: "jaeger", running: false),
            Container("id-2", "nexus-jaeger", project: "p", service: "jaeger", running: true)
        };

        var target = ContainerTargetResolver.Resolve(definition, null, containers);

        Assert.NotNull(target);
        Assert.Equal("id-2", target!.ContainerId);
        Assert.Equal("nexus-jaeger", target.ContainerName);
    }

    [Fact]
    public void Returns_null_when_no_container_matches()
    {
        var definition = new ServiceDefinition { Id = "redis", Ports = { 6060 } };

        Assert.Null(ContainerTargetResolver.Resolve(definition, null, Array.Empty<DockerContainerState>()));
    }

    [Fact]
    public void Computes_waiting_on_for_a_dependency_that_is_not_running()
    {
        var target = new ContainerTarget(
            "keycloak",
            "id-1",
            "keycloak",
            "iam",
            "keycloak",
            new[] { 9090 });

        var project = ComposeConfigParser.Parse("nexus/iam/docker-compose.yml", "iam", ComposeJson);

        var waiting = ContainerTargetResolver.ComputeWaitingOn(
            target,
            project,
            new[]
            {
                Container("id-2", "keycloak-postgres", project: "iam", service: "keycloak-db", running: false)
            });

        Assert.Equal(new[] { "keycloak-db" }, waiting);
    }

    [Fact]
    public void Waits_on_an_unhealthy_dependency_when_the_condition_requires_health()
    {
        var target = new ContainerTarget(
            "keycloak",
            "id-1",
            "keycloak",
            "iam",
            "keycloak",
            new[] { 9090 });

        var project = ComposeConfigParser.Parse("nexus/iam/docker-compose.yml", "iam", ComposeJson);

        var waiting = ContainerTargetResolver.ComputeWaitingOn(
            target,
            project,
            new[]
            {
                Container("id-2", "keycloak-postgres", project: "iam", service: "keycloak-db", running: true, health: "unhealthy")
            });

        Assert.Equal(new[] { "keycloak-db" }, waiting);
    }

    [Fact]
    public void Does_not_wait_on_a_healthy_dependency()
    {
        var target = new ContainerTarget("keycloak", "id-1", "keycloak", "iam", "keycloak", new[] { 9090 });
        var project = ComposeConfigParser.Parse("nexus/iam/docker-compose.yml", "iam", ComposeJson);

        var waiting = ContainerTargetResolver.ComputeWaitingOn(
            target,
            project,
            new[]
            {
                Container("id-2", "keycloak-postgres", project: "iam", service: "keycloak-db", running: true, health: "healthy")
            });

        Assert.Empty(waiting);
    }

    internal static DockerContainerState Container(
        string id,
        string name,
        string? project,
        string? service,
        bool running,
        string? health = null) =>
        new(
            id,
            name,
            running,
            0,
            health,
            project,
            service,
            "image:latest",
            Array.Empty<int>(),
            running ? DateTimeOffset.UtcNow : null);
}
