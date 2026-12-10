using System.Diagnostics;
using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Processes;

internal sealed class ManagedProcess : IDisposable
{
    private bool _disposed;

    public ManagedProcess(
        string serviceId,
        ServiceDefinition definition,
        Process process,
        JobObject? job)
    {
        ServiceId = serviceId;
        Definition = definition;
        Process = process;
        Job = job;
        StartedAt = DateTimeOffset.UtcNow;
    }

    public string ServiceId { get; }

    public ServiceDefinition Definition { get; }

    public Process Process { get; }

    public JobObject? Job { get; }

    public DateTimeOffset StartedAt { get; }

    public bool StopRequested { get; set; }

    public CancellationTokenSource StopCts { get; } = new();

    public List<Task> OutputTasks { get; } = new();

    public Task ExitTask { get; set; } = Task.CompletedTask;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            StopCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        StopCts.Dispose();
        Job?.Dispose();

        try
        {
            Process.Dispose();
        }
        catch (InvalidOperationException)
        {
            // Already disposed.
        }
    }
}
