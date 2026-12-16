using Nexus.Orchestrator.Core.Logs;

namespace Nexus.Orchestrator.Core.Services;

/// <summary>
/// User preferences that survive restarts. Stored as JSON under
/// <c>%LOCALAPPDATA%\NexusOrchestrator\settings.json</c> (the app is unpackaged, so
/// <c>ApplicationData.Current</c> is not available).
/// </summary>
public sealed class OrchestratorSettings
{
    public const int DefaultWindowWidth = 1440;
    public const int DefaultWindowHeight = 900;

    public int Version { get; set; } = 1;

    /// <summary>Profile chosen in the toolbar, restored on launch.</summary>
    public string? LastProfile { get; set; }

    /// <summary>Services whose eye toggle is on (log visibility), by id.</summary>
    public List<string> VisibleServices { get; set; } = new();

    /// <summary>Stable service identity color slots: service id → 0..5.</summary>
    public Dictionary<string, int> ServiceColorSlots { get; set; } = new();

    /// <summary>
    /// When true, CPU percent is divided by the logical core count so 100 % means the whole
    /// machine. Default false matches <c>docker stats</c> (percent of one core, may exceed 100).
    /// </summary>
    public bool NormalizeCpu { get; set; }

    /// <summary>Per-service log ring buffer capacity; bounded memory is a hard requirement.</summary>
    public int LogBufferSize { get; set; } = LogStore.DefaultPerServiceCapacity;

    public int WindowWidth { get; set; } = DefaultWindowWidth;

    public int WindowHeight { get; set; } = DefaultWindowHeight;

    /// <summary>Dashboard log surface mode: "Combined", "Split", or "Services".</summary>
    public string DashboardLogMode { get; set; } = "Combined";

    /// <summary>Whether the dashboard log surface auto-scrolls to the latest line.</summary>
    public bool IsDashboardAutoScrollEnabled { get; set; } = true;

    /// <summary>Whether log lines wrap in the dashboard surface.</summary>
    public bool IsDashboardWordWrapEnabled { get; set; } = true;

    /// <summary>Whether timestamps are shown in the dashboard log surfaces.</summary>
    public bool ShowDashboardTimestamps { get; set; } = true;

    /// <summary>Whether timestamps are shown in the service detail log console.</summary>
    public bool ShowTimestamps { get; set; }

    /// <summary>
    /// Split-mode pane widths as a comma-separated list of doubles (fractions of available width).
    /// Example: "0.5,0.5" for two equal panes.
    /// </summary>
    public string? SplitPaneWidths { get; set; }

    /// <summary>Clamps values that a hand-edited file could have set out of range.</summary>
    public OrchestratorSettings Normalize()
    {
        Version = Math.Max(1, Version);
        LogBufferSize = Math.Clamp(LogBufferSize, 500, 50_000);
        WindowWidth = Math.Clamp(WindowWidth, 480, 8_000);
        WindowHeight = Math.Clamp(WindowHeight, 360, 8_000);
        VisibleServices ??= new List<string>();
        ServiceColorSlots ??= new Dictionary<string, int>();

        // "Single" was the old name of the per-service view; keep it loadable.
        if (string.Equals(DashboardLogMode, "Single", StringComparison.OrdinalIgnoreCase))
        {
            DashboardLogMode = "Services";
        }

        if (!string.Equals(DashboardLogMode, "Combined", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(DashboardLogMode, "Split", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(DashboardLogMode, "Services", StringComparison.OrdinalIgnoreCase))
        {
            DashboardLogMode = "Combined";
        }
        return this;
    }
}
