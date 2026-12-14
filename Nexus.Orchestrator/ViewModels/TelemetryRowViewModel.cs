using Microsoft.UI.Xaml.Media;
using Nexus.Orchestrator.Core.Telemetry;
using Nexus.Orchestrator.Mvvm;
using Windows.UI;

namespace Nexus.Orchestrator.ViewModels;

/// <summary>One row on the Telemetry page. Formats a <see cref="MetricSnapshot"/> for display.</summary>
public sealed class TelemetryRowViewModel : ObservableObject
{
    private static readonly Brush UpBrush = new SolidColorBrush(Color.FromArgb(255, 76, 175, 80));
    private static readonly Brush DegradedBrush = new SolidColorBrush(Color.FromArgb(255, 255, 152, 0));
    private static readonly Brush DownBrush = new SolidColorBrush(Color.FromArgb(255, 239, 83, 80));
    private static readonly Brush UnknownBrush = new SolidColorBrush(Color.FromArgb(255, 140, 140, 140));

    private string _sourceText = "Process";
    private string _healthText = "—";
    private string _metricsText = string.Empty;
    private string _hintText = string.Empty;
    private string _updatedText = string.Empty;
    private HealthState _health = HealthState.Unknown;
    private bool _hasTelemetry;

    public TelemetryRowViewModel(ServiceItemViewModel service)
    {
        Service = service;
    }

    public ServiceItemViewModel Service { get; }

    public string Id => Service.Id;

    public string Name => Service.Name;

    public string Group => Service.Group;

    public string StatusText => Service.StatusText;

    public Brush StatusBrush => Service.StatusBrush;

    public string SourceText => _sourceText;

    public string HealthText => _healthText;

    public Brush HealthBrush => _health switch
    {
        HealthState.Up => UpBrush,
        HealthState.Degraded => DegradedBrush,
        HealthState.Down => DownBrush,
        _ => UnknownBrush
    };

    /// <summary>Pipe-free metric chips, for example "CPU 3% · 412 MB · 48 threads · 12.4 req/s".</summary>
    public string MetricsText => _metricsText;

    public string HintText => _hintText;

    public bool HasHint => _hintText.Length > 0;

    public bool HasTelemetry => _hasTelemetry;

    /// <summary>"updated 4s ago", so a frozen endpoint is visible at a glance.</summary>
    public string UpdatedText => _updatedText;

    /// <summary>Thread count from the latest snapshot.</summary>
    public int? ThreadCount => _threadCount;

    /// <summary>Handle count from the latest snapshot.</summary>
    public int? HandleCount => _handleCount;

    /// <summary>Uptime from the latest snapshot.</summary>
    public TimeSpan? Uptime => _uptime;

    /// <summary>Compact uptime text, for example "2h 14m".</summary>
    public string UptimeText => _uptime is TimeSpan uptime && uptime > TimeSpan.Zero
        ? TelemetryFormat.Uptime(uptime)
        : "—";

    /// <summary>Last error from the latest snapshot.</summary>
    public string? LastError => _lastError;

    private int? _threadCount;
    private int? _handleCount;
    private TimeSpan? _uptime;
    private string? _lastError;

    /// <summary>Refreshes the fields that come from the lifecycle snapshot, not telemetry.</summary>
    public void ApplyService()
    {
        OnPropertyChanged(nameof(StatusText), nameof(StatusBrush));
    }

    public void ApplyTelemetry(MetricSnapshot? snapshot)
    {
        if (snapshot is null || snapshot.Source == TelemetryKind.None)
        {
            Clear();
            return;
        }

        _sourceText = SourceLabel(snapshot.Source);
        _health = snapshot.Health;
        _healthText = snapshot.Health switch
        {
            HealthState.Up => "UP",
            HealthState.Degraded => "DEGRADED",
            HealthState.Down => "DOWN",
            _ => "—"
        };
        _metricsText = BuildMetrics(snapshot);
        _hintText = snapshot.LastError ?? string.Empty;
        _threadCount = snapshot.ThreadCount;
        _handleCount = snapshot.HandleCount;
        _uptime = snapshot.Uptime;
        _lastError = snapshot.LastError;

        _hasTelemetry = _metricsText.Length > 0;
        _updatedText = $"updated {DateTimeOffset.UtcNow.ToLocalTime():HH:mm:ss}";

        OnPropertyChanged(
            nameof(SourceText),
            nameof(HealthText),
            nameof(HealthBrush),
            nameof(MetricsText),
            nameof(HintText),
            nameof(HasHint),
            nameof(HasTelemetry),
            nameof(UpdatedText),
            nameof(ThreadCount),
            nameof(HandleCount),
            nameof(Uptime),
            nameof(UptimeText),
            nameof(LastError));
    }

    public void Clear()
    {
        _sourceText = "Process";
        _health = HealthState.Unknown;
        _healthText = "—";
        _metricsText = string.Empty;
        _hintText = string.Empty;
        _threadCount = null;
        _handleCount = null;
        _uptime = null;
        _lastError = null;
        _hasTelemetry = false;
        _updatedText = string.Empty;

        OnPropertyChanged(
            nameof(SourceText),
            nameof(HealthText),
            nameof(HealthBrush),
            nameof(MetricsText),
            nameof(HintText),
            nameof(HasHint),
            nameof(HasTelemetry),
            nameof(UpdatedText),
            nameof(ThreadCount),
            nameof(HandleCount),
            nameof(Uptime),
            nameof(UptimeText),
            nameof(LastError));
    }

    private static string BuildMetrics(MetricSnapshot snapshot)
    {
        var parts = new List<string>(10);

        if (snapshot.CpuPercent is double cpu)
        {
            parts.Add($"CPU {cpu:0.#}%");
        }

        if (snapshot.WorkingSetBytes is long workingSet)
        {
            parts.Add(TelemetryFormat.Bytes(workingSet));
        }

        if (snapshot.ThreadCount is int threads)
        {
            parts.Add($"{threads} threads");
        }

        if (snapshot.Uptime is TimeSpan uptime && uptime > TimeSpan.Zero)
        {
            parts.Add(TelemetryFormat.Uptime(uptime));
        }

        if (snapshot.RequestRatePerSecond is double rate)
        {
            parts.Add($"{rate:0.##} req/s");
        }

        if (snapshot.RequestP95Ms is double p95)
        {
            parts.Add($"p95 {p95:0.#} ms");
        }

        if (snapshot.HeapUsedBytes is double heapUsed)
        {
            var max = snapshot.HeapMaxBytes is double heapMax && heapMax > 0
                ? $" / {TelemetryFormat.Bytes((long)heapMax)}"
                : string.Empty;
            parts.Add($"heap {TelemetryFormat.Bytes((long)heapUsed)}{max}");
        }

        if (snapshot.DbPoolActive is not null ||
            snapshot.DbPoolPending is not null ||
            snapshot.DbPoolMax is not null)
        {
            parts.Add($"db {snapshot.DbPoolActive ?? 0}/{snapshot.DbPoolPending ?? 0}/{snapshot.DbPoolMax ?? 0}");
        }

        if (snapshot.GcPauseMsPerSecond is double gc)
        {
            parts.Add($"GC {gc:0.#} ms/s");
        }

        if (snapshot.EventLoopLagMs is double lag)
        {
            parts.Add($"loop lag {lag:0.#} ms");
        }

        if (snapshot.ErrorRatePerMinute is double errors && errors > 0)
        {
            parts.Add($"{errors:0.#} err/min");
        }

        if (snapshot.WarningRatePerMinute is double warnings && warnings > 0)
        {
            parts.Add($"{warnings:0.#} warn/min");
        }

        if (snapshot.StartupSeconds is double startup)
        {
            parts.Add($"ready {startup:0.#} s");
        }

        var unhealthy = snapshot.Components
            .Where(component => !string.Equals(component.Status, "UP", StringComparison.OrdinalIgnoreCase))
            .Select(component => $"{component.Name} {component.Status}")
            .ToArray();

        if (unhealthy.Length > 0)
        {
            parts.Add("health: " + string.Join(", ", unhealthy));
        }

        return string.Join(" · ", parts);
    }

    private static string SourceLabel(TelemetryKind kind) => kind switch
    {
        TelemetryKind.Actuator => "Actuator",
        TelemetryKind.Scrape => "Scrape",
        TelemetryKind.Docker => "Docker",
        TelemetryKind.None => "Off",
        _ => "Process"
    };
}

/// <summary>Shared compact formatters for telemetry values.</summary>
public static class TelemetryFormat
{
    public static string Bytes(long bytes)
    {
        const double mebibyte = 1024d * 1024d;
        const double gibibyte = mebibyte * 1024d;

        return bytes >= gibibyte
            ? $"{bytes / gibibyte:0.##} GB"
            : $"{bytes / mebibyte:0.#} MB";
    }

    public static string Uptime(TimeSpan value)
    {
        if (value.TotalDays >= 1)
        {
            return $"{(int)value.TotalDays}d {value.Hours}h";
        }

        if (value.TotalHours >= 1)
        {
            return $"{(int)value.TotalHours}h {value.Minutes:00}m";
        }

        if (value.TotalMinutes >= 1)
        {
            return $"{(int)value.TotalMinutes}m {value.Seconds:00}s";
        }

        return $"{Math.Max(0, (int)value.TotalSeconds)}s";
    }
}
