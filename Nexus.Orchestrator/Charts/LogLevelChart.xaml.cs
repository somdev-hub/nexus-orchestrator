using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Nexus.Orchestrator.Core.Logs;
using Windows.Foundation;
using Windows.UI;

namespace Nexus.Orchestrator.Charts;

/// <summary>
/// Stacked severity histogram for one service: time on X, lines per bucket on Y, each bar
/// split into debug/info/warn/error. Drawn on a Canvas like the other dashboard charts, so it
/// stays dependency-free and redraws once per second without a layout pass.
/// </summary>
public sealed partial class LogLevelChart : UserControl
{
    /// <summary>Bound to the card's <c>Chart</c> property; the snapshot arrives boxed.</summary>
    public static readonly DependencyProperty SnapshotProperty = DependencyProperty.Register(
        nameof(Snapshot),
        typeof(object),
        typeof(LogLevelChart),
        new PropertyMetadata(null, OnSnapshotChanged));

    private const double LeftMargin = 40;
    private const double RightMargin = 8;
    private const double TopMargin = 8;
    private const double BottomMargin = 18;
    private const int GridSteps = 4;

    private static readonly Color GridColor = Color.FromArgb(46, 128, 128, 128);
    private static readonly Color LabelColor = Color.FromArgb(190, 138, 138, 138);

    private LogLevelTimelineSnapshot? _snapshot;
    private double _plotLeft;
    private double _plotTop;
    private double _plotWidth;
    private double _plotHeight;
    private int _hoverIndex = -1;
    private Point _hoverPosition;
    private Rectangle? _hoverColumn;
    private Border? _tooltip;
    private TextBlock? _tooltipText;

    public LogLevelChart()
    {
        InitializeComponent();

        SizeChanged += (_, _) => Invalidate();
        Loaded += (_, _) => Invalidate();
        ActualThemeChanged += (_, _) => Invalidate();
        RootCanvas.PointerMoved += OnPointerMoved;
        RootCanvas.PointerExited += (_, _) => ClearHover();
    }

    public object? Snapshot
    {
        get => GetValue(SnapshotProperty);
        set => SetValue(SnapshotProperty, value);
    }

    private static void OnSnapshotChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not LogLevelChart chart)
        {
            return;
        }

        chart._snapshot = args.NewValue as LogLevelTimelineSnapshot;

        if (chart._snapshot is not null && chart._hoverIndex >= chart._snapshot.Buckets.Count)
        {
            chart._hoverIndex = -1;
        }

        chart.Invalidate();
    }

    private void Invalidate()
    {
        RootCanvas.Children.Clear();
        _hoverColumn = null;
        _tooltip = null;
        _tooltipText = null;

        var width = RootCanvas.ActualWidth;
        var height = RootCanvas.ActualHeight;

        if (width < 60 || height < 48)
        {
            return;
        }

        _plotLeft = LeftMargin;
        _plotTop = TopMargin;
        _plotWidth = Math.Max(1, width - LeftMargin - RightMargin);
        _plotHeight = Math.Max(1, height - TopMargin - BottomMargin);

        DrawAxes();
        DrawBars();
        DrawEmptyHint();

        // Keep a tooltip visible across the once-per-second refresh.
        if (_hoverIndex >= 0)
        {
            ShowHover(_hoverIndex, _hoverPosition);
        }
    }

    private void DrawAxes()
    {
        var max = ScaleMax(_snapshot?.Peak ?? 0);

        for (var step = 0; step <= GridSteps; step++)
        {
            var ratio = (double)step / GridSteps;
            var y = _plotTop + _plotHeight - _plotHeight * ratio;

            RootCanvas.Children.Add(new Line
            {
                X1 = _plotLeft,
                Y1 = Math.Round(y) + 0.5,
                X2 = _plotLeft + _plotWidth,
                Y2 = Math.Round(y) + 0.5,
                Stroke = new SolidColorBrush(GridColor),
                StrokeThickness = 1
            });

            AddLabel(
                FormatAxis(max * ratio),
                _plotLeft - 6,
                y);
        }
    }

    private void DrawBars()
    {
        var buckets = _snapshot?.Buckets;

        if (buckets is null || buckets.Count == 0)
        {
            return;
        }

        var max = ScaleMax(_snapshot!.Peak);
        var slot = _plotWidth / buckets.Count;

        // Never thinner than 2 px: at 60 buckets in a narrow panel a 1 px bar reads as nothing.
        var barWidth = Math.Min(slot, Math.Max(2, slot - 1));

        for (var index = 0; index < buckets.Count; index++)
        {
            var bucket = buckets[index];
            var x = _plotLeft + slot * index + (slot - barWidth) / 2;
            var bottom = _plotTop + _plotHeight;

            foreach (var series in new[]
                     {
                         LogLevelSeries.Debug,
                         LogLevelSeries.Information,
                         LogLevelSeries.Warning,
                         LogLevelSeries.Error
                     })
            {
                var count = bucket.CountOf(series);

                if (count <= 0)
                {
                    continue;
                }

                var barHeight = Math.Max(1, count / max * _plotHeight);
                bottom -= barHeight;

                var bar = new Rectangle
                {
                    Width = barWidth,
                    Height = barHeight,
                    Fill = LogLevelPalette.BrushFor(series),
                    IsHitTestVisible = false
                };

                Canvas.SetLeft(bar, x);
                Canvas.SetTop(bar, bottom);
                RootCanvas.Children.Add(bar);
            }
        }

        DrawTimeAxis(buckets, slot);
    }

    private void DrawTimeAxis(IReadOnlyList<LogLevelBucket> buckets, double slot)
    {
        // Roughly one label per 90 px, and never fewer than the window's start and end.
        var labelCount = Math.Clamp((int)(_plotWidth / 90), 2, 5);
        var step = Math.Max(1, (int)Math.Round((double)buckets.Count / labelCount));

        for (var index = 0; index < buckets.Count; index += step)
        {
            AddTimeLabel(buckets[index].Start, _plotLeft + slot * index + slot / 2);
        }

        var last = buckets.Count - 1;
        if (last > 0 && last % step != 0)
        {
            AddTimeLabel(buckets[last].Start, _plotLeft + slot * last + slot / 2);
        }
    }

    private void AddTimeLabel(DateTimeOffset start, double x)
    {
        var label = new TextBlock
        {
            Text = start.ToString("HH:mm"),
            FontSize = 10,
            Foreground = new SolidColorBrush(LabelColor),
            IsHitTestVisible = false
        };

        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(label, x - label.DesiredSize.Width / 2);
        Canvas.SetTop(label, _plotTop + _plotHeight + 4);
        RootCanvas.Children.Add(label);
    }

    private void AddLabel(string text, double right, double centerY)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 10,
            Foreground = new SolidColorBrush(LabelColor),
            IsHitTestVisible = false
        };

        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(label, right - label.DesiredSize.Width);
        Canvas.SetTop(label, centerY - label.DesiredSize.Height / 2);
        RootCanvas.Children.Add(label);
    }

    private void DrawEmptyHint()
    {
        if ((_snapshot?.Total ?? 0) > 0 || _plotWidth < 120)
        {
            return;
        }

        var hint = new TextBlock
        {
            Text = _plotWidth < 220 ? "No output" : "No output in this window",
            FontSize = 11,
            Foreground = new SolidColorBrush(LabelColor),
            IsHitTestVisible = false
        };

        hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(hint, _plotLeft + (_plotWidth - hint.DesiredSize.Width) / 2);
        Canvas.SetTop(hint, _plotTop + (_plotHeight - hint.DesiredSize.Height) / 2);
        RootCanvas.Children.Add(hint);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_snapshot is null || _snapshot.Buckets.Count == 0 || _plotWidth <= 0)
        {
            return;
        }

        var position = e.GetCurrentPoint(RootCanvas).Position;

        if (position.X < _plotLeft ||
            position.X > _plotLeft + _plotWidth ||
            position.Y < _plotTop ||
            position.Y > _plotTop + _plotHeight)
        {
            ClearHover();
            return;
        }

        var slot = _plotWidth / _snapshot.Buckets.Count;
        var index = Math.Clamp((int)((position.X - _plotLeft) / slot), 0, _snapshot.Buckets.Count - 1);

        ShowHover(index, position);
    }

    private void ShowHover(int index, Point position)
    {
        if (_snapshot is null || index < 0 || index >= _snapshot.Buckets.Count)
        {
            return;
        }

        _hoverIndex = index;
        _hoverPosition = position;

        var bucket = _snapshot.Buckets[index];
        var slot = _plotWidth / _snapshot.Buckets.Count;
        var isLight = ActualTheme == ElementTheme.Light;

        if (_hoverColumn is null)
        {
            _hoverColumn = new Rectangle
            {
                Width = Math.Max(2, slot),
                Height = _plotHeight,
                Fill = new SolidColorBrush(isLight
                    ? Color.FromArgb(20, 0, 0, 0)
                    : Color.FromArgb(28, 255, 255, 255)),
                IsHitTestVisible = false
            };

            Canvas.SetTop(_hoverColumn, _plotTop);
            RootCanvas.Children.Add(_hoverColumn);
        }

        Canvas.SetLeft(_hoverColumn, _plotLeft + slot * index);

        var lines = new List<string>
        {
            bucket.Start.ToString("HH:mm:ss"),
            $"{LogLevelPalette.NameFor(LogLevelSeries.Debug),-6}{FormatAxis(bucket.Debug),6}",
            $"{LogLevelPalette.NameFor(LogLevelSeries.Information),-6}{FormatAxis(bucket.Information),6}",
            $"{LogLevelPalette.NameFor(LogLevelSeries.Warning),-6}{FormatAxis(bucket.Warning),6}",
            $"{LogLevelPalette.NameFor(LogLevelSeries.Error),-6}{FormatAxis(bucket.Error),6}",
            $"{"total",-6}{FormatAxis(bucket.Total),6}"
        };

        if (_tooltip is null || _tooltipText is null)
        {
            _tooltipText = new TextBlock
            {
                FontFamily = new FontFamily("Cascadia Mono,Consolas"),
                FontSize = 10,
                Foreground = new SolidColorBrush(isLight
                    ? Color.FromArgb(255, 32, 32, 32)
                    : Color.FromArgb(255, 240, 240, 240)),
                IsHitTestVisible = false
            };

            _tooltip = new Border
            {
                Padding = new Thickness(8, 5, 8, 5),
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(isLight
                    ? Color.FromArgb(246, 249, 249, 249)
                    : Color.FromArgb(246, 40, 40, 40)),
                BorderBrush = new SolidColorBrush(isLight
                    ? Color.FromArgb(60, 0, 0, 0)
                    : Color.FromArgb(60, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = _tooltipText,
                IsHitTestVisible = false
            };

            RootCanvas.Children.Add(_tooltip);
        }

        _tooltipText.Text = string.Join(Environment.NewLine, lines);
        _tooltip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        var size = _tooltip.DesiredSize;
        var left = position.X + 14;
        var top = position.Y + 14;

        if (left + size.Width > _plotLeft + _plotWidth)
        {
            left = position.X - size.Width - 14;
        }

        if (top + size.Height > _plotTop + _plotHeight + BottomMargin)
        {
            top = position.Y - size.Height - 14;
        }

        Canvas.SetLeft(_tooltip, Math.Max(0, left));
        Canvas.SetTop(_tooltip, Math.Max(0, top));
    }

    private void ClearHover()
    {
        if (_hoverIndex < 0)
        {
            return;
        }

        _hoverIndex = -1;
        Invalidate();
    }

    private static double ScaleMax(int peak)
    {
        var step = NiceStep(peak / (double)GridSteps);
        return step * GridSteps;
    }

    /// <summary>Rounds an axis step up to 1, 2 or 5 times a power of ten.</summary>
    private static double NiceStep(double raw)
    {
        if (raw <= 1)
        {
            return 1;
        }

        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var normalized = raw / magnitude;

        var nice = normalized <= 1 ? 1
            : normalized <= 2 ? 2
            : normalized <= 5 ? 5
            : 10;

        return nice * magnitude;
    }

    private static string FormatAxis(double value)
    {
        if (value >= 1_000_000_000)
        {
            return $"{value / 1_000_000_000:0.#}B";
        }

        if (value >= 1_000_000)
        {
            return $"{value / 1_000_000:0.#}M";
        }

        if (value >= 1_000)
        {
            return $"{value / 1_000:0.#}K";
        }

        return value.ToString("0");
    }
}
