using Microsoft.UI.Xaml.Media;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Orchestration;
using Nexus.Orchestrator.Core.Processes;
using Nexus.Orchestrator.Core.Telemetry;
using Nexus.Orchestrator.Mvvm;
using Windows.UI;

namespace Nexus.Orchestrator.ViewModels;

public sealed class ServiceItemViewModel : ObservableObject
{
    private static readonly Brush RunningBrush = new SolidColorBrush(Color.FromArgb(255, 76, 175, 80));
    private static readonly Brush StartingBrush = new SolidColorBrush(Color.FromArgb(255, 255, 179, 0));
    private static readonly Brush UnhealthyBrush = new SolidColorBrush(Color.FromArgb(255, 255, 152, 0));
    private static readonly Brush FailedBrush = new SolidColorBrush(Color.FromArgb(255, 239, 83, 80));
    private static readonly Brush StoppedBrush = new SolidColorBrush(Color.FromArgb(255, 140, 140, 140));

    private ServiceStatus _status = ServiceStatus.Stopped;
    private string _detail = string.Empty;
    private string _healthText = string.Empty;
    private string _telemetryText = string.Empty;
    private int? _processId;
    private int? _portOwnerProcessId;
    private int? _processTreeCount;
    private string? _waitingOnServiceId;
    private bool _isExternallyManaged;

    public ServiceItemViewModel(ServiceDefinition definition)
    {
        Definition = definition;
        _detail = BuildDetail(null);
    }

    public ServiceDefinition Definition { get; }

    public string Id => Definition.Id;

    /// <summary>Stable identity color slot (0..5), set by MainViewModel after color allocation.</summary>
    public int ColorSlot { get; internal set; }

    public string Name =>
        string.IsNullOrWhiteSpace(Definition.Name) ? Definition.Id : Definition.Name;

    public override string ToString() => Name;

    public string Group => string.IsNullOrWhiteSpace(Definition.Group) ? "other" : Definition.Group!;

    public bool IsRunnable => Definition.IsRunnable;

    public ServiceStatus Status => _status;

    /// <summary>True while the target is running, starting, or unhealthy (dashboard console shown).</summary>
    public bool IsActive =>
        IsRunnable && _status is ServiceStatus.Running or ServiceStatus.Starting or ServiceStatus.Unhealthy;

    public string IconGlyph => Group.ToLowerInvariant() switch
    {
        "docker" => "\uE7B8",
        "frontend" => "\uE774",
        "infrastructure" => "\uE90F",
        "backend" => "\uE7C3",
        _ => "\uE713"
    };

    public string StatusText => _status switch
    {
        ServiceStatus.Running => "Running",
        ServiceStatus.Starting => "Starting",
        ServiceStatus.Stopping => "Stopping",
        ServiceStatus.Unhealthy => "Unhealthy",
        ServiceStatus.WaitingOnDependency =>
            string.IsNullOrWhiteSpace(_waitingOnServiceId)
                ? "Waiting on dependency"
                : $"Waiting on {_waitingOnServiceId}",
        ServiceStatus.Failed => "Failed",
        _ => "Stopped"
    };

    public Brush StatusBrush => _status switch
    {
        ServiceStatus.Running => RunningBrush,
        ServiceStatus.Starting or ServiceStatus.Stopping or ServiceStatus.WaitingOnDependency => StartingBrush,
        ServiceStatus.Unhealthy => UnhealthyBrush,
        ServiceStatus.Failed => FailedBrush,
        _ => StoppedBrush
    };

    /// <summary>Compact second line under the service name.</summary>
    public string Detail => _detail;

    public string HealthText => _healthText;

    /// <summary>Compact live metrics line, for example "CPU 3% · 412 MB · 2m 14s · 2 err/min".</summary>
    public string TelemetryText => _telemetryText;

    public bool HasTelemetry => _telemetryText.Length > 0;

    public int? ProcessId => _processId;

    /// <summary>True when the current process was started outside the orchestrator.</summary>
    public bool IsAdoptedExternal => _isExternallyManaged;

    /// <summary>
    /// Confirmation text for Stop/Restart on an adopted external process. Names the PID and
    /// process name, because stopping an external process can affect unrelated user work.
    /// </summary>
    public string AdoptedActionMessage =>
        _isExternallyManaged && _processId is int adoptedPid
            ? $"This service is running as an external process: PID {adoptedPid} ({ProcessInfo.GetDisplayName(adoptedPid)}). Stopping it will terminate that process. Continue?"
            : string.Empty;

    public bool CanStart =>
        IsRunnable && _status is ServiceStatus.Stopped or ServiceStatus.Failed;

    public bool CanStop =>
        _status is ServiceStatus.Running or ServiceStatus.Starting or ServiceStatus.Unhealthy;

    /// <summary>Compact tooltip: the command line that will run, or the monitor note.</summary>
    public string Tooltip
    {
        get
        {
            if (Definition.Kind == ServiceKind.Endpoint)
            {
                return "Monitored only";
            }

            if (string.IsNullOrWhiteSpace(Definition.Command))
            {
                return "No command configured";
            }

            var args = Definition.Args.Count > 0
                ? " " + string.Join(' ', Definition.Args)
                : string.Empty;

            return Definition.Command + args;
        }
    }

    public void Apply(ServiceSnapshot snapshot)
    {
        var healthChanged = _detail != BuildDetail(snapshot) || _healthText != (snapshot.HealthMessage ?? string.Empty);

        _status = snapshot.Status;
        _processId = snapshot.ProcessId;
        _portOwnerProcessId = snapshot.PortOwnerProcessId;
        _processTreeCount = snapshot.ProcessTreeCount;
        _waitingOnServiceId = snapshot.WaitingOnServiceId;
        _isExternallyManaged = snapshot.IsExternallyManaged;
        _detail = BuildDetail(snapshot);
        _healthText = snapshot.HealthMessage ?? string.Empty;

        if (healthChanged)
        {
            OnPropertyChanged(nameof(Detail), nameof(HealthText));
        }

        OnPropertyChanged(
            nameof(Status),
            nameof(StatusText),
            nameof(StatusBrush),
            nameof(IsActive),
            nameof(ProcessId),
            nameof(CanStart),
            nameof(CanStop));
    }

    /// <summary>
    /// Applies a telemetry snapshot without touching the status/detail path, so a 5-second metric
    /// tick never re-runs <see cref="Apply"/> or rebuilds the card description.
    /// </summary>
    public void ApplyTelemetry(MetricSnapshot? snapshot)
    {
        var text = FormatTelemetry(snapshot);

        if (string.Equals(text, _telemetryText, StringComparison.Ordinal))
        {
            return;
        }

        _telemetryText = text;
        OnPropertyChanged(nameof(TelemetryText), nameof(HasTelemetry));
    }

    private static string FormatTelemetry(MetricSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return string.Empty;
        }

        var parts = new List<string>(5);

        if (snapshot.CpuPercent is double cpu)
        {
            parts.Add($"CPU {cpu:0.#}%");
        }

        if (snapshot.WorkingSetBytes is long workingSet)
        {
            parts.Add(FormatBytes(workingSet));
        }

        if (snapshot.Uptime is TimeSpan uptime && uptime > TimeSpan.Zero)
        {
            parts.Add(FormatUptime(uptime));
        }

        if (snapshot.ErrorRatePerMinute is double errors && errors > 0)
        {
            parts.Add($"{errors:0.#} err/min");
        }

        if (snapshot.WarningRatePerMinute is double warnings && warnings > 0)
        {
            parts.Add($"{warnings:0.#} warn/min");
        }

        return string.Join(" · ", parts);
    }

    private static string FormatBytes(long bytes)
    {
        const double mebibyte = 1024d * 1024d;
        const double gibibyte = mebibyte * 1024d;

        return bytes >= gibibyte
            ? $"{bytes / gibibyte:0.##} GB"
            : $"{bytes / mebibyte:0} MB";
    }

    private static string FormatUptime(TimeSpan value)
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

    private string BuildDetail(ServiceSnapshot? snapshot)
    {
        var parts = new List<string>();

        if (snapshot is { IsExternallyManaged: true, ProcessId: int externalPid })
        {
            parts.Add($"external PID {externalPid}");
        }
        else if (snapshot?.ProcessId is int pid)
        {
            parts.Add($"launcher PID {pid}");

            if (snapshot.PortOwnerProcessId is int serverPid && serverPid != pid)
            {
                parts.Add($"server PID {serverPid}");
            }
            else
            {
                parts.Add($"server PID {pid}");
            }
        }

        if (snapshot?.ProcessTreeCount is > 1)
        {
            parts.Add($"{snapshot.ProcessTreeCount} procs");
        }

        if (snapshot is { IsExternallyManaged: true })
        {
            parts.Add("live logs unavailable");
        }

        if (Definition.Ports.Count > 0)
        {
            parts.Add($":{string.Join(",", Definition.Ports)}");
        }

        // Healthy services show their health note (for example "pid 1234"); an unhealthy one
        // shows why (for example "Docker engine unavailable — retrying…"), which is the only
        // place the disconnected state becomes visible on the card.
        if (snapshot is { } current &&
            !string.IsNullOrWhiteSpace(current.HealthMessage) &&
            (current.IsHealthy || current.Status is ServiceStatus.Unhealthy))
        {
            parts.Add(current.HealthMessage);
        }

        if (!string.IsNullOrWhiteSpace(snapshot?.LastError))
        {
            parts.Add(snapshot!.LastError!);
        }

        if (parts.Count == 0)
        {
            parts.Add(Definition.Kind == ServiceKind.Endpoint ? "monitor only" : "not running");
        }

        return string.Join(" · ", parts);
    }
}
