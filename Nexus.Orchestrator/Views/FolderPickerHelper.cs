using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Nexus.Orchestrator.Views;

/// <summary>Folder picker that works in the unpackaged desktop app (needs a window handle).</summary>
public static class FolderPickerHelper
{
    public static async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.ComputerFolder
        };
        picker.FileTypeFilter.Add("*");

        if (App.MainWindow is not null)
        {
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindow));
        }

        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }
}
