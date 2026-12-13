using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace Nexus.Orchestrator.Charts;

public sealed partial class TelemetryDonutChart : UserControl
{
    private static readonly Color[] Palette =
    {
        Color.FromArgb(255, 0, 120, 212),
        Color.FromArgb(255, 16, 185, 129),
        Color.FromArgb(255, 245, 158, 11),
        Color.FromArgb(255, 239, 83, 80),
        Color.FromArgb(255, 140, 140, 140),
        Color.FromArgb(255, 139, 92, 246),
    };

    private readonly List<(string Category, double Value, Color Color)> _slices = new();

    public TelemetryDonutChart()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
        Loaded += OnLoaded;
    }

    public IReadOnlyList<(string Category, double Value, Color? Color)> Slices
    {
        get => _slices.Select(s => (s.Category, s.Value, (Color?)s.Color)).ToList().AsReadOnly();
        set
        {
            _slices.Clear();
            int i = 0;
            foreach (var (category, val, color) in value)
            {
                _slices.Add((category, Math.Max(0, val), color ?? Palette[i % Palette.Length]));
                i++;
            }
            Invalidate();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => Invalidate();
    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Invalidate();

    private void Invalidate()
    {
        RootCanvas.Children.Clear();
        if (_slices.Count == 0 || RootCanvas.ActualWidth == 0 || RootCanvas.ActualHeight == 0) return;
        DrawChart();
    }

    private void DrawChart()
    {
        var width = RootCanvas.ActualWidth;
        var height = RootCanvas.ActualHeight;
        var centerX = width / 2;
        var centerY = height / 2;
        var outerRadius = Math.Min(width, height) / 2 * 0.85;
        var innerRadius = outerRadius * 0.55;

        var total = _slices.Sum(s => s.Value);
        if (total <= 0) return;

        var startAngle = -90.0;
        foreach (var (category, value, color) in _slices)
        {
            var sweepAngle = value / total * 360.0;
            if (sweepAngle <= 0) continue;
            var path = new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = CreateDonutSegment(centerX, centerY, outerRadius, innerRadius, startAngle, sweepAngle),
                Fill = new SolidColorBrush(color),
                Stroke = new SolidColorBrush(Microsoft.UI.Colors.White),
                StrokeThickness = 2
            };
            RootCanvas.Children.Add(path);
            startAngle += sweepAngle;
        }

        var centerLabel = new TextBlock
        {
            Text = total.ToString("0"),
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 120, 120, 120))
        };
        Canvas.SetLeft(centerLabel, centerX - 12);
        Canvas.SetTop(centerLabel, centerY - 10);
        RootCanvas.Children.Add(centerLabel);
    }

    private static PathGeometry CreateDonutSegment(double cx, double cy, double outerR, double innerR, double startDeg, double sweepDeg)
    {
        var startRad = startDeg * Math.PI / 180.0;
        var endRad = (startDeg + sweepDeg) * Math.PI / 180.0;
        var outerStart = new Point(cx + outerR * Math.Cos(startRad), cy + outerR * Math.Sin(startRad));
        var outerEnd = new Point(cx + outerR * Math.Cos(endRad), cy + outerR * Math.Sin(endRad));
        var innerEnd = new Point(cx + innerR * Math.Cos(endRad), cy + innerR * Math.Sin(endRad));
        var innerStart = new Point(cx + innerR * Math.Cos(startRad), cy + innerR * Math.Sin(startRad));
        var isLargeArc = sweepDeg > 180;
        var pathData = new PathGeometry();
        var figure = new PathFigure { StartPoint = outerStart, IsClosed = true };
        figure.Segments.Add(new LineSegment { Point = outerEnd });
        figure.Segments.Add(new ArcSegment { Point = outerEnd, Size = new Windows.Foundation.Size(outerR, outerR), RotationAngle = 0, SweepDirection = SweepDirection.Clockwise, IsLargeArc = isLargeArc });
        figure.Segments.Add(new LineSegment { Point = innerEnd });
        figure.Segments.Add(new ArcSegment { Point = innerStart, Size = new Windows.Foundation.Size(innerR, innerR), RotationAngle = 0, SweepDirection = SweepDirection.Counterclockwise, IsLargeArc = isLargeArc });
        pathData.Figures.Add(figure);
        return pathData;
    }
}