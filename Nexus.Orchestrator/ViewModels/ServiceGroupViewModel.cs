using System.Collections.ObjectModel;
using Nexus.Orchestrator.Core.Orchestration;

namespace Nexus.Orchestrator.ViewModels;

public sealed class ServiceGroupViewModel : ObservableCollection<ServiceItemViewModel>
{
    public ServiceGroupViewModel(ServiceGroupInfo info, IEnumerable<ServiceItemViewModel> services)
        : base(services)
    {
        Key = info.Key;
        Name = info.DisplayName;
    }

    public string Key { get; }

    public string Name { get; }

    public string CountText => Count.ToString();
}
