using Nexus.Orchestrator.Core.Models;
using Nexus.Orchestrator.Mvvm;

namespace Nexus.Orchestrator.ViewModels;

/// <summary>Row shown in the workspace picker on the Services tab.</summary>
public sealed class WorkspaceItemViewModel : ObservableObject
{
    public WorkspaceItemViewModel(WorkspaceDefinition definition)
    {
        Definition = definition;
    }

    public WorkspaceDefinition Definition { get; }

    public string Id => Definition.Id;

    public string Name =>
        string.IsNullOrWhiteSpace(Definition.Name) ? Definition.Id : Definition.Name;

    public string Root => Definition.ResolvedRoot ?? Definition.Root ?? string.Empty;

    public int ServiceCount => Definition.Services.Count;

    public string Detail =>
        $"{ServiceCount} service{(ServiceCount == 1 ? string.Empty : "s")} · {Root}";

    public override string ToString() => Name;
}
