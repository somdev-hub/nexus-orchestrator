using Nexus.Orchestrator.Mvvm;

namespace Nexus.Orchestrator.ViewModels;

/// <summary>Failed, unhealthy, or dependency-blocked service shown in the attention banner.</summary>
public sealed class AttentionItemViewModel : ObservableObject
{
    public AttentionItemViewModel(string serviceId, string serviceName, string severity, string message)
    {
        ServiceId = serviceId;
        ServiceName = serviceName;
        Severity = severity;
        Message = message;
    }

    public string ServiceId { get; }

    public string ServiceName { get; }

    /// <summary>Error or Warning. The banner maps this to InfoBar severity.</summary>
    public string Severity { get; }

    public string Message { get; }

    public bool IsError => string.Equals(Severity, "Error", StringComparison.OrdinalIgnoreCase);
}