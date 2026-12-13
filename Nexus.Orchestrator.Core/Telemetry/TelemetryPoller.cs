using System.Collections.Concurrent;
using System.Diagnostics;
using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Telemetry;

public sealed class TelemetryEventArgs : EventArgs
{
    public TelemetryEventArgs(MetricSnapshot snapshot)
    {
        Snapshot = snapshot;
    }

    public MetricSnapshot Snapshot { get; }
}

/// <summary>
/// One <see cref="PeriodicTimer"/> for every service. Ticks a short cadence and collects each
/// service that is due, sequentially, so 14 services never open 14 sockets at once.
/// </summary>
/// <remarks>
/// State changes arrive on arbitrary engine threads through <see cref="SetServiceActive"/>, which
/// only publishes an immutable target record. All <see cref="TelemetryContext"/> mutation happens
/// on the loop thread, so no lock is needed and a restart cannot race the sampler.
/// </remarks>
public sealed class TelemetryPoller : IAsyncDisposable
{
    private const int MaxConsecutiveFailures = 10;
    private static readonly TimeSpan DefaultTick = TimeSpan.FromMilliseconds(500);

    private readonly IReadOnlyDictionary<string, ServiceDefinition> _definitions;
    private readonly ITelemetryAdapter _adapter;
    private readonly ConcurrentDictionary<string, Target> _targets =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TelemetryContext> _contexts =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MetricSnapshot> _last =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly TimeSpan _tick;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _startGate = new();

    private Task? _loop;
    private string? _focusedId;
    private int _disposed;

    public TelemetryPoller(
        IEnumerable<ServiceDefinition> definitions,
        ITelemetryAdapter adapter,
        TimeSpan? tick = null)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(adapter);

        _definitions = definitions.ToDictionary(definition => definition.Id, StringComparer.OrdinalIgnoreCase);
        _adapter = adapter;
        _tick = tick ?? DefaultTick;

        foreach (var definition in _definitions.Values)
        {
            _targets[definition.Id] = Target.Inactive;
            _contexts[definition.Id] = new TelemetryContext(definition.Id);
        }
    }

    /// <summary>Raised on the poller loop. Marshalling to the UI thread is the subscriber's job.</summary>
    public event EventHandler<TelemetryEventArgs>? Updated;

    /// <summary>Starts the loop once. Safe to call repeatedly.</summary>
    public Task StartAsync()
    {
        lock (_startGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.CompletedTask;
            }

            _loop ??= Task.Run(LoopAsync);
        }

        return Task.CompletedTask;
    }

    /// <summary>Latest snapshot, or <c>null</c> when the service has never produced one.</summary>
    public MetricSnapshot? GetLast(string serviceId) =>
        _last.TryGetValue(serviceId, out var snapshot) ? snapshot : null;

    /// <summary>Marks the service the user is looking at, enabling the expensive samples.</summary>
    public void SetFocus(string? serviceId)
    {
        _focusedId = string.IsNullOrWhiteSpace(serviceId) ? null : serviceId;
    }

    /// <summary>
    /// Called from the engine whenever the service lifecycle changes. Inactive services are
    /// cleared and publish one empty snapshot so the UI resets to "—" within a tick.
    /// </summary>
    public void SetServiceActive(
        string serviceId,
        bool active,
        int? processId,
        DateTimeOffset? runningSince,
        HealthState health,
        int? serverProcessId = null)
    {
        if (!_definitions.TryGetValue(serviceId, out var definition) ||
            definition.Telemetry?.Kind == TelemetryKind.None)
        {
            return;
        }

        _targets[serviceId] = active
            ? new Target(true, processId, serverProcessId, runningSince, health)
            : Target.Inactive;
    }

    /// <summary>Clears backoff/history for a service, then reprobes on the next tick.</summary>
    public void Reset(string serviceId)
    {
        _targets[serviceId] = Target.Inactive;
    }

    private async Task LoopAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(_tick);

            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                var now = DateTimeOffset.UtcNow;

                foreach (var definition in _definitions.Values)
                {
                    if (!_targets.TryGetValue(definition.Id, out var target))
                    {
                        continue;
                    }

                    await ApplyAsync(definition, target, now).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
        catch (Exception)
        {
            // A poller bug must never take down the orchestrator.
        }
    }

    private async Task ApplyAsync(ServiceDefinition definition, Target target, DateTimeOffset now)
    {
        var context = _contexts[definition.Id];

        if (!target.Active)
        {
            if (!context.Active)
            {
                return;
            }

            context.Reset();
            _last.TryRemove(definition.Id, out _);
            Publish(MetricSnapshot.Empty(definition.Id, _adapter.Kind, now));
            return;
        }

        if (!context.Active)
        {
            context.Active = true;
            context.NextAttemptAt = now;
            context.ConsecutiveFailures = 0;
        }

        if (context.NextAttemptAt > now)
        {
            return;
        }

        context.RunningSince = target.RunningSince;
        context.Health = target.Health;
        context.Focused = string.Equals(_focusedId, definition.Id, StringComparison.OrdinalIgnoreCase);
        if (context.ServerProcessId != target.ServerProcessId)
        {
            context.ServerProcessId = target.ServerProcessId;
            context.ProcessCpuSamples.Clear();
        }

        EnsureProcess(context, target.ProcessId);

        try
        {
            var snapshot = await _adapter
                .CollectAsync(definition, context, _cts.Token)
                .ConfigureAwait(false);

            if (snapshot is null)
            {
                RegisterFailure(context, definition, now);
                return;
            }

            context.ConsecutiveFailures = 0;
            context.LastError = null;
            context.NextAttemptAt = now + IntervalFor(definition);
            _last[definition.Id] = snapshot;
            Publish(snapshot);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Shutdown.
        }
        catch (Exception ex)
        {
            context.LastError = ex.Message;
            RegisterFailure(context, definition, now);
        }
    }

    private void RegisterFailure(TelemetryContext context, ServiceDefinition definition, DateTimeOffset now)
    {
        context.ConsecutiveFailures++;
        context.NextAttemptAt = context.ConsecutiveFailures >= MaxConsecutiveFailures
            ? DateTimeOffset.MaxValue
            : now + TimeSpan.FromSeconds(Math.Min(5 * Math.Pow(2, context.ConsecutiveFailures - 1), 30));

        if (context.LastError is { Length: > 0 } error)
        {
            Publish(MetricSnapshot.Empty(definition.Id, _adapter.Kind, now) with
            {
                Health = context.Health,
                LastError = error
            });
        }
    }

    private static TimeSpan IntervalFor(ServiceDefinition definition) =>
        (definition.Telemetry ?? TelemetryDefinition.Default).Interval;

    private static void EnsureProcess(TelemetryContext context, int? processId)
    {
        if (context.ProcessId == processId && context.Process is not null)
        {
            return;
        }

        context.DisposeProcess();
        context.ProcessId = processId;
        context.ProcessCpuSamples.Clear();
        context.LastCpuTotal = null;
        context.LastCpuAt = null;
        context.LastExpensiveSampleAt = default;

        if (processId is not int pid)
        {
            return;
        }

        try
        {
            context.Process = Process.GetProcessById(pid);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            context.LastError = $"Process {pid} is no longer running.";
        }
    }

    private void Publish(MetricSnapshot snapshot)
    {
        try
        {
            Updated?.Invoke(this, new TelemetryEventArgs(snapshot));
        }
        catch
        {
            // A faulty subscriber must not break the poller.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or AggregateException)
            {
                // Do not block shutdown on a stuck adapter.
            }
        }

        foreach (var context in _contexts.Values)
        {
            context.DisposeProcess();
        }

        _cts.Dispose();
    }

    private sealed record Target(
        bool Active,
        int? ProcessId,
        int? ServerProcessId,
        DateTimeOffset? RunningSince,
        HealthState Health)
    {
        public static Target Inactive { get; } = new(false, null, null, null, HealthState.Unknown);
    }
}
