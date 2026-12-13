using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class TelemetryPollerTests
{
    [Fact]
    public async Task Publishes_snapshots_for_active_services()
    {
        var definition = Definition("core");
        var adapter = new FakeAdapter();

        await using var poller = new TelemetryPoller(
            new[] { definition },
            adapter,
            TimeSpan.FromMilliseconds(25));

        var received = WaitFor(poller, snapshot => snapshot.Source == TelemetryKind.Process);
        await poller.StartAsync();
        poller.SetServiceActive("core", true, null, DateTimeOffset.UtcNow, HealthState.Up);

        var snapshot = await received.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("core", snapshot.ServiceId);
        Assert.Equal(HealthState.Up, snapshot.Health);
        Assert.NotNull(poller.GetLast("core"));
        Assert.True(adapter.Calls >= 1);
    }

    [Fact]
    public async Task Does_not_collect_while_inactive()
    {
        var adapter = new FakeAdapter();

        await using var poller = new TelemetryPoller(
            new[] { Definition("idle") },
            adapter,
            TimeSpan.FromMilliseconds(20));

        await poller.StartAsync();
        await Task.Delay(200);

        Assert.Equal(0, adapter.Calls);
        Assert.Null(poller.GetLast("idle"));
    }

    [Fact]
    public async Task Deactivation_clears_the_last_snapshot()
    {
        var adapter = new FakeAdapter();

        await using var poller = new TelemetryPoller(
            new[] { Definition("core") },
            adapter,
            TimeSpan.FromMilliseconds(20));

        var first = WaitFor(poller, _ => true);
        await poller.StartAsync();
        poller.SetServiceActive("core", true, null, DateTimeOffset.UtcNow, HealthState.Up);
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        var cleared = WaitFor(poller, snapshot => snapshot.Health == HealthState.Unknown);
        poller.SetServiceActive("core", false, null, null, HealthState.Unknown);
        await cleared.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(poller.GetLast("core"));
    }

    [Fact]
    public async Task Backs_off_after_a_failure()
    {
        var adapter = new FakeAdapter { Throw = true };

        await using var poller = new TelemetryPoller(
            new[] { Definition("core") },
            adapter,
            TimeSpan.FromMilliseconds(20));

        await poller.StartAsync();
        poller.SetServiceActive("core", true, null, DateTimeOffset.UtcNow, HealthState.Up);

        await Task.Delay(300);

        // First attempt fails, the next one is scheduled 5 s out, so the count stays at one.
        Assert.Equal(1, adapter.Calls);
    }

    [Fact]
    public async Task Dispose_stops_the_loop_without_throwing()
    {
        var poller = new TelemetryPoller(
            new[] { Definition("core") },
            new FakeAdapter(),
            TimeSpan.FromMilliseconds(20));

        await poller.StartAsync();
        poller.SetServiceActive("core", true, null, DateTimeOffset.UtcNow, HealthState.Up);

        await poller.DisposeAsync();
        await poller.DisposeAsync();
    }

    private static ServiceDefinition Definition(string id) => new()
    {
        Id = id,
        Command = "cmd.exe",
        Telemetry = new TelemetryDefinition
        {
            Kind = TelemetryKind.Process,
            IntervalSeconds = 1
        }
    };

    private static Task<MetricSnapshot> WaitFor(
        TelemetryPoller poller,
        Func<MetricSnapshot, bool> predicate)
    {
        var source = new TaskCompletionSource<MetricSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        poller.Updated += (_, e) =>
        {
            if (predicate(e.Snapshot))
            {
                source.TrySetResult(e.Snapshot);
            }
        };

        return source.Task;
    }

    private sealed class FakeAdapter : ITelemetryAdapter
    {
        public int Calls;

        public bool Throw { get; init; }

        public TelemetryKind Kind => TelemetryKind.Process;

        public Task<MetricSnapshot?> CollectAsync(
            ServiceDefinition definition,
            TelemetryContext context,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);

            if (Throw)
            {
                throw new InvalidOperationException("adapter failed");
            }

            return Task.FromResult<MetricSnapshot?>(
                MetricSnapshot.Empty(definition.Id, Kind, DateTimeOffset.UtcNow) with
                {
                    Health = context.Health
                });
        }
    }
}
