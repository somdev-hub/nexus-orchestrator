namespace Nexus.Orchestrator.Core.Telemetry;

/// <summary>
/// One PID's processor time and the wall-clock time it was observed at. Used to compute per-PID
/// CPU deltas for a process tree.
/// </summary>
public readonly record struct ProcessCpuSample(TimeSpan TotalProcessorTime, DateTimeOffset At);