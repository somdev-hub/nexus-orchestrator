using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Nexus.Orchestrator.ViewModels;

namespace Nexus.Orchestrator;

public sealed partial class MainPage : Page
{
    private ScrollViewer? _logScroll;
    private bool _followTail = true;
    private bool _scrollQueued;
    private bool _scrollHooked;

    public MainPage()
    {
        ViewModel = new MainViewModel(DispatcherQueue);

        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ViewModel.Lines.CollectionChanged += OnLinesChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        Nav.SelectedItem = DashboardNavItem;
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
        if (args.SelectedItemContainer?.Tag is string tag)
        {
            ViewModel.SelectSection(
                string.Equals(tag, "services", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
        }
    }

    private void OnServiceCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ServiceItemViewModel service })
        {
            ViewModel.OpenServiceDetail(service);
        }
    }

    private void OnBackToServicesClick(object sender, RoutedEventArgs e) => ViewModel.CloseServiceDetail();

    private void OnFlyoutActionClick(object sender, RoutedEventArgs e) => RunSelectionFlyout.Hide();

    private void OnSelectAllClick(object sender, RoutedEventArgs e) => ViewModel.SelectAllServices(true);

    private void OnSelectNoneClick(object sender, RoutedEventArgs e) => ViewModel.SelectAllServices(false);

    private void OnLogListLoaded(object sender, RoutedEventArgs e)
    {
        EnsureLogScroll();
        ScrollLogToEnd();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsDashboardVisible)
            or nameof(MainViewModel.IsServicesVisible))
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
                EnsureLogScroll();
                ScrollLogToEnd();
            });
    }

    private void SyncNavigation()
    {
        var target = ViewModel.IsServicesVisible ? ServicesNavItem : DashboardNavItem;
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
