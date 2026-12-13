using Docker.DotNet;
using Microsoft.Extensions.Logging;
using Nexus.Orchestrator.Core.Logs;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Orchestration;
using Nexus.Orchestrator.Core.Processes;
using Nexus.Orchestrator.Core.Services;

namespace Nexus.Orchestrator.Core.Docker;

/// <summary>
/// Owns the container side of the orchestrator: adoption on launch, start/stop/restart through
/// compose (or the raw docker CLI for <c>docker run</c> targets), health from inspect, log
/// streaming, stats streaming and reconnect handling.
/// </summary>
/// <remarks>
/// Process services are untouched: <c>OrchestratorEngine</c> stays authoritative for them. This
/// class only ever sees <see cref="ServiceKind.Docker"/> definitions.
/// </remarks>
public sealed class ContainerSupervisor : IAsyncDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan UnavailableRetryDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ComposeConfigRetryDelay = TimeSpan.FromSeconds(30);

    private readonly IReadOnlyList<ServiceDefinition> _services;
    private readonly IDockerEngineClient _docker;
    private readonly IComposeService _compose;
    private readonly IProcessRunner _runner;
    private readonly LogHub _logs;
    private readonly ILogger<ContainerSupervisor>? _log;
    private readonly ContainerStatsCache _stats = new();

    private readonly Dictionary<string, ComposeInvocation?> _invocations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ComposeProject> _composeProjects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _composeConfigNextAttempt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ContainerServiceState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ContainerPhase> _intents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _stoppedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Follower> _logFollowers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Follower> _statsFollowers = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _sync = new();
    private readonly SemaphoreSlim _actionGate = new(1, 1);
    private readonly SemaphoreSlim _refresh = new(0, 1);
    private readonly CancellationTokenSource _cts = new();

    /// <summary>A user-requested stop explains a non-zero exit code for a while. Stops are
    /// violent (SIGKILL after the compose timeout), so the code does not mean a crash.</summary>
    private static readonly TimeSpan StopIntentWindow = TimeSpan.FromMinutes(5);

    private Task? _monitor;
    private bool _engineAvailable;
    private bool _everConnected;
    private int _disposed;

    public ContainerSupervisor(
        IEnumerable<ServiceDefinition> services,
        IDockerEngineClient docker,
        IComposeService compose,
        IProcessRunner runner,
        LogHub logs,
        ILogger<ContainerSupervisor>? log = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(docker);
        ArgumentNullException.ThrowIfNull(compose);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(logs);

        _services = services
            .Where(service => service.Kind == ServiceKind.Docker)
            .ToArray();

        _docker = docker;
        _compose = compose;
        _runner = runner;
        _logs = logs;
        _log = log;

        foreach (var service in _services)
        {
            _invocations[service.Id] = ContainerTargetResolver.ParseInvocation(service);
            _states[service.Id] = new ContainerServiceState(service.Id, ContainerPhase.Unknown);
        }
    }

    /// <summary>Latest state per container-backed service, for consumers that poll.</summary>
    public ContainerStatsCache Stats => _stats;

    public bool EngineAvailable
    {
        get
        {
            lock (_sync)
            {
                return _engineAvailable;
            }
        }
    }

    /// <summary>Raised on a background thread whenever a container service changes state.</summary>
    public event EventHandler<ContainerServiceState>? StateChanged;

    /// <summary>Raised on a background thread for supervisor-level problems.</summary>
    public event EventHandler<EngineErrorEventArgs>? Error;

    public ContainerServiceState GetState(string serviceId)
    {
        lock (_sync)
        {
            return _states.TryGetValue(serviceId, out var state)
                ? state
                : new ContainerServiceState(serviceId, ContainerPhase.Unknown);
        }
    }

    /// <summary>Starts adoption and monitoring. Does not start any container.</summary>
    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _docker.ContainerChanged += OnContainerChanged;
        _monitor ??= Task.Run(() => MonitorAsync(_cts.Token));
    }

    public async Task<ContainerServiceState> StartServiceAsync(
        string serviceId,
        CancellationToken cancellationToken = default)
    {
        var definition = GetDefinition(serviceId);

        await _actionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SetIntent(definition.Id, ContainerPhase.Starting);
            ClearStopped(definition.Id);

            if (!await _docker.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Docker engine is not reachable.");
            }

            var target = await ResolveTargetAsync(definition, cancellationToken).ConfigureAwait(false);
            var invocation = _invocations[definition.Id];

            if (target is not null)
            {
                var current = await _docker.InspectAsync(target.ContainerId, cancellationToken).ConfigureAwait(false);
                if (current is { IsRunning: true })
                {
                    // Nothing to start; report the truth instead of the in-flight Starting intent.
                    ClearIntent(definition.Id);
                    Publish(BuildState(definition.Id, target, current, Array.Empty<string>()));
                    return GetState(definition.Id);
                }
            }

            Publish(new ContainerServiceState(definition.Id, ContainerPhase.Starting, HealthMessage: "starting"));

            ProcessRunResult result;

            if (invocation?.ComposeFile is { Length: > 0 } composeFile)
            {
                result = await _compose
                    .UpAsync(composeFile, new[] { definition.Id }, invocation.WorkingDirectory, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (target is not null)
            {
                result = await _runner
                    .RunAsync(
                        definition.Id,
                        "docker",
                        new[] { "start", target.ContainerName },
                        definition.ResolvedWorkingDirectory,
                        definition.EffectiveEnvironment,
                        TimeSpan.FromSeconds(60),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                result = await RunDefinitionCommandAsync(definition, cancellationToken).ConfigureAwait(false);
            }

            if (!result.Success)
            {
                var error = string.IsNullOrWhiteSpace(result.Output)
                    ? "Container start failed."
                    : result.Output.Trim();

                Publish(new ContainerServiceState(definition.Id, ContainerPhase.Exited, Healthy: false, LastError: error));
                throw new InvalidOperationException(error);
            }

            ClearIntent(definition.Id);
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
            return GetState(definition.Id);
        }
        finally
        {
            ClearIntent(definition.Id);
            _actionGate.Release();
        }
    }

    public async Task<ContainerServiceState> StopServiceAsync(
        string serviceId,
        CancellationToken cancellationToken = default)
    {
        var definition = GetDefinition(serviceId);

        await _actionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SetIntent(definition.Id, ContainerPhase.Stopping);
            MarkStopped(definition.Id);

            Publish(new ContainerServiceState(definition.Id, ContainerPhase.Stopping, HealthMessage: "stopping"));

            var invocation = _invocations[definition.Id];
            ProcessRunResult result;

            if (invocation?.ComposeFile is { Length: > 0 } composeFile)
            {
                // Compose stop without a service name stops the whole project, which also removes
                // the auxiliary containers the orchestrator service implicitly started.
                result = await _compose
                    .StopAsync(composeFile, Array.Empty<string>(), invocation.WorkingDirectory, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                var target = await ResolveTargetAsync(definition, cancellationToken).ConfigureAwait(false);
                result = await RunDefinitionStopCommandAsync(definition, target, cancellationToken).ConfigureAwait(false);
            }

            StopFollowers(definition.Id);

            ClearIntent(definition.Id);
            await RefreshAsync(cancellationToken).ConfigureAwait(false);

            if (!result.Success)
            {
                Publish(GetState(definition.Id) with
                {
                    LastError = string.IsNullOrWhiteSpace(result.Output)
                        ? "Container stop failed."
                        : result.Output.Trim()
                });
            }

            return GetState(definition.Id);
        }
        finally
        {
            ClearIntent(definition.Id);
            _actionGate.Release();
        }
    }

    public async Task<ContainerServiceState> RestartServiceAsync(
        string serviceId,
        CancellationToken cancellationToken = default)
    {
        var definition = GetDefinition(serviceId);

        await _actionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SetIntent(definition.Id, ContainerPhase.Starting);
            ClearStopped(definition.Id);

            Publish(new ContainerServiceState(definition.Id, ContainerPhase.Starting, HealthMessage: "restarting"));

            var invocation = _invocations[definition.Id];
            var target = await ResolveTargetAsync(definition, cancellationToken).ConfigureAwait(false);
            ProcessRunResult result;

            if (invocation?.ComposeFile is { Length: > 0 } composeFile)
            {
                result = target is null
                    ? await _compose
                        .UpAsync(composeFile, new[] { definition.Id }, invocation.WorkingDirectory, cancellationToken)
                        .ConfigureAwait(false)
                    : await _compose
                        .RestartAsync(composeFile, new[] { definition.Id }, invocation.WorkingDirectory, cancellationToken)
                        .ConfigureAwait(false);
            }
            else if (target is null)
            {
                // No container exists yet: restart means run the definition command.
                result = await RunDefinitionCommandAsync(definition, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                result = await _runner
                    .RunAsync(
                        definition.Id,
                        "docker",
                        new[] { "restart", target.ContainerName },
                        definition.ResolvedWorkingDirectory,
                        definition.EffectiveEnvironment,
                        TimeSpan.FromSeconds(120),
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!result.Success)
            {
                var error = string.IsNullOrWhiteSpace(result.Output)
                    ? "Container restart failed."
                    : result.Output.Trim();

                Publish(new ContainerServiceState(definition.Id, ContainerPhase.Exited, Healthy: false, LastError: error));
                throw new InvalidOperationException(error);
            }

            ClearIntent(definition.Id);
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
            return GetState(definition.Id);
        }
        finally
        {
            ClearIntent(definition.Id);
            _actionGate.Release();
        }
    }

    private async Task MonitorAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!await _docker.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
                {
                    HandleUnavailable();
                    await DelayOrWaitAsync(UnavailableRetryDelay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                _docker.StartEvents();

                var recovered = false;
                lock (_sync)
                {
                    // The first successful connection is not a recovery.
                    recovered = _everConnected && !_engineAvailable;
                    _engineAvailable = true;
                    _everConnected = true;
                }

                if (recovered)
                {
                    RaiseError(null, "Docker engine reconnected.");
                }

                await RefreshAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                _log?.LogDebug(ex, "Docker monitor iteration failed.");
                HandleUnavailable();
            }

            await WaitForChangeAsync(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var containers = await _docker.ListContainersAsync(composeProject: null, cancellationToken).ConfigureAwait(false);

        foreach (var definition in _services)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var invocation = _invocations[definition.Id];
                var project = await GetComposeProjectAsync(invocation, cancellationToken).ConfigureAwait(false);
                var target = ContainerTargetResolver.Resolve(definition, invocation, containers);

                DockerContainerState? inspected = null;
                if (target is not null)
                {
                    inspected = await _docker.InspectAsync(target.ContainerId, cancellationToken).ConfigureAwait(false);

                    if (inspected is null)
                    {
                        target = null;
                    }
                }

                var waiting = target is null || inspected is not { IsRunning: true }
                    ? Array.Empty<string>()
                    : ContainerTargetResolver.ComputeWaitingOn(target, project, containers);

                var state = BuildState(definition.Id, target, inspected, waiting);
                Publish(state);

                if (target is not null && inspected is { IsRunning: true })
                {
                    EnsureFollower(definition.Id, target.ContainerId, _logFollowers, FollowLogsAsync);
                    EnsureFollower(definition.Id, target.ContainerId, _statsFollowers, FollowStatsAsync);
                }
                else
                {
                    StopFollower(definition.Id, _logFollowers);
                    StopFollower(definition.Id, _statsFollowers);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                _log?.LogDebug(ex, "Could not refresh container state for {ServiceId}.", definition.Id);
                Publish(new ContainerServiceState(
                    definition.Id,
                    ContainerPhase.Disconnected,
                    Healthy: false,
                    HealthMessage: "Docker engine unavailable — retrying…",
                    EngineAvailable: false));
            }
        }
    }

    private ContainerServiceState BuildState(
        string serviceId,
        ContainerTarget? target,
        DockerContainerState? container,
        IReadOnlyList<string> waiting)
    {
        var intent = GetIntent(serviceId);

        if (target is null || container is null)
        {
            var current = GetState(serviceId);

            if (intent == ContainerPhase.Starting)
            {
                // A start is in flight: compose creates the container a moment later.
                return new ContainerServiceState(serviceId, ContainerPhase.Starting, HealthMessage: "starting");
            }

            return current.Phase == ContainerPhase.Disconnected && !EngineAvailable
                ? current
                : ContainerServiceState.NotCreated(serviceId);
        }

        if (intent == ContainerPhase.Stopping)
        {
            return new ContainerServiceState(
                serviceId,
                container.IsRunning ? ContainerPhase.Stopping : ContainerPhase.Stopped,
                HealthMessage: container.IsRunning ? "stopping" : null,
                ExitCode: container.ExitCode,
                ContainerName: target.ContainerName,
                StartedAt: container.StartedAt);
        }

        var health = container.HealthStatus?.ToLowerInvariant() switch
        {
            "healthy" => (bool?)true,
            "unhealthy" => false,
            "starting" => null,
            _ => null
        };

        var message = container.HealthStatus?.ToLowerInvariant() switch
        {
            "starting" => "health: starting",
            "unhealthy" => "unhealthy",
            _ => null
        };

        if (!container.IsRunning)
        {
            // A stop the user asked for explains a non-zero exit code (SIGKILL after the
            // compose timeout); only classify as Exited when the container died on its own.
            var exited = container.ExitCode != 0 && !WasStoppedRecently(serviceId, container);

            return new ContainerServiceState(
                serviceId,
                intent == ContainerPhase.Starting
                    ? ContainerPhase.Starting
                    : exited ? ContainerPhase.Exited : ContainerPhase.Stopped,
                Healthy: false,
                HealthMessage: null,
                container.ExitCode,
                ContainerName: target.ContainerName,
                StartedAt: container.StartedAt);
        }

        var phase = intent == ContainerPhase.Starting ||
                    waiting.Count > 0 ||
                    string.Equals(container.HealthStatus, "starting", StringComparison.OrdinalIgnoreCase)
            ? ContainerPhase.Starting
            : ContainerPhase.Running;

        return new ContainerServiceState(
            serviceId,
            phase,
            health,
            waiting.Count > 0 ? $"waiting on {string.Join(", ", waiting)}" : message,
            ExitCode: 0,
            ContainerName: target.ContainerName,
            StartedAt: container.StartedAt,
            WaitingOn: waiting);
    }

    private void HandleUnavailable()
    {
        bool wasAvailable;
        lock (_sync)
        {
            wasAvailable = _engineAvailable;
            _engineAvailable = false;
        }

        if (wasAvailable)
        {
            RaiseError(null, "Docker engine is not reachable; retrying in the background.");
        }

        foreach (var definition in _services)
        {
            StopFollower(definition.Id, _logFollowers);
            StopFollower(definition.Id, _statsFollowers);

            Publish(new ContainerServiceState(
                definition.Id,
                ContainerPhase.Disconnected,
                Healthy: false,
                HealthMessage: "Docker engine unavailable — retrying…",
                EngineAvailable: false));
        }
    }

    private async Task<ContainerTarget?> ResolveTargetAsync(
        ServiceDefinition definition,
        CancellationToken cancellationToken)
    {
        var containers = await _docker.ListContainersAsync(composeProject: null, cancellationToken).ConfigureAwait(false);
        return ContainerTargetResolver.Resolve(definition, _invocations[definition.Id], containers);
    }

    private async Task<ComposeProject?> GetComposeProjectAsync(
        ComposeInvocation? invocation,
        CancellationToken cancellationToken)
    {
        if (invocation?.ComposeFile is not { Length: > 0 } composeFile)
        {
            return null;
        }

        lock (_sync)
        {
            if (_composeProjects.TryGetValue(composeFile, out var cached))
            {
                return cached.Services.Count > 0 ? cached : null;
            }

            if (_composeConfigNextAttempt.TryGetValue(composeFile, out var nextAttempt) &&
                nextAttempt > DateTimeOffset.UtcNow)
            {
                return null;
            }
        }

        var project = await _compose
            .ReadConfigAsync(composeFile, invocation.WorkingDirectory, cancellationToken)
            .ConfigureAwait(false);

        lock (_sync)
        {
            if (project.Services.Count > 0)
            {
                _composeProjects[composeFile] = project;
                _composeConfigNextAttempt.Remove(composeFile);
                return project;
            }

            _composeConfigNextAttempt[composeFile] = DateTimeOffset.UtcNow + ComposeConfigRetryDelay;
            return null;
        }
    }

    private async Task<ProcessRunResult> RunDefinitionCommandAsync(
        ServiceDefinition definition,
        CancellationToken cancellationToken)
    {
        var args = definition.Args.ToList();

        // `docker run` without -d blocks until the container exits; the orchestrator wants a
        // detached container whose lifetime it can observe.
        var runIndex = args.FindIndex(argument => string.Equals(argument, "run", StringComparison.OrdinalIgnoreCase));
        if (runIndex >= 0 && !args.Any(argument => argument is "-d" or "--detach"))
        {
            args.Insert(runIndex + 1, "-d");
        }

        return await _runner
            .RunAsync(
                definition.Id,
                definition.Command ?? "docker",
                args,
                definition.ResolvedWorkingDirectory,
                definition.EffectiveEnvironment,
                TimeSpan.FromSeconds(Math.Max(60, definition.StartTimeoutSeconds)),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ProcessRunResult> RunDefinitionStopCommandAsync(
        ServiceDefinition definition,
        ContainerTarget? target,
        CancellationToken cancellationToken)
    {
        var command = definition.StopCommand;
        var args = definition.StopArgs.ToList();

        if (string.IsNullOrWhiteSpace(command) || args.Count == 0)
        {
            if (target is null)
            {
                return new ProcessRunResult(true, 0, "Nothing to stop.");
            }

            command = "docker";
            args = new List<string> { "stop", target.ContainerName };
        }

        return await _runner
            .RunAsync(
                definition.Id,
                command,
                args,
                definition.ResolvedWorkingDirectory,
                definition.EffectiveEnvironment,
                TimeSpan.FromSeconds(Math.Max(30, definition.StopTimeoutSeconds * 2)),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private void EnsureFollower(
        string serviceId,
        string containerId,
        Dictionary<string, Follower> followers,
        Func<string, string, CancellationToken, Task> body)
    {
        lock (_sync)
        {
            if (followers.TryGetValue(serviceId, out var existing) &&
                string.Equals(existing.ContainerId, containerId, StringComparison.OrdinalIgnoreCase) &&
                !existing.Task.IsCompleted)
            {
                return;
            }

            StopFollowerLocked(serviceId, followers);

            var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            var task = Task.Run(
                async () =>
                {
                    try
                    {
                        await body(serviceId, containerId, cts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        cts.Dispose();
                    }
                },
                CancellationToken.None);

            followers[serviceId] = new Follower(containerId, cts, task);
        }
    }

    private void StopFollower(string serviceId, Dictionary<string, Follower> followers)
    {
        lock (_sync)
        {
            StopFollowerLocked(serviceId, followers);
        }
    }

    private void StopFollowerLocked(string serviceId, Dictionary<string, Follower> followers)
    {
        if (!followers.Remove(serviceId, out var follower))
        {
            return;
        }

        try
        {
            follower.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already finished.
        }
    }

    private void StopFollowers(string serviceId)
    {
        StopFollower(serviceId, _logFollowers);
        StopFollower(serviceId, _statsFollowers);
        _stats.Remove(serviceId);
    }

    private async Task FollowLogsAsync(string serviceId, string containerId, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var entry in _docker
                               .StreamLogsAsync(containerId, tail: 200, cancellationToken)
                               .ConfigureAwait(false))
            {
                _logs.Write(new LogLine(
                    serviceId,
                    entry.Timestamp,
                    entry.IsStandardError ? LogStream.StandardError : LogStream.StandardOutput,
                    entry.Text));
            }
        }
        catch (OperationCanceledException)
        {
            // Container stopped or the app is shutting down.
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            _log?.LogDebug(ex, "Container log stream for {ServiceId} ended.", serviceId);
        }
    }

    private async Task FollowStatsAsync(string serviceId, string containerId, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var sample in _docker
                               .StreamStatsAsync(containerId, cancellationToken)
                               .ConfigureAwait(false))
            {
                _stats.Update(serviceId, sample);
            }
        }
        catch (OperationCanceledException)
        {
            // Container stopped or the app is shutting down.
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            _log?.LogDebug(ex, "Container stats stream for {ServiceId} ended.", serviceId);
        }
    }

    private void OnContainerChanged(object? sender, DockerEngineEvent e)
    {
        // Wake the monitor so start/die/health transitions surface immediately instead of on the
        // next poll tick.
        if (_refresh.CurrentCount == 0)
        {
            try
            {
                _refresh.Release();
            }
            catch (SemaphoreFullException)
            {
                // Another event already woke the monitor.
            }
        }
    }

    private void Publish(ContainerServiceState state)
    {
        bool changed;

        lock (_sync)
        {
            changed = !_states.TryGetValue(state.ServiceId, out var current) || current != state;
            _states[state.ServiceId] = state;
        }

        if (!changed)
        {
            return;
        }

        try
        {
            StateChanged?.Invoke(this, state);
        }
        catch
        {
            // A faulty subscriber must not stop the supervisor.
        }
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

    private async Task WaitForChangeAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await _refresh.WaitAsync(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
    }

    private async Task DelayOrWaitAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
    }

    private ServiceDefinition GetDefinition(string serviceId)
    {
        var definition = _services.FirstOrDefault(service =>
            string.Equals(service.Id, serviceId, StringComparison.OrdinalIgnoreCase));

        return definition ?? throw new ArgumentException($"Unknown container service '{serviceId}'.", nameof(serviceId));
    }

    private void SetIntent(string serviceId, ContainerPhase intent)
    {
        lock (_sync)
        {
            _intents[serviceId] = intent;
        }
    }

    private void ClearIntent(string serviceId)
    {
        lock (_sync)
        {
            _intents.Remove(serviceId);
        }
    }

    private ContainerPhase? GetIntent(string serviceId)
    {
        lock (_sync)
        {
            return _intents.TryGetValue(serviceId, out var intent) ? intent : null;
        }
    }

    private void MarkStopped(string serviceId)
    {
        lock (_sync)
        {
            _stoppedAt[serviceId] = DateTimeOffset.UtcNow;
        }
    }

    private void ClearStopped(string serviceId)
    {
        lock (_sync)
        {
            _stoppedAt.Remove(serviceId);
        }
    }

    /// <summary>
    /// True when a non-zero exit code is explained by a stop the user asked for. Cleared when the
    /// container starts again (including an external restart) or after the intent window.
    /// </summary>
    private bool WasStoppedRecently(string serviceId, DockerContainerState container)
    {
        lock (_sync)
        {
            if (!_stoppedAt.TryGetValue(serviceId, out var stoppedAt))
            {
                return false;
            }

            if (container.StartedAt is { } startedAt && startedAt > stoppedAt)
            {
                _stoppedAt.Remove(serviceId);
                return false;
            }

            if (DateTimeOffset.UtcNow - stoppedAt > StopIntentWindow)
            {
                _stoppedAt.Remove(serviceId);
                return false;
            }

            return true;
        }
    }

    private static bool IsTransient(Exception exception) =>
        exception is DockerApiException or HttpRequestException or IOException or TimeoutException
            or OperationCanceledException or System.Net.Sockets.SocketException;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _docker.ContainerChanged -= OnContainerChanged;

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        if (_monitor is not null)
        {
            try
            {
                await _monitor.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // Do not block shutdown on a stuck docker call.
            }
        }

        List<Follower> followers;
        lock (_sync)
        {
            followers = _logFollowers.Values.Concat(_statsFollowers.Values).ToList();
            _logFollowers.Clear();
            _statsFollowers.Clear();
        }

        foreach (var follower in followers)
        {
            try
            {
                follower.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Finished already.
            }
        }

        foreach (var follower in followers)
        {
            try
            {
                await follower.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // Best effort.
            }
        }

        _stats.Clear();
        _actionGate.Dispose();
        _refresh.Dispose();
        _cts.Dispose();
    }

    private sealed record Follower(string ContainerId, CancellationTokenSource Cts, Task Task);
}
