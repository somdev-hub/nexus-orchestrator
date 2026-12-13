namespace Nexus.Orchestrator.Core.Logs;

/// <summary>
/// Collapses stack traces and pretty-printed JSON into the line they belong to.
/// Stateful by design: the <see cref="LogHub"/> pump is its only caller, so entries stay
/// confined to one thread and can be closed on every flush tick.
/// </summary>
public sealed class LogGrouper
{
    /// <summary>Safety cap so a stray unbalanced brace cannot swallow the rest of a service's log.</summary>
    public const int MaxContinuationLines = 200;

    private readonly LogParser _parser;
    private readonly Dictionary<string, OpenEntry> _open = new(StringComparer.OrdinalIgnoreCase);

    public LogGrouper(LogParser? parser = null)
    {
        _parser = parser ?? new LogParser();
    }

    /// <summary>
    /// Adds a raw line. Returns the previously open entry when this line starts a new one,
    /// or an empty list when the line was folded into a continuation.
    /// </summary>
    public IReadOnlyList<LogLine> Add(LogLine raw)
    {
        ArgumentNullException.ThrowIfNull(raw);

        if (_open.TryGetValue(raw.ServiceId, out var open) && open.Accepts(raw.Text))
        {
            open.Append(raw.Text);
            return Array.Empty<LogLine>();
        }

        LogLine? completed = null;
        if (open is not null)
        {
            completed = open.Close(_parser);
            _open.Remove(raw.ServiceId);
        }

        var parsed = _parser.Parse(raw);
        _open[raw.ServiceId] = new OpenEntry(parsed, LogParser.JsonDepthDelta(raw.Text), raw.Text);

        return completed is null ? Array.Empty<LogLine>() : new[] { completed };
    }

    /// <summary>
    /// Closes every open entry. The hub calls this once per flush tick so the newest line of a
    /// burst becomes visible promptly instead of waiting for the next line.
    /// </summary>
    public IReadOnlyList<LogLine> Flush()
    {
        if (_open.Count == 0)
        {
            return Array.Empty<LogLine>();
        }

        var completed = new List<LogLine>(_open.Count);
        foreach (var entry in _open.Values)
        {
            completed.Add(entry.Close(_parser));
        }

        _open.Clear();
        return completed;
    }

    /// <summary>Drops a service's pending entry so it cannot reappear after the user clears logs.</summary>
    public void Remove(string serviceId) => _open.Remove(serviceId);

    public void Clear() => _open.Clear();

    private sealed class OpenEntry
    {
        private readonly List<string> _continuation = new();
        private readonly int _initialDepth;
        private readonly string _firstText;

        private int _depth;

        public OpenEntry(LogLine head, int initialDepth, string firstText)
        {
            Head = head;
            _initialDepth = initialDepth;
            _depth = initialDepth;
            _firstText = firstText;
        }

        public LogLine Head { get; }

        private bool IsJson => _initialDepth > 0;

        public bool Accepts(string text)
        {
            if (_continuation.Count >= MaxContinuationLines)
            {
                return false;
            }

            if (!IsJson || _depth <= 0)
            {
                return LogParser.IsContinuation(text);
            }

            return LooksLikeJsonContinuation(text) || LogParser.JsonDepthDelta(text) < 0;
        }

        public void Append(string text)
        {
            var clean = AnsiStripper.Strip(text).TrimEnd();
            _continuation.Add(clean);

            if (IsJson)
            {
                _depth = Math.Max(0, _depth + LogParser.JsonDepthDelta(text));
            }
        }

        public LogLine Close(LogParser parser)
        {
            if (_continuation.Count == 0)
            {
                return Head;
            }

            if (IsJson)
            {
                var joined = string.Join(Environment.NewLine, new[] { _firstText }.Concat(_continuation));
                if (LogParser.TryParseJsonBlock(joined, Head, out var parsed))
                {
                    return parsed;
                }
            }

            return Head with { Continuation = _continuation.ToArray() };
        }

        private static bool LooksLikeJsonContinuation(string text)
        {
            var trimmed = AnsiStripper.Strip(text).TrimStart();
            if (trimmed.Length == 0)
            {
                return false;
            }

            return trimmed[0] is '"' or '{' or '[' or ']' or '}' or ',' ||
                   (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == '"');
        }
    }
}
