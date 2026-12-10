using System.Text.Json.Serialization;

namespace Nexus.Orchestrator.Core.Models;

/// <summary>
/// How the orchestrator treats a target.
/// </summary>
public enum ServiceKind
{
    /// <summary>A child process started and managed by the orchestrator.</summary>
    [JsonStringEnumMemberName("process")]
    Process,

    /// <summary>A target whose lifetime is managed by Docker (for example Keycloak).</summary>
    [JsonStringEnumMemberName("docker")]
    Docker,

    /// <summary>A remote or already-running endpoint that is monitored but never started.</summary>
    [JsonStringEnumMemberName("endpoint")]
    Endpoint
}
