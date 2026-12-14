using System.Globalization;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Nexus.Orchestrator.Charts;

/// <summary>
/// Builds a compact, dependency-free sparkline geometry for the Dashboard details strip.
/// Coordinates are normalized to 0..1; the viewbox stretches the path to the strip.
/// </summary>
public static class SparklineGeometry
{
    public static Geometry? Build(IEnumerable<double?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var points = values
            .Where(value => value is not null && !double.IsNaN(value.Value) && !double.IsInfinity(value.Value))
            .Select(value => value!.Value)
            .ToList();

        if (points.Count < 2)
        {
            return null;
        }

        var min = points.Min();
        var max = points.Max();
        var span = max - min;

        var figure = new PathFigure
        {
            StartPoint = PointAt(points[0], 0, points.Count, min, span),
            IsClosed = false
        };

        for (var index = 1; index < points.Count; index++)
        {
            figure.Segments.Add(new LineSegment
            {
                Point = PointAt(points[index], index, points.Count, min, span)
            });
        }

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private static Point PointAt(double value, int index, int count, double min, double span)
    {
        var x = (double)index / (count - 1);
        var y = span > 0.000001
            ? 1d - ((value - min) / span)
            : 0.5d;

        return new Point(
            double.Parse(x.ToString("0.###", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
            double.Parse(y.ToString("0.###", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
    }
}