using Nexus.Orchestrator.Core.Configuration;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class WorkspaceConfigTests
{
    [Fact]
    public void Loads_workspaces_and_flattens_the_active_one()
    {
        using var temp = new TempDirectory();
        var backendRoot = temp.CreateDirectory("backend");
        var frontendRoot = temp.CreateDirectory("frontend");
        temp.CreateDirectory("backend/iam");
        temp.CreateDirectory("frontend/web");

        var json = $$"""
            {
              "activeWorkspace": "frontend",
              "workspaces": [
                {
                  "id": "backend",
                  "name": "Backend",
                  "root": "{{TempDirectory.JsonPath(backendRoot)}}",
                  "services": [
                    { "id": "iam", "command": "java", "workingDirectory": "{repoRoot}/iam" }
                  ]
                },
                {
                  "id": "frontend",
                  "name": "Frontend",
                  "root": "{{TempDirectory.JsonPath(frontendRoot)}}",
                  "profiles": { "dev": ["web"] },
                  "services": [
                    {
                      "id": "web",
                      "command": "npm",
                      "workingDirectory": "{repoRoot}/web",
                      "ports": [3000]
                    }
                  ]
                }
              ]
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Issues));
        var config = Assert.IsType<Models.OrchestratorConfig>(result.Config);
        Assert.Equal(2, config.Workspaces.Count);
        Assert.Equal("frontend", config.ActiveWorkspace);
        Assert.Equal(frontendRoot, config.ResolvedRepoRoot);

        var service = Assert.Single(config.Services);
        Assert.Equal("web", service.Id);
        Assert.Equal(Path.Combine(frontendRoot, "web"), service.ResolvedWorkingDirectory);
        Assert.Equal(new[] { "web" }, config.ExpandProfile("dev"));
    }

    [Fact]
    public void Legacy_documents_are_imported_as_a_workspace_named_after_the_root()
    {
        using var temp = new TempDirectory();
        var root = temp.CreateDirectory("Project-Nexus");
        temp.CreateDirectory("Project-Nexus/service");

        var json = $$"""
            {
              "repoRoot": "{{TempDirectory.JsonPath(root)}}",
              "profiles": { "all": ["*"] },
              "services": [
                { "id": "iam", "command": "java", "workingDirectory": "{repoRoot}/service" }
              ]
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Issues));
        var config = Assert.IsType<Models.OrchestratorConfig>(result.Config);

        var workspace = Assert.Single(config.Workspaces);
        Assert.Equal("project-nexus", workspace.Id);
        Assert.Equal("Project Nexus", workspace.Name);
        Assert.Equal(root, workspace.ResolvedRoot);
        Assert.Equal(root, config.ResolvedRepoRoot);
        Assert.Equal("iam", Assert.Single(config.Services).Id);
    }

    [Fact]
    public void Reports_duplicate_workspace_ids()
    {
        using var temp = new TempDirectory();

        var json = """
            {
              "workspaces": [
                { "id": "nexus", "name": "One", "services": [] },
                { "id": "Nexus", "name": "Two", "services": [] }
              ]
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        Assert.Contains(
            result.Issues,
            issue => issue.Severity == ValidationSeverity.Error &&
                     issue.Message.Contains("Duplicate workspace id", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Unknown_active_workspace_falls_back_to_the_first()
    {
        using var temp = new TempDirectory();

        var json = """
            {
              "activeWorkspace": "missing",
              "workspaces": [
                { "id": "first", "name": "First", "services": [] },
                { "id": "second", "name": "Second", "services": [] }
              ]
            }
            """;

        var result = ConfigLoader.Parse(json, temp.Path);

        var config = Assert.IsType<Models.OrchestratorConfig>(result.Config);
        Assert.Equal("first", config.ActiveWorkspace);
        Assert.Contains(result.Warnings, issue => issue.Message.Contains("activeWorkspace"));
    }

    [Fact]
    public void Removing_a_service_cleans_profiles_and_dependencies()
    {
        using var temp = new TempDirectory();
        var root = temp.CreateDirectory("workspace");

        var json = $$"""
            {
              "activeWorkspace": "nexus",
              "workspaces": [
                {
                  "id": "nexus",
                  "name": "Nexus",
                  "root": "{{TempDirectory.JsonPath(root)}}",
                  "profiles": {
                    "backend": ["keycloak", "iam"],
                    "all": ["*"]
                  },
                  "services": [
                    { "id": "keycloak", "kind": "docker", "command": "docker" },
                    {
                      "id": "iam",
                      "command": "java",
                      "dependsOn": ["keycloak"]
                    }
                  ]
                }
              ]
            }
            """;

        var loaded = ConfigLoader.Parse(json, temp.Path);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Issues));

        var config = loaded.Config!;
        var workspace = config.ActiveWorkspaceDefinition!;

        Assert.True(WorkspaceEditor.RemoveService(workspace, "keycloak"));
        Assert.DoesNotContain(workspace.Services, service => service.Id == "keycloak");
        Assert.DoesNotContain(workspace.Profiles["backend"], id => id == "keycloak");
        Assert.Empty(workspace.Services.Single(service => service.Id == "iam").DependsOn);
        Assert.False(WorkspaceEditor.RemoveService(workspace, "missing"));

        // The cleaned document must still be valid, otherwise the app cannot reload it.
        var reloaded = ConfigLoader.Parse(ConfigWriter.Serialize(config), temp.Path);
        Assert.True(reloaded.IsValid, string.Join(Environment.NewLine, reloaded.Issues));
    }

    [Fact]
    public void Writer_round_trips_workspaces_and_services()
    {
        using var temp = new TempDirectory();
        var workspaceRoot = temp.CreateDirectory("workspace");
        temp.CreateDirectory("workspace/api");

        var json = $$"""
            {
              "activeWorkspace": "nexus",
              "workspaces": [
                {
                  "id": "nexus",
                  "name": "Nexus",
                  "root": "{{TempDirectory.JsonPath(workspaceRoot)}}",
                  "services": [
                    {
                      "id": "api",
                      "name": "API",
                      "group": "backend",
                      "command": "mvn",
                      "args": ["spring-boot:run"],
                      "workingDirectory": "{repoRoot}/api",
                      "ports": [8080],
                      "health": { "type": "http", "url": "http://localhost:8080/actuator/health" }
                    }
                  ]
                }
              ]
            }
            """;

        var loaded = ConfigLoader.Parse(json, temp.Path);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Issues));

        var target = Path.Combine(temp.Path, "services.json");
        ConfigWriter.Save(loaded.Config!, target);

        var raw = File.ReadAllText(target);
        Assert.Contains("\"workspaces\"", raw);
        Assert.DoesNotContain("\"repoRoot\"", raw);

        var roundTrip = ConfigLoader.LoadFromFile(target);
        Assert.True(roundTrip.IsValid, string.Join(Environment.NewLine, roundTrip.Issues));

        var config = roundTrip.Config!;
        Assert.Equal("nexus", config.ActiveWorkspace);
        var workspace = Assert.Single(config.Workspaces);
        Assert.Equal(workspaceRoot, workspace.ResolvedRoot);

        var service = Assert.Single(config.Services);
        Assert.Equal("API", service.Name);
        Assert.Equal(Models.ServiceKind.Process, service.Kind);
        Assert.Equal(new[] { 8080 }, service.Ports);
        Assert.Equal(Path.Combine(workspaceRoot, "api"), service.ResolvedWorkingDirectory);
        Assert.Equal(Models.HealthCheckType.Http, service.Health!.Type);
    }
}
