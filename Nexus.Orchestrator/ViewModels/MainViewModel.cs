using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Nexus.Orchestrator.Core.Configuration;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Orchestration;
using Nexus.Orchestrator.Core.Processes;
using Nexus.Orchestrator.Mvvm;

namespace Nexus.Orchestrator.ViewModels;

public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private const int MaxUiLogLines = 3000;
    private const int MaxConsolePaneLines = 250;

    private readonly DispatcherQueue _dispatcher;
    private readonly ConcurrentQueue<LogLine> _pendingLines = new();
    private readonly DispatcherTimer _logTimer;
    private readonly List<Action> _commandRaisers = new();
    private readonly Dictionary<string, ConsolePaneViewModel> _consolesById =
        new(StringComparer.OrdinalIgnoreCase);

    private OrchestratorEngine? _engine;
    private OrchestratorConfig? _config;
    private LogHub? _logs;
    private ServiceItemViewModel? _selectedService;
    private WorkspaceItemViewModel? _activeWorkspace;
    private string? _selectedProfile;
    private string? _pendingSelectionId;
    private string _filterText = string.Empty;
    private string _statusMessage = "Loading configuration…";
    private string _configPath = string.Empty;
    private string _configIssueText = string.Empty;
    private string _summaryText = string.Empty;
    private bool _isBusy;
    private bool _disposed;
    private int _selectedSection;
    private bool _isServiceDetailOpen;
    private bool _bulkSelection;

    public MainViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;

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

        _logTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _logTimer.Tick += (_, _) => DrainPendingLines();
    }

    public ObservableCollection<ServiceItemViewModel> Services { get; } = new();

    public ObservableCollection<ServiceGroupViewModel> ServiceGroups { get; } = new();

    /// <summary>Workspaces in the configuration document.</summary>
    public ObservableCollection<WorkspaceItemViewModel> Workspaces { get; } = new();

    /// <summary>One live console per active service, tiled on the dashboard.</summary>
    public ObservableCollection<ConsolePaneViewModel> Consoles { get; } = new();

    public ObservableCollection<ServiceSelectionViewModel> SelectionOptions { get; } = new();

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
            RefreshLogView();
            UpdateCommands();
        }
    }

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

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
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

    public bool CanStartSelected => !IsBusy && SelectedService is { CanStart: true };

    public bool CanStopSelected => !IsBusy && SelectedService is { CanStop: true };

    /// <summary>Detail line for the selected service, kept in sync with engine updates.</summary>
    public string SelectedDetail => SelectedService?.Detail ?? string.Empty;

    /// <summary>Formats the retained log history for the selected service as a downloadable log file.</summary>
    public string BuildSelectedServiceLogExport()
    {
        if (_logs is null || SelectedService is not { } service)
        {
            return string.Empty;
        }

        return string.Join(
            Environment.NewLine,
            _logs.GetSnapshot(service.Id).Select(line =>
                $"{line.Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} " +
                $"{(line.Stream == LogStream.StandardError ? "[ERR]" : "[OUT]")} {line.Text}"));
    }

    public void NotifyLogsExported(string filePath) => StatusMessage = $"Logs saved to {filePath}";

    public bool HasConfig => _engine is not null;

    public bool IsDashboardVisible => _selectedSection == 0;

    public bool IsServicesVisible => _selectedSection == 1;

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
        _consolesById.Clear();

        while (_pendingLines.TryDequeue(out _))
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
            nameof(WorkspaceDetail),
            nameof(HasWorkspaces),
            nameof(EmptyStateTitle),
            nameof(EmptyStateMessage));

        foreach (var definition in _config.Services)
        {
            Services.Add(new ServiceItemViewModel(definition));
        }

        foreach (var service in Services)
        {
            SelectionOptions.Add(new ServiceSelectionViewModel(service, OnSelectionChanged));
        }

        BuildServiceGroups();
        OnPropertyChanged(nameof(IsServiceListEmpty));

        foreach (var profile in _config.Profiles.Keys.OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
        {
            Profiles.Add(profile);
        }

        SelectedProfile = Profiles.FirstOrDefault();

        try
        {
            _engine = new OrchestratorEngine(_config, GetLogRoot());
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
        _logs.BatchReady += OnBatchReady;

        foreach (var snapshot in _engine.GetSnapshots())
        {
            ApplySnapshot(snapshot);
        }

        SelectedService = Services.FirstOrDefault(service =>
                              string.Equals(service.Id, _pendingSelectionId, StringComparison.OrdinalIgnoreCase))
                          ?? Services.FirstOrDefault();
        _pendingSelectionId = null;

        ConfigIssueText = string.Empty;
        _logTimer.Start();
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

        if (_logs is not null)
        {
            _logs.BatchReady -= OnBatchReady;
            _logs = null;
        }

        if (_engine is not null)
        {
            _engine.StateChanged -= OnEngineStateChanged;
            _engine.Error -= OnEngineError;
            await _engine.DisposeAsync();
            _engine = null;
        }
    }

    /// <summary>Switches between the dashboard (0) and the services list (1).</summary>
    public void SelectSection(int index)
    {
        index = index == 1 ? 1 : 0;

        if (index == 1)
        {
            CloseServiceDetail();
        }

        if (_selectedSection == index)
        {
            return;
        }

        _selectedSection = index;
        OnPropertyChanged(nameof(IsDashboardVisible), nameof(IsServicesVisible));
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

    private void OnEngineError(object? sender, EngineErrorEventArgs e)
    {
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
        foreach (var line in e.Lines)
        {
            _pendingLines.Enqueue(line);
        }
    }

    private void ApplySnapshot(ServiceSnapshot snapshot)
    {
        var item = Services.FirstOrDefault(service =>
            string.Equals(service.Id, snapshot.ServiceId, StringComparison.OrdinalIgnoreCase));

        item?.Apply(snapshot);

        if (ReferenceEquals(item, SelectedService))
        {
            OnPropertyChanged(nameof(SelectedDetail));
        }

        SyncConsoles();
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
            pane.Append(line);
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
                pane.Append(line);
            }

            if (detailId is not null &&
                string.Equals(line.ServiceId, detailId, StringComparison.OrdinalIgnoreCase) &&
                MatchesFilter(line))
            {
                Lines.Add(new LogLineViewModel(
                    line,
                    showService: false,
                    treatStandardErrorAsError: SelectedService?.Definition.Kind != ServiceKind.Docker,
                    highlight: _filterText));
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
                highlight: _filterText));
        }

        OnPropertyChanged(nameof(HasLogLines), nameof(IsLogEmpty));
    }

    private bool MatchesFilter(LogLine line)
    {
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
        var starting = Services.Count(service => service.Status == ServiceStatus.Starting);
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

        // Drop stale lines that were queued before the restart so they do not reappear.
        for (var remaining = _pendingLines.Count; remaining > 0; remaining--)
        {
            if (!_pendingLines.TryDequeue(out var pending))
            {
                break;
            }

            if (!string.Equals(pending.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase))
            {
                _pendingLines.Enqueue(pending);
            }
        }

        if (IsServiceDetailOpen &&
            SelectedService is { } selected &&
            string.Equals(selected.Id, serviceId, StringComparison.OrdinalIgnoreCase))
        {
            Lines.Clear();
            OnPropertyChanged(nameof(HasLogLines), nameof(IsLogEmpty));
        }
    }

    private void OpenConfigLocation()
    {
        try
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
