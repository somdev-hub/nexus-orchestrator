using System.Text.Json;
using System.Text.Json.Serialization;
using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Configuration;

/// <summary>
/// Writes the workspace document back to disk. Only user-editable fields are serialized;
/// resolved paths, regexes, and merged environment values stay in memory.
/// </summary>
public static class ConfigWriter
{
    private static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();

    public static string Serialize(OrchestratorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var document = new ConfigDocument
        {
            ActiveWorkspace = config.ActiveWorkspace,
            TraceUiUrl = config.TraceUiUrl,
            Workspaces = config.Workspaces
        };

        return JsonSerializer.Serialize(document, SerializerOptions);
    }

    /// <summary>Writes atomically so a crash cannot leave a half-written services.json.</summary>
    public static void Save(OrchestratorConfig config, string path)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporaryPath = fullPath + ".tmp";
        File.WriteAllText(temporaryPath, Serialize(config));
        File.Move(temporaryPath, fullPath, overwrite: true);
    }

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    /// <summary>
    /// Shape written to disk. Keeping a dedicated document type prevents the legacy flat
    /// fields and runtime-only fields on <see cref="OrchestratorConfig"/> from leaking out.
    /// </summary>
    private sealed class ConfigDocument
    {
        public string? ActiveWorkspace { get; set; }

        public string? TraceUiUrl { get; set; }

        public List<WorkspaceDefinition> Workspaces { get; set; } = new();
    }
}
