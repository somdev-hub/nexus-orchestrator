using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Services;

/// <summary>One service entry from <c>docker compose config --format json</c>.</summary>
public sealed record ComposeServiceEntry(
    string Name,
    string? Image,
    IReadOnlyList<string> DependsOn,
    IReadOnlyList<int> PublishedPorts,
    IReadOnlyList<string> Profiles,
    string? HealthCheck,
    IReadOnlyDictionary<string, string> Labels)
{
    /// <summary>True when a dependency uses <c>condition: service_healthy</c>.</summary>
    public bool WaitsForHealthyDependency { get; init; }
}

/// <summary>Normalized view of a compose file, used to enrich the service catalog.</summary>
public sealed record ComposeProject(
    string Name,
    string ComposeFile,
    IReadOnlyList<ComposeServiceEntry> Services);

/// <summary>
/// Compose operations through the CLI, which is what handles dependency order, profiles and
/// the compose file itself. Implemented in Phase 2; the interface is defined now so the
/// Docker runtime layer and the catalog have a stable contract.
/// </summary>
public interface IComposeService
{
    Task<ComposeProject> ReadConfigAsync(
        string composeFile,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default);

    Task<ProcessRunResult> UpAsync(
        string composeFile,
        IEnumerable<string> services,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default);

    Task<ProcessRunResult> StopAsync(
        string composeFile,
        IEnumerable<string> services,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default);

    Task<ProcessRunResult> RestartAsync(
        string composeFile,
        IEnumerable<string> services,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default);
}
