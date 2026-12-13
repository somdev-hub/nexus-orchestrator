using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;

namespace Nexus.Orchestrator.Core.Docker;

/// <summary>
/// <see cref="IDockerEngineClient"/> over the local Docker Engine API (named pipe on Windows).
/// Only read/lifecycle operations live here; compose start/stop stays in <c>IComposeService</c>
/// because compose owns dependency order and profiles.
/// </summary>
public sealed class DockerEngineClient : IDockerEngineClient
{
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan EventReconnectDelay = TimeSpan.FromSeconds(2);
    private const int MaxPendingLineLength = 64 * 1024;

    private readonly DockerClient _client;
    private readonly bool _ownsClient;
    private readonly ILogger<DockerEngineClient>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private Task? _eventsTask;
    private int _disposed;

    public DockerEngineClient(
        DockerClient? client = null,
        ILogger<DockerEngineClient>? log = null)
    {
        _ownsClient = client is null;
        _client = client ?? new DockerClientConfiguration().CreateClient(new System.Version(1, 41));
        _log = log;
    }

    public event EventHandler<DockerEngineEvent>? ContainerChanged;

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(PingTimeout);
            await _client.System.PingAsync(timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            return false;
        }
    }

    /// <summary>Starts the container events stream (idempotent).</summary>
    public void StartEvents()
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _eventsTask is not null)
            {
                return;
            }

            _eventsTask = Task.Run(() => EventLoopAsync(_cts.Token));
        }
    }

    public async Task<IReadOnlyList<DockerContainerState>> ListContainersAsync(
        string? composeProject = null,
        CancellationToken cancellationToken = default)
    {
        var parameters = new ContainersListParameters { All = true };

        if (!string.IsNullOrWhiteSpace(composeProject))
        {
            parameters.Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["label"] = new Dictionary<string, bool>
                {
                    [$"{ContainerTargetResolver.ProjectLabel}={composeProject}"] = true
                }
            };
        }

        var containers = await _client.Containers
            .ListContainersAsync(parameters, cancellationToken)
            .ConfigureAwait(false);

        return containers.Select(MapContainer).ToArray();
    }

    public async Task<DockerContainerState?> InspectAsync(
        string containerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerId);

        try
        {
            var inspected = await _client.Containers
                .InspectContainerAsync(containerId, cancellationToken)
                .ConfigureAwait(false);

            return MapInspected(inspected);
        }
        catch (DockerContainerNotFoundException)
        {
            return null;
        }
        catch (DockerApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async IAsyncEnumerable<DockerLogEntry> StreamLogsAsync(
        string containerId,
        int tail = 500,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerId);

        MultiplexedStream? stream = null;

        try
        {
            stream = await _client.Containers
                .GetContainerLogsAsync(
                    containerId,
                    tty: false,
                    new ContainerLogsParameters
                    {
                        ShowStdout = true,
                        ShowStderr = true,
                        Follow = true,
                        Timestamps = true,
                        Tail = Math.Max(0, tail).ToString(CultureInfo.InvariantCulture)
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransient(ex) && !cancellationToken.IsCancellationRequested)
        {
            _log?.LogDebug(ex, "Could not attach to container {ContainerId} logs.", containerId);
        }

        if (stream is null)
        {
            yield break;
        }

        var decoders = new Dictionary<MultiplexedStream.TargetStream, StreamState>
        {
            [MultiplexedStream.TargetStream.StandardOut] = new(),
            [MultiplexedStream.TargetStream.StandardError] = new()
        };

        var buffer = new byte[16 * 1024];
        var characters = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var result = await stream
                    .ReadOutputAsync(buffer, 0, buffer.Length, cancellationToken)
                    .ConfigureAwait(false);

                if (result.EOF)
                {
                    break;
                }

                if (result.Count <= 0 ||
                    !decoders.TryGetValue(result.Target, out var state))
                {
                    continue;
                }

                var characterCount = state.Decoder.GetChars(buffer, 0, result.Count, characters, 0);
                if (characterCount > 0)
                {
                    state.Pending.Append(characters, 0, characterCount);
                }

                while (TryTakeLine(state.Pending, out var line))
                {
                    var (timestamp, text) = SplitTimestamp(line, DateTimeOffset.UtcNow);
                    yield return new DockerLogEntry(
                        timestamp,
                        result.Target == MultiplexedStream.TargetStream.StandardError,
                        text);
                }

                if (state.Pending.Length > MaxPendingLineLength)
                {
                    yield return new DockerLogEntry(
                        DateTimeOffset.UtcNow,
                        result.Target == MultiplexedStream.TargetStream.StandardError,
                        state.Pending.ToString());
                    state.Pending.Clear();
                }
            }

            foreach (var (target, state) in decoders)
            {
                if (state.Pending.Length == 0)
                {
                    continue;
                }

                var (timestamp, text) = SplitTimestamp(state.Pending.ToString(), DateTimeOffset.UtcNow);
                state.Pending.Clear();
                yield return new DockerLogEntry(
                    timestamp,
                    target == MultiplexedStream.TargetStream.StandardError,
                    text);
            }
        }
        finally
        {
            stream.Dispose();
        }
    }

    public async IAsyncEnumerable<DockerStatsSample> StreamStatsAsync(
        string containerId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerId);

        var channel = Channel.CreateBounded<DockerStatsSample>(new BoundedChannelOptions(4)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        var progress = new InlineProgress<ContainerStatsResponse>(stats =>
        {
            var sample = DockerStatsCalculator.TryCreate(stats, DateTimeOffset.UtcNow);
            if (sample is not null)
            {
                channel.Writer.TryWrite(sample);
            }
        });

        var pump = Task.Run(
            async () =>
            {
                try
                {
                    await _client.Containers
                        .GetContainerStatsAsync(
                            containerId,
                            new ContainerStatsParameters { Stream = true },
                            progress,
                            linked.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Cancelled when the reader goes away.
                }
                catch (Exception ex) when (IsTransient(ex))
                {
                    _log?.LogDebug(ex, "Container {ContainerId} stats stream ended.", containerId);
                }
                finally
                {
                    channel.Writer.TryComplete();
                }
            },
            CancellationToken.None);

        try
        {
            await foreach (var sample in channel.Reader.ReadAllAsync(linked.Token).ConfigureAwait(false))
            {
                yield return sample;
            }
        }
        finally
        {
            linked.Cancel();

            try
            {
                await pump.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on teardown.
            }
        }
    }

    private async Task EventLoopAsync(CancellationToken cancellationToken)
    {
        var parameters = new ContainerEventsParameters
        {
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["type"] = new Dictionary<string, bool> { ["container"] = true }
            }
        };

        var progress = new InlineProgress<Message>(RaiseEvent);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _client.System
                    .MonitorEventsAsync(parameters, progress, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                _log?.LogDebug(ex, "Docker events stream dropped; reconnecting.");
            }

            try
            {
                await Task.Delay(EventReconnectDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void RaiseEvent(Message message)
    {
        if (message?.Actor is null || string.IsNullOrWhiteSpace(message.Action))
        {
            return;
        }

        var composeService = message.Actor.Attributes is { } attributes &&
                             attributes.TryGetValue(ContainerTargetResolver.ServiceLabel, out var service)
            ? service
            : null;

        try
        {
            ContainerChanged?.Invoke(
                this,
                new DockerEngineEvent(
                    DateTimeOffset.FromUnixTimeSeconds(message.Time),
                    message.Action,
                    message.Actor.ID,
                    composeService));
        }
        catch
        {
            // A faulty subscriber must not kill the events stream.
        }
    }

    private static DockerContainerState MapContainer(ContainerListResponse container)
    {
        var health = ParseHealth(container.Status);
        var ports = container.Ports?
            .Where(port => port.PublicPort > 0)
            .Select(port => (int)port.PublicPort)
            .Distinct()
            .ToArray() ?? Array.Empty<int>();

        return new DockerContainerState(
            container.ID,
            (container.Names?.FirstOrDefault() ?? string.Empty).TrimStart('/'),
            string.Equals(container.State, "running", StringComparison.OrdinalIgnoreCase),
            0,
            health,
            Label(container.Labels, ContainerTargetResolver.ProjectLabel),
            Label(container.Labels, ContainerTargetResolver.ServiceLabel),
            container.Image,
            ports,
            StartedAt: null);
    }

    private static DockerContainerState MapInspected(ContainerInspectResponse inspected)
    {
        var state = inspected.State;

        return new DockerContainerState(
            inspected.ID,
            (inspected.Name ?? string.Empty).TrimStart('/'),
            state?.Running ?? false,
            (int)(state?.ExitCode ?? 0),
            state?.Health?.Status,
            Label(inspected.Config?.Labels, ContainerTargetResolver.ProjectLabel),
            Label(inspected.Config?.Labels, ContainerTargetResolver.ServiceLabel),
            inspected.Config?.Image,
            Array.Empty<int>(),
            ParseTimestamp(state?.StartedAt));
    }

    private static string? ParseHealth(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return null;
        }

        if (status.Contains("(unhealthy)", StringComparison.OrdinalIgnoreCase))
        {
            return "unhealthy";
        }

        if (status.Contains("(healthy)", StringComparison.OrdinalIgnoreCase))
        {
            return "healthy";
        }

        if (status.Contains("(health: starting)", StringComparison.OrdinalIgnoreCase))
        {
            return "starting";
        }

        return null;
    }

    private static string? Label(IDictionary<string, string>? labels, string key) =>
        labels is not null && labels.TryGetValue(key, out var value) ? value : null;

    private static DateTimeOffset? ParseTimestamp(string? value) =>
        DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var timestamp)
            ? timestamp
            : null;

    private static bool TryTakeLine(StringBuilder pending, out string line)
    {
        for (var index = 0; index < pending.Length; index++)
        {
            if (pending[index] != '\n')
            {
                continue;
            }

            var end = index > 0 && pending[index - 1] == '\r' ? index - 1 : index;
            line = pending.ToString(0, end);
            pending.Remove(0, index + 1);
            return true;
        }

        line = string.Empty;
        return false;
    }

    private static (DateTimeOffset Timestamp, string Text) SplitTimestamp(string line, DateTimeOffset fallback)
    {
        var space = line.IndexOf(' ');

        if (space > 0 &&
            DateTimeOffset.TryParse(
                line[..space],
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var timestamp))
        {
            return (timestamp, line[(space + 1)..]);
        }

        return (fallback, line);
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

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        if (_eventsTask is not null)
        {
            try
            {
                await _eventsTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // Do not block shutdown on the events stream.
            }
        }

        if (_ownsClient)
        {
            _client.Dispose();
        }

        _cts.Dispose();
    }

    private sealed class StreamState
    {
        public Decoder Decoder { get; } = Encoding.UTF8.GetDecoder();

        public StringBuilder Pending { get; } = new();
    }

    /// <summary>Synchronous <see cref="IProgress{T}"/> so samples are queued in stream order.</summary>
    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _report;

        public InlineProgress(Action<T> report) => _report = report;

        public void Report(T value) => _report(value);
    }
}
