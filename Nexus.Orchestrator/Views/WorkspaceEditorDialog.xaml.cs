using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Nexus.Orchestrator.Core.Models;

namespace Nexus.Orchestrator.Views;

/// <summary>Creates a workspace, or edits the name/root of an existing one.</summary>
public sealed partial class WorkspaceEditorDialog : ContentDialog
{
    private readonly WorkspaceDefinition? _existing;

    public WorkspaceEditorDialog()
        : this(null)
    {
    }

    public WorkspaceEditorDialog(WorkspaceDefinition? existing)
    {
        InitializeComponent();
        _existing = existing;

        if (existing is not null)
        {
            Title = "Edit workspace";
            PrimaryButtonText = "Save";
            NameBox.Text = existing.Name;
            RootBox.Text = existing.ResolvedRoot ?? existing.Root ?? string.Empty;
        }
        else
        {
            Title = "New workspace";
            NameBox.Text = string.Empty;
            RootBox.Text = string.Empty;
        }
    }

    public string WorkspaceName => NameBox.Text.Trim();

    public string RootPath => RootBox.Text.Trim();

    private async void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var folder = await FolderPickerHelper.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        RootBox.Text = folder;
        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            NameBox.Text = new DirectoryInfo(folder).Name;
        }
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var issues = new List<string>();

        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            issues.Add("Enter a workspace name.");
        }

        if (string.IsNullOrWhiteSpace(RootBox.Text))
        {
            issues.Add("Choose the workspace root folder.");
        }
        else if (!Directory.Exists(RootBox.Text.Trim()))
        {
            issues.Add($"The folder does not exist: {RootBox.Text.Trim()}");
        }

        if (issues.Count == 0)
        {
            ErrorBar.IsOpen = false;
            return;
        }

        ErrorBar.Message = string.Join(Environment.NewLine, issues);
        ErrorBar.IsOpen = true;
        args.Cancel = true;
    }
}
