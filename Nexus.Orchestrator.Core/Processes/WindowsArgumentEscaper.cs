using System.Text;

namespace Nexus.Orchestrator.Core.Processes;

/// <summary>
/// Standard Windows command-line argument quoting (the algorithm used by CreateProcess).
/// </summary>
public static class WindowsArgumentEscaper
{
    public static string Escape(string? argument)
    {
        argument ??= string.Empty;

        if (argument.Length > 0 && argument.All(c => !char.IsWhiteSpace(c) && c != '"'))
        {
            return argument;
        }

        var builder = new StringBuilder(argument.Length + 2);
        builder.Append('"');

        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
                backslashes = 0;
                continue;
            }

            builder.Append('\\', backslashes);
            backslashes = 0;
            builder.Append(c);
        }

        builder.Append('\\', backslashes * 2);
        builder.Append('"');
        return builder.ToString();
    }

    public static string Join(IEnumerable<string> arguments) =>
        string.Join(" ", arguments.Select(Escape));

    /// <summary>
    /// Parses a Windows-style command line back into arguments. Used by the service editor so
    /// users can type `run dev --port 5173` in a single box.
    /// </summary>
    public static IReadOnlyList<string> Split(string? commandLine)
    {
        var result = new List<string>();

        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return result;
        }

        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        var index = 0;

        while (index < commandLine.Length)
        {
            var character = commandLine[index];

            if (character == '\\')
            {
                var backslashCount = 0;
                while (index + backslashCount < commandLine.Length &&
                       commandLine[index + backslashCount] == '\\')
                {
                    backslashCount++;
                }

                if (index + backslashCount < commandLine.Length &&
                    commandLine[index + backslashCount] == '"')
                {
                    current.Append('\\', backslashCount / 2);
                    if (backslashCount % 2 == 0)
                    {
                        inQuotes = !inQuotes;
                    }
                    else
                    {
                        current.Append('"');
                    }

                    hasToken = true;
                    index += backslashCount + 1;
                    continue;
                }

                current.Append('\\', backslashCount);
                hasToken = true;
                index += backslashCount;
                continue;
            }

            if (character == '"')
            {
                if (inQuotes && index + 1 < commandLine.Length && commandLine[index + 1] == '"')
                {
                    current.Append('"');
                    index += 2;
                }
                else
                {
                    inQuotes = !inQuotes;
                    index++;
                }

                hasToken = true;
                continue;
            }

            if (!inQuotes && char.IsWhiteSpace(character))
            {
                if (hasToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }

                index++;
                continue;
            }

            current.Append(character);
            hasToken = true;
            index++;
        }

        if (hasToken)
        {
            result.Add(current.ToString());
        }

        return result;
    }
}
