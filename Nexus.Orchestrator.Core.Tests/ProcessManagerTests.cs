using System.Diagnostics;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class ProcessManagerTests
{
    private static ServiceDefinition CmdService(string id, params string[] args) => new()
    {
        Id = id,
        Name = id,
        Command = "cmd",
        Args = args.ToList(),
        StartTimeoutSeconds = 10,
        StopTimeoutSeconds = 10
    };

    [Fact]
    public async Task Captures_stdout_and_reports_exit_code()
    {
        await using var manager = new ProcessManager();
        var exited = new TaskCompletionSource<ProcessExitedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new List<string>();
        var gate = new object();

        manager.OutputReceived += (_, e) =>
        {
            lock (gate)
            {
                lines.Add(e.Text);
            }
        };
        manager.ProcessExited += (_, e) => exited.TrySetResult(e);

        var result = manager.Start(CmdService("echo", "/d", "/s", "/c", "echo hello"));

        Assert.True(result.Success, result.Error);

        var exit = await exited.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0, exit.ExitCode);
        Assert.False(exit.StopRequested);
        Assert.False(exit.IsFailure);

        lock (gate)
        {
            Assert.Contains("hello", lines);
        }

        Assert.False(manager.IsRunning("echo"));
    }

    [Fact]
    public async Task Passes_environment_variables_to_the_child()
    {
        await using var manager = new ProcessManager();
        var exit = new TaskCompletionSource<ProcessExitedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new List<string>();
        var gate = new object();

        manager.OutputReceived += (_, e) =>
        {
            lock (gate)
            {
                lines.Add(e.Text);
            }
        };
        manager.ProcessExited += (_, e) => exit.TrySetResult(e);

        var service = CmdService("env", "/d", "/s", "/c", "echo %NEXUS_ORCHESTRATOR_TEST%");
        service.Env["NEXUS_ORCHESTRATOR_TEST"] = "orchestrator";

        var result = manager.Start(service);
        Assert.True(result.Success, result.Error);
        await exit.Task.WaitAsync(TimeSpan.FromSeconds(15));

        lock (gate)
        {
            Assert.Contains("orchestrator", lines);
        }
    }

    [Fact]
    public async Task Stops_the_process_tree_and_reports_stop_requested()
    {
        await using var manager = new ProcessManager();
        var exited = new TaskCompletionSource<ProcessExitedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        manager.ProcessExited += (_, e) => exited.TrySetResult(e);

        var result = manager.Start(
            CmdService("sleep", "/d", "/s", "/c", "ping -n 60 127.0.0.1 > nul"));

        Assert.True(result.Success, result.Error);
        var pid = result.ProcessId!.Value;

        await Task.Delay(500);
        Assert.True(manager.IsRunning("sleep"));

        var hasTree = await WaitUntilAsync(
            () => (manager.GetProcessTreeCount("sleep") ?? 0) >= 2,
            TimeSpan.FromSeconds(5));
        Assert.True(hasTree, "Expected cmd.exe and ping.exe to be tracked by the job object.");

        var stopped = await manager.StopAsync("sleep", TimeSpan.FromSeconds(10));
        Assert.True(stopped);

        var exit = await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(exit.StopRequested);
        Assert.False(manager.IsRunning("sleep"));
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
    }

    [Fact]
    public async Task Restart_replaces_the_process()
    {
        await using var manager = new ProcessManager();
        var service = CmdService("restart", "/d", "/s", "/c", "ping -n 60 127.0.0.1 > nul");

        var first = manager.Start(service);
        Assert.True(first.Success, first.Error);

        await Task.Delay(400);

        var restarted = await manager.RestartAsync(service, TimeSpan.FromSeconds(10));
        Assert.True(restarted.Success, restarted.Error);
        Assert.NotEqual(first.ProcessId, restarted.ProcessId);

        await Task.Delay(300);
        Assert.True(manager.IsRunning("restart"));

        await manager.StopAllAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Refuses_to_start_the_same_service_twice()
    {
        await using var manager = new ProcessManager();
        var service = CmdService("duplicate", "/d", "/s", "/c", "ping -n 60 127.0.0.1 > nul");

        var first = manager.Start(service);
        Assert.True(first.Success, first.Error);

        var second = manager.Start(service);
        Assert.False(second.Success);
        Assert.Contains("already running", second.Error, StringComparison.OrdinalIgnoreCase);

        await manager.StopAllAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Reports_missing_command()
    {
        await using var manager = new ProcessManager();
        var service = new ServiceDefinition
        {
            Id = "missing",
            Name = "Missing",
            Command = "definitely-not-a-real-command-12345"
        };

        var result = manager.Start(service);

        Assert.False(result.Success);
        Assert.Contains("not found", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Dispose_stops_all_managed_processes()
    {
        var manager = new ProcessManager();
        var result = manager.Start(
            CmdService("dispose", "/d", "/s", "/c", "ping -n 60 127.0.0.1 > nul"));

        Assert.True(result.Success, result.Error);
        var pid = result.ProcessId!.Value;

        await manager.DisposeAsync();

        Assert.False(manager.IsRunning("dispose"));
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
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
