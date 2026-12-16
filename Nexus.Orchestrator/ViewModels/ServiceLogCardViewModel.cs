using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using Microsoft.UI.Xaml.Media;
using Nexus.Orchestrator.Charts;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Mvvm;

namespace Nexus.Orchestrator.ViewModels;

/// <summary>
/// One row of the Dashboard's Services log view: a severity histogram for the service beside
/// its live log tail, so a noisy or failing service is obvious at a glance.
/// </summary>
public sealed class ServiceLogCardViewModel : ObservableObject
{
    /// <summary>Lines kept per card; the histogram carries the longer history.</summary>
    public const int MaxLines = 400;

    public ServiceLogCardViewModel(ServiceItemViewModel service, MainViewModel owner)
    {
        Service = service;
        ServiceId = service.Id;
        _owner = owner;
        _isWordWrapEnabled = owner.IsDashboardWordWrapEnabled;

        ToggleFollowCommand = new RelayCommand(() => IsFollowing = !IsFollowing, () => true);
        SelectCommand = new RelayCommand(() => _owner.SelectServiceFromCard(Service), () => true);
        TogglePauseCommand = new RelayCommand(() => IsPaused = !IsPaused);
        ClearLogsCommand = new RelayCommand(() => _owner.ClearDashboardServiceLogs(ServiceId));
    }

    public ServiceItemViewModel Service { get; }

    public string ServiceId { get; }

    public ObservableCollection<LogLineViewModel> Lines { get; } = new();

    /// <summary>Rolling 15-minute severity histogram, refreshed once per second.</summary>
    public LogLevelTimelineSnapshot? Chart
    {
        get => _chart;
        private set
        {
            if (SetProperty(ref _chart, value))
            {
                OnPropertyChanged(
                    nameof(WindowText),
                    nameof(DebugTotalText),
                    nameof(InformationTotalText),
                    nameof(WarningTotalText),
                    nameof(ErrorTotalText));
            }
        }
    }
    private LogLevelTimelineSnapshot? _chart;

    public string WindowText
    {
        get
        {
            var minutes = (_chart?.Buckets.Count ?? 0) * (_chart?.BucketSeconds ?? 0) / 60;
            return minutes > 0 ? $"last {minutes} min" : "severity";
        }
    }

    public string DebugTotalText => FormatCount(_chart?.Debug ?? 0);

    public string InformationTotalText => FormatCount(_chart?.Information ?? 0);

    public string WarningTotalText => FormatCount(_chart?.Warning ?? 0);

    public string ErrorTotalText => FormatCount(_chart?.Error ?? 0);

    public Brush DebugBrush => LogLevelPalette.DebugBrush;

    public Brush InformationBrush => LogLevelPalette.InformationBrush;

    public Brush WarningBrush => LogLevelPalette.WarningBrush;

    public Brush ErrorBrush => LogLevelPalette.ErrorBrush;

    public string LineCountText => Lines.Count == 1 ? "1 line" : $"{Lines.Count:N0} lines";

    /// <summary>Publishes a fresh histogram; called on the UI thread once per second.</summary>
    public void SetChart(LogLevelTimelineSnapshot snapshot) => Chart = snapshot;

    public bool IsEmpty => Lines.Count == 0;

    /// <summary>When true, new lines scroll into view; when false, the user is reading back.</summary>
    public bool IsFollowing
    {
        get => _isFollowing;
        set
        {
            if (SetProperty(ref _isFollowing, value))
            {
                OnPropertyChanged(nameof(FollowLabel));
            }
        }
    }
    private bool _isFollowing = true;

    public string FollowLabel => IsFollowing ? "Following" : "Paused";

    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            if (SetProperty(ref _isPaused, value))
            {
                OnPropertyChanged(nameof(PauseLabel));
            }
        }
    }
    private bool _isPaused;

    public string PauseLabel => IsPaused ? "Resume" : "Pause";

    public bool IsWordWrapEnabled
    {
        get => _isWordWrapEnabled;
        set => SetProperty(ref _isWordWrapEnabled, value);
    }
    private bool _isWordWrapEnabled;

    public ICommand ToggleFollowCommand { get; }

    /// <summary>Selects this card's service in the rail (and the details strip).</summary>
    public ICommand SelectCommand { get; }

    public ICommand TogglePauseCommand { get; }

    public ICommand ClearLogsCommand { get; }

    public void Append(LogLine line, string? traceUiUrl, string? highlight)
    {
        Lines.Add(CreateLineViewModel(line, traceUiUrl, highlight));

        while (Lines.Count > MaxLines)
        {
            Lines.RemoveAt(0);
        }

        OnPropertyChanged(nameof(LineCountText), nameof(IsEmpty));
    }

    /// <summary>Replaces the tail with the retained history, used when the view is entered.</summary>
    public void Load(IEnumerable<LogLine> lines, string? traceUiUrl, string? highlight)
    {
        Lines.Clear();

        foreach (var line in lines)
        {
            Lines.Add(CreateLineViewModel(line, traceUiUrl, highlight));
        }

        OnPropertyChanged(nameof(LineCountText), nameof(IsEmpty));
    }

    public void Clear()
    {
        if (Lines.Count == 0)
        {
            return;
        }

        Lines.Clear();
        OnPropertyChanged(nameof(LineCountText), nameof(IsEmpty));
    }

    /// <summary>Formats a total the way the histogram legend does: 759 K, 34.9 K, 18.</summary>
    public static string FormatCount(long value)
    {
        if (value >= 1_000_000_000)
        {
            return (value / 1_000_000_000d).ToString("0.#", CultureInfo.CurrentCulture) + " B";
        }

        if (value >= 1_000_000)
        {
            return (value / 1_000_000d).ToString("0.#", CultureInfo.CurrentCulture) + " M";
        }

        if (value >= 1_000)
        {
            return (value / 1_000d).ToString("0.#", CultureInfo.CurrentCulture) + " K";
        }

        return value.ToString("N0", CultureInfo.CurrentCulture);
    }

    private LogLineViewModel CreateLineViewModel(LogLine line, string? traceUiUrl, string? highlight) =>
        new(
            line,
            showService: false,
            treatStandardErrorAsError: Service.Definition.Kind != ServiceKind.Docker,
            highlight: highlight,
            traceUiUrl: traceUiUrl,
            showTimestamps: false,
            colorSlot: _owner.GetColorSlot(line.ServiceId),
            showTimestampColumn: _owner.ShowDashboardTimestamps);

    private readonly MainViewModel _owner;
}
