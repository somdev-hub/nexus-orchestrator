using System.Diagnostics;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class ProcessTelemetryAdapterTests
{
    private static readonly ServiceDefinition Definition = new() { Id = "sample" };

    [Fact]
    public async Task Samples_a_real_process()
    {
        using var process = Process.Start(new ProcessStartInfo(
            "cmd.exe",
            "/c ping -n 30 127.0.0.1 >nul")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        });

        Assert.NotNull(process);

        try
        {
            var context = new TelemetryContext("sample")
            {
                ProcessId = process!.Id,
                Process = process,
                RunningSince = DateTimeOffset.UtcNow.AddSeconds(-5),
                Focused = true
            };

            var adapter = new ProcessTelemetryAdapter();
            var first = await adapter.CollectAsync(Definition, context, CancellationToken.None);

            await Task.Delay(250);
            var second = await adapter.CollectAsync(Definition, context, CancellationToken.None);

            Assert.NotNull(first);
            Assert.Null(first!.CpuPercent);
            Assert.NotNull(second);
            Assert.True(second!.WorkingSetBytes > 0);
            Assert.True(second.PrivateBytes > 0);
            Assert.True(second.ThreadCount > 0);
            Assert.NotNull(second.CpuPercent);
            Assert.InRange(second.CpuPercent!.Value, 0d, double.MaxValue);
            Assert.NotNull(second.Uptime);
            Assert.True(second.Uptime > TimeSpan.Zero);
        }
        finally
        {
            if (!process!.HasExited)
            {
                process.Kill();
                process.WaitForExit(5000);
            }
        }
    }

    [Fact]
    public async Task Reports_log_error_rates_from_the_provider()
    {
        var counter = new LogStatsCounter();
        counter.Observe("ERROR boom", DateTimeOffset.UtcNow);

        var adapter = new ProcessTelemetryAdapter(
            id => id == "sample" ? counter.Snapshot(DateTimeOffset.UtcNow) : null);

        var snapshot = await adapter.CollectAsync(
            Definition,
            new TelemetryContext("sample"),
            CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.Equal(1, snapshot!.ErrorRatePerMinute);
    }

    [Fact]
    public async Task Survives_a_dead_process_without_throwing()
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        });

        Assert.NotNull(process);
        process!.WaitForExit(5000);

        var context = new TelemetryContext("sample")
        {
            ProcessId = process.Id,
            Process = process
        };

        var snapshot = await new ProcessTelemetryAdapter()
            .CollectAsync(Definition, context, CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.Null(snapshot!.WorkingSetBytes);
    }
}
