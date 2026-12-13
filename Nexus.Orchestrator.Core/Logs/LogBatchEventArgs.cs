namespace Nexus.Orchestrator.Core.Logs;

public sealed class LogBatchEventArgs : EventArgs
{
    public LogBatchEventArgs(string serviceId, IReadOnlyList<LogLine> lines)
    {
        ServiceId = serviceId;
        Lines = lines;
    }

    public string ServiceId { get; }

    public IReadOnlyList<LogLine> Lines { get; }
}
