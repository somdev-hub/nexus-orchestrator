using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Nexus.Orchestrator.ViewModels;

namespace Nexus.Orchestrator.Views;

public sealed partial class ServiceTelemetryView : UserControl
{
	private const double MinimumContentHeight = 630;

	private bool _selectionInitialized;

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
		TelemetryScroll.SizeChanged += OnScrollSizeChanged;
	}

	private void OnScrollSizeChanged(object sender, SizeChangedEventArgs e)
	{
		UpdateContentHeight(e.NewSize.Height);
	}

	/// <summary>
	/// Gives the content the exact viewport height so the star-sized chart rows share the
	/// remaining space. Below the minimum the scroll viewer takes over instead of squeezing
	/// the charts into unreadable slivers.
	/// </summary>
	private void UpdateContentHeight(double viewportHeight)
	{
		ContentRoot.Height = Math.Max(MinimumContentHeight, viewportHeight);
	}

	private void OnLoaded(object sender, RoutedEventArgs e)
	{
		ViewModel.TelemetryHistoryStoreUpdated += OnHistoryUpdated;
		ViewModel.PropertyChanged += OnViewModelPropertyChanged;
		UpdateContentHeight(TelemetryScroll.ActualHeight);
		EnsureInitialSelection();
		Refresh();
	}

	/// <summary>
	/// Picks a useful default the first time the page is shown: prefer a running service that
	/// already has process samples, then any running service, then the first row.
	/// </summary>
	private void EnsureInitialSelection()
	{
		if (_selectionInitialized)
		{
			return;
		}

		_selectionInitialized = true;

		var current = ViewModel.SelectedTelemetryService;
		if (current is not null && HasProcessSamples(current.Id))
		{
			return;
		}

		var candidate = ViewModel.TelemetryRows
			.Where(row => HasProcessSamples(row.Id))
			.OrderByDescending(row => row.Service.IsActive)
			.FirstOrDefault()
			?? ViewModel.TelemetryRows.FirstOrDefault(row => row.Service.IsActive)
			?? ViewModel.TelemetryRows.FirstOrDefault();

		if (candidate is not null)
		{
			ViewModel.SelectedTelemetryService = candidate;
		}
	}

	private bool HasProcessSamples(string serviceId) =>
		ViewModel.TelemetryHistoryStore.GetHistory(serviceId)
			.Any(snapshot => snapshot.CpuPercent is not null || snapshot.WorkingSetBytes is not null);

	private void OnUnloaded(object sender, RoutedEventArgs e)
	{
		ViewModel.TelemetryHistoryStoreUpdated -= OnHistoryUpdated;
		ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
	}

	private void OnHistoryUpdated(object? sender, EventArgs e)
	{
		Refresh();
	}

	private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName is nameof(MainViewModel.SelectedTelemetryService))
		{
			Refresh();
		}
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
		CpuValue = latest?.CpuPercent is double cpu ? $"{cpu:0.#}%" : "—";
		MemoryValue = latest?.WorkingSetBytes is long ws ? TelemetryFormat.Bytes(ws) : "—";
		RequestRateValue = latest?.RequestRatePerSecond is double rate ? $"{rate:0.##}" : "—";

		// Charts - pass (time, value) tuples; the shared chart sorts and windows them.
		CpuChart.SetSamples(history.Select(s => (s.SampledAt, s.CpuPercent)).ToList());
		MemoryChart.SetSamples(history.Select(s => (s.SampledAt, s.WorkingSetBytes is long w ? (double)w / (1024 * 1024) : (double?)null)).ToList());
		RequestRateChart.SetSamples(history.Select(s => (s.SampledAt, s.RequestRatePerSecond)).ToList());
		P95Chart.SetSamples(history.Select(s => (s.SampledAt, s.RequestP95Ms)).ToList());
		HeapChart.SetSamples(history.Select(s => (s.SampledAt, s.HeapUsedBytes is double h ? (double)h / (1024 * 1024) : (double?)null)).ToList());
	}
}