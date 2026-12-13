using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using System.Collections.Generic;
using System.Text;
using Windows.UI;
using Windows.UI.Text;

namespace Nexus.Orchestrator.Views;

/// <summary>
/// Parses ANSI escape sequences and converts them to RichTextBlock Inlines.
/// Supports SGR codes for foreground colors (30-37, 90-97, 38;5;, 38;2;), bold, italic, and reset.
/// Background colors and other attributes are ignored (not supported on Run in WinUI 3).
/// </summary>
public static class AnsiParser
{
    // Standard 16 colors (30-37, 90-97 for bright)
    private static readonly Color[] StandardColors =
    {
        Color.FromArgb(255,   0,   0,   0),  // 30 black
        Color.FromArgb(255, 194,  54,  33),  // 31 red
        Color.FromArgb(255,  37, 188,  36),  // 32 green
        Color.FromArgb(255, 173, 173,  37),  // 33 yellow
        Color.FromArgb(255,  73,  46, 225),  // 34 blue
        Color.FromArgb(255, 164,  76, 163),  // 35 magenta
        Color.FromArgb(255,  54, 175, 183),  // 36 cyan
        Color.FromArgb(255, 204, 204, 204),  // 37 white
        Color.FromArgb(255, 118, 118, 118),  // 90 bright black (gray)
        Color.FromArgb(255, 239,  41,  41),  // 91 bright red
        Color.FromArgb(255, 138, 226,  52),  // 92 bright green
        Color.FromArgb(255, 252, 233,  79),  // 93 bright yellow
        Color.FromArgb(255, 114, 159, 207),  // 94 bright blue
        Color.FromArgb(255, 211,  56, 211),  // 95 bright magenta
        Color.FromArgb(255,  79, 219, 228),  // 96 bright cyan
        Color.FromArgb(255, 245, 245, 245),  // 97 bright white
    };

    private static readonly Color DefaultForeground = ResolveDefaultFg();

    private static Color ResolveDefaultFg()
    {
        if (Application.Current?.Resources.TryGetValue("TextFillColorPrimaryBrush", out var value) == true &&
            value is SolidColorBrush brush)
        {
            return brush.Color;
        }
        return Color.FromArgb(255, 230, 230, 230);
    }

    /// <summary>
    /// Parses ANSI escape sequences in <paramref name="text"/> and returns a collection of Inlines
    /// suitable for a RichTextBlock. Non-ANSI text returns a single Run.
    /// </summary>
    public static IReadOnlyList<Inline> Parse(string text, Brush? defaultForeground = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new[] { new Run { Text = string.Empty, Foreground = defaultForeground } };
        }

        var inlines = new List<Inline>();
        var sb = new StringBuilder();
        int i = 0;

        // Current style state
        var fg = defaultForeground;
        var bold = false;
        var italic = false;

        void Flush()
        {
            if (sb.Length > 0)
            {
                var run = new Run { Text = sb.ToString() };
                if (fg is not null) run.Foreground = fg;
                if (bold) run.FontWeight = FontWeights.Bold;
                if (italic) run.FontStyle = Windows.UI.Text.FontStyle.Italic;
                inlines.Add(run);
                sb.Clear();
            }
        }

        while (i < text.Length)
        {
            char c = text[i];

            // Check for ESC [
            if (c == '\u001b' && i + 1 < text.Length && text[i + 1] == '[')
            {
                // Flush pending text before processing escape
                Flush();

                // Find the end of the CSI sequence (ends with a letter)
                int j = i + 2;
                while (j < text.Length)
                {
                    char end = text[j];
                    if ((end >= 'A' && end <= 'Z') || (end >= 'a' && end <= 'z'))
                    {
                        break;
                    }
                    j++;
                }

                if (j < text.Length)
                {
                    string seq = text.Substring(i + 2, j - i - 2); // parameters between [ and final char
                    char cmd = text[j];
                    if (cmd == 'm')
                    {
                        ApplySgr(seq, ref fg, ref bold, ref italic, defaultForeground);
                    }
                    // Ignore other CSI sequences (cursor movement, etc.)
                }

                i = j + 1;
                continue;
            }

            // Check for OSC (Operating System Command) - e.g., \e]0;title\a
            if (c == '\u001b' && i + 1 < text.Length && text[i + 1] == ']')
            {
                Flush();
                int j = i + 2;
                while (j < text.Length && text[j] != '\u0007' && text[j] != '\u001b')
                {
                    j++;
                }
                if (j < text.Length && text[j] == '\u0007')
                {
                    i = j + 1;
                }
                else if (j < text.Length && text[j] == '\u001b' && j + 1 < text.Length && text[j + 1] == '\\')
                {
                    i = j + 2;
                }
                else
                {
                    i = j;
                }
                continue;
            }

            sb.Append(c);
            i++;
        }

        Flush();

        // If no ANSI was found, return single run for performance
        if (inlines.Count == 1 && !text.Contains('\u001b'))
        {
            return inlines;
        }

        return inlines;
    }

    private static void ApplySgr(
        string parameters,
        ref Brush? fg,
        ref bool bold,
        ref bool italic,
        Brush? defaultFg)
    {
        if (string.IsNullOrEmpty(parameters))
        {
            // Reset
            fg = defaultFg;
            bold = false;
            italic = false;
            return;
        }

        var parts = parameters.Split(';');
        int idx = 0;

        while (idx < parts.Length)
        {
            if (!int.TryParse(parts[idx], out int code))
            {
                idx++;
                continue;
            }

            switch (code)
            {
                case 0: // Reset
                    fg = defaultFg;
                    bold = false;
                    italic = false;
                    break;

                case 1: bold = true; break;
                case 3: italic = true; break;
                case 22: bold = false; break;
                case 23: italic = false; break;

                // Foreground 30-37, 39 (default), 90-97 (bright)
                case >= 30 and <= 37:
                    fg = new SolidColorBrush(StandardColors[code - 30]);
                    break;
                case 39:
                    fg = defaultFg;
                    break;
                case >= 90 and <= 97:
                    fg = new SolidColorBrush(StandardColors[code - 90 + 8]);
                    break;

                // Extended foreground: 38;5; (256-color) or 38;2; (RGB)
                case 38:
                    idx = ParseExtendedColor(parts, idx + 1, ref fg);
                    break;
            }

            idx++;
        }
    }

    private static int ParseExtendedColor(string[] parts, int startIdx, ref Brush? fg)
    {
        if (startIdx >= parts.Length) return startIdx - 1;

        if (!int.TryParse(parts[startIdx], out int type)) return startIdx;

        if (type == 5 && startIdx + 1 < parts.Length) // 256-color
        {
            if (int.TryParse(parts[startIdx + 1], out int colorIndex))
            {
                fg = new SolidColorBrush(ColorFrom256(colorIndex));
            }
            return startIdx + 1;
        }
        else if (type == 2 && startIdx + 3 < parts.Length) // 24-bit RGB
        {
            if (int.TryParse(parts[startIdx + 1], out int r) &&
                int.TryParse(parts[startIdx + 2], out int g) &&
                int.TryParse(parts[startIdx + 3], out int b))
            {
                r = Math.Clamp(r, 0, 255);
                g = Math.Clamp(g, 0, 255);
                b = Math.Clamp(b, 0, 255);
                fg = new SolidColorBrush(Color.FromArgb(255, (byte)r, (byte)g, (byte)b));
            }
            return startIdx + 3;
        }

        return startIdx;
    }

    private static Color ColorFrom256(int index)
    {
        // Standard 16 colors
        if (index < 16)
        {
            return StandardColors[index];
        }

        // 216-color cube (6x6x6)
        if (index < 232)
        {
            index -= 16;
            int r = (index / 36) * 51;
            int g = ((index % 36) / 6) * 51;
            int b = (index % 6) * 51;
            return Color.FromArgb(255, (byte)r, (byte)g, (byte)b);
        }

        // Grayscale ramp
        int gray = (index - 232) * 10 + 8;
        gray = Math.Clamp(gray, 0, 255);
        return Color.FromArgb(255, (byte)gray, (byte)gray, (byte)gray);
    }
}

/// <summary>
/// Attached property that binds a plain text string (with ANSI codes) to a RichTextBlock's Inlines.
/// Usage: <RichTextBlock views:AnsiTextBehavior.Text="{x:Bind Line.Text}" />
/// </summary>
public static class AnsiTextBehavior
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text",
        typeof(string),
        typeof(AnsiTextBehavior),
        new PropertyMetadata(null, OnTextChanged));

    public static readonly DependencyProperty DefaultForegroundProperty = DependencyProperty.RegisterAttached(
        "DefaultForeground",
        typeof(Brush),
        typeof(AnsiTextBehavior),
        new PropertyMetadata(null, OnTextChanged));

    /// <summary>Optional Jaeger URL; when set, a small link is appended to the line.</summary>
    public static readonly DependencyProperty TraceUrlProperty = DependencyProperty.RegisterAttached(
        "TraceUrl",
        typeof(string),
        typeof(AnsiTextBehavior),
        new PropertyMetadata(null, OnTraceUrlChanged));

    public static string GetText(DependencyObject obj) => (string?)obj.GetValue(TextProperty) ?? string.Empty;

    public static void SetText(DependencyObject obj, string value) => obj.SetValue(TextProperty, value);

    public static Brush? GetDefaultForeground(DependencyObject obj) => (Brush?)obj.GetValue(DefaultForegroundProperty);

    public static void SetDefaultForeground(DependencyObject obj, Brush? value) => obj.SetValue(DefaultForegroundProperty, value);

    public static string GetTraceUrl(DependencyObject obj) => (string?)obj.GetValue(TraceUrlProperty) ?? string.Empty;

    public static void SetTraceUrl(DependencyObject obj, string value) => obj.SetValue(TraceUrlProperty, value);

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => Rebuild(d);

    private static void OnTraceUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => Rebuild(d);

    private static void Rebuild(DependencyObject d)
    {
        if (d is not RichTextBlock rtb)
        {
            return;
        }

        string text = GetText(d);
        Brush? defaultFg = GetDefaultForeground(d);
        string traceUrl = GetTraceUrl(d);

        rtb.Blocks.Clear();
        var paragraph = new Paragraph();

        foreach (var inline in AnsiParser.Parse(text, defaultFg))
        {
            paragraph.Inlines.Add(inline);
        }

        if (Uri.TryCreate(traceUrl, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var link = new Hyperlink
            {
                NavigateUri = uri
            };
            link.Inlines.Add(new Run { Text = "  ↗" });
            paragraph.Inlines.Add(link);
        }

        rtb.Blocks.Add(paragraph);
    }
}
