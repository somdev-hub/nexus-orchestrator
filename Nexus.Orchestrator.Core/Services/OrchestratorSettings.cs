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

    /// <summary>Clamps values that a hand-edited file could have set out of range.</summary>
    public OrchestratorSettings Normalize()
    {
        Version = Math.Max(1, Version);
        LogBufferSize = Math.Clamp(LogBufferSize, 500, 50_000);
        WindowWidth = Math.Clamp(WindowWidth, 480, 8_000);
        WindowHeight = Math.Clamp(WindowHeight, 360, 8_000);
        VisibleServices ??= new List<string>();
        ServiceColorSlots ??= new Dictionary<string, int>();
        return this;
    }
}
