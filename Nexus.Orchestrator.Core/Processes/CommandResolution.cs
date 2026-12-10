namespace Nexus.Orchestrator.Core.Processes;

/// <summary>
/// The result of resolving a configured command to something CreateProcess can launch.
/// </summary>
public sealed record CommandResolution(string FileName, string Arguments, string? Error)
{
    /// <summary>Absolute path of the resolved script/executable, when found.</summary>
    public string? ResolvedPath { get; init; }

    public bool Succeeded => Error is null && !string.IsNullOrEmpty(FileName);

    public static CommandResolution Fail(string error) => new(string.Empty, string.Empty, error);
}
