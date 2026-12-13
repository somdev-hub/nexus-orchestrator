using Nexus.Orchestrator.Core.Docker;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Processes;
using Nexus.Orchestrator.Core.Services;

namespace Nexus.Orchestrator.Core.Tests;

/// <summary>In-memory Docker engine: no named pipe, no daemon.</summary>
internal sealed class FakeDockerEngine : IDockerEngineClient
{
    private readonly object _gate = new();
    private readonly List<DockerContainerState> _containers = new();

    public bool Available { get; set; } = true;

    public int StartEventsCalls { get; private set; }

    public event EventHandler<DockerEngineEvent>? ContainerChanged;

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Available);

    public void StartEvents()
    {
        StartEventsCalls++;
    }

    public void SetContainers(IEnumerable<DockerContainerState> containers)
    {
        lock (_gate)
        {
            _containers.Clear();
            _containers.AddRange(containers);
        }

        RaiseChanged("update", containers.FirstOrDefault()?.ContainerId ?? "none", null);
    }

    public Task<IReadOnlyList<DockerContainerState>> ListContainersAsync(
        string? composeProject = null,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<DockerContainerState> snapshot = _containers.ToArray();
            return Task.FromResult(snapshot);
        }
    }

    public Task<DockerContainerState?> InspectAsync(
        string containerId,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(
                _containers.FirstOrDefault(container =>
                    string.Equals(container.ContainerId, containerId, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public async IAsyncEnumerable<DockerLogEntry> StreamLogsAsync(
        string containerId,
        int tail = 500,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return new DockerLogEntry(DateTimeOffset.UtcNow, false, "fake container output");

        // Keep the stream open like a real follow; the supervisor cancels it on stop.
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<DockerStatsSample> StreamStatsAsync(
        string containerId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return new DockerStatsSample(DateTimeOffset.UtcNow, 12.5, 1024, 2048, 3);
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
    }

    public void RaiseChanged(string action, string containerId, string? composeService) =>
        ContainerChanged?.Invoke(this, new DockerEngineEvent(DateTimeOffset.UtcNow, action, containerId, composeService));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Compose CLI double: records invocations and optionally updates the fake engine.</summary>
internal sealed class FakeComposeService : IComposeService
{
    public ComposeProject Project { get; set; } = new("iam", "docker-compose.yml", Array.Empty<ComposeServiceEntry>());

    public List<(string Action, string[] Services)> Calls { get; } = new();

    public Action? OnUp { get; set; }

    public bool Succeed { get; set; } = true;

    public Task<ComposeProject> ReadConfigAsync(
        string composeFile,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Project);

    public Task<ProcessRunResult> UpAsync(
        string composeFile,
        IEnumerable<string> services,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        Record("up", services);
        OnUp?.Invoke();
        return Task.FromResult(Result());
    }

    public Task<ProcessRunResult> StopAsync(
        string composeFile,
        IEnumerable<string> services,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        Record("stop", services);
        return Task.FromResult(Result());
    }

    public Task<ProcessRunResult> RestartAsync(
        string composeFile,
        IEnumerable<string> services,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        Record("restart", services);
        return Task.FromResult(Result());
    }

    private void Record(string action, IEnumerable<string> services) =>
        Calls.Add((action, services.ToArray()));

    private ProcessRunResult Result() =>
        Succeed ? new ProcessRunResult(true, 0, string.Empty) : new ProcessRunResult(false, 1, "compose failed");
}

/// <summary>Process runner that never spawns anything.</summary>
internal sealed class FakeProcessRunner : IProcessRunner
{
    public List<(string Command, string[] Args)> Calls { get; } = new();

    public Task<ProcessRunResult> RunAsync(
        string serviceId,
        string command,
        IEnumerable<string> args,
        string? workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        Calls.Add((command, args.ToArray()));
        return Task.FromResult(new ProcessRunResult(true, 0, string.Empty));
    }
}
