using System.Collections.Concurrent;
using System.Threading.Channels;
using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Logs;

/// <summary>
/// Central log pipeline:
/// process output -> bounded channel -> ring buffers + disk writer -> batched UI events.
/// The UI must consume <see cref="BatchReady"/> at most ~10 times per second.
/// </summary>
public sealed class LogHub : IAsyncDisposable
{
    private readonly Channel<LogLine> _channel;
    private readonly LogStore _store;
    private readonly LogGrouper _grouper = new();

    private readonly LogFileWriter _fileWriter;
    private readonly Task _pump;
    private readonly TimeSpan _flushInterval;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<ProcessManager> _attached = new();
    private readonly object _attachedGate = new();

    private long _dropped;
    private long _writeFailures;
    private int _completed;

    public LogHub(
        string logRoot,
        int perServiceCapacity = LogStore.DefaultPerServiceCapacity,
        int channelCapacity = 100_000,
        TimeSpan? flushInterval = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logRoot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(perServiceCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channelCapacity);

        _store = new LogStore(perServiceCapacity);
        _flushInterval = flushInterval ?? TimeSpan.FromMilliseconds(100);
        _fileWriter = new LogFileWriter(logRoot);

        _channel = Channel.CreateBounded<LogLine>(new BoundedChannelOptions(channelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Raised on the pump thread; marshal to the UI thread.</summary>
    public event EventHandler<LogBatchEventArgs>? BatchReady;

    public long DroppedCount => Interlocked.Read(ref _dropped);

    public long WriteFailureCount => Interlocked.Read(ref _writeFailures);

    public bool IsCompleted => Volatile.Read(ref _completed) != 0;

    public void Attach(ProcessManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);

        lock (_attachedGate)
        {
            if (_attached.Contains(manager))
            {
                return;
            }

            _attached.Add(manager);
        }

        manager.OutputReceived += OnOutput;
    }

    public void Detach(ProcessManager manager)
    {
        manager.OutputReceived -= OnOutput;

        lock (_attachedGate)
        {
            _attached.Remove(manager);
        }
    }

    public bool Write(LogLine line)
    {
        ArgumentNullException.ThrowIfNull(line);

        if (IsCompleted)
        {
            return false;
        }

        if (!_channel.Writer.TryWrite(line))
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }

        return true;
    }

    /// <summary>Per-service snapshot, oldest first.</summary>
    public IReadOnlyList<LogLine> GetSnapshot(string serviceId) =>
        _store.GetServiceSnapshot(serviceId);

    /// <summary>Merged view for the combined log surface, capped to keep the UI responsive.</summary>
    public IReadOnlyList<LogLine> GetMergedSnapshot(int maxLines = LogStore.DefaultPerServiceCapacity) =>
        _store.GetMergedSnapshot(maxLines);

    /// <summary>Rolling 60-second error/warning counts, or <c>null</c> if none were seen yet.</summary>
    public LogStatsSnapshot? GetLogStats(string serviceId) => _store.GetStats(serviceId);

    /// <summary>Rolling severity histogram (15 minutes by default) for one service.</summary>
    public LogLevelTimelineSnapshot GetLogLevelTimeline(string serviceId, DateTimeOffset? now = null) =>
        _store.GetLevelTimeline(serviceId, now);

    public IReadOnlyCollection<string> ServiceIds => _store.ServiceIds;

    public int TotalLineCount => _store.TotalLineCount;

    public void Clear(string serviceId)
    {
        _grouper.Remove(serviceId);
        _store.Clear(serviceId);
    }

    public void ClearAll()
    {
        _grouper.Clear();
        _store.ClearAll();
    }

    public async Task CompleteAsync()
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return;
        }

        DetachAll();
        _channel.Writer.TryComplete();

        try
        {
            await _pump.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }

        _cts.Dispose();
    }

    private void DetachAll()
    {
        List<ProcessManager> managers;
        lock (_attachedGate)
        {
            managers = _attached.ToList();
            _attached.Clear();
        }

        foreach (var manager in managers)
        {
            manager.OutputReceived -= OnOutput;
        }
    }

    private void OnOutput(object? sender, ProcessOutputEventArgs e) =>
        Write(new LogLine(e.ServiceId, e.Timestamp, e.Stream, e.Text));

    private async Task PumpAsync()
    {
        var batch = new List<LogLine>(256);

        try
        {
            while (await _channel.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                Drain(batch);

                // Coalesce bursts into ~10 UI updates per second.
                await Task.Delay(_flushInterval, _cts.Token).ConfigureAwait(false);
                Drain(batch);
                FlushGroups(batch);

                if (batch.Count == 0)
                {
                    continue;
                }

                Emit(batch);
                batch.Clear();
                _fileWriter.FlushAll();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
        finally
        {
            Drain(batch);
            FlushGroups(batch);

            if (batch.Count > 0)
            {
                Emit(batch);
            }

            _fileWriter.FlushAll();
            _fileWriter.Dispose();
        }
    }

    private void Drain(List<LogLine> batch)
    {
        while (_channel.Reader.TryRead(out var line))
        {
            Persist(line);

            foreach (var grouped in _grouper.Add(line))
            {
                _store.Append(grouped);
                batch.Add(grouped);
            }
        }
    }

    /// <summary>Publishes the entries the grouper is still holding (stack traces, pretty JSON).</summary>
    private void FlushGroups(List<LogLine> batch)
    {
        foreach (var grouped in _grouper.Flush())
        {
            _store.Append(grouped);
            batch.Add(grouped);
        }
    }

    private void Persist(LogLine line)
    {
        try
        {
            _fileWriter.Write(line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Interlocked.Increment(ref _writeFailures);
        }
    }

    private void Emit(List<LogLine> batch)
    {
        foreach (var group in batch.GroupBy(line => line.ServiceId, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                BatchReady?.Invoke(this, new LogBatchEventArgs(group.Key, group.ToArray()));
            }
            catch
            {
                // A faulty subscriber must not stop the log pipeline.
            }
        }
    }

    public async ValueTask DisposeAsync() => await CompleteAsync().ConfigureAwait(false);
}
