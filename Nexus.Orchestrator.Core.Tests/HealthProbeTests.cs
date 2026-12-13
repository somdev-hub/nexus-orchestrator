using System.Net;
using System.Net.Sockets;
using System.Text;
using Nexus.Orchestrator.Core.Health;
using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class HealthProbeTests
{
    [Fact]
    public async Task Tcp_probe_succeeds_when_the_port_accepts()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var probe = new HealthProbe();

            var result = await probe.CheckAsync(new HealthDefinition
            {
                Type = HealthCheckType.Tcp,
                Host = "127.0.0.1",
                Port = port,
                TimeoutSeconds = 3
            });

            Assert.True(result.IsHealthy, result.Message);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Tcp_probe_fails_when_nothing_listens()
    {
        var port = await GetFreePortAsync();
        using var probe = new HealthProbe();

        var result = await probe.CheckAsync(new HealthDefinition
        {
            Type = HealthCheckType.Tcp,
            Host = "127.0.0.1",
            Port = port,
            TimeoutSeconds = 2
        });

        Assert.False(result.IsHealthy);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Fact]
    public async Task Http_probe_checks_status_code_and_body_marker()
    {
        const string body = "{\"status\":\"UP\"}";
        var (port, server) = StartHttpServer(200, body, connections: 2);

        using var probe = new HealthProbe();

        var healthy = await probe.CheckAsync(new HealthDefinition
        {
            Type = HealthCheckType.Http,
            Url = $"http://127.0.0.1:{port}/actuator/health",
            ExpectStatus = 200,
            BodyContains = "\"status\":\"UP\"",
            TimeoutSeconds = 5
        });

        Assert.True(healthy.IsHealthy, healthy.Message);

        var wrongMarker = await probe.CheckAsync(new HealthDefinition
        {
            Type = HealthCheckType.Http,
            Url = $"http://127.0.0.1:{port}/actuator/health",
            ExpectStatus = 200,
            BodyContains = "\"status\":\"DOWN\"",
            TimeoutSeconds = 5
        });

        Assert.False(wrongMarker.IsHealthy);
        Assert.Contains("does not contain", wrongMarker.Message, StringComparison.Ordinal);

        await server;
    }

    [Fact]
    public async Task Http_probe_rejects_unexpected_status()
    {
        var (port, server) = StartHttpServer(503, "down");

        using var probe = new HealthProbe();
        var result = await probe.CheckAsync(new HealthDefinition
        {
            Type = HealthCheckType.Http,
            Url = $"http://127.0.0.1:{port}/",
            ExpectStatus = 200,
            TimeoutSeconds = 5
        });

        Assert.False(result.IsHealthy);
        Assert.Contains("503", result.Message, StringComparison.Ordinal);

        await server;
    }

    [Fact]
    public async Task Http_probe_accepts_a_configured_status_range_and_still_rejects_5xx()
    {
        var (redirectPort, redirectServer) = StartHttpServer(307, string.Empty, connections: 1);
        var (errorPort, errorServer) = StartHttpServer(503, "down");

        using var probe = new HealthProbe();

        var accepted = await probe.CheckAsync(new HealthDefinition
        {
            Type = HealthCheckType.Http,
            Url = $"http://127.0.0.1:{redirectPort}/",
            ExpectStatus = 200,
            AcceptedStatuses = new[] { "300-399" },
            TimeoutSeconds = 5
        });

        Assert.True(accepted.IsHealthy, accepted.Message);

        var serverError = await probe.CheckAsync(new HealthDefinition
        {
            Type = HealthCheckType.Http,
            Url = $"http://127.0.0.1:{errorPort}/",
            ExpectStatus = 503,
            AcceptedStatuses = new[] { "500-599" },
            TimeoutSeconds = 5
        });

        Assert.False(serverError.IsHealthy);
        Assert.Contains("5xx", serverError.Message, StringComparison.Ordinal);

        await redirectServer;
        await errorServer;
    }

    [Fact]
    public async Task Probe_without_configuration_is_healthy()
    {
        using var probe = new HealthProbe();
        var result = await probe.CheckAsync(null);

        Assert.True(result.IsHealthy);
    }

    private static async Task<int> GetFreePortAsync()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            using var client = new TcpClient();
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromMilliseconds(250));
            }
            catch (Exception ex) when (ex is SocketException or TimeoutException or OperationCanceledException)
            {
                // The OS could reuse the released port, so only claim it after a real connect fails.
                return port;
            }
        }

        throw new InvalidOperationException("Could not reserve a port that is closed.");
    }

    private static (int Port, Task Server) StartHttpServer(int status, string body, int connections = 1)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var server = Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < connections; i++)
                {
                    using var acceptCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    using var client = await listener.AcceptTcpClientAsync(acceptCts.Token);
                    using var stream = client.GetStream();

                    var buffer = new byte[8192];
                    var read = await stream.ReadAtLeastAsync(buffer, minimumBytes: 1);
                    if (read == 0)
                    {
                        continue;
                    }

                    var reason = status == 200 ? "OK" : "Service Unavailable";
                    var response =
                        $"HTTP/1.1 {status} {reason}\r\n" +
                        "Content-Type: application/json\r\n" +
                        $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
                        "Connection: close\r\n\r\n" +
                        body;

                    var bytes = Encoding.ASCII.GetBytes(response);
                    await stream.WriteAsync(bytes);
                    await stream.FlushAsync();
                }
            }
            finally
            {
                listener.Stop();
            }
        });

        return (port, server);
    }
}
