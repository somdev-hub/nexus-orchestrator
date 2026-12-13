using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows.Input;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Mvvm;

namespace Nexus.Orchestrator.ViewModels;

/// <summary>
/// One console in the dashboard split view: a compact, tailing log surface for a running
/// service. Full logs and future telemetry live in the Services tab.
/// </summary>
public sealed class ConsolePaneViewModel : ObservableObject
{
    public const int MaxLines = 250;

    public ConsolePaneViewModel(ServiceItemViewModel service, MainViewModel owner)
    {
        Service = service;
        ActivateCommand = new RelayCommand(() => owner.ActivateService(service));
    }

    public ServiceItemViewModel Service { get; }

    public string ServiceId => Service.Id;

    public ObservableCollection<LogLineViewModel> Lines { get; } = new();

    /// <summary>Switches to the Services tab with this service selected.</summary>
    public ICommand ActivateCommand { get; }

    public bool IsEmpty => Lines.Count == 0;

    public void Append(LogLine line, bool showTimestamps, string? traceUiUrl, string? highlight)
    {
        Lines.Add(new LogLineViewModel(
            line,
            showService: false,
            treatStandardErrorAsError: Service.Definition.Kind != Core.Models.ServiceKind.Docker,
            highlight: highlight,
            traceUiUrl: traceUiUrl,
            showTimestamps: showTimestamps));

        while (Lines.Count > MaxLines)
        {
            Lines.RemoveAt(0);
        }

        if (Lines.Count == 1)
        {
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    public void Clear()
    {
        if (Lines.Count == 0)
        {
            return;
        }

        Lines.Clear();
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>Rebuilds all log lines to reflect a change in the show-timestamps setting.</summary>
    public void SetLines(IEnumerable<LogLine> lines, bool showTimestamps, string? traceUiUrl, string? highlight)
    {
        Clear();

        foreach (var line in lines)
        {
            Lines.Add(new LogLineViewModel(
                line,
                showService: false,
                treatStandardErrorAsError: Service.Definition.Kind != Core.Models.ServiceKind.Docker,
                highlight: highlight,
                traceUiUrl: traceUiUrl,
                showTimestamps: showTimestamps));
        }

        if (Lines.Count == 1)
        {
            OnPropertyChanged(nameof(IsEmpty));
        }
    }
}
