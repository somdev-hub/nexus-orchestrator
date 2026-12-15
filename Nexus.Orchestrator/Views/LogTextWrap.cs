using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Nexus.Orchestrator.Views;

/// <summary>
/// Word-wrap plumbing shared by the dashboard console tiles and the Services log view.
/// A finite <see cref="FrameworkElement.MaxWidth"/> is required: a ListView measures its
/// items against an infinite width, so <see cref="TextBlock.TextWrapping"/> alone has no effect.
/// </summary>
internal static class LogTextWrap
{
    private const double MinimumTextWidth = 160;
    private const double HorizontalChrome = 48;

    public static void Apply(ListView list, bool wrap, ref ScrollViewer? cachedScroll)
    {
        // Stop offering horizontal scrolling, otherwise items keep measuring at infinity.
        ScrollViewer.SetHorizontalScrollMode(list, wrap ? ScrollMode.Disabled : ScrollMode.Enabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(
            list,
            wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);

        cachedScroll ??= FindDescendant<ScrollViewer>(list);
        if (cachedScroll is not null)
        {
            cachedScroll.HorizontalScrollMode = wrap ? ScrollMode.Disabled : ScrollMode.Enabled;
            cachedScroll.HorizontalScrollBarVisibility = wrap
                ? ScrollBarVisibility.Disabled
                : ScrollBarVisibility.Auto;
        }

        var maxWidth = ComputeMaxWidth(list);

        // Realized items already have a TextBlock; later ones pick the state up in Loaded.
        foreach (var item in list.Items)
        {
            if (list.ContainerFromItem(item) is ListViewItem container &&
                FindDescendant<TextBlock>(container) is { } text)
            {
                ApplyToText(text, wrap, maxWidth);
            }
        }
    }

    public static void ApplyToText(TextBlock text, bool wrap, ListView list) =>
        ApplyToText(text, wrap, ComputeMaxWidth(list));

    private static void ApplyToText(TextBlock text, bool wrap, double maxWidth)
    {
        text.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        text.MaxWidth = wrap ? maxWidth : double.PositiveInfinity;
    }

    public static double ComputeMaxWidth(ListView list) =>
        Math.Max(MinimumTextWidth, list.ActualWidth - HorizontalChrome);

    public static T? FindDescendant<T>(DependencyObject parent)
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

    public static FrameworkElement? FindDescendantByName(DependencyObject parent, string name)
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);

            if (child is FrameworkElement fe && string.Equals(fe.Name, name, StringComparison.Ordinal))
            {
                return fe;
            }

            var nested = FindDescendantByName(child, name);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
