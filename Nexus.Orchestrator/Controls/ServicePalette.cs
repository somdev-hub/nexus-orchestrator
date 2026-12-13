using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace Nexus.Orchestrator.Controls;

/// <summary>
/// Resolves the service identity palette (Themes/ServicePalette.xaml) for a color slot.
/// Brush lookups are done against the dictionary of the element's current theme instead of
/// <c>{ThemeResource}</c> because the slot is data, not markup; the owning control re-applies
/// on <c>ActualThemeChanged</c>.
/// </summary>
internal static class ServicePalette
{
    public const int PaletteSize = 6;

    private static readonly Lazy<AccessibilitySettings> Accessibility =
        new(() => new AccessibilitySettings());

    public static Brush Foreground(int slot, FrameworkElement element) =>
        Lookup($"ServiceColor{Normalize(slot)}Brush", ThemeKey(element))
        ?? new SolidColorBrush(Colors.Gray);

    public static Brush Tint(int slot, FrameworkElement element) =>
        Lookup($"ServiceColor{Normalize(slot)}TintBrush", ThemeKey(element))
        ?? new SolidColorBrush(Colors.Transparent);

    private static int Normalize(int slot) =>
        ((slot % PaletteSize) + PaletteSize) % PaletteSize;

    private static string ThemeKey(FrameworkElement element)
    {
        if (IsHighContrast())
        {
            return "HighContrast";
        }

        return element.ActualTheme == ElementTheme.Light ? "Light" : "Default";
    }

    private static bool IsHighContrast()
    {
        try
        {
            return Accessibility.Value.HighContrast;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }

    private static Brush? Lookup(string key, string themeKey)
    {
        var resources = Application.Current?.Resources;
        if (resources is null)
        {
            return null;
        }

        if (resources.ThemeDictionaries.TryGetValue(themeKey, out var themeValue) &&
            themeValue is ResourceDictionary theme &&
            theme.TryGetValue(key, out var themed) &&
            themed is Brush themedBrush)
        {
            return themedBrush;
        }

        return resources.TryGetValue(key, out var direct) && direct is Brush brush ? brush : null;
    }
}
