using System.Collections.ObjectModel;
using System.Text;
using System.Windows.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Mvvm;
using Windows.UI;

namespace Nexus.Orchestrator.ViewModels;

/// <summary>
/// One card in Split mode: a dedicated, tailing log surface for a single service.
/// Each card has its own header (status, service tag, follow pill, copy/collapse actions),
/// its own line collection, follow state and collapsed state.
/// </summary>
public sealed class LogPaneViewModel : ObservableObject
{
    public const int MaxLines = 2000;

    private static readonly Brush FollowingBrush = ResolveBrush(
        "SystemFillColorSuccessBrush",
        Color.FromArgb(255, 108, 203, 95));

    private static readonly Brush PausedBrush = ResolveBrush(
        "TextFillColorTertiaryBrush",
        Color.FromArgb(255, 160, 160, 160));

    public LogPaneViewModel(ServiceItemViewModel service, MainViewModel owner)
    {
        Service = service;
        ServiceId = service.Id;
        _owner = owner;
        _isWordWrapEnabled = owner.IsDashboardWordWrapEnabled;

        JumpToLatestCommand = new RelayCommand(
            () =>
            {
                IsFollowing = true;
                OnPropertyChanged(nameof(IsFollowing));
            },
            () => Lines.Count > 0);

        ToggleFollowCommand = new RelayCommand(
            () => IsFollowing = !IsFollowing,
            () => true);

        ToggleCollapsedCommand = new RelayCommand(() => IsCollapsed = !IsCollapsed, () => true);
        TogglePauseCommand = new RelayCommand(() => IsPaused = !IsPaused);
        ClearLogsCommand = new RelayCommand(() => _owner.ClearDashboardServiceLogs(ServiceId));
    }

    public ServiceItemViewModel Service { get; }

    public string ServiceId { get; }

    public ObservableCollection<LogLineViewModel> Lines { get; } = new();

    /// <summary>When true, new lines auto-scroll into view; when false, the user is free to scroll back.</summary>
    public bool IsFollowing
    {
        get => _isFollowing;
        set
        {
            if (SetProperty(ref _isFollowing, value))
            {
                OnPropertyChanged(nameof(FollowLabel), nameof(FollowDotBrush));
            }
        }
    }
    private bool _isFollowing = true;

    public string FollowLabel => IsFollowing ? "Following" : "Paused";

    /// <summary>Green while tailing, muted while the user reads back.</summary>
    public Brush FollowDotBrush => IsFollowing ? FollowingBrush : PausedBrush;

    /// <summary>Collapsed cards keep their header and hide the log body.</summary>
    public bool IsCollapsed
    {
        get => _isCollapsed;
        set
        {
            if (SetProperty(ref _isCollapsed, value))
            {
                OnPropertyChanged(nameof(BodyVisibility), nameof(CollapseGlyph), nameof(CollapseLabel));
            }
        }
    }
    private bool _isCollapsed;

    public Visibility BodyVisibility => IsCollapsed ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Chevron pointing up while the body is open, down while collapsed.</summary>
    public string CollapseGlyph => IsCollapsed ? "\uE70D" : "\uE70E";

    public string CollapseLabel => IsCollapsed ? "Expand this service's logs" : "Collapse this service's logs";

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

    public string LineCountText => Lines.Count == 1 ? "1 line" : $"{Lines.Count:N0} lines";

    public ICommand JumpToLatestCommand { get; }

    public ICommand ToggleFollowCommand { get; }

    public ICommand ToggleCollapsedCommand { get; }

    public ICommand TogglePauseCommand { get; }

    public ICommand ClearLogsCommand { get; }

    public void Append(LogLine line, bool showTimestamps, string? traceUiUrl, string? highlight)
    {
        Lines.Add(new LogLineViewModel(
            line,
            showService: false,
            treatStandardErrorAsError: Service.Definition.Kind != Core.Models.ServiceKind.Docker,
            highlight: highlight,
            traceUiUrl: traceUiUrl,
            showTimestamps: showTimestamps,
            colorSlot: _owner.GetColorSlot(line.ServiceId),
            showTimestampColumn: _owner.ShowDashboardTimestamps));

        while (Lines.Count > MaxLines)
        {
            Lines.RemoveAt(0);
        }

        OnPropertyChanged(nameof(LineCountText));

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
        OnPropertyChanged(nameof(IsEmpty), nameof(LineCountText));
    }

    public bool IsEmpty => Lines.Count == 0;

    /// <summary>This card's lines as plain text, for the header's copy action.</summary>
    public string BuildExportText()
    {
        var builder = new StringBuilder();

        foreach (var line in Lines)
        {
            if (builder.Length > 0)
            {
                builder.AppendLine();
            }

            builder.Append(line.ToExportText());
        }

        return builder.ToString();
    }

    private readonly MainViewModel _owner;

    private static Brush ResolveBrush(string resourceKey, Color fallback)
    {
        if (Application.Current?.Resources.TryGetValue(resourceKey, out var value) == true &&
            value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }
}
