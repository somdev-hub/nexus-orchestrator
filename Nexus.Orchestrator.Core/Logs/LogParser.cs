using System.Text.Json;
using System.Text.RegularExpressions;
using Nexus.Orchestrator.Core.Telemetry.Tracing;

namespace Nexus.Orchestrator.Core.Logs;

/// <summary>
/// Turns a raw output line into a structured <see cref="LogLine"/>: strips ANSI for analysis,
/// flattens JSON payloads to their message, extracts a level and a trace id.
/// Pure and thread-safe; the <see cref="LogHub"/> pump calls it once per line.
/// </summary>
public sealed class LogParser
{
    private static readonly Regex LevelTokenPattern = new(
        @"(?<![A-Za-z])(?<level>FATAL|CRITICAL|CRIT|PANIC|SEVERE|ERROR|WARN(?:ING)?|INFO(?:RMATION)?|DEBUG|TRACE|VERBOSE|LOG)(?![A-Za-z])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex LeadingLevelPattern = new(
        @"^\s*(?:\[[^\]]{0,20}\]\s*)?(?<level>fatal|critical|panic|error|warn(?:ing)?|info(?:rmation)?|debug|trace|verbose)\b(?=\s|:|-|\u2014|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex CompileFailurePattern = new(
        @"(?:Failed to compile|Module not found|Unhandled (?:error|exception)|Uncaught (?:Error|Exception))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex ContinuationPattern = new(
        @"^(?:\s+at\s+\S|Caused by:|Suppressed:|\s*\.\.\. \d+ more\s*$|Traceback \(most recent call last\):|.+File \"".+"", line \d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>Enriches a raw line. The original text is preserved in <see cref="LogLine.RawText"/>
    /// when the parser rewrites it (JSON flattening).</summary>
    public LogLine Parse(LogLine line)
    {
        ArgumentNullException.ThrowIfNull(line);

        var clean = AnsiStripper.Strip(line.Text);
        var trimmed = clean.TrimStart();

        if (trimmed.StartsWith('{'))
        {
            if (TryParseJsonObject(clean, line, out var parsed))
            {
                return parsed;
            }
        }

        return line with
        {
            Severity = ParseSeverity(clean),
            TraceId = line.TraceId ?? TraceTokenSplitter.ExtractTraceId(clean)
        };
    }

    /// <summary>True for stack frames, "Caused by", Python "File ...", etc.</summary>
    public static bool IsContinuation(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var clean = AnsiStripper.Strip(text);
        return ContinuationPattern.IsMatch(clean);
    }

    /// <summary>
    /// Braces still open in a pretty-printed JSON payload. Zero when the payload ended or the
    /// line is not JSON. Quote-aware so braces inside strings do not count.
    /// </summary>
    public static int JsonDepthDelta(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var depth = 0;
        var inString = false;
        var escaped = false;

        foreach (var c in text)
        {
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                case '[':
                    depth++;
                    break;
                case '}':
                case ']':
                    depth--;
                    break;
            }
        }

        return depth;
    }

    /// <summary>Parses severity from plain text, ignoring ANSI sequences.</summary>
    public static LogSeverity ParseSeverity(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return LogSeverity.Unknown;
        }

        var clean = AnsiStripper.Strip(text);

        var token = LevelTokenPattern.Match(clean);
        if (token.Success)
        {
            return MapLevelName(token.Groups["level"].Value);
        }

        var leading = LeadingLevelPattern.Match(clean);
        if (leading.Success)
        {
            return MapLevelName(leading.Groups["level"].Value);
        }

        if (CompileFailurePattern.IsMatch(clean))
        {
            return LogSeverity.Error;
        }

        return LogSeverity.Unknown;
    }

    private static bool TryParseJsonObject(string text, LogLine line, out LogLine parsed)
    {
        parsed = line;

        if (JsonDepthDelta(text) != 0)
        {
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text, JsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var severity = ReadLevel(root);
            var message = ReadString(root, "message") ??
                          ReadString(root, "msg") ??
                          ReadString(root, "@m") ??
                          ReadString(root, "event") ??
                          ReadNestedString(root, "log", "message");

            var traceId = ReadString(root, "traceId") ??
                          ReadString(root, "trace_id") ??
                          ReadString(root, "@tr") ??
                          ReadNestedString(root, "trace", "id") ??
                          ReadNestedString(root, "log", "traceId") ??
                          TraceTokenSplitter.ExtractTraceId(text);

            var exception = ReadString(root, "exception") ??
                            ReadNestedString(root, "err", "stack") ??
                            ReadNestedString(root, "error", "stack");

            var continuation = string.IsNullOrWhiteSpace(exception)
                ? null
                : SplitLines(exception);

            parsed = line with
            {
                Severity = severity,
                TraceId = traceId,
                Text = string.IsNullOrWhiteSpace(message) ? line.Text : message!,
                RawText = string.IsNullOrWhiteSpace(message) ? line.RawText : text,
                Continuation = continuation
            };
            return true;
        }
    }

    /// <summary>Re-parses a joined pretty-printed JSON block. Used when the grouper closes a block.</summary>
    internal static bool TryParseJsonBlock(string text, LogLine line, out LogLine parsed)
    {
        parsed = line;

        if (!TryParseJsonObject(text, line, out var single))
        {
            return false;
        }

        // A pretty-printed block becomes one entry; expanding it shows the remaining raw lines.
        var lines = SplitLines(text);
        parsed = single with
        {
            RawText = text,
            Continuation = lines.Count > 1 ? lines.Skip(1).ToArray() : null
        };
        return true;
    }

    private static LogSeverity ReadLevel(JsonElement root)
    {
        foreach (var name in new[] { "level", "severity", "log.level", "loglevel", "@l" })
        {
            if (!root.TryGetProperty(name, out var element))
            {
                continue;
            }

            var level = FromElement(element);
            if (level != LogSeverity.Unknown)
            {
                return level;
            }
        }

        foreach (var (parent, child) in new[] { ("log", "level"), ("log", "severity") })
        {
            if (root.TryGetProperty(parent, out var container) &&
                container.ValueKind == JsonValueKind.Object &&
                container.TryGetProperty(child, out var element))
            {
                var level = FromElement(element);
                if (level != LogSeverity.Unknown)
                {
                    return level;
                }
            }
        }

        return LogSeverity.Unknown;
    }

    private static LogSeverity FromElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return MapLevelName(element.GetString());
            case JsonValueKind.Number:
                return element.TryGetInt32(out var number) ? MapLevelNumber(number) : LogSeverity.Unknown;
            case JsonValueKind.Object:
                return element.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                    ? MapLevelName(name.GetString())
                    : element.TryGetProperty("level", out var level) && level.ValueKind == JsonValueKind.String
                        ? MapLevelName(level.GetString())
                        : LogSeverity.Unknown;
            default:
                return LogSeverity.Unknown;
        }
    }

    private static LogSeverity MapLevelNumber(int number) => number switch
    {
        // Microsoft.Extensions.Logging / Serilog numeric levels.
        <= 6 => number switch
        {
            0 => LogSeverity.Trace,
            1 => LogSeverity.Debug,
            2 => LogSeverity.Information,
            3 => LogSeverity.Warning,
            4 => LogSeverity.Error,
            5 => LogSeverity.Critical,
            _ => LogSeverity.Unknown
        },
        // Bunyan / pino numeric levels.
        <= 60 => number switch
        {
            <= 10 => LogSeverity.Trace,
            <= 20 => LogSeverity.Debug,
            <= 30 => LogSeverity.Information,
            <= 40 => LogSeverity.Warning,
            <= 50 => LogSeverity.Error,
            _ => LogSeverity.Critical
        },
        _ => LogSeverity.Unknown
    };

    private static LogSeverity MapLevelName(string? level)
    {
        if (string.IsNullOrWhiteSpace(level))
        {
            return LogSeverity.Unknown;
        }

        return level.Trim().ToUpperInvariant() switch
        {
            "TRACE" or "VERBOSE" or "VRB" => LogSeverity.Trace,
            "DEBUG" or "DBG" => LogSeverity.Debug,
            "INFO" or "INFORMATION" or "NOTICE" or "LOG" => LogSeverity.Information,
            "WARN" or "WARNING" => LogSeverity.Warning,
            "ERROR" or "ERR" or "SEVERE" => LogSeverity.Error,
            "FATAL" or "CRITICAL" or "CRIT" or "PANIC" or "ALERT" or "EMERGENCY" => LogSeverity.Critical,
            _ => LogSeverity.Unknown
        };
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static string? ReadNestedString(JsonElement root, string parent, string child) =>
        root.TryGetProperty(parent, out var container) &&
        container.ValueKind == JsonValueKind.Object &&
        container.TryGetProperty(child, out var element) &&
        element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static IReadOnlyList<string> SplitLines(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var result = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                result.Add(line.TrimEnd());
            }
        }

        return result;
    }

    /// <summary>Formats a level for the UI ("warn and above").</summary>
    public static string Describe(LogSeverity severity) => severity switch
    {
        LogSeverity.Trace => "trace",
        LogSeverity.Debug => "debug",
        LogSeverity.Information => "info",
        LogSeverity.Warning => "warn",
        LogSeverity.Error => "error",
        LogSeverity.Critical => "critical",
        _ => "unknown"
    };
}
