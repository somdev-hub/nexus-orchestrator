using System.Diagnostics;
using System.Net.Sockets;
using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Health;

/// <summary>
/// Checks whether a service is actually serving (HTTP status / body marker or TCP accept),
/// not merely whether its process is alive.
/// </summary>
public sealed class HealthProbe : IDisposable
{
    private readonly HttpClient _http;
    private bool _disposed;

    public HealthProbe(HttpMessageHandler? handler = null)
    {
        handler ??= new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AllowAutoRedirect = false
        };

        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<HealthProbeResult> CheckAsync(
        HealthDefinition? health,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (health is null || health.Type == HealthCheckType.None)
        {
            return HealthProbeResult.Healthy(TimeSpan.Zero, "No health check configured");
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(health.TimeoutSeconds, 1, 120));
        var stopwatch = Stopwatch.StartNew();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            return health.Type switch
            {
                HealthCheckType.Http => await CheckHttpAsync(health, stopwatch, cts.Token).ConfigureAwait(false),
                HealthCheckType.Tcp => await CheckTcpAsync(health, stopwatch, cts.Token).ConfigureAwait(false),
                _ => HealthProbeResult.Healthy(stopwatch.Elapsed, "No health check configured")
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return HealthProbeResult.Unhealthy(
                stopwatch.Elapsed,
                $"Timed out after {timeout.TotalSeconds:0.#}s");
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException)
        {
            return HealthProbeResult.Unhealthy(stopwatch.Elapsed, ex.Message);
        }
    }

    private async Task<HealthProbeResult> CheckHttpAsync(
        HealthDefinition health,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(health.Url) ||
            !Uri.TryCreate(health.Url, UriKind.Absolute, out var url))
        {
            return HealthProbeResult.Unhealthy(stopwatch.Elapsed, "health.url is not a valid absolute URL");
        }

        using var response = await _http
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        var status = (int)response.StatusCode;
        if (status >= 500)
        {
            return HealthProbeResult.Unhealthy(
                stopwatch.Elapsed,
                $"HTTP {status} (5xx is never healthy)");
        }

        if (!health.IsStatusAccepted(status))
        {
            var expectation = health.AcceptedStatuses is { Count: > 0 } patterns
                ? "accepted statuses " + string.Join(", ", patterns)
                : $"expected {health.ExpectStatus}";

            return HealthProbeResult.Unhealthy(
                stopwatch.Elapsed,
                $"HTTP {status} ({expectation})");
        }

        if (!string.IsNullOrEmpty(health.BodyContains))
        {
            var body = await response.Content
                .ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);

            if (!body.Contains(health.BodyContains, StringComparison.Ordinal))
            {
                return HealthProbeResult.Unhealthy(
                    stopwatch.Elapsed,
                    $"Response body does not contain '{health.BodyContains}'");
            }
        }

        return HealthProbeResult.Healthy(stopwatch.Elapsed, $"HTTP {status}");
    }

    private static async Task<HealthProbeResult> CheckTcpAsync(
        HealthDefinition health,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(health.Host) || health.Port is null or <= 0 or > 65535)
        {
            return HealthProbeResult.Unhealthy(stopwatch.Elapsed, "health.host / health.port are not configured");
        }

        using var client = new TcpClient();
        await client.ConnectAsync(health.Host, health.Port.Value, cancellationToken).ConfigureAwait(false);

        return HealthProbeResult.Healthy(
            stopwatch.Elapsed,
            $"TCP {health.Host}:{health.Port.Value} accepted");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _http.Dispose();
    }
}
