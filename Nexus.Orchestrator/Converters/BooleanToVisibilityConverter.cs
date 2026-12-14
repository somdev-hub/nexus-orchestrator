using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace Nexus.Orchestrator;

/// <summary>Converts a boolean to a WinUI Visibility value without custom logic in XAML.</summary>
public sealed class BooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is Visibility visibility && visibility == Visibility.Visible;
}