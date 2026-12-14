using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Nexus.Orchestrator.Charts;

/// <summary>
/// Builds a compact, dependency-free sparkline path for the Dashboard details strip. Coordinates
/// are normalized to 0..1; the viewbox stretches the path to the strip.
/// </summary>
public static class SparklineGeometry
{
    public static string Build(IEnumerable<double?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var points = values
            .Where(value => value is not null && !double.IsNaN(value.Value) && !double.IsInfinity(value.Value))
            .Select(value => value!.Value)
            .ToList();

        if (points.Count < 2)
        {
            return string.Empty;
        }

        var min = points.Min();
        var max = points.Max();
        var span = max - min;
        var builder = new StringBuilder(64);

        for (var index = 0; index < points.Count; index++)
        {
            var x = (double)index / (points.Count - 1);
            var y = span > 0.000001
                ? 1d - ((points[index] - min) / span)
                : 0.5d;

            builder.Append(index == 0 ? "M " : " L ");
            builder.Append(x.ToString("0.###", CultureInfo.InvariantCulture));
            builder.Append(',');
            builder.Append(y.ToString("0.###", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }
}