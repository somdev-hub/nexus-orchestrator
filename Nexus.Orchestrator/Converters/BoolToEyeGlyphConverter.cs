using Microsoft.UI.Xaml.Data;

namespace Nexus.Orchestrator;

/// <summary>Converts a boolean to an eye/open-eye glyph.</summary>
public sealed class BoolToEyeGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        return value is true ? "\uE890" : "\uE891"; // Eye open / Eye closed (Segoe Fluent Icons)
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}