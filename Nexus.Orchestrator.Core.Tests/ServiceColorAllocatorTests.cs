using Nexus.Orchestrator.Core.Services;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class ServiceColorAllocatorTests
{
    [Fact]
    public void Fnv1a_matches_the_published_test_vectors()
    {
        Assert.Equal(0xe40c292cu, ServiceColorAllocator.Fnv1aHash("a"));
        Assert.Equal(0xbf9cf968u, ServiceColorAllocator.Fnv1aHash("foobar"));
    }

    [Fact]
    public void A_single_service_gets_the_same_slot_in_every_process_lifetime()
    {
        // Two independent allocators emulate two app runs: no persisted map yet, so the slot
        // must be derived from the id alone (never string.GetHashCode, which is randomized).
        var first = new ServiceColorAllocator(new InMemoryServiceColorMapStore());
        var second = new ServiceColorAllocator(new InMemoryServiceColorMapStore());

        var slot = first.GetSlot("iam");

        Assert.InRange(slot, 0, ServiceColorAllocator.PaletteSize - 1);
        Assert.Equal(slot, second.GetSlot("iam"));
    }

    [Fact]
    public void Assignments_are_spread_evenly_over_the_palette()
    {
        var allocator = new ServiceColorAllocator(new InMemoryServiceColorMapStore());
        var ids = Enumerable.Range(0, 7).Select(index => $"svc-{index}").ToArray();

        allocator.EnsureSlots(ids);

        var usage = new int[ServiceColorAllocator.PaletteSize];
        foreach (var id in ids)
        {
            usage[allocator.GetSlot(id)]++;
        }

        // Least-used-first means the only possible imbalance is a single extra hit.
        Assert.Equal(1, usage.Max() - usage.Min());
        Assert.Equal(7, usage.Sum());
    }

    [Fact]
    public void Every_service_gets_a_distinct_slot_until_the_palette_is_exhausted()
    {
        var allocator = new ServiceColorAllocator(new InMemoryServiceColorMapStore());
        var ids = Enumerable.Range(0, ServiceColorAllocator.PaletteSize)
            .Select(index => $"svc-{index}")
            .ToArray();

        allocator.EnsureSlots(ids);

        var slots = ids.Select(allocator.GetSlot).ToArray();
        Assert.Equal(ServiceColorAllocator.PaletteSize, slots.Distinct().Count());
    }

    [Fact]
    public void Slots_survive_a_restart_through_the_persisted_map()
    {
        var store = new InMemoryServiceColorMapStore();
        var allocator = new ServiceColorAllocator(store);
        allocator.EnsureSlots(new[] { "iam", "core", "pms", "keycloak" });

        var before = Pairs(allocator.Snapshot());

        var restarted = new ServiceColorAllocator(store);
        restarted.EnsureSlots(new[] { "iam", "core", "pms", "keycloak" });

        Assert.Equal(before, Pairs(restarted.Snapshot()));
    }

    [Fact]
    public void EnsureSlots_is_order_independent()
    {
        var ascending = new ServiceColorAllocator(new InMemoryServiceColorMapStore());
        ascending.EnsureSlots(new[] { "alpha", "bravo", "charlie" });

        var descending = new ServiceColorAllocator(new InMemoryServiceColorMapStore());
        descending.EnsureSlots(new[] { "charlie", "bravo", "alpha" });

        Assert.Equal(Pairs(ascending.Snapshot()), Pairs(descending.Snapshot()));
    }

    [Fact]
    public void EnsureSlots_ignores_blank_and_duplicate_ids()
    {
        var allocator = new ServiceColorAllocator(new InMemoryServiceColorMapStore());

        allocator.EnsureSlots(new[] { "iam", "IAM", " ", string.Empty });

        Assert.Single(allocator.Snapshot());
        Assert.True(allocator.Snapshot().ContainsKey("IAM"));
    }

    [Fact]
    public void A_user_override_wins_and_is_persisted()
    {
        var store = new InMemoryServiceColorMapStore();
        var allocator = new ServiceColorAllocator(store);

        allocator.SetSlot("iam", 3);

        Assert.Equal(3, allocator.GetSlot("iam"));
        Assert.Equal(3, store.Load()["iam"]);
        Assert.Equal(3, new ServiceColorAllocator(store).GetSlot("iam"));
    }

    [Fact]
    public void Out_of_range_overrides_wrap_instead_of_crashing()
    {
        var allocator = new ServiceColorAllocator(new InMemoryServiceColorMapStore());

        allocator.SetSlot("iam", 8);

        Assert.Equal(2, allocator.GetSlot("iam"));
    }

    [Fact]
    public void Corrupt_persisted_entries_are_repaired_instead_of_trusted()
    {
        var store = new PreloadedColorMapStore(new Dictionary<string, int>
        {
            ["valid"] = 2,
            ["too-big"] = 9,
            ["negative"] = -1
        });

        var allocator = new ServiceColorAllocator(store);

        Assert.Equal(2, allocator.GetSlot("valid"));
        Assert.InRange(allocator.GetSlot("too-big"), 0, ServiceColorAllocator.PaletteSize - 1);
        Assert.InRange(allocator.GetSlot("negative"), 0, ServiceColorAllocator.PaletteSize - 1);
    }

    [Fact]
    public void Forget_removes_the_service_from_the_persisted_map()
    {
        var store = new InMemoryServiceColorMapStore();
        var allocator = new ServiceColorAllocator(store);
        allocator.GetSlot("iam");

        allocator.Forget("iam");

        Assert.False(allocator.Snapshot().ContainsKey("iam"));
        Assert.False(store.Load().ContainsKey("iam"));
    }

    [Fact]
    public void A_failing_store_does_not_break_allocation()
    {
        var allocator = new ServiceColorAllocator(new ThrowingColorMapStore());

        var slot = allocator.GetSlot("iam");

        Assert.InRange(slot, 0, ServiceColorAllocator.PaletteSize - 1);
    }

    private static string[] Pairs(IReadOnlyDictionary<string, int> slots) =>
        slots
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}={pair.Value}")
            .ToArray();

    private sealed class PreloadedColorMapStore : IServiceColorMapStore
    {
        private readonly Dictionary<string, int> _slots;

        public PreloadedColorMapStore(Dictionary<string, int> slots) => _slots = slots;

        public IReadOnlyDictionary<string, int> Load() => _slots;

        public void Save(IReadOnlyDictionary<string, int> slots)
        {
        }
    }

    private sealed class ThrowingColorMapStore : IServiceColorMapStore
    {
        public IReadOnlyDictionary<string, int> Load() =>
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public void Save(IReadOnlyDictionary<string, int> slots) =>
            throw new IOException("The disk is full.");
    }
}
