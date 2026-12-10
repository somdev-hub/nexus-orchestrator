using System.Text.RegularExpressions;

namespace Nexus.Orchestrator.Core.Configuration;

internal static partial class PathResolver
{
    [GeneratedRegex("%(?<name>[^%\\r\\n]+)%")]
    private static partial Regex UnresolvedVariableRegex();

    /// <summary>
    /// Expands %VAR% and the {repoRoot} token. Reports an error when a %VAR% remains unresolved.
    /// </summary>
    public static bool TryExpand(string value, string repoRoot, out string expanded, out string? error)
    {
        expanded = Environment.ExpandEnvironmentVariables(value)
            .Replace("{repoRoot}", repoRoot, StringComparison.OrdinalIgnoreCase);

        var match = UnresolvedVariableRegex().Match(expanded);
        if (match.Success)
        {
            error = $"Unresolved environment variable '{match.Value}' in '{value}'.";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>
    /// Expands and resolves a path. Relative paths are combined with <paramref name="repoRoot"/>.
    /// </summary>
    public static bool TryResolve(string value, string repoRoot, out string resolved, out string? error)
    {
        resolved = string.Empty;

        if (!TryExpand(value, repoRoot, out var expanded, out error))
        {
            return false;
        }

        try
        {
            expanded = expanded.Replace('/', Path.DirectorySeparatorChar).Trim();
            if (expanded.Length == 0)
            {
                error = "Path is empty.";
                return false;
            }

            resolved = Path.GetFullPath(Path.IsPathRooted(expanded)
                ? expanded
                : Path.Combine(repoRoot, expanded));
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid path '{value}': {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Resolves the repository root using: explicit override, config value, NEXUS_REPO, config directory.
    /// </summary>
    public static bool TryResolveRepoRoot(
        string? configuredValue,
        string? overrideValue,
        string configDirectory,
        out string resolved,
        out string? error)
    {
        resolved = string.Empty;

        var candidate = FirstNonEmpty(overrideValue, configuredValue, Environment.GetEnvironmentVariable("NEXUS_REPO"));
        if (candidate is null)
        {
            candidate = configDirectory;
        }

        if (!TryExpand(candidate, configDirectory, out var expanded, out error))
        {
            return false;
        }

        try
        {
            expanded = expanded.Replace('/', Path.DirectorySeparatorChar).Trim();
            resolved = Path.GetFullPath(Path.IsPathRooted(expanded)
                ? expanded
                : Path.Combine(configDirectory, expanded));
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid repoRoot '{candidate}': {ex.Message}";
            return false;
        }
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }
}
