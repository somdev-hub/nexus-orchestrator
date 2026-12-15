using Microsoft.UI.Xaml.Media;
using Nexus.Orchestrator.Core.Logs;
using Windows.UI;

namespace Nexus.Orchestrator.Charts;

/// <summary>
/// Log-level colours for the Services view: the histogram bars and the legend beside it must
/// come from one source, otherwise the two drift apart. Grafana's debug/info/warn/error hues,
/// which stay legible on both light and dark backgrounds.
/// </summary>
public static class LogLevelPalette
{
    public static readonly SolidColorBrush DebugBrush = new(Color.FromArgb(255, 86, 148, 242));
    public static readonly SolidColorBrush InformationBrush = new(Color.FromArgb(255, 115, 191, 105));
    public static readonly SolidColorBrush WarningBrush = new(Color.FromArgb(255, 242, 204, 12));
    public static readonly SolidColorBrush ErrorBrush = new(Color.FromArgb(255, 242, 73, 92));

    public static SolidColorBrush BrushFor(LogLevelSeries series) => series switch
    {
        LogLevelSeries.Debug => DebugBrush,
        LogLevelSeries.Information => InformationBrush,
        LogLevelSeries.Warning => WarningBrush,
        _ => ErrorBrush
    };

    public static string NameFor(LogLevelSeries series) => series switch
    {
        LogLevelSeries.Debug => "debug",
        LogLevelSeries.Information => "info",
        LogLevelSeries.Warning => "warn",
        _ => "error"
    };
}
