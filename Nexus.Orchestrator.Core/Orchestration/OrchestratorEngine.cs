using System.ComponentModel;
using System.Diagnostics;
using Docker.DotNet;
using Microsoft.Extensions.Logging;
using Nexus.Orchestrator.Core.Docker;
using Nexus.Orchestrator.Core.Health;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Processes;
using Nexus.Orchestrator.Core.Services;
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
    private readonly ContainerSupervisor? _containers;
    private readonly ILogger<OrchestratorEngine>? _log;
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
        int logBufferCapacity = LogStore.DefaultPerServiceCapacity,
        IDockerEngineClient? docker = null,
        IComposeService? compose = null,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(logRoot);

        _config = config;
        _healthInterval = healthInterval ?? TimeSpan.FromSeconds(4);
        _logs = new LogHub(logRoot, perServiceCapacity: logBufferCapacity);
        _log = loggerFactory?.CreateLogger<OrchestratorEngine>();

        foreach (var definition in config.Services)
        {
            _definitions[definition.Id] = definition;
            _runtimes[definition.Id] = new Runtime(definition);
        }

        _logs.Attach(_processes);
        _processes.OutputReceived += OnProcessOutput;
        _processes.ProcessExited += OnProcessExited;

        if (docker is not null)
        {
            var runner = new ProcessManagerRunner(_processes);
            _containers = new ContainerSupervisor(
                config.Services,
                docker,
                compose ?? new ComposeCliService(runner),
                runner,
                _logs,
                loggerFactory?.CreateLogger<ContainerSupervisor>());

            _containers.StateChanged += OnContainerStateChanged;
            _containers.Error += OnContainerError;
            _containers.Start();
        }

        _telemetry = new TelemetryPoller(
            config.Services,
            new RoutingTelemetryAdapter(_logs.GetLogStats, _containers?.Stats));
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

    public IReadOnlyList<ServiceDefinition> GetStartOrder(IEnumerable<string> serviceIds) =>
        GetOrder(serviceIds, dependenciesOfRequestedOnly: false);

    /// <summary>
    /// Topological order of the given services, dependencies first.
    /// When <paramref name="dependenciesOfRequestedOnly"/> is set, dependencies outside the
    /// requested set are ignored instead of being pulled in.
    /// </summary>
    private IReadOnlyList<ServiceDefinition> GetOrder(
        IEnumerable<string> serviceIds,
        bool dependenciesOfRequestedOnly)
    {
        var order = new List<ServiceDefinition>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = serviceIds.ToList();
        var requested = dependenciesOfRequestedOnly
            ? new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase)
            : null;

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
                if (requested is not null && !requested.Contains(dependencyId))
                {
                    continue;
                }

                if (_definitions.TryGetValue(dependencyId, out var dependency))
                {
                    Visit(dependency);
                }
            }

            visiting.Remove(definition.Id);
            visited.Add(definition.Id);
            order.Add(definition);
        }

        foreach (var id in ids)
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

    private bool IsDependencyReady(string dependencyId)
    {
        if (!_definitions.TryGetValue(dependencyId, out _))
        {
            // Unknown dependencies are rejected by ConfigLoader; treat them as ready here so a
            // broken catalog does not make the engine wait forever.
            return true;
        }

        var snapshot = GetSnapshot(dependencyId);
        return snapshot.Status == ServiceStatus.Running && snapshot.IsHealthy;
    }

    private bool HasDependencyFailed(string dependencyId)
    {
        if (!_definitions.TryGetValue(dependencyId, out _))
        {
            return false;
        }

        return GetSnapshot(dependencyId).Status == ServiceStatus.Failed;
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

            if (waitForReady && definition.DependsOn.Count > 0)
            {
                var waitingDependency = definition.DependsOn
                    .FirstOrDefault(dependencyId => !IsDependencyReady(dependencyId));

                if (waitingDependency is not null)
                {
                    var waitingRuntime = _runtimes[definition.Id];
                    SetStatus(
                        waitingRuntime,
                        ServiceStatus.WaitingOnDependency,
                        $"Waiting on {waitingDependency}.",
                        waitingDependency);

                    var dependencyReady = await WaitUntilAsync(
                            () => definition.DependsOn.All(IsDependencyReady) ||
                                  definition.DependsOn.Any(HasDependencyFailed),
                            TimeSpan.FromSeconds(definition.StartTimeoutSeconds + 30),
                            cancellationToken)
                        .ConfigureAwait(false);

                    var dependencyFailure = definition.DependsOn.FirstOrDefault(HasDependencyFailed);
                    if (dependencyFailure is not null)
                    {
                        waitingRuntime.DesiredRunning = false;
                        SetStatus(waitingRuntime, ServiceStatus.Failed, $"Skipped: dependency '{dependencyFailure}' failed.");
                        failed.Add(definition.Id);
                        continue;
                    }

                    if (!dependencyReady)
                    {
                        waitingRuntime.DesiredRunning = false;
                        SetStatus(
                            waitingRuntime,
                            ServiceStatus.Failed,
                            $"Dependency {waitingDependency} did not become ready in time.");
                        failed.Add(definition.Id);
                        continue;
                    }
                }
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

            if (definition.Kind == ServiceKind.Docker && _containers is not null)
            {
                SetStatus(runtime, ServiceStatus.Stopping);

                try
                {
                    var containerState = await _containers
                        .StopServiceAsync(serviceId, cancellationToken)
                        .ConfigureAwait(false);

                    ApplyContainerState(runtime, containerState);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (IsContainerFailure(ex))
                {
                    SetStatus(runtime, ServiceStatus.Failed, $"stop failed: {ex.Message}");
                }

                return;
            }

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
        var runtime = GetRuntime(serviceId);

        if (runtime.Definition.Kind == ServiceKind.Docker && _containers is not null)
        {
            await runtime.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                runtime.DesiredRunning = true;
                CancelScheduledRestart(runtime);

                lock (runtime.Sync)
                {
                    runtime.LastError = null;
                }

                SetStatus(runtime, ServiceStatus.Starting, "Restarting container…");

                try
                {
                    var containerState = await _containers
                        .RestartServiceAsync(serviceId, cancellationToken)
                        .ConfigureAwait(false);

                    ApplyContainerState(runtime, containerState);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (IsContainerFailure(ex))
                {
                    lock (runtime.Sync)
                    {
                        runtime.DesiredRunning = false;
                    }

                    SetStatus(runtime, ServiceStatus.Failed, ex.Message);
                }

                return Snapshot(runtime);
            }
            finally
            {
                runtime.Gate.Release();
            }
        }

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
    public Task StopManyAsync(
        IEnumerable<string> serviceIds,
        CancellationToken cancellationToken = default) =>
        StopOrderedAsync(serviceIds, dependenciesOfRequestedOnly: false, cancellationToken);

    /// <summary>
    /// Stops exactly the given services, in reverse dependency order among themselves, without
    /// also stopping their dependencies. Shutdown uses this: local processes must die with the
    /// app, but a container they depend on (iam depends on keycloak) must keep running.
    /// </summary>
    public Task StopSelectedAsync(
        IEnumerable<string> serviceIds,
        CancellationToken cancellationToken = default) =>
        StopOrderedAsync(serviceIds, dependenciesOfRequestedOnly: true, cancellationToken);

    private async Task StopOrderedAsync(
        IEnumerable<string> serviceIds,
        bool dependenciesOfRequestedOnly,
        CancellationToken cancellationToken)
    {
        foreach (var definition in GetOrder(serviceIds, dependenciesOfRequestedOnly).Reverse())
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

        // Container services are driven by the Docker supervisor: it owns compose, adoption of
        // containers that are already running, health, log and stats streams.
        if (definition.Kind == ServiceKind.Docker && _containers is not null)
        {
            return await StartContainerAsync(runtime, isRestart, cancellationToken).ConfigureAwait(false);
        }

        if (_processes.IsRunning(definition.Id))
        {
            return Snapshot(runtime);
        }

        // If a process is already listening on this port, decide whether it belongs to this service
        // enough to adopt it, or whether it is a real port conflict that must block the start.
        if (definition.Ports.Count > 0)
        {
            var port = definition.Ports[0];
            var externalPid = PortInspector.GetListeningProcessId(port);
            if (externalPid is int pid)
            {
                if (await IsAcceptableExternalAsync(definition, pid, cancellationToken).ConfigureAwait(false))
                {
                    lock (runtime.Sync)
                    {
                        runtime.DesiredRunning = true;
                        runtime.ProcessId = pid;
                        runtime.PortOwnerProcessId = pid;
                        runtime.IsExternallyManaged = true;
                        runtime.StartedAt = DateTimeOffset.UtcNow;
                    }
                    SetStatus(
                        runtime,
                        ServiceStatus.Running,
                        $"Already running as an external process (PID {pid}, {ProcessInfo.GetDisplayName(pid)}).");
                    return Snapshot(runtime);
                }

                runtime.DesiredRunning = false;
                SetStatus(
                    runtime,
                    ServiceStatus.Failed,
                    $"Port {port} is in use by PID {pid} ({ProcessInfo.GetDisplayName(pid)}). " +
                    "Stop the owner or change the service port.");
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

    private async Task<ServiceSnapshot> StartContainerAsync(
        Runtime runtime,
        bool isRestart,
        CancellationToken cancellationToken)
    {
        var definition = runtime.Definition;

        CancelScheduledRestart(runtime);

        if (!isRestart)
        {
            lock (runtime.Sync)
            {
                runtime.RestartAttempts = 0;
            }
        }

        lock (runtime.Sync)
        {
            runtime.DesiredRunning = true;
            runtime.LastError = null;
        }

        SetStatus(runtime, ServiceStatus.Starting, "Starting container…");

        try
        {
            var state = await _containers!
                .StartServiceAsync(definition.Id, cancellationToken)
                .ConfigureAwait(false);

            ApplyContainerState(runtime, state);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsContainerFailure(ex))
        {
            lock (runtime.Sync)
            {
                runtime.DesiredRunning = false;
            }

            SetStatus(runtime, ServiceStatus.Failed, ex.Message);
        }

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
            if (definition.Kind == ServiceKind.Docker && _containers is not null)
            {
                // Container health comes from `docker inspect`; a Docker healthcheck, when the
                // compose file defines one, is authoritative. Port probing stays as a fallback
                // for images that ship without a healthcheck.
                var containerState = _containers.GetState(definition.Id);

                if (containerState.Healthy is not null)
                {
                    return;
                }
            }

            // Docker services are excluded: their published port belongs to the engine's proxy,
            // not to a process this app can adopt or stop, and their state comes from the
            // container supervisor.
            if (definition.Kind != ServiceKind.Docker && definition.Ports.Count > 0)
            {
                var portOwner = PortInspector.GetListeningProcessId(definition.Ports[0]);

                int? adoptablePid = null;
                lock (runtime.Sync)
                {
                    runtime.PortOwnerProcessId = portOwner;

                    if (portOwner is null && runtime.IsExternallyManaged &&
                        runtime.Status is ServiceStatus.Running or ServiceStatus.Unhealthy)
                    {
                        runtime.IsExternallyManaged = false;
                        runtime.ProcessId = null;
                        runtime.DesiredRunning = false;
                    }
                    else if (portOwner is int externalPid &&
                             !_processes.IsRunning(definition.Id) &&
                             runtime.Status is ServiceStatus.Stopped or ServiceStatus.Failed)
                    {
                        adoptablePid = externalPid;
                    }
                }

                if (portOwner is null && !runtime.IsExternallyManaged)
                {
                    // The external process disappeared; report it instead of leaving a stale PID.
                    ServiceStatus current;
                    lock (runtime.Sync)
                    {
                        current = runtime.Status;
                    }

                    if (current is ServiceStatus.Running or ServiceStatus.Unhealthy)
                    {
                        SetStatus(runtime, ServiceStatus.Stopped, "External process ended.");
                    }
                }
                else if (adoptablePid is int externalPid &&
                         await IsAcceptableExternalAsync(definition, externalPid, _cts.Token).ConfigureAwait(false))
                {
                    lock (runtime.Sync)
                    {
                        runtime.ProcessId = externalPid;
                        runtime.IsExternallyManaged = true;
                        runtime.DesiredRunning = true;
                    }

                    SetStatus(
                        runtime,
                        ServiceStatus.Running,
                        $"Already running as an external process (PID {externalPid}, {ProcessInfo.GetDisplayName(externalPid)}).");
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

    private void OnContainerStateChanged(object? sender, ContainerServiceState state)
    {
        if (!_runtimes.TryGetValue(state.ServiceId, out var runtime) ||
            runtime.Definition.Kind != ServiceKind.Docker)
        {
            return;
        }

        ApplyContainerState(runtime, state);
    }

    private void OnContainerError(object? sender, EngineErrorEventArgs e) =>
        RaiseError(e.ServiceId, e.Message);

    /// <summary>
    /// Folds container state into the engine runtime. The UI keeps consuming
    /// <see cref="ServiceSnapshot"/>, so container and process services look identical.
    /// </summary>
    private void ApplyContainerState(Runtime runtime, ContainerServiceState state)
    {
        switch (state.Phase)
        {
            case ContainerPhase.Unknown:
                return;

            case ContainerPhase.Running:
                {
                    var healthy = state.Healthy != false;

                    lock (runtime.Sync)
                    {
                        runtime.IsHealthy = healthy;
                        runtime.HealthMessage = state.Describe() ?? (healthy ? "running" : "unhealthy");
                        runtime.StartedAt = state.StartedAt ?? runtime.StartedAt;
                        runtime.RunningSince ??= state.StartedAt ?? DateTimeOffset.UtcNow;

                        // The container is up again: an exit code from a previous run is history,
                        // not the current problem.
                        runtime.LastError = null;

                        if (healthy)
                        {
                            runtime.ConsecutiveHealthFailures = 0;
                        }
                    }

                    SetStatus(runtime, healthy ? ServiceStatus.Running : ServiceStatus.Unhealthy);
                    return;
                }

            case ContainerPhase.Starting:
                lock (runtime.Sync)
                {
                    runtime.IsHealthy = state.Healthy == true;
                    runtime.HealthMessage = state.Describe() ?? "starting";
                    runtime.LastError = null;
                }

                SetStatus(runtime, ServiceStatus.Starting);
                return;

            case ContainerPhase.Stopping:
                lock (runtime.Sync)
                {
                    runtime.IsHealthy = false;
                    runtime.HealthMessage = "stopping";
                }

                SetStatus(runtime, ServiceStatus.Stopping);
                return;

            case ContainerPhase.Stopped:
            case ContainerPhase.NotCreated:
                lock (runtime.Sync)
                {
                    runtime.IsHealthy = false;
                    runtime.HealthMessage = state.Describe();
                    runtime.StartedAt = null;
                }

                SetStatus(runtime, ServiceStatus.Stopped);
                return;

            case ContainerPhase.Exited:
                lock (runtime.Sync)
                {
                    runtime.IsHealthy = false;
                    runtime.HealthMessage = state.Describe();
                    runtime.DesiredRunning = false;
                }

                SetStatus(
                    runtime,
                    ServiceStatus.Failed,
                    state.LastError ??
                    (state.ExitCode is int exitCode ? $"Container exited with code {exitCode}." : "Container exited."));
                return;

            case ContainerPhase.Disconnected:
                // The engine cannot be reached: keep the service visible but mark it as needing
                // attention instead of pretending it stopped. Recovery arrives as a Running state.
                // A container error from before the outage (for example "exited with code 137"
                // because Docker itself went down) is stale here; the connectivity message is the
                // real explanation.
                lock (runtime.Sync)
                {
                    runtime.IsHealthy = false;
                    runtime.HealthMessage = state.Describe() ?? "Docker engine unavailable";
                    runtime.LastError = null;
                }

                SetStatus(runtime, ServiceStatus.Unhealthy, state.LastError);
                return;
        }
    }

    private static bool IsContainerFailure(Exception exception) =>
        exception is InvalidOperationException or DockerApiException or HttpRequestException
            or IOException or TimeoutException or System.Net.Sockets.SocketException;

    /// <summary>
    /// Decides whether an already-listening process is this service running externally, or a
    /// foreign port conflict. A service with a health check is adopted only when that check
    /// passes; a service with no check cannot be proven foreign, so it is adopted but labelled.
    /// </summary>
    private async Task<bool> IsAcceptableExternalAsync(
        ServiceDefinition definition,
        int processId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (definition.Kind != ServiceKind.Process)
        {
            return false;
        }

        var health = definition.Health;
        if (health is null || health.Type == HealthCheckType.None)
        {
            return true;
        }

        try
        {
            var probe = await _healthProbe.CheckAsync(health, cancellationToken).ConfigureAwait(false);
            return probe.IsHealthy;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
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

    private void SetStatus(Runtime runtime, ServiceStatus status, string? error = null, string? waitingOnServiceId = null)
    {
        lock (runtime.Sync)
        {
            runtime.Status = status;
            runtime.WaitingOnServiceId = status == ServiceStatus.WaitingOnDependency ? waitingOnServiceId : null;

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
                treeCount,
                runtime.WaitingOnServiceId);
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
        int? portOwnerProcessId;
        DateTimeOffset? runningSince;
        HealthState health;

        lock (runtime.Sync)
        {
            active = runtime.Status is ServiceStatus.Running or ServiceStatus.Starting or ServiceStatus.Unhealthy;
            processId = definition.Kind == ServiceKind.Process ? runtime.ProcessId : null;
            portOwnerProcessId = definition.Kind == ServiceKind.Process ? runtime.PortOwnerProcessId : null;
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

        _telemetry.SetServiceActive(definition.Id, true, processId, runningSince, health, portOwnerProcessId);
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

        // Local processes die with the app (job objects). Containers do not: they keep running
        // and are reattached on the next launch. StopSelectedAsync avoids pulling in the
        // dependencies of those processes: every local service depends on iam, and iam depends
        // on the keycloak container, which must survive the shutdown.
        try
        {
            await StopSelectedAsync(
                    _config.Services
                        .Where(service => service.IsRunnable &&
                                          service.Kind != ServiceKind.Docker &&
                                          !_runtimes[service.Id].IsExternallyManaged)
                        .Select(service => service.Id),
                    CancellationToken.None)
                .ConfigureAwait(false);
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

        if (_containers is not null)
        {
            _containers.StateChanged -= OnContainerStateChanged;
            _containers.Error -= OnContainerError;

            try
            {
                await _containers.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                // Shutting down anyway.
            }
        }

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

        public string? WaitingOnServiceId { get; set; }

        public CancellationTokenSource? RestartCts { get; set; }
    }
}
