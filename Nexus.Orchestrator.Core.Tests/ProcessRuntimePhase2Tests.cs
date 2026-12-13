using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Nexus.Orchestrator.Core.Docker;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Orchestration;
using Nexus.Orchestrator.Core.Processes;
using Nexus.Orchestrator.Core.Services;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Tests;

/// <summary>
/// Phase 2 runtime behavior for the process-first hybrid model: cross-runtime dependencies,
/// adopted external processes, port conflicts, process trees, and shutdown ownership.
/// </summary>
public sealed class ProcessRuntimePhase2Tests
{
    [Fact]
    public async Task A_local_service_waits_for_its_docker_dependency_and_then_starts()
    {
        using var temp = new TempDirectory();
        var docker = new FakeDockerEngine();
        var compose = new FakeComposeService
        {
            Project = new ComposeProject("iam", "docker-compose.yml", Array.Empty<ComposeServiceEntry>())
        };

        compose.OnUp = () =>
        {
            _ = Task.Run(async () =>
            {
                // The container takes a moment to become healthy, so the dependent process must
                // observe "waiting on keycloak" instead of starting immediately.
                await Task.Delay(TimeSpan.FromMilliseconds(600));
                docker.SetContainers(new[]
                {
                    Container("id-keycloak", "keycloak", "iam", "keycloak", "healthy")
                });
            });
        };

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

        config.Services.Add(new ServiceDefinition
        {
            Id = "iam",
            Name = "IAM",
            Kind = ServiceKind.Process,
            Command = "cmd",
            Args = { "/d", "/s", "/c", "ping -n 60 127.0.0.1 > nul" },
            StartTimeoutSeconds = 20,
            StopTimeoutSeconds = 10,
            Restart = new RestartOptions { Policy = RestartPolicy.Never }
        });
        config.Services[^1].DependsOn.Add("keycloak");

        await using var engine = new OrchestratorEngine(
            config,
            temp.Path,
            healthInterval: TimeSpan.FromMilliseconds(100),
            docker: docker,
            compose: compose);

        var startup = engine.StartManyAsync(new[] { "iam" });

        var waiting = await WaitUntilAsync(
            () => engine.GetSnapshot("iam") is
                { Status: ServiceStatus.WaitingOnDependency, WaitingOnServiceId: "keycloak" },
            TimeSpan.FromSeconds(15));

        Assert.True(waiting, "Expected IAM to wait on the Keycloak container.");

        await startup.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(
            await WaitUntilAsync(
                () => engine.GetSnapshot("iam").Status == ServiceStatus.Running,
                TimeSpan.FromSeconds(10)));
        Assert.Equal(ServiceStatus.Running, engine.GetSnapshot("keycloak").Status);
        Assert.Contains(compose.Calls, call => call.Action == "up");
    }

    [Fact]
    public async Task Adopts_an_external_process_and_leaves_it_running_on_app_close()
    {
        using var temp = new TempDirectory();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var config = new OrchestratorConfig();
            config.Services.Add(new ServiceDefinition
            {
                Id = "external",
                Name = "External",
                Kind = ServiceKind.Process,
                Command = "cmd",
                Args = { "/d", "/s", "/c", "exit 0" },
                Ports = { port },
                Health = new HealthDefinition
                {
                    Type = HealthCheckType.Tcp,
                    Host = "127.0.0.1",
                    Port = port,
                    TimeoutSeconds = 2
                },
                Restart = new RestartOptions { Policy = RestartPolicy.Never }
            });

            await using var engine = new OrchestratorEngine(
                config,
                temp.Path,
                healthInterval: TimeSpan.FromMilliseconds(100));

            var started = await engine.StartAsync("external");
            Assert.Equal(ServiceStatus.Running, started.Status);
            Assert.True(started.IsExternallyManaged, started.LastError);
            Assert.Equal(Environment.ProcessId, started.ProcessId);

            await engine.DisposeAsync();

            // This test process is the adopted external process. If shutdown incorrectly killed
            // it, the test host would disappear here.
            Assert.NotNull(Process.GetProcessById(Environment.ProcessId));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task A_foreign_process_on_a_service_port_blocks_the_start()
    {
        using var temp = new TempDirectory();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var config = new OrchestratorConfig();
            config.Services.Add(new ServiceDefinition
            {
                Id = "conflict",
                Name = "Conflict",
                Kind = ServiceKind.Process,
                Command = "cmd",
                Args = { "/d", "/s", "/c", "ping -n 60 127.0.0.1 > nul" },
                Ports = { port },
                Health = new HealthDefinition
                {
                    Type = HealthCheckType.Http,
                    Url = $"http://127.0.0.1:{port}/health",
                    ExpectStatus = 200,
                    TimeoutSeconds = 1
                },
                Restart = new RestartOptions { Policy = RestartPolicy.Never }
            });

            await using var engine = new OrchestratorEngine(config, temp.Path);

            var started = await engine.StartAsync("conflict");

            Assert.Equal(ServiceStatus.Failed, started.Status);
            Assert.Contains($"Port {port} is in use by PID {Environment.ProcessId}", started.LastError, StringComparison.Ordinal);
            Assert.Null(started.ProcessId);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Closing_the_app_stops_an_owned_process_tree()
    {
        using var temp = new TempDirectory();
        var config = new OrchestratorConfig();
        config.Services.Add(new ServiceDefinition
        {
            Id = "owned",
            Name = "Owned",
            Command = "cmd",
            Args = { "/d", "/s", "/c", "ping -n 60 127.0.0.1 > nul" },
            StopTimeoutSeconds = 10,
            Restart = new RestartOptions { Policy = RestartPolicy.Never }
        });

        var engine = new OrchestratorEngine(config, temp.Path);

        await engine.StartAsync("owned");

        var running = await WaitUntilAsync(
            () => engine.GetSnapshot("owned").Status == ServiceStatus.Running,
            TimeSpan.FromSeconds(10));
        Assert.True(running);

        var ownedPid = engine.GetSnapshot("owned").ProcessId;
        Assert.NotNull(ownedPid);

        await engine.DisposeAsync();

        Assert.True(
            await WaitUntilAsync(
                () => Process.GetProcesses().All(process => process.Id != ownedPid),
                TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Process_tree_metrics_include_the_server_process_and_skip_the_first_cpu_sample()
    {
        using var process = Process.Start(new ProcessStartInfo(
            "cmd.exe",
            "/d /s /c \"ping -n 30 127.0.0.1 > nul\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        });

        Assert.NotNull(process);

        try
        {
            var rootPid = process!.Id;

            var tree = new List<int> { rootPid };
            var serverPid = 0;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline && serverPid == 0)
            {
                tree = ProcessTreeInspector.GetProcessIds(rootPid).ToList();
                serverPid = tree.FirstOrDefault(pid => pid != rootPid);
                if (serverPid == 0)
                {
                    await Task.Delay(25);
                }
            }

            Assert.Contains(rootPid, tree);
            Assert.NotEqual(0, serverPid);

            var context = new TelemetryContext("iam")
            {
                ProcessId = rootPid,
                ServerProcessId = serverPid,
                RunningSince = DateTimeOffset.UtcNow.AddSeconds(-5),
                Focused = true
            };

            var adapter = new ProcessTelemetryAdapter();

            var first = await adapter.CollectAsync(
                new ServiceDefinition { Id = "iam" },
                context,
                CancellationToken.None);

            await Task.Delay(300);

            var second = await adapter.CollectAsync(
                new ServiceDefinition { Id = "iam" },
                context,
                CancellationToken.None);

            Assert.NotNull(first);
            Assert.Null(first!.CpuPercent);
            Assert.NotNull(second);
            Assert.NotNull(second!.CpuPercent);
            Assert.InRange(second.CpuPercent!.Value, 0d, double.MaxValue);
            Assert.True(second.WorkingSetBytes > 0);
            Assert.True(second.PrivateBytes > 0);
        }
        finally
        {
            if (!process!.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
    }

    private static DockerContainerState Container(
        string id,
        string name,
        string project,
        string service,
        string? health)
    {
        return new DockerContainerState(
            id,
            name,
            IsRunning: true,
            ExitCode: 0,
            HealthStatus: health,
            ComposeProject: project,
            ComposeService: service,
            Image: "quay.io/keycloak/keycloak:26.5.6",
            PublishedPorts: Array.Empty<int>(),
            StartedAt: DateTimeOffset.UtcNow.AddMinutes(-1));
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(25);
        }

        return condition();
    }
}