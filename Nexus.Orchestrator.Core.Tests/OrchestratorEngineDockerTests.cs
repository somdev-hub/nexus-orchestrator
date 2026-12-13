using Nexus.Orchestrator.Core.Docker;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Orchestration;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Tests;

/// <summary>
/// Engine-level behaviour for container services: reattach on launch, no container restart on
/// app shutdown, and stopped containers surfacing as Stopped.
/// </summary>
public sealed class OrchestratorEngineDockerTests
{
    [Fact]
    public async Task Adopts_a_running_container_on_launch()
    {
        using var temp = new TempDirectory();
        var docker = new FakeDockerEngine();
        docker.SetContainers(new[]
        {
            Container("id-keycloak", "keycloak", "iam", "keycloak", "healthy")
        });

        var compose = new FakeComposeService();
        await using var engine = new OrchestratorEngine(
            Config(),
            temp.Path,
            healthInterval: TimeSpan.FromSeconds(30),
            docker: docker,
            compose: compose);

        var adopted = await WaitUntilAsync(
            () => engine.GetSnapshot("keycloak").Status == ServiceStatus.Running,
            TimeSpan.FromSeconds(15));

        Assert.True(adopted, "Expected the running container to be reattached without starting it.");
        Assert.True(engine.GetSnapshot("keycloak").IsHealthy);
        Assert.Null(engine.GetSnapshot("keycloak").ProcessId);
        Assert.Empty(compose.Calls);
    }

    [Fact]
    public async Task Closing_the_app_leaves_containers_running()
    {
        using var temp = new TempDirectory();
        var docker = new FakeDockerEngine();
        docker.SetContainers(new[]
        {
            Container("id-keycloak", "keycloak", "iam", "keycloak", "healthy")
        });

        var compose = new FakeComposeService();
        var engine = new OrchestratorEngine(
            Config(withDependentProcess: true),
            temp.Path,
            healthInterval: TimeSpan.FromSeconds(30),
            docker: docker,
            compose: compose);

        await WaitUntilAsync(
            () => engine.GetSnapshot("keycloak").Status == ServiceStatus.Running,
            TimeSpan.FromSeconds(15));

        await engine.DisposeAsync();

        // Shutdown kills local processes only; containers must survive for the next launch.
        // Every real process service depends on iam, which depends on this container, so a
        // dependency-expanding stop would take Keycloak down with the app.
        Assert.Empty(compose.Calls);
        Assert.True(docker.Available);
    }

    [Fact]
    public async Task Surfaces_a_container_that_stopped_as_stopped()
    {
        using var temp = new TempDirectory();
        var docker = new FakeDockerEngine();
        docker.SetContainers(new[]
        {
            Container("id-keycloak", "keycloak", "iam", "keycloak", "healthy")
        });

        var compose = new FakeComposeService();
        await using var engine = new OrchestratorEngine(
            Config(),
            temp.Path,
            healthInterval: TimeSpan.FromSeconds(30),
            docker: docker,
            compose: compose);

        await WaitUntilAsync(
            () => engine.GetSnapshot("keycloak").Status == ServiceStatus.Running,
            TimeSpan.FromSeconds(15));

        docker.SetContainers(Array.Empty<DockerContainerState>());
        docker.RaiseChanged("die", "id-keycloak", "keycloak");

        var stopped = await WaitUntilAsync(
            () => engine.GetSnapshot("keycloak").Status == ServiceStatus.Stopped,
            TimeSpan.FromSeconds(15));

        Assert.True(stopped, "Expected the engine to report the container as stopped.");
    }

    [Fact]
    public async Task Reports_an_unreachable_engine_as_attention_needed()
    {
        using var temp = new TempDirectory();
        var docker = new FakeDockerEngine { Available = false };

        var compose = new FakeComposeService();
        await using var engine = new OrchestratorEngine(
            Config(),
            temp.Path,
            healthInterval: TimeSpan.FromSeconds(30),
            docker: docker,
            compose: compose);

        var disconnected = await WaitUntilAsync(
            () => engine.GetSnapshot("keycloak").Status == ServiceStatus.Unhealthy &&
                  engine.GetSnapshot("keycloak").HealthMessage?.Contains("Docker engine", StringComparison.OrdinalIgnoreCase) == true,
            TimeSpan.FromSeconds(15));

        Assert.True(disconnected, "Expected a visible disconnected state when the Docker engine is down.");
    }

    private static OrchestratorConfig Config(bool withDependentProcess = false)
    {
        var config = new OrchestratorConfig();
        config.Services.Add(new ServiceDefinition
        {
            Id = "keycloak",
            Name = "Keycloak",
            Kind = ServiceKind.Docker,
            Command = "docker",
            Args = { "compose", "-f", "nexus/iam/docker-compose.yml", "up", "-d" },
            StopCommand = "docker",
            StopArgs = { "compose", "-f", "nexus/iam/docker-compose.yml", "stop" },
            WorkingDirectory = "{repoRoot}",
            Ports = { 9090 },
            Telemetry = new TelemetryDefinition
            {
                Kind = TelemetryKind.Docker,
                DockerContainer = "keycloak",
                IntervalSeconds = 3600
            }
        });

        if (withDependentProcess)
        {
            var iam = new ServiceDefinition
            {
                Id = "iam",
                Name = "IAM",
                Kind = ServiceKind.Process,
                Command = "mvn",
                Args = { "spring-boot:run" },
                WorkingDirectory = "{repoRoot}/nexus/iam",
                Ports = { 8081 }
            };
            iam.DependsOn.Add("keycloak");
            config.Services.Add(iam);

            var core = new ServiceDefinition
            {
                Id = "core",
                Name = "Core",
                Kind = ServiceKind.Process,
                Command = "mvn",
                Args = { "spring-boot:run" },
                WorkingDirectory = "{repoRoot}/nexus/core",
                Ports = { 8082 }
            };
            core.DependsOn.Add("iam");
            config.Services.Add(core);
        }

        return config;
    }

    [Fact]
    public async Task Stopping_selected_services_does_not_stop_their_dependencies()
    {
        using var temp = new TempDirectory();
        var docker = new FakeDockerEngine();
        var compose = new FakeComposeService();
        await using var engine = new OrchestratorEngine(
            Config(withDependentProcess: true),
            temp.Path,
            healthInterval: TimeSpan.FromSeconds(30),
            docker: docker,
            compose: compose);

        // Start order pulls dependencies in; stop-many therefore takes Keycloak down too.
        Assert.Equal(
            new[] { "keycloak", "iam", "core" },
            engine.GetStartOrder(new[] { "core" }).Select(service => service.Id));

        await engine.StopSelectedAsync(new[] { "core" });
        Assert.Empty(compose.Calls);

        await engine.StopManyAsync(new[] { "core" });
        Assert.Contains(compose.Calls, call => call.Action == "stop");
    }

    [Fact]
    public async Task Losing_the_engine_reports_the_outage_instead_of_a_stale_container_error()
    {
        using var temp = new TempDirectory();
        var docker = new FakeDockerEngine();
        docker.SetContainers(new[]
        {
            Container("id-keycloak", "keycloak", "iam", "keycloak", "healthy")
        });

        var compose = new FakeComposeService();
        await using var engine = new OrchestratorEngine(
            Config(withDependentProcess: true),
            temp.Path,
            healthInterval: TimeSpan.FromSeconds(30),
            docker: docker,
            compose: compose);

        await WaitUntilAsync(
            () => engine.GetSnapshot("keycloak").Status == ServiceStatus.Running,
            TimeSpan.FromSeconds(15));

        docker.Available = false;
        docker.RaiseChanged("die", "id-keycloak", "keycloak");

        var disconnected = await WaitUntilAsync(
            () => engine.GetSnapshot("keycloak") is
                  { Status: ServiceStatus.Unhealthy, LastError: null } snapshot &&
                  snapshot.HealthMessage?.Contains("Docker engine", StringComparison.OrdinalIgnoreCase) == true,
            TimeSpan.FromSeconds(15));

        Assert.True(disconnected, "Expected a disconnected state with only the connectivity message.");
    }

    [Fact]
    public async Task Recovery_after_an_exit_clears_the_previous_error()
    {
        using var temp = new TempDirectory();
        var docker = new FakeDockerEngine();
        docker.SetContainers(new[]
        {
            Container("id-keycloak", "keycloak", "iam", "keycloak", "healthy")
        });

        var compose = new FakeComposeService();
        await using var engine = new OrchestratorEngine(
            Config(withDependentProcess: true),
            temp.Path,
            healthInterval: TimeSpan.FromSeconds(30),
            docker: docker,
            compose: compose);

        await WaitUntilAsync(
            () => engine.GetSnapshot("keycloak").Status == ServiceStatus.Running,
            TimeSpan.FromSeconds(15));

        var exitedAt = DateTimeOffset.UtcNow;
        docker.SetContainers(new[]
        {
            Container(
                "id-keycloak",
                "keycloak",
                "iam",
                "keycloak",
                health: null,
                isRunning: false,
                exitCode: 143,
                startedAt: exitedAt.AddMinutes(-5))
        });
        docker.RaiseChanged("die", "id-keycloak", "keycloak");

        var failed = await WaitUntilAsync(
            () => engine.GetSnapshot("keycloak").Status == ServiceStatus.Failed,
            TimeSpan.FromSeconds(15));
        Assert.True(failed, "Expected the container to be reported as exited.");

        // Docker (or the user) starts it again: the old exit code must not linger next to
        // the fresh "starting"/"running" state.
        docker.SetContainers(new[]
        {
            Container("id-keycloak", "keycloak", "iam", "keycloak", "starting")
        });
        docker.RaiseChanged("start", "id-keycloak", "keycloak");

        var recovered = await WaitUntilAsync(
            () => engine.GetSnapshot("keycloak").Status == ServiceStatus.Starting &&
                  engine.GetSnapshot("keycloak").LastError is null,
            TimeSpan.FromSeconds(15));

        Assert.True(recovered, "Expected the stale exit code to be cleared once the container is up.");
    }

    private static DockerContainerState Container(
        string id,
        string name,
        string project,
        string service,
        string? health,
        bool isRunning = true,
        int exitCode = 0,
        DateTimeOffset? startedAt = null) =>
        new(
            id,
            name,
            IsRunning: isRunning,
            ExitCode: exitCode,
            HealthStatus: health,
            ComposeProject: project,
            ComposeService: service,
            Image: "quay.io/keycloak/keycloak:26.5.6",
            PublishedPorts: Array.Empty<int>(),
            StartedAt: startedAt ?? DateTimeOffset.UtcNow.AddMinutes(-5));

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
