using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Nexus.Orchestrator.Core.Models;

/// <summary>
/// Root configuration document (services.json).
/// </summary>
public sealed class OrchestratorConfig
{
    /// <summary>Id of the workspace selected on the Services tab.</summary>
    public string? ActiveWorkspace { get; set; }

    /// <summary>
    /// Base URL of the Jaeger UI, for example <c>http://localhost:16686</c>. When set, trace ids
    /// in logs become links and the Telemetry page shows an Open Jaeger action.
    /// </summary>
    public string? TraceUiUrl { get; set; }

    /// <summary>All workspaces defined by the document.</summary>
    public List<WorkspaceDefinition> Workspaces { get; set; } = new();

    // ---- Legacy (single-workspace) format. ConfigLoader converts it to a workspace. ----

    /// <summary>Legacy repository root; used to build a workspace when none are defined.</summary>
    public string? RepoRoot { get; set; }

    /// <summary>Legacy profile map, converted into the default workspace.</summary>
    public Dictionary<string, List<string>> Profiles { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Legacy flat service list, converted into the default workspace.</summary>
    public List<ServiceDefinition> Services { get; set; } = new();

    // ---- Active workspace, flattened by ConfigLoader/UseWorkspace. ----

    /// <summary>Resolved absolute root of the active workspace.</summary>
    [JsonIgnore]
    public string? ResolvedRepoRoot { get; set; }

    [JsonIgnore]
    public WorkspaceDefinition? ActiveWorkspaceDefinition { get; private set; }

    /// <summary>Calls <see cref="UseWorkspace"/> for the first workspace.</summary>
    public void UseFirstWorkspace()
    {
        if (Workspaces.Count > 0)
        {
            UseWorkspace(Workspaces[0].Id);
        }
    }

    /// <summary>
    /// Makes <paramref name="workspaceId"/> the active workspace and exposes its services and
    /// profiles through <see cref="Services"/>/<see cref="Profiles"/> for the engine and UI.
    /// </summary>
    public bool UseWorkspace(string workspaceId)
    {
        var workspace = Workspaces.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, workspaceId, StringComparison.OrdinalIgnoreCase));

        if (workspace is null)
        {
            return false;
        }

        ActiveWorkspace = workspace.Id;
        ActiveWorkspaceDefinition = workspace;
        Services = workspace.Services;
        Profiles = workspace.Profiles;
        ResolvedRepoRoot = workspace.ResolvedRoot;
        return true;
    }

    /// <summary>
    /// Named groups of service ids. The special value "*" expands to every service
    /// in the active workspace.
    /// </summary>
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
