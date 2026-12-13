using Nexus.Orchestrator.Core.Docker;
using Nexus.Orchestrator.Core.Processes;
using Nexus.Orchestrator.Core.Services;

namespace Nexus.Orchestrator.Core.Docker;

/// <summary>
/// Compose operations through the Docker CLI. The CLI is deliberately kept for compose: it owns
/// dependency ordering, <c>depends_on</c> conditions, profiles and the compose file format. The
/// Engine API is used for everything that needs live state (events, inspect, logs, stats).
/// </summary>
public sealed class ComposeCliService : IComposeService
{
    private static readonly TimeSpan ConfigTimeout = TimeSpan.FromSeconds(20);

    private readonly IProcessRunner _runner;
    private readonly string _dockerCommand;
    private readonly string _serviceId;

    public ComposeCliService(
        IProcessRunner runner,
        string dockerCommand = "docker",
        string serviceId = "docker-compose")
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentException.ThrowIfNullOrWhiteSpace(dockerCommand);

        _runner = runner;
        _dockerCommand = dockerCommand;
        _serviceId = serviceId;
    }

    public async Task<ComposeProject> ReadConfigAsync(
        string composeFile,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(composeFile);

        var directory = ResolveDirectory(composeFile, workingDirectory);

        // Compose names the project after the directory of the first --file (unless -p is
        // given). That is the identity the container labels carry, so the fallback must match.
        var projectName = GuessProjectName(Path.GetDirectoryName(Path.GetFullPath(composeFile)) ?? directory);

        var arguments = new List<string>
        {
            "compose",
            "--file", composeFile,
            "config",
            "--format", "json"
        };

        var result = await _runner
            .RunAsync(
                _serviceId,
                _dockerCommand,
                arguments,
                directory,
                environment: null,
                ConfigTimeout,
                cancellationToken)
            .ConfigureAwait(false);

        if (!result.Success || string.IsNullOrWhiteSpace(result.Output))
        {
            return ComposeConfigParser.Parse(composeFile, projectName, string.Empty);
        }

        var json = ExtractJson(result.Output);
        return ComposeConfigParser.Parse(composeFile, projectName, json);
    }

    public Task<ProcessRunResult> UpAsync(
        string composeFile,
        IEnumerable<string> services,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default) =>
        RunComposeAsync("up", composeFile, services, workingDirectory, cancellationToken, "-d");

    public Task<ProcessRunResult> StopAsync(
        string composeFile,
        IEnumerable<string> services,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default) =>
        RunComposeAsync("stop", composeFile, services, workingDirectory, cancellationToken);

    public Task<ProcessRunResult> RestartAsync(
        string composeFile,
        IEnumerable<string> services,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default) =>
        RunComposeAsync("restart", composeFile, services, workingDirectory, cancellationToken);

    private Task<ProcessRunResult> RunComposeAsync(
        string action,
        string composeFile,
        IEnumerable<string> services,
        string? workingDirectory,
        CancellationToken cancellationToken,
        params string[] actionFlags)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(composeFile);

        var directory = ResolveDirectory(composeFile, workingDirectory);

        var arguments = new List<string>
        {
            "compose",
            "--file", composeFile,
            action
        };

        arguments.AddRange(actionFlags);

        var targets = services
            .Where(service => !string.IsNullOrWhiteSpace(service))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        arguments.AddRange(targets);

        return _runner.RunAsync(
            _serviceId,
            _dockerCommand,
            arguments,
            directory,
            environment: null,
            TimeSpan.FromSeconds(120),
            cancellationToken);
    }

    private static string ResolveDirectory(string composeFile, string? workingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            return Path.GetFullPath(workingDirectory);
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(composeFile));
        return string.IsNullOrWhiteSpace(directory) ? Environment.CurrentDirectory : directory;
    }

    /// <summary>
    /// Compose normalises the project name from the directory: lower case, characters outside
    /// [a-z0-9_-] dropped. Used only as a fallback when the config command cannot run.
    /// </summary>
    public static string GuessProjectName(string directory)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        if (string.IsNullOrWhiteSpace(name))
        {
            return "default";
        }

        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var character in name.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(character) || character is '_' or '-')
            {
                builder.Append(character);
            }
        }

        return builder.Length == 0 ? "default" : builder.ToString();
    }

    /// <summary>
    /// Strips warnings the CLI may print before the JSON document ("time=... level=warning").
    /// </summary>
    private static string ExtractJson(string output)
    {
        var start = output.IndexOf('{');
        var end = output.LastIndexOf('}');

        return start >= 0 && end > start ? output[start..(end + 1)] : output;
    }
}
