using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;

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
		SizeChanged += OnSizeChanged;
	}

	public string AutomationName
	{
		get => (string)GetValue(AutomationNameProperty);
		set => SetValue(AutomationNameProperty, value);
	}
	public static readonly DependencyProperty AutomationNameProperty =
		DependencyProperty.Register(nameof(AutomationName), typeof(string), typeof(TelemetryChart), new PropertyMetadata("Telemetry chart", OnAutomationNameChanged));

	private static void OnAutomationNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
	{
		if (d is TelemetryChart chart && e.NewValue is string name)
		{
			chart._viewModel.AutomationName = name;
		}
	}

	public string MetricLabel
	{
		get => (string)GetValue(MetricLabelProperty);
		set => SetValue(MetricLabelProperty, value);
	}
	public static readonly DependencyProperty MetricLabelProperty =
		DependencyProperty.Register(nameof(MetricLabel), typeof(string), typeof(TelemetryChart), new PropertyMetadata(string.Empty));

	public string Format
	{
		get => (string)GetValue(FormatProperty);
		set => SetValue(FormatProperty, value);
	}
	public static readonly DependencyProperty FormatProperty =
		DependencyProperty.Register(nameof(Format), typeof(string), typeof(TelemetryChart), new PropertyMetadata("0.##", OnFormatChanged));

	private static void OnFormatChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
	{
		if (d is TelemetryChart chart)
		{
			chart._viewModel.Configure(chart.UnitLabel, chart.IsPercent, chart.Format);
		}
	}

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
			chart._viewModel.Configure(chart.UnitLabel, chart.IsPercent, chart.Format);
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
			chart._viewModel.Configure(chart.UnitLabel, chart.IsPercent, chart.Format);
		}
	}

	public string EmptyMessage
	{
		get => (string)GetValue(EmptyMessageProperty);
		set => SetValue(EmptyMessageProperty, value);
	}
	public static readonly DependencyProperty EmptyMessageProperty =
		DependencyProperty.Register(nameof(EmptyMessage), typeof(string), typeof(TelemetryChart), new PropertyMetadata("No telemetry samples yet", OnEmptyMessageChanged));

	private static void OnEmptyMessageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
	{
		if (d is TelemetryChart chart && e.NewValue is string message)
		{
			chart._viewModel.EmptyMessage = message;
		}
	}

	public void SetSamples(IReadOnlyList<(DateTimeOffset Time, double? Value)> samples)
	{
		_viewModel.SetSamples(samples);
	}

	private void OnLoaded(object sender, RoutedEventArgs e)
	{
		_viewModel.SetViewportWidth(ActualWidth);
		ApplyThemeColors();
	}

	private void OnSizeChanged(object sender, SizeChangedEventArgs e)
	{
		_viewModel.SetViewportWidth(e.NewSize.Width);
	}

	private void OnActualThemeChanged(FrameworkElement sender, object args)
	{
		ApplyThemeColors();
	}

	private void ApplyThemeColors()
	{
		SKColor accent = new(155, 89, 182, 255);
		SKColor text = new(150, 150, 150, 230);

		try
		{
			if (TryGetThemeBrush("AccentFillColorDefaultBrush", out var accentSb))
			{
				accent = new SKColor(accentSb.Color.R, accentSb.Color.G, accentSb.Color.B, accentSb.Color.A);
			}
			else if (TryGetThemeBrush("SystemControlAccentColorBrush", out accentSb))
			{
				accent = new SKColor(accentSb.Color.R, accentSb.Color.G, accentSb.Color.B, accentSb.Color.A);
			}

			if (TryGetThemeBrush("TextFillColorPrimaryBrush", out var textSb))
			{
				text = new SKColor(textSb.Color.R, textSb.Color.G, textSb.Color.B, textSb.Color.A);
			}
		}
		catch
		{
			// Use defaults if theme resources are not available.
		}

		_viewModel.ApplyTheme(accent, text);
	}

	private bool TryGetThemeBrush(string key, out SolidColorBrush brush)
	{
		if (Application.Current?.Resources.TryGetValue(key, out var appValue) == true &&
			appValue is SolidColorBrush appBrush)
		{
			brush = appBrush;
			return true;
		}

		if (Resources.TryGetValue(key, out var localValue) && localValue is SolidColorBrush localBrush)
		{
			brush = localBrush;
			return true;
		}

		brush = null!;
		return false;
	}
}
