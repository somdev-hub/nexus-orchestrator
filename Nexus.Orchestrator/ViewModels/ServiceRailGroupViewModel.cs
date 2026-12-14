using System.Collections.ObjectModel;

namespace Nexus.Orchestrator.ViewModels;

/// <summary>Tier section of the Dashboard service rail.</summary>
public sealed class ServiceRailGroupViewModel : ObservableCollection<ServiceRailItemViewModel>
{
    public ServiceRailGroupViewModel(string key, string name, IEnumerable<ServiceRailItemViewModel> rows)
        : base(rows)
    {
        Key = key;
        Name = name;
    }

    public string Key { get; }

    public string Name { get; }

    public string CountText => Count.ToString();
}