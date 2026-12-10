namespace Nexus.Orchestrator.Core.Orchestration;

public sealed class EngineErrorEventArgs : EventArgs
{
    public EngineErrorEventArgs(string? serviceId, string message)
    {
        ServiceId = serviceId;
        Message = message;
    }

    public string? ServiceId { get; }

    public string Message { get; }
}
