using System.Diagnostics;
using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Services;

/// <summary>
/// Runs one-shot CLI commands (docker compose up/stop, docker start, ...). Abstracted so the
/// compose and container layers can be tested without spawning docker.
/// </summary>
public interface IProcessRunner
{
    Task<ProcessRunResult> RunAsync(
        string serviceId,
        string command,
        IEnumerable<string> args,
        string? workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

/// <summary>Default <see cref="IProcessRunner"/>: delegates to <see cref="ProcessManager"/>.</summary>
public sealed class ProcessManagerRunner : IProcessRunner
{
    private readonly ProcessManager _manager;

    public ProcessManagerRunner(ProcessManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;
    }

    public Task<ProcessRunResult> RunAsync(
        string serviceId,
        string command,
        IEnumerable<string> args,
        string? workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        _manager.RunToCompletionAsync(
            serviceId,
            command,
            args,
            workingDirectory,
            environment,
            timeout,
            cancellationToken);
}
