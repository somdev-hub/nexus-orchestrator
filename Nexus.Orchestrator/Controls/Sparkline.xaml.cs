using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Nexus.Orchestrator.Controls;

/// <summary>Minimal sparkline for the service details strip.</summary>
public sealed partial class Sparkline : UserControl
{
    public static readonly DependencyProperty GeometryProperty =
        DependencyProperty.Register(
            nameof(Geometry),
            typeof(Geometry),
            typeof(Sparkline),
            new PropertyMetadata(null));

    public Sparkline()
    {
        InitializeComponent();
    }

    public Geometry? Geometry
    {
        get => (Geometry?)GetValue(GeometryProperty);
        set => SetValue(GeometryProperty, value);
    }
}