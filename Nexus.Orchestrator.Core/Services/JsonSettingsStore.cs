using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Nexus.Orchestrator.Core.Services;

/// <summary>
/// JSON settings store. Writes go to a temporary file in the same folder and are then moved
/// over the target, so a crash mid-write cannot leave a half-written document behind. A
/// corrupt file is renamed to <c>*.bad-*</c> and defaults are used instead of failing startup.
/// </summary>
public sealed class JsonSettingsStore : ISettingsStore, IServiceColorMapStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    private readonly object _gate = new();
    private readonly ILogger<JsonSettingsStore>? _log;
    private OrchestratorSettings _settings;

    public JsonSettingsStore(string path, ILogger<JsonSettingsStore>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        Location = Path.GetFullPath(path);
        _log = log;
        _settings = LoadOrCreate();
    }

    public OrchestratorSettings Current => _settings;

    public string Location { get; }

    public void Save()
    {
        lock (_gate)
        {
            try
            {
                var directory = Path.GetDirectoryName(Location);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                _settings.Normalize();

                var json = JsonSerializer.Serialize(_settings, JsonOptions);
                var temporary = Location + ".tmp";
                File.WriteAllText(temporary, json);
                File.Move(temporary, Location, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Settings are a convenience; never block the app because they could not be saved.
                _log?.LogWarning(ex, "Could not save settings to {Location}.", Location);
            }
        }
    }

    public void Reload()
    {
        lock (_gate)
        {
            _settings = LoadOrCreate();
        }
    }

    IReadOnlyDictionary<string, int> IServiceColorMapStore.Load() =>
        new Dictionary<string, int>(Current.ServiceColorSlots, StringComparer.OrdinalIgnoreCase);

    void IServiceColorMapStore.Save(IReadOnlyDictionary<string, int> slots)
    {
        lock (_gate)
        {
            _settings.ServiceColorSlots = slots
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        }

        Save();
    }

    private OrchestratorSettings LoadOrCreate()
    {
        if (!File.Exists(Location))
        {
            return new OrchestratorSettings();
        }

        try
        {
            var json = File.ReadAllText(Location);
            var loaded = JsonSerializer.Deserialize<OrchestratorSettings>(json, JsonOptions);

            if (loaded is null)
            {
                throw new JsonException("The settings document is empty.");
            }

            return loaded.Normalize();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning(ex, "Settings at {Location} could not be read; starting from defaults.", Location);
            QuarantineBadFile();
            return new OrchestratorSettings();
        }
    }

    private void QuarantineBadFile()
    {
        try
        {
            var backup = $"{Location}.bad-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Move(Location, backup, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogDebug(ex, "Could not move the unreadable settings file aside.");
        }
    }
}
