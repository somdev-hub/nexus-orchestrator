using System.Collections.Concurrent;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Telemetry;

/// <summary>
/// Rolling in-memory time-series store for <see cref="MetricSnapshot"/> values.
/// Keeps the last <see cref="Capacity"/> samples per service so the telemetry charts
/// can render history without re-querying endpoints on every paint.
/// </summary>
public sealed class TelemetryHistoryStore : IDisposable
{
    private readonly ConcurrentDictionary<string, RollingBuffer> _buffers =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly int _capacity;
    private readonly Timer _pruneTimer;
    private bool _disposed;

    public TelemetryHistoryStore(int capacity = 300)
    {
        _capacity = capacity;
        _pruneTimer = new Timer(Prune, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>Appends a snapshot to the history for the given service.</summary>
    public void Append(MetricSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        var buffer = _buffers.GetOrAdd(snapshot.ServiceId, _ => new RollingBuffer(_capacity));
        buffer.Append(snapshot);
    }

    /// <summary>Returns all snapshots for a service, oldest first.</summary>
    public IReadOnlyList<MetricSnapshot> GetHistory(string serviceId)
    {
        if (_buffers.TryGetValue(serviceId, out var buffer))
        {
            return buffer.Snapshot();
        }

        return Array.Empty<MetricSnapshot>();
    }

    /// <summary>Clears all history for a service (for example when it stops).</summary>
    public void Clear(string serviceId)
    {
        if (_buffers.TryRemove(serviceId, out var buffer))
        {
            buffer.Clear();
        }
    }

    private void Prune(object? _)
    {
        if (_disposed)
        {
            return;
        }

        foreach (var (id, buffer) in _buffers)
        {
            buffer.Prune();
            if (buffer.IsEmpty)
            {
                RollingBuffer? discarded = null;
                _buffers.TryRemove(id, out discarded);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pruneTimer.Dispose();

        foreach (var buffer in _buffers.Values)
        {
            buffer.Clear();
        }

        _buffers.Clear();
    }

    private sealed class RollingBuffer
    {
        private readonly MetricSnapshot[] _slots;
        private int _head;
        private int _count;
        private bool _wrapped;

        public RollingBuffer(int capacity)
        {
            _slots = new MetricSnapshot[capacity];
        }

        public int Capacity => _slots.Length;

        public bool IsEmpty => _count == 0;

        public void Append(MetricSnapshot snapshot)
        {
            _slots[_head] = snapshot;
            _head = (_head + 1) % _slots.Length;

            if (_count < _slots.Length)
            {
                _count++;
            }
            else
            {
                _wrapped = true;
            }
        }

        public void Clear()
        {
            _head = 0;
            _count = 0;
            _wrapped = false;
            Array.Clear(_slots, 0, _slots.Length);
        }

        public void Prune()
        {
            // No time-based pruning needed: fixed capacity ring buffer drops old samples automatically.
        }

        public IReadOnlyList<MetricSnapshot> Snapshot()
        {
            if (_count == 0)
            {
                return Array.Empty<MetricSnapshot>();
            }

            var result = new MetricSnapshot[_count];

            if (!_wrapped)
            {
                Array.Copy(_slots, 0, result, 0, _count);
            }
            else
            {
                var tail = _slots.Length - _head;
                Array.Copy(_slots, _head, result, 0, tail);
                Array.Copy(_slots, 0, result, tail, _head);
            }

            return result;
        }
    }
}
