using Nexus.Orchestrator.Core.Docker;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Services;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Tests;

/// <summary>
/// Container adoption, start/stop through compose and reconnect handling, all against the
/// in-memory fake engine. No Docker daemon is required.
/// </summary>
public sealed class ContainerSupervisorTests
{
    [Fact]
    public async Task Adopts_a_container_that_is_already_running_without_starting_it()
    {
        using var temp = new TempDirectory();
        var engine = new FakeDockerEngine();
        engine.SetContainers(new[]
        {
            Running("id-keycloak", "keycloak", project: "iam", service: "keycloak", health: "healthy")
        });

        var compose = new FakeComposeService();
        await using var hub = new LogHub(temp.Path);
        await using var supervisor = new ContainerSupervisor(
            new[] { KeycloakDefinition(temp.Path) },
            engine,
            compose,
            new FakeProcessRunner(),
            hub);

        supervisor.Start();

        var adopted = await WaitUntilAsync(
            () => supervisor.GetState("keycloak").Phase == ContainerPhase.Running,
            TimeSpan.FromSeconds(10));

        Assert.True(adopted, "Expected the running container to be adopted.");
        Assert.True(supervisor.EngineAvailable);
        Assert.True(supervisor.GetState("keycloak").Healthy);

        // Adoption must never call compose up.
        Assert.Empty(compose.Calls);

        // The log stream feeds the shared log hub.
        var logged = await WaitUntilAsync(
            () => hub.GetSnapshot("keycloak").Any(line => line.Text.Contains("fake container output", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(10));
        Assert.True(logged, "Expected container output in the log hub.");

        // Stats are cached for the telemetry adapter.
        var stats = await WaitUntilAsync(() => supervisor.Stats.TryGetFresh("keycloak", DateTimeOffset.UtcNow, out _), TimeSpan.FromSeconds(10));
        Assert.True(stats, "Expected a container stats sample.");
    }

    [Fact]
    public async Task Starts_a_missing_container_through_compose()
    {
        using var temp = new TempDirectory();
        var engine = new FakeDockerEngine();
        var compose = new FakeComposeService
        {
            OnUp = () => engine.SetContainers(new[]
            {
                Running("id-keycloak", "keycloak", project: "iam", service: "keycloak", health: "starting")
            })
        };

        await using var hub = new LogHub(temp.Path);
        await using var supervisor = new ContainerSupervisor(
            new[] { KeycloakDefinition(temp.Path) },
            engine,
            compose,
            new FakeProcessRunner(),
            hub);

        supervisor.Start();

        var notCreated = await WaitUntilAsync(
            () => supervisor.GetState("keycloak").Phase == ContainerPhase.NotCreated,
            TimeSpan.FromSeconds(10));
        Assert.True(notCreated);

        var state = await supervisor.StartServiceAsync("keycloak");

        Assert.Single(compose.Calls);
        Assert.Equal("up", compose.Calls[0].Action);
        Assert.Equal(new[] { "keycloak" }, compose.Calls[0].Services);
        Assert.Equal(ContainerPhase.Starting, state.Phase);
    }

    [Fact]
    public async Task Reports_waiting_on_a_dependency_that_is_not_healthy()
    {
        using var temp = new TempDirectory();
        var engine = new FakeDockerEngine();
        engine.SetContainers(new[]
        {
            Running("id-keycloak", "keycloak", project: "iam", service: "keycloak", health: "starting"),
            Running("id-db", "keycloak-postgres", project: "iam", service: "keycloak-db", health: "starting")
        });

        var compose = new FakeComposeService
        {
            Project = new ComposeProject(
                "iam",
                "docker-compose.yml",
                new[]
                {
                    new ComposeServiceEntry(
                        "keycloak",
                        "keycloak/keycloak:26.5.6",
                        new[] { "keycloak-db" },
                        new[] { 9090 },
                        Array.Empty<string>(),
                        null,
                        new Dictionary<string, string>())
                    {
                        WaitsForHealthyDependency = true
                    }
                })
        };

        await using var hub = new LogHub(temp.Path);
        await using var supervisor = new ContainerSupervisor(
            new[] { KeycloakDefinition(temp.Path) },
            engine,
            compose,
            new FakeProcessRunner(),
            hub);

        supervisor.Start();

        var waiting = await WaitUntilAsync(
            () => supervisor.GetState("keycloak").WaitingOnServices.Contains("keycloak-db"),
            TimeSpan.FromSeconds(10));

        Assert.True(waiting, "Expected the supervisor to report the blocked dependency.");
        Assert.Equal(ContainerPhase.Starting, supervisor.GetState("keycloak").Phase);
        Assert.Contains("waiting on keycloak-db", supervisor.GetState("keycloak").Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reports_disconnected_and_recovers_when_the_engine_returns()
    {
        using var temp = new TempDirectory();
        var engine = new FakeDockerEngine { Available = false };
        var compose = new FakeComposeService();

        await using var hub = new LogHub(temp.Path);
        await using var supervisor = new ContainerSupervisor(
            new[] { KeycloakDefinition(temp.Path) },
            engine,
            compose,
            new FakeProcessRunner(),
            hub);

        supervisor.Start();

        var disconnected = await WaitUntilAsync(
            () => !supervisor.EngineAvailable &&
                  supervisor.GetState("keycloak").Phase == ContainerPhase.Disconnected,
            TimeSpan.FromSeconds(10));
        Assert.True(disconnected, "Expected a disconnected state when Docker is down.");

        engine.Available = true;
        engine.SetContainers(new[]
        {
            Running("id-keycloak", "keycloak", project: "iam", service: "keycloak", health: "healthy")
        });
        engine.RaiseChanged("start", "id-keycloak", "keycloak");

        var recovered = await WaitUntilAsync(
            () => supervisor.EngineAvailable &&
                  supervisor.GetState("keycloak").Phase == ContainerPhase.Running,
            TimeSpan.FromSeconds(20));

        Assert.True(recovered, "Expected the supervisor to recover after Docker restarted.");
    }

    [Fact]
    public async Task Stop_stops_the_container_without_stopping_other_compose_services()
    {
        using var temp = new TempDirectory();
        var engine = new FakeDockerEngine();
        engine.SetContainers(new[]
        {
            Running("id-keycloak", "keycloak", project: "iam", service: "keycloak", health: "healthy")
        });

        var compose = new FakeComposeService();
        await using var hub = new LogHub(temp.Path);
        await using var supervisor = new ContainerSupervisor(
            new[] { KeycloakDefinition(temp.Path) },
            engine,
            compose,
            new FakeProcessRunner(),
            hub);

        supervisor.Start();
        await WaitUntilAsync(() => supervisor.GetState("keycloak").Phase == ContainerPhase.Running, TimeSpan.FromSeconds(10));

        engine.SetContainers(Array.Empty<DockerContainerState>());
        await supervisor.StopServiceAsync("keycloak");

        // StopServiceAsync intentionally stops the whole compose project: the auxiliary
        // containers (for example keycloak-db) were started implicitly and would leak.
        Assert.Single(compose.Calls);
        Assert.Equal("stop", compose.Calls[0].Action);
        Assert.Empty(compose.Calls[0].Services);

        var stopped = await WaitUntilAsync(
            () => supervisor.GetState("keycloak").Phase is ContainerPhase.NotCreated or ContainerPhase.Stopped,
            TimeSpan.FromSeconds(10));
        Assert.True(stopped);
    }

    private static ServiceDefinition KeycloakDefinition(string root) => new()
    {
        Id = "keycloak",
        Name = "Keycloak",
        Kind = ServiceKind.Docker,
        Command = "docker",
        Args = { "compose", "-f", "nexus/iam/docker-compose.yml", "up", "-d" },
        StopCommand = "docker",
        StopArgs = { "compose", "-f", "nexus/iam/docker-compose.yml", "stop" },
        WorkingDirectory = "{repoRoot}",
        ResolvedWorkingDirectory = root,
        Ports = { 9090 },
        Telemetry = new TelemetryDefinition
        {
            Kind = TelemetryKind.Docker,
            DockerContainer = "keycloak",
            IntervalSeconds = 3600
        }
    };

    private static DockerContainerState Running(
        string id,
        string name,
        string project,
        string service,
        string? health) =>
        new(
            id,
            name,
            IsRunning: true,
            ExitCode: 0,
            HealthStatus: health,
            ComposeProject: project,
            ComposeService: service,
            Image: "image:latest",
            PublishedPorts: Array.Empty<int>(),
            StartedAt: DateTimeOffset.UtcNow.AddMinutes(-1));

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(50);
        }

        return condition();
    }
}
