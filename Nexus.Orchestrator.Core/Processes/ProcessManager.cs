using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Processes;

/// <summary>
/// Starts, stops and restarts managed services. Log lines are raised as events;
/// the caller is responsible for buffering them (see LogHub in the next phase).
/// </summary>
public sealed class ProcessManager : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ManagedProcess> _processes =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly object _sync = new();
    private bool _disposed;

    public event EventHandler<ProcessOutputEventArgs>? OutputReceived;

    public event EventHandler<ProcessExitedEventArgs>? ProcessExited;

    public bool IsRunning(string serviceId)
    {
        if (!_processes.TryGetValue(serviceId, out var managed))
        {
            return false;
        }

        try
        {
            return !managed.Process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public int? GetProcessId(string serviceId)
    {
        if (!_processes.TryGetValue(serviceId, out var managed))
        {
            return null;
        }

        try
        {
            return managed.Process.HasExited ? null : managed.Process.Id;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Number of live processes in the job, including children. Useful for diagnostics
    /// because `mvn spring-boot:run` and `npm run dev` both fork.
    /// </summary>
    public int? GetProcessTreeCount(string serviceId)
    {
        if (!_processes.TryGetValue(serviceId, out var managed) || managed.Job is null)
        {
            return null;
        }

        try
        {
            return managed.Job.GetActiveProcessCount();
        }
        catch (Win32Exception)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    public IReadOnlyList<string> GetRunningServiceIds() =>
        _processes.Where(pair => IsRunning(pair.Key)).Select(pair => pair.Key).ToList();

    public ProcessStartResult Start(ServiceDefinition service)
    {
        ArgumentNullException.ThrowIfNull(service);

        if (_disposed)
        {
            return ProcessStartResult.Fail("Process manager is disposed.");
        }

        if (!service.IsRunnable)
        {
            return ProcessStartResult.Fail($"Service '{service.Id}' is not runnable (kind={service.Kind}).");
        }

        if (string.IsNullOrWhiteSpace(service.Command))
        {
            return ProcessStartResult.Fail($"Service '{service.Id}' has no command.");
        }

        lock (_sync)
        {
            if (_processes.TryGetValue(service.Id, out var existing))
            {
                if (IsRunning(service.Id))
                {
                    var pid = GetProcessId(service.Id);
                    return ProcessStartResult.Fail(
                        pid is null
                            ? $"Service '{service.Id}' is already running."
                            : $"Service '{service.Id}' is already running (PID {pid}).");
                }

                // A previous instance exited but its monitor has not removed it yet.
                _processes.TryRemove(service.Id, out _);
                existing.Dispose();
            }
        }

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in service.EffectiveEnvironment)
        {
            environment[pair.Key] = pair.Value;
        }

        // ConfigLoader already merges Env into EffectiveEnvironment, but merging again
        // keeps ProcessManager usable with directly constructed definitions (and in tests).
        foreach (var pair in service.Env)
        {
            environment[pair.Key] = pair.Value;
        }

        var searchPath = environment.TryGetValue("PATH", out var path) ? path : null;
        var comspec = environment.TryGetValue("ComSpec", out var shell) ? shell : null;

        var resolution = CommandResolver.Resolve(
            service.Command,
            service.Args,
            searchPath,
            comspec: comspec,
            workingDirectory: service.ResolvedWorkingDirectory);

        if (!resolution.Succeeded)
        {
            return ProcessStartResult.Fail(resolution.Error ?? "Could not resolve command.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = resolution.FileName,
            Arguments = resolution.Arguments,
            WorkingDirectory = service.ResolvedWorkingDirectory ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            ErrorDialog = false
        };

        foreach (var pair in environment)
        {
            startInfo.Environment[pair.Key] = pair.Value;
        }

        var process = new Process { StartInfo = startInfo };
        JobObject? job = null;

        try
        {
            job = JobObject.Create();

            if (!process.Start())
            {
                job.Dispose();
                process.Dispose();
                return ProcessStartResult.Fail($"Process.Start returned false for '{service.Id}'.");
            }

            try
            {
                job.Assign(process);
            }
            catch (Win32Exception)
            {
                // The job is an extra safety net; if assignment fails, tree kill still works.
                job.Dispose();
                job = null;
            }

            var managed = new ManagedProcess(service.Id, service, process, job);

            if (!_processes.TryAdd(service.Id, managed))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // Already gone.
                }

                job?.Terminate();
                managed.Dispose();
                return ProcessStartResult.Fail($"A process for '{service.Id}' is already being managed.");
            }

            managed.OutputTasks.Add(PumpAsync(managed, process.StandardOutput, LogStream.StandardOutput));
            managed.OutputTasks.Add(PumpAsync(managed, process.StandardError, LogStream.StandardError));
            managed.ExitTask = MonitorExitAsync(managed);

            return ProcessStartResult.Ok(process.Id);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            job?.Dispose();
            process.Dispose();
            return ProcessStartResult.Fail($"Could not start '{service.Name}': {ex.Message}");
        }
    }

    public async Task<bool> StopAsync(
        string serviceId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (!_processes.TryGetValue(serviceId, out var managed))
        {
            return true;
        }

        managed.StopRequested = true;

        int pid;
        try
        {
            pid = managed.Process.Id;
        }
        catch (InvalidOperationException)
        {
            pid = -1;
        }

        var wait = timeout ?? TimeSpan.FromSeconds(Math.Max(1, managed.Definition.StopTimeoutSeconds));
        KillProcessTree(managed);

        try
        {
            await managed.ExitTask.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            try
            {
                managed.Job?.Terminate();
            }
            catch (Win32Exception)
            {
                // Best effort.
            }

            if (pid > 0)
            {
                TryTaskKill(pid);
            }

            try
            {
                await managed.ExitTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Give up; the process will be reported when it eventually exits.
            }

            return false;
        }
    }

    public async Task<ProcessStartResult> RestartAsync(
        ServiceDefinition service,
        TimeSpan? stopTimeout = null,
        CancellationToken cancellationToken = default)
    {
        await StopAsync(service.Id, stopTimeout, cancellationToken).ConfigureAwait(false);
        return Start(service);
    }

    /// <summary>
    /// Runs a one-shot command (for example `docker compose stop`) and captures its output.
    /// Output is also forwarded to <see cref="OutputReceived"/> so it appears in the service log.
    /// </summary>
    public async Task<ProcessRunResult> RunToCompletionAsync(
        string serviceId,
        string command,
        IEnumerable<string> args,
        string? workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var argList = args as IReadOnlyList<string> ?? args.ToList();
        var env = environment ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var searchPath = env.TryGetValue("PATH", out var path) ? path : null;
        var comspec = env.TryGetValue("ComSpec", out var shell) ? shell : null;

        var resolution = CommandResolver.Resolve(
            command,
            argList,
            searchPath,
            comspec: comspec,
            workingDirectory: workingDirectory);

        if (!resolution.Succeeded)
        {
            return ProcessRunResult.Fail(resolution.Error ?? "Could not resolve command.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = resolution.FileName,
            Arguments = resolution.Arguments,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var pair in env)
        {
            startInfo.Environment[pair.Key] = pair.Value;
        }

        try
        {
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return ProcessRunResult.Fail($"Process.Start returned false for '{command}'.");
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Already gone.
                }

                return new ProcessRunResult(false, -1, $"Timed out after {timeout.TotalSeconds:0}s.");
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            var output = string.Join(
                Environment.NewLine,
                new[] { stdout, stderr }.Where(text => !string.IsNullOrWhiteSpace(text)));

            var timestamp = DateTimeOffset.UtcNow;
            foreach (var line in output.Split(
                new[] { "\r\n", "\n" },
                StringSplitOptions.RemoveEmptyEntries))
            {
                RaiseOutput(new ProcessOutputEventArgs(
                    serviceId,
                    LogStream.StandardOutput,
                    line,
                    timestamp));
            }

            return new ProcessRunResult(process.ExitCode == 0, process.ExitCode, output);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return ProcessRunResult.Fail(ex.Message);
        }
    }

    public async Task StopAllAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var ids = _processes.Keys.ToList();
        await Task.WhenAll(ids.Select(id => StopAsync(id, timeout, cancellationToken))).ConfigureAwait(false);
    }

    private async Task PumpAsync(ManagedProcess managed, StreamReader reader, LogStream stream)
    {
        var token = managed.StopCts.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                RaiseOutput(new ProcessOutputEventArgs(
                    managed.ServiceId,
                    stream,
                    line,
                    DateTimeOffset.UtcNow));
            }
        }
        catch (OperationCanceledException)
        {
            // Stop requested.
        }
        catch (ObjectDisposedException)
        {
            // Stream closed.
        }
        catch (IOException)
        {
            // Stream closed.
        }
        finally
        {
            try
            {
                reader.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }
    }

    private async Task MonitorExitAsync(ManagedProcess managed)
    {
        var exitCode = -1;

        try
        {
            await managed.Process.WaitForExitAsync().ConfigureAwait(false);
            exitCode = managed.Process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            // Process was never started or was already disposed.
        }
        catch (SystemException)
        {
            // Unexpected native failure; report -1.
        }

        try
        {
            await Task.WhenAll(managed.OutputTasks)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A stream did not close; stop waiting so the UI still gets the exit event.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Stream already closed.
        }

        if (_processes.TryGetValue(managed.ServiceId, out var current) &&
            ReferenceEquals(current, managed))
        {
            _processes.TryRemove(managed.ServiceId, out _);
        }

        RaiseExited(new ProcessExitedEventArgs(
            managed.ServiceId,
            exitCode,
            managed.StopRequested,
            managed.StartedAt,
            DateTimeOffset.UtcNow));

        managed.Dispose();
    }

    private static void KillProcessTree(ManagedProcess managed)
    {
        var exited = false;

        try
        {
            exited = managed.Process.HasExited;
        }
        catch (InvalidOperationException)
        {
            exited = true;
        }

        if (!exited)
        {
            try
            {
                managed.Process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // Fall through to job termination.
            }
        }

        // Even if the root process exited, a detached child may still be in the job.
        try
        {
            managed.Job?.Terminate();
        }
        catch (Win32Exception)
        {
            // Best effort.
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    private static void TryTaskKill(int pid)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "taskkill.exe",
                Arguments = $"/PID {pid} /T /F",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            process?.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            // Best effort.
        }
    }

    private void RaiseOutput(ProcessOutputEventArgs args)
    {
        try
        {
            OutputReceived?.Invoke(this, args);
        }
        catch
        {
            // A faulty subscriber must not kill the log pump.
        }
    }

    private void RaiseExited(ProcessExitedEventArgs args)
    {
        try
        {
            ProcessExited?.Invoke(this, args);
        }
        catch
        {
            // A faulty subscriber must not break cleanup.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            await StopAllAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutting down anyway.
        }

        foreach (var managed in _processes.Values)
        {
            managed.Dispose();
        }

        _processes.Clear();
    }
}
