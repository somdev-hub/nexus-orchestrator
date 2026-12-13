using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using LiveChartsCore;
using LiveChartsCore.Drawing;
using LiveChartsCore.Kernel;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using LiveChartsCore.SkiaSharpView.SKCharts;
using LiveChartsCore.SkiaSharpView.WinUI;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Nexus.Orchestrator.Mvvm;
using SkiaSharp;

namespace Nexus.Orchestrator.Charts;

/// <summary>
/// View model for a reusable telemetry line chart. Holds the LiveCharts2 series, axes,
/// and theme-aware paints. All chart configuration lives here so CPU and Memory cards
/// share the same code.
/// </summary>
public sealed class TelemetryChartViewModel : ObservableObject
{
	private const int MaxSamples = 60;

	private readonly ObservableCollection<ISeries> _series = new();
	private readonly ObservableCollection<ICartesianAxis> _xAxes = new();
	private readonly ObservableCollection<ICartesianAxis> _yAxes = new();
	private readonly LiveChartsCore.Measure.Margin _drawMargin = new(30, 10, 10, 28);
	private readonly Thickness _margin = new(0);
	private readonly TimeSpan _animationsSpeed = TimeSpan.FromMilliseconds(300);
	private readonly string _automationName;

	private ISeries? _lineSeries;
	private IChartTooltip? _tooltip;
	private string _unitLabel = string.Empty;
	private Func<double, string>? _yFormatter;
	private double _yMaxLimit = 100;
	private bool _yMinLimitZero = true;

	public TelemetryChartViewModel(string automationName)
	{
		_automationName = automationName;
		InitializeAxes();
		InitializeTooltip();
	}

	public ObservableCollection<ISeries> Series => _series;
	public ObservableCollection<ICartesianAxis> XAxes => _xAxes;
	public ObservableCollection<ICartesianAxis> YAxes => _yAxes;
	public LiveChartsCore.Measure.Margin DrawMargin => _drawMargin;
	public Thickness Margin => _margin;
	public TimeSpan AnimationsSpeed => _animationsSpeed;
	public IChartTooltip? Tooltip => _tooltip;
	public string AutomationName => _automationName;

	/// <summary>Configures the chart for a metric with a fixed 0-100 range (e.g. CPU %).</summary>
	public void ConfigurePercent(string unitLabel = "%")
	{
		Configure(unitLabel, isPercent: true);
	}

	/// <summary>Configures the chart for a metric with auto-scaled Y (e.g. Memory MB).</summary>
	public void ConfigureAuto(string unitLabel = " MB", double headroomFactor = 1.25)
	{
		Configure(unitLabel, isPercent: false, headroomFactor: headroomFactor);
	}

	/// <summary>Configures the chart Y-axis for either fixed percent range or auto-scaled range.</summary>
	public void Configure(string unitLabel, bool isPercent, double headroomFactor = 1.25)
	{
		_unitLabel = unitLabel;
		_yFormatter = v => $"{v:0.#}{unitLabel}";
		_yMinLimitZero = true;

		if (isPercent)
		{
			_yMaxLimit = 100;
		}
		else
		{
			_yMaxLimit = 0; // auto-scaled from data
		}

		UpdateYAxis();
	}

	/// <summary>Replaces the series data with a rolling window of samples.</summary>
	public void SetSamples(IReadOnlyList<(DateTimeOffset Time, double? Value)> samples)
	{
		if (_lineSeries is not LineSeries<double> line)
		{
			line = new LineSeries<double>
			{
				Name = _unitLabel,
				GeometrySize = 0,
				Stroke = new SolidColorPaint { Color = GetAccentColor(), StrokeThickness = 2 },
				Fill = new SolidColorPaint { Color = GetAccentColor().WithAlpha((byte)38) },
				GeometryFill = null,
				LineSmoothness = 0,
			};
			_lineSeries = line;
			_series.Clear();
			_series.Add(line);
		}

		// Skip the first sample if it is 0/uninitialized to avoid a startup spike.
		var filtered = samples.Skip(1).ToList();

		// Keep only the last MaxSamples points (rolling window).
		var window = filtered.Count > MaxSamples
			? filtered.Skip(filtered.Count - MaxSamples).ToList()
			: filtered;

		line.Values = window
			.Select(s => (double)(s.Value ?? 0))
			.ToList();

		UpdateXAxis(window.Select(s => s.Time));
		UpdateYAxisFromData(window.Select(s => s.Value ?? 0));
	}

	/// <summary>Re-applies theme-aware colors when the actual theme changes.</summary>
	public void ApplyTheme(ElementTheme theme)
	{
		if (_lineSeries is LineSeries<double> line)
		{
			line.Stroke = new SolidColorPaint { Color = GetAccentColor(), StrokeThickness = 2 };
			line.Fill = new SolidColorPaint { Color = GetAccentColor().WithAlpha((byte)38) };
		}
		UpdateAxesColors(theme);
	}

	private void InitializeAxes()
	{
		// X axis: time labels, few ticks.
		var xAxis = new DateTimeAxis(TimeSpan.FromSeconds(1), value => value.ToString("HH:mm:ss"))
		{
			MinLimit = double.NaN,
			MaxLimit = double.NaN,
			LabelsPaint = new SolidColorPaint { Color = GetTextColor(ElementTheme.Default).WithAlpha((byte)153) },
		};
		_xAxes.Add(xAxis);

		// Y axis: configured by ConfigurePercent/ConfigureAuto.
		var yAxis = new Axis
		{
			Labeler = _yFormatter ?? (v => $"{v:0.#}"),
			MinLimit = 0,
			MaxLimit = 100,
			LabelsPaint = new SolidColorPaint { Color = GetTextColor(ElementTheme.Default).WithAlpha((byte)153) },
		};
		_yAxes.Add(yAxis);
	}

	private void InitializeTooltip()
	{
		_tooltip = new SKDefaultTooltip();
	}

	private void UpdateXAxis(IEnumerable<DateTimeOffset> times)
	{
		var timeList = times.ToList();
		if (timeList.Count == 0) return;

		var xAxis = (DateTimeAxis)_xAxes[0];
		xAxis.MinLimit = timeList.First().ToUnixTimeSeconds();
		xAxis.MaxLimit = timeList.Last().ToUnixTimeSeconds();

		// Show at most 5 ticks.
		var tickCount = Math.Min(5, timeList.Count);
		var ticks = new ObservableCollection<double>();
		for (int i = 0; i < tickCount; i++)
		{
			var idx = (int)Math.Round((double)i * (timeList.Count - 1) / Math.Max(1, tickCount - 1));
			ticks.Add(timeList[idx].ToUnixTimeSeconds());
		}
		xAxis.MinStep = (timeList.Last().ToUnixTimeSeconds() - timeList.First().ToUnixTimeSeconds()) / Math.Max(1, tickCount - 1);
	}

	private void UpdateYAxis()
	{
		var yAxis = (Axis)_yAxes[0];
		yAxis.MinLimit = _yMinLimitZero ? 0 : double.NaN;
		yAxis.MaxLimit = _yMaxLimit > 0 ? _yMaxLimit : double.NaN;
		yAxis.Labeler = _yFormatter ?? (v => $"{v:0.#}");
	}

	private void UpdateYAxisFromData(IEnumerable<double> values)
	{
		var valueList = values.Where(v => !double.IsNaN(v) && !double.IsInfinity(v)).ToList();
		if (valueList.Count == 0 || _yMaxLimit > 0) return;

		var max = valueList.Max();
		var headroom = max * 1.25;
		var yAxis = (Axis)_yAxes[0];
		yAxis.MaxLimit = headroom > 0 ? headroom : 100;
	}

	private void UpdateAxesColors(ElementTheme theme)
	{
		var textColor = GetTextColor(theme).WithAlpha((byte)153);
		foreach (var axis in _xAxes.Concat<ICartesianAxis>(_yAxes))
		{
			if (axis is Axis a)
				a.LabelsPaint = new SolidColorPaint { Color = textColor };
			else if (axis is DateTimeAxis da)
				da.LabelsPaint = new SolidColorPaint { Color = textColor };
		}
	}

	private static SKColor GetAccentColor()
	{
		// Use the WinUI accent color equivalent.
		return new SKColor(0, 120, 212, 255);
	}

	private static SKColor GetTextColor(ElementTheme theme)
	{
		return theme == ElementTheme.Dark
			? new SKColor(220, 220, 220, 255)
			: new SKColor(60, 60, 60, 255);
	}

	private static SKColor GetSurfaceColor(ElementTheme theme)
	{
		return theme == ElementTheme.Dark
			? new SKColor(45, 45, 45, 255)
			: new SKColor(245, 245, 245, 255);
	}
}
