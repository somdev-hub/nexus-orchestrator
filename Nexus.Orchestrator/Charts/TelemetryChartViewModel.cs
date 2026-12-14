using System.Collections.ObjectModel;
using System.Globalization;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using LiveChartsCore.SkiaSharpView.SKCharts;
using Microsoft.UI.Xaml;
using Nexus.Orchestrator.Mvvm;
using SkiaSharp;

namespace Nexus.Orchestrator.Charts;

/// <summary>
/// View model for a reusable telemetry line chart. Holds the LiveCharts2 series, axes,
/// and theme-aware paints. All chart configuration lives here so every metric card shares
/// the same behaviour: a timeline X axis (oldest left, newest right), a metric-specific
/// Y axis and a bounded rolling window.
/// </summary>
public sealed class TelemetryChartViewModel : ObservableObject
{
	private const int MaxSamples = 60;

	private static readonly SKColor DefaultAccent = new(155, 89, 182, 255);
	private static readonly SKColor DefaultText = new(150, 150, 150, 230);

	private static readonly long[] TimeStepTicks = BuildTimeSteps();

	private readonly ObservableCollection<ISeries> _series = new();
	private readonly ObservableCollection<ICartesianAxis> _xAxes = new();
	private readonly ObservableCollection<ICartesianAxis> _yAxes = new();
	private readonly LineSeries<DateTimePoint> _lineSeries;
	private readonly DateTimeAxis _xAxis;
	private IReadOnlyList<DateTimePoint> _currentPoints = Array.Empty<DateTimePoint>();
	private readonly Axis _yAxis;
	private readonly IChartTooltip _tooltip;
	private readonly LiveChartsCore.Measure.Margin _drawMargin = new(4, 8, 12, 4);
	private readonly Thickness _margin = new(0);
	private readonly TimeSpan _animationsSpeed = TimeSpan.FromMilliseconds(300);

	private string _automationName;
	private string _emptyMessage = "No telemetry samples yet";
	private string _unitLabel = string.Empty;
	private string _format = "0.#";
	private string _xLabelFormat = "HH:mm:ss";
	private bool _isPercent;
	private bool _hasSamples;
	private double _headroomFactor = 1.25;
	private double _currentMaxValue;
	private int _maxTimeIntervals = 4;

	public TelemetryChartViewModel(string automationName)
	{
		_automationName = string.IsNullOrWhiteSpace(automationName) ? "Telemetry chart" : automationName;

		_lineSeries = new LineSeries<DateTimePoint>
		{
			Name = "Value",
			Values = Array.Empty<DateTimePoint>(),
			GeometrySize = 0,
			LineSmoothness = 0,
			GeometryFill = null,
			GeometryStroke = null,
			Stroke = new SolidColorPaint { Color = DefaultAccent, StrokeThickness = 2 },
			Fill = new SolidColorPaint { Color = DefaultAccent.WithAlpha(38) }
		};
		_series.Add(_lineSeries);

		_xAxis = new DateTimeAxis(TimeSpan.FromSeconds(1), FormatXLabel)
		{
			MinStep = TimeSpan.FromSeconds(15).Ticks,
			LabelsPaint = new SolidColorPaint { Color = DefaultText },
			TextSize = 11,
			SeparatorsPaint = null
		};
		_xAxes.Add(_xAxis);

		_yAxis = new Axis
		{
			Labeler = FormatYLabel,
			MinLimit = 0,
			MaxLimit = 100,
			MinStep = 20,
			LabelsPaint = new SolidColorPaint { Color = DefaultText },
			SeparatorsPaint = new SolidColorPaint { Color = DefaultText.WithAlpha(40), StrokeThickness = 1 },
			TextSize = 11
		};
		_yAxes.Add(_yAxis);

		_tooltip = new SKDefaultTooltip();
	}

	public ObservableCollection<ISeries> Series => _series;
	public ObservableCollection<ICartesianAxis> XAxes => _xAxes;
	public ObservableCollection<ICartesianAxis> YAxes => _yAxes;
	public LiveChartsCore.Measure.Margin DrawMargin => _drawMargin;
	public Thickness Margin => _margin;
	public TimeSpan AnimationsSpeed => _animationsSpeed;
	public IChartTooltip? Tooltip => _tooltip;

	public string AutomationName
	{
		get => _automationName;
		set => SetProperty(ref _automationName, value);
	}

	/// <summary>Text shown on the chart surface while it has no usable samples.</summary>
	public string EmptyMessage
	{
		get => _emptyMessage;
		set => SetProperty(ref _emptyMessage, value);
	}

	public bool HasSamples => _hasSamples;

	public Visibility EmptyVisibility => _hasSamples ? Visibility.Collapsed : Visibility.Visible;

	/// <summary>Configures the chart for a metric with a fixed 0-100 range (e.g. CPU %).</summary>
	public void ConfigurePercent(string unitLabel = "%", string format = "0.#")
	{
		Configure(unitLabel, isPercent: true, format);
	}

	/// <summary>Configures the chart for a metric with auto-scaled Y (e.g. Memory MB).</summary>
	public void ConfigureAuto(string unitLabel = " MB", string format = "0.#", double headroomFactor = 1.25)
	{
		Configure(unitLabel, isPercent: false, format, headroomFactor);
	}

	/// <summary>Configures the chart Y-axis for either a fixed percent range or an auto-scaled range.</summary>
	public void Configure(string unitLabel, bool isPercent, string? format = null, double headroomFactor = 1.25)
	{
		_unitLabel = unitLabel ?? string.Empty;
		_isPercent = isPercent;
		_headroomFactor = headroomFactor > 0 ? headroomFactor : 1.25;

		if (!string.IsNullOrWhiteSpace(format))
		{
			_format = format;
		}

		if (isPercent)
		{
			// 0-100% with four intervals; keeps labels readable at the compact service-chart height.
			_yAxis.MinLimit = 0;
			_yAxis.MaxLimit = 100;
			_yAxis.MinStep = 25;
		}
		else if (_currentMaxValue > 0)
		{
			var step = NiceStep(_currentMaxValue * _headroomFactor / 4);
			_yAxis.MinLimit = 0;
			_yAxis.MaxLimit = step * 4;
			_yAxis.MinStep = step;
		}
		else
		{
			// Fallback grid for an empty chart, wide enough to avoid overlapping labels.
			_yAxis.MinLimit = 0;
			_yAxis.MaxLimit = 4;
			_yAxis.MinStep = 1;
		}

		_yAxis.Labeler = FormatYLabel;
	}

	/// <summary>Replaces the series data with an ascending, bounded rolling window of samples.</summary>
	public void SetSamples(IReadOnlyList<(DateTimeOffset Time, double? Value)> samples)
	{
		var window = samples
			.Where(sample => sample.Value is double value &&
				!double.IsNaN(value) &&
				!double.IsInfinity(value))
			.OrderBy(sample => sample.Time)
			.ToList();

		if (window.Count > MaxSamples)
		{
			window = window.Skip(window.Count - MaxSamples).ToList();
		}

		var points = window
			.Select(sample => new DateTimePoint(sample.Time.LocalDateTime, sample.Value!.Value))
			.ToList();

		_lineSeries.Values = points;
		_currentPoints = points;
		_currentMaxValue = points.Count == 0 ? 0 : points.Max(point => point.Value ?? 0);

		UpdateXAxis(points);
		Configure(_unitLabel, _isPercent, _format, _headroomFactor);

		if (_hasSamples != (points.Count > 0))
		{
			_hasSamples = points.Count > 0;
			OnPropertyChanged(nameof(HasSamples), nameof(EmptyVisibility));
		}
	}

	/// <summary>
	/// Adjusts the number of time-axis labels to the available chart width so narrow service
	/// charts do not crowd or overlap their timestamps.
	/// </summary>
	public void SetViewportWidth(double width)
	{
		if (width <= 0 || double.IsNaN(width) || double.IsInfinity(width))
		{
			return;
		}

		var intervals = width < 260 ? 2 : width < 420 ? 3 : 4;
		if (intervals == _maxTimeIntervals)
		{
			return;
		}

		_maxTimeIntervals = intervals;
		UpdateXAxis(_currentPoints);
	}

	/// <summary>Re-applies theme-aware colors when the actual theme changes.</summary>
	public void ApplyTheme(SKColor accentColor, SKColor textColor)
	{
		_lineSeries.Stroke = new SolidColorPaint { Color = accentColor, StrokeThickness = 2 };
		_lineSeries.Fill = new SolidColorPaint { Color = accentColor.WithAlpha(38) };

		_xAxis.LabelsPaint = new SolidColorPaint { Color = textColor };
		_yAxis.LabelsPaint = new SolidColorPaint { Color = textColor };
		_yAxis.SeparatorsPaint = new SolidColorPaint { Color = textColor.WithAlpha(40), StrokeThickness = 1 };
	}

	private string FormatYLabel(double value) =>
		value.ToString(_format, CultureInfo.CurrentCulture) + _unitLabel;

	private string FormatXLabel(DateTime value) =>
		value.ToString(_xLabelFormat, CultureInfo.CurrentCulture);

	private void UpdateXAxis(IReadOnlyList<DateTimePoint> points)
	{
		if (points.Count == 0)
		{
			// Keep an intentional, empty one-minute window with a readable tick count
			// instead of letting the axis collapse into overlapping labels.
			var now = DateTime.Now.Ticks;
			var emptyStep = NiceTimeStep(TimeSpan.FromMinutes(1).Ticks / Math.Max(1, _maxTimeIntervals));
			_xAxis.MinStep = emptyStep;
			_xAxis.MinLimit = FloorToStep(now - TimeSpan.FromMinutes(1).Ticks, emptyStep);
			_xAxis.MaxLimit = CeilToStep(now, emptyStep);
			_xLabelFormat = emptyStep >= TimeSpan.FromMinutes(1).Ticks ? "HH:mm" : "HH:mm:ss";
			return;
		}

		var first = points[0].DateTime.Ticks;
		var last = points[^1].DateTime.Ticks;

		long min;
		long max;

		if (first == last)
		{
			// A single point still needs a window, otherwise the axis collapses.
			min = first - TimeSpan.FromSeconds(15).Ticks;
			max = last + TimeSpan.FromSeconds(15).Ticks;
		}
		else
		{
			var pad = Math.Max(TimeSpan.FromSeconds(2).Ticks, (last - first) / 30);
			min = first - pad;
			max = last + pad;
		}

		var span = Math.Max(TimeSpan.FromSeconds(1).Ticks, max - min);
		var step = NiceTimeStep(span / (double)_maxTimeIntervals);

		// Snap the window to whole tick intervals so labels land at even timestamps and
		// the visible tick count matches the chosen density.
		min = FloorToStep(min, step);
		max = CeilToStep(max, step);
		if (max <= min)
		{
			max = min + step;
		}

		_xLabelFormat = step >= TimeSpan.FromDays(1).Ticks
			? "MMM d"
			: step >= TimeSpan.FromMinutes(1).Ticks
				? "HH:mm"
				: "HH:mm:ss";

		_xAxis.MinStep = step;
		_xAxis.MinLimit = min;
		_xAxis.MaxLimit = max;
	}

	private static long FloorToStep(long value, long step)
	{
		var remainder = value % step;
		return remainder < 0 ? value - (remainder + step) : value - remainder;
	}

	private static long CeilToStep(long value, long step)
	{
		var remainder = value % step;
		return remainder == 0 ? value : value + (step - remainder);
	}

	private static double NiceStep(double value)
	{
		if (value <= 0)
		{
			return 1;
		}

		var magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
		var scaled = value / magnitude;
		var nice = scaled <= 1 ? 1 : scaled <= 2 ? 2 : scaled <= 2.5 ? 2.5 : scaled <= 5 ? 5 : 10;
		return nice * magnitude;
	}

	private static long NiceTimeStep(double ticks)
	{
		if (ticks <= 0)
		{
			return TimeSpan.FromSeconds(1).Ticks;
		}

		foreach (var step in TimeStepTicks)
		{
			if (step >= ticks)
			{
				return step;
			}
		}

		return TimeSpan.FromDays(1).Ticks;
	}

	private static long[] BuildTimeSteps()
	{
		TimeSpan[] steps =
		[
			TimeSpan.FromSeconds(1),
			TimeSpan.FromSeconds(2),
			TimeSpan.FromSeconds(5),
			TimeSpan.FromSeconds(10),
			TimeSpan.FromSeconds(15),
			TimeSpan.FromSeconds(30),
			TimeSpan.FromMinutes(1),
			TimeSpan.FromMinutes(2),
			TimeSpan.FromMinutes(5),
			TimeSpan.FromMinutes(10),
			TimeSpan.FromMinutes(15),
			TimeSpan.FromMinutes(30),
			TimeSpan.FromHours(1),
			TimeSpan.FromHours(2),
			TimeSpan.FromHours(6),
			TimeSpan.FromHours(12),
			TimeSpan.FromDays(1)
		];

		return steps.Select(step => step.Ticks).ToArray();
	}
}
