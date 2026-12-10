using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Configuration;

public sealed class ConfigLoadResult
{
    public OrchestratorConfig? Config { get; init; }

    public IReadOnlyList<ValidationIssue> Issues { get; init; } = Array.Empty<ValidationIssue>();

    public bool IsValid => Config is not null &&
                           Issues.All(issue => issue.Severity != ValidationSeverity.Error);

    public IEnumerable<ValidationIssue> Errors =>
        Issues.Where(issue => issue.Severity == ValidationSeverity.Error);

    public IEnumerable<ValidationIssue> Warnings =>
        Issues.Where(issue => issue.Severity == ValidationSeverity.Warning);

    public static ConfigLoadResult Failed(params ValidationIssue[] issues) =>
        new() { Issues = issues };
}
