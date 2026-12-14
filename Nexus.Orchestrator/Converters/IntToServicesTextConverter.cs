using Microsoft.UI.Xaml.Data;

namespace Nexus.Orchestrator;

/// <summary>Converts an integer count to "{count} services" text.</summary>
public sealed class IntToServicesTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        return value is int count ? $"{count} services" : "0 services";
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}