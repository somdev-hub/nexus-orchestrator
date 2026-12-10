namespace Nexus.Orchestrator.Core.Models;

/// <summary>
/// Automatic restart behaviour for a managed service.
/// </summary>
public sealed class RestartOptions
{
    public RestartPolicy Policy { get; set; } = RestartPolicy.OnFailure;

    /// <summary>Maximum automatic restarts inside the crash-loop window.</summary>
    public int MaxRestarts { get; set; } = 5;

    /// <summary>Backoff between successive restarts, in seconds.</summary>
    public List<int> BackoffSeconds { get; set; } = new() { 2, 5, 10, 30 };

    public TimeSpan BackoffFor(int attempt)
    {
        if (BackoffSeconds.Count == 0)
        {
            return TimeSpan.FromSeconds(2);
        }

        var index = Math.Clamp(attempt, 0, BackoffSeconds.Count - 1);
        return TimeSpan.FromSeconds(Math.Max(0, BackoffSeconds[index]));
    }
}
