using System.Diagnostics;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Telemetry;

/// <summary>
/// Tier 0: OS/process metrics plus log-derived error rates. Works for every target, including one
/// with no telemetry endpoint at all, so a service always shows a number.
/// </summary>
public sealed class ProcessTelemetryAdapter : ITelemetryAdapter
{
    private static readonly TimeSpan ExpensiveSampleInterval = TimeSpan.FromSeconds(15);

    private readonly Func<string, LogStatsSnapshot?> _logStats;

    public ProcessTelemetryAdapter(Func<string, LogStatsSnapshot?>? logStatsProvider = null)
    {
        _logStats = logStatsProvider ?? (_ => null);
    }

    public TelemetryKind Kind => TelemetryKind.Process;

    public Task<MetricSnapshot?> CollectAsync(
        ServiceDefinition definition,
        TelemetryContext context,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        TimeSpan? uptime = context.RunningSince is { } since && now > since
            ? now - since
            : null;

        double? cpu = null;
        long? workingSet = null;
        long? privateBytes = null;
        int? threads = null;
        int? handles = null;

        var process = context.Process;
        if (process is not null)
        {
            ReadProcess(process, context, now, ref cpu, ref workingSet, ref privateBytes, ref threads, ref handles);
        }

        var stats = SafeLogStats(definition.Id);
        var sampledAt = DateTimeOffset.UtcNow;

        return Task.FromResult<MetricSnapshot?>(new MetricSnapshot(
            definition.Id,
            sampledAt,
            TelemetryKind.Process,
            context.Health,
            Array.Empty<HealthComponent>(),
            cpu,
            workingSet,
            privateBytes,
            threads,
            handles,
            uptime,
            stats?.ErrorsLastMinute,
            stats?.WarningsLastMinute,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            context.LastError));
    }

    private static void ReadProcess(
        Process process,
        TelemetryContext context,
        DateTimeOffset now,
        ref double? cpu,
        ref long? workingSet,
        ref long? privateBytes,
        ref int? threads,
        ref int? handles)
    {
        try
        {
            process.Refresh();

            if (process.HasExited)
            {
                return;
            }

            var total = process.TotalProcessorTime;
            if (context.LastCpuTotal is { } previous && context.LastCpuAt is { } previousAt)
            {
                var wallSeconds = (now - previousAt).TotalSeconds;
                if (wallSeconds > 0.001)
                {
                    var usedSeconds = (total - previous).TotalSeconds;
                    cpu = Math.Clamp(
                        usedSeconds / wallSeconds / Environment.ProcessorCount * 100d,
                        0d,
                        100d * Environment.ProcessorCount);
                }
            }

            context.LastCpuTotal = total;
            context.LastCpuAt = now;

            workingSet = process.WorkingSet64;
            privateBytes = process.PrivateMemorySize64;

            // Thread/handle enumeration allocates per thread; on a 200-thread JVM that is not
            // worth doing every cycle unless the user is actually looking at this service.
            var expensiveDue = context.Focused ||
                               context.LastExpensiveSampleAt == default ||
                               now - context.LastExpensiveSampleAt >= ExpensiveSampleInterval;

            if (expensiveDue)
            {
                threads = process.Threads.Count;
                handles = process.HandleCount;
                context.LastExpensiveSampleAt = now;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception or ObjectDisposedException)
        {
            context.LastError = $"Process sample failed: {ex.Message}";
        }
    }

    private LogStatsSnapshot? SafeLogStats(string serviceId)
    {
        try
        {
            return _logStats(serviceId);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
