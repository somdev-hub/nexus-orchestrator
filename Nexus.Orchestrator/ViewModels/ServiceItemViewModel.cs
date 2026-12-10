using Microsoft.UI.Xaml.Media;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Orchestration;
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
    private int? _processId;

    public ServiceItemViewModel(ServiceDefinition definition)
    {
        Definition = definition;
        _detail = BuildDetail(null);
    }

    public ServiceDefinition Definition { get; }

    public string Id => Definition.Id;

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
        ServiceStatus.Failed => "Failed",
        _ => "Stopped"
    };

    public Brush StatusBrush => _status switch
    {
        ServiceStatus.Running => RunningBrush,
        ServiceStatus.Starting or ServiceStatus.Stopping => StartingBrush,
        ServiceStatus.Unhealthy => UnhealthyBrush,
        ServiceStatus.Failed => FailedBrush,
        _ => StoppedBrush
    };

    /// <summary>Compact second line under the service name.</summary>
    public string Detail => _detail;

    public string HealthText => _healthText;

    public int? ProcessId => _processId;

    public bool CanStart =>
        IsRunnable && _status is ServiceStatus.Stopped or ServiceStatus.Failed;

    public bool CanStop =>
        _status is ServiceStatus.Running or ServiceStatus.Starting or ServiceStatus.Unhealthy;

    public string Tooltip
    {
        get
        {
            var parts = new List<string>
            {
                $"Id: {Id}",
                $"Kind: {Definition.Kind}",
                $"Group: {Group}"
            };

            if (!string.IsNullOrWhiteSpace(Definition.Command))
            {
                var args = Definition.Args.Count > 0 ? " " + string.Join(' ', Definition.Args) : string.Empty;
                parts.Add($"Command: {Definition.Command}{args}");
            }

            if (!string.IsNullOrWhiteSpace(Definition.ResolvedWorkingDirectory))
            {
                parts.Add($"Working directory: {Definition.ResolvedWorkingDirectory}");
            }

            if (!string.IsNullOrWhiteSpace(Definition.Health?.Url))
            {
                parts.Add($"Health: {Definition.Health.Url}");
            }
            else if (Definition.Health?.Type == HealthCheckType.Tcp)
            {
                parts.Add($"Health: tcp {Definition.Health.Host}:{Definition.Health.Port}");
            }

            if (Definition.DependsOn.Count > 0)
            {
                parts.Add($"Depends on: {string.Join(", ", Definition.DependsOn)}");
            }

            if (!string.IsNullOrWhiteSpace(Definition.OpenUrl))
            {
                parts.Add($"URL: {Definition.OpenUrl}");
            }

            return string.Join(Environment.NewLine, parts);
        }
    }

    public void Apply(ServiceSnapshot snapshot)
    {
        var healthChanged = _detail != BuildDetail(snapshot) || _healthText != (snapshot.HealthMessage ?? string.Empty);

        _status = snapshot.Status;
        _processId = snapshot.ProcessId;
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

    private string BuildDetail(ServiceSnapshot? snapshot)
    {
        var parts = new List<string>();

        if (snapshot?.ProcessId is int pid)
        {
            parts.Add($"PID {pid}");

            if (snapshot.ProcessTreeCount is > 1)
            {
                parts.Add($"{snapshot.ProcessTreeCount} procs");
            }
        }

        if (Definition.Ports.Count > 0)
        {
            parts.Add($":{string.Join(",", Definition.Ports)}");

            var owner = snapshot?.PortOwnerProcessId;
            if (owner is int portPid && portPid != snapshot?.ProcessId)
            {
                parts.Add($"port PID {portPid}");
            }
        }

        if (snapshot is { IsHealthy: true } && !string.IsNullOrWhiteSpace(snapshot.HealthMessage))
        {
            parts.Add(snapshot.HealthMessage);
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
