using System.Text.RegularExpressions;

namespace Nexus.Orchestrator.Core.Logs;

/// <summary>
/// Removes ANSI/VT escape sequences. Shared by the log statistics collector and any future export,
/// so classification never has to look at terminal control bytes.
/// </summary>
public static class AnsiStripper
{
    private static readonly Regex EscapePattern = new(
        @"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    public static string Strip(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('\u001b') < 0)
        {
            return text;
        }

        try
        {
            return EscapePattern.Replace(text, string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            // A pathological line must not stall or crash the log pump.
            return text;
        }
    }
}
