using System.Text;

namespace Nexus.Orchestrator.Core.Configuration;

/// <summary>Creates stable, human readable ids for workspaces and services.</summary>
public static class ConfigIdentity
{
    /// <summary>
    /// Lowercases a display name and replaces everything except letters and digits with a
    /// single dash. Returns <paramref name="fallback"/> when the result would be empty.
    /// </summary>
    public static string Slugify(string? value, string fallback = "service")
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var builder = new StringBuilder(value.Length);
        var lastWasSeparator = false;

        foreach (var character in value.Trim())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
                lastWasSeparator = false;
                continue;
            }

            if (!lastWasSeparator && builder.Length > 0)
            {
                builder.Append('-');
                lastWasSeparator = true;
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length > 64)
        {
            slug = slug[..64].Trim('-');
        }

        return slug.Length == 0 ? fallback : slug;
    }

    /// <summary>Appends -2, -3, … until the id is not used by <paramref name="existingIds"/>.</summary>
    public static string UniqueId(string baseId, IEnumerable<string> existingIds)
    {
        var taken = new HashSet<string>(existingIds, StringComparer.OrdinalIgnoreCase);

        if (!taken.Contains(baseId))
        {
            return baseId;
        }

        for (var suffix = 2; suffix < 10_000; suffix++)
        {
            var candidate = $"{baseId}-{suffix}";
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }

        return $"{baseId}-{Guid.NewGuid():N}";
    }
}
