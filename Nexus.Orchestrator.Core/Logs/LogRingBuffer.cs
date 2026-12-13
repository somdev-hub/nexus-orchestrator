namespace Nexus.Orchestrator.Core.Logs;

/// <summary>
/// Fixed-capacity, thread-safe ring buffer. Oldest lines are dropped first so a noisy
/// service cannot grow the UI's memory without bound.
/// </summary>
public sealed class LogRingBuffer
{
    private readonly Queue<LogLine> _items;
    private readonly object _gate = new();

    public LogRingBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Capacity = capacity;
        _items = new Queue<LogLine>(capacity);
    }

    public int Capacity { get; }

    public long DroppedCount { get; private set; }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    public void Add(LogLine line)
    {
        lock (_gate)
        {
            if (_items.Count >= Capacity)
            {
                _items.Dequeue();
                DroppedCount++;
            }

            _items.Enqueue(line);
        }
    }

    public IReadOnlyList<LogLine> Snapshot()
    {
        lock (_gate)
        {
            return _items.ToArray();
        }
    }

    /// <summary>
    /// Oldest-to-newest slice of the newest <paramref name="count"/> lines. Used by the
    /// merged view so it never copies a whole buffer just to keep the last few lines.
    /// </summary>
    public IReadOnlyList<LogLine> TakeLast(int count)
    {
        if (count <= 0)
        {
            return Array.Empty<LogLine>();
        }

        lock (_gate)
        {
            if (_items.Count == 0)
            {
                return Array.Empty<LogLine>();
            }

            var take = Math.Min(count, _items.Count);
            var skip = _items.Count - take;
            var result = new LogLine[take];
            var index = 0;

            foreach (var item in _items)
            {
                if (skip > 0)
                {
                    skip--;
                    continue;
                }

                result[index++] = item;
            }

            return result;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
        }
    }
}
