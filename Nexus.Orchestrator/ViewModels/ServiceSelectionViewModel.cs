using Nexus.Orchestrator.Mvvm;

namespace Nexus.Orchestrator.ViewModels;

/// <summary>Checkbox entry in the dashboard "Run selected" flyout.</summary>
public sealed class ServiceSelectionViewModel : ObservableObject
{
    private readonly Action _changed;
    private bool _isSelected;

    public ServiceSelectionViewModel(ServiceItemViewModel service, Action changed)
    {
        Service = service;
        _changed = changed;
    }

    public ServiceItemViewModel Service { get; }

    public string Name => Service.Name;

    public bool CanSelect => Service.IsRunnable;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _changed();
            }
        }
    }
}
