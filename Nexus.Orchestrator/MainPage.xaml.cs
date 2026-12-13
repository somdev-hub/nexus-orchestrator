using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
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
    private ScrollViewer? _logScroll;
    private bool _followTail = true;
    private bool _scrollQueued;
    private bool _scrollHooked;

    public MainPage()
    {
        ViewModel = App.Services.GetRequiredService<MainViewModel>();

        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ViewModel.Lines.CollectionChanged += OnLinesChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        Nav.SelectedItem = DashboardNavItem;

        // Instantiate telemetry tab views (they need the ViewModel in their constructor).
        CommonTelemetryTab.Content = new CommonTelemetryView(ViewModel);
        ServiceTelemetryTab.Content = new ServiceTelemetryView(ViewModel);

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
    }

    public MainViewModel ViewModel { get; }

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
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;

        if (_logScroll is not null)
        {
            _logScroll.ViewChanged -= OnLogViewChanged;
            _logScroll = null;
            _scrollHooked = false;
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
    {        if (sender is FrameworkElement { DataContext: ServiceItemViewModel service })
        {
            ViewModel.OpenServiceDetail(service);
        }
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
        if (ViewModel.SelectedService is not { } service)
        {
            return;
        }

        if (service.IsAdoptedExternal &&
            !await ConfirmAdoptedProcessAsync(service, "Stop"))
        {
            return;
        }

        ViewModel.StopCommand.Execute(null);
    }

    private async void OnRestartServiceClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedService is not { } service)
        {
            return;
        }

        if (service.IsAdoptedExternal &&
            !await ConfirmAdoptedProcessAsync(service, "Restart"))
        {
            return;
        }

        ViewModel.RestartCommand.Execute(null);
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

    private async void OnStopAllClick(object sender, RoutedEventArgs e)
    {
        var adopted = ViewModel.Services.Where(service => service.IsAdoptedExternal && service.CanStop);

        if (!await ConfirmAdoptedServicesAsync(adopted, "Stop all"))
        {
            return;
        }

        ViewModel.StopAllCommand.Execute(null);
    }

    private async void OnRestartAllClick(object sender, RoutedEventArgs e)
    {
        var adopted = ViewModel.Services.Where(service => service.IsAdoptedExternal && service.CanStop);

        if (!await ConfirmAdoptedServicesAsync(adopted, "Restart all"))
        {
            return;
        }

        ViewModel.RestartAllCommand.Execute(null);
    }

    private async void OnStopSelectedClick(object sender, RoutedEventArgs e)
    {
        var adopted = ViewModel.SelectionOptions
            .Where(option => option.IsSelected && option.Service.IsAdoptedExternal && option.Service.CanStop)
            .Select(option => option.Service);

        if (!await ConfirmAdoptedServicesAsync(adopted, "Stop selected"))
        {
            return;
        }

        RunSelectionFlyout.Hide();
        ViewModel.StopSelectedCommand.Execute(null);
    }

    private async void OnRestartSelectedClick(object sender, RoutedEventArgs e)
    {
        var adopted = ViewModel.SelectionOptions
            .Where(option => option.IsSelected && option.Service.IsAdoptedExternal && option.Service.CanStop)
            .Select(option => option.Service);

        if (!await ConfirmAdoptedServicesAsync(adopted, "Restart selected"))
        {
            return;
        }

        RunSelectionFlyout.Hide();
        ViewModel.RestartSelectedCommand.Execute(null);
    }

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
        if (ViewModel.SelectedService is not { } service)
        {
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

            await FileIO.WriteTextAsync(file, ViewModel.BuildSelectedServiceLogExport());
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

        if (e.PropertyName != nameof(MainViewModel.IsServiceDetailOpen) ||
            !ViewModel.IsServiceDetailOpen)
        {
            return;
        }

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
}
