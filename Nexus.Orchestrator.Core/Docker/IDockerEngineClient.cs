namespace Nexus.Orchestrator.Core.Docker;

/// <summary>
/// State of one container as the Docker Engine reports it. Services are matched through
/// Compose labels, never by container name guessing.
/// </summary>
public sealed record DockerContainerState(
    string ContainerId,
    string Name,
    bool IsRunning,
    int ExitCode,
    string? HealthStatus,
    string? ComposeProject,
    string? ComposeService,
    string? Image,
    IReadOnlyList<int> PublishedPorts,
    DateTimeOffset? StartedAt)
{
    public bool IsHealthy =>
        string.Equals(HealthStatus, "healthy", StringComparison.OrdinalIgnoreCase);

    public bool IsUnhealthy =>
        string.Equals(HealthStatus, "unhealthy", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One <c>/containers/{id}/stats</c> sample, already normalized per Docker's formula.</summary>
public sealed record DockerStatsSample(
    DateTimeOffset SampledAt,
    double CpuPercent,
    long MemoryUsageBytes,
    long MemoryLimitBytes,
    int Pids);

/// <summary>Container lifecycle event from the Engine events stream.</summary>
public sealed record DockerEngineEvent(
    DateTimeOffset Timestamp,
    string Action,
    string ContainerId,
    string? ComposeService);

/// <summary>One demultiplexed log line from a container.</summary>
public sealed record DockerLogEntry(
    DateTimeOffset Timestamp,
    bool IsStandardError,
    string Text);

/// <summary>
/// Read access to the Docker Engine over the Windows named pipe. Implemented in Phase 2 with
/// Docker.DotNet; the abstraction exists now so the compose layer, stores and view models can
/// be written against it. Compose start/stop stays in <c>IComposeService</c> (CLI), which is
/// where dependency ordering and profiles live.
/// </summary>
public interface IDockerEngineClient : IAsyncDisposable
{
    /// <summary>True when the engine answers and the pipe is reachable.</summary>
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);

    /// <summary>Raised when a container starts, stops, dies or changes health.</summary>
    event EventHandler<DockerEngineEvent>? ContainerChanged;

    /// <summary>Starts the background events stream. Safe to call more than once.</summary>
    void StartEvents();

    Task<IReadOnlyList<DockerContainerState>> ListContainersAsync(
        string? composeProject = null,
        CancellationToken cancellationToken = default);

    Task<DockerContainerState?> InspectAsync(
        string containerId,
        CancellationToken cancellationToken = default);

    /// <summary>Follows container output. <paramref name="tail"/> bounds the replay on attach.</summary>
    IAsyncEnumerable<DockerLogEntry> StreamLogsAsync(
        string containerId,
        int tail = 500,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<DockerStatsSample> StreamStatsAsync(
        string containerId,
        CancellationToken cancellationToken = default);
}
