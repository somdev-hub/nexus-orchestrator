using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Models;

/// <summary>
/// Declarative definition of one orchestrated target. Loaded from services.json.
/// </summary>
public sealed class ServiceDefinition
{
    public string Id { get; set; } = string.Empty;

    /// <summary>Display name. Falls back to <see cref="Id"/> when omitted.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>UI grouping, for example "backend", "frontend", "infrastructure".</summary>
    public string? Group { get; set; }

    public ServiceKind Kind { get; set; } = ServiceKind.Process;

    /// <summary>Executable or .cmd/.bat/.ps1 shim name. Resolved through PATH + PATHEXT.</summary>
    public string? Command { get; set; }

    public List<string> Args { get; set; } = new();

    /// <summary>Optional alternative stop command (Docker uses `compose stop`).</summary>
    public string? StopCommand { get; set; }

    public List<string> StopArgs { get; set; } = new();

    /// <summary>Working directory, supports the {repoRoot} token. Relative paths resolve against repoRoot.</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>Optional .env file, relative to repoRoot. Values are merged into the process environment.</summary>
    public string? EnvFile { get; set; }

    /// <summary>Explicit environment overrides. These win over values from <see cref="EnvFile"/>.</summary>
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<int> Ports { get; set; } = new();

    public HealthDefinition? Health { get; set; }

    /// <summary>Regex that marks the service ready as soon as it appears in the logs.</summary>
    public string? StartupLogPattern { get; set; }

    [JsonIgnore]
    public Regex? StartupLogRegex { get; set; }

    public List<string> DependsOn { get; set; } = new();

    public bool AutoStart { get; set; } = true;

    public int StartTimeoutSeconds { get; set; } = 120;

    public int StopTimeoutSeconds { get; set; } = 15;

    public RestartOptions Restart { get; set; } = new();

    /// <summary>URL opened by the "Open in browser" action.</summary>
    public string? OpenUrl { get; set; }

    /// <summary>Optional preset: spring-boot-run, jar, npm-dev. Informational for v1.</summary>
    public string? RunMode { get; set; }

    /// <summary>
    /// Optional telemetry node. <c>null</c> means "use defaults", which is also why it is not
    /// serialized back on save: the node only appears once the user (or an editor) sets it.
    /// </summary>
    public TelemetryDefinition? Telemetry { get; set; }

    // ---- Runtime fields, populated by ConfigLoader. Never serialized. ----

    [JsonIgnore]
    public string? ResolvedWorkingDirectory { get; set; }

    [JsonIgnore]
    public string? ResolvedEnvFile { get; set; }

    /// <summary>Environment file values merged with <see cref="Env"/> (explicit values win).</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string> EffectiveEnvironment { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsRunnable => Kind is ServiceKind.Process or ServiceKind.Docker;
}
