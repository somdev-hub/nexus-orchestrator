using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Configuration;

/// <summary>
/// Loads and validates services.json. Validation never throws for user data problems;
/// it returns a list of issues so the UI can show an actionable error page.
/// </summary>
public static class ConfigLoader
{
    private static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();

    public static ConfigLoadResult LoadFromFile(string path, string? repoRootOverride = null)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ConfigLoadResult.Failed(ValidationIssue.Error($"Invalid config path '{path}': {ex.Message}"));
        }

        if (!File.Exists(fullPath))
        {
            return ConfigLoadResult.Failed(ValidationIssue.Error($"Config file not found: {fullPath}"));
        }

        string json;
        try
        {
            json = File.ReadAllText(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ConfigLoadResult.Failed(ValidationIssue.Error($"Could not read config file '{fullPath}': {ex.Message}"));
        }

        var directory = Path.GetDirectoryName(fullPath);
        return Parse(json, string.IsNullOrEmpty(directory) ? Environment.CurrentDirectory : directory, repoRootOverride);
    }

    public static ConfigLoadResult Parse(
        string json,
        string configDirectory,
        string? repoRootOverride = null)
    {
        var issues = new List<ValidationIssue>();

        OrchestratorConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<OrchestratorConfig>(json, SerializerOptions);
        }
        catch (JsonException ex)
        {
            return ConfigLoadResult.Failed(ValidationIssue.Error($"Invalid JSON: {ex.Message}"));
        }
        catch (NotSupportedException ex)
        {
            return ConfigLoadResult.Failed(ValidationIssue.Error($"Unsupported configuration: {ex.Message}"));
        }

        if (config is null)
        {
            return ConfigLoadResult.Failed(ValidationIssue.Error("Configuration document is empty."));
        }

        config.Services ??= new List<ServiceDefinition>();
        config.Profiles = new Dictionary<string, List<string>>(
            config.Profiles ?? new Dictionary<string, List<string>>(),
            StringComparer.OrdinalIgnoreCase);

        if (!PathResolver.TryResolveRepoRoot(config.RepoRoot, repoRootOverride, configDirectory, out var repoRoot, out var rootError))
        {
            issues.Add(ValidationIssue.Error(rootError ?? "Could not resolve repoRoot."));
            repoRoot = configDirectory;
        }

        config.ResolvedRepoRoot = repoRoot;
        if (!Directory.Exists(repoRoot))
        {
            issues.Add(ValidationIssue.Warning($"Repository root does not exist: {repoRoot}"));
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in config.Services)
        {
            if (service is null)
            {
                issues.Add(ValidationIssue.Error("A service entry is null."));
                continue;
            }

            NormalizeService(service, repoRoot, issues);

            if (service.Id.Length == 0)
            {
                continue;
            }

            if (!ids.Add(service.Id))
            {
                issues.Add(ValidationIssue.Error($"Duplicate service id '{service.Id}'.", service.Id));
            }
        }

        ValidateDependencies(config, issues);
        ValidateProfiles(config, issues);

        return new ConfigLoadResult { Config = config, Issues = issues };
    }

    private static void NormalizeService(
        ServiceDefinition service,
        string repoRoot,
        ICollection<ValidationIssue> issues)
    {
        service.Id = service.Id?.Trim() ?? string.Empty;
        service.Name = string.IsNullOrWhiteSpace(service.Name) ? service.Id : service.Name.Trim();
        service.Group = string.IsNullOrWhiteSpace(service.Group) ? null : service.Group.Trim();

        if (service.Id.Length == 0)
        {
            issues.Add(ValidationIssue.Error("Service id is required."));
            return;
        }

        service.Args ??= new List<string>();
        service.StopArgs ??= new List<string>();
        service.Ports ??= new List<int>();
        service.DependsOn ??= new List<string>();
        service.Restart ??= new RestartOptions();
        service.Restart.BackoffSeconds ??= new List<int>();

        service.Env = new Dictionary<string, string>(
            service.Env ?? new Dictionary<string, string>(),
            StringComparer.OrdinalIgnoreCase);

        foreach (var port in service.Ports)
        {
            if (port is < 1 or > 65535)
            {
                issues.Add(ValidationIssue.Error($"Invalid port {port}; expected 1-65535.", service.Id));
            }
        }

        service.Ports = service.Ports.Where(p => p is >= 1 and <= 65535).Distinct().ToList();

        if (service.StartTimeoutSeconds is < 1 or > 3600)
        {
            issues.Add(ValidationIssue.Warning(
                $"startTimeoutSeconds {service.StartTimeoutSeconds} is out of range; using 120.", service.Id));
            service.StartTimeoutSeconds = 120;
        }

        if (service.StopTimeoutSeconds is < 1 or > 600)
        {
            issues.Add(ValidationIssue.Warning(
                $"stopTimeoutSeconds {service.StopTimeoutSeconds} is out of range; using 15.", service.Id));
            service.StopTimeoutSeconds = 15;
        }

        if (service.Restart.MaxRestarts < 0)
        {
            issues.Add(ValidationIssue.Error("restart.maxRestarts cannot be negative.", service.Id));
        }

        if (service.Restart.BackoffSeconds.Any(value => value < 0))
        {
            issues.Add(ValidationIssue.Error("restart.backoffSeconds cannot contain negative values.", service.Id));
        }

        if (service.Restart.BackoffSeconds.Count == 0)
        {
            service.Restart.BackoffSeconds = new List<int> { 2, 5, 10, 30 };
        }

        if (!string.IsNullOrWhiteSpace(service.StartupLogPattern))
        {
            try
            {
                service.StartupLogRegex = new Regex(
                    service.StartupLogPattern,
                    RegexOptions.Compiled | RegexOptions.CultureInvariant,
                    TimeSpan.FromSeconds(2));
            }
            catch (ArgumentException ex)
            {
                issues.Add(ValidationIssue.Error($"Invalid startupLogPattern: {ex.Message}", service.Id));
            }
        }

        if (service.Kind is ServiceKind.Process or ServiceKind.Docker)
        {
            if (string.IsNullOrWhiteSpace(service.Command))
            {
                issues.Add(ValidationIssue.Error("command is required for process and docker services.", service.Id));
            }

            var workingDirectory = string.IsNullOrWhiteSpace(service.WorkingDirectory)
                ? repoRoot
                : service.WorkingDirectory.Trim();

            if (PathResolver.TryResolve(workingDirectory, repoRoot, out var resolvedWorkingDirectory, out var workDirError))
            {
                service.ResolvedWorkingDirectory = resolvedWorkingDirectory;
                if (!Directory.Exists(resolvedWorkingDirectory))
                {
                    issues.Add(ValidationIssue.Warning(
                        $"Working directory does not exist: {resolvedWorkingDirectory}", service.Id));
                }
            }
            else
            {
                issues.Add(ValidationIssue.Error(workDirError ?? "Invalid workingDirectory.", service.Id));
            }

            if (service.Kind == ServiceKind.Docker &&
                string.IsNullOrWhiteSpace(service.StopCommand) &&
                service.StopArgs.Count == 0)
            {
                issues.Add(ValidationIssue.Warning(
                    "Docker services should define stopCommand/stopArgs; otherwise the container may keep running after stop.",
                    service.Id));
            }
        }
        else if (!string.IsNullOrWhiteSpace(service.Command))
        {
            issues.Add(ValidationIssue.Warning(
                "command is ignored for endpoint services.", service.Id));
        }

        if (!string.IsNullOrWhiteSpace(service.EnvFile))
        {
            if (PathResolver.TryResolve(service.EnvFile, repoRoot, out var resolvedEnvFile, out var envError))
            {
                service.ResolvedEnvFile = resolvedEnvFile;
            }
            else
            {
                issues.Add(ValidationIssue.Error(envError ?? "Invalid envFile.", service.Id));
            }
        }

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(service.ResolvedEnvFile))
        {
            foreach (var pair in EnvironmentFileParser.ParseFile(service.ResolvedEnvFile, issues, service.Id))
            {
                environment[pair.Key] = pair.Value;
            }
        }

        foreach (var pair in service.Env)
        {
            environment[pair.Key] = pair.Value;
        }

        service.EffectiveEnvironment = environment;

        ValidateHealth(service, issues);

        if (!string.IsNullOrWhiteSpace(service.OpenUrl) &&
            (!Uri.TryCreate(service.OpenUrl, UriKind.Absolute, out var openUri) ||
             (openUri.Scheme != Uri.UriSchemeHttp && openUri.Scheme != Uri.UriSchemeHttps)))
        {
            issues.Add(ValidationIssue.Warning(
                $"openUrl is not an absolute http(s) URL: {service.OpenUrl}", service.Id));
        }

        if (!string.IsNullOrWhiteSpace(service.RunMode) &&
            service.RunMode is not ("spring-boot-run" or "jar" or "npm-dev" or "docker" or "custom"))
        {
            issues.Add(ValidationIssue.Warning(
                $"Unknown runMode '{service.RunMode}' (informational only).", service.Id));
        }
    }

    private static void ValidateHealth(ServiceDefinition service, ICollection<ValidationIssue> issues)
    {
        var health = service.Health;

        if (health is null)
        {
            if (service.Kind == ServiceKind.Endpoint)
            {
                issues.Add(ValidationIssue.Error(
                    "endpoint services require a health check.", service.Id));
            }

            return;
        }

        if (health.TimeoutSeconds is < 1 or > 300)
        {
            issues.Add(ValidationIssue.Warning(
                $"health.timeoutSeconds {health.TimeoutSeconds} is out of range; using 5.", service.Id));
            health.TimeoutSeconds = 5;
        }

        switch (health.Type)
        {
            case HealthCheckType.Http:
                if (string.IsNullOrWhiteSpace(health.Url) ||
                    !Uri.TryCreate(health.Url, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    issues.Add(ValidationIssue.Error(
                        $"health.url must be an absolute http(s) URL: {health.Url}", service.Id));
                }

                if (health.ExpectStatus is < 100 or > 599)
                {
                    issues.Add(ValidationIssue.Error(
                        $"health.expectStatus {health.ExpectStatus} is not a valid HTTP status.", service.Id));
                }

                break;

            case HealthCheckType.Tcp:
                if (string.IsNullOrWhiteSpace(health.Host))
                {
                    issues.Add(ValidationIssue.Error("health.host is required for tcp checks.", service.Id));
                }

                if (health.Port is null or < 1 or > 65535)
                {
                    issues.Add(ValidationIssue.Error(
                        $"health.port {health.Port} is invalid for tcp checks.", service.Id));
                }

                break;

            case HealthCheckType.None:
                if (service.Kind == ServiceKind.Endpoint)
                {
                    issues.Add(ValidationIssue.Error(
                        "endpoint services require an http or tcp health check.", service.Id));
                }

                break;
        }
    }

    private static void ValidateDependencies(
        OrchestratorConfig config,
        ICollection<ValidationIssue> issues)
    {
        var byId = new Dictionary<string, ServiceDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in config.Services.Where(s => s is not null))
        {
            if (service.Id.Length > 0)
            {
                byId.TryAdd(service.Id, service);
            }
        }

        foreach (var service in config.Services.Where(s => s is not null))
        {
            if (service.DependsOn is null)
            {
                service.DependsOn = new List<string>();
                continue;
            }

            service.DependsOn = service.DependsOn
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var dependency in service.DependsOn)
            {
                if (string.Equals(dependency, service.Id, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(ValidationIssue.Error("A service cannot depend on itself.", service.Id));
                }
                else if (!byId.ContainsKey(dependency))
                {
                    issues.Add(ValidationIssue.Error(
                        $"Unknown dependency '{dependency}'.", service.Id));
                }
            }
        }

        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new List<string>();

        foreach (var id in byId.Keys)
        {
            Visit(id);
        }

        void Visit(string id)
        {
            if (visited.Contains(id))
            {
                return;
            }

            if (!visiting.Add(id))
            {
                var start = stack.FindIndex(item =>
                    string.Equals(item, id, StringComparison.OrdinalIgnoreCase));
                var cycle = start >= 0
                    ? stack.Skip(start).Append(id)
                    : stack.Append(id);
                issues.Add(ValidationIssue.Error(
                    $"Dependency cycle: {string.Join(" -> ", cycle)}", id));
                return;
            }

            stack.Add(id);

            if (byId.TryGetValue(id, out var service))
            {
                foreach (var dependency in service.DependsOn)
                {
                    if (byId.ContainsKey(dependency))
                    {
                        Visit(dependency);
                    }
                }
            }

            stack.RemoveAt(stack.Count - 1);
            visiting.Remove(id);
            visited.Add(id);
        }
    }

    private static void ValidateProfiles(
        OrchestratorConfig config,
        ICollection<ValidationIssue> issues)
    {
        var ids = new HashSet<string>(
            config.Services.Where(s => s is not null).Select(s => s.Id),
            StringComparer.OrdinalIgnoreCase);

        foreach (var name in config.Profiles.Keys.ToList())
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                issues.Add(ValidationIssue.Warning("A profile has an empty name."));
            }

            var entries = config.Profiles[name] ?? new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var normalized = new List<string>();

            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry))
                {
                    issues.Add(ValidationIssue.Warning($"Profile '{name}' contains an empty entry."));
                    continue;
                }

                var id = entry.Trim();
                if (id != "*" && !ids.Contains(id))
                {
                    issues.Add(ValidationIssue.Error(
                        $"Profile '{name}' references unknown service '{id}'."));
                }

                if (!seen.Add(id))
                {
                    issues.Add(ValidationIssue.Warning(
                        $"Profile '{name}' lists '{id}' more than once."));
                    continue;
                }

                normalized.Add(id);
            }

            config.Profiles[name] = normalized;
        }
    }

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
