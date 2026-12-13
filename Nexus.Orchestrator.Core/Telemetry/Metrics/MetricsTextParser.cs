using System.Globalization;

namespace Nexus.Orchestrator.Core.Telemetry.Metrics;

/// <summary>
/// Parser for the metrics text exposition format (the format Spring actuator and many Node
/// adapters emit). Not tied to Prometheus: the orchestrator only parses text it scraped locally.
/// </summary>
public static class MetricsTextParser
{
    public static MetricsTextSet Parse(string text)
    {
        var samples = new List<MetricsTextSample>();

        if (string.IsNullOrEmpty(text))
        {
            return new MetricsTextSet(samples);
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r', ' ', '\t');

            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (TryParseLine(line, out var sample))
            {
                samples.Add(sample);
            }
        }

        return new MetricsTextSet(samples);
    }

    private static bool TryParseLine(string line, out MetricsTextSample sample)
    {
        sample = null!;

        var index = 0;
        while (index < line.Length && !char.IsWhiteSpace(line[index]) && line[index] != '{')
        {
            index++;
        }

        if (index == 0)
        {
            return false;
        }

        var name = line[..index];
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);

        if (index < line.Length && line[index] == '{')
        {
            if (!TryParseLabels(line, ref index, labels))
            {
                return false;
            }
        }

        SkipWhitespace(line, ref index);

        if (index >= line.Length)
        {
            return false;
        }

        var valueStart = index;
        while (index < line.Length && !char.IsWhiteSpace(line[index]))
        {
            index++;
        }

        if (!TryParseDouble(line[valueStart..index], out var value))
        {
            return false;
        }

        SkipWhitespace(line, ref index);

        long? timestamp = null;
        if (index < line.Length)
        {
            var timestampStart = index;
            while (index < line.Length && !char.IsWhiteSpace(line[index]))
            {
                index++;
            }

            if (long.TryParse(
                    line[timestampStart..index],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var parsedTimestamp))
            {
                timestamp = parsedTimestamp;
            }
        }

        sample = new MetricsTextSample(name, labels, value, timestamp);
        return true;
    }

    private static bool TryParseLabels(
        string line,
        ref int index,
        Dictionary<string, string> labels)
    {
        index++; // '{'

        while (index < line.Length)
        {
            SkipWhitespace(line, ref index);

            if (index < line.Length && line[index] == '}')
            {
                index++;
                return true;
            }

            var keyStart = index;
            while (index < line.Length && line[index] is not ('=' or ',' or '}'))
            {
                index++;
            }

            if (index == keyStart || index >= line.Length || line[index] != '=')
            {
                return false;
            }

            var key = line[keyStart..index].Trim();
            index++; // '='

            if (index >= line.Length || line[index] != '"')
            {
                return false;
            }

            index++; // opening quote
            var value = new System.Text.StringBuilder();

            while (index < line.Length)
            {
                var c = line[index];

                if (c == '\\' && index + 1 < line.Length)
                {
                    var escaped = line[index + 1];
                    value.Append(escaped switch
                    {
                        'n' => '\n',
                        't' => '\t',
                        'r' => '\r',
                        _ => escaped
                    });
                    index += 2;
                    continue;
                }

                if (c == '"')
                {
                    index++;
                    break;
                }

                value.Append(c);
                index++;
            }

            labels[key] = value.ToString();

            SkipWhitespace(line, ref index);
            if (index < line.Length && line[index] == ',')
            {
                index++;
            }
        }

        return false;
    }

    private static void SkipWhitespace(string line, ref int index)
    {
        while (index < line.Length && char.IsWhiteSpace(line[index]))
        {
            index++;
        }
    }

    private static bool TryParseDouble(string text, out double value)
    {
        switch (text)
        {
            case "NaN":
                value = double.NaN;
                return true;
            case "+Inf":
            case "Inf":
                value = double.PositiveInfinity;
                return true;
            case "-Inf":
                value = double.NegativeInfinity;
                return true;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
