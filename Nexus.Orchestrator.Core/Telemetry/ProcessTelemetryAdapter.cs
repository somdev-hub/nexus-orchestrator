using System.Collections.Generic;
using System.Diagnostics;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Processes;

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
        cancellationToken.ThrowIfCancellationRequested();

        var now = DateTimeOffset.UtcNow;
        TimeSpan? uptime = context.RunningSince is { } since && now > since
            ? now - since
            : null;

        var sample = SampleProcessTree(context, now);

        var stats = SafeLogStats(definition.Id);
        var sampledAt = DateTimeOffset.UtcNow;

        return Task.FromResult<MetricSnapshot?>(new MetricSnapshot(
            definition.Id,
            sampledAt,
            TelemetryKind.Process,
            context.Health,
            Array.Empty<HealthComponent>(),
            sample.CpuPercent,
            sample.WorkingSetBytes,
            sample.PrivateBytes,
            sample.ThreadCount,
            sample.HandleCount,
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
            sample.LastError));
    }

    /// <summary>
    /// Samples the launcher process tree. The real server PID is always included, so a forked
    /// Maven JVM or Node child is counted even if the toolhelp snapshot misses it.
    /// </summary>
    private static ProcessTreeSample SampleProcessTree(TelemetryContext context, DateTimeOffset now)
    {
        // The cached root handle proves the launcher is still alive. Without this, a dead PID
        // reused by an unrelated process could be sampled as if it were the service.
        if (context.Process is { HasExited: true })
        {
            return ProcessTreeSample.Empty;
        }

        var rootProcessId = context.ProcessId;
        var serverProcessId = context.ServerProcessId;

        var pids = ProcessTreeInspector.GetProcessIds(rootProcessId);
        var processIds = new List<int>(pids);

        if (serverProcessId is int serverPid &&
            serverPid > 0 &&
            !processIds.Contains(serverPid))
        {
            processIds.Add(serverPid);
        }

        if (processIds.Count == 0)
        {
            return ProcessTreeSample.Empty;
        }

        var expensiveDue = context.Focused ||
                           context.LastExpensiveSampleAt == default ||
                           now - context.LastExpensiveSampleAt >= ExpensiveSampleInterval;

        double? cpuPercent = null;
        long? workingSetBytes = null;
        long? privateBytes = null;
        int? threadCount = null;
        int? handleCount = null;
        string? lastError = null;
        var sawAnyProcess = false;
        var sawAnyPreviousSample = false;
        var workingSetTotal = 0L;
        var privateBytesTotal = 0L;
        var threadsTotal = 0;
        var handlesTotal = 0;

        var previous = context.ProcessCpuSamples;
        var activeIds = new HashSet<int>();

        foreach (var processId in processIds)
        {
            Process? process = null;

            try
            {
                process = Process.GetProcessById(processId);
                process.Refresh();

                if (process.HasExited)
                {
                    continue;
                }

                activeIds.Add(processId);
                sawAnyProcess = true;

                var total = process.TotalProcessorTime;
                double? pidCpu = null;

                if (previous.TryGetValue(processId, out var previousSample))
                {
                    sawAnyPreviousSample = true;

                    var wallSeconds = (now - previousSample.At).TotalSeconds;
                    var usedSeconds = (total - previousSample.TotalProcessorTime).TotalSeconds;

                    // A newly started PID has no previous sample. A reused PID cannot normally go
                    // backwards, but guard anyway so a bad sample is never reported as negative CPU.
                    if (wallSeconds > 0.001 && usedSeconds >= 0)
                    {
                        pidCpu = usedSeconds / wallSeconds / Environment.ProcessorCount * 100d;
                    }
                }

                previous[processId] = new ProcessCpuSample(total, now);

                if (pidCpu is double pidCpuValue)
                {
                    cpuPercent = (cpuPercent ?? 0) + pidCpuValue;
                }

                workingSetTotal += process.WorkingSet64;
                privateBytesTotal += process.PrivateMemorySize64;

                if (expensiveDue)
                {
                    threadsTotal += process.Threads.Count;
                    handlesTotal += process.HandleCount;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
            {
                // The process exited between the snapshot and the read; it contributes nothing.
            }
            finally
            {
                process?.Dispose();
            }
        }

        var stalePids = previous.Keys.Where(pid => !activeIds.Contains(pid)).ToList();
        foreach (var stalePid in stalePids)
        {
            previous.Remove(stalePid);
        }

        if (expensiveDue)
        {
            context.LastExpensiveSampleAt = now;
        }

        if (!sawAnyProcess)
        {
            return ProcessTreeSample.Empty;
        }

        workingSetBytes = workingSetTotal;
        privateBytes = privateBytesTotal;

        if (expensiveDue)
        {
            threadCount = threadsTotal;
            handleCount = handlesTotal;
        }

        // The first cycle only records per-PID totals; a second cycle is required for a delta.
        if (!sawAnyPreviousSample)
        {
            return new ProcessTreeSample(
                null,
                workingSetBytes,
                privateBytes,
                threadCount,
                handleCount,
                lastError);
        }

        return new ProcessTreeSample(
            cpuPercent,
            workingSetBytes,
            privateBytes,
            threadCount,
            handleCount,
            lastError);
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

    private readonly record struct ProcessTreeSample(
        double? CpuPercent,
        long? WorkingSetBytes,
        long? PrivateBytes,
        int? ThreadCount,
        int? HandleCount,
        string? LastError)
    {
        public static ProcessTreeSample Empty { get; } = new(null, null, null, null, null, null);
    }
}