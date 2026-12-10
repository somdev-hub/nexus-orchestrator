using System.Text.Json.Serialization;

namespace Nexus.Orchestrator.Core.Models;

/// <summary>
/// Root configuration document (services.json).
/// </summary>
public sealed class OrchestratorConfig
{
    /// <summary>
    /// Absolute path to the repository that contains the services.
    /// Supports environment variables, for example "%NEXUS_REPO%".
    /// </summary>
    public string? RepoRoot { get; set; }

    /// <summary>
    /// Named groups of service ids. The special value "*" expands to every service.
    /// </summary>
    public Dictionary<string, List<string>> Profiles { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public List<ServiceDefinition> Services { get; set; } = new();

    /// <summary>Resolved absolute repo root, populated by ConfigLoader.</summary>
    [JsonIgnore]
    public string? ResolvedRepoRoot { get; set; }

    public IReadOnlyList<string> ExpandProfile(string profileName)
    {
        if (!Profiles.TryGetValue(profileName, out var ids) || ids is null)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>();
        foreach (var id in ids)
        {
            if (id == "*")
            {
                result.AddRange(Services.Select(s => s.Id));
            }
            else
            {
                result.Add(id);
            }
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
