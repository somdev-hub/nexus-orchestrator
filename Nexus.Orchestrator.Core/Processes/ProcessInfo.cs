using System.Diagnostics;

namespace Nexus.Orchestrator.Core.Processes;

/// <summary>
/// Best-effort description of a PID, used before the app stops an adopted external process.
/// Never throws: a process that exits between detection and description must not break the UI.
/// </summary>
public static class ProcessInfo
{
    public static string GetDisplayName(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return string.IsNullOrWhiteSpace(process.ProcessName)
                ? "unknown process"
                : process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "process no longer available";
        }
    }
}