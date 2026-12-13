using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Services;

namespace Nexus.Orchestrator.Core.Docker;

/// <summary>How a <c>kind: docker</c> service definition reaches Docker on the command line.</summary>
public sealed record ComposeInvocation(
    string? ComposeFile,
    string? WorkingDirectory,
    string? ProjectDirectory,
    string? ProjectName,
    string? ContainerName)
{
    public bool IsCompose => ComposeFile is not null;
}

/// <summary>
/// Resolves which container backs an orchestrator service. Matching is label-first
/// (<c>com.docker.compose.project/service</c>), never a guess based on container name alone,
/// except when the definition names the container explicitly.
/// </summary>
public static class ContainerTargetResolver
{
    public const string ProjectLabel = "com.docker.compose.project";
    public const string ServiceLabel = "com.docker.compose.service";

    /// <summary>
    /// Extracts the compose file / working directory / container name from the definition's
    /// existing start command, so services.json keeps working without a new schema.
    /// </summary>
    public static ComposeInvocation? ParseInvocation(
        ServiceDefinition definition,
        string? workspaceRoot = null)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var args = definition.Args ?? new List<string>();
        var composeIndex = IndexOf(args, "compose");
        var workingDirectory = ResolveWorkingDirectory(definition, workspaceRoot);

        if (composeIndex >= 0)
        {
            string? file = null;
            string? projectDirectory = null;
            string? projectName = null;

            for (var index = composeIndex + 1; index < args.Count; index++)
            {
                var argument = args[index];
                var hasValue = index + 1 < args.Count;

                if (argument is "-f" or "--file" && hasValue)
                {
                    file = args[++index];
                }
                else if (argument == "--project-directory" && hasValue)
                {
                    projectDirectory = args[++index];
                }
                else if (argument is "-p" or "--project-name" && hasValue)
                {
                    projectName = args[++index];
                }
            }

            if (string.IsNullOrWhiteSpace(file))
            {
                return new ComposeInvocation(null, workingDirectory, projectDirectory, projectName, null);
            }

            var fullFile = Path.IsPathRooted(file)
                ? file
                : Path.GetFullPath(Path.Combine(workingDirectory ?? Environment.CurrentDirectory, file));

            return new ComposeInvocation(
                fullFile,
                workingDirectory,
                projectDirectory,
                projectName,
                ReadContainerName(args));
        }

        // `docker run ... --name <container>` has no compose project; the name is the identity.
        var runIndex = IndexOf(args, "run");
        return runIndex >= 0
            ? new ComposeInvocation(null, workingDirectory, null, null, ReadContainerName(args))
            : null;
    }

    /// <summary>
    /// Picks the container for a service. <paramref name="containers"/> is the full list from the
    /// engine, including stopped ones. Returns <c>null</c> when nothing matches unambiguously.
    /// </summary>
    public static ContainerTarget? Resolve(
        ServiceDefinition definition,
        ComposeInvocation? invocation,
        IReadOnlyList<DockerContainerState> containers)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(containers);

        var explicitName = definition.Telemetry?.DockerContainer;
        if (string.IsNullOrWhiteSpace(explicitName))
        {
            explicitName = invocation?.ContainerName;
        }

        if (!string.IsNullOrWhiteSpace(explicitName))
        {
            var named = containers.FirstOrDefault(container =>
                string.Equals(container.Name, explicitName, StringComparison.OrdinalIgnoreCase) ||
                container.ContainerId.StartsWith(explicitName, StringComparison.OrdinalIgnoreCase));

            if (named is not null)
            {
                return ToTarget(definition, named);
            }
        }

        // The compose service name conventionally equals the orchestrator service id.
        var byService = containers
            .Where(container => string.Equals(
                container.ComposeService,
                definition.Id,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (byService.Length == 1)
        {
            return ToTarget(definition, byService[0]);
        }

        if (byService.Length > 1)
        {
            var projectName = invocation?.ProjectName;
            var scoped = byService.FirstOrDefault(container =>
                string.Equals(container.ComposeProject, projectName, StringComparison.OrdinalIgnoreCase));

            return ToTarget(definition, scoped ?? byService[0]);
        }

        // Last resort: a unique container publishing the service's first port.
        if (definition.Ports.Count > 0)
        {
            var port = definition.Ports[0];
            var byPort = containers
                .Where(container => container.PublishedPorts.Contains(port))
                .ToArray();

            if (byPort.Length == 1)
            {
                return ToTarget(definition, byPort[0]);
            }
        }

        return null;
    }

    /// <summary>Builds a target for an explicitly known container (used after a start).</summary>
    public static ContainerTarget ToTarget(ServiceDefinition definition, DockerContainerState container)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(container);

        return new ContainerTarget(
            definition.Id,
            container.ContainerId,
            container.Name,
            container.ComposeProject,
            container.ComposeService,
            container.PublishedPorts);
    }

    /// <summary>
    /// Names of compose dependencies that are not healthy/running yet. Returns an empty list
    /// when the metadata is missing, so a missing config never blocks a start.
    /// </summary>
    public static IReadOnlyList<string> ComputeWaitingOn(
        ContainerTarget target,
        ComposeProject? project,
        IReadOnlyList<DockerContainerState> containers)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(containers);

        if (project is null || project.Services.Count == 0 || target.ComposeService is null)
        {
            return Array.Empty<string>();
        }

        var entry = project.Services.FirstOrDefault(service =>
            string.Equals(service.Name, target.ComposeService, StringComparison.OrdinalIgnoreCase));

        if (entry is null || entry.DependsOn.Count == 0)
        {
            return Array.Empty<string>();
        }

        var waiting = new List<string>();

        foreach (var dependency in entry.DependsOn)
        {
            var container = containers.FirstOrDefault(candidate =>
                string.Equals(candidate.ComposeProject, target.ComposeProject, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.ComposeService, dependency, StringComparison.OrdinalIgnoreCase));

            if (container is null || !container.IsRunning)
            {
                waiting.Add(dependency);
                continue;
            }

            if (entry.WaitsForHealthyDependency &&
                (container.IsUnhealthy ||
                 string.Equals(container.HealthStatus, "starting", StringComparison.OrdinalIgnoreCase)))
            {
                waiting.Add(dependency);
            }
        }

        return waiting;
    }

    private static string? ReadContainerName(IReadOnlyList<string> args)
    {
        for (var index = 0; index < args.Count; index++)
        {
            if (args[index] == "--name" && index + 1 < args.Count)
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private static string? ResolveWorkingDirectory(ServiceDefinition definition, string? workspaceRoot)
    {
        if (!string.IsNullOrWhiteSpace(definition.ResolvedWorkingDirectory))
        {
            return definition.ResolvedWorkingDirectory;
        }

        if (string.IsNullOrWhiteSpace(definition.WorkingDirectory))
        {
            return workspaceRoot;
        }

        var directory = definition.WorkingDirectory;
        if (workspaceRoot is not null)
        {
            directory = directory.Replace("{repoRoot}", workspaceRoot, StringComparison.OrdinalIgnoreCase);
        }

        return Path.IsPathRooted(directory)
            ? directory
            : Path.GetFullPath(Path.Combine(workspaceRoot ?? Environment.CurrentDirectory, directory));
    }

    private static int IndexOf(IReadOnlyList<string> args, string value)
    {
        for (var index = 0; index < args.Count; index++)
        {
            if (string.Equals(args[index], value, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }
}

/// <summary>The container (and optionally its compose identity) backing one service.</summary>
public sealed record ContainerTarget(
    string ServiceId,
    string ContainerId,
    string ContainerName,
    string? ComposeProject,
    string? ComposeService,
    IReadOnlyList<int> PublishedPorts);
