using System.Collections.Concurrent;

namespace Nexus.Orchestrator.Core.Logs;

/// <summary>
/// Read model of captured output: one bounded ring buffer per service plus a merged,
/// timestamp-ordered view. Writers call <see cref="Append"/> from the pipeline thread;
/// readers receive immutable snapshots. Bounded memory is the whole point: a noisy service
/// evicts its oldest lines instead of growing without limit.
/// </summary>
public sealed class LogStore
{
    /// <summary>Default per-service capacity. Configurable through settings (Phase 3+).</summary>
    public const int DefaultPerServiceCapacity = 5_000;

    private readonly ConcurrentDictionary<string, LogRingBuffer> _buffers =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, LogStatsCounter> _stats =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, LogLevelTimeline> _timelines =
        new(StringComparer.OrdinalIgnoreCase);

    public LogStore(int perServiceCapacity = DefaultPerServiceCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(perServiceCapacity);
        PerServiceCapacity = perServiceCapacity;
    }

    public int PerServiceCapacity { get; }

    public IReadOnlyCollection<string> ServiceIds => _buffers.Keys.ToArray();

    /// <summary>Lines evicted by the per-service ring buffers so far.</summary>
    public long DroppedCount => _buffers.Values.Sum(buffer => buffer.DroppedCount);

    /// <summary>Lines currently retained across all services.</summary>
    public int TotalLineCount => _buffers.Values.Sum(buffer => buffer.Count);

    public void Append(LogLine line)
    {
        ArgumentNullException.ThrowIfNull(line);

        _buffers
            .GetOrAdd(line.ServiceId, _ => new LogRingBuffer(PerServiceCapacity))
            .Add(line);

        _stats
            .GetOrAdd(line.ServiceId, _ => new LogStatsCounter())
            .Observe(line);

        _timelines
            .GetOrAdd(line.ServiceId, _ => new LogLevelTimeline())
            .Observe(line, DateTimeOffset.UtcNow);
    }

    public IReadOnlyList<LogLine> GetServiceSnapshot(string serviceId) =>
        _buffers.TryGetValue(serviceId, out var buffer)
            ? buffer.Snapshot()
            : Array.Empty<LogLine>();

    /// <summary>
    /// Merged view ordered by timestamp, capped to the newest <paramref name="maxLines"/>
    /// lines. Merges only the tails of each buffer, so the cost is O(maxLines * services)
    /// rather than a full sort of every retained line.
    /// </summary>
    public IReadOnlyList<LogLine> GetMergedSnapshot(int maxLines = DefaultPerServiceCapacity)
    {
        if (maxLines <= 0)
        {
            return Array.Empty<LogLine>();
        }

        var tails = _buffers.Values
            .Select(buffer => buffer.TakeLast(maxLines))
            .Where(tail => tail.Count > 0)
            .ToList();

        if (tails.Count == 0)
        {
            return Array.Empty<LogLine>();
        }

        if (tails.Count == 1)
        {
            return tails[0];
        }

        // K-way merge from the newest end: pick the largest timestamp head, walk backwards,
        // stop after maxLines, then reverse into ascending order.
        var positions = new int[tails.Count];
        for (var i = 0; i < tails.Count; i++)
        {
            positions[i] = tails[i].Count - 1;
        }

        var result = new List<LogLine>(Math.Min(maxLines, tails.Sum(tail => tail.Count)));

        while (result.Count < maxLines)
        {
            var best = -1;
            for (var i = 0; i < tails.Count; i++)
            {
                if (positions[i] < 0)
                {
                    continue;
                }

                if (best < 0 ||
                    tails[i][positions[i]].Timestamp > tails[best][positions[best]].Timestamp)
                {
                    best = i;
                }
            }

            if (best < 0)
            {
                break;
            }

            result.Add(tails[best][positions[best]]);
            positions[best]--;
        }

        result.Reverse();
        return result;
    }

    /// <summary>Rolling 60-second error/warning counts, or <c>null</c> when nothing was seen yet.</summary>
    public LogStatsSnapshot? GetStats(string serviceId) =>
        _stats.TryGetValue(serviceId, out var counter)
            ? counter.Snapshot(DateTimeOffset.UtcNow)
            : null;

    /// <summary>
    /// Rolling severity histogram for one service. Services that never produced a line get an
    /// all-zero window so the UI can still draw a time axis.
    /// </summary>
    public LogLevelTimelineSnapshot GetLevelTimeline(string serviceId, DateTimeOffset? now = null)
    {
        var timestamp = now ?? DateTimeOffset.UtcNow;

        return _timelines.TryGetValue(serviceId, out var timeline)
            ? timeline.Snapshot(timestamp)
            : LogLevelTimeline.Empty(timestamp);
    }

    public void Clear(string serviceId)
    {
        if (_buffers.TryGetValue(serviceId, out var buffer))
        {
            buffer.Clear();
        }

        if (_stats.TryGetValue(serviceId, out var stats))
        {
            stats.Reset();
        }

        if (_timelines.TryGetValue(serviceId, out var timeline))
        {
            timeline.Reset();
        }
    }

    public void ClearAll()
    {
        foreach (var buffer in _buffers.Values)
        {
            buffer.Clear();
        }

        foreach (var stats in _stats.Values)
        {
            stats.Reset();
        }

        foreach (var timeline in _timelines.Values)
        {
            timeline.Reset();
        }
    }
}
