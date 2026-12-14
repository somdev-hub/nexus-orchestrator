using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Nexus.Orchestrator.Core.Telemetry;
using Nexus.Orchestrator.ViewModels;

namespace Nexus.Orchestrator.Views;

public sealed partial class CommonTelemetryView : UserControl
{
    public MainViewModel ViewModel { get; }

    public string CpuValue
    {
        get => (string)GetValue(CpuValueProperty);
        set => SetValue(CpuValueProperty, value);
    }
    public static readonly DependencyProperty CpuValueProperty =
        DependencyProperty.Register(nameof(CpuValue), typeof(string), typeof(CommonTelemetryView), new PropertyMetadata("—"));

    public string MemoryValue
    {
        get => (string)GetValue(MemoryValueProperty);
        set => SetValue(MemoryValueProperty, value);
    }
    public static readonly DependencyProperty MemoryValueProperty =
        DependencyProperty.Register(nameof(MemoryValue), typeof(string), typeof(CommonTelemetryView), new PropertyMetadata("—"));

    public CommonTelemetryView(MainViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.TelemetryHistoryStoreUpdated += OnHistoryUpdated;
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.TelemetryHistoryStoreUpdated -= OnHistoryUpdated;
    }

    private void OnHistoryUpdated(object? sender, EventArgs e)
    {
        Refresh();
    }

    private void Refresh()
    {
        var histories = ViewModel.TelemetryRows
            .Select(row => ViewModel.TelemetryHistoryStore.GetHistory(row.Id))
            .ToList();

        // CPU chart - average CPU across every service, bucketed to keep the timeline readable.
        var cpuSamples = AggregateByTime(histories, snapshot => snapshot.CpuPercent, TimeSpan.FromSeconds(10));
        CpuChart.SetSamples(cpuSamples.Select(sample => (sample.Time, (double?)sample.Value)).ToList());

        // Memory chart - average working set across every service, in MB.
        var memorySamples = AggregateByTime(
            histories,
            snapshot => snapshot.WorkingSetBytes is long bytes ? bytes / (1024d * 1024d) : null,
            TimeSpan.FromSeconds(10));
        MemoryChart.SetSamples(memorySamples.Select(sample => (sample.Time, (double?)sample.Value)).ToList());

        // Current value cards - the newest aggregate, never a fabricated placeholder.
        CpuValue = cpuSamples.Count > 0 ? $"{cpuSamples[^1].Value:0.#}%" : "—";
        MemoryValue = memorySamples.Count > 0 ? $"{memorySamples[^1].Value:0.#}" : "—";
    }

    /// <summary>
    /// Merges every service's history into one time series by averaging values that fall in the
    /// same bucket. Returns ascending points so the chart always reads oldest-left, newest-right.
    /// </summary>
    private static List<(DateTimeOffset Time, double Value)> AggregateByTime(
        IReadOnlyList<IReadOnlyList<MetricSnapshot>> histories,
        Func<MetricSnapshot, double?> selector,
        TimeSpan bucketSize)
    {
        var bucketTicks = bucketSize.Ticks;
        var buckets = new SortedDictionary<long, (double Sum, int Count)>();

        foreach (var snapshot in histories.SelectMany(history => history))
        {
            if (selector(snapshot) is not double value ||
                double.IsNaN(value) ||
                double.IsInfinity(value))
            {
                continue;
            }

            var ticks = snapshot.SampledAt.UtcTicks;
            var bucket = ticks - (ticks % bucketTicks);

            buckets[bucket] = buckets.TryGetValue(bucket, out var existing)
                ? (existing.Sum + value, existing.Count + 1)
                : (value, 1);
        }

        return buckets
            .Select(pair => (
                Time: new DateTimeOffset(pair.Key, TimeSpan.Zero).ToLocalTime(),
                Value: pair.Value.Sum / pair.Value.Count))
            .ToList();
    }
}