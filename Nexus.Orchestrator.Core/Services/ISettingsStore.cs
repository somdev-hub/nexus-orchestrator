namespace Nexus.Orchestrator.Core.Services;

/// <summary>Read/write access to the persisted settings document.</summary>
public interface ISettingsStore
{
    OrchestratorSettings Current { get; }

    /// <summary>Full path of the backing file, for diagnostics and "open location".</summary>
    string Location { get; }

    /// <summary>Writes the current settings atomically. Never throws for IO problems.</summary>
    void Save();

    /// <summary>Re-reads from disk, replacing <see cref="Current"/>.</summary>
    void Reload();
}

/// <summary>
/// Persistence for the service identity color map. Kept separate so the allocator can be
/// tested without a file and the settings document stays the single source of truth.
/// </summary>
public interface IServiceColorMapStore
{
    IReadOnlyDictionary<string, int> Load();

    void Save(IReadOnlyDictionary<string, int> slots);
}
