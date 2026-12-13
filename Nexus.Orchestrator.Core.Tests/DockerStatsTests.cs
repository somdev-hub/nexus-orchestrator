using Docker.DotNet.Models;
using Nexus.Orchestrator.Core.Docker;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class DockerStatsTests
{
    [Fact]
    public void Computes_percent_relative_to_one_core()
    {
        var stats = new ContainerStatsResponse
        {
            CPUStats = new CPUStats
            {
                CPUUsage = new CPUUsage { TotalUsage = 3_000_000_000 },
                SystemUsage = 40_000_000_000,
                OnlineCPUs = 8
            },
            PreCPUStats = new CPUStats
            {
                CPUUsage = new CPUUsage { TotalUsage = 1_000_000_000 },
                SystemUsage = 20_000_000_000
            },
            MemoryStats = new MemoryStats { Usage = 256 * 1024 * 1024, Limit = 1024L * 1024 * 1024 },
            PidsStats = new PidsStats { Current = 12 }
        };

        var sample = DockerStatsCalculator.TryCreate(stats, DateTimeOffset.UtcNow);

        Assert.NotNull(sample);
        // (2e9 / 20e9) * 8 cores * 100 = 80 %
        Assert.Equal(80d, sample!.CpuPercent, 3);
        Assert.Equal(256L * 1024 * 1024, sample.MemoryUsageBytes);
        Assert.Equal(1024L * 1024 * 1024, sample.MemoryLimitBytes);
        Assert.Equal(12, sample.Pids);
    }

    [Fact]
    public void Subtracts_page_cache_from_memory_usage()
    {
        var stats = new ContainerStatsResponse
        {
            CPUStats = new CPUStats
            {
                CPUUsage = new CPUUsage { TotalUsage = 1_000_000 },
                SystemUsage = 1_000_000,
                OnlineCPUs = 1
            },
            PreCPUStats = new CPUStats
            {
                CPUUsage = new CPUUsage { TotalUsage = 500_000 },
                SystemUsage = 500_000
            },
            MemoryStats = new MemoryStats
            {
                Usage = 300 * 1024 * 1024,
                Limit = 1024L * 1024 * 1024,
                Stats = new Dictionary<string, ulong> { ["inactive_file"] = 100UL * 1024 * 1024 }
            }
        };

        var sample = DockerStatsCalculator.TryCreate(stats, DateTimeOffset.UtcNow);

        Assert.NotNull(sample);
        Assert.Equal(200L * 1024 * 1024, sample!.MemoryUsageBytes);
    }

    [Fact]
    public void Ignores_the_first_sample_of_a_stream()
    {
        var stats = new ContainerStatsResponse
        {
            CPUStats = new CPUStats
            {
                CPUUsage = new CPUUsage { TotalUsage = 1_000_000 },
                SystemUsage = 1_000_000,
                OnlineCPUs = 1
            }
        };

        Assert.Null(DockerStatsCalculator.TryCreate(stats, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Cache_ignores_stale_samples()
    {
        var cache = new ContainerStatsCache(TimeSpan.FromSeconds(5));
        var now = DateTimeOffset.UtcNow;

        cache.Update("jaeger", new DockerStatsSample(now.AddSeconds(-10), 5d, 1024, 2048, 1));

        Assert.False(cache.TryGetFresh("jaeger", now, out _));

        cache.Update("jaeger", new DockerStatsSample(now, 5d, 1024, 2048, 1));

        Assert.True(cache.TryGetFresh("jaeger", now, out var sample));
        Assert.Equal(5d, sample.CpuPercent);
    }

    [Fact]
    public void Maps_a_sample_onto_the_shared_metric_snapshot()
    {
        var definition = new ServiceDefinition
        {
            Id = "jaeger",
            Ports = { 16686 },
            Telemetry = new TelemetryDefinition { Kind = TelemetryKind.Docker, DockerContainer = "nexus-jaeger" }
        };

        var sampledAt = DateTimeOffset.UtcNow;
        var context = new TelemetryContext("jaeger")
        {
            Active = true,
            RunningSince = sampledAt.AddMinutes(-3),
            Health = HealthState.Up
        };

        var snapshot = DockerMetricMapper.Create(
            definition,
            new DockerStatsSample(sampledAt, 42.5, 100 * 1024 * 1024, 512L * 1024 * 1024, 7),
            context);

        Assert.Equal("jaeger", snapshot.ServiceId);
        Assert.Equal(TelemetryKind.Docker, snapshot.Source);
        Assert.Equal(HealthState.Up, snapshot.Health);
        Assert.Equal(42.5, snapshot.CpuPercent);
        Assert.Equal(100L * 1024 * 1024, snapshot.WorkingSetBytes);
        Assert.Equal(7, snapshot.ThreadCount);
        Assert.True(snapshot.Uptime > TimeSpan.FromMinutes(2));
    }
}
