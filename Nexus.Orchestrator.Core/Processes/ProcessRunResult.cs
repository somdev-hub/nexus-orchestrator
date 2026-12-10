namespace Nexus.Orchestrator.Core.Processes;

public sealed record ProcessRunResult(bool Success, int ExitCode, string Output)
{
    public static ProcessRunResult Fail(string error) => new(false, -1, error);
}
