using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using Nexus.Orchestrator.Core.Telemetry;

namespace Nexus.Orchestrator.Charts;

public sealed partial class TelemetryLineChart : UserControl
{
    private static readonly Color GridColor = Color.FromArgb(60, 120, 120, 120);
    private static readonly Color LineColor = Color.FromArgb(255, 0, 120, 212);
    private static readonly Color PointColor = Color.FromArgb(255, 0, 120, 212);
    private static readonly Color LabelColor = Color.FromArgb(200, 120, 120, 120);

    private readonly List<MetricSnapshot> _samples = new();
    private readonly List<UIElement> _drawnElements = new();

    private string _metricLabel = string.Empty;
    private Func<MetricSnapshot, double?> _valueSelector = _ => null;
    private string _format = "0.##";

    public TelemetryLineChart()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
        Loaded += OnLoaded;
    }

    public string MetricLabel { get => _metricLabel; set { _metricLabel = value; Invalidate(); } }
    public Func<MetricSnapshot, double?> ValueSelector { get => _valueSelector; set { _valueSelector = value; Invalidate(); } }
    public string Format { get => _format; set { _format = value; Invalidate(); } }

    public void SetSamples(IReadOnlyList<MetricSnapshot> samples)
    {
        _samples.Clear();
        _samples.AddRange(samples);
        Invalidate();
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => Invalidate();
    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Invalidate();

    private void Invalidate()
    {
        RootCanvas.Children.Clear();
        _drawnElements.Clear();
        if (_samples.Count == 0 || RootCanvas.ActualWidth == 0 || RootCanvas.ActualHeight == 0) return;
        DrawChart();
    }

    private void DrawChart()
    {
        var width = RootCanvas.ActualWidth;
        var height = RootCanvas.ActualHeight;
        var marginLeft = 30.0;
        var marginRight = 10.0;
        var marginTop = 10.0;
        var marginBottom = 24.0;
        var plotWidth = width - marginLeft - marginRight;
        var plotHeight = height - marginTop - marginBottom;

        var values = new List<(DateTimeOffset time, double value)>();
        foreach (var sample in _samples)
        {
            var val = _valueSelector(sample);
            if (val is double v && !double.IsNaN(v) && !double.IsInfinity(v))
                values.Add((sample.SampledAt, v));
        }
        if (values.Count == 0) return;

        var minY = values.Min(v => v.value);
        var maxY = values.Max(v => v.value);
        if (Math.Abs(maxY - minY) < 1e-9) maxY = minY + 1;

        var minTime = values.First().time;
        var maxTime = values.Last().time;
        var timeSpan = (maxTime - minTime).TotalSeconds;
        if (Math.Abs(timeSpan) < 1e-9) timeSpan = 1;

        var gridSteps = 4;
        for (int i = 0; i <= gridSteps; i++)
        {
            var yValue = minY + (maxY - minY) * i / gridSteps;
            var y = height - marginBottom - (yValue - minY) / (maxY - minY) * plotHeight;
            var line = new Line { X1 = marginLeft, Y1 = y, X2 = width - marginRight, Y2 = y, Stroke = new SolidColorBrush(GridColor), StrokeThickness = 1 };
            RootCanvas.Children.Add(line);
            var label = new TextBlock { Text = yValue.ToString(_format), FontSize = 10, Foreground = new SolidColorBrush(LabelColor), Width = 25 };
            Canvas.SetLeft(label, marginLeft - 28);
            Canvas.SetTop(label, y - 7);
            RootCanvas.Children.Add(label);
        }

        var metricLabel = new TextBlock { Text = _metricLabel, FontSize = 10, Foreground = new SolidColorBrush(LabelColor) };
        Canvas.SetLeft(metricLabel, marginLeft - 28);
        Canvas.SetTop(metricLabel, marginTop);
        RootCanvas.Children.Add(metricLabel);

        var points = new List<Point>();
        foreach (var (time, value) in values)
        {
            var x = marginLeft + (time - minTime).TotalSeconds / timeSpan * plotWidth;
            var y = height - marginBottom - (value - minY) / (maxY - minY) * plotHeight;
            points.Add(new Point(x, y));
        }

        var pointCollection = new PointCollection();
        foreach (var pt in points)
        {
            pointCollection.Add(pt);
        }

        var polyline = new Polyline { Points = pointCollection, Stroke = new SolidColorBrush(LineColor), StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
        RootCanvas.Children.Add(polyline);

        foreach (var pt in points)
        {
            var dot = new Ellipse { Width = 4, Height = 4, Fill = new SolidColorBrush(PointColor) };
            Canvas.SetLeft(dot, pt.X - 2);
            Canvas.SetTop(dot, pt.Y - 2);
            RootCanvas.Children.Add(dot);
        }

        var last = values.Last();
        var currentLabel = new TextBlock { Text = last.value.ToString(_format), FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(LineColor) };
        Canvas.SetLeft(currentLabel, width - marginRight - 40);
        Canvas.SetTop(currentLabel, marginTop);
        RootCanvas.Children.Add(currentLabel);
    }
}