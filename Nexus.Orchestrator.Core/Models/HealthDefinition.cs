namespace Nexus.Orchestrator.Core.Models;

/// <summary>
/// Describes how to verify that a service is actually serving, not merely alive.
/// </summary>
public sealed class HealthDefinition
{
    public HealthCheckType Type { get; set; } = HealthCheckType.None;

    /// <summary>Absolute URL for <see cref="HealthCheckType.Http"/>.</summary>
    public string? Url { get; set; }

    /// <summary>Host for <see cref="HealthCheckType.Tcp"/>.</summary>
    public string? Host { get; set; }

    /// <summary>Port for <see cref="HealthCheckType.Tcp"/>.</summary>
    public int? Port { get; set; }

    /// <summary>Expected HTTP status code. Defaults to 200.</summary>
    public int ExpectStatus { get; set; } = 200;

    /// <summary>
    /// Optional HTTP status patterns accepted instead of the single <see cref="ExpectStatus"/>.
    /// Each entry is an exact status, an inclusive range such as <c>"200-399"</c>, or a
    /// comma-separated list such as <c>"200-399,404"</c>. A connection failure or a 5xx response
    /// is never healthy, even if a pattern would otherwise include it.
    /// </summary>
    public IReadOnlyList<string>? AcceptedStatuses { get; set; }

    /// <summary>Optional substring that must appear in the response body.</summary>
    public string? BodyContains { get; set; }

    public int TimeoutSeconds { get; set; } = 5;

    /// <summary>True when <paramref name="status"/> proves the service is serving.</summary>
    public bool IsStatusAccepted(int status)
    {
        if (status is >= 100 and < 500)
        {
            var patterns = AcceptedStatuses;

            if (patterns is not null)
            {
                foreach (var entry in patterns)
                {
                    if (string.IsNullOrWhiteSpace(entry))
                    {
                        continue;
                    }

                    foreach (var pattern in entry.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (TryParseStatusPattern(pattern, out var min, out var max) &&
                            status >= min &&
                            status <= max)
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return status == ExpectStatus && status is >= 100 and < 500;
    }

    /// <summary>
    /// Parses a status pattern into an inclusive range. A single status is both min and max.
    /// Future patterns can be supported here without changing callers.
    /// </summary>
    public static bool TryParseStatusPattern(string? pattern, out int min, out int max)
    {
        min = 0;
        max = 0;

        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        var text = pattern.Trim();

        if (!text.Contains('-'))
        {
            if (!int.TryParse(text, out var single))
            {
                return false;
            }

            min = single;
            max = single;
            return IsValidStatusRange(min, max);
        }

        var bounds = text.Split('-', StringSplitOptions.TrimEntries);
        if (bounds.Length != 2 ||
            !int.TryParse(bounds[0], out min) ||
            !int.TryParse(bounds[1], out max))
        {
            min = 0;
            max = 0;
            return false;
        }

        return IsValidStatusRange(min, max);
    }

    private static bool IsValidStatusRange(int min, int max) =>
        min is >= 100 and <= 599 && max is >= 100 and <= 599 && max >= min;
}