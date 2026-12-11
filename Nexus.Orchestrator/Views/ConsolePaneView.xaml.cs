using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Nexus.Orchestrator.ViewModels;

namespace Nexus.Orchestrator.Views;

/// <summary>
/// Compact, auto-tailing console used by the dashboard's split view. Each pane follows its
/// own service output; opening it switches to the full log in the Services tab.
/// </summary>
public sealed partial class ConsolePaneView : UserControl
{
    public static readonly DependencyProperty PaneProperty = DependencyProperty.Register(
        nameof(Pane),
        typeof(ConsolePaneViewModel),
        typeof(ConsolePaneView),
        new PropertyMetadata(null, OnPaneChanged));

    private ConsolePaneViewModel? _pane;
    private ScrollViewer? _paneScroll;
    private bool _scrollQueued;

    public ConsolePaneView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ApplyWrapState();
            ScrollToEnd();
        };

        // Catch every path that flips the toggle, including UI Automation.
        WrapToggle.RegisterPropertyChangedCallback(ToggleButton.IsCheckedProperty, OnWrapChanged);

        PaneLogList.ContainerContentChanging += OnLogContainerContentChanging;
        PaneLogList.SizeChanged += (_, _) =>
        {
            if (WrapToggle.IsChecked == true)
            {
                ApplyWrapState();
            }
        };
    }

    public ConsolePaneViewModel? Pane
    {
        get => (ConsolePaneViewModel?)GetValue(PaneProperty);
        set => SetValue(PaneProperty, value);
    }

    private static void OnPaneChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (ConsolePaneView)sender;

        if (view._pane is not null)
        {
            view._pane.Lines.CollectionChanged -= view.OnLinesChanged;
        }

        view._pane = args.NewValue as ConsolePaneViewModel;

        if (view._pane is not null)
        {
            view._pane.Lines.CollectionChanged += view.OnLinesChanged;
        }

        view.Bindings.Update();
        view.ScrollToEnd();
    }

    private void OnLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_scrollQueued)
        {
            return;
        }

        _scrollQueued = true;
        DispatcherQueue.TryEnqueue(
            () =>
            {
                _scrollQueued = false;
                ScrollToEnd();
            });
    }

    private void ScrollToEnd()
    {
        if (_pane is null || _pane.Lines.Count == 0)
        {
            return;
        }

        PaneLogList.ScrollIntoView(_pane.Lines[^1]);
    }

    private void OnWrapChanged(DependencyObject sender, DependencyProperty dependencyProperty) =>
        ApplyWrapState();

    private void ApplyWrapState()
    {
        var wrap = WrapToggle.IsChecked == true;

        // Wait for layout so the toggle's own visuals and the item containers have settled.
        DispatcherQueue.TryEnqueue(
            () =>
            {
                // Stop offering horizontal scrolling, otherwise items keep measuring at infinity.
                ScrollViewer.SetHorizontalScrollMode(PaneLogList, wrap ? ScrollMode.Disabled : ScrollMode.Enabled);
                ScrollViewer.SetHorizontalScrollBarVisibility(
                    PaneLogList,
                    wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);

                _paneScroll ??= LogTextWrap.FindDescendant<ScrollViewer>(PaneLogList);
                if (_paneScroll is not null)
                {
                    _paneScroll.HorizontalScrollMode = wrap ? ScrollMode.Disabled : ScrollMode.Enabled;
                    _paneScroll.HorizontalScrollBarVisibility = wrap
                        ? ScrollBarVisibility.Disabled
                        : ScrollBarVisibility.Auto;
                }

                // For RichTextBlock, set TextWrapping on the block itself.
                foreach (var item in PaneLogList.Items)
                {
                    if (PaneLogList.ContainerFromItem(item) is ListViewItem container)
                    {
                        if (LogTextWrap.FindDescendant<RichTextBlock>(container) is { } rtb)
                        {
                            rtb.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
                            rtb.MaxWidth = wrap
                                ? LogTextWrap.ComputeMaxWidth(PaneLogList)
                                : double.PositiveInfinity;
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
            var wrap = WrapToggle.IsChecked == true;
            rtb.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
            rtb.MaxWidth = wrap
                ? LogTextWrap.ComputeMaxWidth(PaneLogList)
                : double.PositiveInfinity;
        }
    }
}
