using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
    private bool _scrollQueued;

    public ConsolePaneView()
    {
        InitializeComponent();
        Loaded += (_, _) => ScrollToEnd();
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
}
