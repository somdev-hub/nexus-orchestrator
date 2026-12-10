using System.Text;

namespace Nexus.Orchestrator.Core.Processes;

/// <summary>
/// Resolves a command name to a launchable executable, taking Windows PATHEXT into account.
/// This is required because CreateProcess (UseShellExecute=false) does not expand .cmd/.bat
/// shims: "npm" and "mvn" must go through cmd.exe.
/// </summary>
public static class CommandResolver
{
    private const string DefaultPathExtensions = ".COM;.EXE;.BAT;.CMD";

    public static CommandResolution Resolve(
        string? command,
        IReadOnlyList<string>? arguments = null,
        string? searchPath = null,
        string? pathExtensions = null,
        string? comspec = null,
        string? workingDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return CommandResolution.Fail("No command configured.");
        }

        command = command.Trim();
        var args = arguments ?? Array.Empty<string>();

        try
        {
            if (command.IndexOfAny(new[] { '\\', '/' }) >= 0 || Path.IsPathRooted(command))
            {
                var candidate = Path.IsPathRooted(command)
                    ? command
                    : Path.Combine(workingDirectory ?? Environment.CurrentDirectory, command);

                return File.Exists(candidate)
                    ? Classify(Path.GetFullPath(candidate), args, comspec)
                    : CommandResolution.Fail($"Command not found: {candidate}");
            }

            var directories = (searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase);

            var extensions = ParseExtensions(pathExtensions);
            var hasExtension = Path.HasExtension(command);

            foreach (var directory in directories)
            {
                if (hasExtension)
                {
                    // An explicit extension in the command name wins.
                    var exact = Path.Combine(directory, command);
                    if (File.Exists(exact))
                    {
                        return Classify(Path.GetFullPath(exact), args, comspec);
                    }

                    continue;
                }

                // PATHEXT candidates must win over the bare name: Git, Maven, Node, and
                // Docker all ship an extensionless Unix shell script next to the .exe/.cmd.
                // CreateProcess would reject that script with "not a valid application".
                foreach (var extension in extensions)
                {
                    var candidate = Path.Combine(directory, command + extension);
                    if (File.Exists(candidate))
                    {
                        return Classify(Path.GetFullPath(candidate), args, comspec);
                    }
                }

                // A few native tools ship an extensionless PE. Only accept it when it
                // actually looks like a Windows executable.
                var bare = Path.Combine(directory, command);
                if (File.Exists(bare) && IsPortableExecutable(bare))
                {
                    return Classify(Path.GetFullPath(bare), args, comspec);
                }
            }

            return CommandResolution.Fail($"Command not found on PATH: {command}");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return CommandResolution.Fail($"Could not resolve command '{command}': {ex.Message}");
        }
    }

    private static CommandResolution Classify(
        string path,
        IReadOnlyList<string> arguments,
        string? comspec)
    {
        var extension = Path.GetExtension(path);

        if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            var shell = string.IsNullOrWhiteSpace(comspec)
                ? Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe"
                : comspec;

            var inner = new StringBuilder(QuoteForCmdPath(path));
            foreach (var argument in arguments)
            {
                inner.Append(' ').Append(QuoteForCmdArgument(argument));
            }

            // cmd /s strips the first and last quote, leaving the quoted script path intact.
            var commandLine = $"/d /s /c \"{inner}\"";
            return new CommandResolution(shell, commandLine, null) { ResolvedPath = path };
        }

        if (extension.Equals(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            var inner = new StringBuilder("-NoProfile -ExecutionPolicy Bypass -File ");
            inner.Append(WindowsArgumentEscaper.Escape(path));
            foreach (var argument in arguments)
            {
                inner.Append(' ').Append(WindowsArgumentEscaper.Escape(argument));
            }

            return new CommandResolution("powershell.exe", inner.ToString(), null) { ResolvedPath = path };
        }

        return new CommandResolution(path, WindowsArgumentEscaper.Join(arguments), null)
        {
            ResolvedPath = path
        };
    }

    private static IEnumerable<string> ParseExtensions(string? pathExtensions)
    {
        var raw = string.IsNullOrWhiteSpace(pathExtensions)
            ? Environment.GetEnvironmentVariable("PATHEXT") ?? DefaultPathExtensions
            : pathExtensions;

        return raw
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(extension => extension.StartsWith('.') ? extension : "." + extension)
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads the DOS header of a file to confirm it is a native Windows executable.
    /// Extensionless PATH entries are often Unix shell shims (docker, mvn, npm), which
    /// CreateProcess refuses to launch.
    /// </summary>
    private static bool IsPortableExecutable(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[2];
            return stream.Read(header) == header.Length &&
                   header[0] == (byte)'M' &&
                   header[1] == (byte)'Z';
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string QuoteForCmdPath(string path) =>
        "\"" + path.Replace("\"", "\"\"") + "\"";

    private static string QuoteForCmdArgument(string argument)
    {
        if (argument.Length == 0)
        {
            return "\"\"";
        }

        var needsQuotes = argument.Any(c =>
            char.IsWhiteSpace(c) || c is '&' or '|' or '<' or '>' or '(' or ')' or '^' or '"');

        return needsQuotes
            ? "\"" + argument.Replace("\"", "\"\"") + "\""
            : argument;
    }
}
