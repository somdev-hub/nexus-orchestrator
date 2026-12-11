using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Configuration;

/// <summary>
/// Mutations of a workspace catalog that keep the document valid afterwards.
/// </summary>
public static class WorkspaceEditor
{
    /// <summary>
    /// Removes a service, its profile memberships, and any <c>dependsOn</c> references
    /// pointing at it. Returns false when the service does not exist.
    /// </summary>
    public static bool RemoveService(WorkspaceDefinition workspace, string serviceId)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);

        var service = workspace.Services.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, serviceId, StringComparison.OrdinalIgnoreCase));

        if (service is null)
        {
            return false;
        }

        workspace.Services.Remove(service);

        foreach (var profile in workspace.Profiles.Keys.ToList())
        {
            workspace.Profiles[profile].RemoveAll(id =>
                string.Equals(id, serviceId, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var other in workspace.Services)
        {
            other.DependsOn.RemoveAll(id =>
                string.Equals(id, serviceId, StringComparison.OrdinalIgnoreCase));
        }

        return true;
    }
}
