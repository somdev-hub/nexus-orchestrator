using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Nexus.Orchestrator.Core.Configuration;

public enum DetectedServiceType
{
    Backend,
    Frontend,
    Docker
}

/// <summary>What <see cref="ServiceDetector"/> suggests for a service root folder.</summary>
public sealed record ServiceDetection(
    DetectedServiceType Type,
    string SuggestedName,
    string StartCommand,
    IReadOnlyList<string> StartArgs,
    string? StopCommand,
    IReadOnlyList<string> StopArgs,
    int? Port,
    string? HealthUrl,
    string Evidence);

/// <summary>
/// Inspects a service root folder and proposes a type and commands based on the
/// project files it finds (docker compose, pom.xml, package.json, Dockerfile).
/// The UI only uses these as defaults; every field stays editable.
/// </summary>
public static class ServiceDetector
{
    private static readonly string[] ComposeFileNames =
    {
        "docker-compose.yml",
        "docker-compose.yaml",
        "compose.yml",
        "compose.yaml"
    };

    private static readonly Regex ComposeHostPortRegex = new(
        @"^\s*-\s*[""']?(?:\d{1,3}(?:\.\d{1,3}){3}:)?(\d{1,5}):(\d{1,5})[""']?\s*$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex ComposeServiceRegex = new(
        @"^\s{2}([A-Za-z0-9_.-]+)\s*:\s*$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex PortArgumentRegex = new(
        @"(?:--port[=\s]+|-p\s+)(\d{1,5})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> BackendNodePackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "@nestjs/core",
        "@nestjs/platform-express",
        "@nestjs/platform-fastify",
        "express",
        "fastify",
        "koa",
        "hapi",
        "@hapi/hapi"
    };

    /// <summary>Returns null when the folder has no recognizable project files.</summary>
    public static ServiceDetection? Detect(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return null;
        }

        var root = Path.GetFullPath(directory);

        var compose = ComposeFileNames
            .Select(name => Path.Combine(root, name))
            .FirstOrDefault(File.Exists);

        if (compose is not null)
        {
            return DetectDocker(root, compose);
        }

        var pom = Path.Combine(root, "pom.xml");
        if (File.Exists(pom))
        {
            return DetectMaven(root, pom);
        }

        var packageJson = Path.Combine(root, "package.json");
        if (File.Exists(packageJson))
        {
            return DetectNode(root, packageJson);
        }

        var dockerfile = Path.Combine(root, "Dockerfile");
        if (File.Exists(dockerfile))
        {
            return new ServiceDetection(
                DetectedServiceType.Docker,
                FolderName(root),
                string.Empty,
                Array.Empty<string>(),
                null,
                Array.Empty<string>(),
                null,
                null,
                "Dockerfile");
        }

        return null;
    }

    private static ServiceDetection DetectDocker(string root, string composePath)
    {
        var text = TryRead(composePath) ?? string.Empty;
        var serviceName = DetectComposeServiceName(text) ?? FolderName(root);
        var port = DetectComposePort(text);

        return new ServiceDetection(
            DetectedServiceType.Docker,
            serviceName,
            "docker",
            new[] { "compose", "up", "-d" },
            "docker",
            new[] { "compose", "stop" },
            port,
            port is int value ? $"http://localhost:{value}/" : null,
            Path.GetFileName(composePath));
    }

    private static ServiceDetection DetectMaven(string root, string pomPath)
    {
        var name = FolderName(root);
        var text = TryRead(pomPath);

        if (text is not null)
        {
            try
            {
                var document = XDocument.Parse(text);
                var projectName = document.Root?
                    .Elements()
                    .FirstOrDefault(element => element.Name.LocalName == "name")?
                    .Value;
                var artifactId = document.Root?
                    .Elements()
                    .FirstOrDefault(element => element.Name.LocalName == "artifactId")?
                    .Value;

                if (!string.IsNullOrWhiteSpace(projectName))
                {
                    name = projectName.Trim();
                }
                else if (!string.IsNullOrWhiteSpace(artifactId))
                {
                    name = artifactId.Trim();
                }
            }
            catch (System.Xml.XmlException)
            {
                // Keep the folder name when pom.xml is malformed; the user can fix it.
            }
        }

        var port = DetectSpringPort(root);

        return new ServiceDetection(
            DetectedServiceType.Backend,
            name,
            "mvn",
            new[] { "spring-boot:run" },
            null,
            Array.Empty<string>(),
            port,
            port is int value ? $"http://localhost:{value}/actuator/health" : null,
            "pom.xml");
    }

    private static ServiceDetection DetectNode(string root, string packageJsonPath)
    {
        var name = FolderName(root);
        var startArgs = new[] { "run", "dev" };
        int? port = null;
        var isBackend = false;

        var text = TryRead(packageJsonPath);
        if (text is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                var rootElement = document.RootElement;

                if (rootElement.TryGetProperty("name", out var nameElement) &&
                    nameElement.ValueKind == JsonValueKind.String)
                {
                    var packageName = nameElement.GetString();
                    if (!string.IsNullOrWhiteSpace(packageName))
                    {
                        var slash = packageName.LastIndexOf('/');
                        name = slash >= 0 ? packageName[(slash + 1)..] : packageName;
                    }
                }

                var dependencies = CollectDependencyNames(rootElement);
                isBackend = dependencies.Any(BackendNodePackages.Contains);

                if (rootElement.TryGetProperty("scripts", out var scripts) &&
                    scripts.ValueKind == JsonValueKind.Object)
                {
                    var scriptName = new[] { "dev", "start:dev", "start" }
                        .FirstOrDefault(candidate =>
                            scripts.TryGetProperty(candidate, out var value) &&
                            value.ValueKind == JsonValueKind.String);

                    if (scriptName == "start")
                    {
                        startArgs = new[] { "start" };
                    }
                    else if (scriptName is not null)
                    {
                        startArgs = new[] { "run", scriptName };
                    }

                    var scriptText = scriptName is not null &&
                                     scripts.TryGetProperty(scriptName, out var scriptValue)
                        ? scriptValue.GetString()
                        : null;

                    if (!string.IsNullOrWhiteSpace(scriptText))
                    {
                        var match = PortArgumentRegex.Match(scriptText);
                        if (match.Success &&
                            int.TryParse(match.Groups[1].Value, out var parsed) &&
                            IsValidPort(parsed))
                        {
                            port = parsed;
                        }
                    }
                }

                port ??= DefaultNodePort(dependencies);
            }
            catch (JsonException)
            {
                // Keep defaults; the user can fill the fields manually.
            }
        }

        var type = isBackend ? DetectedServiceType.Backend : DetectedServiceType.Frontend;

        return new ServiceDetection(
            type,
            name,
            "npm",
            startArgs,
            null,
            Array.Empty<string>(),
            port,
            port is int value ? $"http://localhost:{value}/" : null,
            "package.json");
    }

    private static List<string> CollectDependencyNames(JsonElement root)
    {
        var names = new List<string>();

        foreach (var section in new[] { "dependencies", "devDependencies", "peerDependencies" })
        {
            if (root.TryGetProperty(section, out var dependencies) &&
                dependencies.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in dependencies.EnumerateObject())
                {
                    names.Add(property.Name);
                }
            }
        }

        return names;
    }

    private static int? DefaultNodePort(IReadOnlyCollection<string> dependencies)
    {
        if (dependencies.Contains("vite", StringComparer.OrdinalIgnoreCase))
        {
            return 5173;
        }

        if (dependencies.Contains("@angular/core", StringComparer.OrdinalIgnoreCase))
        {
            return 4200;
        }

        if (dependencies.Contains("react-scripts", StringComparer.OrdinalIgnoreCase) ||
            dependencies.Contains("next", StringComparer.OrdinalIgnoreCase))
        {
            return 3000;
        }

        return null;
    }

    private static int? DetectComposePort(string text)
    {
        foreach (Match match in ComposeHostPortRegex.Matches(text))
        {
            if (int.TryParse(match.Groups[1].Value, out var hostPort) && IsValidPort(hostPort))
            {
                return hostPort;
            }
        }

        return null;
    }

    private static string? DetectComposeServiceName(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var inServices = false;

        foreach (var line in lines)
        {
            if (!inServices)
            {
                if (line.TrimEnd().Equals("services:", StringComparison.OrdinalIgnoreCase))
                {
                    inServices = true;
                }

                continue;
            }

            var match = ComposeServiceRegex.Match(line);
            if (match.Success)
            {
                return match.Groups[1].Value;
            }
        }

        return null;
    }

    private static int? DetectSpringPort(string root)
    {
        var resources = Path.Combine(root, "src", "main", "resources");

        var propertiesPath = Path.Combine(resources, "application.properties");
        if (File.Exists(propertiesPath))
        {
            foreach (var rawLine in File.ReadAllLines(propertiesPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('!'))
                {
                    continue;
                }

                var separator = line.IndexOfAny(new[] { '=', ':' });
                if (separator <= 0)
                {
                    continue;
                }

                if (!line[..separator].Trim().Equals("server.port", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (int.TryParse(line[(separator + 1)..].Trim(), out var port) && IsValidPort(port))
                {
                    return port;
                }
            }
        }

        foreach (var ymlName in new[] { "application.yml", "application.yaml" })
        {
            var ymlPath = Path.Combine(resources, ymlName);
            if (!File.Exists(ymlPath))
            {
                continue;
            }

            var inServerBlock = false;
            foreach (var rawLine in File.ReadAllLines(ymlPath))
            {
                if (!inServerBlock)
                {
                    inServerBlock = rawLine.TrimEnd().Equals("server:", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (rawLine.Length == 0 || rawLine.TrimStart().StartsWith('#'))
                {
                    continue;
                }

                if (!char.IsWhiteSpace(rawLine[0]))
                {
                    inServerBlock = false;
                    continue;
                }

                var line = rawLine.Trim();
                if (!line.StartsWith("port:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = line["port:".Length..].Trim();
                if (int.TryParse(value, out var port) && IsValidPort(port))
                {
                    return port;
                }
            }
        }

        return null;
    }

    private static string FolderName(string path)
    {
        try
        {
            var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(name) ? "service" : name;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "service";
        }
    }

    private static string? TryRead(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsValidPort(int port) => port is >= 1 and <= 65535;
}
