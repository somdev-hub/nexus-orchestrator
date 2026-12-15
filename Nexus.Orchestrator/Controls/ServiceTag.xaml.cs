using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Nexus.Orchestrator.Controls;

/// <summary>Visual form of a <see cref="ServiceTag"/>.</summary>
public enum ServiceTagVariant
{
    /// <summary>8 px identity dot, used in rail rows and inline.</summary>
    Dot,

    /// <summary>Fixed-width, rounded, tinted tag used at the start of a log line.</summary>
    Tag,

    /// <summary>Tinted bar used as a split-pane header.</summary>
    Header,

    /// <summary>Bare service id in the identity colour, used inside a log row.</summary>
    Text
}

/// <summary>
/// Reusable service identity chip (redesign section 5). View models expose only a color slot;
/// the brush is resolved from the theme palette here so it follows Light/Dark/HighContrast
/// changes without hardcoded colors. The service name is always shown next to the color.
/// </summary>
public sealed partial class ServiceTag : UserControl
{
    public static readonly DependencyProperty ServiceIdProperty = DependencyProperty.Register(
        nameof(ServiceId),
        typeof(string),
        typeof(ServiceTag),
        new PropertyMetadata(string.Empty, OnAppearanceChanged));

    public static readonly DependencyProperty DisplayNameProperty = DependencyProperty.Register(
        nameof(DisplayName),
        typeof(string),
        typeof(ServiceTag),
        new PropertyMetadata(string.Empty, OnAppearanceChanged));

    public static readonly DependencyProperty ColorSlotProperty = DependencyProperty.Register(
        nameof(ColorSlot),
        typeof(int),
        typeof(ServiceTag),
        new PropertyMetadata(0, OnAppearanceChanged));

    public static readonly DependencyProperty VariantProperty = DependencyProperty.Register(
        nameof(Variant),
        typeof(ServiceTagVariant),
        typeof(ServiceTag),
        new PropertyMetadata(ServiceTagVariant.Dot, OnAppearanceChanged));

    public ServiceTag()
    {
        InitializeComponent();

        Loaded += (_, _) => Apply();
        ActualThemeChanged += (_, _) => Apply();
    }

    public string ServiceId
    {
        get => (string)GetValue(ServiceIdProperty);
        set => SetValue(ServiceIdProperty, value);
    }

    /// <summary>Text shown in the tag/header variants; falls back to <see cref="ServiceId"/>.</summary>
    public string DisplayName
    {
        get => (string)GetValue(DisplayNameProperty);
        set => SetValue(DisplayNameProperty, value);
    }

    /// <summary>Identity palette slot 0..5 (wraps out-of-range values).</summary>
    public int ColorSlot
    {
        get => (int)GetValue(ColorSlotProperty);
        set => SetValue(ColorSlotProperty, value);
    }

    public ServiceTagVariant Variant
    {
        get => (ServiceTagVariant)GetValue(VariantProperty);
        set => SetValue(VariantProperty, value);
    }

    private static void OnAppearanceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ServiceTag)d).Apply();

    private void Apply()
    {
        var name = string.IsNullOrWhiteSpace(DisplayName) ? ServiceId : DisplayName;
        var foreground = ServicePalette.Foreground(ColorSlot, this);
        var tint = ServicePalette.Tint(ColorSlot, this);

        Dot.Visibility = Variant == ServiceTagVariant.Dot ? Visibility.Visible : Visibility.Collapsed;
        TagBorder.Visibility = Variant == ServiceTagVariant.Tag ? Visibility.Visible : Visibility.Collapsed;
        HeaderBorder.Visibility = Variant == ServiceTagVariant.Header ? Visibility.Visible : Visibility.Collapsed;
        PlainText.Visibility = Variant == ServiceTagVariant.Text ? Visibility.Visible : Visibility.Collapsed;

        Dot.Fill = foreground;

        TagText.Text = name;
        TagText.Foreground = foreground;
        TagBorder.Background = tint;

        HeaderText.Text = name;
        HeaderText.Foreground = foreground;
        HeaderBorder.Background = tint;

        PlainText.Text = name;
        PlainText.Foreground = foreground;

        ToolTipService.SetToolTip(this, name);
        AutomationProperties.SetName(this, name);
    }
}
