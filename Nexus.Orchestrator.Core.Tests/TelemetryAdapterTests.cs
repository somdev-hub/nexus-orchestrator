using System.Net;
using System.Net.Sockets;
using System.Text;
using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Core.Telemetry;
using Nexus.Orchestrator.Core.Telemetry.Adapters;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class TelemetryAdapterTests
{
    [Fact]
    public async Task Actuator_reads_metrics_and_health()
    {
        const string metrics = """
            # TYPE process_cpu_usage gauge
            process_cpu_usage 0.125
            process_memory_usage 2.0E8
            jvm_threads_live_threads 48
            process_uptime_seconds 90
            jvm_memory_used_bytes{area="heap",id="G1 Eden Space"} 104857600
            jvm_memory_max_bytes{area="heap",id="G1 Old Gen"} 536870912
            hikaricp_connections_active 3
            hikaricp_connections_pending 1
            hikaricp_connections_max 10
            application_ready_time_seconds 7.5
            http_server_requests_seconds_bucket{le="0.01"} 10
            http_server_requests_seconds_bucket{le="0.1"} 90
            http_server_requests_seconds_bucket{le="+Inf"} 100
            http_server_requests_seconds_count 100
            jvm_gc_pause_seconds_sum 1.5
            """;

        const string health =
            """{"status":"UP","components":{"db":{"status":"UP"},"diskSpace":{"status":"DOWN"}}}""";

        var (port, server) = HttpTestServer.Start(
            new Response(200, metrics),
            new Response(200, health, "application/json"));

        var adapter = new ActuatorAdapter();
        var snapshot = await adapter.CollectAsync(
            Definition(port), new TelemetryContext("core"), CancellationToken.None);

        await server;

        Assert.NotNull(snapshot);
        Assert.Equal(TelemetryKind.Actuator, snapshot!.Source);
        Assert.Equal(HealthState.Up, snapshot.Health);
        Assert.Equal(12.5, snapshot.CpuPercent);
        Assert.Equal(200_000_000, snapshot.WorkingSetBytes);
        Assert.Equal(48, snapshot.ThreadCount);
        Assert.Equal(TimeSpan.FromSeconds(90), snapshot.Uptime);
        Assert.Equal(104_857_600d, snapshot.HeapUsedBytes);
        Assert.Equal(536_870_912d, snapshot.HeapMaxBytes);
        Assert.Equal(3, snapshot.DbPoolActive);
        Assert.Equal(1, snapshot.DbPoolPending);
        Assert.Equal(10, snapshot.DbPoolMax);
        Assert.Equal(7.5, snapshot.StartupSeconds);
        Assert.Equal(100d, snapshot.RequestP95Ms);
        Assert.Null(snapshot.LastError);
        Assert.Contains(snapshot.Components, component =>
            component.Name == "db" && component.Status == "UP");
        Assert.Contains(snapshot.Components, component =>
            component.Name == "diskSpace" && component.Status == "DOWN");
    }

    [Fact]
    public async Task Actuator_404_keeps_the_process_snapshot_but_hints()
    {
        var (port, server) = HttpTestServer.Start(new Response(404, "not found"));

        var snapshot = await new ActuatorAdapter()
            .CollectAsync(Definition(port), new TelemetryContext("core"), CancellationToken.None);

        await server;

        Assert.NotNull(snapshot);
        Assert.Equal(TelemetryKind.Actuator, snapshot!.Source);
        Assert.Contains("prometheus", snapshot.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Actuator_computes_rates_from_consecutive_scrapes()
    {
        var (port, server) = HttpTestServer.Start(
            new Response(200, "http_server_requests_seconds_count 10\njvm_gc_pause_seconds_sum 1.0\n"),
            new Response(200, """{"status":"UP"}""", "application/json"),
            new Response(200, "http_server_requests_seconds_count 20\njvm_gc_pause_seconds_sum 1.2\n"),
            new Response(200, """{"status":"UP"}""", "application/json"));

        var adapter = new ActuatorAdapter();
        var context = new TelemetryContext("core");

        var first = await adapter.CollectAsync(Definition(port), context, CancellationToken.None);
        await Task.Delay(60);
        var second = await adapter.CollectAsync(Definition(port), context, CancellationToken.None);

        await server;

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(first!.RequestRatePerSecond);
        Assert.NotNull(second!.RequestRatePerSecond);
        Assert.True(second.RequestRatePerSecond > 0, $"rate was {second.RequestRatePerSecond}");
        Assert.NotNull(second.GcPauseMsPerSecond);
        Assert.True(second.GcPauseMsPerSecond > 0, $"gc was {second.GcPauseMsPerSecond}");
        Assert.Equal(20d, context.LastRequestsTotal);
    }

    [Fact]
    public async Task Scrape_reads_node_metrics()
    {
        const string metrics = """
            process_cpu_usage 0.5
            process_resident_memory_bytes 1.5E8
            process_uptime_seconds 30
            nodejs_heap_size_used_bytes 7.0E7
            nodejs_heap_size_total_bytes 1.2E8
            nodejs_eventloop_lag_p99_seconds 0.012
            http_requests_total 500
            """;

        var (port, server) = HttpTestServer.Start(new Response(200, metrics));

        var definition = Definition(
            port,
            kind: TelemetryKind.Scrape,
            metricsPath: "/api/metrics",
            healthPath: null);

        var snapshot = await new ScrapeAdapter()
            .CollectAsync(definition, new TelemetryContext("core"), CancellationToken.None);

        await server;

        Assert.NotNull(snapshot);
        Assert.Equal(TelemetryKind.Scrape, snapshot!.Source);
        Assert.Equal(50d, snapshot.CpuPercent);
        Assert.Equal(150_000_000, snapshot.WorkingSetBytes);
        Assert.Equal(TimeSpan.FromSeconds(30), snapshot.Uptime);
        Assert.Equal(70_000_000d, snapshot.HeapUsedBytes);
        Assert.Equal(120_000_000d, snapshot.HeapMaxBytes);
        Assert.Equal(12d, snapshot.EventLoopLagMs);
        Assert.Null(snapshot.RequestRatePerSecond);
        Assert.Null(snapshot.LastError);
    }

    [Fact]
    public async Task Scrape_404_hints_instead_of_failing()
    {
        var (port, server) = HttpTestServer.Start(new Response(404, "nope"));

        var definition = Definition(
            port,
            kind: TelemetryKind.Scrape,
            metricsPath: "/api/metrics",
            healthPath: null);

        var snapshot = await new ScrapeAdapter()
            .CollectAsync(definition, new TelemetryContext("core"), CancellationToken.None);

        await server;

        Assert.NotNull(snapshot);
        Assert.Equal(TelemetryKind.Scrape, snapshot!.Source);
        Assert.Contains("/api/metrics", snapshot.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_keeps_local_process_numbers_and_takes_endpoint_fields()
    {
        var process = new MetricSnapshot(
            "core",
            DateTimeOffset.UtcNow,
            TelemetryKind.Process,
            HealthState.Up,
            Array.Empty<HealthComponent>(),
            4d,
            512_000_000,
            400_000_000,
            40,
            900,
            TimeSpan.FromMinutes(3),
            null, null,
            null, null,
            null, null,
            null, null, null,
            null,
            null,
            null,
            null);

        var endpoint = new MetricSnapshot(
            "core",
            DateTimeOffset.UtcNow,
            TelemetryKind.Actuator,
            HealthState.Degraded,
            new[] { new HealthComponent("db", "DOWN") },
            99d,
            null,
            null,
            52,
            null,
            TimeSpan.FromMinutes(5),
            2d,
            null,
            12d,
            240d,
            100_000_000d,
            200_000_000d,
            4, 1, 10,
            null,
            6d,
            9.5,
            null);

        var merged = process.MergeEndpoint(endpoint);

        Assert.Equal(TelemetryKind.Actuator, merged.Source);
        Assert.Equal(HealthState.Degraded, merged.Health);
        Assert.Equal("db", Assert.Single(merged.Components).Name);
        Assert.Equal(99d, merged.CpuPercent);
        Assert.Equal(512_000_000, merged.WorkingSetBytes);
        Assert.Equal(52, merged.ThreadCount);
        Assert.Equal(TimeSpan.FromMinutes(5), merged.Uptime);
        Assert.Equal(2d, merged.ErrorRatePerMinute);
        Assert.Equal(12d, merged.RequestRatePerSecond);
        Assert.Equal(240d, merged.RequestP95Ms);
        Assert.Equal(100_000_000d, merged.HeapUsedBytes);
        Assert.Equal(4, merged.DbPoolActive);
        Assert.Equal(6d, merged.GcPauseMsPerSecond);
        Assert.Equal(9.5, merged.StartupSeconds);
    }

    [Fact]
    public void Endpoint_error_is_carried_only_when_present()
    {
        var process = MetricSnapshot.Empty("core", TelemetryKind.Process, DateTimeOffset.UtcNow);

        Assert.Null(process.WithEndpointError(null).LastError);
        Assert.Null(process.WithEndpointError("  ").LastError);
        Assert.Equal("endpoint down", process.WithEndpointError("endpoint down").LastError);
    }

    private static ServiceDefinition Definition(
        int port,
        TelemetryKind kind = TelemetryKind.Actuator,
        string? metricsPath = "/actuator/prometheus",
        string? healthPath = "/actuator/health") => new()
    {
        Id = "core",
        Ports = { port },
        Telemetry = new TelemetryDefinition
        {
            Kind = kind,
            BaseUrl = $"http://127.0.0.1:{port}",
            MetricsPath = metricsPath,
            HealthPath = healthPath,
            TimeoutSeconds = 5
        }
    };

    private sealed record Response(int Status, string Body, string ContentType = "text/plain");

    private static class HttpTestServer
    {
        /// <summary>
        /// Minimal one-response-per-connection HTTP server. Responses are served in order, which
        /// matches how an adapter issues its requests (metrics first, then health).
        /// </summary>
        public static (int Port, Task Completion) Start(params Response[] responses)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var completion = Task.Run(async () =>
            {
                try
                {
                    foreach (var response in responses)
                    {
                        using var acceptCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                        using var client = await listener.AcceptTcpClientAsync(acceptCts.Token);
                        using var stream = client.GetStream();

                        var buffer = new byte[8192];
                        await stream.ReadAtLeastAsync(buffer, minimumBytes: 1);

                        var body = Encoding.UTF8.GetBytes(response.Body);
                        var head =
                            $"HTTP/1.1 {response.Status} {Reason(response.Status)}\r\n" +
                            $"Content-Type: {response.ContentType}\r\n" +
                            $"Content-Length: {body.Length}\r\n" +
                            "Connection: close\r\n\r\n";

                        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                        await stream.WriteAsync(body);
                        await stream.FlushAsync();
                    }
                }
                finally
                {
                    listener.Stop();
                }
            });

            return (port, completion);
        }

        private static string Reason(int status) => status switch
        {
            200 => "OK",
            404 => "Not Found",
            _ => "Status"
        };
    }
}
