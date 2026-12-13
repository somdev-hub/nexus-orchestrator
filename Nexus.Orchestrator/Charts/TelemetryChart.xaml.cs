using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Nexus.Orchestrator.Charts;

public sealed partial class TelemetryChart : UserControl
{
	private readonly TelemetryChartViewModel _viewModel;

	public TelemetryChartViewModel ViewModel => _viewModel;

	public TelemetryChart()
	{
		_viewModel = new TelemetryChartViewModel(AutomationName);
		InitializeComponent();
		Loaded += OnLoaded;
		ActualThemeChanged += OnActualThemeChanged;
	}

	public string AutomationName
	{
		get => (string)GetValue(AutomationNameProperty);
		set => SetValue(AutomationNameProperty, value);
	}
	public static readonly DependencyProperty AutomationNameProperty =
		DependencyProperty.Register(nameof(AutomationName), typeof(string), typeof(TelemetryChart), new PropertyMetadata("Telemetry chart"));

	public string MetricLabel
	{
		get => (string)GetValue(MetricLabelProperty);
		set => SetValue(MetricLabelProperty, value);
	}
	public static readonly DependencyProperty MetricLabelProperty =
		DependencyProperty.Register(nameof(MetricLabel), typeof(string), typeof(TelemetryChart), new PropertyMetadata(string.Empty, OnMetricLabelChanged));

	private static void OnMetricLabelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
	{
		// AutomationName is set once in the constructor; no runtime change needed.
	}

	public string Format
	{
		get => (string)GetValue(FormatProperty);
		set => SetValue(FormatProperty, value);
	}
	public static readonly DependencyProperty FormatProperty =
		DependencyProperty.Register(nameof(Format), typeof(string), typeof(TelemetryChart), new PropertyMetadata("0.##"));

	public string UnitLabel
	{
		get => (string)GetValue(UnitLabelProperty);
		set => SetValue(UnitLabelProperty, value);
	}
	public static readonly DependencyProperty UnitLabelProperty =
		DependencyProperty.Register(nameof(UnitLabel), typeof(string), typeof(TelemetryChart), new PropertyMetadata(" MB", OnUnitLabelChanged));

	private static void OnUnitLabelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
	{
		if (d is TelemetryChart chart)
		{
			chart._viewModel.Configure(chart.UnitLabel, chart.IsPercent);
		}
	}

	public bool IsPercent
	{
		get => (bool)GetValue(IsPercentProperty);
		set => SetValue(IsPercentProperty, value);
	}
	public static readonly DependencyProperty IsPercentProperty =
		DependencyProperty.Register(nameof(IsPercent), typeof(bool), typeof(TelemetryChart), new PropertyMetadata(false, OnIsPercentChanged));

	private static void OnIsPercentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
	{
		if (d is TelemetryChart chart)
		{
			chart._viewModel.Configure(chart.UnitLabel, chart.IsPercent);
		}
	}

	public void Configure(string unitLabel, bool isPercent)
	{
		_viewModel.Configure(unitLabel, isPercent);
	}

	public void SetSamples(IReadOnlyList<(DateTimeOffset Time, double? Value)> samples)
	{
		_viewModel.SetSamples(samples);
	}

	private void OnLoaded(object sender, RoutedEventArgs e)
	{
		// Apply theme after the XAML tree is loaded so ActualTheme is valid.
		_viewModel.ApplyTheme(ActualTheme);
	}

	private void OnActualThemeChanged(FrameworkElement sender, object args)
	{
		_viewModel.ApplyTheme(ActualTheme);
	}

	private void Refresh()
	{
		// Re-apply current samples with the new value selector.
		// Callers should call SetSamples after changing ValueSelector.
	}
}
