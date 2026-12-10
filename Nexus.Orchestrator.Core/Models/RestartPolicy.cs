using System.Text.Json.Serialization;

namespace Nexus.Orchestrator.Core.Models;

public enum RestartPolicy
{
    [JsonStringEnumMemberName("never")]
    Never,

    [JsonStringEnumMemberName("on-failure")]
    OnFailure,

    [JsonStringEnumMemberName("always")]
    Always
}
