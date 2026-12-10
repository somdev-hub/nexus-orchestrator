namespace Nexus.Orchestrator.Core.Processes;

public enum LogStream
{
    StandardOutput,
    StandardError
}

public sealed class ProcessOutputEventArgs : EventArgs
{
    public ProcessOutputEventArgs(string serviceId, LogStream stream, string text, DateTimeOffset timestamp)
    {
        ServiceId = serviceId;
        Stream = stream;
        Text = text;
        Timestamp = timestamp;
    }

    public string ServiceId { get; }

    public LogStream Stream { get; }

    public string Text { get; }

    public DateTimeOffset Timestamp { get; }
}
