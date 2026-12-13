using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Nexus.Orchestrator.Core.Services;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace Nexus.Orchestrator
{
    /// <summary>
    /// The application window. This hosts a Frame that displays pages. Add your
    /// UI and logic to MainPage.xaml / MainPage.xaml.cs instead of here so you
    /// can use Page features such as navigation events and the Loaded lifecycle.
    /// </summary>
    public sealed partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();

            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(iconPath))
            {
                AppWindow.SetIcon(iconPath);
            }

            RestoreWindowSize();
            Closed += OnClosed;

            // Navigate the root frame to the main page on startup.
            RootFrame.Navigate(typeof(MainPage));
        }

        private void RestoreWindowSize()
        {
            // First launch keeps the previous default; later launches remember the last size.
            var settings = App.Services.GetRequiredService<ISettingsStore>().Current;

            AppWindow.Resize(new Windows.Graphics.SizeInt32(
                Math.Max(480, settings.WindowWidth),
                Math.Max(360, settings.WindowHeight)));
        }

        private async void OnClosed(object sender, WindowEventArgs args)
        {
            try
            {
                var settings = App.Services.GetRequiredService<ISettingsStore>();
                settings.Current.WindowWidth = AppWindow.Size.Width;
                settings.Current.WindowHeight = AppWindow.Size.Height;
                settings.Save();
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // The container is shutting down; losing the window size is acceptable.
            }

            if (RootFrame.Content is MainPage page)
            {
                await page.ViewModel.ShutdownAsync();
            }
        }
    }
}
