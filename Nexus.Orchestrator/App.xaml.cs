using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Foundation.Collections;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace Nexus.Orchestrator
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        /// <summary>Main window, used as the owner for folder pickers and dialogs.</summary>
        public static Window? MainWindow { get; private set; }

        /// <summary>Application services (settings, logging, view models).</summary>
        internal static IServiceProvider Services { get; private set; } = null!;

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            InitializeComponent();
            LiveCharts.Configure(config => config.AddSkiaSharp());

            Services = AppServices.Build();

            UnhandledException += OnUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                LogException(e.ExceptionObject as Exception, "AppDomain");
        }

        /// <summary>
        /// Invoked when the application is launched.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            MainWindow = new MainWindow();
            MainWindow.Activate();
        }

        private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e) =>
            LogException(e.Exception, "Unhandled UI exception");

        /// <summary>
        /// Records crashes to the app log. The UI shows short, actionable messages; raw
        /// exception text belongs in the log file, not in a dialog.
        /// </summary>
        private static void LogException(Exception? exception, string context)
        {
            if (exception is null)
            {
                return;
            }

            try
            {
                Services
                    .GetRequiredService<ILoggerFactory>()
                    .CreateLogger("App")
                    .LogCritical(exception, "{Context}", context);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // The container is not ready or already disposed; nothing left to log to.
            }
        }
    }
}
