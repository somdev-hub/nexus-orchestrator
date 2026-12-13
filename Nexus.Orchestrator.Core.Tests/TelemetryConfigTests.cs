using Nexus.Orchestrator.Core.Configuration;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class TelemetryConfigTests
{
    [Fact]
    public void Telemetry_is_optional_and_is_not_serialized_when_absent()
    {
        using var temp = new TempDirectory();

        var result = ConfigLoader.Parse(
            ConfigWith("""{ "id": "core", "command": "java", "args": ["-jar", "app.jar"] }"""),
            temp.Path);

        Assert.True(result.IsValid, Describe(result.Issues));
        var service = Assert.Single(result.Config!.Services);
        Assert.Null(service.Telemetry);

        var serialized = ConfigWriter.Serialize(result.Config);
        Assert.DoesNotContain("\"telemetry\"", serialized);

        Assert.True(ConfigLoader.Parse(serialized, temp.Path).IsValid);
    }

    [Fact]
    public void Explicit_telemetry_round_trips()
    {
        using var temp = new TempDirectory();

        var result = ConfigLoader.Parse(
            ConfigWith("""
                {
                  "id": "nexus-suite",
                  "command": "npm",
                  "args": ["run", "dev"],
                  "telemetry": {
                    "kind": "scrape",
                    "baseUrl": "http://localhost:3000",
                    "metricsPath": "/api/metrics",
                    "intervalSeconds": 10,
                    "timeoutSeconds": 2,
                    "headers": { "Authorization": "Bearer local" }
                  }
                }
                """),
            temp.Path);

        Assert.True(result.IsValid, Describe(result.Issues));
        var telemetry = Assert.Single(result.Config!.Services).Telemetry;
        Assert.NotNull(telemetry);
        Assert.Equal(TelemetryKind.Scrape, telemetry!.Kind);
        Assert.Equal("http://localhost:3000", telemetry.BaseUrl);
        Assert.Equal("/api/metrics", telemetry.MetricsPath);
        Assert.Equal(10, telemetry.IntervalSeconds);
        Assert.Equal("Bearer local", telemetry.Headers["authorization"]);

        var serialized = ConfigWriter.Serialize(result.Config);
        Assert.Contains("\"telemetry\"", serialized);
        Assert.Contains("\"Scrape\"", serialized);

        var reparsed = ConfigLoader.Parse(serialized, temp.Path);
        Assert.True(reparsed.IsValid, Describe(reparsed.Issues));
        Assert.Equal(TelemetryKind.Scrape, Assert.Single(reparsed.Config!.Services).Telemetry!.Kind);
    }

    [Fact]
    public void Interval_and_timeout_are_clamped_with_warnings()
    {
        using var temp = new TempDirectory();

        var result = ConfigLoader.Parse(
            ConfigWith("""
                {
                  "id": "core",
                  "command": "java",
                  "telemetry": { "kind": "process", "intervalSeconds": 0, "timeoutSeconds": 999 }
                }
                """),
            temp.Path);

        Assert.True(result.IsValid, Describe(result.Issues));
        var telemetry = Assert.Single(result.Config!.Services).Telemetry!;

        Assert.Equal(1, telemetry.IntervalSeconds);
        Assert.Equal(30, telemetry.TimeoutSeconds);
        Assert.Equal(2, result.Issues.Count(issue => issue.Severity == ValidationSeverity.Warning));
    }

    [Fact]
    public void Invalid_base_url_is_an_error()
    {
        using var temp = new TempDirectory();

        var result = ConfigLoader.Parse(
            ConfigWith("""
                {
                  "id": "core",
                  "command": "java",
                  "telemetry": { "kind": "actuator", "baseUrl": "not-a-url" }
                }
                """),
            temp.Path);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, issue => issue.Message.Contains("telemetry.baseUrl", StringComparison.Ordinal));
    }

    [Fact]
    public void Docker_without_container_falls_back_to_process()
    {
        using var temp = new TempDirectory();

        var result = ConfigLoader.Parse(
            ConfigWith("""
                {
                  "id": "keycloak",
                  "kind": "docker",
                  "command": "docker",
                  "telemetry": { "kind": "docker" }
                }
                """),
            temp.Path);

        Assert.True(result.IsValid, Describe(result.Issues));
        Assert.Equal(TelemetryKind.Process, Assert.Single(result.Config!.Services).Telemetry!.Kind);
        Assert.Contains(result.Issues, issue => issue.Message.Contains("dockerContainer", StringComparison.Ordinal));
    }

    [Fact]
    public void Process_kind_ignores_endpoint_paths_with_a_warning()
    {
        using var temp = new TempDirectory();

        var result = ConfigLoader.Parse(
            ConfigWith("""
                {
                  "id": "core",
                  "command": "java",
                  "telemetry": { "kind": "process", "metricsPath": "/actuator/prometheus" }
                }
                """),
            temp.Path);

        Assert.True(result.IsValid, Describe(result.Issues));
        Assert.Contains(result.Issues, issue => issue.Message.Contains("ignored for kind 'process'", StringComparison.Ordinal));
    }

    [Fact]
    public void Unknown_kind_is_rejected()
    {
        using var temp = new TempDirectory();

        var result = ConfigLoader.Parse(
            ConfigWith("""
                {
                  "id": "core",
                  "command": "java",
                  "telemetry": { "kind": "prometheus-server" }
                }
                """),
            temp.Path);

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Trace_ui_url_is_trimmed_and_round_trips()
    {
        using var temp = new TempDirectory();

        var result = ConfigLoader.Parse(Document(""" "http://localhost:16686/" """), temp.Path);

        Assert.True(result.IsValid, Describe(result.Issues));
        Assert.Equal("http://localhost:16686", result.Config!.TraceUiUrl);
        Assert.Contains("\"traceUiUrl\"", ConfigWriter.Serialize(result.Config));
    }

    [Fact]
    public void Invalid_trace_ui_url_warns_and_is_cleared()
    {
        using var temp = new TempDirectory();

        var result = ConfigLoader.Parse(Document(""" "not-a-url" """), temp.Path);

        Assert.True(result.IsValid, Describe(result.Issues));
        Assert.Null(result.Config!.TraceUiUrl);
        Assert.Contains(result.Issues, issue =>
            issue.Severity == ValidationSeverity.Warning &&
            issue.Message.Contains("traceUiUrl", StringComparison.Ordinal));
    }

    private static string Document(string traceUiUrlJson) => $$"""
        {
          "activeWorkspace": "ws",
          "traceUiUrl": {{traceUiUrlJson}},
          "workspaces": [
            { "id": "ws", "name": "WS", "root": ".", "services": [] }
          ]
        }
        """;

    private static string ConfigWith(string serviceJson) => $$"""
        {
          "activeWorkspace": "ws",
          "workspaces": [
            {
              "id": "ws",
              "name": "WS",
              "root": ".",
              "services": [ {{serviceJson}} ]
            }
          ]
        }
        """;

    private static string Describe(IEnumerable<ValidationIssue> issues) =>
        string.Join("; ", issues.Select(issue => issue.ToString()));
}
