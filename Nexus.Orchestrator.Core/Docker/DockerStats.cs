using System.Collections.Concurrent;
using Docker.DotNet.Models;

namespace Nexus.Orchestrator.Core.Docker;

/// <summary>
/// Pure math over a <c>/containers/{{id}}/stats</c> sample. Docker's own formula: CPU percent is
/// relative to one core, so a busy multi-threaded container can exceed 100 %. No normalisation is
/// applied here; the UI offers that as a display option.
/// </summary>
public static class DockerStatsCalculator
{
    public static DockerStatsSample? TryCreate(ContainerStatsResponse stats, DateTimeOffset sampledAt)
    {
        ArgumentNullException.ThrowIfNull(stats);

        var cpu = stats.CPUStats;
        var preCpu = stats.PreCPUStats;
        var memory = stats.MemoryStats;

        // The first sample of a stream has no pre-read, so a delta cannot be computed yet.
        if (cpu is null || preCpu is null)
        {
            return null;
        }

        var cpuDelta = (double)cpu.CPUUsage.TotalUsage - preCpu.CPUUsage.TotalUsage;
        var systemDelta = (double)cpu.SystemUsage - preCpu.SystemUsage;

        var onlineCpus = cpu.OnlineCPUs > 0
            ? cpu.OnlineCPUs
            : (uint)(cpu.CPUUsage.PercpuUsage?.Count ?? 0);

        if (onlineCpus == 0)
        {
            onlineCpus = 1;
        }

        var cpuPercent = systemDelta > 0 && cpuDelta > 0
            ? cpuDelta / systemDelta * onlineCpus * 100d
            : 0d;

        var memoryUsage = memory is null ? 0L : (long)memory.Usage;
        if (memory?.Stats is not null)
        {
            // Docker excludes the page cache (cgroup v1 "cache", cgroup v2 "inactive_file").
            if (memory.Stats.TryGetValue("cache", out var cache) && cache <= (ulong)memoryUsage)
            {
                memoryUsage -= (long)cache;
            }
            else if (memory.Stats.TryGetValue("inactive_file", out var inactive) &&
                     inactive <= (ulong)memoryUsage)
            {
                memoryUsage -= (long)inactive;
            }
        }

        if (memoryUsage < 0)
        {
            memoryUsage = 0;
        }

        return new DockerStatsSample(
            sampledAt,
            cpuPercent,
            memoryUsage,
            memory is null ? 0 : (long)memory.Limit,
            (int)Math.Min(int.MaxValue, stats.PidsStats?.Current ?? 0));
    }
}

/// <summary>
/// Latest stats sample per service, written by the container supervisor and read by the telemetry
/// adapter on the poller thread. Stale samples are ignored so a dead stream cannot freeze the UI.
/// </summary>
public sealed class ContainerStatsCache
{
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<string, DockerStatsSample> _samples =
        new(StringComparer.OrdinalIgnoreCase);

    public ContainerStatsCache(TimeSpan? maxAge = null)
    {
        MaxAge = maxAge ?? DefaultMaxAge;
    }

    public TimeSpan MaxAge { get; }

    public void Update(string serviceId, DockerStatsSample sample)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        ArgumentNullException.ThrowIfNull(sample);

        _samples[serviceId] = sample;
    }

    public bool TryGetFresh(string serviceId, DateTimeOffset now, out DockerStatsSample sample)
    {
        if (_samples.TryGetValue(serviceId, out sample!) && now - sample.SampledAt <= MaxAge)
        {
            return true;
        }

        _samples.TryRemove(serviceId, out _);
        sample = null!;
        return false;
    }

    public void Remove(string serviceId) => _samples.TryRemove(serviceId, out _);

    public void Clear() => _samples.Clear();
}
