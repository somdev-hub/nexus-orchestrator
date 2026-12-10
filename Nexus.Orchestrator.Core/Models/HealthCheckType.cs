using System.Text.Json.Serialization;

namespace Nexus.Orchestrator.Core.Models;

public enum HealthCheckType
{
    [JsonStringEnumMemberName("none")]
    None,

    [JsonStringEnumMemberName("http")]
    Http,

    [JsonStringEnumMemberName("tcp")]
    Tcp
}
