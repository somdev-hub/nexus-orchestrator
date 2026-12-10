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
}
