using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Nexus.Orchestrator.Core.Telemetry;
using Nexus.Orchestrator.ViewModels;

namespace Nexus.Orchestrator.Views;

public sealed partial class CommonTelemetryView : UserControl
{
    public MainViewModel ViewModel { get; }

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
        var allSnapshots = ViewModel.TelemetryRows
            .SelectMany(row => ViewModel.TelemetryHistoryStore.GetHistory(row.Id))
            .GroupBy(s => s.ServiceId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<MetricSnapshot>)g.ToList());

        // CPU chart - aggregate across all services (average)
        var cpuSamples = AggregateByTime(allSnapshots, s => s.CpuPercent);
        CpuChart.SetSamples(cpuSamples.Select<MetricSnapshot, (DateTimeOffset Time, double? Value)>(s => (s.SampledAt, s.CpuPercent)).ToList());

        // Memory chart - aggregate across all services (average in MB)
        var memorySamples = AggregateByTime(allSnapshots, s => s.WorkingSetBytes is long ws ? (double)ws / (1024 * 1024) : null);
        MemoryChart.SetSamples(memorySamples.Select<MetricSnapshot, (DateTimeOffset Time, double? Value)>(s => (s.SampledAt, s.WorkingSetBytes is long ws2 ? (double)ws2 / (1024 * 1024) : null)).ToList());
    }

    private static IReadOnlyList<MetricSnapshot> AggregateByTime(
        Dictionary<string, IReadOnlyList<MetricSnapshot>> byService,
        Func<MetricSnapshot, double?> selector)
    {
        // Merge all service snapshots into a unified time series by rounding to nearest 10 seconds
        var buckets = new Dictionary<long, List<double>>();
        foreach (var samples in byService.Values)
        {
            foreach (var sample in samples)
            {
                var val = selector(sample);
                if (val is double v && !double.IsNaN(v) && !double.IsInfinity(v))
                {
                    var bucket = sample.SampledAt.ToUnixTimeSeconds() / 10 * 10;
                    if (!buckets.TryGetValue(bucket, out var list))
                    {
                        list = new List<double>();
                        buckets[bucket] = list;
                    }
                    list.Add(v);
                }
            }
        }

        var result = new List<MetricSnapshot>();
        foreach (var (bucket, values) in buckets.OrderBy(kv => kv.Key))
        {
            var avg = values.Average();
            var dt = DateTimeOffset.FromUnixTimeSeconds(bucket * 10);
            result.Add(MetricSnapshot.Empty("__aggregate__", TelemetryKind.Process, dt) with
            {
                CpuPercent = avg,
                WorkingSetBytes = (long)(avg * 1024 * 1024)
            });
        }
        return result;
    }
}