using System.Text;

namespace Nexus.Orchestrator.Core.Configuration;

/// <summary>
/// Minimal .env parser: KEY=VALUE, # comments, optional "export " prefix,
/// single/double quotes, and basic escapes inside double quotes.
/// </summary>
public static class EnvironmentFileParser
{
    public static Dictionary<string, string> ParseFile(
        string path,
        ICollection<ValidationIssue>? issues = null,
        string? serviceId = null)
    {
        if (!File.Exists(path))
        {
            issues?.Add(ValidationIssue.Warning($"Environment file not found: {path}", serviceId));
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            return Parse(File.ReadLines(path), issues, serviceId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues?.Add(ValidationIssue.Warning($"Could not read environment file '{path}': {ex.Message}", serviceId));
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static Dictionary<string, string> Parse(
        IEnumerable<string> lines,
        ICollection<ValidationIssue>? issues = null,
        string? serviceId = null)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lineNumber = 0;

        foreach (var rawLine in lines)
        {
            lineNumber++;
            var line = rawLine.Trim().TrimStart('\uFEFF');

            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
            {
                line = line[7..].TrimStart();
            }

            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                issues?.Add(ValidationIssue.Warning(
                    $"Ignoring invalid .env line {lineNumber}: expected KEY=VALUE", serviceId));
                continue;
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();

            if (key.Length == 0 || !IsValidKey(key))
            {
                issues?.Add(ValidationIssue.Warning(
                    $"Ignoring invalid .env key on line {lineNumber}: '{key}'", serviceId));
                continue;
            }

            result[key] = Unquote(value);
        }

        return result;
    }

    private static bool IsValidKey(string key)
    {
        // Environment variable names on Windows: letters, digits, underscore.
        // Allow dots/dashes too so Linux-style files don't break, but reject spaces.
        foreach (var c in key)
        {
            if (char.IsWhiteSpace(c) || c is '=' or '"' or '\'')
            {
                return false;
            }
        }

        return true;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2)
        {
            if (value[0] == '"' && value[^1] == '"')
            {
                return UnescapeDoubleQuoted(value[1..^1]);
            }

            if (value[0] == '\'' && value[^1] == '\'')
            {
                return value[1..^1];
            }
        }

        return value;
    }

    private static string UnescapeDoubleQuoted(string value)
    {
        if (!value.Contains('\\'))
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c != '\\' || i + 1 >= value.Length)
            {
                builder.Append(c);
                continue;
            }

            var next = value[++i];
            builder.Append(next switch
            {
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                '\\' => '\\',
                '"' => '"',
                _ => next
            });
        }

        return builder.ToString();
    }
}
