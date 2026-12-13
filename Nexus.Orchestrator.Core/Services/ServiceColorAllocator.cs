using Microsoft.Extensions.Logging;

namespace Nexus.Orchestrator.Core.Services;

/// <summary>
/// Assigns every service a stable identity color slot (section 5 of the redesign):
/// least-used slot first, ties broken by an FNV-1a hash of the service id, then persisted so
/// the same service keeps its color across runs. <c>string.GetHashCode()</c> is never used
/// because it is randomized per process.
/// </summary>
public sealed class ServiceColorAllocator
{
    public const int PaletteSize = 6;

    private readonly object _gate = new();
    private readonly Dictionary<string, int> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly IServiceColorMapStore _store;
    private readonly ILogger<ServiceColorAllocator>? _log;

    public ServiceColorAllocator(IServiceColorMapStore store, ILogger<ServiceColorAllocator>? log = null)
    {
        ArgumentNullException.ThrowIfNull(store);

        _store = store;
        _log = log;

        foreach (var (serviceId, slot) in store.Load())
        {
            if (string.IsNullOrWhiteSpace(serviceId) || slot < 0 || slot >= PaletteSize)
            {
                // Repair hand-edited or stale entries instead of trusting them.
                continue;
            }

            _slots[serviceId] = slot;
        }
    }

    /// <summary>Current id → slot map (a copy; safe to enumerate off-thread).</summary>
    public IReadOnlyDictionary<string, int> Snapshot()
    {
        lock (_gate)
        {
            return new Dictionary<string, int>(_slots, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Slot for one service, allocating and persisting it on first use.</summary>
    public int GetSlot(string serviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);

        lock (_gate)
        {
            if (_slots.TryGetValue(serviceId, out var existing))
            {
                return existing;
            }

            Assign(serviceId);
            Persist();
            return _slots[serviceId];
        }
    }

    /// <summary>
    /// Assigns slots to every service that does not have one yet. Ids are processed in a
    /// stable order so the result does not depend on catalog order.
    /// </summary>
    public void EnsureSlots(IEnumerable<string> serviceIds)
    {
        ArgumentNullException.ThrowIfNull(serviceIds);

        lock (_gate)
        {
            var changed = false;

            foreach (var serviceId in serviceIds
                         .Where(id => !string.IsNullOrWhiteSpace(id))
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .OrderBy(id => id, StringComparer.OrdinalIgnoreCase))
            {
                if (_slots.ContainsKey(serviceId))
                {
                    continue;
                }

                Assign(serviceId);
                changed = true;
            }

            if (changed)
            {
                Persist();
            }
        }
    }

    /// <summary>Explicit user override. Clamps to the palette bounds.</summary>
    public void SetSlot(string serviceId, int slot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        ArgumentOutOfRangeException.ThrowIfNegative(slot);

        lock (_gate)
        {
            _slots[serviceId] = slot % PaletteSize;
            Persist();
        }
    }

    /// <summary>Drops a service that was removed from the catalog.</summary>
    public void Forget(string serviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);

        lock (_gate)
        {
            if (_slots.Remove(serviceId))
            {
                Persist();
            }
        }
    }

    /// <summary>
    /// FNV-1a over UTF-16 code units. Deterministic across processes, unlike
    /// <see cref="string.GetHashCode()"/>.
    /// </summary>
    public static uint Fnv1aHash(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        const uint offsetBasis = 2166136261;
        const uint prime = 16777619;

        var hash = offsetBasis;
        foreach (var character in value)
        {
            hash ^= character;
            hash *= prime;
        }

        return hash;
    }

    private void Assign(string serviceId)
    {
        var usage = new int[PaletteSize];
        foreach (var slot in _slots.Values)
        {
            usage[slot]++;
        }

        var leastUsed = usage.Min();
        var candidates = Enumerable
            .Range(0, PaletteSize)
            .Where(slot => usage[slot] == leastUsed)
            .ToArray();

        var index = (int)(Fnv1aHash(serviceId) % (uint)candidates.Length);
        _slots[serviceId] = candidates[index];
    }

    private void Persist()
    {
        try
        {
            _store.Save(Snapshot());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning(ex, "Could not persist the service color map.");
        }
    }
}
