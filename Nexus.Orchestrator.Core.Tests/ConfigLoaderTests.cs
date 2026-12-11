using Nexus.Orchestrator.Core.Configuration;
using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class ConfigLoaderTests
{
    [Fact]
    public void Loads_services_resolves_paths_and_merges_environment()
    {
        using var temp = new TempDirectory();
        temp.CreateDirectory("backend");
        temp.CreateFile(".env", """
            # shared backend environment
            FOO=from_file
            QUOTED="hello world"
            """);

        var json = $$"""
            {
              "repoRoot": "{{TempDirectory.JsonPath(temp.Path)}}",
              "profiles": { "backend": ["iam"] },
              "services": [
                {
                  "id": "iam",
                  "name": "IAM",
                  "command": "java",
                  "args": ["-jar", "app.jar"],
                  "workingDirectory": "{repoRoot}/backend",
                  "envFile": "{repoRoot}/.env",
                  "env": { "FOO": "explicit", "BAZ": "qux" },
                  "ports": [8080],
                  "health": {
                    "type": "http",
                    "url": "http://localhost:8080/actuator/health",
                    "bodyContains": "\"status\":\"UP\""
                  },
                  "startupLogPattern": "Started IamApplication in",
                  "restart": {
                    "policy": "on-failure",
                    "maxRestarts": 3,
                    "backoffSeconds": [1, 2]
                  }
                }
              ]
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Issues));
        var config = Assert.IsType<OrchestratorConfig>(result.Config);
        Assert.Equal(temp.Path, config.ResolvedRepoRoot);

        var service = Assert.Single(config.Services);
        Assert.Equal("IAM", service.Name);
        Assert.Equal(Path.Combine(temp.Path, "backend"), service.ResolvedWorkingDirectory);
        Assert.Equal("explicit", service.EffectiveEnvironment["FOO"]);
        Assert.Equal("hello world", service.EffectiveEnvironment["QUOTED"]);
        Assert.Equal("qux", service.EffectiveEnvironment["BAZ"]);
        Assert.Equal("-Djansi.force=true", service.EffectiveEnvironment["MAVEN_OPTS"]);
        Assert.Equal(RestartPolicy.OnFailure, service.Restart.Policy);
        Assert.NotNull(service.StartupLogRegex);
        Assert.Matches(service.StartupLogRegex!, "Started IamApplication in 3.2 seconds");
        Assert.Equal(new[] { "iam" }, config.ExpandProfile("backend"));
    }

    [Fact]
    public void Preserves_explicit_ANSI_environment_settings()
    {
        using var temp = new TempDirectory();
        var json = $$"""
            {
              "repoRoot": "{{TempDirectory.JsonPath(temp.Path)}}",
              "services": [
                {
                  "id": "iam",
                  "command": "java",
                  "env": {
                    "FORCE_COLOR": "0",
                    "MAVEN_OPTS": "-Xmx1g"
                  }
                }
              ]
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Issues));
        var service = Assert.Single(result.Config!.Services);
        Assert.Equal("0", service.EffectiveEnvironment["FORCE_COLOR"]);
        Assert.Equal("-Xmx1g", service.EffectiveEnvironment["MAVEN_OPTS"]);
    }

    [Fact]
    public void Reports_duplicate_service_ids()
    {
        using var temp = new TempDirectory();
        var json = $$"""
            {
              "repoRoot": "{{TempDirectory.JsonPath(temp.Path)}}",
              "services": [
                { "id": "core", "command": "java" },
                { "id": "Core", "command": "java" }
              ]
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, issue => issue.Message.Contains("Duplicate service id", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Reports_unknown_dependency()
    {
        using var temp = new TempDirectory();
        var json = $$"""
            {
              "repoRoot": "{{TempDirectory.JsonPath(temp.Path)}}",
              "services": [
                { "id": "core", "command": "java", "dependsOn": ["iam"] }
              ]
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, issue => issue.Message.Contains("Unknown dependency 'iam'", StringComparison.Ordinal));
    }

    [Fact]
    public void Detects_dependency_cycles()
    {
        using var temp = new TempDirectory();
        var json = $$"""
            {
              "repoRoot": "{{TempDirectory.JsonPath(temp.Path)}}",
              "services": [
                { "id": "a", "command": "java", "dependsOn": ["b"] },
                { "id": "b", "command": "java", "dependsOn": ["a"] }
              ]
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, issue => issue.Message.Contains("Dependency cycle", StringComparison.Ordinal));
    }

    [Fact]
    public void Rejects_endpoint_without_health_check()
    {
        using var temp = new TempDirectory();
        var json = $$"""
            {
              "repoRoot": "{{TempDirectory.JsonPath(temp.Path)}}",
              "services": [
                { "id": "supabase", "kind": "endpoint" }
              ]
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, issue => issue.Message.Contains("require a health check", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Parses_docker_tcp_health_and_always_restart()
    {
        using var temp = new TempDirectory();
        var json = $$"""
            {
              "repoRoot": "{{TempDirectory.JsonPath(temp.Path)}}",
              "services": [
                {
                  "id": "redis",
                  "kind": "docker",
                  "command": "docker",
                  "args": ["run", "-d", "redis"],
                  "stopArgs": ["stop", "redis"],
                  "ports": [6060],
                  "health": { "type": "tcp", "host": "localhost", "port": 6060 },
                  "restart": { "policy": "always" }
                }
              ]
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Issues));
        var service = Assert.Single(result.Config!.Services);
        Assert.Equal(ServiceKind.Docker, service.Kind);
        Assert.Equal(HealthCheckType.Tcp, service.Health!.Type);
        Assert.Equal(RestartPolicy.Always, service.Restart.Policy);
        Assert.DoesNotContain(result.Warnings, issue => issue.Message.Contains("stopCommand", StringComparison.Ordinal));
    }

    [Fact]
    public void Rejects_invalid_http_health_url()
    {
        using var temp = new TempDirectory();
        var json = $$"""
            {
              "repoRoot": "{{TempDirectory.JsonPath(temp.Path)}}",
              "services": [
                {
                  "id": "api",
                  "command": "java",
                  "health": { "type": "http", "url": "localhost:8080/actuator/health" }
                }
              ]
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, issue => issue.Message.Contains("health.url", StringComparison.Ordinal));
    }

    [Fact]
    public void Reports_unresolved_environment_variable_in_repo_root()
    {
        using var temp = new TempDirectory();
        var json = """
            {
              "repoRoot": "%NEXUS_REPO_DOES_NOT_EXIST_42%",
              "services": []
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, issue => issue.Message.Contains("Unresolved environment variable", StringComparison.Ordinal));
    }

    [Fact]
    public void Expands_star_profile_to_all_services()
    {
        using var temp = new TempDirectory();
        var json = $$"""
            {
              "repoRoot": "{{TempDirectory.JsonPath(temp.Path)}}",
              "profiles": { "all": ["*"] },
              "services": [
                { "id": "a", "command": "java" },
                { "id": "b", "command": "java" }
              ]
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Issues));
        Assert.Equal(new[] { "a", "b" }, result.Config!.ExpandProfile("all"));
    }

    [Fact]
    public void Committed_example_config_loads_without_errors()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "services.example.json");
        Assert.True(File.Exists(path), $"Example config was not copied to the test output: {path}");

        var result = ConfigLoader.LoadFromFile(path);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
        Assert.Equal(13, result.Config!.Services.Count);
        Assert.Equal(
            13,
            result.Config.Services
                .Select(service => service.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count());
    }
}
