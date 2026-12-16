using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Processes;
using Nexus.Orchestrator.Core.Telemetry.Tracing;
using Nexus.Orchestrator.Mvvm;
using Windows.UI;

namespace Nexus.Orchestrator.ViewModels;

/// <summary>
/// One visible log entry. Parsed severity drives the colour, and stack-trace / pretty-JSON
/// continuations stay collapsed until the user asks for them.
/// </summary>
public sealed class LogLineViewModel : ObservableObject
{
    private static readonly Brush ErrorBrush = ResolveBrush(
        "SystemFillColorCriticalBrush",
        Color.FromArgb(255, 255, 138, 128));

    private static readonly Brush WarningBrush = ResolveBrush(
        "SystemFillColorCautionBrush",
        Color.FromArgb(255, 255, 213, 79));

    private static readonly Brush DefaultBrush = ResolveBrush(
        "TextFillColorPrimaryBrush",
        Color.FromArgb(255, 230, 230, 230));

    private readonly bool _standardErrorIsError;
    private readonly string[] _continuation;
    private bool _isExpanded;
    private bool _showTimestampColumn;

    public LogLineViewModel(
        LogLine line,
        bool showService,
        bool treatStandardErrorAsError = true,
        string? highlight = null,
        string? traceUiUrl = null,
        bool showTimestamps = false,
        int colorSlot = 0,
        bool showTimestampColumn = true)
    {
        ColorSlot = colorSlot;
        _showTimestampColumn = showTimestampColumn;
        Timestamp = line.Timestamp.ToLocalTime();
        ServiceId = line.ServiceId;
        Text = showTimestamps
            ? showService
                ? $"{Timestamp:HH:mm:ss.fff} [{line.ServiceId}] {line.Text}"
                : $"{Timestamp:HH:mm:ss.fff} {line.Text}"
            : showService
                ? $"[{line.ServiceId}] {line.Text}"
                : line.Text;
        Highlight = highlight ?? string.Empty;

        IsStandardError = line.Stream == LogStream.StandardError;
        _standardErrorIsError = treatStandardErrorAsError;

        TraceId = line.TraceId ?? TraceTokenSplitter.ExtractTraceId(line.Text);
        TraceUrl = TraceTokenSplitter.BuildTraceUrl(traceUiUrl, TraceId) ?? string.Empty;

        var severity = line.EffectiveSeverity;
        IsError = severity >= LogSeverity.Error;

        // docker compose writes normal progress to stderr, so only colour stderr as a warning
        // when the line carries a real warning or the service is not a container.
        IsWarning = !IsError &&
                    severity == LogSeverity.Warning &&
                    (!IsStandardError || _standardErrorIsError || line.Severity == LogSeverity.Warning);

        _continuation = line.Continuation is { Count: > 0 } continuation
            ? continuation.Select(AnsiStripper.Strip).ToArray()
            : Array.Empty<string>();
    }

    public DateTimeOffset Timestamp { get; }

    public string TimestampText => Timestamp.ToString("HH:mm:ss");

    /// <summary>
    /// Whether the dashboard templates show their dedicated timestamp column for this line.
    /// The detail and compact-console templates embed the timestamp in <see cref="Text"/>
    /// instead, controlled by their own toggle.
    /// </summary>
    public bool ShowTimestampColumn
    {
        get => _showTimestampColumn;
        set
        {
            if (SetProperty(ref _showTimestampColumn, value))
            {
                OnPropertyChanged(nameof(TimestampVisibility));
            }
        }
    }

    public Visibility TimestampVisibility =>
        _showTimestampColumn ? Visibility.Visible : Visibility.Collapsed;

    public string ServiceId { get; }

    /// <summary>Stable identity palette slot for the service tag.</summary>
    public int ColorSlot { get; }

    public string Text { get; }

    /// <summary>Active log filter, highlighted inside <see cref="Text"/>.</summary>
    public string Highlight { get; }

    /// <summary>Trace id found in the line, or <c>null</c>.</summary>
    public string? TraceId { get; }

    /// <summary>Absolute Jaeger URL for <see cref="TraceId"/>; empty when links are disabled.</summary>
    public string TraceUrl { get; }

    public bool HasTrace => TraceUrl.Length > 0;

    public bool IsError { get; }

    public bool IsWarning { get; }

    public bool IsStandardError { get; }

    public bool HasContinuation => _continuation.Length > 0;

    /// <summary>"Show 12 lines" / "Hide 12 lines", also used as the button's accessible name.</summary>
    public string ContinuationLabel
    {
        get
        {
            if (_continuation.Length == 0)
            {
                return string.Empty;
            }

            var noun = _continuation.Length == 1 ? "line" : "lines";
            return _isExpanded
                ? $"Hide {_continuation.Length} {noun}"
                : $"Show {_continuation.Length} {noun}";
        }
    }

    public string ContinuationText => string.Join(Environment.NewLine, _continuation);

    public Visibility ContinuationButtonVisibility =>
        HasContinuation ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ContinuationVisibility =>
        HasContinuation && _isExpanded ? Visibility.Visible : Visibility.Collapsed;

    public Brush Foreground =>
        IsError ? ErrorBrush
        : IsWarning ? WarningBrush
        : DefaultBrush;

    public void ToggleContinuation()
    {
        if (!HasContinuation)
        {
            return;
        }

        _isExpanded = !_isExpanded;
        OnPropertyChanged(nameof(ContinuationLabel), nameof(ContinuationVisibility));
    }

    /// <summary>The entry as plain text, with the (always visible in an export) continuation.</summary>
    public string ToExportText()
    {
        if (_continuation.Length == 0)
        {
            return Text;
        }

        var builder = new StringBuilder(Text);
        foreach (var line in _continuation)
        {
            builder.AppendLine().Append("    ").Append(line);
        }

        return builder.ToString();
    }

    private static Brush ResolveBrush(string resourceKey, Color fallback)
    {
        if (Application.Current?.Resources.TryGetValue(resourceKey, out var value) == true &&
            value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }
}
