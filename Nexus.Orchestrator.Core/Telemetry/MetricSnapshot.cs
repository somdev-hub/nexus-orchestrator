namespace Nexus.Orchestrator.Core.Telemetry;

public enum HealthState
{
    Unknown,
    Up,
    Degraded,
    Down
}

public sealed record HealthComponent(string Name, string Status);

/// <summary>
/// Immutable projection of one service's telemetry. Every adapter (process, actuator, scrape,
/// docker) produces this same shape, so the UI never needs to know where the numbers came from.
/// Never persisted.
/// </summary>
public sealed record MetricSnapshot(
    string ServiceId,
    DateTimeOffset SampledAt,
    TelemetryKind Source,
    HealthState Health,
    IReadOnlyList<HealthComponent> Components,
    double? CpuPercent,
    long? WorkingSetBytes,
    long? PrivateBytes,
    int? ThreadCount,
    int? HandleCount,
    TimeSpan? Uptime,
    double? ErrorRatePerMinute,
    double? WarningRatePerMinute,
    double? RequestRatePerSecond,
    double? RequestP95Ms,
    double? HeapUsedBytes,
    double? HeapMaxBytes,
    int? DbPoolActive,
    int? DbPoolPending,
    int? DbPoolMax,
    double? EventLoopLagMs,
    double? GcPauseMsPerSecond,
    double? StartupSeconds,
    string? LastError)
{
    public bool HasProcessData => CpuPercent is not null || WorkingSetBytes is not null;

    public bool HasJvmData => HeapUsedBytes is not null;

    public bool HasHttpData => RequestRatePerSecond is not null || RequestP95Ms is not null;

    public static MetricSnapshot Empty(string serviceId, TelemetryKind source, DateTimeOffset sampledAt) =>
        new(
            serviceId,
            sampledAt,
            source,
            HealthState.Unknown,
            Array.Empty<HealthComponent>(),
            null, null, null, null, null, null,
            null, null,
            null, null,
            null, null,
            null, null, null,
            null,
            null,
            null,
            null);

    /// <summary>
    /// Combines an endpoint snapshot into this process snapshot. The endpoint is authoritative for
    /// every field it reports; local process numbers fill the gaps, so CPU/RSS/Uptime still show
    /// when the endpoint is missing or only knows HTTP/JVM numbers.
    /// </summary>
    public MetricSnapshot MergeEndpoint(MetricSnapshot endpoint) => this with
    {
        Source = endpoint.Source != TelemetryKind.Process ? endpoint.Source : Source,
        Health = endpoint.Health != HealthState.Unknown ? endpoint.Health : Health,
        Components = endpoint.Components.Count > 0 ? endpoint.Components : Components,
        CpuPercent = endpoint.CpuPercent ?? CpuPercent,
        WorkingSetBytes = endpoint.WorkingSetBytes ?? WorkingSetBytes,
        ThreadCount = endpoint.ThreadCount ?? ThreadCount,
        Uptime = endpoint.Uptime ?? Uptime,
        ErrorRatePerMinute = endpoint.ErrorRatePerMinute ?? ErrorRatePerMinute,
        RequestRatePerSecond = endpoint.RequestRatePerSecond ?? RequestRatePerSecond,
        RequestP95Ms = endpoint.RequestP95Ms ?? RequestP95Ms,
        HeapUsedBytes = endpoint.HeapUsedBytes ?? HeapUsedBytes,
        HeapMaxBytes = endpoint.HeapMaxBytes ?? HeapMaxBytes,
        DbPoolActive = endpoint.DbPoolActive ?? DbPoolActive,
        DbPoolPending = endpoint.DbPoolPending ?? DbPoolPending,
        DbPoolMax = endpoint.DbPoolMax ?? DbPoolMax,
        EventLoopLagMs = endpoint.EventLoopLagMs ?? EventLoopLagMs,
        GcPauseMsPerSecond = endpoint.GcPauseMsPerSecond ?? GcPauseMsPerSecond,
        StartupSeconds = endpoint.StartupSeconds ?? StartupSeconds,
        LastError = endpoint.LastError ?? LastError
    };

    /// <summary>Carries an endpoint hint/error over onto a locally sampled snapshot.</summary>
    public MetricSnapshot WithEndpointError(string? error) =>
        string.IsNullOrWhiteSpace(error) ? this : this with { LastError = error };
}
