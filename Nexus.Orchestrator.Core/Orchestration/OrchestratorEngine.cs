using System.ComponentModel;
using System.Diagnostics;
using Nexus.Orchestrator.Core.Health;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Processes;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Orchestration;

/// <summary>
/// High-level supervisor that sits on top of <see cref="ProcessManager"/> and
/// <see cref="LogHub"/>: dependency-ordered startup, readiness detection, health polling,
/// automatic restarts, and docker stop commands.
/// </summary>
public sealed class OrchestratorEngine : IAsyncDisposable
{
    private readonly OrchestratorConfig _config;
    private readonly ProcessManager _processes = new();
    private readonly LogHub _logs;
    private readonly HealthProbe _healthProbe = new();
    private readonly TelemetryPoller _telemetry;
    private readonly Dictionary<string, Runtime> _runtimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ServiceDefinition> _definitions = new(StringComparer.OrdinalIgnoreCase);

    private readonly CancellationTokenSource _cts = new();
    private readonly Task _healthLoop;
    private readonly TimeSpan _healthInterval;

    private int _disposed;

    public OrchestratorEngine(
        OrchestratorConfig config,
        string logRoot,
        TimeSpan? healthInterval = null,
        int logBufferCapacity = LogStore.DefaultPerServiceCapacity)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(logRoot);

        _config = config;
        _healthInterval = healthInterval ?? TimeSpan.FromSeconds(4);
        _logs = new LogHub(logRoot, perServiceCapacity: logBufferCapacity);

        foreach (var definition in config.Services)
        {
            _definitions[definition.Id] = definition;
            _runtimes[definition.Id] = new Runtime(definition);
        }

        _logs.Attach(_processes);
        _processes.OutputReceived += OnProcessOutput;
        _processes.ProcessExited += OnProcessExited;

        _telemetry = new TelemetryPoller(config.Services, new RoutingTelemetryAdapter(_logs.GetLogStats));
        _telemetry.Updated += OnTelemetryUpdated;
        _ = _telemetry.StartAsync();

        _healthLoop = Task.Run(HealthLoopAsync);
    }

    /// <summary>Raised from a background thread when a service's telemetry snapshot changes.</summary>
    public event EventHandler<TelemetryEventArgs>? TelemetryUpdated;

    public TelemetryPoller Telemetry => _telemetry;

    /// <summary>Raised from a background thread whenever a service state changes.</summary>
    public event EventHandler<ServiceSnapshot>? StateChanged;

    /// <summary>Raised from a background thread for engine-level problems (not service output).</summary>
    public event EventHandler<EngineErrorEventArgs>? Error;

    public OrchestratorConfig Config => _config;

    public LogHub Logs => _logs;

    public IReadOnlyList<ServiceDefinition> Services => _config.Services;

    public ServiceDefinition? Find(string serviceId) =>
        _definitions.TryGetValue(serviceId, out var definition) ? definition : null;

    public ServiceSnapshot GetSnapshot(string serviceId)
    {
        if (!_definitions.TryGetValue(serviceId, out var definition))
        {
            throw new ArgumentException($"Unknown service '{serviceId}'.", nameof(serviceId));
        }

        return Snapshot(_runtimes[definition.Id]);
    }

    public IReadOnlyList<ServiceSnapshot> GetSnapshots() =>
        _config.Services.Select(definition => Snapshot(_runtimes[definition.Id])).ToArray();

    public IReadOnlyList<ServiceDefinition> GetStartOrder(IEnumerable<string> serviceIds)
    {
        var order = new List<ServiceDefinition>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(ServiceDefinition definition)
        {
            if (visited.Contains(definition.Id))
            {
                return;
            }

            if (!visiting.Add(definition.Id))
            {
                return; // Cycle guard; ConfigLoader rejects cycles already.
            }

            foreach (var dependencyId in definition.DependsOn)
            {
                if (_definitions.TryGetValue(dependencyId, out var dependency))
                {
                    Visit(dependency);
                }
            }

            visiting.Remove(definition.Id);
            visited.Add(definition.Id);
            order.Add(definition);
        }

        foreach (var id in serviceIds)
        {
            if (_definitions.TryGetValue(id, out var definition))
            {
                Visit(definition);
            }
        }

        return order;
    }

    public Task StartAllAsync(bool waitForReady = true, CancellationToken cancellationToken = default) =>
        StartManyAsync(
            _config.Services.Where(service => service.IsRunnable).Select(service => service.Id),
            waitForReady,
            cancellationToken);

    public Task StartProfileAsync(
        string profileName,
        bool waitForReady = true,
        CancellationToken cancellationToken = default) =>
        StartManyAsync(_config.ExpandProfile(profileName), waitForReady, cancellationToken);

    public async Task StartAutoStartAsync(
        bool waitForReady = true,
        CancellationToken cancellationToken = default)
    {
        var ids = _config.Services
            .Where(service => service.AutoStart)
            .Select(service => service.Id)
            .ToList();

        await StartManyAsync(ids, waitForReady, cancellationToken).ConfigureAwait(false);
    }

    public async Task StartManyAsync(
        IEnumerable<string> serviceIds,
        bool waitForReady = true,
        CancellationToken cancellationToken = default)
    {
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var definition in GetStartOrder(serviceIds))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!definition.IsRunnable)
            {
                continue;
            }

            var failedDependency = definition.DependsOn.FirstOrDefault(failed.Contains);
            if (failedDependency is not null)
            {
                var runtime = _runtimes[definition.Id];
                runtime.DesiredRunning = false;
                SetStatus(runtime, ServiceStatus.Failed, $"Skipped: dependency '{failedDependency}' failed.");
                failed.Add(definition.Id);
                continue;
            }

            var snapshot = await StartAsync(definition.Id, cancellationToken).ConfigureAwait(false);
            if (snapshot.Status == ServiceStatus.Failed)
            {
                failed.Add(definition.Id);
                continue;
            }

            if (waitForReady && definition.Kind == ServiceKind.Process && definition.IsRunnable)
            {
                var ready = await WaitUntilAsync(
                        () => GetSnapshot(definition.Id).Status == ServiceStatus.Running,
                        TimeSpan.FromSeconds(definition.StartTimeoutSeconds + 15),
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!ready)
                {
                    failed.Add(definition.Id);
                }
            }
        }
    }

    public async Task<ServiceSnapshot> StartAsync(
        string serviceId,
        CancellationToken cancellationToken = default)
    {
        var runtime = GetRuntime(serviceId);

        await runtime.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await StartCoreAsync(runtime, isRestart: false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    public async Task StopAsync(string serviceId, CancellationToken cancellationToken = default)
    {
        var runtime = GetRuntime(serviceId);
        var definition = runtime.Definition;

        await runtime.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            runtime.DesiredRunning = false;
            CancelScheduledRestart(runtime);

            if (definition.Kind == ServiceKind.Docker && definition.StopCommand is not null)
            {
                SetStatus(runtime, ServiceStatus.Stopping);

                var result = await _processes.RunToCompletionAsync(
                        definition.Id,
                        definition.StopCommand,
                        definition.StopArgs,
                        definition.ResolvedWorkingDirectory,
                        definition.EffectiveEnvironment,
                        TimeSpan.FromSeconds(Math.Max(10, definition.StopTimeoutSeconds)),
                        cancellationToken)
                    .ConfigureAwait(false);

                lock (runtime.Sync)
                {
                    runtime.IsHealthy = false;
                    runtime.HealthMessage = result.Success ? "Stopped" : result.Output;
                }

                SetStatus(
                    runtime,
                    result.Success ? ServiceStatus.Stopped : ServiceStatus.Failed,
                    result.Success ? null : $"stop command failed: {result.Output}");

                return;
            }

            if (!_processes.IsRunning(serviceId))
            {
                // Externally managed process (adopted from a port that was already in use):
                // kill it directly by PID.
                if (runtime.IsExternallyManaged && runtime.PortOwnerProcessId is int externalPid)
                {
                    SetStatus(runtime, ServiceStatus.Stopping);
                    TryTaskKill(externalPid);
                    lock (runtime.Sync)
                    {
                        runtime.IsExternallyManaged = false;
                        runtime.ProcessId = null;
                        runtime.PortOwnerProcessId = null;
                        runtime.DesiredRunning = false;
                    }
                    SetStatus(runtime, ServiceStatus.Stopped, "Stopped externally managed process.");
                }
                else
                {
                    SetStatus(runtime, ServiceStatus.Stopped);
                }
                return;
            }

            SetStatus(runtime, ServiceStatus.Stopping);

            var stopped = await _processes.StopAsync(
                    serviceId,
                    TimeSpan.FromSeconds(Math.Max(1, definition.StopTimeoutSeconds)),
                    cancellationToken)
                .ConfigureAwait(false);

            if (stopped)
            {
                SetStatus(runtime, ServiceStatus.Stopped);
            }
            else
            {
                SetStatus(runtime, ServiceStatus.Failed, "Process did not stop in time; tree kill was escalated.");
            }
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    public async Task<ServiceSnapshot> RestartAsync(
        string serviceId,
        CancellationToken cancellationToken = default)
    {
        await StopAsync(serviceId, cancellationToken).ConfigureAwait(false);
        return await StartAsync(serviceId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops and starts every service that is currently active, in dependency order.
    /// Services that are stopped are left alone.
    /// </summary>
    public async Task RestartAllAsync(CancellationToken cancellationToken = default)
    {
        var active = _config.Services
            .Where(service => service.IsRunnable && GetSnapshot(service.Id).IsActivelyRunning)
            .Select(service => service.Id)
            .ToList();

        await RestartManyAsync(active, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops the given services, dependents before their dependencies.</summary>
    public async Task StopManyAsync(
        IEnumerable<string> serviceIds,
        CancellationToken cancellationToken = default)
    {
        foreach (var definition in GetStartOrder(serviceIds).Reverse())
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await StopAsync(definition.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                RaiseError(definition.Id, ex.Message);
            }
        }
    }

    /// <summary>Stops the given services in reverse dependency order, then starts them again.</summary>
    public async Task RestartManyAsync(
        IEnumerable<string> serviceIds,
        CancellationToken cancellationToken = default)
    {
        var ids = serviceIds.ToList();
        if (ids.Count == 0)
        {
            return;
        }

        await StopManyAsync(ids, cancellationToken).ConfigureAwait(false);
        await StartManyAsync(ids, waitForReady: true, cancellationToken).ConfigureAwait(false);
    }

    public Task StopAllAsync(CancellationToken cancellationToken = default) =>
        StopManyAsync(
            _config.Services.Where(service => service.IsRunnable).Select(service => service.Id),
            cancellationToken);

    private async Task<ServiceSnapshot> StartCoreAsync(
        Runtime runtime,
        bool isRestart,
        CancellationToken cancellationToken)
    {
        var definition = runtime.Definition;

        if (!definition.IsRunnable)
        {
            SetStatus(runtime, ServiceStatus.Failed, $"Service kind '{definition.Kind}' is not runnable.");
            return Snapshot(runtime);
        }

        if (_processes.IsRunning(definition.Id))
        {
            return Snapshot(runtime);
        }

        // If a process is already listening on this port (started externally or by another
        // tool), don't try to start a duplicate — adopt it as externally managed instead.
        if (definition.Ports.Count > 0)
        {
            var externalPid = PortInspector.GetListeningProcessId(definition.Ports[0]);
            if (externalPid is int pid)
            {
                lock (runtime.Sync)
                {
                    runtime.DesiredRunning = true;
                    runtime.ProcessId = pid;
                    runtime.PortOwnerProcessId = pid;
                    runtime.IsExternallyManaged = true;
                    runtime.StartedAt = DateTimeOffset.UtcNow;
                }
                SetStatus(runtime, ServiceStatus.Running, $"Already running (PID {pid})");
                return Snapshot(runtime);
            }
        }

        CancelScheduledRestart(runtime);

        if (!isRestart)
        {
            lock (runtime.Sync)
            {
                runtime.RestartAttempts = 0;
                runtime.LastError = null;
                runtime.IsHealthy = false;
                runtime.HealthMessage = null;
            }
        }

        runtime.LogReady = false;
        runtime.ConsecutiveHealthFailures = 0;
        runtime.DesiredRunning = true;

        SetStatus(runtime, ServiceStatus.Starting);

        var result = _processes.Start(definition);
        if (!result.Success)
        {
            runtime.DesiredRunning = false;
            SetStatus(runtime, ServiceStatus.Failed, result.Error);
            return Snapshot(runtime);
        }

        lock (runtime.Sync)
        {
            runtime.StartedAt = DateTimeOffset.UtcNow;
            runtime.ProcessId = result.ProcessId;
        }

        UpdateTelemetryState(runtime);

        if (definition.Kind == ServiceKind.Docker)
        {
            // `docker compose up -d` exits as soon as the containers are created. Keep the
            // service in Starting until that client exits successfully, then probe health.
            SetStatus(runtime, ServiceStatus.Starting, "Starting containers…");
            return Snapshot(runtime);
        }

        _ = Task.Run(() => WaitForReadyAsync(runtime), CancellationToken.None);
        return Snapshot(runtime);
    }

    private async Task WaitForReadyAsync(Runtime runtime)
    {
        var definition = runtime.Definition;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(5, definition.StartTimeoutSeconds));

        try
        {
            while (!_cts.IsCancellationRequested)
            {
                if (!_processes.IsRunning(definition.Id))
                {
                    return; // OnProcessExited owns the transition.
                }

                lock (runtime.Sync)
                {
                    if (runtime.Status != ServiceStatus.Starting)
                    {
                        return;
                    }
                }

                var health = definition.Health;
                var hasHealth = health is not null && health.Type != HealthCheckType.None;

                if (!hasHealth && definition.StartupLogRegex is null)
                {
                    MarkRunning(runtime, "Process started");
                    return;
                }

                if (definition.StartupLogRegex is not null && runtime.LogReady)
                {
                    MarkRunning(runtime, "Startup log line matched");
                    return;
                }

                if (hasHealth)
                {
                    var probe = await _healthProbe.CheckAsync(health, _cts.Token).ConfigureAwait(false);
                    ApplyHealth(runtime, probe);

                    if (probe.IsHealthy)
                    {
                        MarkRunning(runtime, probe.Message);
                        return;
                    }
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    lock (runtime.Sync)
                    {
                        runtime.IsHealthy = false;
                        runtime.HealthMessage = "Startup timed out";
                    }

                    SetStatus(
                        runtime,
                        ServiceStatus.Unhealthy,
                        $"Not ready after {definition.StartTimeoutSeconds}s. {runtime.HealthMessage}");

                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(1), _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown or restart.
        }
        catch (Exception ex)
        {
            RaiseError(definition.Id, $"Readiness check failed: {ex.Message}");
        }
    }

    private async Task WaitForDockerReadyAsync(Runtime runtime)
    {
        var definition = runtime.Definition;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(5, definition.StartTimeoutSeconds));

        try
        {
            while (!_cts.IsCancellationRequested)
            {
                lock (runtime.Sync)
                {
                    if (!runtime.DesiredRunning || runtime.Status != ServiceStatus.Starting)
                    {
                        return;
                    }
                }

                var health = definition.Health;
                var hasHealth = health is not null && health.Type != HealthCheckType.None;

                if (!hasHealth && definition.StartupLogRegex is null)
                {
                    MarkRunning(runtime, "Containers started");
                    return;
                }

                if (definition.StartupLogRegex is not null && runtime.LogReady)
                {
                    MarkRunning(runtime, "Startup log line matched");
                    return;
                }

                if (hasHealth)
                {
                    var probe = await _healthProbe.CheckAsync(health, _cts.Token).ConfigureAwait(false);
                    ApplyHealth(runtime, probe);

                    if (probe.IsHealthy)
                    {
                        MarkRunning(runtime, probe.Message);
                        return;
                    }
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    lock (runtime.Sync)
                    {
                        runtime.IsHealthy = false;
                        runtime.HealthMessage = "Startup timed out";
                    }

                    SetStatus(
                        runtime,
                        ServiceStatus.Unhealthy,
                        $"Not ready after {definition.StartTimeoutSeconds}s. {runtime.HealthMessage}");

                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(1), _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown or stop.
        }
        catch (Exception ex)
        {
            RaiseError(definition.Id, $"Readiness check failed: {ex.Message}");
        }
    }

    private async Task HealthLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await CheckAllHealthAsync().ConfigureAwait(false);
                await Task.Delay(_healthInterval, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
    }

    private async Task CheckAllHealthAsync()
    {
        var tasks = _runtimes.Values
            .Select(runtime => CheckHealthAsync(runtime))
            .ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task CheckHealthAsync(Runtime runtime)
    {
        var definition = runtime.Definition;

        try
        {
            if (definition.Ports.Count > 0)
            {
                var portOwner = PortInspector.GetListeningProcessId(definition.Ports[0]);
                lock (runtime.Sync)
                {
                    runtime.PortOwnerProcessId = portOwner;

                    // Adopt externally managed processes: if a port is already listening
                    // (e.g. user ran `mvn spring-boot:run` in a separate terminal), show
                    // the service as Running so the user can stop/restart it from here.
                    if (portOwner is int externalPid &&
                        !_processes.IsRunning(definition.Id) &&
                        runtime.Status is ServiceStatus.Stopped or ServiceStatus.Failed)
                    {
                        runtime.ProcessId = externalPid;
                        runtime.IsExternallyManaged = true;
                        runtime.DesiredRunning = true;
                        SetStatus(runtime, ServiceStatus.Running, $"Already running (PID {externalPid})");
                    }
                }
            }

            var health = definition.Health;
            if (health is null || health.Type == HealthCheckType.None)
            {
                return;
            }

            ServiceStatus status;
            lock (runtime.Sync)
            {
                status = runtime.Status;
            }

            var isEndpoint = definition.Kind == ServiceKind.Endpoint;
            var shouldProbe = isEndpoint ||
                status is ServiceStatus.Running or ServiceStatus.Unhealthy;

            if (!shouldProbe)
            {
                return;
            }

            var probe = await _healthProbe.CheckAsync(health, _cts.Token).ConfigureAwait(false);

            if (probe.IsHealthy)
            {
                ApplyHealth(runtime, probe);

                if (status == ServiceStatus.Unhealthy || isEndpoint)
                {
                    MarkRunning(runtime, probe.Message);
                }

                return;
            }

            ApplyHealth(runtime, probe);

            if (isEndpoint)
            {
                SetStatus(runtime, ServiceStatus.Unhealthy, probe.Message);
                return;
            }

            var failures = Interlocked.Increment(ref runtime.ConsecutiveHealthFailures);
            if (status == ServiceStatus.Running && failures >= 3)
            {
                SetStatus(runtime, ServiceStatus.Unhealthy, probe.Message);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
        catch (Exception ex)
        {
            RaiseError(definition.Id, $"Health check error: {ex.Message}");
        }
    }

    private void OnProcessOutput(object? sender, ProcessOutputEventArgs e)
    {
        if (!_runtimes.TryGetValue(e.ServiceId, out var runtime))
        {
            return;
        }

        var regex = runtime.Definition.StartupLogRegex;
        if (regex is null || runtime.LogReady)
        {
            return;
        }

        try
        {
            if (regex.IsMatch(e.Text))
            {
                runtime.LogReady = true;
            }
        }
        catch (Exception ex)
        {
            RaiseError(runtime.Definition.Id, $"Invalid startupLogPattern: {ex.Message}");
        }
    }

    private void OnProcessExited(object? sender, ProcessExitedEventArgs e)
    {
        if (!_runtimes.TryGetValue(e.ServiceId, out var runtime))
        {
            return;
        }

        var definition = runtime.Definition;

        lock (runtime.Sync)
        {
            runtime.ProcessId = null;
            runtime.IsHealthy = false;
        }

        if (definition.Kind == ServiceKind.Docker)
        {
            // The docker client is a one-shot; the container lifetime is tracked by health.
            if (e.ExitCode != 0)
            {
                runtime.DesiredRunning = false;
                SetStatus(
                    runtime,
                    ServiceStatus.Failed,
                    $"docker compose exited with code {e.ExitCode}. See the log for details.");
                return;
            }

            if (runtime.Status == ServiceStatus.Starting)
            {
                _ = Task.Run(() => WaitForDockerReadyAsync(runtime), CancellationToken.None);
            }

            return;
        }

        if (e.StopRequested || !runtime.DesiredRunning)
        {
            SetStatus(runtime, ServiceStatus.Stopped);
            return;
        }

        var restart = definition.Restart;
        var failed = e.ExitCode != 0;

        var shouldRestart = restart.Policy switch
        {
            RestartPolicy.Always => true,
            RestartPolicy.OnFailure => failed,
            _ => false
        };

        if (!shouldRestart)
        {
            runtime.DesiredRunning = false;
            SetStatus(
                runtime,
                failed ? ServiceStatus.Failed : ServiceStatus.Stopped,
                failed ? $"Exited with code {e.ExitCode}" : null);

            return;
        }

        int attempt;
        lock (runtime.Sync)
        {
            attempt = runtime.RestartAttempts + 1;
            runtime.RestartAttempts = attempt;
        }

        if (attempt > Math.Max(0, restart.MaxRestarts))
        {
            runtime.DesiredRunning = false;
            SetStatus(
                runtime,
                ServiceStatus.Failed,
                $"Crash loop: exited with code {e.ExitCode} after {attempt - 1} restart(s).");
            return;
        }

        var delay = restart.BackoffFor(attempt - 1);
        SetStatus(
            runtime,
            ServiceStatus.Starting,
            $"Exited with code {e.ExitCode}. Restarting in {delay.TotalSeconds:0}s (attempt {attempt}/{restart.MaxRestarts}).");

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        runtime.RestartCts = cts;

        _ = Task.Run(
            async () =>
            {
                try
                {
                    await Task.Delay(delay, cts.Token).ConfigureAwait(false);

                    await runtime.Gate.WaitAsync(cts.Token).ConfigureAwait(false);
                    try
                    {
                        if (runtime.DesiredRunning)
                        {
                            await StartCoreAsync(runtime, isRestart: true, cts.Token).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        runtime.Gate.Release();
                    }
                }
                catch (OperationCanceledException)
                {
                    // Stop requested or shutdown.
                }
                catch (ObjectDisposedException)
                {
                    // Shutdown.
                }
                catch (Exception ex)
                {
                    RaiseError(definition.Id, $"Automatic restart failed: {ex.Message}");
                }
            },
            CancellationToken.None);
    }

    private void ApplyHealth(Runtime runtime, HealthProbeResult probe)
    {
        lock (runtime.Sync)
        {
            runtime.IsHealthy = probe.IsHealthy;
            runtime.HealthMessage = probe.Message;

            if (probe.IsHealthy)
            {
                runtime.ConsecutiveHealthFailures = 0;
            }
        }

        RaiseStateChanged(runtime);
        UpdateTelemetryState(runtime);
    }

    private void MarkRunning(Runtime runtime, string message)
    {
        lock (runtime.Sync)
        {
            runtime.IsHealthy = true;
            runtime.HealthMessage = message;
            runtime.ConsecutiveHealthFailures = 0;
            runtime.RunningSince ??= DateTimeOffset.UtcNow;
        }

        SetStatus(runtime, ServiceStatus.Running);
    }

    private void SetStatus(Runtime runtime, ServiceStatus status, string? error = null)
    {
        lock (runtime.Sync)
        {
            runtime.Status = status;

            if (status == ServiceStatus.Running)
            {
                runtime.RunningSince ??= DateTimeOffset.UtcNow;
            }
            else if (status is ServiceStatus.Stopped or ServiceStatus.Failed)
            {
                runtime.RunningSince = null;
            }

            if (error is not null)
            {
                runtime.LastError = error;
            }
            else if (status is ServiceStatus.Running)
            {
                runtime.LastError = null;
            }
        }

        RaiseStateChanged(runtime);
        UpdateTelemetryState(runtime);
    }

    private void CancelScheduledRestart(Runtime runtime)
    {
        var cts = runtime.RestartCts;
        runtime.RestartCts = null;

        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    private Runtime GetRuntime(string serviceId)
    {
        if (string.IsNullOrWhiteSpace(serviceId) ||
            !_runtimes.TryGetValue(serviceId, out var runtime))
        {
            throw new ArgumentException($"Unknown service '{serviceId}'.", nameof(serviceId));
        }

        return runtime;
    }

    private ServiceSnapshot Snapshot(Runtime runtime)
    {
        int? processId;
        int? treeCount;

        lock (runtime.Sync)
        {
            processId = runtime.ProcessId;
        }

        processId = _processes.GetProcessId(runtime.Definition.Id) ?? processId;
        treeCount = _processes.GetProcessTreeCount(runtime.Definition.Id);

        lock (runtime.Sync)
        {
            return new ServiceSnapshot(
                runtime.Definition.Id,
                runtime.Status,
                processId,
                runtime.PortOwnerProcessId,
                runtime.IsExternallyManaged,
                runtime.IsHealthy,
                runtime.HealthMessage,
                runtime.LastError,
                runtime.StartedAt,
                runtime.RestartAttempts,
                treeCount);
        }
    }

    private void RaiseStateChanged(Runtime runtime)
    {
        try
        {
            StateChanged?.Invoke(this, Snapshot(runtime));
        }
        catch
        {
            // A faulty subscriber must not break the supervisor.
        }
    }

    private void OnTelemetryUpdated(object? sender, TelemetryEventArgs e)
    {
        try
        {
            TelemetryUpdated?.Invoke(this, e);
        }
        catch
        {
            // A faulty subscriber must not break the poller.
        }
    }

    private void UpdateTelemetryState(Runtime runtime)
    {
        var definition = runtime.Definition;

        bool active;
        int? processId;
        DateTimeOffset? runningSince;
        HealthState health;

        lock (runtime.Sync)
        {
            active = runtime.Status is ServiceStatus.Running or ServiceStatus.Starting or ServiceStatus.Unhealthy;
            processId = definition.Kind == ServiceKind.Process ? runtime.ProcessId : null;
            runningSince = runtime.RunningSince;

            health = runtime.Status switch
            {
                ServiceStatus.Running when runtime.IsHealthy => HealthState.Up,
                ServiceStatus.Unhealthy => HealthState.Down,
                _ => HealthState.Unknown
            };
        }

        if (!active)
        {
            _telemetry.SetServiceActive(definition.Id, false, null, null, HealthState.Unknown);
            return;
        }

        _telemetry.SetServiceActive(definition.Id, true, processId, runningSince, health);
    }

    private void RaiseError(string? serviceId, string message)
    {
        try
        {
            Error?.Invoke(this, new EngineErrorEventArgs(serviceId, message));
        }
        catch
        {
            // Ignore subscriber failures.
        }
    }

    private static async Task<bool> WaitUntilAsync(
        Func<bool> condition,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (condition())
            {
                return true;
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        return condition();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        foreach (var runtime in _runtimes.Values)
        {
            runtime.DesiredRunning = false;
            CancelScheduledRestart(runtime);
        }

        try
        {
            await StopAllAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Shutting down anyway.
        }

        _processes.OutputReceived -= OnProcessOutput;
        _processes.ProcessExited -= OnProcessExited;

        try
        {
            await _healthLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or AggregateException)
        {
            // Do not block shutdown on a stuck probe.
        }

        _healthProbe.Dispose();

        _telemetry.Updated -= OnTelemetryUpdated;

        try
        {
            await _telemetry.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Shutting down anyway.
        }

        try
        {
            await _logs.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Best effort.
        }

        await _processes.DisposeAsync().ConfigureAwait(false);

        foreach (var runtime in _runtimes.Values)
        {
            runtime.Gate.Dispose();
        }

        _cts.Dispose();
    }

    /// <summary>Best-effort kill of a process by PID (used for externally managed services).</summary>
    private static void TryTaskKill(int pid)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo
            {
                FileName = "taskkill.exe",
                Arguments = $"/PID {pid} /T /F",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            // Best effort.
        }
    }

    private sealed class Runtime
    {
        public Runtime(ServiceDefinition definition)
        {
            Definition = definition;
        }

        public ServiceDefinition Definition { get; }

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public object Sync { get; } = new();

        public ServiceStatus Status { get; set; } = ServiceStatus.Stopped;

        public int? ProcessId { get; set; }

        public int? PortOwnerProcessId { get; set; }

        public bool IsHealthy { get; set; }

        public string? HealthMessage { get; set; }

        public string? LastError { get; set; }

        public DateTimeOffset? StartedAt { get; set; }

        public DateTimeOffset? RunningSince { get; set; }

        public int RestartAttempts { get; set; }

        public int ConsecutiveHealthFailures;

        public bool LogReady { get; set; }

        public bool DesiredRunning { get; set; }

        public bool IsExternallyManaged { get; set; }

        public CancellationTokenSource? RestartCts { get; set; }
    }
}
