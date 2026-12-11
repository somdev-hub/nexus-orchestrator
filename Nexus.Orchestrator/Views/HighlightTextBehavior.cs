using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Nexus.Orchestrator.Views;

/// <summary>
/// Attached behaviour that highlights every case-insensitive occurrence of
/// <see cref="HighlightTextProperty"/> inside a <see cref="TextBlock"/>. Used by the log
/// filter so the searched word stands out after filtering.
/// </summary>
public static class HighlightTextBehavior
{
    public static readonly DependencyProperty HighlightTextProperty = DependencyProperty.RegisterAttached(
        "HighlightText",
        typeof(string),
        typeof(HighlightTextBehavior),
        new PropertyMetadata(string.Empty, OnHighlightTextChanged));

    private static readonly DependencyProperty IsHookedProperty = DependencyProperty.RegisterAttached(
        "IsHooked",
        typeof(bool),
        typeof(HighlightTextBehavior),
        new PropertyMetadata(false));

    private static readonly Brush MatchBrush = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xD5, 0x4F));

    public static string GetHighlightText(DependencyObject target) =>
        (string)target.GetValue(HighlightTextProperty);

    public static void SetHighlightText(DependencyObject target, string value) =>
        target.SetValue(HighlightTextProperty, value);

    private static void OnHighlightTextChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not TextBlock block)
        {
            return;
        }

        // Text usually arrives through x:Bind after the attached property, so watch it too.
        if (!(bool)block.GetValue(IsHookedProperty))
        {
            block.SetValue(IsHookedProperty, true);
            block.RegisterPropertyChangedCallback(TextBlock.TextProperty, OnTextChanged);
        }

        Apply(block);
    }

    private static void OnTextChanged(DependencyObject sender, DependencyProperty dependencyProperty)
    {
        if (sender is TextBlock block)
        {
            Apply(block);
        }
    }

    private static void Apply(TextBlock block)
    {
        block.TextHighlighters.Clear();

        var needle = GetHighlightText(block);
        var text = block.Text;

        if (string.IsNullOrEmpty(needle) || string.IsNullOrEmpty(text))
        {
            return;
        }

        var highlighter = new TextHighlighter { Background = MatchBrush };
        var index = 0;

        while (index < text.Length)
        {
            var found = text.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                break;
            }

            highlighter.Ranges.Add(new TextRange { StartIndex = found, Length = needle.Length });
            index = found + needle.Length;
        }

        if (highlighter.Ranges.Count > 0)
        {
            block.TextHighlighters.Add(highlighter);
        }
    }
}
