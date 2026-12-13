using System.Globalization;

namespace Nexus.Orchestrator.Core.Telemetry.Metrics;

/// <summary>One sample line of the metrics text exposition format.</summary>
public sealed record MetricsTextSample(
    string Name,
    IReadOnlyDictionary<string, string> Labels,
    double Value,
    long? Timestamp);

/// <summary>
/// Parsed metrics payload with the small query surface the adapters need. Pure and allocation
/// friendly; no I/O and no dependency on any metrics server.
/// </summary>
public sealed class MetricsTextSet
{
    private readonly List<MetricsTextSample> _samples;

    public MetricsTextSet(IEnumerable<MetricsTextSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        _samples = samples as List<MetricsTextSample> ?? new List<MetricsTextSample>(samples);
    }

    public IReadOnlyList<MetricsTextSample> Samples => _samples;

    public double? Get(string name, params (string Key, string Value)[] labels)
    {
        foreach (var sample in _samples)
        {
            if (sample.Name == name && Matches(sample, labels))
            {
                return sample.Value;
            }
        }

        return null;
    }

    public double? Sum(string name, params (string Key, string Value)[] labels)
    {
        double? total = null;

        foreach (var sample in _samples)
        {
            if (sample.Name != name || !Matches(sample, labels) || double.IsNaN(sample.Value))
            {
                continue;
            }

            total = (total ?? 0d) + sample.Value;
        }

        return total;
    }

    public IReadOnlyList<MetricsTextSample> Series(string name) =>
        _samples.Where(sample => sample.Name == name).ToArray();

    /// <summary>
    /// Prometheus-style histogram quantile: aggregates <c>..._bucket</c> series by their
    /// <c>le</c> label and interpolates linearly inside the bucket that contains the rank.
    /// Returns <c>null</c> when there is no positive count or no finite bucket.
    /// </summary>
    public double? HistogramQuantile(
        string bucketName,
        double quantile,
        params (string Key, string Value)[] labels)
    {
        if (quantile is < 0 or > 1)
        {
            return null;
        }

        var buckets = new SortedDictionary<double, double>();

        foreach (var sample in _samples)
        {
            if (sample.Name != bucketName || !Matches(sample, labels))
            {
                continue;
            }

            if (!sample.Labels.TryGetValue("le", out var le) ||
                !TryParseBound(le, out var upper))
            {
                continue;
            }

            buckets[upper] = buckets.TryGetValue(upper, out var current)
                ? current + sample.Value
                : sample.Value;
        }

        if (buckets.Count == 0)
        {
            return null;
        }

        double total;
        if (!buckets.TryGetValue(double.PositiveInfinity, out total))
        {
            total = buckets.Values.Last();
        }

        if (total <= 0 || double.IsNaN(total))
        {
            return null;
        }

        var rank = quantile * total;
        var previousUpper = 0d;
        var previousCount = 0d;

        foreach (var (upper, count) in buckets)
        {
            if (count < rank)
            {
                previousUpper = upper;
                previousCount = count;
                continue;
            }

            if (double.IsInfinity(upper))
            {
                // The quantile fell into the +Inf bucket; the best finite answer is the
                // previous boundary.
                return double.IsInfinity(previousUpper) ? null : previousUpper;
            }

            if (count <= previousCount)
            {
                return upper;
            }

            return previousUpper +
                   (upper - previousUpper) * (rank - previousCount) / (count - previousCount);
        }

        return double.IsInfinity(previousUpper) ? null : previousUpper;
    }

    private static bool Matches(MetricsTextSample sample, (string Key, string Value)[] labels)
    {
        foreach (var (key, value) in labels)
        {
            if (!sample.Labels.TryGetValue(key, out var actual) ||
                !string.Equals(actual, value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseBound(string text, out double value)
    {
        if (text == "+Inf")
        {
            value = double.PositiveInfinity;
            return true;
        }

        if (text == "-Inf")
        {
            value = double.NegativeInfinity;
            return true;
        }

        if (text == "NaN")
        {
            value = double.NaN;
            return false;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
