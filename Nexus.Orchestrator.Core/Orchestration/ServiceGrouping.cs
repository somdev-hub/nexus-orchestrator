using System.Globalization;
using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Core.Orchestration;

public sealed record ServiceGroupInfo(
    string Key,
    string DisplayName,
    IReadOnlyList<ServiceDefinition> Services);

/// <summary>
/// Splits the catalog into UI sections. Docker targets always get their own section;
/// everything else is grouped by the configured <see cref="ServiceDefinition.Group"/>.
/// </summary>
public static class ServiceGrouping
{
    private static readonly string[] PreferredOrder =
    {
        "docker",
        "backend",
        "frontend",
        "infrastructure"
    };

    public static IReadOnlyList<ServiceGroupInfo> Group(IEnumerable<ServiceDefinition> services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var groups = services
            .GroupBy(KeyFor, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ServiceGroupInfo(
                group.Key,
                DisplayName(group.Key),
                group.ToList()))
            .ToList();

        groups.Sort((left, right) =>
        {
            var rank = Rank(left.Key).CompareTo(Rank(right.Key));
            return rank != 0
                ? rank
                : string.Compare(left.Key, right.Key, StringComparison.OrdinalIgnoreCase);
        });

        return groups;
    }

    public static string KeyFor(ServiceDefinition service)
    {
        ArgumentNullException.ThrowIfNull(service);

        if (service.Kind == ServiceKind.Docker)
        {
            return "docker";
        }

        var group = service.Group?.Trim();
        return string.IsNullOrEmpty(group) ? "other" : group.ToLowerInvariant();
    }

    public static string DisplayName(string key) => key.ToLowerInvariant() switch
    {
        "docker" => "Docker",
        "backend" => "Backend",
        "frontend" => "Frontend",
        "infrastructure" => "Infrastructure",
        "other" => "Other",
        _ => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(
            key.Replace('-', ' ').Replace('_', ' '))
    };

    private static int Rank(string key)
    {
        var index = Array.FindIndex(
            PreferredOrder,
            preferred => string.Equals(preferred, key, StringComparison.OrdinalIgnoreCase));

        return index >= 0 ? index : PreferredOrder.Length;
    }
}
