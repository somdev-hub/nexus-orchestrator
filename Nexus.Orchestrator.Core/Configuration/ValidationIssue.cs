namespace Nexus.Orchestrator.Core.Configuration;

public enum ValidationSeverity
{
    Warning,
    Error
}

/// <summary>
/// A single problem found while loading or validating the configuration.
/// </summary>
public sealed record ValidationIssue(ValidationSeverity Severity, string Message, string? ServiceId = null)
{
    public static ValidationIssue Error(string message, string? serviceId = null) =>
        new(ValidationSeverity.Error, message, serviceId);

    public static ValidationIssue Warning(string message, string? serviceId = null) =>
        new(ValidationSeverity.Warning, message, serviceId);

    public override string ToString() =>
        ServiceId is null ? $"[{Severity}] {Message}" : $"[{Severity}] {ServiceId}: {Message}";
}
