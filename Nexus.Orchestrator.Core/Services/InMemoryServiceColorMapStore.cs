namespace Nexus.Orchestrator.Core.Services;

/// <summary>
/// In-memory color map, used by tests and as a fallback when the settings file cannot be
/// created (the app still gets stable colors for the current session).
/// </summary>
public sealed class InMemoryServiceColorMapStore : IServiceColorMapStore
{
    private readonly Dictionary<string, int> _slots = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, int> Load() =>
        new Dictionary<string, int>(_slots, StringComparer.OrdinalIgnoreCase);

    public void Save(IReadOnlyDictionary<string, int> slots)
    {
        ArgumentNullException.ThrowIfNull(slots);

        _slots.Clear();
        foreach (var (serviceId, slot) in slots)
        {
            _slots[serviceId] = slot;
        }
    }
}
