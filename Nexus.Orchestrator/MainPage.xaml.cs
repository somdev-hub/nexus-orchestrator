using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Processes;
using Nexus.Orchestrator.ViewModels;
using Nexus.Orchestrator.Views;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Nexus.Orchestrator;

public sealed partial class MainPage : Page
{
    /// <summary>Toolbar width that still fits mode tabs, level tabs and four actions on one line.</summary>
    private const double ToolbarSingleLineWidth = 980;

    /// <summary>Toolbar width that still fits the level tabs and actions on a second line.</summary>
    private const double ToolbarTwoRowWidth = 580;

    private ScrollViewer? _logScroll;
    private bool _followTail = true;
    private bool _scrollQueued;
    private bool _scrollHooked;

    private bool _syncingLevel;
    private bool _syncingTelemetry;
    private bool _syncingLogMode;

    private ScrollViewer? _dashboardLogScroll;
    private bool _dashboardScrollQueued;
    private bool _dashboardScrollHooked;

    /// <summary>Per-pane scroll viewers for Split mode, keyed by pane index.</summary>
    private readonly Dictionary<int, ScrollViewer> _splitPaneScrolls = new();

    /// <summary>Per-card log-list hooks for the Services view, keyed by card.</summary>
    private readonly Dictionary<ServiceLogCardViewModel, ServiceCardHooks> _serviceCardHooks = new();

    /// <summary>Log lists with a wrap pass already queued, so streaming lines do not queue one per row.</summary>
    private readonly HashSet<ListView> _wrapPassQueued = new();

    /// <summary>Per-pane watchers that keep a Split card's rows wrapped and its tail anchored.</summary>
    private readonly Dictionary<LogPaneViewModel, PaneHooks> _paneHooks = new();

    private MenuFlyout? _serviceRailMenu;
    private MenuFlyoutItem? _serviceRailStartItem;
    private MenuFlyoutItem? _serviceRailRestartItem;
    private MenuFlyoutItem? _serviceRailStopItem;
    private ServiceRailItemViewModel? _serviceRailMenuTarget;

    public MainPage()
    {
        ViewModel = App.Services.GetRequiredService<MainViewModel>();

        // Bulk stop/restart go through a confirmation when external (adopted) processes are involved.
        ConfirmedStopAll = new ConfirmedCommand(ViewModel.StopAllCommand, ConfirmStopAllAsync);
        ConfirmedRestartAll = new ConfirmedCommand(ViewModel.RestartAllCommand, ConfirmRestartAllAsync);
        ConfirmedStopSelected = new ConfirmedCommand(ViewModel.StopSelectedCommand, ConfirmStopSelectedAsync);
        ConfirmedRestartSelected = new ConfirmedCommand(ViewModel.RestartSelectedCommand, ConfirmRestartSelectedAsync);

        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ViewModel.Lines.CollectionChanged += OnLinesChanged;
        ViewModel.DashboardLines.CollectionChanged += OnDashboardLinesChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.CommandPaletteRequested += OnCommandPaletteRequested;

        Nav.SelectedItem = DashboardNavItem;

        // Instantiate telemetry section views (they need the ViewModel in their constructor).
        CommonTelemetryHost.Content = new CommonTelemetryView(ViewModel);
        ServiceTelemetryHost.Content = new ServiceTelemetryView(ViewModel);
        SyncTelemetrySelector();
        SyncLevelSelectors();
        SyncLogModeSelector();

        // Catch every path that flips the toggle, including UI Automation.
        ServicesWrapToggle.RegisterPropertyChangedCallback(
            ToggleButton.IsCheckedProperty,
            OnServicesWrapChanged);

        LogList.ContainerContentChanging += OnLogContainerContentChanging;
        LogList.SizeChanged += (_, _) =>
        {
            if (ServicesWrapToggle.IsChecked == true)
            {
                ApplyServicesWrap();
            }
        };

        DashboardLogList.Loaded += OnDashboardLogListLoaded;
        DashboardLogList.SizeChanged += OnDashboardLogListSizeChanged;
        DashboardLogList.ContainerContentChanging += OnDashboardLogContainerContentChanging;

        // Services cards must be exactly as wide as the surface; see SyncServiceRepeaterWidth.
        DashboardServiceScroll.SizeChanged += (_, _) => SyncServiceRepeaterWidth();

        // Split cards live in a wrapping uniform grid that has to be told the surface size.
        DashboardSplitScroll.SizeChanged += (_, _) => SyncSplitLayout();
        ViewModel.SplitPanes.CollectionChanged += OnSplitPanesChanged;

        // Keep the log toolbar to one line while it fits, and stack it when it does not.
        LogToolbar.SizeChanged += (_, e) => SyncToolbarLayout(e.NewSize.Width);
    }

    /// <summary>
    /// Lays the log toolbar out for the available width. A single line needs roughly 980 px for
    /// the mode tabs, level tabs and four actions; below that the controls move onto extra rows
    /// instead of colliding or clipping at the right edge.
    /// </summary>
    private void SyncToolbarLayout(double width)
    {
        if (double.IsNaN(width) || width <= 0)
        {
            return;
        }

        var singleLine = width >= ToolbarSingleLineWidth;
        var twoRows = !singleLine && width >= ToolbarTwoRowWidth;
        EnsureToolbarRowCount(singleLine ? 1 : twoRows ? 2 : 6);

        // The filter box keeps the whole width whenever the toolbar is stacked.
        Grid.SetRow(FilterLogsBox, singleLine || twoRows ? 0 : 1);
        Grid.SetColumn(FilterLogsBox, singleLine || twoRows ? 1 : 0);
        Grid.SetColumnSpan(FilterLogsBox, singleLine || twoRows ? 1 : 7);
        Grid.SetColumnSpan(DashboardLogModeSelector, singleLine || twoRows ? 1 : 7);

        if (singleLine)
        {
            Grid.SetColumnSpan(JumpToLatestButton, 1);
            Place(DashboardLevelSelector, 0, 2);
            Place(PauseLogsButton, 0, 3);
            Place(WrapLogsButton, 0, 4);
            Place(ClearLogsButton, 0, 5);
            Place(JumpToLatestButton, 0, 6);
            return;
        }

        if (twoRows)
        {
            Grid.SetColumnSpan(JumpToLatestButton, 1);
            Place(DashboardLevelSelector, 1, 0);
            Place(PauseLogsButton, 1, 1);
            Place(WrapLogsButton, 1, 2);
            Place(ClearLogsButton, 1, 3);
            Place(JumpToLatestButton, 1, 4);
            return;
        }

        // Too narrow for one action row: level tabs, then the actions two per row. "Jump to
        // latest" takes a row of its own so its label never clips in the narrowest window.
        Place(DashboardLevelSelector, 2, 0);
        Place(PauseLogsButton, 3, 0);
        Place(WrapLogsButton, 3, 1);
        Place(ClearLogsButton, 4, 0);
        Place(JumpToLatestButton, 5, 0);

        Grid.SetColumnSpan(JumpToLatestButton, 7);

        static void Place(FrameworkElement element, int row, int column)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
        }
    }

    private void EnsureToolbarRowCount(int rowCount)
    {
        if (LogToolbar.RowDefinitions.Count == rowCount)
        {
            return;
        }

        LogToolbar.RowDefinitions.Clear();
        for (var i = 0; i < rowCount; i++)
        {
            LogToolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
    }

    /// <summary>
    /// Sizes the Split card grid. The repeater is pinned to the viewport (inside a horizontally
    /// locked scroll viewer an <see cref="ItemsRepeater"/> would otherwise measure its cards
    /// against an infinite width), and the row height is stretched so that two cards form a
    /// balanced 2×2 block instead of leaving a stripe of dead space under the last row. Once the
    /// rows no longer fit, the scroll viewer takes over.
    /// </summary>
    private void SyncSplitLayout()
    {
        if (!ViewModel.IsSplitMode)
        {
            return;
        }

        var width = DashboardSplitScroll.ViewportWidth;
        if (width <= 0 || double.IsNaN(width))
        {
            width = DashboardSplitScroll.ActualWidth;
        }

        if (width <= 0 || double.IsNaN(width))
        {
            return;
        }

        DashboardSplitRepeater.Width = width;

        var count = ViewModel.SplitPanes.Count;
        if (count == 0)
        {
            return;
        }

        var columnGap = SplitPaneLayout.MinColumnSpacing;
        var rowGap = SplitPaneLayout.MinRowSpacing;

        // UniformGridLayout.Fill folds the same way: as many MinItemWidth columns as fit.
        var columns = (int)Math.Floor((width + columnGap) / (SplitPaneLayout.MinItemWidth + columnGap));
        columns = Math.Clamp(columns, 1, count);
        var rows = (int)Math.Ceiling(count / (double)columns);

        var viewport = DashboardSplitScroll.ViewportHeight;
        if (viewport <= 0 || double.IsNaN(viewport))
        {
            viewport = DashboardSplitScroll.ActualHeight;
        }

        var height = SplitPaneLayout.MinItemHeight;
        if (viewport > 0 && !double.IsNaN(viewport))
        {
            height = Math.Max(height, (viewport - rowGap * (rows - 1)) / rows);
        }

        if (Math.Abs(SplitPaneLayout.MinItemHeight - height) > 0.5)
        {
            SplitPaneLayout.MinItemHeight = height;
        }
    }

    private void OnSplitPanesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (ViewModel.IsSplitMode)
        {
            DispatcherQueue.TryEnqueue(SyncSplitLayout);
        }
    }

    /// <summary>
    /// An <see cref="ItemsRepeater"/> inside the horizontally locked Services scroll viewer would
    /// otherwise measure its cards against an infinite width, so the log tails run off the panel.
    /// Pinning the repeater to the viewport keeps each card inside the surface.
    /// </summary>
    private void SyncServiceRepeaterWidth()
    {
        var width = DashboardServiceScroll.ViewportWidth;

        if (width <= 0)
        {
            width = DashboardServiceScroll.ActualWidth;
        }

        if (width > 0 && !double.IsNaN(width))
        {
            DashboardServiceRepeater.Width = width;
        }
    }

    public MainViewModel ViewModel { get; }

    public System.Windows.Input.ICommand ConfirmedStopAll { get; }

    public System.Windows.Input.ICommand ConfirmedRestartAll { get; }

    public System.Windows.Input.ICommand ConfirmedStopSelected { get; }

    public System.Windows.Input.ICommand ConfirmedRestartSelected { get; }

    // x:Bind helper functions.
    public static Visibility VisibleIfNotNull(object? value) =>
        value is null ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility VisibleIfNull(object? value) =>
        value is null ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility VisibleIfFalse(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility VisibleIfText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? Visibility.Collapsed : Visibility.Visible;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        var loaded = await ViewModel.InitializeAsync();
        if (!loaded)
        {
            await ShowConfigProblemAsync();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.Lines.CollectionChanged -= OnLinesChanged;
        ViewModel.DashboardLines.CollectionChanged -= OnDashboardLinesChanged;
        ViewModel.SplitPanes.CollectionChanged -= OnSplitPanesChanged;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.CommandPaletteRequested -= OnCommandPaletteRequested;

        if (_logScroll is not null)
        {
            _logScroll.ViewChanged -= OnLogViewChanged;
            _logScroll = null;
            _scrollHooked = false;
        }

        if (_dashboardLogScroll is not null)
        {
            _dashboardLogScroll.ViewChanged -= OnDashboardLogViewChanged;
            _dashboardLogScroll = null;
            _dashboardScrollHooked = false;
        }
    }

    private void OnLogModeChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingLogMode ||
            sender.SelectedItem is not SelectorBarItem item ||
            item.Tag is not string mode)
        {
            return;
        }

        ViewModel.SetDashboardLogMode(mode);
    }

    /// <summary>Selects the log-mode segment that matches the (persisted) mode.</summary>
    private void SyncLogModeSelector()
    {
        if (DashboardLogModeSelector is null)
        {
            return;
        }

        _syncingLogMode = true;
        try
        {
            var wanted = ViewModel.DashboardLogMode;
            DashboardLogModeSelector.SelectedItem = DashboardLogModeSelector.Items
                .OfType<SelectorBarItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, wanted, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _syncingLogMode = false;
        }
    }

    private void OnLevelChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingLevel ||
            sender.SelectedItem is not SelectorBarItem { Tag: string tag } ||
            !int.TryParse(tag, out var index) ||
            ViewModel.LogLevelIndex == index)
        {
            return;
        }

        ViewModel.LogLevelIndex = index;

        if (ReferenceEquals(sender, DashboardLevelSelector))
        {
            ViewModel.RefreshDashboardLogs();
        }
    }

    private void SyncLevelSelectors()
    {
        if (DashboardLevelSelector is null || DetailLevelSelector is null)
        {
            return;
        }

        _syncingLevel = true;
        try
        {
            var wanted = ViewModel.LogLevelIndex.ToString();
            foreach (var selector in new[] { DashboardLevelSelector, DetailLevelSelector })
            {
                // "Info and above" (1) has no segment; leave the selector with no selection.
                selector.SelectedItem = selector.Items
                    .OfType<SelectorBarItem>()
                    .FirstOrDefault(item => string.Equals(item.Tag as string, wanted, StringComparison.Ordinal));
            }
        }
        finally
        {
            _syncingLevel = false;
        }
    }

    private void OnTelemetrySectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingTelemetry ||
            sender.SelectedItem is not SelectorBarItem { Tag: string tag } ||
            !int.TryParse(tag, out var index))
        {
            return;
        }

        if (ViewModel.TelemetryTab != index)
        {
            ViewModel.TelemetryTab = index;
        }

        ApplyTelemetrySection();
    }

    private void SyncTelemetrySelector()
    {
        if (TelemetrySelector is null)
        {
            return;
        }

        _syncingTelemetry = true;
        try
        {
            var wanted = ViewModel.TelemetryTab.ToString();
            if (TelemetrySelector.Items
                .OfType<SelectorBarItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, wanted, StringComparison.Ordinal)) is { } match)
            {
                TelemetrySelector.SelectedItem = match;
            }
        }
        finally
        {
            _syncingTelemetry = false;
        }

        ApplyTelemetrySection();
    }

    private void ApplyTelemetrySection()
    {
        if (CommonTelemetryHost is null || ServiceTelemetryHost is null)
        {
            return;
        }

        var service = ViewModel.TelemetryTab == 1;
        CommonTelemetryHost.Visibility = service ? Visibility.Collapsed : Visibility.Visible;
        ServiceTelemetryHost.Visibility = service ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnDetailTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (DetailLogsToolbar is null || DetailLogsSurface is null || DetailPlaceholder is null)
        {
            return;
        }

        var tab = (sender.SelectedItem as SelectorBarItem)?.Tag as string ?? "Logs";
        var logs = string.Equals(tab, "Logs", StringComparison.Ordinal);

        DetailLogsToolbar.Visibility = logs ? Visibility.Visible : Visibility.Collapsed;
        DetailLogsSurface.Visibility = logs ? Visibility.Visible : Visibility.Collapsed;
        DetailPlaceholder.Visibility = logs ? Visibility.Collapsed : Visibility.Visible;
        DetailPlaceholderText.Text = tab switch
        {
            "Config" => "Service configuration arrives in a later phase.",
            "Health" => "Health checks arrive in a later phase.",
            "Metrics" => "Per-service metrics arrive in a later phase.",
            _ => string.Empty
        };
    }

    private void ResetDetailTab()
    {
        if (DetailTabSelector?.Items.OfType<SelectorBarItem>().FirstOrDefault() is { } logsTab)
        {
            DetailTabSelector.SelectedItem = logsTab;
        }
    }

    private void OnCommandPaletteRequested(object? sender, EventArgs e)
    {
        _ = ShowCommandPaletteAsync();
    }

    private async Task ShowCommandPaletteAsync()
    {
        var search = new TextBox
        {
            PlaceholderText = "Search commands",
            Margin = new Thickness(0, 0, 0, 12)
        };

        var commands = new Dictionary<string, Action>(StringComparer.OrdinalIgnoreCase)
        {
            ["Go to Dashboard"] = () => ViewModel.SelectSection(0),
            ["Go to Services"] = () => ViewModel.SelectSection(1),
            ["Go to Telemetry"] = () => ViewModel.SelectSection(2),
            ["Show errors only"] = () =>
            {
                ViewModel.LogLevelIndex = 3;
                ViewModel.RefreshDashboardLogs();
            },
            ["Open Jaeger"] = () => ViewModel.OpenJaegerCommand.Execute(null),
            ["Copy metrics"] = () => OnCopyTelemetryClick(this, new RoutedEventArgs()),
            ["Copy visible logs"] = () => OnCopyLogsClick(this, new RoutedEventArgs())
        };

        var list = new ListBox
        {
            MaxHeight = 320,
            ItemsSource = commands.Keys.ToList(),
            SelectedIndex = 0
        };

        var dialog = new ContentDialog
        {
            Title = "Command palette",
            Content = new StackPanel
            {
                Spacing = 12,
                Children = { search, list }
            },
            PrimaryButtonText = "Run",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        search.TextChanged += (_, _) =>
        {
            var query = search.Text.Trim();
            list.ItemsSource = commands.Keys
                .Where(label => label.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
            list.SelectedIndex = list.Items.Count > 0 ? 0 : -1;
        };

        list.DoubleTapped += (_, _) =>
        {
            if (list.SelectedItem is string label)
            {
                commands[label].Invoke();
                dialog.Hide();
            }
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary &&
            list.SelectedItem is string selected)
        {
            commands[selected].Invoke();
        }
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var container = args.SelectedItemContainer as NavigationViewItem
            ?? args.SelectedItem as NavigationViewItem;
        if (container?.Tag is string tag)
        {
            ViewModel.SelectSection(tag.ToLowerInvariant() switch
            {
                "services" => 1,
                "telemetry" => 2,
                _ => 0
            });
        }
    }

    private void OnCopyTelemetryClick(object sender, RoutedEventArgs e)
    {
        var package = new DataPackage();
        package.SetText(ViewModel.BuildTelemetryReport());
        Clipboard.SetContent(package);
        ViewModel.NotifyTelemetryCopied();
    }

    private void OnServiceCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ServiceItemViewModel service })
        {
            ViewModel.OpenServiceDetail(service);
        }
    }

    /// <summary>
    /// Opens the service context menu for the rail row that received the right-click (or the
    /// keyboard context-menu gesture). Enablement is evaluated here so the menu always reflects
    /// the row's latest state, and the row's normal select command is never invoked.
    /// </summary>
    private void OnServiceRailContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ServiceRailItemViewModel row } element)
        {
            return;
        }

        var menu = EnsureServiceRailMenu();
        _serviceRailMenuTarget = row;

        // Endpoint services are monitor-only, and lifecycle calls are serialized by
        // MainViewModel.IsBusy, so mirror both rules when deciding what can be clicked.
        var canRunLifecycle = !ViewModel.IsBusy && row.Service.IsRunnable;

        _serviceRailStartItem!.IsEnabled = canRunLifecycle && row.Service.CanStart;
        _serviceRailRestartItem!.IsEnabled = canRunLifecycle && row.Service.CanStop;
        _serviceRailStopItem!.IsEnabled = canRunLifecycle && row.Service.CanStop;

        if (args.TryGetPosition(element, out var position))
        {
            menu.ShowAt(element, position);
        }
        else
        {
            // Keyboard invocation (Shift+F10 or the menu key) anchors to the row itself.
            menu.ShowAt(element);
        }

        args.Handled = true;
    }

    private MenuFlyout EnsureServiceRailMenu()
    {
        if (_serviceRailMenu is not null)
        {
            return _serviceRailMenu;
        }

        _serviceRailStartItem = CreateServiceRailMenuItem("Start", "\uE768", OnServiceRailMenuStartClick);
        _serviceRailRestartItem = CreateServiceRailMenuItem("Restart", "\uE72C", OnServiceRailMenuRestartClick);
        _serviceRailStopItem = CreateServiceRailMenuItem("Stop", "\uE71A", OnServiceRailMenuStopClick);

        var downloadLogsItem =
            CreateServiceRailMenuItem("Download Logs", "\uE896", OnServiceRailMenuDownloadLogsClick);
        var optionsItem =
            CreateServiceRailMenuItem("Go to Service Options", "\uE713", OnServiceRailMenuGoToOptionsClick);

        _serviceRailMenu = new MenuFlyout();
        _serviceRailMenu.Items.Add(_serviceRailStartItem);
        _serviceRailMenu.Items.Add(_serviceRailRestartItem);
        _serviceRailMenu.Items.Add(_serviceRailStopItem);
        _serviceRailMenu.Items.Add(new MenuFlyoutSeparator());
        _serviceRailMenu.Items.Add(downloadLogsItem);
        _serviceRailMenu.Items.Add(new MenuFlyoutSeparator());
        _serviceRailMenu.Items.Add(optionsItem);

        return _serviceRailMenu;
    }

    private static MenuFlyoutItem CreateServiceRailMenuItem(
        string text,
        string glyph,
        RoutedEventHandler onClick)
    {
        var item = new MenuFlyoutItem
        {
            Text = text,
            Icon = new FontIcon { FontSize = 14, Glyph = glyph }
        };
        item.Click += onClick;
        return item;
    }

    private async void OnServiceRailMenuStartClick(object sender, RoutedEventArgs e)
    {
        if (TakeServiceRailMenuTarget() is { } service)
        {
            await ViewModel.StartServiceAsync(service);
        }
    }

    private async void OnServiceRailMenuRestartClick(object sender, RoutedEventArgs e)
    {
        if (TakeServiceRailMenuTarget() is { } service)
        {
            await RestartServiceWithConfirmationAsync(service);
        }
    }

    private async void OnServiceRailMenuStopClick(object sender, RoutedEventArgs e)
    {
        if (TakeServiceRailMenuTarget() is { } service)
        {
            await StopServiceWithConfirmationAsync(service);
        }
    }

    private async void OnServiceRailMenuDownloadLogsClick(object sender, RoutedEventArgs e)
    {
        if (TakeServiceRailMenuTarget() is { } service)
        {
            await DownloadServiceLogsAsync(service);
        }
    }

    private void OnServiceRailMenuGoToOptionsClick(object sender, RoutedEventArgs e)
    {
        if (TakeServiceRailMenuTarget() is { } service)
        {
            ViewModel.ActivateService(service);
        }
    }

    /// <summary>
    /// Returns the row the menu was opened for. The service must still belong to the active
    /// workspace; a workspace switch between opening and choosing an item invalidates the menu.
    /// </summary>
    private ServiceItemViewModel? TakeServiceRailMenuTarget()
    {
        var row = _serviceRailMenuTarget;
        _serviceRailMenuTarget = null;

        return row is not null && ViewModel.Services.Contains(row.Service)
            ? row.Service
            : null;
    }

    private async void OnAddServiceClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ActiveWorkspace is not { } workspace)
        {
            return;
        }

        var dialog = new ServiceEditorDialog(workspace.Root)
        {
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && dialog.Result is { } service)
        {
            await ViewModel.SaveServiceAsync(service, isNew: true);
        }
    }

    private async void OnEditServiceClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedService is not { } service || ViewModel.ActiveWorkspace is not { } workspace)
        {
            return;
        }

        var dialog = new ServiceEditorDialog(service.Definition, workspace.Root)
        {
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && dialog.Result is { } updated)
        {
            await ViewModel.SaveServiceAsync(updated, isNew: false);
        }
    }

    private async void OnDeleteServiceClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedService is not { } service)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "Remove service?",
            Content = $"“{service.Name}” will be removed from this workspace. If it is running, it will be stopped first.",
            PrimaryButtonText = "Remove",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await ViewModel.DeleteServiceAsync(service);
        }
    }

    private async void OnNewWorkspaceClick(object sender, RoutedEventArgs e)
    {
        var dialog = new WorkspaceEditorDialog
        {
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await ViewModel.CreateWorkspaceAsync(dialog.WorkspaceName, dialog.RootPath);
        }
    }

    private async void OnEditWorkspaceClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ActiveWorkspace is not { } workspace)
        {
            return;
        }

        var dialog = new WorkspaceEditorDialog(workspace.Definition)
        {
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await ViewModel.UpdateWorkspaceAsync(workspace, dialog.WorkspaceName, dialog.RootPath);
        }
    }

    private async void OnDeleteWorkspaceClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ActiveWorkspace is not { } workspace)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "Remove workspace?",
            Content = $"“{workspace.Name}” and its service list will be removed from the configuration. Its folders are left untouched.",
            PrimaryButtonText = "Remove",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await ViewModel.DeleteWorkspaceAsync(workspace);
        }
    }

    private async void OnWorkspaceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WorkspaceCombo.SelectedItem is WorkspaceItemViewModel workspace)
        {
            await ViewModel.SwitchWorkspaceAsync(workspace);
        }
    }

    private void OnBackToServicesClick(object sender, RoutedEventArgs e) => ViewModel.CloseServiceDetail();

    private async void OnStopServiceClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedService is { } service)
        {
            await StopServiceWithConfirmationAsync(service);
        }
    }

    private async void OnRestartServiceClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedService is { } service)
        {
            await RestartServiceWithConfirmationAsync(service);
        }
    }

    /// <summary>
    /// Stops one service after confirming adopted external processes, then delegates the
    /// lifecycle call to the ViewModel (shared by the detail header and the rail menu).
    /// </summary>
    private async Task StopServiceWithConfirmationAsync(ServiceItemViewModel service)
    {
        if (service.IsAdoptedExternal &&
            !await ConfirmAdoptedProcessAsync(service, "Stop"))
        {
            return;
        }

        await ViewModel.StopServiceAsync(service);
    }

    private async Task RestartServiceWithConfirmationAsync(ServiceItemViewModel service)
    {
        if (service.IsAdoptedExternal &&
            !await ConfirmAdoptedProcessAsync(service, "Restart"))
        {
            return;
        }

        await ViewModel.RestartServiceAsync(service);
    }

    private async Task<bool> ConfirmAdoptedProcessAsync(ServiceItemViewModel service, string action)
    {
        var dialog = new ContentDialog
        {
            Title = $"{action} external process?",
            Content = service.AdoptedActionMessage,
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private Task<bool> ConfirmStopAllAsync() =>
        ConfirmAdoptedServicesAsync(
            ViewModel.Services.Where(service => service.IsAdoptedExternal && service.CanStop),
            "Stop all");

    private Task<bool> ConfirmRestartAllAsync() =>
        ConfirmAdoptedServicesAsync(
            ViewModel.Services.Where(service => service.IsAdoptedExternal && service.CanStop),
            "Restart all");

    private Task<bool> ConfirmStopSelectedAsync() =>
        ConfirmAdoptedServicesAsync(
            ViewModel.SelectionOptions
                .Where(option => option.IsSelected && option.Service.IsAdoptedExternal && option.Service.CanStop)
                .Select(option => option.Service),
            "Stop selected");

    private Task<bool> ConfirmRestartSelectedAsync() =>
        ConfirmAdoptedServicesAsync(
            ViewModel.SelectionOptions
                .Where(option => option.IsSelected && option.Service.IsAdoptedExternal && option.Service.CanStop)
                .Select(option => option.Service),
            "Restart selected");

    private async Task<bool> ConfirmAdoptedServicesAsync(
        IEnumerable<ServiceItemViewModel> adopted,
        string action)
    {
        var services = adopted.ToList();
        if (services.Count == 0)
        {
            return true;
        }

        var details = services
            .Select(service =>
                service.ProcessId is int pid
                    ? $"• {service.Name} — PID {pid} ({ProcessInfo.GetDisplayName(pid)})"
                    : $"• {service.Name}")
            .ToList();

        var dialog = new ContentDialog
        {
            Title = $"{action} external processes?",
            Content = "These services are running outside the orchestrator. This action will terminate their processes:\n" +
                      string.Join("\n", details),
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void OnCopyLogsClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedService is not { } service)
        {
            return;
        }

        var visible = ViewModel.Lines.Count;
        if (visible == 0)
        {
            ViewModel.NotifyLogsCopied(0);
            return;
        }

        var text = ViewModel.BuildVisibleLogExport();
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);

        ViewModel.NotifyLogsCopied(visible);
    }

    private void OnToggleLogContinuationClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LogLineViewModel line })
        {
            line.ToggleContinuation();
        }
    }

    private async void OnDownloadLogsClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedService is { } service)
        {
            await DownloadServiceLogsAsync(service);
        }
    }

    /// <summary>
    /// Saves the buffered logs of one service to a .log file (shared by the detail toolbar and
    /// the rail context menu). Empty logs are reported in the status bar instead of saving an
    /// empty file, and picker/write failures surface the existing error dialog.
    /// </summary>
    private async Task DownloadServiceLogsAsync(ServiceItemViewModel service)
    {
        var export = ViewModel.BuildServiceLogExport(service);
        if (string.IsNullOrEmpty(export))
        {
            ViewModel.NotifyNoLogsToExport(service.Name);
            return;
        }

        if (App.MainWindow is not { } mainWindow)
        {
            await ShowLogExportErrorAsync("The application window is unavailable.");
            return;
        }

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.Downloads,
            SuggestedFileName = $"{LogFileWriter.Sanitize(service.Id)}-{DateTime.Now:yyyyMMdd-HHmmss}"
        };
        picker.FileTypeChoices.Add("Log file", new List<string> { ".log" });
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(mainWindow));

        try
        {
            var file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            await FileIO.WriteTextAsync(file, export);
            ViewModel.NotifyLogsExported(file.Path);
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            await ShowLogExportErrorAsync(ex.Message);
        }
    }

    private async Task ShowLogExportErrorAsync(string message)
    {
        var dialog = new ContentDialog
        {
            Title = "Could not download logs",
            Content = message,
            CloseButtonText = "Close",
            XamlRoot = XamlRoot
        };

        await dialog.ShowAsync();
    }

    private void OnFlyoutActionClick(object sender, RoutedEventArgs e) => RunSelectionFlyout.Hide();

    private void OnSelectAllClick(object sender, RoutedEventArgs e) => ViewModel.SelectAllServices(true);

    private void OnSelectNoneClick(object sender, RoutedEventArgs e) => ViewModel.SelectAllServices(false);

    private void OnLogListLoaded(object sender, RoutedEventArgs e)
    {
        ApplyServicesWrap();
        EnsureLogScroll();
        ScrollLogToEnd();
    }

    private void OnServicesWrapChanged(DependencyObject sender, DependencyProperty dependencyProperty) =>
        ApplyServicesWrap();

    private void ApplyServicesWrap()
    {
        var wrap = ServicesWrapToggle.IsChecked == true;

        // Wait for layout so the toggle's own visuals and the item containers have settled.
        DispatcherQueue.TryEnqueue(
            () =>
            {
                EnsureLogScroll();

                // Stop offering horizontal scrolling, otherwise items keep measuring at infinity.
                ScrollViewer.SetHorizontalScrollMode(LogList, wrap ? ScrollMode.Disabled : ScrollMode.Enabled);
                ScrollViewer.SetHorizontalScrollBarVisibility(
                    LogList,
                    wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);

                _logScroll ??= LogTextWrap.FindDescendant<ScrollViewer>(LogList);
                if (_logScroll is not null)
                {
                    _logScroll.HorizontalScrollMode = wrap ? ScrollMode.Disabled : ScrollMode.Enabled;
                    _logScroll.HorizontalScrollBarVisibility = wrap
                        ? ScrollBarVisibility.Disabled
                        : ScrollBarVisibility.Auto;
                }

                // For RichTextBlock, set TextWrapping on the block itself.
                var maxWidth = LogTextWrap.ComputeMaxWidth(LogList);
                foreach (var item in LogList.Items)
                {
                    if (LogList.ContainerFromItem(item) is ListViewItem container)
                    {
                        if (LogTextWrap.FindDescendant<RichTextBlock>(container) is { } rtb)
                        {
                            rtb.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
                            rtb.MaxWidth = wrap ? maxWidth : double.PositiveInfinity;
                        }
                    }
                }
            });
    }

    private void OnLogContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemContainer is not ListViewItem container)
        {
            return;
        }

        // Recycled containers keep the wrapping they had; enforce the current state
        // every time a row is (re)bound, before the next layout pass.
        if (LogTextWrap.FindDescendant<RichTextBlock>(container) is { } rtb)
        {
            var wrap = ServicesWrapToggle.IsChecked == true;
            rtb.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
            rtb.MaxWidth = wrap
                ? LogTextWrap.ComputeMaxWidth(LogList)
                : double.PositiveInfinity;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsDashboardVisible)
            or nameof(MainViewModel.IsServicesVisible)
            or nameof(MainViewModel.IsTelemetryVisible))
        {
            SyncNavigation();
        }

        if (e.PropertyName == nameof(MainViewModel.IsDashboardWordWrapEnabled))
        {
            DispatcherQueue.TryEnqueue(ApplyDashboardWrap);
        }

        if (e.PropertyName == nameof(MainViewModel.DashboardLogMode))
        {
            SyncLogModeSelector();

            // When switching into Split/Services mode, lay the cards out and show the tail.
            if (ViewModel.IsSplitMode)
            {
                DispatcherQueue.TryEnqueue(
                    () =>
                    {
                        SyncSplitLayout();
                        ScrollSplitPanesToEnd();
                    });
            }

            if (ViewModel.IsServicesMode)
            {
                ViewModel.EnsureServiceCards();
                DispatcherQueue.TryEnqueue(ScrollServiceCardsToEnd);
            }
        }

        if (e.PropertyName == nameof(MainViewModel.LogLevelIndex))
        {
            SyncLevelSelectors();
        }

        if (e.PropertyName == nameof(MainViewModel.TelemetryTab))
        {
            SyncTelemetrySelector();
        }

        if (e.PropertyName != nameof(MainViewModel.IsServiceDetailOpen) ||
            !ViewModel.IsServiceDetailOpen)
        {
            return;
        }

        ResetDetailTab();

        DispatcherQueue.TryEnqueue(
            () =>
            {
                ApplyServicesWrap();
                EnsureLogScroll();
                ScrollLogToEnd();
            });
    }

    private void SyncNavigation()
    {
        var target = ViewModel.IsTelemetryVisible ? TelemetryNavItem
            : ViewModel.IsServicesVisible ? ServicesNavItem
            : DashboardNavItem;
        if (!ReferenceEquals(Nav.SelectedItem, target))
        {
            Nav.SelectedItem = target;
        }
    }

    private void OnFilterTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox textBox)
        {
            ViewModel.FilterText = textBox.Text;
        }
    }

    private void OnLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_followTail || _scrollQueued || ViewModel.Lines.Count == 0)
        {
            return;
        }

        _scrollQueued = true;
        DispatcherQueue.TryEnqueue(
            () =>
            {
                _scrollQueued = false;

                if (!_followTail)
                {
                    return;
                }

                ScrollLogToEnd();
            });
    }

    private void OnLogViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_logScroll is null)
        {
            return;
        }

        _followTail = _logScroll.VerticalOffset >= _logScroll.ScrollableHeight - 200;
    }

    private void EnsureDashboardLogScroll()
    {
        if (_dashboardScrollHooked)
        {
            return;
        }

        _dashboardLogScroll = LogTextWrap.FindDescendant<ScrollViewer>(DashboardLogList);
        if (_dashboardLogScroll is null)
        {
            return;
        }

        _dashboardLogScroll.ViewChanged += OnDashboardLogViewChanged;
        _dashboardScrollHooked = true;
    }

    private void OnDashboardLogListLoaded(object sender, RoutedEventArgs e)
    {
        ApplyDashboardWrap();
        EnsureDashboardLogScroll();
        ScrollDashboardToEnd();
    }

    private void OnDashboardLogListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ViewModel.IsDashboardWordWrapEnabled)
        {
            ApplyDashboardWrap();
        }
    }

    private void ApplyDashboardWrap()
    {
        var wrap = ViewModel.IsDashboardWordWrapEnabled;

        ScrollViewer.SetHorizontalScrollMode(
            DashboardLogList,
            wrap ? ScrollMode.Disabled : ScrollMode.Enabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(
            DashboardLogList,
            wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);

        _dashboardLogScroll = LogTextWrap.FindDescendant<ScrollViewer>(DashboardLogList);
        if (_dashboardLogScroll is not null)
        {
            _dashboardLogScroll.HorizontalScrollMode = wrap ? ScrollMode.Disabled : ScrollMode.Enabled;
            _dashboardLogScroll.HorizontalScrollBarVisibility = wrap
                ? ScrollBarVisibility.Disabled
                : ScrollBarVisibility.Auto;
        }

        var maxWidth = LogTextWrap.ComputeMaxWidth(DashboardLogList);
        foreach (var item in DashboardLogList.Items)
        {
            if (DashboardLogList.ContainerFromItem(item) is ListViewItem container &&
                LogTextWrap.FindDescendant<RichTextBlock>(container) is { } richText)
            {
                richText.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
                richText.MaxWidth = wrap ? maxWidth : double.PositiveInfinity;
            }
        }
    }

    private void OnDashboardLogContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args) =>
        OnLogRowContainerChanging(sender, args);

    /// <summary>
    /// Applies the current wrap setting to a log row once its template content exists.
    /// <see cref="ContainerContentChangingEventArgs"/> arrives before the row's visual tree is
    /// realized (and recycled rows arrive already populated), so the wrap pass is deferred a
    /// dispatcher tick: without it, every row appended while streaming keeps the default
    /// no-wrap state and runs off the end of its card.
    /// </summary>
    private void OnLogRowContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemContainer is not ListViewItem container || sender is not ListView list)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() => ApplyLogRowWrap(container, list));
    }

    private void ApplyLogRowWrap(ListViewItem container, ListView list)
    {
        if (LogTextWrap.FindDescendant<RichTextBlock>(container) is not { } richText)
        {
            return;
        }

        var wrap = ViewModel.IsDashboardWordWrapEnabled;
        richText.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        richText.MaxWidth = wrap
            ? LogTextWrap.ComputeMaxWidth(list)
            : double.PositiveInfinity;
    }

    /// <summary>
    /// Re-runs the wrap pass for a card's log list after it received lines, once the new rows
    /// exist. A single pass per batch keeps streaming cheap.
    /// </summary>
    private void QueueWrapPass(ListView list)
    {
        if (!_wrapPassQueued.Add(list))
        {
            return;
        }

        DispatcherQueue.TryEnqueue(
            () =>
            {
                _wrapPassQueued.Remove(list);

                // Touching the ScrollViewer attached properties before the ListView is loaded
                // throws "Element not found"; Loaded applies the same pass anyway.
                if (!list.IsLoaded)
                {
                    return;
                }

                ApplySplitPaneWrap(list);

                // Re-wrapping changes row heights, so a tailing card has to re-anchor to the end.
                if (list.DataContext is LogPaneViewModel { IsFollowing: true })
                {
                    ScrollSplitPaneToEnd(list);
                }
            });
    }

    private void OnDashboardLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!ViewModel.IsDashboardAutoScrollEnabled || _dashboardScrollQueued || ViewModel.DashboardLines.Count == 0)
        {
            return;
        }

        _dashboardScrollQueued = true;
        DispatcherQueue.TryEnqueue(
            () =>
            {
                _dashboardScrollQueued = false;

                if (!ViewModel.IsDashboardAutoScrollEnabled)
                {
                    return;
                }

                ApplyDashboardWrap();
                ScrollDashboardToEnd();
            });
    }

    private void OnDashboardLogViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_dashboardLogScroll is null)
        {
            return;
        }

        ViewModel.IsDashboardAutoScrollEnabled =
            _dashboardLogScroll.VerticalOffset >= _dashboardLogScroll.ScrollableHeight - 200;
    }

    private void ScrollDashboardToEnd()
    {
        if (ViewModel.DashboardLines.Count == 0)
        {
            return;
        }

        DashboardLogList.ScrollIntoView(ViewModel.DashboardLines[^1]);
    }

    /// <summary>
    /// ItemsRepeater ElementPrepared: hook up per-pane scroll and follow behavior. Word wrap is
    /// deliberately left to <c>Loaded</c>/<c>SizeChanged</c>: setting the ScrollViewer attached
    /// properties on a prepared-but-not-loaded ListView throws "Element not found" inside XAML
    /// and takes the whole app down.
    /// </summary>
    private void OnSplitPaneElementPrepared(object sender, Microsoft.UI.Xaml.Controls.ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not FrameworkElement root)
        {
            return;
        }

        var listView = LogTextWrap.FindDescendantByName(root, "SplitPaneLogList") as ListView;
        if (listView is null)
        {
            return;
        }

        // Rows appended while streaming are realized after the wrap pass, so re-wrap this card's
        // list whenever its pane receives lines; expanding a card also needs to re-anchor its tail.
        if (args.Index >= 0 && args.Index < ViewModel.SplitPanes.Count)
        {
            var pane = ViewModel.SplitPanes[args.Index];
            DetachPaneHooks(pane);

            NotifyCollectionChangedEventHandler linesChanged = (_, _) => QueueWrapPass(listView);
            PropertyChangedEventHandler collapsed = (_, e) =>
            {
                if (e.PropertyName != nameof(LogPaneViewModel.IsCollapsed) || pane.IsCollapsed)
                {
                    return;
                }

                DispatcherQueue.TryEnqueue(
                    () =>
                    {
                        if (pane.IsFollowing)
                        {
                            ScrollSplitPaneToEnd(listView);
                        }
                    });
            };
            PropertyChangedEventHandler wrapChanged = (_, e) =>
            {
                if (e.PropertyName == nameof(LogPaneViewModel.IsWordWrapEnabled) && listView.IsLoaded)
                {
                    ApplySplitPaneWrap(listView);
                }
            };

            pane.Lines.CollectionChanged += linesChanged;
            pane.PropertyChanged += collapsed;
            pane.PropertyChanged += wrapChanged;
            _paneHooks[pane] = new PaneHooks(linesChanged, collapsed, wrapChanged);
        }

        var scroll = LogTextWrap.FindDescendant<ScrollViewer>(listView);
        if (scroll is not null)
        {
            _splitPaneScrolls[args.Index] = scroll;
            scroll.ViewChanged += OnSplitPaneLogViewChanged;
        }
    }

    /// <summary>ItemsRepeater ElementClearing: tear down per-pane scroll hooks.</summary>
    private void OnSplitPaneElementClearing(object sender, Microsoft.UI.Xaml.Controls.ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is not FrameworkElement root)
        {
            return;
        }

        if (root.DataContext is LogPaneViewModel pane)
        {
            DetachPaneHooks(pane);
        }

        var listView = LogTextWrap.FindDescendantByName(root, "SplitPaneLogList") as ListView;
        if (listView is null)
        {
            return;
        }

        var scroll = LogTextWrap.FindDescendant<ScrollViewer>(listView);
        if (scroll is not null)
        {
            scroll.ViewChanged -= OnSplitPaneLogViewChanged;

            // Dictionary.FirstOrDefault yields index 0 for a miss, which would clobber pane 0.
            foreach (var key in _splitPaneScrolls
                         .Where(kvp => ReferenceEquals(kvp.Value, scroll))
                         .Select(kvp => kvp.Key)
                         .ToList())
            {
                _splitPaneScrolls.Remove(key);
            }
        }
    }

    private void DetachPaneHooks(LogPaneViewModel pane)
    {
        if (!_paneHooks.Remove(pane, out var hooks))
        {
            return;
        }

        pane.Lines.CollectionChanged -= hooks.LinesChanged;
        pane.PropertyChanged -= hooks.Collapsed;
        pane.PropertyChanged -= hooks.WrapChanged;
    }

    private void OnSplitPaneLogListLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ListView listView)
        {
            return;
        }

        ApplySplitPaneWrap(listView);

        if (listView.DataContext is LogPaneViewModel pane &&
            LogTextWrap.FindDescendant<ScrollViewer>(listView) is { } scroll)
        {
            var index = ViewModel.SplitPanes.IndexOf(pane);
            if (index >= 0)
            {
                if (_splitPaneScrolls.TryGetValue(index, out var existing) && !ReferenceEquals(existing, scroll))
                {
                    existing.ViewChanged -= OnSplitPaneLogViewChanged;
                }

                _splitPaneScrolls[index] = scroll;
                scroll.ViewChanged += OnSplitPaneLogViewChanged;
            }
        }

        ScrollSplitPaneToEnd(listView);
    }

    /// <summary>Diagnostics: per-row wrap state of a Split pane list.</summary>
    private void DumpSplitWrap(ListView listView)
    {
        try
        {
            var builder = new System.Text.StringBuilder();
            builder.Append($"{DateTime.Now:HH:mm:ss.fff} pane={(listView.DataContext is LogPaneViewModel p ? p.ServiceId : "?")} items={listView.Items.Count} listW={listView.ActualWidth:0.#} wrap={ViewModel.IsDashboardWordWrapEnabled}");

            var start = Math.Max(0, listView.Items.Count - 6);
            for (var i = start; i < listView.Items.Count; i++)
            {
                var container = listView.ContainerFromItem(listView.Items[i]) as ListViewItem;
                if (container is null)
                {
                    builder.Append($" [{i}:no-container]");
                    continue;
                }

                var rich = LogTextWrap.FindDescendant<RichTextBlock>(container);
                builder.Append(rich is null
                    ? $" [{i}:no-richtext]"
                    : $" [{i}:{rich.TextWrapping},max={rich.MaxWidth:0.#},w={rich.ActualWidth:0.#},h={rich.ActualHeight:0.#}]");
            }

            System.IO.File.AppendAllText(
                @"C:\Users\ariel\AppData\Local\Temp\opencode\split-wrap.txt",
                builder.AppendLine().ToString());
        }
        catch
        {
            // Diagnostics only.
        }
    }

    private void OnSplitPaneLogListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not ListView listView)
        {
            return;
        }

        if (listView.DataContext is LogPaneViewModel { IsWordWrapEnabled: true })
        {
            ApplySplitPaneWrap(listView);
        }
    }

    private void ApplySplitPaneWrap(ListView listView)
    {
        var wrap = listView.DataContext switch
        {
            LogPaneViewModel pane => pane.IsWordWrapEnabled,
            ServiceLogCardViewModel card => card.IsWordWrapEnabled,
            _ => ViewModel.IsDashboardWordWrapEnabled
        };

        ScrollViewer.SetHorizontalScrollMode(listView, wrap ? ScrollMode.Disabled : ScrollMode.Enabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(listView, wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);

        var scroll = LogTextWrap.FindDescendant<ScrollViewer>(listView);
        if (scroll is not null)
        {
            scroll.HorizontalScrollMode = wrap ? ScrollMode.Disabled : ScrollMode.Enabled;
            scroll.HorizontalScrollBarVisibility = wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        }

        var maxWidth = LogTextWrap.ComputeMaxWidth(listView);
        foreach (var item in listView.Items)
        {
            if (listView.ContainerFromItem(item) is ListViewItem container &&
                LogTextWrap.FindDescendant<RichTextBlock>(container) is { } richText)
            {
                richText.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
                richText.MaxWidth = wrap ? maxWidth : double.PositiveInfinity;
            }
        }
    }

    private void OnSplitPaneLogViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroll)
        {
            return;
        }

        // Find which pane this scroll viewer belongs to and update its follow state.
        foreach (var (index, viewer) in _splitPaneScrolls)
        {
            if (!ReferenceEquals(viewer, scroll) || index < 0 || index >= ViewModel.SplitPanes.Count)
            {
                continue;
            }

            ViewModel.SplitPanes[index].IsFollowing = scroll.VerticalOffset >= scroll.ScrollableHeight - 200;
            return;
        }
    }

    private void ScrollSplitPaneToEnd(ListView listView, int attempt = 0)
    {
        if (!listView.IsLoaded || listView.Items.Count == 0)
        {
            return;
        }

        if (LogTextWrap.FindDescendant<ScrollViewer>(listView) is not { } scroll)
        {
            return;
        }

        if (attempt == 0)
        {
            // One retry after layout: wrapping changes row heights, so the first pass lands short.
            DispatcherQueue.TryEnqueue(() => ScrollSplitPaneToEnd(listView, 1));
        }
        else if (scroll.ScrollableHeight > 0)
        {
            // ScrollIntoView stops at the row's top edge, so a wrapped row's last line would land
            // below the viewport; jump to the true bottom of the card instead.
            scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
            return;
        }

        var last = listView.Items[^1];

        // Scrolling to a row the panel has not realized yet throws "Element not found" inside XAML.
        if (listView.ContainerFromItem(last) is null)
        {
            return;
        }

        listView.ScrollIntoView(last);
    }

    /// <summary>Services view: hook a realized card's log list up to the card's follow state.</summary>
    private void OnServiceCardElementPrepared(
        object sender,
        Microsoft.UI.Xaml.Controls.ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not FrameworkElement root ||
            root.DataContext is not ServiceLogCardViewModel card)
        {
            return;
        }

        if (LogTextWrap.FindDescendantByName(root, "ServiceCardLogList") is not ListView listView)
        {
            return;
        }

        DetachServiceCardHooks(card);

        var hooks = new ServiceCardHooks
        {
            Card = card,
            List = listView,
            LinesChanged = (_, _) =>
            {
                QueueWrapPass(listView);

                if (card.IsFollowing)
                {
                    ScrollServiceCardToEnd(listView);
                }
            },
            WrapChanged = (_, e) =>
            {
                if (e.PropertyName == nameof(ServiceLogCardViewModel.IsWordWrapEnabled) && listView.IsLoaded)
                {
                    ApplyServiceCardWrap(listView);
                }
            },
            Loaded = (_, _) =>
            {
                ApplyServiceCardWrap(listView);
                ScrollServiceCardToEnd(listView);
            },
            SizeChanged = (_, _) =>
            {
                if (card.IsWordWrapEnabled)
                {
                    ApplyServiceCardWrap(listView);
                }
            }
        };

        card.Lines.CollectionChanged += hooks.LinesChanged;
        card.PropertyChanged += hooks.WrapChanged;
        listView.Loaded += hooks.Loaded;
        listView.SizeChanged += hooks.SizeChanged;

        if (LogTextWrap.FindDescendant<ScrollViewer>(listView) is { } scroll)
        {
            hooks.Scroll = scroll;
            scroll.ViewChanged += OnServiceCardViewChanged;
        }

        _serviceCardHooks[card] = hooks;

        if (listView.IsLoaded)
        {
            hooks.Loaded(listView, new RoutedEventArgs());
        }
    }

    /// <summary>Services view: drop the hooks when a card element is recycled.</summary>
    private void OnServiceCardElementClearing(
        object sender,
        Microsoft.UI.Xaml.Controls.ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is FrameworkElement { DataContext: ServiceLogCardViewModel card })
        {
            DetachServiceCardHooks(card);
        }
    }

    private void DetachServiceCardHooks(ServiceLogCardViewModel card)
    {
        if (!_serviceCardHooks.Remove(card, out var hooks))
        {
            return;
        }

        card.Lines.CollectionChanged -= hooks.LinesChanged;
        card.PropertyChanged -= hooks.WrapChanged;
        hooks.List.Loaded -= hooks.Loaded;
        hooks.List.SizeChanged -= hooks.SizeChanged;

        if (hooks.Scroll is not null)
        {
            hooks.Scroll.ViewChanged -= OnServiceCardViewChanged;
        }
    }

    private void OnServiceCardViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroll)
        {
            return;
        }

        foreach (var hooks in _serviceCardHooks.Values)
        {
            if (ReferenceEquals(hooks.Scroll, scroll))
            {
                hooks.Card.IsFollowing = scroll.VerticalOffset >= scroll.ScrollableHeight - 24;
                return;
            }
        }
    }

    private static void ScrollServiceCardToEnd(ListView listView)
    {
        if (!listView.IsLoaded || listView.Items.Count == 0)
        {
            return;
        }

        var last = listView.Items[^1];

        // Same guard as the split panes: an unrealized row cannot be scrolled to.
        if (listView.ContainerFromItem(last) is null)
        {
            return;
        }

        listView.ScrollIntoView(last);
    }

    /// <summary>Services-view cards share the split panes' wrap behaviour.</summary>
    private void ApplyServiceCardWrap(ListView listView) => ApplySplitPaneWrap(listView);

    private void ScrollServiceCardsToEnd()
    {
        foreach (var listView in FindVisualChildren<ListView>(this).Where(lv => lv.Name == "ServiceCardLogList"))
        {
            ScrollServiceCardToEnd(listView);
        }
    }

    private void OnToolbarAcceleratorInvoked(object sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        var accelerator = args.KeyboardAccelerator;
        if (accelerator is null)
        {
            return;
        }

        System.Windows.Input.ICommand? command = accelerator.Modifiers switch
        {
            VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift => ConfirmedRestartAll,
            VirtualKeyModifiers.Shift => ConfirmedStopAll,
            _ => ViewModel.StartAllCommand
        };

        if (command?.CanExecute(null) == true)
        {
            command.Execute(null);
            args.Handled = true;
        }
    }

    private void ScrollLogToEnd()
    {
        if (ViewModel.Lines.Count == 0)
        {
            return;
        }

        LogList.ScrollIntoView(ViewModel.Lines[^1]);
    }

    private void EnsureLogScroll()
    {
        if (_scrollHooked)
        {
            return;
        }

        _logScroll = FindDescendant<ScrollViewer>(LogList);
        if (_logScroll is null)
        {
            return;
        }

        _logScroll.ViewChanged += OnLogViewChanged;
        _scrollHooked = true;
    }

    private async Task ShowConfigProblemAsync()
    {
        var content = new ScrollViewer
        {
            MaxHeight = 380,
            Content = new TextBlock
            {
                Text = $"{ViewModel.ConfigPath}{Environment.NewLine}{Environment.NewLine}{ViewModel.ConfigIssueText}",
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                FontFamily = new FontFamily("Cascadia Mono,Consolas")
            }
        };

        var dialog = new ContentDialog
        {
            Title = "Configuration problem",
            Content = content,
            PrimaryButtonText = "Close",
            SecondaryButtonText = "Open folder",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Secondary)
        {
            ViewModel.OpenConfigCommand.Execute(null);
        }
    }

    private static T? FindDescendant<T>(DependencyObject parent)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);

            if (child is T match)
            {
                return match;
            }

            var nested = FindDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    /// <summary>Scrolls every realized Split card to its newest line.</summary>
    private void ScrollSplitPanesToEnd()
    {
        foreach (var listView in FindVisualChildren<ListView>(this).Where(lv => lv.Name == "SplitPaneLogList"))
        {
            ScrollSplitPaneToEnd(listView);
        }
    }

    /// <summary>Copies one Split card's visible lines, mirroring the Combined "Copy logs" action.</summary>
    private void OnCopyPaneLogsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LogPaneViewModel pane })
        {
            return;
        }

        var count = pane.Lines.Count;
        if (count == 0)
        {
            ViewModel.NotifyLogsCopied(0);
            return;
        }

        var package = new DataPackage();
        package.SetText(pane.BuildExportText());
        Clipboard.SetContent(package);

        ViewModel.NotifyLogsCopied(count);
    }

    /// <summary>Enumerates visual descendants of type T.</summary>
    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject depObj) where T : DependencyObject
    {
        if (depObj is null)
        {
            yield break;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(depObj); i++)
        {
            var child = VisualTreeHelper.GetChild(depObj, i);
            if (child is T typed)
            {
                yield return typed;
            }

            foreach (var descendant in FindVisualChildren<T>(child))
            {
                yield return descendant;
            }
        }
    }

    /// <summary>Per-pane subscriptions for a realized Split card.</summary>
    private sealed record PaneHooks(
        NotifyCollectionChangedEventHandler LinesChanged,
        PropertyChangedEventHandler Collapsed,
        PropertyChangedEventHandler WrapChanged);

    /// <summary>Wiring for one realized Services card: follow-scrolling and word wrap.</summary>
    private sealed class ServiceCardHooks
    {
        public required ServiceLogCardViewModel Card { get; init; }

        public required ListView List { get; init; }

        public required NotifyCollectionChangedEventHandler LinesChanged { get; init; }

        public required PropertyChangedEventHandler WrapChanged { get; init; }

        public required RoutedEventHandler Loaded { get; init; }

        public required SizeChangedEventHandler SizeChanged { get; init; }

        public ScrollViewer? Scroll { get; set; }
    }

    /// <summary>
    /// Wraps a view-model command so every entry point (button, flyout, F5 accelerator)
    /// asks for confirmation before touching processes the orchestrator does not own.
    /// </summary>
    private sealed class ConfirmedCommand : System.Windows.Input.ICommand
    {
        private readonly System.Windows.Input.ICommand _inner;
        private readonly Func<Task<bool>> _confirm;

        public ConfirmedCommand(System.Windows.Input.ICommand inner, Func<Task<bool>> confirm)
        {
            _inner = inner;
            _confirm = confirm;
            _inner.CanExecuteChanged += (_, args) => CanExecuteChanged?.Invoke(this, args);
        }

        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) => _inner.CanExecute(parameter);

        public async void Execute(object? parameter)
        {
            if (await _confirm())
            {
                _inner.Execute(parameter);
            }
        }
    }
}