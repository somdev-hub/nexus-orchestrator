using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Nexus.Orchestrator.Charts;
using Nexus.Orchestrator.Core.Configuration;
using Nexus.Orchestrator.Core.Docker;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Orchestration;
using Nexus.Orchestrator.Core.Processes;
using Nexus.Orchestrator.Core.Services;
using Nexus.Orchestrator.Core.Telemetry;
using Nexus.Orchestrator.Mvvm;

namespace Nexus.Orchestrator.ViewModels;

public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private const int MaxUiLogLines = 3000;
    private const int MaxConsolePaneLines = 250;
    private const int MaxDashboardLogLines = 4000;

    private readonly DispatcherQueue _dispatcher;
    private readonly ConcurrentQueue<LogLine> _pendingLines = new();
    private readonly ConcurrentQueue<LogLine> _pendingDashboardLines = new();
    private readonly ConcurrentQueue<LogLine> _pendingPaneLines = new();
    private readonly DispatcherTimer _logTimer;
    private readonly DispatcherTimer _dockerStateTimer;
    private readonly List<Action> _commandRaisers = new();
    private readonly Dictionary<string, ConsolePaneViewModel> _consolesById =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _logVisibleServices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ISettingsStore? _settings;
    private readonly ServiceColorAllocator? _colors;
    private readonly ILogger<MainViewModel>? _log;
    private readonly IDockerEngineClient? _docker;

    private OrchestratorEngine? _engine;
    private OrchestratorConfig? _config;
    private LogHub? _logs;
    private ServiceItemViewModel? _selectedService;
    private TelemetryRowViewModel? _selectedTelemetryService;
    private WorkspaceItemViewModel? _activeWorkspace;
    private string? _selectedProfile;
    private string? _pendingSelectionId;
    private string _filterText = string.Empty;
    private LogSeverity _minimumLogSeverity;
    private int _logLevelIndex;
    private string _statusMessage = "Loading configuration…";
    private string _configPath = string.Empty;
    private string _configIssueText = string.Empty;
    private string _summaryText = string.Empty;
    private bool _isBusy;
    private bool _disposed;
    private int _selectedSection;
    private int _telemetryTab;
    private bool _isServiceDetailOpen;
    private bool _bulkSelection;
    private ServiceRailItemViewModel? _selectedRail;
    private bool _isDashboardLogPaused;
    private bool _isDashboardWordWrapEnabled = true;
    private bool _isDashboardAutoScrollEnabled = true;
    private bool _showDashboardTimestamps = true;
    private bool _showTimestamps;
    private string _dockerConnectionText = "Docker state unknown";
    private Geometry? _selectedSparkline;
    private readonly DispatcherTimer _statusMessageClearTimer;
    private readonly DispatcherTimer _splitNoticeTimer;
    private readonly DispatcherTimer _serviceChartTimer;
    private readonly TelemetryHistoryStore _telemetryHistoryStore = new();

    public MainViewModel(
        DispatcherQueue dispatcher,
        ISettingsStore? settings = null,
        ServiceColorAllocator? colors = null,
        ILogger<MainViewModel>? log = null,
        IDockerEngineClient? docker = null)
    {
        _dispatcher = dispatcher;
        _settings = settings;
        _colors = colors;
        _log = log;
        _docker = docker;

        StartAllCommand = CreateAsyncCommand(
            () => RunAsync("Starting all services…", () => _engine!.StartAllAsync()),
            () => _engine is not null && !IsBusy && Services.Any(service => service.CanStart));

        StopAllCommand = CreateAsyncCommand(
            () => RunAsync("Stopping all services…", () => _engine!.StopAllAsync()),
            () => _engine is not null && !IsBusy && Services.Any(service => service.CanStop));

        RestartAllCommand = CreateAsyncCommand(
            () => RestartWithFreshLogsAsync(
                "Restarting all running services…",
                Services.Where(service => service.CanStop).Select(service => service.Id),
                () => _engine!.RestartAllAsync()),
            () => _engine is not null && !IsBusy && Services.Any(service => service.CanStop));

        StartSelectedCommand = CreateAsyncCommand(
            () => RunAsync("Starting selected services…", () => _engine!.StartManyAsync(SelectedServiceIds)),
            () => _engine is not null &&
                  !IsBusy &&
                  SelectionOptions.Any(option => option.IsSelected && option.Service.CanStart));

        StopSelectedCommand = CreateAsyncCommand(
            () => RunAsync("Stopping selected services…", () => _engine!.StopManyAsync(SelectedServiceIds)),
            () => _engine is not null &&
                  !IsBusy &&
                  SelectionOptions.Any(option => option.IsSelected && option.Service.CanStop));

        RestartSelectedCommand = CreateAsyncCommand(
            () => RestartWithFreshLogsAsync(
                "Restarting selected services…",
                SelectionOptions
                    .Where(option => option.IsSelected && option.Service.CanStop)
                    .Select(option => option.Service.Id),
                () => _engine!.RestartManyAsync(SelectedServiceIds)),
            () => _engine is not null &&
                  !IsBusy &&
                  SelectionOptions.Any(option => option.IsSelected && option.Service.CanStop));

        StartProfileCommand = CreateAsyncCommand(
            () => RunAsync(
                $"Starting profile '{SelectedProfile}'…",
                () => _engine!.StartProfileAsync(SelectedProfile!)),
            () => _engine is not null && !IsBusy && !string.IsNullOrWhiteSpace(SelectedProfile));

        StartAutoStartCommand = CreateAsyncCommand(
            () => RunAsync("Starting the auto-start set…", () => _engine!.StartAutoStartAsync()),
            () => _engine is not null && !IsBusy && Services.Any(service => service.CanStart));

        StartCommand = CreateAsyncCommand(
            () => RunAsync($"Starting {SelectedService?.Name}…", () => _engine!.StartAsync(SelectedService!.Id)),
            () => _engine is not null && !IsBusy && SelectedService is { CanStart: true });

        StopCommand = CreateAsyncCommand(
            () => RunAsync($"Stopping {SelectedService?.Name}…", () => _engine!.StopAsync(SelectedService!.Id)),
            () => _engine is not null && !IsBusy && SelectedService is { CanStop: true });

        RestartCommand = CreateAsyncCommand(
            () => RestartWithFreshLogsAsync(
                $"Restarting {SelectedService?.Name}…",
                new[] { SelectedService!.Id },
                () => _engine!.RestartAsync(SelectedService!.Id)),
            () => _engine is not null && !IsBusy && SelectedService is { CanStop: true });

        OpenCommand = CreateCommand(OpenSelectedFolder, () => !string.IsNullOrWhiteSpace(ResolveSelectedFolder()));
        OpenConfigCommand = CreateCommand(OpenConfigLocation, () => !string.IsNullOrWhiteSpace(ConfigPath));
        ClearLogsCommand = CreateCommand(ClearSelectedLogs, () => SelectedService is not null && Lines.Count > 0);
        OpenJaegerCommand = CreateCommand(OpenJaeger, () => HasTraceUi);

        OpenCommandPaletteCommand = CreateCommand(
            () => CommandPaletteRequested?.Invoke(this, EventArgs.Empty),
            () => true);

        ToggleDashboardPauseCommand = CreateCommand(
            () => IsDashboardLogPaused = !IsDashboardLogPaused,
            () => true);

        _jumpToLatestCommand = new RelayCommand(
            () =>
            {
                foreach (var pane in SplitPanes)
                {
                    pane.IsFollowing = true;
                }
            },
            () => SplitPanes.Count > 0);

        ToggleDashboardWordWrapCommand = CreateCommand(
            () => IsDashboardWordWrapEnabled = !IsDashboardWordWrapEnabled,
            () => true);

        ClearDashboardLogsCommand = CreateCommand(
            ClearDashboardLogs,
            () => HasDashboardOutput);

        ShowDashboardErrorsOnlyCommand = CreateCommand(
            () =>
            {
                LogLevelIndex = 3;
                RefreshDashboardLogs();
            },
            () => !IsBusy);

        OpenSelectedServiceUrlCommand = CreateCommand(
            OpenSelectedServiceUrl,
            () => HasSelectedServiceUrl);

        ShowAttentionErrorCommand = CreateCommand(
            ShowPrimaryAttentionError,
            () => PrimaryAttention is not null);

        RestartAttentionServiceCommand = CreateAsyncCommand(
            RestartPrimaryAttentionServiceAsync,
            () => PrimaryAttention is not null && !IsBusy);

        _logTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _logTimer.Tick += (_, _) =>
        {
            DrainPendingLines();
            DrainDashboardPendingLines();
            DrainPendingPaneLines();
        };

        _dockerStateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _dockerStateTimer.Tick += async (_, _) => await RefreshDockerConnectionStateAsync();
        _ = RefreshDockerConnectionStateAsync();

        _statusMessageClearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _statusMessageClearTimer.Tick += (_, _) =>
        {
            _statusMessageClearTimer.Stop();
            if (!string.IsNullOrWhiteSpace(StatusMessage))
            {
                StatusMessage = "Ready.";
            }
        };

        _splitNoticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _splitNoticeTimer.Tick += (_, _) => HideSplitModeNotice();

        // The Services view repaints its histograms once per second; the log tails drain at 10 Hz.
        _serviceChartTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _serviceChartTimer.Tick += (_, _) => RefreshServiceCardCharts();
    }

    public ObservableCollection<ServiceItemViewModel> Services { get; } = new();

    public ObservableCollection<ServiceGroupViewModel> ServiceGroups { get; } = new();

    /// <summary>Workspaces in the configuration document.</summary>
    public ObservableCollection<WorkspaceItemViewModel> Workspaces { get; } = new();

    /// <summary>One live console per active service, tiled on the dashboard.</summary>
    public ObservableCollection<ConsolePaneViewModel> Consoles { get; } = new();

    public ObservableCollection<ServiceSelectionViewModel> SelectionOptions { get; } = new();

    /// <summary>One row per service on the Telemetry page.</summary>
    public ObservableCollection<TelemetryRowViewModel> TelemetryRows { get; } = new();

    /// <summary>Grouped service rail rows on the Dashboard. Order matches the rail design.</summary>
    public ObservableCollection<ServiceRailGroupViewModel> RailGroups { get; } = new();

    /// <summary>Merged, timestamp-ordered log lines for the visible services in Combined mode.</summary>
    public ObservableCollection<LogLineViewModel> DashboardLines { get; } = new();

    /// <summary>Failed/unhealthy/dependency-blocked services surfaced by the attention banner.</summary>
    public ObservableCollection<AttentionItemViewModel> AttentionItems { get; } = new();

    /// <summary>Rolling history store for telemetry snapshots, used by the charts.</summary>
    public TelemetryHistoryStore TelemetryHistoryStore => _telemetryHistoryStore;

    /// <summary>Raised whenever a new snapshot is appended to the history store.</summary>
    public event EventHandler? TelemetryHistoryStoreUpdated;

    /// <summary>Current telemetry tab: 0 = common/overview, 1 = service-specific.</summary>
    public int TelemetryTab
    {
        get => _telemetryTab;
        set
        {
            if (SetProperty(ref _telemetryTab, value))
            {
                OnPropertyChanged(nameof(IsCommonTelemetryVisible), nameof(IsServiceTelemetryVisible));
            }
        }
    }

    public bool IsCommonTelemetryVisible => _telemetryTab == 0;

    public bool IsServiceTelemetryVisible => _telemetryTab == 1;

    /// <summary>Total number of services in the active workspace.</summary>
    public int TotalServices => Services.Count;

    /// <summary>Number of services currently reporting healthy (UP).</summary>
    public int HealthyServices => TelemetryRows.Count(row => row.HealthText == "UP");

    /// <summary>Number of services currently reporting unhealthy (not UP).</summary>
    public int UnhealthyServices => TelemetryRows.Count(row => row.HealthText != "UP");

    /// <summary>Number of services needing attention (degraded or down).</summary>
    public int NeedAttentionServices => TelemetryRows.Count(row => row.HealthText is "DEGRADED" or "DOWN");

    /// <summary>Number of services that are stopped or failed.</summary>
    public int StoppedServices => Services.Count(service => service.Status is ServiceStatus.Stopped or ServiceStatus.Failed);

    /// <summary>Full log of the service opened from the Services tab.</summary>
    public ObservableCollection<LogLineViewModel> Lines { get; } = new();

    public ObservableCollection<string> Profiles { get; } = new();

    public ICommand StartAllCommand { get; }

    public ICommand StopAllCommand { get; }

    public ICommand RestartAllCommand { get; }

    public ICommand StartSelectedCommand { get; }

    public ICommand StopSelectedCommand { get; }

    public ICommand RestartSelectedCommand { get; }

    public ICommand StartProfileCommand { get; }

    public ICommand StartAutoStartCommand { get; }

    public ICommand StartCommand { get; }

    public ICommand StopCommand { get; }

    public ICommand RestartCommand { get; }

    public ICommand OpenCommand { get; }

    public ICommand OpenConfigCommand { get; }

    public ICommand ClearLogsCommand { get; }

    public ICommand OpenJaegerCommand { get; }

    public ICommand OpenCommandPaletteCommand { get; }

    /// <summary>Raised when the view should show the command palette.</summary>
    public event EventHandler? CommandPaletteRequested;

    public ICommand ToggleDashboardPauseCommand { get; }

    public ICommand ToggleDashboardWordWrapCommand { get; }

    public ICommand ClearDashboardLogsCommand { get; }

    public ICommand ShowDashboardErrorsOnlyCommand { get; }

    public ICommand OpenSelectedServiceUrlCommand { get; }

    public ICommand ShowAttentionErrorCommand { get; }

    public ICommand RestartAttentionServiceCommand { get; }

    public ServiceItemViewModel? SelectedService
    {
        get => _selectedService;
        set
        {
            if (!SetProperty(ref _selectedService, value))
            {
                return;
            }

            OnPropertyChanged(nameof(CanStartSelected), nameof(CanStopSelected), nameof(SelectedDetail));
            _engine?.Telemetry.SetFocus(value?.Id);
            RefreshLogView();
            UpdateCommands();
        }
    }

    /// <summary>Service selected on the service-specific telemetry tab.</summary>
    public TelemetryRowViewModel? SelectedTelemetryService
    {
        get => _selectedTelemetryService;
        set
        {
            if (SetProperty(ref _selectedTelemetryService, value))
            {
                OnPropertyChanged(nameof(SelectedTelemetryServiceId));
            }
        }
    }

    public string? SelectedTelemetryServiceId => SelectedTelemetryService?.Id;

    public WorkspaceItemViewModel? ActiveWorkspace => _activeWorkspace;

    public string WorkspaceDetail => _activeWorkspace?.Detail ?? "No workspace loaded";

    public bool HasWorkspaces => Workspaces.Count > 0;

    /// <summary>True when the active workspace has no services to show.</summary>
    public bool IsServiceListEmpty => ServiceGroups.Count == 0;

    public string EmptyStateTitle => HasWorkspaces
        ? "No services in this workspace"
        : "No workspace yet";

    public string EmptyStateMessage => HasWorkspaces
        ? "Choose Add service and point at the folder of a backend, frontend, or Docker project. The type, name, and commands are detected for you."
        : "Create a workspace for your repository, then add the services that belong to it. A workspace keeps its own root folder and service list.";


    public string? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
            {
                PersistLastProfile(value);
                UpdateCommands();
            }
        }
    }

    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value ?? string.Empty))
            {
                RefreshLogView();
            }
        }
    }

    /// <summary>
    /// Index of the minimum-log-level picker: 0 all, 1 info and above, 2 warnings and above,
    /// 3 errors only. Filtering happens in the read model, never in the buffers.
    /// </summary>
    public int LogLevelIndex
    {
        get => _logLevelIndex;
        set
        {
            if (!SetProperty(ref _logLevelIndex, value))
            {
                return;
            }

            _minimumLogSeverity = value switch
            {
                1 => LogSeverity.Information,
                2 => LogSeverity.Warning,
                3 => LogSeverity.Error,
                _ => LogSeverity.Unknown
            };

            RefreshLogView();
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                _statusMessageClearTimer.Stop();
                _statusMessageClearTimer.Start();
            }
        }
    }

    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    public string ConfigPath
    {
        get => _configPath;
        private set => SetProperty(ref _configPath, value);
    }

    public string ConfigIssueText
    {
        get => _configIssueText;
        private set => SetProperty(ref _configIssueText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanStartSelected), nameof(CanStopSelected));
                UpdateCommands();
            }
        }
    }

    public bool HasLogLines => Lines.Count > 0;

    public bool IsLogEmpty => Lines.Count == 0;

    public bool IsConsoleEmpty => Consoles.Count == 0;

    public bool HasDashboardLogLines => DashboardLines.Count > 0;

    public bool IsDashboardLogEmpty => DashboardLines.Count == 0;

    /// <summary>Whether the active view holds output worth clearing.</summary>
    public bool HasDashboardOutput => IsServicesMode
        ? ServiceCards.Any(card => card.Lines.Count > 0)
        : IsSplitMode
            ? SplitPanes.Any(pane => pane.Lines.Count > 0)
            : DashboardLines.Count > 0;

    public bool IsDashboardLogPaused
    {
        get => _isDashboardLogPaused;
        private set
        {
            if (SetProperty(ref _isDashboardLogPaused, value))
            {
                OnPropertyChanged(nameof(DashboardPauseLabel));
            }
        }
    }

    public string DashboardPauseLabel => _isDashboardLogPaused ? "Resume" : "Pause";

    public bool IsDashboardWordWrapEnabled
    {
        get => _isDashboardWordWrapEnabled;
        set => SetProperty(ref _isDashboardWordWrapEnabled, value);
    }

    /// <summary>
    /// Whether the dashboard surfaces (Combined, Split and Services cards) show timestamps.
    /// Toggling updates existing rows in place so follow-scrolling and scroll position survive.
    /// </summary>
    public bool ShowDashboardTimestamps
    {
        get => _showDashboardTimestamps;
        set
        {
            if (!SetProperty(ref _showDashboardTimestamps, value))
            {
                return;
            }

            ApplyDashboardTimestampVisibility();
            SaveDisplayPreferences();
        }
    }

    public bool IsDashboardAutoScrollEnabled
    {
        get => _isDashboardAutoScrollEnabled;
        set
        {
            if (SetProperty(ref _isDashboardAutoScrollEnabled, value))
            {
                OnPropertyChanged(nameof(DashboardAutoScrollText));
            }
        }
    }

    private void NotifyDashboardStatusProperties()
    {
        OnPropertyChanged(
            nameof(ShownServicesText),
            nameof(DashboardLineCountText),
            nameof(DashboardAutoScrollText));
    }

    public ServiceRailItemViewModel? SelectedRail
    {
        get => _selectedRail;
        private set
        {
            if (SetProperty(ref _selectedRail, value))
            {
                OnPropertyChanged(
                    nameof(SelectedServiceUrl),
                    nameof(HasSelectedServiceUrl),
                    nameof(SelectedServicePort),
                    nameof(SelectedSparkline),
                    nameof(HasSelectedSparkline));
            }
        }
    }

    public string? SelectedRailSummary => SelectedRail?.StatusText;

    public AttentionItemViewModel? PrimaryAttention => AttentionItems.FirstOrDefault();

    public bool HasAttentionItems => AttentionItems.Count > 0;

    public bool HasErrorAttention => PrimaryAttention?.IsError == true;

    public bool HasWarningAttention => AttentionItems.Count > 0 && !(PrimaryAttention?.IsError ?? false);

    public string AttentionOverflowText
    {
        get
        {
            var extra = AttentionItems.Count - 1;
            return extra > 0 ? $"+{extra} more" : string.Empty;
        }
    }

    public string? SelectedServiceUrl
    {
        get
        {
            var definition = SelectedRail?.Service.Definition;
            if (definition is null)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(definition.OpenUrl))
            {
                return definition.OpenUrl;
            }

            return definition.Ports.Count > 0
                ? $"http://localhost:{definition.Ports[0]}"
                : null;
        }
    }

    public bool HasSelectedServiceUrl => !string.IsNullOrWhiteSpace(SelectedServiceUrl);

    public string SelectedServicePort =>
        SelectedRail?.Service.Definition.Ports.Count > 0
            ? $":{SelectedRail.Service.Definition.Ports[0]}"
            : string.Empty;

    public Geometry? SelectedSparkline => _selectedSparkline;

    public bool HasSelectedSparkline => _selectedSparkline is not null;

    public string DockerConnectionText
    {
        get => _dockerConnectionText;
        private set
        {
            if (SetProperty(ref _dockerConnectionText, value))
            {
                OnPropertyChanged(nameof(IsDockerConnected));
            }
        }
    }

    public bool IsDockerConnected => string.Equals(_dockerConnectionText, "Docker connected", StringComparison.OrdinalIgnoreCase);

    public string ProjectName => ActiveWorkspace?.Name ?? "No workspace";

    public string ShownServicesText =>
        $"{_logVisibleServices.Count} of {Services.Count} services shown";

    public string DashboardLineCountText => IsServicesMode
        ? $"{ServiceCards.Sum(card => card.Lines.Count):N0} lines"
        : $"{DashboardLines.Count:N0} lines";

    public string DashboardAutoScrollText =>
        _isDashboardAutoScrollEnabled ? "auto-scroll on" : "auto-scroll off";

    public string DashboardLogMode { get; private set; } = "Combined";

    public bool IsSplitMode => string.Equals(DashboardLogMode, "Split", StringComparison.OrdinalIgnoreCase);

    /// <summary>Per-service histograms with their own live tail — the "Services" view.</summary>
    public bool IsServicesMode => string.Equals(DashboardLogMode, "Services", StringComparison.OrdinalIgnoreCase);

    public bool IsCombinedMode => string.Equals(DashboardLogMode, "Combined", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The service rail is a Combined-mode filter: Split and Services already show one card per
    /// running service, so the rail there would only steal horizontal space.
    /// </summary>
    public bool IsRailVisible => IsCombinedMode;

    /// <summary>Gutter between the rail and the log surface; collapses with the rail.</summary>
    public double RailColumnSpacing => IsRailVisible ? 16 : 0;

    /// <summary>
    /// The empty-state hint shows when the active surface has nothing to draw: no merged lines in
    /// Combined, or no running service to give a card to in Split/Services.
    /// </summary>
    public bool IsDashboardEmptyStateVisible => IsCombinedMode
        ? DashboardLines.Count == 0
        : IsSplitMode
            ? SplitPanes.Count == 0
            : ServiceCards.Count == 0;

    public string DashboardEmptyStateText => IsCombinedMode
        ? "No log output yet. Choose services in the rail or start the workspace."
        : "No services are running. Start a service to see its live logs here.";

    /// <summary>One pane per visible service in Split mode.</summary>
    public ObservableCollection<LogPaneViewModel> SplitPanes { get; } = new();

    /// <summary>One histogram + live-tail card per visible service in Services mode.</summary>
    public ObservableCollection<ServiceLogCardViewModel> ServiceCards { get; } = new();

    public string SplitModeNotice { get; private set; } = string.Empty;

    public ICommand JumpToLatestCommand => _jumpToLatestCommand;

    private readonly RelayCommand _jumpToLatestCommand;

    public bool IsSplitModeNoticeOpen
    {
        get => !string.IsNullOrWhiteSpace(SplitModeNotice);
        set
        {
            if (!value)
            {
                HideSplitModeNotice();
            }
        }
    }

    public void SetDashboardLogMode(string mode)
    {
        var normalized = NormalizeLogMode(mode);
        var changed = !string.Equals(DashboardLogMode, normalized, StringComparison.OrdinalIgnoreCase);

        DashboardLogMode = normalized;

        if (changed)
        {
            NotifyLogModeProperties();
        }

        if (IsSplitMode)
        {
            EnsureSplitPanes();

            // A one-off hint that each pane tails its own service (it auto-hides).
            if (changed)
            {
                ShowSplitModeNotice();
            }
        }

        if (IsServicesMode)
        {
            EnsureServiceCards();
        }

        UpdateServiceChartTimer();
        RefreshDashboardLogs();
    }

    /// <summary>Raises every property derived from <see cref="DashboardLogMode"/>.</summary>
    private void NotifyLogModeProperties() =>
        OnPropertyChanged(
            nameof(DashboardLogMode),
            nameof(IsSplitMode),
            nameof(IsServicesMode),
            nameof(IsCombinedMode),
            nameof(IsRailVisible),
            nameof(RailColumnSpacing),
            nameof(DashboardEmptyStateText),
            nameof(IsDashboardEmptyStateVisible));

    /// <summary>Accepts the historical "Single" value as the Services view.</summary>
    private static string NormalizeLogMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        "split" => "Split",
        "services" or "single" => "Services",
        _ => "Combined"
    };

    /// <summary>
    /// Services that get a Split pane / Services card: the rail's eye toggles, narrowed to
    /// services that are actually running. A stopped service has no live stream to tail, so a
    /// card for it would only waste space (the Combined view still lists its retained history).
    /// </summary>
    private List<string> VisibleServiceIds()
    {
        var toggled = _logVisibleServices.Count > 0 ? _logVisibleServices : null;

        return Services
            .Where(service => service.IsActive && (toggled is null || toggled.Contains(service.Id)))
            .Select(service => service.Id)
            .ToList();
    }

    /// <summary>True when the current Split panes / Services cards already match <paramref name="ids"/>.</summary>
    private static bool SameServiceIds(IEnumerable<string> ids, IEnumerable<string> current)
    {
        var wanted = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existing = current.ToHashSet(StringComparer.OrdinalIgnoreCase);

        return wanted.Count == existing.Count && wanted.SetEquals(existing);
    }

    /// <summary>
    /// Keeps Split/Services in step with services starting and stopping. Snapshots arrive on the
    /// UI thread, so this only rebuilds when the active set actually changed — never per tick.
    /// </summary>
    private void SyncLogSurfaces()
    {
        if (_disposed)
        {
            return;
        }

        var ids = VisibleServiceIds();

        if (IsSplitMode && !SameServiceIds(ids, SplitPanes.Select(pane => pane.ServiceId)))
        {
            EnsureSplitPanes();
            LoadSplitPanes();
        }
        else if (IsServicesMode && !SameServiceIds(ids, ServiceCards.Select(card => card.ServiceId)))
        {
            EnsureServiceCards();
            LoadServiceCards();
        }
        else
        {
            return;
        }

        OnPropertyChanged(nameof(IsDashboardEmptyStateVisible), nameof(HasDashboardOutput));
        NotifyDashboardStatusProperties();
        UpdateCommands();
    }

    /// <summary>Creates one Split pane per visible service, or reuses existing ones.</summary>
    public void EnsureSplitPanes()
    {
        var visibleIds = VisibleServiceIds();

        var existingIds = new HashSet<string>(SplitPanes.Select(pane => pane.ServiceId), StringComparer.OrdinalIgnoreCase);

        foreach (var serviceId in visibleIds)
        {
            if (existingIds.Contains(serviceId))
            {
                continue;
            }

            var service = Services.FirstOrDefault(s => string.Equals(s.Id, serviceId, StringComparison.OrdinalIgnoreCase));
            if (service is null)
            {
                continue;
            }

            var pane = new LogPaneViewModel(service, this);
            SplitPanes.Add(pane);
        }

        // Remove panes for services no longer visible.
        for (var i = SplitPanes.Count - 1; i >= 0; i--)
        {
            if (!visibleIds.Contains(SplitPanes[i].ServiceId, StringComparer.OrdinalIgnoreCase))
            {
                SplitPanes.RemoveAt(i);
            }
        }
    }

    /// <summary>Fills every Split pane from the retained store, so entering the view shows history.</summary>
    public void LoadSplitPanes()
    {
        var options = new LogFilterOptions
        {
            MinimumSeverity = _minimumLogSeverity,
            SearchText = _filterText
        };

        foreach (var pane in SplitPanes)
        {
            pane.IsFollowing = true;
            pane.Clear();

            if (_logs is null)
            {
                continue;
            }

            foreach (var line in _logs.GetSnapshot(pane.ServiceId).Where(options.Matches).TakeLast(LogPaneViewModel.MaxLines))
            {
                pane.Append(line, showTimestamps: false, TraceUiUrl, _filterText);
            }
        }
    }

    /// <summary>Creates one Services card per visible service, or reuses existing ones.</summary>
    public void EnsureServiceCards()
    {
        var visibleIds = VisibleServiceIds();

        var existingIds = new HashSet<string>(ServiceCards.Select(card => card.ServiceId), StringComparer.OrdinalIgnoreCase);

        foreach (var serviceId in visibleIds)
        {
            if (existingIds.Contains(serviceId))
            {
                continue;
            }

            var service = Services.FirstOrDefault(s => string.Equals(s.Id, serviceId, StringComparison.OrdinalIgnoreCase));
            if (service is null)
            {
                continue;
            }

            ServiceCards.Add(new ServiceLogCardViewModel(service, this));
        }

        // Remove cards for services no longer visible.
        for (var i = ServiceCards.Count - 1; i >= 0; i--)
        {
            if (!visibleIds.Contains(ServiceCards[i].ServiceId, StringComparer.OrdinalIgnoreCase))
            {
                ServiceCards.RemoveAt(i);
            }
        }
    }

    /// <summary>Backfills every Services card from the retained store and repaints its histogram.</summary>
    public void LoadServiceCards()
    {
        var options = new LogFilterOptions
        {
            MinimumSeverity = _minimumLogSeverity,
            SearchText = _filterText
        };

        var now = DateTimeOffset.UtcNow;

        foreach (var card in ServiceCards)
        {
            card.IsFollowing = true;
            card.Load(
                _logs is null
                    ? Array.Empty<LogLine>()
                    : _logs.GetSnapshot(card.ServiceId).Where(options.Matches).TakeLast(ServiceLogCardViewModel.MaxLines),
                TraceUiUrl,
                _filterText);

            card.SetChart(
                _logs?.GetLogLevelTimeline(card.ServiceId, now) ?? LogLevelTimeline.Empty(now));
        }
    }

    /// <summary>Appends a log line to the matching Split pane, if any. UI thread only.</summary>
    public void AppendToSplitPane(LogLine line)
    {
        var pane = SplitPanes.FirstOrDefault(p => string.Equals(p.ServiceId, line.ServiceId, StringComparison.OrdinalIgnoreCase));

        pane?.Append(line, showTimestamps: false, TraceUiUrl, _filterText);
    }

    /// <summary>Appends a log line to the matching Services card, if any. UI thread only.</summary>
    public void AppendToServiceCard(LogLine line)
    {
        var card = ServiceCards.FirstOrDefault(c => string.Equals(c.ServiceId, line.ServiceId, StringComparison.OrdinalIgnoreCase));

        card?.Append(line, TraceUiUrl, _filterText);
    }

    /// <summary>Selects a card's service in the rail, so the details strip follows the card.</summary>
    internal void SelectServiceFromCard(ServiceItemViewModel service)
    {
        var row = RailGroups
            .SelectMany(group => group)
            .FirstOrDefault(item => string.Equals(item.Id, service.Id, StringComparison.OrdinalIgnoreCase));

        if (row is not null)
        {
            SelectRailItem(row);
        }
    }

    private void DrainPendingPaneLines()
    {
        if (_disposed || (_isDashboardLogPaused && IsCombinedMode))
        {
            return;
        }

        var addedToCards = false;
        var pendingCount = _pendingPaneLines.Count;

        while (pendingCount-- > 0 && _pendingPaneLines.TryDequeue(out var line))
        {
            if (!_logVisibleServices.Contains(line.ServiceId) || !MatchesFilter(line))
            {
                continue;
            }

            if (IsSplitMode)
            {
                if (SplitPanes.FirstOrDefault(pane =>
                        string.Equals(pane.ServiceId, line.ServiceId, StringComparison.OrdinalIgnoreCase))?.IsPaused == true)
                {
                    _pendingPaneLines.Enqueue(line);
                    continue;
                }

                AppendToSplitPane(line);
            }
            else if (IsServicesMode)
            {
                if (ServiceCards.FirstOrDefault(card =>
                        string.Equals(card.ServiceId, line.ServiceId, StringComparison.OrdinalIgnoreCase))?.IsPaused == true)
                {
                    _pendingPaneLines.Enqueue(line);
                    continue;
                }

                AppendToServiceCard(line);
                addedToCards = true;
            }
        }

        if (addedToCards)
        {
            NotifyDashboardStatusProperties();
            UpdateCommands();
        }
    }

    private void RefreshServiceCardCharts()
    {
        if (_disposed || _logs is null || !IsServicesMode)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;

        foreach (var card in ServiceCards)
        {
            card.SetChart(_logs.GetLogLevelTimeline(card.ServiceId, now));
        }
    }

    private void UpdateServiceChartTimer()
    {
        if (IsServicesMode && !_disposed)
        {
            RefreshServiceCardCharts();

            if (!_serviceChartTimer.IsEnabled)
            {
                _serviceChartTimer.Start();
            }

            return;
        }

        _serviceChartTimer.Stop();
    }

    public void ShowSplitModeNotice()
    {
        SplitModeNotice = "Split view is active. Each pane tails one service.";
        OnPropertyChanged(nameof(SplitModeNotice));
        OnPropertyChanged(nameof(IsSplitModeNoticeOpen));
        _splitNoticeTimer.Stop();
        _splitNoticeTimer.Start();
    }

    public void HideSplitModeNotice()
    {
        _splitNoticeTimer.Stop();

        if (string.IsNullOrEmpty(SplitModeNotice))
        {
            return;
        }

        SplitModeNotice = string.Empty;
        OnPropertyChanged(nameof(SplitModeNotice));
        OnPropertyChanged(nameof(IsSplitModeNoticeOpen));
    }

    public bool CanStartSelected => !IsBusy && SelectedService is { CanStart: true };

    public bool CanStopSelected => !IsBusy && SelectedService is { CanStop: true };

    /// <summary>Detail line for the selected service, kept in sync with engine updates.</summary>
    public string SelectedDetail => SelectedService?.Detail ?? string.Empty;

    /// <summary>
    /// Identity palette slot (0..5) for a service. Stable across runs: allocated by
    /// <see cref="ServiceColorAllocator"/> and persisted in settings.
    /// </summary>
    public int GetColorSlot(string serviceId) => _colors?.GetSlot(serviceId) ?? 0;

    private void PersistLastProfile(string? profile)
    {
        if (_settings is null)
        {
            return;
        }

        _settings.Current.LastProfile = profile;
        _settings.Save();
    }

    /// <summary>Formats the retained log history for the selected service as a downloadable log file.</summary>
    public string BuildSelectedServiceLogExport() =>
        SelectedService is { } service ? BuildServiceLogExport(service) : string.Empty;

    /// <summary>Formats the retained log history for one specific service as a downloadable log file.</summary>
    public string BuildServiceLogExport(ServiceItemViewModel service)
    {
        if (_logs is null)
        {
            return string.Empty;
        }

        return string.Join(
            Environment.NewLine,
            _logs.GetSnapshot(service.Id).Select(FormatExportLine));
    }

    /// <summary>The log lines currently visible in the detail view (filters and all).</summary>
    public string BuildVisibleLogExport() =>
        string.Join(Environment.NewLine, Lines.Select(line => line.ToExportText()));

    public void NotifyLogsCopied(int lineCount) =>
        StatusMessage = lineCount switch
        {
            0 => "No log lines to copy.",
            1 => "Copied 1 log line to the clipboard.",
            _ => $"Copied {lineCount} log lines to the clipboard."
        };

    private static string FormatExportLine(LogLine line)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append(line.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff"))
            .Append(line.Stream == LogStream.StandardError ? " [ERR] " : " [OUT] ")
            .Append(line.RawText ?? line.Text);

        if (line.Continuation is { Count: > 0 } continuation)
        {
            foreach (var entry in continuation)
            {
                builder.AppendLine().Append("    ").Append(entry);
            }
        }

        return builder.ToString();
    }

    public void NotifyLogsExported(string filePath) => StatusMessage = $"Logs saved to {filePath}";

    public void NotifyNoLogsToExport(string serviceName) =>
        StatusMessage = $"No logs to download for {serviceName} yet.";

    /// <summary>Tab-separated snapshot for the Telemetry page "Copy metrics" action.</summary>
    public string BuildTelemetryReport()
    {
        var lines = new List<string> { "service\tsource\thealth\tstatus\tmetrics\thint" };

        foreach (var row in TelemetryRows)
        {
            lines.Add(string.Join(
                '\t',
                row.Id,
                row.SourceText,
                row.HealthText,
                row.StatusText,
                row.MetricsText,
                row.HintText));
        }

        return string.Join(Environment.NewLine, lines);
    }

    public void NotifyTelemetryCopied() => StatusMessage = "Telemetry copied to the clipboard.";

    public bool HasConfig => _engine is not null;

    public bool IsDashboardVisible => _selectedSection == 0;

    public bool IsServicesVisible => _selectedSection == 1;

    public bool IsTelemetryVisible => _selectedSection == 2;

    /// <summary>Jaeger UI base URL, or <c>null</c> when trace links are disabled.</summary>
    public string? TraceUiUrl => _config?.TraceUiUrl;

    public bool HasTraceUi => !string.IsNullOrWhiteSpace(TraceUiUrl);

    /// <summary>Whether timestamps are shown in the service detail log console.</summary>
    public bool ShowTimestamps
    {
        get => _showTimestamps;
        set
        {
            if (SetProperty(ref _showTimestamps, value))
            {
                // Rebuild all visible log lines when the toggle changes.
                RefreshLogLines();
                SaveDisplayPreferences();
            }
        }
    }

    public bool IsServiceDetailOpen
    {
        get => _isServiceDetailOpen;
        private set
        {
            if (SetProperty(ref _isServiceDetailOpen, value))
            {
                OnPropertyChanged(nameof(IsServiceListVisible));
            }
        }
    }

    public bool IsServiceListVisible => !_isServiceDetailOpen;

    public string SelectionSummary
    {
        get
        {
            var count = SelectionOptions.Count(option => option.IsSelected);
            return count == 0
                ? "Choose the services to act on."
                : $"{count} service{(count == 1 ? string.Empty : "s")} selected";
        }
    }

    public async Task<bool> InitializeAsync()
    {
        if (_engine is not null)
        {
            return true;
        }

        return await LoadAsync();
    }

    public async Task ShutdownAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_settings is not null)
        {
            _settings.Current.DashboardLogMode = DashboardLogMode;
            _settings.Current.IsDashboardAutoScrollEnabled = IsDashboardAutoScrollEnabled;
            _settings.Current.IsDashboardWordWrapEnabled = IsDashboardWordWrapEnabled;
            _settings.Current.ShowDashboardTimestamps = ShowDashboardTimestamps;
            _settings.Current.ShowTimestamps = ShowTimestamps;
            _settings.Save();
        }

        await DisposeEngineAsync();
    }

    private async Task<bool> LoadAsync(string? path = null, string? workspaceId = null)
    {
        var configPath = path ?? ResolveConfigPath();
        ConfigPath = configPath;

        var result = ConfigLoader.LoadFromFile(configPath);

        // When the app runs from bin/ or a published folder, a relative ".." can point at
        // the output folder instead of the repository. Fall back to walking up from the app.
        if (result.IsValid && !RepoRootLocator.MatchesConfig(result.Config!.ResolvedRepoRoot))
        {
            var located = RepoRootLocator.Find(AppContext.BaseDirectory) ??
                          RepoRootLocator.Find(Environment.CurrentDirectory);

            if (located is not null)
            {
                result = ConfigLoader.LoadFromFile(configPath, located);
            }
        }

        if (!result.IsValid || result.Config is null)
        {
            ConfigIssueText = BuildIssueText(result.Issues);
            StatusMessage = result.Errors.FirstOrDefault()?.Message ?? "Invalid configuration.";
            UpdateCommands();
            return false;
        }

        _config = result.Config;

        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            _config.UseWorkspace(workspaceId);
        }

        if (_config.Workspaces.Count > 0 && _config.ActiveWorkspaceDefinition is null)
        {
            _config.UseFirstWorkspace();
        }

        await DisposeEngineAsync();
        ApplyConfig();
        return _engine is not null;
    }

    /// <summary>Rebuilds the UI and engine from the active workspace in <see cref="_config"/>.</summary>
    private void ApplyConfig()
    {
        if (_config is null)
        {
            return;
        }

        Services.Clear();
        SelectionOptions.Clear();
        ServiceGroups.Clear();
        Consoles.Clear();
        Lines.Clear();
        Profiles.Clear();
        Workspaces.Clear();
        TelemetryRows.Clear();
        RailGroups.Clear();
        DashboardLines.Clear();
        AttentionItems.Clear();
        _consolesById.Clear();
        _logVisibleServices.Clear();

        while (_pendingLines.TryDequeue(out _))
        {
        }

        while (_pendingDashboardLines.TryDequeue(out _))
        {
        }

        foreach (var workspace in _config.Workspaces)
        {
            Workspaces.Add(new WorkspaceItemViewModel(workspace));
        }

        _activeWorkspace = Workspaces.FirstOrDefault(workspace =>
                              string.Equals(workspace.Id, _config.ActiveWorkspace, StringComparison.OrdinalIgnoreCase))
                          ?? Workspaces.FirstOrDefault();

        OnPropertyChanged(
            nameof(ActiveWorkspace),
            nameof(ProjectName),
            nameof(WorkspaceDetail),
            nameof(HasWorkspaces),
            nameof(EmptyStateTitle),
            nameof(EmptyStateMessage));

        foreach (var definition in _config.Services)
        {
            var service = new ServiceItemViewModel(definition);
            service.ColorSlot = GetColorSlot(definition.Id);
            Services.Add(service);
        }

        foreach (var service in Services)
        {
            SelectionOptions.Add(new ServiceSelectionViewModel(service, OnSelectionChanged));
        }

        foreach (var service in Services)
        {
            TelemetryRows.Add(new TelemetryRowViewModel(service));
        }

        BuildServiceGroups();
        BuildRailGroups();
        OnPropertyChanged(nameof(IsServiceListEmpty));

        foreach (var profile in _config.Profiles.Keys.OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
        {
            Profiles.Add(profile);
        }

        SelectedProfile = Profiles.FirstOrDefault(profile =>
                              string.Equals(profile, _settings?.Current.LastProfile, StringComparison.OrdinalIgnoreCase))
                          ?? Profiles.FirstOrDefault();

        // Assign stable identity colors once per catalog; persisted and reused across runs.
        _colors?.EnsureSlots(Services.Select(service => service.Id));

        var persistedVisible = _settings?.Current.VisibleServices;
        if (persistedVisible is { Count: > 0 })
        {
            _logVisibleServices.UnionWith(persistedVisible);
        }

        // A first run, a new workspace, or a newly added service is visible by default.
        if (_logVisibleServices.Count == 0)
        {
            foreach (var service in Services)
            {
                _logVisibleServices.Add(service.Id);
            }
        }

        // Restore persisted dashboard log preferences.
        if (_settings is not null)
        {
            // "Single" in an older settings file now means the Services view.
            DashboardLogMode = NormalizeLogMode(_settings.Current.DashboardLogMode);
            // Auto-scroll is the default for every terminal and must not start disabled just
            // because the previous session ended with the view scrolled back.
            IsDashboardAutoScrollEnabled = true;
            IsDashboardWordWrapEnabled = _settings.Current.IsDashboardWordWrapEnabled;
            _showDashboardTimestamps = _settings.Current.ShowDashboardTimestamps;
            _showTimestamps = _settings.Current.ShowTimestamps;
            NotifyLogModeProperties();
            OnPropertyChanged(nameof(IsDashboardAutoScrollEnabled));
            OnPropertyChanged(nameof(IsDashboardWordWrapEnabled));
            OnPropertyChanged(nameof(ShowDashboardTimestamps));
            OnPropertyChanged(nameof(ShowTimestamps));
        }

        try
        {
            _engine = new OrchestratorEngine(
                _config,
                GetLogRoot(),
                logBufferCapacity: _settings?.Current.LogBufferSize ?? LogStore.DefaultPerServiceCapacity,
                docker: _docker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ConfigIssueText = ex.Message;
            StatusMessage = $"Could not create the log folder: {ex.Message}";
            UpdateCommands();
            return;
        }

        _logs = _engine.Logs;
        _engine.StateChanged += OnEngineStateChanged;
        _engine.Error += OnEngineError;
        _engine.TelemetryUpdated += OnTelemetryUpdated;
        _logs.BatchReady += OnBatchReady;

        EnsureRailSelection();
        RefreshDashboardLogs();
        UpdateAttention();
        UpdateSparkline();

        foreach (var snapshot in _engine.GetSnapshots())
        {
            ApplySnapshot(snapshot);
        }

        foreach (var row in TelemetryRows)
        {
            row.ApplyTelemetry(_engine.Telemetry.GetLast(row.Id));
        }

        OnPropertyChanged(nameof(TraceUiUrl), nameof(HasTraceUi));

        SelectedService = Services.FirstOrDefault(service =>
                              string.Equals(service.Id, _pendingSelectionId, StringComparison.OrdinalIgnoreCase))
                          ?? Services.FirstOrDefault();
        _pendingSelectionId = null;

        ConfigIssueText = string.Empty;
        _logTimer.Start();
        _dockerStateTimer.Start();
        RefreshSummary();
        SyncConsoles();
        StatusMessage = _activeWorkspace is null
            ? $"Loaded {Services.Count} services from {Path.GetFileName(ConfigPath)}."
            : $"Loaded {Services.Count} services in workspace “{_activeWorkspace.Name}”.";
        UpdateCommands();
    }

    private async Task DisposeEngineAsync()
    {
        _logTimer.Stop();
        _dockerStateTimer.Stop();
        _statusMessageClearTimer.Stop();
        _splitNoticeTimer.Stop();
        _serviceChartTimer.Stop();

        if (_logs is not null)
        {
            _logs.BatchReady -= OnBatchReady;
            _logs = null;
        }

        if (_engine is not null)
        {
            _engine.StateChanged -= OnEngineStateChanged;
            _engine.Error -= OnEngineError;
            _engine.TelemetryUpdated -= OnTelemetryUpdated;
            await _engine.DisposeAsync();
            _engine = null;
        }
    }

    /// <summary>Switches between the dashboard (0), the services list (1), and telemetry (2).</summary>
    public void SelectSection(int index)
    {
        index = index switch
        {
            1 => 1,
            2 => 2,
            _ => 0
        };

        if (index == 1)
        {
            CloseServiceDetail();
        }

        if (_selectedSection == index)
        {
            return;
        }

        _selectedSection = index;
        OnPropertyChanged(nameof(IsDashboardVisible), nameof(IsServicesVisible), nameof(IsTelemetryVisible));
    }

    /// <summary>Shows the full log and actions for one service in the Services tab.</summary>
    public void OpenServiceDetail(ServiceItemViewModel service)
    {
        SelectedService = service;
        IsServiceDetailOpen = true;
        RefreshLogView();
        UpdateCommands();
    }

    public void CloseServiceDetail()
    {
        IsServiceDetailOpen = false;
        RefreshLogView();
        UpdateCommands();
    }

    /// <summary>Opens a dashboard pane's service in the Services tab.</summary>
    public void ActivateService(ServiceItemViewModel service)
    {
        SelectSection(1);
        OpenServiceDetail(service);
    }

    /// <summary>
    /// Starts one specific service (sidebar context menu) through the same engine path as
    /// <see cref="StartCommand"/>, without changing the current selection.
    /// </summary>
    public Task StartServiceAsync(ServiceItemViewModel service)
    {
        if (!CanRunLifecycle(service) || !service.CanStart)
        {
            return Task.CompletedTask;
        }

        return RunAsync($"Starting {service.Name}…", () => _engine!.StartAsync(service.Id));
    }

    /// <summary>Stops one specific service, reusing the same engine path as <see cref="StopCommand"/>.</summary>
    public Task StopServiceAsync(ServiceItemViewModel service)
    {
        if (!CanRunLifecycle(service) || !service.CanStop)
        {
            return Task.CompletedTask;
        }

        return RunAsync($"Stopping {service.Name}…", () => _engine!.StopAsync(service.Id));
    }

    /// <summary>
    /// Restarts one specific service, reusing the same engine path (and fresh-log behavior) as
    /// <see cref="RestartCommand"/>.
    /// </summary>
    public Task RestartServiceAsync(ServiceItemViewModel service)
    {
        if (!CanRunLifecycle(service) || !service.CanStop)
        {
            return Task.CompletedTask;
        }

        return RestartWithFreshLogsAsync(
            $"Restarting {service.Name}…",
            new[] { service.Id },
            () => _engine!.RestartAsync(service.Id));
    }

    /// <summary>
    /// A lifecycle call needs an initialized engine, an idle orchestrator, and a runnable
    /// service that still belongs to the active workspace (endpoints are monitor-only).
    /// </summary>
    private bool CanRunLifecycle(ServiceItemViewModel service) =>
        _engine is not null &&
        !IsBusy &&
        Services.Contains(service) &&
        service.IsRunnable;

    public void SelectAllServices(bool selected)
    {
        _bulkSelection = true;
        try
        {
            foreach (var option in SelectionOptions)
            {
                option.IsSelected = selected && option.CanSelect;
            }
        }
        finally
        {
            _bulkSelection = false;
        }

        OnSelectionChanged();
    }

    /// <summary>Adds or replaces a service in the active workspace and reloads the engine.</summary>
    public async Task<bool> SaveServiceAsync(ServiceDefinition definition, bool isNew)
    {
        if (_config is null || _config.ActiveWorkspaceDefinition is null)
        {
            return false;
        }

        var workspace = _config.ActiveWorkspaceDefinition;
        var existing = workspace.Services.FirstOrDefault(service =>
            string.Equals(service.Id, definition.Id, StringComparison.OrdinalIgnoreCase));

        if (!isNew && existing is not null)
        {
            var index = workspace.Services.IndexOf(existing);
            definition.Id = existing.Id;
            workspace.Services[index] = definition;
        }
        else
        {
            definition.Id = ConfigIdentity.UniqueId(
                ConfigIdentity.Slugify(definition.Name),
                workspace.Services.Select(service => service.Id));
            workspace.Services.Add(definition);
        }

        _pendingSelectionId = definition.Id;
        return await SaveAndReloadAsync(
            $"Saved “{definition.Name}” in workspace “{workspace.Name}”.",
            workspace.Id);
    }

    public async Task<bool> DeleteServiceAsync(ServiceItemViewModel service)
    {
        if (_config?.ActiveWorkspaceDefinition is not { } workspace)
        {
            return false;
        }

        var definition = workspace.Services.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, service.Id, StringComparison.OrdinalIgnoreCase));

        if (definition is null)
        {
            return false;
        }

        // Keep the workspace valid: profiles and dependencies must not point at the
        // service that just disappeared, otherwise the next load fails validation and
        // the removal appears to do nothing.
        WorkspaceEditor.RemoveService(workspace, definition.Id);

        _pendingSelectionId = null;
        IsServiceDetailOpen = false;
        return await SaveAndReloadAsync(
            $"Removed “{service.Name}” from workspace “{workspace.Name}”.",
            workspace.Id);
    }

    public async Task<bool> CreateWorkspaceAsync(string name, string root)
    {
        if (_config is null)
        {
            return false;
        }

        var workspace = new WorkspaceDefinition
        {
            Id = ConfigIdentity.UniqueId(
                ConfigIdentity.Slugify(name, "workspace"),
                _config.Workspaces.Select(candidate => candidate.Id)),
            Name = name.Trim(),
            Root = Path.GetFullPath(root.Trim())
        };

        _config.Workspaces.Add(workspace);
        _config.ActiveWorkspace = workspace.Id;
        _pendingSelectionId = null;
        IsServiceDetailOpen = false;
        return await SaveAndReloadAsync(
            $"Created workspace “{workspace.Name}”.",
            workspace.Id);
    }

    public async Task<bool> UpdateWorkspaceAsync(WorkspaceItemViewModel workspace, string name, string root)
    {
        if (_config is null)
        {
            return false;
        }

        var definition = _config.Workspaces.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, workspace.Id, StringComparison.OrdinalIgnoreCase));

        if (definition is null)
        {
            return false;
        }

        definition.Name = name.Trim();
        definition.Root = Path.GetFullPath(root.Trim());
        return await SaveAndReloadAsync(
            $"Updated workspace “{definition.Name}”.",
            definition.Id);
    }

    public async Task<bool> DeleteWorkspaceAsync(WorkspaceItemViewModel workspace)
    {
        if (_config is null)
        {
            return false;
        }

        if (_config.Workspaces.Count <= 1)
        {
            StatusMessage = "At least one workspace is required.";
            return false;
        }

        var definition = _config.Workspaces.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, workspace.Id, StringComparison.OrdinalIgnoreCase));

        if (definition is null)
        {
            return false;
        }

        _config.Workspaces.Remove(definition);

        var next = _config.Workspaces.FirstOrDefault(candidate =>
                       string.Equals(candidate.Id, _config.ActiveWorkspace, StringComparison.OrdinalIgnoreCase))
                   ?? _config.Workspaces[0];

        _config.ActiveWorkspace = next.Id;
        _pendingSelectionId = null;
        IsServiceDetailOpen = false;
        return await SaveAndReloadAsync(
            $"Removed workspace “{workspace.Name}”.",
            next.Id);
    }

    /// <summary>
    /// Switches the active workspace. Running services belong to the previous workspace and are
    /// stopped while the engine is rebuilt; the choice is persisted when the file is writable.
    /// </summary>
    public async Task SwitchWorkspaceAsync(WorkspaceItemViewModel workspace)
    {
        if (_config is null || IsBusy)
        {
            return;
        }

        if (string.Equals(_config.ActiveWorkspace, workspace.Id, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        IsBusy = true;
        StatusMessage = $"Switching to workspace “{workspace.Name}”…";

        try
        {
            _config.UseWorkspace(workspace.Id);
            IsServiceDetailOpen = false;
            await DisposeEngineAsync();
            ApplyConfig();

            try
            {
                var target = ResolveSavePath();
                ConfigWriter.Save(_config, target);
                ConfigPath = target;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StatusMessage = $"Workspace switched, but the selection could not be saved: {ex.Message}";
                return;
            }

            StatusMessage = $"Workspace: {workspace.Name}.";
        }
        finally
        {
            IsBusy = false;
            RefreshSummary();
            UpdateCommands();
        }
    }

    private async Task<bool> SaveAndReloadAsync(string successMessage, string? workspaceId)
    {
        if (_config is null)
        {
            return false;
        }

        IsBusy = true;

        try
        {
            StatusMessage = "Saving configuration…";
            var target = ResolveSavePath();

            // Validate the exact document we are about to write. If it is invalid, keep
            // the previous file instead of leaving a broken catalog on disk.
            var directory = Path.GetDirectoryName(target);
            if (string.IsNullOrWhiteSpace(directory))
            {
                directory = Environment.CurrentDirectory;
            }

            var serialized = ConfigWriter.Serialize(_config);
            var validation = ConfigLoader.Parse(serialized, directory);
            if (!validation.IsValid)
            {
                ConfigIssueText = BuildIssueText(validation.Issues);
                StatusMessage =
                    $"Not saved: {validation.Errors.FirstOrDefault()?.Message ?? "the configuration is invalid."}";
                return false;
            }

            ConfigWriter.Save(_config, target);
            ConfigPath = target;

            var loaded = await LoadAsync(target, workspaceId);
            StatusMessage = loaded
                ? successMessage
                : "The configuration was saved, but it could not be reloaded.";
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"Could not save the configuration: {ex.Message}";
            return false;
        }
        finally
        {
            IsBusy = false;
            RefreshSummary();
            UpdateCommands();
        }
    }

    /// <summary>
    /// Never rewrite the curated services.example.json template. Once the user changes the
    /// catalog, changes go to services.json next to it, which wins on the next launch.
    /// </summary>
    private string ResolveSavePath()
    {
        var directory = Path.GetDirectoryName(ConfigPath);

        if (!string.IsNullOrWhiteSpace(directory) &&
            string.Equals(Path.GetFileName(ConfigPath), "services.example.json", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(directory, "services.json");
        }

        return ConfigPath;
    }

    private IEnumerable<string> SelectedServiceIds =>
        SelectionOptions.Where(option => option.IsSelected).Select(option => option.Service.Id).ToList();

    private AsyncRelayCommand CreateAsyncCommand(Func<Task> execute, Func<bool> canExecute)
    {
        var command = new AsyncRelayCommand(execute, canExecute);
        _commandRaisers.Add(command.RaiseCanExecuteChanged);
        return command;
    }

    private RelayCommand CreateCommand(Action execute, Func<bool> canExecute)
    {
        var command = new RelayCommand(execute, canExecute);
        _commandRaisers.Add(command.RaiseCanExecuteChanged);
        return command;
    }

    private async Task RunAsync(string message, Func<Task> action)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = message;

        try
        {
            await action();
            StatusMessage = "Ready.";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Cancelled.";
        }
        catch (Exception ex)
        {
            _log?.LogError(ex, "Command failed: {Message}", message);
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
            RefreshSummary();
            UpdateCommands();
        }
    }

    private void BuildServiceGroups()
    {
        ServiceGroups.Clear();
        var byId = Services.ToDictionary(service => service.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var group in ServiceGrouping.Group(Services.Select(service => service.Definition)))
        {
            var items = group.Services
                .Where(definition => byId.ContainsKey(definition.Id))
                .Select(definition => byId[definition.Id]);

            ServiceGroups.Add(new ServiceGroupViewModel(group, items));
        }
    }

    private void OnSelectionChanged()
    {
        if (_bulkSelection)
        {
            return;
        }

        OnPropertyChanged(nameof(SelectionSummary));
        UpdateCommands();
    }

    private void UpdateCommands()
    {
        foreach (var raise in _commandRaisers)
        {
            raise();
        }

        OnPropertyChanged(
            nameof(CanStartSelected),
            nameof(CanStopSelected),
            nameof(HasConfig),
            nameof(SelectionSummary));
    }

    private void OnEngineStateChanged(object? sender, ServiceSnapshot snapshot)
    {
        _dispatcher.TryEnqueue(
            () =>
            {
                if (_disposed)
                {
                    return;
                }

                ApplySnapshot(snapshot);
                RefreshSummary();
                UpdateCommands();
            });
    }

    private void OnTelemetryUpdated(object? sender, TelemetryEventArgs e)
    {
        var snapshot = e.Snapshot;

        _dispatcher.TryEnqueue(
            () =>
            {
                if (_disposed)
                {
                    return;
                }

                var item = Services.FirstOrDefault(service =>
                    string.Equals(service.Id, snapshot.ServiceId, StringComparison.OrdinalIgnoreCase));

                item?.ApplyTelemetry(snapshot);

                var row = TelemetryRows.FirstOrDefault(service =>
                    string.Equals(service.Id, snapshot.ServiceId, StringComparison.OrdinalIgnoreCase));

                row?.ApplyTelemetry(snapshot);

                _telemetryHistoryStore.Append(snapshot);
                TelemetryHistoryStoreUpdated?.Invoke(this, EventArgs.Empty);
                UpdateSparkline();
            });
    }

    private void OnEngineError(object? sender, EngineErrorEventArgs e)
    {
        _log?.LogWarning("Engine error: {Message}", e.Message);

        _dispatcher.TryEnqueue(
            () =>
            {
                if (!_disposed)
                {
                    StatusMessage = e.Message;
                }
            });
    }

    private void OnBatchReady(object? sender, LogBatchEventArgs e)
    {
        // Raised on the log pipeline thread: only enqueue here, never touch UI collections.
        var wantsPanes = IsSplitMode || IsServicesMode;

        foreach (var line in e.Lines)
        {
            _pendingLines.Enqueue(line);

            if (_logVisibleServices.Count == 0 ||
                _logVisibleServices.Contains(line.ServiceId))
            {
                _pendingDashboardLines.Enqueue(line);

                if (wantsPanes)
                {
                    _pendingPaneLines.Enqueue(line);
                }
            }
        }
    }

    private void BuildRailGroups()
    {
        RailGroups.Clear();

        var servicesById = Services.ToDictionary(service => service.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var group in ServiceGrouping.Group(Services.Select(service => service.Definition)))
        {
            var rows = group.Services
                .Select(definition => servicesById.TryGetValue(definition.Id, out var service)
                    ? new ServiceRailItemViewModel(
                        service,
                        this,
                        _logVisibleServices.Count == 0 || _logVisibleServices.Contains(definition.Id))
                    : null)
                .Where(row => row is not null)
                .Select(row => row!);

            RailGroups.Add(new ServiceRailGroupViewModel(group.Key, group.DisplayName, rows));
        }
    }

    private void EnsureRailSelection()
    {
        if (SelectedRail is not null &&
            RailGroups.SelectMany(group => group).Any(row => ReferenceEquals(row, SelectedRail)))
        {
            return;
        }

        var first = RailGroups.SelectMany(group => group).FirstOrDefault();
        if (first is not null)
        {
            SelectRailItem(first);
        }
    }

    internal void SelectRailItem(ServiceRailItemViewModel item)
    {
        if (item is null)
        {
            return;
        }

        if (ReferenceEquals(SelectedRail, item))
        {
            if (!item.IsSelected)
            {
                item.IsSelected = true;
            }

            return;
        }

        foreach (var row in RailGroups.SelectMany(group => group).Where(row => row.IsSelected))
        {
            row.IsSelected = false;
        }

        SelectedRail = item;

        if (!item.IsSelected)
        {
            item.IsSelected = true;
        }

        _engine?.Telemetry.SetFocus(item.Id);
        RefreshDashboardLogs();
        UpdateSparkline();
    }

    internal void OnServiceLogVisibilityChanged(string serviceId, bool isVisible)
    {
        if (isVisible)
        {
            _logVisibleServices.Add(serviceId);
        }
        else
        {
            _logVisibleServices.Remove(serviceId);
        }

        if (_settings is not null)
        {
            _settings.Current.VisibleServices = _logVisibleServices.ToList();
            _settings.Save();
        }

        RefreshDashboardLogs();
        NotifyDashboardStatusProperties();
    }

    public void RefreshDashboardLogs()
    {
        IsDashboardAutoScrollEnabled = true;
        DashboardLines.Clear();

        // Lines queued for the previous view are stale: the panes/cards get a fresh backfill.
        while (_pendingPaneLines.TryDequeue(out _))
        {
        }

        if (IsSplitMode)
        {
            EnsureSplitPanes();
            LoadSplitPanes();
        }
        else if (IsServicesMode)
        {
            EnsureServiceCards();
            LoadServiceCards();
            UpdateServiceChartTimer();
        }
        else if (_logs is not null)
        {
            var options = new LogFilterOptions
            {
                VisibleServices = _logVisibleServices.Count == 0
                    ? null
                    : _logVisibleServices.ToHashSet(),
                MinimumSeverity = _minimumLogSeverity,
                SearchText = _filterText
            };

            foreach (var line in _logs
                .GetMergedSnapshot(MaxDashboardLogLines)
                .Where(options.Matches)
                .TakeLast(MaxDashboardLogLines))
            {
                DashboardLines.Add(CreateDashboardLineViewModel(line));
            }
        }

        OnPropertyChanged(
            nameof(HasDashboardLogLines),
            nameof(IsDashboardLogEmpty),
            nameof(IsDashboardEmptyStateVisible));
        NotifyDashboardStatusProperties();
        UpdateCommands();
    }

    private LogLineViewModel CreateDashboardLineViewModel(LogLine line)
    {
        var isDocker = _engine?.Find(line.ServiceId)?.Kind == ServiceKind.Docker;

        return new LogLineViewModel(
            line,
            showService: false,
            treatStandardErrorAsError: !isDocker,
            highlight: _filterText,
            traceUiUrl: TraceUiUrl,
            showTimestamps: false,
            colorSlot: GetColorSlot(line.ServiceId),
            showTimestampColumn: ShowDashboardTimestamps);
    }

    /// <summary>Applies the dashboard timestamp toggle to every already-materialized line.</summary>
    private void ApplyDashboardTimestampVisibility()
    {
        foreach (var line in DashboardLines)
        {
            line.ShowTimestampColumn = ShowDashboardTimestamps;
        }

        foreach (var pane in SplitPanes)
        {
            foreach (var line in pane.Lines)
            {
                line.ShowTimestampColumn = ShowDashboardTimestamps;
            }
        }

        foreach (var card in ServiceCards)
        {
            foreach (var line in card.Lines)
            {
                line.ShowTimestampColumn = ShowDashboardTimestamps;
            }
        }
    }

    /// <summary>Persists the two terminal timestamp toggles immediately.</summary>
    private void SaveDisplayPreferences()
    {
        if (_settings is null)
        {
            return;
        }

        _settings.Current.ShowDashboardTimestamps = ShowDashboardTimestamps;
        _settings.Current.ShowTimestamps = ShowTimestamps;
        _settings.Save();
    }

    private void DrainDashboardPendingLines()
    {
        if (_disposed || _isDashboardLogPaused)
        {
            return;
        }

        // Only the merged surface consumes this queue; Split and Services have their own.
        var discard = !IsCombinedMode;
        var added = false;

        while (_pendingDashboardLines.TryDequeue(out var line))
        {
            if (discard)
            {
                continue;
            }

            if (!_logVisibleServices.Contains(line.ServiceId))
            {
                continue;
            }

            if (!MatchesFilter(line))
            {
                continue;
            }

            DashboardLines.Add(CreateDashboardLineViewModel(line));
            added = true;
        }

        if (!added)
        {
            return;
        }

        while (DashboardLines.Count > MaxDashboardLogLines)
        {
            DashboardLines.RemoveAt(0);
        }

        OnPropertyChanged(nameof(HasDashboardLogLines), nameof(IsDashboardLogEmpty), nameof(IsDashboardEmptyStateVisible));
        NotifyDashboardStatusProperties();
    }

    private void ClearDashboardLogs()
    {
        while (_pendingDashboardLines.TryDequeue(out _))
        {
        }

        while (_pendingPaneLines.TryDequeue(out _))
        {
        }

        if (_logs is not null)
        {
            foreach (var serviceId in _logVisibleServices.ToList())
            {
                _logs.Clear(serviceId);
            }
        }

        DashboardLines.Clear();

        foreach (var pane in SplitPanes)
        {
            pane.Clear();
        }

        foreach (var card in ServiceCards)
        {
            card.Clear();
        }

        // Clearing the store also resets the histograms, so repaint them straight away.
        RefreshServiceCardCharts();

        OnPropertyChanged(
            nameof(HasDashboardLogLines),
            nameof(IsDashboardLogEmpty),
            nameof(IsDashboardEmptyStateVisible));
        NotifyDashboardStatusProperties();
        UpdateCommands();
    }

    internal void ClearDashboardServiceLogs(string serviceId)
    {
        ClearServiceLogs(serviceId);

        foreach (var pane in SplitPanes.Where(pane =>
                     string.Equals(pane.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase)))
        {
            pane.Clear();
        }

        foreach (var card in ServiceCards.Where(card =>
                     string.Equals(card.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase)))
        {
            card.Clear();
        }

        RefreshServiceCardCharts();
        NotifyDashboardStatusProperties();
        UpdateCommands();
    }

    private void OpenSelectedServiceUrl()
    {
        var url = SelectedServiceUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            StatusMessage = "This service has no open URL.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            StatusMessage = $"Opened {url}";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            StatusMessage = $"Could not open {url}: {ex.Message}";
        }
    }

    private void ShowPrimaryAttentionError()
    {
        var attention = PrimaryAttention;
        if (attention is null)
        {
            return;
        }

        var row = RailGroups
            .SelectMany(group => group)
            .FirstOrDefault(item => string.Equals(item.Id, attention.ServiceId, StringComparison.OrdinalIgnoreCase));

        if (row is not null)
        {
            row.IsSelected = true;
        }

        LogLevelIndex = 3;
        RefreshDashboardLogs();
        StatusMessage = $"Showing errors for {attention.ServiceName}.";
    }

    private async Task RestartPrimaryAttentionServiceAsync()
    {
        var attention = PrimaryAttention;
        if (attention is null)
        {
            return;
        }

        await RunAsync(
            $"Restarting {attention.ServiceName}…",
            () => _engine!.RestartAsync(attention.ServiceId));
    }

    private void UpdateAttention()
    {
        var attention = Services
            .Where(service => service.Status is ServiceStatus.Failed or ServiceStatus.Unhealthy or ServiceStatus.WaitingOnDependency)
            .OrderBy(service => service.Status switch
            {
                ServiceStatus.Failed => 0,
                ServiceStatus.Unhealthy => 1,
                _ => 2
            })
            .Select(service => new AttentionItemViewModel(
                service.Id,
                service.Name,
                service.Status == ServiceStatus.Failed ? "Error" : "Warning",
                service.Status switch
                {
                    ServiceStatus.Failed => service.HealthText ?? "Failed",
                    ServiceStatus.Unhealthy => service.HealthText ?? "Unhealthy",
                    _ => service.StatusText
                }))
            .ToList();

        var changed = AttentionItems.Count != attention.Count ||
                      !AttentionItems.Select(item => item.ServiceId + item.Severity + item.Message)
                          .SequenceEqual(attention.Select(item => item.ServiceId + item.Severity + item.Message));

        if (!changed)
        {
            return;
        }

        AttentionItems.Clear();
        foreach (var item in attention)
        {
            AttentionItems.Add(item);
        }

        OnPropertyChanged(nameof(PrimaryAttention));
        OnPropertyChanged(nameof(HasAttentionItems));
        OnPropertyChanged(nameof(HasErrorAttention));
        OnPropertyChanged(nameof(HasWarningAttention));
        OnPropertyChanged(nameof(AttentionOverflowText));
        UpdateCommands();
    }

    private async Task RefreshDockerConnectionStateAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (_docker is null)
        {
            DockerConnectionText = "Docker not configured";
            return;
        }

        try
        {
            var available = await _docker.IsAvailableAsync().ConfigureAwait(false);
            DockerConnectionText = available ? "Docker connected" : "Docker disconnected";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
        {
            DockerConnectionText = "Docker disconnected";
        }
    }

    private void UpdateSparkline()
    {
        var serviceId = SelectedRail?.Id;
        if (string.IsNullOrWhiteSpace(serviceId) || _disposed)
        {
            _selectedSparkline = null;
            OnPropertyChanged(nameof(SelectedSparkline), nameof(HasSelectedSparkline));
            return;
        }

        var history = _telemetryHistoryStore.GetHistory(serviceId);

        var points = history
            .Skip(Math.Max(0, history.Count - 60))
            .Select(snapshot => snapshot.CpuPercent)
            .ToList();

        _selectedSparkline = SparklineGeometry.Build(points);
        OnPropertyChanged(nameof(SelectedSparkline), nameof(HasSelectedSparkline));
    }

    private void ApplySnapshot(ServiceSnapshot snapshot)
    {
        var item = Services.FirstOrDefault(service =>
            string.Equals(service.Id, snapshot.ServiceId, StringComparison.OrdinalIgnoreCase));

        item?.Apply(snapshot);

        TelemetryRows
            .FirstOrDefault(row => string.Equals(row.Id, snapshot.ServiceId, StringComparison.OrdinalIgnoreCase))
            ?.ApplyService();

        if (ReferenceEquals(item, SelectedService))
        {
            OnPropertyChanged(nameof(SelectedDetail));
        }

        SyncConsoles();

        // Split/Services only list running services, so start/stop changes the card set.
        SyncLogSurfaces();
    }

    /// <summary>Keeps one console pane per active service on the dashboard.</summary>
    private void SyncConsoles()
    {
        var active = Services.Where(service => service.IsActive).ToList();
        var activeIds = new HashSet<string>(active.Select(service => service.Id), StringComparer.OrdinalIgnoreCase);
        var changed = false;

        for (var i = Consoles.Count - 1; i >= 0; i--)
        {
            var pane = Consoles[i];
            if (activeIds.Contains(pane.ServiceId))
            {
                continue;
            }

            Consoles.RemoveAt(i);
            _consolesById.Remove(pane.ServiceId);
            changed = true;
        }

        foreach (var service in active)
        {
            if (_consolesById.ContainsKey(service.Id))
            {
                continue;
            }

            var pane = new ConsolePaneViewModel(service, this);
            PreloadPane(pane);
            _consolesById[service.Id] = pane;

            // Keep panes in catalog order as services start and stop.
            var rank = Services.IndexOf(service);
            var insertAt = 0;
            while (insertAt < Consoles.Count && Services.IndexOf(Consoles[insertAt].Service) < rank)
            {
                insertAt++;
            }

            Consoles.Insert(insertAt, pane);
            changed = true;
        }

        if (changed)
        {
            OnPropertyChanged(nameof(IsConsoleEmpty));
        }
    }

    private void PreloadPane(ConsolePaneViewModel pane)
    {
        if (_logs is null)
        {
            return;
        }

        foreach (var line in _logs.GetSnapshot(pane.ServiceId).TakeLast(MaxConsolePaneLines))
        {
            pane.Append(line, ShowTimestamps, TraceUiUrl, null);
        }
    }

    private void DrainPendingLines()
    {
        if (_disposed)
        {
            while (_pendingLines.TryDequeue(out _))
            {
            }

            return;
        }

        var detailId = IsServiceDetailOpen ? SelectedService?.Id : null;
        var detailAdded = false;

        while (_pendingLines.TryDequeue(out var line))
        {
            if (_consolesById.TryGetValue(line.ServiceId, out var pane))
            {
                pane.Append(line, ShowTimestamps, TraceUiUrl, _filterText);
            }

            if (detailId is not null &&
                string.Equals(line.ServiceId, detailId, StringComparison.OrdinalIgnoreCase) &&
                MatchesFilter(line))
            {
                Lines.Add(new LogLineViewModel(
                    line,
                    showService: false,
                    treatStandardErrorAsError: SelectedService?.Definition.Kind != ServiceKind.Docker,
                    highlight: _filterText,
                    traceUiUrl: TraceUiUrl,
                    showTimestamps: ShowTimestamps));
                detailAdded = true;
            }
        }

        if (!detailAdded)
        {
            return;
        }

        while (Lines.Count > MaxUiLogLines)
        {
            Lines.RemoveAt(0);
        }

        OnPropertyChanged(nameof(HasLogLines), nameof(IsLogEmpty));
    }

    private void RefreshLogView()
    {
        if (_disposed)
        {
            return;
        }

        Lines.Clear();

        if (!_isServiceDetailOpen || _logs is null || SelectedService is null)
        {
            OnPropertyChanged(nameof(HasLogLines), nameof(IsLogEmpty));
            return;
        }

        var snapshot = _logs.GetSnapshot(SelectedService.Id);

        foreach (var line in snapshot.Where(MatchesFilter).TakeLast(MaxUiLogLines))
        {
            Lines.Add(new LogLineViewModel(
                line,
                showService: false,
                treatStandardErrorAsError: SelectedService.Definition.Kind != ServiceKind.Docker,
                highlight: _filterText,
                traceUiUrl: TraceUiUrl,
                showTimestamps: ShowTimestamps));
        }

        OnPropertyChanged(nameof(HasLogLines), nameof(IsLogEmpty));
    }

    /// <summary>Rebuilds all visible log lines (detail view + dashboard consoles) when the
    /// show-timestamps toggle changes.</summary>
    private void RefreshLogLines()
    {
        if (_disposed)
        {
            return;
        }

        RefreshLogView();

        foreach (var pane in Consoles)
        {
            var snapshot = _logs?.GetSnapshot(pane.ServiceId) ?? Enumerable.Empty<LogLine>();
            pane.SetLines(
                snapshot.TakeLast(ConsolePaneViewModel.MaxLines),
                ShowTimestamps,
                TraceUiUrl,
                _filterText);
        }
    }

    private bool MatchesFilter(LogLine line)
    {
        if (line.EffectiveSeverity < _minimumLogSeverity)
        {
            return false;
        }

        if (string.IsNullOrEmpty(_filterText))
        {
            return true;
        }

        return line.Text.Contains(_filterText, StringComparison.OrdinalIgnoreCase) ||
               line.ServiceId.Contains(_filterText, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshSummary()
    {
        var running = Services.Count(service => service.Status == ServiceStatus.Running);
        var starting = Services.Count(service =>
            service.Status is ServiceStatus.Starting or ServiceStatus.WaitingOnDependency);
        var attention = Services.Count(service =>
            service.Status is ServiceStatus.Unhealthy or ServiceStatus.Failed);
        var stopped = Services.Count(service => service.Status == ServiceStatus.Stopped);

        SummaryText = $"{running} running · {starting} starting · {attention} need attention · {stopped} stopped";
    }

    private void OpenSelectedFolder()
    {
        var folder = ResolveSelectedFolder();
        if (folder is null)
        {
            StatusMessage = "No project folder is available for this service.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            StatusMessage = $"Opened {folder}";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            StatusMessage = $"Could not open {folder}: {ex.Message}";
        }
    }

    /// <summary>The service's own project folder, falling back to the workspace root.</summary>
    private string? ResolveSelectedFolder()
    {
        var workingDirectory = SelectedService?.Definition.ResolvedWorkingDirectory;
        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
        {
            return workingDirectory;
        }

        var workspaceRoot = ActiveWorkspace?.Root;
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            return workspaceRoot;
        }

        var configDirectory = Path.GetDirectoryName(ConfigPath);
        return !string.IsNullOrWhiteSpace(configDirectory) && Directory.Exists(configDirectory)
            ? configDirectory
            : null;
    }

    /// <summary>Clears the console output of the given services before restarting them.</summary>
    private Task RestartWithFreshLogsAsync(string message, IEnumerable<string> serviceIds, Func<Task> action)
    {
        foreach (var serviceId in serviceIds)
        {
            ClearServiceLogs(serviceId);
        }

        return RunAsync(message, action);
    }

    private void ClearServiceLogs(string serviceId)
    {
        _logs?.Clear(serviceId);

        if (_consolesById.TryGetValue(serviceId, out var pane))
        {
            pane.Clear();
        }

        DiscardQueuedServiceLogs(_pendingLines, serviceId);
        DiscardQueuedServiceLogs(_pendingDashboardLines, serviceId);
        DiscardQueuedServiceLogs(_pendingPaneLines, serviceId);

        if (IsServiceDetailOpen &&
            SelectedService is { } selected &&
            string.Equals(selected.Id, serviceId, StringComparison.OrdinalIgnoreCase))
        {
            Lines.Clear();
            OnPropertyChanged(nameof(HasLogLines), nameof(IsLogEmpty));
        }
    }

    private static void DiscardQueuedServiceLogs(ConcurrentQueue<LogLine> queue, string serviceId)
    {
        var pendingCount = queue.Count;
        while (pendingCount-- > 0 && queue.TryDequeue(out var pending))
        {
            if (!string.Equals(pending.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase))
            {
                queue.Enqueue(pending);
            }
        }
    }

    private void OpenJaeger()
    {
        var url = TraceUiUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            StatusMessage = "Set traceUiUrl in services.json to open Jaeger.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            StatusMessage = $"Opened {url}";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            StatusMessage = $"Could not open {url}: {ex.Message}";
        }
    }

    private void OpenConfigLocation()
    {        try
        {
            if (File.Exists(ConfigPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{ConfigPath}\"",
                    UseShellExecute = false
                });
                return;
            }

            var directory = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            {
                Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            StatusMessage = ex.Message;
        }
    }

    private void ClearSelectedLogs()
    {
        if (SelectedService is not null)
        {
            _logs?.Clear(SelectedService.Id);

            if (_consolesById.TryGetValue(SelectedService.Id, out var pane))
            {
                pane.Clear();
            }
        }

        RefreshLogView();
        UpdateCommands();
    }

    private static string ResolveConfigPath()
    {
        var overridePath = Environment.GetEnvironmentVariable("NEXUS_ORCHESTRATOR_CONFIG");
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            return Path.GetFullPath(overridePath);
        }

        var repositoryRoot = RepoRootLocator.Find(AppContext.BaseDirectory) ??
                             RepoRootLocator.Find(Environment.CurrentDirectory);
        var orchestratorDirectory = repositoryRoot is null
            ? null
            : Path.Combine(repositoryRoot, "nexus-orchestrator");

        var directories = new[] { orchestratorDirectory, AppContext.BaseDirectory, Environment.CurrentDirectory }
            .Where(directory => !string.IsNullOrWhiteSpace(directory))
            .Select(directory => directory!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // A real services.json always beats the curated template.
        foreach (var directory in directories)
        {
            var candidate = Path.Combine(directory, "services.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        foreach (var directory in directories)
        {
            var candidate = Path.Combine(directory, "services.example.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(AppContext.BaseDirectory, "services.example.json");
    }

    private static string GetLogRoot()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = AppContext.BaseDirectory;
        }

        return Path.Combine(localAppData, "NexusOrchestrator", "logs");
    }

    private static string BuildIssueText(IReadOnlyList<ValidationIssue> issues)
    {
        if (issues.Count == 0)
        {
            return "The configuration could not be loaded.";
        }

        return string.Join(
            Environment.NewLine,
            issues.Select(issue => issue.ToString()));
    }

    public async ValueTask DisposeAsync() => await ShutdownAsync();
}
