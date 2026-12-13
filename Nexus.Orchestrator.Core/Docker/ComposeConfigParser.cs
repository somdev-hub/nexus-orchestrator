using System.Globalization;
using System.Text.Json;
using Nexus.Orchestrator.Core.Services;

namespace Nexus.Orchestrator.Core.Docker;

/// <summary>
/// Parses <c>docker compose config --format json</c>. Kept pure and separate from the CLI so the
/// mapping can be unit tested against captured output from the real compose files.
/// </summary>
public static class ComposeConfigParser
{
    /// <summary>
    /// Parses the JSON document. Returns a project with no services when the document is not
    /// recognisable, which callers treat as "compose metadata unavailable" rather than an error.
    /// </summary>
    public static ComposeProject Parse(string composeFile, string fallbackProjectName, string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(composeFile);
        ArgumentNullException.ThrowIfNull(fallbackProjectName);

        if (string.IsNullOrWhiteSpace(json))
        {
            return Empty(composeFile, fallbackProjectName);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("services", out var services) ||
                services.ValueKind != JsonValueKind.Object)
            {
                return Empty(composeFile, fallbackProjectName);
            }

            var name = ReadString(root, "name") ?? fallbackProjectName;
            var entries = new List<ComposeServiceEntry>();

            foreach (var property in services.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                entries.Add(ParseService(property.Name, property.Value));
            }

            entries.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));
            return new ComposeProject(name, composeFile, entries);
        }
        catch (JsonException)
        {
            return Empty(composeFile, fallbackProjectName);
        }
    }

    private static ComposeServiceEntry ParseService(string name, JsonElement service)
    {
        var (dependsOn, waitsForHealthy) = ParseDependsOn(service);
        var healthCheck = ParseHealthCheck(service);

        return new ComposeServiceEntry(
            name,
            ReadString(service, "image"),
            dependsOn,
            ParsePorts(service),
            ReadStringArray(service, "profiles"),
            healthCheck,
            ParseLabels(service))
        {
            WaitsForHealthyDependency = waitsForHealthy
        };
    }

    private static (IReadOnlyList<string> Dependencies, bool WaitsForHealthy) ParseDependsOn(
        JsonElement service)
    {
        if (!service.TryGetProperty("depends_on", out var dependsOn))
        {
            return (Array.Empty<string>(), false);
        }

        var dependencies = new List<string>();
        var waitsForHealthy = false;

        if (dependsOn.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in dependsOn.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id)
                {
                    dependencies.Add(id);
                }
            }
        }
        else if (dependsOn.ValueKind == JsonValueKind.Object)
        {
            foreach (var dependency in dependsOn.EnumerateObject())
            {
                dependencies.Add(dependency.Name);

                if (dependency.Value.ValueKind == JsonValueKind.Object &&
                    ReadString(dependency.Value, "condition") is { } condition &&
                    string.Equals(condition, "service_healthy", StringComparison.OrdinalIgnoreCase))
                {
                    waitsForHealthy = true;
                }
            }
        }

        dependencies.Sort(StringComparer.OrdinalIgnoreCase);
        return (dependencies, waitsForHealthy);
    }

    private static string? ParseHealthCheck(JsonElement service)
    {
        if (!service.TryGetProperty("healthcheck", out var healthCheck) ||
            healthCheck.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (healthCheck.TryGetProperty("disable", out var disabled) &&
            disabled.ValueKind == JsonValueKind.True)
        {
            return null;
        }

        if (!healthCheck.TryGetProperty("test", out var test))
        {
            return null;
        }

        if (test.ValueKind == JsonValueKind.String)
        {
            var single = test.GetString();
            return string.IsNullOrWhiteSpace(single) ? null : single;
        }

        if (test.ValueKind == JsonValueKind.Array)
        {
            var parts = test
                .EnumerateArray()
                .Select(part => part.ValueKind == JsonValueKind.String ? part.GetString() : null)
                .Where(part => !string.IsNullOrWhiteSpace(part))
                .ToArray();

            // test: ["NONE"] explicitly disables the health check.
            if (parts.Length == 0 ||
                (parts.Length == 1 && string.Equals(parts[0], "NONE", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            return string.Join(' ', parts!);
        }

        return null;
    }

    private static IReadOnlyList<int> ParsePorts(JsonElement service)
    {
        if (!service.TryGetProperty("ports", out var ports) || ports.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<int>();
        }

        var published = new SortedSet<int>();

        foreach (var port in ports.EnumerateArray())
        {
            if (port.ValueKind == JsonValueKind.String &&
                port.GetString() is { Length: > 0 } spec &&
                ParsePublishedPort(spec) is int fromString)
            {
                published.Add(fromString);
                continue;
            }

            if (port.ValueKind == JsonValueKind.Object &&
                port.TryGetProperty("published", out var publishedElement) &&
                TryReadPortNumber(publishedElement, out var number) &&
                number is > 0 and <= 65535)
            {
                published.Add(number);
            }
        }

        return published.ToArray();
    }

    /// <summary>Parses the host side of "9090:8080", "127.0.0.1:9090:8080/tcp" or "8080".</summary>
    public static int? ParsePublishedPort(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return null;
        }

        var withoutProtocol = spec.Split('/')[0];
        var parts = withoutProtocol.Split(':');
        var hostPart = parts.Length >= 2 ? parts[^2] : parts[0];

        // Ranges ("8080-8085") only expose the first port; the UI never needs the whole range.
        var dash = hostPart.IndexOf('-');
        if (dash > 0)
        {
            hostPart = hostPart[..dash];
        }

        return int.TryParse(hostPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        return value
            .EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item!)
            .ToArray();
    }

    private static IReadOnlyDictionary<string, string> ParseLabels(JsonElement service)
    {
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!service.TryGetProperty("labels", out var element))
        {
            return labels;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var label in element.EnumerateObject())
            {
                labels[label.Name] = label.Value.ValueKind == JsonValueKind.String
                    ? label.Value.GetString() ?? string.Empty
                    : label.Value.ToString();
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } text)
                {
                    continue;
                }

                var separator = text.IndexOf('=');
                if (separator <= 0)
                {
                    labels[text] = string.Empty;
                }
                else
                {
                    labels[text[..separator]] = text[(separator + 1)..];
                }
            }
        }

        return labels;
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryReadPortNumber(JsonElement element, out int value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetInt32(out value);
            case JsonValueKind.String:
                return int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            default:
                value = 0;
                return false;
        }
    }

    private static ComposeProject Empty(string composeFile, string projectName) =>
        new(projectName, composeFile, Array.Empty<ComposeServiceEntry>());
}
