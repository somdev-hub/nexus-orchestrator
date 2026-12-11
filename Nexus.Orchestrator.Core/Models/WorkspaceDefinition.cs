using System.Text.Json.Serialization;

namespace Nexus.Orchestrator.Core.Models;

/// <summary>
/// A named set of services that share a repository/root folder. The app can hold
/// several workspaces (for example one per product) and run them one at a time.
/// </summary>
public sealed class WorkspaceDefinition
{
    /// <summary>Stable identifier used by the config and the workspace switcher.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Display name, falls back to <see cref="Id"/> when omitted.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Root folder of the workspace. Relative paths resolve against the config file's
    /// directory; the <c>{repoRoot}</c> token in service paths resolves to this folder.
    /// </summary>
    public string? Root { get; set; }

    /// <summary>Named groups of service ids inside this workspace.</summary>
    public Dictionary<string, List<string>> Profiles { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public List<ServiceDefinition> Services { get; set; } = new();

    /// <summary>Resolved absolute root, populated by ConfigLoader. Never serialized.</summary>
    [JsonIgnore]
    public string? ResolvedRoot { get; set; }
}
