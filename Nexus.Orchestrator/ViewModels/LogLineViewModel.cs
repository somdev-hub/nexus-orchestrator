using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Processes;
using Windows.UI;

namespace Nexus.Orchestrator.ViewModels;

public sealed class LogLineViewModel
{
    private static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromArgb(255, 255, 138, 128));
    private static readonly Brush WarningBrush = new SolidColorBrush(Color.FromArgb(255, 255, 213, 79));
    private static readonly Brush DefaultBrush = ResolveDefaultBrush();

    private readonly bool _standardErrorIsError;

    public LogLineViewModel(
        LogLine line,
        bool showService,
        bool treatStandardErrorAsError = true,
        string? highlight = null)
    {
        Timestamp = line.Timestamp.ToLocalTime();
        ServiceId = line.ServiceId;
        Text = showService
            ? $"{Timestamp:HH:mm:ss.fff} [{line.ServiceId}] {line.Text}"
            : $"{Timestamp:HH:mm:ss.fff} {line.Text}";
        Highlight = highlight ?? string.Empty;

        IsStandardError = line.Stream == LogStream.StandardError;
        _standardErrorIsError = treatStandardErrorAsError;

        // docker compose writes its normal progress to stderr, so only colour it red when
        // a line actually looks like a failure.
        IsError = HasErrorText(line.Text) || (_standardErrorIsError && IsStandardError);
    }

    public DateTimeOffset Timestamp { get; }

    public string ServiceId { get; }

    public string Text { get; }

    /// <summary>Active log filter, highlighted inside <see cref="Text"/>.</summary>
    public string Highlight { get; }

    public bool IsError { get; }

    public bool IsStandardError { get; }

    public Brush Foreground =>
        IsError ? ErrorBrush
        : IsStandardError && _standardErrorIsError ? WarningBrush
        : DefaultBrush;

    private static bool HasErrorText(string text) =>
        text.Contains("ERROR", StringComparison.Ordinal) ||
        text.Contains("Exception", StringComparison.Ordinal) ||
        text.Contains("Error response", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("failed", StringComparison.OrdinalIgnoreCase);

    private static Brush ResolveDefaultBrush()
    {
        if (Application.Current?.Resources.TryGetValue("TextFillColorPrimaryBrush", out var value) == true &&
            value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Color.FromArgb(255, 230, 230, 230));
    }
}
