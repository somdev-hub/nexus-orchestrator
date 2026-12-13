using System.Diagnostics;

namespace Nexus.Orchestrator.Core.Telemetry;

/// <summary>
/// Per-service mutable state owned by <see cref="TelemetryPoller"/>. Mutated only on the poller
/// loop thread, so no locking is required.
/// </summary>
public sealed class TelemetryContext
{
    public TelemetryContext(string serviceId)
    {
        ServiceId = serviceId;
    }

    public string ServiceId { get; }

    public bool Active { get; set; }

    public int? ProcessId { get; set; }

    /// <summary>Cached process handle; refreshed each cycle instead of re-opened.</summary>
    public Process? Process { get; set; }

    public DateTimeOffset? RunningSince { get; set; }

    public HealthState Health { get; set; } = HealthState.Unknown;

    public TimeSpan? LastCpuTotal { get; set; }

    public DateTimeOffset? LastCpuAt { get; set; }

    public DateTimeOffset LastExpensiveSampleAt { get; set; }

    public bool Focused { get; set; }

    public int ConsecutiveFailures { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }

    public string? LastError { get; set; }

    // ---- Endpoint rate state (actuator/scrape). Mutated only on the poller loop. ----

    public double? LastRequestsTotal { get; set; }

    public DateTimeOffset? LastRequestsAt { get; set; }

    public double? LastErrorTotal { get; set; }

    public DateTimeOffset? LastErrorTotalAt { get; set; }

    public double? LastGcPauseSeconds { get; set; }

    public DateTimeOffset? LastGcAt { get; set; }

    /// <summary>Seconds since the last successful endpoint scrape, used for request/GC rates.</summary>
    public double SecondsSince(DateTimeOffset? at, DateTimeOffset now) =>
        at is { } previous && now > previous ? (now - previous).TotalSeconds : 0d;

    internal void Reset()
    {
        DisposeProcess();
        ProcessId = null;
        RunningSince = null;
        Health = HealthState.Unknown;
        LastCpuTotal = null;
        LastCpuAt = null;
        LastExpensiveSampleAt = default;
        ConsecutiveFailures = 0;
        NextAttemptAt = default;
        LastError = null;
        LastRequestsTotal = null;
        LastRequestsAt = null;
        LastErrorTotal = null;
        LastErrorTotalAt = null;
        LastGcPauseSeconds = null;
        LastGcAt = null;
    }

    internal void DisposeProcess()
    {
        Process?.Dispose();
        Process = null;
    }
}
