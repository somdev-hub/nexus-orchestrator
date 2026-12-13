using System.Net;
using System.Net.Sockets;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Orchestration;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class OrchestratorEngineTests
{
    [Fact]
    public async Task Starts_a_service_and_stops_it()
    {
        using var temp = new TempDirectory();
        var config = new OrchestratorConfig
        {
            Services =
            {
                new ServiceDefinition
                {
                    Id = "ping",
                    Name = "Ping",
                    Command = "cmd",
                    Args = { "/d", "/s", "/c", "ping -n 60 127.0.0.1 > nul" },
                    StopTimeoutSeconds = 10,
                    Restart = new RestartOptions { Policy = RestartPolicy.Never }
                }
            }
        };

        await using var engine = new OrchestratorEngine(config, temp.Path);

        var started = await engine.StartAsync("ping");
        Assert.True(started.IsActivelyRunning, started.LastError);

        var running = await WaitUntilAsync(
            () => engine.GetSnapshot("ping").Status == ServiceStatus.Running,
            TimeSpan.FromSeconds(10));
        Assert.True(running, "Service never reached Running.");
        Assert.NotNull(engine.GetSnapshot("ping").ProcessId);

        await engine.StopAsync("ping");

        var stopped = await WaitUntilAsync(
            () => engine.GetSnapshot("ping").Status == ServiceStatus.Stopped,
            TimeSpan.FromSeconds(10));
        Assert.True(stopped);
        Assert.Null(engine.GetSnapshot("ping").ProcessId);
    }

    [Fact]
    public async Task Captures_output_of_a_short_lived_process()
    {
        using var temp = new TempDirectory();
        var config = new OrchestratorConfig
        {
            Services =
            {
                new ServiceDefinition
                {
                    Id = "echo",
                    Name = "Echo",
                    Command = "cmd",
                    Args = { "/d", "/s", "/c", "echo hello-from-engine" },
                    Restart = new RestartOptions { Policy = RestartPolicy.Never }
                }
            }
        };

        await using var engine = new OrchestratorEngine(config, temp.Path);
        await engine.StartAsync("echo");

        var captured = await WaitUntilAsync(
            () => engine.Logs.GetSnapshot("echo").Any(line => line.Text.Contains("hello-from-engine", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(10));
        Assert.True(captured, "Expected stdout in the log hub.");

        var finished = await WaitUntilAsync(
            () => engine.GetSnapshot("echo").Status is ServiceStatus.Stopped or ServiceStatus.Failed,
            TimeSpan.FromSeconds(10));
        Assert.True(finished);
    }

    [Fact]
    public async Task Restarts_a_crashing_service_until_the_limit()
    {
        using var temp = new TempDirectory();
        var config = new OrchestratorConfig
        {
            Services =
            {
                new ServiceDefinition
                {
                    Id = "crash",
                    Name = "Crash",
                    Command = "cmd",
                    Args = { "/d", "/s", "/c", "exit 1" },
                    Restart = new RestartOptions
                    {
                        Policy = RestartPolicy.OnFailure,
                        MaxRestarts = 1,
                        BackoffSeconds = { 0, 0 }
                    }
                }
            }
        };

        await using var engine = new OrchestratorEngine(config, temp.Path);
        await engine.StartAsync("crash");

        var failed = await WaitUntilAsync(
            () => engine.GetSnapshot("crash").Status == ServiceStatus.Failed,
            TimeSpan.FromSeconds(20));

        Assert.True(failed, "Expected the crash loop limit to be reached.");
        var snapshot = engine.GetSnapshot("crash");
        Assert.Equal(2, snapshot.RestartAttempts);
        Assert.Contains("Crash loop", snapshot.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, snapshot.ProcessTreeCount ?? 0);
    }

    [Fact]
    public async Task Waits_for_health_before_reporting_running()
    {
        using var temp = new TempDirectory();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var config = new OrchestratorConfig
            {
                Services =
                {
                    new ServiceDefinition
                    {
                        Id = "healthy",
                        Name = "Healthy",
                        Command = "cmd",
                        Args = { "/d", "/s", "/c", "ping -n 60 127.0.0.1 > nul" },
                        Health = new HealthDefinition
                        {
                            Type = HealthCheckType.Tcp,
                            Host = "127.0.0.1",
                            Port = port,
                            TimeoutSeconds = 2
                        },
                        StartTimeoutSeconds = 10,
                        StopTimeoutSeconds = 10,
                        Restart = new RestartOptions { Policy = RestartPolicy.Never }
                    }
                }
            };

            await using var engine = new OrchestratorEngine(
                config,
                temp.Path,
                healthInterval: TimeSpan.FromMilliseconds(100));

            var started = await engine.StartAsync("healthy");
            Assert.Equal(ServiceStatus.Starting, started.Status);

            var running = await WaitUntilAsync(
                () => engine.GetSnapshot("healthy").Status == ServiceStatus.Running,
                TimeSpan.FromSeconds(15));

            Assert.True(running);
            Assert.True(engine.GetSnapshot("healthy").IsHealthy);

            await engine.StopAsync("healthy");
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Monitors_an_endpoint_without_starting_it()
    {
        using var temp = new TempDirectory();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var config = new OrchestratorConfig
            {
                Services =
                {
                    new ServiceDefinition
                    {
                        Id = "redis",
                        Name = "Redis",
                        Kind = ServiceKind.Endpoint,
                        Health = new HealthDefinition
                        {
                            Type = HealthCheckType.Tcp,
                            Host = "127.0.0.1",
                            Port = port,
                            TimeoutSeconds = 2
                        }
                    }
                }
            };

            await using var engine = new OrchestratorEngine(
                config,
                temp.Path,
                healthInterval: TimeSpan.FromMilliseconds(100));

            var running = await WaitUntilAsync(
                () => engine.GetSnapshot("redis").Status == ServiceStatus.Running,
                TimeSpan.FromSeconds(10));

            Assert.True(running);
            Assert.True(engine.GetSnapshot("redis").IsHealthy);
            Assert.Null(engine.GetSnapshot("redis").ProcessId);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Orders_dependencies_before_dependents()
    {
        using var temp = new TempDirectory();
        var config = new OrchestratorConfig
        {
            Services =
            {
                new ServiceDefinition { Id = "frontend", Command = "cmd", DependsOn = { "api" } },
                new ServiceDefinition { Id = "api", Command = "cmd", DependsOn = { "db" } },
                new ServiceDefinition { Id = "db", Command = "cmd" }
            }
        };

        await using var engine = new OrchestratorEngine(config, temp.Path);

        var order = engine.GetStartOrder(new[] { "frontend" })
            .Select(definition => definition.Id)
            .ToArray();

        Assert.Equal(new[] { "db", "api", "frontend" }, order);
    }

    [Fact]
    public async Task Restart_and_stop_many_only_touch_the_given_services()
    {
        using var temp = new TempDirectory();
        var config = new OrchestratorConfig
        {
            Services =
            {
                new ServiceDefinition
                {
                    Id = "alpha",
                    Name = "Alpha",
                    Command = "cmd",
                    Args = { "/d", "/s", "/c", "ping -n 60 127.0.0.1 > nul" },
                    StopTimeoutSeconds = 10,
                    Restart = new RestartOptions { Policy = RestartPolicy.Never }
                },
                new ServiceDefinition
                {
                    Id = "beta",
                    Name = "Beta",
                    Command = "cmd",
                    Args = { "/d", "/s", "/c", "ping -n 60 127.0.0.1 > nul" },
                    StopTimeoutSeconds = 10,
                    Restart = new RestartOptions { Policy = RestartPolicy.Never }
                }
            }
        };

        await using var engine = new OrchestratorEngine(config, temp.Path);
        await engine.StartManyAsync(new[] { "alpha", "beta" });

        Assert.True(
            await WaitUntilAsync(
                () => engine.GetSnapshot("alpha").Status == ServiceStatus.Running &&
                      engine.GetSnapshot("beta").Status == ServiceStatus.Running,
                TimeSpan.FromSeconds(10)));

        var originalAlpha = engine.GetSnapshot("alpha").ProcessId;
        var betaPid = engine.GetSnapshot("beta").ProcessId;

        await engine.RestartManyAsync(new[] { "alpha" });

        Assert.True(
            await WaitUntilAsync(
                () => engine.GetSnapshot("alpha").Status == ServiceStatus.Running,
                TimeSpan.FromSeconds(10)));
        Assert.NotEqual(originalAlpha, engine.GetSnapshot("alpha").ProcessId);
        Assert.Equal(betaPid, engine.GetSnapshot("beta").ProcessId);
        Assert.Equal(ServiceStatus.Running, engine.GetSnapshot("beta").Status);

        await engine.StopManyAsync(new[] { "alpha" });

        Assert.True(
            await WaitUntilAsync(
                () => engine.GetSnapshot("alpha").Status == ServiceStatus.Stopped,
                TimeSpan.FromSeconds(10)));
        Assert.Equal(betaPid, engine.GetSnapshot("beta").ProcessId);
        Assert.Equal(ServiceStatus.Running, engine.GetSnapshot("beta").Status);
    }

    [Fact]
    public async Task Docker_service_becomes_running_when_the_compose_client_succeeds()
    {
        using var temp = new TempDirectory();
        var config = new OrchestratorConfig
        {
            Services =
            {
                new ServiceDefinition
                {
                    Id = "docker-ok",
                    Name = "Docker OK",
                    Kind = ServiceKind.Docker,
                    Command = "cmd",
                    Args = { "/d", "/s", "/c", "exit 0" },
                    StartTimeoutSeconds = 10,
                    StopTimeoutSeconds = 10,
                    Restart = new RestartOptions { Policy = RestartPolicy.Never }
                }
            }
        };

        await using var engine = new OrchestratorEngine(config, temp.Path);

        var started = await engine.StartAsync("docker-ok");
        Assert.Equal(ServiceStatus.Starting, started.Status);

        Assert.True(
            await WaitUntilAsync(
                () => engine.GetSnapshot("docker-ok").Status == ServiceStatus.Running,
                TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Docker_service_fails_when_the_compose_client_returns_nonzero()
    {
        using var temp = new TempDirectory();
        var config = new OrchestratorConfig
        {
            Services =
            {
                new ServiceDefinition
                {
                    Id = "docker-bad",
                    Name = "Docker Bad",
                    Kind = ServiceKind.Docker,
                    Command = "cmd",
                    Args = { "/d", "/s", "/c", "exit 5" },
                    StartTimeoutSeconds = 10,
                    StopTimeoutSeconds = 10,
                    Restart = new RestartOptions { Policy = RestartPolicy.Never }
                }
            }
        };

        await using var engine = new OrchestratorEngine(config, temp.Path);
        await engine.StartAsync("docker-bad");

        Assert.True(
            await WaitUntilAsync(
                () => engine.GetSnapshot("docker-bad").Status == ServiceStatus.Failed,
                TimeSpan.FromSeconds(10)));

        Assert.Contains(
            "code 5",
            engine.GetSnapshot("docker-bad").LastError,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Publishes_telemetry_for_a_running_process_and_clears_it_on_stop()
    {
        using var temp = new TempDirectory();
        var config = new OrchestratorConfig
        {
            Services =
            {
                new ServiceDefinition
                {
                    Id = "telemetry-ping",
                    Name = "Telemetry Ping",
                    Command = "cmd",
                    Args = { "/d", "/s", "/c", "ping -n 60 127.0.0.1 > nul" },
                    StopTimeoutSeconds = 10,
                    Restart = new RestartOptions { Policy = RestartPolicy.Never },
                    Telemetry = new TelemetryDefinition
                    {
                        Kind = TelemetryKind.Process,
                        IntervalSeconds = 1
                    }
                }
            }
        };

        await using var engine = new OrchestratorEngine(config, temp.Path);

        var sampled = new TaskCompletionSource<MetricSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cleared = new TaskCompletionSource<MetricSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var sampledOnce = false;

        engine.TelemetryUpdated += (_, e) =>
        {
            var snapshot = e.Snapshot;

            if (snapshot.ServiceId != "telemetry-ping")
            {
                return;
            }

            if (snapshot.WorkingSetBytes is > 0)
            {
                sampledOnce = true;
                sampled.TrySetResult(snapshot);
            }
            else if (sampledOnce && snapshot.Health == HealthState.Unknown && snapshot.CpuPercent is null)
            {
                cleared.TrySetResult(snapshot);
            }
        };

        await engine.StartAsync("telemetry-ping");
        Assert.True(
            await WaitUntilAsync(
                () => engine.GetSnapshot("telemetry-ping").Status == ServiceStatus.Running,
                TimeSpan.FromSeconds(10)));

        var sampleCompleted = await Task.WhenAny(sampled.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(sampled.Task, sampleCompleted);
        Assert.True((await sampled.Task).WorkingSetBytes > 0);

        await engine.StopAsync("telemetry-ping");

        var clearedCompleted = await Task.WhenAny(cleared.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(cleared.Task, clearedCompleted);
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

            await Task.Delay(50);
        }

        return condition();
    }
}
