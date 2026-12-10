namespace Nexus.Orchestrator.Core.Processes;

public sealed record ProcessStartResult(bool Success, string? Error, int? ProcessId)
{
    public static ProcessStartResult Ok(int processId) => new(true, null, processId);

    public static ProcessStartResult Fail(string error) => new(false, error, null);
}
