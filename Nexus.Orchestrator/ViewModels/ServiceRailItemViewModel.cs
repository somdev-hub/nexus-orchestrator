using System.ComponentModel;
using System.Windows.Input;
using Nexus.Orchestrator.Mvvm;

namespace Nexus.Orchestrator.ViewModels;

/// <summary>
/// One row in the Dashboard service rail. Selection and log visibility are intentionally
/// independent: selecting a row drives the details strip, the eye drives the combined log.
/// </summary>
public sealed class ServiceRailItemViewModel : ObservableObject
{
    private readonly MainViewModel _owner;
    private bool _isSelected;
    private bool _isLogVisible;

    public ServiceRailItemViewModel(
        ServiceItemViewModel service,
        MainViewModel owner,
        bool isLogVisible)
    {
        Service = service;
        _owner = owner;
        _isLogVisible = isLogVisible;

        Service.PropertyChanged += OnServicePropertyChanged;

        SelectCommand = new RelayCommand(() => IsSelected = true);
        ToggleLogVisibilityCommand = new RelayCommand(() => IsLogVisible = !IsLogVisible);
    }

    private void OnServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Telemetry updates raise Service.TelemetryText/HasTelemetry only. They must not rebuild
        // or re-bind the rail row summary, because that text is not shown in the rail anymore.
        if (e.PropertyName is
            nameof(ServiceItemViewModel.StatusText) or
            nameof(ServiceItemViewModel.StatusBrush) or
            nameof(ServiceItemViewModel.Status))
        {
            OnPropertyChanged(nameof(StatusText), nameof(StatusBrush));
        }
    }

    public ServiceItemViewModel Service { get; }

    public string Id => Service.Id;

    public int ColorSlot => _owner.GetColorSlot(Id);

    public string Name => Service.Name;

    public string StatusText => Service.StatusText;

    public Microsoft.UI.Xaml.Media.Brush StatusBrush => Service.StatusBrush;

    public bool IsStopped => Service.Status == Core.Orchestration.ServiceStatus.Stopped;

    public bool IsLogVisible
    {
        get => _isLogVisible;
        set
        {
            if (SetProperty(ref _isLogVisible, value))
            {
                OnPropertyChanged(nameof(EyeGlyph));
                _owner.OnServiceLogVisibilityChanged(Id, value);
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                if (value && !ReferenceEquals(_owner.SelectedRail, this))
                {
                    _owner.SelectRailItem(this);
                }

                OnPropertyChanged(nameof(IsSelected));
            }
        }
    }

    public string EyeGlyph => _isLogVisible ? "\uE890" : "\uE891";

    public ICommand SelectCommand { get; }

    public ICommand ToggleLogVisibilityCommand { get; }
}