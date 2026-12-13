using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Nexus.Orchestrator.Core.Telemetry;
using Nexus.Orchestrator.ViewModels;

namespace Nexus.Orchestrator.Views;

public sealed partial class ServiceTelemetryView : UserControl
{
	public MainViewModel ViewModel { get; }

	public string CpuValue
	{
		get => (string)GetValue(CpuValueProperty);
		set => SetValue(CpuValueProperty, value);
	}
	public static readonly DependencyProperty CpuValueProperty =
		DependencyProperty.Register(nameof(CpuValue), typeof(string), typeof(ServiceTelemetryView), new PropertyMetadata("—"));

	public string MemoryValue
	{
		get => (string)GetValue(MemoryValueProperty);
		set => SetValue(MemoryValueProperty, value);
	}
	public static readonly DependencyProperty MemoryValueProperty =
		DependencyProperty.Register(nameof(MemoryValue), typeof(string), typeof(ServiceTelemetryView), new PropertyMetadata("—"));

	public string RequestRateValue
	{
		get => (string)GetValue(RequestRateValueProperty);
		set => SetValue(RequestRateValueProperty, value);
	}
	public static readonly DependencyProperty RequestRateValueProperty =
		DependencyProperty.Register(nameof(RequestRateValue), typeof(string), typeof(ServiceTelemetryView), new PropertyMetadata("—"));

	public ServiceTelemetryView(MainViewModel viewModel)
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
		var service = ViewModel.SelectedTelemetryService;
		if (service is null)
		{
			CpuValue = "—";
			MemoryValue = "—";
			RequestRateValue = "—";
			CpuChart.SetSamples(Array.Empty<(DateTimeOffset, double?)>());
			MemoryChart.SetSamples(Array.Empty<(DateTimeOffset, double?)>());
			RequestRateChart.SetSamples(Array.Empty<(DateTimeOffset, double?)>());
			P95Chart.SetSamples(Array.Empty<(DateTimeOffset, double?)>());
			HeapChart.SetSamples(Array.Empty<(DateTimeOffset, double?)>());
			return;
		}

		var history = ViewModel.TelemetryHistoryStore.GetHistory(service.Id);
		var latest = history.LastOrDefault();

		// Current value cards
		CpuValue = latest?.CpuPercent is double cpu ? $"{cpu:0.#}" : "—";
		MemoryValue = latest?.WorkingSetBytes is long ws ? TelemetryFormat.Bytes(ws) : "—";
		RequestRateValue = latest?.RequestRatePerSecond is double rate ? $"{rate:0.##}" : "—";

		// Charts - pass (time, value) tuples directly
		CpuChart.Configure("%", true);
		CpuChart.Format = "0.#";
		CpuChart.SetSamples(history.Select(s => (s.SampledAt, s.CpuPercent)).ToList());

		MemoryChart.Configure(" MB", false);
		MemoryChart.Format = "0.#";
		MemoryChart.SetSamples(history.Select(s => (s.SampledAt, s.WorkingSetBytes is long w ? (double)w / (1024 * 1024) : (double?)null)).ToList());

		RequestRateChart.Configure(" req/s", false);
		RequestRateChart.Format = "0.##";
		RequestRateChart.SetSamples(history.Select(s => (s.SampledAt, s.RequestRatePerSecond)).ToList());

		P95Chart.Configure(" ms", false);
		P95Chart.Format = "0.#";
		P95Chart.SetSamples(history.Select(s => (s.SampledAt, s.RequestP95Ms)).ToList());

		HeapChart.Configure(" MB", false);
		HeapChart.Format = "0.#";
		HeapChart.SetSamples(history.Select(s => (s.SampledAt, s.HeapUsedBytes is double h ? (double)h / (1024 * 1024) : (double?)null)).ToList());
	}
}